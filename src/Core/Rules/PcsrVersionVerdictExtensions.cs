namespace PeakCSR
{
    // PcsrVersionVerdict 到本地化文案的映射
    // 单独放一个文件, 避免 Core/Rules 里的纯判定逻辑依赖 UI 主题层
    public static class PcsrVersionVerdictExtensions
    {
        // 文案占位符顺序: {0} = 对手版本, {1} = 本机版本
        public static string ToStatusText(this PcsrVersionVerdict verdict, string myVersion, string oppVersion)
        {
            return ToStatusText(verdict, myVersion, oppVersion, "");
        }

        // 协议版本不一致时, 占位符要展示的是协议版本号本身
        public static string ToStatusText(this PcsrVersionVerdict verdict, string myVersion, string oppVersion,
            string effectiveMin, int myProtocol, int oppProtocol)
        {
            string them = oppProtocol > 0 ? oppProtocol.ToString() : "?";
            string mine = myProtocol > 0 ? myProtocol.ToString() : "?";
            switch (verdict)
            {
                case PcsrVersionVerdict.ProtocolMismatch:
                    return CsrLoc.T("status.version_protocol_block", them, mine);
                default:
                    return ToStatusText(verdict, myVersion, oppVersion, effectiveMin);
            }
        }

        // 带有效下限的重载: BelowMinimum 需要把下限值展示给玩家
        public static string ToStatusText(this PcsrVersionVerdict verdict, string myVersion, string oppVersion, string effectiveMin)
        {
            string theirs = string.IsNullOrEmpty(oppVersion) ? "?" : oppVersion;
            string mine = string.IsNullOrEmpty(myVersion) ? "?" : myVersion;
            string min = string.IsNullOrEmpty(effectiveMin) ? "?" : effectiveMin;
            switch (verdict)
            {
                case PcsrVersionVerdict.ProtocolMismatch:
                    return CsrLoc.T("status.version_protocol_block", theirs, mine);
                case PcsrVersionVerdict.PluginMismatch:
                    return CsrLoc.T("status.version_plugin_block", theirs, mine);
                case PcsrVersionVerdict.BelowMinimum:
                    return CsrLoc.T("status.version_below_min_block", min, mine);
                case PcsrVersionVerdict.Unknown:
                    return CsrLoc.T("status.version_unknown_block", mine);
                default:
                    return null;
            }
        }
    }
}
