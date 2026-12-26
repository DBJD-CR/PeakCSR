namespace PeakCSR
{
    // 云端 match_integrity 单行记录投影: 用于战报回看展示本机/对手上报的异常标记
    public sealed class CloudIntegrityEntry
    {
        public string SubmitterSteamId = "";
        public bool IsSelf;
        public string Reason = "";
        public string ExploitKinds = "";
        public string ConsoleSamples = "";
        public bool Suspicious;
        public bool Blocking;
        public double ClockRatio = 1.0;
        public int FlaggedTicks;
        public int TotalTicks;
    }
}
