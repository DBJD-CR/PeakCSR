using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // 内部 reason 码 -> 玩家可读文案 (中英双语)
    public static class PlayerFacingReason
    {
        private static readonly Dictionary<string, string> Zh =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // 断线观察窗
                { "opponent left without live evidence", "对手已离开且本机从未连上实时通道" },
                { "opponent dnf without live evidence", "对手未完赛但缺少实时证据" },
                { "local connection lost", "本机连接中断" },
                { "opponent heartbeat stale", "对手心跳长时间停滞" },
                { "reroll aborted, opponent left old room", "换图中断，对手已离开原房间" },
                { "race disappeared", "对局房间已消失" },
                { "opponent absent + local run still ticking", "对手缺席，本机仍在上报" },
                { "peak not delivered", "登顶宣告未能送达对手" },
                { "kicked_by_host", "被房主移出房间" },
                { "kicked_by_host_ban", "被房主拉黑" },
                { "disconnect_kicked_by_host", "被房主踢出对局" },
                { "disconnect_kicked_by_host_ban", "被房主拉黑移出" },
                { "disconnect_local connection lost", "本机连接中断" },
                { "disconnect_opponent heartbeat stale", "对手心跳长时间停滞" },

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
                { "reporter_self_loss", "败方自证结算" },
                { "pcsr_vps_cross_check", "PCSR 服务器交叉核验" },
                { "vps_finish_time_cross_check", "服务器完赛用时核验" },
                { "vps_opponent_forfeit", "对手投降/阵亡核验" },
                { "opponent_removed", "对手退出房间" },
                { "opponent_absent", "对手掉线离场" },
                { "vanilla_raceservice_cross_check", "服务端交叉核验" },
                { "admin_restored", "管理员恢复" },

                // 作废原因
                { "force_win", "强制胜利指令命中" },
                { "client_void", "客户端判定作废" },
                { "integrity_blocked", "完整性校验拦截" },
                { "flagged_integrity", "完整性异常标记" },
                { "not_pcsr_room", "非 PCSR 计分排位房" },
                { "custom_rules_blocked", "房间自定义规则非原版" },
                { "duration_impossible", "完赛用时低于物理下限" },
                { "boost_fast_ring", "防刷分：高频互刷且低进度速败，本局作废" },
                { "boost_volume_cap", "防刷分：与同一对手交手过于频繁，本局作废" },
                { "clock_speedup", "检测到游戏时钟流速异常加速，本局作废" },
                { "wallclock_too_fast", "真实完赛墙钟时间低于物理下限，本局作废" },
                { "exploit_win", "胜者触发漏洞利用，本局作废" },
                { "unverified_win_void", "胜负未通过服务器核验或双端共识，本局作废" },
                { "vps_time_tie", "双方完赛用时过于接近，按平局作废" },
                { "opponent_reported_void", "对手申报本局作废" },
                { "ruleset_mismatch", "双方上报的赛制/难度/玩法参数不一致" },
                { "room_ruleset_mismatch", "上报的赛制参数与房间配置不一致" },
                { "unknown", "原因未记录" }
            };

        private static readonly Dictionary<string, string> En =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "opponent left without live evidence", "Opponent left with no live channel evidence" },
                { "opponent dnf without live evidence", "Opponent DNF without live evidence" },
                { "local connection lost", "Local connection lost" },
                { "opponent heartbeat stale", "Opponent heartbeat went stale" },
                { "reroll aborted, opponent left old room", "Reroll aborted: opponent left old room" },
                { "race disappeared", "Race room disappeared" },
                { "opponent absent + local run still ticking", "Opponent absent while local run is ticking" },
                { "peak not delivered", "Summit announcement not delivered to opponent" },
                { "kicked_by_host", "Kicked by host" },
                { "kicked_by_host_ban", "Banned by host" },
                { "disconnect_kicked_by_host", "Kicked by host" },
                { "disconnect_kicked_by_host_ban", "Banned by host" },
                { "disconnect_local connection lost", "Local connection lost" },
                { "disconnect_opponent heartbeat stale", "Opponent heartbeat stale" },
                { "timeout", "Request timed out" },
                { "cloud_unreachable", "Cloud unreachable" },
                { "parse_failed", "Failed to parse response" },
                { "no_callback", "No callback received" },
                { "report_failed", "Report upload failed" },
                { "implausible_elo", "Implausible cloud rating" },
                { "cloud", "Cloud settlement" },
                { "dual_client_consensus", "Dual-client consensus" },
                { "reporter_self_loss", "Self-reported loss" },
                { "pcsr_vps_cross_check", "PCSR server cross-check" },
                { "vps_finish_time_cross_check", "Server finish-time check" },
                { "vps_opponent_forfeit", "Opponent forfeit verified" },
                { "opponent_removed", "Opponent left room" },
                { "opponent_absent", "Opponent disconnected" },
                { "vanilla_raceservice_cross_check", "Server cross-check" },
                { "admin_restored", "Admin restored" },
                { "force_win", "Force-win flag detected" },
                { "client_void", "Client reported void" },
                { "integrity_blocked", "Blocked by integrity check" },
                { "flagged_integrity", "Integrity anomaly flagged" },
                { "not_pcsr_room", "Not a rated PCSR room" },
                { "custom_rules_blocked", "Non-vanilla custom rules" },
                { "duration_impossible", "Finish time below physical limit" },
                { "boost_fast_ring", "Anti-boost: fast-loss ring detected, match voided" },
                { "boost_volume_cap", "Anti-boost: excessive rematches, match voided" },
                { "clock_speedup", "Clock speedup detected, match voided" },
                { "wallclock_too_fast", "Wall-clock finish below physical limit, match voided" },
                { "exploit_win", "Winner triggered an exploit, match voided" },
                { "unverified_win_void", "Win not verified by server or consensus, match voided" },
                { "vps_time_tie", "Summit times tied within resolution, match voided" },
                { "opponent_reported_void", "Opponent reported match void" },
                { "ruleset_mismatch", "Ruleset parameters mismatch" },
                { "room_ruleset_mismatch", "Ruleset mismatch with room settings" },
                { "unknown", "Reason not recorded" }
            };

        private static Dictionary<string, string> CurrentMap { get { return CsrLoc.Current == CsrLanguage.ZhCn ? Zh : En; } }

        public static string Describe(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";

            Dictionary<string, string> map = CurrentMap;
            string mapped;
            if (map.TryGetValue(raw, out mapped)) return mapped;
            if (Zh.TryGetValue(raw, out mapped) && CsrLoc.Current == CsrLanguage.ZhCn) return mapped;

            int colon = raw.IndexOf(':');
            if (colon > 0)
            {
                string head = raw.Substring(0, colon);
                string tail = raw.Substring(colon + 1);
                string headLabel;
                if (map.TryGetValue(head, out headLabel))
                {
                    string tailLabel;
                    string translatedTail = Describe(tail);
                    if (string.Equals(translatedTail, tail, StringComparison.Ordinal))
                    {
                        tailLabel = IntegrityReasonLabels.Describe(tail, CsrLoc.Current == CsrLanguage.ZhCn);
                    }
                    else tailLabel = translatedTail;
                    return string.IsNullOrEmpty(tailLabel) ? headLabel : headLabel + (CsrLoc.Current == CsrLanguage.ZhCn ? "：" : ": ") + tailLabel;
                }
            }
            return raw;
        }
    }
}
