// 全局统一悬浮提示（彻底替代浏览器默认白底黑字 title 框）
//
// 用法：在元素上设置 data-tip="提示文本"（可选 data-tip-sub="副文案"）
// 兼容：若页面上意外残留原生 title 属性，悬停时自动收编为 data-tip 并移除 title

const GAP = 9;
const VIEWPORT_PAD = 10;

let tipEl = null;
let mainEl = null;
let subEl = null;
let activeTarget = null;
let rafId = 0;
let installed = false;

function ensureElement() {
  if (tipEl && tipEl.isConnected) return tipEl;
  tipEl = document.createElement("div");
  tipEl.id = "pcsr-tooltip";
  tipEl.className = "pcsr-tooltip";
  tipEl.setAttribute("role", "tooltip");
  tipEl.setAttribute("aria-hidden", "true");
  mainEl = document.createElement("div");
  mainEl.className = "pcsr-tooltip-main";
  subEl = document.createElement("div");
  subEl.className = "pcsr-tooltip-sub";
  tipEl.appendChild(mainEl);
  tipEl.appendChild(subEl);
  document.body.appendChild(tipEl);
  return tipEl;
}

function resolveTarget(node) {
  let el = node instanceof Element ? node : node?.parentElement || null;
  while (el && el !== document.body && el !== document.documentElement) {
    if (el.hasAttribute("data-tip")) {
      const text = (el.getAttribute("data-tip") || "").trim();
      if (text) return el;
    }
    if (el.hasAttribute("title")) {
      const nativeTitle = (el.getAttribute("title") || "").trim();
      el.removeAttribute("title");
      if (nativeTitle) {
        el.setAttribute("data-tip", nativeTitle);
        return el;
      }
    }
    el = el.parentElement;
  }
  return null;
}

function positionTooltip(target) {
  if (!tipEl || !target || !target.isConnected) return hide();
  const rect = target.getBoundingClientRect();
  if (rect.width === 0 && rect.height === 0) return hide();

  const tipW = tipEl.offsetWidth;
  const tipH = tipEl.offsetHeight;
  const vw = window.innerWidth;
  const vh = window.innerHeight;

  const anchorX = rect.left + rect.width / 2;
  let left = anchorX - tipW / 2;
  left = Math.max(VIEWPORT_PAD, Math.min(vw - tipW - VIEWPORT_PAD, left));

  let placement = "top";
  let top = rect.top - tipH - GAP;
  if (top < VIEWPORT_PAD) {
    const below = rect.bottom + GAP;
    if (below + tipH <= vh - VIEWPORT_PAD || rect.top < vh - rect.bottom) {
      placement = "bottom";
      top = Math.min(vh - tipH - VIEWPORT_PAD, below);
    } else {
      top = VIEWPORT_PAD;
    }
  }

  const arrowX = Math.max(12, Math.min(tipW - 12, anchorX - left));
  tipEl.dataset.placement = placement;
  tipEl.style.left = `${Math.round(left)}px`;
  tipEl.style.top = `${Math.round(top)}px`;
  tipEl.style.setProperty("--tip-arrow-x", `${Math.round(arrowX)}px`);
}

function show(target) {
  const text = (target.getAttribute("data-tip") || "").trim();
  if (!text) return hide();
  const sub = (target.getAttribute("data-tip-sub") || "").trim();

  ensureElement();
  activeTarget = target;
  mainEl.textContent = text;
  if (sub) {
    subEl.textContent = sub;
    subEl.hidden = false;
  } else {
    subEl.textContent = "";
    subEl.hidden = true;
  }

  tipEl.classList.add("is-visible");
  tipEl.setAttribute("aria-hidden", "false");
  positionTooltip(target);
}

export function hideTooltip() {
  hide();
}

function hide() {
  if (rafId) {
    cancelAnimationFrame(rafId);
    rafId = 0;
  }
  activeTarget = null;
  if (!tipEl) return;
  tipEl.classList.remove("is-visible");
  tipEl.setAttribute("aria-hidden", "true");
}

function schedulePosition() {
  if (!activeTarget || rafId) return;
  rafId = requestAnimationFrame(() => {
    rafId = 0;
    if (activeTarget) positionTooltip(activeTarget);
  });
}

let touchHideTimer = 0;
function scheduleTouchHide() {
  if (touchHideTimer) clearTimeout(touchHideTimer);
  touchHideTimer = setTimeout(hide, 3600);
}

export function mountTooltipSystem() {
  if (installed) return;
  installed = true;

  document.addEventListener("pointerover", (event) => {
    if (event.pointerType === "touch") return;
    const target = resolveTarget(event.target);
    if (!target) {
      if (activeTarget) hide();
      return;
    }
    if (target !== activeTarget) show(target);
  });

  document.addEventListener("pointerout", (event) => {
    if (!activeTarget) return;
    const next = event.relatedTarget ? resolveTarget(event.relatedTarget) : null;
    if (next === activeTarget) return;
    if (next) show(next);
    else hide();
  });

  // 触摸屏没有 hover: 轻点带 data-tip 的元素时短暂展示提示, 再点空白处关闭
  document.addEventListener("pointerdown", (event) => {
    if (event.pointerType === "touch") {
      const target = resolveTarget(event.target);
      if (target) {
        if (target === activeTarget) hide();
        else {
          show(target);
          scheduleTouchHide();
        }
        return;
      }
    }
    if (activeTarget) hide();
  });

  document.addEventListener("focusin", (event) => {
    if (touchHideTimer) {
      clearTimeout(touchHideTimer);
      touchHideTimer = 0;
    }
    const target = resolveTarget(event.target);
    if (target) show(target);
  });

  document.addEventListener("focusout", () => {
    if (activeTarget) hide();
  });

  document.addEventListener("keydown", (event) => {
    if (event.key === "Escape" && activeTarget) hide();
  });

  window.addEventListener("scroll", schedulePosition, { passive: true, capture: true });
  window.addEventListener("resize", schedulePosition, { passive: true });
  window.addEventListener("hashchange", hide);
  window.addEventListener("pcsr-lang-change", hide);
  window.addEventListener("pcsr-theme-change", () => {
    if (activeTarget) show(activeTarget);
  });
  // data-tip 被业务或 i18n 异步改写时，同步刷新当前已显示的浮层
  const attrObserver = new MutationObserver((records) => {
    for (const rec of records) {
      if (activeTarget && rec.target === activeTarget && (rec.attributeName === "data-tip" || rec.attributeName === "data-tip-sub")) {
        show(activeTarget);
      }
    }
  });
  attrObserver.observe(document.body, { subtree: true, attributeFilter: ["data-tip", "data-tip-sub"] });
}
