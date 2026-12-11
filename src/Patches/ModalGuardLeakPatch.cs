using System;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;

namespace PeakCSR
{
    // 观战结束后聊天按键(Y)失灵的状态泄漏修复
    internal static class ModalGuardLeak
    {
        private static float _nextCheck;
        private static int _lastOpenCount = -1;
        private static bool _warned;

        // 清理分两级, 依据是"这个脏值有没有可能来自合法流程"
        private static bool ClearTextInput(string why)
        {
            if (!ModalGuard.TextInputActive) return false;
            if (LiveChatOverlay.TypingActive) return false;
            ModalGuard.TextInputActive = false;
            Warn(why + "/文本输入");
            return true;
        }

        private static bool ClearKeyCapture(string why)
        {
            if (!ModalGuard.CapturingKey) return false;
            ModalGuard.CapturingKey = false;
            Warn(why + "/按键捕获");
            return true;
        }

        private static void Warn(string why)
        {
            if (_warned) return;
            _warned = true;
            PcsrLog.LogWarning("[PeakCSR] 对话框状态残留已清理 (" + why + "), 聊天按键恢复正常。");
        }

        // 滚动巡检: 只清 TextInputActive
        public static void SweepLight(string why)
        {
            try
            {
                if (ModalGuard.AnyOpen) return;
                ClearTextInput(why);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("modalg.leak"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 对话框状态清理异常: " + DiagOnce.Describe(ex, "modalg.leak"));
                }
            }
        }

        // 观战已确定退出的时刻: 两级都清
        public static void SweepFull(string why)
        {
            try
            {
                if (ModalGuard.AnyOpen) return;
                ClearTextInput(why);
                ClearKeyCapture(why);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("modalg.leak.full"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 对话框状态彻底清理异常: " + DiagOnce.Describe(ex, "modalg.leak.full"));
                }
            }
        }

        // 记录一次模态基数, 便于日志确认是否真的漂了
        public static void NoteOpenCount(string where)
        {
            try
            {
                int count = Traverse.Create(typeof(ModalGuard))
                    .Field("_openCount").GetValue<int>();

                if (_lastOpenCount >= 0 && count != _lastOpenCount)
                {
                    PcsrLog.LogInfo("[PeakCSR] 模态计数 " + _lastOpenCount + " -> " + count + " (" + where + ")。");
                }
                _lastOpenCount = count;
            }
            catch { }
        }

        public static void Reset()
        {
            _lastOpenCount = -1;
            _nextCheck = 0f;
        }

        // 低频巡检: 只做 TextInputActive 这一级, 绝不碰 CapturingKey
        public static void Tick(string why)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _nextCheck) return;
            _nextCheck = now + 1f;
            SweepLight(why);
        }
    }

    // 观战真正退出的那一刻: 唯一能确定"按键捕获态不该存在"的时机, 两级都清
    [HarmonyPatch(typeof(SpectatorService), "StopWatching")]
    public static class ModalGuardSpectatorStopPatch
    {
        public static void Postfix()
        {
            ModalGuardLeak.SweepFull("观战结束");
            ModalGuardLeak.NoteOpenCount("观战结束");
        }
    }

    [HarmonyPatch(typeof(SpectatorService), "LeaveToMainMenu")]
    public static class ModalGuardSpectatorLeavePatch
    {
        public static void Postfix()
        {
            ModalGuardLeak.SweepFull("离开观战");
            ModalGuardLeak.Reset();
        }
    }

    // 回到局内(参赛视角)后低频兜底, 保证聊天入口是通的
    [HarmonyPatch(typeof(LiveChatOverlay), "Update")]
    public static class ModalGuardChatTickPatch
    {
        public static void Postfix()
        {
            try
            {
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                if (PcsrLiveRaceGate.IsWatchingOthers()) return;
                ModalGuardLeak.Tick("局内巡检");
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("modalg.tick"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 对话框巡检异常: " + DiagOnce.Describe(ex, "modalg.tick"));
                }
            }
        }
    }
}
