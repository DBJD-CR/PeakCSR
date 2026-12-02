using System;

namespace PeakCSR
{
    // 表驱动段位定义 (阈值与配色为 MCSR 风格)
    // 小段位语义: I 最低 -> III 最高 (分数越高数字越大), 顶级段位不再细分
    public static class TierCatalog
    {
        // 未定级段位预留: 目前只按 Elo 查表, 无法判定"还没打完定级赛",
        // 待接入 TotalGames 判定后再启用
        // public const string UnratedNameKey = "tier.unrated";
        // public const string UnratedHex = "AAAAAA";

        public struct TierDef
        {
            public int Floor;          // 段位下限
            public int Div2Floor;      // Division II 起点
            public int Div3Floor;      // Division III 起点
            public bool NoDivision;    // 顶级段位不细分
            public int ProgFloor;      // 进度条下限
            public int ProgCeil;       // 进度条上限
            public string NameKey;     // 完整段位名 locKey
            public string ShortKey;    // 简短段位名 locKey
            public string VanillaKey;  // 原版 RankedMenuIcons 兼容标识
            public string DarkHex;     // 深色背景高亮色
            public string LightHex;    // 浅色羊皮纸高对比色
        }

        // 从高到低排列, GetDef 取第一个 elo >= Floor 的项
        private static readonly TierDef[] Table = new TierDef[]
        {
            new TierDef { Floor = 2000, Div2Floor = 2000, Div3Floor = 2000, NoDivision = true, ProgFloor = 2000, ProgCeil = 2200,
                NameKey = "tier.sherpa", ShortKey = "tier.short.sherpa", VanillaKey = "SHERPA",
                DarkHex = "9A30C7", LightHex = "6A1B8F" },   // 夏尔巴: 下界合金紫罗兰
            new TierDef { Floor = 1500, Div2Floor = 1650, Div3Floor = 1800, ProgFloor = 1500, ProgCeil = 2000,
                NameKey = "tier.alpinist", ShortKey = "tier.short.alpinist", VanillaKey = "ALPINIST",
                DarkHex = "55FFFF", LightHex = "007A7A" },   // 登山家: 钻石青
            new TierDef { Floor = 1200, Div2Floor = 1300, Div3Floor = 1400, ProgFloor = 1200, ProgCeil = 1500,
                NameKey = "tier.climber", ShortKey = "tier.short.climber", VanillaKey = "CLIMBER",
                DarkHex = "55FF55", LightHex = "1E7E1E" },   // 攀岩者: 绿宝石绿
            new TierDef { Floor = 900, Div2Floor = 1000, Div3Floor = 1100, ProgFloor = 900, ProgCeil = 1200,
                NameKey = "tier.hiker", ShortKey = "tier.short.hiker", VanillaKey = "HIKER",
                DarkHex = "FFAA00", LightHex = "A86A00" },   // 徒步者: 金黄
            new TierDef { Floor = 600, Div2Floor = 700, Div3Floor = 800, ProgFloor = 600, ProgCeil = 900,
                NameKey = "tier.scout", ShortKey = "tier.short.scout", VanillaKey = "SCOUT",
                DarkHex = "FFFFFF", LightHex = "555555" },   // 侦察兵: 纯白 / 钢灰
            new TierDef { Floor = 0, Div2Floor = 400, Div3Floor = 500, ProgFloor = 0, ProgCeil = 600,
                NameKey = "tier.tenderfoot", ShortKey = "tier.short.tenderfoot", VanillaKey = "SCOUT",
                DarkHex = "AAAAAA", LightHex = "5A5A5A" }    // 初学者: 浅灰 / 深灰
        };

        // 本地化解析器由 Boot 层注入 (绑定 CsrLoc.T), Core 不直接依赖 UI 词典
        private static Func<string, string> _localizer = delegate (string key) { return key; };

        public static void SetLocalizer(Func<string, string> localizer)
        {
            if (localizer != null) _localizer = localizer;
        }

        public static TierDef GetDef(int elo)
        {
            for (int i = 0; i < Table.Length; i++)
            {
                if (elo >= Table[i].Floor) return Table[i];
            }
            return Table[Table.Length - 1];
        }

        // 获取基础大段位多语言名称
        public static string GetTierBaseName(int elo)
        {
            return _localizer(GetDef(elo).NameKey);
        }

        // 小段位罗马数字: I 最低, III 最高; 顶级段位返回空串
        public static string GetTierSubDivisionRoman(int elo)
        {
            TierDef def = GetDef(elo);
            if (def.NoDivision) return "";
            if (elo >= def.Div3Floor) return "III";
            if (elo >= def.Div2Floor) return "II";
            return "I";
        }

        // 获取带小段位的完整段位名称 (无细分时只有大段位名)
        public static string GetTierName(int elo)
        {
            string sub = GetTierSubDivisionRoman(elo);
            return string.IsNullOrEmpty(sub) ? GetTierBaseName(elo) : GetTierBaseName(elo) + " " + sub;
        }

        // 获取简短段位+小段位名称，用于天梯列表紧凑展示
        public static string GetTierShortLabel(int elo)
        {
            string sub = GetTierSubDivisionRoman(elo);
            string baseName = _localizer(GetDef(elo).ShortKey);
            return string.IsNullOrEmpty(sub) ? baseName : baseName + " " + sub;
        }

        // 获取当前段位内部进度 (0.0 ~ 1.0)，用于赛后动画进度条
        public static float GetTierProgress01(int elo, out int tierFloor, out int tierCeil)
        {
            TierDef def = GetDef(elo);
            tierFloor = def.ProgFloor;
            tierCeil = def.ProgCeil;
            float t = (float)(elo - def.ProgFloor) / Math.Max(1, def.ProgCeil - def.ProgFloor);
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;
            return t;
        }

        // 获取原版 RankedMenuIcons 兼容的 Tier 标识
        public static string GetVanillaTierKey(int elo)
        {
            return GetDef(elo).VanillaKey;
        }

        // 深色背景下的段位高亮色 (IMGUI 与深色赛后战报使用)
        public static string GetTierHexColor(int elo)
        {
            return GetDef(elo).DarkHex;
        }

        // 浅色羊皮纸背景下的段位高对比度配色 (天梯表格与木牌专用)
        public static string GetTierHexColorOnLight(int elo)
        {
            return GetDef(elo).LightHex;
        }
    }
}
