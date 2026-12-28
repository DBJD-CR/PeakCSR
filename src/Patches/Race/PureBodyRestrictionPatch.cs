using System.Collections.Generic;
using HarmonyLib;
using Peak;
using Photon.Pun;
using UnityEngine;

namespace PeakCSR
{
    // 纯体术行为限制: 禁止开启行李箱/复活雕像, 宝石与护符只可拾取不可激活
    //
    // 层级:
    //   本地交互入口 (Interact_CastFinished) 拦截: 玩家根本按不下去
    //   房主生成入口 (OpenLuggageRPC / ScoutStatue 之外的箱子) 拦截: 绕过本地客户端也刷不出战利品
    //   宝石使用入口 (AmuletBase.ToggleGem / Action_HealingGem) 拦截: 保留拾取与放入雕像换信物
    internal static class PureBodyGuard
    {
        public static bool Block(string what, Vector3 position, string detail = "")
        {
            if (!PureBodyPolicy.IsActive()) return false;
            if (DiagOnce.First("purebody.block." + what))
            {
                PcsrLog.LogInfo("[PeakCSR] 纯体术规则拦截: " + what
                    + (string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")")
                    + " 坐标=(" + position.x.ToString("F0") + "," + position.y.ToString("F0")
                    + "," + position.z.ToString("F0") + ")");
            }
            return true;
        }
    }

    // 行李箱 / 复活雕像交互入口
    [HarmonyPatch(typeof(Luggage), "Interact_CastFinished")]
    public static class PureBodyLuggageInteractPatch
    {
        public static bool Prefix(Luggage __instance, Character interactor)
        {
            if (!PureBodyPolicy.IsActive()) return true;
            if (__instance == null) return true;
            return !PureBodyGuard.Block("open_chest", __instance.transform.position,
                __instance.gameObject != null ? __instance.gameObject.name : "");
        }
    }

    // 复活雕像 (继承自 Luggage) 单独覆盖了 Interact_CastFinished, 一并拦截
    [HarmonyPatch(typeof(RespawnChest), "Interact_CastFinished")]
    public static class PureBodyRespawnChestInteractPatch
    {
        public static bool Prefix(RespawnChest __instance, Character interactor)
        {
            if (!PureBodyPolicy.IsActive()) return true;
            if (__instance == null) return true;
            return !PureBodyGuard.Block("open_statue", __instance.transform.position,
                __instance.gameObject != null ? __instance.gameObject.name : "");
        }
    }

    // 房主端生成闸门: 即使客机绕过本地交互, 箱子 RPC 也刷不出战利品
    [HarmonyPatch(typeof(Luggage), "OpenLuggageRPC")]
    public static class PureBodyLuggageOpenRpcPatch
    {
        public static bool Prefix(Luggage __instance, bool spawnItems)
        {
            if (!spawnItems) return true;
            if (!PureBodyPolicy.IsActive()) return true;
            if (__instance == null) return true;
            return !PureBodyGuard.Block("luggage_spawn_rpc", __instance.transform.position,
                __instance.gameObject != null ? __instance.gameObject.name : "");
        }
    }

    // 护符/宝石激活: 纯体术只允许拾取与放入 ScoutStatue 换信物, 禁止触发能力效果
    [HarmonyPatch(typeof(AmuletBase), "ToggleGem")]
    public static class PureBodyAmuletTogglePatch
    {
        public static bool Prefix(AmuletBase __instance)
        {
            if (!PureBodyPolicy.IsActive()) return true;
            if (__instance == null) return true;
            return !PureBodyGuard.Block("activate_amulet", __instance.transform.position,
                __instance.gameObject != null ? __instance.gameObject.name : "");
        }
    }

    // 护符被动入口: 双跳/回血/无限体力都靠 behaviorEnabled 驱动, 纯体术下强制关闭
    [HarmonyPatch(typeof(ItemPocketBehaviorInstanceBase), nameof(ItemPocketBehaviorInstanceBase.behaviorEnabled), MethodType.Getter)]
    public static class PureBodyPocketBehaviorEnabledPatch
    {
        public static bool Prefix(ref bool __result)
        {
            if (!PureBodyPolicy.IsActive()) return true;
            __result = false;
            return false;
        }
    }

    // 网络同步也能把 PowerEnabled 置真, 一并拦截
    [HarmonyPatch(typeof(AmuletBase), "SetGemActive")]
    public static class PureBodyAmuletSetActivePatch
    {
        public static bool Prefix(bool active)
        {
            if (!active) return true;
            if (!PureBodyPolicy.IsActive()) return true;
            return false;
        }
    }

    // 所有带护符组件的物品: 纯体术下禁止主副操作, 但拾取与放进雕像不受影响
    internal static class AmuletLookupCache
    {
        private static readonly Dictionary<Item, bool> HasAmulet = new Dictionary<Item, bool>();

        public static bool IsAmulet(Item item)
        {
            bool result;
            if (HasAmulet.TryGetValue(item, out result)) return result;
            result = item != null && item.GetComponent<AmuletBase>() != null;
            if (HasAmulet.Count > 256) HasAmulet.Clear();
            HasAmulet[item] = result;
            return result;
        }
    }

    [HarmonyPatch(typeof(Item), "CanUsePrimary")]
    public static class PureBodyAmuletPrimaryUsePatch
    {
        public static bool Prefix(Item __instance, ref bool __result)
        {
            if (!PureBodyPolicy.IsActive()) return true;
            if (__instance == null || !AmuletLookupCache.IsAmulet(__instance)) return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(Item), "CanUseSecondary")]
    public static class PureBodyAmuletSecondaryUsePatch
    {
        public static bool Prefix(Item __instance, ref bool __result)
        {
            if (!PureBodyPolicy.IsActive()) return true;
            if (__instance == null || !AmuletLookupCache.IsAmulet(__instance)) return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(Action_HealingGem), "RunAction")]
    public static class PureBodyHealingGemPatch
    {
        public static bool Prefix(Action_HealingGem __instance)
        {
            if (!PureBodyPolicy.IsActive()) return true;
            if (__instance == null) return true;
            return !PureBodyGuard.Block("use_healing_gem", __instance.transform.position,
                __instance.gameObject != null ? __instance.gameObject.name : "");
        }
    }

    // 治疗宝石二级使用 (喂给队友) 走 FeederAction, 不调 RunAction, 单独封住
    [HarmonyPatch(typeof(Action_HealingGem), "FeederAction")]
    public static class PureBodyHealingGemFeedPatch
    {
        public static bool Prefix(Action_HealingGem __instance)
        {
            if (!PureBodyPolicy.IsActive()) return true;
            if (__instance == null) return true;
            return !PureBodyGuard.Block("feed_healing_gem", __instance.transform.position,
                __instance.gameObject != null ? __instance.gameObject.name : "");
        }
    }

    [HarmonyPatch(typeof(Action_StrangeGem), "RunAction")]
    public static class PureBodyStrangeGemPatch
    {
        public static bool Prefix(Action_StrangeGem __instance)
        {
            if (!PureBodyPolicy.IsActive()) return true;
            if (__instance == null) return true;
            return !PureBodyGuard.Block("use_strange_gem", __instance.transform.position,
                __instance.gameObject != null ? __instance.gameObject.name : "");
        }
    }

    // 超级跳护符走 Action_SuperJumpAmulet, 不经过 AmuletBase.ToggleGem, 单独拦截
    [HarmonyPatch(typeof(Action_SuperJumpAmulet), "RunAction")]
    public static class PureBodySuperJumpAmuletPatch
    {
        public static bool Prefix(Action_SuperJumpAmulet __instance)
        {
            if (!PureBodyPolicy.IsActive()) return true;
            if (__instance == null) return true;
            return !PureBodyGuard.Block("use_super_jump_amulet", __instance.transform.position,
                __instance.gameObject != null ? __instance.gameObject.name : "");
        }
    }

    // 克隆护符走 Action_CloneSelectedItem, 同样单独拦截
    [HarmonyPatch(typeof(Action_CloneSelectedItem), "RunAction")]
    public static class PureBodyCloneAmuletPatch
    {
        public static bool Prefix(Action_CloneSelectedItem __instance)
        {
            if (!PureBodyPolicy.IsActive()) return true;
            if (__instance == null) return true;
            return !PureBodyGuard.Block("use_clone_amulet", __instance.transform.position,
                __instance.gameObject != null ? __instance.gameObject.name : "");
        }
    }

}
