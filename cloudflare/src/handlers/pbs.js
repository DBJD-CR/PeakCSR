// 玩家 PB (个人最佳) 云端存取
//
// 全量存放: 全山 1 + 天阶 N + 单群系冲刺 11 + 群系赛段 10 (顶峰不单独成段) 左右,
// 单人量级几十行, 在 D1 免费额度下完全可忽略, 因此不做摘要裁剪。
import { jsonResp, isValidSteamId } from "../lib/http.js";
import { sha256Hex16, SHARED_SALT } from "../lib/crypto.js";

// 玩法维度上线后每个玩家条目翻倍 (标准 + 纯体术), 上限同步放宽
const MAX_PBS_PER_PLAYER = 128;
// 通用下限 (冲刺 / 赛段): 1 分钟, 与客户端一致
const MIN_TIME_MS = 60 * 1000;
const MAX_TIME_MS = 6 * 60 * 60 * 1000;
// 全山 (category 0) 的物理下限: 任何 5 分钟以内的全山成绩都不可能是真的
const MIN_ALLPEAK_MS = 5 * 60 * 1000;
// 天阶 PB (category 1): 与全山同口径 5 分钟
const MIN_ASCENT_MS = 5 * 60 * 1000;
// 平均用时的样本次数上限: 只用于拦脏数据, 正常玩家远达不到
const MAX_FINISHES = 1000000;

function minTimeFor(category) {
  if (category === 0) return MIN_ALLPEAK_MS;
  if (category === 1) return MIN_ASCENT_MS;
  return MIN_TIME_MS;
}

function clampCategory(v) {
  const n = parseInt(v, 10);
  if (isNaN(n) || n < 0 || n > 3) return -1;
  return n;
}

function clampSubKey(v) {
  const n = parseInt(v, 10);
  if (isNaN(n) || n < 0 || n > 15) return -1;
  return n;
}

// 玩法维度: 0 标准, 1 纯体术 (预留 2)
function clampPlaystyle(v) {
  const n = parseInt(v, 10);
  if (!Number.isFinite(n) || n < 0 || n > 2) return 0;
  return n;
}

// 达成时间以客户端上报为准, 只在缺失/非法/明显超前时退回服务器当前时间
function clampAchievedAt(v) {
  const n = parseInt(v, 10);
  if (!Number.isFinite(n) || n <= 0) return 0;
  // 宽容 1 天时钟漂移, 再往上就是脏数据
  if (n > Date.now() + 24 * 60 * 60 * 1000) return 0;
  return n;
}

// GET /api/pbs?steamId=xxx
export async function handlePbsGet(url, env) {
  const steamId = (url.searchParams.get("steamId") || "").trim();
  if (!isValidSteamId(steamId)) return jsonResp({ ok: false, error: "Invalid steamId" }, 400);

  const { results } = await env.DB.prepare(
    `SELECT category, sub_key, playstyle, time_ms, level_index, seed, ascent, format, achieved_at, finishes, total_ms
     FROM player_pbs WHERE steam_id = ?`,
  )
    .bind(steamId)
    .all();

  const pbs = (results || []).map(function (r) {
    return {
      category: r.category,
      subKey: r.sub_key,
      playstyle: r.playstyle || 0,
      timeMs: r.time_ms,
      levelIndex: r.level_index,
      seed: r.seed,
      ascent: r.ascent,
      format: r.format,
      achievedAt: r.achieved_at,
      finishes: r.finishes || 0,
      totalMs: r.total_ms || 0,
    };
  });

  return jsonResp({ ok: true, refreshedAt: Date.now(), pbs }, 200);
}

// POST /api/pbs  批量上传
// 幂等: 只在"新的更快"时覆盖, 因此重复提交同一批数据是无害的
export async function handlePbsPost(body, env) {
  const steamId = String(body.steamId || "").trim();
  const signature = String(body.signature || "")
    .trim()
    .toLowerCase();
  if (!isValidSteamId(steamId)) return jsonResp({ ok: false, error: "Invalid steamId" }, 400);

  const raw = Array.isArray(body.pbs) ? body.pbs : [];
  if (raw.length === 0) return jsonResp({ ok: true, status: "empty", applied: 0 }, 200);
  if (raw.length > MAX_PBS_PER_PLAYER) {
    return jsonResp({ ok: false, error: "Too many entries" }, 400);
  }

  // 签名必须基于"服务端最终会采纳的条目集合", 因此先规整再签名
  const entries = [];
  for (let i = 0; i < raw.length; i++) {
    const it = raw[i] || {};
    const category = clampCategory(it.category);
    const subKey = clampSubKey(it.subKey);
    const playstyle = clampPlaystyle(it.playstyle);
    const timeMs = parseInt(it.timeMs, 10);
    if (category < 0 || subKey < 0) continue;
    const minMs = minTimeFor(category);
    if (!Number.isFinite(timeMs) || timeMs < minMs || timeMs > MAX_TIME_MS) continue;
    // 平均用时原料: 客户端不上报时按 0 处理 (老客户端)
    // MAX_FINISHES 是一个长的对局生涯上限; 均时不得低于该类目的物理下限或高于单局上限
    let finishes = parseInt(it.finishes, 10) || 0;
    let totalMs = parseInt(it.totalMs, 10) || 0;
    if (finishes < 0 || finishes > MAX_FINISHES) finishes = 0;
    if (totalMs < 0 || totalMs > MAX_TIME_MS * MAX_FINISHES) totalMs = 0;
    if (finishes === 0 || totalMs === 0 || totalMs < finishes * minMs || totalMs > finishes * MAX_TIME_MS) {
      finishes = 0;
      totalMs = 0;
    }
    entries.push({
      category,
      subKey,
      playstyle,
      timeMs,
      levelIndex: parseInt(it.levelIndex, 10) || 0,
      seed: parseInt(it.seed, 10) || 0,
      ascent: parseInt(it.ascent, 10) || 0,
      format: parseInt(it.format, 10) || 0,
      achievedAt: clampAchievedAt(it.achievedAt),
      finishes,
      totalMs,
    });
  }

  // 签名: steamId | 排序后的 category:subKey:playstyle:timeMs 串 | salt
  // 排序保证同一批数据顺序不同也能得到同一个签名
  // 空集合也要走签名校验
  const normalized = entries
    .map((e) => `${e.category}:${e.subKey}:${e.playstyle}:${e.timeMs}`)
    .sort()
    .join(",");
  const expectedSig = await sha256Hex16(`${steamId}|${normalized}|${SHARED_SALT}`);
  if (signature !== expectedSig) {
    return jsonResp({ ok: false, error: "Signature verification failed" }, 403);
  }

  if (entries.length === 0) {
    // 签名通过但没有可采纳的条目: 这是客户端的无效数据, 不是鉴权失败
    return jsonResp({ ok: true, status: "empty", applied: 0 }, 200);
  }

  // 变速局 PB 拦截: 若 PB 关联的种子(seed)对局存在 clock_speedup 标记或 clock_ratio 偏离 1.0±5%,
  // 则拒绝该条 PB 入库 (正常未登顶的赛段 PB 不受影响, 只挡变速证据确凿的局)
  // 走 idx_settled_seed 索引分片查询, 避免 D1 单语句 100 绑定参数上限与全表扫
  let cleanEntries = entries;
  try {
    const seeds = [];
    for (const e of entries) if (e.seed > 0 && seeds.indexOf(e.seed) < 0) seeds.push(e.seed);
    const badSeeds = new Set();
    for (let start = 0; start < seeds.length; start += 40) {
      const slice = seeds.slice(start, start + 40);
      const placeholders = slice
        .map(function () {
          return "?";
        })
        .join(",");
      const badSeedRows = await env.DB.prepare(
        `SELECT DISTINCT s.seed FROM settled_matches s
         WHERE s.seed IN (${placeholders})
           AND EXISTS (
             SELECT 1 FROM match_integrity mi
             WHERE mi.match_key = s.match_key
               AND mi.submitter_steam_id = ?
               AND (mi.reason LIKE '%clock_speedup%' OR ABS(mi.clock_ratio - 1.0) > 0.05)
           )`,
      )
        .bind(...slice, steamId)
        .all();
      for (const r of badSeedRows.results || []) badSeeds.add(Number(r.seed));
    }
    if (badSeeds.size > 0) {
      cleanEntries = entries.filter(function (e) {
        return !badSeeds.has(Number(e.seed));
      });
      console.warn(`[pbs] 拒绝变速对局产出的 PB steamId=${steamId} filtered=${entries.length - cleanEntries.length}`);
    }
  } catch (err) {
    console.warn("[pbs] 变速 PB 复核异常(放行): " + (err && err.message ? err.message : err));
  }

  if (cleanEntries.length === 0) {
    return jsonResp({ ok: true, status: "rejected_speedhack", applied: 0 }, 200);
  }

  const now = Date.now();
  // 每条 PB 合并为单条原子 UPSERT (含 playstyle 复合主键):
  //   - PB 成绩列只在 excluded.time_ms < player_pbs.time_ms 时覆盖;
  //     更新时客户端没带 achievedAt(0) 则保留库里原有达成时间, 首次插入才回退为 now
  //   - finishes/total_ms 只在 excluded.finishes > player_pbs.finishes 时单调推进
  //   - WHERE 守卫保证两项都无变化时 0 磁盘写
  const statements = cleanEntries.map(function (e) {
    const insertAchievedAt = e.achievedAt > 0 ? e.achievedAt : now;
    return env.DB.prepare(
      `INSERT INTO player_pbs (steam_id, category, sub_key, playstyle, time_ms, level_index, seed, ascent, format, achieved_at, finishes, total_ms)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
       ON CONFLICT(steam_id, category, sub_key, playstyle) DO UPDATE SET
         time_ms = CASE WHEN excluded.time_ms < player_pbs.time_ms THEN excluded.time_ms ELSE player_pbs.time_ms END,
         level_index = CASE WHEN excluded.time_ms < player_pbs.time_ms THEN excluded.level_index ELSE player_pbs.level_index END,
         seed = CASE WHEN excluded.time_ms < player_pbs.time_ms THEN excluded.seed ELSE player_pbs.seed END,
         ascent = CASE WHEN excluded.time_ms < player_pbs.time_ms THEN excluded.ascent ELSE player_pbs.ascent END,
         format = CASE WHEN excluded.time_ms < player_pbs.time_ms THEN excluded.format ELSE player_pbs.format END,
         achieved_at = CASE WHEN excluded.time_ms < player_pbs.time_ms
                            THEN (CASE WHEN ? > 0 THEN ? ELSE player_pbs.achieved_at END)
                            ELSE player_pbs.achieved_at END,
         finishes = CASE WHEN excluded.finishes > player_pbs.finishes THEN excluded.finishes ELSE player_pbs.finishes END,
         total_ms = CASE WHEN excluded.finishes > player_pbs.finishes THEN excluded.total_ms ELSE player_pbs.total_ms END
       WHERE excluded.time_ms < player_pbs.time_ms OR excluded.finishes > player_pbs.finishes`,
    ).bind(
      steamId,
      e.category,
      e.subKey,
      e.playstyle,
      e.timeMs,
      e.levelIndex,
      e.seed,
      e.ascent,
      e.format,
      insertAchievedAt,
      e.finishes,
      e.totalMs,
      e.achievedAt,
      e.achievedAt,
    );
  });

  await env.DB.batch(statements);
  return jsonResp({ ok: true, status: "updated", applied: cleanEntries.length }, 200);
}
