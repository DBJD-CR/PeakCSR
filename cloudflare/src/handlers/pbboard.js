// 全服速通榜 (PB 台账 / BPT 聚合排名)
//
// 支持类别: allpeak / ascent / bpt / sprint / segment
// 玩法维度: playstyle 0 标准 / 1 纯体术
// 视图: view=best (time_ms) / view=avg (total_ms / finishes, 需样本 >= MIN_AVG_FINISHES); BPT 固定按最佳处理, 忽略 view
// 冲刺与赛段额外返回 overview(10 个主群系的榜首), 供客户端 5x2 小表格展示
import { jsonResp, parseMaybeInt } from "../lib/http.js";

const MAX_LIMIT = 100;
const DEFAULT_LIMIT = 50;
// 平均视图最少样本数: 避免单次成绩霸榜, 主榜与概览榜首共用同一门槛
const MIN_AVG_FINISHES = 10;
// 冲刺/赛段顶部 5x2 小表格覆盖 10 个可采集群系
// 客户端按 PcsrBiomes.TrackableBiomes() 顺序渲染 (排除顶峰), 这里返回全部榜首
const OVERVIEW_SUBKEY_MIN = 0;
const OVERVIEW_SUBKEY_MAX = 10;

function clampInt(raw, fallback, min, max) {
  const n = parseMaybeInt(raw, fallback);
  return Math.min(max, Math.max(min, n));
}

function clampPlaystyle(raw) {
  const n = parseMaybeInt(raw, 0);
  return n === 1 ? 1 : 0;
}

function normalizeView(raw) {
  return String(raw || "")
    .trim()
    .toLowerCase() === "avg"
    ? "avg"
    : "best";
}

function normalizeEntry(row, rank) {
  return {
    rank,
    steam_id: row.steam_id || "",
    player_name: row.player_name || "",
    nickname: row.nickname || "",
    country: row.country || "",
    elo: row.elo || 1000,
    sub_key: row.sub_key || 0,
    value_ms: row.value_ms || 0,
    finishes: row.finishes || 0,
    total_ms: row.total_ms || 0,
    achieved_at: row.achieved_at || 0,
    route: Array.isArray(row.route) ? row.route : [],
    segments: Array.isArray(row.segments) ? row.segments : [],
  };
}

// 冲刺 / 赛段顶部的 8 个主群系榜首
async function fetchOverview(env, category, playstyle, view) {
  const avg = view === "avg";
  const valueExpr = avg ? "CAST(pp.total_ms / pp.finishes AS INTEGER) AS value_ms" : "pp.time_ms AS value_ms";
  const orderExpr = avg
    ? "(pp.total_ms * 1.0 / pp.finishes) ASC, pp.finishes DESC, pp.steam_id ASC"
    : "pp.time_ms ASC, pp.achieved_at ASC, pp.steam_id ASC";
  const validWhere = avg ? `pp.finishes >= ${MIN_AVG_FINISHES} AND pp.total_ms > 0` : "pp.time_ms > 0";

  const sql = `
    SELECT * FROM (
      SELECT pp.steam_id, pp.sub_key, ${valueExpr}, pp.finishes, pp.total_ms, pp.achieved_at,
             COALESCE(p.player_name, '') AS player_name,
             COALESCE(p.nickname, '') AS nickname,
             COALESCE(p.country, '') AS country,
             COALESCE(p.elo, 1000) AS elo,
             ROW_NUMBER() OVER (PARTITION BY pp.sub_key ORDER BY ${orderExpr}) AS rn
      FROM player_pbs pp
      LEFT JOIN players p ON p.steam_id = pp.steam_id
      WHERE pp.category = ? AND pp.playstyle = ? AND ${validWhere}
        AND pp.sub_key BETWEEN ? AND ?
    ) WHERE rn = 1
    ORDER BY sub_key ASC`;

  const res = await env.DB.prepare(sql).bind(category, playstyle, OVERVIEW_SUBKEY_MIN, OVERVIEW_SUBKEY_MAX).all();
  const rows = (res && res.results) || [];
  return rows.map(function (r) {
    return {
      sub_key: r.sub_key || 0,
      steam_id: r.steam_id || "",
      player_name: r.player_name || "",
      nickname: r.nickname || "",
      country: r.country || "",
      elo: r.elo || 1000,
      value_ms: r.value_ms || 0,
      finishes: r.finishes || 0,
      achieved_at: r.achieved_at || 0,
    };
  });
}

// 全山 / 天阶 / 冲刺 / 赛段的常规单项排序
async function handleRegularBoard(url, env, category, subKey, playstyle, view, limit, offset) {
  const avg = view === "avg";
  const valueExpr = avg ? "CAST(pp.total_ms / pp.finishes AS INTEGER) AS value_ms" : "pp.time_ms AS value_ms";
  const validWhere = avg ? `pp.finishes >= ${MIN_AVG_FINISHES} AND pp.total_ms > 0` : "pp.time_ms > 0";
  const orderExpr = avg
    ? "(pp.total_ms * 1.0 / pp.finishes) ASC, pp.finishes DESC, pp.steam_id ASC"
    : "pp.time_ms ASC, pp.achieved_at ASC, pp.steam_id ASC";

  const whereSql = "pp.category = ? AND pp.sub_key = ? AND pp.playstyle = ? AND " + validWhere;

  const [listRes, countRes] = await Promise.all([
    env.DB.prepare(
      `SELECT pp.steam_id, pp.sub_key, ${valueExpr}, pp.finishes, pp.total_ms, pp.achieved_at,
              COALESCE(p.player_name, '') AS player_name,
              COALESCE(p.nickname, '') AS nickname,
              COALESCE(p.country, '') AS country,
              COALESCE(p.elo, 1000) AS elo
       FROM player_pbs pp
       LEFT JOIN players p ON p.steam_id = pp.steam_id
       WHERE ${whereSql}
       ORDER BY ${orderExpr}
       LIMIT ? OFFSET ?`,
    )
      .bind(category, subKey, playstyle, limit, offset)
      .all(),
    env.DB.prepare(`SELECT COUNT(*) AS c FROM player_pbs pp WHERE ${whereSql}`)
      .bind(category, subKey, playstyle)
      .first(),
  ]);

  const rows = (listRes && listRes.results) || [];
  const entries = rows.map(function (r, i) {
    return normalizeEntry(r, offset + i + 1);
  });
  const total = (countRes && countRes.c) || 0;
  const overview = category === 2 || category === 3 ? await fetchOverview(env, category, playstyle, view) : [];

  return jsonResp(
    {
      ok: true,
      refreshedAt: Date.now(),
      limit,
      offset,
      total,
      entries,
      overview,
    },
    200,
  );
}

// BPT 四层互斥候选: 海岸 | 雨林/森蕈 | 雪山/方山 | (火山+熔炉)/(雾沼+城塞)
const BPT_LAYERS = [
  [[0]],
  [[1], [2]],
  [[3], [4]],
  [
    [5, 6],
    [7, 8],
  ],
];

// 逐层挑选总用时最小的完整候选路径, 返回选中的群系与对应赛段 PB
function pickBptRoute(seg) {
  const route = [];
  const segments = [];
  let total = 0;
  for (const layer of BPT_LAYERS) {
    let bestPath = null;
    let bestMs = 0;
    for (const path of layer) {
      let sum = 0;
      let complete = true;
      for (const biome of path) {
        const ms = seg[biome] || 0;
        if (ms <= 0) {
          complete = false;
          break;
        }
        sum += ms;
      }
      if (!complete) continue;
      if (bestPath === null || sum < bestMs) {
        bestPath = path;
        bestMs = sum;
      }
    }
    if (!bestPath) return null;
    total += bestMs;
    for (const biome of bestPath) {
      route.push(biome);
      segments.push({ biome, ms: seg[biome] });
    }
  }
  return { total, route, segments };
}

// BPT: 由 4 层互斥赛段 PB 组合, 任一层缺数据即不入榜
// BPT 语义固定为最佳组合: 忽略 view 参数, 不接受平均视图
async function handleBptBoard(env, playstyle, limit, offset) {
  const res = await env.DB.prepare(
    `SELECT pp.steam_id, pp.sub_key, pp.time_ms, pp.total_ms, pp.finishes,
            COALESCE(p.player_name, '') AS player_name,
            COALESCE(p.nickname, '') AS nickname,
            COALESCE(p.country, '') AS country,
            COALESCE(p.elo, 1000) AS elo
     FROM player_pbs pp
     LEFT JOIN players p ON p.steam_id = pp.steam_id
     WHERE pp.category = 3 AND pp.playstyle = ? AND pp.sub_key BETWEEN 0 AND 8`,
  )
    .bind(playstyle)
    .all();

  const rows = (res && res.results) || [];
  const players = new Map();
  for (let i = 0; i < rows.length; i++) {
    const r = rows[i];
    const value = r.time_ms > 0 ? r.time_ms : 0;
    if (value <= 0) continue;

    const sid = r.steam_id;
    if (!sid) continue;
    let p = players.get(sid);
    if (!p) {
      p = {
        steam_id: sid,
        player_name: r.player_name || "",
        nickname: r.nickname || "",
        country: r.country || "",
        elo: r.elo || 1000,
        seg: {},
      };
      players.set(sid, p);
    }
    p.seg[r.sub_key] = value;
  }

  const ranked = [];
  for (const p of players.values()) {
    const best = pickBptRoute(p.seg);
    if (!best) continue;
    ranked.push({
      steam_id: p.steam_id,
      player_name: p.player_name,
      nickname: p.nickname,
      country: p.country,
      elo: p.elo,
      sub_key: 0,
      value_ms: best.total,
      finishes: 0,
      total_ms: 0,
      achieved_at: 0,
      route: best.route,
      segments: best.segments,
    });
  }

  ranked.sort(function (a, b) {
    if (a.value_ms !== b.value_ms) return a.value_ms - b.value_ms;
    return a.steam_id < b.steam_id ? -1 : a.steam_id > b.steam_id ? 1 : 0;
  });

  const total = ranked.length;
  const entries = ranked.slice(offset, offset + limit).map(function (r, i) {
    return normalizeEntry(r, offset + i + 1);
  });

  return jsonResp(
    {
      ok: true,
      refreshedAt: Date.now(),
      limit,
      offset,
      total,
      entries,
      overview: [],
    },
    200,
  );
}

export async function handlePbBoard(url, env) {
  const kind = String(url.searchParams.get("kind") || "allpeak")
    .trim()
    .toLowerCase();
  const playstyle = clampPlaystyle(url.searchParams.get("playstyle"));
  const view = normalizeView(url.searchParams.get("view"));
  const limit = clampInt(url.searchParams.get("limit"), DEFAULT_LIMIT, 1, MAX_LIMIT);
  const offset = clampInt(url.searchParams.get("offset"), 0, 0, Number.MAX_SAFE_INTEGER);

  if (kind === "bpt") {
    return await handleBptBoard(env, playstyle, limit, offset);
  }

  let category = 0;
  let subKey = 0;
  if (kind === "allpeak") {
    category = 0;
    subKey = 0;
  } else if (kind === "ascent") {
    category = 1;
    subKey = clampInt(url.searchParams.get("subKey"), 7, 1, 8);
  } else if (kind === "sprint") {
    category = 2;
    subKey = clampInt(url.searchParams.get("subKey"), 0, 0, 10);
  } else if (kind === "segment") {
    category = 3;
    subKey = clampInt(url.searchParams.get("subKey"), 0, 0, 10);
  } else {
    return jsonResp({ ok: false, error: "Unknown board kind" }, 400);
  }

  return await handleRegularBoard(url, env, category, subKey, playstyle, view, limit, offset);
}
