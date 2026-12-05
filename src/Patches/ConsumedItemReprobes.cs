using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Photon.Pun;
using UnityEngine;

namespace PeakCSR
{
    // 不可能出现的状态是"终结之后复活":
    //   正常流程 Consume 走完, 这份实例数据彻底作废, 不会再变成地面实体或持有物
    //   竞态复制出来的那份携带同一个 guid, 一旦落地或被抓起来就命中
    //
    // 先放行并记账, 等 Consume 在窗口内到达就判定为竞态, 销毁刚生成的实体
    public static class ConsumedItemReprobes
    {
        // Item.Consume 是 RpcTarget.All, 每台机器都会收到, 每台机器都能记到
        [HarmonyPatch(typeof(Item), "Consume")]
        public static class ConsumeMarkPatch
        {
            public static void Prefix(Item __instance, int consumerID)
            {
                try
                {
                    if (__instance == null || __instance.data == null) return;
                    if (!MatchCoordinator.IsCurrentCsrRun()) return;

                    Guid guid = __instance.data.guid;

                    // 可信的两种情形, 任一成立即可:
                    //   1) 这台机器就是物品持有者 (本地直接调用 ConsumeDelayed, 走 All 广播)
                    //   2) consumerID 与该物品的持有者吻合
                    // 站不住脚的那条降级为观察, 防止有人替别人的实例号发广播栽赃
                    bool trusted = false;
                    try
                    {
                        Character holder = __instance.holderCharacter;
                        if (holder != null && holder.photonView != null)
                        {
                            if (holder.photonView.IsMine) trusted = true;
                            else if (consumerID != -1 && holder.photonView.ViewID == consumerID) trusted = true;
                        }
                    }
                    catch
                    {
                    }

                    ConsumedItemLedger.MarkConsumed(guid, trusted);

                    // 房主端在此刻做竞态回收
                    if (PhotonNetwork.IsMasterClient)
                    {
                        MasterRecovery(__instance, guid, trusted);
                    }
                }
                catch
                {
                }
            }
        }

        // 房主端: 该 guid 刚被放行过丢弃请求, 紧接着又被 Consume, 就是竞态
        private static void MasterRecovery(Item consumer, Guid guid, bool trusted)
        {
            try
            {
                if (!ConsumedItemLedger.WasDroppedRecently(guid)) return;

                // 必须排除正在消费的那一份: 两者 guid 相同, 误删它会当场 NPE
                Item live = FindLiveItem(guid, consumer);
                if (live == null) return;

                Vector3 at = live.transform.position;

                if (trusted)
                {
                    ExploitGuard.ReportHard("consume_drop_race_master", at,
                        "房主端已销毁复制品 实例号 " + guid.ToString("N").Substring(0, 8));
                }
                else
                {
                    ExploitGuard.ReportSoft("consume_drop_race_master_untrusted", at,
                        "来源存疑 实例号 " + guid.ToString("N").Substring(0, 8));
                }

                // 只在房主端销毁: 房主是生成方, 也只有它有销毁权限
                // Destroy 是 Photon 广播, 各端对应的实体一并消失, 不留幻影
                PhotonNetwork.Destroy(live.gameObject);
            }
            catch
            {
            }
        }

        // 在全部存活实体里找 guid 相符且不在背包里的那一份
        // 排除 InBackpack: 被复制的实例数据若恰好被塞进背包, 那是另一条路径,
        // 由再现检测负责, 这里不越界处理
        private static Item FindLiveItem(Guid guid, Item exclude)
        {
            try
            {
                List<Item> items = Item.ALL_ITEMS;
                if (items == null) return null;

                for (int i = 0; i < items.Count; i++)
                {
                    Item it = items[i];
                    if (it == null) continue;
                    if (ReferenceEquals(it, exclude)) continue;
                    if (it.data == null) continue;
                    if (it.data.guid != guid) continue;
                    if (it.itemState == ItemState.InBackpack) continue;
                    return it;
                }
            }
            catch
            {
            }
            return null;
        }

        // 新物件完成初始化
        [HarmonyPatch(typeof(Item), "Start")]
        public static class ItemStartProbePatch
        {
            public static void Postfix(Item __instance)
            {
                try
                {
                    if (__instance == null || __instance.data == null) return;
                    ConsumedItemLedger.ObserveLive(__instance.data.guid, "地面实体",
                        __instance.transform.position);
                }
                catch
                {
                }
            }
        }

        // 实例数据到达后复核: 跨端同步、背包取出、投放到场景都走这里
        // 这是覆盖面最广的一个探针, 多数复制品在这里被抓住
        [HarmonyPatch(typeof(Item), "SetItemInstanceDataRPC")]
        public static class InstanceDataProbePatch
        {
            public static void Postfix(Item __instance)
            {
                try
                {
                    if (__instance == null || __instance.data == null) return;
                    if (!MatchCoordinator.IsCurrentCsrRun()) return;
                    ConsumedItemLedger.ObserveLive(__instance.data.guid, "同步实体",
                        __instance.transform.position);
                }
                catch
                {
                }
            }
        }

        // 本地生成手持物件: EquipSlot / RPC_SpawnItemInHandMaster
        // 这里按方法名取全部重载, 只挂参数前缀匹配的那一个。
        [HarmonyPatch]
        public static class HandItemProbePatch
        {
            public static MethodBase TargetMethod()
            {
                return FindByParamPrefix("Instantiate", typeof(string), typeof(Vector3), typeof(Quaternion));
            }

            public static void Postfix(ref GameObject __result)
            {
                try
                {
                    if (__result == null) return;
                    if (!MatchCoordinator.IsCurrentCsrRun()) return;
                    Item item = __result.GetComponent<Item>();
                    if (item == null || item.data == null) return;
                    ConsumedItemLedger.ObserveLive(item.data.guid, "手持实体",
                        item.transform.position);
                }
                catch
                {
                }
            }
        }

        // 房主把物件投放到场景: DropItemRpc 内部走的就是这条
        // 同上: InstantiateItemRoom 实际还带 warnIfNotHost 可选参数
        [HarmonyPatch]
        public static class RoomItemProbePatch
        {
            public static MethodBase TargetMethod()
            {
                return FindByParamPrefix("InstantiateItemRoom", typeof(string), typeof(Vector3), typeof(Quaternion));
            }

            public static void Postfix(ref GameObject __result)
            {
                try
                {
                    if (__result == null) return;
                    if (!MatchCoordinator.IsCurrentCsrRun()) return;
                    Item item = __result.GetComponent<Item>();
                    // 生成瞬间实例数据往往还没同步, 有数据才判
                    if (item == null || item.data == null) return;
                    ConsumedItemLedger.ObserveLive(item.data.guid, "场景实体",
                        item.transform.position);
                }
                catch
                {
                }
            }
        }

        // 按方法名 + 参数前缀找唯一重载
        // 返回值不是 GameObject 的重载 (例如返回 void) 一律排除, Postfix 靠它取结果
        internal static MethodBase FindByParamPrefix(string name, params Type[] prefix)
        {
            try
            {
                MethodInfo[] all = typeof(PhotonNetwork).GetMethods(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                for (int i = 0; i < all.Length; i++)
                {
                    MethodInfo m = all[i];
                    if (!string.Equals(m.Name, name, StringComparison.Ordinal)) continue;
                    if (m.ReturnType != typeof(GameObject)) continue;

                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length < prefix.Length) continue;

                    bool ok = true;
                    for (int k = 0; k < prefix.Length; k++)
                    {
                        if (ps[k].ParameterType != prefix[k]) { ok = false; break; }
                    }
                    if (ok) return m;
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 探针目标定位失败 " + name + ": " + ex.Message);
            }
            return null;
        }
    }

    // 房主端: 记住"这个 guid 刚被放行过丢弃请求"
    [HarmonyPatch(typeof(CharacterItems), "DropItemRpc")]
    public static class ConsumeDropMasterWatchPatch
    {
        public static bool Prefix(ItemInstanceData itemInstanceData)
        {
            try
            {
                if (itemInstanceData == null) return true;
                if (!PhotonNetwork.IsMasterClient) return true;
                if (!MatchCoordinator.IsCurrentCsrRun()) return true;

                // 已终结的实例数据又被请求生成, 在生成之前直接拒绝
                // 覆盖"请求到达时台账里已有记录"的情形 (重连重放、二次触发)
                if (ConsumedItemLedger.IsConsumed(itemInstanceData.guid))
                {
                    ExploitGuard.ReportHard("consume_drop_race_master_blocked",
                        Vector3.zero,
                        "房主端拒绝生成已消耗实例 实例号 "
                        + itemInstanceData.guid.ToString("N").Substring(0, 8));
                    // 整体跳过: 不实例化任何物件, 也不清空槽位, 保持房主侧账目干净
                    return false;
                }

                // 放行时记账, 供 Consume 到达时做竞态判定
                ConsumedItemLedger.MarkDropRequest(itemInstanceData.guid);
                return true;
            }
            catch
            {
                return true;
            }
        }
    }
}
