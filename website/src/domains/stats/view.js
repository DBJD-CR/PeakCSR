import { integer } from "../../core/format.js";
import { esc, icon } from "../../core/dom.js";
import { formatInfo, playstyleInfo, tierInfo, displayName } from "../../core/game.js";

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
    <path class="summit-flag" d="m916 251 0-38m0 0 31 9-31 9"/>
  </svg>`;
}

export function hero(stats, leader, presence = null) {
  const name = leader ? displayName(leader) : "等待首位冲线者";
  const highest = leader ? integer(leader.elo) : 0;
  const leaderTier = leader ? tierInfo(leader.tier).name : "尚未定段";
  const online = presence ? integer(presence.online) : 0;
  const lobby = presence ? integer(presence.lobby) : 0;
  const waiting = presence ? integer(presence.waiting) : 0;
  const active = presence ? integer(presence.active) : 0;
  const spectating = presence ? integer(presence.spectating) : 0;
  const liveBadges = presence
    ? `<span class="live-badge"><span class="dot dot-lobby" aria-hidden="true"></span>大厅 <strong>${lobby}</strong></span><span class="live-badge"><span class="dot dot-wait" aria-hidden="true"></span>匹配 <strong>${waiting}</strong></span><span class="live-badge"><span class="dot dot-active" aria-hidden="true"></span>激战 <strong>${active}</strong></span><span class="live-badge"><span class="dot dot-spectate" aria-hidden="true"></span>观战 <strong>${spectating}</strong></span>`
    : "<span>等待在线数据</span>";
  return `<section class="hero enter" aria-labelledby="hero-title">
    <div class="hero-band"><span class="hero-kicker">PEAK · PCSR 1V1 LIVE RANKED</span><span class="hero-edition">BASECAMP / LIVE</span></div>
    <div class="hero-body">
      ${landscape()}
      <div class="hero-copy">
        <h1 class="hero-title" id="hero-title" translate="no"><span class="brand-accent">P</span>eak<span>CSR</span></h1>
        <h2 class="hero-tagline">冲线，直到山顶。</h2>
        <p class="hero-description">PEAK 1v1 实时排位天梯。每一次胜负都刻进山路，每一位攀登者都有自己的高度。</p>
        <div class="hero-actions">
          <a class="button button-primary" href="#/leaderboard">${icon("trophy")} 查看冲线榜</a>
          <a class="button button-secondary" href="#/speedrun">${icon("speed")} 全服速通榜</a>
        </div>
      </div>
    </div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="hero-metrics" aria-label="PCSR 天梯核心数据">
      <div class="hero-metric"><span class="hero-metric-label">当前最高 ELO</span><strong class="hero-metric-value">${highest}</strong><span class="hero-metric-name">${esc(name)} · ${esc(leaderTier)}</span></div>
      <div class="hero-metric"><span class="hero-metric-label">此刻实时在线</span><strong class="hero-metric-value">${online}</strong><span class="hero-metric-name">${online > 0 ? `大厅 ${lobby} · 激战 ${active} · 匹配 ${waiting} · 观战 ${spectating}` : "大本营暂静，等你开局"}</span></div>
      <div class="hero-metric"><span class="hero-metric-label">24 小时对局</span><strong class="hero-metric-value">${integer(stats.matchesLast24h)}</strong><span class="hero-metric-name">场新战报 · 累计 ${integer(stats.totalMatches)} 场</span></div>
    </div>
  </section>
  <div class="hero-live"><div class="live-strip"><span class="live-dot" aria-hidden="true"></span><span class="live-label">BASECAMP LIVE</span>${liveBadges}<span aria-hidden="true">·</span><span><strong>${integer(stats.totalPlayers)}</strong> 名攀登者已在大本营留名</span><a class="text-link live-more" href="#/presence">实时在线详情 ${icon("arrow")}</a></div></div>`;
}

export function statsGrid(stats) {
  const totalPlayers = integer(stats.totalPlayers);
  const withGames = integer(stats.totalPlayersWithGames);
  const waiting = Math.max(0, totalPlayers - withGames);
  const activeRatio = totalPlayers > 0 ? Math.round((withGames / totalPlayers) * 100) : 0;
  const cards = [
    { label: "全服平均 ELO", tag: "SERVER AVG", value: integer(stats.avgElo), note: "只统计已有计分对局的攀登者", primary: true },
    { label: "注册攀登者", tag: "CLIMBERS", value: totalPlayers, note: waiting ? `${waiting} 名等待首场对局` : "所有人都已出发" },
    { label: "活跃选手", tag: "ACTIVE", value: withGames, note: `占注册玩家 ${activeRatio}%` },
    { label: "累计对局", tag: "ALL MATCHES", value: integer(stats.totalMatches), note: "每场均由云端权威结算" },
    { label: "24 小时热战", tag: "LAST 24H", value: integer(stats.matchesLast24h), note: "山脚仍在传来新战报" }
  ];
  return `<section class="home-stats notice-sheet enter enter-delay" aria-labelledby="stats-title">
    <div class="sheet-head"><div class="section-heading"><div><div class="eyebrow">BASECAMP BULLETIN</div><h2 id="stats-title">大本营公告板</h2><p>此刻的 PCSR 天梯高度，来自云端已经结算的真实对局。</p></div></div></div>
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
    <ol class="summit-list">${entries.slice(0, 3).map((player, index) => {
      const tier = tierInfo(player.tier);
      const favorite = Number(player.favorite_format) >= 0 ? formatInfo(player.favorite_format).name : "暂无";
      return `<li><a class="summit-item" href="#/player/${encodeURIComponent(player.steam_id)}">
        <span class="summit-rank">0${index + 1}</span>
        <span class="summit-name">${esc(displayName(player))}<small>${esc(tier.name)} · ${integer(player.wins)} 胜 · 最高 ${integer(player.peak_elo)}</small><small>全山 ${integer(player.wins_all_peak)}-${integer(player.losses_all_peak)} · 常用 ${esc(favorite)}</small></span>
        <strong class="summit-elo" style="color:${tier.hex}">${integer(player.elo)}</strong>
      </a></li>`;
    }).join("")}</ol>
    <div class="summit-footer"><a class="text-link" href="#/leaderboard">完整冲线榜 ${icon("arrow")}</a></div>
  </aside>`;
}

export function formatLegend() {
  const formats = [0, 1, 2].map((key) => {
    const info = formatInfo(key);
    return `<li><strong>${esc(info.full)}</strong><span>${esc(info.note)}</span></li>`;
  }).join("");
  const modes = [0, 1].map((key) => {
    const info = playstyleInfo(key);
    return `<li><strong>${esc(info.name)}</strong><span>${esc(info.note)}</span></li>`;
  }).join("");
  return `<section class="format-legend notice-sheet enter enter-delay" aria-labelledby="legend-title">
    <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">FORMATS & PLAYSTYLE</div><h2 id="legend-title">赛制与玩法</h2><p>赛制、天阶与玩法互相正交，在房间魔数中隔离匹配池，ELO 倍率独立结算。</p></div><a class="text-link" href="#/rules">完整规则 ${icon("arrow")}</a></div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="legend-columns">
      <div class="legend-group"><h3>三大核心赛制</h3><ul>${formats}</ul></div>
      <div class="legend-group"><h3>玩法维度</h3><ul>${modes}</ul></div>
    </div>
  </section>`;
}
