import test from "node:test";
import assert from "node:assert/strict";
import { handlePbBoard } from "../src/handlers/pbboard.js";

function mockEnv(rows) {
  return {
    DB: {
      prepare(sql) {
        return {
          bind() {
            return this;
          },
          async all() {
            assert.match(sql, /category = 3/);
            return { results: rows };
          },
        };
      },
    },
  };
}

function segRows(steamId, name, times) {
  return Object.entries(times).map(([subKey, ms]) => ({
    steam_id: steamId,
    sub_key: Number(subKey),
    time_ms: ms,
    player_name: name,
  }));
}

test("BPT 榜返回每层最优群系组合及各段用时", async () => {
  const rows = [
    ...segRows("p1", "玩家A", { 0: 200000, 1: 180000, 2: 150000, 3: 210000, 4: 230000, 5: 230000, 6: 190000, 7: 160000, 8: 140000 }),
    // p2 缺末层任一路线的完整两段, 不入榜
    ...segRows("p2", "玩家B", { 0: 190000, 1: 170000, 3: 200000, 5: 100000 }),
  ];
  const res = await handlePbBoard(new URL("https://example.com/api/pbs/board?kind=bpt"), mockEnv(rows));
  const body = await res.json();

  assert.equal(body.ok, true);
  assert.equal(body.total, 1);
  const entry = body.entries[0];
  assert.equal(entry.rank, 1);
  assert.deepEqual(entry.route, [0, 2, 3, 7, 8]);
  assert.equal(entry.value_ms, 200000 + 150000 + 210000 + 160000 + 140000);
  assert.deepEqual(entry.segments, [
    { biome: 0, ms: 200000 },
    { biome: 2, ms: 150000 },
    { biome: 3, ms: 210000 },
    { biome: 7, ms: 160000 },
    { biome: 8, ms: 140000 },
  ]);
});
