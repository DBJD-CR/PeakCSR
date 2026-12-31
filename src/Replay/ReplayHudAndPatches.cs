using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Replay;
using RankedPeak.Seeds;
using RankedPeak.Services;
using RankedPeak.Timer;
using RankedPeak.Ui;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCSR
{
    // 回放 HUD 规则: 左上换成 PCSR 观战同款计时卡, 右上用原生 Live Race 的 RaceHudOverlay, 隐藏原版回放单幽灵 HUD
    [HarmonyPatch(typeof(NativeTimerPanel), "RefreshContent")]
    [HarmonyPriority(Priority.First)]
    public static class PcsrReplayTimerSuppressPatch
    {
        public static bool Prefix(NativeTimerPanel __instance)
        {
            if (!ReplayPlaybackService.Active) return true;
            // 只在这里调用一次观战计时卡绘制; 原 RefreshContent 返回 false 时 Harmony 默认仍会执行 Postfix,
            // 而 SpectatorTimerContentPatch (优先级 450) 自身 ShouldOverride 已在回放恒 true, 故无需手动重复调用
            return false;
        }
    }

    [HarmonyPatch(typeof(SpectatorTimerHelper), "ShouldOverride")]
    public static class PcsrReplayShouldOverrideTimerPatch
    {
        public static void Postfix(ref bool __result)
        {
            if (ReplayPlaybackService.Active) __result = true;
        }
    }

    [HarmonyPatch(typeof(TimerOverlay), "get_Visible")]
    public static class PcsrReplayTimerOverlayVisiblePatch
    {
        public static void Postfix(ref bool __result)
        {
            if (ReplayPlaybackService.Active) __result = true;
        }
    }

    // 关闭旧版 IMGUI 计时框 (Plugin.UseNativeTimer=false 时防与左上角观战计时卡叠加)
    [HarmonyPatch(typeof(TimerOverlay), "OnGUI")]
    public static class PcsrReplayTimerOverlayImguiPatch
    {
        public static bool Prefix()
        {
            return !ReplayPlaybackService.Active;
        }
    }

    // 保证左上角 NativeTimerPanel 面板激活 (即便用户设置关闭了 UseNativeTimer)
    [HarmonyPatch(typeof(NativeTimerPanel), "Update")]
    [HarmonyPriority(Priority.Last)]
    public static class PcsrReplayNativeTimerPanelActivePatch
    {
        private static FieldInfo _panelField, _builtField;
        private static MethodInfo _buildMethod;

        public static void Postfix(NativeTimerPanel __instance)
        {
            if (!ReplayPlaybackService.Active || __instance == null) return;
            if (SpectatorNoUi.NoUiEnabled && SpectatorNoUi.HideTopUi) return;
            try
            {
                if (_panelField == null) _panelField = AccessTools.Field(typeof(NativeTimerPanel), "_panel");
                if (_builtField == null) _builtField = AccessTools.Field(typeof(NativeTimerPanel), "_built");
                if (_buildMethod == null) _buildMethod = AccessTools.Method(typeof(NativeTimerPanel), "BuildPanel");
                RectTransform panel = _panelField != null ? _panelField.GetValue(__instance) as RectTransform : null;
                bool built = _builtField != null && _builtField.GetValue(__instance) is bool b && b;
                if ((!built || panel == null) && _buildMethod != null)
                {
                    _buildMethod.Invoke(__instance, null);
                    panel = _panelField.GetValue(__instance) as RectTransform;
                }
                if (panel != null)
                {
                    if (!panel.gameObject.activeSelf) panel.gameObject.SetActive(true);
                    panel.anchorMin = panel.anchorMax = new Vector2(0f, 1f);
                    panel.pivot = new Vector2(0f, 1f);
                    panel.anchoredPosition = new Vector2(20f, -20f);
                }
            }
            catch { }
        }
    }

    // 隐藏 RANKED 原版单人回放右上角 GhostStatusPanel
    [HarmonyPatch(typeof(GhostStatusPanel), "Update")]
    public static class PcsrReplaySuppressGhostStatusPatch
    {
        private static FieldInfo _panelField;

        public static bool Prefix(GhostStatusPanel __instance)
        {
            if (ReplayPlaybackService.Active)
            {
                try
                {
                    if (_panelField == null) _panelField = AccessTools.Field(typeof(GhostStatusPanel), "_panel");
                    RectTransform rt = _panelField != null ? _panelField.GetValue(__instance) as RectTransform : null;
                    if (rt != null && rt.gameObject.activeSelf) rt.gameObject.SetActive(false);
                }
                catch { }
                return false;
            }
            return true;
        }
    }

    // 右上角强制绘制并锚定 Live Race 的 RaceHudOverlay (Refresh 已由 RaceHudOverlay.UpdateCore 执行, 这里只负责显隐/位置)
    [HarmonyPatch(typeof(RaceHudOverlay), "Update")]
    [HarmonyPriority(Priority.Last)]
    public static class PcsrReplayRaceHudEnsurePatch
    {
        private static FieldInfo _panelField;
        private static bool _anchorCached;
        private static Vector2 _savedAnchorMin, _savedAnchorMax, _savedPivot;

        public static void RestoreNativeAnchor()
        {
            if (!_anchorCached) return;
            try
            {
                if (_panelField == null) _panelField = AccessTools.Field(typeof(RaceHudOverlay), "_panel");
                foreach (RaceHudOverlay overlay in UnityEngine.Object.FindObjectsByType<RaceHudOverlay>(FindObjectsSortMode.None))
                {
                    if (overlay == null || _panelField == null) continue;
                    RectTransform rt = _panelField.GetValue(overlay) as RectTransform;
                    if (rt == null) continue;
                    rt.anchorMin = _savedAnchorMin;
                    rt.anchorMax = _savedAnchorMax;
                    rt.pivot = _savedPivot;
                }
            }
            catch { }
            _anchorCached = false;
        }

        public static void Postfix(RaceHudOverlay __instance)
        {
            if (__instance == null) return;
            try
            {
                if (ReplayPlaybackService.Active && SpectatorNoUi.NoUiEnabled && SpectatorNoUi.HideTopUi)
                {
                    if (_panelField == null) _panelField = AccessTools.Field(typeof(RaceHudOverlay), "_panel");
                    RectTransform hiddenRt = _panelField != null ? _panelField.GetValue(__instance) as RectTransform : null;
                    if (hiddenRt != null && hiddenRt.gameObject.activeSelf) hiddenRt.gameObject.SetActive(false);
                    return;
                }

                if (!ReplayPlaybackService.Active)
                {
                    RestoreNativeAnchor();
                    return;
                }

                if (_panelField == null) _panelField = AccessTools.Field(typeof(RaceHudOverlay), "_panel");
                RectTransform rt = _panelField.GetValue(__instance) as RectTransform;
                if (rt == null) return;

                if (!_anchorCached)
                {
                    _savedAnchorMin = rt.anchorMin;
                    _savedAnchorMax = rt.anchorMax;
                    _savedPivot = rt.pivot;
                    _anchorCached = true;
                }

                if (!rt.gameObject.activeSelf) rt.gameObject.SetActive(true);

                rt.anchorMin = new Vector2(1f, 1f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.pivot = new Vector2(1f, 1f);
                rt.anchoredPosition = new Vector2(-20f, -20f);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(CustomRunModal), "OpenRace")]
    public static class PcsrReplayBlockCustomRunModalPatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }

    // 回放期间拦截 RaceService 网络更新/状态回包, 保护 synthetic RaceInfo 不被覆盖
    [HarmonyPatch(typeof(RaceService), "Update")]
    [HarmonyPriority(Priority.First)]
    public static class PcsrReplayBlockRaceServiceUpdatePatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }

    [HarmonyPatch(typeof(RaceService), "ApplyState", new Type[] { typeof(string) })]
    public static class PcsrReplayBlockRaceApplyStatePatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }

    [HarmonyPatch(typeof(RaceService), "LeaveRace")]
    public static class PcsrReplayBlockLeaveRacePatch
    {
        public static bool Prefix(RaceService __instance)
        {
            if (!ReplayPlaybackService.Active || __instance == null) return true;
            RaceInfo cur = __instance.CurrentRace;
            // 只拦截当前 synthetic race 的退房, 准备阶段退旧房走正常 LeaveRace
            if (cur != null && cur.Status == "running" && RaceService.Instance != null
                && ReplayPlaybackService.Instance != null
                && ReferenceEquals(cur, GetSyntheticRaceField()))
                return false;
            return true;
        }

        private static object GetSyntheticRaceField()
        {
            FieldInfo fi = typeof(ReplayPlaybackService).GetField("_syntheticRace", BindingFlags.Instance | BindingFlags.NonPublic);
            return fi != null && ReplayPlaybackService.Instance != null ? fi.GetValue(ReplayPlaybackService.Instance) : null;
        }
    }

    [HarmonyPatch(typeof(ReplayService), "Update")]
    public static class PcsrReplayBlockRankedReplayServicePatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }

    // 回放期间禁止匹配/自动续排推进 (防止切图后回到主菜单瞬间误开排队)
    [HarmonyPatch(typeof(MatchCoordinator), "TickActiveSession")]
    public static class PcsrReplayBlockActiveSessionTickPatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Busy;
    }

    [HarmonyPatch(typeof(WeatherSync), "TryGetClock")]
    [HarmonyPriority(Priority.First)]
    public static class PcsrReplayWeatherClockPatch
    {
        public static bool Prefix(ref int seed, ref float seconds, ref bool __result)
        {
            if (!ReplayPlaybackService.Active) return true;
            ReplayPlaybackService svc = ReplayPlaybackService.Instance;
            if (svc == null || svc.Meta == null) return true;
            seed = svc.Meta.Seed > 0 ? svc.Meta.Seed : 1;
            seconds = svc.ElapsedSeconds;
            __result = true;
            return false;
        }
    }

    // 把两条轨道分段数据同步进 SpectatorSplitLedger (每 0.5s 一次; 按回放时钟过滤尚未到达的分段)
    public sealed class ReplayTimerBridge : MonoBehaviour
    {
        private sealed class ResolvedSplit
        {
            public long CumMs;
            public int BoundaryIdx = -1; // -1 = NADIR
        }

        private static ReplayTimerBridge _active;
        private float _nextRefreshAt;
        private readonly Dictionary<int, long> _boundariesScratch = new Dictionary<int, long>();
        private readonly List<ResolvedSplit>[] _resolvedByTrack = new List<ResolvedSplit>[2];
        private List<SpectatorSplitLedger.WatchSegment> _cachedSegs;
        private int _resolvedTrackCount;

        public static void EnsureHook(ReplayPackage pkg)
        {
            if (_active != null) Destroy(_active.gameObject);
            GameObject go = new GameObject("PCSR_ReplayTimerBridge");
            DontDestroyOnLoad(go);
            _active = go.AddComponent<ReplayTimerBridge>();
            _active.PrecomputeMappings(pkg);
            _active.ApplyNow(pkg);
        }

        // 映射只在开始播放时算一次 (含同名群系顺序匹配), 每 0.5s 的刷新仅做时钟比较, 无 O(Splits²) 开销
        private void PrecomputeMappings(ReplayPackage pkg)
        {
            _resolvedByTrack[0] = new List<ResolvedSplit>();
            _resolvedByTrack[1] = new List<ResolvedSplit>();
            _resolvedTrackCount = Math.Min(2, pkg.Tracks.Count);
            RaceInfo fakeRace = RaceService.Instance != null ? RaceService.Instance.CurrentRace : null;
            if (fakeRace == null)
                fakeRace = new RaceInfo { Route = pkg.Meta.Route, LevelIndex = pkg.Meta.LevelIndex, Ascent = pkg.Meta.Ascent, Status = "running" };
            List<SpectatorSplitLedger.WatchSegment> segs = SpectatorSplitLedger.GetWatchSegments(fakeRace);
            _cachedSegs = segs;
            if (segs == null) return;

            for (int i = 0; i < _resolvedTrackCount; i++)
            {
                ReplayTrack t = pkg.Tracks[i];
                var list = _resolvedByTrack[i];
                if (t.Splits == null) continue;
                var occurrenceByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int k = 0; k < t.Splits.Count; k++)
                {
                    ReplaySplit sp = t.Splits[k];
                    if (sp == null || sp.CumMs <= 0) continue;
                    if (string.Equals(sp.Key, "NADIR", StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(new ResolvedSplit { CumMs = sp.CumMs, BoundaryIdx = -1 });
                        continue;
                    }
                    string key = sp.Key ?? "";
                    occurrenceByKey.TryGetValue(key, out int seen);
                    occurrenceByKey[key] = seen + 1;
                    int occ = 0, boundary = -1;
                    for (int s = 0; s < segs.Count; s++)
                    {
                        if (segs[s].IsNadir || segs[s].IsFinal) continue;
                        if (string.Equals(segs[s].Key, key, StringComparison.OrdinalIgnoreCase))
                        {
                            if (occ == seen) { boundary = segs[s].LastPointIdx; break; }
                            occ++;
                        }
                    }
                    if (boundary < 0)
                    {
                        // 终段 Key 或非群系 key 回退按 IsFinal 边界匹配
                        for (int s = 0; s < segs.Count; s++)
                            if (!segs[s].IsNadir && string.Equals(segs[s].Key, key, StringComparison.OrdinalIgnoreCase)) { boundary = segs[s].LastPointIdx; break; }
                    }
                    if (boundary >= 0) list.Add(new ResolvedSplit { CumMs = sp.CumMs, BoundaryIdx = boundary });
                }
            }
        }

        private void Update()
        {
            if (!ReplayPlaybackService.Active)
            {
                Destroy(gameObject);
                return;
            }
            if (Time.unscaledTime < _nextRefreshAt) return;
            _nextRefreshAt = Time.unscaledTime + 0.5f;
            ApplyNow(ReplayPlaybackService.Instance != null ? ReplayPlaybackService.Instance.Package : null);
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(_active, this)) _active = null;
        }

        private void ApplyNow(ReplayPackage pkg)
        {
            if (pkg == null || pkg.Meta == null || ReplayPlaybackService.Instance == null) return;
            List<SpectatorSplitLedger.WatchSegment> segs = _cachedSegs;
            long clockMs = Math.Max(0L, ReplayPlaybackService.Instance.ElapsedMs);

            for (int i = 0; i < _resolvedTrackCount && i < pkg.Tracks.Count; i++)
            {
                ReplayTrack t = pkg.Tracks[i];
                if (string.IsNullOrEmpty(t.SteamId)) continue;

                _boundariesScratch.Clear();
                long nadirEnterMs = 0, peakMs = 0;
                bool inNadir = false;
                List<ResolvedSplit> resolved = _resolvedByTrack[i];
                if (resolved != null)
                {
                    for (int k = 0; k < resolved.Count; k++)
                    {
                        ResolvedSplit rs = resolved[k];
                        if (rs.CumMs > clockMs) continue;
                        if (rs.BoundaryIdx < 0)
                        {
                            nadirEnterMs = rs.CumMs;
                            inNadir = true;
                        }
                        else
                        {
                            _boundariesScratch[rs.BoundaryIdx] = rs.CumMs;
                        }
                    }
                }

                // 只有真登顶完赛轨道才把 TotalMs 作为 peakMs 写入台账, DNF 轨道 TotalMs 仅作末帧时间不作登顶时刻
                long trackTotal = t.Summited && t.TotalMs > 0 ? t.TotalMs : 0;
                if (trackTotal > 0 && clockMs >= trackTotal)
                {
                    peakMs = trackTotal;
                    if (segs != null)
                    {
                        for (int s = 0; s < segs.Count; s++)
                        {
                            if (segs[s].IsFinal && !segs[s].IsNadir)
                            {
                                _boundariesScratch[segs[s].LastPointIdx] = trackTotal;
                                break;
                            }
                        }
                    }
                }

                SpectatorSplitLedger.LoadReplaySplits(t.SteamId, _boundariesScratch, nadirEnterMs, inNadir, peakMs);
            }
        }
    }
}
