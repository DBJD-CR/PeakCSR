import { integer, record } from "../../core/format.js";
import { esc, icon, playerName } from "../../core/dom.js";

export function searchPanel() {
  return `<section class="search-panel notice-sheet" aria-labelledby="player-search-title">
    <div class="sheet-head"><div class="eyebrow">FIND YOUR RIVAL</div><h2 id="player-search-title">寻找山路上的身影</h2></div>
    <div class="perforation" aria-hidden="true"></div>
    <div class="search-body">
      <form class="search-form" id="player-search" novalidate>
        <div class="search-field">${icon("search")}<input id="player-query" name="q" type="search" minlength="2" maxlength="80" placeholder="输入玩家名，至少 2 个字符" autocomplete="off" aria-describedby="search-hint" required></div>
        <button class="button button-primary" type="submit">搜索玩家 ${icon("arrow")}</button>
      </form>
      <p class="form-hint" id="search-hint">支持中英文玩家名模糊搜索，按 Enter 直接查找。</p>
      <p class="field-error" id="search-error" role="alert" hidden></p>
    </div>
  </section>`;
}

export function searchResults(entries) {
  return entries.map((player) => `<a class="search-result" href="#/player/${encodeURIComponent(player.steam_id)}">
    <div><div class="search-result-name">${esc(playerName(player))}</div><div class="search-result-meta">${esc(record(player))} · 最高纪录 ${integer(player.peak_elo)}</div></div>
    <div class="search-result-elo">${integer(player.elo)}<small>CURRENT ELO</small></div>
  </a>`).join("");
}
