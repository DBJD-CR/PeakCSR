using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Services;
using RankedPeak.Timer;
using RankedPeak.Tracking;
using UnityEngine;

namespace PeakCSR
{
    // PCSR 房内停用 RANKED 原生爬图轨迹录制与官方云端轨迹上传, 只保留 PCSR 自己的回放录制与世界同步
    //
    // 保留项: RunSentinel 的反作弊采样与摘要 (PCSR 云端战报 AuthoritativeRunIntegrity 与
    //         RaceService.ReportFinish 的 integrityData 均读取它)。原版由 ClimbTrackingService.SampleRoutine
    //         每 0.5s 调一次 RunSentinel.Sample, 这里用同样间隔的轻量协程独立驱动, 内容与频率完全不变
    // 停用项:
    //   1) MotionRoutine (10Hz GhostMotionTrack.SampleLocal 骨骼姿态采样)
    //   2) SampleRoutine 中动画/道具/状态条/背包快照采集与轨迹点列表收集
    //   3) GhostPlacements.Recording 标志与 OwnChanged -> JArray 摆放物 JSON 记录
    //   4) FinishRecording 主线程轨迹压缩 / GZip / Base64 / ClimbStorage JSON 写盘 / RunUploadService 上传
    // 仅在 PCSR 排位房内生效, 普通 RANKED 速通/单人练习保持原版完整录制
    internal static class ClimbTrackingTakeoverFlag
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ClimbTrackingService, StrongBoxBool> Map =
            new System.Runtime.CompilerServices.ConditionalWeakTable<ClimbTrackingService, StrongBoxBool>();

        private sealed class StrongBoxBool { public bool Value = true; }

        public static void Mark(ClimbTrackingService inst)
        {
            if (!Map.TryGetValue(inst, out StrongBoxBool box) || box == null) Map.Add(inst, new StrongBoxBool());
        }

        public static bool IsOwned(ClimbTrackingService inst) => Map.TryGetValue(inst, out _);

        public static void Clear(ClimbTrackingService inst) { Map.Remove(inst); }

        internal static readonly FieldInfo RecordingFi = AccessTools.Field(typeof(ClimbTrackingService), "_recording");
        internal static readonly FieldInfo LastStateFi = AccessTools.Field(typeof(ClimbTrackingService), "_lastState");
        internal static readonly FieldInfo SamplerFi = AccessTools.Field(typeof(ClimbTrackingService), "_sampler");
        internal static readonly FieldInfo MotionSamplerFi = AccessTools.Field(typeof(ClimbTrackingService), "_motionSampler");
        internal static readonly FieldInfo PointsFi = AccessTools.Field(typeof(ClimbTrackingService), "_points");
        internal static readonly FieldInfo AnimFi = AccessTools.Field(typeof(ClimbTrackingService), "_animSamples");
        internal static readonly FieldInfo ItemFi = AccessTools.Field(typeof(ClimbTrackingService), "_itemSamples");
        internal static readonly FieldInfo BarFi = AccessTools.Field(typeof(ClimbTrackingService), "_barSamples");
        internal static readonly FieldInfo InvFi = AccessTools.Field(typeof(ClimbTrackingService), "_inventoryEvents");
        internal static readonly FieldInfo MotionFi = AccessTools.Field(typeof(ClimbTrackingService), "_motion");
    }

    [HarmonyPatch(typeof(ClimbTrackingService), "StartRecording")]
    public static class RankedClimbTrackingStartPatch
    {
        public static bool Prefix(ClimbTrackingService __instance, ref bool __state)
        {
            __state = false;
            try
            {
                if (!MatchCoordinator.IsCurrentPeakCsrMatch())
                {
                    ClimbTrackingTakeoverFlag.Clear(__instance);
                    return true;
                }
                __state = true;

                // 停掉上一轮可能残留的协程, 防止并跑
                StopTrackCoroutines(__instance);

                // 直接写入私有状态字段, 与原 StartRecording 的内部标志保持一致, 但不启动轨迹协程
                ClimbTrackingTakeoverFlag.PointsFi?.SetValue(__instance, new System.Collections.Generic.List<Vector3>());
                ClimbTrackingTakeoverFlag.AnimFi?.SetValue(__instance, new System.Collections.Generic.List<float[]>());
                ClimbTrackingTakeoverFlag.ItemFi?.SetValue(__instance, new System.Collections.Generic.List<ushort>());
                ClimbTrackingTakeoverFlag.BarFi?.SetValue(__instance, new System.Collections.Generic.List<byte[]>());
                ClimbTrackingTakeoverFlag.InvFi?.SetValue(__instance, new System.Collections.Generic.List<RankedPeak.Tracking.InventorySnapshot>());
                ClimbTrackingTakeoverFlag.MotionFi?.SetValue(__instance, new System.Collections.Generic.List<RankedPeak.Tracking.GhostMotionTrack.Sample>());
                ClimbTrackingTakeoverFlag.RecordingFi?.SetValue(__instance, true);
                ClimbTrackingTakeoverFlag.LastStateFi?.SetValue(__instance, TimerState.Running);
                ClimbTrackingTakeoverFlag.Mark(__instance);

                // SampleRoutine 本体包含轨迹采样, 不能调它; 启动我们自己的 Sentinel-only 协程, 并暂存到 _sampler 句柄便于停止
                Coroutine co = __instance.StartCoroutine(SentinelOnlySampleLoop(__instance));
                ClimbTrackingTakeoverFlag.SamplerFi?.SetValue(__instance, co);
            }
            catch (Exception ex)
            {
                // 失败时兜底放行原版 StartRecording, 保证 RunSentinel 不会漏采
                __state = false;
                PcsrLog.LogWarning("[PeakCSR] RANKED 原生录制精简接管失败, 回退原版: " + ex.Message);
                return true;
            }
            return false;
        }

        private static void StopTrackCoroutines(ClimbTrackingService inst)
        {
            try
            {
                FieldInfo f1 = typeof(ClimbTrackingService).GetField("_sampler", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo f2 = typeof(ClimbTrackingService).GetField("_motionSampler", BindingFlags.Instance | BindingFlags.NonPublic);
                if (f1 != null && f1.GetValue(inst) is Coroutine c1) { inst.StopCoroutine(c1); f1.SetValue(inst, null); }
                if (f2 != null && f2.GetValue(inst) is Coroutine c2) { inst.StopCoroutine(c2); f2.SetValue(inst, null); }
            }
            catch { }
        }

        private static void SetField(object inst, string name, object value)
        {
            FieldInfo fi = inst.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (fi != null) fi.SetValue(inst, value);
        }

        private static IEnumerator SentinelOnlySampleLoop(ClimbTrackingService inst)
        {
            WaitForSeconds interval = new WaitForSeconds(0.5f);
            while (true)
            {
                RaceTimer timer = RaceTimer.Instance;
                if (timer == null || timer.State != TimerState.Running)
                {
                    FieldInfo recField = typeof(ClimbTrackingService).GetField("_recording", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (recField != null) recField.SetValue(inst, false);
                    FieldInfo lastField = typeof(ClimbTrackingService).GetField("_lastState", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (lastField != null && timer != null) lastField.SetValue(inst, timer.State);
                    yield break;
                }
                RunSentinel.Instance?.Sample(timer.CurrentElapsedMs);
                yield return interval;
            }
        }
    }

    // 兜底清理: 若在非 PCSR 房开启录制后进入 PCSR 房、或计时器状态翻转触发原生 StopRecording/FinishRecording,
    // 保证 PCSR 房内绝不执行原版 FinishRecording (压缩轨迹并写本地/上传官方服务器)
    [HarmonyPatch(typeof(ClimbTrackingService), "FinishRecording")]
    public static class RankedClimbTrackingFinishPatch
    {
        public static bool Prefix(ClimbTrackingService __instance)
        {
            try
            {
                if (!ClimbTrackingTakeoverFlag.IsOwned(__instance) && !MatchCoordinator.IsCurrentPeakCsrMatch()) return true;
                ClimbTrackingTakeoverFlag.Clear(__instance);
                ClimbTrackingTakeoverFlag.RecordingFi?.SetValue(__instance, false);
                if (ClimbTrackingTakeoverFlag.SamplerFi?.GetValue(__instance) is Coroutine c1) { __instance.StopCoroutine(c1); ClimbTrackingTakeoverFlag.SamplerFi.SetValue(__instance, null); }
                if (ClimbTrackingTakeoverFlag.MotionSamplerFi?.GetValue(__instance) is Coroutine c2) { __instance.StopCoroutine(c2); ClimbTrackingTakeoverFlag.MotionSamplerFi.SetValue(__instance, null); }
                return false;
            }
            catch { return true; }
        }

        private static void SetFlagFalse(ClimbTrackingService inst, string name)
        {
            FieldInfo fi = typeof(ClimbTrackingService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (fi != null) fi.SetValue(inst, false);
        }
    }

    // PCSR 房内不入队 RANKED 官方云端轨迹上传 (pending_uploads.json 写盘 + 发往官方服务器)
    // PCSR 自己的战报由 LadderSyncService 走自建云端结算, RANKED 房间成绩由 RaceService.ReportFinish 上报当前房服务端
    [HarmonyPatch(typeof(RunUploadService), "EnqueueRun")]
    public static class RankedOfficialUploadSuppressPatch
    {
        public static bool Prefix()
        {
            try { return !MatchCoordinator.IsCurrentPeakCsrMatch(); }
            catch { return true; }
        }
    }
}
