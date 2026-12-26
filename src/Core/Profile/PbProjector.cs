using System.Collections.Generic;

namespace PeakCSR
{
    // 战报快照 -> PB 候选的纯函数投影器
    // 实时采集与历史重扫共用同一口径, 避免加维度时两处漏改
    public static class PbProjector
    {
        // 整局成绩是否过物理下限 (按赛制/天阶/玩法取对应 PbKey)
        public static bool IsRunTimePlausible(CsrPostMatchData data, long timeMs)
        {
            if (data == null || timeMs <= 0) return false;
            PcsrPlaystyle playstyle = Playstyles.Clamp(data.Playstyle);
            if (data.Format == PcsrRuleFormat.StandardAllPeak)
            {
                return PersonalBestLedger.IsRunTimePlausible(PbKey.AllPeakFor(playstyle), timeMs);
            }
            if (data.Format == PcsrRuleFormat.HardcoreAscent4)
            {
                return PersonalBestLedger.IsRunTimePlausible(PbKey.AscentFor(data.Ascent, playstyle), timeMs);
            }
            if (data.Format == PcsrRuleFormat.BiomeSprint)
            {
                return PersonalBestLedger.IsRunTimePlausible(PbKey.SprintBiomeFor(0, playstyle), timeMs);
            }
            return PersonalBestLedger.IsRunTimePlausible(PbKey.AllPeakFor(playstyle), timeMs);
        }

        // 是否构成一次可计入 PB 的完赛
        public static bool IsSummitedRun(CsrPostMatchData data)
        {
            return data != null && !data.IsVoid && data.IsRatedMatch
                && data.IWon && data.SelfSummited && data.MyTotalMs > 0;
        }

        // 投影出这一局所有候选 PB (整局类 + 赛段)
        // 整局用时未过物理下限时整局丢弃 (dirtyRun = true)
        public static List<PersonalBest> Project(CsrPostMatchData data, long achievedAt, out bool dirtyRun)
        {
            dirtyRun = false;
            List<PersonalBest> result = new List<PersonalBest>();
            if (data == null || data.IsVoid) return result;
            if (!data.IsRatedMatch) return result;

            PcsrPlaystyle playstyle = Playstyles.Clamp(data.Playstyle);
            bool summited = IsSummitedRun(data);
            if (summited && !IsRunTimePlausible(data, data.MyTotalMs))
            {
                dirtyRun = true;
                return result;
            }

            if (summited)
            {
                AddRunPbs(data, achievedAt, playstyle, result);
            }

            AddSegmentPbs(data, achievedAt, playstyle, result);
            return result;
        }

        // 整局类 PB (全山 / 天阶 / 冲刺)
        private static void AddRunPbs(CsrPostMatchData data, long achievedAt, PcsrPlaystyle playstyle, List<PersonalBest> result)
        {
            if (data.Format == PcsrRuleFormat.BiomeSprint)
            {
                AddSprintRunPbs(data, achievedAt, playstyle, result);
                return;
            }

            PbKey key;
            if (data.Format == PcsrRuleFormat.StandardAllPeak)
            {
                if (data.Ascent > 0) return;
                key = PbKey.AllPeakFor(playstyle);
            }
            else if (data.Format == PcsrRuleFormat.HardcoreAscent4)
            {
                if (data.Ascent < 1) return;
                key = PbKey.AscentFor(data.Ascent, playstyle);
            }
            else
            {
                return;
            }

            result.Add(BuildRunPbFor(key, data, achievedAt, data.MyTotalMs));
        }

        // 单群系冲刺: 路线 4 (火山+熔炉 / 雾沼+城塞) 连续两段一起爬,
        // 冲刺 PB 必须按各自赛段拆开记; 只有单段路线才用整局完赛用时
        private static void AddSprintRunPbs(CsrPostMatchData data, long achievedAt, PcsrPlaystyle playstyle, List<PersonalBest> result)
        {
            List<KeyValuePair<PbKey, long>> perBiome = CollectSprintBiomeTimes(data, playstyle);
            if (perBiome.Count >= 2)
            {
                for (int i = 0; i < perBiome.Count; i++)
                {
                    result.Add(BuildRunPbFor(perBiome[i].Key, data, achievedAt, perBiome[i].Value));
                }
                return;
            }

            if (perBiome.Count == 1)
            {
                result.Add(BuildRunPbFor(perBiome[0].Key, data, achievedAt, perBiome[0].Value));
                return;
            }

            int biome = ResolveSprintBiome(data);
            if (biome < 0) return;
            result.Add(BuildRunPbFor(PbKey.SprintBiomeFor(biome, playstyle), data, achievedAt, data.MyTotalMs));
        }

        private static PersonalBest BuildRunPbFor(PbKey key, CsrPostMatchData data, long achievedAt, long timeMs)
        {
            return new PersonalBest
            {
                Key = key,
                TimeMs = timeMs,
                LevelIndex = data.LevelIndex,
                Seed = data.Seed,
                Ascent = data.Ascent,
                Format = data.Format,
                AchievedAtMs = achievedAt,
                Finishes = 1,
                TotalMs = timeMs
            };
        }

        // 从分段推本局冲刺覆盖的各群系净用时 (精确且已到达的段才算)
        private static List<KeyValuePair<PbKey, long>> CollectSprintBiomeTimes(CsrPostMatchData data, PcsrPlaystyle playstyle)
        {
            List<KeyValuePair<PbKey, long>> list = new List<KeyValuePair<PbKey, long>>();
            if (data == null || data.Splits == null || data.Splits.Count == 0) return list;
            long prevCum = 0L;
            for (int i = 0; i < data.Splits.Count; i++)
            {
                CsrSplitRow row = data.Splits[i];
                if (row == null || !row.MyReached) continue;
                long cum = row.MyMs;
                if (cum <= prevCum) continue;
                long seg = cum - prevCum;
                prevCum = cum;
                if (seg <= 0 || row.MyEstimated) continue;
                int biome = PersonalBestService.ResolveBiomeFromSegmentKey(row.Key);
                if (biome < 0 || !BptCalculator.IsCollectibleSegmentBiome(biome)) continue;
                bool merged = false;
                for (int k = 0; k < list.Count; k++)
                {
                    if (list[k].Key.SubKey != biome) continue;
                    if (seg < list[k].Value) list[k] = new KeyValuePair<PbKey, long>(list[k].Key, seg);
                    merged = true;
                    break;
                }
                if (!merged) list.Add(new KeyValuePair<PbKey, long>(PbKey.SprintBiomeFor(biome, playstyle), seg));
            }
            return list;
        }

        // 赛段 PB: 估算值精度不足不进台账
        private static void AddSegmentPbs(CsrPostMatchData data, long achievedAt, PcsrPlaystyle playstyle,
            List<PersonalBest> result)
        {
            if (data.Splits == null) return;
            for (int i = 0; i < data.Splits.Count; i++)
            {
                CsrSplitRow row = data.Splits[i];
                if (row == null || !row.MyReached) continue;
                if (row.MyEstimated) continue;

                int biome = PersonalBestService.ResolveBiomeFromSegmentKey(row.Key);
                if (biome < 0) continue;
                if (!BptCalculator.IsCollectibleSegmentBiome(biome)) continue;

                long segMs = (string.Equals(row.Key, "NADIR", System.StringComparison.Ordinal) && data.NadirEntryMs > 0L)
                    ? (row.MyMs - data.NadirEntryMs)
                    : (i == 0 ? row.MyMs : row.MySegMs);
                if (segMs <= 0) continue;
                if (!PersonalBestLedger.IsRunTimePlausible(PbKey.BiomeSegmentFor(biome, playstyle), segMs)) continue;

                result.Add(new PersonalBest
                {
                    Key = PbKey.BiomeSegmentFor(biome, playstyle),
                    TimeMs = segMs,
                    LevelIndex = data.LevelIndex,
                    Seed = data.Seed,
                    Ascent = data.Ascent,
                    Format = data.Format,
                    AchievedAtMs = achievedAt,
                    Finishes = 1,
                    TotalMs = segMs
                });
            }
        }

        // 冲刺局的群系归属: 优先从分段反查, 其次用路线号反查地图签名
        public static int ResolveSprintBiome(CsrPostMatchData data)
        {
            if (data == null) return -1;
            if (data.Splits != null)
            {
                for (int i = 0; i < data.Splits.Count; i++)
                {
                    CsrSplitRow row = data.Splits[i];
                    if (row == null || !row.MyReached) continue;
                    int biome = PersonalBestService.ResolveBiomeFromSegmentKey(row.Key);
                    if (biome >= 0) return biome;
                }
            }

            if (data.Route > 0)
            {
                // 原始签名: 显示签名会把非首位的 'S' 改写成 'G'
                string sig = MapCatalogHelper.RawBiomeSignature(data.LevelIndex);
                int idx = data.Route - 1;
                if (!string.IsNullOrEmpty(sig) && idx >= 0 && idx < sig.Length)
                {
                    int biome = PcsrBiomes.IndexOfSig(sig[idx]);
                    if (biome >= 0) return biome;
                }
            }
            return -1;
        }
    }
}
