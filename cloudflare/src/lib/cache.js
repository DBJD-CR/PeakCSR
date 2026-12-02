// 公开只读端点的边缘缓存 (Cache API)
//
// Worker 响应默认不进 Cloudflare 边缘缓存, 显式 put 到 caches.default
// 这里只给"可容忍几十秒陈旧"的聚合端点用
//
// 刻意不缓存的端点:
//   /api/profile  客户端靠它收敛权威分, 陈旧会直接显示错分
//   /api/history  结算后立刻要看到新那一局
//   /api/pbs      同理, 新 PB 要马上可见
//   /api/search   查询串无限, 缓存键会失控膨胀

export async function serveWithEdgeCache(request, ctx, ttlSeconds, buildResponse) {
  let cache = null;
  try {
    cache = caches.default;
  } catch (e) {
    cache = null;
  }

  const key = cacheKey(request);

  if (cache) {
    try {
      const hit = await cache.match(key);
      if (hit) return tag(hit, "HIT");
    } catch (e) {
      // 命中查询失败按未命中处理, 不影响本次响应
    }
  }

  const resp = await buildResponse();
  if (!resp || resp.status !== 200) return resp;

  if (cache) {
    try {
      const forCache = resp.clone();
      forCache.headers.set("Cache-Control", "public, max-age=" + ttlSeconds);
      const put = cache.put(key, forCache);
      if (ctx && typeof ctx.waitUntil === "function") ctx.waitUntil(put);
      else await put;
    } catch (e) {
      // 写缓存失败绝不影响响应本身
    }
  }

  return tag(resp, "MISS");
}

// 缓存键归一: 查询参数排序后再拼, 让 ?a=1&b=2 与 ?b=2&a=1 命中同一个键,
// 避免同一份数据被多条不同排序的 URL 重复缓存
function cacheKey(request) {
  const url = new URL(request.url);
  const params = Array.from(url.searchParams.entries()).sort(function (a, b) {
    if (a[0] === b[0]) return a[1] < b[1] ? -1 : a[1] > b[1] ? 1 : 0;
    return a[0] < b[0] ? -1 : 1;
  });
  const qs = params
    .map(function (p) {
      return encodeURIComponent(p[0]) + "=" + encodeURIComponent(p[1]);
    })
    .join("&");
  return new Request(url.origin + url.pathname + (qs ? "?" + qs : ""), {
    method: "GET",
  });
}

// 重建一个带标记头的响应; 传入的 resp.body 必须尚未被读取
function tag(resp, value) {
  const out = new Response(resp.body, resp);
  out.headers.set("X-Pcsr-Cache", value);
  return out;
}
