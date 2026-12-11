using System;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;
using RankedPeak.Timer;

namespace PeakCSR
{
    // 服务端提前收尾 race 时, 保护本机正在进行的 run
    //
    // 实测事故链 (2026-12 线上):
    //   1) 双方同时网络抖动, Live socket 被服务端掐断 (未走 close handshake)
    //   2) 服务端把 race 状态改成 finished
    //   3) EndOwnRunIfTimedOut 看到 self.State 已是 dnf, 直接 AbortRun
    //      -> 本地计时器变 Aborted, 成绩作废, HUD 显示"本局已放弃"
    //   4) HoldFinishedRace 顺手 Disconnect("Rennen beendet")
    //      -> PCSR 的协议通道与心跳一起消失
    //   结果: 两人都爬得好好的, 却同时被作废, 谁也没掉出房间
    //
    // 关键事实: PCSR 的胜负只依赖 PEAK/DIED/LEAVE 协议, 不读 race.Status。
    // 服务端收尾只意味着"这一局不再由 RANKED 记分", 不代表两人不能跑完。
    // 所以这里要保住两样东西: 本地 run (计时/分段/终点信号) 与实时通道。
    public static class RaceAbortGuard
    {
        // 本局是否仍处于"PCSR 会话正在跑, 尚未结算"且本地 run 还在计时
        //
        // 必须同时满足, 缺一就会误保护:
        //   会话在跑      -> 否则是建房/握手/已结算阶段
        //   未作废        -> 否则作废链路自己会收场
        //   已进过地图    -> 否则还没开始跑
        //   计时器仍在跑  -> 正常完赛/阵亡时计时器已 Finished, 不该再拦
        //   非观战        -> 看别人时自己的空计时器无所谓
        public static bool IsProtectedRace(out MatchSession session)
        {
            session = null;
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                if (mc == null) return false;
                session = mc.CurrentSession;
                if (session == null) return false;
                if (session.State == CsMatchState.Idle || session.State == CsMatchState.Finished) return false;
                if (session.MatchVoided || session.VoidSubmitted) return false;
                if (!session.EnteredMatchSceneOnce) return false;
                // Countdown 也要覆盖
                if (session.State != CsMatchState.Running
                    && session.State != CsMatchState.Countdown) return false;
                if (PcsrLiveRaceGate.IsWatchingOthers()) return false;
                return IsLocalRunStillTicking();
            }
            catch
            {
                return false;
            }
        }

        // 本地 run 是否仍在计时 (Running / WaitingForInput)
        // 正常完赛走 EndRun(Completed), 阵亡走 EndRun(Died), 两者都是 Finished
        public static bool IsLocalRunStillTicking()
        {
            try
            {
                RaceTimer timer = RaceTimer.Instance;
                if (timer == null) return false;
                return timer.State == TimerState.Running || timer.State == TimerState.WaitingForInput;
            }
            catch
            {
                return false;
            }
        }

        private static bool _abortLogged;
        private static bool _liveLogged;

        public static void LogAbortBlocked()
        {
            if (_abortLogged) return;
            _abortLogged = true;
            PcsrLog.LogWarning("[PeakCSR] 服务端已提前收尾本局 race，但本机仍在跑图。"
                + "已阻止 RANKED 把本机计时器判成 Aborted：本局继续按 PCSR 协议定胜负。");
        }

        public static void LogLiveKept()
        {
            if (_liveLogged) return;
            _liveLogged = true;
            PcsrLog.LogWarning("[PeakCSR] 服务端收尾 race 时已保留实时通道 (PCSR 协议与心跳依赖它)。");
        }

        // ===== 让状态面板与进度上报在收尾后继续跑 =====
        private static System.Reflection.MethodInfo _mergeMethod;
        private static System.Reflection.MethodInfo _progressMethod;
        private static bool _pumpResolved;

        private static void ResolvePump()
        {
            if (_pumpResolved) return;
            _pumpResolved = true;
            try
            {
                System.Reflection.BindingFlags f =
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                Type t = typeof(RaceService);
                _mergeMethod = t.GetMethod("MergeLiveStates", f);
                _progressMethod = t.GetMethod("ReportProgress", f);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 解析 HUD 驱动方法失败 (可忽略): " + ex.Message);
            }
        }

        // 每帧调用, 但正常对局几乎零开销:
        // 这里先做最便宜的两步短路 (一次静态访问 + 一次字符串比较), 只有服务端真的
        // 收尾了本场 race 才会往下走。正常 running 状态在第一个 if 就返回。
        public static void PumpLiveWhileRetired()
        {
            try
            {
                RaceService svc = RaceService.Instance;
                if (svc == null) return;
                RaceInfo race = svc.CurrentRace;
                if (race == null) return;
                if (race.Status != "finished") return;

                MatchSession session;
                if (!IsProtectedRace(out session)) return;

                // 必须在 socket 在线时才驱动
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn == null || !conn.IsConnected) return;

                ResolvePump();
                if (_mergeMethod != null) _mergeMethod.Invoke(svc, null);
                RestoreRunningState(race);
                if (_progressMethod != null) _progressMethod.Invoke(svc, null);
            }
            catch (Exception ex)
            {
                // 面板驱动失败不能影响对局本身, 只记一次
                if (!_pumpFailedLogged)
                {
                    _pumpFailedLogged = true;
                    PcsrLog.LogWarning("[PeakCSR] 收尾后驱动状态面板失败 (不影响胜负判定): " + ex.Message);
                }
            }
        }

        private static bool _pumpFailedLogged;

        // 服务端收尾会把两人都标成 dnf, 但仍在发新鲜 Live 帧的人其实还在爬
        // 把这类参与者的状态拉回 running, 面板才不会一直显示"未完成"
        private static void RestoreRunningState(RaceInfo race)
        {
            if (race == null || race.Participants == null) return;
            RaceLiveConnection conn = RaceLiveConnection.Instance;
            if (conn == null || !conn.IsConnected || !conn.IsActive) return;

            for (int i = 0; i < race.Participants.Count; i++)
            {
                RaceParticipant p = race.Participants[i];
                if (p == null) continue;
                if (p.State != "dnf") continue;
                // 有阵亡记录的是真死, 不能改
                if (p.Deaths > 0) continue;
                if (!HasFreshFrame(conn, p.SteamId)) continue;
                p.State = "running";
            }
        }

        private static bool HasFreshFrame(RaceLiveConnection conn, string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return false;
            try
            {
                foreach (System.Collections.Generic.KeyValuePair<byte, string> pair in conn.PeerSteamIds)
                {
                    if (pair.Value != steamId) continue;
                    LiveState state;
                    if (!conn.Peers.TryGetValue(pair.Key, out state) || state == null) return false;
                    return UnityEngine.Time.realtimeSinceStartup - state.ReceivedAt
                        <= MatchSession.OpponentHeartbeatStaleSeconds;
                }
            }
            catch
            {
            }
            return false;
        }
    }

    // 挂点 1: RaceService.EndOwnRunIfTimedOut(RaceInfo)
    //
    // 原逻辑: 服务端 race 变 finished 时, 只要本机参与者状态是 dnf 就 AbortRun。
    // 问题: 这个 dnf 可能是服务端把整场收尾造成的, 我方其实还在爬。
    // 一 abort, 成绩与终段全丢, 而且 HUD 会显示"本局已放弃"。
    [HarmonyPatch(typeof(RaceService), "EndOwnRunIfTimedOut")]
    public static class EndOwnRunIfTimedOutGuardPatch
    {
        public static bool Prefix()
        {
            try
            {
                MatchSession session;
                if (!RaceAbortGuard.IsProtectedRace(out session)) return true;
                RaceAbortGuard.LogAbortBlocked();
                // 跳过原方法: 本地计时/分段/终点信号全部保留, 让协议继续把这一局跑完
                return false;
            }
            catch (Exception ex)
            {
                // 补丁自身出错时放行, 宁可漏拦也不能把正常流程弄坏
                PcsrLog.LogWarning("[PeakCSR] 计时器自毁拦截异常, 本次放行: " + ex.Message);
                return true;
            }
        }
    }

    // 挂点 2: RaceLiveConnection.Disconnect(reason)
    //
    // HoldFinishedRace 会用 "Rennen beendet" 断掉 Live。这条连接是 PCSR 唯一的
    // 协议通道与心跳来源, 一断就再也发不出 PEAK / 收不到对手包。
    //
    // 只拦这一个 reason: 玩家主动退房、换图切房、离开房间仍然照常断开。
    [HarmonyPatch(typeof(RaceLiveConnection), "Disconnect")]
    public static class RaceLiveKeepAlivePatch
    {
        public static bool Prefix(string reason)
        {
            try
            {
                if (reason != "Rennen beendet") return true;
                MatchSession session;
                if (!RaceAbortGuard.IsProtectedRace(out session)) return true;
                RaceAbortGuard.LogLiveKept();
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
