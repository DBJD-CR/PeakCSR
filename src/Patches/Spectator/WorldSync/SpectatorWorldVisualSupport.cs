using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DG.Tweening;
using HarmonyLib;
using Photon.Pun;
using RankedPeak.Live;
using RankedPeak.Tracking;
using UnityEngine;

namespace PeakCSR
{
    // ---------- 纯视觉行李箱开盖 (绝不调用 OpenLuggageRPC 或 SpawnItems, 不生成任何可拾取物) ----------
    internal static class SpectatorNativeLuggageVisual
    {
        private sealed class Entry
        {
            public Luggage Lug;
            public Animator Anim;
            public bool WasOpenAtFirstTouch;
            public bool ActivateWasActive;
            public bool EverDrivenOpen;
            public bool OpenVisualApplied;
        }

        private static readonly Dictionary<long, Entry> Entries = new Dictionary<long, Entry>();
        private static readonly HashSet<long> _seenOpenScratch = new HashSet<long>();
        private static readonly List<long> _toCloseScratch = new List<long>();
        private static Luggage[] CachedAllLuggage;
        private static float _nextLuggageCacheAt;

        public static void Apply(HashSet<long> openKeys)
        {
            float now = Time.unscaledTime;
            if (CachedAllLuggage == null || now >= _nextLuggageCacheAt)
            {
                _nextLuggageCacheAt = now + 5f;
                CachedAllLuggage = UnityEngine.Object.FindObjectsByType<Luggage>(FindObjectsSortMode.None);
            }
            Luggage[] all = CachedAllLuggage;
            HashSet<long> seenOpen = _seenOpenScratch;
            seenOpen.Clear();
            for (int i = 0; i < all.Length; i++)
            {
                Luggage lug = all[i];
                if (lug == null) continue;
                Vector3 p = lug.transform.position;
                long lkey = SpectatorWorldProtocol.LuggageKeyOf(p.x, p.y, p.z);
                bool wantOpen = openKeys.Contains(lkey);
                if (wantOpen)
                {
                    seenOpen.Add(lkey);
                    ForcePureVisualOpen(lug, lkey);
                }
                else if (lug.IsOpen && Entries.ContainsKey(lkey))
                {
                    Entries.Remove(lkey);
                }
            }
            _toCloseScratch.Clear();
            foreach (KeyValuePair<long, Entry> kv in Entries)
            {
                if (seenOpen.Contains(kv.Key)) continue;
                ClosePureVisual(kv.Value);
                _toCloseScratch.Add(kv.Key);
            }
            for (int i = 0; i < _toCloseScratch.Count; i++) Entries.Remove(_toCloseScratch[i]);
            _toCloseScratch.Clear();
            seenOpen.Clear();
        }

        private static void ForcePureVisualOpen(Luggage lug, long key)
        {
            try
            {
                Entry entry;
                if (!Entries.TryGetValue(key, out entry))
                {
                    entry = new Entry
                    {
                        Lug = lug,
                        Anim = lug.GetComponent<Animator>() ?? lug.GetComponentInChildren<Animator>(true),
                        WasOpenAtFirstTouch = lug.IsOpen,
                        ActivateWasActive = lug.activateOnOpen != null && lug.activateOnOpen.activeSelf
                    };
                    // 防止离屏时 Animator 被裁剪而停在起始帧, 导致镜头转过来看到盖子仍关着
                    if (entry.Anim != null)
                    {
                        entry.Anim.enabled = true;
                        entry.Anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                    }
                    Entries[key] = entry;
                }
                if (entry.OpenVisualApplied) return;
                if (lug.IsOpen && !entry.EverDrivenOpen)
                {
                    entry.WasOpenAtFirstTouch = true;
                    if (lug.activateOnOpen != null && !lug.activateOnOpen.activeSelf) lug.activateOnOpen.SetActive(true);
                    entry.OpenVisualApplied = true;
                    return;
                }
                if (lug.gameObject == null || !lug.gameObject.activeInHierarchy) return;
                entry.EverDrivenOpen = true;
                // 从片段开头播放一次; 非循环开盖片段结束后自然停在开盖末帧, 后续心跳直接跳过避免重启动画
                if (entry.Anim != null) entry.Anim.Play("Luggage_Open", 0, 0f);
                if (lug.activateOnOpen != null && !lug.activateOnOpen.activeSelf) lug.activateOnOpen.SetActive(true);
                entry.OpenVisualApplied = true;
            }
            catch { }
        }

        private static void ClosePureVisual(Entry e)
        {
            if (e == null) return;
            Luggage lug = e.Lug;
            try
            {
                if (!e.EverDrivenOpen && !e.OpenVisualApplied) return;
                e.OpenVisualApplied = false;
                if (lug.IsOpen) return;
                if (e.Anim != null) { e.Anim.Rebind(); e.Anim.Update(0f); }
                if (lug.activateOnOpen != null) lug.activateOnOpen.SetActive(e.ActivateWasActive);
            }
            catch { }
        }

        public static void Reset()
        {
            foreach (KeyValuePair<long, Entry> kv in Entries) ClosePureVisual(kv.Value);
            Entries.Clear();
        }
    }

    // ---------- 本地残局隐藏 (跑完转观战者自己在场景里丢下的装备临时隐藏, 退出恢复) ----------
    internal static class SpectatorResidualGuard
    {
        private static readonly Dictionary<Item, bool[]> Saved = new Dictionary<Item, bool[]>();
        private static readonly HashSet<Item> _visited = new HashSet<Item>();

        private static readonly Dictionary<Item, Renderer[]> RenderersCache = new Dictionary<Item, Renderer[]>();

        public static void HideResidual(Item it)
        {
            if (it == null) return;
            bool[] mask;
            if (!Saved.TryGetValue(it, out mask))
            {
                Renderer[] rs = it.GetComponentsInChildren<Renderer>(true);
                mask = new bool[rs.Length];
                for (int i = 0; i < rs.Length; i++) mask[i] = rs[i] != null && rs[i].enabled;
                Saved[it] = mask;
                if (RenderersCache.Count < 512) RenderersCache[it] = rs;
            }
            Renderer[] all;
            if (!RenderersCache.TryGetValue(it, out all) || all == null) all = it.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != null && all[i].enabled) all[i].enabled = false;
            }
        }

        public static void TickSync(bool active)
        {
            if (!active)
            {
                RestoreAll();
                return;
            }
            _visited.Clear();
            // 重新隐藏刚掉出来的地面物 (新掉出来的会被下一次扫描抓到)
        }

        private static readonly List<Item> _toRestoreScratch = new List<Item>();

        public static void RestoreExcept(HashSet<Item> keep)
        {
            if (Saved.Count == 0) return;
            _toRestoreScratch.Clear();
            foreach (KeyValuePair<Item, bool[]> kv in Saved)
            {
                Item it = kv.Key;
                if (it == null || keep == null || !keep.Contains(it))
                {
                    _toRestoreScratch.Add(it);
                    RestoreOne(it, kv.Value);
                }
            }
            for (int i = 0; i < _toRestoreScratch.Count; i++) Saved.Remove(_toRestoreScratch[i]);
            _toRestoreScratch.Clear();
        }

        private static void RestoreOne(Item it, bool[] mask)
        {
            if (it == null) return;
            Renderer[] rs;
            if (!RenderersCache.TryGetValue(it, out rs) || rs == null) rs = it.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < rs.Length && i < mask.Length; i++)
                if (rs[i] != null) rs[i].enabled = mask[i];
        }

        public static void RestoreAll()
        {
            if (Saved.Count == 0) return;
            foreach (KeyValuePair<Item, bool[]> kv in Saved)
            {
                Item it = kv.Key;
                if (it == null) continue;
                Renderer[] rs = it.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < rs.Length && i < kv.Value.Length; i++)
                    if (rs[i] != null) rs[i].enabled = kv.Value[i];
            }
            Saved.Clear();
        }
    }

    // ---------- 3D 幽灵无敌金色发光 + 手/包护符光环 + 选手级特效 (麻木/致盲/反重力) ----------
    internal static class SpectatorVisualFx
    {
        private static readonly int StatusColorId = Shader.PropertyToID("_StatusColor");
        private static readonly int StatusGlowId = Shader.PropertyToID("_StatusGlow");
        private static readonly int OpacityId = Shader.PropertyToID("_Opacity");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");

        private sealed class GhostGlowState
        {
            public float LastAppliedTime = -1f;
            public bool LastInvincible;
        }

        private static readonly Dictionary<byte, GhostGlowState> GlowStates = new Dictionary<byte, GhostGlowState>();
        private static readonly Color GoldColor = new Color(0.9f, 0.59f, 0.035f);
        private static bool _antiFxActive;
        private static bool _blindOverlayActive;
        private static GameObject _blindQuad;
        private static Material _blindMat;
        private static bool _numbManaged;

        public static void Tick(float now, float dt)
        {
            ApplyGhostGoldOutline(now);
            ApplyPlayerScreenEffects(now, dt);
        }

        private sealed class GlowRootCache
        {
            public GameObject Root;
            public Renderer[] Renderers;
            public float CachedAt = -999f;
        }

        private static readonly Dictionary<byte, GlowRootCache> RootCacheBySlot = new Dictionary<byte, GlowRootCache>();

        private static void ApplyGhostGoldOutline(float now)
        {
            try
            {
                LiveGhostManager mgr = LiveGhostManager.Instance;
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (mgr == null || conn == null) return;
                foreach (KeyValuePair<byte, LiveState> kv in conn.Peers)
                {
                    byte slot = kv.Key;
                    LiveState s = kv.Value;
                    bool invincible = s != null && (s.Flags & 2) != 0;
                    GlowStates.TryGetValue(slot, out GhostGlowState gs);
                    if (!invincible && (gs == null || !gs.LastInvincible)) continue;

                    if (gs == null)
                    {
                        gs = new GhostGlowState();
                        GlowStates[slot] = gs;
                    }

                    GlowRootCache rc;
                    if (!RootCacheBySlot.TryGetValue(slot, out rc) || rc == null || rc.Root == null
                        || now - rc.CachedAt > 1f)
                    {
                        if (rc == null) { rc = new GlowRootCache(); RootCacheBySlot[slot] = rc; }
                        rc.Root = FindGhostRoot(mgr, slot);
                        rc.CachedAt = now;
                        rc.Renderers = rc.Root != null ? rc.Root.GetComponentsInChildren<Renderer>(true) : null;
                    }
                    GameObject root = rc.Root;
                    if (root == null || !root.activeInHierarchy) continue;

                    if (invincible)
                    {
                        if (now - gs.LastAppliedTime >= 0.25f)
                        {
                            gs.LastAppliedTime = now;
                            PulseRenderers(rc.Renderers, GoldColor, 1f);
                        }
                    }
                    else if (gs.LastInvincible)
                    {
                        gs.LastAppliedTime = -1f;
                        ClearGlowOnRenderers(root, rc.Renderers);
                    }
                    gs.LastInvincible = invincible;
                }
            }
            catch { }
        }

        private static FieldInfo _ghostsFiCache;
        private static FieldInfo _ghostModelFiCache;
        private static FieldInfo _modelRootFiCache;
        private static IDictionary _ghostsDictCache;
        private static LiveGhostManager _ghostsDictOwner;

        private static GameObject FindGhostRoot(LiveGhostManager mgr, byte slot)
        {
            try
            {
                if (_ghostsFiCache == null) _ghostsFiCache = typeof(LiveGhostManager).GetField("_ghosts", BindingFlags.Instance | BindingFlags.NonPublic);
                if (_ghostsDictOwner != mgr)
                {
                    _ghostsDictOwner = mgr;
                    _ghostsDictCache = _ghostsFiCache != null ? _ghostsFiCache.GetValue(mgr) as IDictionary : null;
                }
                IDictionary dict = _ghostsDictCache;
                if (dict == null || !dict.Contains(slot)) return null;
                object ghost = dict[slot];
                if (ghost == null) return null;
                Type gt = ghost.GetType();
                if (_ghostModelFiCache == null || _ghostModelFiCache.DeclaringType != gt)
                {
                    _ghostModelFiCache = gt.GetField("Model", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    Type modelType = _ghostModelFiCache != null ? _ghostModelFiCache.FieldType : null;
                    _modelRootFiCache = modelType != null ? modelType.GetField("Root", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) : null;
                }
                object model = _ghostModelFiCache != null ? _ghostModelFiCache.GetValue(ghost) : null;
                if (model == null || _modelRootFiCache == null) return null;
                return _modelRootFiCache.GetValue(model) as GameObject;
            }
            catch { return null; }
        }

        private static readonly MaterialPropertyBlock SharedGlowMpb = new MaterialPropertyBlock();
        private static readonly Dictionary<Renderer, bool> SupportsGlowCache = new Dictionary<Renderer, bool>();

        private static void PulseRenderers(Renderer[] renderers, Color color, float glow)
        {
            if (renderers == null) return;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || !r.enabled || r is LineRenderer || r is ParticleSystemRenderer) continue;
                bool supportsGlow;
                if (!SupportsGlowCache.TryGetValue(r, out supportsGlow))
                {
                    Material[] mats = r.sharedMaterials;
                    for (int m = 0; m < mats.Length; m++)
                        if (mats[m] != null && mats[m].HasProperty(StatusGlowId)) { supportsGlow = true; break; }
                    if (SupportsGlowCache.Count > 512) SupportsGlowCache.Clear();
                    SupportsGlowCache[r] = supportsGlow;
                }
                SaveOriginalMpb(r);
                r.GetPropertyBlock(SharedGlowMpb);
                if (supportsGlow)
                {
                    SharedGlowMpb.SetColor(StatusColorId, color);
                    SharedGlowMpb.SetFloat(StatusGlowId, glow);
                }
                else
                {
                    Material[] mats = r.sharedMaterials;
                    Color bc = new Color(1f, 1f, 1f, 1f);
                    if (mats.Length > 0 && mats[0] != null && mats[0].HasProperty(BaseColorId))
                        bc = mats[0].GetColor(BaseColorId);
                    Color gold = Color.Lerp(bc, color, 0.65f);
                    gold.a = bc.a;
                    SharedGlowMpb.SetColor(BaseColorId, gold);
                }
                r.SetPropertyBlock(SharedGlowMpb);
            }
        }

        private static readonly Dictionary<Renderer, MaterialPropertyBlock> SavedMpb = new Dictionary<Renderer, MaterialPropertyBlock>();

        private static void SaveOriginalMpb(Renderer r)
        {
            if (SavedMpb.ContainsKey(r)) return;
            MaterialPropertyBlock snap = new MaterialPropertyBlock();
            r.GetPropertyBlock(snap);
            SavedMpb[r] = snap;
        }

        private static void ClearGlowOnRenderers(GameObject root, Renderer[] cachedRenderers = null)
        {
            if (root == null) return;
            Renderer[] renderers = cachedRenderers ?? root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null) continue;
                MaterialPropertyBlock snap;
                if (SavedMpb.TryGetValue(r, out snap))
                {
                    r.SetPropertyBlock(snap);
                    SavedMpb.Remove(r);
                }
            }
        }

        private static LiveState _replayFxState;

        private static void ApplyPlayerScreenEffects(float now, float dt)
        {
            bool replayMode = SpectatorWorldView.ReplayModeActive;
            byte focusSlot = SpectatorWorldView.ResolveFocusSlot(out bool found);
            LiveState focusState = null;
            if (replayMode)
            {
                try
                {
                    ReplayPlaybackService rp = ReplayPlaybackService.Instance;
                    if (rp != null && found && rp.Tracks != null && rp.Tracks.Count > 0)
                    {
                        int idx = Mathf.Clamp(rp.FocusIndex, 0, rp.Tracks.Count - 1);
                        if (_replayFxState == null) _replayFxState = new LiveState();
                        if (rp.Tracks[idx].TrySampleInto(rp.ElapsedMs, _replayFxState)) focusState = _replayFxState;
                    }
                }
                catch { }
            }
            else
            {
                try
                {
                    RaceLiveConnection conn = RaceLiveConnection.Instance;
                    if (found && conn != null && conn.Peers != null) conn.Peers.TryGetValue(focusSlot, out focusState);
                }
                catch { }
            }

            SpectatorWorldView.TryGetFocusFx(focusSlot, out byte fxFlags, out float blindRemain, out float fxAge);
            // 回放按回放时间轴判断新鲜度; 非回放用实时未缩放时间防本地顿卡误判过期
            bool dataFresh = fxAge < 4f || (replayMode && (fxFlags & 3) != 0 && fxAge < 15f);

            // 1. 麻木屏蔽: 隐藏左下体力条, 显示蘑菇幻觉层 (可配置开关)
            bool numbingWanted = dataFresh && (fxFlags & 1) != 0 && Plugin.Instance != null
                && (Plugin.Instance.SpectatorNumbHudMask == null || Plugin.Instance.SpectatorNumbHudMask.Value);
            ApplyNumbMask(numbingWanted);

            // 2. 致盲白光: 独立全屏四边形相机遮罩, 只给当前观众看, 不改本地角色状态, 尊重光敏保护
            bool blindWanted = dataFresh && (fxFlags & 2) != 0 && blindRemain > 0.05f && Plugin.Instance != null
                && Plugin.Instance.SpectatorBlindWhiteout != null && Plugin.Instance.SpectatorBlindWhiteout.Value;
            ApplyBlindOverlay(blindWanted ? blindRemain : 0f, focusState, now);

            // 3. 反重力球内 antiSVFX 跟随: 进入球体特效只依赖球体几何与跟随选手位置, 不与麻木帧新鲜度挂钩
            bool insideAnti = IsFocusInsideSyncedAntiSphere(focusState);
            ApplyAntiSphereFx(insideAnti);
        }

        private static void ApplyNumbMask(bool want)
        {
            if (!want && !_numbManaged) return;
            GUIManager gui = GUIManager.instance;
            if (gui == null) return;
            try
            {
                float dt = Mathf.Max(0.001f, Time.unscaledDeltaTime);
                if (want)
                {
                    if (!_numbManaged)
                    {
                        _numbManaged = true;
                        if (gui.staminaCanvasGroup != null) DOTween.Kill(gui.staminaCanvasGroup, false);
                        if (gui.mushroomsCanvasGroup != null) DOTween.Kill(gui.mushroomsCanvasGroup, false);
                    }
                    // 体力条平滑隐藏期间保证父物体处于激活态, 否则切回非麻木选手时 CanvasGroup 所在物体可能处于关闭态
                    if (gui.staminaCanvasGroup != null)
                    {
                        if (!gui.staminaCanvasGroup.gameObject.activeSelf) gui.staminaCanvasGroup.gameObject.SetActive(true);
                        gui.staminaCanvasGroup.alpha = Mathf.MoveTowards(gui.staminaCanvasGroup.alpha, 0f, dt);
                    }
                    if (gui.mushroomsCanvasGroup != null)
                    {
                        gui.mushroomsCanvasGroup.alpha = Mathf.MoveTowards(gui.mushroomsCanvasGroup.alpha, 1f, dt);
                        if (!gui.mushroomsCanvasGroup.gameObject.activeSelf) gui.mushroomsCanvasGroup.gameObject.SetActive(true);
                    }
                }
                else
                {
                    // 体力条与蘑菇层对称平滑恢复; staminaCanvasGroup 在原版中只在 StartNumb/StopNumb 改 alpha, 必须主动恢复
                    float stamAlpha = gui.staminaCanvasGroup != null
                        ? Mathf.MoveTowards(gui.staminaCanvasGroup.alpha, 1f, dt * 2f) : 1f;
                    float mushAlpha = gui.mushroomsCanvasGroup != null
                        ? Mathf.MoveTowards(gui.mushroomsCanvasGroup.alpha, 0f, dt * 2f) : 0f;
                    if (gui.staminaCanvasGroup != null)
                    {
                        if (!gui.staminaCanvasGroup.gameObject.activeSelf) gui.staminaCanvasGroup.gameObject.SetActive(true);
                        gui.staminaCanvasGroup.alpha = stamAlpha;
                    }
                    if (gui.mushroomsCanvasGroup != null)
                    {
                        gui.mushroomsCanvasGroup.alpha = mushAlpha;
                        if (mushAlpha <= 0.001f && gui.mushroomsCanvasGroup.gameObject.activeSelf)
                            gui.mushroomsCanvasGroup.gameObject.SetActive(false);
                    }
                    if (stamAlpha >= 0.999f && mushAlpha <= 0.001f)
                    {
                        _numbManaged = false;
                        if (gui.staminaCanvasGroup != null) gui.staminaCanvasGroup.alpha = 1f;
                        if (gui.mushroomsCanvasGroup != null) gui.mushroomsCanvasGroup.alpha = 0f;
                    }
                }
            }
            catch { }
        }

        // 投影/回放激活期间屏蔽本地躯壳的 StartNumb/StopNumb (它的 DOFade.OnComplete 会把蘑菇层关掉、体力条拉回 1)
        private static bool IsNumbProjectionManaged => SpectatorWorldView.ReplayModeActive
            || SpectatorWorldView.IsActive()
            || SpectatorNativeHud.IsProjectionActive();

        [HarmonyPatch(typeof(GUIManager), "StartNumb")]
        public static class SpectatorNumbStartGuardPatch
        {
            public static bool Prefix()
            {
                return !IsNumbProjectionManaged;
            }
        }

        [HarmonyPatch(typeof(GUIManager), "StopNumb")]
        public static class SpectatorNumbStopGuardPatch
        {
            public static bool Prefix()
            {
                if (!IsNumbProjectionManaged) return true;
                // 已被屏蔽期间若 _numbManaged 正由 PCSR 接管, 交给 ApplyNumbMask 自己驱动恢复, 不走本地 StopNumb
                return !_numbManaged;
            }
        }

        private static void ApplyBlindOverlay(float remainSeconds, LiveState state, float now)
        {
            bool attached;
            if (SpectatorWorldView.ReplayModeActive)
            {
                ReplayPlaybackService rp = ReplayPlaybackService.Instance;
                attached = rp != null && rp.Attached;
            }
            else
            {
                SpectatorService spec = SpectatorService.Instance;
                attached = spec != null && spec.Active && spec.Attached;
            }
            bool active = remainSeconds > 0.05f && attached && state != null;
            // 排除死亡/完全昏迷时不挡屏幕, 与原版 IllegalScreenEffect 一致
            if (active && (state.Flags & 8) != 0) active = false;

            if (!active)
            {
                if (_blindOverlayActive)
                {
                    _blindOverlayActive = false;
                    if (_blindQuad != null) _blindQuad.SetActive(false);
                }
                return;
            }

            _blindOverlayActive = true;
            if (_blindQuad == null)
            {
                Camera cam = Camera.main;
                if (cam == null && MainCamera.instance != null) cam = MainCamera.instance.GetComponent<Camera>() ?? MainCamera.instance.GetComponentInChildren<Camera>();
                if (cam == null) return;
                _blindQuad = GameObject.CreatePrimitive(PrimitiveType.Quad);
                UnityEngine.Object.DestroyImmediate(_blindQuad.GetComponent<Collider>());
                _blindQuad.name = "PCSR_SpectatorBlindOverlay";
                _blindQuad.transform.SetParent(cam.transform, false);
                _blindQuad.transform.localPosition = new Vector3(0f, 0f, 0.5f);
                _blindQuad.transform.localRotation = Quaternion.identity;
                _blindQuad.transform.localScale = new Vector3(4f, 4f, 1f);
                Renderer r = _blindQuad.GetComponent<Renderer>();
                Shader sh = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Transparent");
                _blindMat = new Material(sh);
                r.sharedMaterial = _blindMat;
                r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                r.receiveShadows = false;
            }
            _blindQuad.SetActive(true);
            GUIManager gui = GUIManager.instance;
            bool photosensitive = gui != null && gui.photosensitivity;
            float alpha = Mathf.Clamp01(remainSeconds / 3f) * (photosensitive ? 0.35f : 0.9f);
            if (_blindMat != null)
            {
                _blindMat.color = new Color(1f, 1f, 1f, alpha);
                if (_blindMat.HasProperty("_Color")) _blindMat.SetColor("_Color", new Color(1f, 1f, 1f, alpha));
            }
        }

        private static bool IsFocusInsideSyncedAntiSphere(LiveState state)
        {
            byte slot = SpectatorWorldView.ResolveFocusSlot(out bool found);
            if (!found) return false;
            // 回放优先用回放轨道采样位置 (不依赖 LiveGhostManager); 自由视角下看相机是否处于力场内
            if (SpectatorWorldView.ReplayModeActive)
            {
                ReplayPlaybackService rp = ReplayPlaybackService.Instance;
                Vector3 head;
                bool ok = false;
                if (!rp.Attached)
                {
                    Camera cam = Camera.main;
                    if (cam != null) { head = cam.transform.position; ok = true; }
                    else return false;
                }
                else
                {
                    int fi = rp.Tracks.Count > 0 ? Mathf.Clamp(rp.FocusIndex, 0, rp.Tracks.Count - 1) : 0;
                    ok = rp.TryGetSlotHeadPos((byte)fi, out head);
                }
                return ok && SpectatorWorldView.IsPointInAntiSphere(slot, head);
            }
            Vector3 headLive = Vector3.zero;
            bool hasHead = false;
            try
            {
                LiveGhostManager mgr = LiveGhostManager.Instance;
                if (mgr != null) hasHead = mgr.TryGetHeadPosition(slot, out headLive);
            }
            catch { }
            if (!hasHead && state != null) { headLive = state.Position + Vector3.up * 0.8f; hasHead = headLive.sqrMagnitude > 0.01f; }
            if (!hasHead) return false;
            return SpectatorWorldView.IsPointInAntiSphere(slot, headLive);
        }

        private static void ApplyAntiSphereFx(bool inside)
        {
            if (inside == _antiFxActive) return;
            GUIManager gui = GUIManager.instance;
            if (gui == null || gui.antiSVFX == null) return;
            try
            {
                _antiFxActive = inside;
                if (inside) gui.StartAnti(); else gui.EndAnti();
            }
            catch { }
        }

        public static void Reset()
        {
            _numbManaged = false;
            GUIManager gui = GUIManager.instance;
            if (gui != null)
            {
                if (gui.staminaCanvasGroup != null) { DOTween.Kill(gui.staminaCanvasGroup, false); gui.staminaCanvasGroup.alpha = 1f; }
                if (gui.mushroomsCanvasGroup != null) { DOTween.Kill(gui.mushroomsCanvasGroup, false); gui.mushroomsCanvasGroup.alpha = 0f; gui.mushroomsCanvasGroup.gameObject.SetActive(false); }
                if (_antiFxActive && gui.antiSVFX != null) { try { gui.EndAnti(); } catch { } }
            }
            _antiFxActive = false;
            if (_blindQuad != null) { UnityEngine.Object.Destroy(_blindQuad); _blindQuad = null; _blindMat = null; }
            _blindOverlayActive = false;
            // 恢复幽灵材质 PropertyBlock (置 null 会清掉 GhostModelFactory 的其他属性, 因此只把 StatusGlow 清零)
            foreach (KeyValuePair<byte, GhostGlowState> kv in GlowStates) kv.Value.LastAppliedTime = -1f;
            GlowStates.Clear();
            RootCacheBySlot.Clear();
            SupportsGlowCache.Clear();
            try
            {
                LiveGhostManager mgr = LiveGhostManager.Instance;
                if (mgr != null)
                {
                    FieldInfo ghostsFi = typeof(LiveGhostManager).GetField("_ghosts", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (ghostsFi != null && ghostsFi.GetValue(mgr) is IDictionary dict)
                    {
                        foreach (DictionaryEntry de in dict)
                        {
                            GameObject root = FindRootFromGhost(de.Value);
                            if (root != null) ClearGlowOnRenderers(root);
                        }
                    }
                }
                SavedMpb.Clear();
            }
            catch { }
        }

        private static GameObject FindRootFromGhost(object ghost)
        {
            try
            {
                object model = ghost.GetType().GetField("Model")?.GetValue(ghost);
                return model?.GetType().GetField("Root")?.GetValue(model) as GameObject;
            }
            catch { return null; }
        }
    }


    // 驾驶脚本组件: 由 Plugin.Awake 挂载, 每帧驱动发送与观战渲染
    public sealed class SpectatorWorldDriver : MonoBehaviour
    {
        private void Update()
        {
            try
            {
                SpectatorWorldSender.TickSender();
                SpectatorWorldView.Tick(LiveGhostManager.Instance);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("world.driver.update"))
                    PcsrLog.LogWarning("[PeakCSR] 世界同步驱动异常: " + DiagOnce.Describe(ex, "world.driver.update"));
            }
        }

        private void OnDestroy()
        {
            try
            {
                SpectatorWorldView.ClearAll();
                SpectatorWorldSender.OnSenderRoomExit();
            }
            catch { }
        }
    }

    internal static class PhotonViewBridge
    {
        public static void TryGetViewId(Component comp, out int viewId)
        {
            viewId = 0;
            try
            {
                if (comp == null) return;
                PhotonView pv = comp.GetComponent<PhotonView>();
                if (pv != null) viewId = pv.ViewID;
            }
            catch { }
        }
    }
}

