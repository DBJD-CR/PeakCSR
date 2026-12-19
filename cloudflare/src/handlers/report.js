// 对局结果上报 (双方签名共识 + 原版后端交叉验证 + ELO 权威结算)
import { jsonResp, clamp01, matchKey, isValidSteamId, parseMaybeInt } from "../lib/http.js";
import { sha256Hex16, SHARED_SALT } from "../lib/crypto.js";
import {
  sanitizeSplitsJson,
  pickBetterSplits,
  sanitizeBiomeCode,
  sanitizeEndReason,
  pickBetterEndReason,
  sanitizeSegmentWeightsJson,
  sanitizeCurveJson,
  pickBetterCurve,
  sanitizeCurveEventsJson,
  pickBetterCurveEvents,
  sanitizeAffStatsJson,
  pickBetterAffStats,
} from "../lib/splits.js";
import { clampSeedElo } from "../domain/rating.js";
import { sanitizePlayerName } from "../domain/nickname.js";
import { getOrCreatePlayer, playerSnapshot, isPlaceholderName, invalidateNameRepairCache } from "../db/players.js";
import { settleEloOnDb, recordVoidSettlement } from "../db/settlement.js";
import {
  fetchRaceState,
  checkPcsrRoomIdentityFromState,
  checkRaceRulesFromState,
  verifyWithVanillaRaceState,
} from "../lib/vanilla.js";

// 完整性摘要解析与判定
function intOf(v) {
  const n = parseInt(v, 10);
  return Number.isFinite(n) ? n : 0;
}

function numOf(v) {
  const n = Number(v);
  return Number.isFinite(n) ? n : 0;
}

// 单侧进度取值: 本人自报优先, 本人实报缺失时才用对手观测兜底
// 败方视角观测到的胜方进度是赛中采样, 常停在 0.99x 到不了 0.999,
// 直接采信会把已登顶的胜方误判为未完赛并丢掉完赛用时
function pickOwnProgress(selfReported, observedByOpponent) {
  const self = Number(selfReported);
  if (Number.isFinite(self) && self > 0) return clamp01(self);
  return clamp01(observedByOpponent);
}

// 返回 { row, flagged, reason, blocking }
function evaluateIntegrity(raw) {
  if (!raw || typeof raw !== "object") return { row: null, flagged: false, reason: "", blocking: false };

  const gameElapsedMs = intOf(raw.gameElapsedMs);
  const clockRatio = numOf(raw.clockRatio) || 1.0;
  const totalTicks = intOf(raw.totalTicks);
  const flaggedTicks = intOf(raw.flaggedTicks);
  const missingAnchors = intOf(raw.missingAnchors);

  const reasons = [];
  // PCSR 封堵补丁命中 = L2 认定, 与 force_win 同级
  // 客户端会先自行把这类局按作废上报, 这里兜底防止被绕过
  const exploitKinds = Array.isArray(raw.exploitKinds)
    ? raw.exploitKinds.filter((k) => typeof k === "string" && k.length > 0).slice(0, 8)
    : [];
  if (exploitKinds.length > 0) reasons.push("exploit");
  // force_win 是游戏侧最硬的作弊证据
  if (intOf(raw.forceWinEvents) > 0) reasons.push("force_win");
  if (intOf(raw.teleportTicks) > 0) reasons.push("teleport");
  if (intOf(raw.flightTicks) > 0) reasons.push("flight");
  if (intOf(raw.kinematicTicks) > 0) reasons.push("kinematic");
  if (intOf(raw.speedImpossibleTicks) > 0) reasons.push("speed_impossible");
  if (intOf(raw.staminaNoDrainTicks) > 0) reasons.push("stamina_no_drain");
  if (intOf(raw.staminaOverMaxTicks) > 0) reasons.push("stamina_over_max");
  if (intOf(raw.consoleEvents) > 0) reasons.push("console_event");
  // 时钟异常只标记: 机械硬盘加载慢/Alt-Tab 都可能触发
  if (intOf(raw.clockMismatchTicks) > 0 || Math.abs(clockRatio - 1.0) > 0.02) reasons.push("clock_mismatch");
  if (totalTicks > 0 && flaggedTicks / totalTicks > 0.05) reasons.push("flagged_ratio");

  // 特征名拼进 reason 便于后台按后缀聚合: exploit:cannon_backpack
  const reason = reasons.map((r) => (r === "exploit" ? "exploit:" + exploitKinds.join("+") : r)).join(",");
  const blocking = reasons.indexOf("force_win") >= 0 || exploitKinds.length > 0;

  const row = {
    v: intOf(raw.v) || 1,
    game_elapsed_ms: gameElapsedMs,
    real_elapsed_ms: intOf(raw.realElapsedMs),
    clock_ratio: clockRatio,
    sample_count: intOf(raw.sampleCount),
    flagged_ticks: flaggedTicks,
    total_ticks: totalTicks,
    teleport_ticks: intOf(raw.teleportTicks),
    flight_ticks: intOf(raw.flightTicks),
    kinematic_ticks: intOf(raw.kinematicTicks),
    speed_impossible_ticks: intOf(raw.speedImpossibleTicks),
    stamina_no_drain_ticks: intOf(raw.staminaNoDrainTicks),
    stamina_over_max_ticks: intOf(raw.staminaOverMaxTicks),
    time_scale_ticks: intOf(raw.timeScaleTicks),
    clock_mismatch_ticks: intOf(raw.clockMismatchTicks),
    force_win_events: intOf(raw.forceWinEvents),
    warp_events: intOf(raw.warpEvents),
    console_events: intOf(raw.consoleEvents),
    census_hash: String(raw.censusHash || "").slice(0, 64),
    census_count: intOf(raw.censusCount),
    missing_anchors: missingAnchors,
    // 列是 NOT NULL, 无命中时必须给空串而不是 null
    exploit_kinds: exploitKinds.length > 0 ? exploitKinds.join("+").slice(0, 120) : "",
    suspicious: reasons.length > 0 ? 1 : 0,
    blocking: blocking ? 1 : 0,
    reason: reason.slice(0, 200),
  };

  return { row, flagged: reasons.length > 0, reason, blocking };
}

// 写入独立表: 不污染 settled_matches, 也便于按 reason 聚合统计
//
// 冲突时不做 UPDATE
async function recordIntegrity(env, key, submitterId, integrity, now) {
  if (!integrity || !integrity.row) return;
  const r = integrity.row;
  try {
    await env.DB.prepare(
      `INSERT INTO match_integrity
       (match_key, submitter_steam_id, value_version, game_elapsed_ms, real_elapsed_ms, clock_ratio,
        sample_count, flagged_ticks, total_ticks, teleport_ticks, flight_ticks, kinematic_ticks,
        speed_impossible_ticks, stamina_no_drain_ticks, stamina_over_max_ticks, time_scale_ticks,
        clock_mismatch_ticks, force_win_events, warp_events, console_events, census_hash, census_count,
        missing_anchors, exploit_kinds, suspicious, blocking, reason, created_at)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
       ON CONFLICT(match_key, submitter_steam_id) DO NOTHING`,
    )
      .bind(
        key,
        submitterId,
        r.v,
        r.game_elapsed_ms,
        r.real_elapsed_ms,
        r.clock_ratio,
        r.sample_count,
        r.flagged_ticks,
        r.total_ticks,
        r.teleport_ticks,
        r.flight_ticks,
        r.kinematic_ticks,
        r.speed_impossible_ticks,
        r.stamina_no_drain_ticks,
        r.stamina_over_max_ticks,
        r.time_scale_ticks,
        r.clock_mismatch_ticks,
        r.force_win_events,
        r.warp_events,
        r.console_events,
        r.census_hash,
        r.census_count,
        r.missing_anchors,
        r.exploit_kinds,
        r.suspicious,
        r.blocking,
        r.reason,
        now,
      )
      .run();
  } catch (e) {
    // 完整性落库失败绝不阻断结算
    console.warn(`[report] 完整性摘要落库失败 key=${key}: ${e && e.message ? e.message : e}`);
  }
}

function now0() {
  return Date.now();
}

// 双方各执一词时的用时仲裁阈值
const SELF_WIN_TIE_MS = 16;

// 单方自报胜利时的等待窗口
//
// 对手可能只是比我们晚几秒才上报。旧实现先到先得, 先写者直接定胜负,
// 后到者只能按"已结算"接受败方扣分 —— 这就是"快了一秒却判负"的全部原因。
// 现在改为: 窗口内等对手也报上来, 双方数据齐了再合并仲裁。
const SELF_WIN_COOLDOWN_MS = 60000;

// 两份"各执一词"的上报之间的用时仲裁
//
// 输入是双方各自的自我主张:
//   { finished, durationMs, progress }
//
// 注意这不是抛硬币: 双方都自报赢时, 我们同时拥有两个独立的完赛用时,
// 判据强度与"双端共识"等价, 只是结论相反所以需要额外一次比较。
//
// 返回 { winnerId } 或 { winnerId: null, voidReason }
function arbitrateSelfWinConflict(reporterId, opponentId, mine, theirs) {
  // 有效用时 = 声称完赛且真的带了一个正数用时
  const mineTimed = mine.finished && mine.durationMs > 0;
  const theirsTimed = theirs.finished && theirs.durationMs > 0;

  // 双方都有有效用时: 比用时, 这是唯一真正可信的判据
  if (mineTimed && theirsTimed) {
    const gap = mine.durationMs - theirs.durationMs;
    if (Math.abs(gap) <= SELF_WIN_TIE_MS) {
      return {
        winnerId: null,
        voidReason: `self_win_time_tie(${mine.durationMs}~${theirs.durationMs})`,
      };
    }
    return {
      winnerId: gap < 0 ? reporterId : opponentId,
      reason: `self_win_time(${mine.durationMs}vs${theirs.durationMs})`,
    };
  }

  // 只有一方带有效用时: 该方胜. 另一方无法被比较, 不能凭"更快"拿走胜利
  if (mineTimed !== theirsTimed) {
    return {
      winnerId: mineTimed ? reporterId : opponentId,
      reason: "self_win_time_only",
    };
  }

  // 双方都没有有效用时: 退到"谁声称完赛", 完赛方胜
  // 另一方是在用"对手退赛/阵亡"判赢, 那种主张在有人真的登顶时必须让位
  if (mine.finished !== theirs.finished) {
    return {
      winnerId: mine.finished ? reporterId : opponentId,
      reason: "self_win_finish_only",
    };
  }

  // 双方都没完赛: 退到进度比较, 差在千分之一以内视为无法分辨
  const gap = mine.progress - theirs.progress;
  if (Math.abs(gap) <= 0.001) {
    return {
      winnerId: null,
      voidReason: `self_win_progress_tie(${mine.progress.toFixed(3)}~${theirs.progress.toFixed(3)})`,
    };
  }
  return {
    winnerId: gap > 0 ? reporterId : opponentId,
    reason: `self_win_progress(${mine.progress.toFixed(3)}vs${theirs.progress.toFixed(3)})`,
  };
}

// 结算应答统一附上权威档案快照 (分数 + 胜负统计)
async function respWithSnapshot(env, steamId, payload, code = 200) {
  let profile = null;
  try {
    profile = await playerSnapshot(env.DB, steamId);
  } catch (e) {
    console.warn(`[report] 读取权威档案快照失败 steamId=${steamId}: ${e && e.message ? e.message : e}`);
  }
  // 快照里的 elo 与应答里的 elo 同源, 但应答体是权威结果, 以它为准
  if (profile && typeof payload.elo === "number" && payload.elo > 0) {
    profile.elo = payload.elo;
  }
  return jsonResp(profile ? Object.assign({}, payload, { profile }) : payload, code);
}

// 作废落库后的权威回读应答:
// recordVoidSettlement 使用 INSERT OR IGNORE, 若并发中的正常结算抢先落库,
// 必须按实际已提交的行返回 already_settled + 真实 delta, 绝不能误报 settled_void 让客户端丢弃补传
async function replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, fallbackMethod, extra = {}) {
  const committed = await env.DB.prepare("SELECT * FROM settled_matches WHERE match_key = ?").bind(key).first();
  const rowIsVoid = !committed || !!committed.is_void;
  const p = await getOrCreatePlayer(env.DB, reporterId, reporterName, reporterSeedElo);
  const rowIsWinner = !!committed && reporterId === committed.winner_steam_id;
  return respWithSnapshot(
    env,
    reporterId,
    Object.assign(
      {
        ok: true,
        status: rowIsVoid ? "settled_void" : "already_settled",
        verifyMethod: committed ? committed.verify_method : fallbackMethod,
        isVoid: rowIsVoid,
        elo: p.elo,
        delta: rowIsVoid ? 0 : rowIsWinner ? committed.winner_delta : committed.loser_delta,
      },
      extra,
    ),
    200,
  );
}

// 最佳努力审计留痕: 审计写入失败绝不能阻断权威结算结果返回
async function tryWriteAudit(env, action, payloadObj, note, now) {
  try {
    await env.DB.prepare(`INSERT INTO admin_audit (action, payload, note, created_at) VALUES (?, ?, ?, ?)`)
      .bind(action, JSON.stringify(payloadObj), note, now)
      .run();
  } catch (e) {
    console.warn(`[report] 写入审计日志失败 action=${action}: ${e && e.message ? e.message : e}`);
  }
}

// 后到上报者的分段补写 (支持本人实报覆盖对手观测兜底, 也允许用对手观测兜底填补空缺;
// 使用 version 乐观锁重试, 避免双方并发补写时后写覆盖前写)
async function mergeLateSplits(env, key, settledRow, reporterId, mySplitsJson, myObservedOppSplitsJson, now) {
  if (
    (!mySplitsJson || String(mySplitsJson).length <= 2) &&
    (!myObservedOppSplitsJson || String(myObservedOppSplitsJson).length <= 2)
  ) {
    return;
  }
  const iAmWinner = settledRow.winner_steam_id === reporterId;
  const iAmLoser = settledRow.loser_steam_id === reporterId;
  // 既不是胜者也不是败者: 不属于这一局, 不写
  if (!iAmWinner && !iAmLoser) return;

  const incomingWinner = iAmWinner ? mySplitsJson : myObservedOppSplitsJson;
  const incomingLoser = iAmLoser ? mySplitsJson : myObservedOppSplitsJson;
  try {
    for (let attempt = 0; attempt < 4; attempt++) {
      const existing = await env.DB.prepare(
        "SELECT winner_splits, loser_splits, version FROM match_splits WHERE match_key = ?",
      )
        .bind(key)
        .first();

      if (!existing) {
        const initWinner = pickBetterSplits("", incomingWinner) || "[]";
        const initLoser = pickBetterSplits("", incomingLoser) || "[]";
        const ins = await env.DB.prepare(
          `INSERT OR IGNORE INTO match_splits (match_key, winner_splits, loser_splits, version, updated_at)
           VALUES (?, ?, ?, 1, ?)`,
        )
          .bind(key, initWinner, initLoser, now)
          .run();
        if (ins && ins.meta && ins.meta.changes > 0) {
          return;
        }
        // 并发请求抢先插入: 下一轮读取最新行再合并
        continue;
      }

      const curWinner = String(existing.winner_splits || "");
      const curLoser = String(existing.loser_splits || "");
      const curVersion = Number(existing.version || 0);
      const nextWinner = pickBetterSplits(curWinner, incomingWinner) || "[]";
      const nextLoser = pickBetterSplits(curLoser, incomingLoser) || "[]";

      if (nextWinner === (curWinner || "[]") && nextLoser === (curLoser || "[]")) {
        return;
      }

      const upd = await env.DB.prepare(
        `UPDATE match_splits
            SET winner_splits = ?,
                loser_splits = ?,
                version = version + 1,
                updated_at = ?
          WHERE match_key = ? AND version = ?`,
      )
        .bind(nextWinner, nextLoser, now, key, curVersion)
        .run();
      if (upd && upd.meta && upd.meta.changes > 0) {
        return;
      }
      // 并发请求已推进 version: 重新读取最新行合并
    }
  } catch (e) {
    // 补写分段失败不影响结算应答
    console.warn(`[report] 补写后到者分段失败 key=${key}: ${e && e.message ? e.message : e}`);
  }
}

// 攀爬曲线落库: 与分段同口径, "更完整的覆盖更短的", 带条件乐观锁重试防止并发覆写, 写入失败绝不影响结算
async function upsertMatchCurves(
  env,
  key,
  incomingWinnerJson,
  incomingLoserJson,
  now,
  incomingWinnerEventsJson = "",
  incomingLoserEventsJson = "",
  incomingWinnerAffJson = "",
  incomingLoserAffJson = "",
) {
  if (
    !incomingWinnerJson &&
    !incomingLoserJson &&
    !incomingWinnerEventsJson &&
    !incomingLoserEventsJson &&
    !incomingWinnerAffJson &&
    !incomingLoserAffJson
  ) {
    return;
  }
  try {
    for (let attempt = 0; attempt < 4; attempt++) {
      const existing = await env.DB.prepare(
        "SELECT winner_curve, loser_curve, winner_events, loser_events, winner_aff_stats, loser_aff_stats FROM match_curves WHERE match_key = ?",
      )
        .bind(key)
        .first();

      if (!existing) {
        const initWinner = pickBetterCurve("", incomingWinnerJson);
        const initLoser = pickBetterCurve("", incomingLoserJson);
        const initWEv = pickBetterCurveEvents("", incomingWinnerEventsJson);
        const initLEv = pickBetterCurveEvents("", incomingLoserEventsJson);
        const initWAff = pickBetterAffStats("", incomingWinnerAffJson);
        const initLAff = pickBetterAffStats("", incomingLoserAffJson);
        const ins = await env.DB.prepare(
          `INSERT OR IGNORE INTO match_curves (match_key, winner_curve, loser_curve, winner_events, loser_events, winner_aff_stats, loser_aff_stats, updated_at)
           VALUES (?, ?, ?, ?, ?, ?, ?, ?)`,
        )
          .bind(key, initWinner, initLoser, initWEv, initLEv, initWAff, initLAff, now)
          .run();
        if (ins && ins.meta && ins.meta.changes > 0) {
          return;
        }
        continue;
      }

      const curWinner = String(existing.winner_curve || "");
      const curLoser = String(existing.loser_curve || "");
      const curWEv = String(existing.winner_events || "");
      const curLEv = String(existing.loser_events || "");
      const curWAff = String(existing.winner_aff_stats || "");
      const curLAff = String(existing.loser_aff_stats || "");
      const nextWinner = pickBetterCurve(curWinner, incomingWinnerJson);
      const nextLoser = pickBetterCurve(curLoser, incomingLoserJson);
      const nextWEv = pickBetterCurveEvents(curWEv, incomingWinnerEventsJson);
      const nextLEv = pickBetterCurveEvents(curLEv, incomingLoserEventsJson);
      const nextWAff = pickBetterAffStats(curWAff, incomingWinnerAffJson);
      const nextLAff = pickBetterAffStats(curLAff, incomingLoserAffJson);
      if (
        nextWinner === curWinner &&
        nextLoser === curLoser &&
        nextWEv === curWEv &&
        nextLEv === curLEv &&
        nextWAff === curWAff &&
        nextLAff === curLAff
      ) {
        return;
      }

      const upd = await env.DB.prepare(
        `UPDATE match_curves
            SET winner_curve = ?,
                loser_curve = ?,
                winner_events = ?,
                loser_events = ?,
                winner_aff_stats = ?,
                loser_aff_stats = ?,
                updated_at = ?
          WHERE match_key = ?
            AND COALESCE(winner_curve, '') = ?
            AND COALESCE(loser_curve, '') = ?
            AND COALESCE(winner_events, '') = ?
            AND COALESCE(loser_events, '') = ?
            AND COALESCE(winner_aff_stats, '') = ?
            AND COALESCE(loser_aff_stats, '') = ?`,
      )
        .bind(
          nextWinner,
          nextLoser,
          nextWEv,
          nextLEv,
          nextWAff,
          nextLAff,
          now,
          key,
          curWinner,
          curLoser,
          curWEv,
          curLEv,
          curWAff,
          curLAff,
        )
        .run();
      if (upd && upd.meta && upd.meta.changes > 0) {
        return;
      }
    }
  } catch (e) {
    console.warn(`[report] 攀爬曲线落库失败 key=${key}: ${e && e.message ? e.message : e}`);
  }
}

// 后到上报者的曲线/事件/异常统计补写 (本人实报优先于对手观测兜底)
async function mergeLateCurves(
  env,
  key,
  settledRow,
  reporterId,
  myCurveJson,
  myObservedOppCurveJson,
  now,
  myEventsJson = "",
  myObservedOppEventsJson = "",
  myAffJson = "",
  myObservedOppAffJson = "",
) {
  if (
    !myCurveJson &&
    !myObservedOppCurveJson &&
    !myEventsJson &&
    !myObservedOppEventsJson &&
    !myAffJson &&
    !myObservedOppAffJson
  ) {
    return;
  }
  const iAmWinner = settledRow.winner_steam_id === reporterId;
  const iAmLoser = settledRow.loser_steam_id === reporterId;
  if (!iAmWinner && !iAmLoser) return;
  await upsertMatchCurves(
    env,
    key,
    iAmWinner ? myCurveJson : myObservedOppCurveJson,
    iAmLoser ? myCurveJson : myObservedOppCurveJson,
    now,
    iAmWinner ? myEventsJson : myObservedOppEventsJson,
    iAmLoser ? myEventsJson : myObservedOppEventsJson,
    iAmWinner ? myAffJson : myObservedOppAffJson,
    iAmLoser ? myAffJson : myObservedOppAffJson,
  );
}

// 后到上报者的赛局元数据补写 (宝石类型 / 群系代码 / 锚点链权重 / 败方精确结束原因)
// 按列原子基于数据库当前值条件合并, 防止并发迟到请求用陈旧 settledRow 快照覆盖彼此刚写入的字段
async function mergeLateMatchMeta(
  env,
  key,
  settledRow,
  reporterId,
  seedType,
  biomeCode,
  endReason,
  segmentWeightsJson,
) {
  if (!settledRow || settledRow.is_void) return;
  const isParticipant = settledRow.winner_steam_id === reporterId || settledRow.loser_steam_id === reporterId;
  if (!isParticipant) return;

  const incomingSeedType = seedType >= 0 ? seedType : -1;
  const incomingBiome = biomeCode || "";
  const incomingWeights = segmentWeightsJson || "";
  const incomingReason = endReason || "";
  const iAmLoser = settledRow.loser_steam_id === reporterId;
  const winnerFinished = Number(settledRow.winner_progress) >= 0.999 && Number(settledRow.duration_ms) > 0;

  // 若本次上报不含任何可补写信息且非登顶原因校准, 直接跳过数据库写入
  if (incomingSeedType < 0 && !incomingBiome && !incomingWeights && !incomingReason && !winnerFinished) {
    return;
  }

  const loserOverrideReason = !winnerFinished && iAmLoser && incomingReason && incomingReason !== "summit" ? 1 : 0;
  const targetReason = winnerFinished ? "summit" : incomingReason;

  try {
    await env.DB.prepare(
      `UPDATE settled_matches
          SET seed_type = CASE
                WHEN seed_type >= 0 THEN seed_type
                WHEN ? >= 0 THEN ?
                ELSE seed_type
              END,
              biome_code = CASE
                WHEN COALESCE(biome_code, '') != '' THEN biome_code
                WHEN ? != '' THEN ?
                ELSE biome_code
              END,
              segment_weights = CASE
                WHEN COALESCE(segment_weights, '') != '' THEN segment_weights
                WHEN ? != '' THEN ?
                ELSE segment_weights
              END,
              end_reason = CASE
                WHEN ? = 1 THEN 'summit'
                WHEN ? = 1 AND COALESCE(end_reason, '') != 'summit' THEN ?
                WHEN COALESCE(end_reason, '') = '' AND ? != '' THEN ?
                ELSE end_reason
              END
        WHERE match_key = ? AND is_void = 0`,
    )
      .bind(
        incomingSeedType,
        incomingSeedType,
        incomingBiome,
        incomingBiome,
        incomingWeights,
        incomingWeights,
        winnerFinished ? 1 : 0,
        loserOverrideReason,
        targetReason,
        targetReason,
        targetReason,
        key,
      )
      .run();
  } catch (e) {
    console.warn(`[report] 补写后到者赛局元数据失败 key=${key}: ${e && e.message ? e.message : e}`);
  }
}

export async function handleMatchReport(body, env) {
  const inviteCode = String(body.inviteCode || "")
    .trim()
    .toUpperCase();
  const reporterId = String(body.reporterSteamId || "").trim();
  const opponentId = String(body.opponentSteamId || "").trim();
  const reporterName = sanitizePlayerName(body.reporterName, "Player");
  const opponentName = sanitizePlayerName(body.opponentName, "Opponent");
  const reporterSeedElo = clampSeedElo(body.reporterSeedElo);
  const opponentSeedElo = clampSeedElo(body.opponentSeedElo);
  const winnerId = String(body.winnerSteamId || "").trim();
  const seed = parseInt(body.seed || "0", 10);
  const levelIndex = parseInt(body.levelIndex || "0", 10);
  const ascent = Math.max(-1, Math.min(8, parseInt(body.ascent || "0", 10) || 0));
  const format = Math.max(0, Math.min(2, parseInt(body.format || "0", 10) || 0));
  const playstyle = Math.max(0, Math.min(2, parseInt(body.playstyle || "0", 10) || 0));
  const route = Math.max(0, Math.min(11, parseInt(body.route || "0", 10) || 0));
  // 本局宝石类型 (0 黄 / 1 蓝 / 2 红 / 3 绿, -1 未知); 仅统计展示用, 不参与签名
  const seedType = Math.max(-1, Math.min(3, parseMaybeInt(body.seedType, -1)));
  // 本局群系路线代码 / 精确结束原因 / 真实锚点链各段代价权值 (仅展示与进度渲染用, 不参与签名)
  const biomeCode = sanitizeBiomeCode(body.biomeCode);
  const endReason = sanitizeEndReason(body.endReason);
  const segmentWeightsJson = sanitizeSegmentWeightsJson(body.segmentWeights);
  const durationMs = parseInt(body.durationMs || "0", 10);
  const signature = String(body.signature || "")
    .trim()
    .toLowerCase();
  const isVoid = body.isVoid === true || body.isVoid === 1 || body.isVoid === "1";
  const voidReason = String(body.voidReason || "")
    .trim()
    .slice(0, 64);

  const reporterProgress = clamp01(body.reporterProgress);
  const opponentProgress = clamp01(body.opponentProgress);
  // 强制天底局: 双方是否进入过天底 (不参与签名, 仅参与进度补偿)
  const reporterEnteredNadir =
    body.reporterEnteredNadir === true || body.reporterEnteredNadir === 1 || body.reporterEnteredNadir === "1";
  const opponentEnteredNadir =
    body.opponentEnteredNadir === true || body.opponentEnteredNadir === 1 || body.opponentEnteredNadir === "1";

  // 分段战报 (可选): mySplits 为本人实报, oppSplits 为赛中观测到的对手分段兜底
  // 服务端只做长度与元素类型钳制, 不参与签名 —— 分段不影响 ELO, 伪造没有收益
  const mySplitsJson = sanitizeSplitsJson(body.mySplits, { fromPeer: false });
  const myObservedOppSplitsJson = sanitizeSplitsJson(body.oppSplits, { fromPeer: true });
  // 攀爬曲线 (可选): myCurve 为本人实报, oppCurve 为赛中观测到的对手曲线兜底; 同样不参与签名
  const myCurveJson = sanitizeCurveJson(body.myCurve);
  const myObservedOppCurveJson = sanitizeCurveJson(body.oppCurve);
  const myEventsJson = sanitizeCurveEventsJson(body.myEvents);
  const myObservedOppEventsJson = sanitizeCurveEventsJson(body.oppEvents);
  const myAffStatsJson = sanitizeAffStatsJson(body.myAffStats, { fromPeer: false });
  const myObservedOppAffStatsJson = sanitizeAffStatsJson(body.oppAffStats, { fromPeer: true });

  // RANKED 完整性摘要 (可选, 不参与签名)
  // 可疑结论由云端独立重算, 不采信客户端自报的 suspicious/blocking
  const integrity = evaluateIntegrity(body.integrity);

  if (!inviteCode || !isValidSteamId(reporterId) || !isValidSteamId(opponentId) || reporterId === opponentId) {
    return jsonResp({ ok: false, error: "Invalid match parameters" }, 400);
  }
  // seed 是 match_key 的组成部分, 缺了它整局指纹就失效, 也会让上游种子校验被跳过
  if (!Number.isFinite(seed) || seed <= 0) {
    return jsonResp({ ok: false, error: "Invalid match parameters" }, 400);
  }
  // 非作废局必须给出胜者, 且胜者只能是这一局的两个参与者
  if (!isVoid && !winnerId) {
    return jsonResp({ ok: false, error: "Invalid match parameters" }, 400);
  }
  if (!isVoid && winnerId !== reporterId && winnerId !== opponentId) {
    return jsonResp({ ok: false, error: "Invalid match parameters" }, 400);
  }

  // 签名校验 (含双方种子分/玩法与作废标记, 防止篡改)
  // 字段顺序必须与 src/Ladder/CloudLadderClient.cs 的 rawSigStr 完全一致
  const rawSigStr = `${inviteCode}|${reporterId}|${opponentId}|${winnerId}|${seed}|${ascent}|${format}|${playstyle}|${reporterSeedElo}|${opponentSeedElo}|${isVoid ? 1 : 0}|${SHARED_SALT}`;
  const expectedSig = await sha256Hex16(rawSigStr);
  if (signature !== expectedSig) {
    return jsonResp({ ok: false, error: "Signature verification failed" }, 403);
  }

  const key = matchKey(inviteCode, seed);

  // 完整性摘要落库早于所有"已结算"早返回
  await recordIntegrity(env, key, reporterId, integrity, now0());

  // 已结算过 (含 void) 直接回放结果, 避免"再来一局"复用房间号时重复加减分
  const existingSettled = await env.DB.prepare("SELECT * FROM settled_matches WHERE match_key = ?").bind(key).first();

  if (existingSettled) {
    await mergeLateSplits(env, key, existingSettled, reporterId, mySplitsJson, myObservedOppSplitsJson, now0());
    await mergeLateCurves(
      env,
      key,
      existingSettled,
      reporterId,
      myCurveJson,
      myObservedOppCurveJson,
      now0(),
      myEventsJson,
      myObservedOppEventsJson,
      myAffStatsJson,
      myObservedOppAffStatsJson,
    );
    await mergeLateMatchMeta(env, key, existingSettled, reporterId, seedType, biomeCode, endReason, segmentWeightsJson);

    // 后到上报补正胜者进度与用时:
    //   - 先到者是败方时, 落库的 winner_progress 可能来自败方赛中观测 (常停在 0.99x)
    //   - 胜方本人迟到上报自报登顶 (>=0.999) 时, 把进度补回 0.999+ 并补上完赛用时
    const settledDuration = Number(existingSettled.duration_ms) || 0;
    const settledWinProgress = Number(existingSettled.winner_progress) || 0;
    const reporterIsWinner =
      !!winnerId && winnerId === existingSettled.winner_steam_id && reporterId === existingSettled.winner_steam_id;
    const healedProgress = reporterIsWinner && reporterProgress >= 0.999 && settledWinProgress < 0.999;
    const nextWinProgress = healedProgress ? Math.max(settledWinProgress, reporterProgress) : settledWinProgress;
    const canBackfillDuration =
      durationMs > 0 &&
      settledDuration <= 0 &&
      !!winnerId &&
      winnerId === existingSettled.winner_steam_id &&
      nextWinProgress >= 0.999;
    if (!existingSettled.is_void && (healedProgress || canBackfillDuration)) {
      try {
        const nowSummit = healedProgress ? "summit" : "";
        await env.DB.prepare(
          `UPDATE settled_matches
              SET winner_progress = CASE WHEN winner_progress < ? THEN ? ELSE winner_progress END,
                  duration_ms = CASE WHEN COALESCE(duration_ms, 0) <= 0 THEN ? ELSE duration_ms END,
                  end_reason = CASE WHEN ? <> '' THEN ? ELSE end_reason END
            WHERE match_key = ? AND is_void = 0`,
        )
          .bind(nextWinProgress, nextWinProgress, durationMs, nowSummit, nowSummit, key)
          .run();
      } catch (e) {
        console.warn(`[report] 补正后到神者胜者进度/用时失败 key=${key}: ${e && e.message ? e.message : e}`);
      }
    }

    // 迟到的漏洞证据: 本局已按正常胜负结算, 无法再自动作废
    // 这里不静默丢弃, 记进审计表供人工复核是否回溯改判
    if (integrity.blocking && !existingSettled.is_void) {
      console.warn(`[report] 迟到作废证据 key=${key} reason=${integrity.reason} reporter=${reporterId}`);
      await env.DB.prepare(`INSERT INTO admin_audit (action, payload, note, created_at) VALUES (?, ?, ?, ?)`)
        .bind(
          "late_exploit_evidence",
          JSON.stringify({
            key,
            inviteCode,
            seed,
            reporterId,
            reason: integrity.reason,
            verifyMethod: existingSettled.verify_method,
          }),
          "本局已正常结算, 但收到漏洞证据, 需人工复核是否回溯",
          now0(),
        )
        .run();
    }

    // 幂等冲突升级: 已落库的胜者与我这次的主张相反
    // 把冲突写进审计表并回给客户端 needsReview, 让线上能看见并人工复核
    // 不自动改判: 结算已完成, 回滚要重算后续所有局, 由 admin 显式执行
    const claimsOpposite = !existingSettled.is_void && !!winnerId && winnerId !== existingSettled.winner_steam_id;
    if (claimsOpposite) {
      console.warn(
        `[report] 结算冲突 key=${key} 库内胜者=${existingSettled.winner_steam_id} ` +
          `本次主张=${winnerId} reporter=${reporterId} method=${existingSettled.verify_method}`,
      );
      await env.DB.prepare(`INSERT INTO admin_audit (action, payload, note, created_at) VALUES (?, ?, ?, ?)`)
        .bind(
          "settlement_conflict",
          JSON.stringify({
            key,
            inviteCode,
            seed,
            reporterId,
            claimedWinner: winnerId,
            settledWinner: existingSettled.winner_steam_id,
            reporterDurationMs: durationMs,
            settledDurationMs: Number(existingSettled.duration_ms) || 0,
            verifyMethod: existingSettled.verify_method,
          }),
          "双方对胜负主张相反, 需人工复核是否回溯改判",
          now0(),
        )
        .run();
    }

    const p = await getOrCreatePlayer(env.DB, reporterId, reporterName, reporterSeedElo);
    const isWinner = reporterId === existingSettled.winner_steam_id;
    return respWithSnapshot(
      env,
      reporterId,
      {
        ok: true,
        status: "already_settled",
        verifyMethod: existingSettled.verify_method,
        isVoid: !!existingSettled.is_void,
        needsReview: claimsOpposite || (integrity.blocking && !existingSettled.is_void),
        elo: p.elo,
        delta: existingSettled.is_void ? 0 : isWinner ? existingSettled.winner_delta : existingSettled.loser_delta,
      },
      200,
    );
  }

  const now = Date.now();

  // 上报方档案先建: 签名已校验, 这一定是本人
  await getOrCreatePlayer(env.DB, reporterId, reporterName, reporterSeedElo);
  if (isVoid) {
    await getOrCreatePlayer(env.DB, opponentId, opponentName, opponentSeedElo);
  }

  // created_at 只在首次插入时写入, 重投一律不刷新
  await env.DB.prepare(
    `INSERT INTO match_reports
     (invite_code, reporter_steam_id, opponent_steam_id, reporter_name, opponent_name, winner_steam_id,
      seed, level_index, ascent, format, playstyle, route, seed_type, biome_code, end_reason, segment_weights,
      duration_ms, signature,
      reporter_progress, opponent_progress, reporter_entered_nadir, opponent_entered_nadir,
      reporter_splits, opponent_splits, reporter_curve, opponent_curve, reporter_events, opponent_events, reporter_aff_stats, opponent_aff_stats, is_void, created_at)
     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
     ON CONFLICT(invite_code, reporter_steam_id, seed) DO UPDATE SET
       opponent_steam_id = excluded.opponent_steam_id,
       reporter_name = excluded.reporter_name,
       opponent_name = excluded.opponent_name,
       winner_steam_id = excluded.winner_steam_id,
       level_index = excluded.level_index,
       ascent = excluded.ascent,
       format = excluded.format,
       playstyle = excluded.playstyle,
       route = excluded.route,
       seed_type = CASE WHEN excluded.seed_type >= 0 THEN excluded.seed_type ELSE match_reports.seed_type END,
       biome_code = CASE WHEN length(excluded.biome_code) > length(match_reports.biome_code)
                         THEN excluded.biome_code ELSE match_reports.biome_code END,
       end_reason = CASE WHEN excluded.end_reason <> '' THEN excluded.end_reason ELSE match_reports.end_reason END,
       segment_weights = CASE WHEN length(excluded.segment_weights) > length(match_reports.segment_weights)
                              THEN excluded.segment_weights ELSE match_reports.segment_weights END,
       duration_ms = excluded.duration_ms,
       signature = excluded.signature,
       reporter_progress = excluded.reporter_progress,
       opponent_progress = excluded.opponent_progress,
       reporter_entered_nadir = excluded.reporter_entered_nadir,
       opponent_entered_nadir = excluded.opponent_entered_nadir,
       reporter_splits = CASE WHEN length(excluded.reporter_splits) > length(match_reports.reporter_splits)
                              THEN excluded.reporter_splits ELSE match_reports.reporter_splits END,
       opponent_splits = CASE WHEN length(excluded.opponent_splits) > length(match_reports.opponent_splits)
                              THEN excluded.opponent_splits ELSE match_reports.opponent_splits END,
       reporter_curve = CASE WHEN length(excluded.reporter_curve) > length(match_reports.reporter_curve)
                             THEN excluded.reporter_curve ELSE match_reports.reporter_curve END,
       opponent_curve = CASE WHEN length(excluded.opponent_curve) > length(match_reports.opponent_curve)
                             THEN excluded.opponent_curve ELSE match_reports.opponent_curve END,
       reporter_events = CASE WHEN length(excluded.reporter_events) > length(match_reports.reporter_events)
                              THEN excluded.reporter_events ELSE match_reports.reporter_events END,
       opponent_events = CASE WHEN length(excluded.opponent_events) > length(match_reports.opponent_events)
                              THEN excluded.opponent_events ELSE match_reports.opponent_events END,
       reporter_aff_stats = CASE WHEN length(excluded.reporter_aff_stats) > length(match_reports.reporter_aff_stats)
                                 THEN excluded.reporter_aff_stats ELSE match_reports.reporter_aff_stats END,
       opponent_aff_stats = CASE WHEN length(excluded.opponent_aff_stats) > length(match_reports.opponent_aff_stats)
                                 THEN excluded.opponent_aff_stats ELSE match_reports.opponent_aff_stats END,
       is_void = excluded.is_void`,
  )
    .bind(
      inviteCode,
      reporterId,
      opponentId,
      reporterName,
      opponentName,
      winnerId || "",
      seed,
      levelIndex,
      ascent,
      format,
      playstyle,
      route,
      seedType,
      biomeCode,
      endReason,
      segmentWeightsJson,
      durationMs,
      signature,
      reporterProgress,
      opponentProgress,
      reporterEnteredNadir ? 1 : 0,
      opponentEnteredNadir ? 1 : 0,
      mySplitsJson || "",
      myObservedOppSplitsJson || "",
      myCurveJson || "",
      myObservedOppCurveJson || "",
      myEventsJson || "",
      myObservedOppEventsJson || "",
      myAffStatsJson || "",
      myObservedOppAffStatsJson || "",
      isVoid ? 1 : 0,
      now,
    )
    .run();

  // 战报落库带入了真实姓名时立即清掉占位名自愈负缓存, 让档案/历史立刻捞得到真名
  if (!isPlaceholderName(reporterName)) invalidateNameRepairCache(reporterId);
  if (!isPlaceholderName(opponentName)) invalidateNameRepairCache(opponentId);

  // 赛制对应的完赛时长物理下限 (在最终确定胜者用时 settledDurationMs 后再复核)
  const durFloorMs = format === 2 ? 60 * 1000 : 5 * 60 * 1000;

  // 拒绝结算通道: 只有 forceWin 这类"正常流程绝不可能出现"的证据才走到这里
  if (integrity.blocking) {
    console.warn(`[report] 拒绝结算 (完整性证据) key=${key} reason=${integrity.reason} reporter=${reporterId}`);
    await recordVoidSettlement(
      env.DB,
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
      "integrity_blocked:" + integrity.reason,
      playstyle,
      seedType,
      reporterEnteredNadir,
      opponentEnteredNadir,
    );
    return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, "integrity_blocked");
  }

  // 作废局优先: 只要有一方申报作废, 本局就按作废落库, 双方都不加减分。
  // 放在胜负验证之前, 是为了让"我这边检测到掉线"能抢在对手误判胜负之前生效。
  if (isVoid) {
    await recordVoidSettlement(
      env.DB,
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
      "client_void:" + (voidReason || "unknown"),
      playstyle,
      seedType,
      reporterEnteredNadir,
      opponentEnteredNadir,
    );
    return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, "client_void");
  }

  // 验证通道 A: 对手也上报了同一房间同一局, 且 winner 一致
  const oppReport = await env.DB.prepare(
    "SELECT * FROM match_reports WHERE invite_code = ? AND seed = ? AND reporter_steam_id = ?",
  )
    .bind(inviteCode, seed, opponentId)
    .first();

  let verifiedWinnerId = null;
  let verifyMethod = null;
  let winnerProgress = 0;
  let loserProgress = 0;
  let winnerEnteredNadir = false;
  let loserEnteredNadir = false;
  // 上游交叉验证未通过时的具体原因, 会随 pending 响应回给客户端
  let upstreamReason = "";
  // 落库用时必须是"胜者的完赛用时"
  let settledDurationMs = durationMs;
  // 双方分段: 自己的实报来自本次请求, 对手的实报来自对手上报行;
  // 若任意一方本人实报缺失, 用另一方赛中观测到的 oppSplits 兜底 (本人实报永远优先)
  let opponentSelfSplitsJson = "";
  let oppObservedMySplitsJson = "";
  if (oppReport && oppReport.reporter_steam_id === opponentId) {
    opponentSelfSplitsJson = sanitizeSplitsJson(oppReport.reporter_splits, { fromPeer: false });
    oppObservedMySplitsJson = sanitizeSplitsJson(oppReport.opponent_splits, { fromPeer: true });
  }
  const mergedMySplitsJson = pickBetterSplits(oppObservedMySplitsJson, mySplitsJson);
  const mergedOppSplitsJson = pickBetterSplits(myObservedOppSplitsJson, opponentSelfSplitsJson);
  // 攀爬曲线与分段同口径合并: 先到对手的上报行里既有它本人的曲线, 也有它观测到的我方曲线
  let opponentSelfCurveJson = "";
  let oppObservedMyCurveJson = "";
  let opponentSelfEventsJson = "";
  let oppObservedMyEventsJson = "";
  let opponentSelfAffJson = "";
  let oppObservedMyAffJson = "";
  if (oppReport && oppReport.reporter_steam_id === opponentId) {
    opponentSelfCurveJson = sanitizeCurveJson(oppReport.reporter_curve);
    oppObservedMyCurveJson = sanitizeCurveJson(oppReport.opponent_curve);
    opponentSelfEventsJson = sanitizeCurveEventsJson(oppReport.reporter_events);
    oppObservedMyEventsJson = sanitizeCurveEventsJson(oppReport.opponent_events);
    opponentSelfAffJson = sanitizeAffStatsJson(oppReport.reporter_aff_stats, { fromPeer: false });
    oppObservedMyAffJson = sanitizeAffStatsJson(oppReport.opponent_aff_stats, { fromPeer: true });
  }
  const mergedMyCurveJson = pickBetterCurve(oppObservedMyCurveJson, myCurveJson);
  const mergedOppCurveJson = pickBetterCurve(myObservedOppCurveJson, opponentSelfCurveJson);
  const mergedMyEventsJson = pickBetterCurveEvents(oppObservedMyEventsJson, myEventsJson);
  const mergedOppEventsJson = pickBetterCurveEvents(myObservedOppEventsJson, opponentSelfEventsJson);
  const mergedMyAffJson = pickBetterAffStats(oppObservedMyAffJson, myAffStatsJson);
  const mergedOppAffJson = pickBetterAffStats(myObservedOppAffStatsJson, opponentSelfAffJson);

  // 单次请求只拉取一次上游房态快照, 供身份闸 / 规则闸 / 胜负交叉验证复用,
  // 避免上游超时时串行卡死 3 次
  const upstreamState = await fetchRaceState(env, inviteCode);

  // 房间身份前置闸: 必须是 PCSR 计分排位房 (rated=true) 且赛制/天阶与房间魔数一致才允许结算
  const roomIdentity = checkPcsrRoomIdentityFromState(upstreamState);
  if (roomIdentity.available && !roomIdentity.isPcsr) {
    const rejectMethod = roomIdentity.reason || "not_pcsr_room";
    console.warn(
      `[report] 拒绝结算 (房间不是 PCSR 计分房) key=${key} room=${inviteCode} ` +
        `autoEndMs=${roomIdentity.autoEndMs} reason=${rejectMethod} reporter=${reporterId}`,
    );
    await recordVoidSettlement(
      env.DB,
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
      rejectMethod,
      playstyle,
      seedType,
      reporterEnteredNadir,
      opponentEnteredNadir,
    );
    return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, rejectMethod);
  }
  if (
    roomIdentity.available &&
    roomIdentity.isPcsr &&
    (roomIdentity.format !== format || roomIdentity.ascent !== ascent || roomIdentity.playstyle !== playstyle)
  ) {
    const mismatchReason = `room_ruleset_mismatch(room=${roomIdentity.format}/${roomIdentity.ascent}/${roomIdentity.playstyle},rep=${format}/${ascent}/${playstyle})`;
    console.warn(
      `[report] 拒绝结算 (上报赛制/天阶/玩法与房间魔数不符) key=${key} ${mismatchReason} reporter=${reporterId}`,
    );
    await recordVoidSettlement(
      env.DB,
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
      mismatchReason,
      playstyle,
      seedType,
      reporterEnteredNadir,
      opponentEnteredNadir,
    );
    return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, "room_ruleset_mismatch");
  }

  // 自定义规则前置闸: 必须在双端共识之前
  //
  // 双端共识通道不查上游, 两个作弊者都正常上报就能绕过一切验证
  // 规则状态只有上游服务端知道, 房主魔改客户端也改不掉, 所以这里无条件问一次
  // 上游不可达时放行 (available=false), 不能因为查不到就阻断全部结算
  const rulesCheck = checkRaceRulesFromState(upstreamState);
  if (rulesCheck.available && rulesCheck.dirty) {
    console.warn(`[report] 拒绝结算 (房间规则非原版) key=${key} reason=${rulesCheck.reason} reporter=${reporterId}`);
    await recordVoidSettlement(
      env.DB,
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
      "custom_rules_blocked:" + rulesCheck.reason,
      playstyle,
      seedType,
      reporterEnteredNadir,
      opponentEnteredNadir,
    );
    return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, "custom_rules_blocked");
  }

  // 前置互指校验 (早于所有胜负验证通道 A/B/C/D):
  //   1) 若对手已提交互指作废票, 绝不能被上游交叉验证或自报认负绕过
  //   2) 若双方互指且指向同一胜者但 format/ascent/playstyle/route 冲突, 无论谁先上报都拒绝单方结算
  if (oppReport && oppReport.opponent_steam_id === reporterId) {
    if (oppReport.is_void) {
      await recordVoidSettlement(
        env.DB,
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
        "opponent_reported_void",
        playstyle,
        seedType,
        reporterEnteredNadir,
        opponentEnteredNadir,
      );
      return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, "opponent_reported_void");
    }
    const sameWinner = !!winnerId && oppReport.winner_steam_id === winnerId;
    const rulesetConflict =
      Number(oppReport.format) !== format ||
      Number(oppReport.ascent) !== ascent ||
      Number(oppReport.playstyle || 0) !== playstyle ||
      Number(oppReport.route) !== route;
    if (sameWinner && rulesetConflict) {
      console.warn(
        `[report] 双方赛制参数冲突 key=${key} rep=${format}/${ascent}/${playstyle}/${route} ` +
          `opp=${oppReport.format}/${oppReport.ascent}/${oppReport.playstyle || 0}/${oppReport.route}`,
      );
      await tryWriteAudit(
        env,
        "report_ruleset_conflict",
        {
          key,
          inviteCode,
          seed,
          reporterId,
          opponentId,
          reporterRuleset: { format, ascent, playstyle, route },
          opponentRuleset: {
            format: Number(oppReport.format),
            ascent: Number(oppReport.ascent),
            playstyle: Number(oppReport.playstyle || 0),
            route: Number(oppReport.route),
          },
        },
        "双方上报的赛制/天阶/玩法/路线参数不一致, 已拒绝单方结算并作废",
        now,
      );
      await recordVoidSettlement(
        env.DB,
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
        "ruleset_mismatch",
        playstyle,
        seedType,
        reporterEnteredNadir,
        opponentEnteredNadir,
      );
      return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, "ruleset_mismatch", {
        needsReview: true,
      });
    }
  }

  // 共识要求双方报告互指, 且计分相关的赛制参数必须一致
  // seed/route 也必须一致
  const reciprocal =
    oppReport &&
    !oppReport.is_void &&
    oppReport.winner_steam_id === winnerId &&
    oppReport.opponent_steam_id === reporterId &&
    Number(oppReport.format) === format &&
    Number(oppReport.ascent) === ascent &&
    Number(oppReport.playstyle || 0) === playstyle &&
    Number(oppReport.route) === route &&
    Number(oppReport.seed) === seed;
  if (reciprocal) {
    verifiedWinnerId = winnerId;
    verifyMethod = "dual_client_consensus";
    // 双方进度各自取自本人实报, 对手观测只做缺失兜底
    const oppSelfProgress = clamp01(oppReport.reporter_progress);
    const oppObservedReporter = clamp01(oppReport.opponent_progress);
    const oppSelfNadir = !!oppReport.reporter_entered_nadir;
    if (winnerId === reporterId) {
      winnerProgress = pickOwnProgress(reporterProgress, oppObservedReporter);
      loserProgress = pickOwnProgress(oppSelfProgress, opponentProgress);
      winnerEnteredNadir = reporterEnteredNadir;
      loserEnteredNadir = oppSelfNadir;
      settledDurationMs = durationMs;
    } else {
      winnerProgress = pickOwnProgress(oppSelfProgress, opponentProgress);
      loserProgress = pickOwnProgress(reporterProgress, oppObservedReporter);
      winnerEnteredNadir = oppSelfNadir;
      loserEnteredNadir = reporterEnteredNadir;
      // 本上报方是败者: 用时取对手 (胜者) 那条上报的 durationMs
      settledDurationMs = Number(oppReport.duration_ms) || durationMs;
    }
  } else {
    // 验证通道 B: 向原版 RankedPeak 后端交叉验证
    // 首次没验过时不做"终局判决", 而是留一条可重投的 pending
    //
    // 该通道现在也会返回单方结算结论 (对手 removed / 从赛事中消失且本机已登顶),
    // 依据全部来自上游服务端快照, 客户端无法伪造。method 用来在库里区分来源,
    // 事后可以按 verify_method 筛出所有单方结算的局做人工抽查。
    const upstreamResult = verifyWithVanillaRaceState(upstreamState, inviteCode, reporterId, opponentId, seed);
    if (upstreamResult.verified && upstreamResult.winnerSteamId === winnerId) {
      verifiedWinnerId = winnerId;
      verifyMethod = upstreamResult.method || "vanilla_raceservice_cross_check";
      // 上报方可能是败方, 进度必须按"谁是胜者"来映射, 且优先取本人实报进度
      const oppSelfProgress = oppReport ? clamp01(oppReport.reporter_progress) : 0;
      const oppObservedReporter = oppReport ? clamp01(oppReport.opponent_progress) : 0;
      if (winnerId === reporterId) {
        winnerProgress = pickOwnProgress(reporterProgress, oppObservedReporter);
        loserProgress = pickOwnProgress(oppSelfProgress, opponentProgress);
        winnerEnteredNadir = reporterEnteredNadir;
        loserEnteredNadir = oppReport ? !!oppReport.reporter_entered_nadir : opponentEnteredNadir;
        settledDurationMs = durationMs;
      } else {
        winnerProgress = pickOwnProgress(oppSelfProgress, opponentProgress);
        loserProgress = pickOwnProgress(reporterProgress, oppObservedReporter);
        winnerEnteredNadir = oppReport ? !!oppReport.reporter_entered_nadir : opponentEnteredNadir;
        loserEnteredNadir = reporterEnteredNadir;
        // 有胜方上报行时优先取它的用时, 否则沿用本地上报
        settledDurationMs = Number(oppReport && oppReport.duration_ms) || durationMs;
      }
    } else if (upstreamResult && upstreamResult.reason) {
      // 把上游为什么没验过的原因回给客户端, 让线上日志能定位到具体环节
      upstreamReason = upstreamResult.reason;
    }
  }

  // 验证通道 C: 上报方自报失败
  //
  // winner 不是上报者本人, 意味着上报者主动认输、自愿扣分, 没有作弊动机
  if (!verifiedWinnerId && winnerId && winnerId === opponentId && reporterId !== winnerId) {
    verifiedWinnerId = winnerId;
    verifyMethod = "reporter_self_loss";
    // 上报方是败者: 胜方进度优先取胜方本人上报行, 缺失才用败方观测兜底
    const oppSelfProgress = oppReport ? clamp01(oppReport.reporter_progress) : 0;
    const oppObservedReporter = oppReport ? clamp01(oppReport.opponent_progress) : 0;
    winnerProgress = pickOwnProgress(oppSelfProgress, opponentProgress);
    loserProgress = pickOwnProgress(reporterProgress, oppObservedReporter);
    winnerEnteredNadir = oppReport ? !!oppReport.reporter_entered_nadir : opponentEnteredNadir;
    loserEnteredNadir = reporterEnteredNadir;
    // 败方上报的 durationMs 是已知的对手完赛用时; 若对手上报行已存在则优先取它
    settledDurationMs = Number(oppReport && oppReport.duration_ms) || durationMs;
  }

  // 验证通道 D: 上报方自报胜利
  //
  // 刻意排在 A/B/C 之后: 能让双端共识或上游核验兜住的, 一律走前面三条
  //
  // 现在分三种情况:
  //   1) 对手也自报胜利 -> 手上已有一对独立完赛用时, 直接仲裁, 强度等同双端共识
  //   2) 对手还没上报   -> 冷却窗口内先 pending, 给对手那一票到达的机会
  //   3) 其余           -> 按单方结算, 并在 verify_method 留痕
  if (!verifiedWinnerId && winnerId && winnerId === reporterId) {
    const oppClaimsWin =
      !!oppReport &&
      !oppReport.is_void &&
      oppReport.reporter_steam_id === opponentId &&
      oppReport.winner_steam_id === opponentId;

    if (oppClaimsWin) {
      const oppProgress = Number(oppReport.reporter_progress) || 0;
      const oppEnteredNadir = !!oppReport.reporter_entered_nadir;
      const verdict = arbitrateSelfWinConflict(
        reporterId,
        opponentId,
        { finished: reporterProgress >= 0.999, durationMs, progress: reporterProgress },
        {
          finished: oppProgress >= 0.999,
          durationMs: Number(oppReport.duration_ms) || 0,
          progress: oppProgress,
        },
      );
      console.log(
        `[report] 双方各执一词 key=${key} 仲裁=${verdict.winnerId || "void"} ` +
          `reason=${verdict.reason || verdict.voidReason}`,
      );

      if (!verdict.winnerId) {
        // 用时/进度确实落在无法分辨的精度内: 作废, 双方都不计分
        await recordVoidSettlement(
          env.DB,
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
          verdict.voidReason,
          playstyle,
          seedType,
          reporterEnteredNadir,
          opponentEnteredNadir,
        );
        return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, "self_win_unresolvable");
      }

      // 仲裁出唯一胜者: 进度与用时按"谁是胜者"重新映射
      verifiedWinnerId = verdict.winnerId;
      verifyMethod = verdict.reason;
      const oppSelfProgress = clamp01(oppProgress);
      const oppObservedReporter = clamp01(oppReport.opponent_progress);
      if (verifiedWinnerId === reporterId) {
        winnerProgress = pickOwnProgress(reporterProgress, oppObservedReporter);
        loserProgress = pickOwnProgress(oppSelfProgress, opponentProgress);
        winnerEnteredNadir = reporterEnteredNadir;
        loserEnteredNadir = oppEnteredNadir;
        settledDurationMs = durationMs;
      } else {
        winnerProgress = pickOwnProgress(oppSelfProgress, opponentProgress);
        loserProgress = pickOwnProgress(reporterProgress, oppObservedReporter);
        winnerEnteredNadir = oppEnteredNadir;
        loserEnteredNadir = reporterEnteredNadir;
        settledDurationMs = Number(oppReport.duration_ms) || 0;
      }
    } else if (!oppReport) {
      // 对手那一票还没到: 冷却窗口内不结算
      const mine = await env.DB.prepare(
        "SELECT created_at FROM match_reports WHERE invite_code = ? AND seed = ? AND reporter_steam_id = ?",
      )
        .bind(inviteCode, seed, reporterId)
        .first();
      const firstAt = Number(mine && mine.created_at) || now;
      const waited = now - firstAt;
      if (waited < SELF_WIN_COOLDOWN_MS) {
        return jsonResp(
          {
            ok: true,
            status: "pending_opponent_or_upstream",
            retryAfterMs: 45000,
            upstreamReason: upstreamReason || "",
            message:
              "Report recorded. Waiting for opponent report " +
              `(${Math.floor(waited / 1000)}s / ${SELF_WIN_COOLDOWN_MS / 1000}s).`,
          },
          200,
        );
      }
      verifiedWinnerId = winnerId;
      verifyMethod = "reporter_self_win_unverified";
      winnerProgress = reporterProgress;
      loserProgress = opponentProgress;
      winnerEnteredNadir = reporterEnteredNadir;
      loserEnteredNadir = opponentEnteredNadir;
      settledDurationMs = durationMs;
    } else {
      // 对手上报指向第三人或无明确胜者: 同样必须受冷却窗口约束, 不可立即单方判胜
      const mine = await env.DB.prepare(
        "SELECT created_at FROM match_reports WHERE invite_code = ? AND seed = ? AND reporter_steam_id = ?",
      )
        .bind(inviteCode, seed, reporterId)
        .first();
      const firstAt = Number(mine && mine.created_at) || now;
      const waited = now - firstAt;
      if (waited < SELF_WIN_COOLDOWN_MS) {
        return jsonResp(
          {
            ok: true,
            status: "pending_opponent_or_upstream",
            retryAfterMs: 45000,
            upstreamReason: upstreamReason || "",
            message:
              "Report recorded. Waiting for opponent report reconciliation " +
              `(${Math.floor(waited / 1000)}s / ${SELF_WIN_COOLDOWN_MS / 1000}s).`,
          },
          200,
        );
      }
      verifiedWinnerId = winnerId;
      verifyMethod = "reporter_self_win_unverified";
      winnerProgress = pickOwnProgress(reporterProgress, clamp01(oppReport.opponent_progress));
      loserProgress = pickOwnProgress(oppReport.reporter_progress, opponentProgress);
      winnerEnteredNadir = reporterEnteredNadir;
      loserEnteredNadir = opponentEnteredNadir;
      settledDurationMs = durationMs;
    }
  }

  if (!verifiedWinnerId) {
    // retryAfterMs: 客户端补传队列据此安排下次重投
    return jsonResp(
      {
        ok: true,
        status: "pending_opponent_or_upstream",
        retryAfterMs: 45000,
        upstreamReason: upstreamReason || "",
        message: "Report recorded. Waiting for opponent report or upstream confirmation.",
      },
      200,
    );
  }

  const loserId = verifiedWinnerId === reporterId ? opponentId : reporterId;
  const winnerName = verifiedWinnerId === reporterId ? reporterName : opponentName;
  const loserName = verifiedWinnerId === reporterId ? opponentName : reporterName;
  const winnerSeedElo = verifiedWinnerId === reporterId ? reporterSeedElo : opponentSeedElo;
  const loserSeedElo = verifiedWinnerId === reporterId ? opponentSeedElo : reporterSeedElo;

  // 上报方是胜者就把已合并的己方分段填进 winner_splits, 对手分段填进 loser_splits (反过来亦然)
  // 无论单方结算还是双端共识, 本人实报优先、缺失时自动由对手观测分段兜底
  const winnerSplitsJson = verifiedWinnerId === reporterId ? mergedMySplitsJson : mergedOppSplitsJson;
  const loserSplitsJson = verifiedWinnerId === reporterId ? mergedOppSplitsJson : mergedMySplitsJson;
  const winnerCurveJson = verifiedWinnerId === reporterId ? mergedMyCurveJson : mergedOppCurveJson;
  const loserCurveJson = verifiedWinnerId === reporterId ? mergedOppCurveJson : mergedMyCurveJson;
  const winnerEventsJson = verifiedWinnerId === reporterId ? mergedMyEventsJson : mergedOppEventsJson;
  const loserEventsJson = verifiedWinnerId === reporterId ? mergedOppEventsJson : mergedMyEventsJson;
  const winnerAffJson = verifiedWinnerId === reporterId ? mergedMyAffJson : mergedOppAffJson;
  const loserAffJson = verifiedWinnerId === reporterId ? mergedOppAffJson : mergedMyAffJson;

  // duration_ms 语义收紧: 只记录"胜者真的登顶完赛"的用时
  const winnerFinished = Number(winnerProgress) >= 0.999;
  if (!winnerFinished) {
    console.log(`[PeakCSR] 胜者未登顶完赛, 丢弃 duration_ms=${settledDurationMs} room=${inviteCode}`);
    settledDurationMs = 0;
  }

  // 用时不可能直接拒绝结算
  //
  // 判定口径与客户端 PB 台账一致:
  //   冲刺 (format 2): 60 秒起算
  //   其余 (全山 / 天阶): 5 分钟起算
  // 只有"声称完赛"的上报才受 duration 门槛约束; 未完赛的上报 durationMs 本来就是 0
  const winnerClaimsFinish = winnerFinished && settledDurationMs > 0;
  const durationImpossible = settledDurationMs > 0 && settledDurationMs < durFloorMs;
  if (winnerClaimsFinish && durationImpossible) {
    console.warn(
      `[report] 拒绝结算 (完赛用时低于物理下限) key=${key} duration=${settledDurationMs}ms ` +
        `floor=${durFloorMs}ms format=${format} room=${inviteCode} reporter=${reporterId}`,
    );
    await recordVoidSettlement(
      env.DB,
      key,
      inviteCode,
      seed,
      reporterId,
      opponentId,
      levelIndex,
      ascent,
      format,
      route,
      settledDurationMs,
      reporterProgress,
      opponentProgress,
      now,
      `duration_impossible:${settledDurationMs}<${durFloorMs}`,
      playstyle,
      seedType,
      reporterEnteredNadir,
      opponentEnteredNadir,
    );
    return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, "duration_impossible");
  }

  // 合并双方赛局元数据 (宝石类型 / 群系代码 / 锚点链权值 / 精确结束原因)
  const oppSeedType =
    oppReport && oppReport.seed_type !== undefined && oppReport.seed_type !== null ? Number(oppReport.seed_type) : -1;
  const settledSeedType = seedType >= 0 ? seedType : oppSeedType >= 0 ? oppSeedType : -1;
  const oppBiomeCode = oppReport ? sanitizeBiomeCode(oppReport.biome_code) : "";
  const oppEndReason = oppReport ? sanitizeEndReason(oppReport.end_reason) : "";
  const oppSegmentWeightsJson = oppReport ? sanitizeSegmentWeightsJson(oppReport.segment_weights) : "";
  const settledBiomeCode = biomeCode.length >= oppBiomeCode.length ? biomeCode : oppBiomeCode;
  const settledSegmentWeights =
    segmentWeightsJson.length >= oppSegmentWeightsJson.length ? segmentWeightsJson : oppSegmentWeightsJson;
  const winnerReason = verifiedWinnerId === reporterId ? endReason : oppEndReason;
  const loserReason = verifiedWinnerId === reporterId ? oppEndReason : endReason;
  const settledEndReason = pickBetterEndReason({
    winnerFinished: winnerFinished && settledDurationMs > 0,
    winnerReason,
    loserReason,
  });

  // 其余可疑信号只追加标记, 不拒绝结算
  if (integrity.flagged) {
    verifyMethod = `${verifyMethod}:flagged_integrity`;
  }

  let settlement;
  try {
    settlement = await settleEloOnDb(
      env.DB,
      key,
      inviteCode,
      seed,
      verifiedWinnerId,
      winnerName,
      winnerSeedElo,
      loserId,
      loserName,
      loserSeedElo,
      levelIndex,
      ascent,
      format,
      route,
      settledDurationMs,
      winnerProgress,
      loserProgress,
      verifyMethod,
      now,
      winnerSplitsJson,
      loserSplitsJson,
      playstyle,
      settledSeedType,
      winnerEnteredNadir,
      loserEnteredNadir,
      {
        biomeCode: settledBiomeCode,
        endReason: settledEndReason,
        segmentWeights: settledSegmentWeights,
      },
    );
  } catch (err) {
    // 并发上报撞在同一 match_key: 唯一键会让整批回滚 (见 settlement.js),
    // 这里回放已落库的那次结算, 保证双方都拿到同一份权威分数
    const settled = await env.DB.prepare("SELECT * FROM settled_matches WHERE match_key = ?").bind(key).first();
    if (!settled) throw err;
    await mergeLateSplits(env, key, settled, reporterId, mySplitsJson, myObservedOppSplitsJson, now0());
    await mergeLateCurves(
      env,
      key,
      settled,
      reporterId,
      myCurveJson,
      myObservedOppCurveJson,
      now0(),
      myEventsJson,
      myObservedOppEventsJson,
      myAffStatsJson,
      myObservedOppAffStatsJson,
    );
    await mergeLateMatchMeta(env, key, settled, reporterId, seedType, biomeCode, endReason, segmentWeightsJson);
    const claimsOpposite = !settled.is_void && !!winnerId && winnerId !== settled.winner_steam_id;
    if (claimsOpposite) {
      await tryWriteAudit(
        env,
        "settlement_conflict",
        {
          key,
          inviteCode,
          seed,
          reporterId,
          claimedWinner: winnerId,
          settledWinner: settled.winner_steam_id,
          reporterDurationMs: durationMs,
          settledDurationMs: Number(settled.duration_ms) || 0,
          verifyMethod: settled.verify_method,
        },
        "并发结算时双方对胜负主张相反, 需人工复核是否回溯改判",
        now0(),
      );
    }
    const p = await getOrCreatePlayer(env.DB, reporterId, reporterName, reporterSeedElo);
    const isWinner = reporterId === settled.winner_steam_id;
    return respWithSnapshot(
      env,
      reporterId,
      {
        ok: true,
        status: "already_settled",
        verifyMethod: settled.verify_method,
        isVoid: !!settled.is_void,
        needsReview: claimsOpposite || (integrity.blocking && !settled.is_void),
        elo: p.elo,
        delta: settled.is_void ? 0 : isWinner ? settled.winner_delta : settled.loser_delta,
      },
      200,
    );
  }

  // 结算已落库后再写曲线: 曲线只是展示数据, 失败不回滚结算
  await upsertMatchCurves(
    env,
    key,
    winnerCurveJson,
    loserCurveJson,
    now,
    winnerEventsJson,
    loserEventsJson,
    winnerAffJson,
    loserAffJson,
  );

  const myNewElo = reporterId === verifiedWinnerId ? settlement.winnerElo : settlement.loserElo;
  const myDelta = reporterId === verifiedWinnerId ? settlement.winnerDelta : settlement.loserDelta;

  return respWithSnapshot(
    env,
    reporterId,
    {
      ok: true,
      status: "settled",
      verifyMethod,
      isVoid: false,
      elo: myNewElo,
      delta: myDelta,
    },
    200,
  );
}
