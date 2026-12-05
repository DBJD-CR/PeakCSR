using UnityEngine;

namespace PeakCSR
{
    // 换图四段握手与新房迁移
    //
    //   1) 发起方 VOTE_REQ
    //   2) 回应方 VOTE_YES / VOTE_NO
    //   3) 回应方 REROLL_READY  <- 房主收到它才建房
    //   4) 房主 REROLL_ROOM     <- 重发窗口内持续重发, 确保落进旧 socket
    public sealed class RerollVoteManager
    {
        private readonly IRankedPeakGateway _gw;
        private readonly MatchCoordinator _owner;

        public RerollVoteManager(IRankedPeakGateway gw, MatchCoordinator owner)
        {
            _gw = gw;
            _owner = owner;
        }

        // 投票超时 + 迁移窗口推进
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
            }

            // 切房闸门: 重发窗口跑完之后才允许真正切到新房的实时通道
            RerollRoomSwitchGate.Tick();

            TickRoomResend(session);

            // 房主侧: 等对手就绪确认, 超时就自己往下走
            // 截止时刻先清掉再建房
            if (session.RerollHostWaitUntil > 0f
                && (session.RerollPeerReadyAt > 0f || Time.realtimeSinceStartup >= session.RerollHostWaitUntil))
            {
                bool peerReady = session.RerollPeerReadyAt > 0f;
                session.RerollHostWaitUntil = -1f;
                PcsrLog.LogInfo(peerReady
                    ? "[PeakCSR] 已收到对手换图就绪确认，开始创建新房间。"
                    : "[PeakCSR] 未收到对手就绪确认（旧客户端或丢包），按超时继续创建新房间。");
                BuildNewRoom(session);
            }

            // 等待新房的超时 (只在真的处在迁移窗口内才生效)
            if (session.SwitchingRerollRoom
                && !_gw.IsHost
                && session.PendingRerollJoinDeadline > 0f
                && Time.realtimeSinceStartup > session.PendingRerollJoinDeadline)
            {
                AbortMigration(session, "等待房主新房号超时");
            }

            // 迁移窗口耗尽仍未落地: 也别再干等, 直接把迁移标记收回
            if (session.SwitchingRerollRoom
                && string.IsNullOrEmpty(session.PendingRerollRoomCode)
                && session.RerollMigratingUntil > 0f
                && Time.realtimeSinceStartup > session.RerollMigratingUntil)
            {
                AbortMigration(session, "换图迁移窗口耗尽");
            }
        }

        // 新房号重发: 旧 socket 随时可能被 RANKED 掐断, 靠连续重发抢到达率
        private void TickRoomResend(MatchSession session)
        {
            if (string.IsNullOrEmpty(session.PendingRerollRoomCode)) return;
            if (session.RerollRoomResendUntil <= 0f) return;
            if (Time.realtimeSinceStartup >= session.RerollRoomResendUntil)
            {
                // 窗口结束: 收尾并把连接交还给闸门
                PcsrLog.LogInfo("[PeakCSR] 换图新房号重发结束, 共发出 " + session.RerollRoomResendCount + " 次。");
                FinishResend(session);
                return;
            }
            if (Time.realtimeSinceStartup < session.RerollRoomResendAt) return;
            if (session.RerollRoomResendCount >= MatchSession.RerollRoomMaxResends)
            {
                FinishResend(session);
                return;
            }

            session.RerollRoomResendAt = Time.realtimeSinceStartup + MatchSession.RerollRoomResendIntervalSeconds;
            session.RerollRoomResendCount++;
            SendRoomCode(session, session.PendingRerollRoomCode);
        }

        private void FinishResend(MatchSession session)
        {
            string code = session.PendingRerollRoomCode;
            session.PendingRerollRoomCode = "";
            session.RerollRoomResendAt = -1f;
            session.RerollRoomResendUntil = -1f;

            if (_gw.IsHost)
            {
                // 先解除迁移闸门再放行切房
                session.SwitchingRerollRoom = false;
                session.RerollMigratingUntil = -1f;

                // 新房此刻是 lobby 空房, 状态机退回"等人"
                session.State = CsMatchState.WaitingOpponent;
                session.MatchStartTime = -1f;
                session.StartAnnounced = false;
                session.HostStartRequested = false;
                session.ResetOpponentInfo();
                session.StatusMessage = CsrLoc.T("status.reroll_waiting_room");

                RerollRoomSwitchGate.Release("新房号已送达");
                PcsrLog.LogInfo("[PeakCSR] 房主侧换图完成，等待对手进入新房 [" + code + "]。");
                session.Notify();
                return;
            }

            // 交还连接: 让实时通道切到新房
            RerollRoomSwitchGate.Release("新房号已送达");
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

            _gw.SendChat(PcsrProtocol.EncodeVoteReq(session.ProposedSeed, session.ProposedLevelIndex, session.ProposedRoute));
            PcsrLog.LogInfo("[PeakCSR] 已发起 30s 换图投票，目标新地图: #" + MapRevealGate.Mask(session.ProposedLevelIndex.ToString()));
            PcsrSfx.Play(PcsrSfxId.VoteStart);

            _gw.PushSystemChat(CsrLoc.T("chat.reroll.req_sent",
                MapRevealGate.Mask(session.ProposedLevelIndex.ToString()),
                MapRevealGate.Mask(_gw.GetBiomeLabel(session.ProposedLevelIndex))));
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
            ExecuteAgreedReroll(session, session.ProposedSeed, session.ProposedLevelIndex, session.ProposedRoute);
        }

        // 双方同意后进入迁移; 房主在这里只做准备, 真正建房推迟到收到 READY
        public void ExecuteAgreedReroll(MatchSession session, int newSeed, int newLevelIndex, int newRoute)
        {
            RankedPeak.Services.RaceInfo current = _gw.CurrentRace;
            if (_gw.ServiceAvailable == false || current == null)
            {
                PcsrLog.LogWarning("[PeakCSR] 换图不可用 (服务或房间缺失)，保持当前对局不变。");
                session.MyRerollVoteActive = false;
                session.OppRerollVoteActive = false;
                session.StatusMessage = CsrLoc.T("status.reroll_failed_requeue");
                session.Notify();
                return;
            }

            // 迁移开始: 时间戳硬闸门, 期间心跳判定与结算一律让路
            session.BeginRerollMigration();
            session.PendingRerollSeed = newSeed;
            session.PendingRerollLevel = newLevelIndex;
            session.PendingRerollRoute = newRoute;

            if (current.Status == "lobby")
            {
                // 还在大厅: 不换房, 直接改配置, 立刻解除迁移
                session.RerollMigratingUntil = -1f;
                session.SwitchingRerollRoom = false;
                session.Seed = newSeed;
                session.LevelIndex = newLevelIndex;
                session.Route = newRoute;
                session.ResetForNewRace();

                string lobbyBiome = _gw.GetBiomeLabel(newLevelIndex);
                session.StatusMessage = CsrLoc.T("status.reroll_passed",
                    MapRevealGate.Mask(newLevelIndex.ToString()), MapRevealGate.Mask(lobbyBiome));
                PcsrLog.LogInfo("[PeakCSR] 双方同意换图 (大厅直接改配置)！新地图: #" + MapRevealGate.Mask(newLevelIndex.ToString())
                    + " (" + MapRevealGate.Mask(lobbyBiome) + "), 新种子: " + MapRevealGate.Mask(newSeed.ToString()));
                _gw.PushSystemChat(CsrLoc.T("chat.reroll.accepted",
                    MapRevealGate.Mask(newLevelIndex.ToString()), MapRevealGate.Mask(lobbyBiome)));
                PcsrSfx.Play(PcsrSfxId.VotePass);
                if (_gw.IsHost)
                {
                    _gw.UpdateRaceConfig(session.Seed, session.LevelIndex, session.Ascent, session.Route,
                        current.IsPublic, err => OnLobbyError(session, err));
                }
                session.Notify();
                return;
            }

            // 真正换图: 先把新一局的运行态清干净, 避免旧进度/旧分段串进新房
            session.ResetForNewRace();
            session.Splits.Clear();
            session.Seed = newSeed;
            session.LevelIndex = newLevelIndex;
            session.Route = newRoute;

            string biomeLabel = _gw.GetBiomeLabel(session.LevelIndex);
            session.StatusMessage = CsrLoc.T("status.reroll_passed",
                MapRevealGate.Mask(session.LevelIndex.ToString()), MapRevealGate.Mask(biomeLabel));
            PcsrLog.LogInfo("[PeakCSR] 双方同意换图！新地图: #" + MapRevealGate.Mask(session.LevelIndex.ToString())
                + " (" + MapRevealGate.Mask(biomeLabel) + "), 新种子: " + MapRevealGate.Mask(session.Seed.ToString()));
            _gw.PushSystemChat(CsrLoc.T("chat.reroll.accepted",
                MapRevealGate.Mask(session.LevelIndex.ToString()), MapRevealGate.Mask(biomeLabel)));
            PcsrSfx.Play(PcsrSfxId.VotePass);

            if (_gw.IsHost)
            {
                // 房主: 等对手的 REROLL_READY, 拿到(或超时)再建房
                session.RerollPeerReadyAt = -1f;
                session.RerollHostWaitUntil = Time.realtimeSinceStartup + MatchSession.RerollReadyWaitSeconds;
                session.StatusMessage = CsrLoc.T("status.reroll_waiting_room");
                PcsrLog.LogInfo("[PeakCSR] 等待对手换图就绪确认 (最长 " + MatchSession.RerollReadyWaitSeconds + "s)。");
            }
            else
            {
                // 加入方: 立刻发就绪确认, 然后留在旧房等新房号
                _gw.SendChat(PcsrProtocol.EncodeRerollReady());
                session.PendingRerollJoinDeadline = Time.realtimeSinceStartup + MatchSession.RerollMigrationSeconds;
                session.StatusMessage = CsrLoc.T("status.reroll_waiting_room");
                PcsrLog.LogInfo("[PeakCSR] 已发送换图就绪确认，等待房主创建新房间。");
            }
            session.Notify();
        }

        // 房主收到对手就绪确认
        public void HandlePeerReady(MatchSession session)
        {
            if (session == null) return;
            if (!_gw.IsHost) return;
            // 重发包不重复起算
            if (session.RerollPeerReadyAt > 0f) return;
            session.RerollPeerReadyAt = Time.realtimeSinceStartup;
            PcsrLog.LogInfo("[PeakCSR] 对手换图就绪确认已到达。");
            session.Notify();
        }

        // 房主真正建房
        private void BuildNewRoom(MatchSession session)
        {
            if (!IsCurrent(session)) return;
            if (!_gw.IsHost) return;

            if (_gw.TimerState == RankedPeak.Timer.TimerState.Running)
            {
                try { RankedPeak.Timer.RaceTimer.Instance.AbortRun(); } catch { }
            }

            PcsrLog.LogInfo("[PeakCSR] 正在创建换图新房间: #" + MapRevealGate.Mask(session.LevelIndex.ToString())
                + ", 种子 " + MapRevealGate.Mask(session.Seed.ToString()));
            _gw.CreateRace(session.Seed, session.LevelIndex, session.Ascent, session.Route, false,
                newRace =>
                {
                    if (!IsCurrent(session)) return;
                    if (newRace == null)
                    {
                        AbortMigration(session, "换图新建房间失败");
                        return;
                    }
                    // 现在才把新房号告诉对手, 并且要在窗口内连续重发
                    StartRoomResend(session, newRace.InviteCode);
                    _owner.OnRaceJoined(session, newRace);
                },
                err =>
                {
                    if (!IsCurrent(session)) return;
                    AbortMigration(session, string.IsNullOrEmpty(err) ? "换图新建房间失败" : err);
                });
        }

        // 新房号重发窗口 (闸门会在同一时长后放行切房)
        public void StartRoomResend(MatchSession session, string newCode)
        {
            if (string.IsNullOrEmpty(newCode)) return;
            session.PendingRerollRoomCode = newCode;
            session.RerollRoomResendCount = 0;
            session.RerollRoomResendAt = Time.realtimeSinceStartup;
            session.RerollRoomResendUntil = Time.realtimeSinceStartup + MatchSession.RerollRoomResendWindowSeconds;
            PcsrLog.LogInfo("[PeakCSR] 已向对手广播换图新房间号 [" + newCode + "]，将在 "
                + MatchSession.RerollRoomResendWindowSeconds + "s 内重发最多 "
                + MatchSession.RerollRoomMaxResends + " 次。");
        }

        // 单次发送: 返回值必须检查, 否则"没发出去"会被误当成"发了但对方没收到"
        private bool SendRoomCode(MatchSession session, string code)
        {
            bool ok = _gw.SendChat(PcsrProtocol.EncodeRerollRoom(code, session.Seed, session.LevelIndex, session.Route));
            if (!ok)
            {
                PcsrLog.LogWarning("[PeakCSR] 新房号第 " + session.RerollRoomResendCount
                    + " 次发送未交给实时连接 (socket 正在重建)，稍后重试。");
            }
            else
            {
                PcsrLog.LogInfo("[PeakCSR] 新房号第 " + session.RerollRoomResendCount + " 次已发出。");
            }
            return ok;
        }

        // 兼容旧入口: 单次广播
        public void BroadcastRerollRoom(MatchSession session, string newCode)
        {
            StartRoomResend(session, newCode);
        }

        // 加入方收到房主的新房号后, 主动加入
        public void JoinRerollRoom(MatchSession session, string newCode, int seed, int levelIndex, int route)
        {
            if (!IsCurrent(session)) return;
            session.PendingRerollJoinCode = newCode;
            session.PendingRerollSeed = seed;
            session.PendingRerollLevel = levelIndex;
            session.PendingRerollRoute = route;
            // 收到新房号就不能再等满整个迁移窗口, 给一段更短的加入时限
            session.PendingRerollJoinDeadline = Time.realtimeSinceStartup
                + Mathf.Min(MatchSession.RerollMigrationSeconds, 6f);

            session.SwitchingRerollRoom = true;
            if (_gw.ServiceAvailable == false)
            {
                PcsrLog.LogWarning("[PeakCSR] 换房请求时服务不可用，等待自动重试。");
                session.StatusMessage = CsrLoc.T("status.reroll_waiting_room");
                session.Notify();
                return;
            }

            if (!string.Equals(session.InviteCode, newCode, System.StringComparison.OrdinalIgnoreCase))
            {
                // 先退出旧房, 再进新房, 避免两个房间互相覆盖状态
                _gw.LeaveRace();
            }

            session.StatusMessage = CsrLoc.T("status.reroll_joining_room", newCode);
            PcsrLog.LogInfo("[PeakCSR] 收到换图新房号 [" + newCode + "]，正在加入...");
            _gw.JoinRace(newCode, newRace =>
            {
                if (!IsCurrent(session)) return;
                session.PendingRerollJoinCode = "";
                session.PendingRerollJoinDeadline = -1f;
                session.RerollJoinAttempts = 0;
                session.StrictRulesetJoin = false;
                if (newRace != null)
                {
                    session.Splits.Clear();
                    _owner.OnRaceJoined(session, newRace);
                    // 只有真正进了新房才解除迁移期拦截
                    session.SwitchingRerollRoom = false;
                    session.RerollMigratingUntil = -1f;
                    session.RerollPeerReadyAt = -1f;
                    PcsrLog.LogInfo("[PeakCSR] 换图新房间已加入，迁移完成。");
                }
                session.Notify();
            }, err =>
            {
                if (!IsCurrent(session)) return;
                session.RerollJoinAttempts++;
                PcsrLog.LogWarning("[PeakCSR] 加入换图新房间失败 (第 " + session.RerollJoinAttempts + " 次): " + err);
                session.StatusMessage = CsrLoc.T("status.reroll_retrying", session.RerollJoinAttempts);
                session.Notify();
                RetryRerollJoin(session);
            });
            session.Notify();
        }

        private const int MaxRerollJoinAttempts = 3;

        private void RetryRerollJoin(MatchSession session)
        {
            if (session.RerollJoinAttempts >= MaxRerollJoinAttempts
                || Time.realtimeSinceStartup > session.PendingRerollJoinDeadline)
            {
                AbortMigration(session, "加入换图新房间连续失败");
                return;
            }
            PcsrLog.LogInfo("[PeakCSR] 重试加入换图新房间 [" + session.PendingRerollJoinCode + "] (第 "
                + (session.RerollJoinAttempts + 1) + " 次)。");
            JoinRerollRoom(session, session.PendingRerollJoinCode,
                session.PendingRerollSeed, session.PendingRerollLevel, session.PendingRerollRoute);
        }

        // 放弃换图: 若本机还没退旧房, 原局可以直接继续; 已经退房就只能回搜索队列
        private void AbortMigration(MatchSession session, string reason)
        {
            // 只有当前房间仍是换图前那个旧房, 才算"旧对局还在, 可以继续"
            RankedPeak.Services.RaceInfo current = _gw.CurrentRace;
            bool stillInOldRoom = current != null
                && !string.IsNullOrEmpty(session.RerollBackupRoom)
                && string.Equals(current.InviteCode, session.RerollBackupRoom, System.StringComparison.OrdinalIgnoreCase);

            session.PendingRerollJoinCode = "";
            session.PendingRerollJoinDeadline = -1f;
            session.RerollJoinAttempts = 0;
            session.PendingRerollRoomCode = "";
            session.RerollRoomResendAt = -1f;
            session.RerollRoomResendUntil = -1f;
            session.RerollHostWaitUntil = -1f;
            session.RerollPeerReadyAt = -1f;
            session.RerollMigratingUntil = -1f;
            session.SwitchingRerollRoom = false;
            RerollRoomSwitchGate.Clear();

            if (stillInOldRoom)
            {
                // 旧房还在不等于对局还在
                session.RollbackRerollMap();
                if (IsOpponentStillInRoom(session, current))
                {
                    PcsrLog.LogWarning("[PeakCSR] 换图未完成 (" + reason + ")，对手仍在旧房间，继续原对局。");
                    session.StatusMessage = CsrLoc.T("status.reroll_failed_keep_race");
                    _gw.PushSystemChat(CsrLoc.T("chat.reroll.failed_keep"));
                    session.Notify();
                    return;
                }

                // 对手已不在旧房: 本局无法继续, 交给观察窗按掉线处理, 不给任何一方白拿分
                PcsrLog.LogWarning("[PeakCSR] 换图未完成 (" + reason + ")，且对手已不在旧房间，本局进入观察窗。");
                _owner.Guardian.BeginDisconnectObservation(session,
                    "reroll aborted, opponent left old room");
                session.StatusMessage = CsrLoc.T("status.reconnecting",
                    Mathf.CeilToInt(MatchSession.DisconnectObserveSeconds));
                session.Notify();
                return;
            }

            PcsrLog.LogWarning("[PeakCSR] 换图未完成 (" + reason + ")，已离开旧房间，回到搜索队列。");
            session.State = CsMatchState.SearchingLobby;
            session.NextLobbyPollTime = 0f;
            session.StatusMessage = CsrLoc.T("status.reroll_failed_requeue");
            session.Notify();
        }

        // 对手是否仍留在指定房间里 (回滚前必须确认, 否则会开出一局幽灵对局)
        private static bool IsOpponentStillInRoom(MatchSession session, RankedPeak.Services.RaceInfo race)
        {
            if (race == null || race.Participants == null) return false;
            if (string.IsNullOrEmpty(session.OpponentSteamId)) return false;
            for (int i = 0; i < race.Participants.Count; i++)
            {
                RankedPeak.Services.RaceParticipant p = race.Participants[i];
                if (p == null || p.Removed || p.IsSpectator) continue;
                if (string.Equals(p.SteamId, session.OpponentSteamId, System.StringComparison.Ordinal)) return true;
            }
            return false;
        }

        // 会话身份校验: 换房回调属于异步链, 玩家可能已经开了新会话
        private static bool IsCurrent(MatchSession session)
        {
            MatchCoordinator owner = MatchCoordinator.Instance;
            if (owner == null) return false;
            return ReferenceEquals(owner.CurrentSession, session);
        }

        private void OnLobbyError(MatchSession session, string err)
        {
            _owner.Matchmaker.OnLobbyError(session, err);
        }
    }
}
