using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // 战报原因/防刷/异常字段 -> 玩家可读文案 (结算弹窗与历史回看共用同一套口径)
    public static class ReportReasonText
    {
        public static bool IsZh { get { return CsrLoc.Current == CsrLanguage.ZhCn; } }

        // 完赛/胜负原因代码 -> 结合本机视角的描述 (summit / loser_died / loser_forfeit / loser_left / loser_dc / void)
        public static string DescribeEndReason(string endReason, bool isVoid, bool iWon, bool selfSummited)
        {
            string r = (endReason ?? "").Trim().ToLowerInvariant();
            if (isVoid || r == "void") return CsrLoc.T("report.end.void");
            switch (r)
            {
                case "summit":
                    return selfSummited ? CsrLoc.T("report.end.summit_self") : CsrLoc.T("report.end.summit_opp");
                case "loser_died":
                    return iWon ? CsrLoc.T("report.end.died_win") : CsrLoc.T("report.end.died_loss");
                case "loser_forfeit":
                    return iWon ? CsrLoc.T("report.end.forfeit_win") : CsrLoc.T("report.end.forfeit_loss");
                case "loser_timeout":
                    return iWon ? CsrLoc.T("report.end.timeout_win") : CsrLoc.T("report.end.timeout_loss");
                case "loser_left":
                    return iWon ? CsrLoc.T("report.end.left_win") : CsrLoc.T("report.end.left_loss");
                case "loser_dc":
                    return iWon ? CsrLoc.T("report.end.dc_win") : CsrLoc.T("report.end.dc_loss");
                default:
                    return CsrLoc.T("report.end.unknown");
            }
        }

        // 作废原因: 支持 verify_method 原文 (client_void:xxx / integrity_blocked:xxx)、内部码以及旧归档的中文长句
        public static string DescribeVoidReason(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return CsrLoc.T("report.void.unknown");
            string key = raw.Trim();
            bool zh = IsZh;

            // 剥离常见前缀
            string lower = key.ToLowerInvariant();
            if (lower.StartsWith("client_void:", StringComparison.Ordinal))
                return DescribeVoidReason(key.Substring("client_void:".Length));
            if (lower.StartsWith("void:", StringComparison.Ordinal))
                return DescribeVoidReason(key.Substring("void:".Length));
            if (lower.StartsWith("integrity_blocked:", StringComparison.Ordinal))
            {
                string inner = key.Substring("integrity_blocked:".Length);
                return CsrLoc.T("report.void.integrity_prefix") + DescribeVoidReason(inner);
            }
            if (lower.StartsWith("opponent_exploit:", StringComparison.Ordinal))
            {
                string kinds = key.Substring("opponent_exploit:".Length);
                return CsrLoc.T("report.void.opp_exploit_prefix") + IntegrityReasonLabels.DescribeList(kinds, "+", zh);
            }
            if (lower.StartsWith("exploit:", StringComparison.Ordinal) || lower == "exploit")
            {
                return CsrLoc.T("report.void.exploit_prefix")
                    + (lower == "exploit" ? IntegrityReasonLabels.Describe("exploit", zh)
                        : IntegrityReasonLabels.DescribeList(key.Substring("exploit:".Length), "+", zh));
            }

            // 固定内部码 -> 本地化说明
            string mapped = DescribeKnownVoidCode(key);
            if (mapped != null) return mapped;

            // PlayerFacingReason 已收录的码 (含 clock_speedup:ratio=... / duration_impossible:... 等冒号尾参)
            string byPlayer = PlayerFacingReason.Describe(key);
            if (!string.Equals(byPlayer, key, StringComparison.Ordinal)) return byPlayer;

            // 带技术参数的码 (clock_speedup:ratio=..., duration_impossible:123<300) 去掉参数尾巴只显示主原因
            int colonIdx = key.IndexOf(':');
            if (colonIdx > 0)
            {
                string head = key.Substring(0, colonIdx);
                string headMapped = DescribeKnownVoidCode(head);
                if (headMapped == null)
                {
                    string byMap = PlayerFacingReason.Describe(head);
                    headMapped = string.Equals(byMap, head, StringComparison.Ordinal)
                        ? IntegrityReasonLabels.Describe(head, zh) : byMap;
                }
                string tailRaw = key.Substring(colonIdx + 1);
                string tailClean = tailRaw.Replace("ratio=", "").Replace("<", " < ");
                if (tailClean.IndexOf(' ') >= 0 && !tailClean.Contains("ms"))
                {
                    return headMapped + (zh ? "（" : " (") + tailClean.Trim() + (zh ? "）" : ")");
                }
                if (tailClean.IndexOf('=') < 0 && head != "client_void")
                {
                    // 简单后缀码可再翻一层 (如 disconnect_kicked_by_host)
                    return headMapped + (zh ? "：" : ": ") + DescribeVoidReason(head == "disconnect" ? tailRaw : tailRaw);
                }
                return headMapped;
            }

            // 纯 ASCII 短码但暂未登记: 走完整性标签兜底 (未知码 Describe 会原样返回)
            string sanitized = PcsrProtocol.SanitizeVoidReason(key);
            if (sanitized.Length == key.Length && key.IndexOf(' ') < 0)
            {
                return IntegrityReasonLabels.Describe(key, zh);
            }
            // 已是中文/英文显示句: 原样展示
            return key;
        }

        // 从云端 verify_method 提取干净作废码 (用于 VoidCode 归档/去重)
        public static string ExtractVoidCode(string verifyMethod)
        {
            if (string.IsNullOrEmpty(verifyMethod)) return "";
            string v = verifyMethod.Trim();
            if (v.StartsWith("client_void:", StringComparison.OrdinalIgnoreCase)) return v.Substring("client_void:".Length);
            return v;
        }

        private static string DescribeKnownVoidCode(string key)
        {
            string lower = key.ToLowerInvariant();
            switch (lower)
            {
                case "peak_tie": return CsrLoc.T("status.void_peak_tie");
                case "map_mismatch": return CsrLoc.T("status.void_map_mismatch");
                case "ghost_start": return CsrLoc.T("status.void_ghost_start");
                case "draw_vote": return CsrLoc.T("status.void_draw");
                case "reroll_vote": return CsrLoc.T("status.void_reroll_rematch");
                case "opponent_reported_void": return CsrLoc.T("report.void.opponent_reported");
                case "opp_disconnect": return CsrLoc.T("report.void.opp_disconnect");
                case "disconnect":
                case "local_disconnect": return CsrLoc.T("report.void.disconnect");
                case "left_map": return CsrLoc.T("status.void_left_map");
                case "loading_timeout": return CsrLoc.T("report.void.loading_timeout");
                case "photon_disconnect": return CsrLoc.T("report.void.photon_disconnect");
                case "ruleset_mismatch": return CsrLoc.T("report.void.ruleset_mismatch");
                case "custom_rules_blocked": return CsrLoc.T("report.void.custom_rules");
                case "room_hijack": return CsrLoc.T("status.room_hijacked_void");
                case "not_pcsr_room": return CsrLoc.T("report.void.not_pcsr");
                case "boost_fast_ring": return CsrLoc.T("report.void.boost_fast_ring");
                case "boost_volume_cap": return CsrLoc.T("report.void.boost_volume_cap");
                case "unverified_win_void": return CsrLoc.T("report.void.unverified_win");
                case "vps_time_tie": return CsrLoc.T("report.void.vps_time_tie");
                case "client_void":
                case "unknown": return CsrLoc.T("report.void.unknown");
            }
            if (lower.StartsWith("photon_room_hijack:", StringComparison.Ordinal))
                return CsrLoc.T("status.room_hijacked_void");
            if (lower.StartsWith("room_ruleset_mismatch", StringComparison.Ordinal))
                return CsrLoc.T("report.void.ruleset_mismatch");
            if (lower.StartsWith("custom_rules_blocked:", StringComparison.Ordinal))
                return CsrLoc.T("report.void.custom_rules");
            return null;
        }

        // 核验方式展示: 复用 PlayerFacingReason 的中文核验名, 未知时显示原始码
        public static string DescribeVerifyMethod(string verifyMethod)
        {
            if (string.IsNullOrWhiteSpace(verifyMethod)) return "";
            string v = verifyMethod.Trim();
            bool flagged = v.EndsWith(":flagged_integrity", StringComparison.OrdinalIgnoreCase);
            if (flagged) v = v.Substring(0, v.Length - ":flagged_integrity".Length);
            string head = v;
            int colon = v.IndexOf(':');
            if (colon > 0) head = v.Substring(0, colon);
            string label = PlayerFacingReason.Describe(head);
            if (string.Equals(label, head, StringComparison.Ordinal) && colon > 0) label = PlayerFacingReason.Describe(v);
            if (flagged) label += CsrLoc.T("report.verify.flagged_suffix");
            return label;
        }

        // 防刷分 / 计分资格说明行
        public static string BuildScoringLine(CsrPostMatchData d)
        {
            if (d == null) return "";
            List<string> parts = new List<string>();
            if (!d.IsRatedMatch)
            {
                parts.Add(CsrLoc.T("report.scoring.unrated_room"));
            }
            else if (!d.IsVoid)
            {
                if (d.AntiBoostWeight < 0.999)
                {
                    parts.Add(CsrLoc.T("report.scoring.weight", d.AntiBoostWeight.ToString("F2")));
                }
                if (!string.IsNullOrEmpty(d.AntiBoostNote)) parts.Add(CsrLoc.LocalizeStored(d.AntiBoostNote));
                if (d.IsPlacement) parts.Add(CsrLoc.T("report.scoring.placement"));
            }
            if (d.ModeMultiplier > 0)
            {
                parts.Add(CsrLoc.T("report.scoring.mult", d.ModeMultiplier.ToString("F2")));
            }
            if (d.OpponentElo > 0)
            {
                parts.Add(CsrLoc.T("report.scoring.opp_elo", d.OpponentElo));
            }
            return parts.Count > 0 ? string.Join("   |   ", parts.ToArray()) : "";
        }

        // 宝石分布文本: 起始宝石 + 四群系循环名称
        public static string DescribeGemDistribution(int seedType)
        {
            if (seedType < 0 || seedType >= SeedTypePredictor.Count) return CsrLoc.T("report.gem.unknown");
            return SeedTypePredictor.Name(seedType) + CsrLoc.T("report.gem.start_suffix");
        }

        // 异常/完整性摘要: 汇总本地硬证据、哨兵可疑项、软观察项与云端对手记录; 无记录时返回空串由调用方决定占位文案
        public static string BuildIntegritySummary(CsrPostMatchData d)
        {
            if (d == null) return "";
            bool zh = IsZh;
            List<string> lines = new List<string>();

            MatchIntegritySummary local = d.Integrity;
            if (local != null)
            {
                List<string> tags = new List<string>();
                if (!string.IsNullOrEmpty(local.Reason)) AddTags(tags, local.Reason);
                if (local.ExploitKinds != null)
                {
                    for (int i = 0; i < local.ExploitKinds.Length; i++)
                    {
                        if (!string.IsNullOrEmpty(local.ExploitKinds[i]) && !tags.Contains(local.ExploitKinds[i]))
                            tags.Add(local.ExploitKinds[i]);
                    }
                }
                if (tags.Count > 0)
                {
                    lines.Add(CsrLoc.T("report.integrity.self_flags") + " " + DescribeTags(tags, zh));
                }
                if (local.ForeignItemSamples != null && local.ForeignItemSamples.Length > 0)
                {
                    lines.Add(CsrLoc.T("report.integrity.foreign_items") + " " + JoinSamples(local.ForeignItemSamples, 3));
                }
                if (local.ConsoleSamples != null && local.ConsoleSamples.Length > 0)
                {
                    lines.Add(CsrLoc.T("report.integrity.console_samples") + " " + JoinSamples(local.ConsoleSamples, 4));
                }
            }
            if (d.SoftExploitKinds != null && d.SoftExploitKinds.Length > 0)
            {
                lines.Add(CsrLoc.T("report.integrity.soft_flags") + " "
                    + IntegrityReasonLabels.DescribeList(string.Join(",", d.SoftExploitKinds), ",", zh));
            }

            if (d.CloudIntegrity != null)
            {
                for (int i = 0; i < d.CloudIntegrity.Count; i++)
                {
                    CloudIntegrityEntry rec = d.CloudIntegrity[i];
                    if (rec == null) continue;
                    // 本地已有完整摘要时跳过本机重复记录; 无本地摘要时也要展示云端本机记录
                    if (rec.IsSelf && local != null) continue;
                    if (!rec.Suspicious && string.IsNullOrEmpty(rec.ExploitKinds) && !rec.Blocking) continue;
                    List<string> tags = new List<string>();
                    AddTags(tags, rec.Reason);
                    if (!string.IsNullOrEmpty(rec.ExploitKinds)) AddTags(tags, rec.ExploitKinds.Replace('+', ','));
                    string who = rec.IsSelf ? CsrLoc.T("report.integrity.self_flags") : CsrLoc.T("report.integrity.opp_flags");
                    string body = tags.Count > 0 ? DescribeTags(tags, zh) : CsrLoc.T("report.integrity.suspicious_only");
                    lines.Add(who + " " + body);
                    if (!string.IsNullOrEmpty(rec.ConsoleSamples))
                    {
                        string[] samples = rec.ConsoleSamples.Split(new string[] { " | " }, StringSplitOptions.RemoveEmptyEntries);
                        lines.Add(CsrLoc.T("report.integrity.console_samples") + " " + JoinSamples(samples, 4));
                    }
                }
            }

            return lines.Count > 0 ? string.Join("\n", lines.ToArray()) : "";
        }

        private static void AddTags(List<string> target, string csv)
        {
            if (string.IsNullOrEmpty(csv)) return;
            string[] parts = csv.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i].Trim();
                if (p.Length == 0) continue;
                if (p == "exploit") continue; // exploit 泛标签由具体 exploitKinds 替代展示
                if (!target.Contains(p)) target.Add(p);
            }
        }

        private static string DescribeTags(List<string> tags, bool zh)
        {
            List<string> labels = new List<string>();
            for (int i = 0; i < tags.Count; i++)
            {
                string t = tags[i];
                string label = t.StartsWith("exploit:", StringComparison.OrdinalIgnoreCase)
                    ? IntegrityReasonLabels.DescribeList(t.Substring(8), "+", zh)
                    : IntegrityReasonLabels.Describe(t, zh);
                if (!labels.Contains(label)) labels.Add(label);
            }
            return string.Join(zh ? "、" : ", ", labels.ToArray());
        }

        private static string JoinSamples(string[] samples, int maxCount)
        {
            List<string> list = new List<string>();
            for (int i = 0; i < samples.Length && list.Count < maxCount; i++)
            {
                string s = samples[i];
                if (string.IsNullOrEmpty(s)) continue;
                if (s.StartsWith("peer:", StringComparison.Ordinal)) s = s.Substring(5) + (IsZh ? "(旁观)" : " (peer)");
                list.Add(s);
            }
            string more = samples.Length > maxCount ? " +" + (samples.Length - maxCount) : "";
            return string.Join(", ", list.ToArray()) + more;
        }

        // 作废原因专用行 (非作废返回空串)
        public static string ResolveVoidLine(CsrPostMatchData d)
        {
            if (d == null || !d.IsVoid) return "";
            string reason;
            if (!string.IsNullOrEmpty(d.VoidCode) && d.VoidCode != "void" && d.VoidCode != "client_void")
                reason = DescribeVoidReason(d.VoidCode);
            else if (!string.IsNullOrEmpty(d.VerifyMethod))
                reason = DescribeVoidReason(d.VerifyMethod);
            else
                reason = DescribeVoidReason(d.LocalDetail);
            // 只拼接能被词典重译成当前语言的补充句, 避免归档里的中文旧句混进英文战报(或反之)
            string rawExtra = d.LocalDetail ?? "";
            string extra = CsrLoc.LocalizeStored(rawExtra);
            if (!string.IsNullOrEmpty(extra) && !string.Equals(extra, rawExtra, StringComparison.Ordinal)
                && extra != reason && reason.IndexOf(extra, StringComparison.Ordinal) < 0)
            {
                reason += "  |  " + extra;
            }
            return reason;
        }

        // 完赛/结束原因行 (非作废使用)
        public static string ResolveEndReasonLine(CsrPostMatchData d)
        {
            if (d == null || d.IsVoid) return "";
            string main = DescribeEndReason(d.EndReason, false, d.IWon, d.SelfSummited);
            string rawDetail = d.LocalDetail ?? "";
            string detail = CsrLoc.LocalizeStored(rawDetail);
            if (!string.IsNullOrEmpty(detail) && !string.Equals(detail, rawDetail, StringComparison.Ordinal)
                && main.IndexOf(detail, StringComparison.Ordinal) < 0)
            {
                return main + "  (" + detail + ")";
            }
            return main;
        }

        public static string ResolveReportReason(CsrPostMatchData d)
        {
            if (d == null) return "";
            return d.IsVoid ? ResolveVoidLine(d) : ResolveEndReasonLine(d);
        }
    }
}
