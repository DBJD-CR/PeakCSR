import { integer, modeWinRate, record } from "../../core/format.js";
import { esc, flag, icon } from "../../core/dom.js";
import { displayName, tierInfo } from "../../core/game.js";

export function searchPanel(initialQuery = "") {
  return `<section class="search-panel notice-sheet" aria-labelledby="player-search-title">
    <div class="sheet-head"><div class="eyebrow">FIND YOUR RIVAL</div><h2 id="player-search-title">寻找山路上的身影</h2></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="search-body">
      <form class="search-form" id="player-search" novalidate>
        <div class="search-field">
          <label class="sr-only" for="player-query">搜索 PCSR 昵称或 Steam 名</label>
          ${icon("search")}
          <input id="player-query" name="q" type="search" minlength="1" maxlength="32" value="${esc(initialQuery)}" placeholder="输入 PCSR 昵称或 Steam 名…" autocomplete="off" spellcheck="false" aria-describedby="search-hint" required>
        </div>
        <button class="button button-primary" type="submit">搜索玩家 ${icon("arrow")}</button>
      </form>
      <p class="form-hint" id="search-hint">支持 PCSR 昵称与 Steam 名模糊搜索，单字名字也可直接查找，按 Enter 搜索。</p>
      <p class="field-error" id="search-error" role="alert" hidden></p>
    </div>
  </section>`;
}

export function searchResults(entries) {
  return entries.map((player) => {
    const tier = tierInfo(player.tier);
    return `<a class="search-result" href="#/player/${encodeURIComponent(player.steam_id)}" style="--tier:${tier.hex}">
      <div class="search-result-main">
        <div class="search-result-name">${flag(player.country)} ${esc(displayName(player))}</div>
        <div class="search-result-meta"><span class="tier-chip" style="color:${tier.hex}">${esc(tier.name)}</span> · ${esc(record(player))} · 胜率 ${modeWinRate(player.wins, player.losses)}% · 最高纪录 ${integer(player.peak_elo)}</div>
      </div>
      <div class="search-result-elo" style="color:${tier.hex}">${integer(player.elo)}<small>CURRENT ELO</small></div>
    </a>`;
  }).join("");
}
