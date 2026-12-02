import { delta, duration, fullTime, integer, percent, record, streak, tierLabel, timeAgo, winRate } from "../../core/format.js";
import { esc, icon, playerName } from "../../core/dom.js";

export function profileHero(player, rank) {
  const state = streak(player.streak);
  const progress = Math.min(1, Math.max(0, Number(player.tier?.progress01) || 0));
  const floor = integer(player.tier?.tierFloor);
  const ceiling = integer(player.tier?.tierCeil);
  return `<section class="profile-hero notice-sheet enter" aria-labelledby="profile-name">
    <div class="profile-band"><span class="profile-rank">${icon("flag")} ${rank ? `天梯排名 #${integer(rank)}` : "天梯攀登者"} · ${esc(tierLabel(player.tier))}</span><span class="profile-band-code">CLIMBER DOSSIER</span></div>
    <div class="profile-body">
      <div class="profile-identity">
        <h1 class="profile-name" id="profile-name">${esc(playerName(player))}</h1>
        <div class="profile-subline"><span>${esc(record(player))}</span><span class="${state.className}">${state.text}</span><span>最长 ${integer(player.best_streak)} 连胜</span></div>
      </div>
      <div class="profile-elo-block"><div class="profile-elo">${integer(player.elo)}</div><div class="profile-elo-label">CURRENT ELO</div><div class="profile-peak">历史最高 ELO ${integer(player.peak_elo)}</div></div>
    </div>
    ${player.tier ? `<div class="profile-tier" aria-label="段位进度 ${percent(progress)}"><i style="width:${percent(progress)}"></i></div><div class="profile-tier-note"><span>${floor} ELO</span><span>距离下一段位 · ${percent(progress)}</span><span>${ceiling} ELO</span></div>` : ""}
  </section>`;
}

export function profileCells(player) {
  const rate = winRate(player);
  const state = streak(player.streak);
  const total = integer(player.wins) + integer(player.losses) + integer(player.draws);
  return `<aside class="profile-summary" aria-labelledby="profile-summary-title"><div class="eyebrow">FIELD NOTES</div><h2 id="profile-summary-title">战绩速览</h2><div class="profile-cells">
    <div class="profile-cell"><span>总战绩</span><strong>${total} 场</strong><small>${esc(record(player))}</small></div>
    <div class="profile-cell"><span>当前胜率</span><strong>${rate}%</strong><div class="winrate-track" aria-label="胜率 ${rate}%"><i style="width:${rate}%"></i></div></div>
    <div class="profile-cell"><span>近期表现</span><strong class="${state.className}">${state.text}</strong><small>按最近连续对局计算</small></div>
    <div class="profile-cell"><span>最长连胜</span><strong>${integer(player.best_streak)}</strong><small>个人最佳纪录</small></div>
  </div></aside>`;
}

export function modeGrid(player) {
  const modes = [
    ["All Peak 模式", player.games_all_peak, player.wins_all_peak, player.losses_all_peak],
    ["极限模式", player.games_hardcore, player.wins_hardcore, player.losses_hardcore],
    ["竞速模式", player.games_sprint, player.wins_sprint, player.losses_sprint]
  ];
  return `<div class="mode-grid">${modes.map(([label, games, wins, losses]) => {
    const gameCount = integer(games) || integer(wins) + integer(losses);
    return `<article class="mode-cell"><h3>${label}</h3><strong>${gameCount} 场</strong><p>${integer(wins)} 胜 ${integer(losses)} 负</p></article>`;
  }).join("")}</div>`;
}

export function historyCard(entry) {
  const isVoid = Boolean(entry.isVoid);
  const result = isVoid ? { label: "本局作废", className: "void", cardClass: "is-void" } : entry.won ? { label: "胜利", className: "won", cardClass: "" } : { label: "惜败", className: "lost", cardClass: "is-loss" };
  const myProgress = Math.min(1, Math.max(0, Number(entry.myProgress) || 0));
  const oppProgress = Math.min(1, Math.max(0, Number(entry.oppProgress) || 0));
  const change = integer(entry.delta);
  return `<article class="match-card ${result.cardClass}">
    <div class="match-player winner"><span class="history-result result-pill ${result.className}">${result.label}</span><br><a class="match-player-name" href="#/player/${encodeURIComponent(entry.opponentSteamId)}">${esc(entry.opponentName || "无名攀登者")}</a><div class="match-elo-line"><span>对手</span></div></div>
    <div class="match-level">LEVEL<strong>${integer(entry.levelIndex)}</strong><small>${integer(entry.eloBefore)} → ${integer(entry.eloAfter)}</small></div>
    <div class="match-player loser"><span class="history-result">ELO 变化</span><br><strong class="delta ${change >= 0 ? "up" : "down"}">${delta(change)}</strong><div class="match-elo-line"><span>结算 ${integer(entry.eloAfter)}</span></div></div>
    <div class="match-time"><strong>${Number(entry.durationMs) > 0 ? duration(entry.durationMs) : "—"}</strong><span title="${esc(fullTime(entry.settledAt))}">${timeAgo(entry.settledAt)}</span></div>
    <div class="match-progress" aria-label="本局双方攀爬进度">
      <div class="progress-row"><span>我</span><span class="progress-track"><i style="width:${percent(myProgress)}"></i></span><span>${percent(myProgress)}</span></div>
      <div class="progress-row loser-progress"><span>敌</span><span class="progress-track"><i style="width:${percent(oppProgress)}"></i></span><span>${percent(oppProgress)}</span></div>
    </div>
    <div class="match-meta"><span>${icon("flag")} 云端已结算</span>${entry.inviteCode ? `<span class="match-invite">邀请码 ${esc(entry.inviteCode)}</span>` : ""}</div>
  </article>`;
}
