using System;

namespace PeakCSR
{
    // ELO 纯函数引擎 (原 EloCalculator 静态算分逻辑收口, 零 UnityEngine 依赖)
    // 所有参数取自 RatingRules (shared/rating-rules.json), 口径与 Cloudflare Worker 完全一致
    public static class EloEngine
    {
        private static readonly RatingRules R = RatingRules.Instance;

        // 以下边框值一律实时读规则 (shared/rating-rules.json)
        public static int MinSeedElo { get { return R.Seed.Min; } }
        public static int MaxSeedElo { get { return R.Seed.Max; } }
        public static int PlacementMatchesCount { get { return R.PlacementMatches; } }
        public static int EloClampMin { get { return R.Elo.ClampMin; } }
        public static int EloClampMax { get { return R.Elo.ClampMax; } }

        private static int Clamp(int v, int min, int max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        private static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            if (v > 1f) return 1f;
            return v;
        }

        // 天阶 0~8 对应的手工定制难度倍率表 (A-1 菜鸟新人单独按 0.75x 处理)
        public static double GetAscentMultiplier(int ascent)
        {
            int clamped = Clamp(ascent, -1, 8);
            if (clamped < 0) return R.TenderfootMultiplier;
            double[] table = R.AscentMultipliers;
            if (table == null || clamped >= table.Length) return 1.0;
            return table[clamped];
        }

        // 单群系"顶峰收尾"路线的最小路线号
        public const int SummitRouteMin = 4;

        // 计算模式与天阶难度 ELO 倍率：菜鸟新人(A-1)为 0.75x，全山顶峰(A0)为基准 1.00x，
        // 天阶 1~8 递增，单群系冲刺乘 0.22x，其中顶峰收尾路线 (route >= 4) 再乘 1.80x
        //
        // route 省略时按全山 (0) 处理: 非单群系赛制不受 route 影响
        public static double GetModeMultiplier(PcsrRuleFormat format, int ascent)
        {
            return GetModeMultiplier(format, ascent, 0);
        }

        public static double GetModeMultiplier(PcsrRuleFormat format, int ascent, int route)
        {
            double ascentMult = GetAscentMultiplier(ascent);
            if (format == PcsrRuleFormat.BiomeSprint)
            {
                double factor = R.BiomeSprintFactor;
                if (route >= SummitRouteMin) factor *= R.BiomeSprintSummitRouteFactor;
                // 与 Worker 的 Math.round(x*100)/100 同口径: .xx5 一律进位
                return Math.Round(factor * ascentMult, 2, MidpointRounding.AwayFromZero);
            }
            return ascentMult;
        }

        // 获胜保底分: 全山/硬核 8 x 天阶倍率(四舍五入), 单群系 2 x 天阶倍率(向下取整)
        // 这是一个"绝对下限", 不再被赛制倍率二次乘掉
        //   全山:  A-1 → +6,  A0 → +8,  A2 → +9,  A5 → +11, A8 → +14
        //   单群系: A-1 → +1,  A0 → +2,  A6 → +3,  A8 → +3
        // 1650+ 高端分段先把保底钳制到 12, 避免顶端出现刷分情况
        public static int GetMinWinDelta(PcsrRuleFormat format, int ascent, int currentElo)
        {
            double ascentMult = GetAscentMultiplier(ascent);
            int baseMin = format == PcsrRuleFormat.BiomeSprint ? R.WinFloorSection.BiomeSprint : R.WinFloorSection.FullPeak;
            double scaled = baseMin * ascentMult;
            int result = format == PcsrRuleFormat.BiomeSprint
                ? (int)Math.Floor(scaled)
                : (int)Math.Round(scaled, MidpointRounding.AwayFromZero);
            if (currentElo >= R.HighFloor.Threshold)
            {
                if (result > R.HighFloor.WinCap) result = R.HighFloor.WinCap;
            }
            if (result < 1) result = 1;
            return result;
        }

        // 失败保底基数
        // 注意: 它不乘天阶倍率, 与胜方保底不同
        public static int GetMinLoseDelta(PcsrRuleFormat format)
        {
            int baseMin = format == PcsrRuleFormat.BiomeSprint
                ? R.LoseFloorSection.BiomeSprint
                : R.LoseFloorSection.FullPeak;
            if (baseMin < 1) baseMin = 1;
            return baseMin;
        }

        // 失败保底按防刷分权重缩放
        // 与云端 scaleMinLoseDelta 严格一致: 权重过低时不施加 (返回 0)
        public static int ScaleMinLoseDelta(int minLoseDelta, double antiBoostWeight)
        {
            if (!(antiBoostWeight > 0.01)) return 0;
            // 与 JS Math.round 对齐
            int scaled = JsRound(minLoseDelta * antiBoostWeight);
            if (scaled < 1) scaled = 1;
            return scaled;
        }

        public static int GetBaseKFactor(int totalGames, int currentElo)
        {
            if (totalGames < R.PlacementMatches) return R.K.Placement;
            if (currentElo >= R.HighFloor.Threshold) return R.K.HighElo;
            return R.K.Regular;
        }

        // 软折算公式：1000 + (原版ELO - 1000) * 0.5，限制在 850 ~ 1500 之间
        public static int ComputeSoftResetSeedElo(int vanillaElo)
        {
            int soft = (int)Math.Round(R.Seed.VanillaBase + (vanillaElo - R.Seed.VanillaBase) * R.Seed.VanillaWeight,
                MidpointRounding.AwayFromZero);
            if (soft < R.Seed.Min) soft = R.Seed.Min;
            if (soft > R.Seed.Max) soft = R.Seed.Max;
            return soft;
        }

        // 计算攀爬完成度与高度差修正 (MCSR 理念：定级赛与常规赛根据爬升完成度与双方进度差给予补偿)
        public static int ComputeProgressModifier(
            double actualScore,
            float selfProgress01,
            float oppProgress01,
            PcsrRuleFormat format,
            int ascent,
            bool isPlacement,
            double antiBoostWeight)
        {
            if (antiBoostWeight <= 0.01) return 0;

            float myP = Clamp01(selfProgress01);
            float oppP = Clamp01(oppProgress01);
            float diff = myP - oppP;

            RatingRules.ProgressCompensation pc = R.Progress;
            double scale = format == PcsrRuleFormat.BiomeSprint ? pc.SprintScale : 1.0;
            if (ascent < 0) scale *= pc.TenderfootScale;

            double bonus = 0.0;
            if (actualScore > 0.75)
            {
                // 胜方：领先幅度达 LeadCapDiff (25%) 即拉满，满额为固定值 (全山 6 / 单群系 2)
                // 这一路不乘 scale: 常规期与定级期同额，不随赛制折减与天阶倍率缩放
                double leadMax = format == PcsrRuleFormat.BiomeSprint
                    ? pc.LeadBonus.BiomeSprint
                    : pc.LeadBonus.FullPeak;
                double leadCapDiff = pc.LeadCapDiff > 0.0 ? pc.LeadCapDiff : 0.25;
                double leadFactor = Clamp01((float)(Math.Max(0.0, diff) / leadCapDiff));
                bonus = leadFactor * leadMax;
            }
            else if (actualScore < 0.25)
            {
                // 败方补偿：定级期重点看完成度！爬到 80%~100% 惜败与 5% 暴毙天差地别
                // 1) 自身完成度减免：爬过 30% 后按完成度减免扣分，定级期最高可补回 +12 分，常规期最高 +6 分
                double completionReliefMax = isPlacement ? pc.CompletionRelief.Placement : pc.CompletionRelief.Regular;
                double completionFactor = Clamp01((float)((myP - pc.CompletionStart) / pc.CompletionSpan));
                double relief = completionFactor * completionReliefMax;

                // 2) 双方高度差修正：若败方惜败（进度差很小甚至领先时暴毙），少扣；若被完全碾压（落后 >60%）且定级期完不成 20%，略微多扣
                double gapTerm = diff * (isPlacement ? pc.GapTerm.Placement : pc.GapTerm.Regular);
                bonus = (relief + gapTerm) * scale;
            }

            // 与 JS Math.round 完全同口径
            int rounded = JsRound(bonus * antiBoostWeight);
            int maxCap = isPlacement ? pc.Cap.Placement : pc.Cap.Regular;
            if (rounded < -maxCap) rounded = -maxCap;
            if (rounded > maxCap) rounded = maxCap;
            return rounded;
        }

        // 计算最终 ELO 变动
        //   weightFactor    : antiBoostWeight * modeMultiplier, 只作用于基础分 (不污染保底)
        //   antiBoostWeight : 仅用于判断是否应当施加保底 (练习模式、自建小号、防刷分时不施加)
        //   minWinDelta     : GetMinWinDelta 预先算好的绝对保底下限 (只对胜方生效)
        //   minLoseDelta    : ScaleMinLoseDelta 预先算好的败方保底基数 (扣分绝不少于它)
        //
        // 双边保底都在进度补偿之后判断, 权重过低时双边保底都不施加
        public static int ComputeDelta(
            int myElo,
            int opponentElo,
            double actualScore,
            int kFactor,
            double weightFactor,
            double antiBoostWeight,
            int minWinDelta,
            int minLoseDelta,
            int progressBonus,
            out int baseDeltaOut)
        {
            double expected = 1.0 / (1.0 + Math.Pow(10.0, (opponentElo - myElo) / R.Elo.ScaleDenominator));
            // 同上: 与 Worker 的 Math.round 对齐 (含负数半值向正无穷)
            int rawBase = JsRound(kFactor * (actualScore - expected) * weightFactor);

            if (antiBoostWeight > 0.01)
            {
                if (actualScore > 0.75)
                {
                    if (rawBase < minWinDelta) rawBase = minWinDelta;
                }
                else if (actualScore < 0.25 && rawBase >= 0)
                {
                    // 输了却算出加分: 钳成 -1。这不是扣分兜底, 只是禁止败方加分
                    rawBase = -1;
                }
            }

            baseDeltaOut = rawBase;
            int total = rawBase + progressBonus;

            if (antiBoostWeight > 0.01)
            {
                if (actualScore > 0.75)
                {
                    // 胜方保底: 绝对下限, 进度补偿为负也不能低于它
                    if (total < minWinDelta) total = minWinDelta;
                }
                else if (actualScore < 0.25)
                {
                    // 败方保底: 扣分绝不少于 minLoseDelta (进度补偿也补不回这个下限)
                    if (minLoseDelta > 0 && total > -minLoseDelta) total = -minLoseDelta;
                }
            }

            return total;
        }

        // JS Math.round 的等价实现: floor(x + 0.5)。
        // 只用于需要与 Worker 逐分对齐的取整点, 不要拿它替换业务里明确要求四舍五入的地方。
        private static int JsRound(double value)
        {
            return (int)Math.Floor(value + 0.5);
        }
    }
}
