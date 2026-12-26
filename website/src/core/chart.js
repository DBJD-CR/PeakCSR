// 公共 Canvas 折线面积图：统一 DPR、主题监听、悬停/触控、键盘导航、辅助虚线与防溢出 Tooltip
export function mountLineChart(canvas, options) {
  const {
    buildSeries,
    computeDomain,
    computeX,
    getValue,
    getYTicks,
    getXTicks,
    strokeVar = "--accent-hi",
    fillTopVar = "--chart-elo-fill-top",
    fillBottomVar = "--chart-elo-fill-bottom",
    fallbackFillTop = "rgba(255,122,15,.25)",
    fallbackFillBottom = "rgba(255,122,15,0)",
    padLeftNarrow = 42,
    padLeftWide = 50,
    ticks = 4,
    formatTooltip,
    formatAriaLabel
  } = options;
  let rawPoints = options.rawPoints;
  let initialAriaLabel = options.initialAriaLabel || "数据趋势图";

  if (!canvas || !Array.isArray(rawPoints) || !rawPoints.length) return () => {};

  const wrap = canvas.parentElement;
  const tooltip = document.createElement("div");
  tooltip.className = "chart-tooltip";
  tooltip.hidden = true;
  wrap.appendChild(tooltip);

  const readColor = (name, fallback = "") =>
    getComputedStyle(document.documentElement).getPropertyValue(name).trim() || fallback;

  let activeIndex = -1;
  let geometry = null;
  let series = [];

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

    series = buildSeries ? buildSeries(rawPoints, width) : rawPoints;
    if (!series.length) return;
    if (activeIndex >= series.length) activeIndex = series.length - 1;

    const pad = { top: 18, right: 18, bottom: 28, left: width < 430 ? padLeftNarrow : padLeftWide };
    const plotW = width - pad.left - pad.right;
    const plotH = height - pad.top - pad.bottom;
    const { min, max } = computeDomain(series);
    const range = Math.max(1, max - min);

    const coords = series.map((point, index) => ({
      x: pad.left + (computeX
        ? computeX(point, index, series, plotW)
        : (series.length === 1 ? plotW / 2 : (index / (series.length - 1)) * plotW)),
      y: pad.top + (1 - (getValue(point) - min) / range) * plotH
    }));
    geometry = { ctx, coords, pad, plotW, plotH, min, max, range, width, height };

    const gridColor = readColor("--chart-grid", "rgba(238,240,246,.09)");
    const labelColor = readColor("--text-tertiary", "#9aa1b5");
    const strokeColor = readColor(strokeVar, "#ff9a45");
    const paperColor = readColor("--paper", "#131828");

    ctx.font = '10px "Cascadia Mono", Consolas, monospace';
    ctx.textAlign = "right";
    ctx.textBaseline = "middle";
    const customYTicks = typeof getYTicks === "function" ? getYTicks(min, max, ticks) : null;
    const yTickList = Array.isArray(customYTicks) && customYTicks.length
      ? customYTicks
      : Array.from({ length: ticks + 1 }, (_, i) => {
        const value = max - (range * i) / ticks;
        return { value, label: String(Math.round(value)) };
      });
    for (const tick of yTickList) {
      const y = pad.top + (1 - (tick.value - min) / range) * plotH;
      if (y < pad.top - 1 || y > pad.top + plotH + 1) continue;
      ctx.beginPath();
      ctx.strokeStyle = gridColor;
      ctx.lineWidth = 1;
      ctx.moveTo(pad.left, Math.round(y) + 0.5);
      ctx.lineTo(width - pad.right, Math.round(y) + 0.5);
      ctx.stroke();
      ctx.fillStyle = labelColor;
      ctx.fillText(String(tick.label), pad.left - 9, y);
    }

    if (coords.length > 1) {
      const fill = ctx.createLinearGradient(0, pad.top, 0, pad.top + plotH);
      fill.addColorStop(0, readColor(fillTopVar, fallbackFillTop));
      fill.addColorStop(1, readColor(fillBottomVar, fallbackFillBottom));
      ctx.beginPath();
      ctx.moveTo(coords[0].x, pad.top + plotH);
      coords.forEach((p) => ctx.lineTo(p.x, p.y));
      ctx.lineTo(coords[coords.length - 1].x, pad.top + plotH);
      ctx.closePath();
      ctx.fillStyle = fill;
      ctx.fill();

      ctx.beginPath();
      coords.forEach((p, idx) => (idx ? ctx.lineTo(p.x, p.y) : ctx.moveTo(p.x, p.y)));
      ctx.strokeStyle = strokeColor;
      ctx.lineWidth = 2.5;
      ctx.lineJoin = "round";
      ctx.lineCap = "round";
      ctx.stroke();
    }

    const dense = coords.length > 80;
    const stride = dense ? Math.ceil(coords.length / 40) : 1;
    coords.forEach((p, idx) => {
      const isLast = idx === coords.length - 1;
      const isActive = idx === activeIndex;
      if (dense && !isLast && !isActive && idx % stride !== 0) return;
      ctx.beginPath();
      ctx.arc(p.x, p.y, isActive ? 5.5 : isLast ? 4.5 : 2.5, 0, Math.PI * 2);
      ctx.fillStyle = isLast || isActive ? strokeColor : paperColor;
      ctx.fill();
      ctx.strokeStyle = strokeColor;
      ctx.lineWidth = 2;
      ctx.stroke();
    });

    if (typeof getXTicks === "function") {
      const xTickList = getXTicks(series, plotW, min, max) || [];
      ctx.save();
      ctx.font = '10px "Cascadia Mono", Consolas, monospace';
      ctx.fillStyle = labelColor;
      ctx.strokeStyle = gridColor;
      ctx.textAlign = "center";
      ctx.textBaseline = "top";
      for (const tick of xTickList) {
        const x = pad.left + tick.x;
        if (x < pad.left + 12 || x > pad.left + plotW - 12) continue;
        ctx.beginPath();
        ctx.moveTo(Math.round(x) + 0.5, pad.top + plotH);
        ctx.lineTo(Math.round(x) + 0.5, pad.top + plotH + 4);
        ctx.stroke();
        ctx.fillText(String(tick.label), x, pad.top + plotH + 6);
      }
      ctx.restore();
    }

    if (activeIndex >= 0 && coords[activeIndex]) {
      const active = coords[activeIndex];
      ctx.save();
      ctx.beginPath();
      ctx.setLineDash([3, 4]);
      ctx.strokeStyle = readColor("--chart-guide", "rgba(238,240,246,.35)");
      ctx.lineWidth = 1;
      ctx.moveTo(active.x, pad.top);
      ctx.lineTo(active.x, pad.top + plotH);
      ctx.stroke();
      ctx.restore();
    }
  }

  function showPoint(index) {
    if (!geometry || !series.length) return;
    activeIndex = Math.max(0, Math.min(series.length - 1, index));
    draw();
    const point = series[activeIndex];
    const coord = geometry.coords[activeIndex];
    if (!point || !coord) return;

    tooltip.innerHTML = formatTooltip(point, activeIndex, series);
    tooltip.hidden = false;
    const tipW = tooltip.offsetWidth || 200;
    const tipH = tooltip.offsetHeight || 52;
    const left = Math.max(6, Math.min(wrap.clientWidth - tipW - 6, coord.x - tipW / 2));
    const preferredTop = coord.y - tipH - 12;
    const top = preferredTop < 6 ? Math.min(wrap.clientHeight - tipH - 6, coord.y + 14) : preferredTop;
    tooltip.style.left = `${left}px`;
    tooltip.style.top = `${Math.max(6, top)}px`;

    if (formatAriaLabel) {
      canvas.setAttribute("aria-label", formatAriaLabel(point, activeIndex, series));
    }
  }

  function hidePoint() {
    if (activeIndex < 0 && tooltip.hidden) return;
    activeIndex = -1;
    tooltip.hidden = true;
    canvas.setAttribute("aria-label", initialAriaLabel);
    draw();
  }

  function onPointer(event) {
    if (!geometry || !geometry.coords.length) return;
    const rect = canvas.getBoundingClientRect();
    const x = event.clientX - rect.left;
    let nearest = 0;
    let distance = Infinity;
    geometry.coords.forEach((p, idx) => {
      const d = Math.abs(p.x - x);
      if (d < distance) {
        nearest = idx;
        distance = d;
      }
    });
    showPoint(nearest);
  }

  function onKeyDown(event) {
    if (!["ArrowLeft", "ArrowRight", "Home", "End", "Escape"].includes(event.key)) return;
    event.preventDefault();
    if (event.key === "Escape") return hidePoint();
    if (!series.length) return;
    if (event.key === "Home") return showPoint(0);
    if (event.key === "End") return showPoint(series.length - 1);
    const start = activeIndex < 0 ? series.length - 1 : activeIndex;
    showPoint(start + (event.key === "ArrowRight" ? 1 : -1));
  }

  canvas.tabIndex = 0;
  canvas.setAttribute("role", "img");
  canvas.setAttribute("aria-label", initialAriaLabel);
  canvas.addEventListener("pointermove", onPointer);
  canvas.addEventListener("pointerdown", onPointer);
  canvas.addEventListener("pointerleave", hidePoint);
  canvas.addEventListener("blur", hidePoint);
  canvas.addEventListener("keydown", onKeyDown);

  const onThemeChange = () => {
    if (activeIndex >= 0) showPoint(activeIndex);
    else draw();
  };
  window.addEventListener("pcsr-theme-change", onThemeChange);

  const observer = new ResizeObserver(() => {
    if (activeIndex >= 0) showPoint(activeIndex);
    else draw();
  });
  observer.observe(wrap);
  draw();

  const cleanup = () => {
    observer.disconnect();
    window.removeEventListener("pcsr-theme-change", onThemeChange);
    canvas.removeEventListener("pointermove", onPointer);
    canvas.removeEventListener("pointerdown", onPointer);
    canvas.removeEventListener("pointerleave", hidePoint);
    canvas.removeEventListener("blur", hidePoint);
    canvas.removeEventListener("keydown", onKeyDown);
    tooltip.remove();
  };

  // 原地刷新曲线数据, 复用 canvas 与监听器, 不重建图表容器
  cleanup.update = (nextPoints, nextAriaLabel) => {
    if (!Array.isArray(nextPoints) || !nextPoints.length) return;
    rawPoints = nextPoints;
    if (nextAriaLabel) initialAriaLabel = nextAriaLabel;
    if (activeIndex >= 0) showPoint(activeIndex);
    else draw();
  };

  return cleanup;
}
