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
import { ensureSchema } from "./db/migrate.js";
import { handleLeaderboard } from "./handlers/leaderboard.js";
import { handleProfile, handleProfileUpdate } from "./handlers/profile.js";
import { handleHistory } from "./handlers/history.js";
import { handleMatchReport } from "./handlers/report.js";
import { handleReportDetail } from "./handlers/reportdetail.js";
import { handlePbsGet, handlePbsPost } from "./handlers/pbs.js";
import { handlePbBoard } from "./handlers/pbboard.js";
import { handleAdmin } from "./handlers/admin.js";
import { handleRecentMatches } from "./handlers/recent.js";
import { handleStats } from "./handlers/stats.js";
import { handleSearch } from "./handlers/search.js";
import { handleVersion } from "./handlers/version.js";
import { handleEndpoints } from "./handlers/endpoints.js";
import { handleBehaviorEvent, handleBanStatus } from "./handlers/behavior.js";
import { handleInboxGet } from "./handlers/inbox.js";
import { handlePresenceProxy } from "./handlers/presence.js";

// 边缘缓存 TTL (秒): 只给"陈旧几十秒无所谓"的聚合/公开端点用
// history / pbs / search 刻意不走边缘缓存 (见 lib/cache.js 说明); profile 仅走 3s 极短缓存吸收突发重复查询
const EDGE_TTL = {
  stats: 30,
  recent: 30,
  version: 60,
  endpoints: 60,
  leaderboard: 20,
  pbsboard: 15,
  reportdetail: 15,
  // 极短 3s 边缘缓存: 仅吸收并发重复点查 (如 VPS 档案缓存刷新/连点), 不影响权威分秒级收敛
  profile: 3,
};

// 写端点的请求体上限: 超大 body 在进 JSON.parse 之前就拒掉
// report 留 128KB 是因为它带完整性摘要 + 最多 16 段分段, 正常只有几 KB
const BODY_LIMIT = {
  profile: 8 * 1024,
  pbs: 64 * 1024,
  report: 128 * 1024,
  admin: 32 * 1024,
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
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(
            request,
            ctx,
            EDGE_TTL.leaderboard,
            function () {
              return withDb(env, function () {
                return handleLeaderboard(url, env);
              });
            },
            ["limit", "offset"],
          );
        });
      }
      if (url.pathname === "/api/matches/recent" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(
            request,
            ctx,
            EDGE_TTL.recent,
            function () {
              return withDb(env, function () {
                return handleRecentMatches(url, env);
              });
            },
            ["limit"],
          );
        });
      }
      if (url.pathname === "/api/stats" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(
            request,
            ctx,
            EDGE_TTL.stats,
            function () {
              return withDb(env, function () {
                return handleStats(env);
              });
            },
            [],
          );
        });
      }
      if (url.pathname === "/api/version" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(
            request,
            ctx,
            EDGE_TTL.version,
            function () {
              return handleVersion();
            },
            [],
          );
        });
      }
      // 接入点下发: 客户端换通道不需要发新版
      if (url.pathname === "/api/endpoints" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(
            request,
            ctx,
            EDGE_TTL.endpoints,
            function () {
              return handleEndpoints();
            },
            [],
          );
        });
      }
      // 搜索查询串无限, 不进边缘缓存以防缓存键膨胀
      if (url.pathname === "/api/search" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return withDb(env, function () {
            return handleSearch(url, env);
          });
        });
      }
      // profile / history / reportdetail / pbs 都带 steamId, 走主体桶把单人连点隔离出去
      // profile 走 3s 极短缓存吸收突发重复点查; history / pbs 不缓存, 确保结算/改档/PB 上传后立即可见
      if (url.pathname === "/api/profile" && request.method === "GET") {
        return await limitedRead(env, request, url.pathname, function () {
          return serveWithEdgeCache(
            request,
            ctx,
            EDGE_TTL.profile,
            function () {
              return withDb(env, function () {
                return handleProfile(url, env);
              });
            },
            ["steamId"],
          );
        });
      }
      if (url.pathname === "/api/history" && request.method === "GET") {
        return await limitedRead(env, request, url.pathname, function () {
          return withDb(env, function () {
            return handleHistory(url, env);
          });
        });
      }
      if (url.pathname === "/api/reportdetail" && request.method === "GET") {
        return await limitedRead(env, request, url.pathname, function () {
          return serveWithEdgeCache(
            request,
            ctx,
            EDGE_TTL.reportdetail,
            function () {
              return withDb(env, function () {
                return handleReportDetail(url, env);
              });
            },
            ["matchKey", "steamId"],
          );
        });
      }
      if (url.pathname === "/api/pbs/board" && request.method === "GET") {
        return await limited(env, request, "read", function () {
          return serveWithEdgeCache(
            request,
            ctx,
            EDGE_TTL.pbsboard,
            function () {
              return withDb(env, function () {
                return handlePbBoard(url, env);
              });
            },
            ["kind", "subKey", "playstyle", "view", "limit", "offset"],
          );
        });
      }
      if (url.pathname === "/api/pbs" && request.method === "GET") {
        return await limitedRead(env, request, url.pathname, function () {
          return withDb(env, function () {
            return handlePbsGet(url, env);
          });
        });
      }
      if (url.pathname === "/api/ban" && request.method === "GET") {
        return await limitedRead(env, request, url.pathname, function () {
          return withDb(env, function () {
            return handleBanStatus(url, env);
          });
        });
      }
      if (url.pathname === "/api/inbox" && request.method === "GET") {
        return await limitedRead(env, request, url.pathname, function () {
          return withDb(env, function () {
            return handleInboxGet(url, env);
          });
        });
      }
      // 在线状态已迁移到 VPS Go 内存聚合: 直连 Worker 时也统一透明代理到 VPS, 不写 D1、不套边缘缓存
      if (
        (url.pathname === "/api/presence" && request.method === "POST") ||
        ((url.pathname === "/api/presence/summary" || url.pathname === "/api/presence/trend") &&
          request.method === "GET")
      ) {
        return await limited(env, request, "read", function () {
          return handlePresenceProxy(request, env);
        });
      }

      // ===== 写端点: 按端点独立限流 + 请求体上限 =====
      if (url.pathname === "/api/profile" && request.method === "POST") {
        return await limited(env, request, "profile", async function () {
          const body = await readJsonBody(request, BODY_LIMIT.profile);
          return await withDb(env, function () {
            return handleProfileUpdate(body, env);
          });
        });
      }
      if (url.pathname === "/api/pbs" && request.method === "POST") {
        return await limited(env, request, "pbs", async function () {
          const body = await readJsonBody(request, BODY_LIMIT.pbs);
          return await withDb(env, function () {
            return handlePbsPost(body, env);
          });
        });
      }
      if (url.pathname === "/api/report" && request.method === "POST") {
        return await limited(env, request, "report", async function () {
          const body = await readJsonBody(request, BODY_LIMIT.report);
          return await withDb(env, function () {
            return handleMatchReport(body, env);
          });
        });
      }
      if (url.pathname === "/api/admin" && request.method === "POST") {
        return await limited(env, request, "admin", async function () {
          const body = await readJsonBody(request, BODY_LIMIT.admin);
          return await withDb(env, function () {
            return handleAdmin(request, body, env);
          });
        });
      }
      if (url.pathname === "/api/behavior" && request.method === "POST") {
        return await limited(env, request, "behavior", async function () {
          const body = await readJsonBody(request, BODY_LIMIT.report);
          return await withDb(env, function () {
            return handleBehaviorEvent(body, env);
          });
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

};

// D1 表结构闸门: 仅在真正需要访问 D1 且当前 isolate 尚未自检时执行自动迁移
async function withDb(env, fn) {
  await ensureSchema(env.DB);
  return await fn();
}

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
async function limitedRead(env, request, pathname, fn) {
  const ip = clientIp(request);
  const subject = rateSubject(request);
  const rl = await enforceReadRateLimit(env, ip, pathname, subject);
  if (!rl.ok) {
    console.warn(`[ratelimit] 读端点超限 path=${pathname} subject=${subject} source=${rl.source}`);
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
