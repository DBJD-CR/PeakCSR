import { delta, duration, fullTime, integer, percent, timeAgo } from "../../core/format.js";
import { esc, icon } from "../../core/dom.js";

export function matchCard(match) {
  const level = match.levelIndex == null ? "VS" : integer(match.levelIndex);
  const hasDuration = Number(match.durationMs) > 0;
  const winnerProgress = Math.min(1, Math.max(0, Number(match.winnerProgress) || 0));
  const loserProgress = Math.min(1, Math.max(0, Number(match.loserProgress) || 0));
  return `<article class="match-card">
    <div class="match-player winner">
      <a class="match-player-name" href="#/player/${encodeURIComponent(match.winnerSteamId)}">${esc(match.winnerName || "无名攀登者")}</a>
      <div class="match-elo-line"><span class="delta up">${delta(match.winnerDelta)} ELO</span><span>结算 ${integer(match.winnerEloAfter)}</span></div>
    </div>
    <div class="match-level">${match.levelIndex == null ? "DUEL" : "LEVEL"}<strong>${level}</strong><small>胜者冲线</small></div>
    <div class="match-player loser">
      <a class="match-player-name" href="#/player/${encodeURIComponent(match.loserSteamId)}">${esc(match.loserName || "无名攀登者")}</a>
      <div class="match-elo-line"><span class="delta down">${delta(match.loserDelta)} ELO</span><span>结算 ${integer(match.loserEloAfter)}</span></div>
    </div>
    <div class="match-time"><strong>${hasDuration ? duration(match.durationMs) : "—"}</strong><span title="${esc(fullTime(match.settledAt))}">${timeAgo(match.settledAt)}</span></div>
    <div class="match-progress" aria-label="双方攀爬进度">
      <div class="progress-row"><span>胜</span><span class="progress-track"><i style="width:${percent(winnerProgress)}"></i></span><span>${percent(winnerProgress)}</span></div>
      <div class="progress-row loser-progress"><span>负</span><span class="progress-track"><i style="width:${percent(loserProgress)}"></i></span><span>${percent(loserProgress)}</span></div>
    </div>
    <div class="match-meta">
      <span>${icon("flag")} 云端已结算</span>
      ${match.inviteCode ? `<span class="match-invite">邀请码 ${esc(match.inviteCode)}</span>` : ""}
    </div>
  </article>`;
}

export function matchFeed(matches) {
  return `<div class="match-feed">${matches.map(matchCard).join("")}</div>`;
}
