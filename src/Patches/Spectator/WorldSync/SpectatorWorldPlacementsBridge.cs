using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Live;
using UnityEngine;

namespace PeakCSR
{
    // RANKED 原生 GhostPlacements 兼容桥:
    //  1) 观战态接管 AnimateVisuals (Prefix 替换原生实现): 显隐/名牌/骨骼插值/气球动画每帧只做一次,
    //     距离参照用主相机 (250m) 而非海滩躯壳 (80m), 彻底消除原生与补丁互相 SetActive 打架
    //  2) 所有字段 FieldInfo / 元组 key Item1 FieldInfo 一次性缓存, 热路径零 Type.GetField/GetMethod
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

        private static readonly Dictionary<GameObject, List<Transform>> AmuletLoopCache = new Dictionary<GameObject, List<Transform>>();

        public static void TickAmuletLoopOnHeldItem(GameObject sourceItem, GameObject overrideClone)
        {
            try
            {
                if (sourceItem == null) return;
                bool active = false;
                byte focusSlot = SpectatorWorldView.ResolveFocusSlot(out bool found);
                if (found)
                    active = (SpectatorWorldView.GetFocusAmuletBits(focusSlot) & (1 << 7)) != 0;
                ApplyLoopActive(sourceItem, active);
                if (overrideClone != null) ApplyLoopActive(overrideClone, active);
            }
            catch { }
        }

        private static void ApplyLoopActive(GameObject root, bool active)
        {
            if (root == null) return;
            List<Transform> loops;
            if (!AmuletLoopCache.TryGetValue(root, out loops) || loops == null)
            {
                loops = new List<Transform>();
                Transform[] all = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != root.transform && all[i].name.IndexOf("amuletLoop", StringComparison.OrdinalIgnoreCase) >= 0)
                        loops.Add(all[i]);
                }
                if (AmuletLoopCache.Count > 64) AmuletLoopCache.Clear();
                AmuletLoopCache[root] = loops;
            }
            for (int i = 0; i < loops.Count; i++)
            {
                Transform t = loops[i];
                if (t != null && t.gameObject.activeSelf != active) t.gameObject.SetActive(active);
            }
        }

        private sealed class VisualAccessor
        {
            public FieldInfo Root, Kind, PointA, PointB, Tag, Points, TargetPosition, TargetRotation, Bones, Balloons;
            public Type VisualType;

            public VisualAccessor(Type t)
            {
                VisualType = t;
                const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Root = t.GetField("Root", bf);
                Kind = t.GetField("Kind", bf);
                PointA = t.GetField("PointA", bf);
                PointB = t.GetField("PointB", bf);
                Tag = t.GetField("Tag", bf);
                Points = t.GetField("Points", bf);
                TargetPosition = t.GetField("TargetPosition", bf);
                TargetRotation = t.GetField("TargetRotation", bf);
                Bones = t.GetField("Bones", bf);
                Balloons = t.GetField("Balloons", bf);
            }

            public static T Get<T>(FieldInfo fi, object obj) where T : class
            {
                return fi != null ? fi.GetValue(obj) as T : null;
            }
        }

        private static FieldInfo _visualsField;
        private static FieldInfo _tupleItem1Fi;
        private static VisualAccessor _accessor;

        private static void EnsureReflection(GhostPlacements instance)
        {
            if (_visualsField == null)
                _visualsField = typeof(GhostPlacements).GetField("_visuals", BindingFlags.Instance | BindingFlags.NonPublic);
            if (_accessor == null)
            {
                Type vt = typeof(GhostPlacements).GetNestedType("Visual", BindingFlags.NonPublic);
                if (vt != null) _accessor = new VisualAccessor(vt);
            }
            if (_tupleItem1Fi == null)
            {
                Type tupleType = typeof(ValueTuple<byte, string>);
                _tupleItem1Fi = tupleType.GetField("Item1");
            }
        }

        private static byte SlotOfKey(object key)
        {
            if (key is ValueTuple<byte, string> vt) return vt.Item1;
            if (_tupleItem1Fi != null) return (byte)_tupleItem1Fi.GetValue(key);
            return byte.MaxValue;
        }

        public static bool ShouldOverrideNativeAnimate => PcsrLiveRaceGate.IsWatchingOthers();

        // 统一执行观战态下原生放置物视觉更新, 替代原 AnimateVisuals
        public static void TickVisuals(GhostPlacements instance)
        {
            if (instance == null) return;
            EnsureReflection(instance);
            if (_visualsField == null || _accessor == null) return;
            IDictionary dict = _visualsField.GetValue(instance) as IDictionary;
            if (dict == null || dict.Count == 0) return;

            Vector3 camPos = MainCamera.instance != null ? MainCamera.instance.transform.position
                : (Camera.main != null ? Camera.main.transform.position : Vector3.zero);

            byte focusSlot = SpectatorWorldView.ResolveFocusSlot(out bool hasFocus);
            bool showAll = SpectatorWorldView.ShowAllPlacements;
            bool worldSyncOn = SpectatorWorldTransport.IsWorldSyncEnabled();
            LiveGhostManager ghosts = LiveGhostManager.Instance;
            float follow = 1f - Mathf.Exp(-4f * Time.deltaTime);

            foreach (DictionaryEntry de in dict)
            {
                object visual = de.Value;
                if (visual == null) continue;
                GameObject root = VisualAccessor.Get<GameObject>(_accessor.Root, visual);
                if (root == null) continue;

                byte vSlot = SlotOfKey(de.Key);
                string kind = _accessor.Kind != null ? _accessor.Kind.GetValue(visual) as string : null;

                if (kind == "balloons")
                {
                    TickBalloons(root, vSlot, visual, ghosts);
                    continue;
                }

                Vector3 pointA = (Vector3)_accessor.PointA.GetValue(visual);
                Vector3 pointB = kind == "rope" || kind == "vine" ? (Vector3)_accessor.PointB.GetValue(visual) : pointA;

                bool slotAllowed = showAll || !hasFocus || vSlot == focusSlot;
                bool managedByPcsr = false;
                if (worldSyncOn)
                {
                    // 原生 vine 只有在 PCSR 对应实体已成功构建出 Root 后才交由 PCSR 渲染, 避免构建失败时原生视觉被隐藏导致锁链凭空消失
                    if (kind == "vine")
                        managedByPcsr = SpectatorWorldView.HasBuiltNearbyRemote(vSlot, SpectatorWorldProtocol.KindVine, pointA, 6f);
                    else if (kind == "bean")
                        managedByPcsr = SpectatorWorldView.HasNearbyRemote(vSlot, SpectatorWorldProtocol.KindBeanVine, pointA, 2.5f);
                    else if (kind == "rope")
                        managedByPcsr = SpectatorWorldView.HasNearbyRemote(vSlot, SpectatorWorldProtocol.KindRope, pointA, 4f);
                }

                float distA = (camPos - pointA).sqrMagnitude;
                float distB = (camPos - pointB).sqrMagnitude;
                bool nearCamera = distA <= 62500f || distB <= 62500f;

                bool want = slotAllowed && !managedByPcsr && nearCamera;
                if (root.activeSelf != want) root.SetActive(want);

                GhostNameTag tag = _accessor.Tag != null ? _accessor.Tag.GetValue(visual) as GhostNameTag : null;
                if (tag != null)
                {
                    Vector3 anchor = NearestPoint(camPos, pointA, pointB, visual) + Vector3.up * 0.3f;
                    tag.Update(anchor, want && GhostNameTag.IsLookedAt(anchor));
                }

                if (want)
                {
                    Vector3[] targetPos = _accessor.TargetPosition != null ? _accessor.TargetPosition.GetValue(visual) as Vector3[] : null;
                    Quaternion[] targetRot = _accessor.TargetRotation != null ? _accessor.TargetRotation.GetValue(visual) as Quaternion[] : null;
                    Transform[] bones = _accessor.Bones != null ? _accessor.Bones.GetValue(visual) as Transform[] : null;
                    if (targetPos != null && bones != null)
                    {
                        int n = Mathf.Min(bones.Length, targetPos.Length);
                        for (int i = 0; i < n; i++)
                        {
                            Transform b = bones[i];
                            if (b == null) continue;
                            Quaternion tr = targetRot != null && i < targetRot.Length ? targetRot[i] : b.rotation;
                            b.SetPositionAndRotation(Vector3.Lerp(b.position, targetPos[i], follow), Quaternion.Slerp(b.rotation, tr, follow));
                        }
                    }
                }
            }
        }

        private static Vector3 NearestPoint(Vector3 camPos, Vector3 pointA, Vector3 pointB, object visual)
        {
            Vector3[] arr = _accessor.Points != null ? _accessor.Points.GetValue(visual) as Vector3[] : null;
            if (arr == null || arr.Length == 0)
                arr = _accessor.TargetPosition != null ? _accessor.TargetPosition.GetValue(visual) as Vector3[] : null;
            if (arr == null || arr.Length == 0)
                return (camPos - pointA).sqrMagnitude <= (camPos - pointB).sqrMagnitude ? pointA : pointB;

            Vector3 best = arr[0];
            float bestSq = float.MaxValue;
            for (int i = 0; i < arr.Length; i++)
            {
                float d = (arr[i] - camPos).sqrMagnitude;
                if (d < bestSq) { bestSq = d; best = arr[i]; }
            }
            return best;
        }

        private static void TickBalloons(GameObject root, byte slot, object visual, LiveGhostManager ghosts)
        {
            Vector3 head = Vector3.zero;
            bool ok = slot != byte.MaxValue && ghosts != null && ghosts.TryGetHeadPosition(slot, out head);
            if (!ok)
            {
                if (root.activeSelf) root.SetActive(false);
                return;
            }
            if (!root.activeSelf) root.SetActive(true);
            Vector3 center = head + Vector3.up * 2.1f;

            var list = _accessor.Balloons != null
                ? _accessor.Balloons.GetValue(visual) as List<(GameObject Root, Transform Body, LineRenderer Line)>
                : null;
            if (list == null) return;
            int count = list.Count;
            for (int i = 0; i < count; i++)
            {
                var (go, body, line) = list[i];
                if (go == null) continue;
                float ang = count > 1 ? (float)i * (float)Math.PI * 2f / count : 0f;
                float sway = Mathf.Sin(Time.time * 1.3f + i * 1.7f) * 0.08f;
                Vector3 offset = count > 1 ? new Vector3(Mathf.Cos(ang), 0f, Mathf.Sin(ang)) * 0.35f : Vector3.zero;
                Vector3 bodyPos = center + offset + new Vector3(sway, 0f, -sway);
                go.transform.position = center;
                if (body != null) body.position = bodyPos;
                if (line != null) { line.SetPosition(0, center); line.SetPosition(1, bodyPos); }
            }
        }

        // 接管原生 AnimateVisuals: 观战态只跑统一逻辑, 非观战态原样执行原生
        [HarmonyPatch(typeof(GhostPlacements), "AnimateVisuals")]
        public static class GhostPlacementsAnimateVisualsPatch
        {
            public static bool Prefix(GhostPlacements __instance)
            {
                try
                {
                    if (!ShouldOverrideNativeAnimate) return true;
                    TickVisuals(__instance);
                }
                catch (Exception ex)
                {
                    if (DiagOnce.First("world.placements.animate"))
                        PcsrLog.LogWarning("[PeakCSR] 放置物视觉统一驱动异常: " + DiagOnce.Describe(ex, "world.placements.animate"));
                }
                return false;
            }
        }
    }
}
