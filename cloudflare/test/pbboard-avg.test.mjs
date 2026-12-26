import test from "node:test";
import assert from "node:assert/strict";
import { handlePbBoard } from "../src/handlers/pbboard.js";

function mockEnv(rows = []) {
  const queries = [];
  return {
    queries,
    DB: {
      prepare(sql) {
        return {
          args: [],
          bind(...args) {
            this.args = args;
            queries.push({ sql, args });
            return this;
          },
          async all() {
            return { results: rows };
          },
          async first() {
            return { c: rows.length };
          },
        };
      },
    },
  };
}

test("平均速通榜要求 finishes >= 10（主榜、总数与群系概览一致）", async () => {
  const env = mockEnv([]);
  const res = await handlePbBoard(
    new URL("https://example.com/api/pbs/board?kind=sprint&subKey=0&view=avg"),
    env,
  );
  const body = await res.json();
  assert.equal(body.ok, true);
  assert.equal(env.queries.length, 3);
  for (const q of env.queries) {
    assert.match(q.sql, /pp\.finishes >= 10 AND pp\.total_ms > 0/);
    assert.doesNotMatch(q.sql, /pp\.finishes > 0/);
  }
});

test("最佳速通榜不受平均样本门槛限制", async () => {
  const env = mockEnv([]);
  const res = await handlePbBoard(
    new URL("https://example.com/api/pbs/board?kind=sprint&subKey=0&view=best"),
    env,
  );
  const body = await res.json();
  assert.equal(body.ok, true);
  assert.equal(env.queries.length, 3);
  for (const q of env.queries) {
    assert.match(q.sql, /pp\.time_ms > 0/);
    assert.doesNotMatch(q.sql, /pp\.finishes >= 10/);
  }
});
