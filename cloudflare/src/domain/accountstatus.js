// 玩家档案"账号状态"聚合: 封禁 / 行为冷却 / 观察标记 / 漏洞证据统计
// 状态码只给枚举, 具体文案由模组与网页端各自本地化

export function activeBanOf(ban, now) {
  if (!ban || !Number(ban.banned)) return null;
  const untilAt = Number(ban.until_at) || 0;
  if (untilAt !== 0 && untilAt <= now) return null;
  return { untilAt, permanent: untilAt === 0, reason: String(ban.reason || "") };
}

export async function buildAccountStatus(db, steamId, now = Date.now()) {
  const [ban, behavior, integrityRows] = await Promise.all([
    db
      .prepare("SELECT banned, until_at, reason FROM player_bans WHERE steam_id = ?")
      .bind(steamId)
      .first()
      .catch(function () {
        return null;
      }),
    db
      .prepare(
        "SELECT marked, cooldown_stage, cooldown_until, strikes_in_cycle, warnings, last_event_at FROM player_behavior WHERE steam_id = ?",
      )
      .bind(steamId)
      .first()
      .catch(function () {
        return null;
      }),
    db
      .prepare(
        `SELECT exploit_kinds, reason, force_win_events, suspicious, blocking, created_at
         FROM match_integrity
         WHERE submitter_steam_id = ? AND (exploit_kinds <> '' OR suspicious <> 0 OR force_win_events > 0)
         ORDER BY created_at DESC LIMIT 500`,
      )
      .bind(steamId)
      .all()
      .catch(function () {
        return { results: [] };
      }),
  ]);

  const activeBan = activeBanOf(ban, now);
  const cooldownUntil = behavior ? Number(behavior.cooldown_until) || 0 : 0;
  const cooldownActive = cooldownUntil > now;
  const marked = !!(behavior && Number(behavior.marked));

  let status = "good";
  let reason = "";
  let untilAt = 0;
  let remainingMs = 0;

  if (activeBan) {
    status = "banned";
    reason = activeBan.reason;
    untilAt = activeBan.untilAt;
    remainingMs = untilAt > 0 ? untilAt - now : 0;
  } else if (cooldownActive) {
    status = "cooldown";
    reason = "";
    untilAt = cooldownUntil;
    remainingMs = cooldownUntil - now;
  } else if (marked) {
    status = "marked";
  }

  const kindCounts = new Map();
  let hardHits = 0;
  let forceWinRows = 0;
  let suspiciousRows = 0;
  let forceWinEvents = 0;
  let lastExploitAt = 0;
  let lastExploitKinds = [];
  let lastForceWinAt = 0;
  let lastReasons = [];
  let lastRecordAt = 0;
  let lastSuspiciousAt = 0;
  let lastSuspiciousReasons = [];

  for (const r of integrityRows.results || []) {
    const ts = Number(r.created_at) || 0;
    const isSuspicious = !!Number(r.suspicious);
    if (isSuspicious) suspiciousRows++;

    const fw = Number(r.force_win_events) || 0;
    forceWinEvents += fw;
    if (fw > 0 && ts > lastForceWinAt) lastForceWinAt = ts;

    // 非漏洞类的观测原因 (时钟比/速度/传送等), 供独立行展示
    const exploitTags = String(r.exploit_kinds || "")
      .split("+")
      .map((s) => s.trim())
      .filter(Boolean)
      .map((k) => "exploit:" + k);

    // 最近一条观测/异常记录 (含漏洞/时钟/传送/体力等全部可疑原因)
    if (isSuspicious && ts > lastSuspiciousAt) {
      lastSuspiciousAt = ts;
      const allReasons = String(r.reason || "")
        .split(",")
        .map((s) => s.trim())
        .filter((s) => s && s !== "exploit")
        .concat(exploitTags);
      lastSuspiciousReasons = Array.from(new Set(allReasons)).slice(0, 6);
    }

    // 最近一条硬证据记录 (漏洞封堵命中 或 强胜信号)
    const kinds = String(r.exploit_kinds || "")
      .split("+")
      .map(function (s) {
        return s.trim();
      })
      .filter(Boolean);
    const isClockSpeedup = String(r.reason || "").indexOf("clock_speedup") >= 0;
    if (kinds.length > 0 || fw > 0 || isClockSpeedup) {
      if (kinds.length > 0 || isClockSpeedup) hardHits++;
      if (isClockSpeedup && ts > lastExploitAt) lastExploitAt = ts;
      if (fw > 0) forceWinRows++;
      if (kinds.length > 0 && ts > lastExploitAt) {
        lastExploitAt = ts;
        lastExploitKinds = kinds.slice();
      }
      for (const k of kinds) kindCounts.set(k, (kindCounts.get(k) || 0) + 1);
    }

    if (ts > lastRecordAt) {
      lastRecordAt = ts;
      const tags = exploitTags.length
        ? exploitTags
        : String(r.reason || "")
            .split(",")
            .map((s) => s.trim())
            .filter(Boolean);
      lastReasons = tags.slice(0, 6);
    }
  }

  const kindBreakdown = Array.from(kindCounts.entries())
    .map(function (entry) {
      return { kind: entry[0], count: entry[1] };
    })
    .sort(function (a, b) {
      return b.count - a.count || a.kind.localeCompare(b.kind);
    });

  return {
    status,
    reason,
    banned: !!activeBan,
    permanent: !!(activeBan && activeBan.permanent),
    banUntilAt: activeBan ? activeBan.untilAt : 0,
    cooldownUntil,
    cooldownActive,
    remainingMs,
    cooldownStage: behavior ? Number(behavior.cooldown_stage) || 0 : 0,
    marked,
    warnings: behavior ? Number(behavior.warnings) || 0 : 0,
    strikesInCycle: behavior ? Number(behavior.strikes_in_cycle) || 0 : 0,
    updatedAt: now,
    exploitStats: {
      hardHits,
      // blockingHits 字段历史上口径为"含强胜信号的局数", 保留兼容旧模组; 新前端使用 forceWinRows
      blockingHits: forceWinRows,
      forceWinRows,
      suspiciousRows,
      forceWinEvents,
      lastExploitAt,
      lastExploitKinds,
      lastForceWinAt,
      kinds: kindBreakdown,
      lastRecordAt,
      lastReasons,
      lastSuspiciousAt,
      lastSuspiciousReasons,
    },
  };
}
