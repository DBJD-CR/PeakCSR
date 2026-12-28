using System;
using RankedPeak.Live;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 实时协议消息派发 (原 OnLiveChatReceived 的 Split('|') 分支链 => 强类型路由)
    // 负责: 来源校验、投票/分段/登顶/阵亡/退出/投降/握手包分派
    public sealed class MatchPacketRouter
    {
        private readonly MatchCoordinator _owner;

        public MatchPacketRouter(MatchCoordinator owner)
        {
            _owner = owner;
        }

        // 对手身份是否已经锁定: 锁定后不再接受任何其它 SteamId 的握手包
        //
        // 判据: 对手已完成握手校验, 或者本局已经越过"等人"阶段真正开打
        public static bool IsOpponentIdentityLocked(MatchSession s)
        {
            if (s == null) return false;
            if (string.IsNullOrEmpty(s.OpponentSteamId)) return false;
            if (s.OpponentVerified) return true;
            return s.State == CsMatchState.LoadingLevel
                || s.State == CsMatchState.Countdown
                || s.State == CsMatchState.Running
                || s.State == CsMatchState.Finished;
        }

        public void OnLiveChatReceived(ChatEntry entry)
        {
            MatchSession s = _owner.CurrentSession;
            if (s == null) return;
            if (entry == null || string.IsNullOrEmpty(entry.Body)) return;
            if (!entry.Body.StartsWith(PcsrProtocol.PacketPrefix, StringComparison.Ordinal)) return;
            if (entry.Mine) return;
            // 道具燃料/观战分段快照/开局宝石同步仅供观战显示, 由独立订阅器处理, 绝不进入选手对战状态机/握手分支
            if (entry.Body.StartsWith(PcsrProtocol.PacketPrefix + "FUEL|", System.StringComparison.Ordinal)
                || entry.Body.StartsWith(PcsrProtocol.PacketPrefix + "SPLIT_Q", System.StringComparison.Ordinal)
                || entry.Body.StartsWith(PcsrProtocol.PacketPrefix + "SPLIT_DUMP|", System.StringComparison.Ordinal)
                || entry.Body.StartsWith(PcsrProtocol.PacketPrefix + "SEEDTYPE", System.StringComparison.Ordinal)) return;

            // 包能到就证明对端装了 PCSR 且实时通道是通的
            // 这条存活证据与"本地能否解析"解耦
            s.OpponentLastPacketAt = Time.realtimeSinceStartup;
            s.EverReceivedPcsrPacket = true;

            PcsrPacket packet;
            if (!PcsrProtocol.TryDecode(entry.Body, out packet))
            {
                // 只影响语义解析, 不影响存活判定; 打出来便于发现版本/字段漂移
                PcsrLog.LogWarning("[PeakCSR] 收到无法解析的 PCSR 包 (仍按存活证据处理): " + entry.Body);
                return;
            }

            // 存活探测: 只刷新上方已记录的时间戳, 不回包
            if (packet.Kind == PcsrPacketKind.Ping)
            {
                return;
            }

            // 来源校验: 有结算副作用的包必须是当前对手发出的
            //
            // 必要性: PCSR 的 PEAK/DIED/VOID/FORFEIT 都会直接驱动结算。
            // 若不校验来源, 房间里任何一方(包括作废房残留、换图过渡期的旧连接)
            // 都能替对手"宣告"结果, 最典型的是必输时发一条 VOID 让本局作废。
            //
            // 安全边界:
            //   1) SteamId 由服务端写入消息体, 客户端无法伪造发送者
            //   2) 握手包(SYN/ACK/Unknown)与 PING 不参与校验: 握手正是用来确立
            //      OpponentSteamId 的, 此时它可能为空或还是上一任对手
            //   3) 换图过渡期放宽: 那时新旧房间的包会短暂交错
            //   4) 丢弃的后果是"该分支不触发", 即退化为改动前的行为, 不会误结算
            //   5) entry.SteamId 为空时不做判定, 避免老客户端/服务端字段缺失时误杀
            bool isHandshakeOrPing = packet.Kind == PcsrPacketKind.Syn
                || packet.Kind == PcsrPacketKind.Ack
                || packet.Kind == PcsrPacketKind.Unknown;
            if (!isHandshakeOrPing
                && !string.IsNullOrEmpty(entry.SteamId)
                && !string.IsNullOrEmpty(s.OpponentSteamId)
                && !s.SwitchingRerollRoom
                && !s.RerollMigrating
                && !string.Equals(entry.SteamId, s.OpponentSteamId, System.StringComparison.Ordinal))
            {
                PcsrLog.LogWarning("[PeakCSR] 丢弃来源不符的协议包: 类型=" + packet.Kind
                    + " 期望=" + s.OpponentSteamId + " 实际=" + entry.SteamId
                    + " (房间 " + s.InviteCode + ")");
                return;
            }

            // 赛前或赛中双人投票 (换图 / 平局共用流程)
            if (packet.Kind == PcsrPacketKind.VoteReq)
            {
                _owner.Votes.OnRemoteRequest(s, PairVoteKind.Reroll, packet.Seed, packet.LevelIndex, packet.Route);
                return;
            }
            if (packet.Kind == PcsrPacketKind.VoteNo)
            {
                _owner.Votes.OnRemoteDecline(s, PairVoteKind.Reroll);
                return;
            }
            if (packet.Kind == PcsrPacketKind.VoteYes)
            {
                _owner.Votes.OnRemoteAccept(s, PairVoteKind.Reroll, packet.Seed, packet.LevelIndex, packet.Route);
                return;
            }
            if (packet.Kind == PcsrPacketKind.DrawReq)
            {
                _owner.Votes.OnRemoteRequest(s, PairVoteKind.Draw, 0, 0, 0);
                return;
            }
            if (packet.Kind == PcsrPacketKind.DrawNo)
            {
                _owner.Votes.OnRemoteDecline(s, PairVoteKind.Draw);
                return;
            }
            if (packet.Kind == PcsrPacketKind.DrawYes)
            {
                _owner.Votes.OnRemoteAccept(s, PairVoteKind.Draw, 0, 0, 0);
                return;
            }

            if (packet.Kind == PcsrPacketKind.RerollReady
                || packet.Kind == PcsrPacketKind.RerollRoom)
            {
                if (DiagOnce.First("reroll.legacy_packet"))
                {
                    PcsrLog.LogInfo("[PeakCSR] 收到旧版换图握手包 (" + packet.Kind + ")，新流程已不再使用，忽略。");
                }
                return;
            }

            // 对手的篝火分段打卡: 即使本局已结算 (战报已弹出) 也要收, 用来补齐战报分段
            if (packet.Kind == PcsrPacketKind.Split)
            {
                if (packet.HasSplit && s.State != CsMatchState.Idle)
                {
                    s.NoteOpponentSplit(packet.SplitIndex, packet.SplitMs, packet.SplitKey);
                }
                return;
            }

            // 对手交付信物进入天底: 以精确入口时刻完成主山末段
            if (packet.Kind == PcsrPacketKind.NadirEnter)
            {
                if (packet.HasNadirMs && s.State != CsMatchState.Idle)
                {
                    s.NoteOpponentNadirEntry(packet.NadirMs);
                }
                return;
            }

            // 对手宣告登顶: 记录用时, 胜负交给 ArbitratePeak 统一裁定
            // 只有本地比赛真的跑起来 (Running) 才允许它参与裁定
            // 赛前状态收到 PEAK 只做记录, 由 TickActiveSession 在进入 Running 后统一裁决
            if (packet.Kind == PcsrPacketKind.Peak)
            {
                if (packet.HasPeakMs)
                {
                    if (s.State != CsMatchState.Finished && !s.OutcomeDecided)
                    {
                        PcsrLog.LogInfo("[PeakCSR] 收到对手登顶宣告: " + s.OpponentName + " 用时 " + packet.PeakMs + "ms (当前状态 " + s.State + ")。");
                        s.NoteOpponentPeak(packet.PeakMs, packet.HasEnteredNadir && packet.EnteredNadir);
                        if (s.State == CsMatchState.Running)
                        {
                            _owner.Settlement.ArbitratePeak(s);
                        }
                        else
                        {
                            PcsrLog.LogInfo("[PeakCSR] 本地比赛尚未进入 Running，PEAK 仅记录不裁定，稍后统一仲裁。");
                        }
                    }
                    else
                    {
                        // 本局已结算 (战报已弹出): 迟到的 PEAK 不再参与改判, 只补战报里的对手终段
                        s.NoteOpponentPeakForPostMatch(packet.PeakMs, packet.HasEnteredNadir && packet.EnteredNadir);
                    }
                }
                return;
            }

            // 对手宣告本局作废 (掉线等无法确认结果的情况)
            // 立刻跟进作废, 不必干等观察窗到期
            if (packet.Kind == PcsrPacketKind.Void)
            {
                if (s.State != CsMatchState.Idle && !s.MatchVoided)
                {
                    string peerVoidCode = packet.VoidReason ?? "";
                    bool isExploitVoid = !string.IsNullOrEmpty(peerVoidCode)
                        && peerVoidCode.StartsWith("exploit:", StringComparison.OrdinalIgnoreCase);
                    if (isExploitVoid)
                    {
                        string kinds = peerVoidCode.Substring(8);
                        PcsrLog.LogWarning("[PeakCSR] 收到对手漏洞作废协议，本局同步作废: " + kinds);
                        string tip = CsrLoc.T("chat.void.exploit_win", s.OpponentName,
                            IntegrityReasonLabels.DescribeList(kinds, "+", CsrLoc.Current == CsrLanguage.ZhCn));
                        try { _owner.Gateway.PushSystemChat(tip); } catch { }
                        _owner.Settlement.ConcludeVoid(s, tip, "opponent_exploit:" + kinds);
                    }
                    else if (!string.IsNullOrEmpty(peerVoidCode) && peerVoidCode != "client_void")
                    {
                        PcsrLog.LogWarning("[PeakCSR] 收到对手的作废协议 (" + peerVoidCode + ")，本局同步作废。");
                        _owner.Settlement.ConcludeVoid(s,
                            CsrLoc.T("report.void.opp_prefix") + ReportReasonText.DescribeVoidReason(peerVoidCode), peerVoidCode);
                    }
                    else
                    {
                        PcsrLog.LogWarning("[PeakCSR] 收到对手的作废协议，本局同步作废。");
                        _owner.Settlement.ConcludeVoid(s, CsrLoc.T("status.void_opp_dc", s.OpponentName), "opp_disconnect");
                    }
                }
                return;
            }

            // 对手阵亡宣告: 本局禁止复活时, 阵亡等同判负, 我方立即判胜
            if (packet.Kind == PcsrPacketKind.Died)
            {
                s.NoteOpponentDied(packet.Deaths);
                if (s.State != CsMatchState.Finished && s.State != CsMatchState.Idle && !s.MatchVoided)
                {
                    PcsrLog.LogInfo("[PeakCSR] 对手阵亡，本局判胜。");
                    // 先播报再结算: 结算后 State=Finished 会跳过后续 Sync 的播报分支
                    s.AnnounceOpponentElimination("loser_died");
                    _owner.Settlement.ConcludeMatch(s, true, CsrLoc.T("status.win.opp_died", s.OpponentName), "loser_died");
                }
                return;
            }

            // 对手主动退出对局 (ESC 返回主菜单): 这是确定性证据, 等同于认输
            // 与掉线的本质区别: 只有玩家真的点了"确认退出"才会发出这个包
            if (packet.Kind == PcsrPacketKind.Leave)
            {
                if (s.State != CsMatchState.Finished && s.State != CsMatchState.Idle && !s.MatchVoided)
                {
                    PcsrLog.LogInfo("[PeakCSR] 对手主动退出对局 (LEAVE)，判定我方胜利。");
                    _owner.Gateway.PushSystemChat(CsrLoc.T("chat.leave.opp", s.OpponentName));
                    // 标记对手落败播报已出, 避免后续快照把它再播成"阵亡"
                    s.OppDnfAnnounced = true;
                    _owner.Settlement.ConcludeMatch(s, true, CsrLoc.T("status.win.opp_left", s.OpponentName), "loser_left");
                }
                return;
            }

            // 对手主动投降: 直接判我方胜利
            if (packet.Kind == PcsrPacketKind.Forfeit)
            {
                if (s.State != CsMatchState.Finished && s.State != CsMatchState.Idle)
                {
                    s.OppForfeitReceived = true;
                    PcsrLog.LogInfo("[PeakCSR] 收到对手投降协议，本局判胜。");
                    _owner.Gateway.PushSystemChat(CsrLoc.T("chat.forfeit.opp", s.OpponentName));
                    // 标记对手落败播报已出, 避免后续快照把它再播成"阵亡"
                    s.OppDnfAnnounced = true;
                    _owner.Settlement.ConcludeMatch(s, true, CsrLoc.T("status.win.opp_forfeit", s.OpponentName), "loser_forfeit");
                }
                return;
            }

            // 握手同步: 只按包种类判定
            bool isHandshakePacket = packet.Kind == PcsrPacketKind.Syn
                || packet.Kind == PcsrPacketKind.Ack
                || packet.Kind == PcsrPacketKind.Unknown;
            if (isHandshakePacket)
            {
                // ===== 对手身份锁定 (安全级) =====
                bool fromKnownOpponent = string.IsNullOrEmpty(entry.SteamId)
                    || string.IsNullOrEmpty(s.OpponentSteamId)
                    || string.Equals(entry.SteamId, s.OpponentSteamId, StringComparison.Ordinal);

                if (!fromKnownOpponent && IsOpponentIdentityLocked(s))
                {
                    string intruderKey = "match.intruder." + entry.SteamId;
                    if (DiagOnce.First(intruderKey))
                    {
                        PcsrLog.LogWarning("[PeakCSR] 丢弃第三方握手包: 本局对手已确立为 "
                            + PcsrDisplayName.ForLog(s.OpponentSteamId, s.OpponentName)
                            + "，但收到来自 " + PcsrDisplayName.ForLog(entry.SteamId, entry.Name)
                            + " 的 " + packet.Kind + " 包 (房间 " + s.InviteCode
                            + ")，该玩家可能是观战者误点了匹配，已忽略。");
                    }
                    _owner.Gateway.PushSystemChat(CsrLoc.T("chat.intruder_ignored"));
                    return;
                }

                if (packet.HasElo && packet.OpponentElo > 0)
                {
                    int clamped = packet.OpponentElo;
                    if (clamped < 100) clamped = 100;
                    if (clamped > 5000) clamped = 5000;
                    s.OpponentElo = clamped;
                }
                // 双向校验, 不区分房主或加入方
                if (packet.HasRatedFlag && s.IsRatedMatch != packet.RatedFlag)
                {
                    PcsrLog.LogWarning("[PeakCSR] 计分设置不一致 (本机=" + s.IsRatedMatch
                        + ", 对手=" + packet.RatedFlag + "), 本局按不计分处理。");
                    s.IsRatedMatch = false;
                    _owner.Gateway.PushSystemChat(CsrLoc.T("chat.rated.mismatch"));
                    _owner.NotifyStateChanged();
                }

                // 玩法维度双向校验: 不一致说明碰到了别的玩法房间 (或被伪造),
                // 无法按同一规则结算, 直接降级不计分
                if (packet.HasPlaystyle && s.Playstyle != packet.Playstyle)
                {
                    PcsrLog.LogWarning("[PeakCSR] 玩法设置不一致 (本机=" + s.Playstyle
                        + ", 对手=" + packet.Playstyle + "), 本局按不计分处理。");
                    s.IsRatedMatch = false;
                    _owner.Gateway.PushSystemChat(CsrLoc.T("chat.playstyle.mismatch"));
                    _owner.NotifyStateChanged();
                }

                // 自定义规则双端印证: 对手看到房间带自定义规则时, 本端立刻跟着降级
                if (packet.HasDirtyRulesFlag && packet.DirtyRulesFlag && s.DowngradeToUnrated(CsrLoc.T("custom_rules.opp_reported")))
                {
                    PcsrLog.LogWarning("[PeakCSR] 对手报告本局房间带自定义规则，本局强制改为不计分。");
                    _owner.Gateway.PushSystemChat(CsrLoc.T("chat.custom_rules.opp_dirty"));
                    _owner.NotifyStateChanged();
                }

                // 换图重开的事后校验: 期望对手不符就退房重排
                if (!string.IsNullOrEmpty(entry.SteamId)
                    && _owner.RejectMismatchedOpponent(s, entry.SteamId))
                {
                    _owner.DropMismatchedRematchRoom(s);
                    return;
                }

                // 身份赋值只允许在"尚未确立"时发生, 否则等于把对手换掉
                if (!IsOpponentIdentityLocked(s))
                {
                    if (!string.IsNullOrEmpty(entry.SteamId))
                    {
                        s.OpponentSteamId = entry.SteamId;
                    }
                }
                if (!string.IsNullOrEmpty(entry.Name)
                    && string.Equals(entry.SteamId, s.OpponentSteamId, StringComparison.Ordinal))
                {
                    // 展示名必须 PCSR 昵称优先, 不能因握手包带的 Steam 名把 SessionRaceSync 已解析好的昵称覆盖回去
                    s.OpponentName = PcsrDisplayName.Resolve(s.OpponentSteamId, entry.Name);
                }
                else if (string.IsNullOrEmpty(s.OpponentName) && !string.IsNullOrEmpty(s.OpponentSteamId))
                {
                    s.OpponentName = PcsrDisplayName.Resolve(s.OpponentSteamId, "");
                }

                // 算分基数以云端档案为准, 但缓存必须新鲜
                if (!string.IsNullOrEmpty(s.OpponentSteamId) && _owner.Ladder != null)
                {
                    bool cacheFresh = _owner.Ladder.IsOpponentProfileFresh(s.OpponentSteamId);
                    CloudProfile cloudOpp = cacheFresh ? _owner.Ladder.CachedProfile(s.OpponentSteamId) : null;
                    if (cloudOpp != null && cloudOpp.Elo > 0)
                    {
                        int cloudElo = cloudOpp.Elo;
                        if (cloudElo < 100) cloudElo = 100;
                        if (cloudElo > 5000) cloudElo = 5000;
                        if (cloudElo != s.OpponentElo)
                        {
                            PcsrLog.LogInfo("[PeakCSR] 对手算分基数以云端档案为准: 自报 "
                                + s.OpponentElo + " -> 云端 " + cloudElo);
                            s.OpponentElo = cloudElo;
                        }

                        // 无论 ELO 缓存是否新鲜 (ELO 可能在别处预热过但昵称缺失), 只要缓存里没有 PCSR 昵称就补拉一次昵称
                        bool needNickRefresh = cloudOpp == null || string.IsNullOrWhiteSpace(cloudOpp.Nickname);
                        if (needNickRefresh && !s.OpponentCloudEloRequested)
                        {
                            s.OpponentCloudEloRequested = true;
                            string requestSteamId = s.OpponentSteamId;
                            _owner.Ladder.RequestProfile(requestSteamId, p =>
                            {
                                MatchSession cur = _owner.CurrentSession;
                                if (p == null || cur == null) return;
                                if (!string.Equals(cur.OpponentSteamId, requestSteamId, StringComparison.Ordinal)) return;
                                if (!string.IsNullOrEmpty(p.Nickname))
                                {
                                    string oldName = cur.OpponentName;
                                    cur.OpponentName = p.Nickname;
                                    RefreshStatusNameIfCurrent(cur, oldName, p.Nickname);
                                }
                                if (p.Elo <= 0) { _owner.NotifyStateChanged(); return; }
                                if (cur.OpponentVerified && cur.State != CsMatchState.WaitingOpponent) { _owner.NotifyStateChanged(); return; }
                                int cloudElo = p.Elo;
                                if (cloudElo < 100) cloudElo = 100;
                                if (cloudElo > 5000) cloudElo = 5000;
                                cur.OpponentElo = cloudElo;
                                PcsrLog.LogInfo("[PeakCSR] 对手云端档案已刷新, 算分基数取云端值 " + cloudElo + "。");
                                _owner.NotifyStateChanged();
                            });
                        }
                    }

                    bool wasVerified = s.OpponentVerified;
                    s.OpponentVerified = true;

                    if (packet.Kind == PcsrPacketKind.Syn)
                    {
                        _owner.Handshake.SendHandshakePacket(s, "ACK");
                        s.HandshakeAcked = true;
                    }
                    else if (packet.Kind == PcsrPacketKind.Ack)
                    {
                        s.HandshakeAcked = true;
                    }

                    // 对端支持存活探测时才启用严格判定
                    if (packet.HasPingCap) s.OpponentPingCapable = true;

                    // 版本协商: 协议版本 + 模组版本都必须过闸才允许开赛
                    // 协议不一致时字段布局不同, 位掩码解析会错位, 所以不管计分与否都拦
                    s.OpponentProtocolVersionKnown = true;
                    s.OpponentProtocolVersion = packet.ProtocolVersion;
                    if (!string.IsNullOrEmpty(packet.PluginVersion))
                    {
                        s.OpponentPluginVersionKnown = true;
                        s.OpponentPluginVersion = PcsrVersionGate.Sanitize(packet.PluginVersion);
                    }
                    // 对手转发的云端下限: 本机拿不到云端数据时靠它兜底
                    s.OpponentMinSupported = PcsrVersionGate.Sanitize(packet.MinSupported);
                    _owner.Gates.EvaluateVersionGate(s);

                    // 模组集合规复判: 只在本端用"我自己的白名单"复核对手自报的违规清单
                    // 对手改客户端让自己"总是通过"是无效的, 因为判定发生在这里
                    if (packet.HasModViolations)
                    {
                        s.OpponentModViolationsKnown = true;
                        s.OpponentModViolations = packet.ModViolations ?? "";
                    }
                    _owner.Gates.EvaluateModSetGate(s);

                    if (!wasVerified)
                    {
                        PcsrLog.LogInfo("[PeakCSR] 对手握手校验成功: " + s.OpponentName + " (ELO: " + s.OpponentElo + ")");
                        if (s.State == CsMatchState.WaitingOpponent)
                        {
                            s.StatusMessage = CsrLoc.T("status.matched_starting", s.OpponentName, s.OpponentElo);
                        }
                        _owner.NotifyStateChanged();
                    }
                }
            }
        }

        // 昵称异步拉回来后, 同步替换已经写入 StatusMessage 里的旧 Steam 名 (如 "已匹配对手 <Steam名>")
        private static void RefreshStatusNameIfCurrent(MatchSession s, string oldName, string newName)
        {
            if (s == null || string.IsNullOrEmpty(oldName) || string.IsNullOrEmpty(newName)) return;
            if (string.Equals(oldName, newName, StringComparison.Ordinal)) return;
            if (!string.IsNullOrEmpty(s.StatusMessage))
            {
                s.StatusMessage = MapRevealMask.ReplaceToken(s.StatusMessage, oldName, newName);
            }
        }
    }
}
