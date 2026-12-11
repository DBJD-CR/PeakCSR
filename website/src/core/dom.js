export function esc(value) {
  return String(value ?? "").replace(/[&<>"']/g, (character) => ({
    "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;"
  })[character]);
}

const paths = {
  arrow: '<path d="M5 12h14M13 6l6 6-6 6"/>',
  clock: '<circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/>',
  timer: '<path d="M9 2h6M12 2v3M12 22a8 8 0 1 0 0-16 8 8 0 0 0 0 16Z"/><path d="m12 13 3-3"/>',
  search: '<circle cx="10.5" cy="10.5" r="6.5"/><path d="m16 16 5 5"/>',
  flag: '<path d="M5 21V4M5 5h11l-2 4 2 4H5"/>',
  users: '<circle cx="9" cy="8" r="3"/><path d="M3 20v-2a6 6 0 0 1 12 0v2M16 5a3 3 0 0 1 0 6M17 14a5 5 0 0 1 4 5v1"/>',
  chart: '<path d="M4 19V5M4 19h17M7 15l4-5 3 3 5-7"/>',
  retry: '<path d="M20 7v5h-5M4 17v-5h5"/><path d="M6.1 8a7 7 0 0 1 11.4-2L20 8M4 16l2.5 2a7 7 0 0 0 11.4-2"/>',
  back: '<path d="M19 12H5M11 6l-6 6 6 6"/>'
};

export function icon(name, className = "icon") {
  return `<svg class="${className}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${paths[name] || paths.arrow}</svg>`;
}

export function emptyState(title, description, action = "") {
  return `<div class="empty-state">
    <svg viewBox="0 0 110 78" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
      <circle cx="83" cy="14" r="7" opacity=".45"/><path d="M5 54 28 22l15 23 9-14 25 23H5Z" opacity=".45"/><path d="m19 35 9-13 9 14-9-5-9 4Z" opacity=".45"/><path d="M8 65h94" stroke-dasharray="3 6" opacity=".5"/>
      <path class="empty-flame" d="M55 62c-9 0-14-5-13-12 1-6 6-8 7-15 5 4 5 8 6 10 3-4 5-8 4-13 7 6 11 12 10 19-1 7-6 11-14 11Z"/>
      <path class="empty-logs" d="m38 66 34-8m-34 0 34 8" stroke-width="3"/>
    </svg>
    <h3>${esc(title)}</h3><p>${esc(description)}</p>${action}
  </div>`;
}

export function playerName(player) {
  return player?.player_name || player?.nickname || "无名攀登者";
}
