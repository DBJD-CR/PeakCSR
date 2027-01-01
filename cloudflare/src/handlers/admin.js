// 管理员后门: 人工处理恶意拔线 / 误判纠正
// 需要请求头 X-Admin-Token 与 env.ADMIN_TOKEN 一致
import { jsonResp, matchKey } from "../lib/http.js";
import { constantTimeEqual } from "../lib/crypto.js";
import { modeRollbackColumns, isPlaceholderName, invalidateNameRepairCache } from "../db/players.js";
import { sanitizeNickname, sanitizePlayerName } from "../domain/nickname.js";
import { sendPlayerMessage } from "./inbox.js";
import { settleEloOnDb } from "../db/settlement.js";
import { calculateSettlementOutcome, evaluateAntiBoostWeight } from "../domain/rating.js";
import rules from "../../../shared/rating-rules.json";

// 与 handlers/pbs.js 保持一致的 PB 物理下限, 避免两处漂移
const MIN_ALLPEAK_MS = 5 * 60 * 1000;
const MIN_ASCENT_MS = 5 * 60 * 1000;
const MIN_TIME_MS = 60 * 1000;

// 17 位数字 SteamID 校验 (与 lib/http.js 的 isValidSteamId 同口径)
function isValidSteamIdLocal(v) {
  return /^\d{17}$/.test(String(v || "").trim());
}

// 回滚时的分数上下限直接取规则值, 避免在多处硬编码
function rulesFloor() {
  return Number(rules.elo.clampMin) || 100;
}

function rulesCeiling() {
  return Number(rules.elo.clampMax) || 5000;
}

// format -> 分赛制列后缀, 与 db/players.js 的 MODE_TABLE 保持一致
function modeSuffixOf(format) {
  if (Number(format) === 1) return "hardcore";
  if (Number(format) === 2) return "sprint";
  return "all_peak";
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

  // 批量作废: 严格按 settled_at 从新到旧回滚, 保证 voidOneMatch 的"无后续对局"守卫逐场满足
  if (action === "void-batch") {
    const dryRun = body.dryRun !== false;
    const limit = Math.min(500, Math.max(1, parseInt(body.limit || "200", 10)));
    let sql = `SELECT * FROM settled_matches WHERE is_void = 0`;
    const binds = [];
    if (Array.isArray(body.matchKeys) && body.matchKeys.length > 0) {
      const keys = body.matchKeys.map(String).slice(0, limit);
      sql += ` AND match_key IN (${keys
        .map(function () {
          return "?";
        })
        .join(",")})`;
      for (const k of keys) binds.push(k);
    } else if (Array.isArray(body.steamIds) && body.steamIds.length >= 2) {
      const ids = body.steamIds.map(String).filter(isValidSteamIdLocal).slice(0, 10);
      if (ids.length < 2) return jsonResp({ ok: false, error: "steamIds must be valid 17-digit SteamIDs" }, 400);
      // 默认只回滚这些玩家彼此之间的交手, includeOthers:true 才扩大到他们与任何对手的对局
      const pairConds = [];
      for (let i = 0; i < ids.length; i++) {
        for (let j = i + 1; j < ids.length; j++) {
          pairConds.push(
            "((winner_steam_id = ? AND loser_steam_id = ?) OR (winner_steam_id = ? AND loser_steam_id = ?))",
          );
          binds.push(ids[i], ids[j], ids[j], ids[i]);
        }
      }
      sql += ` AND (${pairConds.join(" OR ")})`;
      if (body.includeOthers === true) {
        sql = `SELECT * FROM settled_matches WHERE is_void = 0 AND (winner_steam_id IN (${ids
          .map(function () {
            return "?";
          })
          .join(",")}) OR loser_steam_id IN (${ids
          .map(function () {
            return "?";
          })
          .join(",")}))`;
        binds.length = 0;
        for (const id of ids) binds.push(id, id);
      }
    } else {
      return jsonResp({ ok: false, error: "matchKeys or steamIds (>=2) required" }, 400);
    }
    if (body.sinceMs) {
      sql += " AND settled_at >= ?";
      binds.push(parseInt(body.sinceMs, 10) || 0);
    }
    if (body.untilMs) {
      sql += " AND settled_at <= ?";
      binds.push(parseInt(body.untilMs, 10) || 0);
    }
    sql += " ORDER BY settled_at DESC LIMIT ?";
    binds.push(limit);

    const q = await env.DB.prepare(sql)
      .bind(...binds)
      .all();
    const candidates = q.results || [];
    const targets = candidates.map(function (r) {
      return {
        matchKey: r.match_key,
        settledAt: r.settled_at,
        winner: r.winner_steam_id,
        loser: r.loser_steam_id,
        winnerEloBefore: r.win_elo_before,
        loserEloBefore: r.lose_elo_before,
      };
    });
    if (dryRun) {
      return jsonResp({ ok: true, status: "dry_run", count: targets.length, matches: targets }, 200);
    }

    let voided = 0;
    const failed = [];
    for (const row of candidates) {
      try {
        const results = await voidOneMatch(env, row, now);
        const marker = results && results[2];
        if (marker && marker.meta && marker.meta.changes > 0) voided++;
      } catch (e) {
        failed.push({ matchKey: row.match_key, error: String((e && e.message) || e) });
      }
    }
    await audit(env, action, JSON.stringify({ requested: targets.length, voided, failed: failed.length }), note, now);
    return jsonResp(
      { ok: failed.length === 0, status: "voided", voided, count: targets.length, failed, matches: targets },
      failed.length ? 207 : 200,
    );
  }

  // 给指定玩家发系统邮件到游戏内收件箱 (只投递通知, 不施加封禁或冷却)
  if (action === "send-message") {
    const steamId = String(body.steamId || "").trim();
    if (!isValidSteamIdLocal(steamId)) {
      return jsonResp({ ok: false, error: "Invalid steamId" }, 400);
    }
    const title = String(body.title || "")
      .trim()
      .slice(0, 80);
    const bodyText = String(body.body || body.message || "")
      .trim()
      .slice(0, 4000);
    if (!title || !bodyText) {
      return jsonResp({ ok: false, error: "title and body required" }, 400);
    }
    const type =
      String(body.type || "WARNING")
        .trim()
        .toUpperCase()
        .slice(0, 24) || "WARNING";
    const markdown = body.markdown === true;
    const expiresInDays = Number(body.expiresInDays || 0);
    const expiresAt = expiresInDays > 0 ? now + Math.min(365, expiresInDays) * 86400000 : 0;
    const id = "msg_" + now.toString(36) + "_" + Math.random().toString(36).slice(2, 8);
    await sendPlayerMessage(env, { id, steamId, title, body: bodyText, type, markdown, now, expiresAt });
    await audit(env, action, JSON.stringify({ id, steamId, title, type, expiresAt }), note, now);
    return jsonResp({ ok: true, status: "sent", id, steamId, expiresAt }, 200);
  }

  if (action === "list-messages") {
    const steamId = String(body.steamId || "").trim();
    const sql = steamId
      ? "SELECT * FROM player_messages WHERE steam_id = ? ORDER BY created_at DESC LIMIT 50"
      : "SELECT * FROM player_messages ORDER BY created_at DESC LIMIT 50";
    const stmt = env.DB.prepare(sql);
    const { results } = await (steamId ? stmt.bind(steamId) : stmt).all();
    return jsonResp({ ok: true, count: (results || []).length, messages: results || [] }, 200);
  }

  // 试算: 用与 settleEloOnDb 完全相同的公式预测这局会怎么算, 一行不写
  if (action === "preview") {
    const winnerId = String(body.winnerSteamId || "").trim();
    const loserId = String(body.loserSteamId || "").trim();
    if (!winnerId || !loserId || winnerId === loserId) {
      return jsonResp({ ok: false, error: "winnerSteamId / loserSteamId required" }, 400);
    }
    const format = body.format === undefined ? 0 : Math.max(0, Math.min(2, parseInt(body.format, 10) || 0));
    const ascent = body.ascent === undefined ? 0 : Math.max(-1, Math.min(8, parseInt(body.ascent, 10) || 0));
    const playstyle = body.playstyle === undefined ? 0 : Math.max(0, Math.min(2, parseInt(body.playstyle, 10) || 0));
    const route = body.route === undefined ? 0 : Math.max(0, Math.min(11, parseInt(body.route, 10) || 0));
    const winProg = body.winnerProgress === undefined ? 1 : Number(body.winnerProgress);
    const loseProg = body.loserProgress === undefined ? 0 : Number(body.loserProgress);
    const winNadir = body.winnerEnteredNadir === true || body.winnerEnteredNadir === 1;
    const loseNadir = body.loserEnteredNadir === true || body.loserEnteredNadir === 1;

    const w = await env.DB.prepare("SELECT * FROM players WHERE steam_id = ?").bind(winnerId).first();
    const l = await env.DB.prepare("SELECT * FROM players WHERE steam_id = ?").bind(loserId).first();
    if (!w || !l) return jsonResp({ ok: false, error: "Player profile missing" }, 404);

    const weights = await evaluateAntiBoostWeight(env.DB, winnerId, loserId, w.elo, l.elo);
    const outcome = calculateSettlementOutcome(
      w,
      l,
      format,
      ascent,
      route,
      winProg,
      loseProg,
      weights,
      playstyle,
      winNadir,
      loseNadir,
    );

    return jsonResp(
      {
        ok: true,
        dryRun: true,
        winner: {
          steamId: winnerId,
          name: w.player_name,
          eloBefore: w.elo,
          eloAfter: outcome.newWinElo,
          delta: outcome.winAppliedDelta,
          base: outcome.winBase,
          bonus: outcome.winBonus,
          minWin: outcome.winMin,
          antiBoostWeight: outcome.winWeight,
          k: outcome.winK,
          placement: outcome.winIsPlacement,
        },
        loser: {
          steamId: loserId,
          name: l.player_name,
          eloBefore: l.elo,
          eloAfter: outcome.newLoseElo,
          delta: outcome.loseAppliedDelta,
          base: outcome.loseBase,
          bonus: outcome.loseBonus,
          minLose: outcome.loseMin,
          antiBoostWeight: outcome.loseWeight,
          k: outcome.loseK,
          placement: outcome.loseIsPlacement,
        },
        modeMultiplier: outcome.mult,
        inputs: { format, ascent, route, winnerProgress: winProg, loserProgress: loseProg },
      },
      200,
    );
  }

  // 体检: 一局的全量现场 (结算行 + 双方档案 + 两份上报 + 分段 + 完整性)
  if (action === "inspect") {
    const key =
      String(body.matchKey || "").trim() ||
      matchKey(
        String(body.inviteCode || "")
          .trim()
          .toUpperCase(),
        parseInt(body.seed || "0", 10),
      );
    const settled = await env.DB.prepare("SELECT * FROM settled_matches WHERE match_key = ?").bind(key).first();
    const reports = await env.DB.prepare(
      `SELECT reporter_steam_id, opponent_steam_id, reporter_name, opponent_name, winner_steam_id,
              duration_ms, reporter_progress, opponent_progress, is_void, created_at
       FROM match_reports WHERE invite_code = ? AND seed = ? ORDER BY created_at DESC`,
    )
      .bind(
        settled ? settled.invite_code : String(body.inviteCode || "").toUpperCase(),
        settled ? settled.seed : parseInt(body.seed || "0", 10),
      )
      .all();
    const splitRow = await env.DB.prepare("SELECT * FROM match_splits WHERE match_key = ?").bind(key).first();
    const integrity = await env.DB.prepare(
      "SELECT submitter_steam_id, suspicious, blocking, reason, exploit_kinds, console_events, console_samples, clock_ratio, clock_mismatch_ticks, force_win_events, created_at FROM match_integrity WHERE match_key = ?",
    )
      .bind(key)
      .all();

    const ids = [];
    if (settled) {
      if (settled.winner_steam_id) ids.push(settled.winner_steam_id);
      if (settled.loser_steam_id) ids.push(settled.loser_steam_id);
    }
    for (const r of reports.results || []) {
      if (ids.indexOf(r.reporter_steam_id) < 0) ids.push(r.reporter_steam_id);
      if (ids.indexOf(r.opponent_steam_id) < 0) ids.push(r.opponent_steam_id);
    }
    const players = [];
    for (const id of ids) {
      const p = await env.DB.prepare("SELECT * FROM players WHERE steam_id = ?").bind(id).first();
      if (p) players.push(p);
    }

    return jsonResp(
      {
        ok: true,
        matchKey: key,
        settled: settled || null,
        players,
        reports: reports.results || [],
        splits: splitRow
          ? { winnerSplits: String(splitRow.winner_splits || ""), loserSplits: String(splitRow.loser_splits || "") }
          : null,
        integrity: integrity.results || [],
      },
      200,
    );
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

  if (action === "integrity") {
    // 列出所有可疑完整性记录 (含 console_event / clock_mismatch 等未带 exploit_kinds 的软标记)
    const steamId = String(body.steamId || "").trim();
    const limit = Math.min(200, Math.max(1, parseInt(body.limit || "50", 10)));
    const where = steamId ? "WHERE mi.suspicious = 1 AND mi.submitter_steam_id = ?" : "WHERE mi.suspicious = 1";
    const stmt = env.DB.prepare(
      `SELECT mi.match_key, mi.submitter_steam_id, COALESCE(p.player_name, '') AS player_name,
              mi.reason, mi.exploit_kinds, mi.console_events, mi.console_samples, mi.clock_ratio,
              mi.blocking, mi.created_at, COALESCE(s.is_void, -1) AS is_void, COALESCE(s.verify_method, '') AS verify_method
       FROM match_integrity mi
       LEFT JOIN players p ON p.steam_id = mi.submitter_steam_id
       LEFT JOIN settled_matches s ON s.match_key = mi.match_key
       ${where} ORDER BY mi.created_at DESC LIMIT ?`,
    );
    const { results } = await (steamId ? stmt.bind(steamId, limit) : stmt.bind(limit)).all();
    return jsonResp({ ok: true, count: (results || []).length, records: results || [] }, 200);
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

  // 直接修正某人的 PCSR 昵称
  //
  // 与玩家侧 POST /api/profile 的区别:
  //   - 不走签名, 靠 ADMIN_TOKEN 鉴权
  //   - 不受 31 天冷却约束 (运营需要立刻改掉冒名昵称)
  //   - nickname 传空串表示清空, 回退到 Steam 名
  //   - 默认仍做跨命名空间占用检查, 传 force:true 可跳过 (处理"两边互相占着"的死结)
  if (action === "set-nickname") {
    const steamId = String(body.steamId || "").trim();
    if (!steamId) return jsonResp({ ok: false, error: "Missing steamId" }, 400);

    const p = await env.DB.prepare(
      "SELECT steam_id, player_name, nickname, nickname_updated_at FROM players WHERE steam_id = ?",
    )
      .bind(steamId)
      .first();
    if (!p) return jsonResp({ ok: false, error: "Player not found" }, 404);

    // 空串 = 清空昵称; 其余照玩家侧同一套白名单规则清洗
    const raw = body.nickname === undefined || body.nickname === null ? "" : String(body.nickname);
    const nickname = raw.trim() === "" ? "" : sanitizeNickname(raw);
    if (raw.trim() !== "" && nickname === "") {
      return jsonResp({ ok: false, error: "Nickname rejected by whitelist (2-16 chars)" }, 400);
    }

    // 占用检查与玩家侧同口径: nickname 与 player_name 的并集
    // 占位名 (Player / Unknown 之类) 不能算"已被占用", 否则谁都取不了这些常见词
    if (nickname !== "" && body.force !== true && !isPlaceholderName(nickname)) {
      const taken = await env.DB.prepare(
        `SELECT steam_id, player_name, nickname FROM players
         WHERE steam_id <> ?
           AND (nickname = ? COLLATE NOCASE
                OR (player_name = ? COLLATE NOCASE
                    AND LOWER(TRIM(player_name)) NOT IN ('player','opponent','unknown','n/a')))
         LIMIT 1`,
      )
        .bind(steamId, nickname, nickname)
        .first();
      if (taken) {
        return jsonResp(
          {
            ok: false,
            error: "Nickname already taken",
            takenBy: { steamId: taken.steam_id, playerName: taken.player_name, nickname: taken.nickname },
            hint: "确认要强行覆盖时传 force:true",
          },
          409,
        );
      }
    }

    // 重置冷却窗口: 运营改完之后用户不该被冷却锁住
    const resetCooldown = body.resetCooldown !== false;
    const sets = ["nickname = ?", "updated_at = ?"];
    const binds = [nickname, now];
    if (resetCooldown) {
      sets.push("nickname_updated_at = ?");
      binds.push(0);
    }
    binds.push(steamId);

    try {
      await env.DB.prepare("UPDATE players SET " + sets.join(", ") + " WHERE steam_id = ?")
        .bind(...binds)
        .run();
    } catch (e) {
      const msg = String((e && e.message) || e);
      if (msg.indexOf("UNIQUE") >= 0) {
        return jsonResp({ ok: false, error: "Nickname already taken (unique index)" }, 409);
      }
      throw e;
    }

    await audit(
      env,
      action,
      JSON.stringify({
        steamId,
        before: p.nickname || "",
        after: nickname,
        resetCooldown,
        forced: body.force === true,
      }),
      note,
      now,
    );
    return jsonResp(
      { ok: true, status: "updated", steamId, before: p.nickname || "", after: nickname, cooldownReset: resetCooldown },
      200,
    );
  }

  // 直接修正 player_name: 占位名污染的唯一确定性修复手段
  if (action === "set-player-name") {
    const steamId = String(body.steamId || "").trim();
    const name = sanitizePlayerName(body.name, "");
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
    invalidateNameRepairCache(steamId);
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

  // 把一局作废记录按真实赛果重新结算
  if (action === "restore") {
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
    if (row.is_void === 0) return jsonResp({ ok: false, error: "Match is not void" }, 409);
    if (row.verify_method && String(row.verify_method).indexOf(":restored") >= 0) {
      return jsonResp({ ok: false, error: "Already restored" }, 409);
    }

    const winnerId = String(body.winnerSteamId || "").trim();
    const loserId = String(body.loserSteamId || "").trim();
    if (!winnerId || !loserId || winnerId === loserId) {
      return jsonResp({ ok: false, error: "winnerSteamId / loserSteamId required" }, 400);
    }

    // 防串局: 双方必须出现在这局的原始记录里
    const known = new Set([row.winner_steam_id, row.loser_steam_id]);
    const repRows = await env.DB.prepare(
      "SELECT reporter_steam_id, opponent_steam_id FROM match_reports WHERE invite_code = ? AND seed = ?",
    )
      .bind(row.invite_code, row.seed)
      .all();
    for (const r of repRows.results || []) {
      known.add(r.reporter_steam_id);
      known.add(r.opponent_steam_id);
    }
    // allowUnlisted: 允许"真实一方不在原始记录里"
    if (!known.has(winnerId) || !known.has(loserId)) {
      if (body.allowUnlisted !== true) {
        const missing = !known.has(winnerId) ? winnerId : loserId;
        return jsonResp(
          {
            ok: false,
            error: "Participants do not belong to this match",
            missing,
            known: Array.from(known),
            hint: "若确认此人就是真实对手(例如作废行由第三方写入), 传 allowUnlisted:true 放行",
          },
          400,
        );
      }
    }

    // 串局闸门: 作废时刻之后若任何一方还有正常结算, 当前 ELO 就不等于本局赛前分,
    // settleEloOnDb 会把后面几局一起算错。必须显式确认才放行
    if (body.force !== true) {
      const later = await env.DB.prepare(
        `SELECT match_key, settled_at FROM settled_matches
         WHERE settled_at > ? AND is_void = 0 AND (winner_steam_id IN (?, ?) OR loser_steam_id IN (?, ?))
         ORDER BY settled_at ASC LIMIT 1`,
      )
        .bind(row.settled_at, winnerId, loserId, winnerId, loserId)
        .first();
      if (later) {
        return jsonResp(
          {
            ok: false,
            error: "Later settled matches exist - restoring now would corrupt following matches",
            conflict: later,
            hint: "传 force:true 表示已确认按当前分重算 (后续局不会自动补偿)",
          },
          409,
        );
      }
    }

    const w = await env.DB.prepare("SELECT * FROM players WHERE steam_id = ?").bind(winnerId).first();
    const l = await env.DB.prepare("SELECT * FROM players WHERE steam_id = ?").bind(loserId).first();
    if (!w || !l) return jsonResp({ ok: false, error: "Player profile missing" }, 404);

    let durationMs = parseInt(body.durationMs, 10);
    if (!Number.isFinite(durationMs) || durationMs < 0) durationMs = 0;
    // 赛制/难度/路线允许覆盖
    const fmt = body.format === undefined ? row.format : Math.max(0, Math.min(2, parseInt(body.format, 10) || 0));
    const asc = body.ascent === undefined ? row.ascent : Math.max(-1, Math.min(8, parseInt(body.ascent, 10) || 0));
    const rt = body.route === undefined ? row.route : Math.max(0, Math.min(11, parseInt(body.route, 10) || 0));
    const lvl = body.levelIndex === undefined ? row.level_index : parseInt(body.levelIndex, 10);
    const winProg = body.winnerProgress === undefined ? 1 : Number(body.winnerProgress);
    // 与 report.js 同口径: 胜者未登顶完赛时不落完赛用时
    if (winProg < 0.999) durationMs = 0;
    const loseProg = body.loserProgress === undefined ? 0 : Number(body.loserProgress);
    const winSplits = typeof body.winnerSplits === "string" ? body.winnerSplits : "";
    const loseSplits = typeof body.loserSplits === "string" ? body.loserSplits : "";
    const verifyMethod = String(body.verifyMethod || "admin_restored").slice(0, 40) + ":restored";

    // 先删作废行: settleEloOnDb 用普通 INSERT, 主键冲突会让整批回滚
    await env.DB.prepare("DELETE FROM settled_matches WHERE match_key = ? AND is_void = 1").bind(key).run();

    let settlement;
    try {
      settlement = await settleEloOnDb(
        env.DB,
        key,
        row.invite_code,
        row.seed,
        winnerId,
        body.winnerName || w.player_name,
        w.elo,
        loserId,
        body.loserName || l.player_name,
        l.elo,
        lvl,
        asc,
        fmt,
        rt,
        durationMs,
        winProg,
        loseProg,
        verifyMethod,
        Date.now(),
        winSplits,
        loseSplits,
        row.playstyle || 0,
        row.seed_type === undefined || row.seed_type === null ? -1 : row.seed_type,
        !!row.winner_entered_nadir,
        !!row.loser_entered_nadir,
      );
    } catch (err) {
      // 作废行已删, 失败必须放回去, 否则这局会从历史里彻底消失
      await env.DB.prepare(
        `INSERT OR IGNORE INTO settled_matches
         (match_key, invite_code, seed, winner_steam_id, loser_steam_id, winner_delta, loser_delta,
          win_elo_before, win_elo_after, lose_elo_before, lose_elo_after,
          win_streak_before, lose_streak_before, level_index, ascent, format, route,
          duration_ms, winner_progress, loser_progress, verify_method, is_void, settled_at, seed_type)
         VALUES (?, ?, ?, ?, ?, 0, 0, ?, ?, ?, ?, NULL, NULL, ?, ?, ?, ?, ?, ?, ?, ?, 1, ?, ?)`,
      )
        .bind(
          key,
          row.invite_code,
          row.seed,
          row.winner_steam_id,
          row.loser_steam_id,
          Number(row.win_elo_before) || 0,
          Number(row.win_elo_before) || 0,
          Number(row.lose_elo_before) || 0,
          Number(row.lose_elo_before) || 0,
          row.level_index,
          row.ascent,
          row.format,
          row.route,
          Number(row.duration_ms) || 0,
          Number(row.winner_progress) || 0,
          Number(row.loser_progress) || 0,
          row.verify_method,
          row.settled_at,
          row.seed_type === undefined || row.seed_type === null ? -1 : row.seed_type,
        )
        .run();
      return jsonResp({ ok: false, error: "Settlement failed: " + (err && err.message ? err.message : err) }, 500);
    }

    const restored = await env.DB.prepare("SELECT * FROM settled_matches WHERE match_key = ?").bind(key).first();
    await audit(
      env,
      action,
      JSON.stringify({
        key,
        winnerId,
        loserId,
        before: { w: w.elo, l: l.elo },
        after: restored,
        settlement,
      }),
      note,
      now,
    );
    return jsonResp({ ok: true, status: "restored", matchKey: key, settlement, row: restored }, 200);
  }

  // 精确重放一条 ELO 链: 以指定局为起点, 恢复该局并按 settled_at 顺序重算所有受影响后续局
  if (action === "replay-elo-chain") {
    const startKey =
      String(body.matchKey || "").trim() ||
      matchKey(
        String(body.inviteCode || "")
          .trim()
          .toUpperCase(),
        parseInt(body.seed || "0", 10),
      );
    const startRow = await env.DB.prepare("SELECT * FROM settled_matches WHERE match_key = ?").bind(startKey).first();
    if (!startRow) return jsonResp({ ok: false, error: "Match not found" }, 404);
    if (!startRow.is_void && body.force !== true) {
      return jsonResp({ ok: false, error: "Start match is not void; pass force:true to replay anyway" }, 409);
    }

    const afterRows = await env.DB.prepare(
      "SELECT * FROM settled_matches WHERE settled_at > ? AND is_void = 0 ORDER BY settled_at ASC",
    )
      .bind(startRow.settled_at)
      .all();
    const participantIds = new Set([startRow.winner_steam_id, startRow.loser_steam_id]);
    const chainRows = [];
    for (const r of afterRows.results || []) {
      if (participantIds.has(r.winner_steam_id) || participantIds.has(r.loser_steam_id)) {
        chainRows.push(r);
        participantIds.add(r.winner_steam_id);
        participantIds.add(r.loser_steam_id);
      }
    }
    const idList = Array.from(participantIds);
    const chainKeys = [startKey, ...chainRows.map((r) => r.match_key)];

    const snapshots = await buildReplaySnapshots(env, startRow, chainRows, idList);
    const replayRows = [
      {
        ...startRow,
        is_void: 0,
        verify_method: String(body.verifyMethod || "admin_restore_false_exploit").slice(0, 40) + ":restored",
      },
      ...chainRows,
    ];
    const dryRun = body.dryRun !== false;

    if (dryRun) {
      const sim = await simulateReplay(env, snapshots, replayRows, chainKeys);
      await audit(
        env,
        action,
        JSON.stringify({ startKey, dryRun: true, chain: chainKeys, results: sim.results }),
        note,
        now,
      );
      return jsonResp(
        {
          ok: true,
          status: "dry_run",
          startKey,
          chain: chainKeys,
          results: sim.results,
          playersBefore: idList.map((id) => pickPlayerStats(snapshots.get(id))),
          playersAfter: idList.map((id) => pickPlayerStats(sim.finalPlayers.get(id))),
        },
        200,
      );
    }

    const backupRows = await env.DB.prepare(
      `SELECT * FROM settled_matches WHERE match_key IN (${chainKeys.map(() => "?").join(",")})`,
    )
      .bind(...chainKeys)
      .all();
    const backupPlayers = await env.DB.prepare(
      `SELECT * FROM players WHERE steam_id IN (${idList.map(() => "?").join(",")})`,
    )
      .bind(...idList)
      .all();

    const previewSnapshots = new Map(idList.map((id) => [id, { ...snapshots.get(id) }]));
    let results;
    try {
      await env.DB.prepare(`DELETE FROM settled_matches WHERE match_key IN (${chainKeys.map(() => "?").join(",")})`)
        .bind(...chainKeys)
        .run();
      for (const id of idList) {
        await writePlayerSnapshot(env, snapshots.get(id), now);
      }

      results = [];
      for (const row of replayRows) {
        const winnerId = row.winner_steam_id;
        const loserId = row.loser_steam_id;
        const winName = (previewSnapshots.get(winnerId) && previewSnapshots.get(winnerId).player_name) || "";
        const loseName = (previewSnapshots.get(loserId) && previewSnapshots.get(loserId).player_name) || "";
        const matchStartAt =
          Number(row.match_start_at) > 0 ? Number(row.match_start_at) : Number(row.settled_at) || now;
        const settlement = await settleEloOnDb(
          env.DB,
          row.match_key,
          row.invite_code,
          row.seed,
          winnerId,
          winName,
          Number(snapshots.get(winnerId).elo) || 1000,
          loserId,
          loseName,
          Number(snapshots.get(loserId).elo) || 1000,
          row.level_index,
          row.ascent,
          row.format,
          row.route,
          row.duration_ms,
          row.winner_progress,
          row.loser_progress,
          row.verify_method || "replay",
          Number(row.settled_at) || now,
          "",
          "",
          Number(row.playstyle) || 0,
          row.seed_type === undefined || row.seed_type === null ? -1 : row.seed_type,
          !!row.winner_entered_nadir,
          !!row.loser_entered_nadir,
          {
            matchStartAt,
            biomeCode: row.biome_code || "",
            endReason: row.end_reason || "",
            segmentWeights: row.segment_weights || "",
          },
        );
        results.push({
          matchKey: row.match_key,
          winner: winnerId,
          loser: loserId,
          ...settlement,
          settledAt: Number(row.settled_at) || 0,
        });
      }
    } catch (err) {
      try {
        await env.DB.prepare(`DELETE FROM settled_matches WHERE match_key IN (${chainKeys.map(() => "?").join(",")})`)
          .bind(...chainKeys)
          .run();
        for (const row of backupRows.results || []) {
          await insertSettledRowRaw(env, row);
        }
        for (const row of backupPlayers.results || []) {
          await writePlayerSnapshot(env, row, now);
        }
      } catch (restoreErr) {
        console.error("[admin] replay rollback failed", restoreErr);
      }
      return jsonResp({ ok: false, error: "Replay failed: " + (err && err.message ? err.message : err) }, 500);
    }

    const finalPlayers = await env.DB.prepare(
      `SELECT * FROM players WHERE steam_id IN (${idList.map(() => "?").join(",")})`,
    )
      .bind(...idList)
      .all();
    await audit(env, action, JSON.stringify({ startKey, dryRun: false, chain: chainKeys, results }), note, now);
    return jsonResp(
      {
        ok: true,
        status: "replayed",
        startKey,
        chain: chainKeys,
        results,
        playersBefore: idList.map((id) => pickPlayerStats(snapshots.get(id))),
        playersAfter: (finalPlayers.results || []).map((r) => pickPlayerStats(r)),
      },
      200,
    );
  }

  // 清空异常记录: 按 matchKey 精确删除, 或按 steamId 清掉该玩家所有异常行
  if (action === "clear-integrity") {
    const targetMatchKey = String(body.matchKey || "").trim();
    const targetSteamId = String(body.steamId || "").trim();
    if (!targetMatchKey && !targetSteamId) {
      return jsonResp({ ok: false, error: "matchKey or steamId required" }, 400);
    }
    const onlyAbnormal = body.onlyAbnormal !== false;
    let sql = "DELETE FROM match_integrity WHERE 1=1";
    const binds = [];
    if (targetMatchKey) {
      sql += " AND match_key = ?";
      binds.push(targetMatchKey);
    }
    if (targetSteamId) {
      sql += " AND submitter_steam_id = ?";
      binds.push(targetSteamId);
    }
    if (!targetMatchKey && onlyAbnormal) {
      sql += " AND (exploit_kinds <> '' OR suspicious <> 0 OR force_win_events > 0)";
    }
    const res = await env.DB.prepare(sql)
      .bind(...binds)
      .run();
    const deleted = Number(res && res.meta ? res.meta.changes : 0) || 0;
    await audit(
      env,
      action,
      JSON.stringify({ matchKey: targetMatchKey, steamId: targetSteamId, onlyAbnormal, deleted }),
      note,
      now,
    );
    return jsonResp(
      { ok: true, status: "cleared", deleted, matchKey: targetMatchKey, steamId: targetSteamId, onlyAbnormal },
      200,
    );
  }

  // 撤销一次 restore: 按结算行里留存的 before/after 精确倒推, 并把该行从历史里移除
  if (action === "unrestore") {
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
    if (row.is_void !== 0 || String(row.verify_method || "").indexOf(":restored") < 0) {
      return jsonResp({ ok: false, error: "This match was not created by restore" }, 409);
    }

    // 预检: 确认双方 ELO 仍停留在 restore 结果上且之后无任何新结算 (含 0-delta anti-boost 局)
    const [wCur, lCur, laterMatch] = await Promise.all([
      env.DB.prepare("SELECT elo FROM players WHERE steam_id = ?").bind(row.winner_steam_id).first(),
      env.DB.prepare("SELECT elo FROM players WHERE steam_id = ?").bind(row.loser_steam_id).first(),
      env.DB.prepare(
        `SELECT match_key, settled_at FROM settled_matches
         WHERE is_void = 0 AND match_key <> ? AND settled_at >= ?
           AND (winner_steam_id IN (?, ?) OR loser_steam_id IN (?, ?))
         ORDER BY settled_at ASC LIMIT 1`,
      )
        .bind(
          key,
          Number(row.settled_at) || 0,
          row.winner_steam_id,
          row.loser_steam_id,
          row.winner_steam_id,
          row.loser_steam_id,
        )
        .first(),
    ]);
    if (laterMatch) {
      return jsonResp(
        {
          ok: false,
          error: "Later settled matches exist since restore; cannot safely unrestore",
          conflict: laterMatch,
        },
        409,
      );
    }
    const winBefore = Number(row.win_elo_before) || 0;
    const winAfter = Number(row.win_elo_after) || 0;
    const loseBefore = Number(row.lose_elo_before) || 0;
    const loseAfter = Number(row.lose_elo_after) || 0;
    if (!wCur || !lCur || Number(wCur.elo) !== winAfter || Number(lCur.elo) !== loseAfter) {
      return jsonResp(
        {
          ok: false,
          error: "Player ELO has changed since restore; cannot safely unrestore",
          expected: { winnerElo: winAfter, loserElo: loseAfter },
          actual: { winnerElo: wCur ? wCur.elo : null, loserElo: lCur ? lCur.elo : null },
        },
        409,
      );
    }

    const suffix = modeSuffixOf(row.format);
    const winMode = "wins_" + suffix;
    const loseMode = "losses_" + suffix;
    const gameMode = "games_" + suffix;
    const settledAt = Number(row.settled_at) || 0;
    const floor = rulesFloor();

    const winStreakSnap =
      row.win_streak_before === null || row.win_streak_before === undefined ? null : Number(row.win_streak_before);
    const loseStreakSnap =
      row.lose_streak_before === null || row.lose_streak_before === undefined ? null : Number(row.lose_streak_before);
    const winBestSnap =
      row.win_best_streak_before === null || row.win_best_streak_before === undefined
        ? null
        : Number(row.win_best_streak_before);
    const postWinStreak = winStreakSnap === null ? null : winStreakSnap >= 0 ? winStreakSnap + 1 : 1;

    const winStreakExpr = winStreakSnap === null ? "CASE WHEN streak > 0 THEN streak - 1 ELSE 0 END" : "?";
    const winBestExpr =
      winBestSnap !== null && postWinStreak !== null
        ? "CASE WHEN best_streak = ? THEN ? ELSE best_streak END"
        : "best_streak";
    const loseStreakExpr = loseStreakSnap === null ? "CASE WHEN streak < 0 THEN streak + 1 ELSE 0 END" : "?";

    const claimGuardSql = "EXISTS (SELECT 1 FROM settled_matches WHERE match_key = ? AND is_void = 2)";
    const winPeakSubquery = otherMatchesPeakEloSql();
    const winPeakFallback = Math.max(floor, winBefore);

    const winArgs = [
      winBefore,
      winAfter,
      winAfter,
      winBefore,
      winPeakFallback,
      ...otherMatchesPeakEloArgs(key, row.winner_steam_id),
    ];
    if (winStreakSnap !== null) winArgs.push(winStreakSnap);
    if (winBestSnap !== null && postWinStreak !== null) {
      const safeBest = Math.max(0, winBestSnap);
      winArgs.push(postWinStreak, safeBest);
    }
    winArgs.push(now, row.winner_steam_id, key);

    const loseArgs = [loseBefore];
    if (loseStreakSnap !== null) loseArgs.push(loseStreakSnap);
    loseArgs.push(now, row.loser_steam_id, key);

    // 单批次原子认领 + 双方回滚 + 历史清理:
    // 第 1 条 SQL 在任何玩家列变更之前同时校验双方当前 ELO 与无后续非作废对局, 满足才将 is_void 置为 2;
    // 后续所有 UPDATE / DELETE 均以 is_void = 2 为守卫, 杜绝竞态下的半截回滚
    const results = await env.DB.batch([
      env.DB.prepare(
        `UPDATE settled_matches SET is_void = 2
         WHERE match_key = ? AND is_void = 0 AND verify_method LIKE '%:restored'
           AND EXISTS (SELECT 1 FROM players WHERE steam_id = ? AND elo = ?)
           AND EXISTS (SELECT 1 FROM players WHERE steam_id = ? AND elo = ?)
           AND NOT EXISTS (
             SELECT 1 FROM settled_matches m2
             WHERE m2.is_void = 0 AND m2.match_key <> ? AND m2.settled_at >= ?
               AND (m2.winner_steam_id IN (?, ?) OR m2.loser_steam_id IN (?, ?))
           )`,
      ).bind(
        key,
        row.winner_steam_id,
        winAfter,
        row.loser_steam_id,
        loseAfter,
        key,
        settledAt,
        row.winner_steam_id,
        row.loser_steam_id,
        row.winner_steam_id,
        row.loser_steam_id,
      ),
      env.DB.prepare(
        `UPDATE players SET
           elo = ?,
           peak_elo = CASE WHEN peak_elo = ? AND ? > ?
                           THEN MIN(peak_elo, MAX(?, ${winPeakSubquery}))
                           ELSE peak_elo END,
           wins = MAX(0, wins - 1),
           streak = ${winStreakExpr},
           best_streak = ${winBestExpr},
           ${winMode} = MAX(0, ${winMode} - 1),
           ${gameMode} = MAX(0, ${gameMode} - 1),
           updated_at = ?
         WHERE steam_id = ? AND ${claimGuardSql}`,
      ).bind(...winArgs),
      env.DB.prepare(
        `UPDATE players SET
           elo = ?,
           losses = MAX(0, losses - 1),
           streak = ${loseStreakExpr},
           ${loseMode} = MAX(0, ${loseMode} - 1),
           ${gameMode} = MAX(0, ${gameMode} - 1),
           updated_at = ?
         WHERE steam_id = ? AND ${claimGuardSql}`,
      ).bind(...loseArgs),
      env.DB.prepare(`DELETE FROM match_splits WHERE match_key = ? AND ${claimGuardSql}`).bind(key, key),
      env.DB.prepare("DELETE FROM settled_matches WHERE match_key = ? AND is_void = 2").bind(key),
    ]);

    const deleted = !!(results && results[4] && results[4].meta && results[4].meta.changes > 0);
    if (!deleted) {
      return jsonResp({ ok: false, error: "Concurrent match activity prevented safe unrestore; retry inspect" }, 409);
    }

    await audit(env, action, JSON.stringify({ key, row }), note, now);
    return jsonResp({ ok: true, status: "unrestored", matchKey: key }, 200);
  }

  // 批量清理脏局: 清理新版闸门判定的非排位房 (not_pcsr_room / unrated_pcsr_room)
  if (action === "purge-non-pcsr") {
    const dryRun = body.dryRun !== false;
    const limit = Math.min(500, Math.max(1, parseInt(body.limit || "200", 10)));

    const q = await env.DB.prepare(
      `SELECT * FROM settled_matches
       WHERE is_void = 0 AND verify_method IN ('not_pcsr_room', 'unrated_pcsr_room')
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
        env.DB.prepare("DELETE FROM match_integrity"),
        env.DB.prepare("DELETE FROM player_pbs"),
        env.DB.prepare("DELETE FROM players"),
      ]);
    } else {
      // reset = 清空对局与战绩, 与 wipe 保持同一清理范围 (玩家档案本身保留)
      await env.DB.batch([
        env.DB.prepare("DELETE FROM settled_matches"),
        env.DB.prepare("DELETE FROM match_reports"),
        env.DB.prepare("DELETE FROM match_splits"),
        env.DB.prepare("DELETE FROM match_integrity"),
        env.DB.prepare("DELETE FROM player_pbs"),
        env.DB.prepare(
          `UPDATE players SET wins = 0, losses = 0, draws = 0, streak = 0, best_streak = 0,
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
    let sql = "DELETE FROM player_pbs WHERE steam_id = ? AND category = ?";
    const binds = [steamId, category];
    let subKeyLabel = "*";
    if (body.subKey !== undefined && body.subKey !== null && body.subKey !== "") {
      const subKey = parseInt(body.subKey, 10);
      if (isNaN(subKey)) return jsonResp({ ok: false, error: "Invalid subKey" }, 400);
      sql += " AND sub_key = ?";
      binds.push(subKey);
      subKeyLabel = subKey;
    }
    let playstyleLabel = "*";
    if (body.playstyle !== undefined && body.playstyle !== null && body.playstyle !== "") {
      const ps = parseInt(body.playstyle, 10);
      if (isNaN(ps) || ps < 0 || ps > 2) return jsonResp({ ok: false, error: "Invalid playstyle" }, 400);
      sql += " AND playstyle = ?";
      binds.push(ps);
      playstyleLabel = ps;
    }
    const result = await env.DB.prepare(sql)
      .bind(...binds)
      .run();
    const deleted = Number(result && result.meta ? result.meta.changes : 0) || 0;
    await audit(
      env,
      action,
      JSON.stringify({
        steamId,
        category,
        subKey: subKeyLabel,
        playstyle: playstyleLabel,
        deleted,
      }),
      note,
      now,
    );
    return jsonResp({ ok: true, status: "deleted", deleted }, 200);
  }

  // 管理员直接覆盖某条 PB
  if (action === "set-pb") {
    const steamId = String(body.steamId || "").trim();
    const category = parseInt(body.category, 10);
    const subKey = parseInt(body.subKey, 10);
    const playstyleRaw = body.playstyle === undefined ? 0 : parseInt(body.playstyle, 10);
    const timeMs = parseInt(body.timeMs, 10);
    if (!steamId || isNaN(category) || isNaN(subKey) || !Number.isFinite(timeMs)) {
      return jsonResp({ ok: false, error: "Missing steamId/category/subKey/timeMs" }, 400);
    }
    const playstyle = Number.isFinite(playstyleRaw) ? playstyleRaw : 0;
    if (category < 0 || category > 3 || subKey < 0 || subKey > 15 || playstyle < 0 || playstyle > 2) {
      return jsonResp({ ok: false, error: "Invalid category/subKey/playstyle" }, 400);
    }
    const minMs = category === 0 ? MIN_ALLPEAK_MS : category === 1 ? MIN_ASCENT_MS : MIN_TIME_MS;
    const maxMs = 6 * 60 * 60 * 1000;
    if (timeMs < minMs || timeMs > maxMs) {
      return jsonResp({ ok: false, error: "timeMs out of plausible range", minMs, maxMs }, 400);
    }

    const levelIndex = parseInt(body.levelIndex, 10) || 0;
    const seed = parseInt(body.seed, 10) || 0;
    const ascent = parseInt(body.ascent, 10) || 0;
    const format = parseInt(body.format, 10) || 0;
    const achievedAt = parseInt(body.achievedAt, 10) || now;
    const finishes = Math.max(0, parseInt(body.finishes, 10) || 0);
    const totalMs = Math.max(0, parseInt(body.totalMs, 10) || 0);

    const before = await env.DB.prepare(
      "SELECT time_ms FROM player_pbs WHERE steam_id = ? AND category = ? AND sub_key = ? AND playstyle = ?",
    )
      .bind(steamId, category, subKey, playstyle)
      .first();

    await env.DB.prepare(
      `INSERT INTO player_pbs
         (steam_id, category, sub_key, playstyle, time_ms, level_index, seed, ascent, format, achieved_at, finishes, total_ms)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
       ON CONFLICT(steam_id, category, sub_key, playstyle) DO UPDATE SET
         time_ms = excluded.time_ms,
         level_index = excluded.level_index,
         seed = excluded.seed,
         ascent = excluded.ascent,
         format = excluded.format,
         achieved_at = excluded.achieved_at,
         finishes = CASE WHEN excluded.finishes > 0 THEN excluded.finishes ELSE player_pbs.finishes END,
         total_ms = CASE WHEN excluded.finishes > 0 THEN excluded.total_ms ELSE player_pbs.total_ms END`,
    )
      .bind(
        steamId,
        category,
        subKey,
        playstyle,
        timeMs,
        levelIndex,
        seed,
        ascent,
        format,
        achievedAt,
        finishes,
        totalMs,
      )
      .run();

    await audit(
      env,
      action,
      JSON.stringify({
        steamId,
        category,
        subKey,
        playstyle,
        beforeMs: before ? before.time_ms : 0,
        afterMs: timeMs,
      }),
      note,
      now,
    );
    return jsonResp(
      {
        ok: true,
        status: "updated",
        steamId,
        category,
        subKey,
        playstyle,
        timeMs,
        beforeMs: before ? before.time_ms : 0,
      },
      200,
    );
  }

  // ===== 玩家封禁 =====
  if (action === "ban") {
    const steamId = String(body.steamId || "").trim();
    if (!isValidSteamIdLocal(steamId)) {
      return jsonResp({ ok: false, error: "Missing or invalid steamId" }, 400);
    }
    const untilAt = Math.max(0, parseInt(body.untilAt, 10) || 0);
    const reason = String(body.reason || "")
      .trim()
      .slice(0, 200);
    const nowBan = Date.now();
    const existing = await env.DB.prepare("SELECT steam_id FROM player_bans WHERE steam_id = ?").bind(steamId).first();
    if (existing) {
      await env.DB.prepare(
        "UPDATE player_bans SET banned = 1, until_at = ?, reason = ?, updated_at = ? WHERE steam_id = ?",
      )
        .bind(untilAt, reason, nowBan, steamId)
        .run();
    } else {
      await env.DB.prepare(
        "INSERT INTO player_bans (steam_id, banned, until_at, reason, created_at, updated_at) VALUES (?, 1, ?, ?, ?, ?)",
      )
        .bind(steamId, untilAt, reason, nowBan, nowBan)
        .run();
    }
    await audit(env, action, JSON.stringify({ steamId, untilAt, reason }), note, nowBan);
    return jsonResp({ ok: true, status: "banned", steamId, untilAt, reason }, 200);
  }

  if (action === "unban") {
    const steamId = String(body.steamId || "").trim();
    if (!isValidSteamIdLocal(steamId)) {
      return jsonResp({ ok: false, error: "Missing or invalid steamId" }, 400);
    }
    await env.DB.prepare(
      "UPDATE player_bans SET banned = 0, until_at = 0, reason = '', updated_at = ? WHERE steam_id = ?",
    )
      .bind(Date.now(), steamId)
      .run();
    await audit(env, action, JSON.stringify({ steamId }), note, Date.now());
    return jsonResp({ ok: true, status: "unbanned", steamId }, 200);
  }

  if (action === "list-bans") {
    const limit = Math.min(200, Math.max(1, parseInt(body.limit || "50", 10)));
    const { results } = await env.DB.prepare(
      "SELECT steam_id, banned, until_at, reason, updated_at FROM player_bans WHERE banned = 1 ORDER BY updated_at DESC LIMIT ?",
    )
      .bind(limit)
      .all();
    const rows = (results || []).map(function (r) {
      return {
        steamId: r.steam_id,
        untilAt: Number(r.until_at) || 0,
        permanent: Number(r.until_at) === 0,
        reason: r.reason || "",
        updatedAt: Number(r.updated_at) || 0,
      };
    });
    return jsonResp({ ok: true, count: rows.length, bans: rows }, 200);
  }

  // ===== 行为统计 =====
  if (action === "behavior-stats") {
    const hours = Math.min(24 * 30, Math.max(1, parseInt(body.hours || "24", 10)));
    const since = Date.now() - hours * 3600 * 1000;
    const trailing = await env.DB.prepare(
      `SELECT subject_steam_id AS steamId, COUNT(*) AS pulls, MAX(created_at) AS lastAt
       FROM behavior_events WHERE trailing = 1 AND created_at >= ?
       GROUP BY subject_steam_id ORDER BY pulls DESC LIMIT 100`,
    )
      .bind(since)
      .all();
    const malicious = await env.DB.prepare(
      `SELECT subject_steam_id AS steamId, COUNT(*) AS pulls, MAX(created_at) AS lastAt
       FROM behavior_events WHERE malicious = 1 AND created_at >= ?
       GROUP BY subject_steam_id ORDER BY pulls DESC LIMIT 100`,
    )
      .bind(since)
      .all();
    const marked = await env.DB.prepare(
      `SELECT steam_id AS steamId, marked, cooldown_stage, cooldown_until, strikes_in_cycle, warnings, last_event_at
       FROM player_behavior WHERE marked = 1 ORDER BY last_event_at DESC LIMIT 100`,
    ).all();
    const events = await env.DB.prepare(
      `SELECT reporter_steam_id, subject_steam_id, kind, match_key, gap, opponent_progress, trailing, malicious, created_at
       FROM behavior_events WHERE created_at >= ? ORDER BY created_at DESC LIMIT 200`,
    )
      .bind(since)
      .all();
    return jsonResp(
      {
        ok: true,
        hours,
        trailingPulls: trailing.results || [],
        maliciousPulls: malicious.results || [],
        markedPlayers: marked.results || [],
        recentEvents: events.results || [],
      },
      200,
    );
  }

  if (action === "reset-nickname-cooldowns") {
    // 全服昵称修改冷却重置: 仅把冷却时间戳清零, 不改动任何昵称/展示名
    const result = await env.DB.prepare(
      "UPDATE players SET nickname_updated_at = 0 WHERE nickname_updated_at IS NOT NULL AND nickname_updated_at <> 0",
    ).run();
    const updated = Number(result && result.meta ? result.meta.changes : 0) || 0;
    await audit(env, action, JSON.stringify({ updated }), note, now);
    return jsonResp({ ok: true, status: "nickname_cooldowns_reset", updated }, 200);
  }

  if (action === "purge-bad-pbs") {
    // 清理历史缺陷遗留的脏 PB。
    //   category 0 = 全山, 5 分钟以内不可能是真成绩
    //   category 1 = 天阶, 同口径 5 分钟
    //   category 2 = 冲刺, 1 分钟
    //   category 3 = 赛段, 1 分钟
    // 只删"低于物理下限"的记录; 有能力的玩家真打出来的快成绩不会被误删
    // steamId 可选: 传了就只清这个人, 不传则全服扫描
    const steamId = String(body.steamId || "").trim();
    const floorClause =
      `((category = 0 AND time_ms < ?) OR (category = 1 AND time_ms < ?)` +
      ` OR ((category = 2 OR category = 3) AND time_ms < ?))`;
    const sql = steamId
      ? `DELETE FROM player_pbs WHERE steam_id = ? AND ${floorClause}`
      : `DELETE FROM player_pbs WHERE ${floorClause}`;
    const stmt = env.DB.prepare(sql);
    const result = await (
      steamId
        ? stmt.bind(steamId, MIN_ALLPEAK_MS, MIN_ASCENT_MS, MIN_TIME_MS)
        : stmt.bind(MIN_ALLPEAK_MS, MIN_ASCENT_MS, MIN_TIME_MS)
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
// 统计某玩家除本局外的所有非作废历史局中曾达到过的最高 ELO,
// 用于避免回滚 peak_elo 时把玩家在更早或更晚对局里已经达到过的生涯峰值误砍低
function otherMatchesPeakEloSql() {
  return `COALESCE((SELECT MAX(e) FROM (
    SELECT win_elo_after AS e FROM settled_matches WHERE is_void = 0 AND match_key <> ? AND winner_steam_id = ?
    UNION ALL
    SELECT win_elo_before AS e FROM settled_matches WHERE is_void = 0 AND match_key <> ? AND winner_steam_id = ?
    UNION ALL
    SELECT lose_elo_after AS e FROM settled_matches WHERE is_void = 0 AND match_key <> ? AND loser_steam_id = ?
    UNION ALL
    SELECT lose_elo_before AS e FROM settled_matches WHERE is_void = 0 AND match_key <> ? AND loser_steam_id = ?
  )), 0)`;
}

function otherMatchesPeakEloArgs(matchKeyToExclude, steamId) {
  return [
    matchKeyToExclude,
    steamId,
    matchKeyToExclude,
    steamId,
    matchKeyToExclude,
    steamId,
    matchKeyToExclude,
    steamId,
  ];
}

// 某玩家在指定对局之后是否没有任何其它非作废结算 (含 0-delta anti-boost 局)
function noLaterMatchSql() {
  return `NOT EXISTS (
    SELECT 1 FROM settled_matches m2
    WHERE m2.is_void = 0 AND m2.match_key <> ? AND m2.settled_at >= ?
      AND (m2.winner_steam_id = ? OR m2.loser_steam_id = ?)
  )`;
}

function noLaterMatchArgs(matchKeyToExclude, settledAt, steamId) {
  return [matchKeyToExclude, settledAt, steamId, steamId];
}

// 单场作废的回滚批次 (void 与批量清理共用)
//
// 四项要点:
//   1) ELO 恢复成 win_elo_before, 而不是"当前值减 delta"
//      对局之后玩家可能又打了几局, 直接减 delta 会把后面的局一起算错
//      win_elo_after 比对 + 无后续局守卫保证只精确回滚最新一局, 天然幂等
//   2) peak_elo 只在"本局确实把峰值推高到 win_elo_after"时才回退, 且保留其余历史局曾达成的最高峰值
//   3) streak / best_streak 只在"该玩家之后没有任何新对局 (含 0-delta 局) 且 ELO 未变"时才按快照回退,
//      既避免冲毁后续连胜, 也避免抹去后续独立达成的相同 best_streak 或造成 best_streak < streak
//   4) 胜负场次/分赛制计数与 games_* 一并回退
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
  const settledAt = Number(row.settled_at) || 0;
  // null 表示这行产生于加列之前, 没有可用的连胜快照
  const winStreakSnap =
    row.win_streak_before === null || row.win_streak_before === undefined ? null : Number(row.win_streak_before);
  const loseStreakSnap =
    row.lose_streak_before === null || row.lose_streak_before === undefined ? null : Number(row.lose_streak_before);
  const winBestSnap =
    row.win_best_streak_before === null || row.win_best_streak_before === undefined
      ? null
      : Number(row.win_best_streak_before);
  const postWinStreak = winStreakSnap === null ? null : winStreakSnap >= 0 ? winStreakSnap + 1 : 1;

  const noLaterSql = noLaterMatchSql();
  const peakSubquery = otherMatchesPeakEloSql();

  const winStreakExpr =
    winStreakSnap === null
      ? `CASE WHEN ? > 0 AND elo = ? AND ${noLaterSql} THEN (CASE WHEN streak > 0 THEN streak - 1 ELSE 0 END) ELSE streak END`
      : `CASE WHEN ? > 0 AND elo = ? AND ${noLaterSql} THEN ? ELSE streak END`;
  const winBestExpr =
    winBestSnap !== null && postWinStreak !== null
      ? `CASE WHEN ? > 0 AND elo = ? AND ${noLaterSql} AND best_streak = ? THEN ? ELSE best_streak END`
      : "best_streak";
  const loseStreakExpr =
    loseStreakSnap === null
      ? `CASE WHEN ? > 0 AND elo = ? AND ${noLaterSql} THEN (CASE WHEN streak < 0 THEN streak + 1 ELSE 0 END) ELSE streak END`
      : `CASE WHEN ? > 0 AND elo = ? AND ${noLaterSql} THEN ? ELSE streak END`;

  const floor = rulesFloor();
  const ceil = rulesCeiling();
  const winNoLater = noLaterMatchArgs(key, settledAt, row.winner_steam_id);
  const loseNoLater = noLaterMatchArgs(key, settledAt, row.loser_steam_id);

  const winArgs = [
    winAfter,
    winAfter,
    ...winNoLater,
    winBefore,
    Number(row.winner_delta) || 0,
    winAfter,
    winAfter,
    winAfter,
    winBefore,
    Math.max(floor, winBefore),
    ...otherMatchesPeakEloArgs(key, row.winner_steam_id),
    winAfter,
    winAfter,
    ...winNoLater,
  ];
  if (winStreakSnap !== null) winArgs.push(winStreakSnap);
  if (winBestSnap !== null && postWinStreak !== null) {
    const safeBest = Math.max(0, winBestSnap);
    winArgs.push(winAfter, winAfter, ...winNoLater, postWinStreak, safeBest);
  }
  winArgs.push(now, row.winner_steam_id, key);

  const loseArgs = [
    loseAfter,
    loseAfter,
    ...loseNoLater,
    loseBefore,
    Number(row.loser_delta) || 0,
    loseAfter,
    loseAfter,
    loseAfter,
    loseBefore,
    Math.max(floor, loseBefore),
    ...otherMatchesPeakEloArgs(key, row.loser_steam_id),
    loseAfter,
    loseAfter,
    ...loseNoLater,
  ];
  if (loseStreakSnap !== null) loseArgs.push(loseStreakSnap);
  loseArgs.push(now, row.loser_steam_id, key);

  return env.DB.batch([
    env.DB.prepare(
      `UPDATE players SET
        elo = CASE WHEN ? > 0 AND elo = ? AND ${noLaterSql} THEN ? ELSE MIN(${ceil}, MAX(${floor}, elo - ?)) END,
        peak_elo = CASE WHEN ? > 0 AND peak_elo = ? AND ? > ?
                        THEN MIN(peak_elo, MAX(?, ${peakSubquery}))
                        ELSE peak_elo END,
        wins = MAX(0, wins - 1),
        streak = ${winStreakExpr},
        best_streak = ${winBestExpr},
        ${winMode}, updated_at = ? WHERE steam_id = ? AND ${guardSql}`,
    ).bind(...winArgs),
    env.DB.prepare(
      `UPDATE players SET
        elo = CASE WHEN ? > 0 AND elo = ? AND ${noLaterSql} THEN ? ELSE MIN(${ceil}, MAX(${floor}, elo - ?)) END,
        peak_elo = CASE WHEN ? > 0 AND peak_elo = ? AND ? > ?
                        THEN MIN(peak_elo, MAX(?, ${peakSubquery}))
                        ELSE peak_elo END,
        losses = MAX(0, losses - 1),
        streak = ${loseStreakExpr},
        ${loseMode}, updated_at = ? WHERE steam_id = ? AND ${guardSql}`,
    ).bind(...loseArgs),
    env.DB.prepare("UPDATE settled_matches SET is_void = 1 WHERE match_key = ? AND is_void = 0").bind(key),
    // 作废局的分段一并清掉: 否则会出现"已作废但战报还能点开"的鬼数据
    env.DB.prepare("DELETE FROM match_splits WHERE match_key = ?").bind(key),
  ]);
}

// 构建重放链起始快照: 把每位参与者回滚到 startRow 之前的状态
async function buildReplaySnapshots(env, startRow, chainRows, idList) {
  const allRows = [startRow, ...chainRows];
  const chainKeys = allRows.map((r) => r.match_key);
  const ph = chainKeys.map(() => "?").join(",");
  const snapshots = new Map();

  for (const id of idList) {
    const cur = await env.DB.prepare("SELECT * FROM players WHERE steam_id = ?").bind(id).first();
    if (!cur) continue;

    let eloBefore = cur.elo;
    let streakBefore = cur.streak;
    let bestBefore = null;
    for (const r of allRows) {
      if (r.winner_steam_id === id) {
        eloBefore = r.win_elo_before;
        streakBefore = r.win_streak_before;
        if (r.win_best_streak_before !== null && r.win_best_streak_before !== undefined) {
          bestBefore = r.win_best_streak_before;
        }
        break;
      }
      if (r.loser_steam_id === id) {
        eloBefore = r.lose_elo_before;
        streakBefore = r.lose_streak_before;
        break;
      }
    }
    if (bestBefore === null) {
      for (const r of chainRows) {
        if (r.winner_steam_id === id && r.win_best_streak_before !== null && r.win_best_streak_before !== undefined) {
          bestBefore = r.win_best_streak_before;
          break;
        }
      }
    }
    if (bestBefore === null) bestBefore = cur.best_streak || 0;

    // peak_elo: 排除本链所有局后的历史最高分, 新玩家兜底 1000
    const peakRow = await env.DB.prepare(
      `SELECT COALESCE(MAX(e), 0) AS m FROM (
        SELECT win_elo_after AS e FROM settled_matches WHERE is_void = 0 AND match_key NOT IN (${ph}) AND winner_steam_id = ?
        UNION ALL SELECT win_elo_before AS e FROM settled_matches WHERE is_void = 0 AND match_key NOT IN (${ph}) AND winner_steam_id = ?
        UNION ALL SELECT lose_elo_after AS e FROM settled_matches WHERE is_void = 0 AND match_key NOT IN (${ph}) AND loser_steam_id = ?
        UNION ALL SELECT lose_elo_before AS e FROM settled_matches WHERE is_void = 0 AND match_key NOT IN (${ph}) AND loser_steam_id = ?
      )`,
    )
      .bind(...chainKeys, id, ...chainKeys, id, ...chainKeys, id, ...chainKeys, id)
      .first();
    const peakBefore = Math.max(1000, Number(peakRow && peakRow.m) || 0);

    // 回滚当前档案里由链内非作废局贡献的胜负场次
    const snap = {
      steam_id: id,
      player_name: cur.player_name,
      elo: Number(eloBefore) || 1000,
      peak_elo: peakBefore,
      wins: Number(cur.wins) || 0,
      losses: Number(cur.losses) || 0,
      draws: Number(cur.draws) || 0,
      streak: Number(streakBefore) || 0,
      best_streak: Number(bestBefore) || 0,
      wins_all_peak: Number(cur.wins_all_peak) || 0,
      losses_all_peak: Number(cur.losses_all_peak) || 0,
      wins_hardcore: Number(cur.wins_hardcore) || 0,
      losses_hardcore: Number(cur.losses_hardcore) || 0,
      wins_sprint: Number(cur.wins_sprint) || 0,
      losses_sprint: Number(cur.losses_sprint) || 0,
      games_all_peak: Number(cur.games_all_peak) || 0,
      games_hardcore: Number(cur.games_hardcore) || 0,
      games_sprint: Number(cur.games_sprint) || 0,
    };
    for (const r of chainRows) {
      if (r.winner_steam_id === id) {
        snap.wins = Math.max(0, snap.wins - 1);
        const sfx = modeSuffixOf(r.format);
        snap["wins_" + sfx] = Math.max(0, snap["wins_" + sfx] - 1);
        snap["games_" + sfx] = Math.max(0, snap["games_" + sfx] - 1);
      } else if (r.loser_steam_id === id) {
        snap.losses = Math.max(0, snap.losses - 1);
        const sfx = modeSuffixOf(r.format);
        snap["losses_" + sfx] = Math.max(0, snap["losses_" + sfx] - 1);
        snap["games_" + sfx] = Math.max(0, snap["games_" + sfx] - 1);
      }
    }
    snapshots.set(id, snap);
  }
  return snapshots;
}

function pickPlayerStats(p) {
  if (!p) return null;
  return {
    steamId: p.steam_id || p.steamId || "",
    playerName: p.player_name || p.playerName || "",
    elo: p.elo,
    peakElo: p.peak_elo,
    wins: p.wins,
    losses: p.losses,
    streak: p.streak,
    bestStreak: p.best_streak,
    winsAllPeak: p.wins_all_peak,
    lossesAllPeak: p.losses_all_peak,
    winsHardcore: p.wins_hardcore,
    lossesHardcore: p.losses_hardcore,
    winsSprint: p.wins_sprint,
    lossesSprint: p.losses_sprint,
  };
}

async function writePlayerSnapshot(env, snap, now) {
  await env.DB.prepare(
    `UPDATE players SET elo = ?, peak_elo = ?, wins = ?, losses = ?, draws = ?, streak = ?, best_streak = ?,
       wins_all_peak = ?, losses_all_peak = ?, wins_hardcore = ?, losses_hardcore = ?,
       wins_sprint = ?, losses_sprint = ?, games_all_peak = ?, games_hardcore = ?, games_sprint = ?,
       updated_at = ? WHERE steam_id = ?`,
  )
    .bind(
      Number(snap.elo) || 1000,
      Number(snap.peak_elo) || 1000,
      Number(snap.wins) || 0,
      Number(snap.losses) || 0,
      Number(snap.draws) || 0,
      Number(snap.streak) || 0,
      Number(snap.best_streak) || 0,
      Number(snap.wins_all_peak) || 0,
      Number(snap.losses_all_peak) || 0,
      Number(snap.wins_hardcore) || 0,
      Number(snap.losses_hardcore) || 0,
      Number(snap.wins_sprint) || 0,
      Number(snap.losses_sprint) || 0,
      Number(snap.games_all_peak) || 0,
      Number(snap.games_hardcore) || 0,
      Number(snap.games_sprint) || 0,
      now,
      snap.steam_id,
    )
    .run();
}

async function insertSettledRowRaw(env, row) {
  const cols = Object.keys(row);
  const sql = `INSERT OR REPLACE INTO settled_matches (${cols.join(",")}) VALUES (${cols.map(() => "?").join(",")})`;
  await env.DB.prepare(sql)
    .bind(...cols.map((c) => row[c]))
    .run();
}

// 内存模拟重放: 用与 settleEloOnDb 完全相同的评分函数, 不写库
async function simulateReplay(env, snapshots, replayRows, chainKeys) {
  const players = new Map();
  for (const [id, s] of snapshots.entries()) players.set(id, { ...s });
  const results = [];
  const replayed = [];

  for (const row of replayRows) {
    const winnerId = row.winner_steam_id;
    const loserId = row.loser_steam_id;
    const winP = players.get(winnerId);
    const loseP = players.get(loserId);
    if (!winP || !loseP) continue;
    const matchStartAt =
      Number(row.match_start_at) > 0 ? Number(row.match_start_at) : Number(row.settled_at) || Date.now();

    // Anti-Boost 权重: 排除链内旧行, 叠加已重放的前序行
    const ab = rules.antiBoost;
    const since = matchStartAt - ab.windowMinutes * 60 * 1000;
    const ph = chainKeys.map(() => "?").join(",");
    const cntRow = await env.DB.prepare(
      `SELECT COUNT(*) AS c FROM settled_matches
       WHERE is_void = 0 AND match_key NOT IN (${ph}) AND settled_at >= ? AND settled_at <= ?
         AND ((winner_steam_id = ? AND loser_steam_id = ?) OR (winner_steam_id = ? AND loser_steam_id = ?))`,
    )
      .bind(...chainKeys, since, matchStartAt, winnerId, loserId, loserId, winnerId)
      .first();
    let recentCount = Number(cntRow && cntRow.c) || 0;
    for (const rp of replayed) {
      if (rp.settledAt < since || rp.settledAt > matchStartAt) continue;
      const same = (rp.winner === winnerId && rp.loser === loserId) || (rp.winner === loserId && rp.loser === winnerId);
      if (same) recentCount++;
    }
    const gap = Math.abs((Number(winP.elo) || 0) - (Number(loseP.elo) || 0));
    let weight = 1.0;
    if (recentCount >= ab.maxRecentAgainstSameOpponent) weight = 0.0;
    else if (gap > ab.gapThreshold) weight = ab.gapWeight;
    else if (recentCount === 2) weight = ab.repeatWeight;

    const outcome = calculateSettlementOutcome(
      winP,
      loseP,
      row.format,
      row.ascent,
      row.route,
      row.winner_progress,
      row.loser_progress,
      { winnerWeight: weight, loserWeight: weight },
      Number(row.playstyle) || 0,
      !!row.winner_entered_nadir,
      !!row.loser_entered_nadir,
    );

    winP.elo = outcome.newWinElo;
    winP.peak_elo = Math.max(winP.peak_elo, outcome.newWinElo);
    winP.streak = winP.streak >= 0 ? winP.streak + 1 : 1;
    winP.best_streak = Math.max(winP.best_streak || 0, winP.streak);
    winP.wins = (winP.wins || 0) + 1;
    const wsfx = modeSuffixOf(row.format);
    winP["wins_" + wsfx] = (winP["wins_" + wsfx] || 0) + 1;
    winP["games_" + wsfx] = (winP["games_" + wsfx] || 0) + 1;

    loseP.elo = outcome.newLoseElo;
    loseP.peak_elo = Math.max(loseP.peak_elo, outcome.newLoseElo);
    loseP.streak = loseP.streak <= 0 ? loseP.streak - 1 : -1;
    loseP.losses = (loseP.losses || 0) + 1;
    const lsfx = modeSuffixOf(row.format);
    loseP["losses_" + lsfx] = (loseP["losses_" + lsfx] || 0) + 1;
    loseP["games_" + lsfx] = (loseP["games_" + lsfx] || 0) + 1;

    replayed.push({ winner: winnerId, loser: loserId, settledAt: Number(row.settled_at) || matchStartAt });
    results.push({
      matchKey: row.match_key,
      winner: winnerId,
      loser: loserId,
      winnerElo: outcome.newWinElo,
      loserElo: outcome.newLoseElo,
      winnerDelta: outcome.winAppliedDelta,
      loserDelta: outcome.loseAppliedDelta,
      weight,
      recentCount,
    });
  }
  return { results, finalPlayers: players };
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
