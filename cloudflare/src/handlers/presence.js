// 实时在线状态: PCSR 客户端自报, 与 RANKED 大厅接口完全解耦
//
// 三个出口:
//   POST /api/presence            心跳上报 + 返回全服聚合 (一次往返, 省一次 GET)
//   GET  /api/presence/summary    只读聚合, 给网站用
//   GET  /api/presence/trend      5 分钟粒度趋势序列
import { jsonResp, HttpError } from "../lib/http.js";

// 心跳判活窗口: 5s 一次心跳时容错 18 次, 面板关闭降到 20s 时也够 4 次
export const PRESENCE_TTL_MS = 90 * 1000;
// 趋势快照粒度
export const SNAPSHOT_BUCKET_MS = 5 * 60 * 1000;
// 崩溃留下的僵尸行清理门槛 (远大于 TTL, 避免误删刚上报的)
const PURGE_AGE_MS = 10 * 60 * 1000;
// 僵尸清理降频: 每次心跳都 DELETE 一次纯属浪费写入配额,
// 攒够这么多条心跳才清理一次, 单次写入量降两个数量级
const PURGE_EVERY_N_WRITES = 20;
let _writesSincePurge = 0;

// 聚合结果在 isolate 内短缓存: 高频心跳不必每次都跑一遍 GROUP BY
const AGG_TTL_MS = 8 * 1000;
// 写入触发的强制失效也有最小间隔
const AGG_DIRTY_MIN_MS = 2 * 1000;
let _aggCache = null;
let _aggCachedAt = 0;
let _aggDirty = false;

const PHASES = { queued: "waiting", active: "active" };

function roundBucket(ms) {
  return Math.floor(ms / SNAPSHOT_BUCKET_MS) * SNAPSHOT_BUCKET_MS;
}

// ===== 校验 =====
// steamId 是 17 位数字 (SteamID64); 其余字段越界一律夹到合法区间,
// 不做严格拒绝: 心跳是后台静默请求, 回 400 只会让客户端白白放弃一次同步
function normalizeSteamId(raw) {
  const id = String(raw || "").trim();
  if (!/^\d{17}$/.test(id)) throw new HttpError(400, "Invalid steamId");
  return id;
}

function clampInt(value, min, max, fallback) {
  const n = parseInt(value, 10);
  if (!isFinite(n)) return fallback;
  return Math.max(min, Math.min(max, n));
}

function normalizeRoomCode(raw) {
  return String(raw || "")
    .replace(/[^A-Za-z0-9]/g, "")
    .slice(0, 16);
}

// ===== 聚合 =====
// 单次 GROUP BY 拿到 赛制 x 天阶 x 阶段 的人数, 再在内存里摊平成固定形状。
// 形状固定对 UI 很关键: 面板不需要处理"某个天阶没人所以字段缺失"的情况。
async function loadAggregate(env, now) {
  if (_aggCache) {
    const age = now - _aggCachedAt;
    if (age < AGG_TTL_MS && !_aggDirty) return _aggCache;
    // 脏了但还没到最小重算间隔: 先吃陈旧值, 避免高频写入把 GROUP BY 打成筛子
    if (age < AGG_DIRTY_MIN_MS) return _aggCache;
  }

  const since = now - PRESENCE_TTL_MS;
  const res = await env.DB.prepare(
    `SELECT phase, format, ascent, COUNT(*) AS c
       FROM presence
      WHERE last_seen >= ?
      GROUP BY phase, format, ascent`,
  )
    .bind(since)
    .all();

  const rows = (res && res.results) || [];
  let waiting = 0;
  let active = 0;
  // key = format|ascent
  const cells = new Map();
  const formats = new Map();

  for (const row of rows) {
    const count = Number(row.c) || 0;
    if (count <= 0) continue;
    const phase = String(row.phase || "");
    const bucket = PHASES[phase];
    if (!bucket) continue;
    const format = Number(row.format);
    const ascent = Number(row.ascent);

    if (bucket === "waiting") waiting += count;
    else active += count;

    const key = format + "|" + ascent;
    let cell = cells.get(key);
    if (!cell) {
      cell = { format, ascent, waiting: 0, active: 0 };
      cells.set(key, cell);
    }
    cell[bucket] += count;

    let fmt = formats.get(format);
    if (!fmt) {
      fmt = { format, waiting: 0, active: 0 };
      formats.set(format, fmt);
    }
    fmt[bucket] += count;
  }

  const ascents = Array.from(cells.values())
    .map((c) => ({
      format: c.format,
      ascent: c.ascent,
      waiting: c.waiting,
      active: c.active,
      players: c.waiting + c.active,
    }))
    .sort((a, b) => a.format - b.format || a.ascent - b.ascent);

  const byFormat = Array.from(formats.values())
    .map((f) => ({ format: f.format, waiting: f.waiting, active: f.active, players: f.waiting + f.active }))
    .sort((a, b) => a.format - b.format);

  _aggCache = {
    online: waiting + active,
    waiting,
    active,
    byFormat,
    ascents,
    generatedAt: now,
  };
  _aggCachedAt = now;
  _aggDirty = false;
  return _aggCache;
}

function statsPayload(agg, now) {
  return {
    online: agg.online,
    waiting: agg.waiting,
    active: agg.active,
    byFormat: agg.byFormat,
    ascents: agg.ascents,
    refreshedAt: now,
    // 客户端据此判断"是否真的有人在玩", 空池时 UI 该显示暂无数据而不是 0
    empty: agg.online === 0,
  };
}

// ===== POST /api/presence =====
// phase=idle 或 offline=true 表示主动离线: 直接删行, 不等 TTL。
export async function handlePresencePost(body, env) {
  const now = Date.now();
  const steamId = normalizeSteamId(body.steamId);

  const offline = body.offline === true || String(body.phase || "") === "idle";
  const clientVer = String(body.clientVer || "").slice(0, 32);

  if (offline) {
    await env.DB.prepare("DELETE FROM presence WHERE steam_id = ?").bind(steamId).run();
  } else {
    const phase = String(body.phase || "");
    const bucket = PHASES[phase];
    if (!bucket) throw new HttpError(400, "Invalid phase");
    // 赛制 -1..2, 天阶 -1..8: 与客户端 AscentBounds 一致, 越界视为脏数据直接夹紧
    const format = clampInt(body.format, -1, 2, -1);
    const ascent = clampInt(body.ascent, -1, 8, -1);
    const roomCode = normalizeRoomCode(body.roomCode);

    await env.DB.prepare(
      `INSERT INTO presence (steam_id, format, ascent, phase, room_code, client_ver, first_seen, last_seen)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?)
       ON CONFLICT(steam_id) DO UPDATE SET
         format = excluded.format,
         ascent = excluded.ascent,
         phase = excluded.phase,
         room_code = excluded.room_code,
         client_ver = excluded.client_ver,
         last_seen = excluded.last_seen`,
    )
      .bind(steamId, format, ascent, phase, roomCode, clientVer, now, now)
      .run();
  }

  // 僵尸行清理降频执行: 正常情况 TTL 已足够把掉线玩家排除在聚合之外,
  // 这里只是防止表无限留着无效行, 完全不需要每次都跑
  _writesSincePurge++;
  if (_writesSincePurge >= PURGE_EVERY_N_WRITES) {
    _writesSincePurge = 0;
    try {
      await env.DB.prepare("DELETE FROM presence WHERE last_seen < ?")
        .bind(now - PURGE_AGE_MS)
        .run();
    } catch (e) {
      // 清理失败不影响本次心跳
    }
  }

  // 自己的写入会改变聚合: 标脏而不是直接丢弃, 由 loadAggregate 按最小间隔重算
  _aggDirty = true;
  const agg = await loadAggregate(env, now);
  return jsonResp({ ok: true, stats: statsPayload(agg, now), serverNow: now }, 200, {
    // 心跳响应绝不进缓存, 否则会拿到别人的 last_seen
    "Cache-Control": "no-store",
  });
}

// ===== GET /api/presence/summary =====
export async function handlePresenceSummary(env) {
  const now = Date.now();
  const agg = await loadAggregate(env, now);
  return jsonResp({ ok: true, ...statsPayload(agg, now) }, 200, {
    "Cache-Control": "public, max-age=10",
  });
}

// ===== GET /api/presence/trend =====
// 只回已经落库的桶; 当前时刻的实时值由调用方用 summary 拼在末尾,
// 避免趋势接口自己又要跑一次聚合
export async function handlePresenceTrend(url, env) {
  const now = Date.now();
  const hoursRaw = parseInt(url.searchParams.get("hours"), 10);
  const hours = Math.max(1, Math.min(72, isFinite(hoursRaw) ? hoursRaw : 24));
  const since = now - hours * 60 * 60 * 1000;

  const res = await env.DB.prepare(
    `SELECT bucket_at, online, waiting, active, detail
       FROM presence_snapshots
      WHERE bucket_at >= ?
      ORDER BY bucket_at ASC
      LIMIT 900`,
  )
    .bind(since)
    .all();

  const points = ((res && res.results) || []).map((row) => {
    let detail = null;
    try {
      detail = JSON.parse(row.detail || "{}");
    } catch (e) {
      detail = null;
    }
    return {
      at: Number(row.bucket_at),
      online: Number(row.online) || 0,
      waiting: Number(row.waiting) || 0,
      active: Number(row.active) || 0,
      byFormat: (detail && detail.byFormat) || [],
    };
  });

  return jsonResp({ ok: true, hours, bucketMs: SNAPSHOT_BUCKET_MS, points, refreshedAt: now }, 200, {
    "Cache-Control": "public, max-age=60",
  });
}

// ===== Cron Trigger: 每 5 分钟落一个趋势桶 =====
export async function handlePresenceScheduled(env) {
  const now = Date.now();
  // 定时任务必须读最新值, 不能吃 isolate 缓存
  _aggCache = null;
  _aggDirty = false;
  const agg = await loadAggregate(env, now);
  const bucketAt = roundBucket(now);

  await env.DB.prepare(
    `INSERT INTO presence_snapshots (bucket_at, online, waiting, active, detail)
     VALUES (?, ?, ?, ?, ?)
     ON CONFLICT(bucket_at) DO UPDATE SET
       online = excluded.online,
       waiting = excluded.waiting,
       active = excluded.active,
       detail = excluded.detail`,
  )
    .bind(
      bucketAt,
      agg.online,
      agg.waiting,
      agg.active,
      JSON.stringify({ byFormat: agg.byFormat, ascents: agg.ascents }),
    )
    .run();

  // 趋势表只留 7 天, 否则会无限增长
  const cutoff = now - 7 * 24 * 60 * 60 * 1000;
  await env.DB.prepare("DELETE FROM presence_snapshots WHERE bucket_at < ?").bind(cutoff).run();
  // 僵尸行清理
  await env.DB.prepare("DELETE FROM presence WHERE last_seen < ?")
    .bind(now - PURGE_AGE_MS)
    .run();

  return jsonResp({ ok: true, bucketAt, online: agg.online }, 200, { "Cache-Control": "no-store" });
}
