using System;
using RankedPeak.Live;
using RankedPeak.Models;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 服务端房间快照同步 (从 MatchSession.SyncFromRaceInfo 抽离)
    // 拆分后: 身份 / 自身进度 / 对手快照 / 状态迁移 各自独立, 避免单个 260 行巨方法
    public sealed class SessionRaceSync
    {
        private readonly MatchSession _session;
        private readonly IRankedPeakGateway _gw;

        public SessionRaceSync(MatchSession session, IRankedPeakGateway gw)
        {
            _session = session;
            _gw = gw;
        }

        public void Sync(RaceInfo race)
        {
            if (race == null) return;
            MatchSession s = _session;
            if (!string.IsNullOrEmpty(s.InviteCode)
                && !string.IsNullOrEmpty(race.InviteCode)
                && !string.Equals(s.InviteCode, race.InviteCode, System.StringComparison.OrdinalIgnoreCase))
            {
                PcsrLog.LogWarning("[PeakCSR] SessionRaceSync 拒绝跨房快照: 会话房=" + s.InviteCode
                    + ", 快照房=" + race.InviteCode);
                return;
            }

            ApplyRaceIdentity(s, race);

            IRankedPeakGateway gw = _gw;
            string mySteamId = gw.MySteamId;
            RaceParticipant self = null;
            RaceParticipant opp = null;

            if (race.Participants != null)
            {
                for (int i = 0; i < race.Participants.Count; i++)
                {
                    RaceParticipant p = race.Participants[i];
                    if (p == null || p.IsSpectator || p.Removed) continue;
                    if (p.SteamId == mySteamId) self = p;
                    else opp = p;
                }
            }

            bool needsNadir = s.IsNadirRequiredMatch;

            if (self != null) ApplySelfProgress(s, self, needsNadir);
            ApplyOpponentSnapshot(s, opp, needsNadir);
            bool oppFinishedHint = opp != null && opp.State == "finished";
            long oppFinishedMs = opp != null && opp.TotalMs.HasValue ? opp.TotalMs.Value : 0L;

            // 真的离开"等人"阶段就说明开赛链路已经通了, 清零重试计数
            if (race.Status == "loading" || race.Status == "countdown" || race.Status == "running")
            {
                s.LobbyErrorRetries = 0;
                s.NextLobbyRetryAt = 0f;
                s.StartAttempts = 0;
                s.StartAttemptAt = -1f;
            }

            ApplyCustomRuleDowngrade(s, race);

            // 实时采集双方分段打卡时间 (营火分段)
            s.CaptureLiveSplits(self, opp, race);

            ApplyStatusTransitions(s, gw, race, oppFinishedHint, oppFinishedMs);
            // 状态迁移后再采样: 保证 MatchStartTime 已就位, 且只在 Running 阶段记录
            s.RecordClimbSamples(self, opp);
            TryEvaluateWinCondition(s, race, self, opp);

            s.Notify();
        }

        private static void ApplyRaceIdentity(MatchSession s, RaceInfo race)
        {
            // 地图身份变了就记一笔时刻
            if (race.LevelIndex != s.LevelIndex || race.Seed != s.Seed)
            {
                s.MapIdentityChangedAt = Time.realtimeSinceStartup;
            }

            if (race.InviteCode != null) s.InviteCode = race.InviteCode;
            s.Seed = race.Seed;
            s.LevelIndex = race.LevelIndex;
            s.Ascent = race.Ascent;
            s.Route = race.Route;
        }

        private static void ApplySelfProgress(MatchSession s, RaceParticipant self, bool needsNadir)
        {
            bool selfDone = self.State == "finished";
            s.SelfProgress = self.Progress;
            // 未完赛却报 100% 只可能是旧的"终局强制 1.0"污染, 不能记进战报
            if (!selfDone && self.Progress >= 0.999f && s.MyBestProgress < 0.999f)
            {
                // 忽略这一帧伪值
            }
            else if (!selfDone && needsNadir && !s.SelfEnteredNadir
                && s.MyBestProgress >= 0.83f && self.Progress < s.MyBestProgress - 0.05f)
            {
                // 强制天底局: 进度从主山高位回落到天底入口, 这是语义切换不是抖动
                s.SelfEnteredNadir = true;
                s.MyBestProgress = self.Progress;
            }
            else if (!selfDone && self.Progress < 0.95f && s.MyBestProgress >= 0.999f)
            {
                // 自愈: 之前被污染成 1.0, 用真实值覆盖回去
                s.MyBestProgress = self.Progress;
            }
            else if (self.Progress > s.MyBestProgress)
            {
                s.MyBestProgress = self.Progress;
            }
            if (selfDone && needsNadir) s.SelfEnteredNadir = true;
        }

        private static void ApplyOpponentSnapshot(MatchSession s, RaceParticipant opp, bool needsNadir)
        {
            if (opp != null)
            {
                if (s.OpponentSteamId != opp.SteamId)
                {
                    // 换人: 上一位对手的峰值与倒计时都不能留给新对手
                    s.OppBestProgress = 0f;
                    s.StartCountdownUntil = -1f;
                    s.HostStartRequested = false;
                    s.OpponentSteamId = opp.SteamId;
                    s.OpponentJoinedTime = Time.realtimeSinceStartup;
                    s.OpponentVerified = false;
                    s.HandshakeAcked = false;
                    s.NextHandshakeSendTime = 0f;
                    // 握手诊断按对手隔离
                    s.HandshakeSendCount = 0;
                    s.HandshakeSendOkCount = 0;
                    // 版本/协议/模组判定同样是按人绑定的: 不清会让新对手继承上一任的结论
                    s.ResetOpponentGateState();
                    // 本机自己模组违规 (SelfModBlocked) 是与人无关的阻塞, 按同一优先级重算一次
                    s.BlockReason = s.SelfModBlocked ? s.SelfModBlockReason
                        : (s.ModSetMismatch ? s.ModSetBlockReason : s.VersionBlockReason);
                }
                // 展示名统一走 PCSR 昵称
                s.OpponentName = PcsrDisplayName.Resolve(opp.SteamId, opp.PlayerName ?? "");
                // 对手回来了 (重连/换房): 清掉"已消失"标记, 避免下次它再掉线时不作废
                s.OpponentDepartedObserved = false;
                s.RaceJustLostOpponent = false;
                bool oppDone = opp.State == "finished";
                s.OpponentProgress = opp.Progress;
                s.OpponentStamina = opp.Stamina ?? 1f;
                s.OpponentHealth = opp.Health ?? 1f;
                s.OpponentDown = opp.Down;
                if (!oppDone && opp.Progress >= 0.999f && s.OppBestProgress < 0.999f)
                {
                    // 同上: 对手掉线/未登顶时被伪造成 100%, 不采纳
                }
                else if (!oppDone && needsNadir && !s.OppEnteredNadir
                    && s.OppBestProgress >= 0.83f && opp.Progress < s.OppBestProgress - 0.05f)
                {
                    // 对手进入天底: 进度语义切换, 重置单调峰值
                    s.OppEnteredNadir = true;
                    s.OppBestProgress = opp.Progress;
                }
                else if (!oppDone && opp.Progress < 0.95f && s.OppBestProgress >= 0.999f)
                {
                    s.OppBestProgress = opp.Progress;
                }
                else if (opp.Progress > s.OppBestProgress)
                {
                    s.OppBestProgress = opp.Progress;
                }
                if (oppDone && needsNadir) s.OppEnteredNadir = true;
            }
            else if (s.State == CsMatchState.WaitingOpponent)
            {
                s.ResetOpponentInfo();
            }
            else if (!string.IsNullOrEmpty(s.OpponentSteamId)
                && (s.State == CsMatchState.Countdown || s.State == CsMatchState.LoadingLevel))
            {
                // 就绪/倒计时阶段对手退出
                if (!s.RaceJustLostOpponent)
                {
                    s.RaceJustLostOpponent = true;
                    PcsrLog.LogWarning("[PeakCSR] 对手在 " + s.State
                        + " 阶段离开了房间（比赛尚未开始），本局取消。");
                }
            }
        }

        private static void ApplyCustomRuleDowngrade(MatchSession s, RaceInfo race)
        {
            // 自定义规则持续监控
            if (CustomRuleGuard.IsDirtyRace(race))
            {
                string desc = CustomRuleGuard.Describe(race);
                if (s.DowngradeToUnrated(desc))
                {
                    PcsrLog.LogWarning("[PeakCSR] 房间 [" + s.InviteCode + "] 运行中检出非原版规则 ("
                        + desc + ")，本局改为不计分。状态=" + s.State);
                    try
                    {
                        s.Gateway.PushSystemChat(CsrLoc.T("chat.custom_rules.unrated", desc));
                    }
                    catch
                    {
                    }
                    s.Notify();
                }
            }
        }

        private void ApplyStatusTransitions(MatchSession s, IRankedPeakGateway gw, RaceInfo race,
            bool oppFinishedHint, long oppFinishedMs)
        {
            // 等待阶段房间已被服务端收尾 (对手离开/房主退出): 立刻退回队列, 不能干等
            if (s.State == CsMatchState.WaitingOpponent
                && string.Equals(race.Status, "finished", StringComparison.OrdinalIgnoreCase)
                && !s.SwitchingRerollRoom
                && !s.RerollMigrating)
            {
                HandleWaitingRoomEnded(s, race);
                return;
            }

            // 提前缓存服务端权威开赛时间 StartAt: 倒计时归零后服务端会把它清空
            if (s.MatchStartAtUnixMs <= 0L && race.StartAt.HasValue
                && (race.Status == "countdown" || race.Status == "loading"))
            {
                long candidate = race.StartAt.Value;
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (candidate > nowMs - 2L * 60L * 60L * 1000L && candidate < nowMs + 60L * 1000L)
                {
                    s.MatchStartAtUnixMs = candidate;
                }
            }

            if (race.Status == "loading" && s.State != CsMatchState.Finished)
            {
                // 每次进入加载阶段都重新计时
                if (s.State != CsMatchState.LoadingLevel) s.LoadingSince = -1f;
                s.State = CsMatchState.LoadingLevel;
                s.StatusMessage = CsrLoc.T("status.loading_island");
            }
            else if (race.Status == "countdown" && s.State != CsMatchState.Finished)
            {
                s.State = CsMatchState.Countdown;
                long ms = gw.MsUntilStart.HasValue ? gw.MsUntilStart.Value : 0;
                if (ms > 0)
                {
                    s.StatusMessage = CsrLoc.T("status.countdown", (ms / 1000f).ToString("F1"));
                }
                else
                {
                    // 倒计时已归零: 直接进入 Running
                    s.State = CsMatchState.Running;
                    if (s.MatchStartTime < 0f) s.MatchStartTime = Time.realtimeSinceStartup;
                    EnsureMatchStartUnixMs(s);
                    s.StatusMessage = CsrLoc.T("status.running", s.OpponentName, s.OpponentElo);
                    if (!s.StartAnnounced)
                    {
                        s.StartAnnounced = true;
                        gw.PushSystemChat(CsrLoc.T("chat.match.start"));
                        AnnounceAntiBoost(gw, s);
                    }
                }
            }
            else if (race.Status == "running" && s.State != CsMatchState.Finished)
            {
                s.State = CsMatchState.Running;
                if (s.MatchStartTime < 0f) s.MatchStartTime = Time.realtimeSinceStartup;
                EnsureMatchStartUnixMs(s);

                // 开赛期场景校验: 服务端已把房间推进到 running, 本机却从未加载过本局地图
                // 这种局没有任何可比性, 打上地图不一致标记, 结算侧会直接作废
                if (!s.EnteredMatchSceneOnce && !s.SwitchingRerollRoom && !s.RerollMigrating)
                {
                    s.FlagMapIdentityMismatch(
                        "服务端已开赛但本机从未加载本局地图 (可能是在原版模式地图里发起的匹配)");
                }

                // 真正开赛只广播一次
                if (!s.StartAnnounced)
                {
                    s.StartAnnounced = true;
                    gw.PushSystemChat(CsrLoc.T("chat.match.start"));
                    AnnounceAntiBoost(gw, s);
                }

                if (!s.AnyVoteActive)
                {
                    // 对手已完赛: 说明服务端 rank 快照可能没到位, 提示约 30s 后房间自动收尾
                    if (oppFinishedHint)
                    {
                        s.StatusMessage = CsrLoc.T("status.opp_finished_wait");
                        if (!s.OppPeakAnnounced)
                        {
                            s.OppPeakAnnounced = true;
                            s.OppDcAnnounced = true;
                            double oppSec = oppFinishedMs / 1000.0;
                            gw.PushSystemChat(CsrLoc.T("chat.match.opp_peak", s.OpponentName, CsrFormat.FormatClock(oppSec)));
                        }
                        // 对手先登顶后, 房间由服务端 AutoEndMs 收尾, 把倒计时也广播出去
                        s.AnnounceRoomClosing();
                    }
                    else
                    {
                        s.StatusMessage = CsrLoc.T("status.running", s.OpponentName, s.OpponentElo);
                    }
                }
            }
        }

        // 确保本局锁定一个可靠的开赛 Unix 毫秒时间戳
        private static void EnsureMatchStartUnixMs(MatchSession s)
        {
            if (s.MatchStartAtUnixMs > 0L) return;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long elapsed = s.WallClockElapsedMs();
            s.MatchStartAtUnixMs = nowMs - (elapsed > 0L ? elapsed : 0L);
        }

        // 开赛时提示本局防刷分权重 (重复匹配同对手 / 分差过大 / 超过频次上限)
        private static void AnnounceAntiBoost(IRankedPeakGateway gw, MatchSession s)
        {
            if (!s.IsRatedMatch) return;
            MatchCoordinator mc = MatchCoordinator.Instance;
            PlayerProfileBridge profile = mc != null ? mc.Profile : null;
            if (profile == null || string.IsNullOrEmpty(s.OpponentSteamId)) return;

            EnsureMatchStartUnixMs(s);
            string key;
            double weight = AntiBoostPolicy.Preview(
                s.IsRatedMatch, s.OpponentSteamId, s.OpponentElo, profile.CurrentElo, profile, out key,
                s.MatchStartAtUnixMs);
            if (weight >= 0.999 || string.IsNullOrEmpty(key)) return;

            string chatKey = key == "antiboost.limit" ? "chat.antiboost.limit"
                : key == "antiboost.gap" ? "chat.antiboost.gap"
                : key == "antiboost.fast_ring" ? "chat.antiboost.fast_ring"
                : "chat.antiboost.half";
            PcsrLog.LogInfo("[PeakCSR] 开赛防刷分提示: 权重=" + weight + " 原因=" + key
                + " T_start=" + s.MatchStartAtUnixMs);
            try { gw.PushSystemChat(CsrLoc.T(chatKey)); } catch { }
        }

        // 等待对手时房间已经没了: 退房并回到搜索队列, 保留本会话的换图期望
        private void HandleWaitingRoomEnded(MatchSession s, RaceInfo race)
        {
            string code = s.InviteCode ?? "";
            int participants = race != null && race.Participants != null ? race.Participants.Count : 0;
            PcsrLog.LogWarning("[PeakCSR] 等待对手期间房间 [" + code + "] 已被服务端收尾 (status="
                + (race != null ? race.Status : "?") + ", 参与者=" + participants
                + ")，退回匹配队列重新找房。");
            try { _gw.PushSystemChat(CsrLoc.T("status.closed")); } catch { }

            if (!string.IsNullOrEmpty(code)) s.LastOwnedRaceCode = code;
            // 先改状态再退房, 让 LeaveRace 触发的空回调被抑制
            s.SuppressRaceClosedUntil = Time.realtimeSinceStartup + MatchSession.SuppressRaceClosedWindowSeconds;
            s.InviteCode = "";
            s.ResetOpponentInfo();
            s.RoomOpInFlight = false;
            s.RoomOpStartedAt = -1f;
            s.TransitionInFlight = false;
            s.State = CsMatchState.SearchingLobby;
            s.NextLobbyPollTime = 0f;
            s.NextConvergePollTime = Time.realtimeSinceStartup + 2f;
            s.StatusMessage = CsrLoc.T("status.closed");

            try
            {
                if (_gw.InRace || _gw.RaceIsOver) _gw.LeaveRace();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 等待期房间结束后退房失败 (可忽略): " + ex.Message);
            }
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                if (mc != null) mc.ClearRerollFlowLock();
            }
            catch
            {
            }
            s.Notify();
        }

        private static void TryEvaluateWinCondition(MatchSession s, RaceInfo race, RaceParticipant self, RaceParticipant opp)
        {
            // 搜索/等待期不属于对局, 房间收尾不能触发结算 (否则换房重排会被误判胜负)
            if (s.State == CsMatchState.SearchingLobby || s.State == CsMatchState.WaitingOpponent) return;
            // 迁移期冻结胜负判定
            if (!s.SwitchingRerollRoom
                && !s.RerollMigrating
                && (s.State == CsMatchState.Running || s.State == CsMatchState.Countdown || s.State == CsMatchState.LoadingLevel || race.Status == "finished")
                && s.State != CsMatchState.Finished
                && s.SettlementService != null)
            {
                s.SettlementService.EvaluateWinCondition(s, race, self, opp);
            }
        }
    }
}
