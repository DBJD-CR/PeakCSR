// PeakCSR (PCSR 1v1) Cloudflare Worker 零成本无服务器天梯后端 (模块化路由分发)
// 支持: 双方客户端 SHA-256 签名共识校验 + 原版 RankedPeak 后端 /ranked/races/{code} 交叉验证
// 评分口径由 shared/rating-rules.json 单一事实源驱动
// 结算含与客户端一致的 Anti-Boost 防刷分
//
// 防护分层 (从外到内):
//   L1/L2  Cloudflare 网络层扛 DDoS, 这一层不归我们写
//   L3     本文件: 原生限流绑定 + 请求体上限 + 边缘缓存 + 500 不回显内部错误
//   L4     handlers: 签名 / 完整性摘要 / Anti-Boost (防呆与防脏数据)
//   L5     D1
import { jsonResp, preflightResponse, readJsonBody, clientIp, rateSubject, HttpError } from "./lib/http.js";
import { enforceRateLimit, enforceReadRateLimit } from "./lib/ratelimit.js";
import { serveWithEdgeCache } from "./lib/cache.js";
import { handleLeaderboard } from "./handlers/leaderboard.js";
import { handleProfile, handleProfileUpdate } from "./handlers/profile.js";
import { handleHistory } from "./handlers/history.js";
import { handleMatchReport } from "./handlers/report.js";
import { handleReportDetail } from "./handlers/reportdetail.js";
import { handlePbsGet, handlePbsPost } from "./handlers/pbs.js";
import { handleAdmin } from "./handlers/admin.js";
import { handleRecentMatches } from "./handlers/recent.js";
import { handleStats } from "./handlers/stats.js";
import { handleSearch } from "./handlers/search.js";
import { handleVersion } from "./handlers/version.js";
import { handleEndpoints } from "./handlers/endpoints.js";
import {
  handlePresencePost,
  handlePresenceSummary,
  handlePresenceTrend,
  handlePresenceScheduled,
} from "./handlers/presence.js";

// 边缘缓存 TTL (秒): 只给"陈旧几十秒无所谓"的聚合/公开端点用
const EDGE_TTL = {
  stats: 30,
  recent: 30,
  version: 60,
  search: 30,
  endpoints: 60,
  leaderboard: 20,
  // 个人读端点: 结算后要尽快看到新数据, 只给 15s
  history: 15,
  pbs: 15,
  reportdetail: 15,
};

// 写端点的请求体上限: 超大 body 在进 JSON.parse 之前就拒掉
// report 留 128KB 是因为它带完整性摘要 + 最多 16 段分段, 正常只有几 KB
const BODY_LIMIT = {
  profile: 8 * 1024,
  pbs: 64 * 1024,
  report: 128 * 1024,
  admin: 16 * 1024,
  presence: 2 * 1024,
};

export default {
  async fetch(request, env, ctx) {
    const url = new URL(request.url);

    if (request.method === "OPTIONS") {
      return preflightResponse();
    }

    try {
      // ===== 只读端点: 限流 + (部分) 边缘缓存 =====
      if (url.pathname === "/api/leaderboard" && request.method === "GET") {
        return await limitedRead(env, request, function () {
          return serveWithEdgeCache(request, ctx, EDGE_TTL.leaderboard, function () {
            return handleLeaderboard(url, env);
          });
        });
      }
      if (url.pathname === "/api/matches/recent" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(request, ctx, EDGE_TTL.recent, function () {
            return handleRecentMatches(url, env);
          });
        });
      }
      if (url.pathname === "/api/stats" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(request, ctx, EDGE_TTL.stats, function () {
            return handleStats(env);
          });
        });
      }
      if (url.pathname === "/api/version" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(request, ctx, EDGE_TTL.version, function () {
            return handleVersion();
          });
        });
      }
      // 接入点下发: 客户端换通道不需要发新版
      if (url.pathname === "/api/endpoints" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(request, ctx, EDGE_TTL.endpoints, function () {
            return handleEndpoints();
          });
        });
      }
      if (url.pathname === "/api/search" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(request, ctx, EDGE_TTL.search, function () {
            return handleSearch(url, env);
          });
        });
      }
      // profile / history / reportdetail / pbs 都带 steamId, 走主体桶把单人连点隔离出去
      if (url.pathname === "/api/profile" && request.method === "GET") {
        return await limitedRead(env, request, function () {
          return handleProfile(url, env);
        });
      }
      if (url.pathname === "/api/history" && request.method === "GET") {
        return await limitedRead(env, request, function () {
          return serveWithEdgeCache(request, ctx, EDGE_TTL.history, function () {
            return handleHistory(url, env);
          });
        });
      }
      if (url.pathname === "/api/reportdetail" && request.method === "GET") {
        return await limitedRead(env, request, function () {
          return serveWithEdgeCache(request, ctx, EDGE_TTL.reportdetail, function () {
            return handleReportDetail(url, env);
          });
        });
      }
      if (url.pathname === "/api/pbs" && request.method === "GET") {
        return await limitedRead(env, request, function () {
          return serveWithEdgeCache(request, ctx, EDGE_TTL.pbs, function () {
            return handlePbsGet(url, env);
          });
        });
      }
      // 在线状态: 心跳节奏很密但响应很小, 边缘缓存只给 summary 十几秒
      if (url.pathname === "/api/presence/summary" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(request, ctx, 10, function () {
            return handlePresenceSummary(env);
          });
        });
      }
      if (url.pathname === "/api/presence/trend" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(request, ctx, 60, function () {
            return handlePresenceTrend(url, env);
          });
        });
      }

      // ===== 写端点: 按端点独立限流 + 请求体上限 =====
      if (url.pathname === "/api/profile" && request.method === "POST") {
        return await limited(env, request, "profile", async function () {
          const body = await readJsonBody(request, BODY_LIMIT.profile);
          return await handleProfileUpdate(body, env);
        });
      }
      if (url.pathname === "/api/pbs" && request.method === "POST") {
        return await limited(env, request, "pbs", async function () {
          const body = await readJsonBody(request, BODY_LIMIT.pbs);
          return await handlePbsPost(body, env);
        });
      }
      if (url.pathname === "/api/report" && request.method === "POST") {
        return await limited(env, request, "report", async function () {
          const body = await readJsonBody(request, BODY_LIMIT.report);
          return await handleMatchReport(body, env);
        });
      }
      if (url.pathname === "/api/admin" && request.method === "POST") {
        return await limited(env, request, "admin", async function () {
          const body = await readJsonBody(request, BODY_LIMIT.admin);
          return await handleAdmin(request, body, env);
        });
      }
      if (url.pathname === "/api/presence" && request.method === "POST") {
        return await limited(env, request, "presence", async function () {
          const body = await readJsonBody(request, BODY_LIMIT.presence);
          return await handlePresencePost(body, env);
        });
      }

      return jsonResp({ ok: false, error: "Not Found" }, 404);
    } catch (err) {
      // 业务校验失败: 保留具体原因, 客户端可以据此提示
      if (err instanceof HttpError) {
        return jsonResp({ ok: false, error: err.message }, err.status);
      }
      // 未预期异常只回笼统文案: SQL 报错里会带表名与列名, 属于内部信息
      console.error("[fatal] " + (err && err.stack ? err.stack : err));
      return jsonResp({ ok: false, error: "Internal Error" }, 500);
    }
  },

  // Cron Trigger: 每 5 分钟落一个在线趋势桶
  async scheduled(event, env, ctx) {
    try {
      await handlePresenceScheduled(env);
    } catch (err) {
      console.error("[presence] 快照写入失败: " + (err && err.stack ? err.stack : err));
    }
  },
};

// 限流闸门: 超限时直接回 429, 不进入 handler, 也就不会碰 D1
// 因为闸门在 handler 之前, 读端点被刷同样不会产生任何 D1 读取
async function limited(env, request, bucket, fn) {
  const ip = clientIp(request);
  const rl = await enforceRateLimit(env, bucket, ip);
  if (!rl.ok) {
    console.warn(`[ratelimit] 命中上限 bucket=${bucket} ip=${ip} source=${rl.source}`);
    return tooManyRequests(rl);
  }
  return await fn();
}

// 读端点闸门: 主体桶 (steamId) 先判, 再用宽松的 IP 总量桶兜底
async function limitedRead(env, request, fn) {
  const ip = clientIp(request);
  const subject = rateSubject(request);
  const rl = await enforceReadRateLimit(env, ip, new URL(request.url).pathname, subject);
  if (!rl.ok) {
    console.warn(`[ratelimit] 读端点超限 path=${new URL(request.url).pathname} subject=${subject} source=${rl.source}`);
    return tooManyRequests(rl);
  }
  return await fn();
}

function tooManyRequests(rl) {
  return jsonResp(
    {
      ok: false,
      error: "Too Many Requests",
      retryAfterSec: rl.retryAfterSec,
    },
    429,
    { "Retry-After": String(rl.retryAfterSec) },
  );
}
