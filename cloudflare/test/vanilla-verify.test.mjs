// 结算权威核验单元测试 (node --test cloudflare/test/vanilla-verify.test.mjs)
import test from "node:test";
import assert from "node:assert/strict";
import {
  verifyWithVanillaRaceState,
  checkPcsrRoomIdentityFromState,
  checkRaceRulesFromState,
} from "../src/lib/vanilla.js";

const A = "76561198000000001";
const B = "76561198000000002";

function makeState(overrides = {}) {
  return {
    data: {
      race: Object.assign(
        { inviteCode: "ABC123", seed: 4242, status: "running", autoEndMs: 150001, reviveDead: false, customRules: null },
        overrides.race || {},
      ),
      participants: overrides.participants || [
        { steamId: A, state: "running", deaths: 0 },
        { steamId: B, state: "running", deaths: 0 },
      ],
    },
  };
}

test("魔数房间身份与规则闸: 区分计分/非计分/非魔数/脏规则", () => {
  assert.equal(checkPcsrRoomIdentityFromState(makeState()).isPcsr, true);
  assert.equal(checkPcsrRoomIdentityFromState(makeState({ race: { autoEndMs: 150031 } })).reason, "unrated_pcsr_room");
  assert.equal(checkPcsrRoomIdentityFromState(makeState({ race: { autoEndMs: 30000 } })).reason, "not_pcsr_room");
  assert.equal(checkRaceRulesFromState(makeState({ race: { reviveDead: true } })).dirty, true);
  assert.equal(checkRaceRulesFromState(makeState({ race: { customRules: { items: { x: 1 } } } })).dirty, true);
});

test("双方都完赛: 比 VPS 服务端 totalMs 而非 HTTP 到达先后, 即使都带 removed 也有效", () => {
  const st = makeState({
    race: { status: "finished" },
    participants: [
      { steamId: A, state: "finished", totalMs: 120500, finishReason: "completed", removed: true },
      { steamId: B, state: "finished", totalMs: 119800, finishReason: "completed", removed: true },
    ],
  });
  // A 虽然先上报, 但 B 用时更短 -> VPS 判 B 赢
  const r = verifyWithVanillaRaceState(st, "ABC123", A, B, 4242, 120500);
  assert.equal(r.verified, true);
  assert.equal(r.winnerSteamId, B);
  assert.equal(r.durationMs, 119800);
});

test("双方完赛用时差 <=16ms 视为无法分辨并列, 判平局作废", () => {
  const st = makeState({
    participants: [
      { steamId: A, state: "finished", totalMs: 120000, finishReason: "completed" },
      { steamId: B, state: "finished", totalMs: 120010, finishReason: "completed" },
    ],
  });
  const r = verifyWithVanillaRaceState(st, "ABC123", A, B, 4242, 120000);
  assert.equal(r.verified, false);
  assert.equal(r.tie, true);
});

test("上报方声称登顶但 VPS 未记录完赛或用时严重不符 -> 拒绝盲信", () => {
  const st = makeState();
  assert.equal(verifyWithVanillaRaceState(st, "ABC123", A, B, 4242, 120000).verified, false);

  const st2 = makeState({
    participants: [
      { steamId: A, state: "finished", totalMs: 90000, finishReason: "completed" },
      { steamId: B, state: "running" },
    ],
  });
  const r = verifyWithVanillaRaceState(st2, "ABC123", A, B, 4242, 120000);
  assert.equal(r.verified, false);
  assert.match(r.reason, /duration-mismatch/);
});

test("主动投降 (aborted) 判负, 即使事后退房 removed 也成立", () => {
  const st = makeState({
    race: { status: "finished" },
    participants: [
      { steamId: A, state: "dnf", finishReason: "aborted", removed: true },
      { steamId: B, state: "running", removed: true },
    ],
  });
  // 从获胜方 B 的视角上报: 对手 A 已主动投降 (aborted) 并随后退房
  const r = verifyWithVanillaRaceState(st, "ABC123", B, A, 4242, 0);
  assert.equal(r.verified, true);
  assert.equal(r.winnerSteamId, B);
});

test("收房超时 timeout dnf 不当作主动投降判胜", () => {
  const st = makeState({
    race: { status: "finished" },
    participants: [
      { steamId: A, state: "dnf", finishReason: "timeout" },
      { steamId: B, state: "dnf", finishReason: "timeout" },
    ],
  });
  assert.equal(verifyWithVanillaRaceState(st, "ABC123", A, B, 4242, 0).verified, false);
});

test("对手主动退房墓碑 / 死亡 / 失联 liveStale 硬证据判胜", () => {
  for (const opp of [
    { steamId: B, state: "dnf", finishReason: "died", deaths: 1 },
    { steamId: B, state: "running", removed: true },
    { steamId: B, state: "running", liveStale: true },
  ]) {
    const st = makeState({ participants: [{ steamId: A, state: "running" }, opp] });
    const r = verifyWithVanillaRaceState(st, "ABC123", A, B, 4242, 0);
    assert.equal(r.verified, true, JSON.stringify(opp));
    assert.equal(r.winnerSteamId, A);
  }
});

test("种子不符 / 自定义规则脏数据一律拒绝", () => {
  const stSeed = makeState();
  assert.equal(verifyWithVanillaRaceState(stSeed, "ABC123", A, B, 9999, 0).verified, false);
  const stDirty = makeState({ race: { reviveDead: true } });
  assert.equal(verifyWithVanillaRaceState(stDirty, "ABC123", A, B, 4242, 0).dirtyRules, true);
});
