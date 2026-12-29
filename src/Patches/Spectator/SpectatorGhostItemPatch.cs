using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Tracking;
using UnityEngine;
using UnityEngine.Rendering;

namespace PeakCSR
{
    // 观战端显示选手手持物品:
    // 1) 解除 RANKED Render 中到 localCharacter <= 50m 的 ItemObject 激活限制, 让原生 LateUpdateCore 继续驱动 IK 与持物位姿;
    // 2) 对当前附着跟随的选手, 用 GhostItemTrack.CreateVisual(prefab, null) 克隆一份原始材质道具跟随原 ItemObject,
    //    隐藏原克隆的 Renderer 并把透明度应用为 PCSR 五档配置, 避免 GhostItemOpacity=0.6 或非 RealLook 染色材质
    internal static class SpectatorItemVisibility
    {
        public static bool ForceVisible()
        {
            return PcsrLiveRaceGate.IsWatchingOthers();
        }
    }

    internal static class SpectatorHeldItemOverride
    {
        private sealed class OverrideEntry
        {
            public GameObject SourceItem;
            public ushort ItemId = ushort.MaxValue;
            public GameObject Clone;
            public readonly List<Material> Materials = new List<Material>();
            public readonly List<Material> TintMaterials = new List<Material>();
            public readonly List<Color> DefaultTints = new List<Color>();
            public readonly List<Renderer> HiddenSourceRenderers = new List<Renderer>();
            public float AppliedOpacity = -1f;
            public int AppliedCook = -1;
            public int SourceRendererScanAt = -1;
        }

        private static readonly Dictionary<byte, OverrideEntry> Entries = new Dictionary<byte, OverrideEntry>();
        private static readonly List<byte> RemoveBuffer = new List<byte>();
        private static System.Reflection.FieldInfo _ghostsFi;
        private static System.Reflection.FieldInfo _itemObjFi;
        private static System.Reflection.FieldInfo _heldPrefabFi;
        private static System.Reflection.FieldInfo _shownItemFi;
        private static System.Reflection.FieldInfo _frameVisibleFi;
        private static System.Reflection.FieldInfo _modelFi;
        private static System.Collections.IDictionary _ghostsDictCache;
        private static LiveGhostManager _dictOwner;
        private static readonly int OpacityId = Shader.PropertyToID("_Opacity");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static Transform _holder;

        public static float ConfigOpacity
        {
            get
            {
                try
                {
                    Plugin p = Plugin.Instance;
                    if (p != null && p.SpectatorFirstPersonItemOpacity != null)
                        return Mathf.Clamp(p.SpectatorFirstPersonItemOpacity.Value, 0.2f, 1f);
                }
                catch { }
                return 1f;
            }
        }

        public static bool TryGetFollowedSlot(out byte slot)
        {
            slot = 0;
            try
            {
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return false;
                SpectatorService spec = SpectatorService.Instance;
                if (spec == null || !spec.Active || !spec.Attached) return false;
                string steamId = spec.FollowSteamId;
                if (string.IsNullOrEmpty(steamId)) return false;

                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn == null || conn.PeerSteamIds == null) return false;
                foreach (KeyValuePair<byte, string> pair in conn.PeerSteamIds)
                {
                    if (!string.Equals(pair.Value, steamId, StringComparison.Ordinal)) continue;
                    slot = pair.Key;
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static void Tick(LiveGhostManager mgr)
        {
            if (mgr == null) return;

            byte targetSlot;
            bool active = TryGetFollowedSlot(out targetSlot);

            // 清理已不在跟随集合里的槽位覆盖 (复用静态缓冲, 不每帧分配 List)
            RemoveBuffer.Clear();
            foreach (KeyValuePair<byte, OverrideEntry> kv in Entries)
            {
                if (!active || kv.Key != targetSlot) RemoveBuffer.Add(kv.Key);
            }
            for (int i = 0; i < RemoveBuffer.Count; i++) DestroyEntry(RemoveBuffer[i]);
            RemoveBuffer.Clear();

            if (!active) return;

            try
            {
                if (_ghostsFi == null)
                    _ghostsFi = typeof(LiveGhostManager).GetField("_ghosts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (_dictOwner != mgr)
                {
                    _dictOwner = mgr;
                    _ghostsDictCache = _ghostsFi != null ? _ghostsFi.GetValue(mgr) as System.Collections.IDictionary : null;
                }
                IDictionary dict = _ghostsDictCache;
                if (dict == null || !dict.Contains(targetSlot))
                {
                    DestroyEntry(targetSlot);
                    return;
                }
                object ghost = dict[targetSlot];
                if (ghost == null)
                {
                    DestroyEntry(targetSlot);
                    return;
                }

                if (_itemObjFi == null)
                {
                    var gt = ghost.GetType();
                    const System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                    _itemObjFi = gt.GetField("ItemObject", bf);
                    _heldPrefabFi = gt.GetField("HeldPrefab", bf);
                    _shownItemFi = gt.GetField("ShownItem", bf);
                    _frameVisibleFi = gt.GetField("FrameVisible", bf);
                    _modelFi = gt.GetField("Model", bf);
                }

                GameObject source = _itemObjFi != null ? _itemObjFi.GetValue(ghost) as GameObject : null;
                Item prefab = _heldPrefabFi != null ? _heldPrefabFi.GetValue(ghost) as Item : null;
                ushort itemId = _shownItemFi != null ? (ushort)_shownItemFi.GetValue(ghost) : ushort.MaxValue;
                bool visible = _frameVisibleFi != null && (bool)_frameVisibleFi.GetValue(ghost);
                GhostModel model = _modelFi != null ? _modelFi.GetValue(ghost) as GhostModel : null;

                if (source == null || prefab == null || itemId == ushort.MaxValue || model == null || model.Root == null)
                {
                    DestroyEntry(targetSlot);
                    return;
                }

                OverrideEntry entry;
                bool hasEntry = Entries.TryGetValue(targetSlot, out entry);
                if (hasEntry && (entry.SourceItem != source || entry.ItemId != itemId || entry.Clone == null))
                {
                    DestroyEntry(targetSlot);
                    entry = null;
                    hasEntry = false;
                }

                if (!hasEntry)
                {
                    entry = CreateEntry(source, prefab, itemId);
                    if (entry == null) return;
                    Entries[targetSlot] = entry;
                }

                // 源道具 Renderer 只在换新道具时枚举一次并隐藏; 保留缓存列表防新激活部件
                if (entry.HiddenSourceRenderers.Count == 0 || entry.SourceRendererScanAt != entry.ItemId)
                {
                    Renderer[] srcRends = source.GetComponentsInChildren<Renderer>(true);
                    for (int i = 0; i < srcRends.Length; i++)
                    {
                        Renderer r = srcRends[i];
                        if (r != null && !entry.HiddenSourceRenderers.Contains(r))
                            entry.HiddenSourceRenderers.Add(r);
                    }
                    entry.SourceRendererScanAt = entry.ItemId;
                }
                for (int i = 0; i < entry.HiddenSourceRenderers.Count; i++)
                {
                    Renderer r = entry.HiddenSourceRenderers[i];
                    if (r != null && r.enabled) r.enabled = false;
                }

                Transform srcT = source.transform;
                Transform dstT = entry.Clone.transform;
                Vector3 sp = srcT.position, ss = srcT.lossyScale;
                Quaternion sr = srcT.rotation;
                if ((dstT.position - sp).sqrMagnitude > 0.0000001f || Quaternion.Angle(dstT.rotation, sr) > 0.05f)
                    dstT.SetPositionAndRotation(sp, sr);
                if ((dstT.localScale - ss).sqrMagnitude > 0.000001f)
                    dstT.localScale = ss;

                bool wantActive = visible && source.activeInHierarchy && model.Root.activeInHierarchy;
                if (entry.Clone.activeSelf != wantActive) entry.Clone.SetActive(wantActive);

                float opacity = ConfigOpacity;
                if (Mathf.Abs(entry.AppliedOpacity - opacity) > 0.004f)
                {
                    ApplyOpacity(entry.Materials, opacity);
                    entry.AppliedOpacity = opacity;
                }

                // 3D 手持模型同步烹饪烤色 (_Tint 倍率与 ItemCooking.CookVisually 一致)
                ApplyCookTint(entry, ResolveFollowedItemCook(targetSlot, itemId));
                SpectatorWorldPlacementsBridge.TickAmuletLoopOnHeldItem(source, entry.Clone);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.item.override"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战手持物材质覆盖异常: " + DiagOnce.Describe(ex, "spectator.item.override"));
                }
            }
        }

        private static OverrideEntry CreateEntry(GameObject source, Item prefab, ushort itemId)
        {
            try
            {
                GameObject clone = GhostItemTrack.CreateVisual(prefab, null);
                if (clone == null) return null;
                clone.name = "PeakCSR_FollowedItem_" + itemId;
                if (_holder == null)
                {
                    GameObject go = new GameObject("PeakCSR_SpectatorItems");
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    _holder = go.transform;
                }
                clone.transform.SetParent(_holder, true);

                OverrideEntry entry = new OverrideEntry { SourceItem = source, ItemId = itemId, Clone = clone };
                Renderer[] rends = clone.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < rends.Length; i++)
                {
                    Renderer r = rends[i];
                    if (r == null) continue;
                    r.shadowCastingMode = ShadowCastingMode.Off;
                    r.receiveShadows = true;
                    Material[] shared = r.sharedMaterials;
                    Material[] owned = new Material[shared.Length];
                    for (int j = 0; j < shared.Length; j++)
                    {
                        if (shared[j] == null) continue;
                        Material m = new Material(shared[j]);
                        entry.Materials.Add(m);
                        if (m.HasProperty(TintColorId))
                        {
                            entry.TintMaterials.Add(m);
                            entry.DefaultTints.Add(m.GetColor(TintColorId));
                        }
                        owned[j] = m;
                    }
                    r.sharedMaterials = owned;
                }

                ApplyOpacity(entry.Materials, ConfigOpacity);
                entry.AppliedOpacity = ConfigOpacity;
                return entry;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 创建原始材质手持物失败: " + ex.Message);
                return null;
            }
        }

        private static int ResolveFollowedItemCook(byte slot, ushort itemId)
        {
            try
            {
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                string sid = null;
                if (conn != null && conn.PeerSteamIds != null)
                {
                    string found;
                    if (conn.PeerSteamIds.TryGetValue(slot, out found)) sid = found;
                }
                if (string.IsNullOrEmpty(sid)) return 0;

                int sel;
                SpectatorFuelSync.SlotFuel[] belt;
                SpectatorFuelSync.SlotFuel hand, pack;
                if (!SpectatorFuelSync.TryGetBySteamId(sid, out sel, out belt, out hand, out pack)) return 0;
                if (hand != null && hand.Id == itemId && hand.Cooked > 0) return hand.Cooked;
                if (belt != null)
                {
                    for (int i = 0; i < belt.Length; i++)
                        if (belt[i] != null && belt[i].Id == itemId) return belt[i].Cooked;
                }
            }
            catch { }
            return 0;
        }

        private static void ApplyCookTint(OverrideEntry entry, int cook)
        {
            if (entry == null || entry.TintMaterials.Count == 0 || entry.AppliedCook == cook) return;
            Color mult = cook > 0 ? ItemCooking.GetCookColor(cook) : Color.white;
            for (int i = 0; i < entry.TintMaterials.Count && i < entry.DefaultTints.Count; i++)
            {
                Material m = entry.TintMaterials[i];
                if (m != null) m.SetColor(TintColorId, entry.DefaultTints[i] * mult);
            }
            entry.AppliedCook = cook;
        }

        private static readonly int TintColorId = Shader.PropertyToID("_Tint");

        private static void ApplyOpacity(List<Material> materials, float opacity)
        {
            for (int i = 0; i < materials.Count; i++)
            {
                Material m = materials[i];
                if (m == null) continue;
                if (m.HasProperty(OpacityId))
                {
                    m.SetFloat(OpacityId, opacity);
                }
                else if (m.HasProperty(BaseColorId))
                {
                    Color c = m.GetColor(BaseColorId);
                    c.a = opacity;
                    m.SetColor(BaseColorId, c);
                }
            }
        }

        private static void DestroyEntry(byte slot)
        {
            OverrideEntry entry;
            if (!Entries.TryGetValue(slot, out entry)) return;
            Entries.Remove(slot);
            if (entry == null) return;

            for (int i = 0; i < entry.HiddenSourceRenderers.Count; i++)
            {
                Renderer r = entry.HiddenSourceRenderers[i];
                if (r != null) r.enabled = true;
            }
            entry.HiddenSourceRenderers.Clear();

            if (entry.Clone != null) UnityEngine.Object.Destroy(entry.Clone);
            for (int i = 0; i < entry.Materials.Count; i++)
            {
                if (entry.Materials[i] != null) UnityEngine.Object.Destroy(entry.Materials[i]);
            }
            entry.Materials.Clear();
        }

        public static void ClearAll()
        {
            List<byte> keys = new List<byte>(Entries.Keys);
            for (int i = 0; i < keys.Count; i++) DestroyEntry(keys[i]);
        }
    }

    [HarmonyPatch(typeof(LiveGhostManager), "Render")]
    public static class SpectatorGhostItemPatch
    {
        private static bool _logged;

        public static void Postfix(LiveGhostManager __instance)
        {
            try
            {
                if (!SpectatorItemVisibility.ForceVisible() || __instance == null) return;
                GameObjects(__instance);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.item"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战手持物品补丁异常: " + DiagOnce.Describe(ex, "spectator.item"));
                }
            }
        }

        // 把 50m 外被关掉的 ItemObject 点亮, 供 LateUpdateCore 正常计算持物位姿
        private static FieldInfo _ghostsDictFi, _itemObjFiCached;
        private static System.Collections.IDictionary _dictCache;
        private static LiveGhostManager _dictOwner;

        private static void GameObjects(LiveGhostManager mgr)
        {
            if (_ghostsDictFi == null)
                _ghostsDictFi = typeof(LiveGhostManager).GetField("_ghosts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (_dictOwner != mgr)
            {
                _dictOwner = mgr;
                _dictCache = _ghostsDictFi != null ? _ghostsDictFi.GetValue(mgr) as System.Collections.IDictionary : null;
            }
            System.Collections.IDictionary dict = _dictCache;
            if (dict == null) return;

            foreach (DictionaryEntry pair in dict)
            {
                object ghost = pair.Value;
                if (ghost == null) continue;
                if (_itemObjFiCached == null || _itemObjFiCached.DeclaringType != ghost.GetType())
                    _itemObjFiCached = ghost.GetType().GetField("ItemObject", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (_itemObjFiCached == null) continue;
                GameObject item = _itemObjFiCached.GetValue(ghost) as GameObject;
                if (item == null || item.activeSelf) continue;
                item.SetActive(true);
                if (!_logged)
                {
                    _logged = true;
                    PcsrLog.LogInfo("[PeakCSR] 观战可见性: 已解除手持物品的近距离显示限制。");
                }
            }
        }
    }

    // 在 RANKED LateUpdate 的 IK / 持物位姿更新完成后, 把跟随选手道具替换为原始材质克隆体
    [HarmonyPatch(typeof(LiveGhostManager), "LateUpdate")]
    public static class SpectatorHeldItemLateUpdatePatch
    {
        public static void Postfix(LiveGhostManager __instance)
        {
            try
            {
                if (__instance == null) return;
                if (!PcsrLiveRaceGate.IsWatchingOthers())
                {
                    SpectatorHeldItemOverride.ClearAll();
                    return;
                }
                SpectatorHeldItemOverride.Tick(__instance);
            }
            catch { }
        }
    }
}
