using System;
using System.Collections.Generic;
using PeakCSR.Practice;
using UnityEngine;

namespace PeakCSR
{
    // 排队前门禁 + 开赛阻断闸门判定 (版本 / 模组)
    // 负责: 排队前置检查、版本一致性闸门、模组集合规闸门、阻断原因合成
    public sealed class MatchGateEvaluator
    {
        private readonly MatchCoordinator _owner;

        // 本机云端下限的最近一次已知值, 用于判断"云端数据到货"
        private string _lastKnownCloudMin = null;

        public MatchGateEvaluator(MatchCoordinator owner)
        {
            _owner = owner;
        }

        // 排队前置版本拦截: 版本过低时给出提示并返回 true
        public bool BlockedByOutdatedVersion()
        {
            LadderSyncService ladder = _owner.Ladder;
            if (ladder == null) return false;
            string reason = ladder.BlockReasonForQueue();
            if (string.IsNullOrEmpty(reason)) return false;
            _owner.PublishIdleStatus(reason);
            PcsrLog.LogWarning("[PeakCSR] 版本过低，已阻止联机: " + reason);
            return true;
        }

        // 排队前置"观战/在局"门禁
        public bool BlockedBySpectatingOrInMatch()
        {
            try
            {
                MatchSession cur = _owner.CurrentSession;

                // 同一进程同时只能有一局: 本机会话已在实打实的对局阶段就不要再开新的
                // 这一条比观战判定更硬, 先判它: 正在跑图的会话绝不允许被新匹配顶掉
                if (cur != null
                    && (cur.State == CsMatchState.LoadingLevel
                        || cur.State == CsMatchState.Countdown
                        || cur.State == CsMatchState.Running))
                {
                    string reason = CsrLoc.T("status.blocked_in_match");
                    _owner.PublishIdleStatus(reason);
                    PcsrLog.LogWarning("[PeakCSR] 排队前检测到本机已有进行中的对局 (状态 " + cur.State
                        + "，房间=" + cur.InviteCode + ")，已拒绝本次排队。");
                    return true;
                }

                // 纯观战 / 旁观别人的局: 本机没有参赛资格
                //
                // 例外: 自己那一局已经结算完 (Finished), 只是跑完顺手转了观战,
                // 这时点"再来一局"放行, 否则玩家会被自己的观战态锁死
                if (PcsrLiveRaceGate.IsWatchingOthers()
                    && !(cur != null && cur.State == CsMatchState.Finished))
                {
                    string reason = CsrLoc.T("status.blocked_spectating");
                    _owner.PublishIdleStatus(reason);
                    PcsrLog.LogWarning("[PeakCSR] 排队前检测到本机正在观战，已拒绝本次排队"
                        + " (观战态不能同时参赛)。");
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                // 判定本身出错时放行: 宁可漏拦一次, 也不要让正常匹配进不去
                PcsrLog.LogWarning("[PeakCSR] 观战/在局闸门判定异常 (放行): " + ex.Message);
                return false;
            }
        }

        // 排队前置场景门禁
        //
        // 处理: 只拒绝这一次排队, 不替玩家退出当前地图
        // 返回 true 表示已拦截, 调用方必须立即返回
        public bool BlockedByForeignScene()
        {
            try
            {
                if (!MatchTeardownService.IsInMatchScene()) return false;
                // 已经在 PCSR 对局里: 这不是"从原版模式偷跑", 交给正常流程
                if (PcsrLiveRaceGate.IsPcsrRoom()) return false;

                string scene = "";
                try { scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? ""; }
                catch { }

                string reason = CsrLoc.T("status.blocked_foreign_scene");
                _owner.PublishIdleStatus(reason);
                try { _owner.Gateway.PushSystemChat(reason); } catch { }
                PcsrLog.LogWarning("[PeakCSR] 排队前检测到本机仍停留在对局地图场景 [" + scene
                    + "]，已拒绝本次排队。玩家需要自己返回主菜单后再匹配"
                    + " (否则本局无法重载到新地图)。");
                return true;
            }
            catch (Exception ex)
            {
                // 判定本身出错时放行: 宁可漏拦一次, 也不要让正常匹配进不去
                PcsrLog.LogWarning("[PeakCSR] 场景门禁判定异常 (放行): " + ex.Message);
                return false;
            }
        }

        // 排队前置练习/离线门禁:
        // 练习态或 Photon 离线/未连接时，建房/加房 HTTP 能成功但永远进不了图
        public bool BlockedByPracticeOrOffline()
        {
            try
            {
                PracticeCoordinator pc = PracticeCoordinator.Instance;
                if (pc != null && pc.IsActive)
                {
                    string reason = CsrLoc.T("status.blocked_practicing");
                    _owner.PublishIdleStatus(reason);
                    PcsrLog.LogWarning("[PeakCSR] 练习模式进行中，已拒绝本次排队。");
                    return true;
                }
                if (pc != null && pc.IsRestoringOnline)
                {
                    string reason = CsrLoc.T("status.restoring_online");
                    _owner.PublishIdleStatus(reason);
                    PcsrLog.LogWarning("[PeakCSR] 正在恢复在线连接，已拒绝本次排队。");
                    return true;
                }
                if (Photon.Pun.PhotonNetwork.OfflineMode || !Photon.Pun.PhotonNetwork.IsConnected)
                {
                    string reason = CsrLoc.T("status.blocked_offline");
                    _owner.PublishIdleStatus(reason);
                    try { _owner.Gateway.PushSystemChat(reason); } catch { }
                    PcsrLog.LogWarning("[PeakCSR] Photon 离线/未连接，已拒绝本次排队"
                        + " (OfflineMode=" + Photon.Pun.PhotonNetwork.OfflineMode
                        + " IsConnected=" + Photon.Pun.PhotonNetwork.IsConnected + ")。");
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                // 判定本身出错时放行: 宁可漏拦一次, 也不要让正常匹配进不去
                PcsrLog.LogWarning("[PeakCSR] 练习/离线门禁判定异常 (放行): " + ex.Message);
                return false;
            }
        }

        // 排队前置模组门禁: 发现不在白名单的模组时给出提示并返回 true
        public bool BlockedByUnallowedMods(bool rated)
        {
            if (!rated) return false;

            List<ModViolation> violations;
            if (!ModGateService.HasConfirmedViolations(out violations)) return false;

            string detail = ModSetGuard.Describe(violations, 3);
            string reason = CsrLoc.T("status.mod_block", detail);
            _owner.PublishIdleStatus(reason);
            PcsrLog.LogWarning("[PeakCSR] 模组门禁拦截排队: " + detail
                + " (已加载 " + ModGateService.LoadedModCount + " 个插件, 违规 " + violations.Count + " 个)");
            return true;
        }

        // ===== 版本一致性闸门 =====
        // 每次握手包都重算, 只在判定结论变化时才提示
        public void EvaluateVersionGate(MatchSession s)
        {
            if (s == null) return;
            try
            {
                // 对手握手信息还没到: 手上只有默认值, 任何判定都是假的
                // 三个信号任一成立即视为"已收到过握手包"
                bool handshakeSeen = s.OpponentPluginVersionKnown
                    || s.OpponentProtocolVersionKnown
                    || !string.IsNullOrEmpty(s.OpponentPluginVersion);
                if (!handshakeSeen) return;

                string myCloudMin = _owner.Ladder != null ? _owner.Ladder.MinSupported : "";
                string effectiveMin = PcsrVersionGate.ResolveEffectiveMin(
                    myCloudMin, s.OpponentPluginVersion, s.OpponentMinSupported);
                s.EffectiveMinSupported = effectiveMin;

                // 版本一致性恒为强制: 允许跨版本开赛会让不同步的赛制与反作弊逻辑混进排位
                PcsrVersionVerdict verdict = PcsrVersionGate.Evaluate(
                    Plugin.PluginVersion,
                    s.OpponentPluginVersion,
                    s.OpponentPluginVersionKnown,
                    PcsrProtocol.CurrentProtocolVersion,
                    s.OpponentProtocolVersion,
                    false,
                    effectiveMin);

                s.VersionVerdict = verdict;
                s.ProtocolMismatch = verdict == PcsrVersionVerdict.ProtocolMismatch;

                if (PcsrVersionGate.AllowsStart(verdict))
                {
                    // 之前被拦过、现在恢复了 (对手升级/换人): 复位开赛状态
                    if (!string.IsNullOrEmpty(s.VersionBlockReason))
                    {
                        string staleBlock = s.VersionBlockReason;
                        s.VersionBlockReason = "";
                        s.HostStartRequested = false;
                        s.StartCountdownUntil = -1f;
                        s.LastCountdownShown = -1f;
                        s.StartAttempts = 0;
                        s.StartAttemptAt = -1f;
                        // 版本阻塞解除后, 合成闸门要跟着重算
                        RecomputeBlockReason(s);
                        // 状态栏也要跟着复位
                        if (string.IsNullOrEmpty(s.BlockReason)
                            && string.Equals(s.StatusMessage, staleBlock, StringComparison.Ordinal))
                        {
                            s.StatusMessage = "";
                            _owner.RefreshQueueStatusText(s);
                        }
                        PcsrLog.LogInfo("[PeakCSR] 版本已恢复一致，重新进入开赛流程。");
                        _owner.NotifyStateChanged();
                    }
                    else
                    {
                        s.VersionBlockReason = "";
                        RecomputeBlockReason(s);
                    }
                    // 开关关掉后放行了不同版本: 照样降级不计分, 避免旧实现污染 ELO
                    if (verdict == PcsrVersionVerdict.Bypassed && s.IsRatedMatch
                        && !string.Equals(PcsrVersionGate.Sanitize(Plugin.PluginVersion),
                                          PcsrVersionGate.Sanitize(s.OpponentPluginVersion),
                                          StringComparison.Ordinal))
                    {
                        s.IsRatedMatch = false;
                        PcsrLog.LogWarning("[PeakCSR] 版本不一致但已放行 (开关关闭), 本局降级为不计分。"
                            + " 本机=" + Plugin.PluginVersion + " 对手=" + s.OpponentPluginVersion);
                        _owner.Gateway.PushSystemChat(CsrLoc.T("chat.rated.mismatch"));
                        _owner.NotifyStateChanged();
                    }
                    return;
                }

                string reason = verdict.ToStatusText(
                    Plugin.PluginVersion, s.OpponentPluginVersion, effectiveMin,
                    PcsrProtocol.CurrentProtocolVersion, s.OpponentProtocolVersion);
                if (s.VersionBlockReason == reason) return;

                s.VersionBlockReason = reason;
                RecomputeBlockReason(s);
                s.StatusMessage = reason;
                PcsrLog.LogWarning("[PeakCSR] 版本闸门拦截开赛: " + reason
                    + " 本机=" + Plugin.PluginVersion
                    + " 对手=" + s.OpponentPluginVersion
                    + " 下限=" + (string.IsNullOrEmpty(effectiveMin) ? "-" : effectiveMin)
                    + " (本机云端=" + (string.IsNullOrEmpty(myCloudMin) ? "-" : myCloudMin)
                    + " 对手转发=" + (string.IsNullOrEmpty(s.OpponentMinSupported) ? "-" : s.OpponentMinSupported) + ")"
                    + " 协议 本机=" + PcsrProtocol.CurrentProtocolVersion
                    + " 对手=" + s.OpponentProtocolVersion);
                _owner.Gateway.PushSystemChat(reason);
                _owner.NotifyStateChanged();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 版本闸门判定异常: " + ex.Message);
            }
        }

        // 版本闸门复检
        //
        // 触发条件: 本机云端下限发生变化 (从空变为有值 / 值被更新)
        // 不触发: 本机下限没变 (绝大多数帧)
        public void TickVersionReevaluate(MatchSession s)
        {
            if (s == null) return;
            if (_owner.Ladder == null) return;

            string cloudMin = _owner.Ladder.MinSupported;
            if (string.Equals(cloudMin, _lastKnownCloudMin, StringComparison.Ordinal)) return;
            _lastKnownCloudMin = cloudMin;

            // 只对还没定局的会话重判; 已开打的局不追溯
            if (s.State == CsMatchState.Finished || s.State == CsMatchState.Running) return;
            EvaluateVersionGate(s);
        }

        // ===== 模组集合规闸门 =====
        //
        // 判定权在本端: 对手自报的违规模组清单只作为"线索",
        // 用我自己的白名单复核一遍才算数
        //
        // 数据不足时一律放行: 我方白名单没到货就无权判别人
        public void EvaluateModSetGate(MatchSession s)
        {
            if (s == null) return;
            try
            {
                // 本机一侧的判定: 与对手是否上报无关, 每局开头先算一次
                // 计分局才拦; 私密房/练习放行
                if (s.IsRatedMatch && !s.SelfModBlocked)
                {
                    List<ModViolation> mine;
                    if (ModGateService.HasConfirmedViolations(out mine))
                    {
                        string myDetail = ModSetGuard.Describe(mine, 3);
                        s.SelfModBlocked = true;
                        s.SelfModBlockReason = CsrLoc.T("status.mod_block", myDetail);
                        PcsrLog.LogWarning("[PeakCSR] 本机模组门禁: " + myDetail);
                    }
                }

                // 对手一侧的判定
                if (s.OpponentModViolationsKnown)
                {
                    List<string> claimed = ModSetGuard.DecodeViolations(s.OpponentModViolations);
                    if (claimed.Count == 0)
                    {
                        ClearOpponentModBlock(s);
                    }
                    // 我方没有白名单就没有裁决权: 放行 (不清对手的旧记录之外什么也不做)
                    else if (ModGateService.AllowlistEverLoaded)
                    {
                        List<string> confirmed = new List<string>();
                        for (int i = 0; i < claimed.Count; i++)
                        {
                            string guid = claimed[i];
                            if (string.IsNullOrEmpty(guid)) continue;
                            // 对手把自己或 RANKED 本体的 GUID 报上来是无效的
                            if (string.Equals(guid, ModSetGuard.RankedGuid, StringComparison.Ordinal)) continue;
                            if (string.Equals(guid, Plugin.PluginGuid, StringComparison.Ordinal)) continue;
                            bool allowed;
                            try { allowed = ModAllowlistStore.IsAllowed(guid); }
                            catch { allowed = true; }
                            if (!allowed) confirmed.Add(guid);
                        }

                        if (confirmed.Count == 0)
                        {
                            // 对手自报有违规, 但我方白名单认为合规 (名单口径不同): 以我为准
                            ClearOpponentModBlock(s);
                        }
                        else
                        {
                            string detail = ModSetGuard.Describe(
                                confirmed.ConvertAll(g => new ModViolation { Guid = g }), 2);
                            string reason = CsrLoc.T("status.mod_opponent_block", detail);
                            if (s.ModSetBlockReason != reason)
                            {
                                s.ModSetMismatch = true;
                                s.ModSetBlockReason = reason;
                                PcsrLog.LogWarning("[PeakCSR] 模组闸门拦截开赛: 对手端存在 " + confirmed.Count
                                    + " 个未授权模组 (" + detail + ") 对手=" + s.OpponentName);
                                _owner.NotifyStateChanged();
                            }
                        }
                    }
                }

                // 统一刷新状态文案与倒计时闸门
                RecomputeBlockReason(s);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 模组闸门判定异常: " + ex.Message);
            }
        }

        // 解除对手侧的模组拦截 (本机一侧的拦截不受影响)
        public void ClearOpponentModBlock(MatchSession s)
        {
            if (!s.ModSetMismatch) return;
            s.ModSetMismatch = false;
            s.ModSetBlockReason = "";
            PcsrLog.LogInfo("[PeakCSR] 对手端模组已恢复合规，解除对手侧拦截。");
            RecomputeBlockReason(s);
        }

        // 把三路独立的阻塞源合成对外状态
        //
        // 优先级: 本机模组 > 对手模组 > 版本
        // 本机违规排最前, 因为那是玩家自己能立刻解决的事
        public void RecomputeBlockReason(MatchSession s)
        {
            if (s == null) return;
            string block = s.SelfModBlocked ? s.SelfModBlockReason
                : (s.ModSetMismatch ? s.ModSetBlockReason
                : (s.VersionBlockReason ?? ""));

            if (s.BlockReason == block) return;
            s.BlockReason = block;
            if (string.IsNullOrEmpty(block)) return;

            s.StatusMessage = block;
            // 开赛倒计时与看门狗都靠这一个字段, 阻断出现时必须把倒计时清掉
            s.HostStartRequested = false;
            s.StartCountdownUntil = -1f;
            s.LastCountdownShown = -1f;
            _owner.Gateway.PushSystemChat(block);
            _owner.NotifyStateChanged();
        }
    }
}
