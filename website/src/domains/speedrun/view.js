import { clockMs, dateTime, integer, snapshotTime } from "../../core/format.js";
import { esc, emptyState, flag } from "../../core/dom.js";
import { biomeInfo, displayName, playstyleInfo, TRACKABLE_BIOMES } from "../../core/game.js";
import { gradeChipButton, gradePill } from "../../core/grade.js";

export const SR_KINDS = [
  { key: "allpeak", name: "全山标准", wire: "allpeak", subKey: 0, category: 0, note: "从海岸到顶峰完整登顶" },
  { key: "ascent7", name: "天阶 7", wire: "ascent", subKey: 7, category: 1, note: "天阶 7 难度全山登顶", ascent: 7 },
  { key: "ascent8", name: "天阶 8", wire: "ascent", subKey: 8, category: 1, note: "天阶 8 难度全山登顶（强制天底）", ascent: 8 },
  { key: "bpt", name: "BPT", wire: "bpt", subKey: 0, category: 3, note: "四层互斥赛段最优组合的理论最快时间" },
  { key: "sprint", name: "单群系冲刺", wire: "sprint", subKey: 0, category: 2, note: "单群系赛段短途冲刺", hasGrid: true },
  { key: "segment", name: "群系赛段", wire: "segment", subKey: 0, category: 3, note: "各群系赛段单段最快用时", hasGrid: true }
];

export function srKind(key) {
  return SR_KINDS.find((item) => item.key === key) || SR_KINDS[0];
}

export function srCategoryName(kind) {
  if (kind === "ascent") return "天阶";
  if (kind === "bpt") return "BPT";
  if (kind === "sprint") return "单群系冲刺";
  if (kind === "segment") return "群系赛段";
  return "全山标准";
}

export function speedrunHero() {
  return `<div class="page-masthead enter"><div><div class="eyebrow">GLOBAL SPEEDRUN BOARD</div><h1>全服速通榜</h1>
    <p>查看全服玩家的速通成绩，点击任意玩家可打开其完整攀爬档案。</p></div>
    <div class="page-total"><strong>${TRACKABLE_BIOMES.length}</strong><span>个可采集群系</span></div></div>`;
}

export function speedrunToolbar(kind, playstyle, view) {
  const isBpt = kind === "bpt";
  const kindButtons = SR_KINDS.map((item) => {
    const active = item.key === kind;
    if (item.ascent !== undefined) {
      return gradeChipButton(item.ascent, {
        label: item.name,
        pressed: active,
        attrs: `data-sr-kind="${item.key}"`
      });
    }
    return `<button type="button" class="pill${active ? " selected" : ""}" aria-pressed="${active}" data-sr-kind="${item.key}">${esc(item.name)}</button>`;
  }).join("");
  return `<section class="sr-toolbar notice-sheet enter" aria-label="速通榜筛选">
    <div class="sr-toolbar-row">
      <div class="pill-group grades" role="group" aria-label="榜单类别">${kindButtons}</div>
      <div class="sr-toolbar-right">
        <div class="pill-group" role="group" aria-label="玩法">
          <button type="button" class="pill${playstyle === 0 ? " selected" : ""}" aria-pressed="${playstyle === 0}" data-sr-playstyle="0">标准</button>
          <button type="button" class="pill pill-pure${playstyle === 1 ? " selected" : ""}" aria-pressed="${playstyle === 1}" data-sr-playstyle="1">纯体术</button>
        </div>
        <div class="pill-group" role="group" aria-label="视图">
          <button type="button" class="pill${view !== "avg" ? " selected" : ""}" aria-pressed="${view !== "avg"}" data-sr-view="best"${isBpt ? ' disabled title="BPT 仅支持最佳视图"' : ""}>最佳</button>
          <button type="button" class="pill${view === "avg" ? " selected" : ""}" aria-pressed="${view === "avg"}" data-sr-view="avg"${isBpt ? ' disabled title="BPT 仅支持最佳视图"' : ""}>平均</button>
        </div>
      </div>
    </div>
  </section>`;
}

export function speedrunGrid(overview, selectedBiome, playstyle, view, refreshedAt) {
  const byBiome = new Map((Array.isArray(overview) ? overview : []).map((entry) => [Number(entry.sub_key), entry]));
  const cards = TRACKABLE_BIOMES.map((biome) => {
    const entry = byBiome.get(biome.index);
    const has = entry && Number(entry.value_ms) > 0;
    const name = has ? displayName(entry) : "暂无纪录";
    const time = has ? clockMs(entry.value_ms) : "--:--.---";
    const isSelected = biome.index === selectedBiome;
    return `<button type="button" class="sr-grid-cell${isSelected ? " selected" : ""}${has ? "" : " is-empty"}" aria-pressed="${isSelected}" data-sr-biome="${biome.index}" style="--biome:${biome.hex}">
      <span class="sr-grid-biome">${esc(biome.name)}</span>
      <strong class="sr-grid-time">${esc(time)}</strong>
      <span class="sr-grid-player">${has ? flag(entry.country) : ""} ${esc(name)}</span>
    </button>`;
  }).join("");
  const selectedInfo = biomeInfo(selectedBiome);
  return `<section class="sr-grid notice-sheet enter" aria-labelledby="sr-grid-title">
    <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">BIOME OVERVIEW</div><h2 id="sr-grid-title">10 个可采集群系榜首</h2>
      <p>${esc(playstyleInfo(playstyle).name)} · ${view === "avg" ? "平均用时（样本 ≥10 次）" : "最佳成绩"} · 点击群系切换下方榜单</p></div>
      <span class="muted">${refreshedAt ? `更新于 ${esc(snapshotTime(refreshedAt))}` : ""}</span></div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="sr-grid-box" style="--active-biome:${selectedInfo?.hex || "var(--accent)"}">${cards}</div>
  </section>`;
}

function shortSplitMs(ms) {
  const tenths = Math.floor(Math.max(0, Number(ms) || 0) / 100);
  const minutes = Math.floor(tenths / 600);
  const seconds = Math.floor((tenths % 600) / 10);
  return `${minutes}:${String(seconds).padStart(2, "0")}.${tenths % 10}`;
}

function bptRouteHtml(entry) {
  const segments = Array.isArray(entry.segments) ? entry.segments : [];
  const route = Array.isArray(entry.route) ? entry.route : [];
  const items = segments.length
    ? segments.map((seg) => ({ biome: Number(seg.biome), ms: Number(seg.ms) || 0 }))
    : route.map((biome, i) => ({ biome: Number(biome), ms: 0 }));
  if (!items.length) return `<span class="sr-route-empty">组合数据同步中</span>`;

  // 按 4 个互斥层分组: 1 / 1 / 1 / 2 个群系, 组内用 + 连接, 组间用 → 连接
  const groups = [];
  let cursor = 0;
  for (const size of [1, 1, 1, 2]) {
    const part = items.slice(cursor, cursor + size);
    cursor += part.length;
    if (part.length) groups.push(part);
  }
  const title = items.map((seg) => `${biomeInfo(seg.biome)?.name || "群系"} ${clockMs(seg.ms)}`).join(" → ");
  return `<span class="sr-route" title="${esc(title)}">${groups.map((group) => `<span class="sr-route-layer">${group.map((seg) => {
    const info = biomeInfo(seg.biome);
    const label = info?.name || `群系${seg.biome}`;
    return `<span class="sr-biome-chip" style="--biome:${info?.hex || "var(--accent)"}"><i></i><em>${esc(label)}</em>${seg.ms > 0 ? `<b>${esc(shortSplitMs(seg.ms))}</b>` : ""}</span>`;
  }).join('<span class="sr-route-join">+</span>')}</span>`).join('<span class="sr-route-arrow" aria-hidden="true">→</span>')}</span>`;
}

export function speedrunBoard(entries, kind, playstyle, view, offset, total, refreshedAt, biomeIndex = null) {
  const info = srKind(kind);
  const isBpt = kind === "bpt";
  // BPT 固定为最佳组合, 无平均视图与达成时间
  const isAvg = view === "avg" && !isBpt;
  const biomeTitle = info.hasGrid && biomeIndex !== null ? ` · ${biomeInfo(biomeIndex)?.name || ""}` : "";
  const rows = (Array.isArray(entries) ? entries : []).map((entry, index) => {
    const rank = integer(entry.rank) || offset + index + 1;
    const name = displayName(entry);
    const secondary = isBpt
      ? ""
      : isAvg
        ? `完赛次数 ${integer(entry.finishes)}`
        : (Number(entry.achieved_at) > 0 ? dateTime(entry.achieved_at) : "达成时间未记录");
    return `<li><a class="sr-row${isBpt ? " is-bpt" : ""}" href="#/player/${encodeURIComponent(entry.steam_id)}">
      <span class="sr-rank${rank <= 3 ? " is-top" : ""}">#${rank}</span>
      <span class="sr-player">${flag(entry.country)} <span class="sr-name">${esc(name)}</span></span>
      ${isBpt ? `<span class="sr-route-cell">${bptRouteHtml(entry)}</span>` : ""}
      <strong class="sr-time">${esc(Number(entry.value_ms) > 0 ? clockMs(entry.value_ms) : "--:--.---")}</strong>
      ${isBpt ? "" : `<span class="sr-aux">${esc(secondary)}</span>`}
    </a></li>`;
  }).join("");
  const titleSuffix = isBpt ? "榜" : isAvg ? "平均榜" : "最佳榜";
  return `<section class="sr-board notice-sheet enter enter-delay" aria-labelledby="sr-board-title">
    <div class="sheet-head"><div class="section-heading section-compact">
      <div>
        <div class="eyebrow">${esc(playstyleInfo(playstyle).name)} · ${isBpt ? "BPT" : isAvg ? "AVG" : "BEST"}</div>
        <h2 id="sr-board-title" class="sr-board-title">${info.ascent !== undefined ? `${gradePill(info.ascent)} ` : esc(info.name)}${esc(biomeTitle)} ${titleSuffix}</h2>
        <p>${esc(info.note)}${isAvg ? " · 平均榜需至少 10 次有效样本才可上榜" : ""}</p>
      </div>
      <div class="sr-meta"><span>共 ${integer(total)} 位玩家</span><span>${refreshedAt ? `刷新于 ${esc(snapshotTime(refreshedAt))}` : ""}</span></div>
    </div></div>
    ${isBpt ? `<div class="sr-bpt-rule" aria-label="BPT 路线规则">
      <span class="sr-bpt-rule-label">组合规则</span>
      <span class="sr-bpt-rule-step" style="--biome:var(--biome-0)">海岸</span><i>→</i>
      <span class="sr-bpt-rule-step"><b style="--biome:var(--biome-1)">雨林</b><em>/</em><b style="--biome:var(--biome-2)">森蕈</b></span><i>→</i>
      <span class="sr-bpt-rule-step"><b style="--biome:var(--biome-3)">雪山</b><em>/</em><b style="--biome:var(--biome-4)">方山</b></span><i>→</i>
      <span class="sr-bpt-rule-step"><b style="--biome:var(--biome-5)">火山</b>+<b style="--biome:var(--biome-6)">熔炉</b><em> 或 </em><b style="--biome:var(--biome-7)">雾沼</b>+<b style="--biome:var(--biome-8)">城塞</b></span>
    </div>` : ""}
    <div class="perforation" aria-hidden="true"></div>
    <div class="sr-labels${isBpt ? " is-bpt" : ""}" aria-hidden="true"><span>排名</span><span>选手</span>${isBpt ? "<span>最优群系组合</span>" : ""}<span>${isAvg ? "平均用时" : isBpt ? "BPT 用时" : "最佳用时"}</span>${isBpt ? "" : `<span>${isAvg ? "完赛次数" : "达成时间"}</span>`}</div>
    ${rows ? `<ol class="sr-list">${rows}</ol>` : emptyState("榜单还没有成绩", isAvg ? "平均视图需至少 10 次有效样本才能上榜，继续挑战吧。" : "完成一局对应赛制的计分对局后，PB 会自动同步到这里。", '<a class="button button-secondary" href="#/leaderboard">先看看冲线榜</a>')}
  </section>`;
}
