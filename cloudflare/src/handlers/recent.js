// 全服公开战报流
//
// 与 history.js 的区别: history 按 steamId 查个人战绩, 这里给全局视角。
// 字段命名与 history.js 保持一致, 前端可以复用同一套渲染逻辑。
import { jsonResp, parseMaybeInt } from "../lib/http.js";

const MAX_LIMIT = 50;
const DEFAULT_LIMIT = 20;

export async function handleRecentMatches(url, env) {
  const limit = Math.min(MAX_LIMIT, Math.max(1, parseMaybeInt(url.searchParams.get("limit"), DEFAULT_LIMIT)));

  // LEFT JOIN 双方档案取昵称/Steam 名, 与 history.js 同款
  // 只过滤 is_void: 作废局不该出现在公开战报流
  const { results } = await env.DB.prepare(
    `SELECT s.match_key, s.invite_code, s.seed,
            s.winner_steam_id, s.loser_steam_id,
            s.winner_delta, s.loser_delta, s.win_elo_after, s.lose_elo_after,
            s.level_index, s.ascent, s.format, s.route, s.duration_ms,
            s.winner_progress, s.loser_progress, s.verify_method, s.settled_at,
            wp.nickname AS winner_nickname, wp.player_name AS winner_name,
            lp.nickname AS loser_nickname, lp.player_name AS loser_name
       FROM settled_matches s
       LEFT JOIN players wp ON wp.steam_id = s.winner_steam_id
       LEFT JOIN players lp ON lp.steam_id = s.loser_steam_id
      WHERE s.is_void = 0
      ORDER BY s.settled_at DESC LIMIT ?`,
  )
    .bind(limit)
    .all();

  const matches = (results || []).map(function (r) {
    return {
      matchKey: r.match_key,
      inviteCode: r.invite_code,
      seed: r.seed,
      winnerSteamId: r.winner_steam_id,
      loserSteamId: r.loser_steam_id,
      winnerName: displayName(r.winner_nickname, r.winner_name),
      loserName: displayName(r.loser_nickname, r.loser_name),
      winnerDelta: r.winner_delta,
      loserDelta: r.loser_delta,
      winnerEloAfter: r.win_elo_after,
      loserEloAfter: r.lose_elo_after,
      levelIndex: r.level_index,
      ascent: r.ascent,
      format: r.format,
      route: r.route || 0,
      durationMs: r.duration_ms,
      winnerProgress: r.winner_progress,
      loserProgress: r.loser_progress,
      verifyMethod: r.verify_method,
      settledAt: r.settled_at,
    };
  });

  return jsonResp({ ok: true, refreshedAt: Date.now(), matches }, 200);
}

// 展示名: 优先 PCSR 昵称, 回退 Steam 名, 都缺省时给占位符
// 对手档案被清理时 LEFT JOIN 两边都是 null, 不能让前端拿到空串渲染出空白
function displayName(nick, playerName) {
  const n = nick && String(nick).trim();
  if (n) return n;
  const p = playerName && String(playerName).trim();
  return p || "Unknown";
}
