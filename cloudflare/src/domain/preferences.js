// 从 settled_matches 现场推导"最常玩难度 / 最常玩模式"
//
// 为什么放在服务端:
//   players 表只有 favorite_ascent / favorite_format 两个"结论列", 没有
//   ascent_games / format_games 这类统计原料
//   settled_matches 里本来就有每一局的 ascent / format, 重算完全是免费的,
//   所以以它为准, 让这项数据天然具备云端可恢复性
//
// 口径与客户端保持一致:取场次最多的那一档; 并列时取较小索引

// 天阶难度合法区间: -1 (菜鸟新人) ~ 8, 与 RoomMagicCodec.MinAscent/MaxAscent 对齐
const MIN_ASCENT = -1;
const MAX_ASCENT = 8;
// 赛制下标: 0 全山标准 / 1 高难天阶 / 2 单群系冲刺
const MIN_FORMAT = 0;
const MAX_FORMAT = 2;

// 可选的国籍白名单与客户端 PcsrCountries.All 保持一致
// 新增国家时两边同步改, 否则客户端选得出来、云端却会被清空
export const SUPPORTED_COUNTRIES = [
  "CN",
  "JP",
  "KR",
  "SG",
  "MY",
  "TH",
  "VN",
  "ID",
  "PH",
  "IN",
  "AU",
  "NZ",
  "US",
  "CA",
  "MX",
  "BR",
  "AR",
  "CL",
  "GB",
  "IE",
  "DE",
  "FR",
  "NL",
  "BE",
  "CH",
  "AT",
  "IT",
  "ES",
  "PT",
  "PL",
  "CZ",
  "SE",
  "NO",
  "DK",
  "FI",
  "IS",
  "UA",
  "RU",
  "TR",
  "AE",
  "SA",
  "IL",
  "ZA",
  "EG",
  "NG",
];

// 主权归一: 港澳台折回 CN, 非主权实体直接清空。
// 与客户端 PcsrCountries.Normalize 同口径, 保证两边最终落库的值一致。
const SOVEREIGN_ALIAS = {
  TW: "CN",
  HK: "CN",
  MO: "CN",
  UN: "",
  EU: "",
  XK: "",
  AQ: "",
};

const COUNTRY_SET = new Set(SUPPORTED_COUNTRIES);

// 任意输入 -> 合法国家码或空串 (空串 = 未设置)
export function normalizeCountry(raw) {
  if (typeof raw !== "string") return "";
  const code = raw.trim().toUpperCase();
  if (!/^[A-Z]{2}$/.test(code)) return "";
  if (Object.prototype.hasOwnProperty.call(SOVEREIGN_ALIAS, code)) {
    return SOVEREIGN_ALIAS[code];
  }
  return COUNTRY_SET.has(code) ? code : "";
}

// ===== 推导结果短缓存 =====
const DERIVE_TTL_MS = 120 * 1000;
const MAX_DERIVE_KEYS = 2000;
// 偏好只反映近期常玩风格: 限定近 180 天窗口, 配合 (steam_id, settled_at) 索引避免全历史扫描
const PREF_WINDOW_MS = 180 * 24 * 60 * 60 * 1000;
const _deriveCache = new Map();

function cacheGet(key, now) {
  const hit = _deriveCache.get(key);
  if (!hit) return null;
  if (now - hit.at >= DERIVE_TTL_MS) {
    _deriveCache.delete(key);
    return null;
  }
  return hit.val;
}

function cacheSet(key, val, now) {
  _deriveCache.set(key, { at: now, val });
  if (_deriveCache.size > MAX_DERIVE_KEYS) {
    for (const entry of _deriveCache) {
      if (now - entry[1].at >= DERIVE_TTL_MS) _deriveCache.delete(entry[0]);
    }
    while (_deriveCache.size > MAX_DERIVE_KEYS) {
      const oldest = _deriveCache.keys().next();
      if (oldest.done) break;
      _deriveCache.delete(oldest.value);
    }
  }
}

// 推导结果: { favoriteAscent, favoriteFormat, settledGames }
// 没有可用对局时返回 -999 / -1 (与 players 表的哨兵值一致)
export async function derivePreferences(db, steamId) {
  const empty = { favoriteAscent: -999, favoriteFormat: -1, settledGames: 0 };
  if (!steamId) return empty;

  const cacheKey = "s|" + steamId;
  const cached = cacheGet(cacheKey, Date.now());
  if (cached) return cached;

  let rows;
  try {
    const res = await db
      .prepare(
        `SELECT ascent, format, COUNT(*) AS games
         FROM settled_matches
        WHERE is_void = 0 AND settled_at >= ?
          AND (winner_steam_id = ? OR loser_steam_id = ?)
        GROUP BY ascent, format`,
      )
      .bind(Date.now() - PREF_WINDOW_MS, steamId, steamId)
      .all();
    rows = (res && res.results) || [];
  } catch (e) {
    // 推导失败绝不能让档案接口 500: 退化成"暂无数据", 客户端仍可自行显示本地值
    return empty;
  }

  const ascentGames = new Map();
  const formatGames = new Map();
  let total = 0;

  for (const r of rows) {
    const games = Number(r.games) || 0;
    if (games <= 0) continue;

    const ascent = Number(r.ascent);
    if (isFinite(ascent) && ascent >= MIN_ASCENT && ascent <= MAX_ASCENT) {
      ascentGames.set(ascent, (ascentGames.get(ascent) || 0) + games);
    }
    const format = Number(r.format);
    if (isFinite(format) && format >= MIN_FORMAT && format <= MAX_FORMAT) {
      formatGames.set(format, (formatGames.get(format) || 0) + games);
    }
    total += games;
  }

  const result = {
    favoriteAscent: pickMostFrequent(ascentGames, -999),
    favoriteFormat: pickMostFrequent(formatGames, -1),
    settledGames: total,
  };
  cacheSet(cacheKey, result, Date.now());
  return result;
}

// 批量版偏好推导 (天梯榜用)
// 分片原因: D1 单条语句绑定参数上限 100, 每个 id 在 SQL 里出现两次,
// 所以一片取 45 (90 个参数) 留出余量
const BATCH_CHUNK_SIZE = 45;

// 返回 Map<steamId, { favoriteAscent, favoriteFormat, settledGames }>
// 任何异常都退化成空 Map, 让调用方保留 players 表里的原值
export async function derivePreferencesBatch(db, steamIds) {
  const result = new Map();
  const ids = Array.isArray(steamIds) ? steamIds.filter(Boolean) : [];
  if (ids.length === 0) return result;

  // 缓存键用排序后的 id 串: 同一批玩家无论顺序如何都命中同一条缓存
  const now = Date.now();
  const cacheKey = "b|" + ids.slice().sort().join(",");
  const cached = cacheGet(cacheKey, now);
  if (cached) return cached;

  const sinceMs = now - PREF_WINDOW_MS;
  for (let start = 0; start < ids.length; start += BATCH_CHUNK_SIZE) {
    const chunk = ids.slice(start, start + BATCH_CHUNK_SIZE);
    const placeholders = chunk
      .map(function () {
        return "?";
      })
      .join(", ");
    let rows;
    try {
      const res = await db
        .prepare(
          `SELECT sid, ascent, format, COUNT(*) AS games FROM (
           SELECT winner_steam_id AS sid, ascent, format FROM settled_matches
            WHERE is_void = 0 AND settled_at >= ? AND winner_steam_id IN (${placeholders})
           UNION ALL
           SELECT loser_steam_id AS sid, ascent, format FROM settled_matches
            WHERE is_void = 0 AND settled_at >= ? AND loser_steam_id IN (${placeholders})
         ) GROUP BY sid, ascent, format`,
        )
          .bind(sinceMs, ...chunk, sinceMs, ...chunk)
          .all();
      rows = (res && res.results) || [];
    } catch (e) {
      // 整片失败不影响其它片: 这一片玩家退回原列值
      continue;
    }
    accumulateRows(result, rows);
  }

  // 补上没有任何对局的玩家, 让调用方能区分"没数据"与"漏查"
  for (const id of ids) {
    if (!result.has(id))
      result.set(id, {
        favoriteAscent: -999,
        favoriteFormat: -1,
        settledGames: 0,
      });
  }
  cacheSet(cacheKey, result, now);
  return result;
}

// 把聚合行按 sid 分组累加, 再为每个 sid 选出最常玩档位
function accumulateRows(result, rows) {
  const perPlayer = new Map();
  for (const r of rows) {
    const sid = r.sid;
    if (!sid) continue;
    const games = Number(r.games) || 0;
    if (games <= 0) continue;
    let bucket = perPlayer.get(sid);
    if (!bucket) {
      bucket = { ascentGames: new Map(), formatGames: new Map(), total: 0 };
      perPlayer.set(sid, bucket);
    }
    const ascent = Number(r.ascent);
    if (isFinite(ascent) && ascent >= MIN_ASCENT && ascent <= MAX_ASCENT) {
      bucket.ascentGames.set(ascent, (bucket.ascentGames.get(ascent) || 0) + games);
    }
    const format = Number(r.format);
    if (isFinite(format) && format >= MIN_FORMAT && format <= MAX_FORMAT) {
      bucket.formatGames.set(format, (bucket.formatGames.get(format) || 0) + games);
    }
    bucket.total += games;
  }

  for (const entry of perPlayer) {
    const sid = entry[0];
    const bucket = entry[1];
    result.set(sid, {
      favoriteAscent: pickMostFrequent(bucket.ascentGames, -999),
      favoriteFormat: pickMostFrequent(bucket.formatGames, -1),
      settledGames: bucket.total,
    });
  }
}

// 场次最多者胜出; 并列取较小键 (与客户端"严格大于才替换"的遍历顺序一致)
function pickMostFrequent(counts, fallback) {
  let bestKey = fallback;
  let bestGames = 0;
  const keys = Array.from(counts.keys()).sort((a, b) => a - b);
  for (const key of keys) {
    const games = counts.get(key);
    if (games > bestGames) {
      bestGames = games;
      bestKey = key;
    }
  }
  return bestGames > 0 ? bestKey : fallback;
}
