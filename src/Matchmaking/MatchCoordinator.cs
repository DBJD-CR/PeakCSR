using System;
using System.Collections.Generic;
using PeakCSR.Practice;
using RankedPeak.Live;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 顶层对局协调器 (< 250 行核心逻辑):
    //  - 面板偏好 (PreferredFormat/PreferredAscent/PreferredIsRated) 留在本层
    //  - 全局后台任务 (队列心跳/延迟退房) 留在本层 TickGlobalServices
    //  - 单局 30+ 状态全部封装进 MatchSession, 每局 new, 结束置 null, 零残留风险
    public sealed class MatchCoordinator : IDisposable
    {
        // 顶层单例 (供 Patches 静态闸门与 UI 访问)
        private static MatchCoordinator _instance;
        public static MatchCoordinator Instance { get { return _instance; } }

        public readonly IRankedPeakGateway Gateway;
        public readonly LobbyMatchmaker Matchmaker;
        public readonly HandshakeNegotiator Handshake;
        public readonly PairVoteManager Votes;
        public readonly ConnectivityGuardian Guardian;
        public readonly MatchSettlementService Settlement;
        public readonly PlayerProfileBridge Profile;
        public readonly RerollExpectationTracker Rematch;
        public readonly MatchGateEvaluator Gates;
        public readonly MatchPacketRouter Router;
        public readonly MatchStartFlow StartFlow;

        // 天梯同步服务引用 (结算上报用; 由 Boot 装配时注入)
        public LadderSyncService Ladder { get; set; }

        // 面板选择意图值: 与"当前房间赛制"分离, 避免对局结束后 Selection 被静默丢弃
        private PcsrRuleFormat _preferredFormat = PcsrRuleFormat.StandardAllPeak;
        private int _preferredAscent = 0;
        private bool _preferredIsRated = true;
        private PcsrPlaystyle _preferredPlaystyle = PcsrPlaystyle.Standard;

        private MatchSession _currentSession;
        private readonly SessionPhaseMachine _phaseMachine;
        private bool _raceEventsHooked;

        public MatchCoordinator(IRankedPeakGateway gateway, PlayerProfileBridge profile)
        {
            _instance = this;
            Gateway = gateway;
            Profile = profile;
            Matchmaker = new LobbyMatchmaker(gateway, this);
            Handshake = new HandshakeNegotiator(gateway, this);
            Votes = new PairVoteManager(gateway, this);
            Guardian = new ConnectivityGuardian(gateway, this);
            Settlement = new MatchSettlementService(gateway, this);
            Rematch = new RerollExpectationTracker(this);
            Gates = new MatchGateEvaluator(this);
            Router = new MatchPacketRouter(this);
            StartFlow = new MatchStartFlow(this);
            _phaseMachine = new SessionPhaseMachine(new IdlePhase());
            _phaseMachine.Register(CsMatchState.SearchingLobby, new SearchingPhase(this));
            _phaseMachine.Register(CsMatchState.WaitingOpponent, new WaitingPhase(this));
            _phaseMachine.Register(CsMatchState.LoadingLevel, new LoadingPhase(this));

            HookRaceEvents();
            CsrLoc.OnLanguageChanged += OnLocLanguageChanged;

            // Gateway 需要知道当前会话赛制来编码房间魔数
            gateway.CoordinatorFormat = delegate
            {
                MatchSession s = _currentSession;
                return s != null ? s.Format : _preferredFormat;
            };

            // 计分属性同样编入魔数
            gateway.CoordinatorRated = delegate
            {
                MatchSession s = _currentSession;
                return s != null ? s.IsRatedMatch : _preferredIsRated;
            };

            // 玩法维度同样编入魔数, 让标准与纯体术天然隔离匹配池
            gateway.CoordinatorPlaystyle = delegate
            {
                MatchSession s = _currentSession;
                return s != null ? s.Playstyle : _preferredPlaystyle;
            };
        }

        private void HookRaceEvents()
        {
            if (_raceEventsHooked) return;
            _raceEventsHooked = true;
            Gateway.RaceUpdated += OnRaceUpdated;
            Gateway.ChatEntryReceived += OnLiveChatReceived;
        }

        // 实时协议消息派发 (委托 MatchPacketRouter)
        // 必须 try-catch 兜底: RaceLiveConnection.ChatEntryReceived 是多播事件, 这里抛异常会掐断后续订阅者
        // (SpectatorSplitLedger / SpectatorFuelSync / 聊天 UI 全部收不到包)
        private void OnLiveChatReceived(ChatEntry entry)
        {
            try { Router.OnLiveChatReceived(entry); }
            catch (Exception ex)
            {
                if (DiagOnce.First("match.packet.router"))
                    PcsrLog.LogWarning("[PeakCSR] 实时协议派发异常 (已隔离, 不影响观战台账): " + DiagOnce.Describe(ex, "match.packet.router"));
            }
        }

        private void OnLocLanguageChanged()
        {
            // 状态字段里存的是上次生成的译文, 切语言后通知面板重取 (getter 会按新语言重译)
            NotifyStateChanged();
        }

        public void Dispose()
        {
            CsrLoc.OnLanguageChanged -= OnLocLanguageChanged;
            if (_raceEventsHooked)
            {
                _raceEventsHooked = false;
                Gateway.RaceUpdated -= OnRaceUpdated;
                Gateway.ChatEntryReceived -= OnLiveChatReceived;
            }
            if (ReferenceEquals(_instance, this)) _instance = null;
        }

        // ===== 静态闸门 (护栏 2): 补丁判定当前是否 PCSR 对局的唯一入口 =====
        //
        // 语义拆分说明:
        //   IsCurrentPeakCsrMatch  = "这是一个有对手、会产生 ELO 的排位对局"
        //                            -> 胜负仲裁 / 登顶后回主菜单 / 战报 用它
        //   IsCurrentCsrRun        = "这是一个 PCSR 赛制下的爬图过程" (含练习)
        //                            -> 分段采集用它, 练习局也必须采到分段
        private static int _matchGateFrame = int.MinValue;
        private static bool _matchGateCached;

        public static bool IsCurrentPeakCsrMatch()
        {
            int frame = Time.frameCount;
            if (frame == _matchGateFrame) return _matchGateCached;

            MatchCoordinator mc = _instance;
            bool result = false;
            if (mc != null && !PracticeRunFlag.IsActive)
            {
                MatchSession s = mc._currentSession;
                if (s != null && s.State != CsMatchState.SearchingLobby && s.State != CsMatchState.WaitingOpponent)
                {
                    try
                    {
                        RaceInfo race = mc.Gateway.CurrentRace;
                        if (race == null && s.State != CsMatchState.Finished)
                        {
                            race = mc.Gateway.LastFinishedRace;
                        }
                        result = race != null && RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs);
                    }
                    catch
                    {
                    }
                    if (!result) result = !string.IsNullOrEmpty(s.InviteCode);
                }
            }
            _matchGateFrame = frame;
            _matchGateCached = result;
            return result;
        }

        // 分段采集专用闸门: 练习局也要采集 (需求 1: 练习时一切照常计算)
        public static bool IsCurrentCsrRun()
        {
            if (PracticeRunFlag.IsActive) return true;
            return IsCurrentPeakCsrMatch();
        }

        // ===== 换图流程锁 (委托 RerollExpectationTracker) =====
        // 换图重开自身走收尾链路时临时放行流程锁
        public void BeginInternalRematchTeardown() { Rematch.BeginInternalRematchTeardown(); }

        public void EndInternalRematchTeardown() { Rematch.EndInternalRematchTeardown(); }

        // 投票期间或回城重开期间为 true
        public bool RerollFlowLocked { get { return Rematch.RerollFlowLocked; } }

        // 换图重开正在等待"撞回原对手": 这一状态下的自动排队必须放行
        public bool HasRematchExpectation { get { return Rematch.HasRematchExpectation; } }

        // 由 PairVoteManager 在"发起投票/收到投票"时调用, 覆盖 30 秒投票期
        public void LockRerollFlow(float seconds) { Rematch.LockRerollFlow(seconds); }

        public void ClearRerollFlowLock() { Rematch.ClearRerollFlowLock(); }

        // 拦截换图期间的流程变更, 返回 true 表示已拦下
        //
        // 面板每次重绘都可能走一遍 setter, 提示必须节流, 否则聊天框会被同一条刷屏
        private float _nextRerollLockHintAt;

        private bool BlockedByRerollFlow(string what)
        {
            if (!RerollFlowLocked) return false;
            if (Time.realtimeSinceStartup >= _nextRerollLockHintAt)
            {
                _nextRerollLockHintAt = Time.realtimeSinceStartup + 3f;
                string reason = CsrLoc.T("status.reroll_locked_flow");
                PublishIdleStatus(reason);
                try { Gateway.PushSystemChat(reason); } catch { }
            }
            PcsrLog.LogWarning("[PeakCSR] 换图流程进行中，已拒绝 " + what + "。");
            return true;
        }

        // ===== 面板偏好 =====
        // 每个赛制各自记住最后选的难度, 来回切赛制不会被强行重置
        // 下标 = PcsrRuleFormat, 初值取各赛制默认档
        private readonly int[] _ascentPerFormat = new int[]
        {
            AscentBounds.GetDefault(PcsrRuleFormat.StandardAllPeak),
            AscentBounds.GetDefault(PcsrRuleFormat.HardcoreAscent4),
            AscentBounds.GetDefault(PcsrRuleFormat.BiomeSprint)
        };

        // 切换赛制: 当前难度仍在新区间内就保留, 否则恢复该赛制上次记住的档位
        private void ApplyFormat(PcsrRuleFormat format)
        {
            if (_preferredFormat == format)
            {
                _preferredAscent = NormalizeAscent(format, _preferredAscent);
                return;
            }

            int leaving = AscentBounds.FormatIndex(_preferredFormat);
            if (leaving >= 0) _ascentPerFormat[leaving] = _preferredAscent;

            _preferredFormat = format;

            int idx = AscentBounds.FormatIndex(format);
            int remembered = idx >= 0 ? _ascentPerFormat[idx] : AscentBounds.GetDefault(format);
            _preferredAscent = NormalizeAscent(format, remembered);

            if (idx >= 0) _ascentPerFormat[idx] = _preferredAscent;
        }

        // 设置难度: 一律收敛到当前赛制的合法区间
        private void ApplyAscent(int ascent)
        {
            _preferredAscent = NormalizeAscent(_preferredFormat, ascent);
            int idx = AscentBounds.FormatIndex(_preferredFormat);
            if (idx >= 0) _ascentPerFormat[idx] = _preferredAscent;
        }

        // 未知赛制不能沿用完整区间的兜底分支, 直接回落到默认档
        private static int NormalizeAscent(PcsrRuleFormat format, int ascent)
        {
            if (!AscentBounds.IsKnownFormat(format)) return AscentBounds.GetDefault(format);
            return AscentBounds.Clamp(format, ascent);
        }

        // UI 已经把按钮置灰, 这里再兜一层,
        // 防止任何其它调用方绕过 UI 把偏好改掉
        private bool BlockedByActiveQueue(string what)
        {
            MatchSession s = _currentSession;
            if (s == null) return false;
            if (s.State != CsMatchState.SearchingLobby && s.State != CsMatchState.WaitingOpponent) return false;
            PcsrLog.LogInfo("[PeakCSR] 匹配进行中，已忽略 " + what + " 的切换请求。");
            return true;
        }

        public PcsrRuleFormat PreferredFormat
        {
            get { return _preferredFormat; }
            set
            {
                if (value != _preferredFormat)
                {
                    if (BlockedByRerollFlow("切换赛制")) return;
                    if (BlockedByActiveQueue("切换赛制")) return;
                }
                ApplyFormat(value);
            }
        }

        public int PreferredAscent
        {
            get { return _preferredAscent; }
            set
            {
                if (value != _preferredAscent)
                {
                    if (BlockedByRerollFlow("切换难度")) return;
                    if (BlockedByActiveQueue("切换难度")) return;
                }
                ApplyAscent(value);
            }
        }

        public bool PreferredIsRated
        {
            get { return _preferredIsRated; }
            set
            {
                if (value != _preferredIsRated)
                {
                    if (BlockedByRerollFlow("切换计分模式")) return;
                    if (BlockedByActiveQueue("切换计分模式")) return;
                }
                _preferredIsRated = value;
            }
        }

        public PcsrPlaystyle PreferredPlaystyle
        {
            get { return _preferredPlaystyle; }
            set
            {
                PcsrPlaystyle next = Playstyles.Clamp(value);
                if (next != _preferredPlaystyle)
                {
                    if (BlockedByRerollFlow("切换玩法")) return;
                    if (BlockedByActiveQueue("切换玩法")) return;
                }
                _preferredPlaystyle = next;
            }
        }

        // UI 兼容外观: Selected* 永远读写偏好值 (旧行为: Idle 才同步到房间值, 新架构里房间值在 Session 内)
        public PcsrRuleFormat SelectedFormat
        {
            get { return _preferredFormat; }
            set { PreferredFormat = value; }
        }

        public int SelectedAscent
        {
            get { return _preferredAscent; }
            set { PreferredAscent = value; }
        }

        public bool IsRatedMatch
        {
            get { return _preferredIsRated; }
            set { PreferredIsRated = value; }
        }

        public PcsrPlaystyle SelectedPlaystyle
        {
            get { return _preferredPlaystyle; }
            set { PreferredPlaystyle = value; }
        }

        // ===== UI 只读视图 =====
        public MatchSession CurrentSession { get { return _currentSession; } }

        public CsMatchState State
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null ? s.State : CsMatchState.Idle;
            }
        }

        public string StatusMessage
        {
            get
            {
                MatchSession s = _currentSession;
                if (s == null)
                {
                    // Idle: 优先展示最后一条错误/提示, 无则回退"准备就绪"
                    return string.IsNullOrEmpty(_idleStatusMessage)
                        ? CsrLoc.T("status.ready")
                        : CsrLoc.LocalizeStored(_idleStatusMessage);
                }
                if (string.IsNullOrEmpty(s.StatusMessage))
                {
                    return CsrLoc.T("status.ready");
                }
                return CsrLoc.LocalizeStored(s.StatusMessage);
            }
        }

        public CsrQueueStats QueueStats { get { return Matchmaker.QueueStats; } }

        // 在线状态上报服务 (由 Boot 注入; 未注入时面板走本地兜底)
        public CloudPresenceService Presence { get; set; }

        public string GetCurrentFormatDisplayName()
        {
            return GetFormatDisplayWithPlaystyle(PreferredFormat, PreferredAscent, PreferredPlaystyle);
        }

        // 赛制显示名带玩法前缀: 纯体术与标准玩法需要一眼区分
        public static string GetFormatDisplayWithPlaystyle(PcsrRuleFormat format, int ascent, PcsrPlaystyle playstyle)
        {
            string baseName = MatchNaming.GetFormatDisplayName(format, ascent);
            if (playstyle != PcsrPlaystyle.PureBody) return baseName;
            return CsrLoc.T("playstyle.full.purebody", baseName);
        }

        public float QueueElapsedSeconds
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null ? s.QueueElapsedSeconds : 0f;
            }
        }

        public float RerollVoteRemainingSeconds
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null ? s.RerollVoteRemainingSeconds : 0;
            }
        }

        // 双人投票是否已解锁 (双方进图 + 开赛满 15 秒, 换图与平局共用)
        public bool CanInitiateReroll
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null && s.CanInitiateVote;
            }
        }

        public bool CanInitiateDraw
        {
            get { return CanInitiateReroll; }
        }

        public float DrawVoteRemainingSeconds
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null ? s.DrawVoteRemainingSeconds : 0;
            }
        }

        public int RerollUnlockRemainingSeconds
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null ? s.RerollUnlockRemainingSeconds : 0;
            }
        }

        // 对局过程中收起窗口用 (原 OnMatchStateChanged 读取的派生状态)
        public bool IsInGamePhase
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null
                    && (s.State == CsMatchState.LoadingLevel || s.State == CsMatchState.Countdown || s.State == CsMatchState.Running);
            }
        }

        // ===== 公共 API (UI 命令入口) =====

        // 1. 一键搜索同赛制公开 1v1 房间，若无则创建带专属魔数与规则的排位房
        public void Queue1v1()
        {
            if (Gateway.ServiceAvailable == false)
            {
                PublishIdleStatus(CsrLoc.T("status.not_ready"));
                return;
            }
            // 换图重开的自动重排必须放行: 那是流程自身的一步
            bool rematchRequeue = Rematch.InternalRematchTeardown || HasRematchExpectation;
            if (!rematchRequeue && BlockedByRerollFlow("发起匹配")) return;
            // 手动点击匹配时即时刷新一次云端封禁缓存 (内部 15s 节流), 配合后台轮询保证封禁及时生效
            if (!rematchRequeue && LadderSyncService.Instance != null) LadderSyncService.Instance.TryPreQueueBanCheck();
            // 观战态 / 已有在局: 一律不许再发起匹配
            if (BlockedBySpectatingOrInMatch()) return;
            // 版本过低直接拦在排队前: 让玩家先更新, 而不是进房才发现打不了
            if (BlockedByOutdatedVersion()) return;
            // 模组门禁: 只有计分排队才拦, 非计分房放行
            bool ratedQueue = _preferredIsRated;
            if (BlockedByUnallowedMods(ratedQueue)) return;
            // 行为惩罚匹配冷却 / 云端封禁
            if (BlockedByBehaviorOrBan()) return;
            // 练习/离线门禁: 练习态或 Photon 离线时进不了图
            if (BlockedByPracticeOrOffline()) return;
            // 场景闸门: 停在原版的 Level_* 里排队会让本局无法重载到新图
            if (BlockedByForeignScene()) return;

            StartNewSession(_preferredFormat, _preferredAscent, _preferredIsRated, strictRuleset: true);
            MatchSession s = _currentSession;
            s.State = CsMatchState.SearchingLobby;
            s.PendingFormat = _preferredFormat;
            s.PendingAscent = _preferredAscent;
            s.StatusMessage = CsrLoc.T("status.searching", GetCurrentFormatDisplayName(), CsrFormat.FormatElapsed(0f));
            PcsrLog.LogInfo("[PeakCSR] 开始搜索 PCSR 1v1 排位队列，当前赛制: " + GetCurrentFormatDisplayName());
            NotifyStateChanged();

            Matchmaker.TickQueuePoll(s);
        }

        // 2. 创建私密好友 1v1 房间, 私密房一律不计分
        public void CreatePrivate1v1Room()
        {
            if (Gateway.ServiceAvailable == false)
            {
                PublishIdleStatus(CsrLoc.T("status.not_ready"));
                return;
            }
            if (BlockedByRerollFlow("创建私房")) return;
            if (BlockedByOutdatedVersion()) return;
            if (CloudBanGuard.IsActive) { BlockedByBehaviorOrBan(); return; }
            if (BlockedByForeignScene()) return;

            StartNewSession(_preferredFormat, _preferredAscent, rated: false, strictRuleset: false);
            _currentSession.IsPrivateLobby = true;
            Matchmaker.CreateNew1v1Lobby(_currentSession, isPublicLobby: false);
        }

        // 3. 通过好友分享的房间邀请码直接加入 1v1 房间
        public void JoinByInviteCode(string code)
        {
            if (Gateway.ServiceAvailable == false)
            {
                PublishIdleStatus(CsrLoc.T("status.not_ready"));
                return;
            }
            if (BlockedByRerollFlow("邀请码加入")) return;
            if (BlockedByOutdatedVersion()) return;
            if (CloudBanGuard.IsActive) { BlockedByBehaviorOrBan(); return; }
            // 邀请码进入的房可能是计分房: 按当前计分偏好判定
            if (BlockedByUnallowedMods(_preferredIsRated)) return;
            if (BlockedByForeignScene()) return;

            string cleanCode = PcsrProtocol.SanitizeRoomCode(code);
            if (string.IsNullOrEmpty(cleanCode))
            {
                PublishIdleStatus(CsrLoc.T("status.code_empty"));
                return;
            }

            StartNewSession(_preferredFormat, _preferredAscent, _preferredIsRated, strictRuleset: false);
            MatchSession s = _currentSession;
            s.PendingPlaystyle = _preferredPlaystyle;
            PcsrLog.LogInfo("[PeakCSR] 正在通过邀请码加入 1v1 房间: " + cleanCode);
            Matchmaker.JoinInviteCode(s, cleanCode);
        }

        // ===== 练习模式交棒入口 =====
        //
        // 练习期间后台探针命中后, 由 PracticeOrchestrator 回调到这里:
        // 复用排位那条已经打磨过的 join -> 握手 -> 5 秒倒计时 -> 载图链路
        // 调用前 Photon 必须已恢复在线, 且玩家已回到主菜单。
        //
        // onResult: 必须且只会被调用一次。
        //   true  = join 真的成功, 排位链路已接管
        //   false = 当场拒绝或 join 失败, 携带可展示原因, 由练习侧回退
        public bool BeginMatchFromPractice(string inviteCode, System.Action<bool, string> onResult)
        {
            System.Action<bool, string> report = OnceResult(onResult);

            string cleanCode = PcsrProtocol.SanitizeRoomCode(inviteCode);
            if (string.IsNullOrEmpty(cleanCode))
            {
                PublishIdleStatus(CsrLoc.T("status.code_empty"));
                report(false, CsrLoc.T("status.code_empty"));
                return false;
            }

            if (Gateway.ServiceAvailable == false)
            {
                PublishIdleStatus(CsrLoc.T("status.not_ready"));
                report(false, CsrLoc.T("status.not_ready"));
                return false;
            }

            // 交棒接续的恒为计分对局, 门禁必须过
            List<ModViolation> violations;
            if (ModGateService.HasConfirmedViolations(out violations))
            {
                string detail = ModSetGuard.Describe(violations, 3);
                string reason = CsrLoc.T("status.mod_block", detail);
                PublishIdleStatus(reason);
                PcsrLog.LogWarning("[PeakCSR] 模组门禁拦截练习交棒: " + detail);
                report(false, reason);
                return false;
            }

            // 残留会话先彻底收干净 (练习期间理论上不会有, 但换图/异常退出的补做路径要稳)
            if (_currentSession != null)
            {
                TearDownSession("practice_handoff");
            }

            PcsrLog.LogInfo("[PeakCSR] 练习模式交棒: 接续加入房间 [" + cleanCode + "]。");
            // 交棒接续的是真排位对局, 一律按计分处理
            StartNewSession(_preferredFormat, _preferredAscent, true, strictRuleset: false);
            MatchSession s = _currentSession;
            s.PendingFormat = _preferredFormat;
            s.PendingAscent = _preferredAscent;
            s.PendingPlaystyle = _preferredPlaystyle;
            s.StatusMessage = CsrLoc.T("status.joining_code", cleanCode);
            s.RoomOpInFlight = true;
            s.RoomOpStartedAt = Time.realtimeSinceStartup;
            NotifyStateChanged();

            Gateway.JoinRace(cleanCode,
                race =>
                {
                    s.RoomOpInFlight = false;
                    s.RoomOpStartedAt = -1f;
                    // 交棒成功: 解冻 RANKED 的退房判定, 让正常的对局收尾逻辑接管
                    PracticeHandoffGuard.EndSwitch();
                    OnRaceJoined(s, race);
                    // 幽灵房/赛制不一致会在 OnRaceJoined 里当场拆掉会话,
                    // 这里必须复查: 会话没了就等于没接管成功
                    if (ReferenceEquals(_currentSession, s) && s.State != CsMatchState.Idle)
                    {
                        report(true, "");
                    }
                    else
                    {
                        PcsrLog.LogWarning("[PeakCSR] 练习交棒后被幽灵房/赛制校验拒绝。");
                        report(false, string.IsNullOrEmpty(_idleStatusMessage)
                            ? CsrLoc.T("status.ghost_room_skipped")
                            : _idleStatusMessage);
                    }
                },
                err =>
                {
                    s.RoomOpInFlight = false;
                    s.RoomOpStartedAt = -1f;
                    PracticeHandoffGuard.EndSwitch();
                    PcsrLog.LogWarning("[PeakCSR] 练习交棒加入失败: " + err);
                    TearDownSession("practice_join_failed");
                    PublishIdleStatus(CsrLoc.T("practice.status.handoff_join_failed", err ?? ""));
                    report(false, err ?? "");
                });
            return true;
        }

        // 结果回调只允许生效一次: 成功/失败回调都可能被重入
        private static System.Action<bool, string> OnceResult(System.Action<bool, string> onResult)
        {
            bool fired = false;
            return delegate (bool ok, string err)
            {
                if (fired) return;
                fired = true;
                if (onResult == null) return;
                try { onResult(ok, err); }
                catch (Exception ex) { PcsrLog.LogWarning("[PeakCSR] 交棒结果回调异常: " + ex.Message); }
            };
        }

        public void InitiateRerollVote()
        {
            InitiateVoteInternal(PairVoteKind.Reroll, "chat.reroll.too_early", "chat.reroll.not_running");
        }

        public void InitiateDrawVote()
        {
            InitiateVoteInternal(PairVoteKind.Draw, "chat.draw.too_early", "chat.draw.not_running");
        }

        private void InitiateVoteInternal(PairVoteKind kind, string tooEarlyKey, string notRunningKey)
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            // 已进入投票收尾流程: 不再接受新的投票
            if (s.VoteLeaveArmed) return;
            if (s.AnyVoteActive) return;
            if (!s.CanInitiateVote)
            {
                // 门槛未到: 给一条可读回执, 而不是点了没反应
                int remain = s.RerollUnlockRemainingSeconds;
                Gateway.PushSystemChat(remain > 0
                    ? CsrLoc.T(tooEarlyKey, remain)
                    : CsrLoc.T(notRunningKey));
                return;
            }
            Votes.InitiateVote(s, kind);
        }

        public void RespondRerollVote(bool accept)
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            Votes.RespondVote(s, PairVoteKind.Reroll, accept);
        }

        public void RespondDrawVote(bool accept)
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            Votes.RespondVote(s, PairVoteKind.Draw, accept);
        }

        // ESC 退出 60 秒门槛: 返回 true 表示允许退出
        public bool CanLeaveNow()
        {
            MatchSession s = _currentSession;
            if (s == null) return true;
            if (s.State == CsMatchState.Finished || s.MatchVoided || s.VoidSubmitted) return true;
            if (s.SelfPeakMs > 0) return true;
            return s.CanLeaveNow;
        }

        public void NotifyLeaveLocked()
        {
            MatchSession s = _currentSession;
            int remain = s != null ? s.LeaveUnlockRemainingSeconds : 0;
            string msg = remain > 0 ? CsrLoc.T("chat.leave.too_early", remain) : CsrLoc.T("chat.leave.too_early", 0);
            PublishIdleStatus(msg);
            try { Gateway.PushSystemChat(msg); } catch { }
        }

        // 投降是否可用
        public bool CanForfeitNow
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null && s.CanForfeit;
            }
        }

        public int ForfeitUnlockRemainingSeconds
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null ? s.ForfeitUnlockRemainingSeconds : 0;
            }
        }

        public void NotifyForfeitLocked()
        {
            MatchSession s = _currentSession;
            int remain = s != null ? s.ForfeitUnlockRemainingSeconds : 0;
            string msg = CsrLoc.T("chat.forfeit.too_early", remain);
            PublishIdleStatus(msg);
            try { Gateway.PushSystemChat(msg); } catch { }
        }

        // 主动退出宣告 (ESC -> 返回主菜单)
        //
        // 不做任何广播的情况 (保持现状):
        //   1) 本局已出结论/已作废 -> 退出只是正常收尾, 不是认输
        //   2) 我方已登顶完赛 -> 那是正常完赛离场
        //   3) 还没真正开打 (建房/等人) -> 谈不上认输
        public void AnnounceVoluntaryLeave()
        {
            MatchSession s = _currentSession;
            // 没有会话时人可能仍在 PCSR 房里 (旧版客户端的房/本机丢会话)
            // 对手同样在等同一条 LEAVE, 必须照样广播
            if (s == null)
            {
                AnnounceLeaveWithoutSession();
                return;
            }
            if (s.State == CsMatchState.Finished) return;
            if (s.MatchVoided || s.VoidSubmitted || s.OutcomeDecided) return;
            if (s.SelfPeakMs > 0) return;   // 我已登顶: 正常完赛, 不是认输
            if (s.State != CsMatchState.Running
                && s.State != CsMatchState.Countdown
                && s.State != CsMatchState.LoadingLevel) return;

            bool sent = false;
            try
            {
                sent = Gateway.SendChat(PcsrProtocol.EncodeLeave());
            }
            catch
            {
            }
            PcsrLog.LogInfo("[PeakCSR] 本机主动退出对局 (ESC 返回主菜单)，已向对手广播 LEAVE 宣告: " + (sent ? "成功" : "未送达"));

            // 关键: 本地必须按"判负"结算, 绝不能走随后 OnLeftMatchScene 的作废路径
            if (Settlement.ConcludeLocalLoss(s, CsrLoc.T("status.loss.quit"), "loser_left"))
            {
                PcsrLog.LogInfo("[PeakCSR] 主动退出已按判负结算。");
            }
        }

        // 无会话下的退出宣告: 只广播, 不结算
        private void AnnounceLeaveWithoutSession()
        {
            try
            {
                RaceInfo race = Gateway.CurrentRace;
                if (race == null) return;
                if (!RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs)) return;
                string st = race.Status ?? "";
                if (st != "running" && st != "countdown" && st != "loading") return;

                bool sent = Gateway.SendChat(PcsrProtocol.EncodeLeave());
                PcsrLog.LogInfo("[PeakCSR] 无会话但在 PCSR 房内退出, 已广播 LEAVE: "
                    + (sent ? "成功" : "未送达"));
            }
            catch
            {
            }
        }

        public void ForfeitMatch()
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            // 换图流程锁: 投票/回城期间不接受投降
            if (BlockedByRerollFlow("投降")) return;
            if (s.State == CsMatchState.Idle || s.State == CsMatchState.SearchingLobby || s.State == CsMatchState.Finished) return;

            if (s.State == CsMatchState.WaitingOpponent)
            {
                LeaveMatch();
                return;
            }

            // 开赛 60 秒内禁止投降
            if (!s.CanForfeit)
            {
                NotifyForfeitLocked();
                return;
            }

            // 主动通知对手我方投降, 免得对方只能等轮询 DNF
            // 立刻发一次, 未送达时由 Guardian.TickForfeitResend 在窗口内补发
            s.SelfForfeitedVoluntarily = true;
            s.ForfeitBroadcasted = false;
            s.NextForfeitResendAt = Time.realtimeSinceStartup;
            s.ForfeitResendUntil = Time.realtimeSinceStartup + MatchSession.ForfeitResendSeconds;
            s.SendForfeit();

            if (Gateway.InRace)
            {
                RaceInfo race = Gateway.CurrentRace;
                if (race != null && race.Status == "running")
                {
                    Gateway.Forfeit();
                }
                else
                {
                    if (Gateway.TimerState == RankedPeak.Timer.TimerState.Running)
                    {
                        try { RankedPeak.Timer.RaceTimer.Instance.AbortRun(); } catch { }
                    }
                    Gateway.LeaveRace();
                }
            }

            Gateway.PushSystemChat(CsrLoc.T("chat.forfeit.self"));
            Settlement.ConcludeMatch(s, false, CsrLoc.T("status.loss.forfeit"), "loser_forfeit");
        }

        public void LeaveMatch()
        {
            MatchSession s = _currentSession;
            // 换图流程锁: 内部重开 (换图自己要走这条) 放行, 玩家手动取消则拦下
            if (!Rematch.InternalRematchTeardown && BlockedByRerollFlow("取消匹配/离开房间")) return;
            // 串行化: 若已有过渡动作在飞 (加入/退房/换房), 先等它结束, 避免 join 与 leave 响应乱序互相覆盖
            if (s != null && s.TransitionInFlight && Time.realtimeSinceStartup < s.TransitionDeadline)
            {
                // 记下离开意图
                s.PendingLeaveRequest = true;
                s.StatusMessage = CsrLoc.T("status.leaving");
                s.Notify();
                return;
            }

            // 邀请码加入请求还在途时取消: 递增代际作废在途请求 (迟到成功后由回调自动 LeaveRace), 直接拆会话回待机
            if (s != null && s.RoomOpInFlight && s.LastLobbyOpKind == "join_invite")
            {
                s.RoomOpGeneration++;
                s.RoomOpInFlight = false;
                s.RoomOpStartedAt = -1f;
                if (Gateway.InRace || Gateway.RaceIsOver) Gateway.LeaveRace();
                TearDownSession("leave");
                PublishIdleStatus(CsrLoc.T("status.ready"));
                PcsrLog.LogInfo("[PeakCSR] 已取消在途的邀请码加入并返回待机状态。");
                NotifyStateChanged();
                return;
            }

            // 取消等待中的公开房时先置私密 (仅当前已进房且持有房号时执行, 避免对无关房间发 SetPublic)
            if (s != null && s.State == CsMatchState.WaitingOpponent && !string.IsNullOrEmpty(s.InviteCode)
                && Gateway.InRace && Gateway.IsHost)
            {
                try
                {
                    Gateway.SetPublic(false, err =>
                    {
                        PcsrLog.LogInfo("[PeakCSR] 取消匹配: 公开房已置为私密 " + err);
                    });
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 取消匹配时置私密失败: " + ex.Message);
                }
            }

            if (Gateway.InRace || Gateway.RaceIsOver)
            {
                Gateway.LeaveRace();
            }
            TearDownSession("leave");
            PublishIdleStatus(CsrLoc.T("status.ready"));
            PcsrLog.LogInfo("[PeakCSR] 已离开排位房间并返回待机状态。");
            NotifyStateChanged();
        }

        // ===== 顶层协调逻辑 =====

        private void StartNewSession(PcsrRuleFormat format, int ascent, bool rated, bool strictRuleset)
        {
            // 旧会话还挂着"过渡中被延后的离开请求"时, 先把旧房真的退掉
            FlushPendingLeaveBeforeNewSession();

            // 每次开启新匹配直接 new 会话, 旧会话对象整个丢弃 (零残留风险)
            // 难度按赛制区间收敛: 防止外部调用方 (存档/旧版本兼容) 带进非法组合
            ClearIdleStatus();
            MarkQueueIntent();
            int safeAscent = AscentBounds.IsKnownFormat(format)
                ? AscentBounds.Clamp(format, ascent)
                : AscentBounds.GetDefault(format);
            PcsrPlaystyle safePlaystyle = Playstyles.Clamp(_preferredPlaystyle);
            _currentSession = new MatchSession(Gateway, format, safeAscent, rated,
                Time.realtimeSinceStartup, NotifyStateChanged, safePlaystyle);
            _currentSession.AttachSettlement(Settlement);
            // 新会话已接管匹配流程, 上一局的换图流程锁不再需要
            Rematch.ClearRerollFlowLock();
            _currentSession.StrictRulesetJoin = strictRuleset;
            _currentSession.PendingFormat = format;
            _currentSession.PendingAscent = safeAscent;
            _currentSession.PendingPlaystyle = safePlaystyle;
            // 换图重开: 把跨会话的"期望对手"落到新会话上, 由握手分支事后校验
            if (TryTakeRematchExpectation(format, safeAscent, rated, _currentSession))
            {
                PcsrLog.LogInfo("[PeakCSR] 换图重开: 本次匹配期望对手 "
                    + PcsrDisplayName.ForLog(_currentSession.ExpectedOpponentSteamId, "") + "。");
            }
            // 开新局前重置进度修正状态、分段采集游标与原版分段兜底
            ProgressMonotonicState.Reset();
            SplitCapturePatch.ResetTracking();
            // 漏洞特征清单按局隔离: 这是权威重置点, 上一局命中不能带进新一局
            ExploitGuard.Reset();
            // 道具观测样本同样按局隔离
            ItemSpawnAudit.Reset();
            // 已消耗实例台账同样按局清空: 上一局的终结 guid 不能影响新一局重开的同一套物品
            ConsumedItemLedger.Reset();
            Gateway.ClearLiveSplits();
        }

        // 双方同意换图时调用: 记下期望对手, 并开一个有限窗口
        public void ArmRematchExpectation(string opponentSteamId, PcsrRuleFormat format, int ascent, bool rated,
            PcsrPlaystyle playstyle = PcsrPlaystyle.Standard)
        {
            Rematch.ArmRematchExpectation(opponentSteamId, format, ascent, rated, playstyle);
        }

        // 期望对手不符: 退掉当前房间并回到搜索队列, 让下一次轮询重新找房
        internal void DropMismatchedRematchRoom(MatchSession session)
        {
            if (session == null) return;
            if (!ReferenceEquals(session, _currentSession)) return;

            // 正在重新搜索: 允许玩家随时取消匹配
            Rematch.ClearRerollFlowLock();
            session.StatusMessage = CsrLoc.T("status.reroll_mismatch_requeue");
            Gateway.PushSystemChat(CsrLoc.T("chat.reroll.mismatch_requeue"));
            try
            {
                if (Gateway.InRace || Gateway.RaceIsOver) Gateway.LeaveRace();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 换图重开退房失败 (可忽略): " + ex.Message);
            }

            session.OpponentSteamId = "";
            session.OpponentName = "";
            session.OpponentVerified = false;
            session.HandshakeAcked = false;
            session.InviteCode = "";
            session.StartCountdownUntil = -1f;
            session.HostStartRequested = false;
            session.State = CsMatchState.SearchingLobby;
            session.NextLobbyPollTime = 0f;
            session.Notify();
        }

        // 新会话建立时取用: 命中即写入 ExpectedOpponentSteamId, 并消耗掉这份期望
        private bool TryTakeRematchExpectation(PcsrRuleFormat format, int ascent, bool rated, MatchSession session)
        {
            return Rematch.TryTakeRematchExpectation(format, ascent, rated, session);
        }

        // 握手拿到对手后的身份校验: 返回 true 表示对手不符, 本机应退房重排
        public bool RejectMismatchedOpponent(MatchSession session, string opponentSteamId)
        {
            return Rematch.RejectMismatchedOpponent(session, opponentSteamId);
        }

        // 开新会话前补做被延后的离开: 只在过渡已经结束时才动网关,
        // 仍在过渡中则保持原样 (让 Tick 里的延迟执行逻辑接手)
        private void FlushPendingLeaveBeforeNewSession()
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            if (!s.PendingLeaveRequest) return;
            if (s.TransitionInFlight && Time.realtimeSinceStartup < s.TransitionDeadline) return;

            s.PendingLeaveRequest = false;
            s.TransitionInFlight = false;
            try
            {
                if (Gateway.InRace || Gateway.RaceIsOver) Gateway.LeaveRace();
            }
            catch
            {
            }
            PcsrLog.LogInfo("[PeakCSR] 开新匹配前补做被延后的离开请求。");
        }

        // 离开房间时直接置 null: 单局状态随对象一起蒸发
        // reason 时的最后一条文案保留给 UI: 置 null 前先写入 _idleStatusMessage,
        // 否则"赛制不一致/环境不一致"等错误提示会跟着会话对象一起蒸发。
        public void TearDownSession(string reason)
        {
            MatchSession s = _currentSession;
            if (s != null)
            {
                // 兜底: 会话一旦销毁, 观察窗与所有结算路径都会跟着失效
                // 因此只要这一局真的开打过却还没结论, 先当场给出结论再拆
                try
                {
                    if (s.EnteredMatchSceneOnce
                        && s.State != CsMatchState.Finished
                        && !s.VoidSubmitted
                        && !s.SwitchingRerollRoom
                        && !s.RerollMigrating)
                    {
                        PcsrLog.LogWarning("[PeakCSR] 销毁会话前检测到未结算对局 (" + reason + ")，先补做结算。");
                        Settlement.ConcludeUnresolved(s, out _);
                    }
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 拆会话前补结算失败: " + ex.Message);
                }

                _idleStatusMessage = s.StatusMessage;
                s.Splits.Clear();
            }
            _currentSession = null;
            // 会话销毁: 旧局遗留的换图流程锁必须一起清掉, 否则会卡住下次取消/匹配
            Rematch.ClearRerollFlowLock();
            // 会话销毁 = 不再排队/不再对局: 立刻补报当前状态 (回到大厅后会计入 lobby)
            if (Presence != null) Presence.SyncWithState();
            if (Presence != null) Presence.MarkDirty();
        }

        // 排队前门禁 (委托 MatchGateEvaluator)
        private bool BlockedByOutdatedVersion() { return Gates.BlockedByOutdatedVersion(); }
        private bool BlockedBySpectatingOrInMatch() { return Gates.BlockedBySpectatingOrInMatch(); }
        private bool BlockedByForeignScene() { return Gates.BlockedByForeignScene(); }
        private bool BlockedByUnallowedMods(bool rated) { return Gates.BlockedByUnallowedMods(rated); }
        private bool BlockedByPracticeOrOffline() { return Gates.BlockedByPracticeOrOffline(); }

        // 行为惩罚匹配冷却 + 云端封禁门禁
        private bool BlockedByBehaviorOrBan()
        {
            if (CloudBanGuard.IsActive)
            {
                string msg = CsrLoc.T("status.banned", CloudBanGuard.Describe());
                PublishIdleStatus(msg);
                try { Gateway.PushSystemChat(msg); } catch { }
                return true;
            }
            BehaviorPenaltyService svc = BehaviorPenaltyService.Instance;
            if (svc != null && svc.IsInCooldown)
            {
                int remain = svc.CooldownRemainingMinutes;
                string msg = CsrLoc.T("status.behavior_cooldown", BehaviorRules.FormatMinutes(remain));
                PublishIdleStatus(msg);
                try { Gateway.PushSystemChat(msg); } catch { }
                return true;
            }
            return false;
        }

        // Idle 状态下的最后一次可见文案 (错误提示/幽灵房跳过提示等)
        private string _idleStatusMessage = "";

        // 排队/建房意图窗口截止时刻
        private float _queueIntentUntil = -1f;

        // 本机是否已经表达了"要再打一局"的意图, 让观战收尾让位逻辑排除这种情况
        public bool HasPendingMatchIntent()
        {
            MatchSession cur = _currentSession;
            if (cur != null
                && (cur.State == CsMatchState.SearchingLobby || cur.State == CsMatchState.WaitingOpponent))
            {
                return true;
            }
            return _queueIntentUntil > 0f && Time.realtimeSinceStartup < _queueIntentUntil;
        }

        public bool IsWithinQueueIntentWindow
        {
            get
            {
                if (_queueIntentUntil > 0f && Time.realtimeSinceStartup < _queueIntentUntil) return true;
                MatchSession cur = _currentSession;
                if (cur == null) return false;
                return cur.State == CsMatchState.SearchingLobby || cur.State == CsMatchState.WaitingOpponent;
            }
        }

        // 观战让位的首次观测时刻: 防止观战标记因本地死房间残留导致自动回城无限让位
        private float _watchYieldSince = -1f;
        private const float WatchYieldMaxSeconds = 30f;

        // 只要发起了排队/建房/进房, 就刷新一次意图窗口
        private void MarkQueueIntent()
        {
            _queueIntentUntil = Time.realtimeSinceStartup + MatchSession.QueueIntentHideSeconds;
        }

        internal void PublishIdleStatus(string msg)
        {
            // Idle 状态没有会话容器: 文案存本层, StatusMessage 属性读取时兜底展示
            _idleStatusMessage = msg;
            NotifyStateChanged();
        }

        // 开新会话时清掉上一局的遗留文案, 避免旧错误串台
        private void ClearIdleStatus()
        {
            _idleStatusMessage = "";
        }

        public void NotifyStateChanged()
        {
            // 状态跳变立刻补报一次在线状态, 不等心跳周期
            if (Presence != null) Presence.SyncWithState();
            EventBus.PublishMatchStateChanged();
        }

        // ===== join 结果统一入口 (原 OnRaceJoined 幽灵房/赛制校验逻辑) =====
        public void OnRaceJoined(MatchSession session, RaceInfo race)
        {
            if (race == null) return;
            // 迟到的 join 结果: 玩家已经开了新会话, 旧结果不拿来处理 (幽灵房分支会顺手拆掉新会话)
            if (session != null && !ReferenceEquals(session, _currentSession)) return;

            // 幽灵房防护: 通过大厅/邀请码进来时, 只接受还在 lobby 状态的房间。
            // 掉线遗留的公开房在服务端可能仍是 "1/2 等待中", 只有真正 join 进来才看得到 status,
            // 这一步是最后一道闸: 一旦发现已经开赛就立刻退出, 绝不掺和别人的残局。
            if (!session.IsJoiningOwnActiveRace(race) && race.Status != null && race.Status != "lobby")
            {
                PcsrLog.LogWarning("[PeakCSR] 拒绝加入已开赛的房间 [" + race.InviteCode + "] status=" + race.Status
                    + "，这是掉线残留的幽灵房，立即退出。");
                try { Gateway.LeaveRace(); } catch { }
                TearDownSession("ghost_room");
                PublishIdleStatus(CsrLoc.T("status.ghost_room_skipped"));
                NotifyStateChanged();
                return;
            }

            if (session.StrictRulesetJoin)
            {
                PcsrRuleFormat hostFormat;
                int hostAscent;
                if (RoomMagicCodec.TryDecodeRuleset(race.Ascent, race.Route, out hostFormat, out hostAscent)
                    && (hostFormat != session.PendingFormat || hostAscent != session.PendingAscent))
                {
                    session.StrictRulesetJoin = false;
                    PcsrLog.LogWarning("[PeakCSR] 赛制不一致，退出房间 [" + race.InviteCode + "]: 房主="
                        + MatchNaming.GetFormatDisplayName(hostFormat, hostAscent) + ", 本地="
                        + MatchNaming.GetFormatDisplayName(session.PendingFormat, session.PendingAscent));
                    Gateway.LeaveRace();
                    TearDownSession("ruleset_mismatch");
                    PublishIdleStatus(CsrLoc.T("status.ruleset_mismatch",
                        MatchNaming.GetFormatDisplayName(hostFormat, hostAscent),
                        MatchNaming.GetFormatDisplayName(session.PendingFormat, session.PendingAscent)));
                    NotifyStateChanged();
                    return;
                }
                // 玩法维度同样必须严格一致: 标准玩法与纯体术匹配到同一房即退房重排
                if (RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs))
                {
                    PcsrRuleFormat hostFmt;
                    int hostAsc;
                    bool hostRated;
                    PcsrPlaystyle hostPlaystyle;
                    RoomMagicCodec.ParseMagicAutoEndMs(race.AutoEndMs, out hostFmt, out hostAsc, out hostRated, out hostPlaystyle);
                    if (hostPlaystyle != session.PendingPlaystyle)
                    {
                        session.StrictRulesetJoin = false;
                        PcsrLog.LogWarning("[PeakCSR] 玩法不一致，退出房间 [" + race.InviteCode + "]: 房主="
                            + hostPlaystyle + ", 本地=" + session.PendingPlaystyle);
                        Gateway.LeaveRace();
                        TearDownSession("playstyle_mismatch");
                        PublishIdleStatus(CsrLoc.T("status.playstyle_mismatch"));
                        NotifyStateChanged();
                        return;
                    }
                }
            }
            session.StrictRulesetJoin = false;

            // 房间身份闸门: 非本版本 PCSR 房一律不进
            // 覆盖三条路径: 大厅匹配 / 邀请码 / 练习交棒
            if (!RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs))
            {
                PcsrLog.LogWarning("[PeakCSR] 拒绝加入非本版本 PCSR 房 [" + race.InviteCode + "] autoEnd="
                    + race.AutoEndMs + " (非 PCSR 房)，立即退出。");
                session.StatusMessage = CsrLoc.T("status.non_pcsr_room_skipped");
                try { Gateway.LeaveRace(); } catch { }
                TearDownSession("non_pcsr_room");
                NotifyStateChanged();
                return;
            }

            // 自定义规则闸门: 房间规则不是原版时立刻把本局降为不计分
            ApplyCustomRuleGate(session, race);

            Matchmaker.RegisterRoomEntry(session, race);
            NotifyStateChanged();
        }

        // 房间规则快照 -> 本局计分属性
        public bool ApplyCustomRuleGate(MatchSession session, RaceInfo race)
        {
            if (session == null || race == null) return false;
            if (!CustomRuleGuard.IsDirtyRace(race)) return false;

            string desc = CustomRuleGuard.Describe(race);
            bool turned = session.DowngradeToUnrated(desc);
            if (!turned) return false;

            PcsrLog.LogWarning("[PeakCSR] 房间 [" + race.InviteCode + "] 规则非原版 (" + desc
                + ")，本局强制改为不计分。状态=" + session.State);
            // 提示只在真正发生转变时推一次, 避免每帧刷屏
            Gateway.PushSystemChat(CsrLoc.T("chat.custom_rules.unrated", desc));
            session.StatusMessage = CsrLoc.T("status.custom_rules_unrated");
            NotifyStateChanged();
            return true;
        }

        // 对局中被切出地图场景 (掉线 / 被踢 / 读图失败) 的统一收尾入口
        public void OnLeftMatchScene(string sceneName)
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            // 已经结算过 (含正常完赛) 就不再插手
            if (s.State == CsMatchState.Finished) return;
            if (s.SwitchingRerollRoom) return;
            if (s.VoidSubmitted) return;

            // 观察窗正在走: 不要抢判
            if (s.ObservingDisconnect)
            {
                PcsrLog.LogWarning("[PeakCSR] 离开地图场景 (" + sceneName
                    + ") 时观察窗仍在进行，等待观察窗到期再统一结算。");
                return;
            }
            // 只处理真正进入过对局阶段的会话; 建房/等人阶段的场景切换不算
            if (s.State != CsMatchState.LoadingLevel
                && s.State != CsMatchState.Countdown
                && s.State != CsMatchState.Running) return;
            // 必须真的进过地图: 跳过机场直连时 race.Status 先变成 loading,
            // 本地场景此刻还是 Title, 切场景回调会立刻打到 OnLeftMatchScene。
            // 若在此处判死, 会在载图请求发出前就把整局作废掉。
            if (!s.EnteredMatchSceneOnce) return;

            // 本机已阵亡后离场是正常流程 (死亡即退图), 按判负收场而不是作废
            bool wasVoid;
            bool settled = Settlement.ConcludeUnresolved(s, out wasVoid);
            if (wasVoid)
            {
                PcsrLog.LogWarning("[PeakCSR] 对局中离开地图场景 (" + sceneName + ")，本局无法续接，立即作废。");
            }
            else if (settled)
            {
                PcsrLog.LogInfo("[PeakCSR] 本机阵亡后离开地图场景 (" + sceneName + ")，按判负结算。");
            }
        }

        // 是否处于异步房间过渡中 (join/create/leave 在飞)
        public bool IsTransitionBusy(MatchSession s)
        {
            if (s == null) return false;
            if (s.TransitionInFlight && Time.realtimeSinceStartup < s.TransitionDeadline) return true;
            if (s.RoomOpInFlight && s.RoomOpStartedAt > 0f
                && Time.realtimeSinceStartup - s.RoomOpStartedAt < MatchSession.RoomOpTimeoutSeconds) return true;
            return false;
        }

        // 房间已结束: 自动把玩家送回主菜单, 不让任何人卡在结算场景里
        private void TickAutoReturnToMainMenu(MatchSession s)
        {
            if (s == null) return;
            if (s.State != CsMatchState.Finished) return;
            if (s.SwitchingRerollRoom) return;
            if (s.RerollMigrating) return;
            if (MatchTeardownService.AutoReturnRequested) return;

            // 还没离开房间时不抢跑: LeaveRace 走完 (InRace/RaceIsOver 都为 false) 才切场景
            if (Gateway.InRace || Gateway.RaceIsOver)
            {
                // 结算后等太久仍然没退房: 不再等 AutoEndMs, 自己收场
                if (s.SettledAt < 0f) return;
                float waited = Time.realtimeSinceStartup - s.SettledAt;
                if (waited < MatchSession.AutoReturnAfterSettleSeconds) return;

                // 例外: 本机正在有效观看进行中的对局才让位, 最多让位 30 秒 (死房间观战标记不再无限让位)
                if (PcsrLiveRaceGate.IsEffectivelyWatchingLiveRace() && !HasPendingMatchIntent())
                {
                    if (_watchYieldSince < 0f) _watchYieldSince = Time.realtimeSinceStartup;
                    if (Time.realtimeSinceStartup - _watchYieldSince < WatchYieldMaxSeconds) return;
                }
                else
                {
                    _watchYieldSince = -1f;
                }

                PcsrLog.LogWarning("[PeakCSR] 结算完成已 " + (int)waited
                    + "s 仍未退房 (服务端 AutoEndMs 尚未到期)，强制执行返回主菜单。");
                // ReturnToMainMenu 内部会 LeaveMatch + 断实时连接 + LoadScene("Title")
                MatchTeardownService.ReturnToMainMenu(false);
                return;
            }

            PcsrLog.LogInfo("[PeakCSR] 房间已收尾且玩家仍停留在结算场景，自动返回主菜单。");
            MatchTeardownService.ReturnToMainMenu(false);
        }

        // ===== RaceUpdated 事件 (原 OnRaceUpdated) =====
        private void OnRaceUpdated(RaceInfo race)
        {
            MatchSession s = _currentSession;
            if (s == null) return;

            if (race == null)
            {
                // 迁移期旧房被丢弃是预期的, 不能当成房间消失去收尾
                if (s.SwitchingRerollRoom || s.RerollMigrating)
                {
                    return;
                }
                // 主动清理迟到房间产生的空回调
                if (s.SuppressRaceClosedTeardown)
                {
                    PcsrLog.LogInfo("[PeakCSR] 清理迟到房间产生的空回调，忽略。");
                    return;
                }
                // 过渡动作在飞时, 旧的 null 回调属于"上一次房间关闭", 不能当成当前房间已关
                if (IsTransitionBusy(s))
                {
                    PcsrLog.LogInfo("[PeakCSR] 过渡期收到旧房关闭回调，忽略。");
                    return;
                }
                // 建房/换房前的主动退房同样是预期内的关闭
                if (s.SuppressRaceClosedUntil > 0f
                    && Time.realtimeSinceStartup < s.SuppressRaceClosedUntil)
                {
                    PcsrLog.LogInfo("[PeakCSR] 预期内的退房回调 (建房/换房前清理)，忽略。");
                    return;
                }
                // 关键修正: race 消失绝不等于判负。
                // 掉线 / 被踢 / Photo 房间断线 / socket 看门狗重连 / 换图过程 都会让 CurrentRace 变 null。
                if (s.State == CsMatchState.LoadingLevel || s.State == CsMatchState.Countdown || s.State == CsMatchState.Running)
                {
                    Guardian.BeginDisconnectObservation(s, s.DisconnectReason.Length > 0 ? s.DisconnectReason : "race disappeared");
                }
                else if (s.State != CsMatchState.Idle && s.State != CsMatchState.Finished && !s.ObservingDisconnect)
                {
                    TearDownSession("race_closed");
                    PublishIdleStatus(CsrLoc.T("status.closed"));
                    NotifyStateChanged();
                }
                return;
            }

            // 房号守卫: 非当前会话房间的快照绝不写进会话 (换房过渡期由 JoinConvergeTarget 回调显式登记新房号)
            if (!string.IsNullOrEmpty(s.InviteCode)
                && !string.IsNullOrEmpty(race.InviteCode)
                && !string.Equals(s.InviteCode, race.InviteCode, StringComparison.OrdinalIgnoreCase))
            {
                if (!s.SwitchingRerollRoom && !s.RerollMigrating)
                {
                    PcsrLog.LogWarning("[PeakCSR] 忽略非当前会话房号的 RaceUpdated: 会话房="
                        + s.InviteCode + ", 快照房=" + race.InviteCode);
                    return;
                }
                return;
            }

            // 房间回来了: 与 guardian tick 用同一套恢复证据 (实时连接 + 未完赛房间)
            if (Guardian.TryRecoverFromObservation(s, race))
            {
                PcsrLog.LogInfo("[PeakCSR] 观察窗内房间已恢复，继续对局。");
            }
            else if (s.ObservingDisconnect)
            {
                // 恢复被拒: 观察窗仍有效, 这份快照不参与结算
                return;
            }

            // 房间真的回来了: 之前的退房抑制到此为止。
            // 这里不能刷新排队意图窗口: 房间快照每秒都在更新,
            // 一直延长会让结算后的地图遮蔽白白多持续一整个窗口。
            s.SuppressRaceClosedUntil = -1f;

            TrackOpponentKickOutcome(s, race);
            s.SyncFromRaceInfo(race);
        }

        // 服务端快照是移除是否生效的唯一可靠证据:
        //   - 待确认的对手已从成员表消失 -> 移除确实落地, 冷却正式保留
        //   - 超过移除超时仍挂在房里    -> 移除失败/回调丢失, 撤销冷却以便重试
        private static void TrackOpponentKickOutcome(MatchSession s, RaceInfo race)
        {
            if (s == null) return;
            if (string.IsNullOrEmpty(s.PendingKickSteamId)) return;

            bool stillPresent = false;
            if (race != null && race.Participants != null)
            {
                for (int i = 0; i < race.Participants.Count; i++)
                {
                    RaceParticipant p = race.Participants[i];
                    if (p == null || p.Removed || p.IsSpectator) continue;
                    if (!string.Equals(p.SteamId, s.PendingKickSteamId, StringComparison.Ordinal)) continue;
                    stillPresent = true;
                    break;
                }
            }

            if (!stillPresent)
            {
                s.ConfirmOpponentKick();
                return;
            }

            if (s.PendingKickAt > 0f
                && Time.realtimeSinceStartup - s.PendingKickAt > MatchSession.RoomOpTimeoutSeconds)
            {
                PcsrLog.LogWarning("[PeakCSR] 移出对手后 " + MatchSession.RoomOpTimeoutSeconds
                    + "s 仍未在服务端快照中消失，撤销本次冷却以便重新尝试。");
                s.RollbackOpponentKick();
            }
        }

        // ===== 存活探测 (PING) =====
        // 服务端在对手离开后会短暂保留成员快照, 只靠 RunnerCount 无法区分
        // "对手真在房里" 与 "只剩残留成员", 幽灵开赛正是这么来的。
        // 实时包的到达时间是唯一能戳穿残留的证据。
        public void TickPing(MatchSession s, bool force = false)
        {
            if (s == null) return;
            if (string.IsNullOrEmpty(s.OpponentSteamId)) return;
            if (s.State == CsMatchState.Finished) return;
            if (s.State != CsMatchState.WaitingOpponent
                && s.State != CsMatchState.Countdown
                && s.State != CsMatchState.LoadingLevel
                && s.State != CsMatchState.Running) return;
            if (s.MatchVoided) return;

            float now = Time.realtimeSinceStartup;
            if (!force && now < s.NextPingSendAt) return;
            s.NextPingSendAt = now + MatchSession.PingIntervalSeconds;
            try
            {
                Gateway.SendChat(PcsrProtocol.EncodePing());
            }
            catch
            {
            }
        }

        // 版本/模组闸门 (委托 MatchGateEvaluator)
        private void EvaluateVersionGate(MatchSession s) { Gates.EvaluateVersionGate(s); }
        private void TickVersionReevaluate(MatchSession s) { Gates.TickVersionReevaluate(s); }
        private void EvaluateModSetGate(MatchSession s) { Gates.EvaluateModSetGate(s); }
        private void ClearOpponentModBlock(MatchSession s) { Gates.ClearOpponentModBlock(s); }
        private void RecomputeBlockReason(MatchSession s) { Gates.RecomputeBlockReason(s); }

        // 开赛倒计时 / 看门狗 / 队列文案 (委托 MatchStartFlow)
        private void BeginStartCountdown(MatchSession s) { StartFlow.BeginStartCountdown(s); }
        private void TickStartCountdown(MatchSession s) { StartFlow.TickStartCountdown(s); }
        public bool TickStartWatchdog(MatchSession s) { return StartFlow.TickStartWatchdog(s); }
        public void TickLoadingWatchdog(MatchSession s) { StartFlow.TickLoadingWatchdog(s); }
        internal void RefreshQueueStatusText(MatchSession s) { StartFlow.RefreshQueueStatusText(s); }

        // =====================================================
        // 双轨 Tick 管道 (由 Boot 层的 MonoBehaviour 驱动)
        // =====================================================

        // 全局服务: 无论当前处于什么状态 (Idle/Finished) 都要驱动
        // 游戏本体登顶信号读取 (与 EndScreen banner 使用的 stats.won 同源)
        private static bool IsLocalPlayerWonInGame()
        {
            try
            {
                Character c = Character.localCharacter;
                if (c == null || c.refs == null || c.refs.stats == null) return false;
                return c.refs.stats.won;
            }
            catch
            {
                return false;
            }
        }

        // 本机角色是否已阵亡
        internal static bool IsLocalPlayerDeadInGame()
        {
            try
            {
                Character c = Character.localCharacter;
                if (c == null || c.data == null) return false;
                return c.data.dead;
            }
            catch
            {
                return false;
            }
        }

        // 供对局收尾链路判断"这次离图是不是阵亡导致的"
        public bool IsLocalDead()
        {
            return IsLocalPlayerDeadInGame();
        }

        public void TickGlobalServices()
        {
            MatchSession s = _currentSession;

            // 聊天框晚就绪时补推积压的系统消息
            Gateway.TickPendingSystemChat();
            Matchmaker.TickQueueHeartbeat();

            // 在途请求看门狗: 回调丢失时必须能自己解锁, 否则匹配会永久静默
            Matchmaker.TickInFlightWatchdog();
            if (s != null)
            {
                // 延迟退房必须在状态判断之前驱动:
                // 作废后 _state 立刻变成 Finished, 如果放在后面就永远不会被执行。
                Guardian.TickRetireLobby(s);
                // VOID 未送达时持续补发, 且房主侧主动把掉线对手移出房间
                Guardian.TickVoidResend(s);
                Guardian.TickForfeitResend(s);
                Guardian.TickHostOpponentRemoval(s);
                // 收尾回主菜单也走全局管道
                TickAutoReturnToMainMenu(s);
            }
        }

        // 离开当前场景/回主菜单前的统一结算闸门
        public bool TrySettlePendingBeforeExit()
        {
            MatchSession s = _currentSession;
            if (s == null) return false;
            if (s.State == CsMatchState.Finished) return false;
            if (s.VoidSubmitted) return false;
            if (!s.EnteredMatchSceneOnce) return false;

            // 本机已阵亡: 这是确定性负局, 必须走判负而不是作废
            // 其余情况无法确认结果, 走作废 (双方不计分)
            bool wasVoid;
            bool settled = Settlement.ConcludeUnresolved(s, out wasVoid);
            if (wasVoid) PcsrLog.LogWarning("[PeakCSR] 离开前本局仍未结算，按作废收场。");
            return settled;
        }

        // 活动会话: 仅当 CurrentSession 存在时驱动
        public void TickActiveSession()
        {
            MatchSession s = _currentSession;
            if (s == null) return;

            // 记录实时 socket 首次可用的时刻, 握手的宽限期从这里起算
            if (s.LiveConnectedSince < 0f && Gateway.LiveConnected) s.LiveConnectedSince = Time.realtimeSinceStartup;

            // 过渡动作期间记下的离开意图: 过渡结束 (或超时作废) 后立刻执行
            if (s.PendingLeaveRequest
                && (!s.TransitionInFlight || Time.realtimeSinceStartup >= s.TransitionDeadline))
            {
                s.PendingLeaveRequest = false;
                s.TransitionInFlight = false;
                PcsrLog.LogInfo("[PeakCSR] 执行过渡期间记下的离开请求。");
                LeaveMatch();
                return;
            }

            _phaseMachine.Tick(s);

            // 本机登顶信号: 只作为"我方已完赛"的事实, 广播 PEAK 给对手
            if (s.State == CsMatchState.Running
                && !s.MatchVoided && !s.DisconnectConfirmed && !s.VoidSubmitted
                && !s.SelfPeaked
                && IsLocalPlayerWonInGame())
            {
                long elapsedMs = Gateway.TimerElapsedMs;
                if (elapsedMs <= 0 && s.MatchStartTime > 0f)
                {
                    elapsedMs = (long)((Time.realtimeSinceStartup - s.MatchStartTime) * 1000f);
                }
                PcsrLog.LogInfo("[PeakCSR] 检测到游戏本体登顶信号 (stats.won), 用时 " + elapsedMs + "ms, 广播 PEAK 等待仲裁。");

                // 终段落笔: stats.won 是直升机倒计时结束后的真实完赛时刻
                try
                {
                    s.EnsureRouteSpanRegistered();
                    s.Splits.ObserveCompletion(Gateway.MySteamId, s.Splits.FinalSegmentKey,
                        s.Splits.FinalBoundaryIndex, elapsedMs);
                    if (s.IsNadirRequiredMatch) s.SelfEnteredNadir = true;
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 我方终段记录失败: " + ex.Message);
                }

                s.AnnounceSelfPeak(elapsedMs);
            }

            // PEAK 重发: socket 可能在我方登顶那一刻还没就绪, 未确认送达前持续补发
            if (s.SelfPeaked && !s.SelfPeakBroadcasted && !s.OutcomeDecided)
            {
                s.SelfPeakBroadcastAt = -1f;
                s.AnnounceSelfPeak(s.SelfPeakMs);
            }

            // 段边界快照补建
            if (s.State == CsMatchState.Running) s.TickSegmentPlan();

            // 服务端提前收尾 race 后, RANKED 自己的 UpdateCore 会因 RaceIsOver 停摆,
            // 右上角状态面板与双端进度上报都会冻结。这里每帧补驱动一次, 直到本局真正结算
            RaceAbortGuard.PumpLiveWhileRetired();

            // 本机阵亡信号: 本局禁止复活时阵亡即判负
            if (s.State == CsMatchState.Running
                && !s.MatchVoided && !s.VoidSubmitted
                && IsLocalPlayerDeadInGame())
            {
                if (!s.SelfDiedBroadcasted)
                {
                    int deaths = 1;
                    try
                    {
                        RaceParticipant me = Gateway.Self;
                        if (me != null && me.Deaths > 0) deaths = me.Deaths;
                    }
                    catch
                    {
                    }
                    s.SelfDeaths = deaths;
                    PcsrLog.LogInfo("[PeakCSR] 检测到本机阵亡 (deaths=" + deaths + ")，广播 DIED 宣告。");
                    s.SendDied();
                }
                // 阵亡已是确定性事实, 不必等服务端 dnf 快照或观察窗
                Settlement.ConcludeSelfDeath(s);
            }

            // 登顶先后仲裁 (含双方都到 / 只有我方到 / 只有对手到三种情形)
            if (Settlement.ArbitratePeak(s)) return;

            // 版本闸门复检
            TickVersionReevaluate(s);

            // 开赛倒计时: 双方各自本地起算, 不区分房主/加入方,
            // 否则加入方既看不到聊天框提示也看不到面板秒数
            if (s.State == CsMatchState.WaitingOpponent && s.OpponentVerified && !s.HostStartRequested)
            {
                RaceInfo race = Gateway.CurrentRace;
                if (race != null && PcsrLiveRaceGate.CountActiveRunners(race) >= 2)
                {
                    s.HostStartRequested = true;
                    BeginStartCountdown(s);
                }
            }
            TickStartCountdown(s);
            if (TickStartWatchdog(s)) return;

            // 排队状态文案实时刷新已匹配时长 (倒计时中不覆盖)
            if (s.StartCountdownUntil < 0f
                && (s.State == CsMatchState.SearchingLobby || s.State == CsMatchState.WaitingOpponent))
            {
                RefreshQueueStatusText(s);
            }

            Guardian.TickConnectivityWatch(s);
            // 幽灵开赛: 已进倒计时/载图却始终没有对手握手, 说明对端从未连进来
            Guardian.TickGhostStartGuard(s);
            Guardian.TickOpponentHeartbeat(s);
            Guardian.TickDisconnectObserver(s);
            Votes.Tick(s);
            Handshake.Tick(s);
            TickPing(s);
        }

        // 兼容旧 UI: MatchController.Instance.StatusMessage 的替代读取
        public static string CurrentStatusText
        {
            get
            {
                MatchCoordinator c = _instance;
                return c != null ? c.StatusMessage : CsrLoc.T("status.not_ready");
            }
        }
    }
}
