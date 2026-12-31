using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Zorro.Core;

namespace PeakCSR
{
    // 回放关闭回放去雾时的原生雾效同步:
    // 回放里本地躯壳停泊位不动、营火只做纯视觉点燃, 原生 MapHandler.currentSegment / OrbFogHandler 雾球 origin 不会随选手推进,
    // 导致跳群系后仍被出生点或旧段雾球安全区外的浓雾糊住。这里按焦点选手的进度点/群系推进段号与雾球 origin,
    // 并还原选手点燃出口营火去雾后的雾球揭示消散状态, 距离雾/高度雾交还给 AmbienceManager/DayNightManager
    internal static class ReplayNativeFogSync
    {
        private static readonly AccessTools.FieldRef<MapHandler, int> CurrentSegmentRef =
            AccessTools.FieldRefAccess<MapHandler, int>("currentSegment");
        private static readonly AccessTools.FieldRef<OrbFogHandler, FogSphere> SphereRef =
            AccessTools.FieldRefAccess<OrbFogHandler, FogSphere>("sphere");
        private static readonly AccessTools.FieldRef<OrbFogHandler, FogSphereOrigin[]> OriginsRef =
            AccessTools.FieldRefAccess<OrbFogHandler, FogSphereOrigin[]>("origins");
        private static readonly AccessTools.FieldRef<DayNightManager, float> ProfileBlendRef =
            AccessTools.FieldRefAccess<DayNightManager, float>("profileBlend");
        private static readonly MethodInfo ApplyMeshEffectsMethod =
            typeof(OrbFogHandler).GetMethod("ApplyMeshEffects", BindingFlags.Instance | BindingFlags.NonPublic);

        private static int _appliedSegIdx = -1;
        private static float _segSwitchRealtime = -10f;
        private static float _curFogHeight = -100f;
        private static bool _fogHeightInit;
        private static readonly List<MapHandler.MapSegment> SegScratch = new List<MapHandler.MapSegment>();

        public static void Reset()
        {
            _appliedSegIdx = -1;
            _segSwitchRealtime = -10f;
            _fogHeightInit = false;
        }

        // 在 LateUpdate 每帧调用 (去雾关闭时)
        public static void Tick(ReplayPlaybackService svc)
        {
            if (svc == null) return;
            MapHandler mh = MapHandler.Exists ? MapHandler.Instance : null;
            OrbFogHandler orb = Singleton<OrbFogHandler>.Instance != null ? OrbFogHandler.Instance : null;
            if (mh == null || mh.segments == null || mh.segments.Length == 0) return;

            int segIdx = ResolveFocusSegmentSlot(svc, mh);
            segIdx = Mathf.Clamp(segIdx, 0, mh.segments.Length - 1);

            bool segChanged = segIdx != _appliedSegIdx;
            if (segChanged)
            {
                _appliedSegIdx = segIdx;
                _segSwitchRealtime = Time.unscaledTime;
                ApplySegmentSwitch(mh, orb, segIdx);
            }

            // 高度雾基准: 当前段入口营火海拔以下 45m, 保证当前段地面与上方地形都在雾面之上, 往下看仍有原生雾层
            float targetFogY = ResolveTargetFogHeight(mh, segIdx, svc);
            float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            if (!_fogHeightInit) { _curFogHeight = targetFogY; _fogHeightInit = true; }
            else _curFogHeight = Mathf.Lerp(_curFogHeight, targetFogY, Mathf.Clamp01(dt * 3f));
            Shader.SetGlobalFloat("FogHeight", _curFogHeight);

            Fog fogComp = Object.FindAnyObjectByType<Fog>();
            if (fogComp != null) fogComp.fogHeight = _curFogHeight;
            if (Character.localCharacter != null && Character.localCharacter.data != null)
                Character.localCharacter.data.isInFog = false;

            if (orb != null)
            {
                FogSphere sphere = SphereRef != null ? SphereRef(orb) : null;
                FogSphereOrigin[] origins = OriginsRef != null ? OriginsRef(orb) : null;
                bool originHasFog = origins == null || segIdx >= origins.Length || origins[segIdx] == null || !origins[segIdx].disableFog;

                // 锁定开营火后的揭示完成态: 禁止 OrbFogHandler 计时自动收缩雾球安全区
                orb.hasArrived = true;
                orb.isMoving = false;
                orb.PlayersAreResting = true;
                orb.dispelFogAmount = 0f;
                orb.currentCloseFog = 1f;
                Shader.SetGlobalFloat("CloseDistanceMod", 1f);

                if (sphere != null)
                {
                    if (!originHasFog)
                    {
                        if (sphere.gameObject.activeSelf) sphere.gameObject.SetActive(false);
                        Shader.SetGlobalFloat("FogEnabled", 0f);
                    }
                    else
                    {
                        if (!sphere.gameObject.activeSelf) sphere.gameObject.SetActive(true);
                        // 切群系后前 2.2s 模拟开营火去雾的雾球消散过渡, 平时稳定在揭示完成态 (ENABLE=0, 无球形浓雾遮挡)
                        float since = Time.unscaledTime - _segSwitchRealtime;
                        float enableVal = since < 2.2f ? Mathf.Clamp01(1f - since / 2.2f) : 0f;
                        sphere.ENABLE = enableVal;
                        sphere.REVEAL_AMOUNT = 0f;
                        if (sphere.currentSize < 200f) sphere.currentSize = orb.currentSize = Mathf.Max(orb.currentSize, 650f);
                        Shader.SetGlobalFloat("FogEnabled", enableVal);
                        Shader.SetGlobalFloat("_FogSphereSize", sphere.currentSize);
                        Shader.SetGlobalVector("FogCenter", sphere.fogPoint);
                    }
                }
            }

            // 距离雾 MAXFOG 由 AmbienceManager.Update 原生驱动, 仅在刚切群系的揭示过渡期内做平滑淡入
            AmbienceManager am = AmbienceManager.instance;
            float nativeMaxFog = am != null ? am.maxFog : 500f;
            if (nativeMaxFog < 50f || nativeMaxFog > 5000f) nativeMaxFog = 500f;
            float sinceSwitch = Time.unscaledTime - _segSwitchRealtime;
            if (sinceSwitch < 2.2f)
            {
                float t = Mathf.Clamp01(sinceSwitch / 2.2f);
                Shader.SetGlobalFloat("MAXFOG", Mathf.Lerp(260f, nativeMaxFog, t));
            }
            else if (am != null)
            {
                Shader.SetGlobalFloat("MAXFOG", am.maxFog);
            }
        }

        private static void ApplySegmentSwitch(MapHandler mh, OrbFogHandler orb, int segIdx)
        {
            try
            {
                CurrentSegmentRef(mh) = segIdx;
                MapHandler.MapSegment seg = mh.segments[segIdx];
                if (seg != null)
                {
                    if (seg.segmentParent != null && !seg.segmentParent.activeSelf) seg.segmentParent.SetActive(true);
                    if (seg.segmentCampfire != null && !seg.segmentCampfire.activeSelf) seg.segmentCampfire.SetActive(true);
                    DayNightManager dn = DayNightManager.instance;
                    if (dn != null && seg.dayNightProfile != null && dn.currentProfile != seg.dayNightProfile)
                    {
                        dn.currentProfile = seg.dayNightProfile;
                        dn.newProfile = seg.dayNightProfile;
                        if (ProfileBlendRef != null) ProfileBlendRef(dn) = 0f;
                    }
                }
                if (orb != null)
                {
                    FogSphereOrigin[] origins = OriginsRef != null ? OriginsRef(orb) : null;
                    int maxOrigin = origins != null && origins.Length > 0 ? origins.Length - 1 : segIdx;
                    int originIdx = Mathf.Clamp(segIdx, 0, maxOrigin);
                    orb.SetFogOrigin(originIdx);
                    orb.currentWaitTime = 0f;
                    orb.hasArrived = true;
                    orb.isMoving = false;
                    orb.currentSize = origins != null && originIdx < origins.Length && origins[originIdx] != null
                        ? Mathf.Max(origins[originIdx].size, 300f) : 650f;
                    if (ApplyMeshEffectsMethod != null) ApplyMeshEffectsMethod.Invoke(orb, null);
                }
            }
            catch (System.Exception ex)
            {
                if (DiagOnce.First("replay.nativefog.switch"))
                    PcsrLog.LogWarning("[PeakCSR] 回放原生雾段同步异常: " + DiagOnce.Describe(ex, "replay.nativefog.switch"));
            }
        }

        private static float ResolveTargetFogHeight(MapHandler mh, int segIdx, ReplayPlaybackService svc)
        {
            MapHandler.MapSegment seg = mh.segments[segIdx];
            if (seg != null && seg.segmentCampfire != null)
                return seg.segmentCampfire.transform.position.y - 45f;
            Vector3 focus;
            if (svc.TryGetWeatherFocusPosition(out focus)) return focus.y - 90f;
            return _curFogHeight;
        }

        private static int ResolveFocusSegmentSlot(ReplayPlaybackService svc, MapHandler mh)
        {
            if (!svc.TryGetFocusProgressPoint(out int ppIdx, out Vector3 focusPos))
                return Mathf.Clamp(mh.GetCurrentSegment() != 0 ? (int)mh.GetCurrentSegment() : 0, 0, mh.segments.Length - 1);

            MountainProgressHandler mph = Singleton<MountainProgressHandler>.Instance != null ? MountainProgressHandler.Instance : null;
            if (mph != null && mph.progressPoints != null && ppIdx >= 0 && ppIdx < mph.progressPoints.Length)
            {
                Biome.BiomeType biome = mph.progressPoints[ppIdx].biome;
                for (int i = 0; i < mh.segments.Length; i++)
                    if (mh.segments[i] != null && mh.segments[i].biome == biome) return i;
            }
            return Mathf.Clamp(ppIdx, 0, mh.segments.Length - 1);
        }
    }
}
