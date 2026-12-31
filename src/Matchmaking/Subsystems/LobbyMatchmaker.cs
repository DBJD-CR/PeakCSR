using System;
using System.Collections.Generic;
using RankedPeak.Models;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 搜房、建房、双房自动合并迁移、队列情报独立心跳 (原 MatchController 对应逻辑收口)
    public sealed class LobbyMatchmaker
    {
        private readonly IRankedPeakGateway _gw;
        private readonly MatchCoordinator _owner;
        public readonly CsrQueueStats QueueStats = new CsrQueueStats();

        public LobbyMatchmaker(IRankedPeakGateway gw, MatchCoordinator owner)
        {
            _gw = gw;
            _owner = owner;
        }

        // ===== 在途请求看门狗 =====
        public void TickInFlightWatchdog()
        {
            MatchSession s = _owner.CurrentSession;
            if (s == null) return;
            float now = Time.realtimeSinceStartup;

            if (s.LobbyFetchInFlight && s.LobbyFetchStartedAt > 0f
                && now - s.LobbyFetchStartedAt > MatchSession.LobbyFetchTimeoutSeconds)
            {
                s.LobbyFetchInFlight = false;
                s.LobbyFetchStartedAt = -1f;
                PcsrLog.LogWarning("[PeakCSR] 大厅请求超时未回调，强制解锁并重试。");
                s.NextLobbyPollTime = now;
            }

            // 收敛大厅查询同样需要回调丢失兜底: 卡住会让会话永久停止收敛轮询
            if (s.ConvergeFetchInFlight && s.ConvergeFetchStartedAt > 0f
                && now - s.ConvergeFetchStartedAt > MatchSession.LobbyFetchTimeoutSeconds)
            {
                s.ConvergeFetchInFlight = false;
                s.ConvergeFetchStartedAt = -1f;
                s.NextConvergePollTime = now;
                PcsrLog.LogWarning("[PeakCSR] 收敛大厅查询超时未回调，强制解锁并重试。");
            }

            if (s.RoomOpInFlight && s.RoomOpStartedAt > 0f
                && now - s.RoomOpStartedAt > MatchSession.RoomOpTimeoutSeconds)
            {
                string timedOutKind = s.LastLobbyOpKind;
                s.RoomOpInFlight = false;
                s.RoomOpStartedAt = -1f;
                s.TransitionInFlight = false;
                // 递增代际: 在飞的请求稍后即使成功也视为迟到结果并丢弃
                s.RoomOpGeneration++;
                PcsrLog.LogWarning("[PeakCSR] 房间操作超时未回调，强制解锁并作废该请求 (状态 " + s.State + ")。");

                // 邀请码加入在超时后绝不能留在 WaitingOpponent 触发收敛搬房或大厅搜索, 直接回 Idle 并退掉可能迟到的入房
                if (timedOutKind == "join_invite")
                {
                    s.StatusMessage = CsrLoc.T("status.error", CsrLoc.T("error.timeout"));
                    _owner.TearDownSession("invite_join_timeout");
                    try
                    {
                        if (_gw.InRace || _gw.RaceIsOver) _gw.LeaveRace();
                    }
                    catch (Exception ex)
                    {
                        PcsrLog.LogWarning("[PeakCSR] 邀请码超时退房异常: " + ex.Message);
                    }
                    s.Notify();
                    return;
                }

                if (s.State == CsMatchState.SearchingLobby) s.NextLobbyPollTime = now;
            }
        }

        // 发起房间操作: 自增代际并记录操作类型 (失败文案要能说清是加入还是建房)
        private int BeginRoomOp(MatchSession session, string kind)
        {
            session.RoomOpGeneration++;
            session.LastLobbyOpKind = kind;
            session.RoomOpInFlight = true;
            session.RoomOpStartedAt = Time.realtimeSinceStartup;
            return session.RoomOpGeneration;
        }

        // 迟到结果: 主动清掉它在服务端留下的房间, 绝不让它污染 CurrentRace
        private void DiscardLateRoomOp(MatchSession session, RaceInfo race, string kind)
        {
            PcsrLog.LogWarning("[PeakCSR] 收到已作废的房间操作结果 (" + kind + ")，丢弃并清理房间 ["
                + (race != null ? race.InviteCode : "?") + "]。");
            if (ReferenceEquals(session, _owner.CurrentSession))
            {
                session.SuppressRaceClosedTeardown = true;
            }
            try
            {
                if (_gw.InRace || _gw.RaceIsOver) _gw.LeaveRace();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 清理迟到房间失败 (可忽略): " + ex.Message);
            }
            finally
            {
                if (ReferenceEquals(session, _owner.CurrentSession))
                {
                    session.SuppressRaceClosedTeardown = false;
                    session.RoomOpInFlight = false;
                    session.RoomOpStartedAt = -1f;
                    if (session.State == CsMatchState.SearchingLobby)
                    {
                        session.NextLobbyPollTime = Time.realtimeSinceStartup;
                    }
                }
            }
        }

        // ===== 邀请码直连加入 =====
        public void JoinInviteCode(MatchSession session, string cleanCode)
        {
            if (!IsStillCurrent(session)) return;

            // 邀请码直连绝不能停留在 SearchingLobby 且 RoomOpInFlight=false:
            // 否则下一帧 TickQueuePoll 会在 join 请求还在飞时搜大厅, 搜不到就自动建公开房
            session.State = CsMatchState.WaitingOpponent;
            // 邀请码直连默认保守视作邀请房; 进房后若 RaceInfo 明确标明公开则由 RegisterRoomEntry 校准
            session.IsPrivateLobby = true;
            session.StatusMessage = CsrLoc.T("status.joining_code", cleanCode);

            int gen = BeginRoomOp(session, "join_invite");
            session.Notify();

            _gw.JoinRace(cleanCode, race =>
            {
                if (!IsStillCurrent(session) || gen != session.RoomOpGeneration)
                {
                    // 玩家已取消/另起会话: 迟到的 join 成功不能把人留在新房间里
                    PcsrLog.LogWarning("[PeakCSR] 邀请码加入结果迟到 (房间 "
                        + (race != null ? race.InviteCode : "?") + ")，退出并忽略。");
                    try
                    {
                        if (_gw.InRace || _gw.RaceIsOver) _gw.LeaveRace();
                    }
                    catch (Exception ex)
                    {
                        PcsrLog.LogWarning("[PeakCSR] 清理迟到的邀请码入房失败: " + ex.Message);
                    }
                    return;
                }

                session.RoomOpInFlight = false;
                session.RoomOpStartedAt = -1f;
                if (race == null)
                {
                    session.StatusMessage = CsrLoc.T("status.error", CsrLoc.T("error.join_failed"));
                    _owner.TearDownSession("invite_join_empty");
                    session.Notify();
                    return;
                }
                _owner.OnRaceJoined(session, race);
            }, err =>
            {
                if (!IsStillCurrent(session) || gen != session.RoomOpGeneration) return;
                session.RoomOpInFlight = false;
                session.RoomOpStartedAt = -1f;
                // 邀请码加入失败统一干净拆会话回到 Idle 提示, 不进入排队重试或搜房分支
                session.StatusMessage = CsrLoc.T("status.error", err);
                PcsrLog.LogWarning("[PeakCSR] 邀请码加入房间 [" + cleanCode + "] 失败: " + err);
                _owner.TearDownSession("invite_join_failed");
                session.Notify();
            });
        }

        // ===== 排队主轮询 (SearchingLobby 阶段) =====
        public void TickQueuePoll(MatchSession session)
        {
            if (session.LobbyFetchInFlight) return;
            if (session.RoomOpInFlight) return;
            if (Time.realtimeSinceStartup < session.NextLobbyPollTime) return;
            if (_gw.ServiceAvailable == false) return;

            session.LobbyFetchInFlight = true;
            session.LobbyFetchStartedAt = Time.realtimeSinceStartup;
            session.NextLobbyPollTime = Time.realtimeSinceStartup + VpsTrafficGuard.LobbyPollSeconds(MatchSession.LobbyPollIntervalSeconds);
            _gw.FetchLobbies((entries, total) =>
            {
                session.LobbyFetchInFlight = false;
                session.LobbyFetchStartedAt = -1f;
                OnQueueLobbies(session, entries);
            }, err =>
            {
                session.LobbyFetchInFlight = false;
                session.LobbyFetchStartedAt = -1f;
                OnQueueError(session, err);
            });
        }

        private void OnQueueLobbies(MatchSession session, List<RaceLobbyEntry> entries)
        {
            session.LobbyFetchInFlight = false;

            // 已取消/已被替换的搜索: 这个回调既不能发起 join, 也不能拆会话
            if (!IsStillCurrent(session)) return;
            if (session.State != CsMatchState.SearchingLobby) return;

            bool sawIncompatibleCsrLobby = false;

            if (entries != null)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    RaceLobbyEntry item = entries[i];
                    if (item == null) continue;

                    // 路线号能直接反查群系, 日志窗口对玩家开放, 结算前同样打码
                    PcsrLog.LogInfo("[PeakCSR] 大厅候选 [" + item.InviteCode + "] 状态=" + item.Status
                        + " 玩家=" + item.Players + "/" + item.MaxPlayers
                        + " 天阶=" + item.Ascent
                        + " autoEnd=" + item.AutoEndMs + " 版本=" + item.GameVersion
                        + " 复活=" + item.ReviveDead + " 幽灵=" + item.GhostsVisible
                        + " 盲种=" + item.SecretSeed + " 兼容=" + item.Compatible);

                    if (!item.Compatible)
                    {
                        // 只有"本来可以加入"的房间 (lobby 且有空位) 才算环境不匹配
                        // 口径必须与 MatchesQueue/FindConvergeTarget 一致: 全部取排队意图值
                        if (RoomMagicCodec.IsCurrentCsrMagicMs(item.AutoEndMs)
                            && item.AutoEndMs == RoomMagicCodec.GetMagicAutoEndMs(
                                session.PendingFormat, session.PendingAscent,
                                session.IsRatedMatch, session.PendingPlaystyle)
                            && item.Status == "lobby"
                            && !item.IsFull)
                        {
                            sawIncompatibleCsrLobby = true;
                        }
                        continue;
                    }

                    if (!LobbyFilter.MatchesQueue(item, session.PendingFormat, session.PendingAscent,
                            session.LastOwnedRaceCode, session.IsRatedMatch, session.PendingPlaystyle)) continue;

                    // 加入前必须确认本机没有挂在别的 Race 上下文里
                    if (!EnsureNoForeignRaceContext(session, item.InviteCode)) return;

                    session.StatusMessage = CsrLoc.T("status.found_joining", item.InviteCode);
                    PcsrLog.LogInfo("[PeakCSR] 找到匹配的 PCSR 1v1 房间 [" + item.InviteCode + "]，正在加入...");
                    session.Notify();
                    int gen = BeginRoomOp(session, "join");
                    _gw.JoinRace(item.InviteCode, race =>
                    {
                        if (gen != session.RoomOpGeneration)
                        {
                            DiscardLateRoomOp(session, race, "join");
                            return;
                        }
                        session.RoomOpInFlight = false;
                        session.RoomOpStartedAt = -1f;
                        _owner.OnRaceJoined(session, race);
                    }, err =>
                    {
                        if (gen != session.RoomOpGeneration) return;
                        session.RoomOpInFlight = false;
                        session.RoomOpStartedAt = -1f;
                        OnLobbyError(session, err, "join");
                    });
                    return;
                }
            }

            if (sawIncompatibleCsrLobby)
            {
                session.StatusMessage = CsrLoc.T("status.env_mismatch",
                    _gw.GameVersion, _gw.MapSetHash);
                PcsrLog.LogWarning("[PeakCSR] 检测到同赛制 PCSR 房间但地图集不一致, 本机 mapSetHash="
                    + _gw.MapSetHash + ", gameVersion=" + _gw.GameVersion);
                session.Notify();
                session.NextLobbyPollTime = Time.realtimeSinceStartup + VpsTrafficGuard.LobbyPollSeconds(MatchSession.LobbyPollIntervalSeconds);
                return;
            }

            // 建房前最后一道闸: 本机若还挂在某个房间里, 先退掉再建
            EnsureNoForeignRaceContext(session, null);

            PcsrLog.LogInfo("[PeakCSR] 当前没有符合赛制的大厅，创建新的 PCSR 1v1 房间。");
            session.State = CsMatchState.SearchingLobby;
            CreateNew1v1Lobby(session, isPublicLobby: true);
        }

        private void OnQueueError(MatchSession session, string err)
        {
            if (!IsStillCurrent(session)) return;
            OnLobbyError(session, err, "lobby_poll");
        }

        // 加入/建房前的统一前置: 确保本机不在别人的 Race 上下文里
        private bool EnsureNoForeignRaceContext(MatchSession session, string targetInviteCode)
        {
            bool inRace;
            bool raceOver;
            try
            {
                inRace = _gw.InRace;
                raceOver = _gw.RaceIsOver;
            }
            catch
            {
                // 读不到状态时不阻断: 与其它容器状态判定的容错口径保持一致
                return true;
            }
            if (!inRace && !raceOver) return true;

            RankedPeak.Services.RaceInfo current = null;
            try { current = _gw.CurrentRace; } catch { }

            // 已经站在本次要加入的那个房间里: 正常流程, 不当作异常
            if (!string.IsNullOrEmpty(targetInviteCode) && current != null
                && string.Equals(current.InviteCode, targetInviteCode, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // 本机当前所在的房不是本版本 PCSR 房: 这就是"绕去原版实时竞速"的现场,
            // 必须整局丢弃, 连会话都不能留 —— 否则下一次加入会带着上一张图的场景继续跑
            bool foreign = current == null
                || !RoomMagicCodec.IsCurrentCsrMagicMs(current.AutoEndMs)
                || (!string.IsNullOrEmpty(targetInviteCode)
                    && !string.Equals(current.InviteCode, targetInviteCode, StringComparison.OrdinalIgnoreCase));

            if (foreign)
            {
                PcsrLog.LogWarning("[PeakCSR] 匹配前检测到本机仍挂在外部房间 ["
                    + (current != null ? current.InviteCode : "?")
                    + "]，autoEnd=" + (current != null ? current.AutoEndMs.ToString() : "?")
                    + "，先退出该房间再继续。");
            }
            else
            {
                PcsrLog.LogWarning("[PeakCSR] 建房前检测到本机仍停留在房间 ["
                    + session.InviteCode + "]，先退出该房间再新建。");
            }

            // 旧房号必须留底: 服务端可能还挂着它, 退回搜索时绝不能再捡回自己
            if (!string.IsNullOrEmpty(session.InviteCode))
            {
                session.LastOwnedRaceCode = session.InviteCode;
            }
            session.InviteCode = "";

            // 退房会同步触发 RaceUpdated(null)。那是预期内的关闭
            session.SuppressRaceClosedUntil =
                Time.realtimeSinceStartup + MatchSession.SuppressRaceClosedWindowSeconds;
            try
            {
                _gw.LeaveRace();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 退房失败: " + ex.Message);
            }

            // 外面那个房是别人的残局: 本机场景很可能还停在它的 Level_*,
            // 直接加入会让双方跑不同的图。回主菜单把场景彻底洗干净再重来
            if (foreign)
            {
                session.StatusMessage = CsrLoc.T("status.blocked_foreign_race");
                PcsrLog.LogWarning("[PeakCSR] 已发现本机停留在外部房间，本局不再继续加入，"
                    + "退回待机并清理场景。");
                _owner.TearDownSession("foreign_race_context");
                MatchTeardownService.EnsureInitialized();
                MatchTeardownService.ReturnToMainMenu(false);
                return false;
            }
            return true;
        }

        // 回调可能属于一个已经被取消/替换掉的搜索: 用会话身份与状态双重过滤
        private bool IsStillCurrent(MatchSession session)
        {
            return session != null && ReferenceEquals(session, _owner.CurrentSession);
        }

        // ===== 双方各建一房时的收敛 =====
        public void TickConvergePoll(MatchSession session)
        {
            if (session.ConvergeFetchInFlight) return;
            if (_gw.ServiceAvailable == false) return;
            // 房间已被服务端收尾时不要再收敛轮询
            if (_gw.RaceIsOver) return;

            // 已经握手成功/已有对手, 无需收敛
            if (session.OpponentVerified || !string.IsNullOrEmpty(session.OpponentSteamId)) return;
            // 房主若已进入倒计时就别再折腾
            if (session.StartCountdownUntil > 0f) return;

            // 房龄不足时不行动: 两人刚同时建房时互相迁移会反复抖动
            if (session.RoomEnteredAt > 0f && Time.realtimeSinceStartup - session.RoomEnteredAt < MatchSession.ConvergeMinRoomAgeSeconds) return;
            if (Time.realtimeSinceStartup < session.NextConvergePollTime) return;

            if (session.RoomOpInFlight) return;

            session.ConvergeFetchInFlight = true;
            session.ConvergeFetchStartedAt = Time.realtimeSinceStartup;
            session.NextConvergePollTime = Time.realtimeSinceStartup + MatchSession.ConvergePollIntervalSeconds;
            _gw.FetchLobbies((entries, total) =>
            {
                session.ConvergeFetchInFlight = false;
                session.ConvergeFetchStartedAt = -1f;
                try
                {
                    OnConvergeLobbies(session, entries);
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 收敛轮询处理异常: " + ex.Message);
                }
            }, err =>
            {
                session.ConvergeFetchInFlight = false;
                session.ConvergeFetchStartedAt = -1f;
                if (!IsStillCurrent(session)) return;
                session.SwitchingRerollRoom = false;
            });
        }

        private void OnConvergeLobbies(MatchSession session, List<RaceLobbyEntry> entries)
        {
            session.ConvergeFetchInFlight = false;
            session.ConvergeFetchStartedAt = -1f;

            if (!IsStillCurrent(session)) return;
            if (session.State != CsMatchState.WaitingOpponent) return;
            if (_gw.RaceIsOver) return;
            if (session.OpponentVerified || !string.IsNullOrEmpty(session.OpponentSteamId)) return;
            if (session.StartCountdownUntil > 0f) return;

            RaceLobbyEntry rival = LobbyFilter.FindConvergeTarget(entries, session.InviteCode,
                session.PendingFormat, session.PendingAscent, session.IsRatedMatch, session.PendingPlaystyle);
            if (rival == null) return;

            PcsrLog.LogInfo("[PeakCSR] 收敛: 放弃自建房 [" + session.InviteCode + "]，迁移到 [" + rival.InviteCode + "]。");
            _gw.PushSystemChat(CsrLoc.T("chat.converge", rival.InviteCode));
            session.StatusMessage = CsrLoc.T("status.converging", rival.InviteCode);

            session.SwitchingRerollRoom = true;   // 抑制旧房关闭时的空 race 回调
            BeginRoomOp(session, "converge");
            string target = rival.InviteCode;

            // 关键: 必须等退房真的落地后再 join
            JoinConvergeTarget(session, target, 0);
            session.Notify();
        }

        // 收敛迁移: 先确认离开旧房, 再进入目标房
        private void JoinConvergeTarget(MatchSession session, string target, int attempt)
        {
            try
            {
                _gw.LeaveRace();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 收敛退房异常 (继续尝试加入): " + ex.Message);
            }

            int gen = session.RoomOpGeneration;
            _gw.JoinRace(target, race =>
            {
                if (gen != session.RoomOpGeneration)
                {
                    DiscardLateRoomOp(session, race, "converge");
                    return;
                }
                session.RoomOpInFlight = false;
                session.RoomOpStartedAt = -1f;
                session.SwitchingRerollRoom = false;
                session.StrictRulesetJoin = false;
                if (race != null)
                {
                    session.Splits.Clear();
                    _owner.OnRaceJoined(session, race);
                    return;
                }
                FallBackToSearch(session, target, "收敛目标为空", attempt);
            }, err =>
            {
                if (gen != session.RoomOpGeneration) return;
                session.RoomOpInFlight = false;
                session.RoomOpStartedAt = -1f;
                session.SwitchingRerollRoom = false;
                FallBackToSearch(session, target, err, attempt);
            });
        }

        // 收敛失败: 旧房号留作排除项, 避免再把自己送回刚放弃的残局
        private void FallBackToSearch(MatchSession session, string target, string err, int attempt)
        {
            if (!IsStillCurrent(session)) return;
            PcsrLog.LogWarning("[PeakCSR] 收敛迁移失败 (第 " + (attempt + 1) + " 次): " + err);

            if (attempt < 2 && !string.IsNullOrEmpty(target))
            {
                // 重试两次: 退房/服务端状态同步常有短暂延迟
                session.RoomOpInFlight = true;
                session.RoomOpStartedAt = Time.realtimeSinceStartup;
                session.SwitchingRerollRoom = true;
                JoinConvergeTarget(session, target, attempt + 1);
                return;
            }
            session.ConvergeFetchInFlight = false;
            session.ConvergeFetchStartedAt = -1f;

            // 记住刚放弃的旧房号, 直接退回搜索队列也不会再捡回自己
            if (!string.IsNullOrEmpty(session.InviteCode)) session.LastOwnedRaceCode = session.InviteCode;
            session.InviteCode = "";
            session.State = CsMatchState.SearchingLobby;
            session.NextLobbyPollTime = 0f;
            session.NextConvergePollTime = Time.realtimeSinceStartup + 2f;
            session.StatusMessage = CsrLoc.T("status.converge_failed_requeue", err);
            session.Notify();
        }

        // ===== 队列情报 (数据源: PCSR 云端 presence, 不再碰 RANKED 大厅) =====
        // 心跳本身由 CloudPresenceService 驱动, 这里只负责把云端聚合摊平成面板结构
        public void TickQueueHeartbeat()
        {
            CloudPresenceService presence = CloudPresenceService.Instance;
            if (presence == null) return;

            PresenceSnapshot snap = presence.LastSnapshot;
            if (snap != null && presence.HasFreshData)
            {
                ApplyCloudSnapshot(snap);
                return;
            }

            // 云端还没回执: 先把自机算进去, 保证面板不会显示 0 人
            ApplyLocalFallback();
        }

        // 云端聚合 -> 面板结构 (含赛制 x 天阶分桶)
        public void ApplyCloudSnapshot(PresenceSnapshot snap)
        {
            CsrQueueStats q = QueueStats;
            q.OnlinePlayers = snap.Online;
            q.LobbyPlayers = snap.Lobby;
            q.WaitingPlayers = snap.Waiting;
            q.ActivePlayers = snap.Active;
            q.SpectatingPlayers = snap.Spectating;
            q.StdPlayers = q.AscPlayers = q.SprPlayers = 0;
            q.StdWaiting = q.AscWaiting = q.SprWaiting = 0;
            q.StdActive = q.AscActive = q.SprActive = 0;
            q.ClearCells();

            for (int i = 0; i < snap.Formats.Count; i++)
            {
                PresenceFormatRow f = snap.Formats[i];
                if (f.Format == (int)PcsrRuleFormat.StandardAllPeak)
                {
                    q.StdPlayers = f.Players; q.StdWaiting = f.Waiting; q.StdActive = f.Active;
                }
                else if (f.Format == (int)PcsrRuleFormat.HardcoreAscent4)
                {
                    q.AscPlayers = f.Players; q.AscWaiting = f.Waiting; q.AscActive = f.Active;
                }
                else if (f.Format == (int)PcsrRuleFormat.BiomeSprint)
                {
                    q.SprPlayers = f.Players; q.SprWaiting = f.Waiting; q.SprActive = f.Active;
                }
            }

            for (int i = 0; i < snap.Cells.Count; i++)
            {
                PresenceCellRow c = snap.Cells[i];
                if (!AscentBounds.IsKnownFormat((PcsrRuleFormat)c.Format)) continue;
                q.SetCell((PcsrRuleFormat)c.Format, c.Ascent, c.Waiting, c.Active,
                    Playstyles.FromInt(c.Playstyle));
            }

            q.RefreshedAtUtcMs = snap.RefreshedAtMs;
            q.HasData = true;
            q.FromCloud = true;
            q.UpdatedAt = Time.realtimeSinceStartup;
        }

        // 云端不可达时的兜底: 只显示自己, 至少证明"我在排队"这件事是真实的
        public void ApplyLocalFallback()
        {
            CsrQueueStats q = QueueStats;
            bool spectating = false;
            try { spectating = PcsrLiveRaceGate.IsWatchingOthers() && PcsrLiveRaceGate.IsPcsrRoom(); }
            catch { }
            if (spectating)
            {
                q.ResetToSelf(1, 0, 0);
                q.SpectatingPlayers = 1;
                q.HasData = true;
                return;
            }
            MatchSession s = _owner.CurrentSession;
            if (s == null)
            {
                // 本地兜底: 本机在线且不在对局/匹配中, 至少把自己算进大厅
                q.ResetToSelf(1, 0, 0);
                q.LobbyPlayers = 1;
                q.HasData = false;
                return;
            }

            bool waiting = s.State == CsMatchState.SearchingLobby || s.State == CsMatchState.WaitingOpponent;
            bool active = s.State == CsMatchState.LoadingLevel
                || s.State == CsMatchState.Countdown || s.State == CsMatchState.Running;
            if (!waiting && !active)
            {
                q.ResetToSelf(0, 0, 0);
                q.HasData = false;
                return;
            }

            q.ResetToSelf(1, waiting ? 1 : 0, active ? 1 : 0);
            PcsrRuleFormat fmt = s.Format;
            if (fmt == PcsrRuleFormat.StandardAllPeak)
            {
                q.StdPlayers = 1; q.StdWaiting = waiting ? 1 : 0; q.StdActive = active ? 1 : 0;
            }
            else if (fmt == PcsrRuleFormat.HardcoreAscent4)
            {
                q.AscPlayers = 1; q.AscWaiting = waiting ? 1 : 0; q.AscActive = active ? 1 : 0;
            }
            else
            {
                q.SprPlayers = 1; q.SprWaiting = waiting ? 1 : 0; q.SprActive = active ? 1 : 0;
            }
            q.SetCell(fmt, s.Ascent, waiting ? 1 : 0, active ? 1 : 0, s.Playstyle);
            q.HasData = true;
        }

        private void session2Notify()
        {
            _owner.NotifyStateChanged();
        }

        // ===== 建房 =====
        public void CreateNew1v1Lobby(MatchSession session, bool isPublicLobby)
        {
            System.Random rng = new System.Random(Guid.NewGuid().GetHashCode());
            session.Seed = rng.Next(100000000, 999999999);
            session.LevelIndex = _gw.PickRandomAuthenticLevel(-1);
            session.Ascent = session.PendingAscent >= 0 || session.PendingAscent == RoomMagicCodec.MinAscent
                ? session.PendingAscent
                : session.Ascent;
            // 取路口径统一走 SprintRoutePool: 天阶 8 会剔除没有出口篝火的 route 4
            session.Route = session.Format == PcsrRuleFormat.BiomeSprint
                ? SprintRoutePool.Roll(session.Ascent, Mathf.Max(2, _gw.SprintBiomeCount()), rng)
                : 0;

            // 显式记录房间可见性, 严禁以 IsRatedMatch 替代 (公开不计分局仍可公开观战)
            session.IsPrivateLobby = !isPublicLobby;

            // 开打前不透露地图与群系, 日志里也不带
            session.StatusMessage = CsrLoc.T(isPublicLobby ? "status.creating" : "status.creating_private");
            PcsrLog.LogInfo("[PeakCSR] 正在创建 PCSR 1v1 房间 (公开=" + isPublicLobby
                + ", 难度=" + MatchNaming.GetAscentDisplayName(session.Ascent) + ")...");
            session.Notify();

            int gen = BeginRoomOp(session, "create");
            _gw.CreateRace(session.Seed, session.LevelIndex, session.Ascent, session.Route, isPublicLobby,
                race =>
                {
                    if (gen != session.RoomOpGeneration)
                    {
                        DiscardLateRoomOp(session, race, "create");
                        return;
                    }
                    session.RoomOpInFlight = false;
                    session.RoomOpStartedAt = -1f;
                    _owner.OnRaceJoined(session, race);
                },
                err =>
                {
                    if (gen != session.RoomOpGeneration) return;
                    session.RoomOpInFlight = false;
                    session.RoomOpStartedAt = -1f;
                    // 建房失败在 SearchingLobby 阶段, 不能再留下一个空会话干等
                    session.StatusMessage = CsrLoc.T("status.error", err);
                    PcsrLog.LogWarning("[PeakCSR] 创建房间失败: " + err);
                    _owner.TearDownSession("create_failed");
                    session.Notify();
                });
        }

        // 停掉当前公开房 (取消匹配/回主菜单前调用)
        public void RetireCurrentLobby(MatchSession session)
        {
            if (session == null) return;
            if (string.IsNullOrEmpty(session.InviteCode)) return;
            session.LastOwnedRaceCode = session.InviteCode;
        }

        // ===== 加入流程 (原 OnRaceJoined 中除幽灵房/赛制校验外的登记逻辑) =====
        public void RegisterRoomEntry(MatchSession session, RaceInfo race)
        {
            session.InviteCode = race.InviteCode ?? "";
            session.Seed = race.Seed;
            session.LevelIndex = race.LevelIndex;
            session.Ascent = race.Ascent;
            session.Route = race.Route;
            bool raceIsPublic;
            if (LiveMatchFeedService.TryReadRaceIsPublic(race, out raceIsPublic))
            {
                session.IsPrivateLobby = !raceIsPublic;
            }

            // 登记本局路线区间, 供分段采集裁剪使用
            session.Splits.Clear();
            session.EnsureRouteSpanRegistered();

            // 记录本机"当前这局"的房号, 供幽灵房判定区分"我自己的局"和"别人的残局"
            if (!string.IsNullOrEmpty(race.InviteCode))
            {
                session.LastOwnedRaceCode = race.InviteCode;
            }

            // 进房后按房间自带的魔数校正本局赛制/玩法
            if (RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs))
            {
                PcsrRuleFormat fmt;
                int asc;
                bool rated;
                PcsrPlaystyle playstyle;
                RoomMagicCodec.ParseMagicAutoEndMs(race.AutoEndMs, out fmt, out asc, out rated, out playstyle);
                session.Format = fmt;
                session.Ascent = asc;
                session.Playstyle = playstyle;
                session.PendingPlaystyle = playstyle;
                // rated 只允许降级, 绝不升级:
                //   加入非计分房 (如私房) 时本机必须跟着不计分, 否则握手会误报"计分设置不一致"
                //   但玩家明确选了不计分却加入了计分房时, 保留本机的 false
                session.IsRatedMatch = session.IsRatedMatch && rated;
            }
            else
            {
                PcsrRuleFormat fmt;
                int asc;
                if (RoomMagicCodec.TryDecodeRuleset(race.Ascent, race.Route, out fmt, out asc))
                {
                    session.Format = fmt;
                    session.Ascent = asc;
                }
            }

            session.State = CsMatchState.WaitingOpponent;
            session.HostStartRequested = false;
            session.StatusMessage = CsrLoc.T("status.waiting_opp", session.InviteCode, CsrFormat.FormatElapsed(session.QueueElapsedSeconds));
            PcsrLog.LogInfo("[PeakCSR] 已进入排位房间 [" + session.InviteCode + "]，等待对手加入...");
            session.RoomEnteredAt = Time.realtimeSinceStartup;
            session.SyncFromRaceInfo(race);
        }

        // ===== 大厅错误处理 (原 OnLobbyError 原样迁移) =====
        // kind: 失败来自哪一步 (join / create / converge / lobby_poll)
        public void OnLobbyError(MatchSession session, string err, string kind = "")
        {
            // 迁移期不许这条通用错误路径解除换房拦截
            if (!session.RerollMigrating) session.SwitchingRerollRoom = false;
            session.LobbyFetchInFlight = false;
            session.LobbyFetchStartedAt = -1f;
            session.RoomOpInFlight = false;
            session.RoomOpStartedAt = -1f;
            if (!IsStillCurrent(session)) return;

            string op = string.IsNullOrEmpty(kind) ? session.LastLobbyOpKind : kind;
            bool isPoll = op == "lobby_poll" || string.IsNullOrEmpty(op);

            if (IsEnvironmentMismatchError(err))
            {
                // 先写文案再拆会话: TearDownSession 会把最后一条文案保留给 Idle 状态展示
                session.StatusMessage = CsrLoc.T("status.env_mismatch", _gw.GameVersion, _gw.MapSetHash);
                PcsrLog.LogWarning("[PeakCSR] 房间环境不一致 (地图集/版本), 本机 mapSetHash="
                    + _gw.MapSetHash + ", gameVersion=" + _gw.GameVersion + " | " + err);
                _owner.TearDownSession("env_mismatch");
                session.Notify();
                return;
            }

            if (session.State == CsMatchState.SearchingLobby)
            {
                session.StatusMessage = CsrLoc.T("status.error", err);
                if (isPoll)
                {
                    PcsrLog.LogWarning("[PeakCSR] 大厅轮询失败, 稍后重试: " + err);
                }
                else
                {
                    // 加入/建房失败: 直接撤掉会话, 让玩家能干净地重新点匹配
                    PcsrLog.LogWarning("[PeakCSR] 房间操作失败 (" + op + "): " + err);
                    _owner.TearDownSession("room_op_failed");
                }
                session.NextLobbyPollTime = Time.realtimeSinceStartup + VpsTrafficGuard.LobbyPollSeconds(MatchSession.LobbyPollIntervalSeconds);
                session.Notify();
                return;
            }

            // 瞬态网络错误不该毁掉整局
            if (IsTransientNetworkError(err))
            {
                session.LobbyErrorRetries++;
                if (session.LobbyErrorRetries <= MatchSession.MaxTransientLobbyRetries)
                {
                    float backoff = Mathf.Min(2f * session.LobbyErrorRetries, 10f);
                    session.NextLobbyRetryAt = Time.realtimeSinceStartup + backoff;
                    // 复位开赛闸门: 退避到期后由 TickActiveSession 重新起倒计时并再次 StartRace
                    session.HostStartRequested = false;
                    session.StartCountdownUntil = -1f;
                    session.StartAttemptAt = -1f;
                    session.LastCountdownShown = -1f;
                    // 顺手补一次握手, 确认对手此刻真的还在房里
                    session.NextHandshakeSendTime = 0f;
                    session.StatusMessage = CsrLoc.T("status.network_retrying", Mathf.CeilToInt(backoff));
                    PcsrLog.LogWarning("[PeakCSR] 开赛请求遇到瞬态网络错误，"
                        + Mathf.CeilToInt(backoff) + "s 后重试 (" + session.LobbyErrorRetries
                        + "/" + MatchSession.MaxTransientLobbyRetries + "): " + err);
                    session.Notify();
                    return;
                }
                PcsrLog.LogWarning("[PeakCSR] 瞬态网络错误连续 " + session.LobbyErrorRetries
                    + " 次仍未成功，放弃当前房间: " + err);
            }

            // 先写文案再拆会话: TearDownSession 会把最后一条文案保留给 Idle 状态展示,
            // 顺序反了会导致"匹配出错"被旧的"正在加入房间..."覆盖
            session.StatusMessage = CsrLoc.T("status.error", err);
            PcsrLog.LogWarning("[PeakCSR] 匹配服务异常: " + err);
            _owner.TearDownSession("lobby_error");
            session.Notify();
        }

        private static bool IsEnvironmentMismatchError(string err)
        {
            if (string.IsNullOrEmpty(err)) return false;
            // 自建后端带 code 后, 客户端会把 version_mismatch 翻成本地化文案 (含 "版本"/"version" 等)
            return err.IndexOf("version mismatch", StringComparison.OrdinalIgnoreCase) >= 0
                || err.IndexOf("mapSetHash", StringComparison.OrdinalIgnoreCase) >= 0
                || err.IndexOf("版本", StringComparison.Ordinal) >= 0
                || err.IndexOf("game version", StringComparison.OrdinalIgnoreCase) >= 0
                || err.IndexOf(" Spielversion", StringComparison.OrdinalIgnoreCase) >= 0
                || err.IndexOf("버전", StringComparison.Ordinal) >= 0;
        }

        // 瞬态网络错误判定: 与 CloudLadderClient.IsTransientTlsError 保持同一套关键词
        private static bool IsTransientNetworkError(string err)
        {
            if (string.IsNullOrEmpty(err)) return false;
            string e = err.ToLowerInvariant();
            return e.Contains("ssl") || e.Contains("tls") || e.Contains("certificate")
                || e.Contains("cannot connect") || e.Contains("connection reset")
                || e.Contains("timeout") || e.Contains("timed out")
                || e.Contains("no connection") || e.Contains("failed to connect")
                || e.Contains("unreachable") || e.Contains("network");
        }
    }
}
