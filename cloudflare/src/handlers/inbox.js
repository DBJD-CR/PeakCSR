// 玩家定向系统邮件: 模组收件箱按 SteamID 拉取 (公开读, 仅返回非敏感公告内容)
import { jsonResp, isValidSteamId } from "../lib/http.js";

export async function handleInboxGet(url, env) {
  const steamId = String(url.searchParams.get("steamId") || "").trim();
  if (!isValidSteamId(steamId)) {
    return jsonResp({ ok: false, error: "Invalid steamId" }, 400);
  }
  const now = Date.now();
  const { results } = await env.DB.prepare(
    `SELECT id, title, body, type, markdown, created_at, expires_at
     FROM player_messages
     WHERE steam_id = ? AND (expires_at = 0 OR expires_at > ?)
     ORDER BY created_at DESC LIMIT 50`,
  )
    .bind(steamId, now)
    .all();

  const messages = (results || []).map(function (r) {
    return {
      id: String(r.id),
      title: String(r.title || ""),
      body: String(r.body || ""),
      type: String(r.type || "SYSTEM"),
      markdown: !!r.markdown,
      createdAt: Number(r.created_at) || 0,
      expiresAt: Number(r.expires_at) || 0,
    };
  });
  return jsonResp({ ok: true, steamId, count: messages.length, messages, refreshedAt: now }, 200);
}

export async function sendPlayerMessage(env, params) {
  const id = params.id;
  await env.DB.prepare(
    `INSERT INTO player_messages (id, steam_id, title, body, type, markdown, created_at, expires_at, created_by)
     VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)`,
  )
    .bind(
      id,
      params.steamId,
      params.title,
      params.body,
      params.type,
      params.markdown ? 1 : 0,
      params.now,
      params.expiresAt || 0,
      params.createdBy || "admin",
    )
    .run();
  return id;
}
