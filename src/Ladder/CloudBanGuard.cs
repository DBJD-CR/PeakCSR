using System;

namespace PeakCSR
{
    // 云端封禁状态的本地缓存 (由 LadderSyncService 定时刷新)
    public static class CloudBanGuard
    {
        public static bool Banned;
        public static long BannedUntilMs;
        public static string Reason = "";

        public static bool IsActive
        {
            get
            {
                if (!Banned) return false;
                if (BannedUntilMs > 0 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= BannedUntilMs)
                {
                    return false;
                }
                return true;
            }
        }

        public static void Set(bool banned, long untilMs, string reason)
        {
            Banned = banned;
            BannedUntilMs = untilMs;
            Reason = reason ?? "";
        }

        // 解封时间描述: permanent 或本地时间
        public static string Describe()
        {
            if (BannedUntilMs <= 0) return CsrLoc.T("status.banned_permanent");
            return CsrLoc.T("status.banned_until", CloudLadderClient.FormatHistoryClock(BannedUntilMs));
        }
    }
}
