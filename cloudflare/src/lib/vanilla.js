// PCSR 房间权威核验: 向自己的 VPS Go live-server 拉取真实房间快照
// (原先查询原版 RANKED followme-peak 后端, 自 PCSR 房间独立部署后已不适用; 原版 RANKED 官方接口不再由本模块调用)
import config from "../../../shared/cloud-endpoints.json" with { type: "json" };

const VERIFY_TIMEOUT_MS = 4000;

// 核验快照缓存 (终局/归档房 15s, 进行中的房 2s, 支持阶梯重试)
const TERMINAL_CACHE_TTL_MS = 15000;
const TRANSIENT_CACHE_TTL_MS = 2000;
const TERMINAL_STATUSES = new Set(["finished", "ended", "completed", "cancelled", "closed"]);
const _cache = new Map();

const _warned = new Set();
function warnOnce(tag, message) {
  if (_warned.has(tag)) return;
  _warned.add(tag);
  console.warn(`[room-verify] ${tag}: ${message}`);
}

function cacheTtlForRace(race) {
  const status = String((race && race.status) || "")
    .trim()
    .toLowerCase();
  return TERMINAL_STATUSES.has(status) ? TERMINAL_CACHE_TTL_MS : TRANSIENT_CACHE_TTL_MS;
}

function resolveVpsOrigin(env) {
  const fromEnv = String((env && env.PCSR_LIVE_ORIGIN) || "")
    .trim()
    .replace(/\/+$/, "");
  if (fromEnv) return fromEnv;
  const primary = String(config.primary || "").trim();
  const relays = Array.isArray(config.relays) ? config.relays : [];
  const candidates = [primary, ...relays].filter((u) => u && typeof u === "string" && !u.includes(".workers.dev"));
  return (candidates[0] || "https://pcsr.dbjd.cafenya.top").replace(/\/+$/, "");
}

// 从 VPS Go 服务拉取含墓碑/归档的权威快照 (走 Caddy /rp 反代, 落到 /internal/races/{code})
export async function fetchRaceState(env, inviteCode) {
  const key = String(inviteCode || "").toUpperCase();
  if (!key) return { data: null, reason: "empty-invite-code" };

  const now = Date.now();
  const hit = _cache.get(key);
  if (hit && now - hit.at < hit.ttl) return { data: hit.data, reason: null };

  const origin = resolveVpsOrigin(env);
  const headers = { Accept: "application/json" };
  // Go 服务若开启 PCSR_RANKED_REQUIRE_KEY (默认 true), 传与客户端一致的公开 API Key
  headers["X-API-Key"] = (env && env.PCSR_RANKED_API_KEY) || "FMP_2024_PEAK_CLIMB_AUTH_v1_7B8C9D2E";

  try {
    const resp = await fetch(`${origin}/rp/internal/races/${encodeURIComponent(key)}`, {
      method: "GET",
      headers,
      signal: AbortSignal.timeout(VERIFY_TIMEOUT_MS),
    });
    if (resp.status === 404) {
      return { data: null, reason: "room-not-found-on-vps" };
    }
    if (!resp.ok) {
      return { data: null, reason: `vps-http-${resp.status}` };
    }
    const data = await resp.json();
    if (!data || !data.race) return { data: null, reason: "vps-no-race" };

    _cache.set(key, { at: now, ttl: cacheTtlForRace(data.race), data });
    if (_cache.size > 200) {
      const oldest = _cache.keys().next();
      if (!oldest.done) _cache.delete(oldest.value);
    }
    return { data, reason: null };
  } catch (err) {
    warnOnce("fetch-failed", `VPS 房态请求异常: ${err && err.message ? err.message : err}`);
    return { data: null, reason: "vps-fetch-error" };
  }
}

export function inspectRaceRules(race) {
  if (!race) return { dirty: false, reason: "" };
  const reasons = [];
  const cr = race.customRules;
  if (cr && typeof cr === "object") {
    const items = cr.items && typeof cr.items === "object" ? Object.keys(cr.items) : [];
    const settings = cr.settings && typeof cr.settings === "object" ? Object.keys(cr.settings) : [];
    const n = items.length + settings.length;
    if (n > 0) reasons.push(`custom_rules_x${n}`);
  }
  if (race.reviveDead === true || race.reviveDead === 1 || race.reviveDead === "true") reasons.push("revive_dead");
  return { dirty: reasons.length > 0, reason: reasons.join("+") };
}

// 与客户端 RoomMagicCodec.TryParseCore 完全一致的魔数解析
const PCSR_MAGIC_BASE = 150000;
const PCSR_RATED_SPAN = 30;
const PCSR_PLAYSTYLE_SPAN = 60;
const PCSR_MAGIC_SPAN = 180;

export function parsePcsrMagicAutoEndMs(v) {
  const n = Number(v);
  if (!Number.isInteger(n)) return null;
  const offset = n - PCSR_MAGIC_BASE;
  if (offset < 0 || offset >= PCSR_MAGIC_SPAN) return null;

  const playstyle = Math.floor(offset / PCSR_PLAYSTYLE_SPAN);
  if (playstyle < 0 || playstyle > 2) return null;

  const within = offset % PCSR_PLAYSTYLE_SPAN;
  const rated = within < PCSR_RATED_SPAN;
  const eff = rated ? within : within - PCSR_RATED_SPAN;
  const format = Math.floor(eff / 10);
  const ascent = (eff % 10) - 1;
  if (format < 0 || format > 2) return null;

  const inRange =
    format === 0
      ? ascent >= -1 && ascent <= 0
      : format === 1
        ? ascent >= 1 && ascent <= 8
        : ascent >= -1 && ascent <= 8;
  if (!inRange) return null;

  return { rated, playstyle, format, ascent };
}

export function isPcsrMagicAutoEndMs(v) {
  const parsed = parsePcsrMagicAutoEndMs(v);
  return !!(parsed && parsed.rated);
}

export function checkPcsrRoomIdentityFromState(state) {
  if (!state || !state.data || !state.data.race) {
    return {
      available: false,
      isPcsr: false,
      rated: false,
      playstyle: null,
      format: null,
      ascent: null,
      reason: (state && state.reason) || "upstream-unavailable",
    };
  }
  const autoEndMs = state.data.race.autoEndMs;
  const parsed = parsePcsrMagicAutoEndMs(autoEndMs);
  if (!parsed) {
    return {
      available: true,
      isPcsr: false,
      rated: false,
      playstyle: null,
      format: null,
      ascent: null,
      reason: "not_pcsr_room",
      autoEndMs,
    };
  }
  if (!parsed.rated) {
    return {
      available: true,
      isPcsr: false,
      rated: false,
      playstyle: parsed.playstyle,
      format: parsed.format,
      ascent: parsed.ascent,
      reason: "unrated_pcsr_room",
      autoEndMs,
    };
  }
  return {
    available: true,
    isPcsr: true,
    rated: true,
    playstyle: parsed.playstyle,
    format: parsed.format,
    ascent: parsed.ascent,
    reason: "",
    autoEndMs,
  };
}

export async function checkPcsrRoomIdentity(env, inviteCode) {
  const state = await fetchRaceState(env, inviteCode);
  return checkPcsrRoomIdentityFromState(state);
}

export function checkRaceRulesFromState(state) {
  if (!state || !state.data || !state.data.race) {
    return { available: false, dirty: false, reason: (state && state.reason) || "upstream-unavailable" };
  }
  const rules = inspectRaceRules(state.data.race);
  return { available: true, dirty: rules.dirty, reason: rules.reason };
}

export async function checkRaceRulesOnly(env, inviteCode) {
  const state = await fetchRaceState(env, inviteCode);
  return checkRaceRulesFromState(state);
}

const VPS_TIE_TOLERANCE_MS = 16;
// 客户端声称完赛用时 vs VPS 服务端记录的 totalMs 容差 (覆盖帧采样与浮点舍入, 防止改包伪造极短用时)
const VPS_DURATION_CLAIM_TOLERANCE_MS = 3000;

// 玩家结算后几秒内会自动退房回主菜单 (removed=true), 但完赛/投降/死亡事实仍然保留在快照/归档中,
// 因此判断"是否完赛/是否主动认输"绝不能过滤 removed
function isFinishedTimed(p) {
  return !!(p && (p.state === "finished" || p.finishReason === "completed") && Number(p.totalMs) > 0);
}

// 基于 VPS 权威快照做交叉核验:
// - 比双方服务端记录的真实完赛用时 totalMs (不比 HTTP 到达先后)
// - 客户端声称的完赛用时 durationMs 若与 VPS totalMs 严重不符, 直接判拒绝 (防改包虚报)
// - 覆盖不登顶的正常胜局: 对手服务端确认阵亡 (deaths>0) / 对手主动退房 removed / 对手 45s 无活跃 liveStale
export function verifyWithVanillaRaceState(state, inviteCode, playerA, playerB, expectedSeed, reporterDurationMs = 0) {
  if (!state || !state.data) {
    return {
      verified: false,
      reason: (state && state.reason) || "upstream-unavailable",
    };
  }
  const data = state.data;
  const race = data.race;
  const participants = data.participants || [];
  if (!race) return { verified: false, reason: "vps-no-race" };

  const pA = participants.find((p) => p.steamId === playerA);
  if (!pA) return { verified: false, reason: "reporter-not-in-room-snapshot" };

  if (Number(race.seed) !== Number(expectedSeed)) {
    return {
      verified: false,
      reason: `seed-mismatch(${race.seed}!=${expectedSeed})`,
    };
  }

  const rules = inspectRaceRules(race);
  if (rules.dirty) {
    console.log(`[room-verify] 规则非原版 room=${inviteCode} reason=${rules.reason} status=${race.status}`);
    return { verified: false, dirtyRules: true, reason: `dirty-rules(${rules.reason})` };
  }

  // 上报方声称已登顶 (durationMs>0): VPS 必须有对应 finished 记录且用时吻合
  if (Number(reporterDurationMs) > 0) {
    if (!isFinishedTimed(pA)) {
      return { verified: false, reason: `reporter-claims-finish-but-vps-${pA.removed ? "removed" : pA.state}` };
    }
    if (Math.abs(Number(pA.totalMs) - Number(reporterDurationMs)) > VPS_DURATION_CLAIM_TOLERANCE_MS) {
      return {
        verified: false,
        reason: `duration-mismatch(vps=${pA.totalMs},claim=${reporterDurationMs})`,
      };
    }
  }

  const pB = participants.find((p) => p.steamId === playerB);

  // 1) 主动投降/弃权属硬结论 (aborted 或 died/deaths>0), 与收房超时的 timeout dnf 严格区分
  const reasonA = String(pA.finishReason || "").toLowerCase();
  const reasonB = String(pB && pB.finishReason ? pB.finishReason : "").toLowerCase();
  const pBForfeit = !!(
    pB &&
    (reasonB === "aborted" || (pB.state === "dnf" && reasonB === "died" && Number(pB.deaths || 0) > 0))
  );
  const pAForfeit = !!(
    pA &&
    (reasonA === "aborted" || (pA.state === "dnf" && reasonA === "died" && Number(pA.deaths || 0) > 0))
  );
  if (pBForfeit && !pAForfeit) {
    return { verified: true, winnerSteamId: playerA, method: "vps_opponent_forfeit" };
  }
  if (pAForfeit && !pBForfeit) {
    return { verified: false, reason: "reporter-forfeit-or-died" };
  }

  // 2) 双方均已完赛: 按服务端 totalMs 比快慢 (与网络到达先后无关)
  if (isFinishedTimed(pA) && isFinishedTimed(pB)) {
    const ta = Number(pA.totalMs);
    const tb = Number(pB.totalMs);
    if (Math.abs(ta - tb) <= VPS_TIE_TOLERANCE_MS) {
      return { verified: false, tie: true, reason: `vps_time_tie(${ta}~${tb})` };
    }
    return {
      verified: true,
      winnerSteamId: ta < tb ? playerA : playerB,
      durationMs: ta < tb ? ta : tb,
      method: "vps_finish_time_cross_check",
    };
  }

  // 3) 只有一方有服务端完赛用时: 完赛者胜
  if (isFinishedTimed(pA)) {
    return {
      verified: true,
      winnerSteamId: playerA,
      durationMs: Number(pA.totalMs),
      method: "vps_finish_time_cross_check",
    };
  }
  if (isFinishedTimed(pB)) {
    return {
      verified: true,
      winnerSteamId: playerB,
      durationMs: Number(pB.totalMs),
      method: "vps_finish_time_cross_check",
    };
  }

  // 4) 均未登顶: 对手服务端硬证据判本机胜
  if (pA.removed && reasonA !== "aborted" && reasonA !== "died" && pA.state !== "dnf" && !isFinishedTimed(pA)) {
    return { verified: false, reason: "reporter-left-room-first" };
  }
  if (race.status === "lobby") {
    return { verified: false, reason: "room-still-in-lobby" };
  }

  // 5) 对手服务端确认阵亡 (Go Finish(died) 已保证 deaths>=1)
  if (pB && pB.state === "dnf" && Number(pB.deaths || 0) > 0 && pA.state !== "dnf") {
    return { verified: true, winnerSteamId: playerA, method: "vps_opponent_dnf_deaths" };
  }

  // 6) 对手主动离开房间 (HTTP leave/kick 写入的 removed 墓碑)
  if (pB && pB.removed === true && pA.state !== "dnf") {
    return { verified: true, winnerSteamId: playerA, method: "opponent_removed" };
  }
  if (!pB && pA.state === "finished" && pB !== undefined) {
    return { verified: true, winnerSteamId: playerA, method: "opponent_absent" };
  }

  // 7) 对手杀进程/断网超过 45s 无任何活跃包 (VPS 服务端 lastSeen 判定)
  if (pB && pB.liveStale === true && pA.state !== "dnf") {
    return { verified: true, winnerSteamId: playerA, method: "opponent_absent" };
  }

  return {
    verified: false,
    reason: `no-rule-matched(A=${pA.state},B=${pB ? (pB.removed ? "removed" : pB.state) : "absent"},status=${race.status})`,
  };
}

export async function verifyWithVanillaRaceServer(env, inviteCode, playerA, playerB, expectedSeed) {
  const state = await fetchRaceState(env, inviteCode);
  return verifyWithVanillaRaceState(state, inviteCode, playerA, playerB, expectedSeed);
}
