// 段位推导 (口径与 src/Core/Rating/TierCatalog.cs 一致)
// 阈值来自 shared/rating-rules.json 的 tiers 数组
// 注意: 这是"云端展示用副本", 段的权威定义仍在 TierCatalog.cs,
// 改段位阈值必须两边同步, 否则网站显示的段位会和游戏内对不上
import rules from "../../../shared/rating-rules.json";

// 从高到低第一个 elo >= floor 的段
const TIERS = Array.isArray(rules.tiers) ? rules.tiers : [];

function findTier(elo) {
  for (let i = 0; i < TIERS.length; i++) {
    if (elo >= TIERS[i].floor) return TIERS[i];
  }
  return TIERS.length ? TIERS[TIERS.length - 1] : null;
}

// 段内 I / II / III (I 最低, III 最高); 顶级段位不细分时返回空串
function subDivision(def, elo) {
  if (def.noDivision) return "";
  if (elo >= def.div3Floor) return "III";
  if (elo >= def.div2Floor) return "II";
  return "I";
}

// 段内进度 0..1
function progress01(def, elo) {
  const span = Math.max(1, def.progCeil - def.progFloor);
  let t = (elo - def.progFloor) / span;
  if (!isFinite(t)) return 0;
  if (t < 0) t = 0;
  if (t > 1) t = 1;
  return t;
}

// 返回结构化段位, 文案由前端自行本地化:
// { key, subdivision, tierFloor, tierCeil, progress01 }
// 无 tiers 配置时返回 null, 调用方应忽略该字段
export function describeTier(elo) {
  const def = findTier(elo);
  if (!def) return null;
  return {
    key: def.key,
    subdivision: subDivision(def, elo),
    tierFloor: def.progFloor,
    tierCeil: def.progCeil,
    progress01: progress01(def, elo),
  };
}
