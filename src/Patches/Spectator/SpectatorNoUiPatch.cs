using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;
using RankedPeak.Ui;
using UnityEngine;

namespace PeakCSR
{
    // 无 UI 屏蔽: 默认隐藏左下原生状态条与右下道具栏/背包; 子开关开启时连左上计时卡与右上状态同步一并隐藏
    // 采用 CanvasGroup alpha=0 而非 SetActive(false), 不干扰原版 UpdateItems/StaminaBar 状态机, 关闭开关立即原样恢复
    internal static class SpectatorNoUi
    {
        private static readonly Dictionary<CanvasGroup, float> SavedAlpha = new Dictionary<CanvasGroup, float>();
        private static readonly HashSet<CanvasGroup> FrameTargets = new HashSet<CanvasGroup>();
        private static readonly List<CanvasGroup> RestoreScratch = new List<CanvasGroup>();

        private static FieldInfo _timerPanelField;
        private static FieldInfo _raceHudPanelField;

        public static bool NoUiEnabled
        {
            get
            {
                Plugin p = Plugin.Instance;
                return p != null && p.SpectatorNoUi != null && p.SpectatorNoUi.Value;
            }
        }

        public static bool HideTopUi
        {
            get
            {
                if (!NoUiEnabled) return false;
                Plugin p = Plugin.Instance;
                return p.SpectatorNoUiHideTop == null || p.SpectatorNoUiHideTop.Value;
            }
        }

        private static bool IsSpectatingContext()
        {
            if (ReplayPlaybackService.Active) return true;
            try
            {
                if (PcsrLiveRaceGate.IsWatchingOthers()) return true;
                SpectatorService spec = SpectatorService.Instance;
                if (spec != null && spec.Active) return true;
                if (RaceService.Instance != null && RaceService.Instance.IsSpectator) return true;
            }
            catch { }
            return false;
        }

        public static void Tick(GUIManager gui)
        {
            bool active = NoUiEnabled && IsSpectatingContext();
            if (!active)
            {
                RestoreAll();
                return;
            }

            FrameTargets.Clear();
            if (gui != null)
            {
                if (gui.bar != null)
                {
                    CollectGroupOnObject(ResolveStaminaRoot(gui));
                    CollectGroup(gui.staminaCanvasGroup);
                }

                if (gui.backpack != null && gui.backpack.gameObject != null)
                    CollectGroupOnObject(gui.backpack.gameObject);
                if (gui.items != null)
                {
                    for (int i = 0; i < gui.items.Length; i++)
                    {
                        if (gui.items[i] != null && gui.items[i].gameObject != null)
                            CollectGroupOnObject(gui.items[i].gameObject);
                    }
                }
                if (gui.temporaryItem != null && gui.temporaryItem.gameObject != null)
                    CollectGroupOnObject(gui.temporaryItem.gameObject);
            }

            if (HideTopUi)
            {
                foreach (NativeTimerPanel panel in Object.FindObjectsByType<NativeTimerPanel>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    if (panel == null) continue;
                    if (_timerPanelField == null) _timerPanelField = AccessTools.Field(typeof(NativeTimerPanel), "_panel");
                    RectTransform rt = _timerPanelField != null ? _timerPanelField.GetValue(panel) as RectTransform : null;
                    if (rt != null) CollectGroupOnObject(rt.gameObject);
                }

                foreach (RaceHudOverlay hud in Object.FindObjectsByType<RaceHudOverlay>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    if (hud == null) continue;
                    if (_raceHudPanelField == null) _raceHudPanelField = AccessTools.Field(typeof(RaceHudOverlay), "_panel");
                    RectTransform rt = _raceHudPanelField != null ? _raceHudPanelField.GetValue(hud) as RectTransform : null;
                    if (rt == null) rt = RaceHudOverlay.PanelRect;
                    if (rt != null) CollectGroupOnObject(rt.gameObject);
                }
            }

            foreach (CanvasGroup group in SavedAlpha.Keys)
            {
                if (group != null && FrameTargets.Contains(group)) group.alpha = 0f;
            }

            if (SavedAlpha.Count > FrameTargets.Count)
            {
                RestoreScratch.Clear();
                foreach (KeyValuePair<CanvasGroup, float> kv in SavedAlpha)
                {
                    if (kv.Key == null || !FrameTargets.Contains(kv.Key))
                    {
                        if (kv.Key != null) kv.Key.alpha = kv.Value;
                        RestoreScratch.Add(kv.Key);
                    }
                }
                for (int i = 0; i < RestoreScratch.Count; i++) SavedAlpha.Remove(RestoreScratch[i]);
            }
        }

        private static void CollectGroup(CanvasGroup group)
        {
            if (group == null) return;
            if (!SavedAlpha.ContainsKey(group)) SavedAlpha[group] = group.alpha > 0.01f ? group.alpha : 1f;
            group.alpha = 0f;
            FrameTargets.Add(group);
        }

        private static void CollectGroupOnObject(GameObject go)
        {
            if (go == null) return;
            CanvasGroup own = go.GetComponent<CanvasGroup>();
            if (own == null) own = go.AddComponent<CanvasGroup>();
            CollectGroup(own);
        }

        private static GameObject ResolveStaminaRoot(GUIManager gui)
        {
            GameObject barGo = gui.bar.gameObject;
            Transform p = barGo.transform.parent;
            // BarAffliction 挂在 bar.transform.parent 下; 父物体不含道具栏/背包时整组隐藏, 否则只隐藏 bar 自身
            if (p != null)
            {
                bool containsBackpack = gui.backpack != null && gui.backpack.transform.IsChildOf(p);
                bool containsItems = gui.items != null && gui.items.Length > 0 && gui.items[0] != null && gui.items[0].transform.IsChildOf(p);
                if (!containsBackpack && !containsItems) return p.gameObject;
            }
            return barGo;
        }

        private static void RestoreAll()
        {
            if (SavedAlpha.Count == 0) return;
            foreach (KeyValuePair<CanvasGroup, float> kv in SavedAlpha)
            {
                if (kv.Key != null) kv.Key.alpha = kv.Value;
            }
            SavedAlpha.Clear();
        }
    }

    // 挂在各面板 Update 末尾, 防止其原生逻辑晚于 GUIManager 刷新而重新拉起 alpha 或露出未初始化面板
    [HarmonyPatch(typeof(NativeTimerPanel), "Update")]
    [HarmonyPriority(Priority.Last)]
    public static class SpectatorNoUiTimerPanelPatch
    {
        public static void Postfix() => SpectatorNoUi.Tick(GUIManager.instance);
    }

    [HarmonyPatch(typeof(RaceHudOverlay), "Update")]
    [HarmonyPriority(Priority.Last)]
    public static class SpectatorNoUiRaceHudPatch
    {
        public static void Postfix() => SpectatorNoUi.Tick(GUIManager.instance);
    }
}
