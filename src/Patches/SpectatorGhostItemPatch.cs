using System;
using HarmonyLib;
using RankedPeak.Live;
using UnityEngine;

namespace PeakCSR
{
    // 观战端显示选手手持物品
    //
    // RANKED 的 LiveGhostManager.Render 里有一处硬编码:
    //   bool flag3 = 到 localCharacter 的距离 <= 50f;
    //   ghost.ItemObject.SetActive(flag3);
    // MaxVisible / RenderDistance 都给观战态开了口子 (int.MaxValue / float.MaxValue),
    // 唯独这条 50 米判定没开, 而且距离基准是 localCharacter (观战时留在原地的躯壳),
    // 所以远一点的选手手里就是空的
    internal static class SpectatorItemVisibility
    {
        // 观战态把"手持物距离判定"抬成恒真
        public static bool ForceVisible()
        {
            return PcsrLiveRaceGate.IsWatchingOthers();
        }
    }

    [HarmonyPatch(typeof(LiveGhostManager), "Render")]
    public static class SpectatorGhostItemPatch
    {
        private static bool _logged;

        public static void Prefix(out bool __state)
        {
            // 前缀只用来记录本帧是否为观战态, 供收尾判断
            __state = SpectatorItemVisibility.ForceVisible();
        }

        public static void Postfix(LiveGhostManager __instance, bool __state)
        {
            try
            {
                if (!__state || __instance == null) return;

                GameObjects(out int revived, __instance);
                if (revived > 0 && !_logged)
                {
                    _logged = true;
                    PcsrLog.LogInfo("[PeakCSR] 观战可见性: 已解除手持物品的近距离显示限制。");
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.item"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战手持物品补丁异常: " + DiagOnce.Describe(ex, "spectator.item"));
                }
            }
        }

        // 遍历私有 _ghosts, 把被 50 米判定关掉的 ItemObject 点亮
        private static void GameObjects(out int revived, LiveGhostManager mgr)
        {
            revived = 0;

            object ghosts = Traverse.Create(mgr).Field("_ghosts").GetValue();
            System.Collections.IDictionary dict = ghosts as System.Collections.IDictionary;
            if (dict == null) return;

            foreach (System.Collections.DictionaryEntry pair in dict)
            {
                object ghost = pair.Value;
                if (ghost == null) continue;

                GameObject item = Traverse.Create(ghost).Field("ItemObject").GetValue<GameObject>();
                if (item == null || item.activeSelf) continue;

                item.SetActive(true);
                revived++;
            }
        }
    }
}
