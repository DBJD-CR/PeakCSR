const PRODUCTION_HOST = "pcsr.dbjd.cafenya.top";
const REMOTE_API = `https://${PRODUCTION_HOST}/api`;
const API_BASE = location.hostname === PRODUCTION_HOST ? "/api" : REMOTE_API;
const TIMEOUT_MS = 12000;

export class ApiError extends Error {
  constructor(message, status = 0) {
    super(message);
    this.name = "ApiError";
    this.status = status;
  }
}

export async function api(path) {
  if (!path.startsWith("/")) throw new ApiError("接口路径无效");
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), TIMEOUT_MS);
  try {
    const response = await fetch(API_BASE + path, {
      headers: { Accept: "application/json" },
      signal: controller.signal,
      cache: "no-store"
    });
    if (!response.ok) throw new ApiError(`云端返回 ${response.status}`, response.status);
    const data = await response.json();
    if (!data || data.ok === false) throw new ApiError(data?.error || "云端暂时无法返回数据");
    return data;
  } catch (error) {
    if (error.name === "AbortError") throw new ApiError("连接云端超时，请检查网络后重试");
    if (error instanceof ApiError) throw error;
    throw new ApiError("暂时无法连接天梯云端，请稍后重试");
  } finally {
    clearTimeout(timer);
  }
}
