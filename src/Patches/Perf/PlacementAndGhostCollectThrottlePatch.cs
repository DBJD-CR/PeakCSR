using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Live;
using UnityEngine;

namespace PeakCSR
{
    // PCSR 房 ghostsVisible 必须为 true (否则服务端裁剪位置流导致观战看不到人), 这会让 RANKED 原生 GhostPlacements
    // 在选手端每 0.5s 对全场景执行 ScanOwnRopes / ScanOwnAnchors / ScanOwnBeanVines 三次 FindObjectsByType 扫描
    //
    // 观战端渲染是 PCSR 0x50 世界同步 (10Hz) 与原生摆放包双轨互补, 原生对移动更新自身已有 1s 节流
    // 因此这里不切断任何上报数据与渲染逻辑, 只把上述三个扫描方法的实际执行频率降为每 2s 一次 (每 4 次触发执行 1 次)
    // 跳过扫描时 _own 字典与 Dirty 标志原样保留, 后续 SendPending 照常发送, 不丢状态、不改数据格式、不影响视觉
    [HarmonyPatch]
    public static class GhostPlacementScanThrottlePatches
    {
        private const float ScanIntervalSeconds = 2f;
        private static readonly System.Collections.Generic.Dictionary<string, float> _lastRuns =
            new System.Collections.Generic.Dictionary<string, float>(StringComparer.Ordinal);

        private static bool ShouldSkipScan(string key)
        {
            try
            {
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return false;
                float now = Time.realtimeSinceStartup;
                float last;
                if (_lastRuns.TryGetValue(key, out last) && now - last < ScanIntervalSeconds) return true;
                _lastRuns[key] = now;
                return false;
            }
            catch { return false; }
        }

        [HarmonyPatch(typeof(GhostPlacements), "ScanOwnRopes")]
        public static class RopesScanThrottlePatch
        {
            public static bool Prefix() => !ShouldSkipScan("rope");
        }

        [HarmonyPatch(typeof(GhostPlacements), "ScanOwnAnchors")]
        public static class AnchorsScanThrottlePatch
        {
            public static bool Prefix() => !ShouldSkipScan("anchor");
        }

        [HarmonyPatch(typeof(GhostPlacements), "ScanOwnBeanVines")]
        public static class BeanVinesScanThrottlePatch
        {
            public static bool Prefix() => !ShouldSkipScan("bean");
        }
    }

    // PCSR 参赛视角禁止显示对手幽灵: 跳过 LiveGhostManager.Update 整个主循环
    // 省去每帧 Collect 的字典遍历与 List 分配、Render 的跳过判断, 以及空闲分支每帧拼接德语 IdleReason 字符串的分配
    // 首次进入参赛视角时先调一次原版 Clear 清掉残留模型并设置一次 IdleReason, 切换回观战视角自动恢复原版 Update
    [HarmonyPatch(typeof(LiveGhostManager), "Update")]
    public static class CompetitorGhostUpdateSkipPatch
    {
        private static bool _clearedOnce;
        private static MethodInfo _clearMethod;
        private static FieldInfo _idleReasonField;

        public static bool Prefix(LiveGhostManager __instance)
        {
            try
            {
                if (!PcsrLiveRaceGate.IsRacerView())
                {
                    _clearedOnce = false;
                    return true;
                }

                if (!_clearedOnce)
                {
                    _clearedOnce = true;
                    if (_clearMethod == null)
                        _clearMethod = AccessTools.Method(typeof(LiveGhostManager), "Clear", new Type[] { typeof(string) });
                    if (_clearMethod != null)
                    {
                        try { _clearMethod.Invoke(__instance, new object[] { "PeakCSR racer view" }); } catch { }
                    }
                    if (_idleReasonField == null)
                        _idleReasonField = AccessTools.Field(typeof(LiveGhostManager), "<IdleReason>k__BackingField");
                    if (_idleReasonField != null) _idleReasonField.SetValue(__instance, "PeakCSR");
                }
                return false;
            }
            catch { return true; }
        }
    }
}
