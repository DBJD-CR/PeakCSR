using System;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Ui;

namespace PeakCSR
{
    // 房级 ghostsVisible 打开之后, 参赛者本地会多出两条绕过 LiveGhostManager 的泄露路径
    // LiveGhostManager 那条由 SpectatorVisibilityPatch 的 A3/A4 压住, 这里补上另外两条
    // 对手摆放物 (绳索/锚/藤蔓/气球) 的建卡入口
    // 只拦"别人放的", 自己的与回放录制槽原样放行
    [HarmonyPatch(typeof(GhostPlacements), "OnPlaced")]
    public static class RivalPlacementHiddenPatch
    {
        private static bool _logged;

        public static bool Prefix(byte slot)
        {
            try
            {
                if (slot == byte.MaxValue) return true;
                if (!PcsrLiveRaceGate.IsRacerView()) return true;

                RaceLiveConnection conn = RaceLiveConnection.Instance;
                int mySlot = conn != null ? conn.MySlot : -1;
                if (mySlot >= 0 && slot == (byte)mySlot) return true;

                if (!_logged)
                {
                    _logged = true;
                    PcsrLog.LogInfo("[PeakCSR] 观战可见性: 参赛者视角已拦截对手摆放物可视化。");
                }
                return false;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.leak.place"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 对手摆放物拦截补丁异常: " + DiagOnce.Describe(ex, "spectator.leak.place"));
                }
                return true;
            }
        }
    }

    // 观战期不该由 F 触发计时器起步
    //
    // 判据必须同时满足"PCSR 房 + 正在看别人", 两个条件任一不成立就立刻放行
    [HarmonyPatch(typeof(TimerOverlay), "ControlInputDetected")]
    public static class SpectatorTimerInputGuardPatch
    {
        public static bool Prefix(ref bool __result)
        {
            try
            {
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return true;
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return true;
                __result = false;
                return false;
            }
            catch (Exception ex)
            {
                // 每帧检测一次输入, 必须一次性输出
                if (DiagOnce.First("spectator.leak.input"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战输入屏蔽补丁异常: " + DiagOnce.Describe(ex, "spectator.leak.input"));
                }
                return true;
            }
        }
    }

    // 观战收尾把对话框状态带脏时, 顺手清一次
    [HarmonyPatch(typeof(TimerOverlay), "Update")]
    public static class SpectatorStaleModalGuardPatch
    {
        public static void Postfix()
        {
            try
            {
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                ModalGuardLeak.Tick("计时器巡检");
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.leak.modal"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 对话框兜底巡检异常: " + DiagOnce.Describe(ex, "spectator.leak.modal"));
                }
            }
        }
    }
}
