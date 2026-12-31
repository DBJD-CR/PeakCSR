import { icon } from "../../core/dom.js";

export const LB_PAGE_SIZES = [20, 50, 100];
export const LB_DEFAULT_LIMIT = 20;

export function normalizeLbQuery(params) {
  const rawLimit = Number(params.get("limit"));
  const limit = LB_PAGE_SIZES.includes(rawLimit) ? rawLimit : LB_DEFAULT_LIMIT;
  const rawOffset = Number(params.get("offset"));
  const offset = Number.isFinite(rawOffset) && rawOffset > 0 ? Math.floor(rawOffset / limit) * limit : 0;
  return { offset, limit };
}

export function lbRouteParams(offset, limit) {
  const query = {};
  if (offset > 0) query.offset = offset;
  if (limit !== LB_DEFAULT_LIMIT) query.limit = limit;
  return query;
}

// 生成带省略号的页码序列: 始终保留首尾页与当前页附近窗口
export function buildPageItems(page, pageCount) {
  if (pageCount <= 1) return pageCount === 1 ? [1] : [];
  if (pageCount <= 7) return Array.from({ length: pageCount }, (_, i) => i + 1);
  const pages = new Set([1, pageCount, page - 1, page, page + 1]);
  if (page <= 3) [2, 3, 4].forEach((p) => pages.add(p));
  if (page >= pageCount - 2) [pageCount - 3, pageCount - 2, pageCount - 1].forEach((p) => pages.add(p));
  const sorted = Array.from(pages).filter((p) => p >= 1 && p <= pageCount).sort((a, b) => a - b);
  const items = [];
  let prev = 0;
  for (const p of sorted) {
    if (prev && p - prev > 1) items.push(`ellipsis-${prev}`);
    items.push(p);
    prev = p;
  }
  return items;
}

export function clampPage(page, pageCount) {
  const n = Number(page);
  if (!Number.isFinite(n)) return 1;
  return Math.min(Math.max(1, Math.floor(n)), Math.max(1, pageCount));
}

function renderPageButtons(page, pageCount, limit) {
  return buildPageItems(page, pageCount).map((item) => {
    if (typeof item === "string") return `<span class="lb-page-ellipsis" aria-hidden="true">…</span>`;
    const current = item === page;
    return `<button type="button" class="lb-page-btn${current ? " is-current" : ""}" data-lb-offset="${(item - 1) * limit}"${current ? ' aria-current="page"' : ""} aria-label="第 ${item} 页">${item}</button>`;
  }).join("");
}

export function renderLbToolbar(offset, limit, total) {
  const pageCount = Math.max(1, Math.ceil(total / limit));
  const page = Math.min(Math.floor(offset / limit) + 1, pageCount);
  return `<div class="lb-toolbar notice-sheet" data-lb-controls>
    <div class="lb-size-group" role="group" aria-label="每页显示人数">
      <span class="lb-size-label">每页</span>
      ${LB_PAGE_SIZES.map((size) => `<button type="button" class="lb-size-btn${size === limit ? " is-active" : ""}" data-lb-size="${size}" aria-pressed="${size === limit}">${size}</button>`).join("")}
      <span class="lb-size-label">人</span>
    </div>
    <div class="lb-toolbar-right">
      <span class="lb-page-summary">第 <strong>${page}</strong> / ${pageCount} 页</span>
      <form class="lb-jump-form" data-lb-jump="page" novalidate>
        <label class="sr-only" for="lb-jump-page">跳转到指定页</label>
        <input id="lb-jump-page" type="number" inputmode="numeric" min="1" max="${pageCount}" placeholder="页码" required aria-describedby="lb-jump-page-error" data-lb-input="page">
        <button type="submit" class="button button-secondary button-compact">跳页</button>
        <p class="lb-jump-error field-error" id="lb-jump-page-error" role="alert" hidden></p>
      </form>
      <form class="lb-jump-form" data-lb-jump="rank" novalidate>
        <label class="sr-only" for="lb-jump-rank">跳转到指定名次</label>
        <input id="lb-jump-rank" type="number" inputmode="numeric" min="1" max="${Math.max(1, total)}" placeholder="名次" required aria-describedby="lb-jump-rank-error" data-lb-input="rank">
        <button type="submit" class="button button-secondary button-compact">找名次</button>
        <p class="lb-jump-error field-error" id="lb-jump-rank-error" role="alert" hidden></p>
      </form>
    </div>
  </div>`;
}

export function renderLbBottomPager(offset, limit, total, count) {
  if (total <= 0) return "";
  const pageCount = Math.ceil(total / limit);
  const page = Math.min(Math.floor(offset / limit) + 1, pageCount);
  const from = total ? offset + 1 : 0;
  const to = Math.min(total, offset + count);
  return `<nav class="pager lb-bottom-pager" aria-label="排行榜分页" data-lb-controls>
    <button class="button button-secondary" type="button" data-lb-offset="0" ${page <= 1 ? "disabled" : ""} aria-label="第一页">首页</button>
    <button class="button button-secondary" type="button" data-lb-offset="${Math.max(0, offset - limit)}" ${page <= 1 ? "disabled" : ""}>${icon("back")} 上一页</button>
    <div class="lb-page-numbers">${renderPageButtons(page, pageCount, limit)}</div>
    <button class="button button-secondary" type="button" data-lb-offset="${offset + limit}" ${page >= pageCount ? "disabled" : ""}>下一页 ${icon("arrow")}</button>
    <button class="button button-secondary lb-last-btn" type="button" data-lb-offset="${(pageCount - 1) * limit}" ${page >= pageCount ? "disabled" : ""}>末页</button>
    <span class="lb-range-text">${from}–${to} / ${total} 人</span>
  </nav>`;
}
