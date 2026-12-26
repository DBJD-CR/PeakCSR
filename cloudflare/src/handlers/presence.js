// 实时在线状态 (presence) 已迁移至 VPS Go live-server 内存聚合 (四态: lobby/queued/active/spectating)
// Cloudflare Worker 仅做透明代理兜底: 玩家手动选择 "Cloudflare 直连" 时也能进入同一个 VPS 池子,
// 不再产生 D1 写入, 也不再需要 Cron 触发器 (趋势桶由 Go 侧本地聚合与持久化)
import { jsonResp } from "../lib/http.js";
import config from "../../../shared/cloud-endpoints.json" with { type: "json" };

const PRESENCE_PROXY_TIMEOUT_MS = 8000;

function resolvePresenceOrigin() {
  const primary = String(config.primary || "").trim();
  const relays = Array.isArray(config.relays) ? config.relays : [];
  const candidates = [primary, ...relays].filter(
    (u) => u && typeof u === "string" && !u.includes(".workers.dev"),
  );
  const base = candidates[0] || "https://pcsr.dbjd.cafenya.top";
  return base.replace(/\/+$/, "");
}

// 保留 X-Forwarded-For 首段 (真实客户端 IP, 防止伪造覆盖), 交由 Caddy 转发给 Go 做限流
export async function handlePresenceProxy(request, env) {
  // 防回环: 若请求已带有代理标记, 说明 VPS Caddy 尚未把 /api/presence* 分流到 Go 又绕回了 Worker
  if (request.headers.get("X-PCSR-Presence-Hop") === "1") {
    return jsonResp({ ok: false, error: "Presence proxy loop detected (VPS route not configured)" }, 503);
  }
  const url = new URL(request.url);
  const origin = resolvePresenceOrigin();
  const target = origin + url.pathname + url.search;

  const headers = new Headers();
  const contentType = request.headers.get("Content-Type");
  if (contentType) headers.set("Content-Type", contentType);
  headers.set("Accept", "application/json");
  headers.set("X-PCSR-Presence-Hop", "1");

  // CF-Connecting-IP 由 Cloudflare 边缘写入不可伪造; 传给 Caddy 追加进 X-Forwarded-For 链供 Go 限流使用
  const cfIp = request.headers.get("CF-Connecting-IP");
  if (cfIp) headers.set("X-Forwarded-For", cfIp);

  let body;
  if (request.method === "POST") {
    const declared = Number(request.headers.get("Content-Length") || 0);
    if (declared > 2048) {
      return jsonResp({ ok: false, error: "Payload too large" }, 413);
    }
    const buf = await request.arrayBuffer();
    if (buf.byteLength > 2048) {
      return jsonResp({ ok: false, error: "Payload too large" }, 413);
    }
    body = buf;
  }

  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), PRESENCE_PROXY_TIMEOUT_MS);
  try {
    const upstream = await fetch(target, {
      method: request.method,
      headers,
      body,
      redirect: "error",
      signal: controller.signal,
    });
    const text = await upstream.text();
    return new Response(text, {
      status: upstream.status,
      headers: {
        "Content-Type": upstream.headers.get("Content-Type") || "application/json; charset=utf-8",
        "Access-Control-Allow-Origin": "*",
        "Access-Control-Allow-Methods": "GET, POST, OPTIONS",
        "Access-Control-Allow-Headers": "Content-Type",
        "Cache-Control": "no-store",
        "X-Content-Type-Options": "nosniff",
      },
    });
  } catch {
    return jsonResp({ ok: false, error: "Presence upstream unavailable" }, 503);
  } finally {
    clearTimeout(timer);
  }
}
