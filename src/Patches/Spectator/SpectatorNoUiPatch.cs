using System.Reflection;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;
using RankedPeak.Ui;
using UnityEngine;

namespace PeakCSR
{
    // 无 UI 屏蔽: 默认隐藏左下原生状态条与右下道具栏/背包; 子开关开启时连左上计时卡与右上状态同步一并隐藏
    // 性能原则: 绝不在热路径反复写 CanvasGroup.alpha (每次写都会 dirty 整块 Canvas 导致网格重建) 或做全场景扫描;
    // 所有 SetActive 仅在状态翻转时写一次, 上方两个面板隐藏时直接跳过其 Update 文本/状态条重绘
    internal static class SpectatorNoUi
    {
        private static FieldInfo _timerPanelField;
        private static FieldInfo _raceHudPanelField;
        private static bool _bottomHiddenApplied;
        private static GameObject _appliedStaminaRoot;
        private static GameObject _appliedBackpackGo;
        private static GameObject[] _appliedItemGos = new GameObject[0];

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

        public static bool ShouldHideTop
        {
            get { return HideTopUi && IsSpectatingContext(); }
        }

        private static bool ShouldHideBottom
        {
            get { return NoUiEnabled && IsSpectatingContext(); }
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

        public static RectTransform GetTimerPanelRect(NativeTimerPanel panel)
        {
            if (panel == null) return null;
            if (_timerPanelField == null) _timerPanelField = AccessTools.Field(typeof(NativeTimerPanel), "_panel");
            return _timerPanelField != null ? _timerPanelField.GetValue(panel) as RectTransform : null;
        }

        public static RectTransform GetRaceHudRect(RaceHudOverlay hud)
        {
            if (hud == null) return null;
            if (_raceHudPanelField == null) _raceHudPanelField = AccessTools.Field(typeof(RaceHudOverlay), "_panel");
            RectTransform rt = _raceHudPanelField != null ? _raceHudPanelField.GetValue(hud) as RectTransform : null;
            return rt != null ? rt : RaceHudOverlay.PanelRect;
        }

        public static void HideTopPanel(GameObject panelGo)
        {
            if (panelGo != null && panelGo.activeSelf) panelGo.SetActive(false);
        }

        // 在 GUIManager.LateUpdate 后执行一次: 仅在开关态变化或物体被重新激活时写 SetActive
        public static void TickNativeBottomHud(GUIManager gui)
        {
            bool active = ShouldHideBottom && gui != null;
            if (!active)
            {
                if (!_bottomHiddenApplied) return;
                RestoreBottomHud();
                return;
            }

            try
            {
                GameObject staminaRoot = ResolveStaminaRoot(gui);
                GameObject backpackGo = gui.backpack != null ? gui.backpack.gameObject : null;
                GameObject[] itemGos = new GameObject[gui.items != null ? gui.items.Length : 0];
                for (int i = 0; i < itemGos.Length; i++) itemGos[i] = gui.items[i] != null ? gui.items[i].gameObject : null;

                // 只有缓存引用变化或任一目标当前处于激活态 (如场景刚加载完被重新激活) 时才执行隐藏写入
                bool refsSame = ReferenceEquals(staminaRoot, _appliedStaminaRoot)
                    && ReferenceEquals(backpackGo, _appliedBackpackGo)
                    && itemGos.Length == _appliedItemGos.Length;
                if (refsSame)
                    for (int i = 0; i < itemGos.Length; i++)
                        if (!ReferenceEquals(itemGos[i], _appliedItemGos[i])) { refsSame = false; break; }

                bool needApply = !refsSame
                    || (staminaRoot != null && staminaRoot.activeSelf)
                    || (backpackGo != null && backpackGo.activeSelf);
                if (!needApply && refsSame)
                    for (int i = 0; i < itemGos.Length; i++)
                        if (itemGos[i] != null && itemGos[i].activeSelf) { needApply = true; break; }

                if (needApply)
                {
                    if (staminaRoot != null && staminaRoot.activeSelf) staminaRoot.SetActive(false);
                    if (backpackGo != null && backpackGo.activeSelf) backpackGo.SetActive(false);
                    for (int i = 0; i < itemGos.Length; i++)
                        if (itemGos[i] != null && itemGos[i].activeSelf) itemGos[i].SetActive(false);
                }

                _appliedStaminaRoot = staminaRoot;
                _appliedBackpackGo = backpackGo;
                _appliedItemGos = itemGos;
                _bottomHiddenApplied = true;
            }
            catch { }
        }

        private static void RestoreBottomHud()
        {
            _bottomHiddenApplied = false;
            try
            {
                if (_appliedStaminaRoot != null) _appliedStaminaRoot.SetActive(true);
                if (_appliedBackpackGo != null) _appliedBackpackGo.SetActive(true);
                for (int i = 0; i < _appliedItemGos.Length; i++)
                    if (_appliedItemGos[i] != null) _appliedItemGos[i].SetActive(true);
            }
            catch { }
            _appliedStaminaRoot = null;
            _appliedBackpackGo = null;
            _appliedItemGos = new GameObject[0];
        }

        private static GameObject ResolveStaminaRoot(GUIManager gui)
        {
            if (gui.bar == null) return null;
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
    }

    // 隐藏时直接跳过 NativeTimerPanel.Update 的每帧文本/分段重绘, 并确保面板物体关闭
    [HarmonyPatch(typeof(NativeTimerPanel), "Update")]
    [HarmonyPriority(Priority.First)]
    public static class SpectatorNoUiTimerPanelPatch
    {
        public static bool Prefix(NativeTimerPanel __instance)
        {
            if (!SpectatorNoUi.ShouldHideTop) return true;
            SpectatorNoUi.HideTopPanel(SpectatorNoUi.GetTimerPanelRect(__instance)?.gameObject);
            return false;
        }
    }

    // 隐藏时直接跳过 RaceHudOverlay.UpdateCore 的每帧状态条/图标重绘
    [HarmonyPatch(typeof(RaceHudOverlay), "Update")]
    [HarmonyPriority(Priority.First)]
    public static class SpectatorNoUiRaceHudPatch
    {
        public static bool Prefix(RaceHudOverlay __instance)
        {
            if (!SpectatorNoUi.ShouldHideTop) return true;
            SpectatorNoUi.HideTopPanel(SpectatorNoUi.GetRaceHudRect(__instance)?.gameObject);
            return false;
        }
    }

    // 左下状态条隐藏期间跳过 StaminaBar.Update 内部逐条 Lerp 计算
    [HarmonyPatch(typeof(StaminaBar), "Update")]
    [HarmonyPriority(Priority.First)]
    public static class SpectatorNoUiStaminaBarPatch
    {
        public static bool Prefix(StaminaBar __instance)
        {
            if (!SpectatorNoUi.NoUiEnabled) return true;
            return __instance != null && __instance.gameObject.activeInHierarchy;
        }
    }

    [HarmonyPatch(typeof(GUIManager), "LateUpdate")]
    [HarmonyPriority(Priority.Last)]
    public static class SpectatorNoUiBottomHudPatch
    {
        public static void Postfix(GUIManager __instance) => SpectatorNoUi.TickNativeBottomHud(__instance);
    }
}
