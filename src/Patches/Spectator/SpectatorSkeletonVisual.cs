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
    // 骸骨之书骷髅形态在幽灵模型上的视觉同步 (回放与实时观战共用):
    // - 开关数据来自 KindPlayerFx 的 FxFlagSkeleton 位, 随 0x50 世界帧下发并写入回放世界事件 (Seek 快照重放自动对齐)
    // - 骷髅材质使用独立克隆并登记进 model.Owned, 自动跟随幽灵 _Opacity 透明度与 GhostModelFactory.Destroy 回收
    // - 第三人称还原原生 SetSkeleton 外观 (第三人称骷髅网格 + 保留绶带/奖牌)
    // - 第一人称近零视距与童子军一致只画手脚: 支持 _VertexGhost 的材质用顶点裁剪, 同时切到原生 skeletonFirstPerson 网格兜底
    internal static class SpectatorSkeletonVisual
    {
        private static readonly int VertexGhostId = Shader.PropertyToID("_VertexGhost");
        private static readonly int OpacityId = Shader.PropertyToID("_Opacity");

        private sealed class Entry
        {
            public GameObject Root;
            public SkinnedMeshRenderer Skeleton;
            public Renderer MainRenderer;
            public Renderer Sash;
            public Renderer Medal;
            public Renderer Accessory;
            public Transform ThirdEye;
            public Mesh ThirdMesh;
            public Mesh FirstMesh;
            public Material ThirdMat;
            public Material FirstMat;
            public Renderer[] NormalRenderers;
            public bool[] NormalInitActive;
            public bool[] NormalInitEnabled;
            public bool AppliedSkeleton;
            public bool LastBodyOnly;
        }

        private static readonly Dictionary<int, Entry> Entries = new Dictionary<int, Entry>();
        private static readonly List<int> RemoveScratch = new List<int>();
        private static float _nextPruneAt;
        private static FieldInfo _ghostsFi;
        private static FieldInfo _ghostModelFi;

        public static void ApplyGhost(GameObject root, GhostModel model, bool wantSkeleton, bool bodyOnly)
        {
            if (root == null || model == null) return;
            int id = root.GetInstanceID();
            Entry e;
            if (!Entries.TryGetValue(id, out e) || e.Root != root)
            {
                e = BuildEntry(root, model);
                if (e == null) return;
                Entries[id] = e;
            }

            if (e.Skeleton == null) return;

            if (wantSkeleton)
            {
                // 隐藏全部普通外观渲染器 (不改动它们的 GameObject 激活态, 便于切回时恢复原样)
                for (int i = 0; i < e.NormalRenderers.Length; i++)
                {
                    Renderer r = e.NormalRenderers[i];
                    if (r != null && r.enabled) r.enabled = false;
                }

                GameObject skelGo = e.Skeleton.gameObject;
                if (!skelGo.activeSelf) skelGo.SetActive(true);
                if (!e.Skeleton.enabled) e.Skeleton.enabled = true;
                if (e.Skeleton.forceRenderingOff) e.Skeleton.forceRenderingOff = false;

                Mesh wantMesh = bodyOnly
                    ? (e.FirstMesh != null ? e.FirstMesh : e.ThirdMesh)
                    : e.ThirdMesh;
                if (wantMesh != null && e.Skeleton.sharedMesh != wantMesh)
                    e.Skeleton.sharedMesh = wantMesh;

                Material wantMat = bodyOnly && e.FirstMat != null ? e.FirstMat : e.ThirdMat;
                if (wantMat != null && e.Skeleton.sharedMaterial != wantMat)
                    e.Skeleton.sharedMaterial = wantMat;

                // 第三人称保留绶带与奖牌 (尊重奖牌 GameObject 本身是否激活); 第一人称全部关掉
                bool wantSash = !bodyOnly && e.Sash != null && e.Sash.gameObject.activeSelf;
                if (e.Sash != null && e.Sash.enabled != wantSash) e.Sash.enabled = wantSash;
                bool wantMedal = !bodyOnly && e.Medal != null && e.Medal.gameObject.activeSelf;
                if (e.Medal != null && e.Medal.enabled != wantMedal) e.Medal.enabled = wantMedal;

                SyncMaterialOpacity(e.ThirdMat, model.AppliedOpacity);
                if (!ReferenceEquals(e.FirstMat, e.ThirdMat))
                    SyncMaterialOpacity(e.FirstMat, model.AppliedOpacity);

                e.AppliedSkeleton = true;
                e.LastBodyOnly = bodyOnly;
            }
            else if (e.AppliedSkeleton)
            {
                // 骷髅 -> 童子军: 恢复原幽灵外观快照 (GameObject 激活态与 enabled 均未被破坏)
                for (int i = 0; i < e.NormalRenderers.Length; i++)
                {
                    Renderer r = e.NormalRenderers[i];
                    if (r == null) continue;
                    if (r.gameObject.activeSelf != e.NormalInitActive[i])
                        r.gameObject.SetActive(e.NormalInitActive[i]);
                    if (r.enabled != e.NormalInitEnabled[i]) r.enabled = e.NormalInitEnabled[i];
                }

                e.Skeleton.enabled = false;
                e.Skeleton.gameObject.SetActive(false);
                e.AppliedSkeleton = false;
                e.LastBodyOnly = false;

                // 切回时仍处于第一人称近零视距: 立即恢复只留主网格手脚, 不等原生 0.25s 节流刷新
                if (bodyOnly) ApplyBodyOnlyMask(e);
            }
        }

        private static void SyncMaterialOpacity(Material mat, float modelOpacity)
        {
            if (mat == null || !mat.HasProperty(OpacityId)) return;
            float op = modelOpacity >= 0f ? Mathf.Clamp01(modelOpacity) : 1f;
            if (Mathf.Abs(mat.GetFloat(OpacityId) - op) > 0.01f)
                mat.SetFloat(OpacityId, op);
        }

        private static void ApplyBodyOnlyMask(Entry e)
        {
            for (int i = 0; i < e.NormalRenderers.Length; i++)
            {
                Renderer r = e.NormalRenderers[i];
                if (r == null) continue;
                if (e.MainRenderer != null && r == e.MainRenderer)
                {
                    if (!r.enabled) r.enabled = true;
                    Material[] mats = r.sharedMaterials;
                    for (int m = 0; m < mats.Length; m++)
                        if (mats[m] != null && mats[m].HasProperty(VertexGhostId)) mats[m].SetFloat(VertexGhostId, 1f);
                }
                else if (r.enabled)
                {
                    r.enabled = false;
                }
            }
        }

        private static Entry BuildEntry(GameObject root, GhostModel model)
        {
            try
            {
                CustomizationRefs refs = root.GetComponentInChildren<CustomizationRefs>(true);
                if (refs == null || refs.skeletonRenderer == null) return null;
                SkinnedMeshRenderer skel = refs.skeletonRenderer as SkinnedMeshRenderer;
                if (skel == null) return null;

                Material thirdTemplate = refs.skeletonThirdPersonMat != null
                    ? refs.skeletonThirdPersonMat
                    : refs.skeletonRenderer.sharedMaterial;
                if (thirdTemplate == null) return null;

                Material thirdMat = new Material(thirdTemplate) { name = thirdTemplate.name + "_PCSRGhostSkel" };
                Material firstMat = thirdMat;
                if (refs.skeletonFirstPersonMat != null)
                    firstMat = new Material(refs.skeletonFirstPersonMat) { name = refs.skeletonFirstPersonMat.name + "_PCSRGhostSkelFP" };

                // 登记进 model.Owned: GhostModelFactory.ApplyOpacity 会同步透明度, Destroy 会统一销毁材质
                if (model != null)
                {
                    model.Owned.Add(thirdMat);
                    if (!ReferenceEquals(firstMat, thirdMat)) model.Owned.Add(firstMat);
                }

                skel.shadowCastingMode = ShadowCastingMode.Off;
                skel.receiveShadows = false;
                skel.updateWhenOffscreen = true;

                HashSet<Renderer> normalSet = new HashSet<Renderer>();
                if (refs.AllRenderers != null)
                    for (int i = 0; i < refs.AllRenderers.Length; i++)
                        if (refs.AllRenderers[i] != null && refs.AllRenderers[i] != skel) normalSet.Add(refs.AllRenderers[i]);

                Renderer[] extra = { refs.accessoryRenderer, refs.sashRenderer, refs.medalRenderer, refs.shorts, refs.skirt, refs.mouthRenderer, refs.blindRenderer };
                for (int i = 0; i < extra.Length; i++)
                    if (extra[i] != null && extra[i] != skel) normalSet.Add(extra[i]);
                if (refs.thirdEye != null)
                {
                    Renderer tr = refs.thirdEye.GetComponent<Renderer>();
                    if (tr != null) normalSet.Add(tr);
                }
                if (refs.playerHats != null)
                    for (int i = 0; i < refs.playerHats.Length; i++)
                        if (refs.playerHats[i] != null && refs.playerHats[i] != skel) normalSet.Add(refs.playerHats[i]);

                var normalList = new List<Renderer>(normalSet);
                normalList.Sort((a, b) => a.GetInstanceID().CompareTo(b.GetInstanceID()));
                Entry e = new Entry
                {
                    Root = root,
                    Skeleton = skel,
                    MainRenderer = refs.mainRenderer,
                    Sash = refs.sashRenderer,
                    Medal = refs.medalRenderer,
                    Accessory = refs.accessoryRenderer,
                    ThirdEye = refs.thirdEye != null ? refs.thirdEye.transform : null,
                    ThirdMat = thirdMat,
                    FirstMat = firstMat,
                    ThirdMesh = refs.skeletonThirdPerson,
                    FirstMesh = refs.skeletonFirstPerson,
                    NormalRenderers = normalList.ToArray(),
                    NormalInitActive = new bool[normalList.Count],
                    NormalInitEnabled = new bool[normalList.Count]
                };
                bool thirdEyeOn = e.ThirdEye != null && e.ThirdEye.gameObject.activeSelf;
                for (int i = 0; i < normalList.Count; i++)
                {
                    // GameObject 激活态保存裤裙/帽子/奖牌原本显隐; enabled 恢复非隐藏语义, 近零视距由下方或原生逻辑接管
                    e.NormalInitActive[i] = normalList[i].gameObject.activeSelf;
                    e.NormalInitEnabled[i] = normalList[i] == refs.accessoryRenderer ? !thirdEyeOn : true;
                }
                return e;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.skeleton.entry"))
                    PcsrLog.LogWarning("[PeakCSR] 初始化幽灵骷髅外观失败: " + DiagOnce.Describe(ex, "spectator.skeleton.entry"));
                return null;
            }
        }

        // 实时观战: 遍历 LiveGhostManager 内部 _ghosts, 与当前模型实例一一对应
        public static void TickLive(LiveGhostManager mgr)
        {
            if (mgr == null) return;
            PruneIfNeeded();
            if (_ghostsFi == null)
                _ghostsFi = typeof(LiveGhostManager).GetField("_ghosts", BindingFlags.Instance | BindingFlags.NonPublic);
            if (!(_ghostsFi != null && _ghostsFi.GetValue(mgr) is IDictionary dict)) return;

            foreach (DictionaryEntry pair in dict)
            {
                if (!(pair.Key is byte)) continue;
                byte slot = (byte)pair.Key;
                object ghost = pair.Value;
                if (ghost == null) continue;
                if (_ghostModelFi == null || _ghostModelFi.DeclaringType != ghost.GetType())
                    _ghostModelFi = ghost.GetType().GetField("Model", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (!(_ghostModelFi != null && _ghostModelFi.GetValue(ghost) is GhostModel model)) continue;
                if (model.Root == null || !model.Root.activeSelf) continue;

                bool bodyOnly = SpectatorFollowZoom.HiddenSlot == slot;
                ApplyGhost(model.Root, model, SpectatorWorldView.IsPlayerSkeleton(slot), bodyOnly);
            }
        }

        public static void PruneIfNeeded()
        {
            float now = Time.unscaledTime;
            if (now < _nextPruneAt) return;
            _nextPruneAt = now + 1f;
            RemoveScratch.Clear();
            foreach (KeyValuePair<int, Entry> kv in Entries)
            {
                Entry e = kv.Value;
                if (e == null || e.Root == null) RemoveScratch.Add(kv.Key);
            }
            for (int i = 0; i < RemoveScratch.Count; i++) Entries.Remove(RemoveScratch[i]);
            RemoveScratch.Clear();
        }

        public static void ClearAll()
        {
            // 克隆材质已登记进 model.Owned, 由 GhostModelFactory.Destroy / LiveGhostManager.DestroyModel 统一销毁
            Entries.Clear();
        }
    }

    // 在 LiveGhostManager 自身 LateUpdate 与现有观战 LateUpdate 补丁之后执行, 覆盖原生/PCSR 第一人称身体隐藏结果
    [HarmonyPatch(typeof(LiveGhostManager), "LateUpdate")]
    [HarmonyPriority(Priority.Last)]
    public static class SpectatorSkeletonLiveLateUpdatePatch
    {
        public static void Postfix(LiveGhostManager __instance)
        {
            try
            {
                if (ReplayPlaybackService.Active) return;
                if (!PcsrLiveRaceGate.IsWatchingOthers())
                {
                    SpectatorSkeletonVisual.ClearAll();
                    return;
                }
                SpectatorSkeletonVisual.TickLive(__instance);
            }
            catch { }
        }
    }
}
