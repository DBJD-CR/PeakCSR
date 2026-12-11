using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Peak;
using Photon.Pun;

namespace PeakCSR
{
    // 单群系冲刺在天阶 4~7 补回顶峰信号棒
    //
    // 只放行 EndgameFlareSpawner 这一处, 不改 shouldSpawnFlare:
    //   DestroyFlareDuringAscentChallenge 仍按原版销毁地图上的信号棒,
    //   天阶难度不会被实质削弱, 只是保证顶峰一定有收尾道具。
    //
    // 只对 route 4 (火山槽位/雾沼/城塞变体) 生效
    [HarmonyPatch(typeof(EndgameFlareSpawner), "TrySpawnItems")]
    public static class EndgameFlareSpawnerPatch
    {
        // 基类实现: 保留 belowAscentRequirement / 玩家数 / 存量追踪等原有约束
        private static readonly MethodInfo BaseTrySpawn =
            typeof(SingleItemSpawner).GetMethod("TrySpawnItems");

        // 没有出口篝火、必须爬到顶峰完赛的路线 (与 RankedPeakGateway.IsSummitRoute 同义)
        private const int SummitOnlyRoute = 4;

        // 原版开始不生成信号棒的天阶
        private const int FlareCutoffAscent = 4;

        // 返回 true 走原版, 返回 false 表示结果已由本前缀给出
        public static bool Prefix(EndgameFlareSpawner __instance, ref List<PhotonView> __result)
        {
            try
            {
                // 原版本来就允许生成时不要插手
                if (Ascents.shouldSpawnFlare) return true;
                if (!ShouldRestoreFlare()) return true;
                if (BaseTrySpawn == null) return true;

                __result = BaseTrySpawn.Invoke(__instance, null) as List<PhotonView>;
                if (__result == null) __result = new List<PhotonView>();
                return false;
            }
            catch
            {
                // 任何异常都退回安全结果: 不生成也不崩
                __result = new List<PhotonView>();
                return false;
            }
        }

        private static bool ShouldRestoreFlare()
        {
            // 只有 PCSR 排位房才补: 大厅菜单、练习离线局保持原版
            if (!PcsrLiveRaceGate.IsPcsrRoom()) return false;
            // 生成只在房主端发生, 非房主交给原版
            if (!PhotonNetwork.IsMasterClient) return false;

            try
            {
                if (!RunSettings.isMiniRun) return false;
                // MiniRunBiome 是 0 起的群系下标, route = 下标 + 1
                if (RunSettings.GetValue(RunSettings.SETTINGTYPE.MiniRunBiome) + 1 != SummitOnlyRoute) return false;

                int ascent = Ascents.currentAscent;
                return ascent >= FlareCutoffAscent && ascent < SprintRoutePool.NadirRequiredAscent;
            }
            catch
            {
                return false;
            }
        }
    }
}
