import { api } from "./core/api.js";
import { parseRoute, startRouter } from "./core/router.js";
import { emptyState, esc, icon } from "./core/dom.js";
import { delta, fullTime, integer, winRate } from "./core/format.js";
import { hero, statsGrid, summitPreview } from "./domains/stats/view.js";
import { podium, rankBoard } from "./domains/ranking/view.js";
import { matchFeed } from "./domains/match/view.js";
import { searchPanel, searchResults } from "./domains/player/search.js";
import { historyCard, modeGrid, profileCells, profileHero } from "./domains/player/profile.js";
import { mountEloChart } from "./domains/player/chart.js";
import { presenceCard, presenceTrend, mountPresenceChart } from "./domains/presence/view.js";

const app = document.getElementById("app");
const tabs = document.getElementById("tabs");
const footStats = document.getElementById("foot-stats");
const footRefresh = document.getElementById("foot-refresh");
const LB_LIMIT = 20;
let leaderboardOffset = 0;
let renderVersion = 0;
let cleanup = () => {};
let hasNavigated = false;

function setActive(route) {
  tabs.querySelectorAll("a").forEach((link) => {
    const active = link.dataset.route === route;
    link.classList.toggle("active", active);
    if (active) link.setAttribute("aria-current", "page");
    else link.removeAttribute("aria-current");
  });
}

function beginPage(route, title) {
  cleanup();
  cleanup = () => {};
  const version = ++renderVersion;
  setActive(route);
  document.title = `${title}｜PeakCSR 天梯`;
  window.scrollTo({ top: 0, behavior: "auto" });
  return version;
}

function loadingPage(rows = 3) {
  app.innerHTML = `<div class="page-loading" aria-label="正在读取云端数据"><div class="skeleton skeleton-hero"></div><div class="skeleton-grid">${Array.from({ length: rows }, () => '<div class="skeleton"></div>').join("")}</div></div>`;
}

function setRefreshed(timestamp) {
  const value = Number(timestamp);
  footRefresh.textContent = value ? `数据更新于 ${fullTime(value)}` : `页面读取于 ${new Date().toLocaleTimeString("zh-CN", { hour: "2-digit", minute: "2-digit" })}`;
}

function showError(error) {
  app.innerHTML = `<div class="page-masthead"><div><div class="eyebrow">CONNECTION LOST</div><h1>山路暂时起雾了</h1></div></div>
    <section class="error-state"><h3>这一页没有加载成功</h3><p>${esc(error?.message || "请稍后重试")}</p><button class="button button-primary" id="retry-page" type="button">${icon("retry")} 重新连接</button></section>`;
  document.getElementById("retry-page").addEventListener("click", route);
}

function isStale(version) {
  return version !== renderVersion;
}

async function renderHome() {
  const version = beginPage("home", "总览");
  loadingPage();
  try {
    // presence 失败不能拖垮首页: 单独吞掉, 用空聚合兜底
    const [stats, recent, leaders, presence] = await Promise.all([
      api("/stats"),
      api("/matches/recent?limit=5"),
      api("/leaderboard?limit=3&offset=0"),
      api("/presence/summary").catch(() => ({ online: 0, waiting: 0, active: 0, empty: true, byFormat: [], ascents: [] }))
    ]);
    if (isStale(version)) return;
    const matches = Array.isArray(recent.matches) ? recent.matches : [];
    const entries = Array.isArray(leaders.entries) ? leaders.entries : [];
    app.innerHTML = `${hero(stats, entries[0])}${presenceCard(presence)}${statsGrid(stats)}
      <div class="home-grid">
        <section class="home-feed notice-sheet enter" aria-labelledby="recent-title">
          <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">LATEST FIELD REPORTS</div><h2 id="recent-title">山脚下的最新战报</h2></div><a class="text-link" href="#/matches">全部对局 ${icon("arrow")}</a></div></div>
          <div class="perforation" aria-hidden="true"></div>
          ${matches.length ? matchFeed(matches) : emptyState("山顶还很安静", "还没有对局——去游戏里开一局，成为第一份战报。", '<a class="button button-secondary" href="#/leaderboard">先看看冲线榜</a>')}
        </section>
        ${summitPreview(entries)}
      </div>`;
    footStats.textContent = `注册玩家 ${integer(stats.totalPlayers)} · 总对局 ${integer(stats.totalMatches)} · 24 小时 ${integer(stats.matchesLast24h)} 场`;
    setRefreshed(stats.refreshedAt);
  } catch (error) { if (!isStale(version)) showError(error); }
}

async function renderLeaderboard() {
  const version = beginPage("leaderboard", "冲线榜");
  loadingPage(4);
  try {
    const data = await api(`/leaderboard?limit=${LB_LIMIT}&offset=${leaderboardOffset}`);
    if (isStale(version)) return;
    const entries = Array.isArray(data.entries) ? data.entries : [];
    const offset = integer(data.offset, leaderboardOffset);
    const total = integer(data.total);
    const leaders = offset === 0 ? entries.slice(0, 3) : [];
    const remaining = offset === 0 ? entries.slice(3) : entries;
    app.innerHTML = `<div class="page-masthead enter"><div><div class="eyebrow">THE SUMMIT BOARD</div><h1>冲线榜</h1><p>从大本营到山顶，每一分都有来路。点击玩家，查看完整攀爬档案。</p></div><div class="page-total"><strong>${total}</strong><span>名攀登者</span></div></div>
      ${entries.length ? `${podium(leaders)}${remaining.length ? rankBoard(remaining, offset + leaders.length) : ""}` : emptyState("冲线榜还空着", "第一场结算后，这里会出现首位攀登者。", '<a class="button button-primary" href="#/players">寻找玩家</a>')}
      ${total > LB_LIMIT ? `<nav class="pager" aria-label="排行榜分页"><button class="button button-secondary" id="lb-prev" type="button" ${offset <= 0 ? "disabled" : ""}>${icon("back")} 上一页</button><span>${total ? offset + 1 : 0}–${offset + entries.length} / ${total}</span><button class="button button-secondary" id="lb-next" type="button" ${offset + LB_LIMIT >= total ? "disabled" : ""}>下一页 ${icon("arrow")}</button></nav>` : ""}`;
    const previous = document.getElementById("lb-prev");
    const next = document.getElementById("lb-next");
    if (previous) previous.addEventListener("click", () => { leaderboardOffset = Math.max(0, offset - LB_LIMIT); renderLeaderboard(); });
    if (next) next.addEventListener("click", () => { leaderboardOffset = offset + LB_LIMIT; renderLeaderboard(); });
    footStats.textContent = `冲线榜共 ${total} 名玩家`;
    setRefreshed(data.refreshedAt);
  } catch (error) { if (!isStale(version)) showError(error); }
}

async function renderMatches() {
  const version = beginPage("matches", "最近对局");
  loadingPage(4);
  try {
    const data = await api("/matches/recent?limit=30");
    if (isStale(version)) return;
    const matches = Array.isArray(data.matches) ? data.matches : [];
    app.innerHTML = `<div class="matches-page"><div class="page-masthead enter"><div><div class="eyebrow">FIELD REPORT ARCHIVE</div><h1>对局战报</h1><p>胜者优先冲线，双方进度与 ELO 变化一并留档。每一场，都是通向山顶的一步。</p></div><div class="page-total"><strong>${matches.length}</strong><span>场最近战报</span></div></div>
      ${matches.length ? `<section class="matches-board notice-sheet enter" aria-label="最近对局时间线">${matchFeed(matches)}</section>` : emptyState("山顶还很安静", "还没有对局——去游戏里开一局吧。", '<a class="button button-primary" href="#/leaderboard">查看冲线榜</a>')}</div>`;
    footStats.textContent = `最近 ${matches.length} 场对局已归档`;
    setRefreshed(data.refreshedAt);
  } catch (error) { if (!isStale(version)) showError(error); }
}

function renderPlayers() {
  beginPage("players", "寻找玩家");
  app.innerHTML = `<div class="page-masthead enter"><div><div class="eyebrow">CLIMBER DIRECTORY</div><h1>玩家名录</h1><p>找到你的战友或下一个对手，看看他们一路如何走来。</p></div></div>
    ${searchPanel()}<div class="search-results" id="search-results">${emptyState("输入名字，开始寻找", "至少输入 2 个字符，即可搜索云端玩家名录。", '<a class="button button-secondary" href="#/leaderboard">浏览冲线榜</a>')}</div>`;
  footStats.textContent = "玩家档案来自天梯云端";
  setRefreshed();
  const form = document.getElementById("player-search");
  const input = document.getElementById("player-query");
  const results = document.getElementById("search-results");
  const errorMessage = document.getElementById("search-error");
  let searchVersion = 0;

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const query = input.value.trim();
    errorMessage.hidden = true;
    if (query.length < 2) {
      errorMessage.textContent = "请至少输入 2 个字符再搜索。";
      errorMessage.hidden = false;
      input.setAttribute("aria-invalid", "true");
      input.focus();
      return;
    }
    input.removeAttribute("aria-invalid");
    const button = form.querySelector("button[type=submit]");
    const current = ++searchVersion;
    button.disabled = true;
    button.textContent = "正在搜索…";
    results.innerHTML = '<div class="skeleton skeleton-row"></div><div class="skeleton skeleton-row"></div><div class="skeleton skeleton-row"></div>';
    try {
      const data = await api(`/search?q=${encodeURIComponent(query)}`);
      if (current !== searchVersion) return;
      const entries = Array.isArray(data.entries) ? data.entries : [];
      results.innerHTML = entries.length ? searchResults(entries) : emptyState("没有找到这位攀登者", `没有与「${query}」匹配的玩家，试试缩短名字或检查拼写。`, '<a class="button button-secondary" href="#/leaderboard">去冲线榜看看</a>');
      setRefreshed(data.refreshedAt);
    } catch (error) {
      if (current !== searchVersion) return;
      results.innerHTML = `<div class="error-state"><h3>搜索没有完成</h3><p>${esc(error.message)}</p></div>`;
    } finally {
      if (current === searchVersion) {
        button.disabled = false;
        button.innerHTML = `搜索玩家 ${icon("arrow")}`;
      }
    }
  });
}

async function renderProfile(steamId) {
  const version = beginPage("players", "玩家档案");
  loadingPage(4);
  try {
    const [profileData, historyData] = await Promise.all([
      api(`/profile?steamId=${encodeURIComponent(steamId)}`),
      api(`/history?steamId=${encodeURIComponent(steamId)}`)
    ]);
    if (isStale(version)) return;
    const player = profileData.profile;
    if (!player) throw new Error("没有找到这位玩家的档案");
    const history = Array.isArray(historyData.history) ? historyData.history : [];
    const chronological = [...history].sort((a, b) => Number(a.settledAt) - Number(b.settledAt));
    const latestFirst = [...chronological].reverse();
    const firstElo = chronological.length ? integer(chronological[0].eloAfter) : integer(player.elo);
    const lastElo = chronological.length ? integer(chronological[chronological.length - 1].eloAfter) : integer(player.elo);
    const change = lastElo - firstElo;
    document.title = `${player.player_name || player.nickname || "玩家档案"}｜PeakCSR 天梯`;
    app.innerHTML = `<a class="text-link back-link profile-back" href="#/players">${icon("back")} 返回玩家名录</a>
      ${profileHero(player, profileData.rank)}
      <div class="profile-dashboard notice-sheet enter enter-delay">
        <section class="chart-panel" aria-labelledby="elo-chart-title">
          <div class="chart-head"><div><div class="eyebrow">ALTITUDE LOG</div><h2 id="elo-chart-title">ELO 攀爬曲线</h2></div><span class="chart-change ${change >= 0 ? "up" : "down"}">${chronological.length ? `${delta(change)} ELO` : "暂无变化"}</span></div>
          ${chronological.length ? `<div class="chart-wrap"><canvas id="elo-chart"></canvas></div><div class="chart-axis-note"><span>${esc(fullTime(chronological[0].settledAt))}</span><span>悬停、触控或方向键查看每场</span><span>${esc(fullTime(chronological[chronological.length - 1].settledAt))}</span></div>` : emptyState("曲线等待第一笔记录", "完成一场对局后，这里会画出高度变化。")}
        </section>
        ${profileCells(player)}
      </div>
      <section class="page-section mode-section notice-sheet enter" aria-labelledby="mode-title"><div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">ROUTES & MODES</div><h2 id="mode-title">不同山路的成绩</h2></div></div></div><div class="perforation" aria-hidden="true"></div>${modeGrid(player)}</section>
      <section class="profile-history notice-sheet enter" aria-labelledby="history-title"><div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">PERSONAL FIELD LOG</div><h2 id="history-title">最近对局</h2></div><span class="muted">${latestFirst.length} 场记录</span></div></div><div class="perforation" aria-hidden="true"></div>
        ${latestFirst.length ? `<div class="match-feed">${latestFirst.map(historyCard).join("")}</div>` : emptyState("还没有对局记录", "去游戏里开一局，第一场胜利就在前面。", '<a class="button button-primary" href="#/leaderboard">返回冲线榜</a>')}
      </section>`;
    if (chronological.length) cleanup = mountEloChart(document.getElementById("elo-chart"), chronological);
    footStats.textContent = `${integer(player.wins) + integer(player.losses) + integer(player.draws)} 场对局 · 胜率 ${winRate(player)}% · 最高纪录 ${integer(player.peak_elo)}`;
    setRefreshed(profileData.refreshedAt || historyData.refreshedAt);
  } catch (error) { if (!isStale(version)) showError(error); }
}

async function renderPresence() {
  const version = beginPage("presence", "实时在线");
  loadingPage(4);
  try {
    const [summary, trend] = await Promise.all([
      api("/presence/summary"),
      api("/presence/trend?hours=24").catch(() => ({ hours: 24, points: [] }))
    ]);
    if (isStale(version)) return;
    const points = Array.isArray(trend.points) ? trend.points : [];
    app.innerHTML = `<div class="page-masthead enter"><div><div class="eyebrow">LIVE PRESENCE</div><h1>实时在线</h1><p>当前有多少攀登者正在 PeakCSR 里排队或对战，以及他们的天阶分布。</p></div><div class="page-total"><strong>${integer(summary.online)}</strong><span>人在线</span></div></div>
      ${presenceCard(summary)}
      ${presenceTrend(trend)}`;
    if (points.length) cleanup = mountPresenceChart(document.getElementById("presence-chart"), points);
    footStats.textContent = `在线 ${integer(summary.online)} · 匹配中 ${integer(summary.waiting)} · 激战中 ${integer(summary.active)}`;
    setRefreshed(summary.refreshedAt);
  } catch (error) { if (!isStale(version)) showError(error); }
}

function notFound() {
  beginPage("", "页面不存在");
  app.innerHTML = `<div class="page-masthead"><div><div class="eyebrow">OFF THE TRAIL</div><h1>走到了地图外</h1><p>这条山路不存在，回到大本营重新出发吧。</p></div></div><a class="button button-primary" href="#/">返回总览 ${icon("arrow")}</a>`;
}

function route() {
  const { parts } = parseRoute();
  if (!parts.length) return renderHome();
  if (parts[0] === "leaderboard" && parts.length === 1) return renderLeaderboard();
  if (parts[0] === "matches" && parts.length === 1) return renderMatches();
  if (parts[0] === "players" && parts.length === 1) return renderPlayers();
  if (parts[0] === "presence" && parts.length === 1) return renderPresence();
  if (parts[0] === "player" && parts[1] && parts.length === 2) return renderProfile(parts[1]);
  notFound();
}

window.addEventListener("hashchange", () => {
  if (hasNavigated) app.focus({ preventScroll: true });
  hasNavigated = true;
});
startRouter(route);
