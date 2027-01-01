// PCSR 1v1 评分与防刷分领域核心 (Cloudflare Worker 端)
// 口径与 src/Core/Rating/* 完全一致: 参数直接读取 shared/rating-rules.json (单一事实源)
// 构建时 esbuild 会把该 JSON 打进 bundle, 改参数后重新 wrangler deploy 即生效
import rules from "../../../shared/rating-rules.json";

// ===== 倍率表 =====
export function getAscentMultiplier(ascent) {
  const a = Math.max(-1, Math.min(8, ascent | 0));
  return a < 0 ? rules.tenderfootMultiplier : rules.ascentMultipliers[a] || 1.0;
}

// 单群系冲刺路线倍率: 1 海岸 0.16 / 2 雨林·森蕈 0.20 / 3 雪山·方山 0.26 / 4 火山·雾沼 0.40
// 未知路线兜底 0.20x, 与客户端 EloEngine 同口径
export function getBiomeSprintRouteFactor(route) {
  const table = rules.biomeSprintRouteFactors || {};
  const factor = Number(table[String(Number(route) || 0)]);
  return factor > 0 ? factor : 0.2;
}

// 单群系冲刺下的天阶倍率映射: 天阶 4 -> 天阶 3, 天阶 8 -> 天阶 7; 其他赛制不受影响
function resolveAscentForFormat(format, ascent) {
  const a = Math.max(-1, Math.min(8, ascent | 0));
  if (format === 2) {
    const remap = rules.biomeSprintAscentRemap || {};
    const mapped = remap[String(a)];
    if (mapped !== undefined && mapped !== null && Number.isFinite(Number(mapped))) return Number(mapped);
  }
  return a;
}

// 玩法维度倍率: 纯体术 1.20x 只乘基础分权重, 与客户端 GetPlaystyleMultiplier 一致
export function getPlaystyleMultiplier(playstyle) {
  const table = rules.playstyleMultipliers || {};
  if (Number(playstyle) === 1) return Number(table.pureBody) > 0 ? Number(table.pureBody) : 1.2;
  return Number(table.standard) > 0 ? Number(table.standard) : 1.0;
}

// 与客户端 EloEngine.GetModeMultiplier 严格一致
// route 仅在单群系冲刺下生效, 按 1~4 取路线倍率; 其他赛制忽略
// playstyle 省略 (=0) 表示标准玩法
export function getModeMultiplier(format, ascent, route, playstyle = 0) {
  const ascentMult = getAscentMultiplier(resolveAscentForFormat(format, ascent));
  let mult = ascentMult;
  if (format === 2) {
    const factor = getBiomeSprintRouteFactor(route);
    mult = factor * ascentMult;
  }
  mult *= getPlaystyleMultiplier(playstyle);
  return Math.round(mult * 100) / 100;
}

// 与客户端 EloEngine.GetMinLoseDelta / ScaleMinLoseDelta 一致
export function getMinLoseDelta(format) {
  const baseMin = format === 2 ? rules.minLoseDelta.biomeSprint : rules.minLoseDelta.fullPeak;
  return Math.max(1, Number(baseMin) || 1);
}

export function scaleMinLoseDelta(minLoseDelta, antiBoostWeight) {
  const w = Number(antiBoostWeight);
  if (!(w > 0.01)) return 0;
  return Math.max(1, Math.round(minLoseDelta * w));
}

// 与客户端 EloEngine.GetMinWinDelta 严格一致: 保底是绝对下限, 不参与赛制倍率
export function getMinWinDelta(format, ascent, currentElo) {
  const ascentMult = getAscentMultiplier(resolveAscentForFormat(format, ascent));
  const baseMin = format === 2 ? rules.minWinDelta.biomeSprint : rules.minWinDelta.fullPeak;
  const scaled = baseMin * ascentMult;
  let result = format === 2 ? Math.floor(scaled) : Math.round(scaled);
  if (currentElo >= rules.highEloFloor.threshold) {
    result = Math.min(result, rules.highEloFloor.winCap);
  }
  return Math.max(1, result);
}

export function getBaseKFactor(totalGames, currentElo) {
  if (totalGames < rules.placementMatches) return rules.kFactors.placement;
  if (currentElo >= rules.highEloFloor.threshold) return rules.kFactors.highElo;
  return rules.kFactors.regular;
}

// 与客户端 EloEngine.ComputeProgressModifier 严格一致:
// antiBoostWeight 在取整前乘入 bonus, 权重 <= 0.01 时直接返回 0 (不施加补偿)
// currentElo >= highEloFloor.threshold 时取消败方完成度减免, 仅保留进度差修正
// 天阶 8 强制天底: 未进入过天底的一侧进度乘 nadirEntryProgress 压到主山轴,
// 进入过天底保持 [0.83,1.0], 消除"主山 95%"与"天底 95%"同值的歧义
export function computeProgressModifier(
  actualScore,
  selfProgress01,
  oppProgress01,
  format,
  ascent,
  isPlacement,
  antiBoostWeight = 1.0,
  currentElo = 0,
  selfEnteredNadir = false,
  oppEnteredNadir = false,
) {
  const weight = Number(antiBoostWeight);
  if (!isFinite(weight) || weight <= 0.01) return 0;

  const pc = rules.progressCompensation;
  const nadirAscent = Number(pc.nadirRequiredAscent) > 0 ? Number(pc.nadirRequiredAscent) : 8;
  const needsNadir = format !== 2 && Number(ascent) >= nadirAscent;
  const nadirEntry = Number(pc.nadirEntryProgress) > 0 ? Number(pc.nadirEntryProgress) : 0.83;

  let myP = Math.max(0, Math.min(1, Number(selfProgress01) || 0));
  let oppP = Math.max(0, Math.min(1, Number(oppProgress01) || 0));
  if (needsNadir) {
    if (!selfEnteredNadir) myP *= nadirEntry;
    if (!oppEnteredNadir) oppP *= nadirEntry;
  }
  const diff = myP - oppP;

  let scale = format === 2 ? pc.sprintScale : 1.0;
  if (ascent < 0) scale *= pc.tenderfootScale;

  let bonus = 0;
  if (actualScore > 0.75) {
    // 胜方: 领先幅度达 leadCapDiff(25%) 即拉满, 满额为固定值(全山 6 / 单群系 2)
    // 这一路不乘 scale: 定级与常规同额, 不随赛制折减与天阶倍率缩放
    const leadMax = format === 2 ? pc.leadBonus.biomeSprint : pc.leadBonus.fullPeak;
    const leadCapDiff = Number(pc.leadCapDiff) > 0 ? Number(pc.leadCapDiff) : 0.25;
    const leadFactor = Math.max(0, Math.min(1, Math.max(0, diff) / leadCapDiff));
    bonus = leadFactor * leadMax;
  } else if (actualScore < 0.25) {
    const highElo = Number(currentElo) >= rules.highEloFloor.threshold;
    const completionReliefMax = highElo ? 0 : isPlacement ? pc.completionRelief.placement : pc.completionRelief.regular;
    const completionFactor = Math.max(0, Math.min(1, (myP - pc.completionStart) / pc.completionSpan));
    const relief = completionFactor * completionReliefMax;
    const gapTerm = diff * (isPlacement ? pc.gapTerm.placement : pc.gapTerm.regular);
    bonus = (relief + gapTerm) * scale;
  }

  const maxCap = isPlacement ? pc.cap.placement : pc.cap.regular;
  return Math.max(-maxCap, Math.min(maxCap, Math.round(bonus * weight)));
}

// ===== Anti-Boost (方案 1.2.4 修复: 云端结算补齐与客户端一致的防刷分) =====
// 判定顺序与客户端 AntiBoostPolicy.Evaluate 严格一致:
//   频次上限(>=3 -> 0) → 分差(>gapThreshold -> gapWeight) → 第3局衰减(==2 -> repeatWeight) → 1.0
// windowEndAtMs: 本局权威开赛时刻 T_start, 窗口只统计 [T_start - windowMinutes, T_start] 内已结算的历史交手;
//   交手记录仍按 settled_at (结算时间) 落库, 未传 T_start 时回退当前时间
export async function evaluateAntiBoostWeight(db, winnerId, loserId, winnerElo, loserElo, windowEndAtMs = null) {
  const ab = rules.antiBoost;
  const refAt = Number(windowEndAtMs) > 0 ? Number(windowEndAtMs) : Date.now();
  const recentCount = await countRecentEncounters(db, winnerId, loserId, ab.windowMinutes, refAt);
  const gap = Math.abs(winnerElo - loserElo);

  let weight = 1.0;
  if (recentCount >= ab.maxRecentAgainstSameOpponent) {
    weight = 0.0;
  } else if (gap > ab.gapThreshold) {
    weight = ab.gapWeight;
  } else if (recentCount === 2) {
    weight = ab.repeatWeight;
  }

  return { winnerWeight: weight, loserWeight: weight };
}

// 防刷环判定: 近 60 分钟高频且伴随大量低进度速败, 或近 120 分钟疯狂刷局
// 命中时由 report.js 将本局作废 (is_void=1), 双方 ELO 与胜负均不动
export function isFastLossRecord(progress, endReason) {
  const ab = rules.antiBoost;
  const p = Number(progress);
  if (!(p >= 0) || p >= (Number(ab.fastLossMaxProgress) || 0.1)) return false;
  const reason = String(endReason || "").toLowerCase();
  return reason !== "summit";
}

export async function evaluateBoostRingGuard(
  db,
  winnerId,
  loserId,
  winnerProgress,
  loserProgress,
  endReason,
  nowMs = Date.now(),
) {
  const ab = rules.antiBoost;
  if (!ab || (!Number(ab.fastLossMinEncounters) && !Number(ab.volumeMaxEncounters))) {
    return { blocked: false, reason: "" };
  }
  const maxWindowMin = Math.max(Number(ab.fastLossWindowMinutes) || 60, Number(ab.volumeWindowMinutes) || 120);
  const since = nowMs - maxWindowMin * 60 * 1000;
  const { results } = await db
    .prepare(
      `SELECT winner_steam_id, loser_steam_id, winner_progress, loser_progress, end_reason, settled_at
       FROM settled_matches
       WHERE is_void = 0 AND settled_at >= ?
         AND ((winner_steam_id = ? AND loser_steam_id = ?) OR (winner_steam_id = ? AND loser_steam_id = ?))
       ORDER BY settled_at DESC LIMIT 200`,
    )
    .bind(since, winnerId, loserId, loserId, winnerId)
    .all();

  const rows = results || [];
  const fastSince = nowMs - (Number(ab.fastLossWindowMinutes) || 90) * 60 * 1000;
  let recentFastWindowTotal = 0;
  let fastLossCount = 0;
  for (const r of rows) {
    const ts = Number(r.settled_at) || 0;
    if (ts >= fastSince) {
      recentFastWindowTotal++;
      const loserProg = Number(r.loser_progress);
      if (isFastLossRecord(loserProg, r.end_reason)) fastLossCount++;
    }
  }

  // 本局若本身是低进度速败, 计入速败统计
  if (isFastLossRecord(loserProgress, endReason)) {
    recentFastWindowTotal++;
    fastLossCount++;
  }

  const minEnc = Number(ab.fastLossMinEncounters) || 4;
  const minFast = Number(ab.fastLossMinCount) || 3;
  if (recentFastWindowTotal >= minEnc && fastLossCount >= minFast) {
    return {
      blocked: true,
      reason: "boost_fast_ring",
      encounters: recentFastWindowTotal,
      fastLosses: fastLossCount,
    };
  }

  // 本局计入 120 分钟总量 (若本局发生在 fastWindow 内则上面已加过一次)
  const volumeWindowMin = Number(ab.volumeWindowMinutes) || 180;
  let volumeCount = 1; // 本局
  const volumeSince = nowMs - volumeWindowMin * 60 * 1000;
  for (const r of rows) {
    if ((Number(r.settled_at) || 0) >= volumeSince) volumeCount++;
  }
  const maxVol = Number(ab.volumeMaxEncounters) || 16;
  if (volumeCount >= maxVol) {
    return { blocked: true, reason: "boost_volume_cap", encounters: volumeCount };
  }
  return { blocked: false, reason: "" };
}

// 查询 settled_matches: 窗口 [refAt - windowMinutes, refAt] 内该玩家与对手已结算的交手次数
async function countRecentEncounters(db, selfId, opponentId, windowMinutes, refAt) {
  const since = refAt - windowMinutes * 60 * 1000;
  const row = await db
    .prepare(
      `SELECT COUNT(*) AS c FROM settled_matches
     WHERE settled_at >= ? AND settled_at <= ?
       AND ((winner_steam_id = ? AND loser_steam_id = ?) OR (winner_steam_id = ? AND loser_steam_id = ?))
       AND is_void = 0`,
    )
    .bind(since, refAt, selfId, opponentId, opponentId, selfId)
    .first();
  return (row && row.c) || 0;
}

// ===== ELO 结算 (原 worker.js settleEloOnDb 核心计算抽离, 补齐 Anti-Boost) =====
// 与客户端 EloEngine.ComputeDelta/ComputeProgressModifier 语义一致:
//   weightFactor 只作用于基础分; antiBoostWeight <= 0.01 时不施加保底/上限
export function computeSettlement(winPlayer, losePlayer, format, ascent, route, playstyle = 0) {
  const mult = getModeMultiplier(format, ascent, route, playstyle);
  const winExpected = 1.0 / (1.0 + Math.pow(10.0, (losePlayer.elo - winPlayer.elo) / rules.elo.scaleDenominator));
  const loseExpected = 1.0 - winExpected;

  const winTotal = (winPlayer.wins || 0) + (winPlayer.losses || 0) + (winPlayer.draws || 0);
  const loseTotal = (losePlayer.wins || 0) + (losePlayer.losses || 0) + (losePlayer.draws || 0);
  const winK = getBaseKFactor(winTotal, winPlayer.elo);
  const loseK = getBaseKFactor(loseTotal, losePlayer.elo);
  const winIsPlacement = winTotal < rules.placementMatches;
  const loseIsPlacement = loseTotal < rules.placementMatches;

  return {
    mult,
    winExpected,
    loseExpected,
    winTotal,
    loseTotal,
    winK,
    loseK,
    winIsPlacement,
    loseIsPlacement,
  };
}

// 统一的完整 ELO 结算纯函数 (db/settlement.js 与 handlers/admin.js preview 共用, 避免两处漂移)
export function calculateSettlementOutcome(
  winPlayer,
  losePlayer,
  format,
  ascent,
  route,
  winnerProgress,
  loserProgress,
  weights,
  playstyle = 0,
  winnerEnteredNadir = false,
  loserEnteredNadir = false,
) {
  const s = computeSettlement(winPlayer, losePlayer, format, ascent, route, playstyle);
  const winWeight = weights.winnerWeight;
  const loseWeight = weights.loserWeight;
  const mult = s.mult;

  const winMin = getMinWinDelta(format, ascent, winPlayer.elo);
  const loseMin = scaleMinLoseDelta(getMinLoseDelta(format), loseWeight);

  let winBase = Math.round(s.winK * (1.0 - s.winExpected) * (winWeight * mult));
  let loseBase = Math.round(s.loseK * (0.0 - s.loseExpected) * (loseWeight * mult));
  if (winWeight > 0.01) winBase = Math.max(winMin, winBase);
  if (loseWeight > 0.01 && loseBase > -1) loseBase = -1;

  const winBonus =
    winWeight > 0.01
      ? computeProgressModifier(
          1.0,
          winnerProgress,
          loserProgress,
          format,
          ascent,
          s.winIsPlacement,
          winWeight,
          winPlayer.elo,
          winnerEnteredNadir,
          loserEnteredNadir,
        )
      : 0;
  const loseBonus =
    loseWeight > 0.01
      ? computeProgressModifier(
          0.0,
          loserProgress,
          winnerProgress,
          format,
          ascent,
          s.loseIsPlacement,
          loseWeight,
          losePlayer.elo,
          loserEnteredNadir,
          winnerEnteredNadir,
        )
      : 0;

  let winDelta = winBase + winBonus;
  let loseDelta = loseBase + loseBonus;

  if (winWeight > 0.01) winDelta = Math.max(winMin, winDelta);
  if (loseWeight > 0.01) loseDelta = Math.min(-loseMin, loseDelta);

  const clampMin = rules.elo.clampMin;
  const clampMax = rules.elo.clampMax;
  const clampElo = (v) => Math.max(clampMin, Math.min(clampMax, v));

  const newWinElo = clampElo(winPlayer.elo + winDelta);
  const newLoseElo = clampElo(losePlayer.elo + loseDelta);

  return {
    mult,
    winK: s.winK,
    loseK: s.loseK,
    winIsPlacement: s.winIsPlacement,
    loseIsPlacement: s.loseIsPlacement,
    winWeight,
    loseWeight,
    winMin,
    loseMin,
    winBase,
    loseBase,
    winBonus,
    loseBonus,
    newWinElo,
    newLoseElo,
    winAppliedDelta: newWinElo - winPlayer.elo,
    loseAppliedDelta: newLoseElo - losePlayer.elo,
  };
}

export function clampSeedElo(val) {
  const n = parseInt(val || "1000", 10);
  if (isNaN(n)) return rules.seedElo.vanillaBase;
  return Math.max(rules.seedElo.min, Math.min(rules.seedElo.max, n));
}

export const RULES = rules;
