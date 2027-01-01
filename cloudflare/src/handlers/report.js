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
import { clampSeedElo, evaluateBoostRingGuard } from "../domain/rating.js";
import { sanitizePlayerName } from "../domain/nickname.js";
import { getOrCreatePlayer, playerSnapshot, isPlaceholderName, invalidateNameRepairCache } from "../db/players.js";
import { settleEloOnDb, recordVoidSettlement } from "../db/settlement.js";
import { applyServerBehaviorStrike } from "./behavior.js";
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
  // PCSR 封堵补丁命中仍记录为可疑标记; 是否作废由"触发方是否获胜"决定, 不走一刀切 blocking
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
  // flagged_ratio 必须伴随具体异常计数, 防止旧版哨兵把状态位算进 flaggedTicks 造成 100% 误报
  const hasConcreteAnomaly =
    intOf(raw.teleportTicks) > 0 ||
    intOf(raw.flightTicks) > 0 ||
    intOf(raw.kinematicTicks) > 0 ||
    intOf(raw.speedImpossibleTicks) > 0 ||
    intOf(raw.staminaNoDrainTicks) > 0 ||
    intOf(raw.staminaOverMaxTicks) > 0 ||
    intOf(raw.timeScaleTicks) > 0 ||
    intOf(raw.clockMismatchTicks) > 0;
  if (hasConcreteAnomaly && totalTicks > 0 && flaggedTicks / totalTicks > 0.15) reasons.push("flagged_ratio");

  // 特征名拼进 reason 便于后台按后缀聚合: exploit:cannon_backpack
  const reason = reasons.map((r) => (r === "exploit" ? "exploit:" + exploitKinds.join("+") : r)).join(",");
  const consoleSamples = Array.isArray(raw.consoleSamples)
    ? raw.consoleSamples
        .filter((s) => typeof s === "string" && s.trim().length > 0)
        .map((s) => s.trim().slice(0, 120))
        .slice(0, 8)
        .join(" | ")
        .slice(0, 900)
    : "";
  const blocking = reasons.indexOf("force_win") >= 0;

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
    console_samples: consoleSamples,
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
        clock_mismatch_ticks, force_win_events, warp_events, console_events, console_samples, census_hash, census_count,
        missing_anchors, exploit_kinds, suspicious, blocking, reason, created_at)
      VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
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
        r.console_samples,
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

// 自报胜利等待 VPS 权威核验/对手补报的收敛窗口 (超时一律作废, 不再盲信自报)
const SELF_WIN_COOLDOWN_MS = 60000;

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
async function readOppClockRatio(db, key, reporterId) {
  try {
    const r = await db
      .prepare(
        "SELECT clock_ratio, real_elapsed_ms FROM match_integrity WHERE match_key = ? AND submitter_steam_id = ?",
      )
      .bind(key, reporterId)
      .first();
    if (r && Number(r.real_elapsed_ms) >= 15000) return Number(r.clock_ratio) || 1;
  } catch {}
  return 1;
}

async function markClockSpeedupIntegrity(env, key, winnerId, detail) {
  try {
    const existing = await env.DB.prepare(
      "SELECT exploit_kinds, reason FROM match_integrity WHERE match_key = ? AND submitter_steam_id = ?",
    )
      .bind(key, winnerId)
      .first();
    if (existing) {
      const prev = String(existing.reason || "");
      const nextReason = (
        prev.indexOf("clock_speedup") >= 0 ? prev : prev ? prev + ",clock_speedup" : "clock_speedup"
      ).slice(0, 200);
      await env.DB.prepare(
        "UPDATE match_integrity SET suspicious = 1, reason = ? WHERE match_key = ? AND submitter_steam_id = ?",
      )
        .bind(nextReason, key, winnerId)
        .run();
    } else {
      await env.DB.prepare(
        `INSERT OR IGNORE INTO match_integrity (match_key, submitter_steam_id, clock_ratio, suspicious, blocking, reason, created_at)
           VALUES (?, ?, 2.0, 1, 0, 'clock_speedup', ?)`,
      )
        .bind(key, winnerId, Date.now())
        .run();
    }
  } catch (e) {
    console.warn("[report] 写入变速标记失败(可忽略): " + (e && e.message ? e.message : e));
  }
}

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
// 作废局元数据补写: 历史作废分支 end_reason 落的是空串, 后到者携带精确 endReason (如 loser_died) 时补齐;
// 若作废行是 unverified/client_void 且后到人给出了真实作废码, 同时补一个说明用的 client_void 后缀不动 (保留首报认定根因)
async function mergeLateVoidEndReason(env, key, settledRow, reporterId, endReason, voidReason) {
  if (!settledRow || !settledRow.is_void) return;
  const isParticipant = settledRow.winner_steam_id === reporterId || settledRow.loser_steam_id === reporterId;
  if (!isParticipant) return;
  const cleanEnd = sanitizeEndReason(endReason);
  const cleanVoid = String(voidReason || "")
    .trim()
    .replace(/[^a-zA-Z0-9_:+]/g, "")
    .slice(0, 48);
  if (!cleanEnd && !cleanVoid) return;
  try {
    await env.DB.prepare(
      `UPDATE settled_matches
          SET end_reason = CASE WHEN COALESCE(end_reason, '') = '' AND ? <> '' THEN ? ELSE end_reason END
        WHERE match_key = ? AND is_void = 1`,
    )
      .bind(cleanEnd, cleanEnd, key)
      .run();
  } catch (e) {
    console.warn(`[report] 补写作废局结束原因失败 key=${key}: ${e && e.message ? e.message : e}`);
  }
}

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
                WHEN ? != '' THEN ?
                WHEN COALESCE(biome_code, '') != '' THEN biome_code
                ELSE biome_code
              END,
              segment_weights = CASE
                WHEN length(?) > length(COALESCE(segment_weights, '')) THEN ?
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
        incomingWeights,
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
  const matchStartAtRaw = parseInt(body.matchStartAt || "0", 10) || 0;
  const matchElapsedMsRaw = Math.max(0, parseInt(body.matchElapsedMs || "0", 10) || 0);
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
  // 携带 matchStartAt 字段时强制走新签名 (绑定 T_start 与局内墙钟耗时, 防改包回拉开赛窗口)
  let rawSigStr;
  if (body.matchStartAt !== undefined && body.matchStartAt !== null) {
    rawSigStr = `${inviteCode}|${reporterId}|${opponentId}|${winnerId}|${seed}|${ascent}|${format}|${playstyle}|${reporterSeedElo}|${opponentSeedElo}|${isVoid ? 1 : 0}|${matchStartAtRaw}|${matchElapsedMsRaw}|${SHARED_SALT}`;
  } else {
    rawSigStr = `${inviteCode}|${reporterId}|${opponentId}|${winnerId}|${seed}|${ascent}|${format}|${playstyle}|${reporterSeedElo}|${opponentSeedElo}|${isVoid ? 1 : 0}|${SHARED_SALT}`;
  }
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
    if (existingSettled.is_void) {
      await mergeLateVoidEndReason(env, key, existingSettled, reporterId, endReason, voidReason);
    }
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
      duration_ms, match_start_at, match_elapsed_ms, signature,
      reporter_progress, opponent_progress, reporter_entered_nadir, opponent_entered_nadir,
      reporter_splits, opponent_splits, reporter_curve, opponent_curve, reporter_events, opponent_events, reporter_aff_stats, opponent_aff_stats, is_void, created_at)
     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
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
       -- T_start 首次落库即锁定, 重投绝不覆盖, 防中途改值
       match_start_at = CASE WHEN match_reports.match_start_at > 0 THEN match_reports.match_start_at ELSE excluded.match_start_at END,
       match_elapsed_ms = CASE WHEN match_reports.match_elapsed_ms > 0 THEN match_reports.match_elapsed_ms ELSE excluded.match_elapsed_ms END,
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
      matchStartAtRaw,
      matchElapsedMsRaw,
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

  // 防刷分窗口右端 T_start 核验: 结合首报到达时间(created_at 重投不刷新)与自报局内耗时
  // 反推真实开赛时刻, 防止作弊者把 T_start 往前拉来躲开 20 分钟内的近期交手
  const selfReportRow = await env.DB.prepare(
    "SELECT created_at, match_start_at, match_elapsed_ms FROM match_reports WHERE invite_code = ? AND reporter_steam_id = ? AND seed = ?",
  )
    .bind(inviteCode, reporterId, seed)
    .first();
  const resolvedMatchStartAt = resolveTrustedMatchStartAt({
    matchStartAt: (selfReportRow && Number(selfReportRow.match_start_at)) || matchStartAtRaw,
    matchElapsedMs: (selfReportRow && Number(selfReportRow.match_elapsed_ms)) || matchElapsedMsRaw,
    reportCreatedAt: (selfReportRow && Number(selfReportRow.created_at)) || now,
    oppReport,
    nowMs: now,
  });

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
    // 验证通道 B: 向 PCSR 自己的 VPS 房间服务器交叉验证权威房态快照
    // 依据全部来自 VPS Go 服务端快照 (rank/完赛用时、deaths、removed 墓碑、种子与规则), 客户端无法伪造。
    const upstreamResult = verifyWithVanillaRaceState(
      upstreamState,
      inviteCode,
      reporterId,
      opponentId,
      seed,
      durationMs,
    );
    if (upstreamResult.verified && upstreamResult.winnerSteamId) {
      // VPS 服务端权威结论优先于客户端自述: 即便上报方谎报胜负, 也按 VPS 记录的真实用时/状态定胜者
      verifiedWinnerId = upstreamResult.winnerSteamId;
      verifyMethod = upstreamResult.method || "pcsr_vps_cross_check";
      const oppSelfProgress = oppReport ? clamp01(oppReport.reporter_progress) : 0;
      const oppObservedReporter = oppReport ? clamp01(oppReport.opponent_progress) : 0;
      if (verifiedWinnerId === reporterId) {
        winnerProgress = pickOwnProgress(reporterProgress, oppObservedReporter);
        loserProgress = pickOwnProgress(oppSelfProgress, opponentProgress);
        winnerEnteredNadir = reporterEnteredNadir;
        loserEnteredNadir = oppReport ? !!oppReport.reporter_entered_nadir : opponentEnteredNadir;
        settledDurationMs = durationMs > 0 ? durationMs : Number(upstreamResult.durationMs || 0);
      } else {
        winnerProgress = pickOwnProgress(oppSelfProgress, opponentProgress);
        loserProgress = pickOwnProgress(reporterProgress, oppObservedReporter);
        winnerEnteredNadir = oppReport ? !!oppReport.reporter_entered_nadir : opponentEnteredNadir;
        loserEnteredNadir = reporterEnteredNadir;
        // 本上报方是败者: 完赛用时优先取胜方自报, 没有时回落到 VPS 记录的服务端用时
        settledDurationMs = Number(oppReport && oppReport.duration_ms) || Number(upstreamResult.durationMs || 0);
      }
    } else if (upstreamResult && upstreamResult.tie) {
      // VPS 权威用时完全并列 (<=16ms): 按平局作废处理, 不加不扣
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
        "vps_time_tie",
        playstyle,
        seedType,
        reporterEnteredNadir,
        opponentEnteredNadir,
      );
      return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, "vps_time_tie");
    } else if (upstreamResult && upstreamResult.reason) {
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

  // 验证通道 D: 未经双端共识/自报认负且 VPS 核验尚未通过时的收敛窗口
  //
  // 已移除旧的 reporter_self_win_unverified 超时盲信自报胜利通道。
  // 正常完赛、投降、阵亡、退房都会写入 VPS 服务端快照, 在首轮或重试中被通道 B 核验通过;
  // 超过收敛窗口仍无 VPS 权威证据的争议胜利一律作废, 双方不加分也不扣分。
  if (!verifiedWinnerId && winnerId && winnerId === reporterId) {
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
          retryAfterMs: 20000,
          upstreamReason: upstreamReason || "",
          message: `Report recorded. Awaiting VPS race state verification (${Math.floor(waited / 1000)}s / ${SELF_WIN_COOLDOWN_MS / 1000}s).`,
        },
        200,
      );
    }
    const voidReason = "unverified_win_void";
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
      voidReason,
      playstyle,
      seedType,
      reporterEnteredNadir,
      opponentEnteredNadir,
    );
    await tryWriteAudit(
      env,
      voidReason,
      { key, reporterId, opponentId, upstreamReason },
      "未通过 VPS 权威核验或双端共识的自报胜利超过收敛窗口, 已作废",
      now,
    );
    return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, voidReason);
  }

  if (!verifiedWinnerId) {
    return jsonResp(
      {
        ok: true,
        status: "pending_opponent_or_upstream",
        retryAfterMs: 20000,
        upstreamReason: upstreamReason || "",
        message: "Report recorded. Waiting for opponent report or VPS confirmation.",
      },
      200,
    );
  }

  // 胜方兜底: 若最终确定的胜者本人的上报带有漏洞特征, 判作废 (防改包客户端获胜时不自报作废)
  const reporterExploitKinds = integrity.row && integrity.row.exploit_kinds ? String(integrity.row.exploit_kinds) : "";
  if (verifiedWinnerId === reporterId && reporterExploitKinds) {
    console.warn(`[report] 胜者上报携带漏洞特征, 判作废 key=${key} kinds=${reporterExploitKinds}`);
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
      "exploit_win:" + reporterExploitKinds.slice(0, 40),
      playstyle,
      seedType,
      reporterEnteredNadir,
      opponentEnteredNadir,
    );
    return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, "exploit_win");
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

  // duration_ms 语义收紧: 只记录"胜者真的登顶完赛"的用时;
  // 确认完赛时胜方进度统一归一为 1.0, 避免赛中观测值 (0.99x) 落库导致战报显示 99%
  const winnerFinished =
    Number(winnerProgress) >= 0.999 || (Number(settledDurationMs) > 0 && Number(winnerProgress) >= 0.99);
  if (winnerFinished) {
    winnerProgress = 1;
  } else {
    console.log(`[PeakCSR] 胜者未登顶完赛, 丢弃 duration_ms=${settledDurationMs} room=${inviteCode}`);
    settledDurationMs = 0;
  }

  // 变速 (Speedhack / 篡改时钟) 拦截:
  // 1) RANKED 哨兵 clock_ratio = unscaled墙钟 / DateTime UTC墙钟 偏离 1.0±5% (全库正常玩家均在此范围)
  //    且为胜者本人上报、样本时长 >= 15 秒 -> 直接作废, 胜者不给分
  // 2) 服务端真实墙钟 (now - resolvedMatchStartAt) 明显低于物理完赛下限但胜者声称已登顶 -> 作废
  const isWinnerReport = verifiedWinnerId === reporterId;
  const winClockRatio = isWinnerReport
    ? numOf(integrity.row ? integrity.row.clock_ratio : 1)
    : oppReport
      ? await readOppClockRatio(env.DB, key, loserId)
      : 1;
  const winRealMs = isWinnerReport ? intOf(integrity.row ? integrity.row.real_elapsed_ms : 0) : 0;
  const clockRatioBad = isWinnerReport && winRealMs >= 15000 && Math.abs(winClockRatio - 1) > 0.05;
  let wallClockMs = resolvedMatchStartAt > 0 ? now - resolvedMatchStartAt : 0;
  // 兜底: 若 resolvedMatchStartAt 未通过，用胜方上报落库时间与签名 matchElapsedMs 互证
  if (wallClockMs <= 0 && isWinnerReport && matchElapsedMsRaw > 0) wallClockMs = matchElapsedMsRaw;
  const wallMinMs = format === 2 ? 60 * 1000 : 300 * 1000;
  const wallTooFast = winnerFinished && wallClockMs > 0 && wallClockMs < wallMinMs;

  if (clockRatioBad || wallTooFast) {
    const blockReason = clockRatioBad
      ? `clock_speedup:ratio=${winClockRatio.toFixed(3)}`
      : `wallclock_too_fast:${wallClockMs}<${wallMinMs}`;
    console.warn(
      `[report] 变速作弊拒绝计分 key=${key} reason=${blockReason} winner=${verifiedWinnerId} loser=${loserId} durMs=${settledDurationMs} wallMs=${wallClockMs}`,
    );
    // 把 clock_speedup 追加到完整性记录中，档案"漏洞硬证据"与最近捕获可见
    await markClockSpeedupIntegrity(env, key, verifiedWinnerId, blockReason);
    await recordVoidSettlement(
      env.DB,
      key,
      inviteCode,
      seed,
      verifiedWinnerId,
      loserId,
      levelIndex,
      ascent,
      format,
      route,
      settledDurationMs,
      winnerProgress,
      loserProgress,
      now,
      blockReason,
      playstyle,
      seedType,
      winnerEnteredNadir,
      opponentEnteredNadir,
    );
    await tryWriteAudit(
      env,
      clockRatioBad ? "clock_speedup_blocked" : "wallclock_too_fast_blocked",
      {
        key,
        winnerId: verifiedWinnerId,
        loserId,
        clockRatio: winClockRatio,
        durationMs: settledDurationMs,
        wallClockMs,
      },
      "游戏流速加速/真实完赛墙钟不足，自动作废拦截",
      now,
    );
    return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, blockReason, {
      speedhackBlocked: true,
    });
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

  // 防刷环识别: 高频互刷且低进度速败 / 短期超量交手 -> 本局直接作废, 双方 ELO 与胜负均不动
  try {
    const ring = await evaluateBoostRingGuard(
      env.DB,
      verifiedWinnerId,
      loserId,
      winnerProgress,
      loserProgress,
      loserReason || settledEndReason,
      now,
    );
    if (ring.blocked) {
      console.warn(
        `[report] 防刷环拦截 key=${key} reason=${ring.reason} encounters=${ring.encounters} fastLosses=${ring.fastLosses || 0} w=${verifiedWinnerId} l=${loserId}`,
      );
      await recordVoidSettlement(
        env.DB,
        key,
        inviteCode,
        seed,
        verifiedWinnerId,
        loserId,
        levelIndex,
        ascent,
        format,
        route,
        settledDurationMs,
        winnerProgress,
        loserProgress,
        now,
        ring.reason,
        playstyle,
        seedType,
        winnerEnteredNadir,
        opponentEnteredNadir,
      );
      await tryWriteAudit(
        env,
        ring.reason,
        { key, winnerId: verifiedWinnerId, loserId, encounters: ring.encounters, fastLosses: ring.fastLosses || 0 },
        "防刷环自动作废: 高频互刷+低进度速败 / 超量交手",
        now,
      );
      return replyCommittedVoid(env, key, reporterId, reporterName, reporterSeedElo, ring.reason, {
        antiBoostBlock: ring.reason,
      });
    }
  } catch (ringErr) {
    console.warn(
      "[report] 防刷环检测异常(降级放行常规结算): " + (ringErr && ringErr.message ? ringErr.message : ringErr),
    );
  }

  // 服务端独立行为冷却复核: 败方非登顶阵亡且全程最高进度 < 0.3% (出生点原地送死级)
  // 不依赖网络时延估算与败方本机客户端自报; 精确的 90s+5% 由客户端本地计时器判定
  try {
    const effReason = loserReason || settledEndReason;
    const loserBestProg = clamp01(loserProgress);
    if (effReason === "loser_died" && loserBestProg >= 0 && loserBestProg < 0.003) {
      await applyServerBehaviorStrike(
        env.DB,
        loserId,
        "early_fast_loss",
        key,
        Math.max(0, winnerProgress - loserProgress),
        loserBestProg,
      );
    }
  } catch (behErr) {
    console.warn("[report] 服务端行为速败复核异常(忽略): " + (behErr && behErr.message ? behErr.message : behErr));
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
      playstyle,
      settledSeedType,
      winnerEnteredNadir,
      loserEnteredNadir,
      {
        biomeCode: settledBiomeCode,
        endReason: settledEndReason,
        segmentWeights: settledSegmentWeights,
        matchStartAt: resolvedMatchStartAt,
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

// 校验并返回可信的窗口右端 T_start (毫秒); 返回 0 表示无可靠开赛时间, 云端回退用 now
// 口径:
//   1) 缺字段或超出合理范围 (未来超过 60s / 过去超过 120 分钟) -> 0 (回退 now, 不放宽窗口)
//   2) 自报局内耗时 matchElapsedMs 与 firstReportCreatedAt - matchStartAt 偏差 > 90s
//      -> 判定 T_start 被人为回拉或时钟异常, 拒绝使用 (回退 now, 不采信)
//   3) 双方都有上报且双方 T_start 相差 > 60s -> 取较晚者并严格核对各自耗时
export function resolveTrustedMatchStartAt(opts) {
  const { matchStartAt, matchElapsedMs, reportCreatedAt, oppReport, nowMs } = opts || {};
  const ts = Number(matchStartAt) || 0;
  if (!(ts > 0)) return 0;
  const now = Number(nowMs) || Date.now();

  // 基础范围闸: 开赛时间不可能在未来 60s 之后, 也不可能超过 120 分钟前
  if (ts > now + 60 * 1000 || ts < now - 120 * 60 * 1000) return 0;

  // 交叉核验 1: 自报墙钟耗时反推开赛时刻应与 T_start 接近
  if (matchElapsedMs > 0) {
    const expectedStart = (Number(reportCreatedAt) || now) - Number(matchElapsedMs);
    if (expectedStart - ts > 90 * 1000) return 0;
  }

  // 交叉核验 2: 对手已上报时, 双方对 T_start 的主张必须一致
  const oppTs = Number(oppReport && oppReport.match_start_at) || 0;
  if (oppTs > 0) {
    const oppCreated = Number(oppReport.created_at) || now;
    const oppElapsed = Number(oppReport.match_elapsed_ms) || 0;
    let oppValid = oppTs <= now + 60 * 1000 && oppTs >= now - 120 * 60 * 1000;
    if (oppElapsed > 0 && oppCreated - oppElapsed - oppTs > 90 * 1000) oppValid = false;
    if (oppValid) {
      if (Math.abs(ts - oppTs) > 60 * 1000) {
        // 双方开赛时间对不上: 取双方中较晚者 (更保守, 窗口内会保留更多近期交手)
        const conservative = Math.max(ts, oppTs);
        return conservative <= now + 60 * 1000 ? conservative : now;
      }
      return Math.min(ts, oppTs);
    }
  }

  return ts;
}
