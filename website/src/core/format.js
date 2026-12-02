export function number(value, fallback = 0) {
  const parsed = Number(value);
  return Number.isFinite(parsed) ? parsed : fallback;
}

export function integer(value, fallback = 0) {
  return Math.round(number(value, fallback));
}

export function timeAgo(timestamp) {
  const ts = number(timestamp);
  if (!ts) return "时间未记录";
  const diff = Date.now() - ts;
  if (diff < 60000) return "刚刚";
  const minutes = Math.floor(diff / 60000);
  if (minutes < 60) return `${minutes} 分钟前`;
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return `${hours} 小时前`;
  const days = Math.floor(hours / 24);
  if (days < 30) return `${days} 天前`;
  return new Date(ts).toLocaleDateString("zh-CN", { year: "numeric", month: "short", day: "numeric" });
}

export function fullTime(timestamp) {
  const ts = number(timestamp);
  if (!ts) return "时间未记录";
  return new Date(ts).toLocaleString("zh-CN", { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" });
}

export function duration(milliseconds) {
  const ms = number(milliseconds);
  if (ms <= 0) return "时长未记录";
  const seconds = Math.round(ms / 1000);
  const minutes = Math.floor(seconds / 60);
  const rest = seconds % 60;
  if (minutes >= 60) return `${Math.floor(minutes / 60)} 小时 ${minutes % 60} 分`;
  return `${minutes} 分 ${String(rest).padStart(2, "0")} 秒`;
}

export function delta(value) {
  const amount = integer(value);
  if (amount > 0) return `+${amount}`;
  if (amount < 0) return `−${Math.abs(amount)}`;
  return "±0";
}

export function percent(value) {
  return `${Math.round(Math.min(1, Math.max(0, number(value))) * 100)}%`;
}

export function winRate(player) {
  const total = integer(player.wins) + integer(player.losses) + integer(player.draws);
  return total ? Math.round(integer(player.wins) / total * 100) : 0;
}

export function record(player) {
  const draws = integer(player.draws);
  return `${integer(player.wins)} 胜 ${integer(player.losses)} 负${draws ? ` ${draws} 平` : ""}`;
}

export function streak(value) {
  const count = integer(value);
  if (count > 0) return { text: `${count} 连胜`, className: "streak-pos" };
  if (count < 0) return { text: `${Math.abs(count)} 连败`, className: "streak-neg" };
  return { text: "状态平稳", className: "muted" };
}

export function eloClass(value) {
  const elo = integer(value);
  if (elo >= 1400) return "elo-legend";
  if (elo >= 1200) return "elo-climber";
  if (elo >= 1000) return "elo-hiker";
  return "elo-rookie";
}

export function tierLabel(tier) {
  if (!tier || typeof tier !== "object") return "尚未定段";
  const key = String(tier.key || "").replace(/[^a-zA-Z0-9_-]/g, "").toUpperCase();
  const subdivision = String(tier.subdivision || "").replace(/[^a-zA-Z0-9_-]/g, "").toUpperCase();
  return [key, subdivision].filter(Boolean).join(" · ") || "天梯段位";
}
