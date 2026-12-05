namespace PeakCSR
{
    // 房间魔数契约 (线上新老客户端互认 PCSR 房间的唯一依据)
    //
    // offset 分配:
    //   0..29  = 计分房, offset = 赛制下标 * 10 + (天阶 - MinAscent)
    //   30..59 = 非计分房, offset = 30 + 赛制下标 * 10 + (天阶 - MinAscent)
    //
    //
    // 使用 NewBaseAutoEndMagicMs (90000), 与任何 RANKED 档位不重叠
    //
    // 严格 vs 宽松两套判定:
    //   IsCurrentCsrMagicMs = 严格: 只认新基址 + 结构自洽
    //                         -> 匹配池过滤 / 进房校验 / 开赛闸门 用它
    //   IsCsrMagicMs        = 宽松: 新或旧基址都算
    //                         -> 界面打码 / 日志 / 广播播报 用它
    public static class RoomMagicCodec
    {
        // 当前写入基址: 远离 RANKED 的所有自动收房档位
        // 档位为 { 0, 30000, 60000, 120000, 180000, 300000, 600000 }
        // 90000..90059 与 60000 / 120000 各留 30000 间隔, 服务端自动收房约 1.5 分钟
        public const int BaseAutoEndMagicMs = 90000;

        // 旧基址: 只读兼容, 绝不再写入
        public const int LegacyBaseAutoEndMagicMs = 30000;

        public const int RatedOffsetSpan = 30;
        public const int MagicSpan = 60;
        public const int MinAscent = -1;
        public const int MaxAscent = 8;

        public static int ClampAscent(int ascent)
        {
            if (ascent < MinAscent) return MinAscent;
            if (ascent > MaxAscent) return MaxAscent;
            return ascent;
        }

        // 难度档位 -1..8 编码为 0..9 塞进魔数个位
        public static int EncodeAscent(int ascent)
        {
            return ClampAscent(ascent) - MinAscent;
        }

        public static int DecodeAscent(int code)
        {
            int c = code < 0 ? 0 : (code > 9 ? 9 : code);
            return c + MinAscent;
        }

        // rated 为 true 时落在 0..29, false 时落在 30..59
        public static int GetMagicAutoEndMs(PcsrRuleFormat format, int ascent, bool rated = true)
        {
            int fmtIdx = (int)format;
            if (fmtIdx < 0) fmtIdx = 0;
            if (fmtIdx > 2) fmtIdx = 2;
            int offset = fmtIdx * 10 + EncodeAscent(ascent);
            if (!rated) offset += RatedOffsetSpan;
            return BaseAutoEndMagicMs + offset;
        }

        // 严格判定: 这是否是本版本写入的 PCSR 魔数 (新区间 + 结构自洽)
        public static bool IsCurrentCsrMagicMs(int autoEndMs)
        {
            if (!IsWithinNewRange(autoEndMs)) return false;
            return TryParseCore(autoEndMs - BaseAutoEndMagicMs, out _, out _, out _);
        }

        // 宽松判定: 新旧基址都认 (界面显示/打码/日志用)
        public static bool IsCsrMagicMs(int autoEndMs)
        {
            if (IsCurrentCsrMagicMs(autoEndMs)) return true;
            // 旧基址: 只认结构自洽的, 避免把 30001..30059 这类相邻的原生配置误判
            if (!IsWithinLegacyRange(autoEndMs)) return false;
            return TryParseCore(autoEndMs - LegacyBaseAutoEndMagicMs, out _, out _, out _);
        }

        // 是否落在旧基址区间 (用于识别"这是老客户端建的房", 可据此提示升级)
        public static bool IsLegacyCsrMagicMs(int autoEndMs)
        {
            return IsWithinLegacyRange(autoEndMs);
        }

        private static bool IsWithinNewRange(int autoEndMs)
        {
            return autoEndMs >= BaseAutoEndMagicMs && autoEndMs < BaseAutoEndMagicMs + MagicSpan;
        }

        private static bool IsWithinLegacyRange(int autoEndMs)
        {
            return autoEndMs >= LegacyBaseAutoEndMagicMs
                && autoEndMs < LegacyBaseAutoEndMagicMs + MagicSpan;
        }

        // 从魔数还原赛制、难度与计分属性 (内部统一走 offset 分解)
        public static void ParseMagicAutoEndMs(int autoEndMs, out PcsrRuleFormat format, out int ascent, out bool rated)
        {
            int baseMs = IsWithinNewRange(autoEndMs) ? BaseAutoEndMagicMs : LegacyBaseAutoEndMagicMs;
            int offset = autoEndMs - baseMs;
            PcsrRuleFormat f;
            int a;
            bool r;
            if (!TryParseCore(offset, out f, out a, out r))
            {
                // 结构不自洽: 保守地当成最低档计分房, 而不是抛异常打断上层
                ClampOffset(ref offset);
                f = (PcsrRuleFormat)System.Math.Min(2, offset / 10);
                a = DecodeAscent(offset % 10);
                r = true;
                format = f;
                ascent = a;
                rated = r;
                return;
            }
            format = f;
            ascent = a;
            rated = r;
        }

        // 兼容旧签名: 只要赛制与难度, 不关心计分属性
        public static void ParseMagicAutoEndMs(int autoEndMs, out PcsrRuleFormat format, out int ascent)
        {
            bool rated;
            ParseMagicAutoEndMs(autoEndMs, out format, out ascent, out rated);
        }

        // offset -> (赛制, 天阶, 是否计分)
        // 返回 false 表示这个 offset 反解出的赛制/天阶组合不合法, 属于撞车数据
        //
        // 合法组合 (与 AscentBounds 唯一事实源保持一致, 此处内联避免静态初始化耦合):
        //   全山标准    : 天阶 -1..0  -> 编码后 0..1
        //   高难天阶    : 天阶 1..8   -> 编码后 2..9
        //   单群系冲刺  : 天阶 -1..8  -> 编码后 0..9
        private static bool TryParseCore(int offset, out PcsrRuleFormat format, out int ascent, out bool rated)
        {
            format = PcsrRuleFormat.StandardAllPeak;
            ascent = 0;
            rated = true;

            if (offset < 0 || offset >= MagicSpan) return false;

            rated = offset < RatedOffsetSpan;
            int eff = rated ? offset : offset - RatedOffsetSpan;
            if (eff < 0 || eff >= RatedOffsetSpan) return false;

            int fmtIdx = eff / 10;
            int ascentCode = eff % 10;
            if (fmtIdx < 0 || fmtIdx > 2) return false;

            PcsrRuleFormat fmt = (PcsrRuleFormat)fmtIdx;
            ascent = DecodeAscent(ascentCode);

            bool inRange;
            switch (fmt)
            {
                case PcsrRuleFormat.StandardAllPeak:
                    inRange = ascent >= MinAscent && ascent <= 0;
                    break;
                case PcsrRuleFormat.HardcoreAscent4:
                    inRange = ascent >= 1 && ascent <= MaxAscent;
                    break;
                default:
                    inRange = ascent >= MinAscent && ascent <= MaxAscent;
                    break;
            }
            if (!inRange) return false;

            format = fmt;
            return true;
        }

        private static void ClampOffset(ref int offset)
        {
            if (offset < 0) offset = 0;
            if (offset >= MagicSpan) offset = MagicSpan - 1;
        }

        // 用 天阶 + 路线 反推房间赛制: 天阶 0/-1 且无路线 = 全山, 有路线 = 单群系, 其余高难天阶
        public static bool TryDecodeRuleset(int ascent, int route, out PcsrRuleFormat format, out int decodedAscent)
        {
            decodedAscent = ClampAscent(ascent);
            if (route > 0)
            {
                format = PcsrRuleFormat.BiomeSprint;
                return true;
            }
            if (ascent >= 1)
            {
                format = PcsrRuleFormat.HardcoreAscent4;
                return true;
            }
            format = PcsrRuleFormat.StandardAllPeak;
            return true;
        }
    }
}
