import { integer } from "../../core/format.js";
import { esc, icon, playerName } from "../../core/dom.js";

function landscape() {
  return `<svg class="hero-landscape" viewBox="0 0 1180 510" preserveAspectRatio="xMaxYMax slice" aria-hidden="true">
    <circle class="sun-halo" cx="905" cy="130" r="79"/><circle class="sun-halo" cx="905" cy="130" r="62"/>
    <circle class="sun" cx="905" cy="130" r="44"/>
    <path class="mountain-back" d="M390 510 633 241l73 90 116-173 102 157 61-76 195 271Z"/>
    <path class="snow" d="m753 253 69-95 65 101-40-24-23 17-22-20-49 21Z"/>
    <path class="mountain-mid" d="M501 510 753 291l83 89 92-126 102 116 46-42 104 182Z"/>
    <path class="mountain-front" d="M325 510 579 365l95 61 97-82 80 65 56-47 91 77 70-38 112 109Z"/>
    <path class="contour" d="M455 484c138-34 211-14 290-64s145-54 264-25 131 12 171 5M488 506c137-29 217-3 304-49s142-42 243-16 109 19 145 8M651 352c72-8 96-58 143-79s89-6 124 19 75 39 128 19M712 320c46-13 64-51 101-61s68 9 94 26 57 26 97 12"/>
    <path class="route" d="M650 474c61-44 83-71 120-79s51-48 72-75 58-34 74-69"/>
    <circle class="route-dot" cx="650" cy="474" r="4"/><circle class="route-dot" cx="916" cy="251" r="5"/>
    <path d="m916 251 0-38m0 0 31 9-31 9" fill="none" stroke="#ff9a45" stroke-width="2"/>
  </svg>`;
}

export function hero(stats, leader) {
  const name = leader ? playerName(leader) : "等待首位冲线者";
  const highest = leader ? integer(leader.elo) : 0;
  return `<section class="hero enter" aria-labelledby="hero-title">
    <div class="hero-band"><span class="hero-kicker">PEAK · 1V1 LIVE RANKED</span><span class="hero-edition">BASECAMP / LIVE</span></div>
    <div class="hero-body">
      ${landscape()}
      <div class="hero-copy">
        <h1 class="hero-title" id="hero-title">Peak<span>CSR</span></h1>
        <h2 class="hero-tagline">冲线，直到山顶。</h2>
        <p class="hero-description">PEAK 1v1 实时排位天梯。每一次胜负都刻进山路，每一位攀登者都有自己的高度。</p>
        <div class="hero-actions"><a class="button button-primary" href="#/leaderboard">查看冲线榜 ${icon("arrow")}</a></div>
      </div>
    </div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="hero-metrics" aria-label="天梯核心数据">
      <div class="hero-metric"><span class="hero-metric-label">当前最高 ELO</span><strong class="hero-metric-value">${highest}</strong><span class="hero-metric-name">${esc(name)}</span></div>
      <div class="hero-metric"><span class="hero-metric-label">累计对局</span><strong class="hero-metric-value">${integer(stats.totalMatches)}</strong><span class="hero-metric-name">场已结算</span></div>
      <div class="hero-metric"><span class="hero-metric-label">24 小时对局</span><strong class="hero-metric-value">${integer(stats.matchesLast24h)}</strong><span class="hero-metric-name">场新战报</span></div>
    </div>
  </section>
  <div class="hero-live"><div class="live-strip"><span class="live-dot" aria-hidden="true"></span><span class="live-label">BASECAMP LIVE</span><span>云端数据已连接</span><span aria-hidden="true">·</span><span><strong>${integer(stats.totalPlayers)}</strong> 名攀登者已在大本营留名</span></div></div>`;
}

export function statsGrid(stats) {
  const waiting = Math.max(0, integer(stats.totalPlayers) - integer(stats.totalPlayersWithGames));
  const cards = [
    { label: "平均 ELO", tag: "SERVER AVG", value: integer(stats.avgElo), note: "全服玩家当前平均分", primary: true },
    { label: "注册玩家", tag: "CLIMBERS", value: integer(stats.totalPlayers), note: waiting ? `${waiting} 名等待首场对局` : "所有人都已出发" },
    { label: "有对局记录", tag: "ACTIVE", value: integer(stats.totalPlayersWithGames), note: "已在天梯留下战绩" },
    { label: "累计对局", tag: "MATCHES", value: integer(stats.totalMatches), note: "每场均由云端结算" },
    { label: "24 小时对局", tag: "LAST 24H", value: integer(stats.matchesLast24h), note: "山脚仍在传来战报" }
  ];
  return `<section class="home-stats notice-sheet enter enter-delay" aria-labelledby="stats-title">
    <div class="sheet-head"><div class="section-heading"><div><div class="eyebrow">BASECAMP BULLETIN</div><h2 id="stats-title">大本营公告板</h2><p>此刻的天梯高度，来自云端已经结算的真实对局。</p></div></div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="stat-grid">${cards.map((card) => `<article class="stat-card${card.primary ? " stat-primary" : ""}">
      <div class="stat-top"><span class="stat-label">${card.label}</span><span class="stat-tag">${card.tag}</span></div>
      <strong class="stat-value">${card.value}</strong><span class="stat-note">${card.note}</span>
    </article>`).join("")}</div>
  </section>`;
}

export function summitPreview(entries) {
  return `<aside class="summit-panel notice-sheet enter enter-delay" aria-labelledby="summit-preview-title">
    <div class="summit-head"><div class="eyebrow">SUMMIT WATCH</div><h2 id="summit-preview-title">离山顶最近的人</h2></div>
    <ol class="summit-list">${entries.slice(0, 3).map((player, index) => `<li><a class="summit-item" href="#/player/${encodeURIComponent(player.steam_id)}">
      <span class="summit-rank">0${index + 1}</span><span class="summit-name">${esc(playerName(player))}<small>${integer(player.wins)} 胜 · 最高纪录 ${integer(player.peak_elo)}</small></span><strong class="summit-elo">${integer(player.elo)}</strong>
    </a></li>`).join("")}</ol>
    <div class="summit-footer"><a class="text-link" href="#/leaderboard">完整冲线榜 ${icon("arrow")}</a></div>
  </aside>`;
}
