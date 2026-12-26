using UnityEngine;

namespace PeakCSR
{
    // 开赛倒计时 / 看门狗 / 队列状态文案
    // 负责: 5 秒开赛倒计时、开赛重试看门狗、LoadingLevel 看门狗、排队状态文案刷新
    public sealed class MatchStartFlow
    {
        private readonly MatchCoordinator _owner;

        public MatchStartFlow(MatchCoordinator owner)
        {
            _owner = owner;
        }

        // ===== 开赛 5 秒倒计时 (纯提示) =====
        public void BeginStartCountdown(MatchSession s)
        {
            if (s.StartCountdownUntil > 0f) return;
            // 版本或模组不一致: 不进倒计时, 否则会被开赛看门狗当成"开赛失败"反复重试
            if (!string.IsNullOrEmpty(s.BlockReason)) return;
            // 瞬态网络错误后的退避窗口内不重新发起
            if (s.NextLobbyRetryAt > 0f && Time.realtimeSinceStartup < s.NextLobbyRetryAt) return;
            s.StartCountdownUntil = Time.realtimeSinceStartup + MatchSession.StartCountdownSeconds;
            PcsrLog.LogInfo("[PeakCSR] 双方就绪，开始 " + MatchSession.StartCountdownSeconds + " 秒开赛倒计时。");
            _owner.Gateway.PushSystemChat(CsrLoc.T("chat.start_countdown", Mathf.RoundToInt(MatchSession.StartCountdownSeconds)));
            // 5 秒载图倒计时开始的瞬间, 本函数有幂等闸门, 每局只进一次
            PcsrSfx.Play(PcsrSfxId.MatchReady);
            _owner.NotifyStateChanged();
        }

        public void TickStartCountdown(MatchSession s)
        {
            if (s.StartCountdownUntil < 0f) return;

            // 对手掉了/换了人: 倒计时作废, 等新的握手完成再重来
            if (!s.OpponentVerified || string.IsNullOrEmpty(s.OpponentSteamId))
            {
                s.StartCountdownUntil = -1f;
                s.HostStartRequested = false;
                s.LastCountdownShown = -1f;
                return;
            }

            float remain = s.StartCountdownUntil - Time.realtimeSinceStartup;
            if (remain > 0f)
            {
                int seconds = Mathf.CeilToInt(remain);
                s.StatusMessage = CsrLoc.T("status.start_countdown", seconds, s.OpponentName);
                // 秒数变化才重绘面板, 否则每帧 NotifyStateChanged 会拖垮 UI
                if (Mathf.Abs(s.LastCountdownShown - seconds) > 0.01f)
                {
                    s.LastCountdownShown = seconds;
                    _owner.NotifyStateChanged();
                }
                return;
            }

            // 倒计时归零: 房主发起开赛
            s.StartCountdownUntil = -1f;

            // 版本/模组闸门拦截: 不发起开赛, 也不进看门狗
            if (!string.IsNullOrEmpty(s.BlockReason))
            {
                s.StatusMessage = s.BlockReason;
                _owner.NotifyStateChanged();
                return;
            }

            // 记录这次开赛请求的时刻, 由 TickStartWatchdog 判断它到底有没有生效
            s.StartAttemptAt = Time.realtimeSinceStartup;
            if (_owner.Gateway.IsHost && PcsrLiveRaceGate.CountActiveRunners(_owner.Gateway.CurrentRace) >= 2)
            {
                s.StatusMessage = CsrLoc.T("status.verified_starting", s.OpponentElo);
                PcsrLog.LogInfo("[PeakCSR] 倒计时结束，房主发起同步开赛。");
                _owner.Gateway.StartRace(err => _owner.Matchmaker.OnLobbyError(s, err));
            }
            else if (_owner.Gateway.ServiceAvailable && _owner.Gateway.IsHost == false)
            {
                // 非房主无法自己开赛, 明确告知"是版本问题导致房主不开"
                s.StatusMessage = string.IsNullOrEmpty(s.BlockReason)
                    ? CsrLoc.T("status.waiting_host_start")
                    : s.BlockReason;
                PcsrLog.LogInfo("[PeakCSR] 倒计时结束，等待房主开赛。");
            }
            _owner.NotifyStateChanged();
        }

        // ===== 开赛看门狗 =====
        //
        // 倒计时归零后如果迟迟没进图, 说明这次开赛请求没生效
        // 返回 true 表示已经放弃本房间并离开 (调用方不要再继续处理这个会话)
        public bool TickStartWatchdog(MatchSession s)
        {
            if (s == null) return false;
            if (s.State != CsMatchState.WaitingOpponent) return false;
            // 版本或模组不一致是确定性的阻塞, 不是"开赛请求丢失", 看门狗不许介入重试
            if (!string.IsNullOrEmpty(s.BlockReason)) return false;
            if (!s.HostStartRequested) return false;
            if (s.StartCountdownUntil > 0f) return false;
            if (s.StartAttemptAt < 0f) return false;
            if (Time.realtimeSinceStartup - s.StartAttemptAt < MatchSession.StartRetryGraceSeconds) return false;

            // 对手已经不在了: 由 ResetOpponentInfo / 掉线流程接管, 这里不抢判
            if (!s.OpponentVerified || string.IsNullOrEmpty(s.OpponentSteamId)) return false;

            s.StartAttempts++;
            s.StartAttemptAt = -1f;

            if (s.StartAttempts >= MatchSession.MaxStartAttempts)
            {
                PcsrLog.LogWarning("[PeakCSR] 开赛连续 " + s.StartAttempts
                    + " 次未生效，放弃本房间并返回匹配队列。");
                s.StatusMessage = CsrLoc.T("status.start_failed");
                _owner.NotifyStateChanged();
                _owner.LeaveMatch();
                return true;
            }

            PcsrLog.LogWarning("[PeakCSR] 开赛请求未生效 (" + s.StartAttempts + "/"
                + MatchSession.MaxStartAttempts + ")，重新握手并重试开赛。");
            s.StatusMessage = CsrLoc.T("status.start_retrying", s.StartAttempts, MatchSession.MaxStartAttempts);
            // 复位闸门让 TickActiveSession 重新起倒计时; 房主会再发一次 StartRace, 加入方重新等 running 快照
            s.HostStartRequested = false;
            s.StartCountdownUntil = -1f;
            s.LastCountdownShown = -1f;
            // 立刻补发握手, 顺便确认对手心跳还在
            s.NextHandshakeSendTime = 0f;
            // 重试同样要清掉可能残留的退避截止时刻, 否则 BeginStartCountdown 会被挡住
            if (s.NextLobbyRetryAt > 0f && s.NextLobbyRetryAt > Time.realtimeSinceStartup)
            {
                s.NextLobbyRetryAt = 0f;
            }
            s.Notify();
            return false;
        }

        // ===== LoadingLevel 看门狗 =====
        public void TickLoadingWatchdog(MatchSession s)
        {
            if (s.State != CsMatchState.LoadingLevel) return;

            if (s.LoadingSince < 0f) s.LoadingSince = Time.realtimeSinceStartup;

            // 已经进入地图场景就不算加载超时。
            if (s.EnteredMatchSceneOnce)
            {
                s.LoadingSince = -1f;
                return;
            }

            if (Time.realtimeSinceStartup - s.LoadingSince > MatchSession.LoadingWatchdogSeconds)
            {
                s.LoadingSince = -1f;
                s.StatusMessage = CsrLoc.T("status.loading_stuck", Mathf.RoundToInt(MatchSession.LoadingWatchdogSeconds));
                PcsrLog.LogWarning("[PeakCSR] 加载超时 " + MatchSession.LoadingWatchdogSeconds
                    + "s 仍未进入对局场景，本局无法续接。");
                _owner.NotifyStateChanged();
                _owner.Settlement.ConcludeVoid(s, CsrLoc.T("status.void_left_map"), "loading_timeout");
            }
        }

        // 排队状态文案实时刷新已匹配时长 (倒计时中不覆盖)
        public void RefreshQueueStatusText(MatchSession s)
        {
            // 建房/邀请码加入等请求在途时保留操作进行中的文案, 不被排队计时文案刷掉
            if (s.RoomOpInFlight) return;
            // 版本/模组阻断是必须让玩家看到的原因, 不能被"房间等待对手"刷掉
            if (!string.IsNullOrEmpty(s.BlockReason))
            {
                s.StatusMessage = s.BlockReason;
                return;
            }
            if (s.State == CsMatchState.SearchingLobby)
            {
                s.StatusMessage = CsrLoc.T("status.searching",
                    MatchCoordinator.GetFormatDisplayWithPlaystyle(s.PendingFormat, s.PendingAscent, s.PendingPlaystyle),
                    CsrFormat.FormatElapsed(s.QueueElapsedSeconds));
            }
            else if (s.State == CsMatchState.WaitingOpponent)
            {
                s.StatusMessage = CsrLoc.T("status.waiting_opp", s.InviteCode, CsrFormat.FormatElapsed(s.QueueElapsedSeconds));
            }
        }
    }
}
