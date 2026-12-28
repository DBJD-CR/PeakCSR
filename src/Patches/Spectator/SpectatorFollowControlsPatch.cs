using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Ui;
using UnityEngine;

namespace PeakCSR
{
    // 观战跟随手感优化: 基点对齐玩家视角相机位置, 支持滚轮推拉视距与零视距第一人称朝向
    internal static class SpectatorFollowZoom
    {
        public const float MinOffset = 0f;
        public const float MaxOffset = 80f;
        public const float Step = 15f;
        public const float FallbackDefaultOffset = 0f;

        private static readonly int VertexGhostId = Shader.PropertyToID("_VertexGhost");

        private static float _offset = -1f;
        private static int _hiddenSlot = -1;
        private static float _lastHiddenMaintainAt;

        // 除 mainRenderer 外的头/脸/帽/裤裙/绶带等部件直接禁用 Renderer;
        // mainRenderer 保持开启并设 _VertexGhost=1, 由本体 shader 顶点裁剪只留手/脚/鞋
        private static readonly List<Renderer> _disabledBodyRenderers = new List<Renderer>();
        private static readonly List<Renderer> _bodyTargets = new List<Renderer>();
        private static readonly HashSet<string> _bodyPaths = new HashSet<string>();
        private static string _mainRendererPath;
        private static Transform _bodyPathsSourceRoot;
        private static Transform _hiddenBodyRoot;
        private static Renderer _hiddenMainRenderer;
        private static readonly List<Material> _hiddenMainMaterials = new List<Material>();

        private static bool _fpActive;
        private static float _fpYaw;
        private static float _fpPitch;
        private static int _fpSlot = -1;

        // 当前被视距补丁隐藏的选手槽位 (-1 = 无), 供名牌补丁与外部查询
        public static int HiddenSlot => _hiddenSlot;

        public static float DefaultOffset
        {
            get
            {
                try
                {
                    Plugin plugin = Plugin.Instance;
                    if (plugin != null && plugin.SpectatorDefaultAttachDistance != null)
                    {
                        return Mathf.Clamp(plugin.SpectatorDefaultAttachDistance.Value, MinOffset, MaxOffset);
                    }
                }
                catch { }
                return FallbackDefaultOffset;
            }
        }

        // 当前帧是否处于第一人称跟随 (0 视距 + 开启第一人称朝向): 供鼠标输入屏蔽判定
        public static bool FirstPersonFollowActive { get; internal set; }

        public static float Offset
        {
            get { return _offset >= 0f ? _offset : DefaultOffset; }
            set { _offset = Mathf.Clamp(value, MinOffset, MaxOffset); }
        }

        public static bool FirstPersonLookEnabled
        {
            get
            {
                Plugin plugin = Plugin.Instance;
                return plugin != null
                    && plugin.SpectatorFirstPersonLook != null
                    && plugin.SpectatorFirstPersonLook.Value;
            }
        }

        public static void Scroll(float delta)
        {
            Offset = Offset - delta * Step;
        }

        // 只重置视距; 被隐藏的模型交给下一帧 UpdateGhostVisibility 或显式 RestoreAllGhosts 恢复
        public static void Reset()
        {
            _offset = -1f;
            FirstPersonFollowActive = false;
        }

        public static void MarkDetached()
        {
            FirstPersonFollowActive = false;
        }

        // 切槽或退出附着时重置第一人称平滑锚点, 防止跨选手朝向跳变
        public static void ResetFirstPersonAnchor()
        {
            _fpSlot = -1;
            _fpActive = false;
        }

        // 取玩家视角相机基点: 优先头部骨骼位置, 取不到骨骼时退回身体位置上方眼高
        public static Vector3 CameraBasePosition(LiveGhostManager ghosts, int slot, Vector3 fallbackPos)
        {
            try
            {
                Vector3 head;
                if (ghosts != null && slot >= 0 && ghosts.TryGetHeadPosition((byte)slot, out head))
                {
                    return head;
                }
            }
            catch { }
            return fallbackPos + Vector3.up * 1.6f;
        }

        // 读取被观战选手实时上报的视角朝向 (LiveFrame 字段 12: LookYawDegrees / LookPitchDegrees)
        public static bool TryGetPeerLook(int slot, out float yaw, out float pitch)
        {
            yaw = 0f;
            pitch = 0f;
            try
            {
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn == null || conn.Peers == null || slot < 0) return false;
                LiveState state;
                if (!conn.Peers.TryGetValue((byte)slot, out state) || state == null || !state.LookKnown)
                {
                    return false;
                }
                yaw = state.LookYawDegrees;
                // lookValues.y 经 LookToEuler 取负后作为欧拉 X 轴
                pitch = Mathf.Clamp(-state.LookPitchDegrees, -89f, 89f);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void ApplyFirstPersonRotation(SpectatorService svc, int slot, AccessTools.FieldRef<SpectatorService, float> pitchRef, AccessTools.FieldRef<SpectatorService, float> yawRef)
        {
            float targetYaw;
            float targetPitch;
            if (!TryGetPeerLook(slot, out targetYaw, out targetPitch)) return;

            float dt = Mathf.Max(0.001f, Time.unscaledDeltaTime);
            if (!_fpActive || _fpSlot != slot)
            {
                _fpActive = true;
                _fpSlot = slot;
                _fpYaw = targetYaw;
                _fpPitch = targetPitch;
            }
            else
            {
                float t = 1f - Mathf.Exp(-dt * 20f);
                _fpYaw = Mathf.LerpAngle(_fpYaw, targetYaw, t);
                _fpPitch = Mathf.Lerp(_fpPitch, targetPitch, t);
            }

            pitchRef(svc) = _fpPitch;
            yawRef(svc) = _fpYaw;
        }

        public static void ResetFirstPersonActiveOnly()
        {
            _fpActive = false;
        }

        public static void UpdateGhostVisibility(int slotToHide)
        {
            if (_hiddenSlot == slotToHide)
            {
                if (slotToHide >= 0 && Time.unscaledTime >= _lastHiddenMaintainAt)
                {
                    _lastHiddenMaintainAt = Time.unscaledTime + 0.25f;
                    ApplyBodyOnlyHide(slotToHide);
                }
                return;
            }

            _hiddenSlot = slotToHide;
            RestoreDisabledBodyRenderers();
            _lastHiddenMaintainAt = Time.unscaledTime + 0.25f;

            if (slotToHide >= 0)
            {
                ApplyBodyOnlyHide(slotToHide);
            }
        }

        public static void RestoreAllGhosts(LiveGhostManager ghosts)
        {
            if (_hiddenSlot < 0 && _disabledBodyRenderers.Count == 0 && _hiddenMainMaterials.Count == 0) return;
            _hiddenSlot = -1;
            RestoreDisabledBodyRenderers();
        }

        // 近零视距隐藏头身/帽饰, 用 _VertexGhost 保留 mainRenderer 上的手部、脚部与鞋子材质; 手持道具/背包照常绘制
        private static void ApplyBodyOnlyHide(int slot)
        {
            try
            {
                Transform root = FindGhostRoot(LiveGhostManager.Instance, slot);
                if (root == null) return;

                if (_hiddenBodyRoot != root)
                {
                    _hiddenBodyRoot = root;
                    RebuildBodyTargets(root);
                }

                for (int i = 0; i < _bodyTargets.Count; i++)
                {
                    Renderer r = _bodyTargets[i];
                    if (r != null && r.enabled)
                    {
                        r.enabled = false;
                        _disabledBodyRenderers.Add(r);
                    }
                }

                ApplyMainRendererHide(root);
            }
            catch { }
        }

        private static void ApplyMainRendererHide(Transform root)
        {
            if (root == null || string.IsNullOrEmpty(_mainRendererPath)) return;
            Transform t = root.Find(_mainRendererPath);
            Renderer r = t != null ? t.GetComponent<Renderer>() : null;
            if (r == null) return;

            bool hasVertexGhost = false;
            Material[] shared = r.sharedMaterials;
            for (int i = 0; i < shared.Length; i++)
            {
                if (shared[i] != null && shared[i].HasProperty(VertexGhostId)) { hasVertexGhost = true; break; }
            }

            // 纯色幽灵材质不支持顶点裁剪时退回直接关闭主网格, 避免整具身体糊在镜头里
            if (!hasVertexGhost)
            {
                if (r.enabled) { r.enabled = false; _disabledBodyRenderers.Add(r); }
                return;
            }

            if (!r.enabled) r.enabled = true;
            if (_hiddenMainRenderer != r)
            {
                RestoreMainRendererMaterial();
                _hiddenMainRenderer = r;
            }
            if (_hiddenMainMaterials.Count == 0)
            {
                for (int i = 0; i < shared.Length; i++)
                {
                    if (shared[i] != null && shared[i].HasProperty(VertexGhostId) && !_hiddenMainMaterials.Contains(shared[i]))
                        _hiddenMainMaterials.Add(shared[i]);
                }
            }
            for (int i = 0; i < _hiddenMainMaterials.Count; i++)
            {
                Material m = _hiddenMainMaterials[i];
                if (m != null) m.SetFloat(VertexGhostId, 1f);
            }
        }

        private static void RestoreMainRendererMaterial()
        {
            for (int i = 0; i < _hiddenMainMaterials.Count; i++)
            {
                Material m = _hiddenMainMaterials[i];
                if (m != null) m.SetFloat(VertexGhostId, 0f);
            }
            _hiddenMainMaterials.Clear();
            _hiddenMainRenderer = null;
        }

        private static void RebuildBodyTargets(Transform root)
        {
            _bodyTargets.Clear();
            EnsureBodyPaths();

            HashSet<Transform> seen = new HashSet<Transform>();
            foreach (string path in _bodyPaths)
            {
                if (string.IsNullOrEmpty(path)) continue;
                Transform t = root.Find(path);
                if (t == null || !seen.Add(t)) continue;
                Renderer r = t.GetComponent<Renderer>();
                if (r != null && !_bodyTargets.Contains(r)) _bodyTargets.Add(r);
            }
        }

        private static void RestoreDisabledBodyRenderers()
        {
            RestoreMainRendererMaterial();
            for (int i = 0; i < _disabledBodyRenderers.Count; i++)
            {
                Renderer r = _disabledBodyRenderers[i];
                if (r != null && !r.enabled) r.enabled = true;
            }
            _disabledBodyRenderers.Clear();
            _bodyTargets.Clear();
            _hiddenBodyRoot = null;
        }

        // 克隆体上的 MonoBehaviour 已被 RANKED 销毁, 借本机角色的 CustomizationRefs / HideTheBody 引用定位头身与帽饰路径
        private static void EnsureBodyPaths()
        {
            Transform localRoot = GetLocalModelRoot();
            if (localRoot == null) return;
            if (_bodyPathsSourceRoot == localRoot && _bodyPaths.Count > 0) return;

            _bodyPaths.Clear();
            _mainRendererPath = null;
            Character local = Character.localCharacter;
            CustomizationRefs cr = null;
            if (local.refs != null && local.refs.customization != null) cr = local.refs.customization.refs;
            if (cr == null) cr = local.GetComponentInChildren<CustomizationRefs>(true);

            if (cr != null)
            {
                if (cr.mainRenderer != null) _mainRendererPath = RelativePath(localRoot, cr.mainRenderer.transform);
                AddBodyRendererPath(localRoot, cr.mouthRenderer);
                AddBodyRendererPath(localRoot, cr.accessoryRenderer);
                AddBodyRendererPath(localRoot, cr.shorts);
                AddBodyRendererPath(localRoot, cr.skirt);
                AddBodyRendererPath(localRoot, cr.sashRenderer);
                AddBodyRendererPath(localRoot, cr.medalRenderer);
                AddBodyRendererPath(localRoot, cr.blindRenderer);
                AddBodyRendererPath(localRoot, cr.skeletonRenderer);
                if (cr.thirdEye != null) AddBodyTransformPath(localRoot, cr.thirdEye.transform);
                if (cr.hatTransform != null) AddBodyTransformPath(localRoot, cr.hatTransform);
                if (cr.hatShadowMeshFilter != null) AddBodyTransformPath(localRoot, cr.hatShadowMeshFilter.transform);
                AddBodyRendererArrayPath(localRoot, cr.EyeRenderers);
                AddBodyRendererArrayPath(localRoot, cr.stoneRenderers);
                AddBodyRendererArrayPath(localRoot, cr.playerHats);
                AddBodyRendererArrayPath(localRoot, cr.AllRenderers);
            }

            HideTheBody hb = (local.refs != null) ? local.refs.hideTheBody : null;
            if (hb == null) hb = local.GetComponentInChildren<HideTheBody>(true);
            if (hb != null)
            {
                // hb.body / hb.headRend 与 mainRenderer 是同一主网格时跳过, 交给 _VertexGhost 处理以保留手脚
                AddBodyRendererPathExceptMain(localRoot, hb.body);
                AddBodyRendererPathExceptMain(localRoot, hb.headRend);
                AddBodyRendererPath(localRoot, hb.sash);
                AddBodyRendererPath(localRoot, hb.medal);
                if (hb.costumes != null)
                {
                    for (int i = 0; i < hb.costumes.Length; i++) AddBodyRendererPath(localRoot, hb.costumes[i]);
                }
                if (hb.face != null)
                {
                    AddBodyTransformPath(localRoot, hb.face);
                    Renderer[] faceRends = hb.face.GetComponentsInChildren<Renderer>(true);
                    for (int i = 0; i < faceRends.Length; i++) AddBodyRendererPath(localRoot, faceRends[i]);
                }
            }

            _bodyPathsSourceRoot = localRoot;
        }

        private static Transform GetLocalModelRoot()
        {
            Character local = Character.localCharacter;
            if (local == null) return null;
            if (local.refs != null && local.refs.animator != null) return local.refs.animator.transform;
            Animator anim = local.GetComponentInChildren<Animator>(true);
            return anim != null ? anim.transform : local.transform;
        }

        private static void AddBodyRendererPath(Transform root, Renderer r)
        {
            if (r != null) AddBodyTransformPath(root, r.transform);
        }

        private static void AddBodyRendererPathExceptMain(Transform root, Renderer r)
        {
            if (r == null) return;
            string path = RelativePath(root, r.transform);
            if (!string.IsNullOrEmpty(path) && !string.Equals(path, _mainRendererPath, StringComparison.Ordinal))
                _bodyPaths.Add(path);
        }

        private static void AddBodyRendererArrayPath(Transform root, Renderer[] arr)
        {
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++) AddBodyRendererPathExceptMain(root, arr[i]);
        }

        private static void AddBodyTransformPath(Transform root, Transform t)
        {
            string path = RelativePath(root, t);
            if (string.IsNullOrEmpty(path)) return;
            if (!string.IsNullOrEmpty(_mainRendererPath)
                && (path == _mainRendererPath || path.StartsWith(_mainRendererPath + "/", StringComparison.Ordinal))) return;
            _bodyPaths.Add(path);
        }

        private static string RelativePath(Transform root, Transform t)
        {
            if (root == null || t == null) return null;
            string path = t.name;
            Transform cur = t.parent;
            while (cur != null && cur != root)
            {
                path = cur.name + "/" + path;
                cur = cur.parent;
            }
            return cur == root ? path : null;
        }

        private static FieldInfo _ghostsField;
        private static FieldInfo _modelField;
        private static FieldInfo _tagField;

        private static IDictionary GetGhostsDict(LiveGhostManager mgr)
        {
            if (mgr == null) return null;
            if (_ghostsField == null) _ghostsField = typeof(LiveGhostManager).GetField("_ghosts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            return _ghostsField != null ? _ghostsField.GetValue(mgr) as IDictionary : null;
        }

        private static Transform FindGhostRoot(LiveGhostManager mgr, int slot)
        {
            if (mgr == null || slot < 0) return null;
            try
            {
                IDictionary dict = GetGhostsDict(mgr);
                if (dict == null || !dict.Contains((byte)slot)) return null;
                object ghost = dict[(byte)slot];
                if (ghost == null) return null;
                if (_modelField == null) _modelField = ghost.GetType().GetField("Model", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                object model = _modelField != null ? _modelField.GetValue(ghost) : null;
                if (model == null) return null;
                var rootProp = model.GetType().GetProperty("Root", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                GameObject rootGo = rootProp != null ? rootProp.GetValue(model, null) as GameObject
                    : model.GetType().GetField("Root", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(model) as GameObject;
                return rootGo != null ? rootGo.transform : null;
            }
            catch { return null; }
        }

        // 从 LiveGhostManager 内部字典找名牌并直接隐藏 (O(1) 直取槽位, 不再每次全表遍历)
        public static void HideGhostTag(LiveGhostManager mgr, int slot)
        {
            try
            {
                if (mgr == null) return;
                IDictionary dict = GetGhostsDict(mgr);
                if (dict == null || !dict.Contains((byte)slot)) return;
                object ghost = dict[(byte)slot];
                if (ghost == null) return;
                if (_tagField == null) _tagField = ghost.GetType().GetField("Tag", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                GhostNameTag tag = _tagField != null ? _tagField.GetValue(ghost) as GhostNameTag : null;
                if (tag != null) tag.Hide();
            }
            catch { }
        }
    }

    // 附着点上推拉视距, 默认基点为玩家相机位置且无额外偏移
    [HarmonyPatch(typeof(SpectatorService), "DriveCamera")]
    public static class SpectatorFollowZoomPatch
    {
        private static AccessTools.FieldRef<SpectatorService, bool> _attached;
        private static AccessTools.FieldRef<SpectatorService, Transform> _rig;
        private static AccessTools.FieldRef<SpectatorService, float> _pitch;
        private static AccessTools.FieldRef<SpectatorService, float> _yaw;
        private static AccessTools.FieldRef<SpectatorService, int> _followSlot;
        private static int _lastAttachedSlot = -1;

        private static bool EnsureRefs()
        {
            if (_attached != null && _rig != null && _pitch != null && _yaw != null && _followSlot != null)
            {
                return true;
            }
            try
            {
                if (_attached == null) _attached = AccessTools.FieldRefAccess<SpectatorService, bool>("_attached");
                if (_rig == null) _rig = AccessTools.FieldRefAccess<SpectatorService, Transform>("_rig");
                if (_pitch == null) _pitch = AccessTools.FieldRefAccess<SpectatorService, float>("_pitch");
                if (_yaw == null) _yaw = AccessTools.FieldRefAccess<SpectatorService, float>("_yaw");
                if (_followSlot == null) _followSlot = AccessTools.FieldRefAccess<SpectatorService, int>("_followSlot");
            }
            catch
            {
                return false;
            }
            return _attached != null && _rig != null && _pitch != null && _yaw != null && _followSlot != null;
        }

        public static void Postfix(SpectatorService __instance)
        {
            try
            {
                LiveGhostManager ghosts = LiveGhostManager.Instance;
                if (__instance == null || !__instance.Active || !PcsrLiveRaceGate.IsWatchingOthers())
                {
                    SpectatorFollowZoom.FirstPersonFollowActive = false;
                    SpectatorFollowZoom.RestoreAllGhosts(ghosts);
                    SpectatorFollowZoom.ResetFirstPersonAnchor();
                    _lastAttachedSlot = -1;
                    return;
                }
                if (!EnsureRefs())
                {
                    SpectatorFollowZoom.FirstPersonFollowActive = false;
                    SpectatorFollowZoom.RestoreAllGhosts(ghosts);
                    return;
                }
                if (!_attached(__instance))
                {
                    SpectatorFollowZoom.FirstPersonFollowActive = false;
                    SpectatorFollowZoom.RestoreAllGhosts(ghosts);
                    SpectatorFollowZoom.ResetFirstPersonAnchor();
                    _lastAttachedSlot = -1;
                    return;
                }

                Transform rig = _rig(__instance);
                if (rig == null)
                {
                    SpectatorFollowZoom.FirstPersonFollowActive = false;
                    SpectatorFollowZoom.RestoreAllGhosts(ghosts);
                    return;
                }

                int slot = _followSlot(__instance);
                if (slot < 0 || ghosts == null)
                {
                    SpectatorFollowZoom.FirstPersonFollowActive = false;
                    SpectatorFollowZoom.RestoreAllGhosts(ghosts);
                    return;
                }

                Vector3? target = ghosts.PositionOf((byte)slot);
                if (!target.HasValue)
                {
                    SpectatorFollowZoom.FirstPersonFollowActive = false;
                    SpectatorFollowZoom.RestoreAllGhosts(ghosts);
                    return;
                }

                if (_lastAttachedSlot != slot)
                {
                    // 兜底: 即使外部路径改了 _followSlot, 切槽时也清掉旧隐藏状态并重置第一人称平滑锚点
                    SpectatorFollowZoom.UpdateGhostVisibility(-1);
                    SpectatorFollowZoom.ResetFirstPersonAnchor();
                    _lastAttachedSlot = slot;
                }

                bool typing = LiveChatOverlay.TypingActive;
                if (!typing)
                {
                    float scroll = Input.GetAxis("Mouse ScrollWheel");
                    if (Mathf.Abs(scroll) > 0.001f) SpectatorFollowZoom.Scroll(scroll);
                }

                Vector3 basePos = SpectatorFollowZoom.CameraBasePosition(ghosts, slot, target.Value);
                float distance = SpectatorFollowZoom.Offset;
                bool isZeroDistance = distance < 0.05f;
                bool fpFollow = isZeroDistance && SpectatorFollowZoom.FirstPersonLookEnabled;
                bool hideGhost = distance < 1.4f;
                SpectatorFollowZoom.FirstPersonFollowActive = fpFollow;

                if (fpFollow || typing)
                {
                    // 屏蔽鼠标转向: 先扣掉本帧 DriveCamera 已叠加的 Mouse X/Y 增量; fpFollow 再平滑对齐选手视角
                    float mx = Input.GetAxisRaw("Mouse X");
                    float my = Input.GetAxisRaw("Mouse Y");
                    if (Mathf.Abs(mx) > 0.0001f || Mathf.Abs(my) > 0.0001f)
                    {
                        _yaw(__instance) -= mx * 2.2f;
                        _pitch(__instance) = Mathf.Clamp(_pitch(__instance) + my * 2.2f, -89f, 89f);
                    }
                    if (fpFollow) SpectatorFollowZoom.ApplyFirstPersonRotation(__instance, slot, _pitch, _yaw);
                }
                else
                {
                    SpectatorFollowZoom.ResetFirstPersonActiveOnly();
                }

                Quaternion rot = Quaternion.Euler(_pitch(__instance), _yaw(__instance), 0f);
                rig.rotation = rot;
                rig.position = basePos + rot * new Vector3(0f, 0f, -distance);

                SpectatorFollowZoom.UpdateGhostVisibility(hideGhost ? slot : -1);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.follow.zoom"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战视距补丁异常: " + DiagOnce.Describe(ex, "spectator.follow.zoom"));
                }
            }
        }

        public static void Forget()
        {
            SpectatorFollowZoom.RestoreAllGhosts(LiveGhostManager.Instance);
            SpectatorFollowZoom.ResetFirstPersonAnchor();
            _lastAttachedSlot = -1;
            SpectatorFollowZoom.Reset();
        }
    }

    // 按 F 从自由飞行切回附着时同样应用配置的默认附着视距
    [HarmonyPatch(typeof(SpectatorService), "ToggleAttach")]
    public static class SpectatorToggleAttachDefaultOffsetPatch
    {
        private static AccessTools.FieldRef<SpectatorService, bool> _attached;

        public static void Postfix(SpectatorService __instance)
        {
            try
            {
                if (__instance == null || !__instance.Active) return;
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return;
                if (_attached == null) _attached = AccessTools.FieldRefAccess<SpectatorService, bool>("_attached");
                if (_attached != null && _attached(__instance))
                {
                    SpectatorFollowZoom.Reset();
                }
                else
                {
                    SpectatorFollowZoom.MarkDetached();
                }
            }
            catch { }
        }
    }

    // 视距为 0 隐藏幽灵本体时, 一并隐藏其头顶名牌, 防止第一人称视角顶部飘名字
    [HarmonyPatch(typeof(LiveGhostManager), "UpdateLabel")]
    public static class SpectatorHiddenGhostLabelPatch
    {
        public static void Postfix(LiveGhostManager __instance, byte slot)
        {
            try
            {
                if (SpectatorFollowZoom.HiddenSlot == slot)
                {
                    SpectatorFollowZoom.HideGhostTag(__instance, slot);
                }
            }
            catch { }
        }
    }

    // Tab 切到下一个选手时默认直接附着, 重置视距偏移到玩家视角相机基点
    [HarmonyPatch(typeof(SpectatorService), "JumpToSlot")]
    public static class SpectatorAutoAttachPatch
    {
        private static AccessTools.FieldRef<SpectatorService, bool> _attached;
        private static AccessTools.FieldRef<SpectatorService, int> _followSlot;

        public static void Postfix(SpectatorService __instance)
        {
            try
            {
                if (__instance == null || !__instance.Active) return;
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return;

                if (_attached == null) _attached = AccessTools.FieldRefAccess<SpectatorService, bool>("_attached");
                if (_followSlot == null) _followSlot = AccessTools.FieldRefAccess<SpectatorService, int>("_followSlot");
                if (_attached == null) return;

                _attached(__instance) = true;
                // 切槽时立即把上一名被隐藏的幽灵恢复, 再重置视距; 不再出现切回来模型仍隐藏的问题
                SpectatorFollowZoom.RestoreAllGhosts(LiveGhostManager.Instance);
                SpectatorFollowZoom.ResetFirstPersonAnchor();
                SpectatorFollowZoom.Reset();
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.follow.attach"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战自动附着补丁异常: " + DiagOnce.Describe(ex, "spectator.follow.attach"));
                }
            }
        }
    }
}
