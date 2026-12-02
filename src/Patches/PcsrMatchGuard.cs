using PeakCSR.Practice;

namespace PeakCSR
{
    // PCSR 内部动作的授权窗
    //
    // 补丁层必须能区分"PCSR 自己发起"和"玩家绕过 PCSR 面板手动发起"
    public static class PcsrInternalAction
    {
        private static int _depth;

        public static bool IsActive { get { return _depth > 0; } }

        public static void Begin()
        {
            _depth++;
        }

        public static void End()
        {
            if (_depth > 0) _depth--;
        }
    }

    // 匹配流程进行中的统一判据
    //
    // 用途: 拦下"匹配期间跑到原版实时竞速里自己开一局"这类绕过行为
    public static class PcsrMatchGuard
    {
        // 会话仍处在匹配或对局阶段 (Idle / Finished 之外都算)
        public static bool IsSessionActive
        {
            get
            {
                MatchSession s = CurrentSession;
                if (s == null) return false;
                return s.State != CsMatchState.Idle && s.State != CsMatchState.Finished;
            }
        }

        public static bool IsPcsrRoom
        {
            get
            {
                try { return PcsrLiveRaceGate.IsPcsrRoom(); }
                catch { return false; }
            }
        }

        // 会话取值统一走这里: 练习模式下不套排位规则
        private static MatchSession CurrentSession
        {
            get
            {
                try
                {
                    if (PracticeRunFlag.IsActive) return null;
                    MatchCoordinator mc = MatchCoordinator.Instance;
                    return mc != null ? mc.CurrentSession : null;
                }
                catch
                {
                    return null;
                }
            }
        }
    }
}
