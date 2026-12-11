import { integer, record, streak, tierLabel } from "../../core/format.js";
import { esc, playerName } from "../../core/dom.js";

export function podium(entries) {
  if (!entries.length) return "";
  return `<ol class="podium" aria-label="天梯前三名">${entries.slice(0, 3).map((player, index) => {
    const rank = index + 1;
    return `<li><a class="podium-card podium-${rank}" href="#/player/${encodeURIComponent(player.steam_id)}">
      <div class="podium-rank"><span class="medal">${rank}</span><span>RANK 0${rank}</span></div>
      <span class="podium-tier">${esc(tierLabel(player.tier))}</span>
      <strong class="podium-name">${esc(playerName(player))}</strong>
      <strong class="podium-elo">${integer(player.elo)}</strong>
      <span class="podium-meta">ELO · ${esc(record(player))} · 最高纪录 ${integer(player.peak_elo)}</span>
    </a></li>`;
  }).join("")}</ol>`;
}

export function rankBoard(entries, offset = 0) {
  return `<section class="rank-board" aria-label="玩家排行榜">
    <div class="rank-labels" aria-hidden="true"><span>排名</span><span>攀登者</span><span>ELO</span><span>战绩</span><span>近期表现</span><span>最高纪录</span></div>
    <ol class="rank-list">${entries.map((player, index) => {
      const currentStreak = streak(player.streak);
      return `<li><a class="rank-row" href="#/player/${encodeURIComponent(player.steam_id)}">
        <span class="rank-number">${offset + index + 1}</span>
        <span class="rank-player">${esc(playerName(player))}<small>${esc(tierLabel(player.tier))}</small></span>
        <span class="rank-cell rank-elo">${integer(player.elo)}</span>
        <span class="rank-cell rank-record">${esc(record(player))}</span>
        <span class="rank-cell rank-streak ${currentStreak.className}">${currentStreak.text}</span>
        <span class="rank-cell rank-peak">最高 ${integer(player.peak_elo)}</span>
      </a></li>`;
    }).join("")}</ol>
  </section>`;
}
