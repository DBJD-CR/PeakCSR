import { esc, icon } from "../../core/dom.js";
import { integer, timeAgo } from "../../core/format.js";

// 赛制下标与客户端 PcsrRuleFormat 一致
const FORMATS = [
  { key: 0, name: "全山标准", short: "全山" },
  { key: 1, name: "高难天阶", short: "天阶" },
  { key: 2, name: "单群系冲刺", short: "冲刺" }
];

const FORMAT_NAME = { "-1": "未定级", 0: "全山标准", 1: "高难天阶", 2: "单群系冲刺" };
const ASCENT_NAME = { "-1": "菜鸟新人", 0: "标准顶峰" };

function ascentLabel(ascent) {
  const key = String(ascent);
  if (ASCENT_NAME[key]) return ASCENT_NAME[key];
  return `天阶 ${ascent}`;
}

// 在线状态卡: 实时人数 + 赛制分布 + 天阶明细
// 长时间无上报时必须显示"暂无在线数据"而不是 0, 0 会被误解成"确实没人"
export function presenceCard(summary) {
  const online = integer(summary.online);
  const stale = summary.empty === true || online === 0;
  const refreshed = Number(summary.refreshedAt) || 0;

  const status = stale
    ? `<span class="presence-state is-idle"><span class="presence-dot" aria-hidden="true"></span>暂无在线数据</span>`
    : `<span class="presence-state is-live"><span class="presence-dot" aria-hidden="true"></span>实时在线</span>`;

  const formats = Array.isArray(summary.byFormat) ? summary.byFormat : [];
  const ascents = Array.isArray(summary.ascents) ? summary.ascents : [];

  const formatRows = FORMATS.map((fmt) => {
    const hit = formats.find((row) => Number(row.format) === fmt.key);
    const players = hit ? integer(hit.players) : 0;
    const waiting = hit ? integer(hit.waiting) : 0;
    const active = hit ? integer(hit.active) : 0;
    const pct = online > 0 ? Math.round(players / online * 100) : 0;
    return `<li class="presence-format${players ? "" : " is-empty"}">
      <span class="presence-format-name">${esc(fmt.name)}</span>
      <span class="presence-format-count"> 共 <strong>${players}</strong> 人 <small>匹配中 ${waiting} · 激战中 ${active}</small></span>
      <span class="presence-format-bar" aria-hidden="true"><i style="width:${pct}%"></i></span>
    </li>`;
  }).join("");

  const ascentRows = ascents.length
    ? ascents
      .slice()
      .sort((a, b) => Number(a.format) - Number(b.format) || Number(a.ascent) - Number(b.ascent))
      .map((cell) => `<li class="presence-ascent">
        <span class="presence-ascent-format">${esc(FORMAT_NAME[String(cell.format)] || "未知赛制")}</span>
        <span class="presence-ascent-name">${esc(ascentLabel(cell.ascent))}</span>
        <span class="presence-ascent-count">${integer(cell.players)} 人<small> 匹配中 ${integer(cell.waiting)} · 激战中 ${integer(cell.active)}</small></span>
      </li>`)
      .join("")
    : `<li class="presence-ascent is-empty">当前没有玩家在匹配</li>`;

  return `<section class="presence-sheet notice-sheet enter" aria-labelledby="presence-title">
    <div class="sheet-head"><div class="section-heading section-compact"><div>
      <div class="eyebrow">LIVE PRESENCE</div>
      <h2 id="presence-title">此刻在大本营的人</h2>
      <p>数据由正在运行 PeakCSR 的客户端实时上报</p>
    </div></div><div class="presence-refresh">${status}<small>${refreshed ? `更新于 ${esc(timeAgo(refreshed))}` : "等待首次上报"}</small></div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="presence-total">
      <strong class="presence-number">${online}</strong>
      <span class="presence-unit">人在线</span>
      <span class="presence-split">匹配中 ${integer(summary.waiting)} · 激战中 ${integer(summary.active)}</span>
    </div>
    <ul class="presence-formats">${formatRows}</ul>
    <div class="presence-ascent-head"><span>天阶分布</span><small>按赛制与难度</small></div>
    <ul class="presence-ascents">${ascentRows}</ul>
  </section>`;
}

// 在线趋势卡: 折线图 + 峰值摘要
export function presenceTrend(trend) {
  const points = Array.isArray(trend.points) ? trend.points : [];
  if (!points.length) {
    return `<section class="presence-trend notice-sheet enter" aria-labelledby="trend-title">
      <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">PRESENCE LOG</div><h2 id="trend-title">在线趋势</h2></div></div></div>
      <div class="perforation" aria-hidden="true"></div>
      <p class="presence-trend-empty">趋势每 5 分钟记录一次，稍后回来就能看到曲线。</p>
    </section>`;
  }

  const peak = points.reduce((max, p) => Math.max(max, integer(p.online)), 0);
  const latest = points[points.length - 1];
  return `<section class="presence-trend notice-sheet enter enter-delay" aria-labelledby="trend-title">
    <div class="sheet-head"><div class="section-heading section-compact"><div>
      <div class="eyebrow">PRESENCE LOG</div><h2 id="trend-title">在线趋势</h2>
      <p>最近 ${integer(trend.hours, 24)} 小时的在线人数，每 5 分钟一个采样点。</p>
    </div></div><div class="presence-trend-peak"><span>峰值</span><strong>${peak}</strong></div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="chart-wrap presence-chart"><canvas id="presence-chart"></canvas></div>
    <div class="chart-axis-note"><span>${esc(timeAgo(points[0].at))}</span><span>悬停或方向键查看每个采样点</span><span>${esc(timeAgo(latest.at))}</span></div>
  </section>`;
}

// 在线趋势折线: 复用 ELO 曲线的交互 (悬停 / 键盘 / tooltip)
export function mountPresenceChart(canvas, points) {
  const data = points
    .map((p) => ({ value: integer(p.online), waiting: integer(p.waiting), active: integer(p.active), at: Number(p.at) || 0 }))
    .filter((p) => p.at > 0)
    .sort((a, b) => a.at - b.at);
  if (!canvas || !data.length) return () => {};

  const wrap = canvas.parentElement;
  const tooltip = document.createElement("div");
  tooltip.className = "chart-tooltip";
  tooltip.hidden = true;
  wrap.appendChild(tooltip);
  const root = getComputedStyle(document.documentElement);
  const color = (name) => root.getPropertyValue(name).trim();
  let activeIndex = -1;
  let geometry = null;

  function draw() {
    const rect = canvas.getBoundingClientRect();
    const width = Math.max(280, rect.width);
    const height = Math.max(180, rect.height);
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    canvas.width = Math.round(width * dpr);
    canvas.height = Math.round(height * dpr);
    const ctx = canvas.getContext("2d");
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, width, height);

    const pad = { top: 18, right: 18, bottom: 28, left: width < 430 ? 36 : 44 };
    const plotW = width - pad.left - pad.right;
    const plotH = height - pad.top - pad.bottom;
    const values = data.map((p) => p.value);
    const rawMax = Math.max(...values, 1);
    const max = Math.max(1, Math.ceil(rawMax * 1.15));
    const min = 0;
    const range = Math.max(1, max - min);
    const coords = data.map((p, index) => ({
      x: pad.left + (data.length === 1 ? plotW / 2 : index / (data.length - 1) * plotW),
      y: pad.top + (1 - (p.value - min) / range) * plotH
    }));
    geometry = { ctx, coords, pad, plotW, plotH, width, height };

    ctx.font = '10px "Cascadia Mono", Consolas, monospace';
    ctx.textAlign = "right";
    ctx.textBaseline = "middle";
    for (let i = 0; i <= 4; i += 1) {
      const y = pad.top + plotH * i / 4;
      const value = Math.round(max - range * i / 4);
      ctx.beginPath();
      ctx.strokeStyle = "rgba(238,240,246,.09)";
      ctx.lineWidth = 1;
      ctx.moveTo(pad.left, y);
      ctx.lineTo(width - pad.right, y);
      ctx.stroke();
      ctx.fillStyle = color("--text-tertiary");
      ctx.fillText(String(value), pad.left - 9, y);
    }

    if (coords.length > 1) {
      const fill = ctx.createLinearGradient(0, pad.top, 0, pad.top + plotH);
      fill.addColorStop(0, "rgba(74,222,128,.22)");
      fill.addColorStop(1, "rgba(74,222,128,0)");
      ctx.beginPath();
      ctx.moveTo(coords[0].x, pad.top + plotH);
      coords.forEach((p) => ctx.lineTo(p.x, p.y));
      ctx.lineTo(coords[coords.length - 1].x, pad.top + plotH);
      ctx.closePath();
      ctx.fillStyle = fill;
      ctx.fill();

      ctx.beginPath();
      coords.forEach((p, i) => (i ? ctx.lineTo(p.x, p.y) : ctx.moveTo(p.x, p.y)));
      ctx.strokeStyle = color("--live");
      ctx.lineWidth = 2.5;
      ctx.lineJoin = "round";
      ctx.lineCap = "round";
      ctx.stroke();
    }

    coords.forEach((p, index) => {
      const isLast = index === coords.length - 1;
      ctx.beginPath();
      ctx.arc(p.x, p.y, isLast ? 4.5 : 2.5, 0, Math.PI * 2);
      ctx.fillStyle = isLast ? color("--live") : color("--paper");
      ctx.fill();
      ctx.strokeStyle = color("--live");
      ctx.lineWidth = 2;
      ctx.stroke();
    });
  }

  function showPoint(index) {
    if (!geometry) return;
    activeIndex = Math.max(0, Math.min(data.length - 1, index));
    draw();
    const p = data[activeIndex];
    const coord = geometry.coords[activeIndex];
    tooltip.textContent = `${p.value} 人在线 · 匹配中 ${p.waiting} · 激战中 ${p.active} · ${timeAgo(p.at)}`;
    tooltip.hidden = false;
    const left = Math.max(4, Math.min(wrap.clientWidth - 210, coord.x - 100));
    tooltip.style.left = `${left}px`;
    tooltip.style.top = `${Math.max(0, coord.y - 42)}px`;
  }

  function hidePoint() {
    activeIndex = -1;
    tooltip.hidden = true;
    draw();
  }

  function onPointer(event) {
    if (!geometry) return;
    const rect = canvas.getBoundingClientRect();
    const x = event.clientX - rect.left;
    let nearest = 0;
    let distance = Infinity;
    geometry.coords.forEach((p, index) => {
      const current = Math.abs(p.x - x);
      if (current < distance) { nearest = index; distance = current; }
    });
    showPoint(nearest);
  }

  canvas.tabIndex = 0;
  canvas.setAttribute("role", "img");
  canvas.setAttribute("aria-label", `在线人数趋势，共 ${data.length} 个采样点。使用左右方向键查看。`);
  canvas.addEventListener("pointermove", onPointer);
  canvas.addEventListener("pointerdown", onPointer);
  canvas.addEventListener("pointerleave", hidePoint);
  canvas.addEventListener("blur", hidePoint);
  const observer = new ResizeObserver(() => draw());
  observer.observe(wrap);
  draw();
  return () => {
    observer.disconnect();
    canvas.removeEventListener("pointermove", onPointer);
    canvas.removeEventListener("pointerdown", onPointer);
    canvas.removeEventListener("pointerleave", hidePoint);
    canvas.removeEventListener("blur", hidePoint);
    tooltip.remove();
  };
}
