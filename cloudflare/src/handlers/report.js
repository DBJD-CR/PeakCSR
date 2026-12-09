// 对局结果上报 (双方签名共识 + 原版后端交叉验证 + ELO 权威结算)
import { jsonResp, clamp01, matchKey } from "../lib/http.js";
import { sha256Hex16, SHARED_SALT } from "../lib/crypto.js";
import { clampSeedElo } from "../domain/rating.js";
import { getOrCreatePlayer, playerSnapshot } from "../db/players.js";
import { settleEloOnDb, recordVoidSettlement } from "../db/settlement.js";
import { verifyWithVanillaRaceServer, checkRaceRulesOnly, checkPcsrRoomIdentity } from "../lib/vanilla.js";

// 完整性摘要解析与判定
function intOf(v) {
  const n = parseInt(v, 10);
  return Number.isFinite(n) ? n : 0;
}

function numOf(v) {
  const n = Number(v);
  return Number.isFinite(n) ? n : 0;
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

// 分段数组钳制: 最多 16 段, 每段只保留必要字段并做类型转换
// 返回 JSON 字符串; 非法输入返回空串 (表示"本次没有分段可存")
//
// 单调性校验: cumMs 必须严格递增, 否则整批丢弃
function sanitizeSplitsJson(raw) {
  if (!Array.isArray(raw) || raw.length === 0) return "";
  const out = [];
  const limit = Math.min(raw.length, 16);
  let prevCum = 0;
  for (let i = 0; i < limit; i++) {
    const it = raw[i] || {};
    const key = String(it.key || "")
      .trim()
      .slice(0, 24)
      .toUpperCase();
    if (!key) continue;
    const segMs = parseInt(it.segMs, 10) || 0;
    const cumMs = parseInt(it.cumMs, 10) || 0;
    if (cumMs <= 0) continue;
    // 严格递增: 相等或回退说明这一条已经不可信
    if (cumMs <= prevCum) {
      console.warn(`[report] 分段累计用时非递增, 丢弃该条 key=${key} cum=${cumMs} prev=${prevCum}`);
      continue;
    }
    // 单段耗时不可能超过累计耗时
    if (segMs > cumMs) {
      console.warn(`[report] 分段单段耗时超过累计, 丢弃该条 key=${key} seg=${segMs} cum=${cumMs}`);
      continue;
    }
    prevCum = cumMs;
    out.push({
      key: key,
      segMs: Math.max(0, segMs),
      cumMs: Math.max(0, cumMs),
      est: it.est === true || it.est === 1,
      reached: it.reached !== false,
    });
  }
  if (out.length === 0) return "";
  try {
    return JSON.stringify(out);
  } catch (e) {
    return "";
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

// 后到上报者的分段补写
async function mergeLateSplits(env, key, settledRow, reporterId, splitsJson, now) {
  if (!splitsJson || String(splitsJson).length <= 2) return;
  const iAmWinner = settledRow.winner_steam_id === reporterId;
  const iAmLoser = settledRow.loser_steam_id === reporterId;
  // 既不是胜者也不是败者: 不属于这一局, 不写
  if (!iAmWinner && !iAmLoser) return;

  const winnerHalf = iAmWinner ? splitsJson : "";
  const loserHalf = iAmLoser ? splitsJson : "";
  try {
    await env.DB.prepare(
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
      .bind(key, winnerHalf || "[]", loserHalf || "[]", now)
      .run();
  } catch (e) {
    // 补写分段失败不影响结算应答
    console.warn(`[report] 补写后到者分段失败 key=${key}: ${e && e.message ? e.message : e}`);
  }
}

export async function handleMatchReport(body, env) {
  const inviteCode = String(body.inviteCode || "")
    .trim()
    .toUpperCase();
  const reporterId = String(body.reporterSteamId || "").trim();
  const opponentId = String(body.opponentSteamId || "").trim();
  const reporterName = String(body.reporterName || "Player")
    .trim()
    .slice(0, 32);
  const opponentName = String(body.opponentName || "Opponent")
    .trim()
    .slice(0, 32);
  const reporterSeedElo = clampSeedElo(body.reporterSeedElo);
  const opponentSeedElo = clampSeedElo(body.opponentSeedElo);
  const winnerId = String(body.winnerSteamId || "").trim();
  const seed = parseInt(body.seed || "0", 10);
  const levelIndex = parseInt(body.levelIndex || "0", 10);
  const ascent = Math.max(-1, Math.min(8, parseInt(body.ascent || "0", 10) || 0));
  const format = Math.max(0, Math.min(2, parseInt(body.format || "0", 10) || 0));
  const route = Math.max(0, Math.min(11, parseInt(body.route || "0", 10) || 0));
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

  // 分段战报 (可选): 客户端只会上报"我自己"的那半, 对手那半由对手自己上报
  // 服务端只做长度与元素类型钳制, 不参与签名 —— 分段不影响 ELO, 伪造没有收益
  const mySplitsJson = sanitizeSplitsJson(body.mySplits);

  // RANKED 完整性摘要 (可选, 不参与签名)
  // 可疑结论由云端独立重算, 不采信客户端自报的 suspicious/blocking
  const integrity = evaluateIntegrity(body.integrity);

  if (!inviteCode || !reporterId || !opponentId || reporterId === opponentId) {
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

  // 签名校验 (含双方种子分与作废标记, 防止篡改)
  // 字段顺序必须与 src/Ladder/CloudLadderClient.cs 的 rawSigStr 完全一致
  const rawSigStr = `${inviteCode}|${reporterId}|${opponentId}|${winnerId}|${seed}|${ascent}|${format}|${reporterSeedElo}|${opponentSeedElo}|${isVoid ? 1 : 0}|${SHARED_SALT}`;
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
    await mergeLateSplits(env, key, existingSettled, reporterId, mySplitsJson, now0());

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
    const claimsOpposite = !existingSettled.is_void
      && !!winnerId
      && winnerId !== existingSettled.winner_steam_id;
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
      seed, level_index, ascent, format, route, duration_ms, signature,
      reporter_progress, opponent_progress, reporter_splits, is_void, created_at)
     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
     ON CONFLICT(invite_code, reporter_steam_id, seed) DO UPDATE SET
       opponent_steam_id = excluded.opponent_steam_id,
       reporter_name = excluded.reporter_name,
       opponent_name = excluded.opponent_name,
       winner_steam_id = excluded.winner_steam_id,
       level_index = excluded.level_index,
       ascent = excluded.ascent,
       format = excluded.format,
       route = excluded.route,
       duration_ms = excluded.duration_ms,
       signature = excluded.signature,
       reporter_progress = excluded.reporter_progress,
       opponent_progress = excluded.opponent_progress,
       reporter_splits = excluded.reporter_splits,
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
      route,
      durationMs,
      signature,
      reporterProgress,
      opponentProgress,
      mySplitsJson || "",
      isVoid ? 1 : 0,
      now,
    )
    .run();

  // 时长下限复核: 此处已经知道 format, 可以按赛制挑正确门槛
  const durFloorMs = format === 2 ? 60 * 1000 : 5 * 60 * 1000;
  const durationImpossible = durationMs > 0 && durationMs < durFloorMs;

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
    );
    const p = await getOrCreatePlayer(env.DB, reporterId, reporterName, reporterSeedElo);
    return respWithSnapshot(
      env,
      reporterId,
      {
        ok: true,
        status: "settled_void",
        verifyMethod: "integrity_blocked",
        isVoid: true,
        elo: p.elo,
        delta: 0,
      },
      200,
    );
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
    );

    // 回读"库里真正的那一行"再应答
    const committed = await env.DB.prepare("SELECT * FROM settled_matches WHERE match_key = ?").bind(key).first();
    const rowIsVoid = !committed || !!committed.is_void;
    const p = await getOrCreatePlayer(env.DB, reporterId, reporterName, reporterSeedElo);
    const rowIsWinner = !!committed && reporterId === committed.winner_steam_id;
    return respWithSnapshot(
      env,
      reporterId,
      {
        ok: true,
        status: rowIsVoid ? "settled_void" : "already_settled",
        verifyMethod: committed ? committed.verify_method : "client_void",
        isVoid: rowIsVoid,
        elo: p.elo,
        delta: rowIsVoid ? 0 : rowIsWinner ? committed.winner_delta : committed.loser_delta,
      },
      200,
    );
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
  // 上游交叉验证未通过时的具体原因, 会随 pending 响应回给客户端
  let upstreamReason = "";
  // 落库用时必须是"胜者的完赛用时"
  let settledDurationMs = durationMs;
  // 双方分段: 自己的那份来自本次请求, 对手那份来自对手的上报行
  let opponentSplitsJson = "";
  if (oppReport && oppReport.reporter_steam_id === opponentId) {
    // 脏数据不能让这一局永远结算不了: 解析失败就当"对手没存分段"
    let oppSplitsRaw = null;
    if (typeof oppReport.reporter_splits === "string" && oppReport.reporter_splits) {
      try {
        oppSplitsRaw = JSON.parse(oppReport.reporter_splits);
      } catch (e) {
        console.warn(`[report] 对手分段解析失败 key=${key}: ${e && e.message ? e.message : e}`);
        oppSplitsRaw = null;
      }
    }
    opponentSplitsJson = sanitizeSplitsJson(oppSplitsRaw);
  }

  // 房间身份前置闸: 必须是 PCSR 排位房才允许结算
  const roomIdentity = await checkPcsrRoomIdentity(env, inviteCode);
  if (roomIdentity.available && !roomIdentity.isPcsr) {
    console.warn(
      `[report] 拒绝结算 (房间不是 PCSR 排位房) key=${key} room=${inviteCode} ` +
        `autoEndMs=${roomIdentity.autoEndMs} reporter=${reporterId}`,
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
      "not_pcsr_room",
    );
    const pr = await getOrCreatePlayer(env.DB, reporterId, reporterName, reporterSeedElo);
    return respWithSnapshot(
      env,
      reporterId,
      {
        ok: true,
        status: "settled_void",
        verifyMethod: "not_pcsr_room",
        isVoid: true,
        elo: pr.elo,
        delta: 0,
      },
      200,
    );
  }

  // 自定义规则前置闸: 必须在双端共识之前
  //
  // 双端共识通道不查上游, 两个作弊者都正常上报就能绕过一切验证
  // 规则状态只有上游服务端知道, 房主魔改客户端也改不掉, 所以这里无条件问一次
  // 上游不可达时放行 (available=false), 不能因为查不到就阻断全部结算
  const rulesCheck = await checkRaceRulesOnly(env, inviteCode);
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
    );
    const p = await getOrCreatePlayer(env.DB, reporterId, reporterName, reporterSeedElo);
    return respWithSnapshot(
      env,
      reporterId,
      {
        ok: true,
        status: "settled_void",
        verifyMethod: "custom_rules_blocked",
        isVoid: true,
        elo: p.elo,
        delta: 0,
      },
      200,
    );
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
    Number(oppReport.route) === route &&
    Number(oppReport.seed) === seed;
  if (reciprocal) {
    verifiedWinnerId = winnerId;
    verifyMethod = "dual_client_consensus";
    if (winnerId === reporterId) {
      winnerProgress = reporterProgress;
      loserProgress = opponentProgress;
      settledDurationMs = durationMs;
    } else {
      winnerProgress = opponentProgress;
      loserProgress = reporterProgress;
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
    const upstreamResult = await verifyWithVanillaRaceServer(env, inviteCode, reporterId, opponentId, seed);
    if (upstreamResult.verified && upstreamResult.winnerSteamId === winnerId) {
      verifiedWinnerId = winnerId;
      verifyMethod = upstreamResult.method || "vanilla_raceservice_cross_check";
      // 上报方可能是败方, 进度必须按"谁是胜者"来映射, 不能直接按上报视角塞
      if (winnerId === reporterId) {
        winnerProgress = reporterProgress;
        loserProgress = opponentProgress;
        settledDurationMs = durationMs;
      } else {
        winnerProgress = opponentProgress;
        loserProgress = reporterProgress;
        // 上游交叉验证时不一定能拿到对手上报行, 只能保守沿用本地上报用时
        settledDurationMs = durationMs;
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
    winnerProgress = opponentProgress;
    loserProgress = reporterProgress;
    settledDurationMs = durationMs;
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
        );
        const p = await getOrCreatePlayer(env.DB, reporterId, reporterName, reporterSeedElo);
        return respWithSnapshot(
          env,
          reporterId,
          {
            ok: true,
            status: "settled_void",
            verifyMethod: "self_win_unresolvable",
            isVoid: true,
            elo: p.elo,
            delta: 0,
          },
          200,
        );
      }

      // 仲裁出唯一胜者: 进度与用时按"谁是胜者"重新映射
      verifiedWinnerId = verdict.winnerId;
      verifyMethod = verdict.reason;
      if (verifiedWinnerId === reporterId) {
        winnerProgress = reporterProgress;
        loserProgress = opponentProgress;
        settledDurationMs = durationMs;
      } else {
        winnerProgress = oppProgress;
        loserProgress = reporterProgress;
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
      settledDurationMs = durationMs;
    } else {
      // 对手上报了却不指向明确胜者 (作废票或字段不一致): 保守按单方结算
      verifiedWinnerId = winnerId;
      verifyMethod = "reporter_self_win_unverified";
      winnerProgress = reporterProgress;
      loserProgress = opponentProgress;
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

  // 上报方是胜者就填 winner_splits, 否则填 loser_splits
  // 另一半来自对手的上报行 (opponentSplitsJson): 这样无论谁先上报, 双方分段都能补齐
  let winnerSplitsJson = verifiedWinnerId === reporterId ? mySplitsJson : opponentSplitsJson;
  let loserSplitsJson = verifiedWinnerId === reporterId ? opponentSplitsJson : mySplitsJson;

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
    );
    const p = await getOrCreatePlayer(env.DB, reporterId, reporterName, reporterSeedElo);
    return respWithSnapshot(
      env,
      reporterId,
      {
        ok: true,
        status: "settled_void",
        verifyMethod: "duration_impossible",
        isVoid: true,
        elo: p.elo,
        delta: 0,
      },
      200,
    );
  }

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
    );
  } catch (err) {
    // 并发上报撞在同一 match_key: 唯一键会让整批回滚 (见 settlement.js),
    // 这里回放已落库的那次结算, 保证双方都拿到同一份权威分数
    const settled = await env.DB.prepare("SELECT * FROM settled_matches WHERE match_key = ?").bind(key).first();
    if (!settled) throw err;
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
        elo: p.elo,
        delta: settled.is_void ? 0 : isWinner ? settled.winner_delta : settled.loser_delta,
      },
      200,
    );
  }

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
