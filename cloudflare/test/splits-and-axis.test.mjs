import test from "node:test";
import assert from "node:assert/strict";
import {
  sanitizeSegmentWeightsJson,
  parseSegmentWeights,
  sanitizeSplitsJson,
  parseSplitsArray,
  deriveBiomeCodeFromSplits,
} from "../src/lib/splits.js";

test("新直线代价轴千分比边界数组: 以 0 开头、1000 结尾合法保留", () => {
  const json = sanitizeSegmentWeightsJson([0, 200, 410, 640, 830, 1000]);
  assert.equal(json, "[0,200,410,640,830,1000]");
  assert.deepEqual(parseSegmentWeights(json), [0, 200, 410, 640, 830, 1000]);
});

test("边界数组拒绝非 1000 结尾或非严格递增, 旧权重格式仍兼容", () => {
  assert.equal(sanitizeSegmentWeightsJson([0, 200, 150, 1000]), "");
  assert.equal(sanitizeSegmentWeightsJson([0, 200, 400]), "");
  assert.equal(sanitizeSegmentWeightsJson([1591, 1630]), "[1591,1630]");
  assert.equal(sanitizeSegmentWeightsJson([100, 0, 300]), "");
});

test("分段清洗保留 nc 非篝火标记与 NADIR 天底入口时刻 ne", () => {
  const raw = [
    { key: "SHORE", segMs: 200000, cumMs: 200000, est: false, reached: true },
    { key: "GLOOM", segMs: 300000, cumMs: 500000, est: false, reached: true, nc: true },
    { key: "NADIR", segMs: 120000, cumMs: 620000, est: false, reached: true, nc: true, ne: 500000 },
  ];
  const json = sanitizeSplitsJson(raw);
  const parsed = parseSplitsArray(json);
  assert.equal(parsed.length, 3);
  assert.equal(parsed[1].nc, true);
  assert.equal(parsed[2].key, "NADIR");
  assert.equal(parsed[2].ne, 500000);
});

test("4 位群系路线码从真实分段推导为 STAG 而非 SRMV 或 SWAG", () => {
  const splits = JSON.stringify([
    { key: "SHORE", cumMs: 1000 },
    { key: "TROPICS", cumMs: 2000 },
    { key: "ALPINE", cumMs: 3000 },
    { key: "GLOOM", cumMs: 4000 },
    { key: "THE CITADEL", cumMs: 5000 },
    { key: "NADIR", cumMs: 6000 },
  ]);
  assert.equal(deriveBiomeCodeFromSplits(splits), "STAG");
});
