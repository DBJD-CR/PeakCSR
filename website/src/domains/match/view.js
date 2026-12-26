import { clockParts, dateTime, delta, integer, timeAgo } from "../../core/format.js";
import { esc, icon } from "../../core/dom.js";
import { formatInfo, resolveEndReason } from "../../core/game.js";

export function renderMatchTimeHtml(settledAt) {
  const ts = Number(settledAt);
  if (!Number.isFinite(ts) || ts <= 0) return "";
  const full = dateTime(ts);
  const rel = timeAgo(ts);
  return `<time class="mcard-time mono" datetime="${esc(new Date(ts).toISOString())}" data-tip="对局时间 · ${esc(full)}">${esc(rel)}</time>`;
}

export function renderClockHtml(milliseconds) {
  const parts = clockParts(milliseconds);
  if (!parts.valid) return "";
  return `<span class="clock-main">${esc(parts.main)}</span><span class="clock-ms">${esc(parts.ms)}</span>`;
}

export function renderEloChangeHtml(before, after, change, { isVoid = false } = {}) {
  const b = integer(before);
  const a = integer(after);
  const d = integer(change);
  const seq = b > 0 && a > 0
    ? `${b} → ${a}`
    : a > 0
      ? `${a}`
      : "";
  const deltaCls = isVoid ? "neutral" : d > 0 ? "up" : d < 0 ? "down" : "neutral";
  const deltaText = isVoid ? "±0" : delta(d);
  if (!seq && isVoid) return `<span class="mcard-elo-seq">不计分</span>`;
  return `${seq ? `<span class="mcard-elo-seq">${esc(seq)}</span>` : ""}<span class="mcard-delta ${deltaCls}">${esc(deltaText)}</span>`;
}

export function publicMatchMeta(match) {
  return {
    matchKey: String(match.matchKey || ""),
    querySteamId: String(match.winnerSteamId || match.loserSteamId || ""),
    inviteCode: match.inviteCode || "",
    seed: match.seed,
    seedType: match.seedType,
    levelIndex: match.levelIndex,
    biomeCode: match.biomeCode || match.biomeLabel || "",
    segmentWeights: match.segmentWeights || null,
    endReason: match.endReason || match.finishReason || match.lossReason || "",
    format: match.format,
    ascent: match.ascent,
    playstyle: match.playstyle,
    route: match.route,
    durationMs: Number(match.durationMs) || 0,
    isVoid: false,
    verifyMethod: match.verifyMethod,
    settledAt: match.settledAt,
    leftLabel: "胜方",
    rightLabel: "败方",
    winnerName: match.winnerName || "匿名攀登者",
    loserName: match.loserName || "匿名攀登者",
    leftName: match.winnerName || "匿名攀登者",
    rightName: match.loserName || "匿名攀登者",
    leftSteamId: match.winnerSteamId || "",
    rightSteamId: match.loserSteamId || "",
    leftDelta: integer(match.winnerDelta),
    rightDelta: integer(match.loserDelta),
    leftEloBefore: integer(match.winnerEloBefore),
    leftEloAfter: integer(match.winnerEloAfter),
    rightEloBefore: integer(match.loserEloBefore),
    rightEloAfter: integer(match.loserEloAfter),
    leftProgress: Math.min(1, Math.max(0, Number(match.winnerProgress) || 0)),
    rightProgress: Math.min(1, Math.max(0, Number(match.loserProgress) || 0)),
    leftEnteredNadir: typeof match.winnerEnteredNadir === "boolean" ? match.winnerEnteredNadir : null,
    rightEnteredNadir: typeof match.loserEnteredNadir === "boolean" ? match.loserEnteredNadir : null,
    leftTone: "is-win",
    rightTone: "is-loss"
  };
}

export function buildPublicMetaMap(matches) {
  const map = new Map();
  for (const m of Array.isArray(matches) ? matches : []) {
    const key = String(m.matchKey || `${m.inviteCode || ""}|${m.seed || ""}|${m.settledAt || ""}`);
    map.set(key, publicMatchMeta(m));
  }
  return map;
}

export function matchCard(match, { highlighted = false } = {}) {
  const key = String(match.matchKey || `${match.inviteCode || ""}|${match.seed || ""}|${match.settledAt || ""}`);
  const hasDuration = Number(match.durationMs) > 0;
  const wName = match.winnerName || "匿名攀登者";
  const lName = match.loserName || "匿名攀登者";
  const wEloHtml = renderEloChangeHtml(match.winnerEloBefore, match.winnerEloAfter, match.winnerDelta);
  const lEloHtml = renderEloChangeHtml(match.loserEloBefore, match.loserEloAfter, match.loserDelta);
  const outcomeHtml = hasDuration
    ? `<strong class="mcard-clock">${renderClockHtml(match.durationMs)}</strong>`
    : `<span class="mcard-reason">${esc(resolveEndReason(match))}</span>`;

  return `<article class="mcard${highlighted ? " is-highlight" : ""}" data-match-key="${esc(key)}">
    <div class="mcard-main">
      <div class="mcard-side is-win">
        <a class="mcard-name" href="#/player/${encodeURIComponent(match.winnerSteamId)}">${esc(wName)}</a>
        <div class="mcard-elo mono">${wEloHtml}</div>
      </div>
      <span class="mcard-vs" aria-hidden="true">vs</span>
      <div class="mcard-side is-loss">
        <a class="mcard-name" href="#/player/${encodeURIComponent(match.loserSteamId)}">${esc(lName)}</a>
        <div class="mcard-elo mono">${lEloHtml}</div>
      </div>
      <div class="mcard-outcome">
        <div class="mcard-outcome-body">
          ${outcomeHtml}
          ${renderMatchTimeHtml(match.settledAt)}
        </div>
        <button type="button" class="mcard-chevron" aria-expanded="false" aria-label="展开对局详情">${icon("chevron")}</button>
      </div>
    </div>
    <div class="mcard-drawer" aria-hidden="true" inert><div class="mcard-drawer-clip"></div></div>
  </article>`;
}

export function matchFeed(matches, { highlightKey = "" } = {}) {
  const list = Array.isArray(matches) ? matches : [];
  const ordered = highlightKey
    ? [...list.filter((m) => m.matchKey === highlightKey), ...list.filter((m) => m.matchKey !== highlightKey)]
    : list;
  return `<div class="mcard-list">${ordered.map((m) => matchCard(m, { highlighted: Boolean(highlightKey && m.matchKey === highlightKey) })).join("")}</div>`;
}

export function matchesSummaryStrip(matches) {
  const list = Array.isArray(matches) ? matches : [];
  if (!list.length) return "";
  // 最快冲线按「标准玩法 + 全山标准」口径; 平均完赛用时统计除单群系冲刺外的全部赛制与玩法完赛
  const standard = list.filter((m) => Number(m.format) === 0 && Number(m.playstyle || 0) === 0 && Number(m.durationMs) > 0);
  const nonSprintTimed = list.filter((m) => Number(m.format) !== 2 && Number(m.durationMs) > 0 && !m.isVoid);
  const fastest = standard.reduce((best, m) => (!best || Number(m.durationMs) < Number(best.durationMs) ? m : best), null);
  const avgMs = nonSprintTimed.length ? Math.round(nonSprintTimed.reduce((sum, m) => sum + Number(m.durationMs), 0) / nonSprintTimed.length) : 0;
  const pureCount = list.filter((m) => Number(m.playstyle) === 1).length;
  const hardcoreCount = list.filter((m) => Number(m.format) === 1).length;
  return `<div class="matches-kpis">
    <div class="matches-kpi"><span>最快冲线</span><strong class="matches-kpi-clock">${fastest ? renderClockHtml(fastest.durationMs) : "—"}</strong><small>${fastest ? `${esc(fastest.winnerName)} · 全山标准` : "暂无计时"}</small></div>
    <div class="matches-kpi" data-tip="平均完赛用时" data-tip-sub="统计全山标准与高难天阶的完赛用时（含所有玩法），不含单群系冲刺"><span>平均完赛用时</span><strong class="matches-kpi-clock">${avgMs > 0 ? renderClockHtml(avgMs) : "—"}</strong><small>${nonSprintTimed.length} 场完赛 · 不含单群系冲刺</small></div>
    <div class="matches-kpi"><span>高难天阶</span><strong>${hardcoreCount}</strong><small>占比 ${Math.round((hardcoreCount / list.length) * 100)}%</small></div>
    <div class="matches-kpi"><span>纯体术</span><strong>${pureCount}</strong><small>占比 ${Math.round((pureCount / list.length) * 100)}%</small></div>
  </div>`;
}
