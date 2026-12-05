using System;
using HarmonyLib;

namespace PeakCSR
{
    // 主动退出宣告补丁: 玩家 ESC -> 返回主菜单 (确认退出) 时, 抢在断线之前广播 LEAVE 包
    [HarmonyPatch(typeof(PauseMenuMainPage), "Quit")]
    public static class LeaveProtocolPatch
    {
        public static void Prefix()
        {
            try
            {
                // 静态闸门: 只在 PCSR 对局内生效, 绝不干扰普通 RANKED 联机
                if (!MatchCoordinator.IsCurrentPeakCsrMatch()) return;

                MatchCoordinator mc = MatchCoordinator.Instance;
                if (mc == null) return;
                mc.AnnounceVoluntaryLeave();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 主动退出宣告失败 (不影响退出本身): " + ex.Message);
            }
        }
    }
}
