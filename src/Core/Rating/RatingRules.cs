using System;
using System.IO;
using Newtonsoft.Json;

namespace PeakCSR
{
    // shared/rating-rules.json 的不可变配置模型 (单一事实源)
    // C# 经 EmbeddedResource 读取; Cloudflare Worker 直接 import 同一文件
    public sealed class RatingRules
    {
        public sealed class EloSection
        {
            public double ScaleDenominator;
            public int ClampMin;
            public int ClampMax;
        }

        public sealed class KFactors
        {
            public int Placement;
            public int Regular;
            public int HighElo;
        }

        // 胜/负双方的绝对保底区间
        public sealed class WinFloor
        {
            public int FullPeak;
            public int BiomeSprint;
        }

        public sealed class HighEloFloor
        {
            public int Threshold;
            public int WinCap;
        }

        public sealed class ProgressCompensation
        {
            public double SprintScale;
            public double TenderfootScale;
            // 胜方领先奖励满额值: 常规期与定级期同额, 不随赛制折减与天阶倍率缩放
            public FormatRange LeadBonus;
            // 领先幅度(进度差)达到该比例即拉满
            public double LeadCapDiff;
            public Range CompletionRelief;
            public double CompletionStart;
            public double CompletionSpan;
            public Range GapTerm;
            public CapRange Cap;

            public sealed class Range
            {
                public double Placement;
                public double Regular;
            }

            // 按赛制(全山/单群系)分档的固定值
            public sealed class FormatRange
            {
                public double FullPeak;
                public double BiomeSprint;
            }

            public sealed class CapRange
            {
                public int Placement;
                public int Regular;
            }
        }

        public sealed class AntiBoostSection
        {
            public int GapThreshold;
            public double GapWeight;
            public int WindowMinutes;
            public int MaxRecentAgainstSameOpponent;
            public double RepeatWeight;
        }

        public sealed class SeedEloSection
        {
            public int Min;
            public int Max;
            public int VanillaBase;
            public double VanillaWeight;
        }

        public EloSection Elo;
        public double[] AscentMultipliers;
        public double TenderfootMultiplier;
        public double BiomeSprintFactor;
        // 单群系顶峰收尾路线 (route >= 4, 火山/雾沼) 的额外倍率
        public double BiomeSprintSummitRouteFactor;
        public int PlacementMatches;
        [JsonProperty("kFactors")] public KFactors K;
        [JsonProperty("minWinDelta")] public WinFloor WinFloorSection;
        [JsonProperty("minLoseDelta")] public WinFloor LoseFloorSection;
        [JsonProperty("highEloFloor")] public HighEloFloor HighFloor;
        [JsonProperty("progressCompensation")] public ProgressCompensation Progress;
        [JsonProperty("antiBoost")] public AntiBoostSection AntiBoost;
        [JsonProperty("seedElo")] public SeedEloSection Seed;

        private static RatingRules _instance;

        // 从程序集内嵌资源加载 (资源名由 csproj 的 EmbeddedResource LogicalName 固定)
        public static RatingRules Instance
        {
            get
            {
                if (_instance == null) _instance = LoadEmbedded();
                return _instance;
            }
        }

        private static RatingRules LoadEmbedded()
        {
            System.Reflection.Assembly asm = typeof(RatingRules).Assembly;
            using (Stream stream = asm.GetManifestResourceStream("PeakCSR.rating-rules.json"))
            {
                if (stream == null)
                {
                    throw new InvalidOperationException("Embedded resource 'PeakCSR.rating-rules.json' not found");
                }
                using (StreamReader reader = new StreamReader(stream))
                {
                    return JsonConvert.DeserializeObject<RatingRules>(reader.ReadToEnd());
                }
            }
        }
    }
}
