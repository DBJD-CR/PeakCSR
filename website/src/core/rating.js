// 完整 ELO 实时预估（与 shared/rating-rules.json、Cloudflare Worker 及客户端 EloEngine 同口径）

const RULES = {
  scaleDenominator: 650,
  clampMin: 100,
  clampMax: 5000,
  ascentMultipliers: [1.0, 1.06, 1.12, 1.18, 1.2, 1.35, 1.5, 1.6, 1.75],
  tenderfootMultiplier: 0.75,
  pureBodyMultiplier: 1.2,
  biomeSprintRouteFactors: { 1: 0.16, 2: 0.2, 3: 0.26, 4: 0.4 },
  biomeSprintAscentRemap: { 4: 3, 8: 7 },
  placementMatches: 10,
  kPlacement: 50,
  kRegular: 40,
  kHighElo: 32,
  minWinFullPeak: 8,
  minWinBiomeSprint: 2,
  minLoseFullPeak: 6,
  minLoseBiomeSprint: 1,
  highEloThreshold: 1650,
  highEloWinCap: 12,
  progress: {
    nadirRequiredAscent: 8,
    nadirEntryProgress: 0.83,
    sprintScale: 0.35,
    tenderfootScale: 0.75,
    leadBonusFullPeak: 6,
    leadBonusBiomeSprint: 2,
    leadCapDiff: 0.25,
    completionReliefPlacement: 12,
    completionReliefRegular: 6,
    completionStart: 0.3,
    completionSpan: 0.7,
    gapTermPlacement: 6,
    gapTermRegular: 3.5,
    capPlacement: 14,
    capRegular: 7
  }
};

function clamp(v, min, max) {
  return Math.max(min, Math.min(max, v));
}

function clamp01(v) {
  return clamp(Number(v) || 0, 0, 1);
}

function jsRound(v) {
  return Math.floor(v + 0.5);
}

export function getAscentMultiplier(ascent) {
  const a = clamp(Number(ascent) | 0, -1, 8);
  return a < 0 ? RULES.tenderfootMultiplier : RULES.ascentMultipliers[a] ?? 1.0;
}

// 单群系冲刺下的天阶倍率映射: 天阶 4 -> 天阶 3, 天阶 8 -> 天阶 7; 其他赛制不受影响
function resolveAscentForFormat(format, ascent) {
  const a = clamp(Number(ascent) | 0, -1, 8);
  if (Number(format) === 2) {
    const mapped = RULES.biomeSprintAscentRemap[a];
    if (mapped !== undefined) return mapped;
  }
  return a;
}

// 单群系冲刺路线倍率: 1 海岸 0.16 / 2 雨林·森蕈 0.20 / 3 雪山·方山 0.26 / 4 火山·雾沼 0.40
export function getBiomeSprintRouteFactor(route) {
  const factor = Number(RULES.biomeSprintRouteFactors[Number(route) || 0]);
  return factor > 0 ? factor : 0.2;
}

export function getModeMultiplier(format, ascent, route = 0, playstyle = 0) {
  const ascentMult = getAscentMultiplier(resolveAscentForFormat(format, ascent));
  let mult = ascentMult;
  if (Number(format) === 2) {
    const factor = getBiomeSprintRouteFactor(route);
    mult = factor * ascentMult;
  }
  if (Number(playstyle) === 1) mult *= RULES.pureBodyMultiplier;
  return Math.round(mult * 100) / 100;
}

export function getMinWinDelta(format, ascent, currentElo) {
  const ascentMult = getAscentMultiplier(resolveAscentForFormat(format, ascent));
  const baseMin = Number(format) === 2 ? RULES.minWinBiomeSprint : RULES.minWinFullPeak;
  const scaled = baseMin * ascentMult;
  let result = Number(format) === 2 ? Math.floor(scaled) : Math.round(scaled);
  if (currentElo >= RULES.highEloThreshold) result = Math.min(result, RULES.highEloWinCap);
  return Math.max(1, result);
}

export function getMinLoseDelta(format) {
  return Math.max(1, Number(format) === 2 ? RULES.minLoseBiomeSprint : RULES.minLoseFullPeak);
}

export function getBaseKFactor(totalGames, currentElo) {
  if (totalGames < RULES.placementMatches) return RULES.kPlacement;
  if (currentElo >= RULES.highEloThreshold) return RULES.kHighElo;
  return RULES.kRegular;
}

export function computeProgressModifier({
  actualScore,
  selfProgress01,
  oppProgress01,
  format,
  ascent,
  isPlacement,
  antiBoostWeight = 1,
  currentElo = 0,
  selfEnteredNadir = false,
  oppEnteredNadir = false
}) {
  const weight = Number(antiBoostWeight);
  if (!Number.isFinite(weight) || weight <= 0.01) return 0;

  const pc = RULES.progress;
  const needsNadir = Number(format) !== 2 && Number(ascent) >= pc.nadirRequiredAscent;
  let myP = clamp01(selfProgress01);
  let oppP = clamp01(oppProgress01);
  if (needsNadir) {
    if (!selfEnteredNadir) myP *= pc.nadirEntryProgress;
    if (!oppEnteredNadir) oppP *= pc.nadirEntryProgress;
  }
  const diff = myP - oppP;

  let scale = Number(format) === 2 ? pc.sprintScale : 1;
  if (Number(ascent) < 0) scale *= pc.tenderfootScale;

  let bonus = 0;
  if (actualScore > 0.75) {
    const leadMax = Number(format) === 2 ? pc.leadBonusBiomeSprint : pc.leadBonusFullPeak;
    const leadFactor = clamp(Math.max(0, diff) / pc.leadCapDiff, 0, 1);
    bonus = leadFactor * leadMax;
  } else if (actualScore < 0.25) {
    const highElo = Number(currentElo) >= RULES.highEloThreshold;
    const reliefMax = highElo
      ? 0
      : isPlacement
        ? pc.completionReliefPlacement
        : pc.completionReliefRegular;
    const completionFactor = clamp((myP - pc.completionStart) / pc.completionSpan, 0, 1);
    const relief = completionFactor * reliefMax;
    const gapTerm = diff * (isPlacement ? pc.gapTermPlacement : pc.gapTermRegular);
    bonus = (relief + gapTerm) * scale;
  }

  const cap = isPlacement ? pc.capPlacement : pc.capRegular;
  return clamp(jsRound(bonus * weight), -cap, cap);
}

export function computeDelta({
  myElo,
  opponentElo,
  actualScore,
  kFactor,
  weightFactor,
  antiBoostWeight,
  minWinDelta,
  minLoseDelta,
  progressBonus
}) {
  const expected = 1 / (1 + Math.pow(10, (opponentElo - myElo) / RULES.scaleDenominator));
  let rawBase = jsRound(kFactor * (actualScore - expected) * weightFactor);

  if (antiBoostWeight > 0.01) {
    if (actualScore > 0.75) {
      if (rawBase < minWinDelta) rawBase = minWinDelta;
    } else if (actualScore < 0.25 && rawBase >= 0) {
      rawBase = -1;
    }
  }

  let total = rawBase + progressBonus;
  if (antiBoostWeight > 0.01) {
    if (actualScore > 0.75) {
      if (total < minWinDelta) total = minWinDelta;
    } else if (actualScore < 0.25 && minLoseDelta > 0 && total > -minLoseDelta) {
      total = -minLoseDelta;
    }
  }
  return { total, base: rawBase };
}

function resolveAntiBoostWeight(match, myElo, opponentElo) {
  const fromServer = Number(match?.antiBoostWeight);
  if (Number.isFinite(fromServer) && fromServer >= 0) return fromServer;
  return Math.abs(myElo - opponentElo) > 650 ? 0.5 : 1;
}

// 预估单个选手在当前战况下的 ELO 增减（若胜 / 若负）
export function estimatePlayerStakes(match, player, opponent) {
  if (!match?.rated || !player || !opponent) return null;
  const elo = Number(player.elo) || 1000;
  const oppElo = Number(opponent.elo) || 1000;
  const format = Number(match.format) || 0;
  const ascent = Number.isFinite(Number(match.ascent)) ? Number(match.ascent) : 0;
  const route = Number(match.route) || 0;
  const playstyle = Number(match.playstyle) || 0;

  const rawGames = Number(player.totalGames);
  const gamesKnown = Number.isFinite(rawGames) && rawGames >= 0;
  const totalGames = gamesKnown ? rawGames : 0;
  const isPlacement = gamesKnown ? totalGames < RULES.placementMatches : false;
  const baseK = gamesKnown
    ? getBaseKFactor(totalGames, elo)
    : elo >= RULES.highEloThreshold
      ? RULES.kHighElo
      : RULES.kRegular;

  const antiBoost = resolveAntiBoostWeight(match, elo, oppElo);
  const modeMult = getModeMultiplier(format, ascent, route, playstyle);
  const weightFactor = antiBoost * modeMult;
  const minWin = getMinWinDelta(format, ascent, elo);
  let minLose = getMinLoseDelta(format);
  minLose = antiBoost > 0.01 ? Math.max(1, Math.round(minLose * antiBoost)) : 0;

  const myP = clamp01(player.progress);
  const oppP = clamp01(opponent.progress);
  const selfNadir = Boolean(player.nadir);
  const oppNadir = Boolean(opponent.nadir);

  const winBonus = computeProgressModifier({
    actualScore: 1,
    selfProgress01: myP,
    oppProgress01: oppP,
    format,
    ascent,
    isPlacement,
    antiBoostWeight: antiBoost,
    currentElo: elo,
    selfEnteredNadir: selfNadir,
    oppEnteredNadir: oppNadir
  });
  const loseBonus = computeProgressModifier({
    actualScore: 0,
    selfProgress01: myP,
    oppProgress01: oppP,
    format,
    ascent,
    isPlacement,
    antiBoostWeight: antiBoost,
    currentElo: elo,
    selfEnteredNadir: selfNadir,
    oppEnteredNadir: oppNadir
  });

  const clampElo = (v) => clamp(v, RULES.clampMin, RULES.clampMax);
  const winRes = computeDelta({
    myElo: elo,
    opponentElo: oppElo,
    actualScore: 1,
    kFactor: baseK,
    weightFactor,
    antiBoostWeight: antiBoost,
    minWinDelta: minWin,
    minLoseDelta: minLose,
    progressBonus: winBonus
  }).total;
  const loseRes = computeDelta({
    myElo: elo,
    opponentElo: oppElo,
    actualScore: 0,
    kFactor: baseK,
    weightFactor,
    antiBoostWeight: antiBoost,
    minWinDelta: minWin,
    minLoseDelta: minLose,
    progressBonus: loseBonus
  }).total;

  return {
    win: clampElo(elo + winRes) - elo,
    lose: clampElo(elo + loseRes) - elo,
    isPlacement,
    antiBoost
  };
}

export function formatStakeDelta(value) {
  const v = Math.round(Number(value) || 0);
  return v > 0 ? `+${v}` : String(v);
}
