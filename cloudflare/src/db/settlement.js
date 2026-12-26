// settled_matches 表操作封装 (含 ELO 权威结算与作废落库)
// 评分计算由 domain/rating.js 提供, 这里只做 DB 编排

import { calculateSettlementOutcome, evaluateAntiBoostWeight } from "../domain/rating.js";
import { sanitizePlayerName } from "../domain/nickname.js";
import { modeColumns, isPlaceholderName, getOrCreatePlayer } from "./players.js";

function getOrCreate(db, id, name, seed) {
  return getOrCreatePlayer(db, id, name, seed);
}

// 零和 ELO 权威结算 (口径与客户端完全一致, 并执行与客户端一致的 Anti-Boost)
export async function settleEloOnDb(
  db,
  key,
  inviteCode,
  seed,
  winnerId,
  winnerName,
  winnerSeedElo,
  loserId,
  loserName,
  loserSeedElo,
  levelIndex,
  ascent,
  format,
  route,
  durationMs,
  winnerProgress,
  loserProgress,
  verifyMethod,
  now,
  winnerSplitsJson,
  loserSplitsJson,
  playstyle = 0,
  seedType = -1,
  winnerEnteredNadir = false,
  loserEnteredNadir = false,
  extraMeta = {},
) {
  const winPlayer = await getOrCreate(db, winnerId, winnerName, winnerSeedElo);
  const losePlayer = await getOrCreate(db, loserId, loserName, loserSeedElo);

  // 窗口右端固定为本局开赛时刻 T_start (extraMeta.matchStartAt), 缺省回退结算时刻 now
  const matchStartAt = Number(extraMeta && extraMeta.matchStartAt) > 0 ? Number(extraMeta.matchStartAt) : now;

  // ===== Anti-Boost (与客户端 EvaluateAntiBoostFactor 完全一致) =====
  const weights = await evaluateAntiBoostWeight(db, winnerId, loserId, winPlayer.elo, losePlayer.elo, matchStartAt);
  const outcome = calculateSettlementOutcome(
    winPlayer,
    losePlayer,
    format,
    ascent,
    route,
    winnerProgress,
    loserProgress,
    weights,
    playstyle,
    winnerEnteredNadir,
    loserEnteredNadir,
  );

  const newWinElo = outcome.newWinElo;
  const newWinPeak = Math.max(winPlayer.peak_elo, newWinElo);
  const newWinStreak = winPlayer.streak >= 0 ? winPlayer.streak + 1 : 1;
  // 历史最长连胜: 只增不减, 由胜方这一局的连胜推进决定
  const newWinBestStreak = Math.max(winPlayer.best_streak || 0, newWinStreak);

  const newLoseElo = outcome.newLoseElo;
  const newLosePeak = Math.max(losePlayer.peak_elo, newLoseElo);
  const newLoseStreak = losePlayer.streak <= 0 ? losePlayer.streak - 1 : -1;

  // 落库要用"实际发生的变化"
  const winAppliedDelta = outcome.winAppliedDelta;
  const loseAppliedDelta = outcome.loseAppliedDelta;

  const winModeCols = modeColumns(format, "wins");
  const loseModeCols = modeColumns(format, "losses");

  const biomeCode = String((extraMeta && extraMeta.biomeCode) || "");
  const endReason = String((extraMeta && extraMeta.endReason) || "");
  const segmentWeights = String((extraMeta && extraMeta.segmentWeights) || "");

  // 历史行放在批次最前且不使用 OR IGNORE
  // 连胜快照: 作废回滚时靠它把 streak / best_streak 精确还原, 不做近似减法
  const batch = [
    db
      .prepare(
        `INSERT INTO settled_matches
       (match_key, invite_code, seed, winner_steam_id, loser_steam_id, winner_delta, loser_delta,
        win_elo_before, win_elo_after, lose_elo_before, lose_elo_after,
        win_streak_before, lose_streak_before, win_best_streak_before,
        level_index, ascent, format, playstyle, route, duration_ms, winner_progress, loser_progress,
        winner_entered_nadir, loser_entered_nadir,
        verify_method, is_void, settled_at, match_start_at, seed_type, biome_code, end_reason, segment_weights)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 0, ?, ?, ?, ?, ?, ?)`,
      )
      .bind(
        key,
        inviteCode,
        seed,
        winnerId,
        loserId,
        winAppliedDelta,
        loseAppliedDelta,
        winPlayer.elo,
        newWinElo,
        losePlayer.elo,
        newLoseElo,
        Number(winPlayer.streak) || 0,
        Number(losePlayer.streak) || 0,
        Number(winPlayer.best_streak) || 0,
        levelIndex,
        ascent,
        format,
        playstyle,
        route,
        durationMs,
        winnerProgress,
        loserProgress,
        winnerEnteredNadir ? 1 : 0,
        loserEnteredNadir ? 1 : 0,
        verifyMethod,
        now,
        matchStartAt,
        seedType,
        biomeCode,
        endReason,
        segmentWeights,
      ),
    db
      .prepare(
        `UPDATE players SET
        player_name = CASE WHEN ? <> '' THEN ? ELSE player_name END,
        elo = ?, peak_elo = ?, wins = wins + 1, streak = ?, best_streak = ?,
        ${winModeCols}, updated_at = ? WHERE steam_id = ?`,
      )
      .bind(
        safeNameForUpdate(winnerName),
        safeNameForUpdate(winnerName),
        newWinElo,
        newWinPeak,
        newWinStreak,
        newWinBestStreak,
        now,
        winnerId,
      ),
    db
      .prepare(
        `UPDATE players SET
        player_name = CASE WHEN ? <> '' THEN ? ELSE player_name END,
        elo = ?, peak_elo = ?, losses = losses + 1, streak = ?,
        ${loseModeCols}, updated_at = ? WHERE steam_id = ?`,
      )
      .bind(
        safeNameForUpdate(loserName),
        safeNameForUpdate(loserName),
        newLoseElo,
        newLosePeak,
        newLoseStreak,
        now,
        loserId,
      ),
  ];

  // 战报分段: 双方各写各的那半, 合并语义是"更完整的覆盖更短的"
  //
  // 为什么用 length 比较而不是简单"非空即覆盖":
  //   重传/补传可能带来更短的分段 (例如中途断线只记了 3 段),
  //   简单非空覆盖会把先前完整的 8 段冲掉, 回看时就少了一半赛段。
  if (winnerSplitsJson || loserSplitsJson) {
    batch.push(
      db
        .prepare(
          `INSERT INTO match_splits (match_key, winner_splits, loser_splits, version, updated_at)
       VALUES (?, ?, ?, 1, ?)
       ON CONFLICT(match_key) DO UPDATE SET
         winner_splits = CASE WHEN length(excluded.winner_splits) > length(match_splits.winner_splits)
                              THEN excluded.winner_splits ELSE match_splits.winner_splits END,
         loser_splits = CASE WHEN length(excluded.loser_splits) > length(match_splits.loser_splits)
                             THEN excluded.loser_splits ELSE match_splits.loser_splits END,
         version = match_splits.version + 1,
         updated_at = excluded.updated_at`,
        )
        .bind(key, winnerSplitsJson || "[]", loserSplitsJson || "[]", now),
    );
  }

  await db.batch(batch);

  return {
    winnerElo: newWinElo,
    loserElo: newLoseElo,
    winnerDelta: winAppliedDelta,
    loserDelta: loseAppliedDelta,
  };
}

// 占位名返回空串 => SQL 走 ELSE 分支, 保留库里已有的真实昵称
function safeNameForUpdate(name) {
  const cleaned = sanitizePlayerName(name, "");
  return isPlaceholderName(cleaned) ? "" : cleaned;
}

export async function recordVoidSettlement(
  db,
  key,
  inviteCode,
  seed,
  reporterId,
  opponentId,
  levelIndex,
  ascent,
  format,
  route,
  durationMs,
  reporterProgress,
  opponentProgress,
  now,
  verifyMethod,
  playstyle = 0,
  seedType = -1,
  reporterEnteredNadir = false,
  opponentEnteredNadir = false,
  extraMeta = {},
) {
  const biomeCode = String((extraMeta && extraMeta.biomeCode) || "");
  const segmentWeights = String((extraMeta && extraMeta.segmentWeights) || "");
  // 作废局也要记录双方当时的 ELO, 否则历史面板会显示 0->0 这种无意义的分数
  // 连胜同样留底, 保持两条写入路径的列语义一致
  const [pReporter, pOpponent] = await Promise.all([
    db.prepare("SELECT elo, streak FROM players WHERE steam_id = ?").bind(reporterId).first(),
    db.prepare("SELECT elo, streak FROM players WHERE steam_id = ?").bind(opponentId).first(),
  ]);
  const before = [
    pReporter && typeof pReporter.elo === "number" ? pReporter.elo : 0,
    pOpponent && typeof pOpponent.elo === "number" ? pOpponent.elo : 0,
  ];
  const streakBefore = [
    pReporter && typeof pReporter.streak === "number" ? pReporter.streak : 0,
    pOpponent && typeof pOpponent.streak === "number" ? pOpponent.streak : 0,
  ];
  // 这里保持 OR IGNORE: 作废是"只记一笔、不加分"的语义, 重复申报不需要报错
  await db
    .prepare(
      `INSERT OR IGNORE INTO settled_matches
     (match_key, invite_code, seed, winner_steam_id, loser_steam_id, winner_delta, loser_delta,
      win_elo_before, win_elo_after, lose_elo_before, lose_elo_after,
      win_streak_before, lose_streak_before,
      level_index, ascent, format, playstyle, route, duration_ms, winner_progress, loser_progress,
      winner_entered_nadir, loser_entered_nadir,
      verify_method, is_void, settled_at, seed_type, biome_code, end_reason, segment_weights)
     VALUES (?, ?, ?, ?, ?, 0, 0, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 1, ?, ?, ?, 'void', ?)`,
    )
    .bind(
      key,
      inviteCode,
      seed,
      reporterId,
      opponentId,
      before[0],
      before[0],
      before[1],
      before[1],
      streakBefore[0],
      streakBefore[1],
      levelIndex,
      ascent,
      format,
      playstyle,
      route,
      durationMs,
      reporterProgress,
      opponentProgress,
      reporterEnteredNadir ? 1 : 0,
      opponentEnteredNadir ? 1 : 0,
      verifyMethod,
      now,
      seedType,
      biomeCode,
      segmentWeights,
    )
    .run();
}
