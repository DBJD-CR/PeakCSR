// 全服数据概览
// 纯 COUNT / AVG 查询, 结果加短缓存头让浏览器与下游 CDN 复用
import { jsonResp } from "../lib/http.js";

const DAY_MS = 24 * 60 * 60 * 1000;

// 首次请求时跑一遍 COUNT, 之后 55 秒内直接复用
const STATS_TTL_MS = 55 * 1000;
let _statsCache = null;
let _statsCachedAt = 0;

export async function handleStats(env) {
  const now = Date.now();
  if (_statsCache && now - _statsCachedAt < STATS_TTL_MS) {
    return statsResponse(_statsCache, now);
  }

  const since = now - DAY_MS;

  // 三条聚合互不依赖, 一次性并发
  const [playersRes, matchesRes, recentRes, avgRes] = await Promise.all([
    env.DB.prepare("SELECT COUNT(*) AS c FROM players").first(),
    env.DB.prepare("SELECT COUNT(*) AS c FROM settled_matches WHERE is_void = 0").first(),
    env.DB.prepare("SELECT COUNT(*) AS c FROM settled_matches WHERE is_void = 0 AND settled_at >= ?")
      .bind(since)
      .first(),
    // avgElo 只统计真正打过局的玩家: 仅建档未开局的玩家 elo 停在种子分, 会把均值拉低
    env.DB.prepare(
      `SELECT AVG(elo) AS a, COUNT(*) AS c FROM players
        WHERE wins + losses + draws > 0`,
    ).first(),
  ]);

  const avgRaw = avgRes && avgRes.a;

  _statsCache = {
    totalPlayers: (playersRes && playersRes.c) || 0,
    totalPlayersWithGames: (avgRes && avgRes.c) || 0,
    totalMatches: (matchesRes && matchesRes.c) || 0,
    matchesLast24h: (recentRes && recentRes.c) || 0,
    avgElo: avgRaw == null ? null : Math.round(avgRaw),
  };
  _statsCachedAt = now;
  return statsResponse(_statsCache, now);
}

// Cache-Control 只对浏览器和下游 CDN 生效; Worker 响应默认不进边缘缓存,
// 需要真正边缘缓存时得走 caches.default 或 Cache Rules
function statsResponse(data, refreshedAt) {
  return jsonResp(
    {
      ok: true,
      totalPlayers: data.totalPlayers,
      totalPlayersWithGames: data.totalPlayersWithGames,
      totalMatches: data.totalMatches,
      matchesLast24h: data.matchesLast24h,
      avgElo: data.avgElo,
      refreshedAt: refreshedAt,
    },
    200,
    { "Cache-Control": "public, max-age=60" },
  );
}
