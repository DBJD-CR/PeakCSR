// 玩家模糊搜索: 网站访客按昵称 / Steam 名定位档案页
import { jsonResp } from "../lib/http.js";
import { describeTier } from "../domain/tier.js";
import { derivePreferencesBatch } from "../domain/preferences.js";
import { PLAYER_COLUMNS } from "../db/players.js";

const MAX_RESULTS = 20;
// 允许单字检索: 单字 Steam 名的玩家也必须能被搜到
const MIN_QUERY_LEN = 1;
const MAX_QUERY_LEN = 32;

export async function handleSearch(url, env) {
  const q = (url.searchParams.get("q") || "").trim();
  if (q.length < MIN_QUERY_LEN) {
    return jsonResp({ ok: false, error: "Query too short", minLength: MIN_QUERY_LEN }, 400);
  }
  if (q.length > MAX_QUERY_LEN) {
    return jsonResp({ ok: false, error: "Query too long", maxLength: MAX_QUERY_LEN }, 400);
  }

  // LIKE 通配符必须转义: 不处理的话 % 会命中全表, _ 会变成任意单字符
  const escaped = q.replace(/[\\%_]/g, function (c) {
    return "\\" + c;
  });
  const pattern = "%" + escaped + "%";

  // COLLATE 写在列上而不是 LIKE 表达式尾
  // 昵称做了唯一索引, 同一 nickname 只会命中一行; player_name 可能重复
  const { results } = await env.DB.prepare(
    `SELECT ${PLAYER_COLUMNS} FROM players
      WHERE (nickname COLLATE NOCASE LIKE ? ESCAPE '\\'
             OR player_name COLLATE NOCASE LIKE ? ESCAPE '\\')
      ORDER BY elo DESC LIMIT ?`,
  )
    .bind(pattern, pattern, MAX_RESULTS)
    .all();

  const rows = (results || []).slice(0, MAX_RESULTS);
  // 与榜单同款行格式, 附偏好与段位
  const prefs = await derivePreferencesBatch(
    env.DB,
    rows.map(function (r) {
      return r.steam_id;
    }),
  );

  const entries = rows.map(function (row) {
    const merged = Object.assign({}, row);
    const derived = prefs.get(row.steam_id);
    if (derived) {
      if (derived.favoriteAscent > -900) merged.favorite_ascent = derived.favoriteAscent;
      if (derived.favoriteFormat >= 0) merged.favorite_format = derived.favoriteFormat;
      merged.settled_games = derived.settledGames;
    }
    merged.tier = describeTier(merged.elo);
    return merged;
  });

  return jsonResp({ ok: true, query: q, count: entries.length, entries }, 200);
}
