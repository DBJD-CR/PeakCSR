import { clockMs, dateTime, integer, modeWinRate, percent, record, streak, winRate } from "../../core/format.js";
import { esc, flag, icon } from "../../core/dom.js";
import {
  biomeInfo, biomeLabel, computeBpt, displayName, formatInfo,
  pbMap, playstyleInfo, resolveEndReason, tierInfo, TRACKABLE_BIOMES
} from "../../core/game.js";
import { gradePill } from "../../core/grade.js";
import { renderClockHtml, renderEloChangeHtml, renderMatchTimeHtml } from "../match/view.js";

export function profileHero(player, rank) {
  const tier = tierInfo(player.tier);
  const progress = Math.min(1, Math.max(0, Number(player.tier?.progress01) || 0));
  const floor = integer(player.tier?.tierFloor);
  const ceiling = integer(player.tier?.tierCeil);
  const country = String(player.country || "").trim();
  const flagHtml = country ? flag(country) : "";
  return `<section class="profile-hero notice-sheet enter" aria-labelledby="profile-name" style="--tier:${tier.hex}">
    <div class="profile-band"><span class="profile-rank">${icon("flag")} ${rank ? `天梯排名 #${integer(rank)}` : "天梯攀登者"} · ${esc(tier.name)}</span><span class="profile-band-code">CLIMBER DOSSIER</span></div>
    <div class="profile-body">
      <div class="profile-id-row">
        <h1 class="profile-name" id="profile-name">${flagHtml}${esc(displayName(player))}</h1>
      </div>
      <div class="profile-main-row">
        <div class="profile-elo-block"><div class="profile-elo-label">当前 ELO</div><div class="profile-elo" style="color:${tier.hex}">${integer(player.elo)}</div></div>
        ${profileCells(player)}
      </div>
      <div class="profile-foot-row">
        <div class="profile-peak"><span>历史最高 ELO</span><strong>${integer(player.peak_elo)}</strong></div>
        ${player.tier ? `<div class="profile-tier-block"><div class="profile-tier" aria-label="段位进度 ${percent(progress)}"><i style="width:${percent(progress)}"></i></div><div class="profile-tier-note"><span>${floor} ELO</span><span>距离下一段位 · ${percent(progress)}</span><span>${ceiling} ELO</span></div></div>` : ""}
      </div>
    </div>
  </section>`;
}

export function profileCells(player) {
  const rate = winRate(player);
  const wins = integer(player.wins);
  const losses = integer(player.losses);
  const played = wins + losses;
  // 三态: 无对局(中性灰) / 全负(红) / 有胜(绿)
  const rateTone = played === 0 ? "is-empty" : wins === 0 ? "is-loss" : "is-win";
  const state = streak(player.streak);
  const total = integer(player.wins) + integer(player.losses) + integer(player.draws);
  return `<div class="profile-quick-stats">
    <div class="profile-cell"><span>总战绩</span><strong>${total} 场</strong><small>${esc(record(player))}</small></div>
    <div class="profile-cell"><span>当前胜率</span><strong class="winrate-rate ${rateTone}">${rate}%</strong><div class="winrate-track ${rateTone}" aria-label="${played === 0 ? "暂无对局" : `胜率 ${rate}%`}"><i style="width:${rate}%"></i></div></div>
    <div class="profile-cell"><span>近期表现</span><strong class="${state.className}">${state.icon} ${esc(state.text)}</strong></div>
    <div class="profile-cell"><span>最长连胜</span><strong>${integer(player.best_streak)}</strong></div>
  </div>`;
}

function favoriteText(value, formatter) {
  if (value === undefined || value === null) return "暂无数据";
  const n = Number(value);
  if (!Number.isFinite(n)) return "暂无数据";
  return formatter(n);
}

function biomeValue(value) {
  if (value === undefined || value === null) return { label: "暂无数据", hex: "" };
  const n = Number(value);
  if (!Number.isFinite(n)) return { label: "暂无数据", hex: "" };
  if (n < 0) return { label: "未设置", hex: "" };
  const info = biomeInfo(n);
  return { label: info ? info.name : biomeLabel(n), hex: info ? info.hex : "" };
}

export function preferencePanel(player) {
  const favMap = biomeValue(player.favorite_map);
  const dislikeMap = biomeValue(player.disliked_map);
  const hasFavAscent = player.favorite_ascent !== undefined && player.favorite_ascent !== null && Number.isFinite(Number(player.favorite_ascent)) && Number(player.favorite_ascent) > -900;
  const favAscentHtml = hasFavAscent ? gradePill(Number(player.favorite_ascent)) : `<span>暂无数据</span>`;
  const favFormat = favoriteText(player.favorite_format, (n) => (n >= 0 ? formatInfo(n).name : "暂无数据"));
  const biomeCell = (label, cell) => `<article class="pref-cell"><span>${label}</span><strong class="${cell.hex ? "pref-biome" : ""}"${cell.hex ? ` style="--biome:${cell.hex}"` : ""}>${esc(cell.label)}</strong></article>`;
  return `<section class="pref-section notice-sheet enter" aria-labelledby="pref-title">
    <div class="sheet-head"><div class="section-heading section-compact"><div><div class="eyebrow">CLIMBER PREFERENCES</div><h2 id="pref-title">偏好与昵称</h2>
      <p>昵称、最爱群系、最讨厌群系与国籍由玩家在游戏内资料卡的「偏好设置」里自行填写，其余由对局统计推导。</p></div></div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="pref-grid">
      <article class="pref-cell"><span>PCSR 昵称</span><strong>${esc(String(player.nickname || "").trim() || "沿用 Steam 名")}</strong></article>
      ${biomeCell("最爱群系", favMap)}
      ${biomeCell("最讨厌群系", dislikeMap)}
      <article class="pref-cell"><span>最常玩难度</span><strong>${favAscentHtml}</strong></article>
      <article class="pref-cell"><span>最常玩模式</span><strong>${esc(favFormat)}</strong></article>
      <article class="pref-cell"><span>国籍</span><strong>${flag(player.country)}<span>${esc(String(player.country || "").trim() || "未设置")}</span></strong></article>
    </div>
  </section>`;
}

export function modeGrid(player) {
  const modes = [
    { format: 0, label: "全山标准", wins: player.wins_all_peak, losses: player.losses_all_peak, games: player.games_all_peak },
    { format: 1, label: "高难天阶", wins: player.wins_hardcore, losses: player.losses_hardcore, games: player.games_hardcore },
    { format: 2, label: "单群系冲刺", wins: player.wins_sprint, losses: player.losses_sprint, games: player.games_sprint }
  ];
  return `<div class="mode-grid">${modes.map((mode) => {
    const wins = integer(mode.wins);
    const losses = integer(mode.losses);
    const played = wins + losses;
    const tone = played === 0 ? "is-empty" : wins === 0 ? "is-loss" : "is-win";
    const gameCount = integer(mode.games) || played;
    const rate = modeWinRate(wins, losses);
    return `<article class="mode-cell">
      <div class="mode-head"><h3>${esc(mode.label)}</h3><span class="mode-rate ${tone}">${rate}%</span></div>
      <strong>${gameCount} 局</strong>
      <p>${wins} 胜 ${losses} 负</p>
      <div class="winrate-track small ${tone}" aria-label="${played === 0 ? `${mode.label} 暂无对局` : `${mode.label} 胜率 ${rate}%`}"><i style="width:${rate}%"></i></div>
    </article>`;
  }).join("")}</div>`;
}

// ===== PB 最佳时间 =====
export function pbBestSection(player, pbs, playstyle) {
  const map = pbMap(pbs);
  const ps = Number(playstyle) === 1 ? 1 : 0;
  const pure = ps === 1;
  const allPeakBest = map.best(0, 0, ps);
  const allPeakAvg = map.avg(0, 0, ps);
  const allPeakSamples = map.samples(0, 0, ps);
  const allPeakAt = map.achievedAt(0, 0, ps);
  const ascent7 = map.best(1, 7, ps);
  const ascent8 = map.best(1, 8, ps);
  const ascent7At = map.achievedAt(1, 7, ps);
  const ascent8At = map.achievedAt(1, 8, ps);
  const ascent7Avg = map.avg(1, 7, ps);
  const ascent8Avg = map.avg(1, 8, ps);
  const ascent7Samples = map.samples(1, 7, ps);
  const ascent8Samples = map.samples(1, 8, ps);

  const segmentTimes = new Map();
  for (const biome of TRACKABLE_BIOMES) {
    segmentTimes.set(biome.index, map.best(3, biome.index, ps));
  }
  const bpt = computeBpt(segmentTimes);

  const rows = TRACKABLE_BIOMES.map((biome) => {
    const sprintMs = map.best(2, biome.index, ps);
    const segmentMs = map.best(3, biome.index, ps);
    const sprintAt = map.achievedAt(2, biome.index, ps);
    const segmentAt = map.achievedAt(3, biome.index, ps);
    return `<li class="pb-row" style="--biome:${biome.hex}">
      <span class="pb-biome"><i></i>${esc(biome.name)}</span>
      <span class="pb-val">${sprintMs > 0 ? esc(clockMs(sprintMs)) : "--:--.---"}</span>
      <span class="pb-sub">${sprintMs > 0 ? esc(dateTime(sprintAt)) : "未达成"}</span>
      <span class="pb-val">${segmentMs > 0 ? esc(clockMs(segmentMs)) : "--:--.---"}</span>
      <span class="pb-sub">${segmentMs > 0 ? esc(dateTime(segmentAt)) : "未达成"}</span>
    </li>`;
  }).join("");

  return `<section class="pb-section notice-sheet enter" aria-labelledby="pb-title">
    <div class="sheet-head"><div class="section-heading section-compact">
      <div>
        <div class="eyebrow">PERSONAL BESTS${pure ? " · PURE BODY" : ""}</div>
        <h2 id="pb-title">${pure ? "纯体术 · " : ""}最佳时间</h2>
        <p>与游戏内资料卡的 PB 台账完全同源${pure ? `：${esc(playstyleInfo(ps).note)}` : ""}。</p>
      </div>
      <div class="pill-group" role="group" aria-label="玩法切换">
        <button type="button" class="pill${ps === 0 ? " selected" : ""}" aria-pressed="${ps === 0}" data-pb-playstyle="0">标准</button>
        <button type="button" class="pill pill-pure${ps === 1 ? " selected" : ""}" aria-pressed="${ps === 1}" data-pb-playstyle="1">纯体术</button>
      </div>
    </div></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="pb-cards">
      <article class="pb-main">
        <div class="pb-caption">${pure ? "纯体术 · " : ""}全山标准 PB</div>
        <strong class="pb-main-value">${allPeakBest > 0 ? esc(clockMs(allPeakBest)) : "未达成"}</strong>
        <div class="pb-main-foot">
          <span>${allPeakBest > 0 ? `达成于 ${esc(dateTime(allPeakAt))}` : "完成一场全山标准局后生成"}</span>
          <span>平均 ${allPeakAvg > 0 ? esc(clockMs(allPeakAvg)) : "--:--.---"} · 完赛 ${allPeakSamples} 次</span>
        </div>
      </article>
      <article class="pb-card">
        <div class="pb-caption">最佳可能时间 (BPT)</div>
        <strong class="pb-value">${bpt.total > 0 ? esc(clockMs(bpt.total)) : "未达成"}</strong>
        <p class="pb-note">${bpt.total > 0 ? `最优路线：${esc(bpt.route)}` : bpt.missing ? `缺少 ${esc(bpt.missing)} 赛段记录` : "等待赛段 PB"}</p>
      </article>
      <article class="pb-card">
        <div class="pb-caption pb-caption-grade">${gradePill(7, { compact: true })}<span>最佳</span></div>
        <strong class="pb-value">${ascent7 > 0 ? esc(clockMs(ascent7)) : "未达成"}</strong>
        <p class="pb-note">${ascent7 > 0 ? `达成于 ${esc(dateTime(ascent7At))}` : "未达成"}${ascent7Samples > 0 ? ` · 平均 ${esc(clockMs(ascent7Avg))}（${ascent7Samples} 次）` : ""}</p>
      </article>
      <article class="pb-card">
        <div class="pb-caption pb-caption-grade">${gradePill(8, { compact: true })}<span>最佳</span></div>
        <strong class="pb-value">${ascent8 > 0 ? esc(clockMs(ascent8)) : "未达成"}</strong>
        <p class="pb-note">${ascent8 > 0 ? `达成于 ${esc(dateTime(ascent8At))}` : "未达成"}${ascent8Samples > 0 ? ` · 平均 ${esc(clockMs(ascent8Avg))}（${ascent8Samples} 次）` : ""}</p>
      </article>
    </div>
    <div class="pb-table-head" aria-hidden="true"><span>群系</span><span>冲刺 PB</span><span>达成时间</span><span>赛段 PB</span><span>达成时间</span></div>
    <ol class="pb-table">${rows}</ol>
  </section>`;
}

// ===== 个人历史战报元数据与手风琴卡片 =====
export function buildHistoryMetaMap(history, player, steamId) {
  const map = new Map();
  const selfName = displayName(player);
  for (const entry of Array.isArray(history) ? history : []) {
    const key = String(entry.matchKey || `${entry.inviteCode || ""}|${entry.seed || ""}|${entry.settledAt || ""}`);
    const isVoid = Boolean(entry.isVoid);
    const oppName = entry.opponentName || "匿名攀登者";
    map.set(key, {
      matchKey: String(entry.matchKey || ""),
      querySteamId: String(steamId || ""),
      inviteCode: entry.inviteCode || "",
      seed: entry.seed,
      seedType: entry.seedType,
      levelIndex: entry.levelIndex,
      biomeCode: entry.biomeCode || entry.biomeLabel || "",
      segmentWeights: entry.segmentWeights || null,
      endReason: entry.endReason || entry.finishReason || entry.lossReason || "",
      format: entry.format,
      ascent: entry.ascent,
      playstyle: entry.playstyle,
      route: entry.route,
      durationMs: Number(entry.durationMs) || 0,
      isVoid,
      verifyMethod: entry.verifyMethod,
      settledAt: entry.settledAt,
      leftLabel: "我方",
      rightLabel: "对手",
      winnerName: isVoid ? "" : entry.won ? selfName : oppName,
      loserName: isVoid ? "" : entry.won ? oppName : selfName,
      leftName: selfName,
      rightName: oppName,
      leftSteamId: String(steamId || ""),
      rightSteamId: entry.opponentSteamId || "",
      leftDelta: integer(entry.delta),
      rightDelta: isVoid ? 0 : (entry.opponentDelta !== undefined ? integer(entry.opponentDelta) : -integer(entry.delta)),
      leftEloBefore: integer(entry.eloBefore),
      leftEloAfter: integer(entry.eloAfter),
      rightEloBefore: integer(entry.opponentEloBefore),
      rightEloAfter: integer(entry.opponentEloAfter),
      leftProgress: Math.min(1, Math.max(0, Number(entry.myProgress) || 0)),
      rightProgress: Math.min(1, Math.max(0, Number(entry.oppProgress) || 0)),
      leftEnteredNadir: typeof entry.myEnteredNadir === "boolean" ? entry.myEnteredNadir : null,
      rightEnteredNadir: typeof entry.oppEnteredNadir === "boolean" ? entry.oppEnteredNadir : null,
      leftTone: isVoid ? "is-void" : entry.won ? "is-win" : "is-loss",
      rightTone: isVoid ? "is-void" : entry.won ? "is-loss" : "is-win"
    });
  }
  return map;
}

export function historyCard(entry, selfName = "我方") {
  const key = String(entry.matchKey || `${entry.inviteCode || ""}|${entry.seed || ""}|${entry.settledAt || ""}`);
  const isVoid = Boolean(entry.isVoid);
  const won = !isVoid && Boolean(entry.won);
  const hasDuration = !isVoid && Number(entry.durationMs) > 0;
  const oppName = entry.opponentName || "匿名攀登者";
  const myTone = isVoid ? "is-void" : won ? "is-win" : "is-loss";
  const oppTone = isVoid ? "is-void" : won ? "is-loss" : "is-win";
  const myEloHtml = renderEloChangeHtml(entry.eloBefore, entry.eloAfter, entry.delta, { isVoid });
  const oppDeltaVal = entry.opponentDelta !== undefined ? integer(entry.opponentDelta) : -integer(entry.delta);
  const hasOppElo = Number(entry.opponentEloBefore) > 0 && Number(entry.opponentEloAfter) > 0;
  const oppDeltaHtml = hasOppElo
    ? renderEloChangeHtml(entry.opponentEloBefore, entry.opponentEloAfter, oppDeltaVal, { isVoid })
    : isVoid
      ? `<span class="mcard-elo-seq">不计分</span>`
      : `<span class="mcard-elo-seq">${won ? "落败" : "获胜"}</span><span class="mcard-delta ${won ? "down" : "up"}">${won ? `−${Math.abs(oppDeltaVal)}` : `+${Math.abs(oppDeltaVal)}`}</span>`;
  const outcomeHtml = hasDuration
    ? `<strong class="mcard-clock">${renderClockHtml(entry.durationMs)}</strong>`
    : `<span class="mcard-reason${isVoid ? " is-void" : ""}">${esc(resolveEndReason(entry))}</span>`;

  return `<article class="mcard ${myTone}" data-match-key="${esc(key)}">
    <div class="mcard-main" role="button" tabindex="0" aria-expanded="false">
      <div class="mcard-side ${myTone}">
        <span class="mcard-name">${esc(selfName)}</span>
        <div class="mcard-elo mono">${myEloHtml}</div>
      </div>
      <span class="mcard-vs" aria-hidden="true">vs</span>
      <div class="mcard-side ${oppTone}">
        <a class="mcard-name" href="#/player/${encodeURIComponent(entry.opponentSteamId)}">${esc(oppName)}</a>
        <div class="mcard-elo mono">${oppDeltaHtml}</div>
      </div>
      <div class="mcard-outcome">
        <div class="mcard-outcome-body">
          ${outcomeHtml}
          ${renderMatchTimeHtml(entry.settledAt)}
        </div>
        <span class="mcard-chevron" aria-hidden="true">${icon("chevron")}</span>
      </div>
    </div>
    <div class="mcard-drawer" aria-hidden="true" inert><div class="mcard-drawer-clip"></div></div>
  </article>`;
}

export function historyFilters(active) {
  const items = [
    { key: "all", label: "全部" },
    { key: "win", label: "胜" },
    { key: "loss", label: "负" },
    { key: "void", label: "作废" }
  ];
  return `<div class="pill-group" role="group" aria-label="战绩筛选">${items.map((item) => `<button type="button" class="pill${item.key === active ? " selected" : ""}" aria-pressed="${item.key === active}" data-history-filter="${item.key}">${esc(item.label)}</button>`).join("")}</div>`;
}

export function filterHistory(history, filter) {
  const list = Array.isArray(history) ? history : [];
  if (filter === "win") return list.filter((entry) => entry.won && !entry.isVoid);
  if (filter === "loss") return list.filter((entry) => !entry.won && !entry.isVoid);
  if (filter === "void") return list.filter((entry) => entry.isVoid);
  return list;
}
