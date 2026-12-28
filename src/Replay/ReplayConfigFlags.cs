namespace PeakCSR
{
    // 回放录制与上传默认全量开启, 不对外暴露配置开关给玩家
    internal static class ReplayConfigFlags
    {
        public static bool RecordingEnabled { get { return true; } }
        public static bool UploadEnabled { get { return true; } }
    }
}
