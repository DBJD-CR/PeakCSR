// 全服公开战报流
//
// 与 history.js 的区别: history 按 steamId 查个人战绩, 这里给全局视角。
// 字段命名与 history.js 保持一致, 前端可以复用同一套渲染逻辑。
import { jsonResp, parseMaybeInt } from "../lib/http.js";
import { parseSegmentWeights, deriveBiomeCodeFromSplits } from "../lib/splits.js";

// limit 只认固定档位: 防止任意 limit 值把边缘缓存键撑爆
const LIMIT_TIERS = [5, 20, 40, 100];
const DEFAULT_LIMIT = 20;

function normalizeLimit(raw) {
  const n = parseMaybeInt(raw, DEFAULT_LIMIT);
  for (let i = 0; i < LIMIT_TIERS.length; i++) {
    if (n <= LIMIT_TIERS[i]) return LIMIT_TIERS[i];
  }
  return LIMIT_TIERS[LIMIT_TIERS.length - 1];
}

export async function handleRecentMatches(url, env) {
  const limit = normalizeLimit(url.searchParams.get("limit"));

  // LEFT JOIN 双方档案取昵称/Steam 名, 与 history.js 同款
  // 只过滤 is_void: 作废局不该出现在公开战报流
  const { results } = await env.DB.prepare(
    `SELECT s.match_key, s.invite_code, s.seed,
          s.winner_steam_id, s.loser_steam_id,
          s.winner_delta, s.loser_delta,
          s.win_elo_before, s.win_elo_after, s.lose_elo_before, s.lose_elo_after,
          s.level_index, s.ascent, s.format, s.playstyle, s.route, s.seed_type,
          s.biome_code, s.end_reason, s.segment_weights,
          CASE
            WHEN s.duration_ms > 0 THEN s.duration_ms
            WHEN (s.winner_progress >= 0.999 OR s.end_reason = 'summit')
              AND sp.winner_splits IS NOT NULL AND length(sp.winner_splits) > 2
              THEN COALESCE(json_extract(sp.winner_splits, '$[' || (json_array_length(sp.winner_splits) - 1) || '].cumMs'), 0)
            ELSE s.duration_ms
          END AS duration_ms,
          CASE
            WHEN s.duration_ms > 0 OR (s.winner_progress >= 0.999 AND s.end_reason = 'summit') THEN 1.0
            ELSE s.winner_progress
          END AS winner_progress,
          s.loser_progress,
          s.winner_entered_nadir, s.loser_entered_nadir,
          s.verify_method, s.settled_at,
          sp.winner_splits,
            wp.nickname AS winner_nickname, wp.player_name AS winner_name,
            lp.nickname AS loser_nickname, lp.player_name AS loser_name
       FROM settled_matches s
       LEFT JOIN players wp ON wp.steam_id = s.winner_steam_id
       LEFT JOIN players lp ON lp.steam_id = s.loser_steam_id
       LEFT JOIN match_splits sp ON sp.match_key = s.match_key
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
      winnerEloBefore: r.win_elo_before,
      winnerEloAfter: r.win_elo_after,
      loserEloBefore: r.lose_elo_before,
      loserEloAfter: r.lose_elo_after,
      levelIndex: r.level_index,
      ascent: r.ascent,
      format: r.format,
      playstyle: r.playstyle || 0,
      route: r.route || 0,
      seedType: r.seed_type === undefined || r.seed_type === null ? -1 : r.seed_type,
      // 分段段名是群系真值: 优先用它纠正旧版存错的地图群系码
      biomeCode: deriveBiomeCodeFromSplits(r.winner_splits) || r.biome_code || "",
      endReason: r.end_reason || "",
      segmentWeights: parseSegmentWeights(r.segment_weights),
      durationMs: r.duration_ms,
      winnerProgress: r.winner_progress,
      loserProgress: r.loser_progress,
      winnerEnteredNadir: !!r.winner_entered_nadir,
      loserEnteredNadir: !!r.loser_entered_nadir,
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
