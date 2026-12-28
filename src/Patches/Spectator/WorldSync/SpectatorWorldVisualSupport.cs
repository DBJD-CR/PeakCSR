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
            public bool WasOpenAtFirstTouch;     // PCSR 首次触碰前本地是否已经真开过
            public bool ActivateWasActive;       // activateOnOpen 原始激活态
            public bool EverDrivenOpen;          // 本轮是否确实由 PCSR 打开过
        }

        // 记录所有被 PCSR 改过纯视觉状态的箱子 (long key -> 引用), 切人时未开的干净回关
        private static readonly Dictionary<long, Entry> Entries = new Dictionary<long, Entry>();
        private static FieldInfo _stateFi;
        private static Luggage[] CachedAllLuggage;
        private static float _nextLuggageCacheAt;

        public static void Apply(HashSet<long> openKeys)
        {
            if (_stateFi == null) _stateFi = typeof(Luggage).GetField("state", BindingFlags.Instance | BindingFlags.NonPublic);
            float now = Time.unscaledTime;
            if (CachedAllLuggage == null || now >= _nextLuggageCacheAt)
            {
                _nextLuggageCacheAt = now + 5f;
                CachedAllLuggage = UnityEngine.Object.FindObjectsByType<Luggage>(FindObjectsSortMode.None);
            }
            Luggage[] all = CachedAllLuggage;
            HashSet<long> seenOpen = new HashSet<long>();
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
                    // 本地真实开启的箱子: 不覆盖也不回关, 立即移出 PCSR 跟踪表
                    Entries.Remove(lkey);
                }
            }
            // 切人时把此前由 PCSR 打开、但新焦点未开过的箱子恢复关闭
            List<long> toClose = null;
            foreach (KeyValuePair<long, Entry> kv in Entries)
            {
                if (seenOpen.Contains(kv.Key)) continue;
                ClosePureVisual(kv.Value);
                if (toClose == null) toClose = new List<long>();
                toClose.Add(kv.Key);
            }
            if (toClose != null) for (int i = 0; i < toClose.Count; i++) Entries.Remove(toClose[i]);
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
                        Anim = lug.GetComponent<Animator>(),
                        WasOpenAtFirstTouch = lug.IsOpen,
                        ActivateWasActive = lug.activateOnOpen != null && lug.activateOnOpen.activeSelf
                    };
                    Entries[key] = entry;
                }
                if (lug.IsOpen && !entry.EverDrivenOpen)
                {
                    // 本地真开过的箱子无需重播动画, 只标记并保证 activateOnOpen 亮着
                    entry.WasOpenAtFirstTouch = true;
                    if (lug.activateOnOpen != null && !entry.ActivateWasActive) lug.activateOnOpen.SetActive(true);
                    return;
                }
                entry.EverDrivenOpen = true;
                // 绝不修改私有 state 字段 (否则玩家之后自己开箱时 Luggage.IsInteractible / OpenLuggageRPC 会因 state==Open 提前返回而不掉落物品!)
                // 纯视觉只需驱动 Animator 盖子弹开与 activateOnOpen 亮灯, 也不触碰任何 Collider
                if (entry.Anim != null) entry.Anim.Play("Luggage_Open", 0, 1f);
                if (lug.activateOnOpen != null) lug.activateOnOpen.SetActive(true);
            }
            catch { }
        }

        private static void ClosePureVisual(Entry e)
        {
            if (e == null) return;
            Luggage lug = e.Lug;
            try
            {
                if (!e.EverDrivenOpen) return;
                // 只要本地真实 state 是 Open (玩家自己真开过), 一律保留真实开盖外观不强行回关
                if (lug.IsOpen) return;
                e.Anim?.Rebind();
                if (e.Anim != null) e.Anim.Update(0f);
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

        public static void HideResidual(Item it)
        {
            if (it == null) return;
            _visited.Add(it);
            bool[] mask;
            if (!Saved.TryGetValue(it, out mask))
            {
                Renderer[] rs = it.GetComponentsInChildren<Renderer>(true);
                mask = new bool[rs.Length];
                for (int i = 0; i < rs.Length; i++) mask[i] = rs[i] != null && rs[i].enabled;
                Saved[it] = mask;
            }
            Renderer[] all = it.GetComponentsInChildren<Renderer>(true);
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

        public static void RestoreExcept(HashSet<Item> keep)
        {
            if (Saved.Count == 0) return;
            List<Item> toRestore = null;
            foreach (KeyValuePair<Item, bool[]> kv in Saved)
            {
                Item it = kv.Key;
                if (it == null || keep == null || !keep.Contains(it))
                {
                    if (toRestore == null) toRestore = new List<Item>();
                    toRestore.Add(it);
                    RestoreOne(it, kv.Value);
                }
            }
            if (toRestore != null) for (int i = 0; i < toRestore.Count; i++) Saved.Remove(toRestore[i]);
        }

        private static void RestoreOne(Item it, bool[] mask)
        {
            if (it == null) return;
            Renderer[] rs = it.GetComponentsInChildren<Renderer>(true);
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
                    GameObject root = FindGhostRoot(mgr, slot);
                    if (root == null || !root.activeInHierarchy) continue;

                    GhostGlowState gs;
                    if (!GlowStates.TryGetValue(slot, out gs))
                    {
                        gs = new GhostGlowState();
                        GlowStates[slot] = gs;
                    }
                    if (invincible)
                    {
                        // 脉冲重推频率 0.2s, 避免每帧材质实例化和补间重绑
                        if (now - gs.LastAppliedTime >= 0.25f)
                        {
                            gs.LastAppliedTime = now;
                            PulseRenderers(root, GoldColor, 1f, preserveOpacity: true);
                        }
                    }
                    else if (gs.LastInvincible)
                    {
                        gs.LastAppliedTime = -1f;
                        ClearGlowOnRenderers(root);
                    }
                    gs.LastInvincible = invincible;
                }
            }
            catch { }
        }

        private static FieldInfo _ghostsFiCache;
        private static FieldInfo _ghostModelFiCache;
        private static FieldInfo _modelRootFiCache;

        private static GameObject FindGhostRoot(LiveGhostManager mgr, byte slot)
        {
            try
            {
                if (_ghostsFiCache == null) _ghostsFiCache = typeof(LiveGhostManager).GetField("_ghosts", BindingFlags.Instance | BindingFlags.NonPublic);
                IDictionary dict = _ghostsFiCache != null ? _ghostsFiCache.GetValue(mgr) as IDictionary : null;
                if (dict == null || !dict.Contains(slot)) return null;
                object ghost = dict[slot];
                if (ghost == null) return null;
                if (_ghostModelFiCache == null) _ghostModelFiCache = ghost.GetType().GetField("Model", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                object model = _ghostModelFiCache != null ? _ghostModelFiCache.GetValue(ghost) : null;
                if (model == null) return null;
                if (_modelRootFiCache == null) _modelRootFiCache = model.GetType().GetField("Root", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return _modelRootFiCache != null ? _modelRootFiCache.GetValue(model) as GameObject : null;
            }
            catch { return null; }
        }

        private static readonly MaterialPropertyBlock SharedGlowMpb = new MaterialPropertyBlock();

        private static void PulseRenderers(GameObject root, Color color, float glow, bool preserveOpacity)
        {
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || !r.enabled || r is LineRenderer || r is ParticleSystemRenderer) continue;
                // 幽灵默认材质为 URP Unlit 不支持 _StatusGlow, 对支持 _StatusGlow 的材质走描边发光;
                // 不支持时改用 _BaseColor 向金色偏移做金色幽灵染色 (与 RANKED GhostModelFactory 的 Unlit 材质兼容)
                Material[] mats = r.sharedMaterials;
                bool supportsGlow = false;
                for (int m = 0; m < mats.Length; m++)
                    if (mats[m] != null && mats[m].HasProperty(StatusGlowId)) { supportsGlow = true; break; }
                // 首次发光前必须先缓存原始 PropertyBlock (内含 RANKED 写入的 _Opacity), 否则退出无敌会抹掉透明度
                SaveOriginalMpb(r);
                r.GetPropertyBlock(SharedGlowMpb);
                if (supportsGlow)
                {
                    SharedGlowMpb.SetColor(StatusColorId, color);
                    SharedGlowMpb.SetFloat(StatusGlowId, glow);
                }
                else
                {
                    Color bc = new Color(1f, 1f, 1f, 1f);
                    if (mats.Length > 0 && mats[0] != null && mats[0].HasProperty("_BaseColor"))
                        bc = mats[0].GetColor("_BaseColor");
                    // 往金色方向混色 65% 保留原色相层次, alpha 严格沿用原 _BaseColor.a (不改变透明度)
                    Color gold = Color.Lerp(bc, color, 0.65f);
                    gold.a = bc.a;
                    SharedGlowMpb.SetColor("_BaseColor", gold);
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

        private static void ClearGlowOnRenderers(GameObject root)
        {
            // 把首次发光前缓存的 PropertyBlock 原样写回, 保留幽灵自身的 _Opacity 等覆盖
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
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
                // 不在 SavedMpb 里的说明 PCSR 从未改过它的 PropertyBlock, 绝不置 null 破坏原状态
            }
        }

        private static void ApplyPlayerScreenEffects(float now, float dt)
        {
            byte focusSlot = SpectatorWorldView.ResolveFocusSlot(out bool found);
            // 获取焦点选手的 LiveState (用于反重力等, 同时支持无世界帧时的基础显示)
            LiveState focusState = null;
            try
            {
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (found && conn != null && conn.Peers != null) conn.Peers.TryGetValue(focusSlot, out focusState);
            }
            catch { }

            SpectatorWorldView.TryGetFocusFx(focusSlot, out byte fxFlags, out float blindRemain, out float fxAge);
            bool dataFresh = fxAge < 4f;

            // 1. 麻木屏蔽: 隐藏左下体力条, 显示蘑菇幻觉层 (可配置开关)
            bool numbingWanted = dataFresh && (fxFlags & 1) != 0 && Plugin.Instance != null
                && (Plugin.Instance.SpectatorNumbHudMask == null || Plugin.Instance.SpectatorNumbHudMask.Value);
            ApplyNumbMask(numbingWanted);

            // 2. 致盲白光: 独立全屏四边形相机遮罩, 只给当前观众看, 不改本地角色状态, 尊重光敏保护
            bool blindWanted = dataFresh && (fxFlags & 2) != 0 && blindRemain > 0.05f && Plugin.Instance != null
                && Plugin.Instance.SpectatorBlindWhiteout != null && Plugin.Instance.SpectatorBlindWhiteout.Value;
            ApplyBlindOverlay(blindWanted ? blindRemain : 0f, focusState, now);

            // 3. 无限体力已有彩虹条, 补充糖分冲刺后处理即便在自由视角也能看 (仍在 SyncNativeHud 投影中处理则不重复)
            // 这里只负责反重力球内 antiSVFX 跟随
            bool insideAnti = dataFresh && IsFocusInsideSyncedAntiSphere(focusState);
            ApplyAntiSphereFx(insideAnti);
        }

        private static void ApplyNumbMask(bool want)
        {
            if (!want && !_numbManaged) return;
            GUIManager gui = GUIManager.instance;
            if (gui == null) return;
            try
            {
                if (want)
                {
                    if (!_numbManaged)
                    {
                        _numbManaged = true;
                        if (gui.staminaCanvasGroup != null) DOTween.Kill(gui.staminaCanvasGroup, false);
                        if (gui.mushroomsCanvasGroup != null) DOTween.Kill(gui.mushroomsCanvasGroup, false);
                    }
                    if (gui.staminaCanvasGroup != null) gui.staminaCanvasGroup.alpha = Mathf.MoveTowards(gui.staminaCanvasGroup.alpha, 0f, Time.unscaledDeltaTime);
                    if (gui.mushroomsCanvasGroup != null)
                    {
                        gui.mushroomsCanvasGroup.alpha = Mathf.MoveTowards(gui.mushroomsCanvasGroup.alpha, 1f, Time.unscaledDeltaTime);
                        gui.mushroomsCanvasGroup.gameObject.SetActive(true);
                    }
                }
                else if (_numbManaged)
                {
                    _numbManaged = false;
                    // 非原生 HUD 投影或关闭麻木开关时恢复体力条; 若 SpectatorNativeHud 正在投影则由它接管 (alpha 由原版 Numb 驱动 0)
                    if (gui.staminaCanvasGroup != null) { DOTween.Kill(gui.staminaCanvasGroup, false); gui.staminaCanvasGroup.alpha = 1f; }
                    if (gui.mushroomsCanvasGroup != null) { DOTween.Kill(gui.mushroomsCanvasGroup, false); gui.mushroomsCanvasGroup.alpha = 0f; gui.mushroomsCanvasGroup.gameObject.SetActive(false); }
                }
            }
            catch { }
        }

        private static void ApplyBlindOverlay(float remainSeconds, LiveState state, float now)
        {
            // 只在附着第一人称或跟随状态时显示, 自由飞行不糊屏幕; 可在手册单独关
            SpectatorService spec = SpectatorService.Instance;
            bool attached = spec != null && spec.Active && spec.Attached;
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
            if (state == null) return false;
            Vector3 head = Vector3.zero;
            bool hasHead = false;
            byte slot = SpectatorWorldView.ResolveFocusSlot(out bool found);
            if (!found) return false;
            try
            {
                LiveGhostManager mgr = LiveGhostManager.Instance;
                if (mgr != null) hasHead = mgr.TryGetHeadPosition(slot, out head);
            }
            catch { }
            if (!hasHead) return false;
            return SpectatorWorldView.IsPointInAntiSphere(slot, head);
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

    // ---------- GhostPlacements 80m 距离参照修正 + 视觉补丁接管 ----------

    // 原生 GhostPlacements 用 localCharacter.Center (海滩躯壳) 判定 80m 显隐, 导致山上放置物全被关;
    // GhostPlacements 原生只有 Update 驱动 UpdateCore -> AnimateVisuals, 没有 LateUpdate; 挂在 Update 后缀确保在其显隐判定后执行
    [HarmonyPatch(typeof(GhostPlacements), "Update")]
    public static class GhostPlacementsCameraAnchorPatch
    {
        public static void Postfix(GhostPlacements __instance)
        {
            try
            {
                if (__instance == null || !PcsrLiveRaceGate.IsWatchingOthers()) return;
                SpectatorWorldPlacementsBridge.PatchVisibility(__instance);
            }
            catch { }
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

