using System;
using System.Collections.Generic;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 胜负/DNF/作废幂等判定、触发算分与战报生成、作废延迟退房
    // (原 MatchController.EvaluateWinCondition / ConcludeMatch / ConcludeVoid / RetireVoidLobby / BuildPostMatchData 收口)
    public sealed class MatchSettlementService
    {
        private readonly IRankedPeakGateway _gw;
        private readonly MatchCoordinator _owner;

        public MatchSettlementService(IRankedPeakGateway gw, MatchCoordinator owner)
        {
            _gw = gw;
            _owner = owner;
        }

        // ===== 登顶先后仲裁 =====
        // 唯一可信的胜负依据: 双方各自广播的 PEAK 用时

        // 等对端回执的窗口。这个值只影响"对手包还没到的等待时间", 不影响判定精度,
        // 取 1.5s 是为了覆盖 socket 半秒级抖动, 又远小于原 45s 观察窗
        public const float PeakAckWindowSeconds = 1.5f;

        // 同时登顶的判定阈值
        // 精度事实: RaceTimer.CurrentElapsedMs 是 (Time.time - start) * 1000f, 采样在渲染帧上,
        // 真实分辨力 = 1 帧 (60fps 约 16.7ms)。取 16ms 就是一帧:
        // 只有真正落在同一帧采样里才判"无法分辨", 其余一律按用时定胜负
        // 云端 SELF_WIN_TIE_MS 取同一个值, 两端结论才不会冲突
        public const long PeakTieThresholdMs = 16L;

        // 由 MatchCoordinator.TickActiveSession 每帧驱动。返回 true 表示本帧已做出裁决。
        public bool ArbitratePeak(MatchSession session)
        {
            if (session == null) return false;
            if (session.OutcomeDecided) return false;
            if (session.State == CsMatchState.Finished) return false;
            if (session.MatchVoided || session.DisconnectConfirmed || session.VoidSubmitted) return false;
            // 观察窗期间一律不仲裁
            if (session.ObservingDisconnect) return false;
            if (!session.SelfPeaked && session.OppPeakMs <= 0) return false;

            float now = Time.realtimeSinceStartup;

            // 情况 1: 双方都已宣告登顶 -> 比较用时
            if (session.SelfPeaked && session.OppPeakMs > 0)
            {
                long delta = session.SelfPeakMs - session.OppPeakMs;
                if (delta < 0) delta = -delta;

                if (delta <= PeakTieThresholdMs)
                {
                    session.OutcomeDecided = true;
                    PcsrLog.LogWarning("[PeakCSR] 双方几乎同时登顶 (差 " + delta + "ms)，本局作废不计分。");
                    ConcludeVoid(session, CsrLoc.T("status.void_peak_tie"), "peak_tie");
                    return true;
                }

                session.OutcomeDecided = true;
                bool iWon = session.SelfPeakMs < session.OppPeakMs;
                if (iWon)
                {
                    ConcludeMatch(session, true, CsrLoc.T("status.win.peak",
                        CsrFormat.FormatClock(session.SelfPeakMs / 1000.0)), "summit");
                }
                else
                {
                    ConcludeMatch(session, false, CsrLoc.T("status.loss.peak",
                        session.OpponentName, CsrFormat.FormatClock(session.OppPeakMs / 1000.0)), "summit");
                }
                return true;
            }

            // 情况 2: 我方已登顶, 对手未宣告 -> 我方先到, 等回执窗口
            if (session.SelfPeaked && session.OppPeakMs <= 0)
            {
                // 送达耗尽时不再等回执: socket 已经废了, 回执永远等不到
                if (!session.PeakDeliveryExhausted)
                {
                    if (session.SelfPeakBroadcastAt < 0f) return false;
                    if (now - session.SelfPeakBroadcastAt < PeakAckWindowSeconds) return false;
                }

                session.OutcomeDecided = true;
                ConcludeMatch(session, true, CsrLoc.T("status.win.peak",
                    CsrFormat.FormatClock(session.SelfPeakMs / 1000.0)), "summit");
                return true;
            }

            // 情况 3: 对手已宣告登顶, 我方未登顶 -> 可能是我方后到
            // 先等一个对称窗口: 双方用时差在 PeakTieThresholdMs 内应作废而不是判负
            if (!session.SelfPeaked && session.OppPeakMs > 0)
            {
                if (session.OppPeakReceivedAt < 0f) return false;
                if (now - session.OppPeakReceivedAt < PeakAckWindowSeconds)
                {
                    // 窗口内继续观察, 等本地完赛检测把 PEAK 补上
                    return false;
                }

                session.OutcomeDecided = true;
                ConcludeMatch(session, false, CsrLoc.T("status.loss.peak",
                    session.OpponentName, CsrFormat.FormatClock(session.OppPeakMs / 1000.0)), "summit");
                return true;
            }

            return false;
        }

        // ===== 胜负判定 =====
        public void EvaluateWinCondition(MatchSession session, RaceInfo race, RaceParticipant self, RaceParticipant opp)
        {
            if (self == null) return;

            // 断线已确认: 本局只可能作废, 任何"掉线 -> 判胜/判负"都不允许
            if (session.DisconnectConfirmed) return;

            // 对手阵亡已由 DIED 包确认: 这是不依赖本机网络状况的确定性证据
            if (session.OppDiedReceived)
            {
                if (!session.OppDnfAnnounced)
                {
                    AnnounceOpponentDnfFromPacket(session);
                }
                ConcludeMatch(session, true, CsrLoc.T("status.win.opp_died", session.OpponentName), "loser_died");
                return;
            }

            // 必须要求本局确实连上过实时通道, 否则"对手从参与者列表消失"同样
            // 可以由本机收包链路根本没建好来解释。没有这条前置时, 对手正常退出
            // 游戏就能让我方白拿一胜, 再经上游 opponent_absent 通道落地成真实分数
            // 无实时证据时降级为观察窗, 由观察窗到期统一收场 (作废或按已登顶判胜)
            //
            // 但服务端提前收尾 (双方同时抖动被整场作废) 也会让对手从列表里消失,
            // 那不是"对手退赛"。此时我方还在跑, 必须继续等 PCSR 协议给结论
            if (opp == null
                && string.Equals(race.Status, "finished", StringComparison.OrdinalIgnoreCase)
                && session.OppPeakMs <= 0
                && !session.SelfPeaked)
            {
                // 服务端收尾 + 本机仍在跑: 我方成绩仍然有效, 只能等协议, 不能判胜
                if (RaceAbortGuard.IsLocalRunStillTicking())
                {
                    NoteRaceRetiredByServer(session, "opponent absent + local run still ticking");
                    return;
                }
                if (!session.LiveEverConnected)
                {
                    PcsrLog.LogWarning("[PeakCSR] 对手已离开且本局已收尾，但本局从未连上实时通道，"
                        + "无法排除是本机收包链路未就绪，进入观察窗而非直接判胜。");
                    _owner.Guardian.BeginDisconnectObservation(session, "opponent left without live evidence", true);
                    return;
                }
                PcsrLog.LogWarning("[PeakCSR] 对手已离开且本局已收尾(未登顶)，判定对手阵亡/退赛，判我方胜。");
                session.AnnounceOpponentElimination("loser_left");
                ConcludeMatch(session, true, CsrLoc.T("status.win.opp_left", session.OpponentName), "loser_left");
                return;
            }

            // 本机连接此刻不健康: 手上的 self/opp 数据不可信, 一律不判
            if (!_owner.Guardian.IsLocalConnectivityHealthy(session)) return;

            // 服务端给出 finished + 名次时, 只用它来补全"我方/对手完赛用时",
            // 真正的胜负裁决交给 ArbitratePeak (以 PEAK 协议用时为准, 双方结论一致)
            if (self.State == "finished" && self.TotalMs.HasValue)
            {
                session.AnnounceSelfPeak(self.TotalMs.Value);
            }
            if (opp != null && opp.State == "finished" && opp.TotalMs.HasValue)
            {
                session.NoteOpponentPeak(opp.TotalMs.Value);
            }
            if (ArbitratePeak(session)) return;

            // 对手 dnf 分支的前提: 本局必须真的通过实时通道拿到过对手心跳证据。
            // socket 从未连上时 IsOpponentHeartbeatFresh 会返回 true (无法判断不做反向误判),
            // 那个 true 不能当成"对手活着"的证据, 否则一开局就能凭服务端 dnf 白拿一胜
            bool heartbeatEvidenceAvailable = session.LiveEverConnected;

            // 我方已被判 dnf: 只有 deaths>0 才是阵亡, 其余是收房超时/离场, 绝不报成主动投降认输
            if (self.State == "dnf" && !race.ReviveDead)
            {
                if (self.Deaths <= 0 && RaceAbortGuard.IsLocalRunStillTicking())
                {
                    NoteRaceRetiredByServer(session, "self marked dnf while local run still ticking");
                    return;
                }
                // 本机已登顶时绝不能判 DNF
                if (session.SelfPeaked) return;
                bool died = self.Deaths > 0;
                bool voluntary = session.SelfForfeitedVoluntarily || (!died && string.Equals(PcsrParticipantFinishInfo.GetFinishReason(self), "aborted", StringComparison.OrdinalIgnoreCase));
                string selfEnd = died ? "loser_died" : "loser_timeout";
                session.AnnounceSelfDnf(!died);
                ConcludeMatch(session, false, CsrLoc.T("status.loss.dnf"), selfEnd);
                return;
            }

            // 对手 dnf: 严格区分 真阵亡(deaths>0) / 明确投降(aborted 或 FORFEIT 包) / 收房超时(timeout)
            if (opp != null && opp.State == "dnf" && !race.ReviveDead)
            {
                // 我方已经登顶时, 胜负只能由登顶仲裁决定, 不能被对方收房超时标记带成"对手投降"
                if (session.SelfPeaked)
                {
                    ArbitratePeak(session);
                    return;
                }

                string oppFinishReason = PcsrParticipantFinishInfo.GetFinishReason(opp);
                bool oppTimeout = string.Equals(oppFinishReason, "timeout", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(oppFinishReason, "completed", StringComparison.OrdinalIgnoreCase);
                bool oppAborted = string.Equals(oppFinishReason, "aborted", StringComparison.OrdinalIgnoreCase);
                bool oppVoluntary = session.OppForfeitReceived || (oppAborted && opp.Deaths <= 0);

                if (oppTimeout && !oppVoluntary)
                {
                    // 服务端收房超时: 若 race 已结束且我方进度明显领先则按超时判负结算, 但不冠上"主动投降"名头
                    if (string.Equals(race.Status, "finished", StringComparison.OrdinalIgnoreCase) && session.MyBestProgress > 0.001f)
                    {
                        session.OppDnfAnnounced = true;
                        ConcludeMatch(session, true, CsrLoc.T("status.win.opp_dnf", session.OpponentName), "loser_timeout");
                        return;
                    }
                }
                else if (oppVoluntary)
                {
                    PcsrLog.LogWarning("[PeakCSR] 对手明确投降 (aborted/FORFEIT 包)，本局判胜。");
                    session.AnnounceOpponentElimination("loser_forfeit");
                    ConcludeMatch(session, true, CsrLoc.T("status.win.opp_forfeit", session.OpponentName), "loser_forfeit");
                    return;
                }

                bool diedEvidence = opp.Deaths > 0;

                if (diedEvidence || (heartbeatEvidenceAvailable && _gw.IsOpponentHeartbeatFresh(session.OpponentSteamId)))
                {
                    string oppDnfReason = opp.Deaths > 0 ? "loser_died" : "loser_timeout";
                    PcsrLog.LogWarning("[PeakCSR] 对手 DNF 判定为"
                        + (opp.Deaths > 0 ? "阵亡" : "超时/退出") + " (deaths=" + opp.Deaths
                        + ", finishReason=" + oppFinishReason + ", race=" + race.Status + ")，本局判胜。");
                    if (opp.Deaths > 0) session.AnnounceOpponentElimination(oppDnfReason);
                    else session.OppDnfAnnounced = true;
                    string oppDnfStatusKey = opp.Deaths > 0 ? "status.win.opp_dnf" : "status.win.opp_left";
                    ConcludeMatch(session, true, CsrLoc.T(oppDnfStatusKey, session.OpponentName), oppDnfReason);
                    return;
                }

                if (!heartbeatEvidenceAvailable)
                {
                    PcsrLog.LogWarning("[PeakCSR] 对手 DNF 但无阵亡证据也无实时通道，无法确认结果，暂不判胜。");
                    _owner.Guardian.BeginDisconnectObservation(session, "opponent dnf without live evidence", true);
                    return;
                }

                PcsrLog.LogWarning("[PeakCSR] 对手 dnf 但无阵亡证据且心跳已停止，判定为对手掉线。");
                session.AnnounceOpponentDisconnect();
                ConcludeDisconnect(session, CsrLoc.T("status.void_opp_dc", session.OpponentName), false);
                return;
            }

            // 对手从参与者列表里消失
            if (opp == null && !string.IsNullOrEmpty(session.OpponentSteamId) && !session.OpponentDepartedObserved)
            {
                session.OpponentDepartedObserved = true;

                // 只有 running / countdown 才算"本局仍在进行"; 其余状态 (finished 等) 都表示对手那局已收尾
                string st = race.Status ?? "";
                bool stillRunning = string.Equals(st, "running", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(st, "countdown", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(st, "loading", StringComparison.OrdinalIgnoreCase);
                bool ended = !string.IsNullOrEmpty(st) && !stillRunning;

                // 服务端整场收尾导致对手"消失"时, 我方还在跑, 只能记下收尾标记并继续等协议
                if (ended && RaceAbortGuard.IsLocalRunStillTicking())
                {
                    NoteRaceRetiredByServer(session, "opponent departed + local run still ticking");
                    return;
                }

                if (ended || session.OppDiedReceived)
                {
                    PcsrLog.LogWarning("[PeakCSR] 对手已离开但本局已结束 (race=" + race.Status
                        + ", died=" + session.OppDiedReceived + ")，判我方胜。");
                    string oppLeftReason = session.OppDiedReceived ? "loser_died" : "loser_left";
                    session.AnnounceOpponentElimination(oppLeftReason);
                    ConcludeMatch(session, true, CsrLoc.T("status.win.opp_left", session.OpponentName), oppLeftReason);
                    return;
                }

                PcsrLog.LogWarning("[PeakCSR] 对手已从房间消失且本局仍在进行，判定为掉线。");
                session.AnnounceOpponentDisconnect();
                ConcludeDisconnect(session, CsrLoc.T("status.void_opp_dc", session.OpponentName), false);
            }
        }

        // 由 DIED 包触发的阵亡播报
        private void AnnounceOpponentDnfFromPacket(MatchSession session)
        {
            if (session == null) return;
            session.AnnounceOpponentDnf();
        }

        // 记录"本场 race 已被服务端提前收尾"这一事实
        private void NoteRaceRetiredByServer(MatchSession session, string reason)
        {
            if (session == null) return;
            if (!session.RaceRetiredByServer)
            {
                session.RaceRetiredByServer = true;
                session.RaceRetiredAt = Time.realtimeSinceStartup;
                PcsrLog.LogWarning("[PeakCSR] 检测到服务端已提前收尾本场 race (" + reason
                    + ")，本机仍在跑图: 保留本地成绩与实时通道, 继续按 PCSR 协议判定胜负。");
            }
            // 提示只推一次, 避免每秒轮询刷屏
            if (!session.RaceRetiredAnnounced)
            {
                session.RaceRetiredAnnounced = true;
                _gw.PushSystemChat(CsrLoc.T("chat.race_retired_by_server"));
            }
        }

        public void ConcludeMatch(MatchSession session, bool iWon, string reason, string endReason = "")
        {
            if (session == null) return;

            // 登顶对账闸门: 本机靠"我先登顶"判胜时, 必须确认双方真的交换过 PEAK
            //
            // 判据取"三选一即可":
            //   对手已宣告 PEAK  -> 有可比数字, 双方会得出同一结论
            //   我方 PEAK 已送达  -> 对手拿到了我的数字, 同上
            //   送达已耗尽        -> 确认 socket 废了, 此时只能按单方事实收场
            //
            // 对手死亡/退赛这类与登顶无关的判胜不走这道闸门 (此时我方未必已登顶)
            if (iWon && session.SelfPeaked && session.OppPeakMs <= 0
                && !session.SelfPeakBroadcasted && !session.PeakDeliveryExhausted)
            {
                if (!session.ObservingDisconnect)
                {
                    PcsrLog.LogWarning("[PeakCSR] 我方已登顶但登顶宣告尚未送达对手，"
                        + "暂不判胜: 双方此刻都在盲判，先等送达或进入观察窗。");
                    _owner.Guardian.BeginDisconnectObservation(session, "peak not delivered");
                }
                return;
            }

            // 地图不一致: 双方跑的根本不是同一张图, 这一局没有任何可比性
            if (!session.MatchVoided && !session.VoidSubmitted && session.IsMapIdentityBroken())
            {
                PcsrLog.LogWarning("[PeakCSR] 本局双方地图不一致 (" + session.MapIdentityMismatchReason
                    + ")，直接作废，不参与任何计分。");
                ConcludeVoid(session, CsrLoc.T("status.void_map_mismatch"), "map_mismatch");
                return;
            }

            // L2 认定: 本机触发封堵补丁且最终获胜才作废; 判负则正常计分并把证据上报云端留档
            // 只认硬证据; 蘑菇那类软观察项不作数
            if (!session.MatchVoided && !session.VoidSubmitted
                && MatchCoordinator.IsCurrentPeakCsrMatch() && ExploitGuard.HardCount > 0)
            {
                string kinds = string.Join("+", ToArray(ExploitGuard.HardKinds));
                if (iWon)
                {
                    PcsrLog.LogWarning("[PeakCSR] 本局获胜但因漏洞利用作废: " + kinds);
                    ConcludeVoid(session, "exploit:" + kinds);
                    return;
                }
                PcsrLog.LogWarning("[PeakCSR] 本机判负但存在漏洞利用记录，正常判负并上报证据: " + kinds);
                try
                {
                    _gw.PushSystemChat(CsrLoc.T("chat.void.exploit_loss", kinds));
                }
                catch { }
            }
            // RANKED 已收尾 (且记录确认属于本局) 说明本机确实跑完了全程
            // 这是比 SelfPeaked 更硬的证据: 后者依赖我们在 stats.won 那一帧成功落笔,
            // 一旦漏判就会把"完赛"误记成"未登顶", 导致 PB 与终段全部丢失
            //
            // 排除项(必须保留, 否则会把 DNF 误判成完赛):
            //   1) 我方已宣告阵亡/超时 -> 本局绝不可能算完赛
            //   2) 本局已作废 -> 任何完赛数据都不应写进战报
            bool selfOutOfRace = session.SelfDnfAnnounced || session.MatchVoided
                || session.DisconnectConfirmed || session.VoidSubmitted;
            long ranked = selfOutOfRace ? 0L : _gw.AuthoritativeRunMs(session.Seed, session.LevelIndex);
            if (ranked > 0 && session.SelfPeakMs <= 0)
            {
                session.AnnounceSelfPeak(ranked);
                PcsrLog.LogInfo("[PeakCSR] 以 RANKED 权威记录补登我方完赛用时: " + ranked + "ms");
            }

            // 只有"我方真的登顶完赛"才允许把战报进度抬到 100%
            bool selfSummited = iWon && session.SelfPeaked;
            // 防御: 我方已登顶的胜利, 结束原因只允许是登顶/对手落败, 绝不写成对手主动投降
            if (iWon && session.SelfPeakMs > 0 && string.Equals(endReason, "loser_forfeit", StringComparison.OrdinalIgnoreCase)
                && !session.OppForfeitReceived)
            {
                endReason = "summit";
            }
            string resolvedEndReason = endReason;
            if (string.IsNullOrEmpty(resolvedEndReason) && (selfSummited || session.OppPeakMs > 0))
            {
                resolvedEndReason = "summit";
            }
            ConcludeMatchInternal(session, iWon, reason, false, selfSummited, resolvedEndReason);
        }

        // 特征清单转数组, 供作废原因拼接
        private static string[] ToArray(IReadOnlyList<string> kinds)
        {
            if (kinds == null || kinds.Count == 0) return new string[0];
            string[] arr = new string[kinds.Count];
            for (int i = 0; i < kinds.Count; i++) arr[i] = kinds[i];
            return arr;
        }

        // 本机阵亡即判负 (本局禁复活)
        //
        // 为什么必须本地判负而不能等对手的 PEAK:
        //   1) 死亡瞬间角色被传输出关卡, 下一帧 CurrentRace 往往直接变 null,
        //      SyncFromRaceInfo 不再执行, EvaluateWinCondition 里的 dnf 分支永远不命中
        //   2) 阵亡是确定性事实, 不依赖服务端快照, 也不需要等观察窗
        //   3) 只有本机也上报一条 winner=对手, 云端双端共识才能立即结算;
        //      缺了这条, 对手的获胜上报会永久停在 pending, 整局被当成缺数据作废
        public bool ConcludeSelfDeath(MatchSession session)
        {
            if (!CanConcludeLocalLoss(session)) return false;
            PcsrLog.LogWarning("[PeakCSR] 本机阵亡为确定性事实，本地立即判负并上报。");
            return ConcludeLocalLoss(session, CsrLoc.T("status.loss.dnf"), "loser_died");
        }

        // 未结算局的统一补结论: 阵亡判负优先, 否则按本机离开/掉线处理
        // wasVoid 回报本次走的是作废分支 (调用方据此选择日志)
        public bool ConcludeUnresolved(MatchSession session, out bool wasVoid)
        {
            wasVoid = false;
            if (session == null) return false;
            // 只有确定阵亡才判负
            if (session.SelfDiedConcluded)
            {
                return ConcludeLocalLoss(session, CsrLoc.T("status.loss.dnf"), "loser_died");
            }
            if (MatchCoordinator.IsLocalPlayerDeadInGame())
            {
                return ConcludeSelfDeath(session);
            }
            bool wasVoidBefore = session.VoidSubmitted;
            ConcludeDisconnect(session, CsrLoc.T("status.void_left_map"), true, "left_map");
            wasVoid = session.VoidSubmitted && !wasVoidBefore;
            return session.State == CsMatchState.Finished;
        }

        // 掉线统一入口: 掉线方落后超过 20% 判负 (胜方正常加分), 其余维持作废
        // iAmDisconnected: 本机是否为掉线方
        public void ConcludeDisconnect(MatchSession session, string reason, bool iAmDisconnected, string voidCode = "")
        {
            if (session == null) return;
            if (session.State == CsMatchState.Finished) return;
            if (session.VoidSubmitted) return;
            // 非计分房仍走作废
            if (!session.IsRatedMatch)
            {
                ConcludeVoid(session, reason, ResolveDisconnectVoidCode(iAmDisconnected, voidCode));
                return;
            }
            float myProgress = session.MyBestProgress;
            float oppProgress = session.OppBestProgress;
            float gap = iAmDisconnected ? (oppProgress - myProgress) : (myProgress - oppProgress);
            float onlineProgress = iAmDisconnected ? oppProgress : myProgress;
            bool malicious = DisconnectPolicy.IsMaliciousPull(gap, onlineProgress);
            bool trailing = DisconnectPolicy.IsTrailingPull(gap);
            bool shouldLoss = DisconnectPolicy.ShouldJudgeLoss(gap);

            if (malicious || trailing || shouldLoss)
            {
                // 开局短时间内由 ReportMatchEnd 统一计数, 这里只对非开局期做本机恶意拔线惩罚, 避免重复计数
                long elapsedMs = session.WallClockElapsedMs();
                bool early = elapsedMs > 0L && elapsedMs < (long)(BehaviorRules.EarlyEndSeconds * 1000f);
                BehaviorPenaltyService.NotifyDisconnect(session, iAmDisconnected, gap, onlineProgress, malicious, trailing, !early);
            }

            if (!shouldLoss)
            {
                ConcludeVoid(session, reason, ResolveDisconnectVoidCode(iAmDisconnected, voidCode));
                return;
            }

            session.ObservingDisconnect = false;
            session.DisconnectConfirmed = true;
            if (iAmDisconnected)
            {
                PcsrLog.LogWarning("[PeakCSR] 本机掉线且落后 " + (gap * 100f).ToString("F1")
                    + "%，按判负结算。");
                session.StatusMessage = CsrLoc.T("status.loss.dc_judged");
                ConcludeMatch(session, false, CsrLoc.T("status.loss.dc_judged"), "loser_dc");
            }
            else
            {
                PcsrLog.LogWarning("[PeakCSR] 对手掉线且落后 " + (gap * 100f).ToString("F1")
                    + "%，判定我方胜利。");
                session.OppDnfAnnounced = true;
                ConcludeMatch(session, true, CsrLoc.T("status.win.opp_dc_judged", session.OpponentName), "loser_dc");
            }
        }

        // 本机直接判负 (阵亡已判定 / 主动放弃)
        // 禁复活规则下这才是确定性结论, 只有它能与对手的获胜上报构成双端共识
        public bool ConcludeLocalLoss(MatchSession session, string reason, string endReason = "loser_died")
        {
            if (!CanConcludeLocalLoss(session)) return false;
            session.SelfDiedConcluded = true;
            session.OutcomeDecided = true;
            if (string.Equals(endReason, "loser_left", StringComparison.OrdinalIgnoreCase))
            {
                session.AnnounceSelfLeave();
            }
            else
            {
                session.AnnounceSelfDnf(false);
            }
            ConcludeMatch(session, false, reason, endReason);
            return true;
        }

        // 判负的前置条件: 本局真在跑、尚无结论
        private static bool CanConcludeLocalLoss(MatchSession session)
        {
            if (session == null) return false;
            if (session.State == CsMatchState.Finished) return false;
            if (session.VoidSubmitted) return false;
            if (session.SelfDiedConcluded) return false;
            // 已有确定性结论 (对手已死 / 我方已登顶) 时不能再改判
            if (session.OppDiedReceived) return false;
            if (session.SelfPeakMs > 0) return false;
            // 只有真正开打的局才谈得上判负; 建房/等人阶段不算
            if (session.State != CsMatchState.Running
                && session.State != CsMatchState.Countdown
                && session.State != CsMatchState.LoadingLevel) return false;
            return true;
        }

        private static string ResolveDisconnectVoidCode(bool iAmDisconnected, string explicitCode)
        {
            if (!string.IsNullOrEmpty(explicitCode)) return explicitCode;
            return iAmDisconnected ? "local_disconnect" : "opp_disconnect";
        }

        // 无法确认结果 (掉线 / 被踢 / Photo 房间断线) 的作废局: 双方都不计分、不计胜负
        // reason 为本地显示文案; voidCode 为上报云端与 VOID 协议用的稳定短码
        public void ConcludeVoid(MatchSession session, string reason, string voidCode = "")
        {
            if (session.State == CsMatchState.Finished) return;
            // 同一局可能被观察窗 / 连接检测 / 对手消失三条路径同时触发, 只认第一次 (护栏 4)
            if (session.VoidSubmitted) return;
            session.VoidSubmitted = true;
            session.DisconnectConfirmed = true;
            session.MatchVoided = true;
            session.VoidCode = !string.IsNullOrEmpty(voidCode) ? voidCode : DeriveVoidCodeFallback(reason);
            session.VoidReason = PcsrProtocol.SanitizeVoidReason(session.VoidCode);
            if (string.IsNullOrEmpty(session.VoidReason)) session.VoidReason = "client_void";
            PcsrLog.LogWarning("[PeakCSR] 本局作废: " + reason + " (code=" + session.VoidCode + ")");

            // 尽最大努力把作废决定同步给对手: 对手若还在线, 能立即收尾而不是干等观察窗。
            try
            {
                session.VoidBroadcasted = _gw.SendChat(PcsrProtocol.EncodeVoid(session.VoidReason));
            }
            catch
            {
                session.VoidBroadcasted = false;
            }
            session.VoidResendUntil = Time.realtimeSinceStartup + MatchSession.VoidResendSeconds;
            session.NextVoidResendAt = Time.realtimeSinceStartup + MatchSession.VoidResendIntervalSeconds;

            ConcludeMatchInternal(session, false, reason, true, false, "");

            // 漏洞利用作废全服公示: 由触发方本机上报 (服务端绑定本人昵称, 防冒名), 同一 matchKey 去重
            if (!string.IsNullOrEmpty(session.VoidReason)
                && session.VoidReason.StartsWith("exploit:", StringComparison.OrdinalIgnoreCase)
                && session.IsRatedMatch && !session.IsPrivateLobby)
            {
                try
                {
                    string matchKey = (session.InviteCode ?? "") + "|" + session.Seed;
                    LobbyHighlightService.ReportPenalty(3, 0, session.VoidReason.Substring(8), matchKey);
                }
                catch { }
            }

            // 作废后房间已经没有继续存在的意义, 尽早清掉公开房标记,
            // 避免残留的 "1/2 等待中" 房间被第三方插进来打一局没有规则的幽灵对局。
            RetireVoidLobby(session);

            // 收敛迁移窗口内不报云端作废 (房间号与地图数据不属于同一场)
            // 注意: 换图重开必须照常上报作废, 否则云端拿不到 void 记录
            if (session.SwitchingRerollRoom)
            {
                PcsrLog.LogWarning("[PeakCSR] 换房切换期间不提交云端作废 (房间号与地图数据不属于同一场)。");
                return;
            }

            // 通知云端作废, 让双方都不会被扣分
            // 未计分局 (私密房) 本来就不进云端, 作废也没必要上报
            LadderSyncService ladder = _owner.Ladder;
            if (ladder != null && session.IsRatedMatch
                && !string.IsNullOrEmpty(session.InviteCode) && !string.IsNullOrEmpty(session.OpponentSteamId))
            {
                long durationMs = _gw.TimerElapsedMs;

                // 作废局同样要带完整性摘要: 否则漏洞证据在云端完全不可见,
                // admin 按 exploit_kinds 查不到任何记录
                MatchIntegritySummary voidIntegrity = null;
                try
                {
                    voidIntegrity = _gw.AuthoritativeRunIntegrity(session.Seed, session.LevelIndex);
                }
                catch
                {
                }

                ladder.SubmitSignedMatchReport(new MatchReportRequest
                {
                    InviteCode = session.InviteCode,
                    OpponentSteamId = session.OpponentSteamId,
                    OpponentName = session.OpponentName,
                    OpponentElo = session.OpponentElo,
                    WinnerSteamId = "",
                    Seed = session.Seed,
                    LevelIndex = session.LevelIndex,
                    Ascent = session.Ascent,
                    Format = session.Format,
                    Route = session.Route,
                    DurationMs = durationMs,
                    MyProgress01 = session.MyBestProgress,
                    OppProgress01 = session.OppBestProgress,
                    IsVoid = true,
                    VoidReason = session.VoidReason,
                    Playstyle = session.Playstyle,
                    SeedType = session.SeedType,
                    BiomeCode = ResolveRouteBiomeSignature(session),
                    SegmentWeights = PostMatchReportFactory.BuildSegmentWeights(session.CurrentSegmentPlan, session.BuildRouteSegments()),
                    SelfEnteredNadir = session.SelfEnteredNadir,
                    OppEnteredNadir = session.OppEnteredNadir,
                    MatchStartAtUnixMs = session.MatchStartAtUnixMs,
                    MatchElapsedMs = session.WallClockElapsedMs(),
                    Integrity = voidIntegrity
                });
            }
        }

        // 本局路线签名: 优先从真实赛段段名推导, 失败才回退地图基础签名
        private string ResolveRouteBiomeSignature(MatchSession session)
        {
            try
            {
                if (session != null)
                {
                    List<BiomeSegment> segs = session.BuildRouteSegments();
                    string sig = PcsrBiomes.SignatureFromSegments(segs);
                    if (sig.Length >= 4 && sig.IndexOf('X') < 0) return sig;
                }
            }
            catch
            {
            }
            try { return _gw.GetBiomeLabel(session.LevelIndex) ?? ""; }
            catch { return ""; }
        }

        private void ConcludeMatchInternal(MatchSession session, bool iWon, string reason, bool isVoid, bool selfSummited, string endReason = "")
        {
            if (session.State == CsMatchState.Finished) return;
            // 开局短时间内的非阵亡结束行为检测 (投降/退出/掉线判负)
            BehaviorPenaltyService.ReportMatchEnd(session, isVoid, iWon, endReason);
            session.State = CsMatchState.Finished;
            // 记下给出结论的时刻: 结算后的强制回城以它为准, 与房间是否关掉无关
            session.SettledAt = Time.realtimeSinceStartup;
            if (isVoid)
            {
                session.SettledWinnerSteamId = "";
                session.SettledEndReason = "void";
            }
            else
            {
                string settledMyId = _gw != null ? (_gw.MySteamId ?? "") : "";
                session.SettledWinnerSteamId = iWon ? settledMyId : (session.OpponentSteamId ?? "");
                if (!string.IsNullOrEmpty(endReason))
                {
                    session.SettledEndReason = endReason;
                }
                else if (selfSummited || session.SelfPeakMs > 0 || session.OppPeakMs > 0)
                {
                    session.SettledEndReason = "summit";
                }
                else if (session.SelfDeaths > 0 || session.OppDeaths > 0 || session.OppDiedReceived)
                {
                    session.SettledEndReason = "loser_died";
                }
                else
                {
                    session.SettledEndReason = "";
                }
            }
            session.ClearAllVotes();

            // 结束音效: 作废局不播 (作废由断线音单独负责)
            if (!isVoid)
            {
                PcsrSfx.Play(iWon ? PcsrSfxId.MatchWin : PcsrSfxId.MatchLose);
            }

            // 战报进度快照补正:
            // 用本局真实到达过的最高进度 (PeakReported) 补正战报; 它是观测峰值,
            // 不含完赛强制值, 登顶的 100% 由下方 selfSummited 单独给出。
            if (!isVoid)
            {
                float peak = ProgressMonotonicState.PeakReported;
                if (peak > session.MyBestProgress) session.MyBestProgress = peak;
                // 只有我自己登顶完赛才强制 100% (对手 DNF/投降 时照实记录)
                if (selfSummited) session.MyBestProgress = 1f;
            }
            if (session.MyBestProgress < 0f) session.MyBestProgress = 0f;
            if (session.MyBestProgress > 1f) session.MyBestProgress = 1f;
            if (session.OppBestProgress < 0f) session.OppBestProgress = 0f;
            if (session.OppBestProgress > 1f) session.OppBestProgress = 1f;

            PlayerProfileBridge profile = _owner.Profile;
            bool wasPlacement = profile.Record.TotalGames < EloEngine.PlacementMatchesCount;

            SettlementDetail detail = isVoid
                ? profile.RecordVoid(session.Format, session.Ascent, session.Route, reason, session.Playstyle)
                : profile.RecordMatchResultDetailed(
                    session.OpponentSteamId,
                    session.OpponentElo,
                    iWon ? 1.0 : 0.0,
                    session.Format,
                    session.Ascent,
                    session.Route,
                    session.IsRatedMatch,
                    session.MyBestProgress,
                    session.OppBestProgress,
                    session.Playstyle,
                    session.SelfEnteredNadir,
                    session.OppEnteredNadir,
                    session.MatchStartAtUnixMs > 0L ? (long?)session.MatchStartAtUnixMs : null);

            // 自方登顶播报 (带上真实完赛用时): 只有真的登顶完赛才播,
            // 对手 DNF/投降 拿下的胜利不算登顶
            if (!isVoid && selfSummited)
            {
                // 已有完赛用时就不再重读计时器: 此时计时器可能已被下一局归零
                long peakMs = session.SelfPeakMs > 0 ? session.SelfPeakMs : _gw.TimerElapsedMs;
                if (peakMs > 0) session.AnnounceSelfPeak(peakMs);
            }

            string sign = detail.TotalDelta >= 0 ? "+" : "";
            session.StatusMessage = reason + (isVoid ? (" | " + CsrLoc.T("status.void_no_score")) : (" | ELO: " + detail.NewElo + " (" + sign + detail.TotalDelta + ")"));
            if (!string.IsNullOrEmpty(detail.AntiBoostNote) && !isVoid)
            {
                session.StatusMessage += " [" + detail.AntiBoostNote + "]";
            }
            PcsrLog.LogInfo("[PeakCSR] 对局结算完成: " + session.StatusMessage);

            // 快照必须当次构建、当次使用: 上报要带这一局的精确分段,
            // 不能等到协程里再回头读 PostMatchReportView.LastPostMatch
            // (那时可能已被下一局覆盖)
            CsrPostMatchData postData = PostMatchReportFactory.BuildPostMatchData(
                _gw, session, iWon, reason, detail, wasPlacement, isVoid, selfSummited);
            // 采集与归档是一次性的: 放在这里显式执行, 不在 Build 里偷偷做
            PersistPostMatch(postData);

            // 一次性取出本局 PB 突破快照, 同时供 PB toast 与全服高光播报使用 (避免两处争抢 DrainBreakages 队列)
            List<PbBreakage> breaksSnapshot = null;
            try
            {
                PersonalBestService pbSvc = PersonalBestService.Instance;
                if (pbSvc != null) breaksSnapshot = pbSvc.DrainBreakages();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取 PB 突破快照异常: " + ex.Message);
            }
            LobbyHighlightService.ObservePostMatch(session, postData, breaksSnapshot);

            // 战报立即弹出: 一方登顶即给双方看结果, 不再等结算界面关闭事件
            // 展示层异常不中断后面的签名上报与作废退房
            bool postShown = false;
            try
            {
                postShown = PostMatchReportView.ShowPostMatchWindow();
                if (!postShown)
                {
                    // 之前这里是静默失败: Canvas 未就绪时既不弹窗也不留痕,
                    // 玩家只会看到"没结算", 线上完全无法定位
                    PcsrLog.LogWarning("[PeakCSR] 战报窗口未能弹出 (UI 画布/宿主不可用)，结算与上报已正常完成。");
                }
            }
            catch (System.Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 战报窗口展示失败 (不影响结算): " + ex.Message);
            }

            // PB 突破 toast: 排在战报之后投喂, 延迟窗口从战报可见的那一刻起算
            if (!isVoid)
            {
                TryShowPbToast(postShown, breaksSnapshot);
            }
            // 行为惩罚提示条: 与 PB 条同理, 在战报之后弹出
            TryShowBehaviorToast(postShown);

            // 换房期间禁止上报 (换图重开不在此列: 它的本局已作废, isVoid 为真)
            if (session.SwitchingRerollRoom && !isVoid)
            {
                PcsrLog.LogWarning("[PeakCSR] 换图切换期间不提交战报 (房间号与地图数据不属于同一场)。");
            }
            else if (!isVoid && session.IsRatedMatch && _owner.Ladder != null
                && !string.IsNullOrEmpty(session.InviteCode) && !string.IsNullOrEmpty(session.OpponentSteamId))
            {
                string mySteamId = _gw.MySteamId;
                string winnerSteamId = iWon ? mySteamId : session.OpponentSteamId;
                // 只有我方真的登顶才上报自己的完赛用时
                // 优先用已确定的完赛时刻, 避免二次读到时序已被重置的计时器
                long durationMs = 0L;
                if (selfSummited)
                {
                    durationMs = session.SelfPeakMs > 0 ? session.SelfPeakMs : _gw.TimerElapsedMs;
                    // 攀爬曲线补终点: 我方登顶用权威用时收尾 (对手若已宣告登顶同样补齐)
                    session.Curves.SealSelfFinish(durationMs);
                }
                else if (session.OppPeakMs > 0)
                {
                    // 败方上报带上已知的对手完赛用时, 供云端落库为胜者用时
                    durationMs = session.OppPeakMs;
                }
                if (session.OppPeakMs > 0) session.Curves.SealOppFinish(session.OppPeakMs);
                long endElapsedMs = session.WallClockElapsedMs();
                if (string.Equals(endReason, "loser_died", StringComparison.OrdinalIgnoreCase))
                {
                    if (iWon)
                    {
                        session.AffStats.NoteOppDeath();
                        if (endElapsedMs > 0L) session.Curves.RecordOppEvent("death", endElapsedMs, session.OppBestProgress);
                    }
                    else
                    {
                        session.AffStats.NoteSelfDeath();
                        if (endElapsedMs > 0L) session.Curves.RecordSelfEvent("death", endElapsedMs, session.MyBestProgress);
                    }
                }
                // 我方分段随战报一起上送, 并附带赛中观测到的对手分段、群系代码、结束原因与锚点链权值
                List<CloudSplitDto> mySplits = PostMatchReportFactory.BuildSplitPayload(postData);
                List<CloudSplitDto> oppSplits = PostMatchReportFactory.BuildOppSplitPayload(postData);
                int[] segmentWeights = PostMatchReportFactory.BuildSegmentWeights(session.CurrentSegmentPlan, session.BuildRouteSegments());
                // RANKED 完整性摘要: 登顶完赛或存在漏洞硬证据时上送 (判负方的漏洞记录也要留档)
                MatchIntegritySummary integrity = selfSummited || ExploitGuard.HardCount > 0
                    ? _gw.AuthoritativeRunIntegrity(session.Seed, session.LevelIndex)
                    : null;
                _owner.Ladder.SubmitSignedMatchReport(new MatchReportRequest
                {
                    InviteCode = session.InviteCode,
                    OpponentSteamId = session.OpponentSteamId,
                    OpponentName = session.OpponentName,
                    OpponentElo = session.OpponentElo,
                    WinnerSteamId = winnerSteamId,
                    Seed = session.Seed,
                    LevelIndex = session.LevelIndex,
                    Ascent = session.Ascent,
                    Format = session.Format,
                    Route = session.Route,
                    DurationMs = durationMs,
                    MyProgress01 = session.MyBestProgress,
                    OppProgress01 = session.OppBestProgress,
                    IsVoid = false,
                    VoidReason = "",
                    Playstyle = session.Playstyle,
                    SeedType = postData.SeedType,
                    BiomeCode = postData.BiomeLabel ?? "",
                    EndReason = postData.EndReason ?? "",
                    SegmentWeights = segmentWeights,
                    SelfEnteredNadir = session.SelfEnteredNadir,
                    OppEnteredNadir = session.OppEnteredNadir,
                    MatchStartAtUnixMs = session.MatchStartAtUnixMs,
                    MatchElapsedMs = session.WallClockElapsedMs(),
                    MySplits = mySplits,
                    OppSplits = oppSplits,
                    MyCurve = session.Curves.ExportSelf(),
                    OppCurve = session.Curves.ExportOpp(),
                    MyEvents = session.Curves.ExportSelfEvents(),
                    OppEvents = session.Curves.ExportOppEvents(),
                    MyAffStats = session.AffStats.ExportSelf(),
                    OppAffStats = session.AffStats.ExportOpp(),
                    Integrity = integrity
                });
                ReportOutcomeToRaceServer(session, selfSummited, durationMs);
            }

            session.Notify();
        }

        // 将本局结果写入 VPS 房间 /finish, 供 Cloudflare 回查 VPS 权威快照做交叉核验:
        //   - 本机登顶: Completed + 真实用时 (与 RANKED 自带 ReportFinish 幂等同值)
        //   - 本机判负: Died (本局有死亡) 或 Aborted (投降/对手获胜), 写入本机认负硬事实
        private void ReportOutcomeToRaceServer(MatchSession session, bool selfSummited, long peakDurationMs)
        {
            try
            {
                if (session == null || string.IsNullOrEmpty(session.InviteCode)) return;
                RaceService svc = RaceService.Instance;
                if (svc == null || svc.CurrentRace == null) return;
                if (!string.Equals(svc.CurrentRace.InviteCode, session.InviteCode, StringComparison.OrdinalIgnoreCase)) return;

                string me = _gw.MySteamId;
                if (string.IsNullOrEmpty(me)) return;

                bool iWon = string.Equals(session.SettledWinnerSteamId, me, StringComparison.Ordinal);
                string resultStr;
                int deaths = session.SelfDeaths;
                long totalMs = 0;
                if (selfSummited && iWon)
                {
                    resultStr = "Completed";
                    totalMs = peakDurationMs > 0 ? peakDurationMs : session.SelfPeakMs;
                    if (totalMs <= 0) return;
                }
                else if (!iWon && deaths > 0 && !session.SelfForfeitedVoluntarily)
                {
                    resultStr = "Died";
                }
                else if (!iWon && session.SelfForfeitedVoluntarily)
                {
                    resultStr = "Aborted";
                }
                else
                {
                    // 败于对手登顶/收房超时等非主动行为: 不上报 Aborted 污染 VPS 的 finishReason
                    return;
                }

                string url = RankedRelay.SourceBase + "/ranked/races/"
                    + session.InviteCode.ToUpperInvariant() + "/finish";
                UnityWebRequest req;
                using (RankedRelay.PushRoute(true))
                {
                    req = new UnityWebRequest(url, "POST");
                }
                var payload = new Newtonsoft.Json.Linq.JObject
                {
                    ["steamId"] = me,
                    ["result"] = resultStr,
                    ["totalMs"] = totalMs,
                    ["deaths"] = deaths
                };
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(payload.ToString(Newtonsoft.Json.Formatting.None));
                req.uploadHandler = new UnityEngine.Networking.UploadHandlerRaw(bytes);
                req.downloadHandler = new UnityEngine.Networking.DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.SetRequestHeader("X-API-Key", RankedRelay.ApiKey);
                req.timeout = 6;
                svc.StartCoroutine(SendOutcomeRoutine(req));
            }
            catch (System.Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 同步结果到 VPS 房间失败 (不影响主上报): " + ex.Message);
            }
        }

        private static System.Collections.IEnumerator SendOutcomeRoutine(UnityWebRequest req)
        {
            if (req == null) yield break;
            using (req)
            {
                yield return req.SendWebRequest();
            }
        }



        // 战报已弹出后对手分段才补齐 (SPLIT / PEAK 包晚到): 就地更新快照并重绘分段表
        public static void RefreshOpponentSplitsInPostMatch(MatchSession session)
        {
            if (session == null) return;
            CsrPostMatchData data = PostMatchSnapshotStore.Last;
            if (data == null) return;
            if (!string.Equals(data.InviteCode ?? "", session.InviteCode ?? "", StringComparison.OrdinalIgnoreCase)
                || data.Seed != session.Seed) return;
            if (string.IsNullOrEmpty(session.OpponentSteamId)) return;

            try
            {
                List<SplitEntry> oppSplits = session.Splits.Export(session.OpponentSteamId);
                Dictionary<int, SplitEntry> oppByIndex = new Dictionary<int, SplitEntry>();
                for (int i = 0; i < oppSplits.Count; i++) oppByIndex[oppSplits[i].AbsoluteIndex] = oppSplits[i];

                List<BiomeSegment> segments = new List<BiomeSegment>();
                try { segments = session.BuildRouteSegments(); }
                catch { }

                // 统一按当前快照重建对手半边, 并按顺序重算单段用时
                long oppPrev = 0L;
                for (int i = 0; i < data.Splits.Count; i++)
                {
                    CsrSplitRow row = data.Splits[i];
                    if (row == null) continue;

                    int keyIndex = i;
                    if (i < segments.Count && segments[i].LastPointIdx >= 0)
                    {
                        keyIndex = segments[i].LastPointIdx;
                    }
                    else if (i < oppSplits.Count)
                    {
                        keyIndex = oppSplits[i].AbsoluteIndex;
                    }

                    SplitEntry theirs;
                    if (oppByIndex.TryGetValue(keyIndex, out theirs))
                    {
                        row.OppMs = theirs.ElapsedMs;
                        row.OppEstimated = theirs.Estimated;
                        row.OppReached = true;
                        row.OppNoCampfire = !theirs.FromCampfire || theirs.Source == SplitSource.Completion;
                    }

                    if (row.IsFinal && session.OppPeakMs > 0)
                    {
                        row.OppMs = session.OppPeakMs;
                        row.OppReached = true;
                        row.OppEstimated = false;
                        row.OppNoCampfire = true;
                    }

                    long oppBase = (string.Equals(row.Key, "NADIR", StringComparison.Ordinal) && session.OppNadirEntryMs > 0L)
                        ? session.OppNadirEntryMs : oppPrev;
                    if (string.Equals(row.Key, "NADIR", StringComparison.Ordinal)) data.OppNadirEntryMs = session.OppNadirEntryMs;
                    if (row.OppReached)
                    {
                        long seg = row.OppMs - oppBase;
                        row.OppSegMs = seg > 0 ? seg : 0L;
                        oppPrev = row.OppMs;
                    }
                    else
                    {
                        row.OppSegMs = 0L;
                    }
                }

                PostMatchReportFactory.ApplyStopFractions(data.Splits, session.CurrentSegmentPlan, session, false, true);

                if (session.OppPeakMs > 0) data.OppTotalMs = session.OppPeakMs;

                // 归档同步更新: 否则从历史回看时对手半边还是旧的
                try
                {
                    LocalReportArchive archive = LocalReportArchive.Instance;
                    if (archive != null) archive.Append(data);
                }
                catch
                {
                }

                EventBus.PublishPostMatchSplitsRepaint();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 战报对手分段刷新失败: " + ex.Message);
            }
        }

        private static string DeriveVoidCodeFallback(string reason)
        {
            string sanitized = PcsrProtocol.SanitizeVoidReason(reason ?? "");
            return sanitized.Length >= 4 ? sanitized.ToLowerInvariant() : "client_void";
        }

        private static void TryShowBehaviorToast(bool afterReport)
        {
            try
            {
                BehaviorPenaltyService svc = BehaviorPenaltyService.Instance;
                if (svc == null) return;
                BehaviorPenaltyResult r = svc.DrainPendingToast();
                if (r == null) return;
                BehaviorPenaltyToast.Enqueue(r, afterReport ? BehaviorPenaltyToast.DefaultStartDelaySeconds : 0f);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 行为惩罚提示展示失败 (可忽略): " + ex.Message);
            }
        }

        // 取走本局真实突破的 PB 并交给 toast 播放
        // afterReport: 战报已经占屏时顺延 3 秒, 避免 PB 条和 ELO 滚动抢视线
        private static void TryShowPbToast(bool afterReport, System.Collections.Generic.List<PbBreakage> breaks)
        {
            if (breaks == null || breaks.Count == 0) return;

            // 配置关闭时只丢掉展示, 不要把队列留在原地导致下一局误弹
            bool enabled = PeakCSR.Plugin.Instance == null
                || PeakCSR.Plugin.Instance.EnablePbToast == null
                || PeakCSR.Plugin.Instance.EnablePbToast.Value;
            if (!enabled) return;

            PbBreakToast.EnqueueAll(breaks, afterReport ? PbBreakToast.DefaultStartDelaySeconds : 0f);
        }

        // PB 采集与本地战报归档 (单独的副作用入口)
        private static void PersistPostMatch(CsrPostMatchData data)
        {
            if (data == null) return;

            try
            {
                PersonalBestService pbService = PersonalBestService.Instance;
                if (pbService != null) pbService.ObservePostMatch(data);
            }
            catch (System.Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] PB 采集失败 (不影响结算): " + ex.Message);
            }

            try
            {
                LocalReportArchive archive = LocalReportArchive.Instance;
                if (archive != null) archive.Append(data);
            }
            catch (System.Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 战报归档失败 (不影响结算): " + ex.Message);
            }
        }

        // 作废后把房间收起来, 杜绝"公开房残留 1/2 等待中"被第三方插进来。
        // 关键点: 掉线时我们通常已经没法和 RANKED 服务端通话了, 这里的操作必须全部容错,
        // 任何一步失败都不能影响本地已经把本局判成作废这件事。
        private void RetireVoidLobby(MatchSession session)
        {
            try
            {
                // 服务不可用/拿不到房间时直接退出, 但不清 RetireLobbyAt:
                // 由 ConnectivityGuardian.TickRetireLobby 的可用性检查前移来保证下次再试
                if (_gw.ServiceAvailable == false)
                {
                    PcsrLog.LogWarning("[PeakCSR] 作废局收尾暂不可用 (服务未就绪)，稍后重试。");
                    session.RetireLobbyAt = Time.realtimeSinceStartup + MatchSession.VoidRetryIntervalSeconds;
                    return;
                }
                RankedPeak.Services.RaceInfo race = _gw.CurrentRace;
                if (race == null)
                {
                    PcsrLog.LogWarning("[PeakCSR] 作废局收尾时拿不到房间快照，稍后重试。");
                    session.RetireLobbyAt = Time.realtimeSinceStartup + MatchSession.VoidRetryIntervalSeconds;
                    return;
                }

                // 已经结束的房间 RANKED 自己会收走, 不必重复操作
                if (race.Status == "finished")
                {
                    session.RetireLobbyAt = -1f;
                    return;
                }

                // 第一步: 房主把公开房改成私密。
                // 即便退出后房间暂时只剩 1 人, 也不会出现在大厅列表里被第三方捡走。
                // 只有房主能改配置, 加入方这里会静默失败, 这正是期望行为。
                if (_gw.IsHost)
                {
                    try
                    {
                        _gw.SetPublic(false, err =>
                        {
                            PcsrLog.LogInfo("[PeakCSR] 作废局公开房已置为私密: " + err);
                        });
                    }
                    catch (System.Exception ex)
                    {
                        PcsrLog.LogWarning("[PeakCSR] 作废局置私密失败: " + ex.Message);
                    }
                }

                // 第二步: 预约延迟退出, 让服务端把本机标记 removed。
                // 人数归零后房间由服务端回收, 不会长期挂在列表上。
                // 不立刻退是为了先让 VOID 协议走完 socket, 否则对手收不到通知只能干等观察窗。
                session.RetireLobbyAt = Time.realtimeSinceStartup + MatchSession.VoidBroadcastGraceSeconds;
                PcsrLog.LogInfo("[PeakCSR] 作废局将在 " + MatchSession.VoidBroadcastGraceSeconds + "s 后退出房间。");
            }
            catch (System.Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 作废局房间收尾异常: " + ex.Message);
            }
        }
    }
}
