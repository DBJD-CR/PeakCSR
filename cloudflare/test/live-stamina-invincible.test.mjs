// 网站实时对局体力条无敌金框与徽章渲染测试 (node --test cloudflare/test/live-stamina-invincible.test.mjs)
import test from "node:test";
import assert from "node:assert/strict";

globalThis.location = globalThis.location || { hash: "", href: "https://localhost/", hostname: "localhost", search: "" };
const { renderLiveMatchCard } = await import("../../website/src/domains/presence/live-view.js");

function makeMatch(invincibleLeft, invincibleRight) {
  const stLeft = { s: 80, st: {} };
  if (invincibleLeft) stLeft.inv = true;
  const stRight = { s: 60, st: {} };
  if (invincibleRight) stRight.inv = true;
  return {
    id: "room1",
    roomCode: "TEST01",
    state: "running",
    format: 0,
    ascent: 0,
    route: 0,
    playstyle: 0,
    rated: true,
    startedAt: Date.now() - 60000,
    updatedAt: Date.now(),
    serverNowOverride: Date.now(),
    players: [
      { steam_id: "1", name: "Left", progress: 0.4, elo: 1000, stamina: stLeft, inv: { sel: 0, slots: [] } },
      { steam_id: "2", name: "Right", progress: 0.3, elo: 1000, stamina: stRight, inv: { sel: 0, slots: [] } }
    ]
  };
}

test("stamina bar renders invincible gold outline and shield chip when inv is true", () => {
  const html = renderLiveMatchCard(makeMatch(true, false), { showAnticheat: false });
  assert.match(html, /live-stamina-track is-invincible/);
  assert.match(html, /live-aff-chip is-invincible/);
  assert.match(html, /无敌金盾保护中/);
});

test("stamina bar stays default when neither player has inv", () => {
  const html = renderLiveMatchCard(makeMatch(false, false), { showAnticheat: false });
  assert.doesNotMatch(html, /live-stamina-track is-invincible/);
  assert.doesNotMatch(html, /live-aff-chip is-invincible/);
});
