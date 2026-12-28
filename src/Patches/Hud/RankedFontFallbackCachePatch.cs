using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;

namespace PeakCSR
{
    // RANKED 宽字符回退探测缓存补丁
    //
    // 原版对已成功挂回退的字体用 _fallbackChecked 永久缓存, 但对"缺 donor 挂不上"的字体不记入集合,
    // 导致每次 GetFont 都重新跑 7 种语言动态字形探测 (HasCharacter tryAddCharacter=true)。
    // 这里直接复用原版 _fallbackChecked 作为唯一成功缓存; 未成功的字体按 30s 冷却重试, 不再每帧重探。
    [HarmonyPatch(typeof(NativeUiFactory), "EnsureWideCharacterSupport")]
    public static class RankedFontFallbackCachePatch
    {
        private static FieldInfo _checkedField;
        private static HashSet<TMP_FontAsset> _vanillaChecked;
        private static bool _fieldSearched;

        private static readonly Dictionary<TMP_FontAsset, float> _failedUntil = new Dictionary<TMP_FontAsset, float>();
        private const float FailureRetrySeconds = 30f;

        private static HashSet<TMP_FontAsset> VanillaChecked
        {
            get
            {
                if (_fieldSearched) return _vanillaChecked;
                _fieldSearched = true;
                try
                {
                    _checkedField = typeof(NativeUiFactory).GetField("_fallbackChecked", BindingFlags.Static | BindingFlags.NonPublic);
                    if (_checkedField != null) _vanillaChecked = _checkedField.GetValue(null) as HashSet<TMP_FontAsset>;
                }
                catch { }
                return _vanillaChecked;
            }
        }

        public static bool Prefix(TMP_FontAsset font)
        {
            if (font == null) return true;

            HashSet<TMP_FontAsset> checkedSet = VanillaChecked;
            if (checkedSet != null && checkedSet.Contains(font)) return false;

            float now = Time.unscaledTime;
            float nextTry;
            if (_failedUntil.TryGetValue(font, out nextTry) && now < nextTry)
            {
                return false;
            }
            // 本次放行原版尝试: 原版成功会自动记入 _fallbackChecked; 未记入则进入冷却窗口
            EnsureCooldownCleanup(now);
            _failedUntil[font] = now + FailureRetrySeconds;
            return true;
        }

        private static float _nextCleanupAt;

        private static void EnsureCooldownCleanup(float now)
        {
            if (now < _nextCleanupAt) return;
            _nextCleanupAt = now + 120f;
            if (_failedUntil.Count < 32) return;
            List<TMP_FontAsset> stale = new List<TMP_FontAsset>();
            foreach (KeyValuePair<TMP_FontAsset, float> kv in _failedUntil)
            {
                if (kv.Key == null || now >= kv.Value) stale.Add(kv.Key);
            }
            for (int i = 0; i < stale.Count; i++) _failedUntil.Remove(stale[i]);
        }

        public static void Postfix(TMP_FontAsset font)
        {
            try
            {
                if (font == null) return;
                HashSet<TMP_FontAsset> checkedSet = VanillaChecked;
                if (checkedSet != null && checkedSet.Contains(font))
                    _failedUntil.Remove(font);
            }
            catch { }
        }
    }
}
