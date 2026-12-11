using System;
using System.Collections.Generic;
using HarmonyLib;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // PCSR 排位房内的玩家移除封堵
    //
    // 对玩家彻底关闭"移除玩家 / 拉黑"
    //
    // 只放行一种情况: PCSR 自己发起的清理 (握手宽限到期移出未装 PCSR 的玩家),
    // 由 PcsrInternalAction 授权窗识别, 与房间状态无关
    public static class RankedKickGuard
    {
        // 本局是否已经被这条护栏拦过 (供诊断展示)
        private static int _blockedCount;
        public static int BlockedCount { get { return _blockedCount; } }

        public static void Reset() { _blockedCount = 0; }

        // 这次移除请求该不该放行
        public static bool IsAllowed(RaceInfo race)
        {
            if (race == null) return false;

            // PCSR 内部的反幽灵清理: 唯一的合法来源
            if (PcsrInternalAction.IsActive) return true;

            // 非 PCSR 房: 原版功能, 一律不动
            if (!RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs)) return true;

            // PCSR 排位房: 玩家无权移除任何人, 也不看房间处于什么状态
            return false;
        }

        // 被拦下后的记录
        public static void OnBlocked(RaceInfo race, string targetName, string targetSteamId, bool ban)
        {
            _blockedCount++;
            PcsrLog.LogWarning("[PeakCSR] 已拦截 PCSR 排位房内移出玩家的请求: 目标="
                + PcsrDisplayName.ForLog(targetSteamId, targetName)
                + " 方式=" + (ban ? "拉黑" : "移出")
                + " 房间=" + (race != null ? race.InviteCode : "?")
                + " 状态=" + (race != null ? race.Status : "?")
                + " 会话=" + SafeStateName());

            // 这是"房主试图在对局流程中终止对局"的硬证据
            try
            {
                ExploitGuard.ReportHard("ranked_kick_in_pcsr", Vector3.zero,
                    "目标=" + targetName + " 方式=" + (ban ? "ban" : "kick"));
            }
            catch
            {
            }
        }

        // 给调用方一个明确的失败回执, 免得 UI 停在"正在移除"
        public static string RejectMessage()
        {
            return CsrLoc.T("status.kick_disabled");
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

    // 挂点: RaceService.RemoveParticipant(steamId, name, ban, onError)
    // 拒绝时跳过原方法, 并主动回一个错误, 让 RANKED 面板显示"移出失败"
    [HarmonyPatch(typeof(RaceService), "RemoveParticipant")]
    public static class RankedKickGuardPatch
    {
        public static bool Prefix(string __0, string __1, ref bool __2, Action<string> __3)
        {
            // 判定结果先落到栈上: try 里一旦抛异常, catch 拿不到 race
            bool isPcsrRace = false;
            try
            {
                RaceService svc = RaceService.Instance;
                if (svc == null) return true;
                RaceInfo race = svc.CurrentRace;
                if (race == null) return true;

                // 只处理 PCSR 排位房
                isPcsrRace = RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs);
                if (!isPcsrRace) return true;

                bool ban = __2;
                if (!RankedKickGuard.IsAllowed(race))
                {
                    RankedKickGuard.OnBlocked(race, __1, __0, ban);

                    if (__3 != null)
                    {
                        try { __3(RankedKickGuard.RejectMessage()); } catch { }
                    }
                    return false;   // 跳过原方法: 这次移除不生效
                }

                // 放行的只剩 PCSR 内部清理, 这条路径上永远不该带 ban
                // 万一被带进来也强制降级, 绝不往拉黑名单里落盘
                if (ban)
                {
                    PcsrLog.LogWarning("[PeakCSR] PCSR 内部移除请求带了 ban 标记, 已降级为普通移除。");
                    __2 = false;
                }
                return true;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 移出玩家护栏异常 (" + ex.Message + "), 本次"
                    + (isPcsrRace ? "按拒绝处理" : "放行") + "。");
                // PCSR 房内按拒绝处理 (收紧方向); 普通 RANKED 房放行,
                // 不能因为护栏自己出问题就把原版功能也一并废掉
                if (isPcsrRace)
                {
                    if (__3 != null)
                    {
                        try { __3(RankedKickGuard.RejectMessage()); } catch { }
                    }
                    return false;
                }
                return true;
            }
        }
    }

    // 拉黑兜底: PCSR 房里即使绕开了 RemoveParticipant, 也不许写入本地黑名单
    [HarmonyPatch(typeof(RaceBanStore), "Add")]
    public static class RankedBanStoreGatePatch
    {
        public static bool Prefix(string __0)
        {
            try
            {
                if (PcsrInternalAction.IsActive) return true;
                if (!PcsrMatchGuard.IsPcsrRoom) return true;

                PcsrLog.LogWarning("[PeakCSR] 已拦截 PCSR 排位房内的拉黑请求: steamId=" + __0);
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    // PCSR 建房上报黑名单的屏蔽窗
    //
    // RaceService.CreateRace 会把自己本地拉黑过的 steamId 全部塞进 bannedIds,
    // 服务端据此拒绝这些人加入 -> 玩家可以用黑名单把匹配池缩小。
    //
    // 普通 RANKED 建房不受影响, 玩家自己的黑名单仍然照常生效。
    public static class RankedBanUploadShield
    {
        private static int _depth;

        public static bool IsActive { get { return _depth > 0; } }

        public static void Begin()
        {
            _depth++;
        }

        public static void End()
        {
            if (_depth > 0) _depth--;
        }
    }

    // 名单数据源: 只在屏蔽窗内返回空表
    [HarmonyPatch(typeof(RaceBanStore), "Load")]
    public static class RankedBanUploadShieldPatch
    {
        public static void Postfix(ref List<RaceBanStore.Entry> __result)
        {
            try
            {
                if (__result == null) return;
                if (!RankedBanUploadShield.IsActive) return;
                if (__result.Count == 0) return;

                PcsrLog.LogInfo("[PeakCSR] PCSR 建房不携带本地黑名单: 已屏蔽 "
                    + __result.Count + " 条, 匹配池不被拉黑影响。");
                __result.Clear();
            }
            catch
            {
            }
        }
    }

    // 赛中推送黑名单 (解除拉黑后 PushBans 会把整份名单推给当前房)
    [HarmonyPatch(typeof(RaceService), "PushBans")]
    public static class RankedPushBansGatePatch
    {
        public static bool Prefix()
        {
            try
            {
                if (PcsrInternalAction.IsActive) return true;
                if (!PcsrMatchGuard.IsSessionActive) return true;

                PcsrLog.LogInfo("[PeakCSR] PCSR 会话期间不向房间推送黑名单。");
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    // 被踢的一方也要能说清楚"这是被踢, 不是掉线"
    //
    // RaceService.OnKicked 是 RANKED 收到服务端移除通知后的统一入口.
    // 在它前面记一笔, 结算文案和日志就能区分开,
    // 不至于跟真实掉线混在一起查不出原因.
    [HarmonyPatch(typeof(RaceService), "OnKicked")]
    public static class RankedKickedObserverPatch
    {
        public static void Prefix(string __0)
        {
            try
            {
                RaceService svc = RaceService.Instance;
                RaceInfo race = svc != null ? svc.CurrentRace : null;
                if (race == null) return;

                // 只关心 PCSR 排位房
                if (!RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs)) return;

                bool isBan = __0 == "ban";
                PcsrLog.LogWarning("[PeakCSR] 本机被移出了 PCSR 对局: 方式=" + (isBan ? "拉黑" : "移出")
                    + " 房间=" + race.InviteCode
                    + " 状态=" + race.Status);

                // 记进会话, 让结算文案能说清是被踢而非掉线
                MatchCoordinator mc = MatchCoordinator.Instance;
                MatchSession s = mc != null ? mc.CurrentSession : null;
                if (s != null)
                {
                    s.DisconnectReason = isBan ? "kicked_by_host_ban" : "kicked_by_host";
                }
            }
            catch
            {
            }
        }
    }
}
