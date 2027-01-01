import { api } from "../../core/api.js";
import { esc, icon } from "../../core/dom.js";
import { clockMs, dateTime, integer, percent, timeAgo } from "../../core/format.js";
import {
  biomeByKey, biomeBySig, formatInfo, isNadirEligibleMatch,
  playstyleInfo, resolveBiomeRouteCode,
  resolveProgressSegments, seedTypeHex, seedTypeItemKey, seedTypeStartName
} from "../../core/game.js";
import { getModeMultiplier } from "../../core/rating.js";
import { gradePill, mountGradeStars } from "../../core/grade.js";
import { ensureItemAtlas, mountItemSprites, renderItemSpriteHtml } from "../../core/items.js";
import { buildHash } from "../../core/router.js";
import { buildMatchClimbModel, mountClimbCurve, renderClimbCurveShell } from "../../core/climb-curve.js";
import { hasAnyAffStats, renderAffStatsSection } from "../../core/status-stats.js";

function splitName(key) {
  const info = biomeByKey(key);
  return info ? info.name : String(key || "未知");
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

// 复刻截图风格差值：+11.9 / +23.1 / +1:05.2（先按 0.1s 取整再进位，防止出现 +1:60.0）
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

function alignSplits(leftSplits, rightSplits, { ensureNadir = false } = {}) {
  const left = Array.isArray(leftSplits) ? leftSplits : [];
  const right = Array.isArray(rightSplits) ? rightSplits : [];
  const rightByKey = new Map();
  for (const item of right) {
    const k = String(item?.key || "").toUpperCase();
    if (k && !rightByKey.has(k)) rightByKey.set(k, item);
  }
  const seen = new Set();
  const rows = [];
  for (const l of left) {
    const k = String(l?.key || "").toUpperCase();
    if (!k || k === "NADIR") continue;
    seen.add(k);
    rows.push({ key: k, left: l, right: rightByKey.get(k) || null });
  }
  for (const r of right) {
    const k = String(r?.key || "").toUpperCase();
    if (!k || k === "NADIR" || seen.has(k)) continue;
    seen.add(k);
    rows.push({ key: k, left: null, right: r });
  }
  const leftNadir = left.find((x) => String(x?.key || "").toUpperCase() === "NADIR") || null;
  const rightNadir = right.find((x) => String(x?.key || "").toUpperCase() === "NADIR") || null;
  if (leftNadir || rightNadir || ensureNadir) {
    rows.push({ key: "NADIR", left: leftNadir, right: rightNadir });
  }
  return rows;
}

function splitSingleMs(sp) {
  if (!sp) return 0;
  const cum = Number(sp.cumMs) || 0;
  if (String(sp.key || "").toUpperCase() === "NADIR" && Number(sp.ne) > 0 && cum > Number(sp.ne)) {
    return cum - Number(sp.ne);
  }
  const seg = Number(sp.segMs) || 0;
  if (seg > 0) return seg;
  return 0;
}

// ===== 1. 上半部：动态直线代价轴占比 + 群系配色攀爬进度条 =====
export function renderSegmentedBar(segments, progress01, playerName, { nadirActive = false } = {}) {
  const p = Math.min(1, Math.max(0, Number(progress01) || 0));
  const segsHtml = segments.map((seg) => {
    const span = Math.max(0.0001, seg.end - seg.start);
    const fill = Math.min(1, Math.max(0, (p - seg.start) / span));
    const fillPct = fill * 100;
    const statusText = seg.isNadir && nadirActive && fill < 0.999
      ? "天底攀登中"
      : fill >= 0.999
        ? "已通过"
        : fill <= 0.001
          ? "未到达"
          : `段内 ${Math.round(fillPct)}%`;
    const tip = `${seg.name} · 占全程 ${Math.round(seg.pct)}%${seg.dynamic ? "" : " (估算)"}`;
    const tipSub = `${playerName} · ${statusText}`;
    const style = seg.known
      ? `flex:${seg.ratio.toFixed(4)} 0 0;--seg-c:${seg.color}`
      : `flex:${seg.ratio.toFixed(4)} 0 0`;
    const nadirCls = seg.isNadir ? ` is-nadir-seg${nadirActive ? " is-nadir-active" : ""}` : "";
    return `<span class="biome-pseg${seg.known ? "" : " is-unknown"}${fill > 0.001 ? " has-fill" : ""}${nadirCls}" style="${style}" data-tip="${esc(tip)}" data-tip-sub="${esc(tipSub)}"><i style="width:${fillPct.toFixed(2)}%"></i></span>`;
  }).join("");
  return `<div class="biome-pbar${nadirActive ? " is-in-nadir" : ""}" aria-label="${esc(playerName)} 攀爬进度 ${percent(p)}">${segsHtml}</div>`;
}

function renderProgressSection(meta, detail) {
  const segments = resolveProgressSegments(meta, detail, { includeNadir: Boolean(meta?.leftEnteredNadir || meta?.rightEnteredNadir) });
  // 胜方已确认登顶完赛 (durationMs > 0) 且非作废时进度显示 100%, 对齐客户端完赛归一口径
  const leftProgress = !meta?.isVoid && Number(meta?.durationMs) > 0 ? 1 : meta.leftProgress;
  const legendHtml = segments.length > 1
    ? `<div class="progress-seg-legend">${segments.map((seg) => `<span class="progress-seg-tag${seg.known ? "" : " is-unknown"}${seg.isNadir ? " is-nadir-tag" : ""}"${seg.known ? ` style="--seg-c:${seg.color}"` : ""} data-tip="${esc(seg.name)} · 占比 ${Math.round(seg.pct)}%${seg.dynamic ? " (直线代价轴)" : " (估算)"}"><i></i>${esc(seg.sig || "?")}</span>`).join("")}</div>`
    : "";

  return `<section class="mcard-progress-section" aria-label="攀爬进度">
    <div class="mcard-section-head">
      <span class="mcard-section-title">攀爬进度</span>
      ${legendHtml}
    </div>
    <div class="mcard-progress-rows">
      <div class="mcard-progress-row ${meta.leftTone || "is-win"}">
        <span class="mcard-progress-name" data-tip="${esc(meta.leftName)}">${esc(meta.leftName)}</span>
        ${renderSegmentedBar(segments, leftProgress, meta.leftName, { nadirActive: Boolean(meta.leftEnteredNadir) })}
        <span class="mcard-progress-val mono">${percent(leftProgress)}</span>
      </div>
      <div class="mcard-progress-row ${meta.rightTone || "is-loss"}">
        <span class="mcard-progress-name" data-tip="${esc(meta.rightName)}">${esc(meta.rightName)}</span>
        ${renderSegmentedBar(segments, meta.rightProgress, meta.rightName, { nadirActive: Boolean(meta.rightEnteredNadir) })}
        <span class="mcard-progress-val mono">${percent(meta.rightProgress)}</span>
      </div>
    </div>
  </section>`;
}

// ===== 2. 左半区：复刻截图风格的对称赛段用时对比表 =====
function hasPassedRow(rows, index, side, durationMs) {
  const r = rows[index];
  if (side === "left" && Number(r?.left?.cumMs) > 0) return true;
  if (side === "right" && Number(r?.right?.cumMs) > 0) return true;
  // 后续赛段已有该选手打卡记录, 说明已通过本段 (只是当前行缺该段单段用时)
  for (let j = index + 1; j < rows.length; j += 1) {
    const item = side === "left" ? rows[j]?.left : rows[j]?.right;
    if (item && (Number(item.cumMs) > 0 || splitSingleMs(item) > 0)) return true;
  }
  // 胜方已完赛登顶: 非天底以外的常规段均已通过
  if (Number(durationMs) > 0 && r?.key !== "NADIR") return true;
  return false;
}

function renderSplitRowsHtml(meta, rows, showSeg) {
  return rows.map((row, idx) => {
    const name = splitName(row.key);
    const lMs = showSeg ? splitSingleMs(row.left) : Number(row.left?.cumMs) || 0;
    const rMs = showSeg ? splitSingleMs(row.right) : Number(row.right?.cumMs) || 0;
    const lAlt = showSeg ? Number(row.left?.cumMs) || 0 : splitSingleMs(row.left);
    const rAlt = showSeg ? Number(row.right?.cumMs) || 0 : splitSingleMs(row.right);
    const hasBoth = lMs > 0 && rMs > 0;
    // 只要有一方有记录即判定领先 (另一方未到达自然更慢, 只保持未记录占位)
    const leftFaster = lMs > 0 && (!hasBoth || lMs < rMs - 50);
    const rightFaster = rMs > 0 && (!hasBoth || rMs < lMs - 50);

    // 只有双方都有有效用时才显示落后差值
    const leftLagText = hasBoth && rightFaster ? compactLag(lMs - rMs) : "";
    const rightLagText = hasBoth && leftFaster ? compactLag(rMs - lMs) : "";

    const lEmptyTip = hasPassedRow(rows, idx, "left", meta.durationMs)
      ? `${meta.leftName} · 已通过 ${name}（缺该段用时记录）`
      : `${meta.leftName} · 未通过 ${name}`;
    const rEmptyTip = hasPassedRow(rows, idx, "right", meta.durationMs)
      ? `${meta.rightName} · 已通过 ${name}（缺该段用时记录）`
      : `${meta.rightName} · 未通过 ${name}`;

    const lTip = lMs > 0
      ? `${meta.leftName} · ${name} ${showSeg ? "单段" : "累计"} ${clockMs(lMs)}`
      : lEmptyTip;
    const lTipSub = lMs > 0
      ? `${lAlt > 0 ? `${showSeg ? "累计" : "单段"} ${clockMs(lAlt)}` : ""}${row.left?.est ? " · 进度点估算" : ""}`.replace(/^ · /, "")
      : "";

    const rTip = rMs > 0
      ? `${meta.rightName} · ${name} ${showSeg ? "单段" : "累计"} ${clockMs(rMs)}`
      : rEmptyTip;
    const rTipSub = rMs > 0
      ? `${rAlt > 0 ? `${showSeg ? "累计" : "单段"} ${clockMs(rAlt)}` : ""}${row.right?.est ? " · 进度点估算" : ""}`.replace(/^ · /, "")
      : "";

    const leftEst = row.left?.est ? `<sup class="svs-est">~</sup>` : "";
    const rightEst = row.right?.est ? `<sup class="svs-est">~</sup>` : "";

    return `<div class="svs-row">
      <span class="svs-lag is-left mono">${leftLagText ? esc(leftLagText) : ""}</span>
      <span class="svs-time is-left mono${leftFaster ? " is-lead" : ""}${lMs <= 0 ? " is-empty" : ""}" data-tip="${esc(lTip)}"${lTipSub ? ` data-tip-sub="${esc(lTipSub)}"` : ""}>${lMs > 0 ? `${esc(compactSplitTime(lMs))}${leftEst}` : "—"}</span>
      <span class="svs-dot-slot">${leftFaster ? `<i class="svs-dot is-left" aria-hidden="true"></i>` : ""}</span>
      <span class="svs-biome${row.key === "NADIR" ? " is-nadir-label" : ""}">${esc(name)}</span>
      <span class="svs-dot-slot">${rightFaster ? `<i class="svs-dot is-right" aria-hidden="true"></i>` : ""}</span>
      <span class="svs-time is-right mono${rightFaster ? " is-lead" : ""}${rMs <= 0 ? " is-empty" : ""}" data-tip="${esc(rTip)}"${rTipSub ? ` data-tip-sub="${esc(rTipSub)}"` : ""}>${rMs > 0 ? `${esc(compactSplitTime(rMs))}${rightEst}` : "—"}</span>
      <span class="svs-lag is-right mono">${rightLagText ? esc(rightLagText) : ""}</span>
    </div>`;
  }).join("");
}

function renderSplitsColumn(meta, detail, mode = "cum", { loading = false, error = false } = {}) {
  if (loading) {
    return `<section class="mcard-splits-col" aria-label="赛段用时对比">
      <div class="mcard-section-head"><span class="mcard-section-title">赛段用时对比</span></div>
      <div class="svs-board is-state" role="status" aria-busy="true">读取分段中…</div>
    </section>`;
  }

  if (error) {
    return `<section class="mcard-splits-col" aria-label="赛段用时对比">
      <div class="mcard-section-head"><span class="mcard-section-title">赛段用时对比</span></div>
      <div class="svs-board is-state">分段数据暂不可用</div>
    </section>`;
  }

  const leftSplits = Array.isArray(detail?.mySplits) ? detail.mySplits : [];
  const rightSplits = Array.isArray(detail?.oppSplits) ? detail.oppSplits : [];
  const rows = alignSplits(leftSplits, rightSplits, { ensureNadir: isNadirEligibleMatch(meta) && (Boolean(meta?.leftEnteredNadir || meta?.rightEnteredNadir) || Boolean(detail?.mySplits?.some((s) => String(s?.key || "").toUpperCase() === "NADIR")) || Boolean(detail?.oppSplits?.some((s) => String(s?.key || "").toUpperCase() === "NADIR"))) });

  if (!rows.length) {
    return `<section class="mcard-splits-col" aria-label="赛段用时对比">
      <div class="mcard-section-head"><span class="mcard-section-title">赛段用时对比</span></div>
      <div class="svs-board is-state">暂无赛段用时记录</div>
    </section>`;
  }

  const showSeg = mode === "seg";

  return `<section class="mcard-splits-col" data-current-mode="${mode}" aria-label="赛段用时对比">
    <div class="mcard-section-head">
      <span class="mcard-section-title">赛段用时对比</span>
      <div class="split-mode-switch" role="group" aria-label="计时口径">
        <button type="button" class="split-mode-btn${!showSeg ? " selected" : ""}" aria-pressed="${!showSeg}" data-split-mode="cum">累计</button>
        <button type="button" class="split-mode-btn${showSeg ? " selected" : ""}" aria-pressed="${showSeg}" data-split-mode="seg">单段</button>
      </div>
    </div>
    <div class="svs-board" role="group" aria-label="双方逐群系用时对比">
      <div class="svs-players">
        <span class="svs-player is-left" data-tip="${esc(meta.leftName)}"><i class="svs-dot is-left" aria-hidden="true"></i><span>${esc(meta.leftName)}</span></span>
        <span class="svs-player-sep" aria-hidden="true"></span>
        <span class="svs-player is-right" data-tip="${esc(meta.rightName)}"><span>${esc(meta.rightName)}</span><i class="svs-dot is-right" aria-hidden="true"></i></span>
      </div>
      <div class="svs-body">${renderSplitRowsHtml(meta, rows, showSeg)}</div>
    </div>
  </section>`;
}

// ===== 3. 右半区：按视觉层级排布的胶囊风格比赛信息 =====
function renderRouteCodeCapsule(meta, detail) {
  const resolved = resolveBiomeRouteCode(meta, detail);
  if (resolved.code) {
    const letters = resolved.code.split("").map((ch) => {
      const info = biomeBySig(ch);
      return info
        ? `<span class="route-ch" style="color:${info.hex}">${esc(ch)}</span>`
        : `<span class="route-ch is-unknown">${esc(ch)}</span>`;
    }).join("");
    const fullPath = (resolved.allSlots || resolved.sigs)
      .filter(Boolean)
      .map((sig) => biomeBySig(sig)?.name || sig)
      .join(" → ");
    const labelPrefix = resolved.isSprint && Number(meta.route) > 0 ? `<span class="cap-k">群系</span>` : `<span class="cap-k">路线</span>`;
    return `<span class="info-cap cap-t2 cap-route mono" data-tip="群系路线 · ${esc(fullPath || resolved.code)}">${labelPrefix}<span class="route-code">${letters}</span></span>`;
  }

  if (Number(meta.format) === 2 && integer(meta.route) > 0) {
    return `<span class="info-cap cap-t2 cap-route mono" data-tip="单群系冲刺路线"><span class="cap-k">路线</span>#${integer(meta.route)}</span>`;
  }

  if (meta.levelIndex != null) {
    return `<span class="info-cap cap-t2 cap-route mono" data-tip="地图编号"><span class="cap-k">地图</span>#${integer(meta.levelIndex)}</span>`;
  }
  return "";
}

function renderInfoColumn(meta, detail) {
  const fmt = formatInfo(meta.format);
  const ps = playstyleInfo(meta.playstyle);
  const isPure = Number(meta.playstyle) === 1;
  const totalMult = getModeMultiplier(meta.format, meta.ascent, meta.route, meta.playstyle).toFixed(2);
  const gemText = Number(meta.seedType) >= 0 ? seedTypeStartName(meta.seedType) : "";
  const gemColor = Number(meta.seedType) >= 0 ? seedTypeHex(meta.seedType) : "";
  const gemKey = Number(meta.seedType) >= 0 ? seedTypeItemKey(meta.seedType) : "";
  const seedVal = Number(meta.seed) > 0 ? String(integer(meta.seed)) : "";
  const routeCap = renderRouteCodeCapsule(meta, detail);
  const shareUrl = `${location.origin}${location.pathname}${buildHash("/matches", { match: meta.matchKey })}`;
  const isNadir = Number(meta.format) !== 2 && Number(meta.ascent) >= 8;

  // 严格按主要程度视觉层级排列：
  // 1) 玩法 → 赛制 → 难度
  // 2) 群系路线代码 → 宝石类型（补“开”字）
  // 3) 种子（+ 极简时间/房间/复制操作）
  return `<section class="mcard-info-col" aria-label="比赛信息">
    <div class="mcard-section-head">
      <span class="mcard-section-title">比赛信息</span>
      ${meta.settledAt ? `<span class="mcard-settled-at mono" data-tip="${esc(timeAgo(meta.settledAt))}">${esc(dateTime(meta.settledAt))}</span>` : ""}
    </div>

    <div class="info-cap-stack">
      <div class="info-cap-tier is-t1">
        <span class="info-cap cap-t1 ${isPure ? "cap-pure" : "cap-playstyle"}" data-tip="${esc(ps.note)}">${esc(ps.name)}</span>
        <span class="info-cap cap-t1 cap-format" data-tip="${esc(fmt.note)}">${esc(fmt.name)}</span>
        ${gradePill(meta.ascent, { tip: `综合倍率 ${totalMult}x${isNadir ? " · 强制天底" : ""}` })}
      </div>

      ${(routeCap || gemText) ? `<div class="info-cap-tier is-t2">
        ${routeCap}
        ${gemText ? `<span class="info-cap cap-t2 cap-gem" style="--gem-c:${gemColor}" data-tip="本局开局宝石">${gemKey ? renderItemSpriteHtml(gemKey, { size: 18, className: "gem-icon" }) : ""}${esc(gemText)}</span>` : ""}
      </div>` : ""}

      <div class="info-cap-tier is-t3">
        ${seedVal ? `<button type="button" class="info-cap cap-t3 cap-seed mono copy-seed-btn" data-copy-seed="${esc(seedVal)}" data-tip="点击复制种子"><span class="cap-k">种子</span><span class="cap-v">${esc(seedVal)}</span></button>` : ""}
        ${meta.inviteCode ? `<span class="info-cap cap-t3 cap-room mono" data-tip="对局房间号"><span class="cap-k">房间</span>${esc(meta.inviteCode)}</span>` : ""}
        ${meta.matchKey ? `<button type="button" class="info-cap cap-t3 cap-action copy-match-link" data-copy-url="${esc(shareUrl)}" data-tip="复制战报直达链接">${icon("link")}<span>复制链接</span></button>` : ""}
      </div>

      ${meta.matchKey ? `<div class="info-cap-tier is-replay-tier" data-replay-mk="${esc(meta.matchKey)}">
        <div class="replay-cap-row">
          <span class="info-cap cap-t3 cap-action replay-status-pill" data-tip="正在查询服务器是否已收录本局双人幽灵回放">查询回放中…</span>
          <button type="button" class="info-cap cap-t3 cap-action copy-replay-code-btn" data-replay-code="${esc(meta.matchKey)}" data-tip="复制回放编号，可在模组 F10 → 回放库 → 按编号下载 里一键播放">${icon("link")}<span>复制回放编号</span></button>
        </div>
      </div>` : ""}
    </div>
  </section>`;
}

const replayStatusCache = new Map();
const REPLAY_STATUS_TTL_OK_MS = 30 * 1000;
const REPLAY_STATUS_TTL_MISS_MS = 8 * 1000;

async function queryReplayAvailability(matchKey) {
  if (!matchKey) return null;
  const cached = replayStatusCache.get(matchKey);
  const now = Date.now();
  if (cached && now - cached.at < (cached.data?.ok ? REPLAY_STATUS_TTL_OK_MS : REPLAY_STATUS_TTL_MISS_MS)) {
    return cached.data;
  }
  const ctrl = new AbortController();
  const timer = setTimeout(() => ctrl.abort(), 6000);
  try {
    const resp = await fetch(`/dl/replays/status?matchKey=${encodeURIComponent(matchKey)}`, {
      signal: ctrl.signal,
      cache: "no-store"
    });
    if (!resp.ok) return null;
    const data = await resp.json();
    replayStatusCache.set(matchKey, { at: Date.now(), data });
    return data;
  } catch {
    return null;
  } finally {
    clearTimeout(timer);
  }
}

async function hydrateReplayTier(root, meta) {
  const tier = root.querySelector(`.is-replay-tier[data-replay-mk="${CSS.escape(meta?.matchKey || "")}"]`);
  if (!tier) return;
  // 若上次查到的是"未收录", 不永久锁死 data-hydrated, 允许下次打开抽屉重新查询是否刚被玩家上传补齐
  const prevState = tier.dataset.replayFound || "";
  if (tier.dataset.hydrated === "1" && prevState !== "0") return;
  tier.dataset.hydrated = "1";
  const mk = tier.dataset.replayMk || meta.matchKey;
  const pill = tier.querySelector(".replay-status-pill");
  const copyBtn = tier.querySelector(".copy-replay-code-btn");
  const st = await queryReplayAvailability(mk);
  if (st && st.ok) {
    tier.dataset.replayFound = "1";
    if (copyBtn) copyBtn.hidden = false;
    if (!pill) return;
    const tracks = Number(st.tracks || 1);
    const downloads = Math.max(0, Number(st.downloads || 0));
    const sizeMb = Math.max(0.01, Number(st.bytes || 0) / (1024 * 1024)).toFixed(2);
    const dlUrl = `/dl/replays/download?matchKey=${encodeURIComponent(mk)}`;
    const dlLabel = downloads > 0 ? `下载回放 · ${downloads} 次` : `下载回放${tracks >= 2 ? "" : "(单视角)"}`;
    pill.outerHTML = `<a class="info-cap cap-t3 cap-action replay-download-btn" href="${esc(dlUrl)}" download data-tip="下载本局 ${tracks >= 2 ? "双人完整" : "单视角"} 幽灵回放包（约 ${sizeMb} MB，已下载 ${downloads} 次）。下载后在模组 F10 → 回放库 → 导入该文件观看；也可直接点右侧复制编号在模组内一键在线观看。">${icon("download") || "⬇"}<span>${esc(dlLabel)}</span></a>`;
  } else if (st && st.ok === false) {
    // 服务端明确未收录: 复制编号到模组也只会 404, 隐藏复制按钮避免误导
    tier.dataset.replayFound = "0";
    if (copyBtn) copyBtn.hidden = true;
    if (!pill) return;
    pill.textContent = "服务器暂未收录回放";
    pill.dataset.tip = "该对局回放尚未上传到服务器（选手可能未上传、对局提前结束或已过保留期）。你可以稍后再来刷新查看，或在游戏 F10 → 回放库 浏览其他公开回放。";
  } else {
    // 状态接口网络异常/超时: 不隐藏复制编号按钮, 避免误判已有回放
    tier.dataset.replayFound = "";
    if (pill) {
      pill.textContent = "回放状态查询失败";
      pill.dataset.tip = "暂时无法确认服务器是否已收录本局回放，可稍后刷新重试。";
    }
  }
}

function renderAffSlotHtml(meta, detail, { loading = false, error = false } = {}) {
  if (loading || error || !detail) return "";
  const leftStats = detail?.myAffStats || null;
  const rightStats = detail?.oppAffStats || null;
  if (!hasAnyAffStats(leftStats) && !hasAnyAffStats(rightStats)) return "";
  return renderAffStatsSection({
    title: "异常状态统计",
    leftName: meta?.leftName || "胜方",
    leftStats,
    leftRole: meta?.leftLabel || "",
    rightName: meta?.rightName || "败方",
    rightStats,
    rightRole: meta?.rightLabel || ""
  });
}

function renderCurveSlotHtml(meta, detail, { loading = false, error = false } = {}) {
  if (loading) {
    return `<section class="climb-curve-section" aria-label="攀登曲线">
      <div class="climb-curve-head"><div class="climb-curve-title-row"><span class="mcard-section-title">攀登曲线</span></div></div>
      <div class="climb-curve-state" role="status" aria-busy="true">读取攀登曲线中…</div>
    </section>`;
  }
  if (error) {
    return `<section class="climb-curve-section" aria-label="攀登曲线">
      <div class="climb-curve-head"><div class="climb-curve-title-row"><span class="mcard-section-title">攀登曲线</span></div></div>
      <div class="climb-curve-state">攀登曲线暂不可用</div>
    </section>`;
  }
  const model = buildMatchClimbModel(meta, detail);
  if (!model.hasData) {
    return `<section class="climb-curve-section" aria-label="攀登曲线">
      <div class="climb-curve-head"><div class="climb-curve-title-row"><span class="mcard-section-title">攀登曲线</span></div></div>
      <div class="climb-curve-state">本局暂无足够数据绘制攀登曲线</div>
    </section>`;
  }
  return renderClimbCurveShell({ live: false, reconstructed: model.reconstructed });
}

function renderDrawerHtml(meta, detail, { loading = false, error = false } = {}) {
  return `<div class="mcard-drawer-inner">
    <div class="mcard-progress-slot">${renderProgressSection(meta, detail)}</div>
    <div class="mcard-lower-grid">
      <div class="mcard-left-slot">${renderSplitsColumn(meta, detail, "cum", { loading, error })}</div>
      <div class="mcard-right-slot">${renderInfoColumn(meta, detail)}</div>
    </div>
    <div class="mcard-aff-slot">${renderAffSlotHtml(meta, detail, { loading, error })}</div>
    <div class="mcard-curve-slot">${renderCurveSlotHtml(meta, detail, { loading, error })}</div>
  </div>`;
}

async function copyText(text) {
  if (navigator.clipboard?.writeText) {
    await navigator.clipboard.writeText(text);
    return;
  }
  const area = document.createElement("textarea");
  area.value = text;
  area.style.position = "fixed";
  area.style.opacity = "0";
  document.body.appendChild(area);
  area.select();
  let copied = false;
  try {
    copied = document.execCommand("copy");
  } finally {
    area.remove();
  }
  if (!copied) {
    throw new Error("Fallback copy command failed");
  }
}

export function bindMatchFeed(container, metaByKey, { autoExpandKey = "" } = {}) {
  if (!container) return;

  const cards = container.querySelectorAll(".mcard[data-match-key]");
  if (cards.length) ensureItemAtlas();

  function bindDrawerActions(root, meta) {
    const replayRoot = root || document;
    replayRoot.querySelectorAll(".is-replay-tier[data-replay-mk]").forEach((tierEl) => {
      const mk = tierEl.dataset.replayMk;
      hydrateReplayTier(tierEl.parentElement, { matchKey: mk });
    });

    replayRoot.querySelectorAll(".copy-replay-code-btn").forEach((codeBtn) => {
      if (codeBtn.dataset.bound === "1") return;
      codeBtn.dataset.bound = "1";
      codeBtn.addEventListener("click", async (event) => {
        event.stopPropagation();
        try {
          await copyText(codeBtn.dataset.replayCode || "");
          const old = codeBtn.innerHTML;
          codeBtn.innerHTML = `${icon("check")}<span>已复制编号</span>`;
          codeBtn.classList.add("is-copied");
          setTimeout(() => {
            codeBtn.innerHTML = old;
            codeBtn.classList.remove("is-copied");
          }, 1800);
        } catch {}
      });
    });

    const linkBtn = root.querySelector(".copy-match-link");
    if (linkBtn && linkBtn.dataset.bound !== "1") {
      linkBtn.dataset.bound = "1";
      linkBtn.addEventListener("click", async (event) => {
        event.stopPropagation();
        const url = linkBtn.dataset.copyUrl || "";
        if (!url) return;
        try {
          await copyText(url);
          linkBtn.innerHTML = `${icon("check")}<span>已复制</span>`;
          linkBtn.classList.add("is-copied");
          setTimeout(() => {
            linkBtn.innerHTML = `${icon("link")}<span>复制链接</span>`;
            linkBtn.classList.remove("is-copied");
          }, 1800);
        } catch {
          linkBtn.innerHTML = `${icon("info")}<span>失败</span>`;
        }
      });
    }

    const seedBtn = root.querySelector(".copy-seed-btn");
    if (seedBtn && seedBtn.dataset.bound !== "1") {
      seedBtn.dataset.bound = "1";
      seedBtn.addEventListener("click", async (event) => {
        event.stopPropagation();
        const seed = seedBtn.dataset.copySeed || "";
        if (!seed) return;
        const valEl = seedBtn.querySelector(".cap-v");
        try {
          await copyText(seed);
          seedBtn.classList.add("is-copied");
          if (valEl) valEl.textContent = "已复制";
          setTimeout(() => {
            seedBtn.classList.remove("is-copied");
            if (valEl) valEl.textContent = seed;
          }, 1500);
        } catch {
          // 静默忽略复制异常
        }
      });
    }
  }

  function bindSplitModeToggle(clip, meta, detail) {
    const col = clip.querySelector(".mcard-splits-col[data-current-mode]");
    if (!col || col.dataset.toggleBound === "1") return;
    col.dataset.toggleBound = "1";
    const rows = alignSplits(detail?.mySplits, detail?.oppSplits, { ensureNadir: isNadirEligibleMatch(meta) && Boolean(meta?.leftEnteredNadir || meta?.rightEnteredNadir) });
    col.querySelectorAll("[data-split-mode]").forEach((btn) => {
      btn.addEventListener("click", (event) => {
        event.stopPropagation();
        const mode = btn.dataset.splitMode === "seg" ? "seg" : "cum";
        if (col.dataset.currentMode === mode) return;
        col.dataset.currentMode = mode;
        const showSeg = mode === "seg";
        col.querySelectorAll("[data-split-mode]").forEach((chip) => {
          const selected = chip.dataset.splitMode === mode;
          chip.classList.toggle("selected", selected);
          chip.setAttribute("aria-pressed", String(selected));
        });
        const body = col.querySelector(".svs-body");
        if (body) body.innerHTML = renderSplitRowsHtml(meta, rows, showSeg);
      });
    });
  }

  async function toggleCard(card, forceOpen = false) {
    const key = card.dataset.matchKey || "";
    const meta = (card._metaByKey || metaByKey).get(key);
    const drawer = card.querySelector(".mcard-drawer");
    const clip = card.querySelector(".mcard-drawer-clip") || drawer;
    const trigger = card.querySelector(".mcard-chevron") || card.querySelector(".mcard-main");
    if (!meta || !drawer || !clip || !trigger) return;

    const currentlyOpen = card.classList.contains("is-open");
    const nextOpen = forceOpen ? true : !currentlyOpen;
    if (nextOpen === currentlyOpen) return;

    const needsLoad = nextOpen && card.dataset.detailLoaded !== "1" && card.dataset.detailLoaded !== "loading";
    if (needsLoad) {
      card.dataset.detailLoaded = "loading";
      clip.innerHTML = renderDrawerHtml(meta, null, { loading: true });
      mountGradeStars(clip);
      mountItemSprites(clip);
      bindDrawerActions(clip, meta);
    }

    trigger.setAttribute("aria-expanded", String(nextOpen));
    const chevron = card.querySelector(".mcard-chevron");
    if (chevron) chevron.setAttribute("aria-label", nextOpen ? "收起对局详情" : "展开对局详情");
    drawer.setAttribute("aria-hidden", String(!nextOpen));
    if (nextOpen) {
      drawer.removeAttribute("inert");
      if (needsLoad) void drawer.offsetHeight;
      card.classList.add("is-open");
    } else {
      card.classList.remove("is-open");
      drawer.setAttribute("inert", "");
    }

    if (!needsLoad) return;

    const applyDetail = (detail, error = false) => {
      if (card._curveCtrl) {
        card._curveCtrl.destroy();
        card._curveCtrl = null;
      }
      const progressSlot = clip.querySelector(".mcard-progress-slot");
      const leftSlot = clip.querySelector(".mcard-left-slot");
      const rightSlot = clip.querySelector(".mcard-right-slot");
      const affSlot = clip.querySelector(".mcard-aff-slot");
      const curveSlot = clip.querySelector(".mcard-curve-slot");
      if (progressSlot) progressSlot.innerHTML = renderProgressSection(meta, detail);
      if (leftSlot) leftSlot.innerHTML = renderSplitsColumn(meta, detail, "cum", { error });
      if (rightSlot) rightSlot.innerHTML = renderInfoColumn(meta, detail);
      if (affSlot) affSlot.innerHTML = renderAffSlotHtml(meta, detail, { error });
      if (curveSlot) {
        curveSlot.innerHTML = renderCurveSlotHtml(meta, detail, { error });
        if (!error) {
          const model = buildMatchClimbModel(meta, detail);
          const section = curveSlot.querySelector(".climb-curve-section");
          if (model.hasData && section) {
            card._curveCtrl = mountClimbCurve(section, model);
          }
        }
      }
      mountGradeStars(clip);
      mountItemSprites(clip);
      bindDrawerActions(clip, meta);
      if (!error) bindSplitModeToggle(clip, meta, detail);
    };

    if (!meta.matchKey || !meta.querySteamId) {
      card.dataset.detailLoaded = "1";
      applyDetail(null);
      return;
    }

    try {
      const detail = await api(
        `/reportdetail?matchKey=${encodeURIComponent(meta.matchKey)}&steamId=${encodeURIComponent(meta.querySteamId)}`,
        { ttlMs: 60000 }
      );
      card.dataset.detailLoaded = "1";
      applyDetail(detail, false);
    } catch {
      card.dataset.detailLoaded = "0";
      applyDetail(null, true);
    }
  }

  cards.forEach((card) => {
    card._metaByKey = metaByKey;
    // 复用已有卡片节点时只更新数据引用, 不重复绑定点击事件导致一次点击触发两次开合
    if (card.dataset.feedBound === "1") {
      if (autoExpandKey && card.dataset.matchKey === autoExpandKey && !card.classList.contains("is-open")) {
        toggleCard(card, true);
      }
      return;
    }
    card.dataset.feedBound = "1";
    const trigger = card.querySelector(".mcard-main");
    const chevron = card.querySelector(".mcard-chevron");
    if (trigger) {
      trigger.addEventListener("click", (event) => {
        if (event.target.closest("a, button")) return;
        toggleCard(card);
      });
    }
    if (chevron) {
      chevron.addEventListener("click", (event) => {
        event.stopPropagation();
        toggleCard(card);
      });
    }
    if (autoExpandKey && card.dataset.matchKey === autoExpandKey) {
      toggleCard(card, true);
    }
  });
}
