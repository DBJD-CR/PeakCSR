namespace PeakCSR
{
    // 赛制与天阶难度的合法区间: 唯一事实源
    //
    // 三个赛制并存, 但难度区间互不重叠:
    //   全山标准   : 菜鸟新人(-1) ~ 标准顶峰(0)
    //   高难天阶   : 天阶 1 ~ 8
    //   单群系冲刺 : 沿用 -1 ~ 8 全区间 (按路线取 0.16/0.20/0.26/0.40 系数, 天阶 4/8 依次映射到 3/7 取难度倍率)
    public static class AscentBounds
    {
        public static bool IsKnownFormat(PcsrRuleFormat format)
        {
            return format == PcsrRuleFormat.StandardAllPeak
                || format == PcsrRuleFormat.HardcoreAscent4
                || format == PcsrRuleFormat.BiomeSprint;
        }

        // 赛制下标 (与 ModeRecord / 房间魔数编码一致); 非法值返回 -1
        public static int FormatIndex(PcsrRuleFormat format)
        {
            int idx = (int)format;
            return idx >= 0 && idx <= 2 ? idx : -1;
        }

        public static void GetRange(PcsrRuleFormat format, out int min, out int max)
        {
            switch (format)
            {
                case PcsrRuleFormat.HardcoreAscent4:
                    min = 1;
                    max = 8;
                    return;
                case PcsrRuleFormat.BiomeSprint:
                    min = RoomMagicCodec.MinAscent;
                    max = RoomMagicCodec.MaxAscent;
                    return;
                default:
                    min = RoomMagicCodec.MinAscent;
                    max = 0;
                    return;
            }
        }

        // 默认难度: 全山标准=标准顶峰(0), 高难天阶=天阶 4 (与枚举名 HardcoreAscent4 一致)
        public static int GetDefault(PcsrRuleFormat format)
        {
            return format == PcsrRuleFormat.HardcoreAscent4 ? 4 : 0;
        }

        public static bool IsInRange(PcsrRuleFormat format, int ascent)
        {
            int value = RoomMagicCodec.ClampAscent(ascent);
            int min, max;
            GetRange(format, out min, out max);
            return value >= min && value <= max;
        }

        // 越界时夹到最近的合法档位; 是否回退到该赛制默认值由调用方决定
        public static int Clamp(PcsrRuleFormat format, int ascent)
        {
            int value = RoomMagicCodec.ClampAscent(ascent);
            int min, max;
            GetRange(format, out min, out max);
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
