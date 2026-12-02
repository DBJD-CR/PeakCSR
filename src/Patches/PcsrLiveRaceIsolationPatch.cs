using System;
using HarmonyLib;
using RankedPeak.Services;

namespace PeakCSR
{
    // 匹配期间禁止玩家绕到原版实时竞速里另开一局
    //
    // 四条入口要一起堵:
    //   1) RaceService.CreateRace     自建普通房
    //   2) RaceService.JoinRace       加入别人的普通房
    //   3) RaceService.UpdateRaceConfig 在 lobby 阶段偷改 PCSR 房的地图/天阶/路线
    //   4) RaceService.LoadRaceLevel  进图
    //   开赛入口另有 StartRaceVersionGatePatch 负责。
    public static class PcsrLiveRaceIsolation
    {
        public static bool ShouldBlock(string action)
        {
            // PCSR 自己的建房/进房/换图/交棒链路
            if (PcsrInternalAction.IsActive) return false;
            // 没在匹配: 原版实时竞速是正常功能, 不动
            if (!PcsrMatchGuard.IsSessionActive) return false;

            PcsrLog.LogWarning("[PeakCSR] 匹配期间已拦截原版实时竞速动作: " + action
                + " (会话状态=" + SafeStateName() + ")");
            return true;
        }

        public static void NotifyBlocked()
        {
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                if (mc == null) return;

                string msg = CsrLoc.T("status.start_blocked_outside_pcsr");
                MatchSession s = mc.CurrentSession;
                if (s != null) s.StatusMessage = msg;
                mc.Gateway.PushSystemChat(msg);
                mc.NotifyStateChanged();
            }
            catch
            {
            }
        }

        // 留一份可排查现场
        public static void ReportBlocked(string action, bool hard)
        {
            try
            {
                if (hard)
                {
                    ExploitGuard.ReportHard("live_race_bypass_while_matching", UnityEngine.Vector3.zero, action);
                }
                else
                {
                    ExploitGuard.ReportSoft("live_race_bypass_while_matching", UnityEngine.Vector3.zero, action);
                }
            }
            catch
            {
            }
        }

        private static string SafeStateName()
        {
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                MatchSession s = mc != null ? mc.CurrentSession : null;
                return s != null ? s.State.ToString() : "-";
            }
            catch
            {
                return "?";
            }
        }
    }

    // 入口 1: 自建普通房
    [HarmonyPatch(typeof(RaceService), "CreateRace")]
    public static class PcsrCreateRaceIsolationPatch
    {
        public static bool Prefix(Action<RaceInfo> __13, Action<string> __14)
        {
            try
            {
                if (!PcsrLiveRaceIsolation.ShouldBlock("创建普通实时竞速房间")) return true;
                PcsrLiveRaceIsolation.ReportBlocked("CreateRace", false);
                PcsrLiveRaceIsolation.NotifyBlocked();
                if (__14 != null)
                {
                    try { __14(CsrLoc.T("status.start_blocked_outside_pcsr")); } catch { }
                }
                else if (__13 != null)
                {
                    // 极少数调用点只给了成功回调: 给一个空结果, 至少不让它挂住
                    try { __13(null); } catch { }
                }
                return false;   // 跳过原方法: 这次建房不生效
            }
            catch
            {
                // 补丁自身出错时放行, 宁可漏拦也不能把正常流程弄坏
                return true;
            }
        }
    }

    // 入口 2: 加入别人的普通房
    [HarmonyPatch(typeof(RaceService), "JoinRace")]
    public static class PcsrJoinRaceIsolationPatch
    {
        public static bool Prefix(string __0, Action<RaceInfo> __1, Action<string> __2)
        {
            try
            {
                if (!PcsrLiveRaceIsolation.ShouldBlock("加入普通实时竞速房间 [" + (__0 ?? "?") + "]"))
                {
                    return true;
                }
                PcsrLiveRaceIsolation.ReportBlocked("JoinRace", false);
                PcsrLiveRaceIsolation.NotifyBlocked();
                // 把失败交回调用方, 避免原版面板停在"正在加入"
                if (__2 != null)
                {
                    try { __2(CsrLoc.T("status.start_blocked_outside_pcsr")); } catch { }
                }
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    // 入口 3: lobby 阶段偷改房间配置 (改 seed/地图/天阶/路线等于换掉本局的赛制依据)
    [HarmonyPatch(typeof(RaceService), "UpdateRaceConfig")]
    public static class PcsrUpdateRaceConfigIsolationPatch
    {
        public static bool Prefix(Action<string> __13)
        {
            try
            {
                if (!PcsrLiveRaceIsolation.ShouldBlock("修改房间配置")) return true;
                PcsrLiveRaceIsolation.ReportBlocked("UpdateRaceConfig", false);
                PcsrLiveRaceIsolation.NotifyBlocked();
                if (__13 != null)
                {
                    try { __13(CsrLoc.T("status.start_blocked_outside_pcsr")); } catch { }
                }
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    // 入口 4: 进图
    //
    // 与 PhotonRoomOwnershipLoadGatePatch 是两道独立闸门, 任一拦下都会跳过原方法。
    // 这一道只管"房间归属": 目标是普通房而本机还在 PCSR 会话里, 就是幽灵对局。
    [HarmonyPatch(typeof(RaceService), "LoadRaceLevel")]
    public static class PcsrLoadRaceLevelIsolationPatch
    {
        public static bool Prefix(RaceInfo __0)
        {
            try
            {
                if (PcsrInternalAction.IsActive) return true;
                if (!PcsrMatchGuard.IsSessionActive) return true;
                // 目标就是 PCSR 房: 正常进图
                if (__0 != null && RoomMagicCodec.IsCsrMagicMs(__0.AutoEndMs)) return true;

                PcsrLog.LogWarning("[PeakCSR] 匹配期间拒绝对非 PCSR 房间进图"
                    + " (目标房=" + (__0 != null ? __0.InviteCode : "?")
                    + ", autoEnd=" + (__0 != null ? __0.AutoEndMs.ToString() : "?") + ")。");
                PcsrLiveRaceIsolation.ReportBlocked("LoadRaceLevel", true);
                PcsrLiveRaceIsolation.NotifyBlocked();
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
