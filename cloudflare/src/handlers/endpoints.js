// 云端接入点下发: 让"换中转节点"不需要发新版模组
//
// 字段说明:
//   relays   - 自动模式的优先通道列表 (新客户端读这个)
//   primary  - 主用地址 (兼容旧客户端)
//   fallback - 备用地址 (兼容旧客户端)
import { jsonResp } from "../lib/http.js";

// 官方优先中转 + Cloudflare 官方直连
// 旧版自建隧道不在自动链内, 仅由客户端高级选项手动指定
const RELAYS = ["https://pcsr.dbjd.cafenya.top"];
const PRIMARY = "https://pcsr.dbjd.cafenya.top";
const FALLBACK = "https://peakcsr-ladder.3405689090.workers.dev";

export function handleEndpoints() {
  return jsonResp(
    {
      ok: true,
      version: 2,
      relays: RELAYS,
      primary: PRIMARY,
      fallback: FALLBACK,
      note: "模组官方优先中转，国内可直连。",
      checkedAt: Date.now(),
    },
    200,
    { "Cache-Control": "public, max-age=300" },
  );
}
