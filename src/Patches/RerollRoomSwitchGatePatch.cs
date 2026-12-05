using System;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;

namespace PeakCSR
{
    // 换图切房时的实时连接延迟闸门
    //
    // 房主在迁移窗口内发起的"切到另一个房号"请求先挂起, 等重发窗口跑完再真正执行
    public static class RerollRoomSwitchGate
    {
        private static string _pendingCode;
        private static float _releaseAt = -1f;
        private static bool _logged;

        public static bool HasPending { get { return !string.IsNullOrEmpty(_pendingCode); } }

        // 这次 Connect 该不该挂起
        public static bool ShouldDefer(string inviteCode)
        {
            try
            {
                if (string.IsNullOrEmpty(inviteCode)) return false;
                MatchCoordinator mc = MatchCoordinator.Instance;
                if (mc == null) return false;
                MatchSession s = mc.CurrentSession;
                if (s == null) return false;
                // 只有迁移窗口内才挂起; 平时切房必须立刻生效
                if (!s.RerollMigrating) return false;
                // 加入方走的是先退房再进房, 旧 socket 本来就该断, 不需要延迟
                if (!mc.Gateway.IsHost) return false;
                // 与当前会话房号相同的是旧房重连, 不拦
                if (!string.IsNullOrEmpty(s.InviteCode)
                    && string.Equals(s.InviteCode, inviteCode, StringComparison.OrdinalIgnoreCase)) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // 挂起请求, 并在窗口结束后放行
        public static void Defer(string inviteCode, float holdSeconds)
        {
            _pendingCode = inviteCode;
            float until = UnityEngine.Time.realtimeSinceStartup + holdSeconds;
            if (until > _releaseAt) _releaseAt = until;
            if (!_logged)
            {
                _logged = true;
                PcsrLog.LogInfo("[PeakCSR] 换图切房已挂起, 先保住旧实时通道把新房号送达: "
                    + inviteCode + ", 约 " + holdSeconds.ToString("F1") + "s 后切换。");
            }
        }

        // 由 RerollVoteManager.Tick 低频驱动
        public static void Tick()
        {
            if (string.IsNullOrEmpty(_pendingCode)) return;
            if (UnityEngine.Time.realtimeSinceStartup < _releaseAt) return;
            Release("重发窗口结束");
        }

        // 立刻放行挂起的切换
        public static void Release(string reason)
        {
            string code = _pendingCode;
            _pendingCode = null;
            _releaseAt = -1f;
            if (string.IsNullOrEmpty(code)) return;
            _logged = false;
            try
            {
                PcsrLog.LogInfo("[PeakCSR] 放行换图切房 [" + code + "] (" + reason + ")。");
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn != null) conn.Connect(code);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 放行换图切房异常: " + ex.Message);
            }
        }

        // 迁移失败/放弃时清空, 避免残留请求在下一局突然生效
        public static void Clear()
        {
            _pendingCode = null;
            _releaseAt = -1f;
            _logged = false;
        }
    }

    // 挂点: RaceLiveConnection.Connect(string inviteCode)
    [HarmonyPatch(typeof(RaceLiveConnection), "Connect")]
    public static class RerollRoomSwitchGatePatch
    {
        public static bool Prefix(string inviteCode)
        {
            try
            {
                if (!RerollRoomSwitchGate.ShouldDefer(inviteCode)) return true;
                // 重发窗口就是留给旧 socket 的, 用同一时长做挂起时长
                RerollRoomSwitchGate.Defer(inviteCode, MatchSession.RerollRoomResendWindowSeconds);
                return false;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 换图切房闸门异常, 本次放行: " + ex.Message);
                return true;
            }
        }
    }
}
