using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // 内部 reason 码 -> 玩家可见中文
    // 内部码仍按英文写 (方便与日志/云端字段对齐), 但绝不直接拼进玩家可见文案
    public static class PlayerFacingReason
    {
        private static readonly Dictionary<string, string> Map =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // 断线观察窗
                { "opponent left without live evidence", "对手已离开且本机从未连上实时通道" },
                { "opponent dnf without live evidence", "对手未完赛但缺少实时证据" },
                { "local connection lost", "本机连接中断" },
                { "opponent heartbeat stale", "对手心跳长时间停滞" },
                { "reroll aborted, opponent left old room", "换图中断, 对手已离开原房间" },
                { "race disappeared", "对局房间已消失" },
                { "opponent absent + local run still ticking", "对手缺席, 本机仍在上报" },
                { "kicked_by_host", "被房主移出房间" },
                { "kicked_by_host_ban", "被房主拉黑" },

                // 云端状态 detail
                { "timeout", "请求超时" },
                { "cloud_unreachable", "云端不可达" },
                { "parse_failed", "返回数据解析失败" },
                { "no_callback", "请求未返回" },
                { "report_failed", "战报上报失败" },
                { "implausible_elo", "云端权威分不合理" },

                // 结算验证方式
                { "cloud", "云端权威结算" },
                { "dual_client_consensus", "双端共识结算" },
                { "reporter_self_win_unverified", "单方上报结算(未获佐证)" },
                { "reporter_self_loss", "败方自证" },
                { "vanilla_raceservice_cross_check", "原版服务端交叉核验" },
                { "admin_restored", "管理员恢复" },

                // 作废原因
                { "force_win", "强制胜利标记命中" },
                { "client_void", "客户端作废" },
                { "integrity_blocked", "完整性校验拦截" },
                { "flagged_integrity", "完整性标记" },
                { "not_pcsr_room", "非 PCSR 房间" },
                { "custom_rules_blocked", "房间规则被改动" },
                { "duration_impossible", "用时不可能成立" },
                { "unknown", "原因未记录" }
            };

        // 取玩家可见文案; 未登记的码原样返回 (宁可露码, 也不要显示空字符串)
        public static string Describe(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";

            string mapped;
            if (Map.TryGetValue(raw, out mapped)) return mapped;

            // client_void:xxx / <method>:flagged_integrity 这类组合码: 逐段翻译
            int colon = raw.IndexOf(':');
            if (colon > 0)
            {
                string head = raw.Substring(0, colon);
                string tail = raw.Substring(colon + 1);
                string headCn;
                if (Map.TryGetValue(head, out headCn))
                {
                    // 后缀可能是另一条内部码, 也可能已经是人话
                    string tailCn;
                    if (!Map.TryGetValue(tail, out tailCn)) tailCn = tail;
                    return string.IsNullOrEmpty(tailCn) ? headCn : headCn + "：" + tailCn;
                }
            }
            return raw;
        }
    }
}
