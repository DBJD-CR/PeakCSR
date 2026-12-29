using System;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;

namespace PeakCSR
{
    // 路线 A: 让 PCSR 房的观战真的能看到人
    //
    // 三处补丁分工, A2 与 A3 判据互斥, 不会同时作用于同一台机器:
    //   A1 SampleLocal    -> 参赛者在房内有观战者时上报位置/动画 (观战端才有东西可画)
    //   A2 GhostsVisible  -> 观战者本地把开关抬成可见 (否则幽灵收集直接 Clear)
    //   A3 MaxVisible     -> 参赛者本地渲染上限压成 0 (看到对手幽灵就是透视)

    // 观测服务端下发的 hasSpectators 字段 (自建后端会在房间 JSON 中携带)
    [HarmonyPatch(typeof(RaceService), "ApplyState")]
    public static class PcsrHasSpectatorObservePatch
    {
        public static void Postfix(string json)
        {
            try { PcsrLiveRaceGate.ObserveRaceJson(json); } catch { }
        }
    }

    // A1: 位置/朝向/姿态/动画/手持偏移 由 withGhostFields 控制
    [HarmonyPatch(typeof(LiveFrame), "SampleLocal")]
    public static class SpectatorGhostFieldsPatch
    {
        private static bool _logged;

        public static void Prefix(ref bool withGhostFields)
        {
            try
            {
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                // 仅放行回放录制器自身那一次 SampleLocal 调用, 实时网络上报仍按原省流逻辑裁剪
                if (ReplayRecorderDriver.InLocalReplaySample) return;

                // 观战者/跑完转观战的人不能上报自己的位置
                if (PcsrLiveRaceGate.IsWatchingOthers())
                {
                    withGhostFields = false;
                    return;
                }

                // 房间里没人观战: 参赛视角本来就禁渲染对手幽灵, 不必上传位置/姿态/动画
                if (!PcsrLiveRaceGate.HasActiveSpectators)
                {
                    withGhostFields = false;
                    return;
                }

                if (withGhostFields) return;
                withGhostFields = true;
                if (!_logged)
                {
                    _logged = true;
                    PcsrLog.LogInfo("[PeakCSR] 观战可见性: 已在 PCSR 房内强制上报位置/动画字段。");
                }
            }
            catch (Exception ex)
            {
                // 每帧调用, 确定性异常必须一次性输出, 否则按帧刷屏
                if (DiagOnce.First("spectator.vis.a1"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战可见性补丁 A1 异常: " + DiagOnce.Describe(ex, "spectator.vis.a1"));
                }
            }
        }
    }

    // A2: 房级"对手隐藏"标志抬升
    // 判据与 A3 互斥: 看别人时抬升, 自己在爬时保持服务端原值(false)
    [HarmonyPatch(typeof(RaceLiveConnection), "get_GhostsVisible")]
    public static class SpectatorGhostsVisiblePatch
    {
        private static bool _logged;

        public static void Postfix(ref bool __result)
        {
            try
            {
                if (__result) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return;
                __result = true;
                if (!_logged)
                {
                    _logged = true;
                    PcsrLog.LogInfo("[PeakCSR] 观战可见性: 观战视角已抬升对手可见标志。");
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.vis.a2"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战可见性补丁 A2 异常: " + DiagOnce.Describe(ex, "spectator.vis.a2"));
                }
            }
        }
    }

    // A3: 参赛者本地幽灵渲染上限压到 0
    // 原版默认 LiveGhostCount=4, 不压的话位置数据一到就会出现 4 个对手小人
    [HarmonyPatch(typeof(LiveGhostManager), "get_MaxVisible")]
    public static class SpectatorCompetitorGhostSuppressionPatch
    {
        public static void Postfix(ref int __result)
        {
            try
            {
                if (__result == 0) return;
                if (!PcsrLiveRaceGate.IsRacerView()) return;
                __result = 0;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.vis.a3"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战可见性补丁 A3 异常: " + DiagOnce.Describe(ex, "spectator.vis.a3"));
                }
            }
        }
    }

    // A4: 参赛者视角直接跳过幽灵渲染主循环。
    [HarmonyPatch(typeof(LiveGhostManager), "Render")]
    public static class SpectatorCompetitorGhostRenderSkipPatch
    {
        // 上一帧是否为参赛者视角: 只在切换到参赛者那一帧清一次模型
        private static bool _wasSkipping;

        public static bool Prefix()
        {
            try
            {
                if (!PcsrLiveRaceGate.IsRacerView())
                {
                    _wasSkipping = false;
                    return true;
                }

                if (!_wasSkipping)
                {
                    // 首次进入压制: 走一次原版 Render, 让它把残留模型/标签关掉
                    _wasSkipping = true;
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.vis.a4"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战可见性补丁 A4 异常: " + DiagOnce.Describe(ex, "spectator.vis.a4"));
                }
                return true;
            }
        }
    }
}
