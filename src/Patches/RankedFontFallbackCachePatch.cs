using System.Collections.Generic;
using HarmonyLib;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;

namespace PeakCSR
{
    // RANKED 宽字符回退探测的同帧限流补丁
    //
    // 这里改为按帧限流: 同一字体在同一帧内只真正探测一次, 跨帧仍会重试
    // 构建期(同一帧内批量建文本)开销降为一次, 稳态没有文本创建时开销为零
    [HarmonyPatch(typeof(NativeUiFactory), "EnsureWideCharacterSupport")]
    public static class RankedFontFallbackCachePatch
    {
        // 字体对象 -> 上次真正执行探测的帧号
        private static readonly Dictionary<TMP_FontAsset, int> LastFrame
            = new Dictionary<TMP_FontAsset, int>();

        // 返回 false 表示跳过原方法; 同一字体同帧内重复调用一律跳过
        public static bool Prefix(TMP_FontAsset font)
        {
            if (font == null) return true;
            int frame = Time.frameCount;
            int last;
            if (LastFrame.TryGetValue(font, out last) && last == frame) return false;
            LastFrame[font] = frame;
            // 字典只按字体数量增长, 不会因场景切换无限膨胀
            return true;
        }
    }
}
