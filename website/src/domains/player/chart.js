import { fullTime, integer } from "../../core/format.js";

export function mountEloChart(canvas, history) {
  const points = history
    .map((entry) => ({ elo: integer(entry.eloAfter), settledAt: Number(entry.settledAt) || 0 }))
    .filter((entry) => entry.settledAt > 0)
    .sort((a, b) => a.settledAt - b.settledAt);
  if (!canvas || !points.length) return () => {};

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

    const pad = { top: 18, right: 18, bottom: 28, left: width < 430 ? 42 : 50 };
    const plotW = width - pad.left - pad.right;
    const plotH = height - pad.top - pad.bottom;
    const values = points.map((point) => point.elo);
    const rawMin = Math.min(...values);
    const rawMax = Math.max(...values);
    const margin = Math.max(20, Math.round((rawMax - rawMin) * .18));
    const min = Math.floor((rawMin - margin) / 10) * 10;
    const max = Math.ceil((rawMax + margin) / 10) * 10 || min + 100;
    const range = Math.max(1, max - min);
    const coords = points.map((point, index) => ({
      x: pad.left + (points.length === 1 ? plotW / 2 : index / (points.length - 1) * plotW),
      y: pad.top + (1 - (point.elo - min) / range) * plotH
    }));
    geometry = { ctx, coords, pad, plotW, plotH, min, max, range, width, height };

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
      fill.addColorStop(0, "rgba(255,122,15,.25)");
      fill.addColorStop(1, "rgba(255,122,15,0)");
      ctx.beginPath();
      ctx.moveTo(coords[0].x, pad.top + plotH);
      coords.forEach((point) => ctx.lineTo(point.x, point.y));
      ctx.lineTo(coords[coords.length - 1].x, pad.top + plotH);
      ctx.closePath();
      ctx.fillStyle = fill;
      ctx.fill();

      ctx.beginPath();
      coords.forEach((point, index) => index ? ctx.lineTo(point.x, point.y) : ctx.moveTo(point.x, point.y));
      ctx.strokeStyle = color("--accent-hi");
      ctx.lineWidth = 2.5;
      ctx.lineJoin = "round";
      ctx.lineCap = "round";
      ctx.stroke();
    }

    coords.forEach((point, index) => {
      const isLast = index === coords.length - 1;
      ctx.beginPath();
      ctx.arc(point.x, point.y, isLast ? 4.5 : 2.5, 0, Math.PI * 2);
      ctx.fillStyle = isLast ? color("--accent-hi") : color("--paper");
      ctx.fill();
      ctx.strokeStyle = color("--accent-hi");
      ctx.lineWidth = 2;
      ctx.stroke();
    });
    drawActive();
  }

  function drawActive() {
    if (!geometry || activeIndex < 0) return;
    const { ctx, coords, pad, plotH } = geometry;
    const point = coords[activeIndex];
    ctx.save();
    ctx.beginPath();
    ctx.setLineDash([3, 4]);
    ctx.strokeStyle = "rgba(238,240,246,.35)";
    ctx.moveTo(point.x, pad.top);
    ctx.lineTo(point.x, pad.top + plotH);
    ctx.stroke();
    ctx.restore();
  }

  function showPoint(index) {
    if (!geometry) return;
    activeIndex = Math.max(0, Math.min(points.length - 1, index));
    draw();
    const point = points[activeIndex];
    const coord = geometry.coords[activeIndex];
    tooltip.textContent = `${point.elo} ELO · ${fullTime(point.settledAt)}`;
    tooltip.hidden = false;
    const left = Math.max(4, Math.min(wrap.clientWidth - 190, coord.x - 90));
    tooltip.style.left = `${left}px`;
    tooltip.style.top = `${Math.max(0, coord.y - 42)}px`;
    canvas.setAttribute("aria-label", `第 ${activeIndex + 1} 场，结算 ELO ${point.elo}，${fullTime(point.settledAt)}。使用左右方向键查看其他对局。`);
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
    geometry.coords.forEach((point, index) => {
      const current = Math.abs(point.x - x);
      if (current < distance) { nearest = index; distance = current; }
    });
    showPoint(nearest);
  }

  function onKey(event) {
    if (!["ArrowLeft", "ArrowRight", "Escape"].includes(event.key)) return;
    event.preventDefault();
    if (event.key === "Escape") return hidePoint();
    const start = activeIndex < 0 ? points.length - 1 : activeIndex;
    showPoint(start + (event.key === "ArrowRight" ? 1 : -1));
  }

  canvas.tabIndex = 0;
  canvas.setAttribute("role", "img");
  canvas.setAttribute("aria-label", `ELO 历史曲线，共 ${points.length} 场对局。使用左右方向键查看每一场。`);
  canvas.addEventListener("pointermove", onPointer);
  canvas.addEventListener("pointerdown", onPointer);
  canvas.addEventListener("pointerleave", hidePoint);
  canvas.addEventListener("blur", hidePoint);
  canvas.addEventListener("keydown", onKey);
  const observer = new ResizeObserver(() => {
    if (activeIndex >= 0) showPoint(activeIndex);
    else draw();
  });
  observer.observe(wrap);
  draw();
  return () => {
    observer.disconnect();
    canvas.removeEventListener("pointermove", onPointer);
    canvas.removeEventListener("pointerdown", onPointer);
    canvas.removeEventListener("pointerleave", hidePoint);
    canvas.removeEventListener("blur", hidePoint);
    canvas.removeEventListener("keydown", onKey);
    tooltip.remove();
  };
}
