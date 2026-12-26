// 模组版本公告: 告诉客户端"最新版是哪个"

import { jsonResp } from "../lib/http.js";
import manifest from "../../../manifest.json";
import { PROTOCOL_VERSION } from "../lib/protocol.js";

export function handleVersion() {
  return jsonResp(
    {
      ok: true,
      // 当前发布的最新版本
      latest: String(manifest.version_number || ""),
      // 允许联机的最低版本
      // 测试期强制"双端版本完全相等"才开赛 (见 PcsrVersionGate.Evaluate),
      // 所以这里必须与 latest 相等。将来若放开小版本差异联机, 两者才会分离
      minSupported: String(manifest.version_number || ""),
      // 协议版本: 与客户端 PcsrProtocol.CurrentProtocolVersion 对应
      protocolVersion: PROTOCOL_VERSION,
      // 更新指引 (优先指向门户下载页, 没有配置时回落到仓库地址)
      websiteUrl: "https://pcsr.dbjd.cafenya.top/#/download",
      checkedAt: Date.now(),
    },
    200,
    { "Cache-Control": "public, max-age=300" },
  );
}
