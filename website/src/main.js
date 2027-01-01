import { api } from "./core/api.js";
import { mountThemeToggle } from "./core/theme.js";
import { mountI18n, currentLangValue, translateString } from "./core/i18n.js";
import { mountPerforations } from "./core/perforation.js";
import { mountTooltipSystem } from "./core/tooltip.js";
import { mountGradeStars } from "./core/grade.js";
import { parseRoute, replaceRouteQuery, startRouter } from "./core/router.js";
import { emptyState, esc, icon, reconcileKeyedList, setSlotHtml, stripEnterClasses } from "./core/dom.js";
import { clockHM, fullTime, integer, winRate } from "./core/format.js";
import { displayName, TRACKABLE_BIOMES } from "./core/game.js";
import { hero, statsGrid, summitPreview, formatLegend } from "./domains/stats/view.js";
import { podium, rankBoard, tierLegend } from "./domains/ranking/view.js";
import { clampPage, lbRouteParams, normalizeLbQuery, renderLbBottomPager, renderLbToolbar } from "./domains/ranking/pager.js";
import { buildPublicMetaMap, matchesSummaryStrip, matchCard, matchFeed } from "./domains/match/view.js";
import { bindMatchFeed } from "./domains/match/detail.js";
import { searchPanel, searchResults } from "./domains/player/search.js";
import {
  buildHistoryMetaMap, filterHistory, historyCard, historyFilters, modeGrid, normalizeHistoryFilter,
  preferencePanel, profileHero, accountStatusPanel, toggleHistoryFilter, DEFAULT_HISTORY_FILTER
} from "./domains/player/profile.js";
import { mountEloChart } from "./domains/player/chart.js";
import {
  patchPresenceCard, patchPresenceTrend, presenceCard, presenceTrend, mountPresenceChart, mergeCurrentPoint
} from "./domains/presence/view.js";
import { createLiveMatchStream } from "./domains/presence/live-stream.js";
import { destroyLiveCurves, formatLiveClock, patchLiveSection, setLiveSplitMode } from "./domains/presence/live-view.js";
import { ensureItemAtlas } from "./core/items.js";
import { SR_KINDS, speedrunBoard, speedrunGrid, speedrunHero, speedrunToolbar } from "./domains/speedrun/view.js";
import { rulesPage } from "./domains/rules/view.js";
import { downloadPage, changelogPage, loadReleaseData, loadMirrorStatus, loadTrafficStatus, bindReleasePage } from "./domains/release/view.js";

const app = document.getElementById("app");
const tabs = document.getElementById("tabs");
const footStats = document.getElementById("foot-stats");
const footRefresh = document.getElementById("foot-refresh");
const SR_LIMIT = 20;
const PRESENCE_POLL_MS = 30000;
const VALID_BIOME_INDICES = new Set(TRACKABLE_BIOMES.map((b) => b.index));
const VALID_MATCH_FILTERS = new Set(["all", "standard", "hardcore", "sprint", "pure"]);
const VALID_HISTORY_FILTERS = new Set(["all", "win", "loss", "void", "win,loss", "win,void", "loss,void", "win,loss,void"]);

let renderVersion = 0;
let pageController = null;
let cleanup = () => {};
let hasNavigated = false;

const srState = { kind: "allpeak", playstyle: 0, view: "best", biome: 0, offset: 0, cache: null };
const matchesState = { filter: "all", query: "", highlightKey: "", cache: null };
let profileState = null;

function setActive(routeName) {
  document.body.dataset.page = routeName || "not-found";
  const navKey = routeName === "changelog" ? "release" : routeName;
  tabs.querySelectorAll("a").forEach((link) => {
    const active = link.dataset.route === navKey;
    link.classList.toggle("active", active);
    if (active) {
      link.setAttribute("aria-current", "page");
      if (typeof link.scrollIntoView === "function" && window.innerWidth <= 700) {
        link.scrollIntoView({ inline: "nearest", block: "nearest" });
      }
    } else {
      link.removeAttribute("aria-current");
    }
  });
}

function beginPage(routeName, title, { scrollTop = true } = {}) {
  if (pageController) pageController.abort();
  pageController = new AbortController();
  cleanup();
  cleanup = () => {};
  const version = ++renderVersion;
  setActive(routeName);
  document.title = currentLangValue() === "en" ? `${translateString(title)} | PeakCSR Ladder` : `${title}｜PeakCSR 天梯`;
  if (scrollTop) window.scrollTo({ top: 0, behavior: "auto" });
  return { version, signal: pageController.signal };
}

function loadingPage(rows = 3) {
  app.innerHTML = `<div class="page-loading" role="status" aria-busy="true" aria-label="正在读取云端数据"><div class="skeleton skeleton-hero"></div><div class="skeleton-grid">${Array.from({ length: rows }, () => '<div class="skeleton"></div>').join("")}</div></div>`;
}

function setRefreshed(timestamp) {
  const value = Number(timestamp);
  footRefresh.textContent = value ? `数据更新于 ${fullTime(value)}` : `页面读取于 ${clockHM(Date.now())}`;
}

function isStale(version) {
  return version !== renderVersion;
}

function isAbortError(error) {
  return error?.name === "AbortError";
}

function showError(error) {
  app.innerHTML = `<div class="page-masthead"><div><div class="eyebrow">CONNECTION LOST</div><h1>山路暂时起雾了</h1><p>别急，大本营的灯火还亮着，等雾气散一点再试一次。</p></div></div>
    <section class="error-state" role="alert"><h3>这一页没有加载成功</h3><p>${esc(error?.message || "请稍后重试")}</p><button class="button button-primary" id="retry-page" type="button">${icon("retry")} 重新连接</button></section>`;
  document.getElementById("retry-page").addEventListener("click", route);
}

// ===== 首页 =====
async function renderHome() {
  const { version, signal } = beginPage("home", "总览");
  loadingPage();
  try {
    const [stats, recent, leaders, presence] = await Promise.all([
      api("/stats", { signal }),
      api("/matches/recent?limit=5", { signal }),
      api("/leaderboard?limit=3&offset=0", { signal }),
      api("/presence/summary", { signal }).catch(() => ({ online: 0, lobby: 0, waiting: 0, active: 0, spectating: 0, empty: true, byFormat: [], ascents: [] }))
    ]);
    if (isStale(version)) return;
    const matches = Array.isArray(recent.matches) ? recent.matches : [];
    const entries = Array.isArray(leaders.entries) ? leaders.entries : [];
    app.innerHTML = `${hero(stats, entries[0], presence)}${statsGrid(stats)}
      <div class="home-grid">
        <section class="home-feed notice-sheet enter" aria-labelledby="recent-title">
          <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">LATEST FIELD REPORTS</div><h2 id="recent-title">最新战报</h2></div><a class="text-link" href="#/matches">全部战报 ${icon("arrow")}</a></div></div>
          <div class="perforation" aria-hidden="true"></div>
          <div id="home-matches-slot">${matches.length ? matchFeed(matches) : emptyState("山顶还很安静", "还没有对局——去游戏里开一局，成为第一份战报吧。", '<a class="button button-secondary" href="#/leaderboard">先看看冲线榜</a>')}</div>
        </section>
        ${summitPreview(entries)}
      </div>${formatLegend()}`;
    if (matches.length) bindMatchFeed(document.getElementById("home-matches-slot"), buildPublicMetaMap(matches));
    footStats.textContent = `PCSR 注册玩家 ${integer(stats.totalPlayers)} · 累计对局 ${integer(stats.totalMatches)} · 24 小时 ${integer(stats.matchesLast24h)} 场`;
    setRefreshed(stats.refreshedAt);
  } catch (error) {
    if (!isStale(version) && !isAbortError(error)) showError(error);
  }
}

// ===== 冲线榜 =====
function renderLeaderboardContent(entries, offset, total, limit) {
  const leaders = offset === 0 ? entries.slice(0, 3) : [];
  const remaining = offset === 0 ? entries.slice(3) : entries;
  const showPager = total > limit;
  return `${total > 0 ? renderLbToolbar(offset, limit, total) : ""}
    <div class="lb-board-body">${entries.length ? `${podium(leaders)}${remaining.length ? rankBoard(remaining, offset + leaders.length) : ""}` : emptyState("冲线榜还在等第一位攀登者", "第一场对局结算之后，这里就会亮起第一个名字。", '<a class="button button-primary" href="#/rules">了解 PCSR 规则</a>')}</div>
    ${showPager ? renderLbBottomPager(offset, limit, total, entries.length) : ""}`;
}

async function renderLeaderboard(params = new URLSearchParams()) {
  const initialQuery = normalizeLbQuery(params);
  let currentOffset = initialQuery.offset;
  let currentLimit = initialQuery.limit;
  const { version, signal } = beginPage("leaderboard", "冲线榜");
  loadingPage(4);
  let pageSeq = 0;
  let listController = null;

  async function fetchPage(targetOffset, targetLimit, { scrollBoard = true } = {}) {
    if (isStale(version)) return;
    const seq = ++pageSeq;
    if (listController) listController.abort();
    listController = new AbortController();
    const reqController = listController;
    const onOuterAbort = () => reqController.abort();
    signal.addEventListener("abort", onOuterAbort, { once: true });

    let content = document.getElementById("lb-content");
    if (!content) return;
    content.classList.add("is-loading");
    content.setAttribute("aria-busy", "true");

    try {
      let data = await api(`/leaderboard?limit=${targetLimit}&offset=${targetOffset}`, { signal: listController.signal });
      if (isStale(version) || seq !== pageSeq) return;
      let total = integer(data.total);
      const pageCount = Math.max(1, Math.ceil(total / targetLimit));
      // 数据变少导致页码越界时自动回收到最后一页
      const lastOffset = (pageCount - 1) * targetLimit;
      if (targetOffset > lastOffset) {
        targetOffset = lastOffset;
        data = await api(`/leaderboard?limit=${targetLimit}&offset=${targetOffset}`, { signal: listController.signal });
        if (isStale(version) || seq !== pageSeq) return;
        total = integer(data.total);
      }

      currentOffset = Math.max(0, integer(data.offset, targetOffset));
      currentLimit = targetLimit;
      replaceRouteQuery("/leaderboard", lbRouteParams(currentOffset, currentLimit));
      const entries = Array.isArray(data.entries) ? data.entries : [];
      const totalEl = document.getElementById("lb-total");
      if (totalEl) totalEl.textContent = String(total);
      content = document.getElementById("lb-content");
      if (content) {
        content.innerHTML = renderLeaderboardContent(entries, currentOffset, total, currentLimit);
        content.classList.remove("is-loading");
        content.removeAttribute("aria-busy");
      }
      footStats.textContent = `冲线榜共 ${total} 名攀登者 · 当前第 ${Math.floor(currentOffset / currentLimit) + 1} 页`;
      setRefreshed(data.refreshedAt);
      if (scrollBoard && content) {
        const top = content.getBoundingClientRect().top + window.scrollY - 92;
        if (window.scrollY > top) window.scrollTo({ top: Math.max(0, top), behavior: "smooth" });
      }
    } catch (error) {
      if (!isStale(version) && seq === pageSeq && !isAbortError(error)) showError(error);
    } finally {
      signal.removeEventListener("abort", onOuterAbort);
      const el = document.getElementById("lb-content");
      if (el && seq === pageSeq) {
        el.classList.remove("is-loading");
        el.removeAttribute("aria-busy");
      }
      // 列表请求随外层 signal 中止
    }
  }

  try {
    const data = await api(`/leaderboard?limit=${currentLimit}&offset=${currentOffset}`, { signal });
    if (isStale(version)) return;
    const entries = Array.isArray(data.entries) ? data.entries : [];
    const total = integer(data.total);
    const pageCount = Math.max(1, Math.ceil(total / currentLimit));
    const lastOffset = (pageCount - 1) * currentLimit;
    if (currentOffset > lastOffset) {
      currentOffset = lastOffset;
      replaceRouteQuery("/leaderboard", lbRouteParams(currentOffset, currentLimit));
      return renderLeaderboard(new URLSearchParams(lbRouteParams(currentOffset, currentLimit)));
    }
    currentOffset = integer(data.offset, currentOffset);
    app.innerHTML = `<div class="page-masthead enter"><div><div class="eyebrow">THE SUMMIT BOARD</div><h1>冲线榜</h1>
      <p>从大本营到山顶，每一分都有来路。这里记录着全服攀登者的实时高度与交手战绩。</p>${tierLegend()}</div>
      <div class="page-total"><strong id="lb-total">${total}</strong><span>名攀登者</span></div></div>
      <div id="lb-content">${renderLeaderboardContent(entries, currentOffset, total, currentLimit)}</div>`;

    // 事件委托: 顶部/底部所有翻页、每页条数与跳页表单共用一套逻辑
    const content = document.getElementById("lb-content");
    content.addEventListener("click", (event) => {
      const target = event.target instanceof Element ? event.target : null;
      if (!target) return;
      const sizeBtn = target.closest("[data-lb-size]");
      if (sizeBtn) {
        const nextLimit = Number(sizeBtn.dataset.lbSize);
        if (nextLimit && nextLimit !== currentLimit) {
          // 保持当前浏览位置尽量落在原附近名次
          const anchorRank = currentOffset + 1;
          const nextOffset = Math.max(0, Math.floor((anchorRank - 1) / nextLimit) * nextLimit);
          fetchPage(nextOffset, nextLimit);
        }
        return;
      }
      const offsetBtn = target.closest("[data-lb-offset]");
      if (offsetBtn && !offsetBtn.disabled) {
        const nextOffset = Math.max(0, Number(offsetBtn.dataset.lbOffset) || 0);
        if (nextOffset !== currentOffset) fetchPage(nextOffset, currentLimit);
      }
    });

    const clearJumpError = (form, input) => {
      const errEl = form.querySelector(".lb-jump-error");
      if (errEl) errEl.hidden = true;
      if (input) input.removeAttribute("aria-invalid");
    };

    content.addEventListener("input", (event) => {
      const form = event.target instanceof Element ? event.target.closest("[data-lb-jump]") : null;
      if (form) clearJumpError(form, form.querySelector("input"));
    });

    content.addEventListener("submit", (event) => {
      const form = event.target instanceof Element ? event.target.closest("[data-lb-jump]") : null;
      if (!form) return;
      event.preventDefault();
      const kind = form.dataset.lbJump;
      const input = form.querySelector("input");
      const errEl = form.querySelector(".lb-jump-error");
      const raw = String(input?.value || "").trim();
      const value = Number(raw);
      const total = Math.max(1, integer(document.getElementById("lb-total")?.textContent, 0));
      const pageCount = Math.max(1, Math.ceil(total / currentLimit));
      const maxAllowed = kind === "page" ? pageCount : total;
      if (!input || !raw || !Number.isFinite(value) || value < 1 || value > maxAllowed) {
        if (errEl) {
          errEl.textContent = kind === "page" ? `请输入 1–${pageCount} 之间的页码` : `请输入 1–${total} 之间的名次`;
          errEl.hidden = false;
        }
        input?.setAttribute("aria-invalid", "true");
        input?.focus();
        return;
      }
      clearJumpError(form, input);
      if (kind === "page") {
        const page = clampPage(value, pageCount);
        fetchPage((page - 1) * currentLimit, currentLimit);
      } else {
        const rank = Math.min(Math.max(1, Math.floor(value)), total);
        fetchPage(Math.floor((rank - 1) / currentLimit) * currentLimit, currentLimit);
      }
      input.value = "";
      input.blur();
    });

    footStats.textContent = `冲线榜共 ${total} 名攀登者`;
    setRefreshed(data.refreshedAt);
  } catch (error) {
    if (!isStale(version) && !isAbortError(error)) showError(error);
  }
}

// ===== 全服速通榜 =====
function srKindInfo(key) {
  return SR_KINDS.find((item) => item.key === key) || SR_KINDS[0];
}

function hydrateSrState(params) {
  const kindParam = params.get("kind");
  srState.kind = SR_KINDS.some((item) => item.key === kindParam) ? kindParam : "allpeak";
  srState.playstyle = params.get("playstyle") === "1" ? 1 : 0;
  // BPT 只有最佳视图语义
  srState.view = params.get("view") === "avg" && srState.kind !== "bpt" ? "avg" : "best";
  const biomeParam = Number(params.get("biome"));
  srState.biome = VALID_BIOME_INDICES.has(biomeParam) ? biomeParam : 0;
  const offsetParam = Number(params.get("offset"));
  srState.offset = Number.isFinite(offsetParam) && offsetParam >= 0 ? Math.floor(offsetParam / SR_LIMIT) * SR_LIMIT : 0;
}

function syncSrQuery() {
  const info = srKindInfo(srState.kind);
  const query = {};
  if (srState.kind !== "allpeak") query.kind = srState.kind;
  if (srState.playstyle === 1) query.playstyle = 1;
  if (srState.view === "avg" && srState.kind !== "bpt") query.view = "avg";
  if (info.hasGrid && srState.biome !== 0) query.biome = srState.biome;
  if (srState.offset > 0) query.offset = srState.offset;
  replaceRouteQuery("/speedrun", query);
}

function renderSpeedrunContent(data, info) {
  const entries = Array.isArray(data.entries) ? data.entries : [];
  const overview = Array.isArray(data.overview) ? data.overview : [];
  const total = integer(data.total);
  const hasGrid = Boolean(info.hasGrid);
  return `${hasGrid ? speedrunGrid(overview, srState.biome, srState.playstyle, srState.view, data.refreshedAt) : ""}
    ${speedrunBoard(entries, srState.kind, srState.playstyle, srState.view, srState.offset, total, data.refreshedAt, hasGrid ? srState.biome : null)}
    ${total > SR_LIMIT ? `<nav class="pager" aria-label="速通榜分页"><button class="button button-secondary" id="sr-prev" type="button" ${srState.offset <= 0 ? "disabled" : ""}>${icon("back")} 上一页</button><span>${srState.offset + 1}–${Math.min(total, srState.offset + entries.length)} / ${total}</span><button class="button button-secondary" id="sr-next" type="button" ${srState.offset + SR_LIMIT >= total ? "disabled" : ""}>下一页 ${icon("arrow")}</button></nav>` : ""}`;
}

async function renderSpeedrun(params = new URLSearchParams()) {
  hydrateSrState(params);
  if (srState.kind === "bpt") srState.view = "best";
  const { version, signal } = beginPage("speedrun", "全服速通榜");
  loadingPage(4);
  const info = srKindInfo(srState.kind);
  const subKey = info.hasGrid ? srState.biome : info.subKey;
  try {
    const data = await api(`/pbs/board?kind=${info.wire}&subKey=${subKey}&playstyle=${srState.playstyle}&view=${srState.view}&limit=${SR_LIMIT}&offset=${srState.offset}`, { signal });
    if (isStale(version)) return;
    srState.cache = data;
    app.innerHTML = `${speedrunHero()}
      <div id="sr-toolbar-slot">${speedrunToolbar(srState.kind, srState.playstyle, srState.view)}</div>
      <div id="sr-content">${renderSpeedrunContent(data, info)}</div>`;
    mountGradeStars(app);
    bindSpeedrunToolbar(version);
    bindSpeedrunContent(version);
    footStats.textContent = `全服速通榜 · ${info.name} · ${srState.view === "avg" ? "平均" : "最佳"} · 共 ${integer(data.total)} 位玩家`;
    setRefreshed(data.refreshedAt);
  } catch (error) {
    if (!isStale(version) && !isAbortError(error)) showError(error);
  }
}

let srFetchSeq = 0;

async function refreshSpeedrunContent(version, { scrollToBoard = false } = {}) {
  const content = document.getElementById("sr-content");
  if (!content || isStale(version)) return;
  syncSrQuery();
  const info = srKindInfo(srState.kind);
  const subKey = info.hasGrid ? srState.biome : info.subKey;
  const seq = ++srFetchSeq;
  content.classList.add("is-loading");
  content.setAttribute("aria-busy", "true");
  try {
    const data = await api(`/pbs/board?kind=${info.wire}&subKey=${subKey}&playstyle=${srState.playstyle}&view=${srState.view}&limit=${SR_LIMIT}&offset=${srState.offset}`, { signal: pageController?.signal });
    if (isStale(version) || seq !== srFetchSeq) return;
    srState.cache = data;
    content.innerHTML = renderSpeedrunContent(data, info);
    mountGradeStars(content);
    bindSpeedrunContent(version);
    footStats.textContent = `全服速通榜 · ${info.name} · ${srState.view === "avg" ? "平均" : "最佳"} · 共 ${integer(data.total)} 位玩家`;
    setRefreshed(data.refreshedAt);
    if (scrollToBoard) {
      const board = content.querySelector(".sr-board") || content;
      const top = board.getBoundingClientRect().top + window.scrollY - 96;
      if (window.scrollY > top) window.scrollTo({ top: Math.max(0, top), behavior: "smooth" });
    }
  } catch (error) {
    if (!isStale(version) && seq === srFetchSeq && !isAbortError(error)) showError(error);
  } finally {
    if (seq === srFetchSeq) {
      content.classList.remove("is-loading");
      content.removeAttribute("aria-busy");
    }
  }
}

function updateToolbarSelection() {
  app.querySelectorAll("[data-sr-kind]").forEach((btn) => {
    const selected = btn.dataset.srKind === srState.kind;
    btn.classList.toggle("selected", selected);
    btn.setAttribute("aria-pressed", String(selected));
  });
  app.querySelectorAll("[data-sr-playstyle]").forEach((btn) => {
    const selected = Number(btn.dataset.srPlaystyle) === srState.playstyle;
    btn.classList.toggle("selected", selected);
    btn.setAttribute("aria-pressed", String(selected));
  });
  app.querySelectorAll("[data-sr-view]").forEach((btn) => {
    const selected = btn.dataset.srView === srState.view;
    btn.classList.toggle("selected", selected);
    btn.setAttribute("aria-pressed", String(selected));
  });
}

function rebuildSpeedrunToolbar(version) {
  const slot = document.getElementById("sr-toolbar-slot");
  if (!slot || isStale(version)) return;
  slot.innerHTML = speedrunToolbar(srState.kind, srState.playstyle, srState.view);
  mountGradeStars(slot);
  bindSpeedrunToolbar(version);
}

function bindSpeedrunToolbar(version) {
  app.querySelectorAll("[data-sr-kind]").forEach((button) => {
    button.addEventListener("click", () => {
      const next = button.dataset.srKind;
      if (next === srState.kind) return;
      srState.kind = next;
      if (srState.kind === "bpt" && srState.view !== "best") srState.view = "best";
      rebuildSpeedrunToolbar(version);
      srState.offset = 0;
      refreshSpeedrunContent(version);
    });
  });
  app.querySelectorAll("[data-sr-playstyle]").forEach((button) => {
    button.addEventListener("click", () => {
      const next = Number(button.dataset.srPlaystyle) === 1 ? 1 : 0;
      if (next === srState.playstyle) return;
      srState.playstyle = next;
      srState.offset = 0;
      updateToolbarSelection();
      refreshSpeedrunContent(version);
    });
  });
  app.querySelectorAll("[data-sr-view]").forEach((button) => {
    button.addEventListener("click", () => {
      if (srState.kind === "bpt") return;
      const next = button.dataset.srView === "avg" ? "avg" : "best";
      if (next === srState.view) return;
      srState.view = next;
      srState.offset = 0;
      updateToolbarSelection();
      refreshSpeedrunContent(version);
    });
  });
}

function bindSpeedrunContent(version) {
  app.querySelectorAll("[data-sr-biome]").forEach((button) => {
    button.addEventListener("click", () => {
      const next = Number(button.dataset.srBiome);
      if (!Number.isFinite(next) || next === srState.biome) return;
      srState.biome = next;
      srState.offset = 0;
      app.querySelectorAll("[data-sr-biome]").forEach((cell) => {
        const selected = Number(cell.dataset.srBiome) === next;
        cell.classList.toggle("selected", selected);
        cell.setAttribute("aria-pressed", String(selected));
      });
      refreshSpeedrunContent(version);
    });
  });
  const previous = document.getElementById("sr-prev");
  const next = document.getElementById("sr-next");
  if (previous) previous.addEventListener("click", () => {
    srState.offset = Math.max(0, srState.offset - SR_LIMIT);
    refreshSpeedrunContent(version, { scrollToBoard: true });
  });
  if (next) next.addEventListener("click", () => {
    srState.offset += SR_LIMIT;
    refreshSpeedrunContent(version, { scrollToBoard: true });
  });
}

// ===== 最近对局战报 =====
function matchesFilterBar(active, matches) {
  const list = Array.isArray(matches) ? matches : [];
  const items = [
    { key: "all", label: "全部", count: list.length },
    { key: "standard", label: "全山标准", count: list.filter((m) => Number(m.format) === 0).length },
    { key: "hardcore", label: "高难天阶", count: list.filter((m) => Number(m.format) === 1).length },
    { key: "sprint", label: "单群系冲刺", count: list.filter((m) => Number(m.format) === 2).length },
    { key: "pure", label: "纯体术", count: list.filter((m) => Number(m.playstyle) === 1).length }
  ];
  return `<div class="pill-group" role="group" aria-label="战报筛选">${items.map((item) => `<button type="button" class="pill${item.key === active ? " selected" : ""}" aria-pressed="${item.key === active}" data-match-filter="${item.key}">${esc(item.label)} <small class="pill-count">${item.count}</small></button>`).join("")}</div>`;
}

function filterMatches(matches, filter, query = "") {
  let list = Array.isArray(matches) ? matches : [];
  if (filter === "standard") list = list.filter((m) => Number(m.format) === 0);
  else if (filter === "hardcore") list = list.filter((m) => Number(m.format) === 1);
  else if (filter === "sprint") list = list.filter((m) => Number(m.format) === 2);
  else if (filter === "pure") list = list.filter((m) => Number(m.playstyle) === 1);

  const kw = String(query || "").trim().toLowerCase();
  if (kw) {
    list = list.filter((m) => {
      const hay = `${m.winnerName || ""} ${m.loserName || ""} ${m.inviteCode || ""} ${m.seed || ""}`.toLowerCase();
      return hay.includes(kw);
    });
  }
  return list;
}

function renderMatchesBody(matches, visible, highlightKey, filter = "all") {
  if (!matches.length) {
    return emptyState("山顶还很安静", "还没有对局——去游戏里开一局吧。", '<a class="button button-primary" href="#/leaderboard">查看冲线榜</a>');
  }
  if (!visible.length) {
    return `<section class="matches-board notice-sheet" aria-label="对局战报">${emptyState("这个筛选条件下没有战报", "换个筛选或清空关键词试试。", '<a class="button button-secondary" href="#/leaderboard">查看冲线榜</a>')}</section>`;
  }

  // 默认与纯体术视图：等宽双栏（左：全山标准 + 高难天阶，右：单群系冲刺）
  const useSplitView = filter === "all" || filter === "pure";
  if (!useSplitView) {
    return `<section class="matches-board notice-sheet" aria-label="对局战报">${matchFeed(visible, { highlightKey })}</section>`;
  }

  const fullList = visible.filter((m) => Number(m.format) !== 2);
  const sprintList = visible.filter((m) => Number(m.format) === 2);

  return `<div class="matches-split-grid">
    <section class="matches-col notice-sheet" aria-labelledby="matches-col-full">
      <div class="matches-col-head">
        <div class="matches-col-title">
          <h2 id="matches-col-full">全山标准 · 高难天阶</h2>
        </div>
        <span class="matches-col-count mono">${fullList.length} 场</span>
      </div>
      <div class="perforation" aria-hidden="true"></div>
      ${fullList.length
        ? matchFeed(fullList, { highlightKey })
        : `<div class="matches-col-empty">暂无全山或高难天阶战报</div>`}
    </section>
    <section class="matches-col notice-sheet" aria-labelledby="matches-col-sprint">
      <div class="matches-col-head">
        <div class="matches-col-title">
          <h2 id="matches-col-sprint">单群系冲刺</h2>
        </div>
        <span class="matches-col-count mono">${sprintList.length} 场</span>
      </div>
      <div class="perforation" aria-hidden="true"></div>
      ${sprintList.length
        ? matchFeed(sprintList, { highlightKey })
        : `<div class="matches-col-empty">暂无单群系冲刺战报</div>`}
    </section>
  </div>`;
}

function syncMatchesQuery() {
  const query = {};
  if (matchesState.filter !== "all") query.filter = matchesState.filter;
  if (matchesState.query) query.q = matchesState.query;
  if (matchesState.highlightKey) query.match = matchesState.highlightKey;
  replaceRouteQuery("/matches", query);
}

async function renderMatches(params = new URLSearchParams()) {
  const filterParam = params.get("filter") || "all";
  matchesState.filter = VALID_MATCH_FILTERS.has(filterParam) ? filterParam : "all";
  matchesState.query = String(params.get("q") || "").trim();
  matchesState.highlightKey = String(params.get("match") || "").trim();
  const { version, signal } = beginPage("matches", "对局战报");
  loadingPage(4);

  const mountMatchesPage = (matches, refreshedAt) => {
  const allMatches = Array.isArray(matches) ? matches : [];
  matchesState.cache = allMatches;
  const visible = filterMatches(allMatches, matchesState.filter, matchesState.query);
  app.innerHTML = `<div class="matches-page">
    <div class="page-masthead enter"><div><div class="eyebrow">FIELD REPORT CHRONICLE</div><h1>对局战报</h1></div>
      <div class="page-total"><strong id="matches-total">${allMatches.length}</strong><span>场最近战报</span></div></div>
    <section class="matches-toolbar notice-sheet enter" aria-label="战报筛选与统计">
      <div id="matches-kpis-slot">${matchesSummaryStrip(allMatches)}</div>
      <div class="perforation" aria-hidden="true"></div>
      <div class="matches-controls">
        <div class="matches-search-row">
          <div class="matches-search-field">
            <label class="sr-only" for="matches-search-input">按选手名、房间号或种子筛选战报</label>
            ${icon("search")}
            <input id="matches-search-input" type="search" value="${esc(matchesState.query)}" placeholder="搜选手名、房间号或种子…" autocomplete="off" spellcheck="false">
          </div>
          <button type="button" class="button button-secondary button-compact" id="matches-refresh-btn">${icon("retry")} 刷新</button>
        </div>
        <div class="matches-filter-row">
          <div id="matches-filter-slot">${matchesFilterBar(matchesState.filter, allMatches)}</div>
          <span class="muted mono" id="matches-count" aria-live="polite">${visible.length} / ${allMatches.length}</span>
        </div>
      </div>
    </section>
    <div id="matches-board-slot" class="enter">${renderMatchesBody(allMatches, visible, matchesState.highlightKey, matchesState.filter)}</div></div>`;

  const slot = document.getElementById("matches-board-slot");
  const count = document.getElementById("matches-count");

  // 按 key 复用未变化的战报卡片节点, 保留已展开抽屉与正在加载的详情, 不重建外层卡片
  const patchMatchList = (listParent, listMatches) => {
    reconcileKeyedList(listParent, listMatches, {
      keyOf: (m) => String(m.matchKey || `${m.inviteCode || ""}|${m.seed || ""}|${m.settledAt || ""}`),
      render: (m) => matchCard(m, { highlighted: Boolean(matchesState.highlightKey && m.matchKey === matchesState.highlightKey) }),
      patch: (node, m) => {
        node.classList.toggle("is-highlight", Boolean(matchesState.highlightKey && m.matchKey === matchesState.highlightKey));
      },
      nodeKey: (node) => node.dataset.matchKey || ""
    });
  };

  const patchMatchesDom = (nextVisible) => {
    if (!slot) return;
    const cache = matchesState.cache || [];
    if (!cache.length || !nextVisible.length) {
      setSlotHtml(slot, renderMatchesBody(cache, nextVisible, matchesState.highlightKey, matchesState.filter));
    } else {
      const useSplitView = matchesState.filter === "all" || matchesState.filter === "pure";
      const curSplit = slot.querySelector(".matches-split-grid");
      if (useSplitView) {
        const fullList = nextVisible.filter((m) => Number(m.format) !== 2);
        const sprintList = nextVisible.filter((m) => Number(m.format) === 2);
        const cols = curSplit ? curSplit.querySelectorAll(".matches-col") : [];
        const fullListEl = cols[0]?.querySelector(".mcard-list");
        const sprintListEl = cols[1]?.querySelector(".mcard-list");
        // 双栏且两侧列表容器都在时原地协调节点, 否则回退单次局部模板写入
        if (cols.length === 2 && fullListEl && sprintListEl) {
          setSlotHtml(cols[0].querySelector(".matches-col-count"), `${fullList.length} 场`);
          setSlotHtml(cols[1].querySelector(".matches-col-count"), `${sprintList.length} 场`);
          fullListEl.hidden = fullList.length === 0;
          sprintListEl.hidden = sprintList.length === 0;
          let emptyFull = cols[0].querySelector(".matches-col-empty");
          if (!fullList.length && !emptyFull) {
            cols[0].insertAdjacentHTML("beforeend", `<div class="matches-col-empty">暂无全山或高难天阶战报</div>`);
          } else if (fullList.length && emptyFull) {
            emptyFull.remove();
          }
          let emptySprint = cols[1].querySelector(".matches-col-empty");
          if (!sprintList.length && !emptySprint) {
            cols[1].insertAdjacentHTML("beforeend", `<div class="matches-col-empty">暂无单群系冲刺战报</div>`);
          } else if (sprintList.length && emptySprint) {
            emptySprint.remove();
          }
          patchMatchList(fullListEl, fullList);
          patchMatchList(sprintListEl, sprintList);
        } else {
          setSlotHtml(slot, renderMatchesBody(cache, nextVisible, matchesState.highlightKey, matchesState.filter));
        }
      } else {
        const board = slot.querySelector(".matches-board");
        const listEl = board?.querySelector(".mcard-list");
        if (board && listEl) {
          patchMatchList(listEl, nextVisible);
        } else {
          setSlotHtml(slot, renderMatchesBody(cache, nextVisible, matchesState.highlightKey, matchesState.filter));
        }
      }
    }
    if (nextVisible.length) {
      bindMatchFeed(slot, buildPublicMetaMap(nextVisible));
    }
  };

  const repaint = () => {
    const nextVisible = filterMatches(matchesState.cache || [], matchesState.filter, matchesState.query);
    patchMatchesDom(nextVisible);
    if (count) count.textContent = `${nextVisible.length} / ${(matchesState.cache || []).length}`;
    footStats.textContent = `最近 ${(matchesState.cache || []).length} 场对局 · 显示 ${nextVisible.length} 场`;
  };

  if (visible.length) {
    bindMatchFeed(slot, buildPublicMetaMap(visible), { autoExpandKey: matchesState.highlightKey });
  }

  const filterRow = app.querySelector(".matches-filter-row");
  if (filterRow) {
    filterRow.addEventListener("click", (event) => {
      const button = event.target?.closest?.("[data-match-filter]");
      if (!button) return;
      const next = button.dataset.matchFilter || "all";
      if (next === matchesState.filter) return;
      matchesState.filter = next;
      syncMatchesQuery();
      filterRow.querySelectorAll("[data-match-filter]").forEach((chip) => {
        const selected = chip.dataset.matchFilter === next;
        chip.classList.toggle("selected", selected);
        chip.setAttribute("aria-pressed", String(selected));
      });
      repaint();
    });
  }

  const searchInput = document.getElementById("matches-search-input");
  if (searchInput) {
    searchInput.addEventListener("input", () => {
      matchesState.query = searchInput.value.trim();
      syncMatchesQuery();
      repaint();
    });
  }

  const refreshBtn = document.getElementById("matches-refresh-btn");
  if (refreshBtn) {
    refreshBtn.addEventListener("click", async () => {
      refreshBtn.disabled = true;
      refreshBtn.textContent = "刷新中…";
      try {
        const fresh = await api("/matches/recent?limit=100", { force: true, signal: pageController?.signal });
        if (isStale(version)) return;
        matchesState.cache = Array.isArray(fresh.matches) ? fresh.matches : [];
        setSlotHtml(document.getElementById("matches-kpis-slot"), matchesSummaryStrip(matchesState.cache));
        setSlotHtml(document.getElementById("matches-filter-slot"), matchesFilterBar(matchesState.filter, matchesState.cache));
        const totalEl = document.getElementById("matches-total");
        if (totalEl) totalEl.textContent = String(matchesState.cache.length);
        repaint();
        setRefreshed(fresh.refreshedAt);
      } catch (error) {
        if (!isStale(version) && !isAbortError(error)) {
          refreshBtn.disabled = false;
          refreshBtn.innerHTML = `${icon("retry")} 重试`;
          return;
        }
      }
      if (!isStale(version)) {
        refreshBtn.disabled = false;
        refreshBtn.innerHTML = `${icon("retry")} 刷新`;
      }
    });
  }

  footStats.textContent = `最近 ${allMatches.length} 场对局已归档 · 显示 ${visible.length} 场`;
  setRefreshed(refreshedAt);
  };

  try {
    const data = await api("/matches/recent?limit=100", { signal });
    if (isStale(version)) return;
    const matches = Array.isArray(data.matches) ? data.matches : [];
    mountMatchesPage(matches, data.refreshedAt);
  } catch (error) {
    if (!isStale(version) && !isAbortError(error)) showError(error);
  }
}

// ===== 寻找玩家 =====
function renderPlayers(params = new URLSearchParams()) {
  const initialQuery = String(params.get("q") || "").trim();
  const { version } = beginPage("players", "寻找玩家");
  app.innerHTML = `<div class="page-masthead enter"><div><div class="eyebrow">CLIMBER DIRECTORY</div><h1>玩家名录</h1><p>找到你的战友或下一个对手，看看他们一路如何走来。</p></div></div>
    ${searchPanel(initialQuery)}<div class="search-results" id="search-results" aria-live="polite">${emptyState("输入名字，开始寻找", "输入 PCSR 昵称或 Steam 名即可搜索云端玩家名录。", '<a class="button button-secondary" href="#/leaderboard">浏览冲线榜</a>')}</div>`;
  footStats.textContent = "玩家档案来自 PCSR 天梯云端";
  setRefreshed();
  const form = document.getElementById("player-search");
  const input = document.getElementById("player-query");
  const results = document.getElementById("search-results");
  const errorMessage = document.getElementById("search-error");
  let searchVersion = 0;

  async function runSearch(query, { syncUrl = true } = {}) {
    errorMessage.hidden = true;
    if (!query) {
      errorMessage.textContent = "请输入要搜索的名字或 Steam 名。";
      errorMessage.hidden = false;
      input.setAttribute("aria-invalid", "true");
      input.focus();
      return;
    }
    input.removeAttribute("aria-invalid");
    if (syncUrl) replaceRouteQuery("/players", { q: query });
    const button = form.querySelector("button[type=submit]");
    const current = ++searchVersion;
    button.disabled = true;
    button.textContent = "正在搜索…";
    results.setAttribute("aria-busy", "true");
    results.innerHTML = '<div class="skeleton skeleton-row"></div><div class="skeleton skeleton-row"></div><div class="skeleton skeleton-row"></div>';
    try {
      const data = await api(`/search?q=${encodeURIComponent(query)}`, { signal: pageController?.signal });
      if (isStale(version) || current !== searchVersion) return;
      const entries = Array.isArray(data.entries) ? data.entries : [];
      results.innerHTML = entries.length
        ? searchResults(entries)
        : emptyState("没有找到这位攀登者", `没有与「${query}」匹配的玩家，试试缩短名字或检查拼写。`, '<a class="button button-secondary" href="#/leaderboard">去冲线榜看看</a>');
      footStats.textContent = `搜索「${query}」找到 ${entries.length} 名攀登者`;
      setRefreshed(data.refreshedAt);
    } catch (error) {
      if (isStale(version) || current !== searchVersion || isAbortError(error)) return;
      results.innerHTML = `<div class="error-state" role="alert"><h3>搜索没有完成</h3><p>${esc(error.message)}</p></div>`;
    } finally {
      if (current === searchVersion) {
        results.removeAttribute("aria-busy");
        button.disabled = false;
        button.innerHTML = `搜索玩家 ${icon("arrow")}`;
      }
    }
  }

  form.addEventListener("submit", (event) => {
    event.preventDefault();
    runSearch(input.value.trim(), { syncUrl: true });
  });

  if (initialQuery) {
    runSearch(initialQuery, { syncUrl: false });
  }
}

// ===== 玩家档案 =====
function syncProfileQuery() {
  if (!profileState) return;
  const query = {};
  if (profileState.pbPlaystyle === 1) query.pb = "pure";
  if (profileState.historyFilter !== DEFAULT_HISTORY_FILTER) query.filter = profileState.historyFilter;
  replaceRouteQuery(`/player/${encodeURIComponent(profileState.steamId)}`, query);
}

async function renderProfile(steamId, params = new URLSearchParams()) {
  const { version, signal } = beginPage("players", "玩家档案");
  loadingPage(4);
  const initialPb = params.get("pb") === "pure" ? 1 : 0;
  const rawFilter = params.get("filter") || "";
  const initialFilter = rawFilter ? normalizeHistoryFilter(rawFilter) : DEFAULT_HISTORY_FILTER;
  try {
    const [profileData, historyData, pbsData] = await Promise.all([
      api(`/profile?steamId=${encodeURIComponent(steamId)}`, { signal }),
      api(`/history?steamId=${encodeURIComponent(steamId)}`, { signal }),
      api(`/pbs?steamId=${encodeURIComponent(steamId)}`, { signal }).catch(() => ({ pbs: [] }))
    ]);
    if (isStale(version)) return;
    const player = profileData.profile;
    if (!player) throw new Error("没有找到这位玩家的档案");
    profileState = {
      steamId,
      player,
      rank: profileData.rank,
      history: Array.isArray(historyData.history) ? historyData.history : [],
      pbs: Array.isArray(pbsData.pbs) ? pbsData.pbs : [],
      pbPlaystyle: initialPb,
      historyFilter: initialFilter,
      refreshedAt: profileData.refreshedAt || historyData.refreshedAt || pbsData.refreshedAt
    };
    paintProfile(version);
  } catch (error) {
    if (!isStale(version) && !isAbortError(error)) showError(error);
  }
}

function paintProfile(version) {
  if (isStale(version) || !profileState) return;
  const { player, rank, history, pbs, pbPlaystyle, historyFilter } = profileState;
  const ratedHistory = history
    .filter((entry) => !entry.isVoid && Number(entry.eloAfter) > 0 && Number(entry.settledAt) > 0)
    .sort((a, b) => Number(a.settledAt) - Number(b.settledAt));
  const latestFirst = [...history].sort((a, b) => Number(b.settledAt) - Number(a.settledAt));
  const firstElo = ratedHistory.length ? integer(ratedHistory[0].eloBefore || ratedHistory[0].eloAfter) : integer(player.elo);
  const lastElo = ratedHistory.length ? integer(ratedHistory[ratedHistory.length - 1].eloAfter) : integer(player.elo);
  const change = lastElo - firstElo;
  const visibleHistory = filterHistory(latestFirst, historyFilter);

  const playerTitle = player.nickname || player.player_name || (currentLangValue() === "en" ? "Player Profile" : "玩家档案");
  document.title = `${playerTitle}${currentLangValue() === "en" ? " | PeakCSR Ladder" : "｜PeakCSR 天梯"}`;
  app.innerHTML = `<a class="text-link back-link profile-back" href="#/players">${icon("back")} 返回玩家名录</a>
    ${profileHero(player, rank)}
    ${accountStatusPanel(player)}
    <div class="profile-dashboard notice-sheet enter enter-delay">
      <section class="chart-panel" aria-labelledby="elo-chart-title">
        <div class="chart-head"><div><div class="eyebrow">ALTITUDE LOG</div><h2 id="elo-chart-title">ELO 攀爬曲线</h2></div><span class="chart-change ${change >= 0 ? "up" : "down"}">${ratedHistory.length ? `${change >= 0 ? "+" : "−"}${Math.abs(change)} ELO` : "暂无变化"}</span></div>
        ${ratedHistory.length ? `<div class="chart-wrap"><canvas id="elo-chart"></canvas></div><div class="chart-axis-note"><span>${esc(fullTime(ratedHistory[0].settledAt))}</span><span>悬停、触控或方向键查看每场</span><span>${esc(fullTime(ratedHistory[ratedHistory.length - 1].settledAt))}</span></div>` : emptyState("曲线等待第一笔记录", "完成一场计分对局后，这里会画出你的高度变化。")}
      </section>
    </div>
    <div id="pb-panel">${pbBestSection(player, pbs, pbPlaystyle)}</div>
    <section class="page-section mode-section notice-sheet enter" aria-labelledby="mode-title"><div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">ROUTES & MODES</div><h2 id="mode-title">不同山路的成绩</h2><p>三大赛制的胜负与胜率分布。</p></div></div></div><div class="perforation" aria-hidden="true"></div>${modeGrid(player)}</section>
    ${preferencePanel(player)}
    <section class="profile-history notice-sheet enter" aria-labelledby="history-title">
      <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">PERSONAL FIELD LOG</div><h2 id="history-title">最近对局</h2></div>${historyFilters(historyFilter)}</div></div>
      <div class="perforation" aria-hidden="true"></div>
      <div id="history-list">${visibleHistory.length ? `<div class="mcard-list">${visibleHistory.map((entry) => historyCard(entry, displayName(player))).join("")}</div>` : emptyState("还没有符合的对局记录", "去游戏里开一局，第一场胜利就在前面。", '<a class="button button-primary" href="#/leaderboard">返回冲线榜</a>')}</div>
    </section>`;
  mountGradeStars(app);
  if (ratedHistory.length) cleanup = mountEloChart(document.getElementById("elo-chart"), ratedHistory);
  if (visibleHistory.length) {
    bindMatchFeed(document.getElementById("history-list"), buildHistoryMetaMap(visibleHistory, player, profileState.steamId));
  }

  footStats.textContent = `${integer(player.wins) + integer(player.losses) + integer(player.draws)} 场对局 · 胜率 ${winRate(player)}% · 最高纪录 ${integer(player.peak_elo)}`;
  setRefreshed(profileState.refreshedAt);
  bindProfileToggles();
}

function bindProfileToggles() {
  const bindPb = () => {
    app.querySelectorAll("[data-pb-playstyle]").forEach((button) => {
      button.addEventListener("click", () => {
        const next = Number(button.dataset.pbPlaystyle) === 1 ? 1 : 0;
        if (next === profileState.pbPlaystyle) return;
        profileState.pbPlaystyle = next;
        syncProfileQuery();
        const pbPanel = document.getElementById("pb-panel");
        pbPanel.innerHTML = pbBestSection(profileState.player, profileState.pbs, next);
        mountGradeStars(pbPanel);
        bindPb();
      });
    });
  };
  bindPb();

  app.querySelectorAll("[data-history-filter]").forEach((button) => {
    button.addEventListener("click", () => {
      const key = button.dataset.historyFilter || "";
      const next = toggleHistoryFilter(profileState.historyFilter, key);
      if (next === profileState.historyFilter) return;
      profileState.historyFilter = next;
      syncProfileQuery();
      const latestFirst = [...profileState.history].sort((a, b) => Number(b.settledAt) - Number(a.settledAt));
      const visible = filterHistory(latestFirst, next);
      const historyList = document.getElementById("history-list");
      historyList.innerHTML = visible.length
        ? `<div class="mcard-list">${visible.map((entry) => historyCard(entry, displayName(profileState.player))).join("")}</div>`
        : emptyState("还没有符合的对局记录", "换个筛选看看，或者去游戏里再开一局。", '<a class="button button-primary" href="#/leaderboard">返回冲线榜</a>');
      if (visible.length) {
        bindMatchFeed(historyList, buildHistoryMetaMap(visible, profileState.player, profileState.steamId));
      }
      const activeSet = new Set(next.split(","));
      app.querySelectorAll("[data-history-filter]").forEach((chip) => {
        const selected = activeSet.has(chip.dataset.historyFilter);
        chip.classList.toggle("selected", selected);
        chip.setAttribute("aria-pressed", String(selected));
      });
    });
  });
}

// ===== 实时在线 (含峰顶篝火 SSE 实时对局) =====
async function renderPresence() {
  const { version, signal } = beginPage("presence", "实时在线");
  loadingPage(4);

  let chartCleanup = () => {};
  let timerId = null;
  let clockTimerId = null;
  let liveStream = null;
  let lastLoadedAt = 0;
  let refreshing = false;
  let liveFilter = "all";
  const expandedLiveIds = new Set();
  const userToggledLiveIds = new Set();
  let liveState = { status: "connecting", pauseReason: "", matches: [], curves: new Map(), curveEvents: new Map(), affStats: new Map(), serverClockOffsetMs: 0, lastEventAt: 0 };

  const bindLiveShell = (root) => {
    const resumeBtn = root.querySelector("#live-resume-btn");
    if (resumeBtn && !resumeBtn.dataset.bound && liveStream) {
      resumeBtn.dataset.bound = "1";
      resumeBtn.addEventListener("click", () => liveStream.resume());
    }
    root.querySelectorAll("[data-live-filter]").forEach((btn) => {
      if (btn.dataset.bound) return;
      btn.dataset.bound = "1";
      btn.addEventListener("click", () => {
        const next = btn.dataset.liveFilter || "all";
        if (next === liveFilter) return;
        liveFilter = next;
        paintLive();
      });
    });
    if (!root.dataset.liveSplitBound) {
      root.dataset.liveSplitBound = "1";
      // 分段口径切换走事件委托: 抽屉内容会随实时推送重绘, 不能绑在瞬时按钮上
      root.addEventListener("click", (event) => {
        const btn = event.target?.closest?.("[data-live-split-mode]");
        if (!btn) return;
        event.stopPropagation();
        const card = btn.closest(".live-card");
        if (card) setLiveSplitMode(card, btn.dataset.liveSplitMode);
      });
    }
  };

  const bindLiveCards = (root) => {
    mountGradeStars(root);
    root.querySelectorAll("[data-live-toggle]").forEach((btn) => {
      if (btn.dataset.bound) return;
      btn.dataset.bound = "1";
      btn.addEventListener("click", () => {
        const id = btn.dataset.liveToggle || "";
        if (!id) return;
        userToggledLiveIds.add(id);
        const card = btn.closest(".live-card");
        const drawer = card ? card.querySelector(".live-splits-drawer") : null;
        if (expandedLiveIds.has(id)) {
          expandedLiveIds.delete(id);
          btn.setAttribute("aria-expanded", "false");
          if (card) card.classList.remove("is-open");
          if (drawer) drawer.hidden = true;
        } else {
          expandedLiveIds.add(id);
          btn.setAttribute("aria-expanded", "true");
          if (card) card.classList.add("is-open");
          if (drawer) drawer.hidden = false;
          if (liveStream) liveStream.ensureCurve(id);
          paintLive();
        }
      });
    });
  };

  const paintLive = () => {
    if (isStale(version)) return;
    const slot = document.getElementById("live-matches-slot");
    if (!slot) return;
    const serverNow = liveStream ? liveStream.getServerNow() : Date.now();
    patchLiveSection(slot, {
      status: liveState.status,
      pauseReason: liveState.pauseReason,
      matches: liveState.matches,
      curves: liveState.curves,
      curveEvents: liveState.curveEvents,
      affStats: liveState.affStats,
      filter: liveFilter,
      expandedIds: expandedLiveIds,
      serverNow,
      onBindShell: bindLiveShell,
      onNewCards: bindLiveCards
    });
  };

  const tickLiveClocks = () => {
    if (isStale(version) || document.hidden) return;
    const slot = document.getElementById("live-matches-slot");
    if (!slot) return;
    const now = liveStream ? liveStream.getServerNow() : Date.now();
    slot.querySelectorAll("[data-live-clock]").forEach((el) => {
      const start = Number(el.dataset.liveClock);
      if (Number.isFinite(start) && start > 0) {
        const elapsed = Math.max(0, now - start);
        if (el.dataset.cumElapsed === "1" || el.closest(".live-splits-slot")) {
          // 天底赛段行使用 mm:ss 紧凑格式 (秒级跳动)
          const totalSec = Math.floor(elapsed / 1000);
          const h = Math.floor(totalSec / 3600);
          const m = Math.floor((totalSec % 3600) / 60);
          const s = totalSec % 60;
          const pad = (v) => String(v).padStart(2, "0");
          el.textContent = h > 0 ? `${h}:${pad(m)}:${pad(s)}` : `${m}:${pad(s)}`;
        } else {
          el.textContent = formatLiveClock(elapsed);
        }
      }
    });
  };

  const paintPresence = (summary, trend) => {
    const points = mergeCurrentPoint(trend.points, summary);
    const totalEl = document.getElementById("presence-total-count");
    const slot = document.getElementById("presence-body");
    if (totalEl) totalEl.textContent = String(integer(summary.online));
    if (slot) {
      let sheet = slot.querySelector(".presence-sheet");
      if (!sheet) {
        slot.innerHTML = `${presenceCard(summary, { showRefresh: true })}${presenceTrend(trend, summary)}`;
        mountGradeStars(slot);
        const btn = document.getElementById("presence-refresh-btn");
        if (btn) btn.addEventListener("click", () => loadPresence(true));
        if (points.length) {
          chartCleanup = mountPresenceChart(document.getElementById("presence-chart"), points);
        }
      } else {
        patchPresenceCard(sheet, summary);
        mountGradeStars(sheet);
        const canvas = patchPresenceTrend(slot.querySelector(".presence-trend"), trend, summary);
        if (!canvas) {
          chartCleanup();
          chartCleanup = () => {};
        } else if (chartCleanup && typeof chartCleanup.update === "function") {
          chartCleanup.update(points);
        } else {
          chartCleanup();
          chartCleanup = mountPresenceChart(canvas, points);
        }
      }
    }
    footStats.textContent = `在线 ${integer(summary.online)} · 在大厅 ${integer(summary.lobby)} · 匹配中 ${integer(summary.waiting)} · 激战中 ${integer(summary.active)} · 观战中 ${integer(summary.spectating)}`;
    setRefreshed(summary.refreshedAt);
    lastLoadedAt = Date.now();
  };

  const loadPresence = async (manual = false) => {
    if (refreshing || isStale(version)) return;
    refreshing = true;
    let failed = false;
    const btn = document.getElementById("presence-refresh-btn");
    if (btn && manual) {
      btn.disabled = true;
      btn.dataset.loading = "1";
      btn.textContent = "刷新中…";
    }
    try {
      const [summary, trend] = await Promise.all([
        api("/presence/summary", { force: manual, ttlMs: 10000, signal: pageController?.signal }),
        api("/presence/trend?hours=24", { force: manual, ttlMs: 15000, signal: pageController?.signal }).catch(() => ({ hours: 24, points: [] }))
      ]);
      if (isStale(version)) return;
      paintPresence(summary, trend);
    } catch (error) {
      if (manual && !isStale(version) && !isAbortError(error)) {
        failed = true;
        const nextBtn = document.getElementById("presence-refresh-btn");
        if (nextBtn) {
          nextBtn.disabled = false;
          nextBtn.innerHTML = `${icon("retry")} 重试`;
        }
      }
    } finally {
      refreshing = false;
      const nextBtn = document.getElementById("presence-refresh-btn");
      if (manual && nextBtn) {
        delete nextBtn.dataset.loading;
        nextBtn.disabled = false;
        if (!failed && document.getElementById("presence-refresh-btn") === nextBtn) {
          nextBtn.innerHTML = `${icon("retry")} 刷新`;
        }
      }
    }
  };

  try {
    const [summary, trend] = await Promise.all([
      api("/presence/summary", { ttlMs: 10000, signal }),
      api("/presence/trend?hours=24", { ttlMs: 15000, signal }).catch(() => ({ hours: 24, points: [] }))
    ]);
    if (isStale(version)) return;
    app.innerHTML = `<div class="page-masthead enter"><div><div class="eyebrow">LIVE PRESENCE &amp; SUMMIT FIRE</div><h1>实时在线</h1>
      <p>实时直击全服正在进行的 1v1 同步竞速对局，同时查看大本营当前排队分布与 24 小时在线曲线。</p></div>
      <div class="page-total"><strong id="presence-total-count">${integer(summary.online)}</strong><span>人正在 PCSR 中</span></div></div>
      <div id="live-matches-slot"></div>
      <div id="presence-body"></div>`;
    paintLive();
    paintPresence(summary, trend);

    ensureItemAtlas(() => paintLive());
    liveStream = createLiveMatchStream({
      onStateChange(next) {
        liveState = next;
        // 默认展开所有对局卡片; 用户手动折叠过的保持其选择
        const currentIds = new Set();
        for (const m of Array.isArray(next.matches) ? next.matches : []) {
          if (!m || !m.id) continue;
          currentIds.add(m.id);
          if (!userToggledLiveIds.has(m.id)) expandedLiveIds.add(m.id);
        }
        for (const id of Array.from(expandedLiveIds)) {
          if (!currentIds.has(id)) expandedLiveIds.delete(id);
        }
        for (const id of expandedLiveIds) {
          if (liveStream) liveStream.ensureCurve(id);
        }
        paintLive();
      }
    });
    clockTimerId = setInterval(tickLiveClocks, 1000);

    timerId = setInterval(() => {
      if (!document.hidden) loadPresence(false);
    }, PRESENCE_POLL_MS);
    const onVisibility = () => {
      if (!document.hidden && Date.now() - lastLoadedAt >= PRESENCE_POLL_MS) {
        loadPresence(false);
      }
    };
    document.addEventListener("visibilitychange", onVisibility);

    cleanup = () => {
      if (timerId) clearInterval(timerId);
      if (clockTimerId) clearInterval(clockTimerId);
      if (liveStream) liveStream.destroy();
      destroyLiveCurves(document.getElementById("live-matches-slot"));
      document.removeEventListener("visibilitychange", onVisibility);
      chartCleanup();
    };
  } catch (error) {
    if (!isStale(version) && !isAbortError(error)) showError(error);
  }
}

// ===== 模组下载与更新日志 =====
async function renderDownload() {
  const { version, signal } = beginPage("download", "下载与安装");
  loadingPage(3);
  try {
    const [data, mirrorStatus, trafficStatus] = await Promise.all([
      loadReleaseData(signal),
      loadMirrorStatus(signal),
      loadTrafficStatus(signal)
    ]);
    if (isStale(version)) return;
    app.innerHTML = downloadPage(data, mirrorStatus, trafficStatus);
    cleanup = bindReleasePage(app, { mode: "download" });
    footStats.textContent = `最新模组版本 v${data.latest} · VPS 镜像与 GitHub 双线路分发`;
    setRefreshed();
  } catch (error) {
    if (!isStale(version) && !isAbortError(error)) showError(error);
  }
}

async function renderChangelog(params = new URLSearchParams()) {
  const { version } = beginPage("changelog", "更新日志");
  loadingPage(4);
  try {
    const data = await loadReleaseData(pageController?.signal);
    if (isStale(version)) return;
    app.innerHTML = changelogPage(data);
    cleanup = bindReleasePage(app, { mode: "changelog", initialTarget: String(params.get("v") || "") });
    footStats.textContent = `共收录 ${data.releases.length} 个版本记录 · 最新 v${data.latest}`;
    setRefreshed();
  } catch (error) {
    if (!isStale(version) && !isAbortError(error)) showError(error);
  }
}

// ===== 规则 =====
function renderRules() {
  beginPage("rules", "赛制与规则");
  app.innerHTML = rulesPage();
  mountGradeStars(app);
  footStats.textContent = "规则与游戏内《PCSR 手册》相同";
  setRefreshed();
}

function notFound() {
  beginPage("", "页面不存在");
  app.innerHTML = `<div class="page-masthead"><div><div class="eyebrow">OFF THE TRAIL</div><h1>走到了地图外</h1><p>这条山路不存在，回到大本营重新出发吧。</p></div></div><a class="button button-primary" href="#/">返回总览 ${icon("arrow")}</a>`;
}

function route() {
  const { parts, params } = parseRoute();
  if (!parts.length) return renderHome();
  if (parts[0] === "leaderboard" && parts.length === 1) return renderLeaderboard(params);
  if (parts[0] === "speedrun" && parts.length === 1) return renderSpeedrun(params);
  if (parts[0] === "matches" && parts.length === 1) return renderMatches(params);
  if (parts[0] === "players" && parts.length === 1) return renderPlayers(params);
  if (parts[0] === "presence" && parts.length === 1) return renderPresence();
  if (parts[0] === "download" && parts.length === 1) return renderDownload();
  if (parts[0] === "changelog" && parts.length === 1) return renderChangelog(params);
  if (parts[0] === "rules" && parts.length === 1) return renderRules();
  if (parts[0] === "player" && parts[1] && parts.length === 2) return renderProfile(parts[1], params);
  notFound();
}

document.addEventListener("error", (event) => {
  const target = event.target;
  if (target && target.tagName === "IMG" && target.hasAttribute("data-flag-img")) {
    target.parentElement?.remove();
  }
}, true);

window.addEventListener("hashchange", () => {
  if (hasNavigated) app.focus({ preventScroll: true });
  hasNavigated = true;
});
mountI18n(document.getElementById("lang-toggle"));
mountThemeToggle(document.getElementById("theme-toggle"));
mountTooltipSystem();
mountPerforations(app);
startRouter(route);
