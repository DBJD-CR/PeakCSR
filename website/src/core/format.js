import { currentLangValue } from "./i18n.js";

const fmtShortDateZh = new Intl.DateTimeFormat("zh-CN", { year: "numeric", month: "short", day: "numeric" });
const fmtFullTimeZh = new Intl.DateTimeFormat("zh-CN", { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hour12: false });
const fmtDateTimeZh = new Intl.DateTimeFormat("zh-CN", { year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hour12: false });
const fmtSnapshotTime = new Intl.DateTimeFormat("zh-CN", { hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false });
const fmtClockHM = new Intl.DateTimeFormat("zh-CN", { hour: "2-digit", minute: "2-digit", hour12: false });
const fmtShortDateEn = new Intl.DateTimeFormat("en-US", { month: "short", day: "numeric", year: "numeric" });
const fmtFullTimeEn = new Intl.DateTimeFormat("en-US", { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hour12: false });
const fmtDateTimeEn = new Intl.DateTimeFormat("en-US", { year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hour12: false });
const fmtShortDate = {
  format: (d) => (currentLangValue() === "en" ? fmtShortDateEn : fmtShortDateZh).format(d)
};
const fmtFullTime = {
  format: (d) => (currentLangValue() === "en" ? fmtFullTimeEn : fmtFullTimeZh).format(d)
};
const fmtDateTime = {
  format: (d) => (currentLangValue() === "en" ? fmtDateTimeEn : fmtDateTimeZh).format(d)
};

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
  return fmtShortDate.format(new Date(ts));
}

export function fullTime(timestamp) {
  const ts = number(timestamp);
  if (!ts) return "时间未记录";
  return fmtFullTime.format(new Date(ts));
}

export function dateTime(timestamp) {
  const ts = number(timestamp);
  if (!ts) return "时间未记录";
  return fmtDateTime.format(new Date(ts));
}

export function clockHM(timestamp) {
  const ts = number(timestamp);
  if (!ts) return "--:--";
  return fmtClockHM.format(new Date(ts));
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

// 与客户端 CsrFormat.FormatClockMs 同口径: mm:ss.fff / h:mm:ss.fff
export function clockMs(milliseconds) {
  const raw = number(milliseconds);
  if (raw <= 0) return "--:--.---";
  const total = Math.round(raw);
  const hours = Math.floor(total / 3600000);
  const minutes = Math.floor(total / 60000) % 60;
  const seconds = Math.floor(total / 1000) % 60;
  const millis = total % 1000;
  const pad = (value, length = 2) => String(value).padStart(length, "0");
  const core = `${pad(minutes)}:${pad(seconds)}.${pad(millis, 3)}`;
  return hours > 0 ? `${hours}:${core}` : core;
}

// 拆分主分秒与毫秒后缀，便于对 .fff 做视觉降噪
export function clockParts(milliseconds) {
  const raw = number(milliseconds);
  if (raw <= 0) return { main: "--:--", ms: "", valid: false };
  const total = Math.round(raw);
  const hours = Math.floor(total / 3600000);
  const minutes = Math.floor(total / 60000) % 60;
  const seconds = Math.floor(total / 1000) % 60;
  const millis = total % 1000;
  const pad = (value, length = 2) => String(value).padStart(length, "0");
  const mmss = `${pad(minutes)}:${pad(seconds)}`;
  return {
    main: hours > 0 ? `${hours}:${mmss}` : mmss,
    ms: `.${pad(millis, 3)}`,
    valid: true
  };
}

// 分段差值格式化: -12.4s / +5.1s / ±0.0s
export function splitDiff(diffMs) {
  const raw = number(diffMs);
  if (!Number.isFinite(raw)) return "—";
  const absSec = Math.abs(raw) / 1000;
  if (absSec < 0.05) return "±0.0s";
  const sign = raw < 0 ? "−" : "+";
  if (absSec >= 60) {
    const m = Math.floor(absSec / 60);
    const s = (absSec % 60).toFixed(1).padStart(4, "0");
    return `${sign}${m}:${s}`;
  }
  return `${sign}${absSec.toFixed(1)}s`;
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

// 与客户端 PlayerRecord.WinRatePercent 一致: 仅计胜负, 不计平局/作废
export function winRate(player) {
  const wins = integer(player?.wins);
  const losses = integer(player?.losses);
  const total = wins + losses;
  return total > 0 ? Math.round((wins / total) * 100) : 0;
}

export function modeWinRate(wins, losses) {
  const w = integer(wins);
  const l = integer(losses);
  const total = w + l;
  return total > 0 ? Math.round((w / total) * 100) : 0;
}

export function record(player) {
  const draws = integer(player?.draws);
  return `${integer(player?.wins)} 胜 ${integer(player?.losses)} 负${draws ? ` ${draws} 平` : ""}`;
}

export function streak(value) {
  const count = integer(value);
  if (count > 0) return { text: `${count} 连胜`, className: "streak-pos", icon: "▲" };
  if (count < 0) return { text: `${Math.abs(count)} 连败`, className: "streak-neg", icon: "▼" };
  return { text: "状态平稳", className: "muted", icon: "•" };
}

export function snapshotTime(timestamp) {
  const ts = number(timestamp);
  if (!ts) return "未刷新";
  return fmtSnapshotTime.format(new Date(ts));
}
