// 与客户端 PCSR 一一对应的领域常量与口径 (赛制/玩法/群系/天阶/段位/BPT)

export const FORMATS = [
  { key: 0, name: "全山标准", short: "全山", full: "全山标准局", note: "从海岸一路攀至顶峰的完整山体" },
  { key: 1, name: "高难天阶", short: "天阶", full: "高难天阶局", note: "在高天阶难度下挑战全山登顶" },
  { key: 2, name: "单群系冲刺", short: "冲刺", full: "单群系冲刺局", note: "随机单群系赛段短途爆发" }
];

export function formatInfo(key) {
  const k = Number(key);
  return FORMATS.find((item) => item.key === k) || { key: k, name: "未知赛制", short: "未知", full: "未知赛制", note: "" };
}

export const PLAYSTYLES = [
  { key: 0, name: "标准玩法", short: "标准", note: "可使用行李箱与复活雕像" },
  { key: 1, name: "纯体术", short: "纯体术", note: "禁用行李箱与复活雕像，ELO 倍率 1.20x" }
];

export function playstyleInfo(key) {
  const k = Number(key);
  return PLAYSTYLES.find((item) => item.key === k) || PLAYSTYLES[0];
}

// 顺序与客户端 PcsrBiomes.All 完全一致
export const BIOMES = [
  { index: 0, name: "海岸", en: "SHORE", sig: "S", hex: "var(--biome-0)" },
  { index: 1, name: "雨林", en: "TROPICS", sig: "T", hex: "var(--biome-1)" },
  { index: 2, name: "森蕈", en: "ROOTS", sig: "R", hex: "var(--biome-2)" },
  { index: 3, name: "雪山", en: "ALPINE", sig: "A", hex: "var(--biome-3)" },
  { index: 4, name: "方山", en: "MESA", sig: "M", hex: "var(--biome-4)" },
  { index: 5, name: "火山", en: "CALDERA", sig: "V", hex: "var(--biome-5)" },
  { index: 6, name: "熔炉", en: "THE KILN", sig: "K", hex: "var(--biome-6)" },
  { index: 7, name: "雾沼", en: "GLOOM", sig: "G", hex: "var(--biome-7)" },
  { index: 8, name: "城塞", en: "THE CITADEL", sig: "W", hex: "var(--biome-8)" },
  { index: 9, name: "顶峰", en: "PEAK", sig: "P", hex: "var(--biome-9)" },
  { index: 10, name: "天底", en: "NADIR", sig: "N", hex: "var(--biome-10)" }
];

const BIOME_MAP = new Map(BIOMES.map((biome) => [biome.index, biome]));
const BIOME_KEY_MAP = new Map();
for (const biome of BIOMES) {
  BIOME_KEY_MAP.set(biome.en.toUpperCase(), biome);
  BIOME_KEY_MAP.set(biome.en.toUpperCase().replace(/^THE\s+/, ""), biome);
  BIOME_KEY_MAP.set(biome.sig.toUpperCase(), biome);
}
BIOME_KEY_MAP.set("SUMMIT", BIOMES[9]);

export function biomeInfo(index) {
  return BIOME_MAP.get(Number(index)) || null;
}

export function biomeByKey(key) {
  const norm = String(key || "").trim().toUpperCase().replace(/_/g, " ");
  if (!norm) return null;
  return BIOME_KEY_MAP.get(norm) || BIOME_KEY_MAP.get(norm.replace(/^THE\s+/, "")) || null;
}

export function biomeLabel(index) {
  return biomeInfo(index)?.name || `群系 ${index}`;
}

// 可采集赛段的群系 (顶峰不独立成段)
export const TRACKABLE_BIOMES = BIOMES.filter((biome) => biome.sig !== "P");

export const SEED_TYPES = ["黄宝石", "蓝宝石", "红宝石", "绿宝石"];
export const SEED_TYPE_HEX = ["#f2c14e", "#4ea8ff", "#ef4444", "#3fb56b"];
// 对应雪碧图 (atlas.json) 中 4 种开局宝石护符的道具 key
export const SEED_TYPE_ITEM_KEYS = [
  "Amulet_InfiniteStamina", // 0: 黄宝石 (童军的野心)
  "Amulet_Healing",         // 1: 蓝宝石 (童军的毅力)
  "Amulet_SuperJump",       // 2: 红宝石 (童军的进取)
  "Amulet_Clone"            // 3: 绿宝石 (童军的盛情)
];

export function seedTypeName(value) {
  const k = Number(value);
  return k >= 0 && k < SEED_TYPES.length ? SEED_TYPES[k] : "未知";
}

export function seedTypeStartName(value) {
  const k = Number(value);
  return k >= 0 && k < SEED_TYPES.length ? `${SEED_TYPES[k]}开` : "";
}

export function seedTypeHex(value) {
  const k = Number(value);
  return k >= 0 && k < SEED_TYPE_HEX.length ? SEED_TYPE_HEX[k] : "var(--text-tertiary)";
}

export function seedTypeItemKey(value) {
  const k = Number(value);
  return k >= 0 && k < SEED_TYPE_ITEM_KEYS.length ? SEED_TYPE_ITEM_KEYS[k] : "";
}

// 游戏内真实锚点链各段代价权值（段1..5：海岸 19% / 雨林或森蕈 19% / 雪山或方山 26% / 火山或雾沼 14% / 熔炉或城塞 21%）
// 来源日志：总代价=8411 | 段1 dy=205 dz=566(1591) | 段2 dy=241 dz=425(1630) | 段3 dy=306 dz=670(2200) | 段4 dy=101 dz=713(1218) | 段5 dy=330 dz=123(1773)
export const FULL_MOUNTAIN_ANCHOR_WEIGHTS = [1591, 1630, 2200, 1218, 1773];
export const SUMMIT_SPRINT_ANCHOR_WEIGHTS = [1218, 1773];
// 强制天底局主进度在天底入口回落到 0.83, 主山段占 [0, 0.83], 天底段占 [0.83, 1]
export const NADIR_ENTRY_PROGRESS = 0.83;
// 新直线代价轴段边界特征: 数组首项为 0, 末项为 1000 (累计千分比边界)
function parseAxisBounds(customWeights, segCount) {
  if (!Array.isArray(customWeights) || customWeights.length < 2) return null;
  if (Number(customWeights[0]) !== 0) return null;
  const nums = customWeights.map((n) => Number(n));
  if (!nums.every((n) => Number.isFinite(n) && n >= 0 && n <= 1000)) return null;
  if (nums[nums.length - 1] !== 1000) return null;
  // 若含天底段, 倒数第二个边界应 <= 1000 (通常 830)
  if (segCount > 0 && nums.length !== segCount + 1) return null;
  return nums.map((n) => n / 1000);
}

// 兼容旧版客户端上传时误删首项 0 的累计边界数组 (形如 [221, 383, 645, 790, 1000]):
// 5 个严格递增的正整数、末项接近 1000 且各项大于总和倒推的常规段权重时, 补回首项 0 还原边界
function normalizeSegmentWeightsArray(customWeights) {
  if (!Array.isArray(customWeights)) return customWeights;
  if (Number(customWeights[0]) === 0) return customWeights;
  if (customWeights.length < 2) return customWeights;
  const nums = customWeights.map((n) => Number(n));
  if (!nums.every((n, i) => Number.isFinite(n) && n > 0 && (i === 0 || n > nums[i - 1]))) return customWeights;
  const last = nums[nums.length - 1];
  if (last < 980 || last > 1000) return customWeights;
  // 5 项末项 1000 且无首项 0, 对应全山 5 段边界 (6 项且倒数第 2 项接近 830 时为含天底边界)
  if (customWeights.length === 5 || (customWeights.length === 6 && nums[4] >= 800 && nums[4] < 870)) {
    return [0, ...nums];
  }
  return customWeights;
}

export const SLOT_BY_SIG = {
  S: 0,
  T: 1, R: 1,
  A: 2, M: 2,
  V: 3, G: 3,
  K: 4, W: 4
};

const SIG_TO_BIOME = new Map(BIOMES.map((b) => [b.sig.toUpperCase(), b]));

export function biomeBySig(sig) {
  return SIG_TO_BIOME.get(String(sig || "").trim().toUpperCase()) || null;
}

// 从接口字段或分段记录还原 5 槽位群系签名 [slot0..slot4]
// observedOnly=true 时仅使用已实际观测到的分段/当前群系，绝不向后推断未到达群系（严守实时观战盲打红线）
function extractFullMountainSlots(meta, detail, { observedOnly = false } = {}) {
  const slots = ["", "", "", "", ""];

  // 1) 优先采信真实分段群系 (老战报的 biomeCode 可能记录了错误的地图变体)
  const allSplits = [
    ...(Array.isArray(detail?.mySplits) ? detail.mySplits : []),
    ...(Array.isArray(detail?.oppSplits) ? detail.oppSplits : [])
  ];
  for (const item of allSplits) {
    const info = biomeByKey(item?.key);
    if (!info) continue;
    const sig = info.sig.toUpperCase();
    const slot = SLOT_BY_SIG[sig];
    if (slot === undefined) continue;
    if (!slots[slot]) slots[slot] = sig;
  }

  if (!observedOnly) {
    if (!slots[0]) slots[0] = "S";
    const rawCode = String(meta?.biomeCode || detail?.biomeCode || meta?.biomeLabel || "")
      .trim()
      .toUpperCase()
      .replace(/[^A-Z]/g, "");
    // 2) 用 4 位路线码补齐尚未观测到的槽位 (不覆盖 splits 已确认的真实群系)
    if (rawCode.length >= 4) {
      for (let i = 0; i < Math.min(rawCode.length, 4); i += 1) {
        const ch = rawCode[i];
        if (i === 0 && ch === "S" && !slots[0]) slots[0] = "S";
        else if (i === 1 && (ch === "T" || ch === "R") && !slots[1]) slots[1] = ch;
        else if (i === 2 && (ch === "A" || ch === "M") && !slots[2]) slots[2] = ch;
        else if (i === 3 && (ch === "V" || ch === "G") && !slots[3]) slots[3] = ch;
        else if (i === 3 && ch === "K") { if (!slots[3]) slots[3] = "V"; if (!slots[4]) slots[4] = "K"; }
        else if (i === 3 && ch === "W") { if (!slots[3]) slots[3] = "G"; if (!slots[4]) slots[4] = "W"; }
      }
    }
    // 3) 火山/熔炉与雾沼/城塞的后段成对补齐
    if (slots[3] === "V" && !slots[4]) slots[4] = "K";
    if (slots[3] === "G" && !slots[4]) slots[4] = "W";
    if (slots[4] === "K" && !slots[3]) slots[3] = "V";
    if (slots[4] === "W" && !slots[3]) slots[3] = "G";
  }

  return slots;
}

// 解析单群系冲刺所跑的群系签名列表（1 段或 2 段）
function extractSprintSigs(meta, detail, { observedOnly = false } = {}) {
  const allSplits = [
    ...(Array.isArray(detail?.mySplits) ? detail.mySplits : []),
    ...(Array.isArray(detail?.oppSplits) ? detail.oppSplits : [])
  ];
  const seen = [];
  for (const item of allSplits) {
    const info = biomeByKey(item?.key);
    if (!info || info.sig === "P" || info.sig === "N") continue;
    if (!seen.includes(info.sig)) seen.push(info.sig);
  }
  if (observedOnly) {
    // 实时盲打模式：火山/雾沼后段尚未到达时仅保留未知占位宽度，不剧透熔炉/城塞名称与配色
    if (seen.includes("V") && !seen.includes("K")) seen.push("");
    if (seen.includes("G") && !seen.includes("W")) seen.push("");
    if (seen.includes("K") && !seen.includes("V")) seen.unshift("");
    if (seen.includes("W") && !seen.includes("G")) seen.unshift("");
    if (seen.length > 0) return seen.slice(0, 2);
    return [""];
  }
  if (seen.includes("V") && !seen.includes("K")) seen.push("K");
  if (seen.includes("K") && !seen.includes("V")) seen.unshift("V");
  if (seen.includes("G") && !seen.includes("W")) seen.push("W");
  if (seen.includes("W") && !seen.includes("G")) seen.unshift("G");
  if (seen.length > 0) return seen.slice(0, 2);

  const rawCode = String(meta?.biomeCode || detail?.biomeCode || meta?.biomeLabel || "")
    .trim()
    .toUpperCase()
    .replace(/[^A-Z]/g, "");
  const route = Number(meta?.route) || 0;
  if (rawCode.length >= 4 && route >= 1 && route <= 4) {
    const ch = rawCode[route - 1];
    if (ch === "V") return ["V", "K"];
    if (ch === "G") return ["G", "W"];
    if (biomeBySig(ch)) return [ch];
  }
  if (route === 1) return ["S"];
  if (route >= 4) return ["", ""];
  return [""];
}

// 解析群系路线代码（全山返回 4 位码如 SRMV；若后段暂未探索则保留已知字母或空）
export function resolveBiomeRouteCode(meta, detail = null) {
  const format = Number(meta?.format);
  if (format === 2) {
    const sigs = extractSprintSigs(meta, detail).filter(Boolean);
    if (sigs.length) {
      return {
        code: sigs.join(""),
        sigs,
        complete: true,
        isSprint: true
      };
    }
    return { code: "", sigs: [], complete: false, isSprint: true };
  }

  const slots = extractFullMountainSlots(meta, detail);
  const four = slots.slice(0, 4);
  const knownCount = four.filter(Boolean).length;
  const complete = knownCount === 4;
  // 至少知道海岸以外的 1 个分支才拼 4 位路线码（否则仅海岸 S 信息不足以构成完整路线码）
  const code = knownCount >= 2 ? four.map((s) => s || "?").join("") : "";
  return {
    code,
    sigs: four,
    allSlots: slots,
    complete,
    isSprint: false
  };
}

// 生成按真实锚点链占比拼接的分段进度条模型
export function isNadirEligibleMatch(meta) {
  return Number(meta?.format) !== 2 && Number(meta?.ascent) >= 8;
}

// 生成动态分段进度条模型:
// 优先使用客户端上传的直线代价轴边界数组 ([0, ..., 1000]), 按每段真实 start/end 区间切分;
// 强制天底局 (或实时已观测到天底) 把主山区间压到 [0, 0.83], 并追加天底段 [0.83, 1],
// 使玩家实时进度 (进天底回落到 0.83) 与进度条刻度严格处于同一把尺
export function resolveProgressSegments(meta, detail = null, { observedOnly = false, includeNadir = false } = {}) {
  const format = Number(meta?.format);
  const rawCustomWeights = Array.isArray(detail?.segmentWeights) && detail.segmentWeights.length
    ? detail.segmentWeights
    : Array.isArray(meta?.segmentWeights) && meta.segmentWeights.length
      ? meta.segmentWeights
      : null;
  const customWeights = normalizeSegmentWeightsArray(rawCustomWeights);
  const hasDynamicBounds = Boolean(customWeights && Number(customWeights[0]) === 0 && Number(customWeights[customWeights.length - 1]) === 1000);

  if (format === 2) {
    const sigs = extractSprintSigs(meta, detail, { observedOnly });
    let bounds = parseAxisBounds(customWeights, sigs.length);
    if (bounds) {
      let cursor = 0;
      return sigs.map((sig, idx) => {
        const start = idx === 0 ? 0 : cursor;
        const end = bounds[idx + 1];
        cursor = end;
        const ratio = Math.max(0.001, end - start);
        const info = biomeBySig(sig);
        return {
          index: idx, sig,
          name: info ? info.name : observedOnly ? "未知地貌" : `赛段 ${idx + 1}`,
          color: info ? info.hex : "",
          known: Boolean(info), ratio, pct: ratio * 100, start, end,
          dynamic: true
        };
      });
    }
    const weights = customWeights && customWeights.length === sigs.length && !hasDynamicBounds
      ? customWeights
      : sigs.length === 2 ? SUMMIT_SPRINT_ANCHOR_WEIGHTS : [100];
    const total = weights.reduce((acc, w) => acc + Math.max(1, Number(w) || 0), 0) || 1;
    let cursor = 0;
    return sigs.map((sig, idx) => {
      const ratio = Math.max(1, Number(weights[idx]) || 0) / total;
      const start = cursor;
      cursor += ratio;
      const info = biomeBySig(sig);
      return {
        index: idx, sig,
        name: info ? info.name : observedOnly ? "未知地貌" : `赛段 ${idx + 1}`,
        color: info ? info.hex : "",
        known: Boolean(info), ratio, pct: ratio * 100,
        start, end: idx === sigs.length - 1 ? 1 : cursor,
        dynamic: false
      };
    });
  }

  const slots = extractFullMountainSlots(meta, detail, { observedOnly });
  // 主山固定 5 槽位: 未观测槽位保持未知地貌占位 (不剧透后续群系名, 但刻度结构稳定)
  const mainCount = 5;
  const nadirRequired = isNadirEligibleMatch(meta);
  const showNadir = nadirRequired || includeNadir;
  const mainEndCap = showNadir ? NADIR_ENTRY_PROGRESS : 1;

  // 优先按新直线轴边界切分主山段
  let mainFractions = null;
  if (Array.isArray(customWeights) && Number(customWeights[0]) === 0 && customWeights.length >= mainCount + 1) {
    const raw = customWeights.map((n) => Number(n));
    if (raw.every((n, i) => Number.isFinite(n) && n >= 0 && (i === 0 || n > raw[i - 1]))) {
      // 主山 5 段的真实千分比边界为前 mainCount+1 项, 直接归一到 [0, mainEndCap]
      const mainTop = raw[mainCount] || 1000;
      mainFractions = [];
      for (let i = 0; i <= mainCount; i += 1) {
        mainFractions.push((raw[i] / mainTop) * mainEndCap);
      }
    }
  }

  const fallbackNames = observedOnly
    ? ["未知地貌", "未知地貌", "未知地貌", "未知地貌", "未知地貌"]
    : ["海岸", "雨林 / 森蕈", "雪山 / 方山", "火山 / 雾沼", "熔炉 / 城塞"];
  const out = [];
  if (mainFractions) {
    for (let idx = 0; idx < mainCount; idx += 1) {
      const start = mainFractions[idx];
      const end = idx === mainCount - 1 ? mainEndCap : Math.min(mainEndCap, mainFractions[idx + 1]);
      const ratio = Math.max(0.001, end - start);
      const sig = slots[idx] || "";
      const info = biomeBySig(sig);
      out.push({
        index: idx, sig,
        name: info ? info.name : fallbackNames[idx],
        color: info ? info.hex : "",
        known: Boolean(info), ratio, pct: ratio * 100, start, end,
        dynamic: true
      });
    }
  } else {
    // 旧数据回退: 按权重比例分配主山区间 (避免硬编码像素占比, 统一按传入权重计算)
    const weights = customWeights && !hasDynamicBounds && customWeights.length >= mainCount
      ? customWeights.slice(0, mainCount)
      : (mainCount === 5 ? FULL_MOUNTAIN_ANCHOR_WEIGHTS : FULL_MOUNTAIN_ANCHOR_WEIGHTS.slice(0, mainCount));
    const total = weights.reduce((acc, w) => acc + Math.max(1, Number(w) || 0), 0) || 1;
    let cursor = 0;
    for (let idx = 0; idx < mainCount; idx += 1) {
      const ratio = Math.max(1, Number(weights[idx]) || 0) / total;
      const start = cursor * mainEndCap;
      cursor += ratio;
      const end = idx === mainCount - 1 ? mainEndCap : cursor * mainEndCap;
      const sig = slots[idx] || "";
      const info = biomeBySig(sig);
      out.push({
        index: idx, sig,
        name: info ? info.name : fallbackNames[idx],
        color: info ? info.hex : "",
        known: Boolean(info),
        ratio: end - start, pct: (end - start) * 100, start, end,
        dynamic: false
      });
    }
  }

  if (showNadir) {
    const info = biomeBySig("N");
    out.push({
      index: out.length,
      sig: "N",
      name: info ? info.name : "天底",
      color: info ? info.hex : "var(--biome-10)",
      known: true,
      isNadir: true,
      ratio: 1 - NADIR_ENTRY_PROGRESS,
      pct: (1 - NADIR_ENTRY_PROGRESS) * 100,
      start: NADIR_ENTRY_PROGRESS,
      end: 1,
      dynamic: hasDynamicBounds
    });
  }
  return out;
}

// 完赛原因解析（绝不返回 --:--.--- 占位符）
const END_REASON_MAP = {
  summit: "登顶完赛",
  peak: "登顶完赛",
  loser_died: "败方阵亡",
  opp_died: "败方阵亡",
  died: "败方阵亡",
  death: "败方阵亡",
  dnf: "败方阵亡",
  loser_dnf: "败方阵亡",
  loser_forfeit: "败方主动投降",
  forfeit: "败方主动投降",
  surrender: "败方主动投降",
  loser_timeout: "败方超时未完赛",
  timeout: "超时未完赛",
  loser_left: "败方主动退出游戏",
  opp_left: "败方主动退出游戏",
  left: "败方主动退出游戏",
  quit: "败方主动退出游戏",
  opponent_absent: "败方主动退出游戏",
  opponent_removed: "败方主动退出游戏"
};

export function resolveEndReason(match) {
  if (match?.isVoid) return "本局作废";
  const raw = String(match?.endReason || match?.finishReason || match?.lossReason || "").trim();
  if (raw) {
    const mapped = END_REASON_MAP[raw.toLowerCase()];
    if (mapped) return mapped;
    // 若后端直接传可读中文原因，直接展示
    if (/[\u4e00-\u9fa5]/.test(raw)) return raw;
  }
  const method = String(match?.verifyMethod || "").trim().toLowerCase();
  if (method === "opponent_absent" || method === "opponent_removed") return "败方主动退出游戏";
  // reporter_self_loss 仅代表上报方认负，服务端无法区分阵亡或主动投降，使用中性文案避免误判投降
  if (method === "reporter_self_loss") return "未登顶完赛";
  return "败方阵亡";
}

export function ascentName(ascent) {
  const n = Number(ascent);
  if (!Number.isFinite(n)) return "未知天阶";
  if (n <= -1) return "菜鸟新人";
  if (n === 0) return "标准顶峰";
  return `天阶 ${n}`;
}

export function ascentShort(ascent) {
  const n = Number(ascent);
  if (!Number.isFinite(n)) return "未知";
  if (n <= -1) return "菜鸟新人";
  if (n === 0) return "顶峰";
  return `天阶${n}`;
}

// 段位定义 (阈值与主题色与 TierCatalog.cs 对齐; 颜色走 CSS 令牌以兼顾深/浅双主题高对比度)
export const TIERS = [
  { key: "sherpa", name: "夏尔巴", floor: 2000, div2: 2000, div3: 2000, range: "2000+", div: "顶级段位，不细分", noDivision: true, hex: "var(--tier-sherpa)" },
  { key: "alpinist", name: "登山家", floor: 1500, div2: 1650, div3: 1800, range: "1500–1999", div: "I 1500 / II 1650 / III 1800", hex: "var(--tier-alpinist)" },
  { key: "climber", name: "攀岩者", floor: 1200, div2: 1300, div3: 1400, range: "1200–1499", div: "I 1200 / II 1300 / III 1400", hex: "var(--tier-climber)" },
  { key: "hiker", name: "徒步者", floor: 900, div2: 1000, div3: 1100, range: "900–1199", div: "I 900 / II 1000 / III 1100", hex: "var(--tier-hiker)" },
  { key: "scout", name: "侦察兵", floor: 600, div2: 700, div3: 800, range: "600–899", div: "I 600 / II 700 / III 800", hex: "var(--tier-scout)" },
  { key: "tenderfoot", name: "初学者", floor: 0, div2: 400, div3: 500, range: "0–599", div: "I 0 / II 400 / III 500", hex: "var(--tier-tenderfoot)" }
];

export function tierInfo(tier) {
  if (!tier || typeof tier !== "object") {
    return { name: "尚未定段", key: "", hex: "var(--tier-tenderfoot)", subdivision: "" };
  }
  const key = String(tier.key || "").toLowerCase();
  const def = TIERS.find((item) => item.key === key) || TIERS[TIERS.length - 1];
  const subdivision = String(tier.subdivision || "").toUpperCase();
  return {
    key: def.key,
    name: [def.name, subdivision].filter(Boolean).join(" "),
    hex: def.hex,
    subdivision
  };
}

export function tierFromElo(elo) {
  const value = Number(elo) || 0;
  return TIERS.find((item) => value >= item.floor) || TIERS[TIERS.length - 1];
}

export function tierColorFromElo(elo) {
  return tierFromElo(elo).hex;
}

// 难度倍率 (shared/rating-rules.json)
export const ASCENT_MULTIPLIERS = [1.0, 1.06, 1.12, 1.18, 1.2, 1.35, 1.5, 1.6, 1.75];
// 单群系冲刺下的天阶倍率映射: 天阶 4 -> 天阶 3, 天阶 8 -> 天阶 7
export const BIOME_SPRINT_ASCENT_REMAP = { 4: 3, 8: 7 };

export function ascentMultiplier(ascent, format = -1) {
  const n = Number(ascent);
  const effective = Number(format) === 2 && Object.prototype.hasOwnProperty.call(BIOME_SPRINT_ASCENT_REMAP, n)
    ? BIOME_SPRINT_ASCENT_REMAP[n]
    : n;
  if (effective < 0) return 0.75;
  return ASCENT_MULTIPLIERS[effective] ?? 1.0;
}

export const PURE_BODY_MULTIPLIER = 1.2;
// 单群系冲刺按路线取倍率
export const SPRINT_ROUTE_FACTORS = { 1: 0.16, 2: 0.2, 3: 0.26, 4: 0.4 };
export const SPRINT_ROUTE_DEFAULT_FACTOR = 0.2;

export function sprintRouteFactor(route) {
  const factor = Number(SPRINT_ROUTE_FACTORS[Number(route) || 0]);
  return factor > 0 ? factor : SPRINT_ROUTE_DEFAULT_FACTOR;
}

// 展示名口径与客户端 PcsrDisplayName 一致: PCSR 昵称 > Steam 名
export function displayName(player) {
  const nick = String(player?.nickname || "").trim();
  if (nick) return nick;
  const steam = String(player?.player_name || player?.playerName || "").trim();
  return steam || "匿名攀登者";
}

// 云端结算方式
const VERIFY_LABELS = {
  dual_client_consensus: "双端共识",
  pcsr_vps_cross_check: "服务器交叉验证",
  vps_finish_time_cross_check: "服务器用时核验",
  vps_opponent_forfeit: "对手投降/阵亡",
  vps_opponent_dnf_deaths: "对手阵亡",
  vanilla_raceservice_cross_check: "上游交叉验证",
  reporter_self_loss: "自报认负",
  reporter_self_win: "自报胜负",
  self_win_time_only: "完赛用时仲裁",
  self_win_time: "完赛用时仲裁",
  self_win_finish_only: "完赛判定",
  client_void: "客户端申报作废",
  integrity_blocked: "完整性拦截",
  not_pcsr_room: "非 PCSR 排位房",
  unrated_pcsr_room: "非计分私密房",
  room_ruleset_mismatch: "赛制与房间魔数不符",
  ruleset_mismatch: "双方赛制参数冲突",
  opponent_reported_void: "对手申报作废",
  custom_rules_blocked: "自定义规则拦截",
  upstream_timeout: "上游超时"
};

export function verifyLabel(method) {
  const key = String(method || "");
  return VERIFY_LABELS[key] || (key ? "云端已结算" : "待结算");
}

const INTEGRITY_REASON_LABELS = {
  "exploit": "利用游戏漏洞",
  "exploit:cannon_backpack": "童子军大炮+背包弹射漏洞",
  "cannon_backpack": "童子军大炮+背包弹射漏洞",
  "playdead_while_climbing": "攀爬中装死布娃娃加速漏洞",
  "drop_during_consume": "使用消耗品瞬间丢弃复制漏洞",
  "consume_drop_race_master": "消耗品复制实体生成(房主端)",
  "consume_drop_race_master_blocked": "消耗品复制被房主拦截",
  "revive_consumed_item": "已消耗道具异常复活复制",
  "illegal_end_game_rpc": "非终点伪造完赛 RPC (已被拦截)",
  "clock_speedup": "游戏时钟流速异常加速 (Speedhack)",
  "wallclock_too_fast": "真实完赛墙钟低于物理下限",
  "peak_below_summit_height": "低于峰顶高度伪登顶",
  "peak_summit_height_unlatch": "绕过登顶高度判定",
  "ranked_kick_in_pcsr": "排位中恶意踢人指令",
  "photon_room_hijack": "劫持排位房间所有权",
  "live_race_bypass_while_matching": "匹配期间绕过实时通道",
  "force_win": "强制获胜指令 (ForceWin)",
  "teleport": "异常瞬移轨迹",
  "flight": "异常飞行轨迹",
  "kinematic": "无外力驱动位移",
  "speed_impossible": "超出物理极限的速度",
  "stamina_no_drain": "攀爬体力不消耗异常",
  "stamina_over_max": "体力超出上限异常",
  "time_scale": "游戏时间流速篡改",
  "clock_mismatch": "本地与游戏时钟比异常 (卡顿/加载/变速)",
  "flagged_ratio": "多项异常状态采样占比偏高",
  "console_event": "控制台指令调用记录",
  "warp_event": "跨点传送事件记录 (含换图/出生点重置)",
  "missing_anchors": "哨兵检测锚点缺失 (环境兼容性标记)",
  "item_spawn": "异常道具生成记录",
  "foreign_item": "非原版道具来源记录",
  "duration_impossible": "完赛用时低于物理下限",
  "boost_fast_ring": "防刷分：高频低进度互刷环",
  "boost_volume_cap": "防刷分：同对手超量交手"
};

export function integrityReasonLabel(raw) {
  const key = String(raw || "").trim();
  if (!key) return "未知异常";
  if (INTEGRITY_REASON_LABELS[key]) return INTEGRITY_REASON_LABELS[key];
  if (key.startsWith("exploit:")) {
    const parts = key.slice("exploit:".length).split("+").filter(Boolean);
    if (parts.length) return [...new Set(parts.map(p => integrityReasonLabel(p)))].join("、");
  }
  return key;
}

export function integrityReasonList(raw, separator = ",") {
  const parts = String(raw || "").split(separator).map(s => s.trim()).filter(Boolean);
  if (!parts.length) return "-";
  return [...new Set(parts.map(integrityReasonLabel))].join("、");
}

// ===== BPT (最佳可能时间): 互斥层级路线 =====
// 海岸 | 雨林或森蕈 | 雪山或方山 | (火山+熔炉) 或 (雾沼+城塞)
const BPT_LAYERS = [
  { candidates: [[0]], missing: "海岸" },
  { candidates: [[1], [2]], missing: "雨林 或 森蕈" },
  { candidates: [[3], [4]], missing: "雪山 或 方山" },
  { candidates: [[5, 6], [7, 8]], missing: "火山+熔炉 或 雾沼+城塞" }
];

export function computeBpt(segmentMap) {
  let total = 0;
  const layers = [];
  for (const layer of BPT_LAYERS) {
    let bestPath = null;
    let bestMs = 0;
    for (const path of layer.candidates) {
      let sum = 0;
      let complete = true;
      for (const biome of path) {
        const ms = Number(segmentMap.get(biome)) || 0;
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
    if (!bestPath) return { total: 0, route: "", layers: [], missing: layer.missing };
    total += bestMs;
    layers.push(bestPath.map(biomeLabel).join(" → "));
  }
  return { total, route: layers.join("  +  "), layers, missing: "" };
}

// ===== PB 查询 =====
export function pbMap(pbs) {
  const map = new Map();
  for (const item of Array.isArray(pbs) ? pbs : []) {
    if (!item) continue;
    map.set(`${Number(item.category)}:${Number(item.subKey)}:${Number(item.playstyle) || 0}`, item);
  }
  return {
    get(category, subKey, playstyle = 0) {
      return map.get(`${category}:${subKey}:${Number(playstyle) || 0}`) || null;
    },
    best(category, subKey, playstyle = 0) {
      const pb = this.get(category, subKey, playstyle);
      return pb && Number(pb.timeMs) > 0 ? Number(pb.timeMs) : 0;
    },
    avg(category, subKey, playstyle = 0) {
      const pb = this.get(category, subKey, playstyle);
      return pb && Number(pb.finishes) > 0 && Number(pb.totalMs) > 0
        ? Math.floor(Number(pb.totalMs) / Number(pb.finishes))
        : 0;
    },
    samples(category, subKey, playstyle = 0) {
      const pb = this.get(category, subKey, playstyle);
      return pb ? Math.max(0, Number(pb.finishes) || 0) : 0;
    },
    achievedAt(category, subKey, playstyle = 0) {
      const pb = this.get(category, subKey, playstyle);
      return pb ? Math.max(0, Number(pb.achievedAt) || 0) : 0;
    }
  };
}
