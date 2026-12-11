// 统一 HTTP 工具: CORS 响应 / 请求体读取 / 客户端标识 / 业务错误类型

const DEFAULT_MAX_BODY_BYTES = 64 * 1024;

// 业务侧可以抛这个, 交给 index.js 统一转成对应状态码的 JSON。
// 不用它的话所有错误都会落到 500, 客户端分不清"我传错了"和"服务端炸了"
export class HttpError extends Error {
  constructor(status, message) {
    super(message);
    this.name = "HttpError";
    this.status = status;
  }
}

export function corsHeaders() {
  return {
    "Access-Control-Allow-Origin": "*",
    "Access-Control-Allow-Methods": "GET, POST, OPTIONS",
    "Access-Control-Allow-Headers": "Content-Type, X-Admin-Token",
    // 预检结果缓存一天: 否则每个 POST 前都要多打一次 OPTIONS
    "Access-Control-Max-Age": "86400",
  };
}

// CORS 头默认随每个响应下发: 客户端 UnityWebRequest 与管理脚本都依赖它,
// handlers 不需要再各自传 corsHeaders
export function jsonResp(obj, status = 200, extraHeaders = {}) {
  return new Response(JSON.stringify(obj), {
    status,
    headers: {
      "Content-Type": "application/json; charset=utf-8",
      // 别让浏览器把 JSON 嗅探成 HTML
      "X-Content-Type-Options": "nosniff",
      ...corsHeaders(),
      ...extraHeaders,
    },
  });
}

export function preflightResponse() {
  return new Response(null, { status: 204, headers: corsHeaders() });
}

// 客户端 IP: CF-Connecting-IP 由 Cloudflare 边缘写入并被覆盖, 客户端伪造不了
// X-Real-IP 只在本地 wrangler dev 下才可能用到, 线上永远走不到这个分支
//
// X-Forwarded-For 只作为"中转把 CF-Connecting-IP 覆盖掉"时的兜底
export function clientIp(request) {
  const direct = request.headers.get("CF-Connecting-IP") || request.headers.get("X-Real-IP");
  if (direct && direct !== "unknown") return direct;

  const xff = request.headers.get("X-Forwarded-For");
  if (xff) {
    const first = xff.split(",")[0].trim();
    if (first) return first;
  }
  return "unknown";
}

// 限流主体: 优先用 steamId (天然一人一桶, 与出口 IP 无关),
// 取不到时退回 IP, 保证任何请求都有可用的桶键
export function rateSubject(request) {
  const url = new URL(request.url);
  const steamId = (url.searchParams.get("steamId") || "").trim();
  if (/^\d{17}$/.test(steamId)) return "s:" + steamId;
  return "i:" + clientIp(request);
}

// 读取并解析 JSON 请求体, 带体积上限
// Content-Length 先挡一道, 再用实际字节数兜底
export async function readJsonBody(request, maxBytes = DEFAULT_MAX_BODY_BYTES) {
  const declared = request.headers.get("content-length");
  if (declared && Number(declared) > maxBytes) {
    throw new HttpError(413, "Payload too large");
  }

  const buf = await request.arrayBuffer();
  if (buf.byteLength > maxBytes) {
    throw new HttpError(413, "Payload too large");
  }
  if (buf.byteLength === 0) {
    throw new HttpError(400, "Empty body");
  }

  let text;
  try {
    text = new TextDecoder("utf-8", { fatal: true }).decode(buf);
  } catch (e) {
    throw new HttpError(400, "Invalid UTF-8");
  }

  let parsed;
  try {
    parsed = JSON.parse(text);
  } catch (e) {
    throw new HttpError(400, "Invalid JSON");
  }
  // 顶层必须是对象: 数组或裸值走到 handler 里都只会是 .foo 取不到东西
  if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) {
    throw new HttpError(400, "Invalid JSON");
  }
  return parsed;
}

export function clamp01(v) {
  const n = Number(v);
  if (!isFinite(n)) return 0;
  return Math.max(0, Math.min(1, n));
}

export function matchKey(inviteCode, seed) {
  return inviteCode + "|" + seed;
}

export function parseMaybeInt(v, fallback) {
  const n = parseInt(v, 10);
  return isNaN(n) ? fallback : n;
}
