using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // 战报数据组装 (从云端历史行 / 分段 DTO 还原 CsrPostMatchData)
    // 纯数据映射, 不涉及 UI
    public static class PostMatchReportBuilder
    {
        // 用云端 history 行的权威 ELO 覆盖战报里的本地乐观值
        public static void ApplyCloudEloVerdict(CsrPostMatchData data, CsrHistoryEntry h)
        {
            if (data == null || h == null) return;
            // 云端没有有效分数时保留归档原值, 不要凭空写成 0
            if (h.EloAfter <= 0) return;
            data.OldElo = h.EloBefore;
            data.NewElo = h.EloAfter;
            data.TotalDelta = h.Delta;
        }

        // 用历史行拼出基础战报 (无分段): 这是"云端也没存分段"时的最终降级
        public static CsrPostMatchData BuildReportFromHistory(CsrHistoryEntry h)
        {
            string endReason = h.EndReason ?? "";
            if (string.IsNullOrEmpty(endReason) && h.Won && h.DurationMs > 0 && h.MyProgress >= 0.999f) endReason = "summit";
            else if (string.IsNullOrEmpty(endReason) && !h.IsVoid)
            {
                // 旧库无 end_reason: 按胜负与登顶用时保守归类到对手未正常完赛 / 登顶两类
                if (h.Won) endReason = "loser_forfeit";
                else if (h.DurationMs > 0 || h.OppProgress >= 0.999f) endReason = "summit";
            }
            string voidCode = h.IsVoid
                ? (!string.IsNullOrEmpty(h.VoidReason) ? h.VoidReason : ReportReasonText.ExtractVoidCode(h.VerifyMethod))
                : "";
            CsrPostMatchData d = new CsrPostMatchData
            {
                IWon = h.Won,
                IsVoid = h.IsVoid,
                Reason = "",
                VoidCode = voidCode,
                VerifyMethod = h.VerifyMethod ?? "",
                EndReason = endReason,
                OpponentName = PcsrDisplayName.Resolve(h.OpponentSteamId, h.OpponentName),
                InviteCode = h.InviteCode,
                LevelIndex = h.LevelIndex,
                BiomeLabel = h.BiomeLabel,
                Seed = h.Seed,
                SeedType = h.SeedType,
                Ascent = h.Ascent,
                Format = (PcsrRuleFormat)h.Format,
                Playstyle = Playstyles.FromInt(h.Playstyle),
                Route = h.Route,
                OpponentElo = h.OpponentEloAfter > 0 ? h.OpponentEloAfter : 1000,
                OldElo = h.EloBefore,
                NewElo = h.EloAfter,
                TotalDelta = h.Delta,
                SelfEnteredNadir = h.MyEnteredNadir,
                OppEnteredNadir = h.OppEnteredNadir,
                // 这里不带本地登顶证明, 仅按进度与用时保守推断
                SelfSummited = h.Won && h.DurationMs > 0 && h.MyProgress >= 0.999f,
                MyTotalMs = h.Won || h.IsVoid ? h.DurationMs : 0L,
                MyProgress = h.MyProgress,
                OppProgress = h.OppProgress,
                CreatedAtMs = h.SettledAtMs,
                IsRatedMatch = h.VerifyMethod != "not_pcsr_room" && h.VerifyMethod != "unrated"
            };
            // 纯历史行没有本地算分明细, ModeMultiplier 不在 history 单列存, 用赛制倍率计算即可
            try { d.ModeMultiplier = EloEngine.GetModeMultiplier(d.Format, d.Ascent, d.Route, d.Playstyle); } catch { }
            d.Reason = ReportReasonText.ResolveReportReason(d);
            return d;
        }

        // 把云端历史行/详情里比本地归档更权威或更全的元数据合并进本地战报
        // (本地命中归档时不应丢云端的作废码、对手异常标记或未知宝石补全)
        public static void MergeCloudMeta(CsrPostMatchData data, CsrHistoryEntry h, CloudLadderClient.ReportDetailPayload detail)
        {
            if (data == null || h == null) return;
            if (data.SeedType < 0 && h.SeedType >= 0) data.SeedType = h.SeedType;
            if (!string.IsNullOrEmpty(h.VerifyMethod)) data.VerifyMethod = h.VerifyMethod;
            if (h.MyEnteredNadir) data.SelfEnteredNadir = true;
            if (h.OppEnteredNadir) data.OppEnteredNadir = true;
            if (h.OpponentEloAfter > 0) data.OpponentElo = h.OpponentEloAfter;
            if (h.IsVoid) data.IsVoid = true;
            // 非作废时补写标准原因; 本地详细描述仍保留在 LocalDetail 里
            if (!h.IsVoid)
            {
                data.Reason = ReportReasonText.ResolveEndReasonLine(data);
            }

            string endReason = !string.IsNullOrEmpty(h.EndReason) ? h.EndReason : (detail != null ? detail.EndReason : "");
            if (!string.IsNullOrEmpty(endReason) && endReason != "void" && string.IsNullOrEmpty(data.EndReason))
            {
                data.EndReason = endReason;
            }
            if (data.IsVoid)
            {
                string vc = !string.IsNullOrEmpty(h.VoidReason) ? h.VoidReason : ReportReasonText.ExtractVoidCode(data.VerifyMethod);
                if (!string.IsNullOrEmpty(vc) && (string.IsNullOrEmpty(data.VoidCode) || data.VoidCode == "client_void"))
                {
                    data.VoidCode = vc;
                }
                // 本地原因是显示句时保留; 若本地原因是英文码或被云端改判为作废则按码重译
                if (string.IsNullOrEmpty(data.Reason) || data.Reason == "client_void")
                {
                    data.Reason = ReportReasonText.ResolveReportReason(data);
                }
            }

            if (detail != null)
            {
                if (data.SeedType < 0 && detail.SeedType >= 0) data.SeedType = detail.SeedType;
                if (!string.IsNullOrEmpty(detail.VerifyMethod)) data.VerifyMethod = detail.VerifyMethod;
                data.CloudIntegrity.Clear();
                if (detail.Integrity != null) data.CloudIntegrity.AddRange(detail.Integrity);
            }
            data.Reason = ReportReasonText.ResolveReportReason(data);
        }

        // 用分段段名回推路线签名覆盖旧战报的群系标签 (3.2.0 地图变体会让旧标签失真)
        public static void ApplyRouteSignatureFromSplits(CsrPostMatchData data)
        {
            if (data == null || data.Splits == null || data.Splits.Count == 0) return;
            List<string> keys = new List<string>(data.Splits.Count);
            for (int i = 0; i < data.Splits.Count; i++)
            {
                CsrSplitRow row = data.Splits[i];
                if (row != null && !string.IsNullOrEmpty(row.Key)) keys.Add(row.Key);
            }
            string sig = PcsrBiomes.SignatureFromKeys(keys);
            if (sig.Length >= 4 && sig.IndexOf('X') < 0) data.BiomeLabel = sig;
        }

        // 把云端分段套到战报上; 段名真值就是群系英文名, 无需额外映射
        public static void ApplyCloudSplits(CsrPostMatchData data, List<CloudSplitDto> mine, List<CloudSplitDto> theirs)
        {
            if (data == null || mine == null) return;
            data.Splits.Clear();

            // 对手单段耗时先按"对手自己的顺序"算好
            long oppPrev = 0L;
            Dictionary<string, long> oppSegByKey = new Dictionary<string, long>(StringComparer.Ordinal);
            if (theirs != null)
            {
                for (int k = 0; k < theirs.Count; k++)
                {
                    CloudSplitDto o = theirs[k];
                    if (o == null || string.IsNullOrEmpty(o.Key)) continue;
                    long oseg = o.CumMs - oppPrev;
                    // 同段重复出现时保留先到的那个 (云端已按顺序存)
                    if (string.Equals(o.Key, "NADIR", StringComparison.Ordinal) && o.NadirEntryMs > 0) oseg = o.CumMs - o.NadirEntryMs;
                    if (!oppSegByKey.ContainsKey(o.Key)) oppSegByKey[o.Key] = oseg > 0 ? oseg : 0L;
                    oppPrev = o.CumMs;
                    if (string.Equals(o.Key, "NADIR", StringComparison.Ordinal)) data.OppNadirEntryMs = o.NadirEntryMs;
                }
            }

            long myPrev = 0L;
            for (int i = 0; i < mine.Count; i++)
            {
                CloudSplitDto m = mine[i];
                if (m == null) continue;
                CsrSplitRow row = new CsrSplitRow
                {
                    Key = m.Key ?? "",
                    Label = BiomeSegmenter.LocalizeKey(m.Key),
                    MyMs = m.CumMs,
                    MyEstimated = m.Estimated,
                    MyReached = m.Reached,
                    IsFinal = i == mine.Count - 1 || string.Equals(m.Key, "NADIR", StringComparison.Ordinal),
                    MyNoCampfire = m.NoCampfire || i == mine.Count - 1 || string.Equals(m.Key, "NADIR", StringComparison.Ordinal)
                };
                long startBase = (string.Equals(m.Key, "NADIR", StringComparison.Ordinal) && m.NadirEntryMs > 0) ? m.NadirEntryMs : myPrev;
                if (string.Equals(m.Key, "NADIR", StringComparison.Ordinal)) data.NadirEntryMs = m.NadirEntryMs;
                long seg = m.CumMs - startBase;
                row.MySegMs = seg > 0 ? seg : 0L;
                myPrev = m.CumMs;

                // 对手分段按段名对齐
                if (theirs != null)
                {
                    for (int k = 0; k < theirs.Count; k++)
                    {
                        CloudSplitDto o = theirs[k];
                        if (o == null || !string.Equals(o.Key, m.Key, StringComparison.Ordinal)) continue;
                        row.OppMs = o.CumMs;
                        row.OppEstimated = o.Estimated;
                        row.OppReached = o.Reached;
                        long oseg;
                        if (oppSegByKey.TryGetValue(o.Key, out oseg)) row.OppSegMs = oseg;
                        break;
                    }
                }
                data.Splits.Add(row);
            }
            ApplyRouteSignatureFromSplits(data);
        }
    }
}
