// 历史战绩 (按 match_key 去重)
import { jsonResp } from "../lib/http.js";
import { parseSegmentWeights, deriveBiomeCodeFromSplits } from "../lib/splits.js";
import { isPlaceholderName, repairPlaceholderName } from "../db/players.js";

export async function handleHistory(url, env) {
  const steamId = (url.searchParams.get("steamId") || "").trim();
  if (!steamId) return jsonResp({ ok: false, error: "Missing steamId" }, 400);
  // 历史上限放宽到 500: 战绩回看与平均用时统计都需要长历史
  // 单行只有十几列窄字段, 500 行响应仍在几十 KB 量级, D1 行读取额度可接受
  const limit = Math.min(500, Math.max(1, parseInt(url.searchParams.get("limit") || "100", 10)));
  const beforeMsRaw = parseInt(url.searchParams.get("beforeMs") || "0", 10);
  const beforeMs = Number.isFinite(beforeMsRaw) && beforeMsRaw > 0 ? beforeMsRaw : 0;

  // 拆分 winner / loser 两路分别走 idx_settled_winner / idx_settled_loser 索引有序裁剪,
  // 避免 OR + ORDER BY 退化为临时表全排序; LEFT JOIN 双方档案取昵称/Steam 名
  // beforeMs 游标分页: 只取 settled_at < beforeMs 的更早战绩, 供客户端滚到底按需加载
  const whereExtra = beforeMs > 0 ? " AND settled_at < ?" : "";
  const subBinds =
    beforeMs > 0 ? [steamId, beforeMs, limit, steamId, beforeMs, limit] : [steamId, limit, steamId, limit];
  const { results } = await env.DB.prepare(
    `SELECT s.match_key, s.invite_code, s.seed, s.winner_steam_id, s.loser_steam_id,
            s.winner_delta, s.loser_delta, s.win_elo_before, s.win_elo_after,
            s.lose_elo_before, s.lose_elo_after,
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
              WHEN s.is_void = 0 AND (s.duration_ms > 0 OR (s.winner_progress >= 0.999 AND s.end_reason = 'summit')) THEN 1.0
              ELSE s.winner_progress
            END AS winner_progress,
            s.loser_progress,
            s.winner_entered_nadir, s.loser_entered_nadir,
            s.verify_method, s.is_void, s.settled_at,
            sp.winner_splits, sp.loser_splits,
            wp.nickname AS winner_nickname, wp.player_name AS winner_name,
            lp.nickname AS loser_nickname, lp.player_name AS loser_name
     FROM (
       SELECT * FROM (
         SELECT * FROM settled_matches WHERE winner_steam_id = ?${whereExtra} ORDER BY settled_at DESC LIMIT ?
       )
       UNION ALL
       SELECT * FROM (
         SELECT * FROM settled_matches WHERE loser_steam_id = ?${whereExtra} ORDER BY settled_at DESC LIMIT ?
       )
     ) s
      LEFT JOIN players wp ON wp.steam_id = s.winner_steam_id
      LEFT JOIN players lp ON lp.steam_id = s.loser_steam_id
      LEFT JOIN match_splits sp ON sp.match_key = s.match_key
      ORDER BY s.settled_at DESC LIMIT ?`,
  )
    .bind(...subBinds, limit)
    .all();

  const history = (results || []).map(function (r) {
    const isWinner = r.winner_steam_id === steamId;
    const isVoid = !!r.is_void;
    // 对手展示名: 优先 PCSR 昵称, 回退 Steam 名
    const oppNick = isWinner ? r.loser_nickname : r.winner_nickname;
    const oppName = isWinner ? r.loser_name : r.winner_name;
    const opponentName = (oppNick && String(oppNick).trim()) || String(oppName || "").trim();
    return {
      matchKey: r.match_key,
      inviteCode: r.invite_code,
      seed: r.seed,
      // 作废局显式 won=false
      won: isVoid ? false : isWinner,
      isVoid: isVoid,
      opponentSteamId: isWinner ? r.loser_steam_id : r.winner_steam_id,
      opponentName: opponentName,
      delta: isWinner ? r.winner_delta : r.loser_delta,
      opponentDelta: isVoid ? 0 : isWinner ? r.loser_delta : r.winner_delta,
      eloBefore: isWinner ? r.win_elo_before : r.lose_elo_before,
      eloAfter: isWinner ? r.win_elo_after : r.lose_elo_after,
      opponentEloBefore: isWinner ? r.lose_elo_before : r.win_elo_before,
      opponentEloAfter: isWinner ? r.lose_elo_after : r.win_elo_after,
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
      myProgress: isWinner ? r.winner_progress : r.loser_progress,
      oppProgress: isWinner ? r.loser_progress : r.winner_progress,
      myEnteredNadir: !!(isWinner ? r.winner_entered_nadir : r.loser_entered_nadir),
      oppEnteredNadir: !!(isWinner ? r.loser_entered_nadir : r.winner_entered_nadir),
      verifyMethod: r.verify_method || "",
      // 作废码单独抽出, 模组无需解析 client_void: 前缀即可直接翻译
      voidReason: r.is_void ? extractVoidReason(r.verify_method || "") : "",
      settledAt: r.settled_at,
    };
  });

  // 对手名是占位名时顺手自愈, 让列表下一次刷新就恢复正常
  const repairIds = [];
  for (let i = 0; i < history.length; i++) {
    const h = history[i];
    if (h.opponentSteamId && isPlaceholderName(h.opponentName)) {
      if (repairIds.indexOf(h.opponentSteamId) < 0) repairIds.push(h.opponentSteamId);
    }
  }
  if (repairIds.length > 0) {
    const fixed = new Map();
    await Promise.all(
      repairIds.map(async function (id) {
        const name = await repairPlaceholderName(env.DB, id);
        if (name) fixed.set(id, name);
      }),
    );
    if (fixed.size > 0) {
      for (let i = 0; i < history.length; i++) {
        const h = history[i];
        const n = fixed.get(h.opponentSteamId);
        if (n) h.opponentName = n;
      }
    }
  }

  return jsonResp({ ok: true, history }, 200);
}

function extractVoidReason(verifyMethod) {
  const v = String(verifyMethod || "");
  if (v.startsWith("client_void:")) return v.slice("client_void:".length);
  return v;
}
