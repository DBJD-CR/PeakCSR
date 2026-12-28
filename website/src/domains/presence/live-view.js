import { createElementFromHtml, esc, flag, icon, reconcileKeyedList, setSlotHtml } from "../../core/dom.js";
import { clockMs, integer, percent } from "../../core/format.js";
import {
  SLOT_BY_SIG, biomeByKey, biomeBySig, formatInfo, isNadirEligibleMatch, resolveProgressSegments,
  seedTypeHex, seedTypeItemKey, seedTypeStartName, tierInfo
} from "../../core/game.js";
import { estimatePlayerStakes, formatStakeDelta } from "../../core/rating.js";
import { renderSegmentedBar } from "../match/detail.js";
import { gradePill, mountGradeStars } from "../../core/grade.js";
import { getItemAtlasState, mountItemSprites, renderItemSlotHtml, renderItemSpriteHtml } from "../../core/items.js";
import { buildLiveClimbModel, mountClimbCurve, renderClimbCurveShell } from "../../core/climb-curve.js";
import {
  AFFLICTION_DEFS,
  DOWN_STATUS_ICON,
  EXTRA_STAMINA_ICON,
  PETRIFY_STATUS_ICON,
  renderAffStatsSection,
  renderDeadIcon,
  renderStatusMask
} from "../../core/status-stats.js";

function buildPlayerStatusPills(match, player, isWinner) {
  const pills = [];
  if (isWinner) {
    pills.push(`<span class="live-pstate is-win">胜者</span>`);
  }
  if (Number(player.peakMs) > 0) {
    pills.push(`<span class="live-pstate is-peak mono">已登顶 ${esc(clockMs(player.peakMs))}</span>`);
  } else if (Number(player.deaths) > 0) {
    pills.push(`<span class="live-pstate is-dead">${renderDeadIcon("live-pstate-img")}<span>阵亡 ×${integer(player.deaths)}</span></span>`);
  } else if (player.down) {
    pills.push(`<span class="live-pstate is-down">${renderStatusMask(DOWN_STATUS_ICON, "live-pstate-ico")}<span>倒地</span></span>`);
  }
  const petVal = integer(player?.stamina?.st?.pet);
  if (petVal >= 100 && integer(player.deaths) <= 0 && integer(player.peakMs) <= 0) {
    pills.push(`<span class="live-pstate is-petrify">${renderStatusMask(PETRIFY_STATUS_ICON, "live-pstate-ico")}<span>已石化</span></span>`);
  }
  if (player.nadir) {
    pills.push(`<span class="live-pstate is-nadir">天底</span>`);
  }
  if (player.online === false && match.state !== "finished") {
    pills.push(`<span class="live-pstate is-offline">信号弱</span>`);
  }
  return pills;
}


export const LIVE_FILTERS = [
  { key: "all", label: "全部" },
  { key: "0", label: "全山标准" },
  { key: "1", label: "高难天阶" },
  { key: "2", label: "单群系冲刺" },
  { key: "pure", label: "纯体术" }
];

export function filterLiveMatches(matches, filterKey) {
  const list = Array.isArray(matches) ? matches : [];
  if (!filterKey || filterKey === "all") return list;
  if (filterKey === "pure") return list.filter((m) => Number(m.playstyle) === 1);
  const fmt = Number(filterKey);
  return list.filter((m) => Number(m.format) === fmt);
}

// 基于完整评分规则的实时 ELO 预估 (定级 K / 高分 K / 防刷分 / 进度补偿 / 领先补偿)
function estimateEloStakes(match, pA, pB) {
  if (!match?.rated || !pA || !pB) return null;
  const a = estimatePlayerStakes(match, pA, pB);
  const b = estimatePlayerStakes(match, pB, pA);
  if (!a || !b) return null;
  return {
    winA: a.win,
    loseA: a.lose,
    winB: b.win,
    loseB: b.lose,
    antiBoost: a.antiBoost
  };
}

function readCountValue(el) {
  if (!el) return 0;
  const raw = el.dataset.countValue;
  if (raw !== undefined && raw !== "") {
    const n = Number(raw);
    if (Number.isFinite(n)) return n;
  }
  return Number(el.textContent) || 0;
}

function captureAffCounts(root) {
  const map = new Map();
  if (!root) return map;
  root.querySelectorAll("[data-count-key]").forEach((el) => {
    map.set(el.dataset.countKey, readCountValue(el));
  });
  return map;
}

function spawnDeltaPop(node, delta) {
  if (!node || !(delta > 0)) return;
  const host = node.parentElement;
  if (!host) return;
  host.querySelectorAll(".aff-delta-pop").forEach((el) => el.remove());
  const pop = document.createElement("span");
  pop.className = "aff-delta-pop mono";
  pop.textContent = `+${delta}`;
  host.appendChild(pop);
  const cleanup = () => pop.remove();
  pop.addEventListener("animationend", cleanup, { once: true });
  setTimeout(cleanup, 900);
}

function applyAffCountAnimations(root, prev) {
  if (!root || !(prev instanceof Map)) return;
  root.querySelectorAll("[data-count-key]").forEach((el) => {
    const key = el.dataset.countKey;
    const next = readCountValue(el);
    const old = prev.has(key) ? prev.get(key) : 0;
    const delta = next - old;
    if (delta <= 0) return;
    // 幅度小用匀速, 幅度大用先快后慢
    const large = delta > 5;
    const dur = large ? 520 : 300;
    animateNumber(el, old, next, dur, large ? "outCubic" : "linear");
    el.classList.add("is-bumped");
    setTimeout(() => el.classList.remove("is-bumped"), dur + 80);
    spawnDeltaPop(el, delta);
  });
}

function animateNumber(node, from, to, dur = 320, easing = "outCubic", suffix = "") {
  if (!node) return;
  const startVal = Number(from);
  const endVal = Number(to);
  if (!Number.isFinite(endVal)) return;
  if (!Number.isFinite(startVal) || startVal === endVal || dur <= 0) {
    node.textContent = `${endVal}${suffix}`;
    return;
  }
  const token = (node._numToken || 0) + 1;
  node._numToken = token;
  const started = performance.now();
  const step = (now) => {
    if (node._numToken !== token) return;
    const t = Math.min(1, (now - started) / dur);
    const eased = easing === "linear" ? t : 1 - Math.pow(1 - t, 3);
    node.textContent = `${Math.round(startVal + (endVal - startVal) * eased)}${suffix}`;
    if (t < 1) requestAnimationFrame(step);
  };
  requestAnimationFrame(step);
}

export function formatLiveClock(ms) {
  const raw = Math.max(0, Number(ms) || 0);
  const totalSec = Math.floor(raw / 1000);
  const h = Math.floor(totalSec / 3600);
  const m = Math.floor((totalSec % 3600) / 60);
  const s = totalSec % 60;
  const pad = (n) => String(n).padStart(2, "0");
  return h > 0 ? `${h}:${pad(m)}:${pad(s)}` : `${pad(m)}:${pad(s)}`;
}

function compactSplitTime(ms) {
  const raw = Number(ms) || 0;
  if (raw <= 0) return "—";
  const totalSec = Math.floor(raw / 1000);
  const h = Math.floor(totalSec / 3600);
  const m = Math.floor((totalSec % 3600) / 60);
  const s = totalSec % 60;
  const pad = (v) => String(v).padStart(2, "0");
  return h > 0 ? `${h}:${pad(m)}:${pad(s)}` : `${m}:${pad(s)}`;
}

function compactLag(lagMs) {
  const tenths = Math.round(Math.abs(Number(lagMs) || 0) / 100);
  if (tenths <= 0) return "";
  if (tenths >= 600) {
    const m = Math.floor(tenths / 600);
    const rem = tenths % 600;
    const whole = String(Math.floor(rem / 10)).padStart(2, "0");
    return `+${m}:${whole}.${rem % 10}`;
  }
  return `+${(tenths / 10).toFixed(1)}`;
}

function stateBadge(match) {
  switch (match.state) {
    case "loading":
      return `<span class="live-phase is-prep">加载岛屿中</span>`;
    case "countdown":
      return `<span class="live-phase is-prep">开赛倒计时</span>`;
    case "finishing":
      return `<span class="live-phase is-finishing">冲线倒计时</span>`;
    case "finished":
      return `<span class="live-phase is-finished">刚刚结束</span>`;
    default:
      return `<span class="live-phase is-running"><i aria-hidden="true"></i>激战中</span>`;
  }
}

function computeStaminaLayout(st) {
  const main = Math.min(100, Math.max(0, integer(st?.s)));
  const extra = Math.min(100, Math.max(0, integer(st?.ex)));
  const aff = st?.st && typeof st.st === "object" ? st.st : {};
  const invincible = Boolean(st?.inv);

  let affTotal = 0;
  let petValue = 0;
  let petDef = null;
  const affSegs = [];
  const tipParts = [`主体力 ${main}%`];
  if (extra > 0) tipParts.push(`额外体力 +${extra}%`);
  if (invincible) tipParts.push("无敌金盾保护中");

  for (const def of AFFLICTION_DEFS) {
    const v = Math.min(100, Math.max(0, integer(aff[def.key])));
    if (v <= 0) continue;
    tipParts.push(`${def.name} ${v}%`);
    // 原版 HUD 中石化绘制在额外体力条上，不挤占主精力条上限
    if (def.key === "pet") {
      petValue = v;
      petDef = def;
      continue;
    }
    affTotal += v;
    affSegs.push({ ...def, key: def.key, value: v });
  }

  // 右侧异常从右往左挤压体力上限; 总异常不超过 100%
  const clampedAffTotal = Math.min(100, affTotal);
  const scale = affTotal > 100 ? 100 / affTotal : 1;
  const usableCap = Math.max(0, 100 - clampedAffTotal);
  const mainWidth = Math.min(usableCap, main);
  const affWidths = affSegs.map((seg) => ({ key: seg.key, width: Math.max(0, seg.value * scale) }));
  const bonusWidth = Math.min(Math.max(0, 100 - petValue), extra);

  return { main, extra, petValue, petDef, affSegs, affWidths, mainWidth, bonusWidth, tipParts, scale, invincible };
}

function renderStaminaBar(player) {
  const st = player?.stamina;
  if (!st) {
    return `<div class="live-stamina is-unavailable" data-tip="等待该选手客户端上报体征">
      <div class="live-stamina-track"><span class="live-stamina-placeholder">体征同步中…</span></div>
    </div>`;
  }

  const L = computeStaminaLayout(st);
  const { main, extra, petValue, petDef, affSegs, affWidths, mainWidth, bonusWidth, tipParts } = L;

  const affHtml = affSegs.map((seg, idx) => {
    const wNum = affWidths[idx].width;
    const w = wNum.toFixed(1);
    // 较宽的异常段内嵌一枚原版 PNG mask 小图标，还原 PEAK 体力条质感
    const innerIcon = wNum >= 11 ? renderStatusMask(seg.icon, `live-aff-bar-ico${seg.dark ? " is-light" : ""}`) : "";
    return `<span class="live-aff-seg" data-aff="${esc(seg.key)}" style="width:${w}%;--seg-fill:${seg.color};--seg-shadow:${seg.shadow}">${innerIcon}</span>`;
  }).join("");

  // 状态小图标与体力条视觉顺序对齐: 额外体力在最左, 主条异常段从右往左积压故反向排列, 石化居末
  const chipItems = [];
  if (L.invincible) {
    chipItems.push(`<span class="live-aff-chip is-invincible" data-tip="无敌金盾保护中">${icon("shield", "live-invincible-icon")}</span>`);
  }
  if (extra > 0) {
    chipItems.push(`<span class="live-aff-chip is-extra" data-tip="额外体力 +${extra}%">${renderStatusMask(EXTRA_STAMINA_ICON)}<b class="mono" data-chip="ex">${extra}</b></span>`);
  }
  for (const s of [...affSegs].reverse()) {
    chipItems.push(`<span class="live-aff-chip${s.dark ? " is-dark-aff" : ""}" data-chip-key="${esc(s.key)}" style="--aff-c:${s.color};--aff-sh:${s.shadow}" data-tip="${esc(s.name)} ${s.value}%">${renderStatusMask(s.icon)}<b class="mono">${s.value}</b></span>`);
  }
  if (petValue > 0 && petDef) {
    const s = { ...petDef, key: "pet", value: petValue };
    chipItems.push(`<span class="live-aff-chip${s.dark ? " is-dark-aff" : ""}" data-chip-key="pet" style="--aff-c:${s.color};--aff-sh:${s.shadow}" data-tip="${esc(s.name)} ${s.value}%">${renderStatusMask(s.icon)}<b class="mono">${s.value}</b></span>`);
  }
  const labelRight = chipItems.join("");

  return `<div class="live-stamina" data-tip="体力与状态" data-tip-sub="${esc(tipParts.join(" · "))}">
    <div class="live-stamina-head">
      <span class="live-stamina-label">体力 <strong class="mono">${main}%</strong><em class="live-stamina-extra mono"${extra > 0 ? "" : " hidden"}>+${extra}%</em></span>
      <span class="live-stamina-chips">${labelRight}</span>
    </div>
    <div class="live-stamina-track${L.invincible ? " is-invincible" : ""}" role="meter" aria-label="${esc(player.name)} 体力 ${main}%" aria-valuemin="0" aria-valuemax="100" aria-valuenow="${main}">
      <span class="live-stamina-main" style="width:${mainWidth}%"></span>
      ${affSegs.length ? `<span class="live-stamina-affs">${affHtml}</span>` : ""}
    </div>
    ${renderBonusTrackHtml(L)}
  </div>`;
}

// 额外体力/石化副条常驻 DOM (不用时 visibility:hidden 占位), 避免出现/消失时卡片高度突变
function renderBonusTrackHtml(layout) {
  const { extra, petValue, petDef, bonusWidth } = layout;
  const show = extra > 0 || petValue > 0;
  const bonusAria = petValue > 0 ? `额外体力 ${extra}% · 石化 ${petValue}%` : `额外体力 ${extra}%`;
  const inner = `${bonusWidth > 0 ? `<span class="live-stamina-bonus" style="width:${bonusWidth}%"></span>` : ""}${petValue > 0 && petDef ? `<span class="live-stamina-petrify" style="width:${petValue}%;--seg-fill:${petDef.color};--seg-shadow:${petDef.shadow}"></span>` : ""}`;
  return `<div class="live-stamina-bonus-track${show ? "" : " is-inactive"}" aria-label="${esc(bonusAria)}"${show ? "" : ' aria-hidden="true"'}>${inner}</div>`;
}

// 单包内的平滑插值时长 (60FPS rAF 缓动), 与推送包间隔解耦
const LIVE_SMOOTH_MS = 360;

// 以 60FPS rAF 对宽度做缓动插值；被打断时从当前视觉宽度无缝续接
function animateWidth(el, toPct, dur = LIVE_SMOOTH_MS) {
  if (!el || !Number.isFinite(toPct)) return;
  const token = (el._wToken || 0) + 1;
  el._wToken = token;
  const cur = parseFloat(el.style.width);
  const startPct = Number.isFinite(cur) ? cur : toPct;
  if (Math.abs(startPct - toPct) < 0.01) {
    el.style.width = `${toPct}%`;
    return;
  }
  const started = performance.now();
  const step = (now) => {
    if (el._wToken !== token) return;
    const t = Math.min(1, (now - started) / dur);
    const eased = 1 - Math.pow(1 - t, 3);
    el.style.width = `${(startPct + (toPct - startPct) * eased).toFixed(2)}%`;
    if (t < 1) requestAnimationFrame(step);
  };
  requestAnimationFrame(step);
}

// innerHTML 重建前抓取当前视觉宽度，插值起点与用户看到的一致
function captureStaminaWidths(slot) {
  const out = { main: null, aff: new Map(), bonus: null, pet: null };
  if (!slot) return out;
  // 停在旧节点上的 rAF 循环在重建后自然失效
  const stopOld = (el) => { if (el) el._wToken = (el._wToken || 0) + 1; };
  const mainEl = slot.querySelector(".live-stamina-main");
  if (mainEl) { out.main = parseFloat(mainEl.style.width); stopOld(mainEl); }
  slot.querySelectorAll(".live-aff-seg[data-aff]").forEach((el) => {
    out.aff.set(el.dataset.aff, parseFloat(el.style.width));
    stopOld(el);
  });
  const bonusEl = slot.querySelector(".live-stamina-bonus");
  if (bonusEl) { out.bonus = parseFloat(bonusEl.style.width); stopOld(bonusEl); }
  const petEl = slot.querySelector(".live-stamina-petrify");
  if (petEl) { out.pet = parseFloat(petEl.style.width); stopOld(petEl); }
  return out;
}

function animateStaminaFromCaptured(slot, captured, nextSt) {
  const next = computeStaminaLayout(nextSt);
  const mainEl = slot.querySelector(".live-stamina-main");
  if (mainEl) {
    if (captured && Number.isFinite(captured.main)) {
      mainEl.style.width = `${captured.main}%`;
      animateWidth(mainEl, next.mainWidth);
    } else {
      mainEl.style.width = `${next.mainWidth}%`;
    }
  }
  slot.querySelectorAll(".live-aff-seg[data-aff]").forEach((el) => {
    const key = el.dataset.aff;
    const target = next.affWidths.find((w) => w.key === key);
    if (!target) return;
    // 新增异常段从 0 展开; 已有段从当前视觉宽度续接
    const from = captured?.aff?.has(key) && Number.isFinite(captured.aff.get(key)) ? captured.aff.get(key) : null;
    if (from !== null) {
      el.style.width = `${from}%`;
      animateWidth(el, target.width);
    } else {
      el.style.width = `${target.width}%`;
    }
  });
  const bonusEl = slot.querySelector(".live-stamina-bonus");
  if (bonusEl) {
    if (captured && Number.isFinite(captured.bonus)) {
      bonusEl.style.width = `${captured.bonus}%`;
      animateWidth(bonusEl, next.bonusWidth);
    } else {
      bonusEl.style.width = `${next.bonusWidth}%`;
    }
  }
  const petEl = slot.querySelector(".live-stamina-petrify");
  if (petEl) {
    if (captured && Number.isFinite(captured.pet)) {
      petEl.style.width = `${captured.pet}%`;
      animateWidth(petEl, next.petValue);
    } else {
      petEl.style.width = `${next.petValue}%`;
    }
  }
}

// 体力包缓冲：短时间多包只保留最后一包，让宽度过渡完整播完不抖动
const STAMINA_BUFFER_MS = 120;
function queueStaminaUpdate(slot, player) {
  slot._latestPlayer = player;
  if (slot._queueTimer) return;
  slot._queueTimer = setTimeout(() => {
    slot._queueTimer = null;
    flushStaminaSlot(slot);
  }, STAMINA_BUFFER_MS);
}

// 仅当主条异常段结构变化时才重建体力 DOM; 额外体力/石化出现与否由常驻副条承载, 不再触发整块重建
function staminaStructSig(layout) {
  const { affSegs, affWidths, extra, petValue, invincible } = layout;
  // chip 集合 (额外体力/石化是否存在) 也属于结构签名: 一旦出现/消失必须触发重建, 否则增量只改旧 chip 数字会漏渲染石化数值
  const chipSig = `${invincible ? "inv1" : "inv0"}|${extra > 0 ? "ex1" : "ex0"}|${petValue > 0 ? "pet1" : "pet0"}`;
  return chipSig + "|" + affSegs.map((seg, idx) => `${seg.key}:${(affWidths[idx]?.width || 0) >= 11 ? 1 : 0}`).join(",");
}

function patchStaminaSlot(slot, player, layout) {
  const root = slot.querySelector(".live-stamina");
  if (!root) return false;
  const { main, extra, petValue, petDef, affSegs, tipParts } = layout;
  root.setAttribute("data-tip-sub", tipParts.join(" · "));

  const labelStrong = root.querySelector(".live-stamina-label strong");
  if (labelStrong) labelStrong.textContent = `${main}%`;
  const extraEm = root.querySelector(".live-stamina-extra");
  if (extraEm) {
    extraEm.textContent = `+${extra}%`;
    extraEm.hidden = extra <= 0;
  }

  root.querySelectorAll(".live-aff-chip").forEach((chip) => {
    const b = chip.querySelector("b");
    if (!b) return;
    if (chip.dataset.chip === "ex") {
      b.textContent = String(extra);
      chip.setAttribute("data-tip", `额外体力 +${extra}%`);
      return;
    }
    const key = chip.dataset.chipKey;
    if (!key) return;
    if (key === "pet") {
      b.textContent = String(petValue);
      if (petDef) chip.setAttribute("data-tip", `${petDef.name} ${petValue}%`);
      return;
    }
    const seg = affSegs.find((s) => s.key === key);
    if (!seg) return;
    b.textContent = String(seg.value);
    chip.setAttribute("data-tip", `${seg.name} ${seg.value}%`);
  });

  const track = root.querySelector(".live-stamina-track");
  if (track) {
    track.setAttribute("aria-label", `${player.name} 体力 ${main}%`);
    track.setAttribute("aria-valuenow", String(main));
  }

  const bonusTrack = root.querySelector(".live-stamina-bonus-track");
  if (bonusTrack) {
    const tmp = document.createElement("div");
    tmp.innerHTML = renderBonusTrackHtml(layout);
    const nextBonus = tmp.firstElementChild;
    if (nextBonus) {
      bonusTrack.className = nextBonus.className;
      bonusTrack.setAttribute("aria-label", nextBonus.getAttribute("aria-label") || "");
      if (nextBonus.getAttribute("aria-hidden")) bonusTrack.setAttribute("aria-hidden", "true");
      else bonusTrack.removeAttribute("aria-hidden");
      setSlotHtml(bonusTrack, nextBonus.innerHTML);
    }
  }
  return true;
}

function flushStaminaSlot(slot) {
  const player = slot._latestPlayer;
  if (!player) return;
  const nextSt = player.stamina || null;
  if (!nextSt) {
    if (slot.dataset.sig !== "null") {
      slot.dataset.sig = "null";
      // 体征暂时读不到不是"空体力", 清掉旧目标避免恢复时误判成掉空
      slot._targetSt = null;
      slot._staminaStruct = null;
      slot.innerHTML = renderStaminaBar(player);
    }
    return;
  }
  const stSig = JSON.stringify(nextSt);
  if (slot.dataset.sig === stSig) return;

  const hasPrev = Boolean(slot._targetSt);
  const prevSt = slot._targetSt || null;
  const prevTrack = slot.querySelector(".live-stamina-track");
  const captured = hasPrev ? captureStaminaWidths(slot) : null;
  const layout = computeStaminaLayout(nextSt);
  const structSig = staminaStructSig(layout);
  const needRebuild = !hasPrev || slot._staminaStruct !== structSig;

  slot._targetSt = nextSt;
  slot._prevSt = prevSt;
  slot.dataset.sig = stSig;

  if (needRebuild) {
    slot._staminaStruct = structSig;
    slot.innerHTML = renderStaminaBar(player);
    animateStaminaFromCaptured(slot, captured, nextSt);
  } else {
    patchStaminaSlot(slot, player, layout);
    animateStaminaFromCaptured(slot, captured, nextSt);
  }

  const now = performance.now();
  const track = slot.querySelector(".live-stamina-track");

  // 结构重建换掉了正在闪烁的节点时, 同一次耗尽补播剩余时长 (不会产生第二次闪烁)
  if (track && track !== prevTrack && slot._flashUntil && now < slot._flashUntil) {
    flashTrackOnce(track, slot._flashUntil - now);
  }

  const prevMain = prevSt ? Math.min(100, Math.max(0, integer(prevSt.s))) : null;
  const nowMain = Math.min(100, Math.max(0, integer(nextSt.s)));
  // 严格的前沿跃迁: 上一包仍有体力, 这一包掉空才触发一次闪烁, 且受冷却保护
  if (hasPrev && prevMain !== null && prevMain > 0 && nowMain <= 0 && track && now >= (slot._blinkUntil || 0)) {
    slot._blinkUntil = now + 2000;
    slot._flashUntil = now + STAMINA_FLASH_MS;
    flashTrackOnce(track);
  }
}

// 单通道 Web Animations 脉冲: 只播一次 (iterations: 1, fill: none), 不再叠加 CSS keyframes
const STAMINA_FLASH_MS = 460;
function flashTrackOnce(track, duration = STAMINA_FLASH_MS) {
  if (!track || typeof track.animate !== "function") return;
  if (window.matchMedia?.("(prefers-reduced-motion: reduce)")?.matches) return;
  const dur = Math.max(120, Math.round(duration));
  try {
    track.getAnimations?.().forEach((anim) => { if (anim.__deplete) anim.cancel(); });
    const anim = track.animate(
      [
        { backgroundColor: "#1A444D", offset: 0 },
        { backgroundColor: "#900202", offset: 0.5 },
        { backgroundColor: "#1A444D", offset: 1 }
      ],
      { duration: dur, easing: "ease-in-out", iterations: 1, fill: "none" }
    );
    anim.__deplete = true;
  } catch {}
}

// 主道具栏固定 3 格、背包固定 4 格: 空槽位也始终画出占位, 不随上报数组长度增减
const HAND_SLOT_COUNT = 3;
const BAG_SLOT_COUNT = 4;

function hasSlotItem(slot) {
  return Boolean(slot && typeof slot === "object" && (slot.k || slot.id !== undefined));
}

function renderInventory(player) {
  const inv = player?.inv;
  if (!inv) {
    return `<div class="live-inv is-unavailable" data-tip="该选手未上报物品栏 (可能为旧版客户端)">
      <span class="live-inv-label">物品栏</span>
      <span class="live-inv-muted">${player?.authoritative ? "空手" : "旧版客户端未同步"}</span>
    </div>`;
  }

  const sel = Number.isInteger(inv.sel) ? inv.sel : -1;
  const hasHeld = hasSlotItem(inv.held);
  const rawSlots = Array.isArray(inv.slots) ? inv.slots : [];
  const handSlots = [];
  for (let i = 0; i < HAND_SLOT_COUNT; i += 1) {
    const slot = rawSlots[i] || null;
    // 只有该槽位确实有道具时才高亮, 避免道具被消耗后空槽位残留选中态方块
    const selected = !hasHeld && sel === i && hasSlotItem(slot);
    handSlots.push(renderItemSlotHtml(slot, { selected }));
  }

  const heldHtml = `<div class="live-held${hasHeld ? " has-item" : ""}" data-tip="${hasHeld ? "槽位外额外手持" : "槽位外额外手持 (空)"}"><span class="live-bag-tag">手持</span><span class="live-slot-mount">${renderItemSlotHtml(hasHeld ? inv.held : null, { selected: hasHeld })}</span></div>`;

  let bagHtml = "";
  if (inv.hasBag) {
    const rawBag = Array.isArray(inv.bag) ? inv.bag : [];
    const bagItems = [];
    for (let i = 0; i < BAG_SLOT_COUNT; i += 1) {
      bagItems.push(renderItemSlotHtml(rawBag[i] || null));
    }
    bagHtml = `<div class="live-bag" data-tip="背包槽位"><span class="live-bag-tag">背包</span><div class="live-bag-slots">${bagItems.map((b) => `<span class="live-slot-mount">${b}</span>`).join("")}</div></div>`;
  }

  return `<div class="live-inv" data-has-bag="${inv.hasBag ? 1 : 0}">
    <div class="live-inv-main">
      ${heldHtml}
      <div class="live-hand-slots" aria-label="${esc(player.name)} 物品栏">${handSlots.map((h) => `<span class="live-slot-mount">${h}</span>`).join("")}</div>
    </div>
    ${bagHtml}
  </div>`;
}

// 已观测槽位签名锁存: 同槽位分支签名不随下山高度回落或 biome 抖动而回退/改写 (仅允许空槽首次填充)
const liveSlotSigLocks = new Map();

export function resolveLiveSegments(match) {
  const players = Array.isArray(match?.players) ? match.players : [];
  const matchKey = String(match?.id || match?.roomCode || "");
  let locked = matchKey ? liveSlotSigLocks.get(matchKey) : null;
  if (!locked && matchKey) {
    if (liveSlotSigLocks.size >= 500) {
      const oldest = liveSlotSigLocks.keys().next().value;
      liveSlotSigLocks.delete(oldest);
    }
    locked = {};
    liveSlotSigLocks.set(matchKey, locked);
  }
  const lockedMap = locked || {};

  const collectReached = (player) => {
    const out = [];
    for (const sp of Array.isArray(player?.splits) ? player.splits : []) {
      if (sp?.k) out.push({ key: sp.k });
    }
    if (player?.biome && player.biome !== "NADIR") out.push({ key: player.biome });
    return out;
  };
  const observedItems = [...collectReached(players[0]), ...collectReached(players[1])];
  for (const item of observedItems) {
    const info = biomeByKey(item.key);
    if (!info) continue;
    const sig = info.sig.toUpperCase();
    const slot = SLOT_BY_SIG[sig];
    if (slot === undefined) continue;
    // 空槽首次观测即锁定; 已有锁与同槽位不同分支时保留先到真值, 不被后续误报覆盖
    if (!lockedMap[slot]) lockedMap[slot] = sig;
  }
  const collectWithLocks = (player) => {
    const out = collectReached(player);
    for (const [slot, sig] of Object.entries(lockedMap)) {
      const info = biomeBySig(sig);
      if (info && Number(slot) < 5) out.push({ key: info.en });
    }
    return out;
  };
  const meta = { format: match?.format, ascent: match?.ascent, route: match?.route, segmentWeights: match?.segmentWeights || null };
  const anyNadir = players.some((p) => Boolean(p?.nadir)) || Number(match?.ascent) >= 8;
  // 进行中严守盲打只标已到达群系; 结算后解除限制, 让 G->W / V->K 成对补齐与分组名回填生效
  const observedOnly = match?.state !== "finished";
  const detail = {
    mySplits: collectWithLocks(players[0]),
    oppSplits: collectWithLocks(players[1])
  };
  let segments = resolveProgressSegments(meta, detail, { observedOnly, includeNadir: anyNadir });

  // 兼容旧版客户端: 火山/熔炉与雾沼/城塞共用同一个 BiomeType,
  // 旧客户端按 biome 匹配会把已进入城塞/熔炉的玩家错报成 GLOOM/CALDERA。
  // 若第 4 槽位分支已确定 (G 或 V), 且某玩家进度已进入第 5 槽位区间, 则第 5 段必为对应成对群系 (W 或 K), 不涉及剧透。
  if (observedOnly && Number(meta.format) !== 2 && segments.length >= 5 && !segments[4].known) {
    const branch = segments[3]?.sig;
    const pairedSig = branch === "G" ? "W" : branch === "V" ? "K" : "";
    const fifthStart = Number(segments[4].start) || 0;
    const reachedFifth = players.some((p) => {
      if (p?.nadir) return false;
      const b = biomeByKey(p?.biome);
      const pProg = Number(p?.progress) || 0;
      return (b && b.sig !== branch) || pProg > fifthStart + 0.005;
    });
    if (pairedSig && reachedFifth) {
      const info = biomeByKey(pairedSig === "W" ? "THE CITADEL" : "THE KILN");
      detail.mySplits = [...detail.mySplits, { key: info.en }];
      segments = resolveProgressSegments(meta, detail, { observedOnly: true, includeNadir: anyNadir });
    }
  }
  return segments;
}

// 校正当前所在群系胶囊: 若玩家进度已深入后段, 而 biome 仍是前一槽位旧值 (旧客户端城塞/熔炉共用 BiomeType 误报), 按已确认槽位段名纠正
function resolveDisplayBiome(player, segments, match) {
  const biome = biomeByKey(player?.biome);
  if (player?.nadir || Number(match?.format) === 2 || !Array.isArray(segments) || segments.length < 5) return biome;
  const progress = Number(player?.progress) || 0;
  for (let i = segments.length - 1; i >= 0; i -= 1) {
    const seg = segments[i];
    if (!seg || !seg.known || seg.isNadir) continue;
    if (progress >= (Number(seg.start) || 0) + 0.005 && progress <= (Number(seg.end) || 1) + 0.02) {
      const segBiome = biomeByKey(seg.sig);
      if (segBiome && segBiome.sig !== "P" && biome && segBiome.sig !== biome.sig) {
        const segIdx = seg.index;
        const oldIdx = biome.sig === "G" || biome.sig === "V" ? 3 : -1;
        if (segIdx > oldIdx) return segBiome;
      }
      return biome;
    }
  }
  return biome;
}

function renderPlayerPanel(match, player, sideIndex, stakeDelta, segments) {
  const isWinner = match.state === "finished" && match.winnerId && match.winnerId === player.steamId;
  const tier = tierInfo(player.tier);
  const biome = resolveDisplayBiome(player, segments, match);
  const progress = Math.min(1, Math.max(0, Number(player.progress) || 0));
  const statusPills = buildPlayerStatusPills(match, player, isWinner);

  const biomeBadge = biome
    ? `<span class="live-biome-pill" style="--b-c:${biome.hex}" data-tip="当前所在群系 · ${esc(biome.name)}"><i aria-hidden="true"></i>${esc(biome.name)}</span>`
    : `<span class="live-biome-pill is-unknown">攀登中</span>`;

  const streakHtml = integer(player.streak) >= 3
    ? `<span class="live-streak mono" data-tip="当前连胜">${integer(player.streak)}连胜</span>`
    : "";

  const stakeHtml = renderStakeInner(stakeDelta, match);

  const segSig = segments.map((s) => `${s.sig || "?"}:${s.ratio.toFixed(3)}`).join("|");

  return `<div class="live-player ${sideIndex === 0 ? "is-left" : "is-right"}${isWinner ? " is-winner" : ""}${Number(player.deaths) > 0 ? " is-fallen" : ""}" data-live-side="${sideIndex}">
    <div class="live-player-head">
      <div class="live-player-id">
        <span class="live-flag-slot">${flag(player.country)}</span>
        <a class="live-player-name" href="#/player/${encodeURIComponent(player.steamId)}">${esc(player.name || "匿名攀登者")}</a>
        <span class="live-streak-slot">${streakHtml}</span>
      </div>
      <div class="live-player-elo mono">
        <span class="live-tier-dot" style="background:${tier.hex}" data-tip="${esc(tier.name)}"></span>
        <span class="live-elo-val" data-elo="${integer(player.elo, 1000)}">${integer(player.elo, 1000)}</span>
        <span class="live-stake-slot">${stakeHtml}</span>
      </div>
    </div>
    <div class="live-progress-row">
      ${biomeBadge}
      <div class="live-pbar-slot" data-seg-sig="${esc(segSig)}">${renderSegmentedBar(segments, progress, player.name || "匿名攀登者", { nadirActive: Boolean(player.nadir) })}</div>
      <span class="live-progress-pct mono">${percent(progress)}</span>
    </div>
    <div class="live-pstates" data-sig="${esc(statusPills.join(""))}"${statusPills.length ? "" : " hidden"}>${statusPills.join("")}</div>
    <div class="live-stamina-slot" data-sig="${esc(player.stamina ? JSON.stringify(player.stamina) : "null")}">${renderStaminaBar(player)}</div>
    <div class="live-inv-slot">${renderInventory(player)}</div>
  </div>`;
}

function alignLiveSplits(leftSplits, rightSplits, segments = null, ensureNadir = false) {
  const left = (Array.isArray(leftSplits) ? leftSplits : []).filter((s) => String(s?.k || "").toUpperCase() !== "NADIR");
  const right = (Array.isArray(rightSplits) ? rightSplits : []).filter((s) => String(s?.k || "").toUpperCase() !== "NADIR");
  const rightByKey = new Map();
  for (const s of right) {
    const k = String(s?.k || "").toUpperCase();
    if (k && !rightByKey.has(k)) rightByKey.set(k, s);
  }
  const seen = new Set();
  const rows = [];
  const order = Array.isArray(segments) ? segments.map((s) => s.key || "").filter(Boolean) : [];
  const pushKey = (k, l, r) => {
    if (!k || seen.has(k)) return;
    seen.add(k);
    rows.push({ key: k, left: l || null, right: r || null });
  };
  // 先按段模型顺序排已知 key, 其余按已记录出现顺序排
  for (const k of order) {
    const l = left.find((x) => String(x?.k || "").toUpperCase() === k) || null;
    const r = rightByKey.get(k) || null;
    if (l || r) pushKey(k, l, r);
  }
  for (const l of left) {
    const k = String(l?.k || "").toUpperCase();
    if (k) pushKey(k, l, rightByKey.get(k));
  }
  for (const r of right) {
    const k = String(r?.k || "").toUpperCase();
    if (k) pushKey(k, null, r);
  }

  const leftNadir = (Array.isArray(leftSplits) ? leftSplits : []).find((s) => String(s?.k || "").toUpperCase() === "NADIR") || null;
  const rightNadir = (Array.isArray(rightSplits) ? rightSplits : []).find((s) => String(s?.k || "").toUpperCase() === "NADIR") || null;
  if (leftNadir || rightNadir || ensureNadir) {
    rows.push({ key: "NADIR", left: leftNadir, right: rightNadir });
  }
  return rows;
}

// 从累计打卡时间推导每段单段净用时 (天底段按 nadirEntryMs 起点计算)
function buildLiveSegMap(splits, nadirEntryMs = 0) {
  const map = new Map();
  let prev = 0;
  for (const sp of Array.isArray(splits) ? splits : []) {
    const k = String(sp?.k || "").toUpperCase();
    const cum = Number(sp?.ms) || 0;
    if (!k || cum <= 0) continue;
    if (!map.has(k)) {
      const base = k === "NADIR" && Number(sp.ne || nadirEntryMs) > 0 ? Number(sp.ne || nadirEntryMs) : prev;
      map.set(k, { cum, seg: Math.max(0, cum - base) });
      prev = cum;
    }
  }
  return map;
}

function nadirSideState(player, match, clockNow) {
  const ne = Number(player?.nadirEntryMs) || 0;
  const peakMs = Number(player?.peakMs) || 0;
  if (peakMs > 0 && (player?.nadir || peakMs > 0)) {
    // 已完赛: 若已知进入天底时刻则给天底单段用时, 累计仍给总用时
    return { inNadir: Boolean(player?.nadir), entryMs: ne, singleMs: ne > 0 && ne < peakMs ? peakMs - ne : 0, cumMs: peakMs, done: true };
  }
  if (player?.nadir || ne > 0) {
    const startedAt = Number(match?.startedAt) || 0;
    const elapsed = startedAt > 0 && clockNow > startedAt ? clockNow - startedAt : 0;
    const entry = ne > 0 ? ne : 0;
    return { inNadir: true, entryMs: entry, singleMs: elapsed > entry ? elapsed - entry : 0, cumMs: elapsed, done: false, startedAt };
  }
  return { inNadir: false, entryMs: 0, singleMs: 0, cumMs: 0, done: false };
}

function renderLiveSplitsDrawer(match, pA, pB, mode = "cum", segments = null, serverNow = Date.now()) {
  const ensureNadir = isNadirEligibleMatch(match) || Boolean(pA?.nadir || pB?.nadir);
  const rows = alignLiveSplits(pA?.splits, pB?.splits, segments, ensureNadir);
  if (!rows.length) {
    return `<div class="live-splits-empty">双方暂未点亮首个篝火，打卡后将实时显示分段领先差。</div>`;
  }

  const clockNow = Number(match?.serverNowOverride) || serverNow || Date.now();
  const lNadir = nadirSideState(pA, match, clockNow);
  const rNadir = nadirSideState(pB, match, clockNow);
  const showSeg = mode === "seg";
  const lSegMap = buildLiveSegMap(pA?.splits, lNadir.entryMs);
  const rSegMap = buildLiveSegMap(pB?.splits, rNadir.entryMs);

  const rowsHtml = rows.map((row) => {
    const biome = biomeByKey(row.key);
    const label = biome ? biome.name : row.key;
    const isNadir = row.key === "NADIR";
    const lCum = isNadir ? lNadir.cumMs : (Number(row.left?.ms) || 0);
    const rCum = isNadir ? rNadir.cumMs : (Number(row.right?.ms) || 0);
    const lSegVal = isNadir ? lNadir.singleMs : (lSegMap.get(row.key)?.seg || 0);
    const rSegVal = isNadir ? rNadir.singleMs : (rSegMap.get(row.key)?.seg || 0);
    const lMs = showSeg ? lSegVal : lCum;
    const rMs = showSeg ? rSegVal : rCum;
    const lVisible = isNadir ? lNadir.inNadir || lMs > 0 : lMs > 0;
    const rVisible = isNadir ? rNadir.inNadir || rMs > 0 : rMs > 0;
    const hasBoth = lVisible && rVisible && lMs > 0 && rMs > 0;
    const leftLead = lVisible && lMs > 0 && (!hasBoth || lMs < rMs - 50);
    const rightLead = rVisible && rMs > 0 && (!hasBoth || rMs < lMs - 50);
    const leftLag = hasBoth && rightLead ? compactLag(lMs - rMs) : "";
    const rightLag = hasBoth && leftLead ? compactLag(rMs - lMs) : "";

    const renderTime = (ms, visible, isLiveNadir, leftSide, lead, est) => {
      const cls = `svs-time is-${leftSide ? "left" : "right"} mono${lead ? " is-lead" : ""}${!visible ? " is-empty" : ""}${isLiveNadir ? " is-nadir-live" : ""}`;
      if (!visible) return `<span class="${cls}">—</span>`;
      // 进行中的天底行: 绑定 data-live-clock 为绝对进入时刻时间戳, 交给页面 1s 秒表持续刷新
      if (isLiveNadir && Number(match?.startedAt) > 0) {
        const sideNadir = leftSide ? lNadir : rNadir;
        if (!sideNadir.done && sideNadir.entryMs > 0) {
          const absStart = Number(match.startedAt) + sideNadir.entryMs;
          const shown = showSeg ? Math.max(0, clockNow - absStart) : Math.max(ms, clockNow - absStart);
          return `<span class="${cls}" data-live-clock="${absStart}" data-cum-elapsed="1" data-tip="${showSeg ? "天底段进行中用时" : "天底累计实时时刻"}">${esc(compactSplitTime(shown))}</span>`;
        }
      }
      return `<span class="${cls}">${ms > 0 ? `${esc(compactSplitTime(ms))}${est ? '<sup class="svs-est">~</sup>' : ""}` : "—"}</span>`;
    };

    return `<div class="svs-row">
      <span class="svs-lag is-left mono">${esc(leftLag)}</span>
      ${renderTime(lMs, lVisible, isNadir && !lNadir.done, true, leftLead, row.left?.est)}
      <span class="svs-dot-slot">${leftLead ? '<i class="svs-dot is-left" aria-hidden="true"></i>' : ""}</span>
      <span class="svs-biome${isNadir ? " is-nadir-label" : ""}">${esc(label)}</span>
      <span class="svs-dot-slot">${rightLead ? '<i class="svs-dot is-right" aria-hidden="true"></i>' : ""}</span>
      ${renderTime(rMs, rVisible, isNadir && !rNadir.done, false, rightLead, row.right?.est)}
      <span class="svs-lag is-right mono">${esc(rightLag)}</span>
    </div>`;
  }).join("");

  return `<div class="live-splits-wrap">
    <div class="live-splits-head">
      <span class="mcard-section-title">${ensureNadir ? "实时赛段用时对比" : "实时篝火分段对比"}</span>
      <div class="split-mode-switch" role="group" aria-label="计时口径">
        <button type="button" class="split-mode-btn${!showSeg ? " selected" : ""}" aria-pressed="${!showSeg}" data-live-split-mode="cum">累计</button>
        <button type="button" class="split-mode-btn${showSeg ? " selected" : ""}" aria-pressed="${showSeg}" data-live-split-mode="seg">单段</button>
      </div>
    </div>
    <div class="svs-board live-svs-board" role="group" aria-label="实时篝火分段对比">
      <div class="svs-players">
        <span class="svs-player is-left"><i class="svs-dot is-left" aria-hidden="true"></i><span>${esc(pA?.name || "选手 A")}</span></span>
        <span class="svs-player-sep" aria-hidden="true"></span>
        <span class="svs-player is-right"><span>${esc(pB?.name || "选手 B")}</span><i class="svs-dot is-right" aria-hidden="true"></i></span>
      </div>
      <div class="svs-body">${rowsHtml}</div>
    </div>
  </div>`;
}

// 单段 / 累计切换: 用卡片缓存的对局与选手重绘分段区
export function setLiveSplitMode(card, mode) {
  if (!card) return;
  const next = mode === "seg" ? "seg" : "cum";
  const slot = card.querySelector(".live-splits-slot");
  if (slot && (slot.dataset.splitMode || "cum") === next) return;
  if (slot) {
    slot.dataset.splitMode = next;
    slot.dataset.sig = "";
  }
  const match = card._liveMatch;
  const players = card._livePlayers;
  if (slot && match && Array.isArray(players) && players.length) {
    const pA = players[0] || {};
    const pB = players[1] || {};
    const segments = resolveLiveSegments(match);
    slot.innerHTML = renderLiveSplitsDrawer(match, pA, pB, next, segments);
    slot.dataset.sig = liveSplitSig(next, pA, pB);
  }
}

function liveSplitSig(mode, pA, pB) {
  return JSON.stringify([
    mode, pA?.splits || [], pB?.splits || [],
    pA?.nadirEntryMs || 0, pB?.nadirEntryMs || 0, Boolean(pA?.nadir), Boolean(pB?.nadir),
    pA?.peakMs || 0, pB?.peakMs || 0
  ]);
}

function resolveLivePlayerAffStats(player, affBySteamId) {
  const sid = String(player?.steamId || "");
  const cached = sid && affBySteamId instanceof Map ? affBySteamId.get(sid) : null;
  if (player?.affStats && typeof player.affStats === "object") {
    return player.affStats;
  }
  if (cached) return cached;
  return {
    downs: player?.down ? 1 : 0,
    deaths: Math.max(0, integer(player?.deaths)),
    aff: player?.stamina?.st && typeof player.stamina.st === "object" ? player.stamina.st : {}
  };
}

function renderLiveAffDrawer(pA, pB, affBySteamId) {
  return renderAffStatsSection({
    title: "本局累计异常状态",
    leftName: pA?.name || "选手 A",
    leftStats: resolveLivePlayerAffStats(pA, affBySteamId),
    rightName: pB?.name || "选手 B",
    rightStats: resolveLivePlayerAffStats(pB, affBySteamId),
    compact: true
  });
}

function renderStakeInner(stakeDelta, match) {
  if (!stakeDelta || match.state === "finished") return "";
  if (Number(stakeDelta.antiBoost) <= 0.01) {
    return `<span class="live-stake mono is-void" data-tip="本局触发防刷分限制（近期与同一对手交手过密或分差过大等），双方预计均不结算 ELO"><span class="live-stake-lose">本局防刷分 · 不计 ELO</span></span>`;
  }
  return `<span class="live-stake mono" data-tip="若胜 / 若负预计 ELO 变化"><span class="live-stake-win">胜 <b>${esc(formatStakeDelta(stakeDelta.win))}</b></span><span class="live-stake-lose">负 <b>${esc(formatStakeDelta(stakeDelta.lose))}</b></span></span>`;
}

function renderLiveTagsInner(match, isFeatured) {
  const fmt = formatInfo(match.format);
  const isPure = Number(match.playstyle) === 1;
  const gemType = Number(match.seedType);
  const hasGem = match.seedType !== undefined && match.seedType !== null && Number.isFinite(gemType) && gemType >= 0;
  return `${stateBadge(match)}
    <span class="tag tag-format">${esc(fmt.name)}</span>
    ${hasGem ? `<span class="tag live-gem-tag" style="--gem-c:${seedTypeHex(gemType)}" data-tip="本局开局宝石">${renderItemSpriteHtml(seedTypeItemKey(gemType), { size: 14, className: "gem-icon" })}${esc(seedTypeStartName(gemType))}</span>` : ""}
    ${gradePill(match.ascent, { compact: true })}
    ${isPure ? '<span class="tag tag-pure">纯体术</span>' : ""}
    ${match.rated === false ? '<span class="tag tag-warn">不计分</span>' : ""}
    ${isFeatured ? '<span class="live-featured-tag">焦点对决</span>' : ""}`;
}

function liveTagsSig(match, isFeatured) {
  return JSON.stringify([
    match.state, match.format, match.seedType ?? null, match.ascent ?? null,
    Number(match.playstyle) === 1, match.rated === false, Boolean(isFeatured), getItemAtlasState()
  ]);
}

function renderClockInitial(match, pA, pB, serverNow) {
  if (match.state === "finished") {
    const finishMs = Math.max(Number(pA.peakMs) || 0, Number(pB.peakMs) || 0)
      || (match.endedAt && match.startedAt ? Math.max(0, match.endedAt - match.startedAt) : 0);
    return `<span class="live-clock mono is-done">${finishMs > 0 ? esc(formatLiveClock(finishMs)) : "已结束"}</span>`;
  }
  if (Number(match.startedAt) > 0) {
    const elapsed = Math.max(0, serverNow - Number(match.startedAt));
    return `<span class="live-clock mono" data-live-clock="${Number(match.startedAt)}">${esc(formatLiveClock(elapsed))}</span>`;
  }
  return `<span class="live-clock mono is-idle">准备中</span>`;
}

export function renderLiveMatchCard(match, { serverNow = Date.now(), expanded = false, affBySteamId = null } = {}) {
  const players = Array.isArray(match.players) ? match.players : [];
  const pA = players[0] || { steamId: "", name: "等待对手", elo: 1000, progress: 0 };
  const pB = players[1] || { steamId: "", name: "等待对手", elo: 1000, progress: 0 };

  const maxElo = Math.max(integer(pA.elo, 1000), integer(pB.elo, 1000));
  const isFeatured = maxElo >= 1500 && match.state !== "finished";
  const stakes = estimateEloStakes(match, pA, pB);
  const segments = resolveLiveSegments(match);
  const splitCount = Math.max(
    Array.isArray(pA.splits) ? pA.splits.length : 0,
    Array.isArray(pB.splits) ? pB.splits.length : 0
  );
  const clockHtml = renderClockInitial(match, pA, pB, serverNow);

  return `<article class="live-card${isFeatured ? " is-featured" : ""}${match.state === "finished" ? " is-finished" : ""}${expanded ? " is-open" : ""}" data-live-id="${esc(match.id)}">
    <header class="live-card-head">
      <div class="live-card-tags" data-sig="${esc(liveTagsSig(match, isFeatured))}">${renderLiveTagsInner(match, isFeatured)}</div>
      <div class="live-card-meta">
        ${integer(match.spectators) > 0 ? `<span class="live-spec-pill mono" data-count="${integer(match.spectators)}" data-tip="游戏内观战人数">${icon("eye")} ${integer(match.spectators)}</span>` : ""}
        ${clockHtml}
      </div>
    </header>
    <div class="live-card-arena">
      ${renderPlayerPanel(match, pA, 0, stakes ? { win: stakes.winA, lose: stakes.loseA } : null, segments)}
      <div class="live-vs-divider" aria-hidden="true"><span>VS</span></div>
      ${renderPlayerPanel(match, pB, 1, stakes ? { win: stakes.winB, lose: stakes.loseB } : null, segments)}
    </div>
    <footer class="live-card-foot">
      <button type="button" class="live-splits-toggle" data-live-toggle="${esc(match.id)}" aria-expanded="${expanded ? "true" : "false"}">
        <span>${splitCount > 0 ? `攀登曲线 · ${splitCount} 段篝火` : "攀登曲线与分段"}</span>
        <span class="live-toggle-chevron" aria-hidden="true">${icon("chevron")}</span>
      </button>
      <span class="live-to-matches-slot">${match.state === "finished" ? `<a class="text-link live-to-matches" href="#/matches">去战报页看完整结算 ${icon("arrow")}</a>` : ""}</span>
    </footer>
    <div class="live-splits-drawer"${expanded ? "" : " hidden"}>
      <div class="live-curve-slot">${renderClimbCurveShell({ live: match.state !== "finished", compact: true, heightToggle: true })}</div>
      <div class="live-aff-slot">${renderLiveAffDrawer(pA, pB, affBySteamId)}</div>
      <div class="live-splits-slot" data-split-mode="cum" data-sig="${esc(liveSplitSig("cum", pA, pB))}">${renderLiveSplitsDrawer(match, pA, pB, "cum", segments, serverNow)}</div>
    </div>
  </article>`;
}

export function renderLiveSection({
  status = "connecting",
  pauseReason = "",
  matches = [],
  affStats = null,
  filter = "all",
  expandedIds = new Set(),
  serverNow = Date.now()
} = {}) {
  const all = Array.isArray(matches) ? matches : [];
  const activeCount = all.filter((m) => m.state !== "finished").length;
  const visible = filterLiveMatches(all, filter);

  const filterHtml = LIVE_FILTERS.map((f) => {
    const selected = filter === f.key;
    return `<button type="button" class="pill${selected ? " selected" : ""}" data-live-filter="${esc(f.key)}" aria-pressed="${selected ? "true" : "false"}">${esc(f.label)}</button>`;
  }).join("");

  return `<section class="live-fire-sheet notice-sheet enter" aria-labelledby="live-fire-title">
    <div class="live-fire-hero">
      <div class="live-fire-art" aria-hidden="true">
        <div class="live-fire-glow"></div>
        <span class="live-spark s1"></span>
        <span class="live-spark s2"></span>
        <span class="live-spark s3"></span>
        <span class="live-spark s4"></span>
        <svg viewBox="0 0 88 88" fill="none">
          <path d="M44 16c6 10 17 16 17 31a17 17 0 0 1-34 0c0-8 4-15 8-19 0 6 4 9 6 10-1-8 0-15 3-22Z" fill="url(#lf-flame)"/>
          <path d="M44 33c4 6 9 10 9 18a9 9 0 0 1-18 0c0-5 2-9 5-12 0 4 2 5 3 6 0-4 0-8 1-12Z" fill="#ffe19c"/>
          <path d="M22 69 66 57M22 57 66 69" stroke="#eef0f6" stroke-width="6" stroke-linecap="round"/>
          <defs>
            <linearGradient id="lf-flame" x1="44" y1="16" x2="44" y2="64" gradientUnits="userSpaceOnUse">
              <stop stop-color="#ffba52"/>
              <stop offset=".55" stop-color="#ff7a0f"/>
              <stop offset="1" stop-color="#d9480f"/>
            </linearGradient>
          </defs>
        </svg>
      </div>
      <div class="live-fire-copy">
        <div class="eyebrow">SUMMIT FIRE · LIVE MATCHES</div>
        <div class="live-fire-title-row">
          <h2 id="live-fire-title">实时对局</h2>
          <span class="live-count-pill mono${activeCount === 0 ? " is-zero" : ""}" data-live-count>${activeCount} 场激战中</span>
        </div>
        <p>无需输入房间码，公开直击全服正在进行的 1v1 同步竞速——实时同步攀登曲线、攀爬进度、体力异常条、手持与背包物品栏及篝火分段。</p>
      </div>
      <div class="live-fire-status" data-live-status>
        ${renderStatusInner(status, pauseReason)}
      </div>
    </div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="live-fire-toolbar">
      <div class="pill-group" role="group" aria-label="按赛制筛选实时对局">${filterHtml}</div>
    </div>
    <div class="live-fire-body" data-live-body>${renderLiveBodyHtml(all, visible, status, expandedIds, serverNow, affStats)}</div>
  </section>`;
}

function renderStatusInner(status, pauseReason) {
  let statusHtml = `<span class="live-conn is-connecting"><i aria-hidden="true"></i>连接实时流…</span>`;
  if (status === "live") {
    statusHtml = `<span class="live-conn is-live"><i aria-hidden="true"></i>实时更新</span>`;
  } else if (status === "paused") {
    statusHtml = `<span class="live-conn is-paused"><i aria-hidden="true"></i>已暂停</span>
      <button type="button" class="button button-secondary button-compact" id="live-resume-btn">${icon("retry")} 恢复直播</button>`;
  } else if (status === "offline") {
    statusHtml = `<span class="live-conn is-offline"><i aria-hidden="true"></i>重连中</span>
      <button type="button" class="button button-secondary button-compact" id="live-resume-btn">${icon("retry")} 立即重连</button>`;
  } else if (status === "unsupported") {
    statusHtml = `<span class="live-conn is-offline"><i aria-hidden="true"></i>暂不支持</span>`;
  }
  return `${statusHtml}${pauseReason ? `<small class="live-pause-note">${esc(pauseReason)}</small>` : ""}`;
}

function renderLiveBodyHtml(all, visible, status, expandedIds, serverNow, affStats = null) {
  if (visible.length) {
    return `<div class="live-card-list" data-live-list>${visible.map((m) => renderLiveMatchCard(m, {
      serverNow,
      expanded: expandedIds.has(m.id),
      affBySteamId: affStats instanceof Map ? affStats.get(m.id) : null
    })).join("")}</div>`;
  }
  if (all.length > 0) {
    return `<div class="live-empty-box">当前筛选下没有正在进行的对局，试试切换回「全部」。</div>`;
  }
  if (status === "connecting") {
    return `<div class="live-empty-box">正在接通峰顶篝火实时流，稍候片刻…</div>`;
  }
  return `<div class="live-empty-box">
    <div class="live-empty-title">此刻山顶篝火旁还很安静</div>
    <p>还没有公开进行中的 1v1 对局——去游戏里匹配开一局，这里会 0 延迟亮起你的攀登进度、体力条与物品栏。</p>
  </div>`;
}

// 仅在有变化的槽位内写 innerHTML, 保留未变化物品格与悬浮提示
function patchInventorySlot(invSlot, player) {
  const inv = player?.inv || null;
  const curRoot = invSlot.querySelector(".live-inv");
  const curHasBag = curRoot?.dataset.hasBag === "1";
  if (!inv || !curRoot || curHasBag !== Boolean(inv.hasBag)) {
    setSlotHtml(invSlot, renderInventory(player));
    return;
  }
  const mounts = curRoot.querySelectorAll(".live-slot-mount");
  if (mounts.length < 1 + HAND_SLOT_COUNT + (inv.hasBag ? BAG_SLOT_COUNT : 0)) {
    setSlotHtml(invSlot, renderInventory(player));
    return;
  }
  const rawSlots = Array.isArray(inv.slots) ? inv.slots : [];
  const hasHeld = hasSlotItem(inv.held);
  const sel = Number.isInteger(inv.sel) ? inv.sel : -1;
  const expected = [
    renderItemSlotHtml(hasHeld ? inv.held : null, { selected: hasHeld })
  ];
  for (let i = 0; i < HAND_SLOT_COUNT; i += 1) {
    const slot = rawSlots[i] || null;
    expected.push(renderItemSlotHtml(slot, { selected: !hasHeld && sel === i && hasSlotItem(slot) }));
  }
  if (inv.hasBag) {
    const rawBag = Array.isArray(inv.bag) ? inv.bag : [];
    for (let i = 0; i < BAG_SLOT_COUNT; i += 1) expected.push(renderItemSlotHtml(rawBag[i] || null));
  }
  expected.forEach((html, idx) => setSlotHtml(mounts[idx], html));

  const heldBox = curRoot.querySelector(".live-held");
  if (heldBox) {
    heldBox.classList.toggle("has-item", hasHeld);
    heldBox.setAttribute("data-tip", hasHeld ? "槽位外额外手持" : "槽位外额外手持 (空)");
  }
  const handLabel = curRoot.querySelector(".live-hand-slots");
  if (handLabel) handLabel.setAttribute("aria-label", `${player.name || ""} 物品栏`);
}

// 就地增量刷新卡片内部动态数据，避免重建卡片 DOM 导致闪烁、中断过渡或重置篝火动画
function patchPlayerPanel(el, match, player, stakeDelta, segments) {
  if (!el || !player) return;
  const isWinner = match.state === "finished" && match.winnerId && match.winnerId === player.steamId;
  el.classList.toggle("is-winner", Boolean(isWinner));
  el.classList.toggle("is-fallen", Number(player.deaths) > 0);

  const flagSlot = el.querySelector(".live-flag-slot");
  if (flagSlot) setSlotHtml(flagSlot, flag(player.country));

  const nameEl = el.querySelector(".live-player-name");
  if (nameEl) {
    const nextName = player.name || "匿名攀登者";
    if (nameEl.textContent !== nextName) nameEl.textContent = nextName;
    const nextHref = `#/player/${encodeURIComponent(player.steamId || "")}`;
    if (nameEl.getAttribute("href") !== nextHref) nameEl.setAttribute("href", nextHref);
  }

  const streakSlot = el.querySelector(".live-streak-slot");
  if (streakSlot) {
    const streak = integer(player.streak);
    setSlotHtml(streakSlot, streak >= 3 ? `<span class="live-streak mono" data-tip="当前连胜">${streak}连胜</span>` : "");
  }

  const tier = tierInfo(player.tier);
  const tierDot = el.querySelector(".live-tier-dot");
  if (tierDot) {
    if (tierDot.style.background !== tier.hex) tierDot.style.background = tier.hex;
    if (tierDot.getAttribute("data-tip") !== tier.name) tierDot.setAttribute("data-tip", tier.name);
  }

  const progress = Math.min(1, Math.max(0, Number(player.progress) || 0));
  const biome = resolveDisplayBiome(player, segments, match);

  const pbarSlot = el.querySelector(".live-pbar-slot");
  if (pbarSlot) {
    const segSig = segments.map((s) => `${s.sig || "?"}:${s.ratio.toFixed(3)}`).join("|");
    const segNodes = pbarSlot.querySelectorAll(".biome-pseg");
    if (pbarSlot.dataset.segSig !== segSig || segNodes.length !== segments.length) {
      pbarSlot.dataset.segSig = segSig;
      pbarSlot.innerHTML = renderSegmentedBar(segments, progress, player.name || "匿名攀登者", { nadirActive: Boolean(player.nadir) });
    } else {
      const pbar = pbarSlot.querySelector(".biome-pbar");
      if (pbar) pbar.setAttribute("aria-label", `${player.name || "匿名攀登者"} 攀爬进度 ${percent(progress)}`);
      segments.forEach((seg, i) => {
        const node = segNodes[i];
        if (!node) return;
        const span = Math.max(0.0001, seg.end - seg.start);
        const fill = Math.min(1, Math.max(0, (progress - seg.start) / span));
        const fillPct = fill * 100;
        node.classList.toggle("has-fill", fill > 0.001);
        const fillEl = node.querySelector("i");
        if (fillEl) animateWidth(fillEl, fillPct);
        const statusText = fill >= 0.999 ? "已通过" : fill <= 0.001 ? "未到达" : `段内 ${Math.round(fillPct)}%`;
        node.setAttribute("data-tip-sub", `${player.name || "匿名攀登者"} · ${statusText}`);
      });
    }
  }
  const pctEl = el.querySelector(".live-progress-pct");
  if (pctEl) {
    const nextPct = Math.round(progress * 100);
    const prevPct = Number(pctEl.dataset.pct);
    pctEl.dataset.pct = String(nextPct);
    if (Number.isFinite(prevPct) && prevPct !== nextPct) {
      animateNumber(pctEl, prevPct, nextPct, 420, Math.abs(nextPct - prevPct) > 5 ? "outCubic" : "linear", "%");
    } else {
      pctEl.textContent = `${nextPct}%`;
    }
  }

  const biomeEl = el.querySelector(".live-biome-pill");
  if (biomeEl) {
    const nextBiomeKey = biome ? (biome.sig || biome.name || "") : "";
    const nextBiomeText = biome ? biome.name : "攀登中";
    if (biomeEl.dataset.biomeKey !== nextBiomeKey) {
      biomeEl.dataset.biomeKey = nextBiomeKey;
      biomeEl.classList.toggle("is-unknown", !biome);
      if (biome) {
        biomeEl.style.setProperty("--b-c", biome.hex);
        biomeEl.setAttribute("data-tip", `当前所在群系 · ${biome.name}`);
        biomeEl.innerHTML = `<i aria-hidden="true"></i>${esc(nextBiomeText)}`;
      } else {
        biomeEl.removeAttribute("data-tip");
        biomeEl.textContent = nextBiomeText;
      }
    }
  }

  const pstatesEl = el.querySelector(".live-pstates");
  if (pstatesEl) {
    const pills = buildPlayerStatusPills(match, player, isWinner);
    const nextHtml = pills.join("");
    if (pstatesEl.dataset.sig !== nextHtml) {
      pstatesEl.dataset.sig = nextHtml;
      pstatesEl.innerHTML = nextHtml;
      pstatesEl.hidden = pills.length === 0;
    }
  }

  const staminaSlot = el.querySelector(".live-stamina-slot");
  if (staminaSlot) {
    queueStaminaUpdate(staminaSlot, player);
  }

  const invSlot = el.querySelector(".live-inv-slot");
  if (invSlot) {
    const invSig = `${JSON.stringify(player.inv || null)}|${Boolean(player.authoritative)}|${getItemAtlasState()}`;
    if (invSlot.dataset.sig !== invSig) {
      invSlot.dataset.sig = invSig;
      patchInventorySlot(invSlot, player);
    }
  }

  const stakeSig = stakeDelta && match.state !== "finished"
    ? `${formatStakeDelta(stakeDelta.win)}|${formatStakeDelta(stakeDelta.lose)}|${Number(stakeDelta.antiBoost)}`
    : "";
  const stakeSlot = el.querySelector(".live-stake-slot");
  if (stakeSlot && el.dataset.stakeSig !== stakeSig) {
    el.dataset.stakeSig = stakeSig;
    setSlotHtml(stakeSlot, renderStakeInner(stakeDelta, match));
  }
}

function destroyCardCurve(card) {
  if (card && card._liveCurveCtrl) {
    card._liveCurveCtrl.destroy();
    card._liveCurveCtrl = null;
  }
}

export function destroyLiveCurves(root) {
  if (!root) return;
  root.querySelectorAll(".live-card").forEach((card) => destroyCardCurve(card));
}

function syncCardCurve(card, match, segments, curveBySteamId, eventsBySteamId, serverNow, expanded) {
  if (!card || !expanded) return;
  const slot = card.querySelector(".live-curve-slot");
  if (!slot) return;
  const model = buildLiveClimbModel(match, segments, curveBySteamId, serverNow, eventsBySteamId);
  if (card._liveCurveCtrl) {
    card._liveCurveCtrl.update(model);
  } else {
    const section = slot.querySelector(".climb-curve-section");
    if (section) {
      card._liveCurveCtrl = mountClimbCurve(section, model, { allowYToggle: true });
    }
  }
}

function patchMatchCard(card, match, serverNow, { expanded = false, curveBySteamId = null, eventsBySteamId = null, affBySteamId = null } = {}) {
  const players = Array.isArray(match.players) ? match.players : [];
  const pA = players[0] || { steamId: "", name: "等待对手", elo: 1000, progress: 0 };
  const pB = players[1] || { steamId: "", name: "等待对手", elo: 1000, progress: 0 };

  const maxElo = Math.max(integer(pA.elo, 1000), integer(pB.elo, 1000));
  const isFeatured = maxElo >= 1500 && match.state !== "finished";
  card.classList.toggle("is-featured", isFeatured);
  card.classList.toggle("is-finished", match.state === "finished");
  card._liveMatch = match;
  card._livePlayers = [pA, pB];

  const tagsEl = card.querySelector(".live-card-tags");
  if (tagsEl) {
    const tSig = liveTagsSig(match, isFeatured);
    if (tagsEl.dataset.sig !== tSig) {
      tagsEl.dataset.sig = tSig;
      setSlotHtml(tagsEl, renderLiveTagsInner(match, isFeatured));
      mountGradeStars(tagsEl);
      mountItemSprites(tagsEl);
    }
  }

  const metaEl = card.querySelector(".live-card-meta");
  if (metaEl) {
    let specEl = metaEl.querySelector(".live-spec-pill");
    const specs = integer(match.spectators);
    if (specs > 0) {
      if (specEl) {
        if (specEl.dataset.count !== String(specs)) {
          specEl.dataset.count = String(specs);
          specEl.innerHTML = `${icon("eye")} ${specs}`;
        }
      } else {
        metaEl.insertAdjacentHTML("afterbegin", `<span class="live-spec-pill mono" data-count="${specs}" data-tip="游戏内观战人数">${icon("eye")} ${specs}</span>`);
      }
    } else if (specEl) {
      specEl.remove();
    }

    const clockEl = metaEl.querySelector(".live-clock");
    if (clockEl) {
      if (match.state === "finished") {
        const finishMs = Math.max(Number(pA.peakMs) || 0, Number(pB.peakMs) || 0)
          || (match.endedAt && match.startedAt ? Math.max(0, match.endedAt - match.startedAt) : 0);
        clockEl.removeAttribute("data-live-clock");
        clockEl.classList.add("is-done");
        clockEl.classList.remove("is-idle");
        clockEl.textContent = finishMs > 0 ? formatLiveClock(finishMs) : "已结束";
      } else if (Number(match.startedAt) > 0) {
        clockEl.dataset.liveClock = String(Number(match.startedAt));
        clockEl.classList.remove("is-idle", "is-done");
        clockEl.textContent = formatLiveClock(Math.max(0, serverNow - Number(match.startedAt)));
      } else {
        clockEl.removeAttribute("data-live-clock");
        clockEl.classList.add("is-idle");
        clockEl.classList.remove("is-done");
        clockEl.textContent = "准备中";
      }
    }
  }

  setSlotHtml(
    card.querySelector(".live-to-matches-slot"),
    match.state === "finished" ? `<a class="text-link live-to-matches" href="#/matches">去战报页看完整结算 ${icon("arrow")}</a>` : ""
  );

  const stakes = estimateEloStakes(match, pA, pB);
  const segments = resolveLiveSegments(match);
  const leftPanel = card.querySelector('[data-live-side="0"]');
  const rightPanel = card.querySelector('[data-live-side="1"]');
  patchPlayerPanel(leftPanel, match, pA, stakes ? { win: stakes.winA, lose: stakes.loseA } : null, segments);
  patchPlayerPanel(rightPanel, match, pB, stakes ? { win: stakes.winB, lose: stakes.loseB } : null, segments);
  // ELO 数字变化平滑过渡
  [leftPanel, rightPanel].forEach((panel, idx) => {
    if (!panel) return;
    const pl = idx === 0 ? pA : pB;
    const eloEl = panel.querySelector(".live-elo-val");
    const nextElo = integer(pl?.elo, 1000);
    if (eloEl && eloEl.dataset.elo !== String(nextElo)) {
      const prev = Number(eloEl.dataset.elo);
      eloEl.dataset.elo = String(nextElo);
      if (Number.isFinite(prev)) animateNumber(eloEl, prev, nextElo);
      else eloEl.textContent = String(nextElo);
    }
  });

  const splitCount = Math.max(
    Array.isArray(pA.splits) ? pA.splits.length : 0,
    Array.isArray(pB.splits) ? pB.splits.length : 0
  );
  const toggleLabel = card.querySelector(".live-splits-toggle > span:first-child");
  if (toggleLabel) {
    toggleLabel.textContent = splitCount > 0 ? `攀登曲线 · ${splitCount} 段篝火` : "攀登曲线与分段";
  }
  const drawer = card.querySelector(".live-splits-drawer");
  card.classList.toggle("is-open", Boolean(expanded));
  if (drawer) {
    drawer.hidden = !expanded;
    const toggleBtn = card.querySelector(".live-splits-toggle");
    if (toggleBtn) toggleBtn.setAttribute("aria-expanded", expanded ? "true" : "false");
    // 折叠状态的抽屉不可见, 跳过内部统计/分段 DOM 重建, 展开时立即同步最新数据
    if (expanded) {
      const affSlot = drawer.querySelector(".live-aff-slot");
      if (affSlot) {
        const sA = resolveLivePlayerAffStats(pA, affBySteamId);
        const sB = resolveLivePlayerAffStats(pB, affBySteamId);
        const affSig = JSON.stringify([pA.name || "", sA, pB.name || "", sB]);
        if (affSlot.dataset.sig !== affSig) {
          const hadPrev = Boolean(affSlot.dataset.sig);
          const prevBump = hadPrev ? captureAffCounts(affSlot) : null;
          affSlot.dataset.sig = affSig;
          setSlotHtml(affSlot, renderLiveAffDrawer(pA, pB, affBySteamId));
          if (prevBump) applyAffCountAnimations(affSlot, prevBump);
        }
      }
      const splitsSlot = drawer.querySelector(".live-splits-slot");
      if (splitsSlot) {
        const mode = splitsSlot.dataset.splitMode === "seg" ? "seg" : "cum";
        const splitSig = liveSplitSig(mode, pA, pB);
        if (splitsSlot.dataset.sig !== splitSig) {
          splitsSlot.dataset.sig = splitSig;
          setSlotHtml(splitsSlot, renderLiveSplitsDrawer(match, pA, pB, mode, segments, serverNow));
        }
      }
      syncCardCurve(card, match, segments, curveBySteamId, eventsBySteamId, serverNow, expanded);
    }
  }
}

// 预置新挂载卡片的体力缓存状态, 避免首次 SSE 推送时因 _targetSt 为空而多重建一次体力条
function primeCardStaminaState(card, match) {
  if (!card || !match) return;
  const players = Array.isArray(match.players) ? match.players : [];
  card.querySelectorAll("[data-live-side]").forEach((panel) => {
    const idx = Number(panel.dataset.liveSide);
    const player = players[idx];
    const slot = panel.querySelector(".live-stamina-slot");
    if (!slot || !player?.stamina) return;
    slot._targetSt = player.stamina;
    slot.dataset.sig = JSON.stringify(player.stamina);
    slot._staminaStruct = staminaStructSig(computeStaminaLayout(player.stamina));
  });
}

export function patchLiveSection(slot, {
  status = "connecting",
  pauseReason = "",
  matches = [],
  curves = null,
  curveEvents = null,
  affStats = null,
  filter = "all",
  expandedIds = new Set(),
  serverNow = Date.now(),
  onBindShell = null,
  onNewCards = null
} = {}) {
  if (!slot) return;
  const sheet = slot.querySelector(".live-fire-sheet");
  if (!sheet) {
    slot.innerHTML = renderLiveSection({ status, pauseReason, matches, affStats, filter, expandedIds, serverNow });
    const visibleInit = filterLiveMatches(matches, filter);
    visibleInit.forEach((match) => {
      const card = slot.querySelector(`.live-card[data-live-id="${CSS.escape(match.id)}"]`);
      if (!card) return;
      card._liveMatch = match;
      card._livePlayers = Array.isArray(match.players) ? match.players : [];
      primeCardStaminaState(card, match);
      mountItemSprites(card);
      if (!expandedIds.has(match.id)) return;
      const segments = resolveLiveSegments(match);
      const curveBySteamId = curves instanceof Map ? curves.get(match.id) : null;
      const eventsBySteamId = curveEvents instanceof Map ? curveEvents.get(match.id) : null;
      syncCardCurve(card, match, segments, curveBySteamId, eventsBySteamId, serverNow, true);
    });
    if (typeof onBindShell === "function") onBindShell(slot);
    if (typeof onNewCards === "function") onNewCards(slot);
    return;
  }

  const all = Array.isArray(matches) ? matches : [];
  const activeCount = all.filter((m) => m.state !== "finished").length;
  const visible = filterLiveMatches(all, filter);

  const countEl = sheet.querySelector("[data-live-count]");
  if (countEl) {
    countEl.textContent = `${activeCount} 场激战中`;
    countEl.classList.toggle("is-zero", activeCount === 0);
  }

  const statusEl = sheet.querySelector("[data-live-status]");
  const statusKey = `${status}|${pauseReason}`;
  if (statusEl && statusEl.dataset.sig !== statusKey) {
    statusEl.dataset.sig = statusKey;
    statusEl.innerHTML = renderStatusInner(status, pauseReason);
    if (typeof onBindShell === "function") onBindShell(slot);
  }

  sheet.querySelectorAll("[data-live-filter]").forEach((btn) => {
    const selected = btn.dataset.liveFilter === filter;
    btn.classList.toggle("selected", selected);
    btn.setAttribute("aria-pressed", String(selected));
  });

  const bodyEl = sheet.querySelector("[data-live-body]");
  if (!bodyEl) return;

  if (!visible.length) {
    const emptyKey = `empty|${all.length > 0}|${status}`;
    if (bodyEl.dataset.emptySig !== emptyKey) {
      destroyLiveCurves(bodyEl);
      bodyEl.dataset.emptySig = emptyKey;
      bodyEl.innerHTML = renderLiveBodyHtml(all, visible, status, expandedIds, serverNow);
    }
    return;
  }

  delete bodyEl.dataset.emptySig;
  let listEl = bodyEl.querySelector("[data-live-list]");
  if (!listEl) {
    bodyEl.innerHTML = `<div class="live-card-list" data-live-list></div>`;
    listEl = bodyEl.querySelector("[data-live-list]");
  }

  const existing = new Map();
  listEl.querySelectorAll(":scope > .live-card[data-live-id]").forEach((node) => {
    existing.set(node.dataset.liveId, node);
  });

  const keepIds = new Set(visible.map((m) => m.id));
  for (const [id, node] of existing.entries()) {
    if (!keepIds.has(id)) {
      destroyCardCurve(node);
      node.remove();
    }
  }

  let addedNew = false;
  visible.forEach((match, idx) => {
    const isExpanded = expandedIds.has(match.id);
    const curveBySteamId = curves instanceof Map ? curves.get(match.id) : null;
    const eventsBySteamId = curveEvents instanceof Map ? curveEvents.get(match.id) : null;
    const affBySteamId = affStats instanceof Map ? affStats.get(match.id) : null;
    let card = existing.get(match.id);
    if (card) {
      // 任何字段变化均走原地增量补丁, 永不整卡替换, 彻底避免卡片高度/动画/曲线重建跳变
      patchMatchCard(card, match, serverNow, { expanded: isExpanded, curveBySteamId, eventsBySteamId, affBySteamId });
    } else {
      card = createElementFromHtml(renderLiveMatchCard(match, { serverNow, expanded: isExpanded, affBySteamId }));
      if (card) {
        card._liveMatch = match;
        card._livePlayers = Array.isArray(match.players) ? match.players : [];
        primeCardStaminaState(card, match);
        listEl.appendChild(card);
        mountItemSprites(card);
        if (isExpanded) {
          syncCardCurve(card, match, resolveLiveSegments(match), curveBySteamId, eventsBySteamId, serverNow, true);
        }
        addedNew = true;
      }
    }
    if (card && listEl.children[idx] !== card) {
      listEl.insertBefore(card, listEl.children[idx] || null);
    }
  });

  if (addedNew && typeof onNewCards === "function") {
    onNewCards(listEl);
  }
}
