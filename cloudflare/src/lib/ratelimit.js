// 单 IP 限流: Workers 原生限流绑定优先, isolate 内存兜底
//
// 为什么限写端点: 签名盐 SHARED_SALT 在公开仓库里, 任何读过代码的人
// 都能构造出合法签名的 /api/report, 这条路径在业务层无法区分真伪,
// 只能在频率上限制它

const WINDOW_MS = 60 * 1000;

// 每个窗口的请求上限, 数值刻意给宽: 共用一个出口 IP (同宿舍/同家),
// 加上客户端首投阶梯 0/3/10/25 秒共 4 次 + 待补传队列 45 秒一次,
// 单局单人正常能到 5~6 次。留足余量才不会误伤正常玩家
// 真正的攻击是每分钟上千次, 这个阈值照样拦得住
const POLICIES = {
  report: 20,
  profile: 15,
  pbs: 30,
  admin: 5,
  read: 240,
  presence: 60,
};

// bucket -> wrangler.toml 里 [[ratelimits]] 的 name
const BINDINGS = {
  report: "REPORT_LIMITER",
  profile: "PROFILE_LIMITER",
  pbs: "PBS_LIMITER",
  admin: "ADMIN_LIMITER",
};

// 内存上界: 防止大量伪造 IP 把 Map 撑爆
const MAX_KEYS = 5000;

const _buckets = new Map();

function limitFor(bucket) {
  return POLICIES[bucket] || POLICIES.read;
}

// 对外统一入口: 返回 { ok, retryAfterSec, source }
export async function enforceRateLimit(env, bucket, ip) {
  const name = BINDINGS[bucket];
  const binding = name && env ? env[name] : null;

  if (binding && typeof binding.limit === "function") {
    try {
      const res = await binding.limit({ key: ip });
      if (res && res.success === false) {
        return { ok: false, retryAfterSec: 60, source: "binding" };
      }
      return { ok: true, retryAfterSec: 0, source: "binding" };
    } catch (e) {
      // 绑定异常绝不能阻断业务: 记一条日志后回落到内存限流
      console.warn("[ratelimit] 绑定调用失败, 回落到内存限流: " + (e && e.message ? e.message : e));
    }
  }

  return checkRateLimit(bucket, ip);
}

// 内存桶 (isolate 级)
export function checkRateLimit(bucket, ip) {
  const now = Date.now();
  const key = bucket + "|" + ip;

  let b = _buckets.get(key);
  if (!b || now - b.start >= WINDOW_MS) {
    b = { start: now, count: 0 };
    _buckets.set(key, b);
  }
  b.count++;

  if (_buckets.size > MAX_KEYS) evict(now);

  if (b.count > limitFor(bucket)) {
    const remainMs = b.start + WINDOW_MS - now;
    return {
      ok: false,
      retryAfterSec: Math.max(1, Math.ceil(remainMs / 1000)),
      source: "memory",
    };
  }
  return { ok: true, retryAfterSec: 0, source: "memory" };
}

// 先淘汰已过窗口的条目; 还超就按插入顺序丢最老的
function evict(now) {
  for (const entry of _buckets) {
    if (now - entry[1].start >= WINDOW_MS) _buckets.delete(entry[0]);
  }
  while (_buckets.size > MAX_KEYS) {
    const oldest = _buckets.keys().next();
    if (oldest.done) break;
    _buckets.delete(oldest.value);
  }
}
