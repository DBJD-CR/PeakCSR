// 全服 ELO 排行榜 (带分赛制战绩, 供天梯表格与档案卡使用)
import { jsonResp, parseMaybeInt } from "../lib/http.js";
import { derivePreferencesBatch } from "../domain/preferences.js";
import { describeTier } from "../domain/tier.js";
import { PLAYER_COLUMNS } from "../db/players.js";

// 每页上限: 网页端"完整天梯"翻页用 offset, 单页仍限制在 100 防止一把拉全表
const MAX_LIMIT = 100;
const DEFAULT_LIMIT = 20;

export async function handleLeaderboard(url, env) {
  const limit = clampInt(url.searchParams.get("limit"), DEFAULT_LIMIT, 1, MAX_LIMIT);
  const offset = clampInt(url.searchParams.get("offset"), 0, 0, Number.MAX_SAFE_INTEGER);

  // total 供网页分页: 与列表查询并发, 少一轮往返
  const [listRes, countRes] = await Promise.all([
    env.DB.prepare("SELECT " + PLAYER_COLUMNS + " FROM players ORDER BY elo DESC, wins DESC LIMIT ? OFFSET ?")
      .bind(limit, offset)
      .all(),
    env.DB.prepare("SELECT COUNT(*) AS c FROM players").first(),
  ]);

  const rows = (listRes && listRes.results) || [];
  // 偏好推导走批量: 一次 UNION ALL 聚合, 替代原先每行一条 D1 语句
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
    // 段位由 elo 现算, 返回结构化字段让前端自行本地化文案
    merged.tier = describeTier(merged.elo);
    return merged;
  });

  return jsonResp(
    {
      ok: true,
      refreshedAt: Date.now(),
      limit,
      offset,
      total: (countRes && countRes.c) || 0,
      entries,
    },
    200,
  );
}

// 统一的整数参数收敛: 非法值退回默认, 再夹到 [min, max]
function clampInt(raw, fallback, min, max) {
  const n = parseMaybeInt(raw, fallback);
  return Math.min(max, Math.max(min, n));
}
