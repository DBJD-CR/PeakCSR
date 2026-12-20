import { esc } from "./dom.js";
import { clockMs } from "./format.js";
import { biomeByKey, resolveProgressSegments } from "./game.js";

// 攀登曲线共享组件 (Canvas 2D 高清渲染 + 群系背景色带 + 营火/峰顶旗帜 + 框选缩放/平移/右键还原)
// 同时服务于:
//   1) 战报详情抽屉 (历史对局, 支持真实曲线采样与旧局分段点自动重构)
//   2) 实时观战卡片 (0 延迟随 SSE 推送平滑生长, 严守盲打防剧透红线)

const CAMPFIRE_CHIP_SVG = `<svg class="climb-chip-fire" viewBox="0 0 18 18" fill="none" aria-hidden="true">
  <path d="M9 2.2c1.8 2.6 4.4 4.3 4.4 7.7a4.4 4.4 0 0 1-8.8 0c0-1.9 1-3.6 2-4.6 0 1.4.9 2.2 1.4 2.4-.2-1.8 0-3.7 1-5.5Z" fill="#ff8a2b"/>
  <path d="M9 6.6c1 1.4 2.1 2.4 2.1 4.1a2.1 2.1 0 0 1-4.2 0c0-1 .5-2 1.1-2.6 0 .8.4 1.1.7 1.3 0-.9 0-1.9.3-2.8Z" fill="#ffe49e"/>
  <path d="M4.2 15.6 13.8 13M4.2 13 13.8 15.6" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"/>
</svg>`;

const PETRIFY_CHIP_HTML = `<i class="climb-chip-mask" style="-webkit-mask-image:url('./assets/status/Petrify.png');mask-image:url('./assets/status/Petrify.png');color:#858CAB" aria-hidden="true"></i>`;
const DEATH_CHIP_HTML = `<img class="climb-chip-img" src="./assets/status/Dead.png" alt="" decoding="async">`;
const DOWN_CHIP_HTML = `<i class="climb-chip-mask" style="-webkit-mask-image:url('./assets/status/Drowsy.png');mask-image:url('./assets/status/Drowsy.png');color:#FF5CA4" aria-hidden="true"></i>`;

const EVENT_TYPE_META = {
  petrify: { label: "石化", chipClass: "is-petrify", svg: PETRIFY_CHIP_HTML, color: "#858CAB" },
  death: { label: "死亡", chipClass: "is-death", svg: DEATH_CHIP_HTML, color: "#ff6b5c" },
  down: { label: "倒地", chipClass: "is-down", svg: DOWN_CHIP_HTML, color: "#ff5ca4" }
};

// 预加载原版死亡图标供 Canvas 节点直接绘制 (Node 单测环境下无 Image 时安全跳过)
let deadIconImg = null;
let deadIconReady = false;
const deadIconListeners = new Set();

function ensureDeadIconLoaded(onReady) {
  if (typeof Image === "undefined") return null;
  if (deadIconReady) return deadIconImg;
  if (typeof onReady === "function") deadIconListeners.add(onReady);
  if (!deadIconImg) {
    const img = new Image();
    img.decoding = "async";
    img.onload = () => {
      deadIconReady = true;
      for (const fn of deadIconListeners) {
        try { fn(); } catch {}
      }
      deadIconListeners.clear();
    };
    img.src = "./assets/status/Dead.png";
    deadIconImg = img;
  }
  return null;
}

function formatAxisTime(ms, showSeconds = false) {
  const raw = Math.max(0, Math.round(Number(ms) || 0));
  const totalSec = Math.floor(raw / 1000);
  const h = Math.floor(totalSec / 3600);
  const m = Math.floor((totalSec % 3600) / 60);
  const s = totalSec % 60;
  const pad = (v) => String(v).padStart(2, "0");
  if (h > 0) return `${h}:${pad(m)}:${pad(s)}`;
  if (showSeconds || totalSec < 60) return `${m}:${pad(s)}`;
  return `${m}:${pad(s)}`;
}

function formatCompactDur(ms) {
  const raw = Number(ms) || 0;
  if (raw <= 0) return "";
  const totalSec = Math.floor(raw / 1000);
  const h = Math.floor(totalSec / 3600);
  const m = Math.floor((totalSec % 3600) / 60);
  const s = totalSec % 60;
  const pad = (v) => String(v).padStart(2, "0");
  return h > 0 ? `${h}:${pad(m)}:${pad(s)}` : `${m}:${pad(s)}`;
}

// 解析 CSS 变量 (如 "var(--biome-3)") 为可给 Canvas 使用的实际颜色字符串
function resolveCssColor(value, fallback = "#64748b") {
  const raw = String(value || "").trim();
  if (!raw) return fallback;
  const match = raw.match(/^var\((--[^,)]+)(?:,\s*([^)]+))?\)$/);
  if (match) {
    const computed = getComputedStyle(document.documentElement).getPropertyValue(match[1]).trim();
    return computed || (match[2] ? match[2].trim() : fallback);
  }
  return raw;
}

// 将 #RRGGBB 或 rgb(...) 转为带透明度的 rgba(...)
function withAlpha(color, alpha) {
  const c = String(color || "").trim();
  const a = Math.max(0, Math.min(1, Number(alpha) || 0));
  const hex = c.match(/^#([0-9a-f]{3}|[0-9a-f]{6})$/i);
  if (hex) {
    let h = hex[1];
    if (h.length === 3) h = h.split("").map((ch) => ch + ch).join("");
    const r = parseInt(h.slice(0, 2), 16);
    const g = parseInt(h.slice(2, 4), 16);
    const b = parseInt(h.slice(4, 6), 16);
    return `rgba(${r},${g},${b},${a})`;
  }
  const rgb = c.match(/^rgba?\((\d+)[,\s]+(\d+)[,\s]+(\d+)/i);
  if (rgb) {
    return `rgba(${rgb[1]},${rgb[2]},${rgb[3]},${a})`;
  }
  return c;
}

// 剔除孤立回退毛刺: 骤降后短时间内恢复到原高位 (网络快照瞬时为 0 等脏采样)
// 只处理起点不是持续下降段的骤降, 缓慢下坡/持续回落原样保留
function dropIsolatedDips(pts, { minDip = 100, maxRunMs = 30_000 } = {}) {
  if (!Array.isArray(pts) || pts.length < 3) return pts;
  const out = [pts[0]];
  let i = 1;
  while (i < pts.length) {
    const prev = out[out.length - 1];
    const beforePrev = out.length >= 2 ? out[out.length - 2] : null;
    const cur = pts[i];
    const dip = prev[1] - cur[1];
    // 毛刺起点必须是局部高位; 若 prev 本身处于下降途中, 视为正常回落
    const sudden = !beforePrev || prev[1] >= beforePrev[1] - 1;
    if (dip < minDip || !sudden) {
      out.push(cur);
      i += 1;
      continue;
    }
    // 连续低位段: 若在短时间窗内回到原高位附近, 整段视为脏采样丢弃
    let j = i + 1;
    while (j < pts.length && pts[j][1] < prev[1] - minDip && pts[j][0] - cur[0] <= maxRunMs) {
      j += 1;
    }
    const recovered = j < pts.length
      && pts[j][0] - cur[0] <= maxRunMs
      && pts[j][1] >= prev[1] - minDip;
    if (recovered) {
      i = j;
      continue;
    }
    out.push(cur);
    i += 1;
  }
  return out;
}

// 清洗原始 [[t, p], ...] 点列, 确保 t 递增、p 在 0..1000 且以原点起步
// monotonic=true 时强制进度不回退; dropSpikes=true 时剔除单点骤降后恢复的毛刺
function normalizePoints(raw, { monotonic = false, dropSpikes = false } = {}) {
  if (!Array.isArray(raw) || !raw.length) return [];
  let out = [];
  for (const item of raw) {
    if (!Array.isArray(item) || item.length < 2) continue;
    const t = Math.round(Number(item[0]));
    const p = Math.round(Number(item[1]));
    if (!Number.isFinite(t) || !Number.isFinite(p) || t < 0) continue;
    const clampedP = Math.max(0, Math.min(1000, p));
    if (out.length && t <= out[out.length - 1][0]) {
      if (t === out[out.length - 1][0]) out[out.length - 1][1] = clampedP;
      continue;
    }
    out.push([t, clampedP]);
  }
  if (dropSpikes) out = dropIsolatedDips(out);
  if (monotonic && out.length) {
    let peak = out[0][1];
    for (let i = 1; i < out.length; i += 1) {
      if (out[i][1] < peak) out[i][1] = peak;
      else peak = out[i][1];
    }
  }
  if (out.length && out[0][0] > 0) {
    out.unshift([0, 0]);
  }
  return out;
}

// 在递增点列上按时间 t 线性插值进度 (返回 0..1000; 越界则返回 null)
function sampleProgressAt(points, t) {
  if (!points || !points.length) return null;
  if (t < points[0][0] || t > points[points.length - 1][0]) return null;
  if (points.length === 1) return points[0][1];
  let lo = 0;
  let hi = points.length - 1;
  while (lo + 1 < hi) {
    const mid = (lo + hi) >> 1;
    if (points[mid][0] <= t) lo = mid;
    else hi = mid;
  }
  const [t0, p0] = points[lo];
  const [t1, p1] = points[hi];
  if (t1 <= t0) return p1;
  const ratio = (t - t0) / (t1 - t0);
  return p0 + (p1 - p0) * ratio;
}

// 找到点列首次达到目标进度 permille 的插值时间
function findFirstCrossingTime(points, targetPermille) {
  if (!points || points.length < 2) return null;
  for (let i = 1; i < points.length; i += 1) {
    const [t0, p0] = points[i - 1];
    const [t1, p1] = points[i];
    if (p1 >= targetPermille && p0 <= targetPermille) {
      if (p1 === p0) return t1;
      const r = (targetPermille - p0) / (p1 - p0);
      return Math.round(t0 + (t1 - t0) * r);
    }
  }
  return null;
}

// 把一条 split 匹配到 segments 中的对应段索引
function matchSplitSegmentIndex(splitKey, segments, fallbackIndex) {
  const info = biomeByKey(splitKey);
  if (info) {
    const sig = info.sig.toUpperCase();
    const hit = segments.findIndex((s) => s.sig && s.sig.toUpperCase() === sig);
    if (hit >= 0) return hit;
  }
  if (fallbackIndex >= 0 && fallbackIndex < segments.length) return fallbackIndex;
  return -1;
}

// 用分段打卡点 + 终局进度重构旧局折线 (老对局未存高频轨迹时的平滑降级)
function reconstructPointsFromSplits(splits, segments, finalProgress01, fallbackEndMs) {
  const pts = [[0, 0]];
  const list = Array.isArray(splits) ? splits : [];
  let lastT = 0;
  let lastP = 0;

  list.forEach((sp, idx) => {
    const t = Math.round(Number(sp?.cumMs ?? sp?.ms) || 0);
    if (t <= lastT) return;
    const segIdx = matchSplitSegmentIndex(sp?.key ?? sp?.k, segments, idx);
    const targetP = segIdx >= 0
      ? Math.round(Math.min(1, Math.max(0, segments[segIdx].end)) * 1000)
      : Math.round(((idx + 1) / Math.max(1, list.length)) * 1000);
    const p = Math.max(lastP, Math.min(1000, targetP));
    pts.push([t, p]);
    lastT = t;
    lastP = p;
  });

  const finalP = Math.round(Math.min(1, Math.max(0, Number(finalProgress01) || 0)) * 1000);
  const endMs = Math.round(Number(fallbackEndMs) || 0);
  if (endMs > lastT && (finalP > lastP || (finalP >= 999 && lastP < 1000))) {
    pts.push([endMs, finalP >= 999 ? 1000 : finalP]);
  } else if (pts.length === 1 && endMs > 0 && finalP > 0) {
    pts.push([endMs, finalP]);
  }
  return pts.length >= 2 ? pts : [];
}

// 清洗事件列表: 支持 [{ k/type, t, p }] (k: "death"|"petrify"|"down")
function normalizeEvents(raw) {
  if (!Array.isArray(raw) || !raw.length) return [];
  const out = [];
  for (const item of raw) {
    if (!item || typeof item !== "object") continue;
    const rawType = String(item.type || item.k || "").trim().toLowerCase();
    const type = rawType === "pet" ? "petrify"
      : rawType === "dead" || rawType === "died" ? "death"
        : rawType;
    if (!EVENT_TYPE_META[type]) continue;
    const t = Math.round(Number(item.t));
    if (!Number.isFinite(t) || t <= 0) continue;
    const pRaw = item.p === undefined || item.p === null ? null : Math.round(Number(item.p));
    const p = pRaw !== null && Number.isFinite(pRaw) ? Math.max(0, Math.min(1000, pRaw)) : null;
    out.push({ type, t, p });
  }
  out.sort((a, b) => a.t - b.t);
  return out;
}

// 将事件点 p 与清洗后的曲线对齐: 事件记录的瞬时进度若被脏采样压到低位, 改用曲线采样值
function alignEventPoints(events, pts) {
  if (!Array.isArray(events) || !events.length || !Array.isArray(pts) || pts.length < 2) return events;
  return events.map((ev) => {
    const sampled = sampleProgressAt(pts, ev.t);
    if (sampled === null) return ev;
    if (ev.p === null || ev.p === undefined || ev.p < sampled - 60) {
      return { ...ev, p: Math.round(sampled) };
    }
    return ev;
  });
}

function isDiedEndReason(reason) {
  const s = String(reason || "").trim().toLowerCase();
  return s === "loser_died" || s === "opp_died" || s === "died" || s === "death" || s === "dnf" || s === "loser_dnf";
}

// ===== 1. 历史战报数据模型构造器 =====
export function buildMatchClimbModel(meta, detail) {
  const segments = resolveProgressSegments(meta, detail);
  const leftSplits = Array.isArray(detail?.mySplits) ? detail.mySplits : [];
  const rightSplits = Array.isArray(detail?.oppSplits) ? detail.oppSplits : [];

  // 历史曲线只剔除骤降又恢复的孤立毛刺, 不做强制单调, 保留真实回落
  const leftRaw = normalizePoints(detail?.myCurve, { dropSpikes: true });
  const rightRaw = normalizePoints(detail?.oppCurve, { dropSpikes: true });
  const hasRealCurve = leftRaw.length >= 2 || rightRaw.length >= 2;

  // 估算用于旧局兜底的总时长
  const maxSplitMs = Math.max(
    0,
    ...leftSplits.map((s) => Number(s?.cumMs) || 0),
    ...rightSplits.map((s) => Number(s?.cumMs) || 0)
  );
  const refDurationMs = Math.max(Number(meta?.durationMs) || 0, maxSplitMs);

  const leftProgress = Math.min(1, Math.max(0, Number(meta?.leftProgress) || 0));
  const rightProgress = Math.min(1, Math.max(0, Number(meta?.rightProgress) || 0));
  const leftSummited = leftProgress >= 0.999 && !meta?.isVoid && (Number(meta?.durationMs) > 0 || leftSplits.length > 0);
  const rightSummited = rightProgress >= 0.999 && !meta?.isVoid && (Number(meta?.durationMs) > 0 || rightSplits.length > 0);

  let leftPts = leftRaw.length >= 2
    ? leftRaw
    : reconstructPointsFromSplits(leftSplits, segments, leftProgress, leftSummited ? (Number(meta?.durationMs) || refDurationMs) : refDurationMs);
  let rightPts = rightRaw.length >= 2
    ? rightRaw
    : reconstructPointsFromSplits(rightSplits, segments, rightProgress, rightSummited ? (Number(meta?.durationMs) || refDurationMs) : refDurationMs);

  // 若有真实曲线且登顶但末点未封口, 补上 100% 终点
  const sealIfSummited = (pts, summited, splits) => {
    if (!pts.length || !summited) return pts;
    const last = pts[pts.length - 1];
    if (last[1] >= 999) return pts;
    const finishMs = Math.max(
      Number(meta?.durationMs) || 0,
      splits.length ? Number(splits[splits.length - 1]?.cumMs) || 0 : 0,
      last[0] + 1000
    );
    return [...pts, [finishMs, 1000]];
  };

  if (leftRaw.length >= 2) leftPts = sealIfSummited(leftPts, leftSummited, leftSplits);
  if (rightRaw.length >= 2) rightPts = sealIfSummited(rightPts, rightSummited, rightSplits);

  const leftEvents = alignEventPoints(normalizeEvents(detail?.myEvents), leftPts);
  const rightEvents = alignEventPoints(normalizeEvents(detail?.oppEvents), rightPts);

  // 若是败方阵亡局且事件列表里尚未包含死亡点, 自动在败方终点补一枚死亡标记
  const loserDied = !meta?.isVoid && isDiedEndReason(meta?.endReason);
  const appendDeathIfNeeded = (events, pts, isLoser, summited) => {
    if (!loserDied || !isLoser || summited || !pts.length) return events;
    if (events.some((e) => e.type === "death")) return events;
    const last = pts[pts.length - 1];
    return [...events, { type: "death", t: last[0], p: last[1] }];
  };
  const finalLeftEvents = appendDeathIfNeeded(leftEvents, leftPts, meta?.leftTone === "is-loss", leftSummited);
  const finalRightEvents = appendDeathIfNeeded(rightEvents, rightPts, meta?.rightTone === "is-loss", rightSummited);

  const hasData = leftPts.length >= 2 || rightPts.length >= 2;
  const maxCurveT = Math.max(
    refDurationMs,
    leftPts.length ? leftPts[leftPts.length - 1][0] : 0,
    rightPts.length ? rightPts[rightPts.length - 1][0] : 0
  );

  return {
    hasData,
    live: false,
    reconstructed: hasData && !hasRealCurve,
    durationMs: maxCurveT,
    segments,
    players: [
      {
        id: "left",
        name: meta?.leftName || "胜方",
        colorVar: "--svs-left-lead",
        fallbackColor: "#45d9ff",
        points: leftPts,
        splits: leftSplits.map((s) => ({
          key: String(s?.key || "").toUpperCase(),
          cumMs: Number(s?.cumMs) || 0,
          segMs: Number(s?.segMs) || 0,
          est: Boolean(s?.est)
        })).filter((s) => s.key && s.cumMs > 0),
        events: finalLeftEvents,
        progress: leftProgress,
        summited: leftSummited,
        fallen: !meta?.isVoid && meta?.leftTone === "is-loss" && !leftSummited,
        died: finalLeftEvents.some((e) => e.type === "death")
      },
      {
        id: "right",
        name: meta?.rightName || "败方",
        colorVar: "--svs-right-lead",
        fallbackColor: "#f5b041",
        points: rightPts,
        splits: rightSplits.map((s) => ({
          key: String(s?.key || "").toUpperCase(),
          cumMs: Number(s?.cumMs) || 0,
          segMs: Number(s?.segMs) || 0,
          est: Boolean(s?.est)
        })).filter((s) => s.key && s.cumMs > 0),
        events: finalRightEvents,
        progress: rightProgress,
        summited: rightSummited,
        fallen: !meta?.isVoid && meta?.rightTone === "is-loss" && !rightSummited,
        died: finalRightEvents.some((e) => e.type === "death")
      }
    ]
  };
}

// ===== 2. 实时观战数据模型构造器 =====
export function buildLiveClimbModel(match, segments, curveBySteamId, serverNow = Date.now(), eventsBySteamId = null) {
  const players = Array.isArray(match?.players) ? match.players : [];
  const pA = players[0] || { steamId: "", name: "选手 A", progress: 0, splits: [] };
  const pB = players[1] || { steamId: "", name: "选手 B", progress: 0, splits: [] };

  const startedAt = Number(match?.startedAt) || 0;
  const endedAt = Number(match?.endedAt) || 0;
  const elapsedMs = match?.state === "finished" && endedAt > startedAt && startedAt > 0
    ? endedAt - startedAt
    : startedAt > 0
      ? Math.max(0, serverNow - startedAt)
      : 0;

  const buildSide = (player, sideId, colorVar, fallbackColor) => {
    const rawSplits = Array.isArray(player?.splits) ? player.splits : [];
    const splits = [];
    let prevCum = 0;
    for (const s of rawSplits) {
      const k = String(s?.k || "").toUpperCase();
      const cumMs = Number(s?.ms) || 0;
      if (!k || cumMs <= 0) continue;
      splits.push({
        key: k,
        cumMs,
        segMs: cumMs > prevCum ? cumMs - prevCum : 0,
        est: Boolean(s?.est)
      });
      prevCum = cumMs;
    }

    const progress = Math.min(1, Math.max(0, Number(player?.progress) || 0));
    const peakMs = Number(player?.peakMs) || 0;
    const summited = peakMs > 0 || (match?.state === "finished" && progress >= 0.999);
    const sid = String(player?.steamId || "");
    const rawPts = sid && curveBySteamId instanceof Map ? curveBySteamId.get(sid) : null;
    let pts = normalizePoints(rawPts, { monotonic: true });

    // 若服务端历史尚未返回或刚开始, 用已知 splits + 当前瞬时进度补全, 保证随时有线可看
    const tailT = peakMs > 0 ? peakMs : elapsedMs;
    const prevP = pts.length ? pts[pts.length - 1][1] : 0;
    const tailP = summited ? 1000 : Math.max(prevP, Math.round(progress * 1000));
    if (pts.length < 2) {
      pts = reconstructPointsFromSplits(splits, segments, progress, tailT);
    }
    if (tailT > 0) {
      if (!pts.length) {
        pts = [[0, 0], [tailT, tailP]];
      } else if (tailT > pts[pts.length - 1][0]) {
        pts = [...pts, [tailT, tailP]];
      } else if (summited && pts[pts.length - 1][1] < 1000) {
        pts = [...pts.slice(0, -1), [Math.max(tailT, pts[pts.length - 1][0]), 1000]];
      }
    }

    const rawEv = sid && eventsBySteamId instanceof Map ? eventsBySteamId.get(sid) : null;
    const events = alignEventPoints(normalizeEvents(rawEv), pts);
    const deadNow = Number(player?.deaths) > 0 && !summited;
    if (deadNow && pts.length && !events.some((e) => e.type === "death")) {
      const last = pts[pts.length - 1];
      events.push({ type: "death", t: last[0], p: last[1] });
    }

    return {
      id: sideId,
      name: player?.name || (sideId === "left" ? "选手 A" : "选手 B"),
      colorVar,
      fallbackColor,
      points: pts,
      splits,
      events,
      progress,
      summited,
      fallen: deadNow,
      died: deadNow || events.some((e) => e.type === "death")
    };
  };

  const left = buildSide(pA, "left", "--svs-left-lead", "#45d9ff");
  const right = buildSide(pB, "right", "--svs-right-lead", "#f5b041");
  const maxCurveT = Math.max(
    elapsedMs,
    left.points.length ? left.points[left.points.length - 1][0] : 0,
    right.points.length ? right.points[right.points.length - 1][0] : 0
  );

  return {
    hasData: (left.points.length >= 2 || right.points.length >= 2) && maxCurveT > 0,
    live: match?.state !== "finished",
    reconstructed: false,
    durationMs: maxCurveT,
    segments,
    players: [left, right]
  };
}

// ===== 3. HTML 外壳渲染 =====
export function renderClimbCurveShell({ live = false, compact = false, reconstructed = false, heightToggle = live } = {}) {
  const badgeHtml = live
    ? `<span class="climb-badge is-live"><i aria-hidden="true"></i>实时追踪</span>`
    : reconstructed
      ? `<span class="climb-badge is-est" data-tip="该局未记录高频轨迹采样，按篝火打卡时间重构曲线">分段点估算</span>`
      : "";
  const hint = heightToggle
    ? "按住鼠标框选区域放大 · ← → 或横向滚动移动 · 右键还原 · 中键切换高度视图"
    : "按住鼠标框选区域放大 · ← → 或横向滚动移动 · 右键还原";

  return `<section class="climb-curve-section${compact ? " is-compact" : ""}" aria-label="攀登曲线">
    <div class="climb-curve-head">
      <div class="climb-curve-title-row">
        <span class="mcard-section-title">攀登曲线</span>
        ${badgeHtml}
      </div>
      <span class="climb-curve-hint">${hint}</span>
    </div>
    <div class="climb-curve-stage">
      <canvas class="climb-curve-canvas"></canvas>
      <div class="climb-curve-empty" hidden></div>
      <div class="climb-curve-tooltip" hidden></div>
    </div>
    <div class="climb-curve-legend"></div>
  </section>`;
}

// ===== 4. 矢量图标绘制: 营火 & 峰顶小旗 =====
function drawCampfireIcon(ctx, cx, cy, accentColor, isLight) {
  ctx.save();
  ctx.translate(cx, cy);

  // 柔和外圈光晕, 让营火落在任意背景色上都清晰可辨
  ctx.beginPath();
  ctx.arc(0, 0, 9.5, 0, Math.PI * 2);
  ctx.fillStyle = isLight ? "rgba(255,255,255,.82)" : "rgba(11,16,30,.72)";
  ctx.fill();
  ctx.lineWidth = 1.25;
  ctx.strokeStyle = withAlpha(accentColor, isLight ? 0.72 : 0.65);
  ctx.stroke();

  // 交叉木柴
  ctx.strokeStyle = isLight ? "#6b4423" : "#e5d5c5";
  ctx.lineWidth = 1.8;
  ctx.lineCap = "round";
  ctx.beginPath();
  ctx.moveTo(-5.2, 5.2);
  ctx.lineTo(5.2, 2.3);
  ctx.moveTo(-5.2, 2.3);
  ctx.lineTo(5.2, 5.2);
  ctx.stroke();

  // 外焰
  ctx.beginPath();
  ctx.moveTo(0, -6.5);
  ctx.bezierCurveTo(3.2, -3.4, 4.6, -0.6, 4.1, 2.1);
  ctx.arc(0, 2.1, 4.1, 0, Math.PI, false);
  ctx.bezierCurveTo(-4.6, -0.6, -3.2, -3.4, 0, -6.5);
  ctx.closePath();
  const grad = ctx.createLinearGradient(0, -6.5, 0, 5);
  grad.addColorStop(0, "#ffd166");
  grad.addColorStop(0.5, "#ff7a0f");
  grad.addColorStop(1, "#d9381e");
  ctx.fillStyle = grad;
  ctx.fill();

  // 内焰
  ctx.beginPath();
  ctx.moveTo(0, -2.2);
  ctx.bezierCurveTo(1.6, -0.4, 2.1, 1.2, 1.8, 2.5);
  ctx.arc(0, 2.5, 1.8, 0, Math.PI, false);
  ctx.bezierCurveTo(-2.1, 1.2, -1.6, -0.4, 0, -2.2);
  ctx.closePath();
  ctx.fillStyle = "#fff3c4";
  ctx.fill();

  ctx.restore();
}

function drawSummitFlagIcon(ctx, x, y, color, isLight) {
  ctx.save();
  ctx.translate(x, y);
  // 旗杆
  ctx.strokeStyle = isLight ? "#334155" : "#eef0f6";
  ctx.lineWidth = 1.8;
  ctx.lineCap = "round";
  ctx.beginPath();
  ctx.moveTo(0, 2);
  ctx.lineTo(0, -14);
  ctx.stroke();
  // 旗面
  ctx.beginPath();
  ctx.moveTo(0.6, -13.5);
  ctx.lineTo(11.5, -9.2);
  ctx.lineTo(0.6, -5.2);
  ctx.closePath();
  ctx.fillStyle = color;
  ctx.fill();
  ctx.strokeStyle = isLight ? "rgba(18,26,47,.35)" : "rgba(255,255,255,.55)";
  ctx.lineWidth = 0.9;
  ctx.stroke();
  ctx.restore();
}

// 石化事件图标: 还原 PEAK 原版裂石轮廓 (#858CAB / #171852) + 选手色外环
function drawPetrifyIcon(ctx, cx, cy, accentColor, isLight) {
  ctx.save();
  ctx.translate(cx, cy);
  ctx.beginPath();
  ctx.arc(0, 0, 9.5, 0, Math.PI * 2);
  ctx.fillStyle = isLight ? "rgba(241,245,252,.94)" : "rgba(17,22,42,.88)";
  ctx.fill();
  ctx.lineWidth = 1.35;
  ctx.strokeStyle = withAlpha(accentColor, 0.8);
  ctx.stroke();

  // 左半裂石
  ctx.beginPath();
  ctx.moveTo(-5.8, 4.6);
  ctx.lineTo(-2.1, -2.8);
  ctx.lineTo(-0.3, -0.1);
  ctx.lineTo(-1.5, 1.8);
  ctx.lineTo(0.1, 2.3);
  ctx.lineTo(-1.1, 4.6);
  ctx.closePath();
  ctx.fillStyle = isLight ? "#5b6485" : "#8e96b8";
  ctx.fill();

  // 右半裂石 (更高主峰)
  ctx.beginPath();
  ctx.moveTo(0.5, 4.6);
  ctx.lineTo(1.8, 1.3);
  ctx.lineTo(0.3, 0.7);
  ctx.lineTo(2.0, -5.4);
  ctx.lineTo(5.8, 4.6);
  ctx.closePath();
  ctx.fillStyle = isLight ? "#727b9e" : "#b8c0dc";
  ctx.fill();
  ctx.restore();
}

// 死亡事件图标: 优先绘制原版 Dead.png (带选手色外环), 未就绪时退回矢量兜底
function drawDeathIcon(ctx, cx, cy, accentColor, isLight, onImageReady) {
  ctx.save();
  ctx.translate(cx, cy);
  const img = ensureDeadIconLoaded(onImageReady);
  if (img) {
    ctx.beginPath();
    ctx.arc(0, 0, 10.2, 0, Math.PI * 2);
    ctx.fillStyle = isLight ? "rgba(255,255,255,.95)" : "rgba(18,22,36,.92)";
    ctx.fill();
    ctx.lineWidth = 1.6;
    ctx.strokeStyle = isLight ? "#dc2626" : "#ff6b5c";
    ctx.stroke();
    ctx.drawImage(img, -8.2, -8.2, 16.4, 16.4);
    ctx.beginPath();
    ctx.arc(0, 9.2, 2.3, 0, Math.PI * 2);
    ctx.fillStyle = accentColor;
    ctx.fill();
    ctx.restore();
    return;
  }
  ctx.beginPath();
  ctx.arc(0, 0, 10, 0, Math.PI * 2);
  ctx.fillStyle = isLight ? "rgba(254,242,242,.96)" : "rgba(42,12,18,.92)";
  ctx.fill();
  ctx.lineWidth = 1.5;
  ctx.strokeStyle = isLight ? "#dc2626" : "#ff6b5c";
  ctx.stroke();

  ctx.beginPath();
  ctx.arc(0, 0, 7.2, 0, Math.PI * 2);
  ctx.fillStyle = "#f8fafc";
  ctx.fill();
  ctx.strokeStyle = "#3b3838";
  ctx.lineWidth = 1.3;
  ctx.stroke();

  ctx.strokeStyle = "#3b3838";
  ctx.lineWidth = 1.35;
  ctx.lineCap = "round";
  ctx.beginPath();
  ctx.moveTo(-3.6, -2.5);
  ctx.lineTo(-1.4, -0.3);
  ctx.moveTo(-1.4, -2.5);
  ctx.lineTo(-3.6, -0.3);
  ctx.moveTo(1.4, -2.5);
  ctx.lineTo(3.6, -0.3);
  ctx.moveTo(3.6, -2.5);
  ctx.lineTo(1.4, -0.3);
  ctx.stroke();
  ctx.beginPath();
  ctx.arc(0, 2.8, 1.4, 0, Math.PI * 2);
  ctx.fillStyle = "#3b3838";
  ctx.fill();

  ctx.beginPath();
  ctx.arc(0, 8.8, 2.2, 0, Math.PI * 2);
  ctx.fillStyle = accentColor;
  ctx.fill();
  ctx.restore();
}

// 倒地/昏迷事件图标: Zz 徽章
function drawDownIcon(ctx, cx, cy, accentColor, isLight) {
  ctx.save();
  ctx.translate(cx, cy);
  ctx.beginPath();
  ctx.arc(0, 0, 9.2, 0, Math.PI * 2);
  ctx.fillStyle = isLight ? "rgba(255,241,248,.94)" : "rgba(38,14,32,.88)";
  ctx.fill();
  ctx.lineWidth = 1.3;
  ctx.strokeStyle = withAlpha(accentColor, 0.8);
  ctx.stroke();

  ctx.strokeStyle = isLight ? "#be185d" : "#ff6db2";
  ctx.lineWidth = 1.5;
  ctx.lineCap = "round";
  ctx.lineJoin = "round";
  ctx.beginPath();
  ctx.moveTo(-0.2, -4.4);
  ctx.lineTo(4.4, -4.4);
  ctx.lineTo(0.3, 0.2);
  ctx.lineTo(4.6, 0.2);
  ctx.moveTo(-4.8, 0.4);
  ctx.lineTo(-1.3, 0.4);
  ctx.lineTo(-4.5, 4.1);
  ctx.lineTo(-1.1, 4.1);
  ctx.stroke();
  ctx.restore();
}

// 挑一个干净的 X 轴刻度间隔 (毫秒)
function pickTimeTickStep(spanMs, plotW) {
  const targetTicks = Math.max(3, Math.min(8, Math.floor(plotW / 86)));
  const rawStep = spanMs / targetTicks;
  const steps = [
    5_000, 10_000, 15_000, 30_000,
    60_000, 120_000, 180_000, 300_000, 600_000, 900_000, 1_200_000, 1_800_000, 3_600_000
  ];
  for (const s of steps) {
    if (s >= rawStep) return s;
  }
  return Math.ceil(rawStep / 600_000) * 600_000;
}

// ===== 5. 挂载交互式攀登曲线组件 =====
export function mountClimbCurve(sectionEl, initialModel, { allowYToggle = false } = {}) {
  if (!sectionEl) return { update() {}, destroy() {} };

  const stage = sectionEl.querySelector(".climb-curve-stage");
  const canvas = sectionEl.querySelector(".climb-curve-canvas");
  const emptyEl = sectionEl.querySelector(".climb-curve-empty");
  const tooltip = sectionEl.querySelector(".climb-curve-tooltip");
  const legendEl = sectionEl.querySelector(".climb-curve-legend");
  if (!stage || !canvas || !tooltip || !legendEl) return { update() {}, destroy() {} };

  let model = initialModel;
  const hiddenPlayers = new Set();
  const hiddenEventTypes = new Set();
  let showCampfires = true;
  // 高度轴缩放模式: "auto" 动态跟随当前攀爬进度, "full" 100% 全览 (仅实时对局支持中键切换)
  // 对局已结束的卡片直接以 100% 全览打开, 方便完整回看双方高度差
  let yMode = allowYToggle && initialModel?.live !== false ? "auto" : "full";

  // 缩放视口状态 (null 表示完整全览 [0, totalMs])
  let zoomRange = null; // { minT, maxT }
  // 实时自动模式下的时间轴窗口 (跟随高度窗口滚动, 由 draw 计算)
  let autoRange = null; // { minT, maxT }
  let hoverT = null;
  let dragState = null; // { startX, curX, active }
  let geom = null; // 最近一次 draw 的几何信息

  function toggleYMode() {
    if (!allowYToggle) return;
    yMode = yMode === "auto" ? "full" : "auto";
    syncLegend();
    draw();
  }

  function getTotalMs() {
    const raw = Number(model?.durationMs) || 0;
    return Math.max(raw, 10_000);
  }

  function getViewRange() {
    const total = getTotalMs();
    if (zoomRange) {
      const minT = Math.max(0, Math.min(total - 2000, zoomRange.minT));
      const maxT = Math.max(minT + 2000, Math.min(total, zoomRange.maxT));
      const zoomed = (maxT - minT) < total - 1500;
      if (zoomed) return { minT, maxT, zoomed: true };
    }
    if (autoRange && yMode !== "full") {
      return { minT: autoRange.minT, maxT: autoRange.maxT, zoomed: false };
    }
    return { minT: 0, maxT: total, zoomed: false };
  }

  function resetZoom() {
    if (!zoomRange) return;
    zoomRange = null;
    syncLegend();
    draw();
  }

  function panByFraction(frac) {
    const { minT, maxT, zoomed } = getViewRange();
    if (!zoomed) return;
    const total = getTotalMs();
    const span = maxT - minT;
    let nextMin = minT + span * frac;
    if (nextMin < 0) nextMin = 0;
    if (nextMin + span > total) nextMin = total - span;
    zoomRange = { minT: nextMin, maxT: nextMin + span };
    draw();
  }

  function zoomAround(centerT, factor) {
    const total = getTotalMs();
    const { minT, maxT } = getViewRange();
    const curSpan = maxT - minT;
    const nextSpan = Math.max(5_000, Math.min(total, curSpan * factor));
    if (nextSpan >= total - 1500) {
      resetZoom();
      return;
    }
    const anchorRatio = curSpan > 0 ? (centerT - minT) / curSpan : 0.5;
    let nextMin = centerT - nextSpan * anchorRatio;
    if (nextMin < 0) nextMin = 0;
    if (nextMin + nextSpan > total) nextMin = total - nextSpan;
    zoomRange = { minT: nextMin, maxT: nextMin + nextSpan };
    syncLegend();
    draw();
  }

  // 收集当前可见的营火节点 (按选手及 split 映射到曲线坐标)
  function collectCampfires(players, segments) {
    const fires = [];
    for (const pl of players) {
      if (hiddenPlayers.has(pl.id) || !pl.points.length) continue;
      const lastIdx = pl.splits.length - 1;
      pl.splits.forEach((sp, idx) => {
        // 登顶那一段的终点已经画了峰顶旗帜, 不重复画营火
        const isSummitEnd = pl.summited && idx === lastIdx && sp.cumMs >= (pl.points[pl.points.length - 1][0] - 1500);
        if (isSummitEnd) return;
        const pVal = sampleProgressAt(pl.points, sp.cumMs);
        const segIdx = matchSplitSegmentIndex(sp.key, segments, idx);
        const fallbackP = segIdx >= 0 ? segments[segIdx].end * 1000 : 0;
        const p = pVal !== null ? pVal : fallbackP;
        if (p <= 0) return;
        const info = biomeByKey(sp.key);
        fires.push({
          playerId: pl.id,
          playerName: pl.name,
          colorVar: pl.colorVar,
          fallbackColor: pl.fallbackColor,
          t: sp.cumMs,
          p,
          biomeName: info ? info.name : sp.key,
          segMs: sp.segMs,
          est: sp.est
        });
      });
    }
    return fires;
  }

  // 收集当前可见的事件标记 (石化 / 倒地 / 死亡)
  function collectEvents(players) {
    const out = [];
    for (const pl of players) {
      if (hiddenPlayers.has(pl.id) || !pl.points.length) continue;
      for (const ev of Array.isArray(pl.events) ? pl.events : []) {
        if (hiddenEventTypes.has(ev.type)) continue;
        const pVal = ev.p !== null && ev.p !== undefined ? ev.p : sampleProgressAt(pl.points, ev.t);
        if (pVal === null) continue;
        out.push({
          type: ev.type,
          playerId: pl.id,
          playerName: pl.name,
          colorVar: pl.colorVar,
          fallbackColor: pl.fallbackColor,
          t: ev.t,
          p: pVal
        });
      }
    }
    return out;
  }

  // 根据参考选手构建群系垂直分区 (每段 [startT, endT])
  function buildBiomeZones(players, segments, totalMs) {
    if (!Array.isArray(segments) || !segments.length) return [];
    const visible = players.filter((pl) => !hiddenPlayers.has(pl.id) && pl.points.length >= 2);
    const refPlayer = visible.length === 1
      ? visible[0]
      : (visible.reduce((best, pl) => {
        if (!best) return pl;
        const bp = best.points[best.points.length - 1][1];
        const cp = pl.points[pl.points.length - 1][1];
        if (cp !== bp) return cp > bp ? pl : best;
        return pl.splits.length > best.splits.length ? pl : best;
      }, null) || players[0]);

    if (!refPlayer || !refPlayer.points.length) return [];
    const refEndT = refPlayer.points[refPlayer.points.length - 1][0];
    const refEndP = refPlayer.points[refPlayer.points.length - 1][1] / 1000;

    const zones = [];
    let cursorT = 0;

    for (let i = 0; i < segments.length; i += 1) {
      const seg = segments[i];
      // 实时观战防剧透: 未到达且名称未知的段, 如果参考线尚未跨入此段则停止
      if (model?.live && !seg.known && refEndP <= seg.start + 0.002) break;
      if (refEndP <= seg.start + 0.002 && i > 0) break;

      const splitHit = refPlayer.splits.find((sp) => {
        const info = biomeByKey(sp.key);
        return info && seg.sig && info.sig.toUpperCase() === seg.sig.toUpperCase();
      });

      // 下一段能否继续绘制: 尚未真正进入下一段 (停留在本段顶部等待) 时,
      // 本段底色需要一直铺到最新时刻, 不能停在营火打卡/跨段瞬间
      const nextSeg = segments[i + 1] || null;
      const nextBlocked = !nextSeg || refEndP <= nextSeg.start + 0.002;

      // 段终点取真正跨越本段结束进度的时刻; 营火打卡只是段内节点, 不能提前截断底色
      let endT = null;
      if (!nextBlocked && refEndP >= seg.end - 0.001) {
        const cross = findFirstCrossingTime(refPlayer.points, Math.round(seg.end * 1000));
        if (cross && cross > cursorT) endT = cross;
        else if (splitHit && splitHit.cumMs > cursorT) endT = splitHit.cumMs;
      }

      const isLastReached = endT === null;
      const clampedEnd = isLastReached ? Math.max(cursorT + 1, totalMs) : Math.min(totalMs, endT);
      const subText = splitHit && splitHit.segMs > 0
        ? formatCompactDur(splitHit.segMs)
        : `${Math.round(seg.pct)}%`;

      zones.push({
        index: i,
        name: seg.name,
        color: seg.known ? resolveCssColor(seg.color, "#5b80f0") : resolveCssColor("var(--seg-unknown)", "#55607d"),
        known: seg.known,
        startT: cursorT,
        endT: clampedEnd,
        subText,
        pct: seg.pct
      });

      cursorT = clampedEnd;
      if (isLastReached || cursorT >= totalMs) break;
    }

    return zones;
  }

  function syncHeaderBadge() {
    const titleRow = sectionEl.querySelector(".climb-curve-title-row");
    if (!titleRow) return;
    const oldBadge = titleRow.querySelector(".climb-badge");
    const wantLive = Boolean(model?.live);
    const wantEst = !wantLive && Boolean(model?.reconstructed);
    const sig = wantLive ? "live" : wantEst ? "est" : "none";
    if (titleRow.dataset.badgeSig === sig) return;
    titleRow.dataset.badgeSig = sig;
    if (oldBadge) oldBadge.remove();
    if (wantLive) {
      titleRow.insertAdjacentHTML("beforeend", `<span class="climb-badge is-live"><i aria-hidden="true"></i>实时追踪</span>`);
    } else if (wantEst) {
      titleRow.insertAdjacentHTML("beforeend", `<span class="climb-badge is-est" data-tip="该局未记录高频轨迹采样，按篝火打卡时间重构曲线">分段点估算</span>`);
    }
  }

  function syncLegend() {
    const players = Array.isArray(model?.players) ? model.players : [];
    const totalFires = players.reduce((sum, pl) => {
      const lastIdx = pl.splits.length - 1;
      const count = pl.splits.filter((sp, idx) => !(pl.summited && idx === lastIdx && pl.points.length && sp.cumMs >= pl.points[pl.points.length - 1][0] - 1500)).length;
      return sum + count;
    }, 0);

    const { zoomed } = getViewRange();
    const parts = [];

    for (const pl of players) {
      if (!pl.points.length) continue;
      const hidden = hiddenPlayers.has(pl.id);
      const col = resolveCssColor(`var(${pl.colorVar})`, pl.fallbackColor);
      parts.push(`<button type="button" class="climb-chip${hidden ? " is-muted" : ""}" data-climb-player="${esc(pl.id)}" aria-pressed="${!hidden}" style="--chip-c:${esc(col)}"><i class="climb-chip-line" aria-hidden="true"></i><span>${esc(pl.name)}</span></button>`);
    }

    if (totalFires > 0) {
      parts.push(`<button type="button" class="climb-chip is-fire${showCampfires ? "" : " is-muted"}" data-climb-fire="1" aria-pressed="${showCampfires}">${CAMPFIRE_CHIP_SVG}<span>营火</span><b class="mono">${totalFires}</b></button>`);
    }

    // 统计本局出现的 石化 / 倒地 / 死亡 事件芯片 (按需出现, 支持独立开关)
    const eventCounts = { petrify: 0, down: 0, death: 0 };
    for (const pl of players) {
      for (const ev of Array.isArray(pl.events) ? pl.events : []) {
        if (eventCounts[ev.type] !== undefined) eventCounts[ev.type] += 1;
      }
    }
    for (const type of ["petrify", "down", "death"]) {
      const count = eventCounts[type];
      if (!count) continue;
      const meta = EVENT_TYPE_META[type];
      const hidden = hiddenEventTypes.has(type);
      parts.push(`<button type="button" class="climb-chip ${meta.chipClass}${hidden ? " is-muted" : ""}" data-climb-event="${type}" aria-pressed="${!hidden}" style="--chip-c:${meta.color}">${meta.svg}<span>${meta.label}</span><b class="mono">${count}</b></button>`);
    }

    if (zoomed) {
      parts.push(`<button type="button" class="climb-chip is-reset" data-climb-reset="1">还原视图</button>`);
    }

    const html = parts.join("");
    if (legendEl.dataset.sig !== html) {
      legendEl.dataset.sig = html;
      legendEl.innerHTML = html;
    }
  }

  function draw() {
    syncHeaderBadge();
    if (!model || !model.hasData) {
      canvas.hidden = true;
      tooltip.hidden = true;
      if (emptyEl) {
        emptyEl.hidden = false;
        emptyEl.textContent = model?.live
          ? "开赛后将在此实时绘制双方攀登曲线…"
          : "暂无足够数据绘制本局攀登曲线";
      }
      legendEl.innerHTML = "";
      legendEl.dataset.sig = "";
      geom = null;
      return;
    }

    canvas.hidden = false;
    if (emptyEl) emptyEl.hidden = true;

    const rect = stage.getBoundingClientRect();
    const width = Math.max(260, rect.width || stage.clientWidth || 640);
    const height = Math.max(210, rect.height || stage.clientHeight || 260);
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    if (canvas.width !== Math.round(width * dpr) || canvas.height !== Math.round(height * dpr)) {
      canvas.width = Math.round(width * dpr);
      canvas.height = Math.round(height * dpr);
    }

    const ctx = canvas.getContext("2d");
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, width, height);

    const isLight = document.documentElement.dataset.theme === "light";
    const gridColor = resolveCssColor("var(--chart-grid)", isLight ? "rgba(18,26,47,.1)" : "rgba(238,240,246,.08)");
    const axisColor = resolveCssColor("var(--text-tertiary)", isLight ? "#55627b" : "#8f98b2");
    const guideColor = resolveCssColor("var(--chart-guide)", isLight ? "rgba(18,26,47,.35)" : "rgba(238,240,246,.38)");
    const stageBg = resolveCssColor("var(--climb-bg)", isLight ? "#f4f7fc" : "#0b1020");

    const pad = {
      top: 14,
      right: 22,
      bottom: 28,
      left: width < 440 ? 40 : 48
    };
    const plotW = Math.max(40, width - pad.left - pad.right);
    const plotH = Math.max(80, height - pad.top - pad.bottom);
    const headerReserve = 34; // 顶部留给彩条 + 群系名 + 副标签, 曲线 100% 落在下方
    const curveTop = pad.top + headerReserve;
    const curveH = Math.max(40, plotH - headerReserve);
    const plotBottom = pad.top + plotH;

    const totalMs = getTotalMs();
    const viewRange = getViewRange();
    const zoomed = viewRange.zoomed;
    let minT = zoomed ? viewRange.minT : 0;
    let maxT = zoomed ? viewRange.maxT : totalMs;

    const players = Array.isArray(model.players) ? model.players : [];
    const resolvedPlayers = players.map((pl) => ({
      ...pl,
      color: resolveCssColor(`var(${pl.colorVar})`, pl.fallbackColor)
    }));
    const visiblePlayers = resolvedPlayers.filter((pl) => !hiddenPlayers.has(pl.id) && pl.points.length >= 2);

    // 高度轴动态缩放: 按双方实际进度差智能取区间, 上下保留像素级留白, 最高者贴近视图顶部
    let yMin = 0;
    let yMax = 1000;
    if (yMode !== "full") {
      let lo = Infinity;
      let hi = -Infinity;
      for (const pl of visiblePlayers) {
        if (!pl.points.length) continue;
        if (zoomed) {
          for (const [t, p] of pl.points) {
            if (t < minT || t > maxT) continue;
            if (p < lo) lo = p;
            if (p > hi) hi = p;
          }
        } else {
          // 取视口右端对应的攀爬头部进度, 不把起点 0 强行锁在视窗里
          let head = null;
          for (let i = pl.points.length - 1; i >= 0; i -= 1) {
            if (pl.points[i][0] <= maxT) {
              head = pl.points[i][1];
              break;
            }
          }
          if (head === null) head = pl.points[0][1];
          if (head < lo) lo = head;
          if (head > hi) hi = head;
        }
      }
      if (Number.isFinite(lo) && Number.isFinite(hi)) {
        const MIN_SPAN = 60;
        const MAX_SPAN = 1000;
        const gap = Math.max(0, hi - lo);
        // 上下留白合计约占曲线高度的 16%~26% (按像素估算, 合计约 28px), 不再固定窗口高度
        const padRatio = Math.min(0.34, Math.max(0.14, 28 / Math.max(80, curveH)));
        // 智能动态区间: 仅包住两位选手高度差, 加上下留白, 并受最小/最大跨度约束
        const span = Math.min(MAX_SPAN, Math.max(MIN_SPAN, gap / (1 - padRatio)));
        const padHalf = (span * padRatio) / 2;
        // 最高者贴顶只留顶部留白, 较慢一方完整落在视窗内
        yMax = Math.min(MAX_SPAN, hi + padHalf);
        yMin = yMax - span;
        if (yMin < 0) {
          // 贴地时对齐 0 并保持完整窗口跨度, 避免开局阶段视窗被压得过窄
          yMin = 0;
          yMax = Math.min(MAX_SPAN, Math.max(yMax, span));
        }
        yMin = Math.max(0, Math.round(yMin));
        yMax = Math.min(MAX_SPAN, Math.round(yMax));
        if (yMax - yMin < 2) yMax = Math.min(MAX_SPAN, yMin + 2);
      }
    }
    const ySpan = Math.max(1, yMax - yMin);

    // 实时自动模式: 时间轴跟随高度窗口滚动, 最高曲线与窗口底边的交点精确落在左边界
    if (!zoomed && yMode !== "full" && model.live) {
      let ref = null;
      for (const pl of visiblePlayers) {
        if (!pl.points.length) continue;
        if (!ref || pl.points[pl.points.length - 1][1] > ref.points[ref.points.length - 1][1]) ref = pl;
      }
      let tEnter = null;
      if (ref) {
        for (let i = 1; i < ref.points.length; i += 1) {
          const [t0, p0] = ref.points[i - 1];
          const [t1, p1] = ref.points[i];
          if (p1 >= yMin && p0 < yMin) {
            tEnter = p1 === p0 ? t1 : t0 + ((yMin - p0) / (p1 - p0)) * (t1 - t0);
            break;
          }
        }
        if (tEnter === null && ref.points[0][1] >= yMin) {
          // 曲线起点就在窗口内: 从首个采样点开始
          tEnter = ref.points[0][0];
        }
      }
      minT = tEnter !== null && Number.isFinite(tEnter)
        ? Math.max(0, Math.min(tEnter, maxT))
        : 0;
      // 极小兜底: 避免窗口宽度坍缩成 0 导致坐标换算失真
      if (maxT - minT < 1_000) minT = Math.max(0, maxT - 1_000);
      autoRange = { minT, maxT };
    } else {
      autoRange = null;
    }
    const spanT = Math.max(1, maxT - minT);

    const xOf = (t) => pad.left + ((t - minT) / spanT) * plotW;
    // 超出高度窗口的进度点不钳到边缘(会形成假平线), 由 plot 裁切区自然裁掉
    const yOfRaw = (pPermille) => curveTop + (1 - (pPermille - yMin) / ySpan) * curveH;
    const yOf = (pPermille) => yOfRaw(Math.max(yMin, Math.min(yMax, pPermille)));
    const tOfX = (x) => minT + ((x - pad.left) / plotW) * spanT;
    const zones = buildBiomeZones(resolvedPlayers, model.segments, totalMs);
    const campfires = showCampfires ? collectCampfires(resolvedPlayers, model.segments) : [];
    const events = collectEvents(resolvedPlayers);

    geom = {
      width, height, pad, plotW, plotH, curveTop, curveH, plotBottom,
      minT, maxT, spanT, totalMs, zoomed, yMin, yMax, ySpan, xOf, yOf, yOfRaw, tOfX,
      players: resolvedPlayers, visiblePlayers, zones, campfires, events
    };

    // 1. 画布内部绘图区背景与网格 (Y 轴 0/25/50/75/100%)
    ctx.save();
    ctx.beginPath();
    ctx.rect(pad.left, pad.top, plotW, plotH);
    ctx.clip();

    // 2. 群系背景色块、顶彩条、垂直虚线分隔
    for (const z of zones) {
      if (z.endT < minT || z.startT > maxT) continue;
      const x0 = Math.max(pad.left, xOf(z.startT));
      const x1 = Math.min(pad.left + plotW, xOf(z.endT));
      const zw = x1 - x0;
      if (zw <= 0.5) continue;

      // 极淡底色铺底, 区分群系纵带
      const bgGrad = ctx.createLinearGradient(0, pad.top, 0, plotBottom);
      bgGrad.addColorStop(0, withAlpha(z.color, isLight ? 0.08 : 0.1));
      bgGrad.addColorStop(1, withAlpha(z.color, isLight ? 0.02 : 0.03));
      ctx.fillStyle = bgGrad;
      ctx.fillRect(x0, pad.top, zw, plotH);

      // 顶部群系彩条
      ctx.fillStyle = z.color;
      ctx.fillRect(x0, pad.top, zw, 3);

      // 左边界虚线
      if (z.startT > minT && z.startT < maxT) {
        const bx = xOf(z.startT);
        ctx.save();
        ctx.beginPath();
        ctx.setLineDash([4, 4]);
        ctx.strokeStyle = withAlpha(z.color, isLight ? 0.45 : 0.42);
        ctx.lineWidth = 1;
        ctx.moveTo(bx, pad.top + 3);
        ctx.lineTo(bx, plotBottom);
        ctx.stroke();
        ctx.restore();
      }
    }

    // 3. 曲线下方的群系分色垂直渐变填充 (参考图核心视觉质感)
    const areaSource = visiblePlayers.length === 1
      ? visiblePlayers[0]
      : visiblePlayers.reduce((best, pl) => {
        if (!best) return pl;
        return pl.points[pl.points.length - 1][1] >= best.points[best.points.length - 1][1] ? pl : best;
      }, null);

    if (areaSource && areaSource.points.length >= 2) {
      const pts = areaSource.points;
      const renderZoneList = zones.length
        ? zones
        : [{ startT: 0, endT: totalMs, color: areaSource.color }];

      for (const z of renderZoneList) {
        if (z.endT < minT || z.startT > maxT) continue;
        const x0 = Math.max(pad.left, xOf(z.startT));
        const x1 = Math.min(pad.left + plotW, xOf(z.endT));
        if (x1 - x0 <= 0.5) continue;

        ctx.save();
        ctx.beginPath();
        ctx.rect(x0, pad.top, x1 - x0, plotH);
        ctx.clip();

        ctx.beginPath();
        let started = false;
        let firstX = 0;
        let lastX = 0;
        for (let i = 0; i < pts.length; i += 1) {
          const px = xOf(pts[i][0]);
          const py = yOfRaw(pts[i][1]);
          if (!started) {
            ctx.moveTo(px, py);
            firstX = px;
            started = true;
          } else {
            ctx.lineTo(px, py);
          }
          lastX = px;
        }
        if (started) {
          ctx.lineTo(lastX, plotBottom);
          ctx.lineTo(firstX, plotBottom);
          ctx.closePath();
          const areaGrad = ctx.createLinearGradient(0, curveTop, 0, plotBottom);
          areaGrad.addColorStop(0, withAlpha(z.color, isLight ? 0.24 : 0.36));
          areaGrad.addColorStop(0.75, withAlpha(z.color, isLight ? 0.1 : 0.16));
          areaGrad.addColorStop(1, withAlpha(z.color, isLight ? 0.03 : 0.05));
          ctx.fillStyle = areaGrad;
          ctx.fill();
        }
        ctx.restore();
      }
    }

    // 4. 水平网格线 (按动态高度轴均匀取 5 个刻度)
    const yTicks = [];
    for (let i = 0; i <= 4; i += 1) {
      yTicks.push(Math.round(yMin + (ySpan * i) / 4));
    }
    ctx.strokeStyle = gridColor;
    ctx.lineWidth = 1;
    for (const v of yTicks) {
      const y = Math.round(yOf(v)) + 0.5;
      ctx.beginPath();
      ctx.moveTo(pad.left, y);
      ctx.lineTo(pad.left + plotW, y);
      ctx.stroke();
    }

    // 5. 群系顶部名称与副标签 (绘在网格线之上保证文字清晰)
    ctx.textAlign = "left";
    ctx.textBaseline = "top";
    for (const z of zones) {
      if (z.endT < minT || z.startT > maxT) continue;
      const x0 = Math.max(pad.left, xOf(z.startT));
      const x1 = Math.min(pad.left + plotW, xOf(z.endT));
      const zw = x1 - x0;
      if (zw < 30) continue;

      ctx.save();
      ctx.beginPath();
      ctx.rect(x0 + 3, pad.top + 4, zw - 5, headerReserve - 4);
      ctx.clip();

      ctx.font = '700 11px "Avenir Next", "PingFang SC", "Microsoft YaHei", sans-serif';
      ctx.fillStyle = z.color;
      ctx.fillText(z.name, x0 + 5, pad.top + 6);

      if (zw >= 42 && z.subText) {
        ctx.font = '600 9.5px "Cascadia Mono", Consolas, monospace';
        ctx.fillStyle = withAlpha(axisColor, 0.85);
        ctx.fillText(z.subText, x0 + 5, pad.top + 20);
      }
      ctx.restore();
    }

    // 6. 选手攀爬曲线 (先画右/败方, 再画左/胜方, 保证主线压在上方)
    const drawOrder = [...visiblePlayers].reverse();
    for (const pl of drawOrder) {
      const pts = pl.points;
      if (pts.length < 2) continue;

      // 细微深色轮廓底边, 防止曲线在同色系地貌上融合
      ctx.save();
      ctx.beginPath();
      pts.forEach(([t, p], idx) => {
        const px = xOf(t);
        const py = yOfRaw(p);
        if (idx === 0) ctx.moveTo(px, py);
        else ctx.lineTo(px, py);
      });
      ctx.strokeStyle = isLight ? "rgba(255,255,255,.78)" : "rgba(6,10,22,.78)";
      ctx.lineWidth = 4.4;
      ctx.lineJoin = "round";
      ctx.lineCap = "round";
      ctx.stroke();

      ctx.strokeStyle = pl.color;
      ctx.lineWidth = 2.4;
      ctx.stroke();
      ctx.restore();
    }

    // 7. 营火标记点
    if (campfires.length) {
      for (const f of campfires) {
        if (f.t < minT || f.t > maxT) continue;
        const fx = xOf(f.t);
        const fy = yOf(f.p);
        const col = resolveCssColor(`var(${f.colorVar})`, f.fallbackColor);
        drawCampfireIcon(ctx, fx, fy, col, isLight);
      }
    }

    // 8. 鼠标框选放大选区
    if (dragState && dragState.active) {
      const sx = Math.max(pad.left, Math.min(pad.left + plotW, Math.min(dragState.startX, dragState.curX)));
      const ex = Math.max(pad.left, Math.min(pad.left + plotW, Math.max(dragState.startX, dragState.curX)));
      if (ex - sx > 2) {
        ctx.save();
        ctx.fillStyle = isLight ? "rgba(47,87,203,.16)" : "rgba(91,128,240,.22)";
        ctx.fillRect(sx, pad.top, ex - sx, plotH);
        ctx.strokeStyle = isLight ? "rgba(47,87,203,.75)" : "rgba(136,166,255,.85)";
        ctx.lineWidth = 1.2;
        ctx.beginPath();
        ctx.moveTo(sx + 0.5, pad.top);
        ctx.lineTo(sx + 0.5, plotBottom);
        ctx.moveTo(ex - 0.5, pad.top);
        ctx.lineTo(ex - 0.5, plotBottom);
        ctx.stroke();
        ctx.restore();
      }
    }

    // 9. 悬停垂直准星与双人焦点圆点
    if (hoverT !== null && !dragState?.active && hoverT >= minT && hoverT <= maxT) {
      const hx = xOf(hoverT);
      ctx.save();
      ctx.beginPath();
      ctx.setLineDash([3, 3]);
      ctx.strokeStyle = guideColor;
      ctx.lineWidth = 1;
      ctx.moveTo(hx, pad.top);
      ctx.lineTo(hx, plotBottom);
      ctx.stroke();
      ctx.restore();

      for (const pl of drawOrder) {
        const val = sampleProgressAt(pl.points, hoverT);
        if (val === null) continue;
        const hy = yOf(val);
        ctx.save();
        ctx.beginPath();
        ctx.arc(hx, hy, 5.2, 0, Math.PI * 2);
        ctx.fillStyle = pl.color;
        ctx.fill();
        ctx.strokeStyle = stageBg;
        ctx.lineWidth = 2;
        ctx.stroke();
        ctx.restore();
      }
    }

    ctx.restore(); // 结束 plot 裁切

    // 10. 终点标记与事件图标 (放在裁切区外, 确保紧贴右边界的峰顶小旗、死亡骷髅、石化图标完整不被裁切)
    for (const pl of drawOrder) {
      if (!pl.points.length) continue;
      const [lastT, lastP] = pl.points[pl.points.length - 1];
      if (lastT < minT || lastT > maxT) continue;
      const ex = xOf(lastT);
      const ey = yOf(lastP);
      if (pl.summited) {
        drawSummitFlagIcon(ctx, ex, ey, pl.color, isLight);
      } else if (model.live && !pl.died) {
        ctx.save();
        ctx.beginPath();
        ctx.arc(ex, ey, 6.5, 0, Math.PI * 2);
        ctx.fillStyle = withAlpha(pl.color, 0.24);
        ctx.fill();
        ctx.beginPath();
        ctx.arc(ex, ey, 3.6, 0, Math.PI * 2);
        ctx.fillStyle = pl.color;
        ctx.fill();
        ctx.strokeStyle = stageBg;
        ctx.lineWidth = 1.5;
        ctx.stroke();
        ctx.restore();
      } else if (pl.fallen && !pl.died) {
        ctx.save();
        ctx.beginPath();
        ctx.arc(ex, ey, 4.2, 0, Math.PI * 2);
        ctx.fillStyle = stageBg;
        ctx.fill();
        ctx.strokeStyle = pl.color;
        ctx.lineWidth = 2;
        ctx.stroke();
        ctx.restore();
      }
    }

    // 绘制 石化 / 倒地 / 死亡 事件图标 (死亡压在最上层确保最醒目)
    if (events.length) {
      const orderRank = { petrify: 1, down: 2, death: 3 };
      const sortedEvents = [...events].sort((a, b) => (orderRank[a.type] || 0) - (orderRank[b.type] || 0));
      for (const ev of sortedEvents) {
        if (ev.t < minT || ev.t > maxT) continue;
        const ex = xOf(ev.t);
        const ey = yOf(ev.p);
        const col = resolveCssColor(`var(${ev.colorVar})`, ev.fallbackColor);
        if (ev.type === "petrify") drawPetrifyIcon(ctx, ex, ey, col, isLight);
        else if (ev.type === "down") drawDownIcon(ctx, ex, ey, col, isLight);
        else if (ev.type === "death") drawDeathIcon(ctx, ex, ey, col, isLight, () => draw());
      }
    }

    // 11. 绘制 Y 轴与 X 轴文字刻度 (在裁切区之外)
    ctx.save();
    ctx.font = '600 10px "Cascadia Mono", Consolas, monospace';
    ctx.fillStyle = axisColor;

    // Y 轴刻度
    ctx.textAlign = "right";
    ctx.textBaseline = "middle";
    for (const v of yTicks) {
      ctx.fillText(`${Math.round(v / 10)}%`, pad.left - 8, yOf(v));
    }

    // X 轴底线
    ctx.strokeStyle = withAlpha(axisColor, 0.28);
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(pad.left, plotBottom + 0.5);
    ctx.lineTo(pad.left + plotW, plotBottom + 0.5);
    ctx.stroke();

    // X 轴刻度
    const tickStep = pickTimeTickStep(spanT, plotW);
    const firstTick = Math.ceil(minT / tickStep) * tickStep;
    const showSec = tickStep < 60_000;
    ctx.textAlign = "center";
    ctx.textBaseline = "top";
    for (let t = firstTick; t <= maxT; t += tickStep) {
      const tx = xOf(t);
      if (tx < pad.left + 14 || tx > pad.left + plotW - 14) continue;
      ctx.beginPath();
      ctx.moveTo(tx, plotBottom);
      ctx.lineTo(tx, plotBottom + 4);
      ctx.stroke();
      ctx.fillText(formatAxisTime(t, showSec), tx, plotBottom + 7);
    }
    ctx.restore();
  }

  function updateTooltip(clientX, clientY) {
    if (!geom || hoverT === null || dragState?.active) {
      tooltip.hidden = true;
      return;
    }

    const { zones, visiblePlayers, campfires, events, xOf, yOf, width, height } = geom;
    const activeZone = zones.find((z) => hoverT >= z.startT && hoverT <= z.endT) || null;
    const rows = [];
    const sampled = [];

    for (const pl of visiblePlayers) {
      const val = sampleProgressAt(pl.points, hoverT);
      if (val === null) continue;
      sampled.push({ pl, val });
      rows.push(`<div class="climb-tip-row"><i style="background:${esc(pl.color)}"></i><span class="climb-tip-name">${esc(pl.name)}</span><strong class="mono">${(val / 10).toFixed(1)}%</strong></div>`);
    }

    if (!rows.length) {
      tooltip.hidden = true;
      return;
    }

    // 若两位选手都有值, 展示此刻领先差
    let diffHtml = "";
    if (sampled.length === 2) {
      const diff = (sampled[0].val - sampled[1].val) / 10;
      if (Math.abs(diff) >= 0.1) {
        const leader = diff > 0 ? sampled[0].pl : sampled[1].pl;
        diffHtml = `<div class="climb-tip-diff">${esc(leader.name)} 领先 <b class="mono">+${Math.abs(diff).toFixed(1)}%</b></div>`;
      } else {
        diffHtml = `<div class="climb-tip-diff">双方并驾齐驱</div>`;
      }
    }

    // 检查是否靠近某个营火或异常事件 (石化/倒地/死亡) 标记
    const hx = xOf(hoverT);
    const stageRect = stage.getBoundingClientRect();
    const localY = clientY - stageRect.top;
    let nearestFire = null;
    let bestDist = 18;
    for (const f of campfires) {
      const d = Math.hypot(xOf(f.t) - hx, yOf(f.p) - localY);
      if (d < bestDist) {
        bestDist = d;
        nearestFire = f;
      }
    }
    let nearestEv = null;
    let bestEvDist = 20;
    for (const ev of events || []) {
      const d = Math.hypot(xOf(ev.t) - hx, yOf(ev.p) - localY);
      if (d < bestEvDist) {
        bestEvDist = d;
        nearestEv = ev;
      }
    }
    const fireHtml = nearestFire
      ? `<div class="climb-tip-fire">营火 · ${esc(nearestFire.playerName)} · ${esc(nearestFire.biomeName)} (${esc(clockMs(nearestFire.t))}${nearestFire.est ? "~" : ""})</div>`
      : "";
    const evHtml = nearestEv
      ? `<div class="climb-tip-event is-${esc(nearestEv.type)}">${esc(EVENT_TYPE_META[nearestEv.type]?.label || "事件")} · ${esc(nearestEv.playerName)} (${esc(clockMs(nearestEv.t))})</div>`
      : "";

    tooltip.innerHTML = `<div class="climb-tip-head">
      <strong class="mono">${esc(formatAxisTime(hoverT, true))}</strong>
      ${activeZone ? `<span class="climb-tip-zone" style="--z-c:${esc(activeZone.color)}">${esc(activeZone.name)}</span>` : ""}
    </div>
    ${rows.join("")}
    ${diffHtml}
    ${evHtml}
    ${fireHtml}`;
    tooltip.hidden = false;

    const tipW = tooltip.offsetWidth || 180;
    const tipH = tooltip.offsetHeight || 74;
    let left = hx + 14;
    if (left + tipW > width - 8) left = hx - tipW - 14;
    left = Math.max(8, Math.min(width - tipW - 8, left));
    const top = Math.max(8, Math.min(height - tipH - 8, localY - tipH / 2));
    tooltip.style.left = `${left}px`;
    tooltip.style.top = `${top}px`;
  }

  // ===== 指针 / 滚轮 / 键盘 / 右键交互 =====
  function onPointerDown(e) {
    if (e.button !== 0 || !geom) return;
    const rect = canvas.getBoundingClientRect();
    const x = e.clientX - rect.left;
    const y = e.clientY - rect.top;
    if (x < geom.pad.left || x > geom.pad.left + geom.plotW || y < geom.pad.top || y > geom.plotBottom) return;
    canvas.focus({ preventScroll: true });
    dragState = { startX: x, curX: x, active: false };
    try { canvas.setPointerCapture(e.pointerId); } catch {}
  }

  function onPointerMove(e) {
    if (!geom) return;
    const rect = canvas.getBoundingClientRect();
    const x = e.clientX - rect.left;
    const y = e.clientY - rect.top;

    if (dragState) {
      dragState.curX = x;
      if (Math.abs(dragState.curX - dragState.startX) >= 8) {
        dragState.active = true;
        tooltip.hidden = true;
      }
      draw();
      return;
    }

    if (x >= geom.pad.left && x <= geom.pad.left + geom.plotW && y >= geom.pad.top && y <= geom.plotBottom) {
      hoverT = Math.max(geom.minT, Math.min(geom.maxT, geom.tOfX(x)));
      draw();
      updateTooltip(e.clientX, e.clientY);
    } else if (hoverT !== null) {
      hoverT = null;
      tooltip.hidden = true;
      draw();
    }
  }

  function onPointerUp(e) {
    if (!dragState || !geom) {
      dragState = null;
      return;
    }
    const { startX, curX, active } = dragState;
    dragState = null;
    try { canvas.releasePointerCapture(e.pointerId); } catch {}

    if (active && Math.abs(curX - startX) >= 12) {
      const leftX = Math.max(geom.pad.left, Math.min(startX, curX));
      const rightX = Math.min(geom.pad.left + geom.plotW, Math.max(startX, curX));
      const t0 = geom.tOfX(leftX);
      const t1 = geom.tOfX(rightX);
      if (t1 - t0 >= 3_000) {
        zoomRange = { minT: Math.max(0, t0), maxT: Math.min(geom.totalMs, t1) };
        syncLegend();
      }
    }
    draw();
  }

  function onPointerLeave() {
    if (dragState) return;
    if (hoverT !== null || !tooltip.hidden) {
      hoverT = null;
      tooltip.hidden = true;
      draw();
    }
  }

  function onContextMenu(e) {
    if (!geom) return;
    e.preventDefault();
    resetZoom();
  }

  function onAuxClick(e) {
    // 鼠标中键在动态高度与 100% 全览之间切换 (仅实时对局允许)
    if (e.button !== 1) return;
    if (!geom || !allowYToggle) return;
    e.preventDefault();
    toggleYMode();
  }

  function onMouseDownAux(e) {
    // 阻止中键默认自动滚动
    if (e.button !== 1 || !geom) return;
    e.preventDefault();
  }

  function onDblClick() {
    resetZoom();
  }

  function onWheel(e) {
    if (!geom) return;
    const { zoomed } = getViewRange();

    // Ctrl/Meta + 滚轮: 围绕鼠标位置缩放
    if (e.ctrlKey || e.metaKey) {
      e.preventDefault();
      const rect = canvas.getBoundingClientRect();
      const centerT = geom.tOfX(Math.max(geom.pad.left, Math.min(geom.pad.left + geom.plotW, e.clientX - rect.left)));
      zoomAround(centerT, e.deltaY > 0 ? 1.25 : 0.8);
      return;
    }

    // 横向滚动 (触控板双指左右滑或 Shift+滚轮): 缩放态平移视口
    const horizontalDelta = Math.abs(e.deltaX) > Math.abs(e.deltaY)
      ? e.deltaX
      : (e.shiftKey ? e.deltaY : 0);
    if (zoomed && Math.abs(horizontalDelta) > 0) {
      e.preventDefault();
      const frac = Math.max(-0.35, Math.min(0.35, horizontalDelta / 320));
      panByFraction(frac);
    }
  }

  function onKeyDown(e) {
    if (!geom) return;
    if (e.key === "ArrowLeft") {
      e.preventDefault();
      panByFraction(-0.15);
    } else if (e.key === "ArrowRight") {
      e.preventDefault();
      panByFraction(0.15);
    } else if (e.key === "Escape" || e.key === "0") {
      e.preventDefault();
      resetZoom();
    } else if (e.key === "+" || e.key === "=") {
      e.preventDefault();
      zoomAround((geom.minT + geom.maxT) / 2, 0.78);
    } else if (e.key === "-") {
      e.preventDefault();
      zoomAround((geom.minT + geom.maxT) / 2, 1.28);
    }
  }

  function onLegendClick(e) {
    const btn = e.target.closest("button");
    if (!btn) return;
    e.stopPropagation();
    if (btn.dataset.climbPlayer) {
      const id = btn.dataset.climbPlayer;
      if (hiddenPlayers.has(id)) hiddenPlayers.delete(id);
      else hiddenPlayers.add(id);
      syncLegend();
      draw();
    } else if (btn.dataset.climbFire) {
      showCampfires = !showCampfires;
      syncLegend();
      draw();
    } else if (btn.dataset.climbEvent) {
      const type = btn.dataset.climbEvent;
      if (hiddenEventTypes.has(type)) hiddenEventTypes.delete(type);
      else hiddenEventTypes.add(type);
      syncLegend();
      draw();
    } else if (btn.dataset.climbReset) {
      resetZoom();
    }
  }

  function onWindowKeyDown(e) {
    if (!sectionEl.isConnected) {
      cleanupAll();
      return;
    }
    if (hoverT === null || document.activeElement === canvas) return;
    if (e.target && /^(INPUT|TEXTAREA|SELECT)$/.test(e.target.tagName)) return;
    onKeyDown(e);
  }

  const onThemeChange = () => {
    if (!sectionEl.isConnected) {
      cleanupAll();
      return;
    }
    syncLegend();
    draw();
  };

  function cleanupAll() {
    observer.disconnect();
    window.removeEventListener("keydown", onWindowKeyDown);
    window.removeEventListener("pcsr-theme-change", onThemeChange);
    canvas.removeEventListener("pointerdown", onPointerDown);
    canvas.removeEventListener("pointermove", onPointerMove);
    canvas.removeEventListener("pointerup", onPointerUp);
    canvas.removeEventListener("pointercancel", onPointerUp);
    canvas.removeEventListener("pointerleave", onPointerLeave);
    canvas.removeEventListener("contextmenu", onContextMenu);
    canvas.removeEventListener("dblclick", onDblClick);
    canvas.removeEventListener("auxclick", onAuxClick);
    canvas.removeEventListener("mousedown", onMouseDownAux);
    canvas.removeEventListener("wheel", onWheel);
    canvas.removeEventListener("keydown", onKeyDown);
    legendEl.removeEventListener("click", onLegendClick);
  }

  canvas.tabIndex = 0;
  canvas.setAttribute("role", "img");
  canvas.setAttribute("aria-label", "攀登曲线：展示双方随时间推进的攀爬进度与群系篝火节点");
  canvas.addEventListener("pointerdown", onPointerDown);
  canvas.addEventListener("pointermove", onPointerMove);
  canvas.addEventListener("pointerup", onPointerUp);
  canvas.addEventListener("pointercancel", onPointerUp);
  canvas.addEventListener("pointerleave", onPointerLeave);
  canvas.addEventListener("contextmenu", onContextMenu);
  canvas.addEventListener("dblclick", onDblClick);
  canvas.addEventListener("auxclick", onAuxClick);
  canvas.addEventListener("mousedown", onMouseDownAux);
  canvas.addEventListener("wheel", onWheel, { passive: false });
  canvas.addEventListener("keydown", onKeyDown);
  legendEl.addEventListener("click", onLegendClick);
  window.addEventListener("keydown", onWindowKeyDown);
  window.addEventListener("pcsr-theme-change", onThemeChange);

  const observer = new ResizeObserver(() => {
    if (!sectionEl.isConnected) {
      cleanupAll();
      return;
    }
    draw();
  });
  observer.observe(stage);

  syncLegend();
  draw();

  return {
    update(nextModel) {
      const wasLive = Boolean(model?.live);
      model = nextModel;
      // 实时对局结束 (live -> finished): 自动切到 100% 高度全览
      if (allowYToggle && wasLive && nextModel && nextModel.live === false) {
        yMode = "full";
      }
      syncLegend();
      draw();
    },
    destroy: cleanupAll
  };
}
