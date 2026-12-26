// 登机牌撕口定位同步: 将卡片内直属 .perforation 的精确纵向偏移写入 --perf-y
// 配合 CSS mask 在卡片本体真实镂空左右半圆缺口, 无需遮挡色块, 不透色也不受主题/渐变影响

export function mountPerforations(root) {
  if (!root || typeof MutationObserver === "undefined") return () => {};
  let queued = false;
  const knownCards = new Set();

  const syncCard = (card) => {
    if (!card || !card.querySelector) return;
    const perf = card.querySelector(":scope > .perforation");
    if (!perf) return;
    // 卡片需建立定位上下文, 保证 offsetTop 相对卡片自身而非外层祖先
    const pos = getComputedStyle(card).position;
    if (pos === "static") card.style.position = "relative";
    // 自带 overflow:hidden 保证普通子元素圆角裁切, 挖孔完全由 mask 实现
    card.setAttribute("data-perforated", "");
    knownCards.add(card);
    // border-top 为 2px, 取其中心线 (offsetTop + 1px) 与圆心对齐
    const y = Math.round((perf.offsetTop || 0) + 1);
    if (y > 0 && card.style.getPropertyValue("--perf-y") !== `${y}px`) {
      card.style.setProperty("--perf-y", `${y}px`);
    }
  };

  const syncAll = () => {
    queued = false;
    // 找出所有直接包含 .perforation 子元素的容器, 不限制卡片类名
    root.querySelectorAll(".perforation").forEach((perf) => {
      if (perf.parentElement && (root === document || root.contains(perf.parentElement))) {
        syncCard(perf.parentElement);
      }
    });
    if (resizeObserver) {
      resizeObserver.disconnect();
      resizeObserver.observe(root);
      knownCards.forEach((card) => resizeObserver.observe(card));
    }
  };

  const schedule = () => {
    if (queued) return;
    queued = true;
    requestAnimationFrame(syncAll);
  };

  const observer = new MutationObserver(schedule);
  observer.observe(root, {
    childList: true,
    subtree: true,
    attributes: true,
    attributeFilter: ["class", "hidden"]
  });

  const resizeObserver = typeof ResizeObserver !== "undefined" ? new ResizeObserver(schedule) : null;
  if (resizeObserver) resizeObserver.observe(root);

  window.addEventListener("resize", schedule, { passive: true });
  if (document.fonts?.ready) document.fonts.ready.then(schedule).catch(() => {});

  syncAll();
  requestAnimationFrame(syncAll);

  return () => {
    observer.disconnect();
    if (resizeObserver) resizeObserver.disconnect();
    window.removeEventListener("resize", schedule);
    knownCards.forEach((card) => card.removeAttribute("data-perforated"));
    knownCards.clear();
  };
}
