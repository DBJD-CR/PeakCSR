// 行为事件上报、玩家封禁/行为状态查询、管理员封禁与行为统计
import { jsonResp, isValidSteamId } from "../lib/http.js";
import { sha256Hex16, SHARED_SALT } from "../lib/crypto.js";

function now0() {
  return Date.now();
}

function clamp01(v) {
  const n = Number(v);
  if (!Number.isFinite(n)) return 0;
  return Math.max(0, Math.min(1, n));
}

// POST /api/behavior
// body: reporterSteamId, steamId, kind, matchKey, gap(0..1), opponentProgress(0..1),
//       marked, cooldownStage, strikesInCycle, warnings, cooldownUntilMs, signature
// signature = sha256Hex16(reporterId|subjectId|kind|matchKey|round(gap*1000)|salt)
export async function handleBehaviorEvent(body, env) {
  const reporterId = String(body.reporterSteamId || "").trim();
  const subjectId = String(body.steamId || "").trim();
  const kind = String(body.kind || "")
    .trim()
    .slice(0, 40);
  const matchKey = String(body.matchKey || "")
    .trim()
    .slice(0, 80);
  const gap = clamp01(body.gap);
  const opponentProgress = clamp01(body.opponentProgress);
  const marked = body.marked === true || body.marked === 1;
  const cooldownStage = Math.max(0, Math.min(5, parseInt(body.cooldownStage, 10) || 0));
  const strikesInCycle = Math.max(0, Math.min(9, parseInt(body.strikesInCycle, 10) || 0));
  const warnings = Math.max(0, parseInt(body.warnings, 10) || 0);
  const cooldownUntilMs = Math.max(0, parseInt(body.cooldownUntilMs, 10) || 0);
  const signature = String(body.signature || "")
    .trim()
    .toLowerCase();

  if (!isValidSteamId(reporterId) || !isValidSteamId(subjectId) || !kind) {
    return jsonResp({ ok: false, error: "Invalid behavior parameters" }, 400);
  }

  const gapStr = Math.round(gap * 1000).toString();
  const raw = `${reporterId}|${subjectId}|${kind}|${matchKey}|${gapStr}|${SHARED_SALT}`;
  const expected = await sha256Hex16(raw);
  if (signature !== expected) {
    return jsonResp({ ok: false, error: "Signature verification failed" }, 403);
  }

  const now = now0();
  const trailing = gap >= 0.05 ? 1 : 0;
  const malicious = kind === "malicious_pull" || (gap > 0.1 && opponentProgress >= 0.9) ? 1 : 0;

  try {
    await env.DB.prepare(
      `INSERT INTO behavior_events
        (reporter_steam_id, subject_steam_id, kind, match_key, gap, opponent_progress,
         trailing, malicious, created_at)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)`,
    )
      .bind(reporterId, subjectId, kind, matchKey, gap, opponentProgress, trailing, malicious, now)
      .run();
  } catch (e) {
    console.warn(`[behavior] 写入事件失败: ${e && e.message ? e.message : e}`);
  }

  // 本人自报更新自身惩罚状态; 对手观察到明显恶意拔线时也施加云端冷却
  let writeMarked = marked;
  let writeCooldownStage = cooldownStage;
  let writeCooldownUntil = cooldownUntilMs;
  let writeStrikes = strikesInCycle;
  let writeWarnings = warnings;
  let writeState = reporterId === subjectId;
  if (!writeState && malicious === 1) {
    // 对手观测到的恶意拔线: 标记并施加 6 小时云端冷却 (本地客户端会合并该状态)
    writeState = true;
    writeMarked = true;
    writeCooldownUntil = Math.max(writeCooldownUntil, now + 6 * 3600 * 1000);
  }
  if (writeState) {
    try {
      await env.DB.prepare(
        `INSERT INTO player_behavior
          (steam_id, marked, cooldown_stage, cooldown_until, strikes_in_cycle, warnings, last_event_at, updated_at)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?)
         ON CONFLICT(steam_id) DO UPDATE SET
           marked = MAX(player_behavior.marked, excluded.marked),
           cooldown_stage = MAX(player_behavior.cooldown_stage, excluded.cooldown_stage),
           cooldown_until = MAX(player_behavior.cooldown_until, excluded.cooldown_until),
           strikes_in_cycle = MAX(player_behavior.strikes_in_cycle, excluded.strikes_in_cycle),
           warnings = MAX(player_behavior.warnings, excluded.warnings),
           last_event_at = excluded.last_event_at,
           updated_at = excluded.updated_at`,
      )
        .bind(
          subjectId,
          writeMarked ? 1 : 0,
          writeCooldownStage,
          writeCooldownUntil,
          writeStrikes,
          writeWarnings,
          now,
          now,
        )
        .run();
    } catch (e) {
      console.warn(`[behavior] 更新玩家惩罚状态失败: ${e && e.message ? e.message : e}`);
    }
  }

  return jsonResp({ ok: true, recorded: true }, 200);
}

// 服务端权威行为速败惩罚: 结算落库前对败方独立复核 (不依赖被举报者本机上报, 防改包绕过)
// kind: early_fast_loss (<=90s 且进度<5% 的非登顶阵亡) / early_forfeit (<=120s 投降/退出)
export async function applyServerBehaviorStrike(db, subjectId, kind, matchKey, gap = 0, opponentProgress = 0) {
  const now = now0();
  const windowMs = 120 * 60 * 1000;
  const reasonCode = kind === "early_fast_loss" ? "early_fast_loss" : kind;
  try {
    await db
      .prepare(
        `INSERT INTO behavior_events (reporter_steam_id, subject_steam_id, kind, match_key, gap, opponent_progress, trailing, malicious, created_at)
       VALUES (?, ?, ?, ?, ?, ?, 0, 0, ?)`,
      )
      .bind(subjectId, subjectId, reasonCode, String(matchKey || "").slice(0, 80), gap, opponentProgress, now)
      .run();
  } catch {
    return null;
  }

  let row = await db
    .prepare(
      "SELECT marked, cooldown_stage, cooldown_until, strikes_in_cycle, warnings FROM player_behavior WHERE steam_id = ?",
    )
    .bind(subjectId)
    .first()
    .catch(() => null);

  let marked = !!(row && Number(row.marked));
  let stage = row ? Number(row.cooldown_stage) || 0 : 0;
  let strikes = row ? Number(row.strikes_in_cycle) || 0 : 0;
  let warnings = row ? Number(row.warnings) || 0 : 0;
  let cooldownUntil = row ? Number(row.cooldown_until) || 0 : 0;
  if (cooldownUntil > now) return { cooldownActive: true, cooldownUntil };

  // 2 小时窗口内按不同 match_key 去重统计, 防止同一局被本机自报+服务端复核重复计为两次
  const countRow = await db
    .prepare(
      `SELECT COUNT(DISTINCT match_key) AS c FROM behavior_events
       WHERE subject_steam_id = ? AND created_at >= ? AND created_at <= ?`,
    )
    .bind(subjectId, now - windowMs, now + 1000)
    .first()
    .catch(() => ({ c: 0 }));

  let penalty = null;
  const appliedCount = Number(countRow && countRow.c) || 0;
  if (!marked) {
    warnings = appliedCount;
    if (appliedCount === 2) {
      penalty = "warn";
    } else if (appliedCount >= 3) {
      marked = true;
      stage = 0;
      strikes = 0;
      cooldownUntil = now + 30 * 60000;
      penalty = "cooldown";
    }
  } else {
    if (strikes < 1) {
      strikes = 1;
      warnings++;
      penalty = "warn";
    } else {
      strikes = 0;
      warnings++;
      const ladder = [360, 1440, 4320, 10080, 20160];
      const mins = ladder[Math.min(Math.max(0, stage), ladder.length - 1)];
      stage = Math.min(stage + 1, ladder.length - 1);
      cooldownUntil = now + mins * 60000;
      penalty = "cooldown";
    }
  }

  await db
    .prepare(
      `INSERT INTO player_behavior (steam_id, marked, cooldown_stage, cooldown_until, strikes_in_cycle, warnings, last_event_at, updated_at)
     VALUES (?, ?, ?, ?, ?, ?, ?, ?)
     ON CONFLICT(steam_id) DO UPDATE SET
       marked = excluded.marked,
       cooldown_stage = excluded.cooldown_stage,
       cooldown_until = excluded.cooldown_until,
       strikes_in_cycle = excluded.strikes_in_cycle,
       warnings = MAX(player_behavior.warnings, excluded.warnings),
       last_event_at = excluded.last_event_at,
       updated_at = excluded.updated_at`,
    )
    .bind(subjectId, marked ? 1 : 0, stage, cooldownUntil, strikes, warnings, now, now)
    .run()
    .catch(() => null);

  return { cooldownActive: cooldownUntil > now, cooldownUntil, penalty, marked };
}

// GET /api/ban?steamId=xxx
// 返回该玩家的封禁与行为惩罚状态 (客户端排队前校验 + 本地合并)
export async function handleBanStatus(url, env) {
  const steamId = String(url.searchParams.get("steamId") || "").trim();
  if (!isValidSteamId(steamId)) {
    return jsonResp({ ok: false, error: "Invalid steamId" }, 400);
  }
  const now = now0();
  let ban = null;
  let behavior = null;
  try {
    ban = await env.DB.prepare("SELECT banned, until_at, reason FROM player_bans WHERE steam_id = ?")
      .bind(steamId)
      .first();
  } catch (e) {
    console.warn(`[ban] 读取封禁失败: ${e && e.message ? e.message : e}`);
  }
  try {
    behavior = await env.DB.prepare(
      "SELECT marked, cooldown_stage, cooldown_until, strikes_in_cycle, warnings FROM player_behavior WHERE steam_id = ?",
    )
      .bind(steamId)
      .first();
  } catch (e) {
    console.warn(`[behavior] 读取行为状态失败: ${e && e.message ? e.message : e}`);
  }

  const banned = !!ban && !!ban.banned && (Number(ban.until_at) === 0 || Number(ban.until_at) > now);

  return jsonResp(
    {
      ok: true,
      banned,
      untilAt: ban ? Number(ban.until_at) || 0 : 0,
      reason: ban ? String(ban.reason || "") : "",
      hasBehavior: !!behavior,
      marked: behavior ? !!behavior.marked : false,
      cooldownUntil: behavior ? Number(behavior.cooldown_until) || 0 : 0,
      cooldownStage: behavior ? Number(behavior.cooldown_stage) || 0 : 0,
      strikesInCycle: behavior ? Number(behavior.strikes_in_cycle) || 0 : 0,
      warnings: behavior ? Number(behavior.warnings) || 0 : 0,
    },
    200,
  );
}
