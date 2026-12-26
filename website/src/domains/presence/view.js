import { createElementFromHtml, esc, icon, reconcileKeyedList, setSlotHtml } from "../../core/dom.js";
import { clockHM, fullTime, integer, timeAgo } from "../../core/format.js";
import { formatInfo } from "../../core/game.js";
import { gradePill } from "../../core/grade.js";
import { mountLineChart } from "../../core/chart.js";

const FORMAT_KEYS = [0, 1, 2];

function playstyleBadge(playstyle) {
  if (Number(playstyle) !== 1) return "";
  return `<span class="tag tag-pure">纯体术</span>`;
}

// 在线状态卡: 实时人数 + 观战 + 赛制/玩法分布 + 天阶明细
export function presenceCard(summary, { showRefresh = false } = {}) {
  const online = integer(summary.online);
  const lobby = integer(summary.lobby);
  const spectating = integer(summary.spectating);
  const waiting = integer(summary.waiting);
  const active = integer(summary.active);
  const stale = summary.empty === true || online === 0;
  const refreshed = Number(summary.refreshedAt) || 0;

  const status = stale
    ? `<span class="presence-state is-idle"><span class="presence-dot" aria-hidden="true"></span>暂无在线数据</span>`
    : `<span class="presence-state is-live"><span class="presence-dot" aria-hidden="true"></span>实时在线</span>`;

  const refreshBtn = showRefresh
    ? `<button class="button button-secondary button-compact" id="presence-refresh-btn" type="button">${icon("retry")} 刷新</button>`
    : "";

  return `<section class="presence-sheet notice-sheet enter" aria-labelledby="presence-title">
    <div class="sheet-head"><div class="section-heading section-compact">
      <div>
        <div class="eyebrow">LIVE PRESENCE</div>
        <h2 id="presence-title">此刻在大本营的人</h2>
        <p>数据由正在运行的 PCSR 客户端实时上报，每 30 秒自动刷新。</p>
      </div>
      <div class="presence-refresh">
        <div class="presence-refresh-meta"><span class="presence-state-slot">${status}</span><small>${refreshed ? `更新于 ${esc(timeAgo(refreshed))}` : "等待首次上报"}</small></div>
        ${refreshBtn}
      </div>
    </div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="presence-total">
      <strong class="presence-number">${online}</strong>
      <span class="presence-unit">人正在 PCSR 中</span>
      <span class="presence-split">${renderPresenceSplitInner(summary)}</span>
    </div>
    <div class="presence-strip">
      <span class="presence-pill"><span class="dot dot-lobby" aria-hidden="true"></span>在大厅 <span data-pp="lobby">${lobby}</span></span>
      <span class="presence-pill"><span class="dot dot-wait" aria-hidden="true"></span>匹配中 <span data-pp="waiting">${waiting}</span></span>
      <span class="presence-pill"><span class="dot dot-active" aria-hidden="true"></span>激战中 <span data-pp="active">${active}</span></span>
      <span class="presence-pill"><span class="dot dot-spectate" aria-hidden="true"></span>观战中 <span data-pp="spectating">${spectating}</span></span>
      <span class="presence-pill presence-pill-note">${icon("eye")} 大厅与观战只统计总数，不细分赛制与天阶</span>
    </div>
    <ul class="presence-formats">${renderFormatRowsHtml(summary)}</ul>
    <div class="presence-ascent-head"><span>天阶与玩法分布</span><small>按赛制、玩法与天阶</small></div>
    <ul class="presence-ascents">${renderAscentsListHtml(summary)}</ul>
  </section>`;
}

function sortedAscents(summary) {
  const ascents = Array.isArray(summary?.ascents) ? summary.ascents : [];
  return ascents
    .slice()
    .sort((a, b) => Number(a.format) - Number(b.format) || Number(a.playstyle) - Number(b.playstyle) || Number(a.ascent) - Number(b.ascent));
}

function renderPresenceSplitInner(summary) {
  return `<b>${integer(summary.lobby)}</b> 在大厅 · <b>${integer(summary.waiting)}</b> 匹配中 · <b>${integer(summary.active)}</b> 激战中 · <b>${integer(summary.spectating)}</b> 观战中`;
}

function formatRowMetrics(summary, key) {
  const formats = Array.isArray(summary?.byFormat) ? summary.byFormat : [];
  const hit = formats.find((row) => Number(row.format) === key);
  const players = hit ? integer(hit.players) : 0;
  const fmtWaiting = hit ? integer(hit.waiting) : 0;
  const fmtActive = hit ? integer(hit.active) : 0;
  const waiting = integer(summary?.waiting);
  const active = integer(summary?.active);
  const playTotal = Math.max(0, waiting + active);
  const pct = playTotal > 0 ? Math.round((players / playTotal) * 100) : 0;
  return { players, fmtWaiting, fmtActive, pct };
}

function renderFormatRowsHtml(summary) {
  return FORMAT_KEYS.map((key) => {
    const fmt = formatInfo(key);
    const { players, fmtWaiting, fmtActive, pct } = formatRowMetrics(summary, key);
    return `<li class="presence-format${players ? "" : " is-empty"}" data-fmt="${key}">
      <span class="presence-format-name">${esc(fmt.name)}</span>
      <span class="presence-format-count">共 <strong>${players}</strong> 人 <small>匹配中 ${fmtWaiting} · 激战中 ${fmtActive}</small></span>
      <span class="presence-format-bar" role="progressbar" aria-label="${esc(fmt.name)} 在线占比" aria-valuemin="0" aria-valuemax="100" aria-valuenow="${pct}"><i style="width:${pct}%"></i></span>
    </li>`;
  }).join("");
}

// 行列 key: 供 reconcileKeyedList 复用/移除旧节点, 必须与渲染出的 data-key 一致
function ascentCellKey(cell) {
  return cell === null ? "__empty__" : `${Number(cell.format)}|${Number(cell.playstyle)}|${Number(cell.ascent)}`;
}

function renderAscentRowHtml(cell) {
  const key = ascentCellKey(cell);
  if (cell === null) return `<li class="presence-ascent is-empty" data-key="${key}">当前没有玩家在匹配</li>`;
  const fmt = formatInfo(cell.format);
  return `<li class="presence-ascent" data-key="${esc(key)}">
    <span class="presence-ascent-format">${esc(fmt.name)}${playstyleBadge(cell.playstyle)}</span>
    <span class="presence-ascent-name">${gradePill(cell.ascent, { compact: true })}</span>
    <span class="presence-ascent-count">${integer(cell.players)} 人<small> 匹配中 ${integer(cell.waiting)} · 激战中 ${integer(cell.active)}</small></span>
  </li>`;
}

function renderAscentsListHtml(summary) {
  const ascents = sortedAscents(summary);
  const items = ascents.length ? ascents : [null];
  return items.map(renderAscentRowHtml).join("");
}

// 首次挂载后就地更新在线状态卡: 不替换 section 外壳, 不重播 .enter, 滚动位置与按钮焦点保持不变
export function patchPresenceCard(section, summary) {
  if (!section || !summary) return;
  const online = integer(summary.online);
  const lobby = integer(summary.lobby);
  const waiting = integer(summary.waiting);
  const active = integer(summary.active);
  const spectating = integer(summary.spectating);
  const stale = summary.empty === true || online === 0;
  const refreshed = Number(summary.refreshedAt) || 0;

  setSlotHtml(section.querySelector(".presence-state-slot"), stale
    ? `<span class="presence-state is-idle"><span class="presence-dot" aria-hidden="true"></span>暂无在线数据</span>`
    : `<span class="presence-state is-live"><span class="presence-dot" aria-hidden="true"></span>实时在线</span>`);

  const updatedSmall = section.querySelector(".presence-refresh-meta small");
  if (updatedSmall) updatedSmall.textContent = refreshed ? `更新于 ${timeAgo(refreshed)}` : "等待首次上报";

  const numEl = section.querySelector(".presence-number");
  if (numEl) numEl.textContent = String(online);
  setSlotHtml(section.querySelector(".presence-split"), renderPresenceSplitInner(summary));

  for (const [k, val] of [["lobby", lobby], ["waiting", waiting], ["active", active], ["spectating", spectating]]) {
    const el = section.querySelector(`[data-pp="${k}"]`);
    if (el) el.textContent = String(val);
  }

  for (const key of FORMAT_KEYS) {
    const row = section.querySelector(`.presence-format[data-fmt="${key}"]`);
    if (!row) continue;
    const { players, fmtWaiting, fmtActive, pct } = formatRowMetrics(summary, key);
    row.classList.toggle("is-empty", !players);
    setSlotHtml(row.querySelector(".presence-format-count"), `共 <strong>${players}</strong> 人 <small>匹配中 ${fmtWaiting} · 激战中 ${fmtActive}</small>`);
    const bar = row.querySelector(".presence-format-bar");
    if (bar) bar.setAttribute("aria-valuenow", String(pct));
    const fill = row.querySelector(".presence-format-bar i");
    if (fill) fill.style.width = `${pct}%`;
  }

  const ascentsList = section.querySelector(".presence-ascents");
  if (ascentsList) {
    // 无 data-key 的历史残留行不会被 reconcile 识别, 先清掉避免继续堆积
    ascentsList.querySelectorAll(":scope > .presence-ascent:not([data-key])").forEach((node) => node.remove());
    const ascents = sortedAscents(summary);
    const items = ascents.length ? ascents : [null];
    reconcileKeyedList(ascentsList, items, {
      keyOf: ascentCellKey,
      nodeKey: (node) => node.dataset.key || "",
      render: renderAscentRowHtml,
      patch: (node, cell) => {
        if (cell === null) return;
        setSlotHtml(node.querySelector(".presence-ascent-count"), `${integer(cell.players)} 人<small> 匹配中 ${integer(cell.waiting)} · 激战中 ${integer(cell.active)}</small>`);
      }
    });
  }
}

function renderTrendEmptyHtml() {
  return `<p class="presence-trend-empty">趋势每 5 分钟记录一次，稍后回来就能看到曲线。</p>`;
}

function renderTrendChartBodyHtml(points) {
  const latest = points[points.length - 1];
  return `<div class="presence-chart-body">
    <div class="chart-wrap presence-chart"><canvas id="presence-chart"></canvas></div>
    <div class="chart-axis-note"><span data-trend-start>${esc(fullTime(points[0].at))}</span><span>悬停、触控或方向键查看采样点</span><span data-trend-end>${esc(fullTime(latest.at))}</span></div>
  </div>`;
}

export function presenceTrend(trend, summary = null) {
  const points = mergeCurrentPoint(trend?.points, summary || {});
  if (!points.length) {
    return `<section class="presence-trend notice-sheet enter" aria-labelledby="trend-title">
      <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">PRESENCE LOG</div><h2 id="trend-title">在线趋势</h2></div></div></div>
      <div class="perforation" aria-hidden="true"></div>
      <div class="presence-trend-body">${renderTrendEmptyHtml()}</div>
    </section>`;
  }

  const peak = points.reduce((max, p) => Math.max(max, integer(p.online)), 0);
  return `<section class="presence-trend notice-sheet enter enter-delay" aria-labelledby="trend-title">
    <div class="sheet-head"><div class="section-heading section-compact">
      <div>
        <div class="eyebrow">PRESENCE LOG</div>
        <h2 id="trend-title">在线趋势</h2>
        <p>最近 ${integer(trend.hours, 24)} 小时的在线人数，每 5 分钟采样一次，密集时段自动合并展示。</p>
      </div>
      <div class="presence-trend-peak"><span>峰值</span><strong>${peak}</strong></div>
    </div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="presence-trend-body">${renderTrendChartBodyHtml(points)}</div>
  </section>`;
}

// 原地刷新趋势卡: 有数据时复用原 canvas 节点返回给调用方增量更新, 无数据时返回 null
export function patchPresenceTrend(section, trend, summary = null) {
  if (!section) return null;
  const points = mergeCurrentPoint(trend?.points, summary || {});
  const bodySlot = section.querySelector(".presence-trend-body") || section;
  if (!points.length) {
    setSlotHtml(bodySlot, renderTrendEmptyHtml());
    return null;
  }
  if (!bodySlot.querySelector("#presence-chart")) {
    setSlotHtml(bodySlot, renderTrendChartBodyHtml(points));
  }
  const peak = points.reduce((max, p) => Math.max(max, integer(p.online)), 0);
  const peakEl = section.querySelector(".presence-trend-peak strong");
  if (peakEl) peakEl.textContent = String(peak);
  const startEl = section.querySelector("[data-trend-start]");
  if (startEl) startEl.textContent = fullTime(points[0].at);
  const endEl = section.querySelector("[data-trend-end]");
  if (endEl) endEl.textContent = fullTime(points[points.length - 1].at);
  return bodySlot.querySelector("#presence-chart");
}

// 通用规整步长 (1/2/5 × 10^n): 让刻度既不重复也不出现跳号
function niceStep(rawStep) {
  const v = Number(rawStep);
  if (!Number.isFinite(v) || v <= 0) return 1;
  const base = Math.pow(10, Math.floor(Math.log10(v)));
  const frac = v / base;
  const mult = frac <= 1 ? 1 : frac <= 2 ? 2 : frac <= 5 ? 5 : 10;
  return mult * base;
}

// 在线人数轴: 整数步长, 网格线控制在 3~5 条之间
function buildCountAxis(rawMax) {
  const ceilMax = Math.max(1, Math.ceil(Number(rawMax) || 1));
  let step = Math.max(1, Math.ceil(niceStep(ceilMax / 4)));
  let max = Math.ceil(ceilMax / step) * step;
  // 格子太少时细化一档, 避免只剩 0/2 两端
  while (max / step < 3 && step > 1) {
    step = Math.max(1, Math.ceil(step / 2));
    max = Math.ceil(ceilMax / step) * step;
  }
  const ticks = [];
  for (let value = 0; value <= max; value += step) ticks.push(value);
  return { max, ticks };
}

// 时间轴步长: 按分钟/小时/天三个量级找规整步长, 保证本地整点对齐
function niceTimeStep(spanMs) {
  const raw = spanMs / 4;
  const units = [60_000, 3_600_000, 86_400_000];
  const mults = [1, 2, 3, 6, 12];
  for (const unit of units) {
    for (const mult of mults) {
      const candidate = unit * mult;
      if (candidate >= raw) return candidate;
    }
  }
  return units[units.length - 1] * mults[mults.length - 1];
}

function pad2(value) {
  return String(value).padStart(2, "0");
}

// 末尾并入当前 summary 实时桶 (服务端 trend 已带当前桶, 这里按 at 去重覆盖, 防止缓存时序差)
export function mergeCurrentPoint(points, summary) {
  const list = Array.isArray(points) ? points.slice() : [];
  const at = Number(summary?.refreshedAt) || 0;
  if (at > 0) {
    const bucketAt = Math.floor(at / 300000) * 300000;
    const idx = list.findIndex((p) => Math.floor(Number(p.at) / 300000) * 300000 === bucketAt);
    const live = { at: bucketAt, online: integer(summary.online), lobby: integer(summary.lobby), waiting: integer(summary.waiting), active: integer(summary.active), spectating: integer(summary.spectating) };
    if (idx >= 0) list[idx] = live;
    else list.push(live);
  }
  return list.sort((a, b) => Number(a.at) - Number(b.at));
}

export function mountPresenceChart(canvas, points) {
  const rawData = points
    .map((p) => ({
      value: integer(p.online),
      lobby: integer(p.lobby),
      waiting: integer(p.waiting),
      active: integer(p.active),
      spectating: integer(p.spectating),
      at: Number(p.at) || 0
    }))
    .filter((p) => p.at > 0)
    .sort((a, b) => a.at - b.at);
  if (!canvas || !rawData.length) return () => {};

  let axis = buildCountAxis(1);
  const ctrl = mountLineChart(canvas, {
    rawPoints: rawData,
    strokeVar: "--live",
    fillTopVar: "--chart-live-fill-top",
    fillBottomVar: "--chart-live-fill-bottom",
    fallbackFillTop: "rgba(74,222,128,.22)",
    fallbackFillBottom: "rgba(74,222,128,0)",
    padLeftNarrow: 36,
    padLeftWide: 44,
    initialAriaLabel: `在线人数趋势，共 ${rawData.length} 个采样点。使用左右方向键查看。`,
    buildSeries(list, width) {
      const maxPoints = Math.max(36, Math.floor((width - 60) / 5));
      if (list.length <= maxPoints) {
        return list.map((p) => ({ ...p, merged: 0 }));
      }
      const bucket = Math.ceil(list.length / maxPoints);
      const out = [];
      for (let i = 0; i < list.length; i += bucket) {
        const slice = list.slice(i, i + bucket);
        let peak = slice[0];
        let atSum = 0;
        for (const p of slice) {
          if (p.value > peak.value) peak = p;
          atSum += p.at;
        }
        out.push({
          ...peak,
          at: Math.round(atSum / slice.length),
          merged: slice.length,
          endAt: slice[slice.length - 1].at
        });
      }
      return out;
    },
    computeDomain(series) {
      const rawMax = Math.max(...series.map((p) => p.value), 1);
      axis = buildCountAxis(rawMax);
      return { min: 0, max: axis.max };
    },
    getYTicks() {
      return axis.ticks.map((value) => ({ value, label: String(value) }));
    },
    getXTicks(list, plotW) {
      if (list.length < 2) return [];
      const t0 = list[0].at;
      const last = list[list.length - 1];
      const t1 = last.endAt || last.at;
      const span = t1 - t0;
      if (span <= 0) return [];
      const step = niceTimeStep(span);
      const out = [];
      for (let t = Math.ceil(t0 / step) * step; t <= t1; t += step) {
        const x = ((t - t0) / span) * plotW;
        if (x < 14 || x > plotW - 14) continue;
        const d = new Date(t);
        const label = step >= 86_400_000
          ? `${d.getMonth() + 1}/${d.getDate()}`
          : `${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
        out.push({ x, label });
      }
      return out;
    },
    computeX(point, index, series, plotW) {
      if (series.length === 1) return plotW / 2;
      const t0 = series[0].at;
      const t1 = series[series.length - 1].endAt || series[series.length - 1].at;
      const span = t1 - t0;
      return span > 0 ? ((point.at - t0) / span) * plotW : (index / (series.length - 1)) * plotW;
    },
    getValue(point) {
      return point.value;
    },
    formatTooltip(p) {
      const merged = p.merged > 1 ? ` · 合并 ${p.merged} 个采样` : "";
      return `<strong>${p.value} 人在线</strong><span>大厅 ${p.lobby} · 匹配中 ${p.waiting} · 激战中 ${p.active} · 观战中 ${p.spectating}</span><span>${esc(clockHM(p.at))}（${esc(timeAgo(p.at))}）${merged}</span>`;
    },
    formatAriaLabel(p) {
      return `${fullTime(p.at)}，在线 ${p.value} 人，在大厅 ${p.lobby}，匹配中 ${p.waiting}，激战中 ${p.active}，观战中 ${p.spectating}。使用左右方向键切换采样点。`;
    }
  });

  // 包装 update 接收原始采样点数组, 与初次挂载入参保持一致
  const cleanup = () => ctrl();
  cleanup.update = (nextPoints) => {
    if (!Array.isArray(nextPoints) || !nextPoints.length || typeof ctrl.update !== "function") return;
    const mapped = nextPoints.map((p) => ({
      value: integer(p.online),
      lobby: integer(p.lobby),
      waiting: integer(p.waiting),
      active: integer(p.active),
      spectating: integer(p.spectating),
      at: Number(p.at) || 0
    })).filter((p) => p.at > 0).sort((a, b) => a.at - b.at);
    if (mapped.length) ctrl.update(mapped, `在线人数趋势，共 ${mapped.length} 个采样点。使用左右方向键查看。`);
  };
  return cleanup;
}
