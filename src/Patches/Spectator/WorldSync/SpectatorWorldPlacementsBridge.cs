using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Live;
using UnityEngine;

namespace PeakCSR
{
    // RANKED 原生 GhostPlacements 兼容桥:
    //  1) 原版 AnimateVisuals 用海滩 localCharacter.Center 做 80m 判定 -> 改为以观战相机位置计算并纠正 SetActive
    //  2) 默认「只看跟随选手」隔离下隐藏其他槽位的原生放置物; 锁链/豆藤由 PCSR 原生材质模型接管时隐藏圆管防重叠
    internal static class SpectatorWorldPlacementsBridge
    {
        [HarmonyPatch(typeof(RaceLiveConnection), "Disconnect")]
        public static class SpectatorWorldDisconnectCleanupPatch
        {
            public static void Prefix()
            {
                try { SpectatorWorldView.ClearAll(); } catch { }
            }
        }

        public static void TickAmuletLoopOnHeldItem(GameObject sourceItem, GameObject overrideClone)
        {
            try
            {
                if (sourceItem == null) return;
                bool active = false;
                byte focusSlot = SpectatorWorldView.ResolveFocusSlot(out bool found);
                if (found)
                {
                    active = (SpectatorWorldView.GetFocusAmuletBits(focusSlot) & (1 << 7)) != 0;
                }
                ApplyLoopActive(sourceItem, active);
                if (overrideClone != null) ApplyLoopActive(overrideClone, active);
            }
            catch { }
        }

        private static void ApplyLoopActive(GameObject root, bool active)
        {
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != root.transform && all[i].name.IndexOf("amuletLoop", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (all[i].gameObject.activeSelf != active) all[i].gameObject.SetActive(active);
                }
            }
        }

        private static FieldInfo _visualsField;
        private static bool _lookedUp;

        public static void PatchVisibility(GhostPlacements instance)
        {
            if (!_lookedUp)
            {
                _lookedUp = true;
                _visualsField = typeof(GhostPlacements).GetField("_visuals", BindingFlags.Instance | BindingFlags.NonPublic);
            }
            if (_visualsField == null) return;
            IDictionary dict = _visualsField.GetValue(instance) as IDictionary;
            if (dict == null || dict.Count == 0) return;

            Vector3 camPos = Camera.main != null ? Camera.main.transform.position : Vector3.zero;
            if (MainCamera.instance != null) camPos = MainCamera.instance.transform.position;

            byte focusSlot = SpectatorWorldView.ResolveFocusSlot(out bool hasFocus);
            bool showAll = SpectatorWorldView.ShowAllPlacements;
            bool worldSyncOn = SpectatorWorldTransport.IsWorldSyncEnabled();

            foreach (DictionaryEntry de in dict)
            {
                object visual = de.Value;
                if (visual == null) continue;
                Type vt = visual.GetType();
                GameObject root = GetField<GameObject>(vt, visual, "Root");
                if (root == null) continue;
                // RANKED 原生 Visual.Slot 字段从未赋值 (恒为 0), 槽位必须从 _visuals 字典的 (byte Slot, string Id) Key 读取
                byte vSlot = GetVisualSlotFromDictKey(de.Key);
                string kind = GetField<string>(vt, visual, "Kind") ?? "";
                if (kind == "balloons") continue;

                bool slotAllowed = showAll || !hasFocus || vSlot == focusSlot;
                // 仅在 PCSR 世界同步确实处于激活观战态且焦点槽位收到过对应世界帧时, 才接管 vine/bean 防重叠;
                Vector3 pointA = GetField<Vector3>(vt, visual, "PointA");
                Vector3 pointB = GetField<Vector3>(vt, visual, "PointB");
                // 只有 PCSR 已同步到空间位置重合的对应实体时, 才隐藏这一条原生视觉防重叠 (不误伤超出 130m 半径的原生放置物)
                bool managedByPcsr = false;
                if (worldSyncOn && kind == "vine")
                    managedByPcsr = SpectatorWorldView.HasNearbyRemote(vSlot, SpectatorWorldProtocol.KindVine, pointA, 6f);
                else if (worldSyncOn && kind == "bean")
                    managedByPcsr = SpectatorWorldView.HasNearbyRemote(vSlot, SpectatorWorldProtocol.KindBeanVine, pointA, 2.5f);
                else if (worldSyncOn && kind == "rope")
                    managedByPcsr = SpectatorWorldView.HasNearbyRemote(vSlot, SpectatorWorldProtocol.KindRope, pointA, 4f);

                float dist = Mathf.Min(Vector3.Distance(camPos, pointA), Vector3.Distance(camPos, pointB));
                bool nearCamera = dist <= 250f;

                bool want = slotAllowed && !managedByPcsr && nearCamera;
                if (root.activeSelf != want) root.SetActive(want);
                object tag = GetFieldValue(vt, visual, "Tag");
                if (tag != null)
                {
                    var hideMi = tag.GetType().GetMethod("Hide");
                    if (!want && hideMi != null) hideMi.Invoke(tag, null);
                }
            }
        }

        private static byte GetVisualSlotFromDictKey(object key)
        {
            try
            {
                if (key == null) return byte.MaxValue;
                // 兼容 ValueTuple<byte, string> 与 KeyValuePair 形态
                Type kt = key.GetType();
                System.Reflection.FieldInfo f = kt.GetField("Item1");
                if (f != null && f.FieldType == typeof(byte)) return (byte)f.GetValue(key);
                System.Reflection.FieldInfo sk = kt.GetField("Slot");
                if (sk != null && sk.FieldType == typeof(byte)) return (byte)sk.GetValue(key);
            }
            catch { }
            return byte.MaxValue;
        }

        private static object GetFieldValue(Type t, object obj, string name)
        {
            FieldInfo fi = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return fi != null ? fi.GetValue(obj) : null;
        }

        private static T GetField<T>(Type t, object obj, string name)
        {
            FieldInfo fi = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fi == null) return default;
            object val = fi.GetValue(obj);
            return val is T tv ? tv : default;
        }
    }
}
