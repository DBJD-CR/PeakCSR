using System;
using HarmonyLib;
using RankedPeak.Services;

namespace PeakCSR
{
    // 开赛闸门的最后一层: 拦住 RANKED 原生"开始竞赛"按钮
    //
    // 为什么必须有这一层:
    //   MatchCoordinator 只能在自己发起开赛时不按按钮, 它拦不住玩家在
    //   原生房间面板上手动点开始。
    //
    // 五类拦截 (按优先级):
    //   1) PCSR 会话活跃 + 当前房不是 PCSR 房 -> 玩家绕到原版实时竞速里自己开一局
    //   2) 站在 PCSR 房里却没有 PCSR 会话
    //   3) PCSR 房 + 还没凑齐两个人           -> 单人幽灵开赛
    //   4) PCSR 房 + 对手握手未完成           -> 对手装没装 PCSR 都还不知道就打
    //   5) PCSR 房 + 合成闸门有阻塞           -> 本机模组 / 对手模组 / 版本
    //
    // 放行条件: PCSR 自己发起的开赛, 或压根没在匹配且不是 PCSR 房
    [HarmonyPatch(typeof(RaceService), "StartRace")]
    public static class StartRaceVersionGatePatch
    {
        // 用 __0 按位置绑定第一个参数, 不依赖原方法形参名
        // 返回 false 会跳过原方法, 即"这次开赛请求不生效"
        public static bool Prefix(Action<string> __0)
        {
            try
            {
                // PCSR 自己的开赛链路
                if (PcsrInternalAction.IsActive) return true;

                MatchCoordinator coord = MatchCoordinator.Instance;

                // ---- 类型 1: 匹配期间在原版实时竞速里另开一局 ----
                if (!PcsrLiveRaceGate.IsPcsrRoom())
                {
                    if (!PcsrMatchGuard.IsSessionActive) return true;

                    RaceInfo outside = PcsrLiveRaceGate.CurrentRace;
                    PcsrLog.LogWarning("[PeakCSR] 已拦截匹配期间从原版实时竞速发起的开赛"
                        + " (房间=" + (outside != null ? outside.InviteCode : "?") + ")。");
                    PcsrLiveRaceIsolation.ReportBlocked("StartRace@non-pcsr-room", true);
                    // 只拦开赛请求不够: 把外部 Race 上下文整体丢弃, 让玩家回到干净的主菜单
                    AbandonForeignRaceContext(outside);
                    Reject(__0, CsrLoc.T("status.start_blocked_outside_pcsr"));
                    return false;
                }

                MatchSession s = coord != null ? coord.CurrentSession : null;

                // ---- 类型 2: 站在 PCSR 房里却没有 PCSR 会话 ----
                if (s == null)
                {
                    RaceInfo orphan = PcsrLiveRaceGate.CurrentRace;
                    PcsrLog.LogWarning("[PeakCSR] 已拦截无会话的 PCSR 房开赛"
                        + " (房间=" + (orphan != null ? orphan.InviteCode : "?") + ")。");
                    PcsrLiveRaceIsolation.ReportBlocked("StartRace@orphaned-pcsr-room", true);
                    Reject(__0, CsrLoc.T("status.start_needs_session"));
                    return false;
                }

                // ---- 类型 3: PCSR 房必须凑齐两个人 (只计未 removed 的活跃选手) ----
                RaceInfo race = coord.Gateway.CurrentRace;
                int activeRunners = PcsrLiveRaceGate.CountActiveRunners(race);
                if (activeRunners < 2)
                {
                    PcsrLog.LogWarning("[PeakCSR] 已拦截单人开赛: 房间里只有 " + activeRunners
                        + " 名活跃选手。");
                    Reject(__0, CsrLoc.T("status.start_needs_opponent"));
                    return false;
                }

                // ---- 类型 4: 对手还没完成 PCSR 握手 ----
                if (!s.OpponentVerified)
                {
                    PcsrLog.LogWarning("[PeakCSR] 已拦截握手未完成时的开赛 (对手尚未通过校验)。");
                    Reject(__0, CsrLoc.T("status.start_needs_opponent"));
                    return false;
                }

                // ---- 类型 5: 版本/模组闸门 ----
                string reason = s.BlockReason;
                if (string.IsNullOrEmpty(reason)) return true;

                PcsrLog.LogWarning("[PeakCSR] 已拦截原生开赛按钮: 闸门未通过。原因=" + reason);
                Reject(__0, reason);
                return false;
            }
            catch (Exception ex)
            {
                // 补丁本身出错时放行, 宁可漏拦也不能把原生开始按钮弄坏
                PcsrLog.LogWarning("[PeakCSR] 开赛闸门补丁异常, 本次放行: " + ex.Message);
                return true;
            }
        }

        // 丢弃"匹配期间绕去做原版实时竞速"留下的外部 Race 上下文
        private static void AbandonForeignRaceContext(RaceInfo outside)
        {
            try
            {
                MatchCoordinator coord = MatchCoordinator.Instance;
                if (coord != null)
                {
                    coord.Gateway.LeaveRace();
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 丢弃外部房间失败 (可忽略): " + ex.Message);
            }

            try
            {
                // 退房 + 回主菜单, 把场景与进度基准彻底洗干净
                MatchTeardownService.EnsureInitialized();
                MatchTeardownService.ReturnToMainMenu(false);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 清理外部房间场景失败 (可忽略): " + ex.Message);
            }

            try
            {
                MatchCoordinator coord = MatchCoordinator.Instance;
                if (coord != null && coord.CurrentSession != null)
                {
                    coord.TearDownSession("foreign_race_context");
                    coord.NotifyStateChanged();
                }
            }
            catch
            {
            }
        }

        // 把失败同时回给调用方、聊天框与状态栏, 免得 UI 停在"正在开赛"
        private static void Reject(Action<string> onError, string reason)
        {
            try
            {
                MatchCoordinator coord = MatchCoordinator.Instance;
                if (coord != null)
                {
                    MatchSession s = coord.CurrentSession;
                    if (s != null) s.StatusMessage = reason;
                    try { coord.Gateway.PushSystemChat(reason); } catch { }
                    coord.NotifyStateChanged();
                }
            }
            catch
            {
            }

            if (onError != null)
            {
                try { onError(reason); } catch { }
            }
        }
    }
}
