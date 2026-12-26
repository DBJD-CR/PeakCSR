// 单场战报详情: 战绩历史点击回看时, 本地归档未命中才走这里
//
// 只返回"是否命中 + 双方分段", 基础的胜负/ELO/地图信息由 history 列表已有,
// 这样详情接口的响应体很小, 也避免重复查询 settled_matches 两次。
import { jsonResp } from "../lib/http.js";
import { parseCurveArray, parseCurveEventsArray, parseAffStats } from "../lib/splits.js";

export async function handleReportDetail(url, env) {
  const matchKey = (url.searchParams.get("matchKey") || "").trim();
  const steamId = (url.searchParams.get("steamId") || "").trim();
  if (!matchKey) return jsonResp({ ok: false, error: "Missing matchKey" }, 400);
  // steamId 必须提供: 否则任意人凭 matchKey 就能读到他人分段。
  // matchKey 是 "房间号|种子", 对战双方与旁观者都可能知道, 不能当授权凭据。
  if (!steamId) return jsonResp({ ok: false, error: "Missing steamId" }, 400);

  // 分段与攀爬曲线各自独立落库: 以结算行为主表, 两者任一缺失都不影响另一份返回
  const row = await env.DB.prepare(
    `SELECT m.match_key, s.winner_splits, s.loser_splits, s.updated_at,
            c.winner_curve, c.loser_curve, c.winner_events, c.loser_events,
            c.winner_aff_stats, c.loser_aff_stats,
            m.winner_steam_id, m.loser_steam_id,
            m.verify_method, m.end_reason, m.is_void, m.seed_type,
            m.winner_delta, m.loser_delta
     FROM settled_matches m
     LEFT JOIN match_splits s ON s.match_key = m.match_key
     LEFT JOIN match_curves c ON c.match_key = m.match_key
     WHERE m.match_key = ?`,
  )
    .bind(matchKey)
    .first();

  if (!row)
    return jsonResp(
      {
        ok: true,
        found: false,
        splits: [],
        myCurve: [],
        oppCurve: [],
        myEvents: [],
        oppEvents: [],
        myAffStats: null,
        oppAffStats: null,
      },
      200,
    );

  // 请求方必须是这一局的参与者
  if (row.winner_steam_id !== steamId && row.loser_steam_id !== steamId) {
    return jsonResp({ ok: false, error: "Forbidden" }, 403);
  }

  const iAmWinner = row.winner_steam_id === steamId;
  const myRaw = iAmWinner ? row.winner_splits : row.loser_splits;
  const oppRaw = iAmWinner ? row.loser_splits : row.winner_splits;
  const myCurveRaw = iAmWinner ? row.winner_curve : row.loser_curve;
  const oppCurveRaw = iAmWinner ? row.loser_curve : row.winner_curve;
  const myEventsRaw = iAmWinner ? row.winner_events : row.loser_events;
  const oppEventsRaw = iAmWinner ? row.loser_events : row.winner_events;
  const myAffRaw = iAmWinner ? row.winner_aff_stats : row.loser_aff_stats;
  const oppAffRaw = iAmWinner ? row.loser_aff_stats : row.winner_aff_stats;

  // 双方完整性摘要 (各自上报; 只给参与者看, 不在公开接口暴露)
  const { results: integrityRows } = await env.DB.prepare(
    `SELECT submitter_steam_id, exploit_kinds, reason, suspicious, blocking, clock_ratio, flagged_ticks, total_ticks, console_samples
     FROM match_integrity WHERE match_key = ? ORDER BY created_at ASC`,
  )
    .bind(matchKey)
    .all();

  const integrity = (integrityRows || []).map(function (r) {
    return {
      submitterSteamId: String(r.submitter_steam_id || ""),
      exploitKinds: String(r.exploit_kinds || ""),
      consoleSamples: String(r.console_samples || ""),
      reason: String(r.reason || ""),
      suspicious: !!r.suspicious,
      blocking: !!r.blocking,
      clockRatio: Number(r.clock_ratio) || 1,
      flaggedTicks: Number(r.flagged_ticks) || 0,
      totalTicks: Number(r.total_ticks) || 0,
    };
  });

  return jsonResp(
    {
      ok: true,
      found: !!(myRaw && String(myRaw).length > 2),
      meta: {
        verifyMethod: row.verify_method || "",
        endReason: row.end_reason || "",
        isVoid: !!row.is_void,
        seedType: row.seed_type === undefined || row.seed_type === null ? -1 : Number(row.seed_type),
        myDelta: iAmWinner ? row.winner_delta : row.loser_delta,
      },
      integrity,
      // 双方都返回, 回看页可以并列对比
      mySplits: safeParse(myRaw),
      oppSplits: safeParse(oppRaw),
      // 攀爬曲线: [[相对开赛毫秒, 进度千分比], ...]; 旧局没有记录时为空数组
      myCurve: parseCurveArray(myCurveRaw),
      oppCurve: parseCurveArray(oppCurveRaw),
      myEvents: parseCurveEventsArray(myEventsRaw),
      oppEvents: parseCurveEventsArray(oppEventsRaw),
      myAffStats: parseAffStats(myAffRaw),
      oppAffStats: parseAffStats(oppAffRaw),
      updatedAt: row.updated_at || 0,
    },
    200,
  );
}

function safeParse(raw) {
  if (!raw || String(raw).length <= 2) return [];
  try {
    const arr = JSON.parse(String(raw));
    return Array.isArray(arr) ? arr : [];
  } catch (e) {
    return [];
  }
}
