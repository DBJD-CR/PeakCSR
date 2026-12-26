import test from "node:test";
import assert from "node:assert/strict";

globalThis.location = globalThis.location || { hash: "", href: "" };

const { renderLiveMatchCard } = await import("../../website/src/domains/presence/live-view.js");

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
