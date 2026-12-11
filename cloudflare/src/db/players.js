// D1 players 表操作封装与表驱动列映射 (取代 worker.js 里的 if(format) 分支树)

export const PLAYER_COLUMNS = [
  "steam_id",
  "player_name",
  "nickname",
  "elo",
  "peak_elo",
  "wins",
  "losses",
  "draws",
  "streak",
  "best_streak",
  "wins_all_peak",
  "losses_all_peak",
  "wins_hardcore",
  "losses_hardcore",
  "wins_sprint",
  "losses_sprint",
  "games_all_peak",
  "games_hardcore",
  "games_sprint",
  "favorite_map",
  "disliked_map",
  "favorite_ascent",
  "favorite_format",
  "country",
].join(", ");

// 分赛制战绩列的表驱动映射 (format: 0=全山 1=高难 2=单群系)
const MODE_TABLE = {
  0: { suffix: "all_peak" },
  1: { suffix: "hardcore" },
  2: { suffix: "sprint" },
};

export function modeColumns(format, side) {
  const t = MODE_TABLE[format] || MODE_TABLE[0];
  const s = t.suffix;
  const w = side === "wins" ? 1 : 0;
  const l = side === "losses" ? 1 : 0;
  return `wins_${s} = wins_${s} + ${w},
          losses_${s} = losses_${s} + ${l},
          games_${s} = games_${s} + 1`;
}

// 管理员回滚用的逆操作列
export function modeRollbackColumns(format, side) {
  const t = MODE_TABLE[format] || MODE_TABLE[0];
  const s = t.suffix;
  const w = side === "wins" ? "MAX(0, wins_COL - 1)" : "wins_COL";
  const l = side === "losses" ? "MAX(0, losses_COL - 1)" : "losses_COL";
  return `wins_${s} = ${w.replace("COL", s)},
          losses_${s} = ${l.replace("COL", s)},
          games_${s} = MAX(0, games_${s} - 1)`;
}

// 客户端拿不到 Steam 昵称时会上报这些占位名, 它们绝不能覆盖真实昵称
export const PLACEHOLDER_NAMES = new Set(["", "player", "opponent", "unknown", "n/a"]);

export function isPlaceholderName(name) {
  return PLACEHOLDER_NAMES.has(
    String(name || "")
      .trim()
      .toLowerCase(),
  );
}

export async function getOrCreatePlayer(db, steamId, playerName, seedElo = 1000) {
  let row = await db.prepare("SELECT * FROM players WHERE steam_id = ?").bind(steamId).first();
  if (!row) {
    const initElo = seedElo;
    const now = Date.now();
    await db
      .prepare(
        `INSERT OR IGNORE INTO players
       (steam_id, player_name, elo, peak_elo, wins, losses, draws, streak, best_streak,
        wins_all_peak, losses_all_peak, wins_hardcore, losses_hardcore, wins_sprint, losses_sprint,
        games_all_peak, games_hardcore, games_sprint,
        favorite_map, disliked_map, favorite_ascent, favorite_format, country, updated_at)
       VALUES (?, ?, ?, ?, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -1, -1, -999, -1, '', ?)`,
      )
      .bind(steamId, safeInsertName(playerName), initElo, initElo, now)
      .run();
    row = await db.prepare("SELECT * FROM players WHERE steam_id = ?").bind(steamId).first();
  }
  return row;
}

// 权威档案快照: 结算应答顺带带回, 让客户端一次就能把
// "分数 + 胜负统计" 对齐
export async function playerSnapshot(db, steamId) {
  const row = await db
    .prepare(
      `SELECT elo, peak_elo, wins, losses, draws, streak, best_streak,
              wins_all_peak, losses_all_peak, wins_hardcore, losses_hardcore,
              wins_sprint, losses_sprint
       FROM players WHERE steam_id = ?`,
    )
    .bind(steamId)
    .first();
  if (!row) return null;
  // 不带偏好类字段 (favorite_map / country ...): 客户端对这些字段的
  // "缺失即保留本地现值"语义正好可以复用, 不必在这里多查一次
  return {
    elo: row.elo,
    peak_elo: row.peak_elo,
    wins: row.wins,
    losses: row.losses,
    draws: row.draws,
    streak: row.streak,
    best_streak: row.best_streak || 0,
    wins_all_peak: row.wins_all_peak,
    losses_all_peak: row.losses_all_peak,
    wins_hardcore: row.wins_hardcore,
    losses_hardcore: row.losses_hardcore,
    wins_sprint: row.wins_sprint,
    losses_sprint: row.losses_sprint,
  };
}

// 建档时数据库列不能留空, 但也不能把占位名当作"玩家真名"存进去。
// 统一存 "Player" 作为初始值, 之后被真实名字覆盖时才有意义。
function safeInsertName(name) {
  const n = String(name || "")
    .trim()
    .slice(0, 32);
  return n || "Player";
}

// 玩家名被占位名污染后的自愈: 从历史战报里找回真名。
export async function repairPlaceholderName(db, steamId) {
  try {
    const row = await db.prepare("SELECT player_name FROM players WHERE steam_id = ?").bind(steamId).first();
    if (!row || !isPlaceholderName(row.player_name)) return null;

    // reporter_* 那一侧是他的真名: 他是上报方时对手看到的就是这个
    const rep = await db
      .prepare(
        `SELECT reporter_name AS n FROM match_reports
         WHERE reporter_steam_id = ? AND reporter_name <> '' AND LOWER(TRIM(reporter_name)) NOT IN ('player','opponent','unknown','n/a')
         ORDER BY created_at DESC LIMIT 1`,
      )
      .bind(steamId)
      .first();
    const found = rep && rep.n ? String(rep.n).trim() : "";

    // 这一侧是他被对手上报时的名字
    let name = found;
    if (!name) {
      const opp = await db
        .prepare(
          `SELECT opponent_name AS n FROM match_reports
           WHERE opponent_steam_id = ? AND opponent_name <> '' AND LOWER(TRIM(opponent_name)) NOT IN ('player','opponent','unknown','n/a')
           ORDER BY created_at DESC LIMIT 1`,
        )
        .bind(steamId)
        .first();
      name = opp && opp.n ? String(opp.n).trim() : "";
    }

    if (!name || isPlaceholderName(name)) return null;
    await db.prepare("UPDATE players SET player_name = ? WHERE steam_id = ?").bind(name.slice(0, 32), steamId).run();
    console.log(`[players] 已从战报恢复玩家名 steamId=${steamId} -> ${name}`);
    return name;
  } catch (e) {
    console.warn(`[players] 恢复玩家名失败 steamId=${steamId}: ${e && e.message ? e.message : e}`);
    return null;
  }
}
