using HarmonyLib;

namespace PeakCSR
{
    // 将自身 GUID 加入 ModAllowlistService 白名单判定，防止在 LiveRace 期间被 ModQuarantine 卸载
    // 白名单由 ModAllowlistStore 维护 (内置保底 + 自建源优先在线同步), 这里只豁免 PCSR 自身, 不放行其他模组
    [HarmonyPatch(typeof(RankedPeak.Services.ModAllowlistService), "IsAllowed")]
    public static class QuarantineBypassPatch
    {
        public static void Postfix(string id, ref bool __result)
        {
            if (id == Plugin.PluginGuid)
            {
                __result = true;
            }
        }
    }
}
