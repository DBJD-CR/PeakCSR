using System;
using System.Collections.Generic;

namespace PeakCSR
{
    public struct EncounterSample
    {
        public long UnixMs;
        public float LoserProgress;
        public string EndReason;

        public EncounterSample(long unixMs, float loserProgress, string endReason)
        {
            UnixMs = unixMs;
            LoserProgress = loserProgress;
            EndReason = endReason;
        }

        public bool IsFastLoss(double maxProgress)
        {
            if (EndReason == "summit") return false;
            return LoserProgress >= 0f && LoserProgress < maxProgress;
        }
    }

    // 近期交手台账抽象: 由 Ladder 层提供内存实现, Core 保持零外部依赖
    public interface IEncounterLedger
    {
        // 清理过期记录后, 返回 [refUnixMsUtc - windowMinutes*60000, refUnixMsUtc] 内的交手次数 (不含本次)
        int PruneAndCount(string opponentSteamId, long refUnixMsUtc);
        // 登记一次交手 (结算完整版, 始终用真实结算时刻毫秒记账)
        void RecordEncounter(string opponentSteamId, long nowUnixMsUtc, float loserProgress, string endReason);
        // 读取窗口右端 nowUnixMsUtc 之前指定窗口内的样本 (不含本次及未来记录)
        List<EncounterSample> GetSamples(string opponentSteamId, long nowUnixMsUtc, int windowMinutes);
    }

    // 防刷分 (Anti-Boost) 权重判定 (原 EloCalculator.EvaluateAntiBoostFactor 纯逻辑化)
    // 判定顺序与旧版严格一致: 未计分 → 自战 → 分差 → 无对手 → 频次
    public static class AntiBoostPolicy
    {
        private static readonly RatingRules R = RatingRules.Instance;

        public static bool IsBoostRingHit(List<EncounterSample> priorSamples, bool thisWasFastLoss, bool thisProgressKnown, double thisProgress01)
        {
            int minEnc = R.AntiBoost.FastLossMinEncounters > 0 ? R.AntiBoost.FastLossMinEncounters : 4;
            int minFast = R.AntiBoost.FastLossMinCount > 0 ? R.AntiBoost.FastLossMinCount : 3;
            int fastCount = thisProgressKnown && thisWasFastLoss ? 1 : 0;
            int total = 1; // 含本局
            if (priorSamples != null)
            {
                for (int i = 0; i < priorSamples.Count; i++)
                {
                    total++;
                    if (priorSamples[i].IsFastLoss(R.AntiBoost.FastLossMaxProgress)) fastCount++;
                }
            }
            return total >= minEnc && fastCount >= minFast;
        }

        public static double Evaluate(
            bool isRated,
            string selfSteamId,
            string opponentSteamId,
            int opponentElo,
            int myElo,
            IEncounterLedger ledger,
            out string warningReasonKey,
            float loserProgress01 = 1f,
            string endReason = "",
            long? windowRefUnixMs = null)
        {
            warningReasonKey = null;
            // 台账口径与云端 settled_matches 一致
            if (!isRated)
            {
                warningReasonKey = "antiboost.unrated";
                return 0.0;
            }

            if (!string.IsNullOrEmpty(opponentSteamId) && opponentSteamId == selfSteamId)
            {
                warningReasonKey = "antiboost.self";
                return 0.0;
            }

            if (string.IsNullOrEmpty(opponentSteamId))
            {
                return 1.0;
            }

            // 窗口参考时刻固定为本局开赛时刻 T_start, 只统计该时刻之前已结算的交手;
            // 而台账登记仍用真实结算时间, 与云端 settled_at 口径一致 (毫秒精度对齐云端 SQL)
            long realNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long refMs = windowRefUnixMs.HasValue && windowRefUnixMs.Value > 0
                ? windowRefUnixMs.Value
                : realNowMs;
            List<EncounterSample> ringSamples = ledger.GetSamples(opponentSteamId, refMs, R.AntiBoost.FastLossWindowMinutes);
            int recentCount = ledger.PruneAndCount(opponentSteamId, refMs);
            float loserProg = loserProgress01 >= 0f ? loserProgress01 : 0f;
            ledger.RecordEncounter(opponentSteamId, realNowMs, loserProg, endReason);

            bool thisIsFast = loserProg >= 0f && loserProg < R.AntiBoost.FastLossMaxProgress && endReason != "summit";
            if (IsBoostRingHit(ringSamples, thisIsFast, true, loserProg))
            {
                warningReasonKey = "antiboost.fast_ring";
                return 0.0;
            }

            if (recentCount >= R.AntiBoost.MaxRecentAgainstSameOpponent)
            {
                warningReasonKey = "antiboost.limit";
                return 0.0;
            }

            int gap = myElo - opponentElo;
            if (gap < 0) gap = -gap;
            if (gap > R.AntiBoost.GapThreshold)
            {
                warningReasonKey = "antiboost.gap";
                return R.AntiBoost.GapWeight;
            }

            if (recentCount == 2)
            {
                warningReasonKey = "antiboost.half";
                return R.AntiBoost.RepeatWeight;
            }
            return 1.0;
        }

        // 开赛提示用预览: 判定顺序与 Evaluate 一致, 但不登记本次交手
        // 结算时 Evaluate 才真正记账, 这里只读台账, 不会把对局算成两次
        public static double Preview(
            bool isRated,
            string opponentSteamId,
            int opponentElo,
            int myElo,
            IEncounterLedger ledger,
            out string warningReasonKey,
            long? windowRefUnixMs = null)
        {
            warningReasonKey = null;
            if (!isRated)
            {
                warningReasonKey = "antiboost.unrated";
                return 0.0;
            }
            if (string.IsNullOrEmpty(opponentSteamId)) return 1.0;

            long refMs = windowRefUnixMs.HasValue && windowRefUnixMs.Value > 0
                ? windowRefUnixMs.Value
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            List<EncounterSample> ringSamples = ledger.GetSamples(opponentSteamId, refMs, R.AntiBoost.FastLossWindowMinutes);
            // Preview 阶段本局结果未知, 保守只判历史窗口已满且已有足够速败, 或本局触发频次硬顶
            int histFast = 0;
            if (ringSamples != null)
            {
                for (int i = 0; i < ringSamples.Count; i++) if (ringSamples[i].IsFastLoss(R.AntiBoost.FastLossMaxProgress)) histFast++;
            }
            int minEnc = R.AntiBoost.FastLossMinEncounters > 0 ? R.AntiBoost.FastLossMinEncounters : 4;
            int minFast = R.AntiBoost.FastLossMinCount > 0 ? R.AntiBoost.FastLossMinCount : 3;
            if (ringSamples != null && ringSamples.Count + 1 >= minEnc && histFast >= minFast)
            {
                warningReasonKey = "antiboost.fast_ring";
                return 0.0;
            }

            int recentCount = ledger.PruneAndCount(opponentSteamId, refMs);

            if (recentCount >= R.AntiBoost.MaxRecentAgainstSameOpponent)
            {
                warningReasonKey = "antiboost.limit";
                return 0.0;
            }

            int gap = myElo - opponentElo;
            if (gap < 0) gap = -gap;
            if (gap > R.AntiBoost.GapThreshold)
            {
                warningReasonKey = "antiboost.gap";
                return R.AntiBoost.GapWeight;
            }

            if (recentCount == 2)
            {
                warningReasonKey = "antiboost.half";
                return R.AntiBoost.RepeatWeight;
            }
            return 1.0;
        }
    }
}
