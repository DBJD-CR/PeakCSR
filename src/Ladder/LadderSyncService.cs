using System;
using System.Collections;
using System.Collections.Generic;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 云端天梯同步编排服务 (原 CloudLeaderboardService 的 MonoBehaviour 外观保留)
    // 协调本地档案与云端权威覆盖、战报双次重试上报、档案缓存。
    // 文案状态: 直接产出已本地化的 UI 状态文案改为枚举 + 参数 (防腐), UI 端按 LocKey 自行渲染
    public sealed class LadderSyncService : MonoBehaviour
    {
        public enum CloudStatusKind
        {
            None,
            Unconfigured,
            Loading,
            Updated,
            Pending,
            Settled,
            Voided,
            Error
        }

        public struct CloudStatusView
        {
            public CloudStatusKind Kind;
            public int Count;
            public int Elo;
            public string Detail;
        }

        public static LadderSyncService Instance { get; private set; }

        // pending 超过这个时长仍未结算, 就认定补不回来了, 允许用云端权威分收敛本地
        private const float PendingConvergeAgeSeconds = 600f;

        // 历史/榜单缓存过期阈值: 超过这个时间即使没结算事件也会重新拉一次
        private const float HistoryStaleSeconds = 120f;
        private const float LeaderboardStaleSeconds = 60f;
        // 历史分页: 初始 60 条, 滚到底一次再追 60 条, 单会话上限 300 条防无限刷读
        private const int MaxHistoryItemsInMemory = 300;
        private float _nextHistoryPageAt;
        private int _historyPageRetry;
        private bool _historyExhausted;
        public bool HasMoreHistory { get { return !_historyExhausted && _history.Count >= CloudLadderClient.HistoryPageSize && _history.Count < MaxHistoryItemsInMemory; } }
        public bool HistoryPageLoading { get; private set; }
        // PB 拉取的重试间隔
        private static readonly float[] PbsFetchRetrySeconds = { 1.5f, 4f };
        // 同一玩家的 PB 拉取在途去重
        private readonly HashSet<string> _pbsPullInFlight = new HashSet<string>(StringComparer.Ordinal);
        // 同一玩家的档案拉取在途去重
        private readonly HashSet<string> _profilePullInFlight = new HashSet<string>(StringComparer.Ordinal);
        // 自身档案拉取在途去重
        private readonly HashSet<string> _myProfileExInFlight = new HashSet<string>(StringComparer.Ordinal);
        // 同一场战报详情的在途去重
        private readonly HashSet<string> _reportDetailInFlight = new HashSet<string>(StringComparer.Ordinal);
        private PendingReportQueue _pendingQueue;

        private CloudLadderClient _client;
        private PlayerProfileBridge _profile;

        // 榜单 / 战绩 两套对称拉取状态机 (在途/看门狗/过期/兜底/强刷冷却)
        private readonly RemoteListCache<CloudRankEntry> _leaderboard = new RemoteListCache<CloudRankEntry>(LeaderboardStaleSeconds);
        private readonly RemoteListCache<CsrHistoryEntry> _history = new RemoteListCache<CsrHistoryEntry>(HistoryStaleSeconds);
        private CloudStatusView _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.None };
        private long _lastRefreshedAtMs;

        // ===== 加载状态看门狗 =====
        private float _myProfileLoadingSince = -1f;
        // 必须大于单次请求的最坏耗时 (主用 20s + 备用 10s) 并留出重试余量
        private const float LoadingWatchdogSeconds = 45f;

        private CloudProfile _myProfile = new CloudProfile();
        private readonly CloudProfileCache _profileCache = new CloudProfileCache();
        // 自身档案请求在途标记
        private bool _myProfileLoading;

        // 写缓存同时记录时刻, 供 TTL 判定
        private void CacheProfile(string steamId, CloudProfile p)
        {
            _profileCache.Put(steamId, p);
        }

        private void InvalidateProfileCache(string steamId)
        {
            _profileCache.Invalidate(steamId);
        }

        // 缓存是否仍在有效期内; 没有时间戳的老条目按过期处理
        private bool IsProfileCacheFresh(string steamId)
        {
            return _profileCache.IsFresh(steamId);
        }

        // ===== PB 补传的 Steam 就绪等待 =====
        // 启动早期 Steam 尚未初始化, GetSteamId64() 返回空串, 此时上传可能 no_steam_id
        // 这里记下"等 Steam 就绪", 由 Update 低频轮询, 拿到身份后自动补推
        private bool _pbAwaitSteam;
        private float _pbNextSteamCheckAt = -1f;
        private float _pbSteamWaitStartedAt = -1f;
        private const float PbSteamCheckIntervalSeconds = 1f;
        // 等待上限: 超时就不再轮询, 交给下次结算/打开档案卡的路径再试
        private const float PbSteamWaitMaxSeconds = 180f;

        // ===== 启动就绪后的首轮拉取 =====
        // 身份就绪后补一次完整首轮 (榜单 + 战绩 + 自身档案), 只跑一次。
        private bool _startupSyncDone;
        private float _startupSyncWaitStartedAt = -1f;
        private float _startupSyncCheckAt = -1f;
        private const float StartupSyncCheckIntervalSeconds = 1f;
        private const float StartupSyncWaitMaxSeconds = 180f;


        // ===== 版本公告 (委托 VersionCheckService) =====
        private VersionCheckService _versionCheck;

        private VersionCheckService VersionCheck
        {
            get { return _versionCheck ?? (_versionCheck = new VersionCheckService(this)); }
        }

        // 供协作类取用底层客户端
        internal CloudLadderClient Client { get { return _client; } }

        public IReadOnlyList<CloudRankEntry> Entries { get { return _leaderboard.Items; } }
        public bool IsLoading { get { return _leaderboard.Loading; } }
        public CloudStatusView Status { get { return _cloudStatus; } }
        public long LastRefreshedAtMs { get { return _lastRefreshedAtMs; } }
        public IReadOnlyList<CsrHistoryEntry> History { get { return _history.Items; } }
        public bool HistoryLoading { get { return _history.Loading; } }
        public CloudProfile MyProfile { get { return _myProfile; } }
        // 云端版本公告快照 (可能为 null, 表示尚未成功拉取)
        public VersionCheckInfo VersionInfo { get { return _versionCheck != null ? _versionCheck.VersionInfo : null; } }

        // 兼容外观: 旧 UI 读取的本地化文案 (由 StatusView 现渲染, 不再持久化存文案)
        public string CloudStatus
        {
            get { return RenderStatus(_cloudStatus); }
        }

        public static string RenderStatus(CloudStatusView s)
        {
            switch (s.Kind)
            {
                case CloudStatusKind.Unconfigured: return CsrLoc.T("cloud.unconfigured");
                case CloudStatusKind.Loading: return CsrLoc.T("cloud.loading");
                case CloudStatusKind.Updated: return CsrLoc.T("cloud.updated", s.Count);
                case CloudStatusKind.Pending: return CsrLoc.T("cloud.pending");
                // Detail / 验证方式都是内部码, 播报前统一转中文
                case CloudStatusKind.Settled: return CsrLoc.T("cloud.settled", s.Elo, PlayerFacingReason.Describe(s.Detail));
                case CloudStatusKind.Voided:
                    return s.Detail != "client_void"
                        ? CsrLoc.T("cloud.voided_reason", s.Elo, ReportReasonText.DescribeVoidReason(s.Detail))
                        : CsrLoc.T("cloud.voided", s.Elo);
                case CloudStatusKind.Error: return CsrLoc.T("cloud.error", PlayerFacingReason.Describe(s.Detail));
                default: return "";
            }
        }

        internal void Initialize(CloudLadderClient client, PlayerProfileBridge profile)
        {
            _client = client;
            _profile = profile;
            _versionCheck = new VersionCheckService(this);
            _pendingQueue = new PendingReportQueue(this);
        }

        // 待补传队列 (委托 PendingReportQueue)
        private PendingReportQueue Queue
        {
            get { return _pendingQueue ?? (_pendingQueue = new PendingReportQueue(this)); }
        }

        // 协作类写回统一状态
        internal void SetCloudStatus(CloudStatusView view)
        {
            _cloudStatus = view;
        }

        private void Awake()
        {
            Instance = this;
        }

        // 云端权威结算完成后在聊天框播报一次, 让玩家明确知道分数已入账
        internal static void AnnounceCloudSettled(int elo, string verifyMethod, bool isVoid = false)
        {
            try
            {
                MatchCoordinator coordinator = MatchCoordinator.Instance;
                if (coordinator == null) return;
                if (isVoid)
                {
                    string voidReason = ReportReasonText.DescribeVoidReason(
                        string.IsNullOrEmpty(verifyMethod) ? "unknown" : verifyMethod);
                    coordinator.Gateway.PushSystemChat(CsrLoc.T("chat.match.void_settled", elo, voidReason));
                    return;
                }
                string detail = PlayerFacingReason.Describe(
                    string.IsNullOrEmpty(verifyMethod) ? "cloud" : verifyMethod);
                coordinator.Gateway.PushSystemChat(CsrLoc.T("chat.match.settled", elo, detail));
            }
            catch
            {
            }
        }

        // 退出前再落一次盘: 条目可能在 Update 里改过 Attempts
        private void OnApplicationQuit()
        {
            Queue.SavePendingReports();
            // PB 待补传队列也必须落盘, 否则退出后这批 PB 永远上不了云
            PersonalBestService pb = PersonalBestService.Instance;
            if (pb != null) pb.FlushOnQuit();
        }

        private void Start()
        {
            // 先把上次退出时没送出去的战报捡回来, 再谈拉取
            Queue.LoadPendingReports();

            // 启动阶段缓存必然为空, 用非强制刷新
            RefreshLeaderboard(false);
            SyncMyCloudProfile();
            // 启动即尝试补传上一局没收尾的战报
            DrainPendingReports();
            // 上次退出时没推成功的 PB 也顺手补一次
            SyncPendingPbs();
            // 版本公告: 越早拿到越好, 排队前就能拦住过期客户端
            RefreshVersionCheck(false);
        }

        // ===== 版本公告 (委托 VersionCheckService) =====

        // 主动刷新版本公告, force=false 时刚查过就跳过
        public void RefreshVersionCheck(bool force = false) { VersionCheck.Refresh(force); }

        // 供 MatchCoordinator 排队前置判断: 返回非空字符串表示应当拦截并展示该提示
        public string BlockReasonForQueue() { return VersionCheck.BlockReasonForQueue(); }

        // 手动点击发起匹配时排队前即时校验封禁: 节流 15 秒, 失败不阻断 (后台 300s 轮询兜底), 返回是否真的发起了检查
        private float _lastPreQueueBanCheckAt = -999f;
        public bool TryPreQueueBanCheck()
        {
            if (!IsCloudConfigured()) return false;
            float now = Time.realtimeSinceStartup;
            if (now - _lastPreQueueBanCheckAt < 15f) return false;
            _lastPreQueueBanCheckAt = now;
            string steamId = SafeSteamId();
            if (string.IsNullOrEmpty(steamId)) return false;
            StartCoroutine(FetchBanRoutine(steamId));
            return true;
        }

        public string MinSupported { get { return VersionCheck.MinSupported; } }

        // ===== 待补传队列 (委托 PendingReportQueue) =====

        // 战报在重试窗口内未结算时由 CloudLadderClient 回调登记
        public void EnqueuePendingReport(MatchReportRequest request) { Queue.EnqueuePendingReport(request); }

        public int PendingReportCount { get { return Queue.Count; } }
        public int DroppedReportCount { get { return Queue.DroppedReportCount; } }

        // 把队列里到期的战报逐条重投 (只跑一个协程, 避免并发互踩)
        public void DrainPendingReports() { Queue.Drain(); }

        // PB 积压的周期补推
        private const float PendingPbRetrySeconds = 300f;
        private float _lastPendingPbPushAt = -999f;

        private void TickPendingPbPush()
        {
            PersonalBestService pb = PersonalBestService.Instance;
            if (pb == null) return;
            // 顺带驱动 PB 台账在 Steam 就绪/换号时绑定到正确账号
            pb.EnsureLoadedForCurrentPlayer();
            LocalReportArchive archive = LocalReportArchive.Instance;
            if (archive != null) archive.EnsureLoaded();

            if (!IsCloudConfigured()) return;
            if (!pb.HasPendingUpload) return;
            if (Time.realtimeSinceStartup - _lastPendingPbPushAt < PendingPbRetrySeconds) return;
            _lastPendingPbPushAt = Time.realtimeSinceStartup;
            SyncPendingPbs();
        }

        // ===== 行为惩罚与封禁状态 =====
        private float _nextBanCheckAt;
        private const float BanPollSeconds = 300f;

        private void TickBanStatus()
        {
            if (!IsCloudConfigured()) return;
            if (Time.realtimeSinceStartup < _nextBanCheckAt) return;
            _nextBanCheckAt = Time.realtimeSinceStartup + BanPollSeconds;
            string steamId = SafeSteamId();
            if (string.IsNullOrEmpty(steamId)) return;
            StartCoroutine(FetchBanRoutine(steamId));
        }

        private IEnumerator FetchBanRoutine(string steamId)
        {
            yield return _client.FetchBanStatus(steamId, delegate (CloudLadderClient.BanStatus s)
            {
                if (s == null) return;
                bool wasBanned = CloudBanGuard.IsActive;
                CloudBanGuard.Set(s.Banned, s.UntilAtMs, s.Reason);
                if (s.Banned && !wasBanned)
                {
                    LobbyHighlightService.ReportPenalty(2, s.UntilAtMs, "", "");
                }
                BehaviorPenaltyService svc = BehaviorPenaltyService.Instance;
                if (svc != null && s.HasBehavior)
                {
                    svc.MergeCloudState(s.Marked, s.CooldownUntilMs, s.CooldownStage, s.StrikesInCycle, s.Warnings);
                }
            });
        }

        // 上报行为事件 (含标记/冷却状态), 异步且失败不影响游戏
        public void PushBehaviorEvent(string steamId, string kind, string matchKey, float gap,
            float opponentProgress, BehaviorPenaltyService state)
        {
            if (!IsCloudConfigured() || string.IsNullOrEmpty(steamId)) return;
            var payload = new BehaviorEventRequest
            {
                ReporterSteamId = steamId,
                SteamId = steamId,
                Kind = kind ?? "",
                MatchKey = matchKey ?? "",
                Gap = gap,
                OpponentProgress = opponentProgress,
                Marked = state != null && state.Marked,
                CooldownStage = state != null ? state.CooldownStage : 0,
                StrikesInCycle = state != null ? state.StrikesInCycle : 0,
                Warnings = state != null ? state.Warnings : 0,
                CooldownUntilMs = state != null ? state.CooldownUntilMs : 0
            };
            StartCoroutine(PushBehaviorRoutine(payload));
        }

        private IEnumerator PushBehaviorRoutine(BehaviorEventRequest req)
        {
            yield return _client.PushBehaviorEvent(req, delegate (bool ok, string err)
            {
                if (!ok && !string.IsNullOrEmpty(err))
                {
                    PcsrLog.LogInfo("[PeakCSR] 行为事件上报失败 (可忽略): " + err);
                }
            });
        }

        private void Update()
        {
            // 请求闸门泄漏兜底: 必须在加载状态看门狗之前跑, 否则后续请求全卡在排队
            try { CloudLadderClient.TickRequestSlotWatchdog(); } catch { }
            TickBanStatus();
            // 快照因结算失效后的补偿重拉
            TickMyProfileResync();
            // 加载状态兜底: 回调丢失时不至于永久卡在 Loading
            TickLoadingWatchdog();
            // 版本公告的周期刷新: 失败也要重试, 否则云端临时不可达会永久放行
            TickVersionCheck();
            // 启动阶段被 Steam 身份挡住的那次 PB 补传
            TickPendingPbSync();
            // 积压 PB 的低频重推 (无积压时直接返回, 不产生任何请求)
            TickPendingPbPush();
            // 启动首次拉取的补跑 (等 Steam/网络就绪)
            TickStartupSync();

            // 待补传队列的定时驱动 (比协程更好控: 玩家在任意界面都在补传)
            Queue.TickDue();
        }

        private void TickLoadingWatchdog()
        {
            float now = Time.realtimeSinceStartup;
            if (_leaderboard.CheckWatchdog(now, LoadingWatchdogSeconds))
            {
                if (_cloudStatus.Kind == CloudStatusKind.Loading)
                {
                    _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Error, Detail = "timeout" };
                }
                PcsrLog.LogWarning("[PeakCSR] 天梯拉取超过 " + Mathf.RoundToInt(LoadingWatchdogSeconds)
                    + "s 未返回，已强制解除加载态，可手动刷新重试。");
            }

            if (_history.CheckWatchdog(now, LoadingWatchdogSeconds))
            {
                PcsrLog.LogWarning("[PeakCSR] 历史战绩拉取超过 " + Mathf.RoundToInt(LoadingWatchdogSeconds)
                    + "s 未返回，已强制解除加载态。");
            }

            if (_myProfileLoading && _myProfileLoadingSince > 0f
                && now - _myProfileLoadingSince > LoadingWatchdogSeconds)
            {
                _myProfileLoading = false;
                _myProfileLoadingSince = -1f;
                PcsrLog.LogWarning("[PeakCSR] 自身档案拉取超过 " + Mathf.RoundToInt(LoadingWatchdogSeconds)
                    + "s 未返回，已强制解除在途标记。");
            }
        }

        // 版本公告的定时重拉
        private void TickVersionCheck()
        {
            VersionCheck.TickVersionCheck();
        }

        // 等 Steam 身份就绪后补一次启动首轮拉取
        private void TickStartupSync()
        {
            if (_startupSyncDone) return;
            float now = Time.realtimeSinceStartup;
            if (now < _startupSyncCheckAt) return;
            _startupSyncCheckAt = now + StartupSyncCheckIntervalSeconds;

            if (string.IsNullOrEmpty(SafeSteamId()))
            {
                if (_startupSyncWaitStartedAt < 0f) _startupSyncWaitStartedAt = now;
                // 离线/Steam 未启动: 放弃轮询, 交给面板打开时的兜底补拉
                if (now - _startupSyncWaitStartedAt > StartupSyncWaitMaxSeconds)
                {
                    _startupSyncDone = true;
                    PcsrLog.LogInfo("[PeakCSR] 等待 Steam 身份超时, 启动首轮拉取交给面板兜底。");
                }
                return;
            }

            _startupSyncDone = true;
            // 早期那次若已成功就不必再打一枪, 失败/为空才强制重拉
            if (_leaderboard.Count == 0 || _cloudStatus.Kind == CloudStatusKind.Error)
            {
                RefreshLeaderboard(true);
            }
            // 战绩在启动路径里从未拉过, 在就绪后补一次
            RefreshHistory(true);
        }


        public bool IsCloudConfigured()
        {
            return _client != null && _client.IsCloudConfigured();
        }

        // 玩家在手册里切换接入点后调用
        public void ResetForEndpointSwitch()
        {
            _myProfileLoading = false;
            _myProfileLoadingSince = -1f;
            VersionCheck.ResetForEndpointSwitch();

            // 旧接入点的数据全部作废, 否则会误以为新节点已有数据
            _leaderboard.ResetForEndpointSwitch();
            _history.ResetForEndpointSwitch();
            _historyExhausted = false;
            _historyPageRetry = 0;
            _nextHistoryPageAt = 0f;
            _profileCache.Clear();

            _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Loading };
            PcsrLog.LogInfo("[PeakCSR] 接入点切换: 已清空旧接入点缓存与在途状态，准备重拉。");
        }

        // 手册展示"当前实际地址"用; 直接问客户端, 它每次都会按接入点策略现算
        public string ActiveEndpointUrl()
        {
            try
            {
                return _client != null ? _client.ActiveBaseUrl() : "";
            }
            catch
            {
                return "";
            }
        }

        // 手册展示通道故障切换顺序用 (自动模式返回整条链)
        public System.Collections.Generic.List<string> EndpointChain()
        {
            try
            {
                return _client != null ? _client.ChannelChain() : null;
            }
            catch
            {
                return null;
            }
        }


        public static string FormatRefreshClockStatic(long utcMs)
        {
            return CloudLadderClient.FormatRefreshClock(utcMs);
        }

        // 面板缓存为空时的兜底拉取 (打开菜单/面板时调用)
        public void EnsureLeaderboardLoaded()
        {
            if (!IsCloudConfigured()) return;
            if (!_leaderboard.TryBeginEnsureFetch()) return;
            StartCoroutine(FetchLeaderboardRoutine());
        }

        // 战绩缓存为空时的兜底拉取 (打开面板时调用), 同样有上限与退避
        public void EnsureHistoryLoaded()
        {
            if (!IsCloudConfigured()) return;
            if (!_history.TryBeginEnsureFetch()) return;
            StartCoroutine(FetchHistoryRoutine());
        }

        // force = false: 缓存还新鲜就直接复用, 避免每次回主菜单都打一次请求
        // force = true 同样受最小间隔约束
        public void RefreshLeaderboard(bool force = true)
        {
            if (!IsCloudConfigured())
            {
                _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Unconfigured };
                return;
            }
            // 防止连点刷新导致多个协程并发覆盖条目
            if (_leaderboard.Loading) return;
            if (force)
            {
                if (!_leaderboard.TryStartForceRefresh()) return;
                // 玩家主动刷新: 重置兜底配额, 允许再试一轮
                _leaderboard.ResetEnsureQuota();
            }
            else if (!_leaderboard.IsStale)
            {
                return;
            }
            StartCoroutine(FetchLeaderboardRoutine());
        }

        public void SyncMyCloudProfile()
        {
            if (!IsCloudConfigured()) return;
            // 在途去重: 重复请求会各自回灌一次, 后到的那次修订号已变, 只会刷一条"快照过期"
            if (_myProfileLoading) return;
            // 有新请求在跑时, 之前排队的补偿重拉已被它覆盖
            _myProfileResyncPending = false;
            StartCoroutine(FetchMyProfileRoutine());
        }

        // 快照因"期间发生过结算"被丢弃后的补偿重拉
        private bool _myProfileResyncPending;
        private float _myProfileResyncAt = -1f;
        private const float MyProfileResyncDelaySeconds = 0.5f;
        // 同一局内允许的补拉次数上限: 防止极端时序下无限重试
        private const int MyProfileResyncMaxPerSession = 3;
        private int _myProfileResyncCount;

        // 结算落地时清零补拉配额: 新的一局可以重新获得补偿机会
        internal void ResetMyProfileResyncBudget()
        {
            _myProfileResyncCount = 0;
        }

        private void ScheduleMyProfileReSync()
        {
            if (!IsCloudConfigured()) return;
            if (_myProfileResyncCount >= MyProfileResyncMaxPerSession) return;
            if (_myProfileResyncPending) return;

            _myProfileResyncPending = true;
            _myProfileResyncAt = Time.realtimeSinceStartup + MyProfileResyncDelaySeconds;
            _myProfileResyncCount++;
        }

        // 由 Update 驱动: 在途放开且到点就补一次
        private void TickMyProfileResync()
        {
            if (!_myProfileResyncPending) return;
            if (_myProfileLoading) return;
            if (Time.realtimeSinceStartup < _myProfileResyncAt) return;

            _myProfileResyncPending = false;
            if (!IsCloudConfigured()) return;
            PcsrLog.LogInfo("[PeakCSR] 自身档案快照因结算失效，正在补拉一次权威档案。");
            StartCoroutine(FetchMyProfileRoutine());
        }

        // 把本地新刷新的 PB 推到云端 (打完后由面板刷新路径驱动)
        public void SyncPendingPbs()
        {
            PersonalBestService pb = PersonalBestService.Instance;
            if (pb != null) pb.EnsureLoadedForCurrentPlayer();
            if (!IsCloudConfigured()) return;
            // 挂起等 Steam 就绪后由 Update 补推
            if (string.IsNullOrEmpty(SafeSteamId()))
            {
                BeginAwaitSteamForPbs();
                return;
            }
            _pbAwaitSteam = false;
            if (pb == null || !pb.IsBoundToCurrentPlayer) return;
            List<PersonalBest> pending = pb.DrainPendingUpload();
            if (pending == null || pending.Count == 0) return;
            StartCoroutine(PushPbsRoutine(pending));
        }

        // 记下"等 Steam 身份"并安排下一次检查
        private void BeginAwaitSteamForPbs()
        {
            float now = Time.realtimeSinceStartup;
            if (!_pbAwaitSteam) _pbSteamWaitStartedAt = now;
            _pbAwaitSteam = true;
            _pbNextSteamCheckAt = now + PbSteamCheckIntervalSeconds;
        }

        // 轮询 Steam 身份, 一旦可用就补推一次 PB
        private void TickPendingPbSync()
        {
            if (!_pbAwaitSteam) return;
            float now = Time.realtimeSinceStartup;
            if (now < _pbNextSteamCheckAt) return;
            _pbNextSteamCheckAt = now + PbSteamCheckIntervalSeconds;

            if (string.IsNullOrEmpty(SafeSteamId()))
            {
                // 等太久还没身份 (离线/Steam 未启动): 停止轮询, 避免永久每秒判断
                if (now - _pbSteamWaitStartedAt > PbSteamWaitMaxSeconds)
                {
                    _pbAwaitSteam = false;
                    PcsrLog.LogWarning("[PeakCSR] 等待 Steam 身份超时, PB 补传推迟到下次结算。");
                }
                return;
            }

            _pbAwaitSteam = false;
            SyncPendingPbs();
        }

        // 拉取 PB: 自己的进本地台账, 别人的只进内存缓存 (供档案卡展示)
        public void PullPbs(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            if (!IsCloudConfigured())
            {
                // 未配置云端也回一句"结束", 否则档案卡会永远停在"正在拉取"状态
                EventBus.PublishPbsFetchCompleted(steamId, false);
                return;
            }
            // 在途去重: 档案卡重开/切页可能连发多次, 只跑一次
            if (_pbsPullInFlight.Contains(steamId)) return;
            StartCoroutine(FetchPbsRoutine(steamId));
        }

        // 战报回看: 本地归档优先, 未命中再问云端
        // 回调参数: 战报数据 (永不为 null), 来源 (local / cloud / none)
        public void RequestReportDetail(CsrHistoryEntry entry, Action<CsrPostMatchData, string> onDone)
        {
            if (entry == null)
            {
                if (onDone != null) onDone(null, "none");
                return;
            }

            // 1) 本地归档: 完整分段, 零请求
            LocalReportArchive archive = LocalReportArchive.Instance;
            if (archive != null)
            {
                CsrReportLookup hit = archive.TryFind(entry.InviteCode, entry.Seed);
                if (hit.Found && hit.Data != null)
                {
                    // 归档里的 ELO 是本地乐观结算的结论, 与云端权威结算可能不同
                    ApplyCloudEloVerdict(hit.Data, entry);
                    // 本地命中也先合并历史行里的作废码/完赛原因/宝石, 异步再去拉云端异常摘要
                    PostMatchReportBuilder.MergeCloudMeta(hit.Data, entry, null);
                    PostMatchReportBuilder.ApplyRouteSignatureFromSplits(hit.Data);
                    // 本地归档缺失异常记录时异步补拉云端 (对手上报的异常只有云端有); 已有则不额外发请求
                    bool needCloudExtras = IsCloudConfigured() && !string.IsNullOrEmpty(entry.MatchKey)
                        && (hit.Data.CloudIntegrity.Count == 0 || hit.Data.Integrity == null);
                    if (needCloudExtras)
                    {
                        StartCoroutine(FetchAndMergeCloudExtras(hit.Data, entry, onDone));
                    }
                    else if (onDone != null)
                    {
                        onDone(hit.Data, "local");
                    }
                    return;
                }
            }

            // 2) 云端分段: 只有历史行能提供基础信息时才有意义
            if (!IsCloudConfigured() || string.IsNullOrEmpty(entry.MatchKey))
            {
                if (onDone != null) onDone(BuildReportFromHistory(entry), "history");
                return;
            }
            // 在途去重: 连点同一行只发一条请求, 先给历史行的基础信息
            if (_reportDetailInFlight.Contains(entry.MatchKey))
            {
                if (onDone != null) onDone(BuildReportFromHistory(entry), "history");
                return;
            }
            StartCoroutine(FetchReportDetailRoutine(entry, onDone));
        }

        // 用云端 history 行的权威 ELO 覆盖战报里的本地乐观值
        private static void ApplyCloudEloVerdict(CsrPostMatchData data, CsrHistoryEntry h)
        {
            PostMatchReportBuilder.ApplyCloudEloVerdict(data, h);
        }

        // 结算应答落地后的战报校正
        private void ApplySettledVerdictToPostMatch(int authElo, bool forceVoid = false, string verifyMethod = "", string antiBoostBlock = "")
        {
            CsrPostMatchData data = PostMatchSnapshotStore.Last;
            if (data == null) return;
            if (authElo <= 0) return;

            if (!string.IsNullOrEmpty(verifyMethod)) data.VerifyMethod = verifyMethod;
            if (forceVoid && !data.IsVoid)
            {
                // 本地判胜/判负但云端改判作废 (防刷环/变速/核验未通过/对手申报作废): 必须写明原因!
                data.IsVoid = true;
                string reasonCode = !string.IsNullOrEmpty(antiBoostBlock)
                    ? antiBoostBlock : ReportReasonText.ExtractVoidCode(verifyMethod);
                data.VoidCode = reasonCode;
                data.AntiBoostNote = reasonCode == "boost_fast_ring" || reasonCode == "boost_volume_cap"
                    ? ReportReasonText.DescribeVoidReason(reasonCode) : data.AntiBoostNote;
                data.TotalDelta = 0;
            }
            if (data.IsVoid)
            {
                string code = ReportReasonText.ExtractVoidCode(verifyMethod);
                if (!string.IsNullOrEmpty(code) && code != "client_void"
                    && (string.IsNullOrEmpty(data.VoidCode) || data.VoidCode == "client_void"))
                {
                    data.VoidCode = code;
                }
                data.Reason = ReportReasonText.ResolveVoidLine(data);
                data.NewElo = authElo;
                data.TotalDelta = 0;
            }
            // 作废局: 分数不动, 但仍要落"已核验"标记, 回看时才分得清作废与未核验
            if (data.IsVoid)
            {
                data.CloudSettled = true;
                data.AuthNewElo = authElo;
                data.CloudDrift = false;
                EventBus.PublishPostMatchRepaint();
                return;
            }

            int localOld = data.OldElo;
            int localApplied = data.NewElo - localOld;
            bool sameAsLocal = data.NewElo == authElo;

            // 反推的差额明显超出本地已应用的量: 以权威 after 为唯一事实重新对齐 before
            if (!sameAsLocal && localApplied != 0
                && Math.Abs(authElo - localOld) > Math.Abs(localApplied) * 2 + 20)
            {
                data.OldElo = authElo - localApplied;
            }

            data.LocalEstimateNewElo = data.NewElo;
            data.AuthNewElo = authElo;
            data.CloudSettled = true;
            data.CloudDrift = !sameAsLocal;
            data.NewElo = authElo;
            data.TotalDelta = authElo - data.OldElo;
            data.NewTier = TierCatalog.GetTierName(authElo);

            if (sameAsLocal)
            {
                PcsrLog.LogInfo("[PeakCSR] 战报已确认云端核验 (权威分与本地预估一致: " + authElo + ")。");
            }
            else
            {
                PcsrLog.LogInfo("[PeakCSR] 战报已按云端权威结算校正: "
                    + data.OldElo + " -> " + authElo
                    + " (" + (data.TotalDelta >= 0 ? "+" : "") + data.TotalDelta + ")");
            }
            EventBus.PublishPostMatchRepaint();
            // 云端权威结论也同步回本地归档, 否则退出重看时又退回本地乐观原因
            try
            {
                LocalReportArchive arch = LocalReportArchive.Instance;
                if (arch != null) arch.Append(data);
            }
            catch { }
        }

        private IEnumerator FetchAndMergeCloudExtras(CsrPostMatchData data, CsrHistoryEntry entry, Action<CsrPostMatchData, string> onDone)
        {
            if (_reportDetailInFlight.Contains(entry.MatchKey))
            {
                if (onDone != null) onDone(data, "local");
                yield break;
            }
            _reportDetailInFlight.Add(entry.MatchKey);
            bool delivered = false;
            CloudLadderClient.ReportDetailPayload detail = null;
            try
            {
                yield return _client.FetchReportDetail(entry.MatchKey, delegate (CloudLadderClient.ReportDetailPayload d) { detail = d; });
                PostMatchReportBuilder.MergeCloudMeta(data, entry, detail);
                if (onDone != null) { delivered = true; onDone(data, "local"); }
            }
            finally
            {
                _reportDetailInFlight.Remove(entry.MatchKey);
                if (!delivered && onDone != null) onDone(data, "local");
            }
        }

        private IEnumerator FetchReportDetailRoutine(CsrHistoryEntry entry, Action<CsrPostMatchData, string> onDone)
        {
            _reportDetailInFlight.Add(entry.MatchKey);
            bool delivered = false;
            try
            {
                CloudLadderClient.ReportDetailPayload detail = null;
                yield return _client.FetchReportDetail(entry.MatchKey, delegate (CloudLadderClient.ReportDetailPayload d) { detail = d; });

                CsrPostMatchData data = BuildReportFromHistory(entry);
                List<CloudSplitDto> mine = detail != null ? detail.Mine : null;
                List<CloudSplitDto> theirs = detail != null ? detail.Theirs : null;
                PostMatchReportBuilder.MergeCloudMeta(data, entry, detail);
                ApplyCloudEloVerdict(data, entry);
                if (mine != null && mine.Count > 0)
                {
                    ApplyCloudSplits(data, mine, theirs);
                    PcsrLog.LogInfo("[PeakCSR] 战报分段已从云端取回 (" + mine.Count + " 段)。");
                    if (onDone != null) { delivered = true; onDone(data, "cloud"); }
                    yield break;
                }
                if (onDone != null) { delivered = true; onDone(data, "history"); }
            }
            finally
            {
                _reportDetailInFlight.Remove(entry.MatchKey);
                if (!delivered && onDone != null) onDone(BuildReportFromHistory(entry), "history");
            }
        }

        private IEnumerator PushPbsRoutine(List<PersonalBest> pending)
        {
            bool ok = false;
            string err = "";
            yield return _client.PushPbs(pending, delegate (bool success, string error)
            {
                ok = success;
                err = error;
            });
            if (ok)
            {
                PcsrLog.LogInfo("[PeakCSR] PB 已同步到云端 (" + pending.Count + " 条)。");
                yield break;
            }
            // 失败要放回队列, 否则这几条 PB 永远上不了云
            PersonalBestService pb = PersonalBestService.Instance;
            if (pb != null) pb.RequeuePendingUpload(pending);
            // 请求时才暴露没有身份: 同样转入等待, 而不是每次结算都失败一遍
            if (err == "no_steam_id") BeginAwaitSteamForPbs();
            PcsrLog.LogWarning("[PeakCSR] PB 云端同步失败 (已放回队列, 下次结算重试): " + err);
        }

        private IEnumerator FetchPbsRoutine(string steamId)
        {
            _pbsPullInFlight.Add(steamId);
            try
            {
                // 首次 + 两次退避重试
                for (int attempt = 0; attempt <= PbsFetchRetrySeconds.Length; attempt++)
                {
                    if (attempt > 0) yield return new WaitForSecondsRealtime(PbsFetchRetrySeconds[attempt - 1]);

                    List<PersonalBest> remote = null;
                    yield return _client.FetchPbs(steamId, delegate (List<PersonalBest> list) { remote = list; });
                    if (remote == null) continue;

                    PersonalBestService pb = PersonalBestService.Instance;
                    if (pb != null) pb.MergeFromCloud(steamId, remote);
                    // 先落"拉取成功"再发数据更新
                    EventBus.PublishPbsFetchCompleted(steamId, true);
                    EventBus.PublishPbsUpdated(steamId);
                    yield break;
                }

                // 重试全败, 显式告知界面
                PcsrLog.LogWarning("[PeakCSR] 拉取云端 PB 失败 (" + steamId + "), 已重试 "
                    + PbsFetchRetrySeconds.Length + " 次。");
                EventBus.PublishPbsFetchCompleted(steamId, false);
            }
            finally
            {
                _pbsPullInFlight.Remove(steamId);
            }
        }

        // 用历史行拼出基础战报 (无分段): 这是"云端也没存分段"时的最终降级
        private static CsrPostMatchData BuildReportFromHistory(CsrHistoryEntry h)
        {
            return PostMatchReportBuilder.BuildReportFromHistory(h);
        }

        // 把云端分段套到战报上; 段名真值就是群系英文名, 无需额外映射
        private static void ApplyCloudSplits(CsrPostMatchData data, List<CloudSplitDto> mine, List<CloudSplitDto> theirs)
        {
            PostMatchReportBuilder.ApplyCloudSplits(data, mine, theirs);
        }

        // 拉取自己的云端历史战绩，按时间戳判过期, 只有"刚拉过且没过期"才跳过
        public void RefreshHistory(bool force = false)
        {
            if (!IsCloudConfigured()) return;
            if (_history.Loading)
            {
                // 结算刚落地时正在跑的请求可能读到的是结算前的历史, 必须补一次而不是丢掉
                if (force) _history.ForcePending = true;
                return;
            }
            // 玩家主动刷新同样走最小间隔
            if (force)
            {
                if (!_history.TryStartForceRefresh()) return;
                _history.ResetEnsureQuota();
            }
            else if (!_history.IsStale)
            {
                return;
            }
            StartCoroutine(FetchHistoryRoutine());
        }

        // 拉取全服速通榜 (由 PbBoardView 按当前筛选调用)
        public void FetchPbBoard(string kind, int subKey, int playstyle, bool average,
            Action<PbBoardResult> onDone)
        {
            if (_client == null || !IsCloudConfigured())
            {
                PbBoardResult r = new PbBoardResult();
                r.Ok = false;
                r.Error = "cloud_unconfigured";
                if (onDone != null) onDone(r);
                return;
            }
            StartCoroutine(FetchPbBoardRoutine(kind, subKey, playstyle, average, onDone));
        }

        private IEnumerator FetchPbBoardRoutine(string kind, int subKey, int playstyle, bool average,
            Action<PbBoardResult> onDone)
        {
            PbBoardResult result = null;
            yield return _client.FetchPbBoard(kind, subKey, playstyle, average, delegate (PbBoardResult r)
            {
                result = r;
            });
            if (result == null)
            {
                result = new PbBoardResult();
                result.Ok = false;
                result.Error = "request_failed";
            }
            if (onDone != null) onDone(result);
        }

        // 拉取全服公开对局流 (全服对局记录窗口调用)
        public void FetchRecentMatches(int limit, Action<RecentMatchesResult> onDone)
        {
            if (_client == null || !IsCloudConfigured())
            {
                RecentMatchesResult r = new RecentMatchesResult();
                r.Ok = false;
                r.Error = "cloud_unconfigured";
                if (onDone != null) onDone(r);
                return;
            }
            StartCoroutine(FetchRecentMatchesRoutine(limit, onDone));
        }

        private IEnumerator FetchRecentMatchesRoutine(int limit, Action<RecentMatchesResult> onDone)
        {
            RecentMatchesResult result = null;
            yield return _client.FetchRecentMatches(limit, delegate (RecentMatchesResult r)
            {
                result = r;
            });
            if (result == null)
            {
                result = new RecentMatchesResult();
                result.Ok = false;
                result.Error = "request_failed";
            }
            if (onDone != null) onDone(result);
        }

        // 拉取任意玩家档案 (天梯行点选查看)
        public void RequestProfile(string steamId, Action<CloudProfile> onDone)
        {
            if (string.IsNullOrEmpty(steamId))
            {
                if (onDone != null) onDone(null);
                return;
            }

            CloudProfile cached;
            bool hasCache = _profileCache.TryGet(steamId, out cached) && cached != null;

            if (!IsCloudConfigured())
            {
                if (onDone != null) onDone(hasCache ? cached : null);
                return;
            }

            // 缓存过期也先渲染: 界面不闪空, 后续结果到达再覆盖
            if (hasCache && onDone != null) onDone(cached);
            // 仍新鲜就不必再打请求
            if (hasCache && IsProfileCacheFresh(steamId)) return;
            // 在途去重: 同一 steamId 已有请求在飞就不再叠一条
            if (_profilePullInFlight.Contains(steamId)) return;

            StartCoroutine(FetchProfileRoutine(steamId, p =>
            {
                // 拉取失败且手里有旧档案: 保留旧值
                if (p == null && hasCache) return;
                if (onDone != null) onDone(p);
            }));
        }

        public CloudProfile CachedProfile(string steamId)
        {
            CloudProfile p;
            if (!string.IsNullOrEmpty(steamId) && _profileCache.TryGet(steamId, out p)) return p;
            return null;
        }

        // 对手档案缓存是否仍在有效期内
        public bool IsOpponentProfileFresh(string steamId)
        {
            return IsProfileCacheFresh(steamId);
        }

        // 结算后把"最常玩难度/模式"的推导结果同步到云端。
        // 云端 players 表没有分难度场次统计列, 自己算不出来, 只能接收本地结论
        public void PushDerivedPreferences()
        {
            MatchCoordinator mc = MatchCoordinator.Instance;
            if (mc == null) return;
            PlayerProfileBridge profile = mc.Profile;
            if (profile == null) return;

            int ascent = profile.FavoriteAscent;   // 已是 Effective
            int format = profile.FavoriteFormat;   // 已是 Effective
            if (ascent <= -900 && format < 0) return;

            // 与本地现值一致时才推, 避免每局都发一条无意义的请求
            CloudProfile mine = MyProfile;
            if (mine != null && mine.FavoriteAscent == ascent && mine.FavoriteFormat == format) return;

            // 云端已选过群系而本地没有时沿用云端值
            int favoriteMap = profile.FavoriteMap;
            if (favoriteMap < 0 && mine != null) favoriteMap = mine.FavoriteMap;

            PushFavoriteProfile(favoriteMap, ascent, format);
        }

        // 上传玩家自选的偏好档案 (保留云端昵称不变)
        public void PushFavoriteProfile(int favoriteMap, int favoriteAscent, int favoriteFormat)
        {
            PushProfileInternal(new ProfilePushRequest
            {
                FavoriteMap = favoriteMap,
                DislikedMap = LocalDislikedMap(),
                FavoriteAscent = favoriteAscent,
                FavoriteFormat = favoriteFormat,
                Nickname = "",
                KeepNickname = true,
                Country = LocalCountry()
            });
        }

        // 修改 PCSR 昵称, 空串 = 沿用 Steam 昵称
        public void PushNickname(string nickname, int favoriteMap, int favoriteAscent, int favoriteFormat, Action<bool, string> onDone)
        {
            PushProfileInternal(new ProfilePushRequest
            {
                FavoriteMap = favoriteMap,
                DislikedMap = LocalDislikedMap(),
                FavoriteAscent = favoriteAscent,
                FavoriteFormat = favoriteFormat,
                Nickname = nickname,
                KeepNickname = false,
                Country = LocalCountry(),
                OnDone = onDone
            });
        }

        // 档案推送唯一入口: 入参走命令对象, 取代原先 4 个位置参数重载
        public void PushProfile(ProfilePushRequest request) { PushProfileInternal(request); }

        // 从本地档案读"最讨厌群系", 失败按未设置
        private static int LocalDislikedMap()
        {
            try
            {
                MatchCoordinator c = MatchCoordinator.Instance;
                return c != null ? c.Profile.DislikedMap : -1;
            }
            catch
            {
                return -1;
            }
        }

        // 从本地档案读国籍, 失败按未设置
        private static string LocalCountry()
        {
            try
            {
                MatchCoordinator c = MatchCoordinator.Instance;
                return c != null ? c.Profile.Country : PcsrCountries.Unset;
            }
            catch
            {
                return PcsrCountries.Unset;
            }
        }

        // keepNickname: 明确告诉云端"这次不要动昵称"。
        private void PushProfileInternal(ProfilePushRequest request)
        {
            if (request == null) return;
            if (!IsCloudConfigured())
            {
                if (request.OnDone != null) request.OnDone(false, "cloud_unconfigured");
                return;
            }
            // 缺省字段按本地档案补全, 调用方不必逐个赋值
            if (request.DislikedMap < -1) request.DislikedMap = LocalDislikedMap();
            if (string.IsNullOrEmpty(request.Country)) request.Country = LocalCountry();
            string effectiveNick = request.KeepNickname ? "" : (request.Nickname ?? "");
            StartCoroutine(PushProfileRoutine(new ProfilePushRequest
            {
                FavoriteMap = request.FavoriteMap,
                DislikedMap = request.DislikedMap,
                FavoriteAscent = request.FavoriteAscent,
                FavoriteFormat = request.FavoriteFormat,
                Nickname = effectiveNick,
                KeepNickname = request.KeepNickname,
                Country = request.Country,
                OnDone = request.OnDone
            }));
        }

        // 自己的档案卡入口: 云端没有档案时也要能打开(用于预先起昵称)
        public void RequestMyProfile(Action<CloudProfile> onDone)
        {
            string steamId = SafeSteamId();
            if (string.IsNullOrEmpty(steamId))
            {
                if (onDone != null) onDone(null);
                return;
            }
            if (!IsCloudConfigured())
            {
                if (onDone != null) onDone(BuildLocalProfile(steamId, false));
                return;
            }
            // 在途去重: 标题栏"我的档案"可被连点, 已有请求在飞时用缓存顶一次
            if (_myProfileExInFlight.Contains(steamId))
            {
                if (onDone != null) onDone(CachedProfile(steamId));
                return;
            }
            StartCoroutine(FetchMyProfileExRoutine(steamId, (p, requestFailed) =>
            {
                if (p != null)
                {
                    if (onDone != null) onDone(p);
                    return;
                }
                if (requestFailed)
                {
                    // 请求失败: 不造骨架也不缓存。手里有旧缓存就继续用,
                    // 都没有就如实返回 null, 让界面显示"拉取失败"而不是伪造档案
                    CloudProfile cached = CachedProfile(steamId);
                    PcsrLog.LogInfo("[PeakCSR] 自身档案拉取请求失败，"
                        + (cached != null ? "沿用已有缓存。" : "本次不构造本地骨架。"));
                    if (onDone != null) onDone(cached);
                    return;
                }
                // 云端确认没有记录: 造一个本地骨架供界面展示, 保存昵称时服务端会自动建档
                CloudProfile local = BuildLocalProfile(steamId, false);
                CacheProfile(steamId, local);
                if (onDone != null) onDone(local);
            }));
        }

        // 拉自身档案, 额外回报"请求是否失败"
        private IEnumerator FetchMyProfileExRoutine(string steamId, Action<CloudProfile, bool> onDone)
        {
            _myProfileExInFlight.Add(steamId);
            try
            {
                CloudProfile result = null;
                bool requestFailed = true;
                yield return _client.FetchProfileEx(steamId, delegate (CloudProfile p, int rank, bool failed)
                {
                    result = p;
                    requestFailed = failed;
                    if (p != null)
                    {
                        try { CacheProfile(steamId, p); }
                        catch (Exception ex) { PcsrLog.LogWarning("[PeakCSR] 缓存云端档案失败: " + ex.Message); }
                    }
                });
                if (onDone != null) onDone(result, requestFailed);
            }
            finally
            {
                _myProfileExInFlight.Remove(steamId);
            }
        }

        // request.MySplits: 我方分段快照 (可选). 随战报一起上送, 存入 match_splits 供回看
        public void SubmitSignedMatchReport(MatchReportRequest request)
        {
            if (request == null) return;
            if (!IsCloudConfigured() || string.IsNullOrEmpty(request.InviteCode) || string.IsNullOrEmpty(request.OpponentSteamId)) return;
            if (request.Integrity != null && request.Integrity.Present)
            {
                // 留痕即可: 云端会独立重算 Suspicious, 本地结论只用于观测
                PcsrLog.LogInfo("[PeakCSR] 本局完整性摘要: suspicious=" + request.Integrity.Suspicious
                    + " blocking=" + request.Integrity.Blocking
                    + " ticks=" + request.Integrity.FlaggedTicks + "/" + request.Integrity.TotalTicks
                    + " clock=" + request.Integrity.ClockRatio.ToString("F3")
                    + (string.IsNullOrEmpty(request.Integrity.Reason) ? "" : " reason=" + request.Integrity.Reason));
            }
            StartCoroutine(ReportMatchRoutine(request));
        }

        // ===== 协程实现 =====

        private IEnumerator FetchLeaderboardRoutine()
        {
            _leaderboard.BeginFetch();
            _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Loading };
            bool done = false;
            try
            {
                yield return _client.FetchLeaderboard(delegate (List<CloudRankEntry> entries, long refreshedAt, string error)
                {
                    done = true;
                    _leaderboard.MarkCallbackDone();
                    if (error != null)
                    {
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Error, Detail = error };
                        return;
                    }
                    try
                    {
                        _leaderboard.ApplyLoaded(entries);
                        _lastRefreshedAtMs = refreshedAt;
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Updated, Count = _leaderboard.Count };
                    }
                    catch (Exception ex)
                    {
                        // 回调体异常绝不能逃逸: 会打断协程并让状态永久卡住
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Error, Detail = "parse_failed" };
                        PcsrLog.LogWarning("[PeakCSR] 应用天梯数据失败: " + ex);
                    }
                });
            }
            finally
            {
                // 无论成功/失败/异常都要放开, 否则后续刷新全被挡回
                _leaderboard.EndFetch();
            }
            if (!done && _cloudStatus.Kind == CloudStatusKind.Loading)
            {
                _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Error, Detail = "no_callback" };
            }
        }

        private IEnumerator FetchMyProfileRoutine()
        {
            string steamId = SafeSteamId();
            if (string.IsNullOrEmpty(steamId)) yield break;

            // 请求发出前记下评分修订号
            int revisionAtStart = _profile.RatingRevision;
            _myProfileLoading = true;
            _myProfileLoadingSince = Time.realtimeSinceStartup;

            bool done = false;
            try
            {
                yield return _client.FetchProfile(steamId, delegate (CloudProfile p, int rank)
                {
                    done = true;
                    // 回调体里任何异常都不能逃逸, 否则协程中断, 在途标记永远清不掉
                    try
                    {
                        ApplyMyCloudProfile(steamId, p, revisionAtStart);
                    }
                    catch (Exception ex)
                    {
                        PcsrLog.LogWarning("[PeakCSR] 应用自身云端档案失败: " + ex.Message);
                    }
                });
            }
            finally
            {
                // 无论成功/失败/异常都要放开, 否则后续 SyncMyCloudProfile 全被拦掉
                _myProfileLoading = false;
                _myProfileLoadingSince = -1f;
            }
            if (!done) { }
        }

        // 把云端回来的自身档案落到本地; revisionAtStart 用于识别"期间发生过结算"
        private void ApplyMyCloudProfile(string steamId, CloudProfile p, int revisionAtStart)
        {
            if (p == null) return;
            // 请求发出后本地权威分变过: 这份快照的分数/战绩已经过期, 不能整份采纳
            // 但偏好类字段与战绩无关, 不跟着一起丢掉
            if (_profile.RatingRevision != revisionAtStart)
            {
                bool prefsApplied = _profile.ApplyCloudPreferences(
                    p.FavoriteMap, p.DislikedMap, p.FavoriteAscent, p.FavoriteFormat, p.Country);
                PcsrLog.LogInfo("[PeakCSR] 自身档案快照已过期 (期间发生过结算)，分数与战绩本次不采纳"
                    + (prefsApplied ? "，偏好字段已单独合并。" : "。"));

                // 丢弃后必须补一次, 否则本地会永久停在乐观分
                ScheduleMyProfileReSync();
                return;
            }

            _myProfile = p;
            CacheProfile(steamId, p);
            if (Queue.HasPending)
            {
                // 未结算的对局会让云端权威分暂时落后于本地乐观分, 此时立刻采纳会造成
                // "先回落、补传成功后又弹回"的数字跳动, 所以短窗口内先不采纳分数/战绩
                // 偏好类字段与待核验无关, 任何时候都可以安全合并
                _profile.ApplyCloudPreferences(
                    p.FavoriteMap, p.DislikedMap, p.FavoriteAscent, p.FavoriteFormat, p.Country);

                float oldestAge = Queue.OldestPendingAgeSeconds();
                if (oldestAge >= PendingConvergeAgeSeconds && Queue.AllPendingPollsExhausted())
                {
                    if (_profile.ApplyCloudAuthoritativeElo(p.Elo))
                    {
                        PcsrLog.LogWarning("[PeakCSR] 有 " + Queue.Count
                            + " 局待云端核验且最久已达 " + Mathf.RoundToInt(oldestAge)
                            + "s，判定不会补回，采纳云端权威分 " + p.Elo
                            + " ELO (胜负统计保留本地)。");
                    }
                }
                else
                {
                    PcsrLog.LogInfo("[PeakCSR] 有 " + Queue.Count
                        + " 局待云端核验 (最久 " + Mathf.RoundToInt(oldestAge)
                        + "s)，本轮不采纳云端权威分数 (保留本地结算结果 " + _profile.Record.Elo
                        + " ELO，偏好字段已合并)。");
                }
                return;
            }

            // 云端没存自选群系而本地有值: 单向补传一次自愈,
            // 否则档案卡打开时会被云端空值覆盖显示成"未选择"
            PlayerRecord rec = _profile.Record;
            if (p.FavoriteMap < 0 && rec != null && rec.FavoriteMap >= 0)
            {
                PcsrLog.LogInfo("[PeakCSR] 云端档案缺少自选群系, 已用本地值补传: " + rec.FavoriteMap);
                PushFavoriteProfile(rec.FavoriteMap, _profile.FavoriteAscent, _profile.FavoriteFormat);
            }

            if (_profile.ApplyCloudAuthoritativeState(
                p.Elo, p.PeakElo, p.Wins, p.Losses, p.Draws, p.Streak, p.BestStreak,
                p.WinsAllPeak, p.LossesAllPeak,
                p.WinsHardcore, p.LossesHardcore,
                p.WinsSprint, p.LossesSprint,
                p.FavoriteMap, p.DislikedMap, p.FavoriteAscent, p.FavoriteFormat,
                p.Country))
            {
                PcsrLog.LogInfo("[PeakCSR] 已从云端天梯同步权威档案: " + p.Elo + " ELO");
            }
        }

        private IEnumerator FetchProfileRoutine(string steamId, Action<CloudProfile> onDone)
        {
            _profilePullInFlight.Add(steamId);
            try
            {
                CloudProfile result = null;
                // C# 不允许在带 catch 的 try 里 yield, 所以只把回调体包起来
                yield return _client.FetchProfile(steamId, delegate (CloudProfile p, int rank)
                {
                    if (p == null) return;
                    try
                    {
                        result = p;
                        CacheProfile(steamId, p);
                    }
                    catch (Exception ex)
                    {
                        PcsrLog.LogWarning("[PeakCSR] 缓存云端档案失败: " + ex.Message);
                    }
                });
                if (onDone != null) onDone(result);
            }
            finally
            {
                _profilePullInFlight.Remove(steamId);
            }
        }

        private IEnumerator FetchHistoryRoutine()
        {
            string steamId = SafeSteamId();
            if (string.IsNullOrEmpty(steamId)) yield break;
            _history.BeginFetch();

            bool ok = false;
            try
            {
                yield return _client.FetchHistory(steamId, delegate (List<CsrHistoryEntry> list)
                {
                    // list == null 表示请求失败或响应无法解析: 保留上一次成功的结果, 不要把面板清空
                    ok = list != null;
                    if (!ok) return;
                    try
                    {
                        _history.ApplyLoaded(list);
                        _historyExhausted = false;
                        _historyPageRetry = 0;
                        _nextHistoryPageAt = 0f;
                    }
                    catch (Exception ex)
                    {
                        ok = false;
                        PcsrLog.LogWarning("[PeakCSR] 应用历史战绩失败: " + ex);
                    }
                });
            }
            finally
            {
                _history.EndFetch();
            }
            if (!ok) PcsrLog.LogInfo("[PeakCSR] 历史战绩拉取失败，保留上一次的结果。");

            // 加载期间被压下的强制刷新, 无条件补跑一次
            if (_history.ForcePending)
            {
                _history.ForcePending = false;
                StartCoroutine(FetchHistoryRoutine());
            }
        }

        // 滚到底时追加拉取更早的一页历史, 按 MatchKey 去重合并进现有列表
        public bool TryFetchMoreHistory()
        {
            if (!IsCloudConfigured() || _history.Loading || HistoryPageLoading) return false;
            if (!HasMoreHistory) return false;
            float now = Time.realtimeSinceStartup;
            if (now < _nextHistoryPageAt) return false;
            _nextHistoryPageAt = now + 2f;
            StartCoroutine(FetchMoreHistoryRoutine());
            return true;
        }

        private IEnumerator FetchMoreHistoryRoutine()
        {
            HistoryPageLoading = true;
            try
            {
                string steamId = SafeSteamId();
                IReadOnlyList<CsrHistoryEntry> cur = _history.Items;
                if (string.IsNullOrEmpty(steamId) || cur == null || cur.Count == 0) yield break;
                long beforeMs = cur[cur.Count - 1] != null ? cur[cur.Count - 1].SettledAtMs : 0L;
                if (beforeMs <= 0L)
                {
                    _historyExhausted = true;
                    yield break;
                }

                List<CsrHistoryEntry> more = null;
                yield return _client.FetchHistoryPage(steamId, beforeMs, delegate (List<CsrHistoryEntry> list) { more = list; });

                if (more == null)
                {
                    _historyPageRetry++;
                    float delay = Mathf.Min(30f, 3f * Mathf.Pow(2f, Mathf.Min(3, _historyPageRetry - 1)));
                    _nextHistoryPageAt = Time.realtimeSinceStartup + delay;
                    PcsrLog.LogInfo("[PeakCSR] 历史战绩分页拉取失败，" + delay.ToString("F0") + "s 后重试 (第 " + _historyPageRetry + " 次)。");
                    yield break;
                }

                _historyPageRetry = 0;
                _nextHistoryPageAt = Time.realtimeSinceStartup + 0.5f;
                if (more.Count == 0)
                {
                    _historyExhausted = true;
                    yield break;
                }

                IReadOnlyList<CsrHistoryEntry> latest = _history.Items;
                List<CsrHistoryEntry> merged = new List<CsrHistoryEntry>(latest != null ? latest.Count + more.Count : more.Count);
                HashSet<string> seen = new HashSet<string>();
                if (latest != null)
                {
                    for (int i = 0; i < latest.Count; i++)
                    {
                        CsrHistoryEntry e = latest[i];
                        if (e == null) continue;
                        if (!string.IsNullOrEmpty(e.MatchKey) && !seen.Add(e.MatchKey)) continue;
                        merged.Add(e);
                    }
                }
                for (int i = 0; i < more.Count && merged.Count < MaxHistoryItemsInMemory; i++)
                {
                    CsrHistoryEntry e = more[i];
                    if (e == null) continue;
                    if (!string.IsNullOrEmpty(e.MatchKey) && !seen.Add(e.MatchKey)) continue;
                    merged.Add(e);
                }
                merged.Sort(delegate (CsrHistoryEntry a, CsrHistoryEntry b) { return b.SettledAtMs.CompareTo(a.SettledAtMs); });
                if (merged.Count > MaxHistoryItemsInMemory) merged.RemoveRange(MaxHistoryItemsInMemory, merged.Count - MaxHistoryItemsInMemory);

                int prevCount = latest != null ? latest.Count : 0;
                if (more.Count < CloudLadderClient.HistoryPageSize || merged.Count >= MaxHistoryItemsInMemory || merged.Count <= prevCount)
                    _historyExhausted = true;

                if (merged.Count > prevCount) _history.ApplyLoaded(merged);
            }
            finally
            {
                HistoryPageLoading = false;
            }
        }

        private IEnumerator PushProfileRoutine(ProfilePushRequest request)
        {
            bool ok = false;
            string errCode = "";
            Action<bool, string> onDone = request.OnDone;
            yield return _client.PushProfile(new ProfilePushRequest
            {
                FavoriteMap = request.FavoriteMap,
                DislikedMap = request.DislikedMap,
                FavoriteAscent = request.FavoriteAscent,
                FavoriteFormat = request.FavoriteFormat,
                Nickname = request.Nickname,
                KeepNickname = request.KeepNickname,
                Country = request.Country,
                OnDone = delegate (bool success, string error)
                {
                    ok = success;
                    errCode = error;
                }
            });

            if (ok)
            {
                InvalidateProfileCache(SafeSteamId());
                RefreshLeaderboard();
                SyncMyCloudProfile();
            }
            if (onDone != null) onDone(ok, errCode);
        }

        private IEnumerator ReportMatchRoutine(MatchReportRequest request)
        {
            CloudLadderClient.ReportResult delivered = null;
            // 回调是否真的给过结果: 用它决定协程末尾要不要兜底成 Pending
            bool callbackReturned = false;
            yield return _client.ReportMatch(request,
                delegate (CloudLadderClient.ReportResult r)
                {
                    callbackReturned = true;
                    // 这里只更新状态文案, 不做权威分数覆盖 (云端还没算)
                    if (r == null)
                    {
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Pending };
                        PcsrLog.LogInfo("[PeakCSR] 战报暂未结算，已转入待补传队列，稍后自动补发。");
                        return;
                    }
                    if (r.Failed)
                    {
                        // 两次上报全部失败: 这不是"等对手", 要让玩家看到真实原因 (同时已在待补传队列里)
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Error, Detail = "report_failed" };
                        PcsrLog.LogWarning("[PeakCSR] 战报上报失败，已转入待补传队列，稍后自动补发。");
                        // 连续失败达到阈值时升级为"云端不可达"提示
                        Queue.NoteReportFailure();
                        return;
                    }
                    // 云端给了可解析响应就说明链路是通的, 失败连击到此为止
                    Queue.ClearReportFailureStreak();
                    // 云端已受理但在等对手/待上游核验 (pending_opponent_or_upstream):
                    // 这种响应没有权威分, 绝不能拿去覆盖本地档案
                    if (!r.HasAuthoritativeElo)
                    {
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Pending };
                        // 把上游未通过的具体原因一起打出来, 否则线上只能看到无限 pending
                        string why = string.IsNullOrEmpty(r.UpstreamReason) ? "" : ("，上游: " + r.UpstreamReason);
                        PcsrLog.LogInfo("[PeakCSR] 云端已受理本局 (等待对手上报或上游核验)，未取得权威分 "
                            + "(AuthElo=" + r.AuthElo + ")" + why + "，不覆盖本地档案。");
                        return;
                    }
                    delivered = r;
                    if (!ApplySettledAuthoritative(r.Profile, r.AuthElo))
                    {
                        // 云端回了结算但分数不合法: 记错误状态, 绝不落地
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Error, Detail = "implausible_elo" };
                        PcsrLog.LogWarning("[PeakCSR] 云端结算权威分不可信 (" + r.AuthElo + ")，保留本地档案。");
                        return;
                    }
                    if (r.IsVoid)
                    {
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Voided, Elo = r.AuthElo, Detail = r.VerifyMethod };
                        ApplySettledVerdictToPostMatch(r.AuthElo, true, r.VerifyMethod, r.AntiBoostBlock);
                    }
                    else
                    {
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Settled, Elo = r.AuthElo, Detail = r.VerifyMethod };
                        // 云端权威分与本地乐观结算不一致时校正战报展示
                        ApplySettledVerdictToPostMatch(r.AuthElo, false, r.VerifyMethod, "");
                    }
                    // 这一局已经由云端收尾, 后续新局可以重新获得补偿重拉额度
                    ResetMyProfileResyncBudget();
                    PcsrLog.LogInfo("[PeakCSR] 云端天梯权威结算完成 (" + r.VerifyMethod + ") -> 当前 ELO: " + r.AuthElo);
                    AnnounceCloudSettled(r.AuthElo, r.VerifyMethod, r.IsVoid);
                    RefreshLeaderboard();
                    RefreshHistory(true);
                    // 结算落地后把本轮刷新的 PB 推上去 (只推"更快了"的那几条)
                    SyncPendingPbs();
                }, true);

            if (delivered == null)
            {
                // 队列兜底: 只在回调压根没到达 (协程被打断) 时兜一手。
                // 已经拿到 Failed 结果时保留 Error 状态, 让玩家能区分"投递失败"与"等对手"
                if (!callbackReturned)
                {
                    _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Pending };
                }
            }
            else
            {
                // 结算成功后立刻再尝试把队列里其它待补传的局推掉
                Queue.Drain();
            }
        }

        // ===== 辅助 =====

        // 结算应答的权威档案落地
        internal bool ApplySettledAuthoritative(CloudProfile snapshot, int authElo)
        {
            if (snapshot != null)
            {
                // 快照不带偏好/国籍, 由 ApplyCloudAuthoritativeState 的"缺失即保留"语义兜住:
                // favoriteMap / dislikedMap 传 -1, favoriteAscent 传 -999, country 传空串
                if (!_profile.ApplyCloudAuthoritativeState(
                        authElo, snapshot.PeakElo, snapshot.Wins, snapshot.Losses, snapshot.Draws,
                        snapshot.Streak, snapshot.BestStreak,
                        snapshot.WinsAllPeak, snapshot.LossesAllPeak,
                        snapshot.WinsHardcore, snapshot.LossesHardcore,
                        snapshot.WinsSprint, snapshot.LossesSprint,
                        -1, -1, -999, -1, ""))
                {
                    return false;
                }
                // 快照只有分数与战绩, 以现有档案为底的合并才安全
                CloudProfile merged = MergeSnapshotIntoProfile(snapshot, authElo);
                _myProfile = merged;
                string steamId = SafeSteamId();
                if (!string.IsNullOrEmpty(steamId)) CacheProfile(steamId, merged);
                return true;
            }
            return _profile.ApplyCloudAuthoritativeElo(authElo);
        }

        // 把权威快照合并进现有档案: 分数与战绩取快照, 展示用字段保留现值
        private CloudProfile MergeSnapshotIntoProfile(CloudProfile snapshot, int authElo)
        {
            CloudProfile current = _myProfile ?? new CloudProfile();
            return new CloudProfile
            {
                SteamId = string.IsNullOrEmpty(current.SteamId) ? SafeSteamId() : current.SteamId,
                // 昵称/Steam 名/偏好/排名快照都不带, 一律保留
                PlayerName = current.PlayerName,
                Nickname = current.Nickname,
                FavoriteMap = current.FavoriteMap,
                DislikedMap = current.DislikedMap,
                FavoriteAscent = current.FavoriteAscent,
                FavoriteFormat = current.FavoriteFormat,
                Country = current.Country,
                GlobalRank = current.GlobalRank,
                GamesAllPeak = current.GamesAllPeak,
                GamesHardcore = current.GamesHardcore,
                GamesSprint = current.GamesSprint,
                // 权威分数与战绩取快照
                Elo = authElo,
                PeakElo = snapshot.PeakElo,
                Wins = snapshot.Wins,
                Losses = snapshot.Losses,
                Draws = snapshot.Draws,
                Streak = snapshot.Streak,
                // 与 ApplyCloudAuthoritativeState 的 best_streak 语义保持一致: 只增不减
                BestStreak = Math.Max(snapshot.BestStreak, current.BestStreak),
                WinsAllPeak = snapshot.WinsAllPeak,
                LossesAllPeak = snapshot.LossesAllPeak,
                WinsHardcore = snapshot.WinsHardcore,
                LossesHardcore = snapshot.LossesHardcore,
                WinsSprint = snapshot.WinsSprint,
                LossesSprint = snapshot.LossesSprint,
                Loaded = true
            };
        }

        private static string SafeSteamId()
        {
            try { return SteamIdentity.GetSteamId64() ?? ""; } catch { return ""; }
        }

        private CloudProfile BuildLocalProfile(string steamId, bool loaded)
        {
            MatchCoordinator c = MatchCoordinator.Instance;
            PlayerRecord rec = c != null ? c.Profile.Record : new PlayerRecord();
            return new CloudProfile
            {
                SteamId = steamId,
                PlayerName = PlayerNameSanitizer.Current("") ?? "",
                Elo = rec.Elo,
                PeakElo = rec.PeakElo,
                Wins = rec.Wins,
                Losses = rec.Losses,
                Streak = rec.Streak,
                FavoriteMap = rec.FavoriteMap,
                FavoriteAscent = rec.FavoriteAscentEffective,
                FavoriteFormat = rec.FavoriteFormatEffective,
                Loaded = loaded
            };
        }
    }
}
