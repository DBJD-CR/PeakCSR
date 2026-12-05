using System;
using HarmonyLib;
using RankedPeak.Timer;

namespace PeakCSR
{
    // 硬拦赛中的计时器重置
    //
    // RANKED 把 SoftReset 绑在 Controls/RunResetKey 上 (默认 None, 玩家可自设),
    // 触发后执行: 分段全清 + 起点拉到当前帧 + RunSentinel.AbortRun (完整性摘要作废)。
    // 在 PCSR 房内这三件事都是致命的:
    //   - 起点的重置直接让完赛用时被截短, 而 ArbitratePeak 就是比这个数
    //   - 分段清空会让战报与上送云端的 mySplits 退化成只剩终段
    //   - Sentinel 一旦 _watching=false, SealRun 直接返回 null, 本轮反作弊证据链变空
    //
    // 观战者与练习局不拦: 前者重置自己的空计时器无害, 后者根本不计分
    // 只在 Running / WaitingForInput 两个状态下拒绝, 结算后的重构不受影响
    [HarmonyPatch(typeof(RaceTimer), "SoftReset")]
    public static class RaceTimerResetGuardPatch
    {
        private static bool _logged;

        public static bool Prefix(RaceTimer __instance)
        {
            try
            {
                if (__instance == null) return true;
                if (!PcsrLiveRaceGate.IsRacerView()) return true;

                TimerState st = __instance.State;
                if (st != TimerState.Running && st != TimerState.WaitingForInput) return true;

                if (!_logged)
                {
                    _logged = true;
                    PcsrLog.LogWarning("[PeakCSR] 已拦截赛中的计时器重置 (状态 " + st
                        + ")：PCSR 对局不允许清零用时或清空分段。");
                }
                return false;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 计时器重置拦截补丁异常: " + ex.Message);
                return true;
            }
        }
    }
}
