using System;
using UnityEngine;

namespace PeakCSR
{
    // 双人投票类型: 换图 / 平局
    public enum PairVoteKind
    {
        Reroll,
        Draw
    }

    // 单一票型的实时状态, 每局每种票一份
    public sealed class PairVoteState
    {
        public bool MyActive;
        public bool OppActive;
        public float Deadline;

        public bool AnyActive { get { return MyActive || OppActive; } }

        public void Reset()
        {
            MyActive = false;
            OppActive = false;
            Deadline = 0f;
        }

        public int RemainingSeconds(float now)
        {
            if (!AnyActive) return 0;
            return Math.Max(0, Mathf.CeilToInt(Deadline - now));
        }
    }

    // 票型差异: 公共流程只放骨架, 文案/收尾策略全部收在这里
    public sealed class PairVoteProfile
    {
        public PairVoteKind Kind;
        public string Label;
        public string StatusSentKey;
        public string StatusDeclinedKey;
        public string StatusTimeoutKey;
        public string StatusPassedKey;
        public string ChatReqSentKey;
        public string ChatReqRecvKey;
        public string ChatDeclinedKey;
        public string ChatTimeoutKey;
        public string ChatAcceptedKey;
        public string VoidReasonKey;
        public bool QueueAfterAgreed;
        public bool ArmRematchExpectation;

        public static readonly PairVoteProfile Reroll = new PairVoteProfile
        {
            Kind = PairVoteKind.Reroll,
            Label = "换图",
            StatusSentKey = "status.reroll_sent",
            StatusDeclinedKey = "status.reroll_declined",
            StatusTimeoutKey = "status.reroll_timeout",
            StatusPassedKey = "status.reroll_passed",
            ChatReqSentKey = "chat.reroll.req_sent",
            ChatReqRecvKey = "chat.reroll.req_recv",
            ChatDeclinedKey = "chat.reroll.declined",
            ChatTimeoutKey = "chat.reroll.timeout",
            ChatAcceptedKey = "chat.reroll.accepted",
            VoidReasonKey = "status.void_reroll_rematch",
            QueueAfterAgreed = true,
            ArmRematchExpectation = true
        };

        public static readonly PairVoteProfile Draw = new PairVoteProfile
        {
            Kind = PairVoteKind.Draw,
            Label = "平局",
            StatusSentKey = "status.draw_sent",
            StatusDeclinedKey = "status.draw_declined",
            StatusTimeoutKey = "status.draw_timeout",
            StatusPassedKey = "status.draw_passed",
            ChatReqSentKey = "chat.draw.req_sent",
            ChatReqRecvKey = "chat.draw.req_recv",
            ChatDeclinedKey = "chat.draw.declined",
            ChatTimeoutKey = "chat.draw.timeout",
            ChatAcceptedKey = "chat.draw.accepted",
            VoidReasonKey = "status.void_draw",
            QueueAfterAgreed = false,
            ArmRematchExpectation = false
        };
    }

    // 双人 30 秒投票公共流程骨架: 换图与平局共用
    // 发起 / 应答 / 超时 / 双方同意后的作废与回城收尾都走这里
    public sealed class PairVoteManager
    {
        private readonly IRankedPeakGateway _gw;
        private readonly MatchCoordinator _owner;

        public PairVoteManager(IRankedPeakGateway gw, MatchCoordinator owner)
        {
            _gw = gw;
            _owner = owner;
        }

        private static PairVoteProfile ProfileOf(PairVoteKind kind)
        {
            return kind == PairVoteKind.Draw ? PairVoteProfile.Draw : PairVoteProfile.Reroll;
        }

        // 每帧驱动: 两种票各自检查超时, 再检查"已同意 -> 回主菜单"的 3 秒延迟
        public void Tick(MatchSession session)
        {
            if (session == null) return;

            TickTimeout(session, PairVoteProfile.Reroll);
            TickTimeout(session, PairVoteProfile.Draw);

            if (session.VoteLeaveArmed
                && session.VoteLeaveAt > 0f
                && Time.realtimeSinceStartup >= session.VoteLeaveAt)
            {
                session.VoteLeaveAt = -1f;
                bool queueNext = session.VoteLeaveQueueAfterReturn;
                PcsrLog.LogInfo("[PeakCSR] 投票收尾: 3 秒等待结束，返回主菜单"
                    + (queueNext ? "并沿用当前赛制自动重排。" : "。"));
                MatchTeardownService.EnsureInitialized();
                MatchTeardownService.ReturnToMainMenu(queueNext);
            }
        }

        private void TickTimeout(MatchSession session, PairVoteProfile profile)
        {
            PairVoteState st = session.Vote(profile.Kind);
            if (!st.AnyActive) return;
            if (Time.realtimeSinceStartup < st.Deadline) return;

            st.Reset();
            ClearVoteFlowLockIfIdle(session);
            session.StatusMessage = CsrLoc.T(profile.StatusTimeoutKey);
            PcsrLog.LogInfo("[PeakCSR] " + profile.Label + "投票超时（30秒），继续当前比赛。");
            _gw.PushSystemChat(CsrLoc.T(profile.ChatTimeoutKey));
            PcsrSfx.Play(PcsrSfxId.VoteTimeout);
            session.Notify();
        }

        public void InitiateVote(MatchSession session, PairVoteKind kind)
        {
            if (session == null) return;
            PairVoteProfile profile = ProfileOf(kind);
            if (!session.CanInitiateVote) return;
            if (session.VoteLeaveArmed || session.AnyVoteActive) return;

            // 开局短时间内频繁发起换图/平局投票: 计入行为检测
            try
            {
                long elapsed = session.WallClockElapsedMs();
                if (elapsed > 0L && elapsed < (long)(BehaviorRules.EarlyEndSeconds * 1000f))
                {
                    BehaviorPenaltyService svc = BehaviorPenaltyService.Instance;
                    if (svc != null)
                    {
                        BehaviorEventKind ev = kind == PairVoteKind.Draw
                            ? BehaviorEventKind.EarlyVoteDraw
                            : BehaviorEventKind.EarlyVoteReroll;
                        svc.ReportEvent(ev, session.InviteCode + "|" + session.Seed);
                    }
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 投票行为检测失败 (不影响投票): " + ex.Message);
            }

            if (kind == PairVoteKind.Reroll)
            {
                System.Random rng = new System.Random(Guid.NewGuid().GetHashCode());
                session.ProposedSeed = rng.Next(100000000, 999999999);
                session.ProposedLevelIndex = _gw.PickRandomAuthenticLevel(session.LevelIndex);
                session.ProposedRoute = session.Format == PcsrRuleFormat.BiomeSprint
                    ? SprintRoutePool.Roll(session.Ascent, Mathf.Max(2, _gw.SprintBiomeCount()), rng)
                    : 0;
            }

            PairVoteState st = session.Vote(kind);
            st.MyActive = true;
            st.Deadline = Time.realtimeSinceStartup + MatchSession.RerollVoteTimeoutSeconds;
            session.StatusMessage = CsrLoc.T(profile.StatusSentKey);
            // 投票期内锁住流程变更 (改赛制/取消匹配/投降), 避免两端走向不同结果
            _owner.LockRerollFlow(MatchSession.RerollVoteTimeoutSeconds);

            string packet = kind == PairVoteKind.Reroll
                ? PcsrProtocol.EncodeVoteReq(session.ProposedSeed, session.ProposedLevelIndex, session.ProposedRoute)
                : PcsrProtocol.EncodeDrawReq();
            _gw.SendChat(packet);
            PcsrLog.LogInfo("[PeakCSR] 已发起 30s " + profile.Label + "投票。");
            PcsrSfx.Play(PcsrSfxId.VoteStart);

            _gw.PushSystemChat(CsrLoc.T(profile.ChatReqSentKey));
            session.Notify();
        }

        public void RespondVote(MatchSession session, PairVoteKind kind, bool accept)
        {
            if (session == null) return;
            PairVoteProfile profile = ProfileOf(kind);
            PairVoteState st = session.Vote(kind);
            if (!st.OppActive) return;
            if (Time.realtimeSinceStartup >= st.Deadline)
            {
                st.Reset();
                ClearVoteFlowLockIfIdle(session);
                session.StatusMessage = CsrLoc.T(profile.StatusTimeoutKey);
                PcsrLog.LogInfo("[PeakCSR] " + profile.Label + "投票已到期，本次回应按超时处理。");
                _gw.PushSystemChat(CsrLoc.T(profile.ChatTimeoutKey));
                PcsrSfx.Play(PcsrSfxId.VoteTimeout);
                session.Notify();
                return;
            }
            st.OppActive = false;

            if (!accept)
            {
                st.Reset();
                ClearVoteFlowLockIfIdle(session);
                _gw.SendChat(kind == PairVoteKind.Reroll ? PcsrProtocol.EncodeVoteNo() : PcsrProtocol.EncodeDrawNo());
                session.StatusMessage = CsrLoc.T(profile.StatusDeclinedKey);
                _gw.PushSystemChat(CsrLoc.T(profile.ChatDeclinedKey));
                PcsrSfx.Play(PcsrSfxId.VoteReject);
                session.Notify();
                return;
            }

            if (kind == PairVoteKind.Reroll)
            {
                _gw.SendChat(PcsrProtocol.EncodeVoteYes(session.ProposedSeed, session.ProposedLevelIndex, session.ProposedRoute));
            }
            else
            {
                _gw.SendChat(PcsrProtocol.EncodeDrawYes());
            }
            ExecuteAgreedVote(session, kind);
        }

        // 收到对手请求: 允许同票型双方同时发起, 但不能和另一种票型纠缠
        public void OnRemoteRequest(MatchSession session, PairVoteKind kind, int seed, int levelIndex, int route)
        {
            if (session == null) return;
            if (session.VoteLeaveArmed) return;
            if (session.OtherVoteActive(kind)) return;

            PairVoteProfile profile = ProfileOf(kind);
            if (kind == PairVoteKind.Reroll)
            {
                session.ProposedSeed = seed;
                session.ProposedLevelIndex = levelIndex;
                session.ProposedRoute = route;
            }
            PairVoteState st = session.Vote(kind);
            st.OppActive = true;
            st.Deadline = Time.realtimeSinceStartup + MatchSession.RerollVoteTimeoutSeconds;
            _owner.LockRerollFlow(MatchSession.RerollVoteTimeoutSeconds);

            PcsrLog.LogInfo("[PeakCSR] 收到对手的" + profile.Label + "投票请求。");
            _gw.PushSystemChat(CsrLoc.T(profile.ChatReqRecvKey, session.OpponentName));
            PcsrSfx.Play(PcsrSfxId.VoteStart);
            session.Notify();
        }

        public void OnRemoteDecline(MatchSession session, PairVoteKind kind)
        {
            if (session == null) return;
            PairVoteProfile profile = ProfileOf(kind);
            session.Vote(kind).Reset();
            ClearVoteFlowLockIfIdle(session);
            session.StatusMessage = CsrLoc.T(profile.StatusDeclinedKey);
            PcsrLog.LogInfo("[PeakCSR] 对手拒绝了" + profile.Label + "投票。");
            _gw.PushSystemChat(CsrLoc.T(profile.ChatDeclinedKey));
            PcsrSfx.Play(PcsrSfxId.VoteReject);
            session.Notify();
        }

        public void OnRemoteAccept(MatchSession session, PairVoteKind kind, int seed, int levelIndex, int route)
        {
            if (session == null) return;
            if (kind == PairVoteKind.Reroll)
            {
                session.ProposedSeed = seed;
                session.ProposedLevelIndex = levelIndex;
                session.ProposedRoute = route;
            }
            ExecuteAgreedVote(session, kind);
        }

        // 双方同意: 本局作废, 3 秒后回主菜单
        public void ExecuteAgreedVote(MatchSession session, PairVoteKind kind)
        {
            if (session == null) return;
            if (session.VoteLeaveArmed) return;
            PairVoteProfile profile = ProfileOf(kind);

            session.ClearAllVotes();
            session.VoteLeaveArmed = true;
            session.VoteLeaveAt = Time.realtimeSinceStartup + MatchSession.RematchLeaveDelaySeconds;
            session.VoteLeaveQueueAfterReturn = profile.QueueAfterAgreed;

            session.StatusMessage = CsrLoc.T(profile.StatusPassedKey);
            PcsrLog.LogInfo("[PeakCSR] 双方同意" + profile.Label + ": 本局作废, "
                + MatchSession.RematchLeaveDelaySeconds + "s 后回主菜单"
                + (profile.QueueAfterAgreed ? "重开。" : "。"));
            _gw.PushSystemChat(CsrLoc.T(profile.ChatAcceptedKey));
            PcsrSfx.Play(PcsrSfxId.VotePass);

            if (profile.ArmRematchExpectation)
            {
                // 期望对手 = 当前对手; 回城后自动排队时据此校验
                _owner.ArmRematchExpectation(session.OpponentSteamId, session.Format, session.Ascent,
                    session.IsRatedMatch, session.Playstyle);
            }
            // 换图有期望对手时才需要锁到重排窗口; 对手未知/平局只锁到回城那一刻
            bool hasRematchExpect = profile.ArmRematchExpectation && _owner.HasRematchExpectation;
            _owner.LockRerollFlow(hasRematchExpect
                ? MatchSession.RematchExpectWindowSeconds
                : MatchSession.RematchLeaveDelaySeconds);

            // 作废结算: 幂等, 已出结论时内部直接返回
            _owner.Settlement.ConcludeVoid(session, CsrLoc.T(profile.VoidReasonKey),
                profile.Kind == PairVoteKind.Reroll ? "reroll_vote" : "draw_vote");
            session.Notify();
        }

        // 投票已无进行中的票且不在回城延迟期: 立刻解除流程锁, 允许玩家取消/操作
        private void ClearVoteFlowLockIfIdle(MatchSession session)
        {
            if (session == null) return;
            if (session.AnyVoteActive || session.VoteLeaveArmed) return;
            _owner.ClearRerollFlowLock();
        }
    }
}
