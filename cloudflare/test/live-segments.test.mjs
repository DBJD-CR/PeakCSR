import test from "node:test";
import assert from "node:assert/strict";

globalThis.location = globalThis.location || { hash: "", href: "" };

const { renderLiveMatchCard, resolveLiveSegments } = await import("../../website/src/domains/presence/live-view.js");
const { buildBiomeZones } = await import("../../website/src/core/climb-curve.js");

function tipsOf(html) {
  return [...html.matchAll(/data-tip="([^"]*占全程[^"]*)"/g)].map((m) => m[1]);
}

const weights = [0, 190, 380, 640, 790, 1000];

test("实时进行中: 玩家进入第5段但旧客户端误报 GLOOM 时仍显示城塞且不剧透", () => {
  const html = renderLiveMatchCard({
    id: "m1", state: "running", format: 0, ascent: 0,
    segmentWeights: weights,
    players: [
      { steamId: "a", name: "PupilYu", progress: 0.91, biome: "GLOOM", splits: [{ k: "GLOOM", ms: 60000 }] },
      { steamId: "b", name: "Rival", progress: 0.79, biome: "GLOOM" }
    ]
  });
  const tips = tipsOf(html);
  assert.ok(tips[3].startsWith("雾沼"), `expected slot3 雾沼 in ${JSON.stringify(tips)}`);
  assert.ok(tips[4].startsWith("城塞"), `expected slot4 城塞 in ${JSON.stringify(tips)}`);
  assert.ok(tips[9].startsWith("城塞"), `expected right slot4 城塞 in ${JSON.stringify(tips)}`);
});

test("实时进行中: 玩家在方山 66.4% 尚未点亮方山篝火时, 胶囊与段模型都不提前进入雾沼", () => {
  const html = renderLiveMatchCard({
    id: "m_mesa_664", state: "running", format: 0, ascent: 0,
    segmentWeights: weights,
    players: [
      { steamId: "a", name: "DBJD-CR", progress: 0.664, biome: "MESA", splits: [{ k: "SHORE", ms: 266539 }, { k: "TROPICS", ms: 526822 }] },
      { steamId: "b", name: "Rival", progress: 0.689, biome: "MESA", splits: [{ k: "SHORE", ms: 245000 }] }
    ]
  });
  assert.ok(html.includes("当前所在群系 · 方山"), "expected player capsule 方山");
  assert.ok(!html.includes("当前所在群系 · 雾沼"), "unexpected premature 雾沼 capsule");
  const tips = tipsOf(html);
  assert.ok(!tips.some((t) => t.startsWith("雾沼")), `unexpected 雾沼 segment before reaching slot 3: ${JSON.stringify(tips)}`);
  assert.ok(tips.some((t) => t.startsWith("方山")), `expected 方山 segment in ${JSON.stringify(tips)}`);
});

test("实时进行中: 一方已进入雾沼时, 仍处前方山玩家不会被进度推算成已到城塞", () => {
  const segments = resolveLiveSegments({
    id: "m_no_spoil_citadel", state: "running", format: 0, ascent: 0,
    segmentWeights: weights,
    players: [
      { steamId: "a", name: "A", progress: 0.664, biome: "MESA", splits: [{ k: "SHORE", ms: 260000 }, { k: "TROPICS", ms: 520000 }] },
      { steamId: "b", name: "B", progress: 0.7, biome: "GLOOM", splits: [{ k: "SHORE", ms: 250000 }, { k: "TROPICS", ms: 500000 }, { k: "MESA", ms: 610000 }] }
    ]
  });
  assert.equal(segments[3].name, "雾沼");
  assert.equal(segments[4].known, false, "fifth segment must stay hidden while nobody actually reached it");
});

test("实时进行中: 未到达后段且分支未知时不剧透群系名", () => {
  const html = renderLiveMatchCard({
    id: "m2", state: "running", format: 0, ascent: 0,
    segmentWeights: weights,
    players: [
      { steamId: "a", name: "A", progress: 0.25, biome: "TROPICS" },
      { steamId: "b", name: "B", progress: 0.2, biome: "SHORE" }
    ]
  });
  const tips = tipsOf(html);
  assert.ok(tips.some((t) => t.startsWith("未知地貌")), `expected 未知地貌 in ${JSON.stringify(tips)}`);
});

test("刚刚结束: 双方均未踏足末段时也按已观测的雾沼分支补齐城塞", () => {
  const html = renderLiveMatchCard({
    id: "m3", state: "finished", format: 0, ascent: 0,
    segmentWeights: weights, winnerId: "a", endReason: "loser_died",
    players: [
      { steamId: "a", name: "PupilYu", progress: 0.5, biome: "GLOOM", splits: [{ k: "GLOOM", ms: 60000 }] },
      { steamId: "b", name: "Rival", progress: 0.35, biome: "GLOOM", deaths: 1 }
    ]
  });
  const tips = tipsOf(html);
  assert.ok(tips.some((t) => t.startsWith("城塞")), `expected 城塞 in ${JSON.stringify(tips)}`);
  assert.ok(!tips.some((t) => t.startsWith("未知地貌")), `unexpected 未知地貌 in ${JSON.stringify(tips)}`);
});

test("实时地貌锁存: 点亮海岸篝火下山回落时 biome 退回 SHORE 也不会掉回未知地貌", () => {
  const base = {
    id: "m_biome_lock", state: "running", format: 0, ascent: 0,
    segmentWeights: weights
  };
  // 阶段1: A 点海岸篝火后进入雨林, B 仍在海岸
  const s1 = resolveLiveSegments({
    ...base,
    players: [
      { steamId: "a", name: "A", progress: 0.24, biome: "TROPICS", splits: [{ k: "SHORE", ms: 365000 }] },
      { steamId: "b", name: "B", progress: 0.20, biome: "SHORE" }
    ]
  });
  assert.equal(s1[1].name, "雨林");
  assert.equal(s1[1].known, true);

  // 阶段2: A 下山高度回落到 0.16 且瞬时 biome 误退回 SHORE -> 雨林段名保持锁定
  const s2 = resolveLiveSegments({
    ...base,
    players: [
      { steamId: "a", name: "A", progress: 0.16, biome: "SHORE", splits: [{ k: "SHORE", ms: 365000 }] },
      { steamId: "b", name: "B", progress: 0.20, biome: "SHORE" }
    ]
  });
  assert.equal(s2[1].name, "雨林");
  assert.equal(s2[1].sig, "T");

  // 阶段3: B 也点海岸篝火再下山 -> 依然稳定为雨林
  const s3 = resolveLiveSegments({
    ...base,
    players: [
      { steamId: "a", name: "A", progress: 0.18, biome: "TROPICS", splits: [{ k: "SHORE", ms: 365000 }] },
      { steamId: "b", name: "B", progress: 0.15, biome: "SHORE", splits: [{ k: "SHORE", ms: 380000 }] }
    ]
  });
  assert.equal(s3[1].name, "雨林");
  assert.equal(s3[1].sig, "T");
});

test("色带稳定性: 两人先后点海岸篝火并下山回落的全过程色带始终保留雨林段且边界对齐", () => {
  const segments = [
    { index: 0, sig: "S", name: "海岸", color: "#eab308", known: true, pct: 19, start: 0, end: 0.19 },
    { index: 1, sig: "T", name: "雨林", color: "#22c55e", known: true, pct: 19, start: 0.19, end: 0.38 },
    { index: 2, sig: "", name: "未知地貌", color: "", known: false, pct: 26, start: 0.38, end: 0.64 }
  ];
  const fastBase = [[0, 0], [300000, 180], [365000, 225], [395000, 160], [460000, 210]];
  const slowBeforeFire = [[0, 0], [300000, 175], [364000, 182]];
  const slowAfterFire = [[0, 0], [300000, 175], [380000, 210], [415000, 165], [460000, 190]];

  // 1) A 已点篝火且 B 还没点, A 正处下山低位: 参考选手仍应选 A (营火更深), 海岸右边界锁定在 A 的打卡时刻
  const z1 = buildBiomeZones([
    { id: "left", points: slowBeforeFire, splits: [] },
    { id: "right", points: fastBase, splits: [{ key: "SHORE", cumMs: 365000, segMs: 365000 }] }
  ], segments, 460000, 395000);
  assert.deepEqual(z1.map((z) => z.name), ["海岸", "雨林"]);
  assert.equal(z1[0].endT, 365000);

  // 2) B 也点篝火后两人同时处于回落低位: 两人营火进度相同, 边界切到 B 的打卡时刻且雨林段持续在绘
  const z2 = buildBiomeZones([
    { id: "left", points: slowAfterFire, splits: [{ key: "SHORE", cumMs: 380000, segMs: 380000 }] },
    { id: "right", points: fastBase, splits: [{ key: "SHORE", cumMs: 365000, segMs: 365000 }] }
  ], segments, 460000, 415000);
  assert.deepEqual(z2.map((z) => z.name), ["海岸", "雨林"]);
  // B 在 t=415s 插值高度 165 < A 插值高度约 175, 参考选手稳定保持 A, 段边界不漂移到 380s
  assert.equal(z2[0].endT, 365000);
});
