// 战报分段清洗与合并策略
//
// 来源优先级:
//   1) 本人实报 (mySplits, 无 peer 标记) 永远优先于对手观测兜底 (oppSplits, peer=true)
//   2) 同源之间优先保留有效段数更多、估算段更少的那份
//   3) 任一方缺失/非法时优雅回退到另一方

export function parseSplitsArray(raw) {
  if (Array.isArray(raw)) return raw;
  if (!raw || typeof raw !== "string" || raw.length <= 2) return [];
  try {
    const parsed = JSON.parse(raw);
    return Array.isArray(parsed) ? parsed : [];
  } catch {
    return [];
  }
}

export function isPeerSplitsArray(arr) {
  return Array.isArray(arr) && arr.length > 0 && arr.every((it) => it && it.peer === true);
}

// 分段数组钳制: 最多 16 段, 单调性校验 (cumMs 严格递增, segMs <= cumMs)
// fromPeer=true 表示来自对手观测兜底, 写入 peer:true 以便合并时让位于本人实报
export function sanitizeSplitsJson(raw, { fromPeer = false } = {}) {
  const input = Array.isArray(raw) ? raw : parseSplitsArray(raw);
  if (!input.length) return "";
  const out = [];
  const limit = Math.min(input.length, 16);
  let prevCum = 0;
  for (let i = 0; i < limit; i++) {
    const it = input[i] || {};
    const key = String(it.key || "")
      .trim()
      .slice(0, 24)
      .toUpperCase();
    if (!key) continue;
    const segMs = parseInt(it.segMs, 10) || 0;
    const cumMs = parseInt(it.cumMs, 10) || 0;
    if (cumMs <= 0) continue;
    if (cumMs <= prevCum) {
      console.warn(`[report] 分段累计用时非递增, 丢弃该条 key=${key} cum=${cumMs} prev=${prevCum}`);
      continue;
    }
    if (segMs > cumMs) {
      console.warn(`[report] 分段单段耗时超过累计, 丢弃该条 key=${key} seg=${segMs} cum=${cumMs}`);
      continue;
    }
    prevCum = cumMs;
    const entry = {
      key: key,
      segMs: Math.max(0, segMs),
      cumMs: Math.max(0, cumMs),
      est: it.est === true || it.est === 1,
      reached: it.reached !== false,
    };
    if (it.nc === true || it.nc === 1 || key === "NADIR") entry.nc = true;
    const ne = parseInt(it.ne, 10) || 0;
    if (key === "NADIR" && ne > 0 && ne < cumMs) entry.ne = ne;
    if (fromPeer || it.peer === true) entry.peer = true;
    out.push(entry);
  }
  if (out.length === 0) return "";
  try {
    return JSON.stringify(out);
  } catch {
    return "";
  }
}

// 从两份同一玩家的分段 JSON 中选出更权威、更完整的一份
// 返回 JSON 字符串 (无有效数据时返回 "")
export function pickBetterSplits(existingRaw, incomingRaw) {
  const curArr = parseSplitsArray(existingRaw);
  const incArr = parseSplitsArray(incomingRaw);
  const curJson = curArr.length > 0 ? (typeof existingRaw === "string" ? existingRaw : JSON.stringify(curArr)) : "";
  const incJson = incArr.length > 0 ? (typeof incomingRaw === "string" ? incomingRaw : JSON.stringify(incArr)) : "";

  if (!incJson) return curJson;
  if (!curJson) return incJson;

  const curIsPeer = isPeerSplitsArray(curArr);
  const incIsPeer = isPeerSplitsArray(incArr);

  // 本人实报无条件优先于对手观测兜底
  if (curIsPeer && !incIsPeer) return incJson;
  if (!curIsPeer && incIsPeer) return curJson;

  // 同源比较: 段数多优先 -> 估算段少优先 -> JSON 更长优先
  if (incArr.length !== curArr.length) {
    return incArr.length > curArr.length ? incJson : curJson;
  }
  const curEst = curArr.filter((it) => it && it.est).length;
  const incEst = incArr.filter((it) => it && it.est).length;
  if (incEst !== curEst) {
    return incEst < curEst ? incJson : curJson;
  }
  return incJson.length > curJson.length ? incJson : curJson;
}

// ===== 攀爬曲线 (进度-时间) =====
//
// 线上格式: [[相对开赛毫秒 t, 进度千分比 p], ...]
//   - t 严格递增, 0 < t <= 12h; p 钳到 0..1000
//   - 最多 CURVE_MAX_POINTS 点, 超出时等距抽稀并保留首尾
//   - 至少 2 个点才有意义, 否则视为无曲线
// 仅用于网站绘图, 不参与签名与 ELO, 伪造没有收益; 这里只做长度与数值钳制
export const CURVE_MAX_POINTS = 400;
const CURVE_MAX_T_MS = 12 * 60 * 60 * 1000;

export function parseCurveArray(raw) {
  if (Array.isArray(raw)) return raw;
  if (!raw || typeof raw !== "string" || raw.length <= 2) return [];
  try {
    const parsed = JSON.parse(raw);
    return Array.isArray(parsed) ? parsed : [];
  } catch {
    return [];
  }
}

// 剔除孤立回退毛刺: 骤降后极短时间内恢复到原高位, 多为网络快照瞬时为 0 的脏采样
// 只处理起点不是持续下降段的骤降, 缓慢下坡/摔落后的真实回落原样保留
function dropIsolatedDips(pts, minDip = 100, maxRunMs = 5_000) {
  if (!Array.isArray(pts) || pts.length < 3) return pts;
  const out = [pts[0]];
  let i = 1;
  while (i < pts.length) {
    const prev = out[out.length - 1];
    const beforePrev = out.length >= 2 ? out[out.length - 2] : null;
    const cur = pts[i];
    const dip = prev[1] - cur[1];
    const sudden = !beforePrev || prev[1] >= beforePrev[1] - 1;
    if (dip < minDip || !sudden) {
      out.push(cur);
      i++;
      continue;
    }
    let j = i + 1;
    while (j < pts.length && pts[j][1] < prev[1] - minDip && pts[j][0] - cur[0] <= maxRunMs) {
      j++;
    }
    const recovered = j < pts.length && pts[j][0] - cur[0] <= maxRunMs && pts[j][1] >= prev[1] - minDip;
    if (recovered) {
      i = j;
      continue;
    }
    out.push(cur);
    i++;
  }
  return out;
}

// 清洗并压缩成 JSON 字符串; 非法/不足 2 点返回 ""
export function sanitizeCurveJson(raw) {
  const input = parseCurveArray(raw);
  if (input.length < 2) return "";
  const pts = [];
  let prevT = 0;
  for (let i = 0; i < input.length; i++) {
    const it = input[i];
    if (!Array.isArray(it) || it.length < 2) continue;
    const t = Math.round(Number(it[0]));
    const p = Math.round(Number(it[1]));
    if (!Number.isFinite(t) || !Number.isFinite(p)) continue;
    if (t <= prevT || t > CURVE_MAX_T_MS) continue;
    prevT = t;
    pts.push([t, Math.max(0, Math.min(1000, p))]);
  }
  const cleaned = dropIsolatedDips(pts);
  if (cleaned.length < 2) return "";

  let out = cleaned;
  if (out.length > CURVE_MAX_POINTS) {
    const src = out;
    out = [];
    for (let i = 0; i < CURVE_MAX_POINTS; i++) {
      out.push(src[Math.round((i * (src.length - 1)) / (CURVE_MAX_POINTS - 1))]);
    }
  }
  try {
    return JSON.stringify(out);
  } catch {
    return "";
  }
}

// 两份同一玩家曲线择优: 覆盖时间跨度更长者优先 (更接近完赛), 其次点数更多者
export function pickBetterCurve(existingRaw, incomingRaw) {
  const cur = parseCurveArray(existingRaw);
  const inc = parseCurveArray(incomingRaw);
  const curJson = cur.length >= 2 ? (typeof existingRaw === "string" ? existingRaw : JSON.stringify(cur)) : "";
  const incJson = inc.length >= 2 ? (typeof incomingRaw === "string" ? incomingRaw : JSON.stringify(inc)) : "";
  if (!incJson) return curJson;
  if (!curJson) return incJson;
  const curEnd = Number(cur[cur.length - 1][0]) || 0;
  const incEnd = Number(inc[inc.length - 1][0]) || 0;
  if (incEnd !== curEnd) return incEnd > curEnd ? incJson : curJson;
  return inc.length > cur.length ? incJson : curJson;
}

const VALID_CURVE_EVENT_KINDS = new Set(["death", "petrify", "down"]);
const CURVE_MAX_EVENTS = 32;

export function parseCurveEventsArray(raw) {
  if (Array.isArray(raw)) return raw;
  if (!raw || typeof raw !== "string" || raw.length <= 2) return [];
  try {
    const parsed = JSON.parse(raw);
    return Array.isArray(parsed) ? parsed : [];
  } catch {
    return [];
  }
}

export function sanitizeCurveEventsJson(raw) {
  const input = parseCurveEventsArray(raw);
  if (!input.length) return "";
  const out = [];
  for (let i = 0; i < input.length && out.length < CURVE_MAX_EVENTS; i++) {
    const it = input[i];
    if (!it || typeof it !== "object") continue;
    const k = String(it.k || it.type || "")
      .trim()
      .toLowerCase();
    if (!VALID_CURVE_EVENT_KINDS.has(k)) continue;
    const t = Math.round(Number(it.t));
    const p = Math.round(Number(it.p));
    if (!Number.isFinite(t) || t <= 0 || t > CURVE_MAX_T_MS) continue;
    if (!Number.isFinite(p)) continue;
    out.push({ k, t, p: Math.max(0, Math.min(1000, p)) });
  }
  if (!out.length) return "";
  out.sort((a, b) => a.t - b.t);
  try {
    return JSON.stringify(out);
  } catch {
    return "";
  }
}

export function pickBetterCurveEvents(existingRaw, incomingRaw) {
  const cur = parseCurveEventsArray(existingRaw);
  const inc = parseCurveEventsArray(incomingRaw);
  const curJson = cur.length ? (typeof existingRaw === "string" ? existingRaw : JSON.stringify(cur)) : "";
  const incJson = inc.length ? (typeof incomingRaw === "string" ? incomingRaw : JSON.stringify(inc)) : "";
  if (!incJson) return curJson;
  if (!curJson) return incJson;
  return inc.length > cur.length ? incJson : curJson;
}

// ===== 本局累计异常状态与昏迷/死亡统计 =====
// 格式: { downs, deaths, aff: { pet: 375, drw: 224, ... } } (不含负重 wt)
const VALID_AFF_KEYS = new Set([
  "inj",
  "hun",
  "cld",
  "poi",
  "crab",
  "cur",
  "drw",
  "hot",
  "thn",
  "spr",
  "web",
  "arr",
  "pet",
  "fly",
]);

export function parseAffStats(raw) {
  let obj = null;
  if (raw && typeof raw === "object" && !Array.isArray(raw)) {
    obj = raw;
  } else if (raw && typeof raw === "string" && raw.length > 2) {
    try {
      const parsed = JSON.parse(raw);
      if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) obj = parsed;
    } catch {
      return null;
    }
  }
  if (!obj) return null;
  if (obj.aff && typeof obj.aff === "object" && !Array.isArray(obj.aff) && "wt" in obj.aff) {
    const cleanAff = { ...obj.aff };
    delete cleanAff.wt;
    return { ...obj, aff: cleanAff };
  }
  return obj;
}

export function sanitizeAffStatsJson(raw, { fromPeer = false } = {}) {
  const input = parseAffStats(raw);
  if (!input) return "";
  const downs = Math.max(0, Math.min(999, Math.round(Number(input.downs) || 0)));
  const deaths = Math.max(0, Math.min(999, Math.round(Number(input.deaths) || 0)));
  const aff = {};
  let affKeys = 0;
  if (input.aff && typeof input.aff === "object" && !Array.isArray(input.aff)) {
    for (const [k, v] of Object.entries(input.aff)) {
      const key = String(k || "")
        .trim()
        .toLowerCase();
      if (!VALID_AFF_KEYS.has(key)) continue;
      const num = Math.max(0, Math.min(99999, Math.round(Number(v) || 0)));
      if (num > 0) {
        aff[key] = num;
        affKeys++;
      }
    }
  }
  const out = { downs, deaths, aff };
  if (fromPeer || input.peer === true) out.peer = true;
  if (fromPeer && downs === 0 && deaths === 0 && affKeys === 0) return "";
  try {
    return JSON.stringify(out);
  } catch {
    return "";
  }
}

function affStatsScore(obj) {
  if (!obj) return -1;
  let sum = (Number(obj.downs) || 0) * 10 + (Number(obj.deaths) || 0) * 10;
  if (obj.aff && typeof obj.aff === "object") {
    for (const v of Object.values(obj.aff)) sum += Number(v) || 0;
  }
  return sum;
}

export function pickBetterAffStats(existingRaw, incomingRaw) {
  const cur = parseAffStats(existingRaw);
  const inc = parseAffStats(incomingRaw);
  const curJson = cur ? (typeof existingRaw === "string" ? existingRaw : JSON.stringify(cur)) : "";
  const incJson = inc ? (typeof incomingRaw === "string" ? incomingRaw : JSON.stringify(inc)) : "";
  if (!incJson) return curJson;
  if (!curJson) return incJson;
  const curPeer = cur.peer === true;
  const incPeer = inc.peer === true;
  if (curPeer && !incPeer) return incJson;
  if (!curPeer && incPeer) return curJson;
  return affStatsScore(inc) >= affStatsScore(cur) ? incJson : curJson;
}

// 群系路线代码清洗 (如 "SRMV" / "STAG", 仅保留合法大写字母, 最长 8 位)
export function sanitizeBiomeCode(raw) {
  const s = String(raw || "")
    .trim()
    .toUpperCase()
    .replace(/[^A-Z]/g, "")
    .slice(0, 8);
  return s;
}

// 段名 -> 群系槽位号 (0 海岸 / 1 雨林|森蕈 / 2 雪山|方山 / 3 火山|雾沼 / 4 熔炉|城塞)
// 4 位路线码只取前 4 槽位 (第 4 槽位为 V 或 G, 与客户端 PcsrBiomes.SignatureFromKeys 一致)
const BIOME_SLOT = {
  SHORE: 0,
  TROPICS: 1,
  ROOTS: 1,
  ALPINE: 2,
  MESA: 2,
  CALDERA: 3,
  GLOOM: 3,
  "THE KILN": 4,
  "THE CITADEL": 4,
};
const SLOT_SIG = {
  SHORE: "S",
  TROPICS: "T",
  ROOTS: "R",
  ALPINE: "A",
  MESA: "M",
  CALDERA: "V",
  GLOOM: "G",
  "THE KILN": "K",
  "THE CITADEL": "W",
};

// 从分段 JSON 反推 4 槽位群系路线码 (如 STAG)
// 用于纠正旧版客户端按当前地图槽位重算造成的错误群系代码
export function deriveBiomeCodeFromSplits(rawSplits) {
  const arr = parseSplitsArray(rawSplits);
  if (!arr.length) return "";
  const slots = ["X", "X", "X", "X"];
  for (const it of arr) {
    const key = String((it && it.key) || "")
      .trim()
      .toUpperCase();
    const slot = BIOME_SLOT[key];
    if (slot === undefined) continue;
    if (slots[slot] === "X") slots[slot] = SLOT_SIG[key];
  }
  const code = slots.join("");
  return code.indexOf("X") >= 0 ? "" : code;
}

// 精确结束原因白名单清洗
const VALID_END_REASONS = new Set(["summit", "loser_died", "loser_forfeit", "loser_timeout", "loser_left", "loser_dc"]);

export function sanitizeEndReason(raw) {
  const s = String(raw || "")
    .trim()
    .toLowerCase();
  return VALID_END_REASONS.has(s) ? s : "";
}

// 从两方上报的结束原因中挑选最可信的一项 (非登顶局优先采纳败方本人原因)
export function pickBetterEndReason({ winnerFinished, winnerReason, loserReason }) {
  if (winnerFinished) return "summit";
  const l = sanitizeEndReason(loserReason);
  const w = sanitizeEndReason(winnerReason);
  // 败方本人清楚自己是阵亡、点击投降还是主动退游, 优先采信
  if (l && l !== "summit") return l;
  if (w && w !== "summit") return w;
  return l || w || "";
}

// 真实锚点链各段代价权值数组清洗 (如 [1591, 1630, 2200, 1218, 1773])
// 仅保留 1..8 个正整数, 返回紧凑 JSON 字符串; 非法输入返回 ""
export function sanitizeSegmentWeightsJson(raw) {
  let arr = raw;
  if (typeof raw === "string") {
    if (raw.length <= 2) return "";
    try {
      arr = JSON.parse(raw);
    } catch {
      return "";
    }
  }
  if (!Array.isArray(arr) || arr.length < 2 || arr.length > 9) return "";
  // 新直线轴格式: 以 0 开头的累计千分比边界数组 [0, ..., 1000], 严格递增
  if (Number(arr[0]) === 0) {
    const out = [];
    let prev = -1;
    for (let i = 0; i < arr.length; i++) {
      const n = Math.round(Number(arr[i]));
      if (!Number.isFinite(n) || n <= prev || n > 1000) return "";
      prev = n;
      out.push(n);
    }
    if (out[out.length - 1] !== 1000) return "";
    return JSON.stringify(out);
  }
  // 旧格式: 各段代价权值 (全正整数)
  const out = [];
  for (let i = 0; i < arr.length; i++) {
    const n = Math.round(Number(arr[i]));
    if (!Number.isFinite(n) || n <= 0 || n > 1000000) return "";
    out.push(n);
  }
  try {
    return JSON.stringify(out);
  } catch {
    return "";
  }
}

export function parseSegmentWeights(raw) {
  if (Array.isArray(raw)) {
    if (!raw.length) return null;
    return raw.every((n) => typeof n === "number" && Number.isFinite(n) && (n > 0 || (n === 0 && raw[0] === 0)));
  }
  if (!raw || typeof raw !== "string" || raw.length <= 2) return null;
  try {
    const parsed = JSON.parse(raw);
    if (!Array.isArray(parsed) || parsed.length < 2) return null;
    const ok = parsed.every(
      (n) => typeof n === "number" && Number.isFinite(n) && (n > 0 || (n === 0 && parsed[0] === 0)),
    );
    return ok ? parsed : null;
  } catch {
    return null;
  }
}
