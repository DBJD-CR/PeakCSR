using UnityEngine;

namespace PeakCSR
{
    // 赛中换图
    //
    // 流程:
    //   1) 发起方 VOTE_REQ
    //   2) 回应方 VOTE_YES / VOTE_NO
    //   3) 双方同意 -> 本局作废结算 -> 3 秒后回主菜单 -> 沿用当前赛制自动重排
    //   4) 新会话握手拿到对手后事后校验, 撞到别人就退房重排 (最多 3 次)
    public sealed class RerollVoteManager
    {
        private readonly IRankedPeakGateway _gw;
        private readonly MatchCoordinator _owner;

        public RerollVoteManager(IRankedPeakGateway gw, MatchCoordinator owner)
        {
            _gw = gw;
            _owner = owner;
        }

        // 投票超时
        public void Tick(MatchSession session)
        {
            if (session == null) return;

            if ((session.MyRerollVoteActive || session.OppRerollVoteActive)
                && Time.realtimeSinceStartup >= session.RerollVoteDeadline)
            {
                session.MyRerollVoteActive = false;
                session.OppRerollVoteActive = false;
                session.StatusMessage = CsrLoc.T("status.reroll_timeout");
                PcsrLog.LogInfo("[PeakCSR] 换图投票超时（30秒），继续当前比赛。");
                _gw.PushSystemChat(CsrLoc.T("chat.reroll.timeout"));
                PcsrSfx.Play(PcsrSfxId.VoteTimeout);
                session.Notify();
                return;
            }

            // 已进入换图重开收尾: 到点就回主菜单, 由回城钩子自动重排
            if (session.RerollRematchArmed
                && session.RerollRematchLeaveAt > 0f
                && Time.realtimeSinceStartup >= session.RerollRematchLeaveAt)
            {
                session.RerollRematchLeaveAt = -1f;
                PcsrLog.LogInfo("[PeakCSR] 换图重开: 3 秒等待结束，返回主菜单并沿用当前赛制自动重排。");
                MatchTeardownService.EnsureInitialized();
                MatchTeardownService.ReturnToMainMenu(true);
            }
        }

        // 赛中发起 30 秒双人投票换图
        public void InitiateVote(MatchSession session)
        {
            if (!session.CanInitiateReroll) return;
            if (session.MyRerollVoteActive || session.OppRerollVoteActive) return;

            System.Random rng = new System.Random(System.Guid.NewGuid().GetHashCode());
            session.ProposedSeed = rng.Next(100000000, 999999999);
            session.ProposedLevelIndex = _gw.PickRandomAuthenticLevel(session.LevelIndex);
            session.ProposedRoute = session.Format == PcsrRuleFormat.BiomeSprint
                ? SprintRoutePool.Roll(session.Ascent, Mathf.Max(2, _gw.SprintBiomeCount()), rng)
                : 0;

            session.MyRerollVoteActive = true;
            session.RerollVoteDeadline = Time.realtimeSinceStartup + MatchSession.RerollVoteTimeoutSeconds;
            session.StatusMessage = CsrLoc.T("status.reroll_sent");
            // 投票期内锁住流程变更 (改赛制/取消匹配/投降), 避免两端走向不同结果
            _owner.LockRerollFlow(MatchSession.RerollVoteTimeoutSeconds);

            _gw.SendChat(PcsrProtocol.EncodeVoteReq(session.ProposedSeed, session.ProposedLevelIndex, session.ProposedRoute));
            PcsrLog.LogInfo("[PeakCSR] 已发起 30s 换图投票。");
            PcsrSfx.Play(PcsrSfxId.VoteStart);

            _gw.PushSystemChat(CsrLoc.T("chat.reroll.req_sent"));
            session.Notify();
        }

        public void RespondVote(MatchSession session, bool accept)
        {
            if (!session.OppRerollVoteActive) return;
            if (Time.realtimeSinceStartup >= session.RerollVoteDeadline)
            {
                session.OppRerollVoteActive = false;
                session.MyRerollVoteActive = false;
                session.StatusMessage = CsrLoc.T("status.reroll_timeout");
                PcsrLog.LogInfo("[PeakCSR] 换图投票已到期，本次回应按超时处理。");
                _gw.PushSystemChat(CsrLoc.T("chat.reroll.timeout"));
                PcsrSfx.Play(PcsrSfxId.VoteTimeout);
                session.Notify();
                return;
            }
            session.OppRerollVoteActive = false;

            if (!accept)
            {
                _gw.SendChat(PcsrProtocol.EncodeVoteNo());
                session.StatusMessage = CsrLoc.T("status.reroll_declined");
                _gw.PushSystemChat(CsrLoc.T("chat.reroll.declined"));
                PcsrSfx.Play(PcsrSfxId.VoteReject);
                session.Notify();
                return;
            }

            _gw.SendChat(PcsrProtocol.EncodeVoteYes(session.ProposedSeed, session.ProposedLevelIndex, session.ProposedRoute));
            ExecuteAgreedReroll(session);
        }

        // 双方同意: 本局作废, 3 秒后回主菜单重开
        public void ExecuteAgreedReroll(MatchSession session)
        {
            if (session.RerollRematchArmed) return;

            session.MyRerollVoteActive = false;
            session.OppRerollVoteActive = false;
            session.RerollRematchArmed = true;
            session.RerollRematchLeaveAt = Time.realtimeSinceStartup + MatchSession.RematchLeaveDelaySeconds;

            session.StatusMessage = CsrLoc.T("status.reroll_passed");
            PcsrLog.LogInfo("[PeakCSR] 双方同意换图: 本局作废, "
                + MatchSession.RematchLeaveDelaySeconds + "s 后回主菜单重开。");
            _gw.PushSystemChat(CsrLoc.T("chat.reroll.accepted"));
            PcsrSfx.Play(PcsrSfxId.VotePass);

            // 期望对手 = 当前对手; 回城后自动排队时据此校验
            _owner.ArmRematchExpectation(session.OpponentSteamId, session.Format, session.Ascent, session.IsRatedMatch);
            // 换图窗口内继续锁住流程, 覆盖回城与重排
            _owner.LockRerollFlow(MatchSession.RematchExpectWindowSeconds);

            // 作废结算: 幂等, 已出结论时内部直接返回
            _owner.Settlement.ConcludeVoid(session, CsrLoc.T("status.void_reroll_rematch"));
            session.Notify();
        }
    }
}
