// 管理员后门: 人工处理恶意拔线 / 误判纠正
// 需要请求头 X-Admin-Token 与 env.ADMIN_TOKEN 一致
import { jsonResp, matchKey } from "../lib/http.js";
import { constantTimeEqual } from "../lib/crypto.js";
import { modeRollbackColumns, isPlaceholderName } from "../db/players.js";
import { checkPcsrRoomIdentity } from "../lib/vanilla.js";
import rules from "../../../shared/rating-rules.json";

// 与 handlers/pbs.js 保持一致的 PB 物理下限, 避免两处漂移
const MIN_ALLPEAK_MS = 5 * 60 * 1000;
const MIN_ASCENT_MS = 2 * 60 * 1000;

// 回滚时的分数下限直接取规则值, 避免在多处硬编码
function rulesFloor() {
  return Number(rules.elo.clampMin) || 100;
}

export async function handleAdmin(request, body, env) {
  const expected = env && env.ADMIN_TOKEN;
  if (!expected) {
    return jsonResp({ ok: false, error: "Admin API disabled (ADMIN_TOKEN not configured)" }, 403);
  }
  const provided = request.headers.get("X-Admin-Token") || String(body.token || "");
  // 常量时间比较: token 是最强的单点凭据, 不能用会提前返回的 !==
  if (!constantTimeEqual(provided, String(expected))) {
    return jsonResp({ ok: false, error: "Forbidden" }, 403);
  }

  const action = String(body.action || "").trim();
  const note = String(body.note || "")
    .trim()
    .slice(0, 200);
  const now = Date.now();

  if (action === "void") {
    // 作废某场对局并回滚双方分数
    const key =
      String(body.matchKey || "").trim() ||
      matchKey(
        String(body.inviteCode || "")
          .trim()
          .toUpperCase(),
        parseInt(body.seed || "0", 10),
      );
    const row = await env.DB.prepare("SELECT * FROM settled_matches WHERE match_key = ?").bind(key).first();
    if (!row) return jsonResp({ ok: false, error: "Match not found" }, 404);
    if (row.is_void) return jsonResp({ ok: true, status: "already_void" }, 200);

    const results = await voidOneMatch(env, row, now);
    const marker = results && results[2];
    const claimed = !!(marker && marker.meta && marker.meta.changes > 0);
    if (!claimed) {
      return jsonResp({ ok: true, status: "already_void" }, 200);
    }

    // 历史里保留原始增减 (审计可追溯), 作废通过 is_void 判定, 不再清零 delta
    await audit(env, action, JSON.stringify({ key, inviteCode: row.invite_code, seed: row.seed }), note, now);
    return jsonResp({ ok: true, status: "voided", matchKey: key }, 200);
  }

  if (action === "recent") {
    // 列出最近结算的对局, 便于找到要 void 的 match_key
    //
    // verifyMethod 可选过滤: 传 "unverified" 之类可快速筛出无佐证结算的局
    const limit = Math.min(50, Math.max(1, parseInt(body.limit || "20", 10)));
    const verifyMethod = String(body.verifyMethod || "").trim();
    // verifyMethod 支持两种形式:
    //   精确值 (如 reporter_self_win_unverified): 老行为
    //   以 ":" 开头的后缀式 (如 ":flagged_integrity"): 按后缀通配, 一次筛出所有
    //   被完整性标记过的局 —— 这些行的 verify_method 是 "<原方法>:flagged_integrity"
    const useSuffix = verifyMethod && verifyMethod.charAt(0) === ":";
    const sql = useSuffix
      ? `SELECT match_key, invite_code, seed, winner_steam_id, loser_steam_id,
                winner_delta, loser_delta, level_index, ascent, format,
                verify_method, is_void, settled_at
         FROM settled_matches WHERE verify_method LIKE ? ORDER BY settled_at DESC LIMIT ?`
      : verifyMethod
        ? `SELECT match_key, invite_code, seed, winner_steam_id, loser_steam_id,
                  winner_delta, loser_delta, level_index, ascent, format,
                  verify_method, is_void, settled_at
           FROM settled_matches WHERE verify_method = ? ORDER BY settled_at DESC LIMIT ?`
        : `SELECT match_key, invite_code, seed, winner_steam_id, loser_steam_id,
                  winner_delta, loser_delta, level_index, ascent, format,
                  verify_method, is_void, settled_at
           FROM settled_matches ORDER BY settled_at DESC LIMIT ?`;
    const stmt = env.DB.prepare(sql);
    const { results } = await (
      useSuffix
        ? stmt.bind("%" + verifyMethod, limit)
        : verifyMethod
          ? stmt.bind(verifyMethod, limit)
          : stmt.bind(limit)
    ).all();

    const rows = (results || []).map(function (r) {
      return {
        matchKey: r.match_key,
        inviteCode: r.invite_code,
        seed: r.seed,
        winner: r.winner_steam_id,
        loser: r.loser_steam_id,
        winnerDelta: r.winner_delta,
        loserDelta: r.loser_delta,
        levelIndex: r.level_index,
        ascent: r.ascent,
        format: r.format,
        verifyMethod: r.verify_method,
        isVoid: !!r.is_void,
        settledAt: r.settled_at,
      };
    });
    return jsonResp({ ok: true, count: rows.length, matches: rows }, 200);
  }

  if (action === "exploits") {
    // 按漏洞特征筛选 PCSR 封堵补丁的命中记录
    // kind 为空则列出全部命中 (exploit_kinds <> '' 走部分索引)
    const kind = String(body.kind || "").trim();
    const limit = Math.min(100, Math.max(1, parseInt(body.limit || "50", 10)));
    const sql = kind
      ? `SELECT match_key, submitter_steam_id, exploit_kinds, blocking, reason, created_at
         FROM match_integrity WHERE exploit_kinds LIKE ? ORDER BY created_at DESC LIMIT ?`
      : `SELECT match_key, submitter_steam_id, exploit_kinds, blocking, reason, created_at
         FROM match_integrity WHERE exploit_kinds <> '' ORDER BY created_at DESC LIMIT ?`;
    const stmt = env.DB.prepare(sql);
    const { results } = await (kind ? stmt.bind("%" + kind + "%", limit) : stmt.bind(limit)).all();

    const rows = (results || []).map(function (r) {
      return {
        matchKey: r.match_key,
        submitter: r.submitter_steam_id,
        kinds: r.exploit_kinds,
        blocking: !!r.blocking,
        reason: r.reason,
        createdAt: r.created_at,
      };
    });

    // 累犯判定必须基于全表计数, 不能拿上面这一页 (limit 条) 去聚合
    const stats = await env.DB.prepare(
      `SELECT submitter_steam_id AS steamId, COUNT(*) AS hits, MAX(created_at) AS lastAt
       FROM match_integrity WHERE exploit_kinds <> ''
       GROUP BY submitter_steam_id ORDER BY hits DESC LIMIT 200`,
    ).all();

    return jsonResp(
      {
        ok: true,
        count: rows.length,
        byPlayer: stats.results || [],
        records: rows,
      },
      200,
    );
  }

  // 查玩家当前档案 + 战报表里所有声称过的名字
  // 用于判断"名字被写成 Player"到底还能不能救回真名
  if (action === "player") {
    const steamId = String(body.steamId || "").trim();
    if (!steamId) return jsonResp({ ok: false, error: "Missing steamId" }, 400);

    const player = await env.DB.prepare(
      "SELECT steam_id, player_name, nickname, elo, wins, losses FROM players WHERE steam_id = ?",
    )
      .bind(steamId)
      .first();

    // 作为上报方时, 战报表里的 reporter_name 就是他自己填的名字
    const asReporter = await env.DB.prepare(
      `SELECT invite_code, seed, reporter_name AS name, created_at FROM match_reports
       WHERE reporter_steam_id = ? ORDER BY created_at DESC LIMIT 20`,
    )
      .bind(steamId)
      .all();

    // 作为对手时, 别人上报里记录的 opponent_name 是别人看到他的名字
    const asOpponent = await env.DB.prepare(
      `SELECT invite_code, seed, reporter_steam_id, opponent_name AS name, created_at FROM match_reports
       WHERE opponent_steam_id = ? ORDER BY created_at DESC LIMIT 20`,
    )
      .bind(steamId)
      .all();

    return jsonResp(
      {
        ok: true,
        player: player || null,
        asReporter: (asReporter && asReporter.results) || [],
        asOpponent: (asOpponent && asOpponent.results) || [],
      },
      200,
    );
  }

  // 直接修正 player_name: 占位名污染的唯一确定性修复手段
  if (action === "set-player-name") {
    const steamId = String(body.steamId || "").trim();
    const name = String(body.name || "")
      .trim()
      .slice(0, 32);
    if (!steamId || !name) {
      return jsonResp({ ok: false, error: "Missing steamId or name" }, 400);
    }
    if (isPlaceholderName(name)) {
      return jsonResp({ ok: false, error: "Refusing to write a placeholder name" }, 400);
    }
    const p = await env.DB.prepare("SELECT player_name FROM players WHERE steam_id = ?").bind(steamId).first();
    if (!p) return jsonResp({ ok: false, error: "Player not found" }, 404);

    await env.DB.prepare("UPDATE players SET player_name = ?, updated_at = ? WHERE steam_id = ?")
      .bind(name, now, steamId)
      .run();
    await audit(env, action, JSON.stringify({ steamId, before: p.player_name, after: name }), note, now);
    return jsonResp({ ok: true, status: "updated", before: p.player_name, after: name }, 200);
  }

  if (action === "set-elo") {
    const steamId = String(body.steamId || "").trim();
    const elo = parseInt(body.elo, 10);
    if (!steamId || isNaN(elo)) {
      return jsonResp({ ok: false, error: "Missing steamId or elo" }, 400);
    }
    const clamped = Math.max(100, Math.min(5000, elo));
    const p = await env.DB.prepare("SELECT * FROM players WHERE steam_id = ?").bind(steamId).first();
    if (!p) return jsonResp({ ok: false, error: "Player not found" }, 404);

    await env.DB.prepare("UPDATE players SET elo = ?, peak_elo = MAX(peak_elo, ?), updated_at = ? WHERE steam_id = ?")
      .bind(clamped, clamped, now, steamId)
      .run();

    await audit(env, action, JSON.stringify({ steamId, before: p.elo, after: clamped }), note, now);
    return jsonResp({ ok: true, status: "updated", before: p.elo, after: clamped }, 200);
  }

  // 批量清理脏局: 只清新版闸门判定的 not_pcsr_room
  if (action === "purge-non-pcsr") {
    const dryRun = body.dryRun !== false;
    const limit = Math.min(500, Math.max(1, parseInt(body.limit || "200", 10)));

    const q = await env.DB.prepare(
      `SELECT * FROM settled_matches
       WHERE is_void = 0 AND verify_method = 'not_pcsr_room'
       ORDER BY settled_at DESC LIMIT ?`,
    )
      .bind(limit)
      .all();
    const candidates = q.results || [];

    const targets = candidates.map(function (r) {
      return { matchKey: r.match_key, inviteCode: r.invite_code, seed: r.seed, verifyMethod: r.verify_method };
    });
    if (dryRun) {
      return jsonResp({ ok: true, status: "dry_run", count: targets.length, matches: targets }, 200);
    }

    let voided = 0;
    for (const r of candidates) {
      const results = await voidOneMatch(env, r, now);
      const marker = results && results[2];
      if (marker && marker.meta && marker.meta.changes > 0) voided++;
    }
    await audit(env, action, JSON.stringify({ voided, count: targets.length }), note, now);
    return jsonResp({ ok: true, status: "voided", voided, count: targets.length, matches: targets }, 200);
  }

  if (action === "reset" || action === "wipe") {
    // 测试期清库: reset = 清空对局与战绩, wipe = 连同玩家档案一起清空
    if (action === "wipe") {
      await env.DB.batch([
        env.DB.prepare("DELETE FROM settled_matches"),
        env.DB.prepare("DELETE FROM match_reports"),
        env.DB.prepare("DELETE FROM match_splits"),
        env.DB.prepare("DELETE FROM player_pbs"),
        env.DB.prepare("DELETE FROM players"),
      ]);
    } else {
      // reset = 清空对局与战绩, 与 wipe 保持同一清理范围 (玩家档案本身保留)
      await env.DB.batch([
        env.DB.prepare("DELETE FROM settled_matches"),
        env.DB.prepare("DELETE FROM match_reports"),
        env.DB.prepare("DELETE FROM match_splits"),
        env.DB.prepare("DELETE FROM player_pbs"),
        env.DB.prepare(
          `UPDATE players SET wins = 0, losses = 0, draws = 0, streak = 0,
            peak_elo = elo,
            wins_all_peak = 0, losses_all_peak = 0, wins_hardcore = 0, losses_hardcore = 0,
            wins_sprint = 0, losses_sprint = 0, games_all_peak = 0, games_hardcore = 0, games_sprint = 0,
            updated_at = ?`,
        ).bind(now),
      ]);
    }
    await audit(env, action, "{}", note, now);
    return jsonResp({ ok: true, status: action }, 200);
  }

  if (action === "list-pbs") {
    // 查证: 列出某个玩家的 PB, 便于定位要精确删除的 category/subKey
    const steamId = String(body.steamId || "").trim();
    if (!steamId) return jsonResp({ ok: false, error: "Missing steamId" }, 400);
    const { results } = await env.DB.prepare(
      `SELECT category, sub_key, time_ms, level_index, seed, ascent, format, achieved_at
       FROM player_pbs WHERE steam_id = ? ORDER BY category, sub_key`,
    )
      .bind(steamId)
      .all();
    return jsonResp({ ok: true, steamId, count: (results || []).length, pbs: results || [] }, 200);
  }

  if (action === "delete-pb") {
    // 精确删除某玩家某一条 PB (category + subKey), 用于清理脏记录根因
    //
    // 与 purge-bad-pbs 的区别: 后者按"物理下限"批量扫, 只能清"明显不可能"的值;
    // steamId 必填, 避免误伤全服; subKey 可选, 不传则删该 category 下的全部。
    const steamId = String(body.steamId || "").trim();
    const category = parseInt(body.category, 10);
    if (!steamId || isNaN(category)) {
      return jsonResp({ ok: false, error: "Missing steamId or category" }, 400);
    }
    let result;
    if (body.subKey === undefined || body.subKey === null || body.subKey === "") {
      result = await env.DB.prepare("DELETE FROM player_pbs WHERE steam_id = ? AND category = ?")
        .bind(steamId, category)
        .run();
    } else {
      const subKey = parseInt(body.subKey, 10);
      if (isNaN(subKey)) return jsonResp({ ok: false, error: "Invalid subKey" }, 400);
      result = await env.DB.prepare("DELETE FROM player_pbs WHERE steam_id = ? AND category = ? AND sub_key = ?")
        .bind(steamId, category, subKey)
        .run();
    }
    const deleted = Number(result && result.meta ? result.meta.changes : 0) || 0;
    await audit(
      env,
      action,
      JSON.stringify({
        steamId,
        category,
        subKey: body.subKey === undefined ? "*" : body.subKey,
        deleted,
      }),
      note,
      now,
    );
    return jsonResp({ ok: true, status: "deleted", deleted }, 200);
  }

  if (action === "purge-bad-pbs") {
    // 清理历史缺陷遗留的脏 PB。
    //   category 0 = 全山, 5 分钟以内不可能是真成绩
    //   category 1 = 天阶, 2 分钟以内同理
    // 只删"低于物理下限"的记录; 有能力的玩家真打出来的快成绩不会被误删。
    // steamId 可选: 传了就只清这个人, 不传则全服扫描。
    const steamId = String(body.steamId || "").trim();
    const sql = steamId
      ? `DELETE FROM player_pbs
         WHERE steam_id = ?
           AND ((category = 0 AND time_ms < ?) OR (category = 1 AND time_ms < ?))`
      : `DELETE FROM player_pbs
         WHERE (category = 0 AND time_ms < ?) OR (category = 1 AND time_ms < ?)`;
    const stmt = env.DB.prepare(sql);
    const result = await (
      steamId ? stmt.bind(steamId, MIN_ALLPEAK_MS, MIN_ASCENT_MS) : stmt.bind(MIN_ALLPEAK_MS, MIN_ASCENT_MS)
    ).run();

    const deleted = Number(result && result.meta ? result.meta.changes : 0) || 0;
    await audit(env, action, JSON.stringify({ steamId: steamId || "*", deleted }), note, now);
    return jsonResp({ ok: true, status: "purged", deleted, steamId: steamId || "*" }, 200);
  }

  return jsonResp({ ok: false, error: "Unknown action: " + action }, 400);
}

// 单场作废的回滚批次 (void 与批量清理共用)
//
// 四项要点:
//   1) ELO 恢复成 win_elo_before, 而不是"当前值减 delta"
//      对局之后玩家可能又打了几局, 直接减 delta 会把后面的局一起算错
//      win_elo_after 比对保证只回滚"仍停在结算结果上"的档案, 天然幂等
//   2) peak_elo 只在"峰值恰好等于这次结算结果"时回落, 否则保留后面创下的更高峰值
//   3) 连胜同样恢复成结算前的快照, 不做加减近似
//   4) 胜负场次/分赛制计数与 games_* 一并回退
//
// 连胜快照列为空的旧行 (加列之前的历史数据) 回落成占位: streak 按方向加减,
// best_streak 不动 —— 宁可少改, 也不能凭空造一个最长连胜出来
function voidOneMatch(env, row, now) {
  const key = row.match_key;
  const winMode = modeRollbackColumns(row.format, "wins");
  const loseMode = modeRollbackColumns(row.format, "losses");
  // 守卫引用 is_void = 0: 重复请求时整段回滚自动变成 no-op
  const guardSql = "EXISTS (SELECT 1 FROM settled_matches WHERE match_key = ? AND is_void = 0)";
  const winBefore = Number(row.win_elo_before) || 0;
  const winAfter = Number(row.win_elo_after) || 0;
  const loseBefore = Number(row.lose_elo_before) || 0;
  const loseAfter = Number(row.lose_elo_after) || 0;
  // null 表示这行产生于加列之前, 没有可用的连胜快照
  const winStreakSnap =
    row.win_streak_before === null || row.win_streak_before === undefined ? null : Number(row.win_streak_before);
  const loseStreakSnap =
    row.lose_streak_before === null || row.lose_streak_before === undefined ? null : Number(row.lose_streak_before);
  const winBestSnap =
    row.win_best_streak_before === null || row.win_best_streak_before === undefined
      ? null
      : Number(row.win_best_streak_before);

  const winStreakExpr = winStreakSnap === null ? "CASE WHEN streak > 0 THEN streak - 1 ELSE 0 END" : "?";
  const winBestExpr = winBestSnap === null ? "best_streak" : "MAX(?, best_streak)";
  const loseStreakExpr = loseStreakSnap === null ? "CASE WHEN streak < 0 THEN streak + 1 ELSE 0 END" : "?";

  const winArgs = [
    winAfter,
    winAfter,
    winBefore,
    Number(row.winner_delta) || 0,
    winAfter,
    winAfter,
    winBefore,
    winBefore,
  ];
  if (winStreakSnap !== null) winArgs.push(winStreakSnap);
  if (winBestSnap !== null) winArgs.push(Math.max(0, winBestSnap));
  winArgs.push(now, row.winner_steam_id, key);

  const loseArgs = [
    loseAfter,
    loseAfter,
    loseBefore,
    Number(row.loser_delta) || 0,
    loseAfter,
    loseAfter,
    loseBefore,
    loseBefore,
  ];
  if (loseStreakSnap !== null) loseArgs.push(loseStreakSnap);
  loseArgs.push(now, row.loser_steam_id, key);

  return env.DB.batch([
    env.DB.prepare(
      `UPDATE players SET
        elo = CASE WHEN ? > 0 AND elo = ? THEN ? ELSE MAX(${rulesFloor()}, elo - ?) END,
        peak_elo = CASE WHEN ? > 0 AND peak_elo = ? THEN MAX(?, ?) ELSE peak_elo END,
        wins = MAX(0, wins - 1),
        streak = ${winStreakExpr},
        best_streak = ${winBestExpr},
        ${winMode}, updated_at = ? WHERE steam_id = ? AND ${guardSql}`,
    ).bind(...winArgs),
    env.DB.prepare(
      `UPDATE players SET
        elo = CASE WHEN ? > 0 AND elo = ? THEN ? ELSE MAX(${rulesFloor()}, elo - ?) END,
        peak_elo = CASE WHEN ? > 0 AND peak_elo = ? THEN MAX(?, ?) ELSE peak_elo END,
        losses = MAX(0, losses - 1),
        streak = ${loseStreakExpr},
        ${loseMode}, updated_at = ? WHERE steam_id = ? AND ${guardSql}`,
    ).bind(...loseArgs),
    env.DB.prepare("UPDATE settled_matches SET is_void = 1 WHERE match_key = ? AND is_void = 0").bind(key),
    // 作废局的分段一并清掉: 否则会出现"已作废但战报还能点开"的鬼数据
    env.DB.prepare("DELETE FROM match_splits WHERE match_key = ?").bind(key),
  ]);
}

async function audit(env, action, payload, note, now) {
  try {
    await env.DB.prepare("INSERT INTO admin_audit (action, payload, note, created_at) VALUES (?, ?, ?, ?)")
      .bind(action, payload, note || "", now)
      .run();
  } catch (e) {
    // 留痕失败不影响主流程
  }
}
