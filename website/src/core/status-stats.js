import { esc } from "./dom.js";
import { integer } from "./format.js";

// PEAK 游戏本体真实序列化色卡 (PEAK_Data/level4 + resources.assets CharacterAfflictions.STATUSTYPE 0..14)
// 同时供实时观战体力条与战报/实时累计异常统计卡片复用
export const AFFLICTION_DEFS = [
  { key: "inj", name: "受伤", color: "#FF5300", shadow: "#A50F00", icon: "./assets/status/Injury.png" },
  { key: "hun", name: "饥饿", color: "#FFBD16", shadow: "#A47700", icon: "./assets/status/Hunger.png" },
  { key: "cld", name: "寒冷", color: "#00BCFF", shadow: "#0061BF", icon: "./assets/status/Cold.png" },
  { key: "poi", name: "中毒", color: "#A139FF", shadow: "#76009D", icon: "./assets/status/Poison.png" },
  { key: "crab", name: "螃蟹", color: "#E13542", shadow: "#98001A", icon: "./assets/status/Crab.png" },
  { key: "cur", name: "诅咒", color: "#1B0043", shadow: "#635660", dark: true, icon: "./assets/status/Curse.png" },
  { key: "drw", name: "困倦", color: "#FF5CA4", shadow: "#C531A1", icon: "./assets/status/Drowsy.png" },
  { key: "wt", name: "负重", color: "#A65A1C", shadow: "#7B3A1F", icon: "./assets/status/Weight.png" },
  { key: "hot", name: "高温", color: "#C80918", shadow: "#970021", icon: "./assets/status/Hot.png" },
  { key: "thn", name: "荆棘", color: "#768E00", shadow: "#5F7135", icon: "./assets/status/Thorns.png" },
  { key: "spr", name: "孢子", color: "#A65C63", shadow: "#7D4C72", icon: "./assets/status/Spores.png" },
  { key: "web", name: "蛛网", color: "#E6E6E7", shadow: "#848484", lightOnLight: true, icon: "./assets/status/Web.png" },
  { key: "arr", name: "箭伤", color: "#D1A072", shadow: "#B27747", icon: "./assets/status/Arrow.png" },
  { key: "pet", name: "石化", color: "#858CAB", shadow: "#171852", icon: "./assets/status/Petrify.png" },
  { key: "fly", name: "捕蝇草", color: "#187B32", shadow: "#0A4F31", icon: "./assets/status/FlyTrap.png" }
];

const AFF_DEF_BY_KEY = new Map(AFFLICTION_DEFS.map((d) => [d.key, d]));
// 负重 (wt) 仅展示在实时体力条中，不计入战报与实时观战的累计异常状态统计
const EXCLUDED_AFF_STAT_KEYS = new Set(["wt"]);

export const EXTRA_STAMINA_ICON = "./assets/status/Stamina.png";
export const PETRIFY_STATUS_ICON = "./assets/status/Petrify.png";
export const DOWN_STATUS_ICON = "./assets/status/Drowsy.png";
export const DEAD_STATUS_ICON = "./assets/status/Dead.png";

export function renderDeadIcon(className = "aff-meta-img") {
  return `<img class="${className}" src="${DEAD_STATUS_ICON}" alt="" decoding="async">`;
}

export function renderStatusMask(iconUrl, className = "live-aff-ico") {
  const safe = esc(iconUrl);
  return `<i class="${className}" style="-webkit-mask-image:url('${safe}');mask-image:url('${safe}')" aria-hidden="true"></i>`;
}

export function hasAnyAffStats(stats) {
  if (!stats || typeof stats !== "object") return false;
  if (integer(stats.downs) > 0 || integer(stats.deaths) > 0) return true;
  if (stats.aff && typeof stats.aff === "object") {
    for (const [k, v] of Object.entries(stats.aff)) {
      if (EXCLUDED_AFF_STAT_KEYS.has(String(k || "").toLowerCase())) continue;
      if (integer(v) > 0) return true;
    }
  }
  // 即使全 0, 只要服务端明确下发了统计对象 (非 peer 空壳) 也可展示
  return stats.peer !== true && (stats.downs !== undefined || stats.deaths !== undefined);
}

// 渲染单个选手的「昏迷/死亡次数 + 累计承受异常状态」卡片 (1:1 复刻截图风格)
export function renderAffStatsCard(playerName, stats, { roleTag = "", sideClass = "" } = {}) {
  const valid = stats && typeof stats === "object";
  const downs = valid ? Math.max(0, integer(stats.downs)) : 0;
  const deaths = valid ? Math.max(0, integer(stats.deaths)) : 0;
  // 计数 key 按左右侧隔离, 避免双方同名状态在动画对比时互相覆盖
  const keyPrefix = sideClass || "side";

  const entries = [];
  if (valid && stats.aff && typeof stats.aff === "object") {
    for (const [k, rawVal] of Object.entries(stats.aff)) {
      const key = String(k || "").toLowerCase();
      if (EXCLUDED_AFF_STAT_KEYS.has(key)) continue;
      const def = AFF_DEF_BY_KEY.get(key);
      const val = integer(rawVal);
      if (!def || val <= 0) continue;
      entries.push({ def, val });
    }
  }
  entries.sort((a, b) => b.val - a.val);

  const itemsHtml = !valid
    ? `<span class="aff-card-empty">旧版客户端暂未采集异常明细</span>`
    : entries.length
      ? entries.map(({ def, val }) => {
        const cls = `aff-stat-item${def.dark ? " is-dark-aff" : ""}${def.lightOnLight ? " is-light-aff" : ""}`;
        return `<span class="${cls}" style="--aff-c:${def.color};--aff-sh:${def.shadow}" data-tip="${esc(def.name)} · 累计承受 ${val}">${renderStatusMask(def.icon, "aff-stat-ico")}<b class="mono" data-count-key="${esc(keyPrefix)}:aff:${esc(def.key)}" data-count-value="${val}">${val}</b></span>`;
      }).join("")
      : `<span class="aff-card-empty">暂未承受异常状态</span>`;

  return `<div class="aff-card${sideClass ? ` ${sideClass}` : ""}">
    <div class="aff-card-head">
      <div class="aff-card-id">
        <i class="aff-side-dot" aria-hidden="true"></i>
        <span class="aff-card-name" data-tip="${esc(playerName)}">${esc(playerName || "匿名攀登者")}</span>
        ${roleTag ? `<span class="aff-card-role">${esc(roleTag)}</span>` : ""}
      </div>
      <div class="aff-card-counters">
        <span class="aff-counter${downs > 0 ? " is-nonzero" : ""}" data-tip="累计昏迷（倒地）${downs} 次">${renderStatusMask(DOWN_STATUS_ICON, "aff-meta-ico")}<b class="mono" data-count-key="${esc(keyPrefix)}:downs" data-count-value="${downs}">${downs}</b></span>
        <span class="aff-counter is-death${deaths > 0 ? " is-nonzero" : ""}" data-tip="累计死亡 ${deaths} 次">${renderDeadIcon("aff-meta-img")}<b class="mono" data-count-key="${esc(keyPrefix)}:deaths" data-count-value="${deaths}">${deaths}</b></span>
      </div>
    </div>
    <div class="aff-card-grid">${itemsHtml}</div>
  </div>`;
}

// 渲染 1v1 双方并排的异常状态统计区
export function renderAffStatsSection({
  title = "异常状态与倒地统计",
  leftName = "胜方",
  leftStats = null,
  leftRole = "",
  rightName = "败方",
  rightStats = null,
  rightRole = "",
  compact = false
} = {}) {
  return `<section class="aff-stats-section${compact ? " is-compact" : ""}" aria-label="${esc(title)}">
    <div class="mcard-section-head">
      <span class="mcard-section-title">${esc(title)}</span>
    </div>
    <div class="aff-cards-grid">
      ${renderAffStatsCard(leftName, leftStats, { roleTag: leftRole, sideClass: "is-left" })}
      ${renderAffStatsCard(rightName, rightStats, { roleTag: rightRole, sideClass: "is-right" })}
    </div>
  </section>`;
}
