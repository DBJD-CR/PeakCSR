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
                { "disconnect_disconnect_localconnectionlost", "本机网络连接中断" },
                { "disconnect_localconnectionlost", "本机网络连接中断" },
                { "localconnectionlost", "本机网络连接中断" },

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
                { "unrated_pcsr_room", "非计分排位房间" },
                { "custom_rules_blocked", "房间自定义规则非原版" },
                { "duration_impossible", "完赛用时低于物理下限" },
                { "boost_fast_ring", "防刷分：高频互刷且低进度速败，本局作废" },
                { "boost_volume_cap", "防刷分：与同一对手交手过于频繁，本局作废" },
                { "clock_speedup", "检测到游戏时钟流速异常加速，本局作废" },
                { "wallclock_too_fast", "真实完赛墙钟时间低于物理下限，本局作废" },
                { "exploit", "本机存在漏洞利用记录，本局作废" },
                { "exploit_win", "胜者触发漏洞利用，本局作废" },
                { "opponent_exploit", "对手触发漏洞利用，本局作废" },
                { "unverified_win_void", "胜负未通过服务器核验或双端共识，本局作废" },
                { "vps_time_tie", "双方完赛用时过于接近，按平局作废" },
                { "opponent_reported_void", "对手申报本局作废" },
                { "ruleset_mismatch", "双方上报的赛制/难度/玩法参数不一致" },
                { "room_ruleset_mismatch", "上报的赛制参数与房间配置不一致" },
                { "peak_tie", "双方几乎同时登顶，无法分辨先后，本局作废不计分" },
                { "map_mismatch", "双方加载的地图不一致，本局无法比较成绩" },
                { "ghost_start", "对手从未真正进入对局（幽灵开赛），本局作废" },
                { "draw_vote", "双方约定平局，本局作废不计分" },
                { "reroll_vote", "双方约定换图重开，本局作废不计分" },
                { "opp_disconnect", "对手连接中断，无法确认结果" },
                { "local_disconnect", "本机连接中断，无法确认结果" },
                { "disconnect", "连接中断，无法确认对局结果" },
                { "left_map", "已离开对局地图，本局无法继续" },
                { "loading_timeout", "地图加载超时，未能进入对局场景" },
                { "photon_disconnect", "Photon 连接断开，本局无法续接" },
                { "room_hijack", "检测到对局房间被第三方占用，本局已作废" },
                { "photon_room_hijack", "对局房间所有权异常（被劫持），本局作废" },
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
                { "disconnect_disconnect_localconnectionlost", "Local network disconnected" },
                { "disconnect_localconnectionlost", "Local network disconnected" },
                { "localconnectionlost", "Local network disconnected" },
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
                { "unrated_pcsr_room", "Unrated room" },
                { "custom_rules_blocked", "Non-vanilla custom rules" },
                { "duration_impossible", "Finish time below physical limit" },
                { "boost_fast_ring", "Anti-boost: fast-loss ring detected, match voided" },
                { "boost_volume_cap", "Anti-boost: excessive rematches, match voided" },
                { "clock_speedup", "Clock speedup detected, match voided" },
                { "wallclock_too_fast", "Wall-clock finish below physical limit, match voided" },
                { "exploit", "Exploit detected on this client, match voided" },
                { "exploit_win", "Winner triggered an exploit, match voided" },
                { "opponent_exploit", "Opponent triggered an exploit, match voided" },
                { "unverified_win_void", "Win not verified by server or consensus, match voided" },
                { "vps_time_tie", "Summit times tied within resolution, match voided" },
                { "opponent_reported_void", "Opponent reported match void" },
                { "ruleset_mismatch", "Ruleset parameters mismatch" },
                { "room_ruleset_mismatch", "Ruleset mismatch with room settings" },
                { "peak_tie", "Both peaked simultaneously; result tied and voided" },
                { "map_mismatch", "Map mismatch between clients" },
                { "ghost_start", "Opponent never joined the match (ghost start)" },
                { "draw_vote", "Draw agreed by both players, match voided" },
                { "reroll_vote", "Rematch/map reroll agreed by both players, match voided" },
                { "opp_disconnect", "Opponent disconnected; result unverifiable" },
                { "local_disconnect", "Local connection lost; result unverifiable" },
                { "disconnect", "Connection lost; result unverifiable" },
                { "left_map", "Left the match map; match cannot continue" },
                { "loading_timeout", "Map loading timed out" },
                { "photon_disconnect", "Photon connection lost; match cannot continue" },
                { "room_hijack", "Room hijacked by a third party, match voided" },
                { "photon_room_hijack", "Room ownership hijack detected, match voided" },
                { "unknown", "Reason not recorded" }
            };

        private static Dictionary<string, string> CurrentMap { get { return CsrLoc.Current == CsrLanguage.ZhCn ? Zh : En; } }

        public static string Describe(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string key = raw.Trim();

            string mapped;
            if (TryLookup(key, out mapped)) return mapped;

            bool zh = CsrLoc.Current == CsrLanguage.ZhCn;

            // VOID 协议只允许 ASCII 短码 (SanitizeVoidReason 会剥掉空格), 还原成可读文本再查一次
            string spaced = RestoreSanitizedKey(key);
            if (!string.Equals(spaced, key, StringComparison.Ordinal) && TryLookup(spaced, out mapped))
                return mapped;

            // 断线作废码形如 disconnect_<原因>, 原因里可能有空格/下划线/去空格变体
            if (key.StartsWith("disconnect_", StringComparison.OrdinalIgnoreCase))
            {
                string sub = key.Substring("disconnect_".Length);
                string subLabel = Describe(sub);
                if (string.IsNullOrEmpty(subLabel) || string.Equals(subLabel, sub, StringComparison.Ordinal))
                {
                    string subSpaced = RestoreSanitizedKey(sub);
                    if (!string.Equals(subSpaced, sub, StringComparison.Ordinal)) subLabel = Describe(subSpaced);
                }
                if (!string.IsNullOrEmpty(subLabel) && !string.Equals(subLabel, sub, StringComparison.Ordinal))
                    return subLabel;

                string disconnectLabel;
                if (TryLookup("disconnect", out disconnectLabel)) return disconnectLabel;
            }

            int colon = key.IndexOf(':');
            if (colon > 0)
            {
                string head = key.Substring(0, colon);
                string tail = key.Substring(colon + 1);
                string headLabel;
                if (TryLookup(head, out headLabel))
                {
                    if (string.Equals(head, "exploit_win", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(head, "opponent_exploit", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(head, "exploit", StringComparison.OrdinalIgnoreCase))
                    {
                        return headLabel + (zh ? "（" : " (") + IntegrityReasonLabels.DescribeList(tail, "+", zh) + (zh ? "）" : ")");
                    }

                    // 带技术参数的码 (clock_speedup:ratio=1.25 / wallclock_too_fast:80000<300000) 只附干净数值
                    string tailLabel;
                    if (LooksLikeTechnicalParam(tail))
                    {
                        tailLabel = tail.Replace("ratio=", zh ? "倍率 " : "ratio ").Replace("<", " < ").Trim();
                    }
                    else
                    {
                        string translatedTail = Describe(tail);
                        if (!string.Equals(translatedTail, tail, StringComparison.Ordinal))
                            tailLabel = translatedTail;
                        else
                        {
                            string integrityTail = IntegrityReasonLabels.Describe(tail, zh);
                            tailLabel = string.Equals(integrityTail, tail, StringComparison.Ordinal)
                                ? "" : integrityTail;
                        }
                    }
                    if (string.IsNullOrEmpty(tailLabel)) return headLabel;
                    return headLabel + (zh ? "（" : " (") + tailLabel + (zh ? "）" : ")");
                }
            }
            return raw;
        }

        private static bool TryLookup(string key, out string mapped)
        {
            Dictionary<string, string> map = CurrentMap;
            if (map.TryGetValue(key, out mapped)) return true;
            // 兼容把空格写成下划线的历史/外部写法
            if (key.IndexOf('_') >= 0)
            {
                string withSpaces = key.Replace('_', ' ');
                if (map.TryGetValue(withSpaces, out mapped)) return true;
            }
            return false;
        }

        private static string RestoreSanitizedKey(string key)
        {
            string compact = CompactLookupKey(key);
            foreach (KeyValuePair<string, string> kv in CurrentMap)
            {
                if (CompactLookupKey(kv.Key) == compact) return kv.Key;
            }
            return key;
        }

        private static string CompactLookupKey(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            char[] buf = new char[s.Length];
            int n = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = char.ToLowerInvariant(s[i]);
                if (c != ' ' && c != '_') buf[n++] = c;
            }
            return new string(buf, 0, n);
        }

        private static bool LooksLikeTechnicalParam(string tail)
        {
            if (string.IsNullOrEmpty(tail)) return false;
            if (tail.StartsWith("ratio=", StringComparison.OrdinalIgnoreCase)) return true;
            for (int i = 0; i < tail.Length; i++)
            {
                char c = tail[i];
                if (!char.IsDigit(c) && c != '.' && c != '<' && c != '>' && c != '=' && c != '-' && c != 'm' && c != 's')
                    return false;
            }
            return true;
        }
    }
}
