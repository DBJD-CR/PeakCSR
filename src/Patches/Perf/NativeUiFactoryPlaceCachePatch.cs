using System;
using HarmonyLib;
using RankedPeak.Ui.Native;
using UnityEngine;

namespace PeakCSR
{
    // RANKED 原生计时面板与状态面板每帧对十几个 RectTransform 调用 NativeUiFactory.Place,
    // 其中 anchorMin/anchorMax/pivot 在原生 setter 中不做近似判等, 每帧写同样值也会反复触发脏检查遍历
    // 这里在值完全未变时直接跳过原方法, 有任何尺寸或位置变化时仍原样执行, 视觉结果完全一致
    [HarmonyPatch(typeof(NativeUiFactory), "Place")]
    public static class NativeUiFactoryPlaceCachePatch
    {
        public static bool Prefix(RectTransform rect, float x, float y, float width, float height)
        {
            try
            {
                if (rect == null) return true;
                if (rect.anchorMin != Vector2.up || rect.anchorMax != Vector2.up) return true;
                if (rect.pivot != Vector2.up) return true;

                Vector2 pos = new Vector2(x, 0f - y);
                Vector2 size = new Vector2(width, height);
                if (rect.anchoredPosition == pos && rect.sizeDelta == size) return false;
            }
            catch { }
            return true;
        }
    }

    // 原版 EnsureTopMost 在 sortingOrder 持平时会把整个 _canvas 禁用再启用, 导致整棵 UI 树重激活卡顿;
    // 这里给排序检查加 5s 节流, 既保持置顶又避免连续开窗口反复重建 Canvas 状态
    [HarmonyPatch(typeof(NativeUiFactory), "EnsureTopMost")]
    public static class NativeUiFactoryEnsureTopMostThrottlePatch
    {
        private static float _nextAllowedAt;

        public static bool Prefix()
        {
            float now = Time.unscaledTime;
            if (now < _nextAllowedAt) return false;
            _nextAllowedAt = now + 5f;
            return true;
        }
    }
}
