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

        // 待补传战报 (上报重试窗口内没结算成功的局)
        // 关键点: 上报失败绝不能只写个 Pending 状态就完事，
        // 这里先落本地队列, 之后由 Start / 结算后 / 打开面板三条路径驱动重投。
        // internal 而非 private: PendingReportStore 需要按字段做持久化映射
        internal sealed class PendingReport
        {
            public string InviteCode;
            public string OpponentSteamId;
            public string OpponentName;
            public int OpponentElo;
            public string WinnerSteamId;
            public int Seed;
            public int LevelIndex;
            public int Ascent;
            public PcsrRuleFormat Format;
            public int Route;
            public long DurationMs;
            public float MyProgress;
            public float OppProgress;
            public bool IsVoid;
            public string VoidReason;
            public int Attempts;
            public float NextAttemptAt;
            // 首次登记时刻: 判定 pending 是否已长期卡死
            // 用跨进程有意义的时间源
            public long FirstSeenUnixSec;
            // 云端已返回 pending (受理但未结算): 说明请求是通的, 只是还差对手/上游
            public bool CloudAccepted;
            // 待核验轮询已走过的步数
            public int VerifyPolls;
            // RANKED 完整性摘要 (仅内存保存, 不落盘: 重启后该局已无意义)
            public MatchIntegritySummary Integrity;
        }

        // 单局补传上限: 超过后放弃, 避免无限重投打爆 Worker 配额
        private const int MaxPendingAttempts = 200;
        // pending 超过这个时长仍未结算, 就认定补不回来了, 允许用云端权威分收敛本地
        private const float PendingConvergeAgeSeconds = 600f;

        // wall clock 秒, 用于判断 pending 的真实年龄 (跨进程重启依然有效)
        private static long NowUnixSec()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
        // 补传基础间隔与退避上限 (秒)
        private const float PendingRetryBaseSeconds = 45f;
        private const float PendingRetryMaxSeconds = 900f;
        // 连续投递失败这么多次就明确告知玩家"云端不可达", 不再只在 UI 上显示"待结算"
        private const int CloudUnreachableWarnThreshold = 3;
        // 首投窗口结束后, 若云端已受理 (pending) 则进入待核验轮询的阶段间隔 (秒)
        private static readonly float[] VerifyPollSeconds = { 20f, 40f, 80f, 160f, 300f };
        // 历史/榜单缓存过期阈值: 超过这个时间即使没结算事件也会重新拉一次
        private const float HistoryStaleSeconds = 60f;
        private const float LeaderboardStaleSeconds = 60f;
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
        private float _lastHistoryFetchAt = -999f;
        private float _lastLeaderboardFetchAt = -999f;
        private readonly List<PendingReport> _pendingReports = new List<PendingReport>();
        private bool _pendingDrainRunning;
        private int _droppedReportCount;
        // 连续投递失败计数与"云端不可达"提示的一次性闸门
        private int _consecutiveReportFailures;
        private bool _cloudUnreachableAnnounced;

        private CloudLadderClient _client;
        private PlayerProfileBridge _profile;

        private readonly List<CloudRankEntry> _entries = new List<CloudRankEntry>();
        private bool _isLoading;
        private CloudStatusView _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.None };
        private long _lastRefreshedAtMs;

        // ===== 加载状态看门狗 =====
        private float _leaderboardLoadingSince = -1f;
        private float _historyLoadingSince = -1f;
        private float _myProfileLoadingSince = -1f;
        // 必须大于单次请求的最坏耗时 (主用 20s + 备用 10s) 并留出重试余量
        private const float LoadingWatchdogSeconds = 45f;

        private readonly List<CsrHistoryEntry> _history = new List<CsrHistoryEntry>();
        private bool _historyLoading;
        // 加载中又来了强制刷新: 记下这次请求, 等当前请求结束再补一次
        private bool _historyForcePending;
        private CloudProfile _myProfile = new CloudProfile();
        private readonly Dictionary<string, CloudProfile> _profileCache = new Dictionary<string, CloudProfile>();
        // 档案缓存写入时刻
        private readonly Dictionary<string, float> _profileCacheAt = new Dictionary<string, float>(StringComparer.Ordinal);
        // 他人档案 TTL
        private const float ProfileCacheTtlSeconds = 120f;
        // 自身档案请求在途标记
        private bool _myProfileLoading;

        // 写缓存同时记录时刻, 供 TTL 判定
        private void CacheProfile(string steamId, CloudProfile p)
        {
            if (string.IsNullOrEmpty(steamId) || p == null) return;
            _profileCache[steamId] = p;
            _profileCacheAt[steamId] = Time.realtimeSinceStartup;
        }

        private void InvalidateProfileCache(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            _profileCache.Remove(steamId);
            _profileCacheAt.Remove(steamId);
        }

        // 缓存是否仍在有效期内; 没有时间戳的老条目按过期处理
        private bool IsProfileCacheFresh(string steamId)
        {
            float at;
            if (!_profileCacheAt.TryGetValue(steamId, out at)) return false;
            return Time.realtimeSinceStartup - at < ProfileCacheTtlSeconds;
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

        // 面板空缓存兜底拉取: 面板 0.2s 刷新一次, 必须有独立闸门
        // 次数有硬上限, 退避指数增长, 避免云端持续故障时无限打点
        private const float EnsureFetchBaseSeconds = 5f;
        private const int EnsureFetchMaxAttempts = 5;
        private float _lastEnsureLeaderboardAt = -999f;
        private float _lastEnsureHistoryAt = -999f;
        private int _ensureLeaderboardAttempts;
        private int _ensureHistoryAttempts;
        // 服务端已明确返回空: 别再兜底重拉
        private bool _leaderboardResolvedEmpty;
        private bool _historyResolvedEmpty;

        // 兜底拉取的下一次允许时刻: 基础间隔 × 2^n, 上限 60s
        private float EnsureNextAllowedAt(float lastAt, int attempts)
        {
            float wait = EnsureFetchBaseSeconds * Mathf.Pow(2f, Mathf.Max(0, attempts - 1));
            if (wait > 60f) wait = 60f;
            return lastAt + wait;
        }

        // 兜底成功: 配额清零, 下次故障重新从 5s 起算
        private void ResetEnsureQuota(bool leaderboard)
        {
            if (leaderboard)
            {
                _ensureLeaderboardAttempts = 0;
                _lastEnsureLeaderboardAt = -999f;
            }
            else
            {
                _ensureHistoryAttempts = 0;
                _lastEnsureHistoryAt = -999f;
            }
        }

        // ===== 版本公告 =====
        // 云端最新版本快照; 拉取失败时保持 null, 所有判定都按"未知"放行
        private VersionCheckInfo _versionInfo;
        private bool _versionCheckInFlight;
        private float _lastVersionCheckAt = -999f;
        // 公告拉取失败后的重试间隔
        private const float VersionCheckRetrySeconds = 120f;

        public IReadOnlyList<CloudRankEntry> Entries { get { return _entries; } }
        public bool IsLoading { get { return _isLoading; } }
        public CloudStatusView Status { get { return _cloudStatus; } }
        public long LastRefreshedAtMs { get { return _lastRefreshedAtMs; } }
        public IReadOnlyList<CsrHistoryEntry> History { get { return _history; } }
        public bool HistoryLoading { get { return _historyLoading; } }
        public CloudProfile MyProfile { get { return _myProfile; } }
        // 云端版本公告快照 (可能为 null, 表示尚未成功拉取)
        public VersionCheckInfo VersionInfo { get { return _versionInfo; } }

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
                case CloudStatusKind.Voided: return CsrLoc.T("cloud.voided", s.Elo);
                case CloudStatusKind.Error: return CsrLoc.T("cloud.error", PlayerFacingReason.Describe(s.Detail));
                default: return "";
            }
        }

        internal void Initialize(CloudLadderClient client, PlayerProfileBridge profile)
        {
            _client = client;
            _profile = profile;
        }

        private void Awake()
        {
            Instance = this;
        }

        // 云端权威结算完成后在聊天框播报一次, 让玩家明确知道分数已入账
        private static void AnnounceCloudSettled(int elo, string verifyMethod)
        {
            try
            {
                MatchCoordinator coordinator = MatchCoordinator.Instance;
                if (coordinator == null) return;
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
            SavePendingReports();
            // PB 待补传队列也必须落盘, 否则退出后这批 PB 永远上不了云
            PersonalBestService pb = PersonalBestService.Instance;
            if (pb != null) pb.FlushOnQuit();
        }

        private void Start()
        {
            // 先把上次退出时没送出去的战报捡回来, 再谈拉取
            LoadPendingReports();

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

        // ===== 版本公告拉取 =====

        // 主动刷新版本公告, force=false 时刚查过就跳过
        public void RefreshVersionCheck(bool force = false)
        {
            if (_client == null || !_client.IsCloudConfigured()) return;
            if (_versionCheckInFlight) return;
            if (!force && Time.realtimeSinceStartup - _lastVersionCheckAt < VersionCheckRetrySeconds) return;
            StartCoroutine(FetchVersionCheckRoutine());
        }

        private IEnumerator FetchVersionCheckRoutine()
        {
            _versionCheckInFlight = true;
            _lastVersionCheckAt = Time.realtimeSinceStartup;
            try
            {
                yield return _client.FetchVersionCheck(delegate (VersionCheckInfo info)
                {
                    // 失败时保留上一次的成功结果, 不要把它清成未知
                    if (info == null) return;
                    try
                    {
                        EvaluateVersionInfo(info);
                        _versionInfo = info;
                    }
                    catch (Exception ex)
                    {
                        PcsrLog.LogWarning("[PeakCSR] 评估版本公告失败: " + ex.Message);
                    }
                });
            }
            finally
            {
                // 异常逃逸会让 _versionCheckInFlight 永久为 true, 公告再也不会刷新
                _versionCheckInFlight = false;
            }
        }

        // 用云端公告 + 本机版本算出联机状态
        private static void EvaluateVersionInfo(VersionCheckInfo info)
        {
            string mine = Plugin.PluginVersion;
            info.State = VersionCheckInfo.StateUnknown;

            // 协议版本不一致同样按"需更新"处理
            if (info.ProtocolVersion > 0
                && info.ProtocolVersion != PcsrProtocol.CurrentProtocolVersion)
            {
                info.State = VersionCheckInfo.StateBlocked;
                PcsrLog.LogWarning("[PeakCSR] 云端协议版本 " + info.ProtocolVersion
                    + " 与本机 " + PcsrProtocol.CurrentProtocolVersion + " 不一致，需更新模组。");
                return;
            }

            if (string.IsNullOrEmpty(info.MinSupported)) return;

            if (PcsrSemVer.IsLower(mine, info.MinSupported))
            {
                info.State = VersionCheckInfo.StateBlocked;
                PcsrLog.LogWarning("[PeakCSR] 本机版本 " + mine + " 低于云端要求 "
                    + info.MinSupported + "，已阻止联机。");
                return;
            }

            if (!string.IsNullOrEmpty(info.Latest) && PcsrSemVer.IsLower(mine, info.Latest))
            {
                info.State = VersionCheckInfo.StateOutdated;
                PcsrLog.LogInfo("[PeakCSR] 有新版本可用: 本机 " + mine + " -> 最新 " + info.Latest);
                return;
            }

            info.State = VersionCheckInfo.StateOk;
        }

        // 供 MatchCoordinator 排队前置判断: 返回非空字符串表示应当拦截并展示该提示
        public string BlockReasonForQueue()
        {
            VersionCheckInfo info = _versionInfo;
            if (info == null || !info.IsBlocked) return null;
            return CsrLoc.T("status.version_outdated_block", info.MinSupported);
        }

        // 云端公告的最低版本下限; 未拿到公告或公告没给下限时返回空串
        // 握手时转交给对手, 让云端不可达的一侧也能被约束
        private string _cachedMinSupported = "";
        private VersionCheckInfo _cachedMinSupportedFrom;

        public string MinSupported
        {
            get
            {
                VersionCheckInfo info = _versionInfo;
                if (info == null) return "";
                // 同一个公告对象 -> 直接复用上次算好的结果
                if (ReferenceEquals(info, _cachedMinSupportedFrom)) return _cachedMinSupported;
                _cachedMinSupportedFrom = info;
                _cachedMinSupported = PcsrVersionGate.Sanitize(info.MinSupported);
                return _cachedMinSupported;
            }
        }

        // ===== 待补传队列持久化 =====
        // 队列内容在每次增删后立刻落盘: 条目极少 (个位数), 写入开销可忽略
        private void LoadPendingReports()
        {
            List<PendingReportStore.Record> records = PendingReportStore.Load();
            if (records.Count == 0) return;

            int restored = 0;
            for (int i = 0; i < records.Count; i++)
            {
                PendingReportStore.Record r = records[i];
                // 同一场 (房间 + 种子) 只保留一条
                bool duplicated = false;
                for (int j = 0; j < _pendingReports.Count; j++)
                {
                    if (_pendingReports[j].InviteCode == r.InviteCode && _pendingReports[j].Seed == r.Seed)
                    {
                        duplicated = true;
                        break;
                    }
                }
                if (duplicated) continue;

                // realtimeSinceStartup 跨进程无意义: 用 -1 而不是 0
                _pendingReports.Add(new PendingReport
                {
                    InviteCode = r.InviteCode,
                    OpponentSteamId = r.OpponentSteamId,
                    OpponentName = r.OpponentName,
                    OpponentElo = r.OpponentElo,
                    WinnerSteamId = r.WinnerSteamId,
                    Seed = r.Seed,
                    LevelIndex = r.LevelIndex,
                    Ascent = r.Ascent,
                    Format = (PcsrRuleFormat)r.Format,
                    Route = r.Route,
                    DurationMs = r.DurationMs,
                    MyProgress = r.MyProgress,
                    OppProgress = r.OppProgress,
                    IsVoid = r.IsVoid,
                    VoidReason = r.VoidReason ?? "",
                    // 跨进程恢复的条目重置尝试计数
                    Attempts = 0,
                    // 沿用磁盘里的首次登记时间: 重启不应该把已经等了很久的局"洗白"
                    FirstSeenUnixSec = r.FirstSeenUnixSec > 0 ? r.FirstSeenUnixSec : NowUnixSec(),
                    NextAttemptAt = -1f
                });
                restored++;
            }
            if (restored > 0)
            {
                PcsrLog.LogInfo("[PeakCSR] 已从磁盘恢复 " + restored + " 条待补传战报。");
                _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Pending };
            }
        }

        private void SavePendingReports()
        {
            List<PendingReportStore.Record> records = new List<PendingReportStore.Record>();
            for (int i = 0; i < _pendingReports.Count; i++)
            {
                PendingReport e = _pendingReports[i];
                records.Add(new PendingReportStore.Record
                {
                    FirstSeenUnixSec = e.FirstSeenUnixSec,
                    InviteCode = e.InviteCode,
                    OpponentSteamId = e.OpponentSteamId,
                    OpponentName = e.OpponentName,
                    OpponentElo = e.OpponentElo,
                    WinnerSteamId = e.WinnerSteamId,
                    Seed = e.Seed,
                    LevelIndex = e.LevelIndex,
                    Ascent = e.Ascent,
                    Format = (int)e.Format,
                    Route = e.Route,
                    DurationMs = e.DurationMs,
                    MyProgress = e.MyProgress,
                    OppProgress = e.OppProgress,
                    IsVoid = e.IsVoid,
                    VoidReason = e.VoidReason,
                    Attempts = e.Attempts
                });
            }
            PendingReportStore.Save(records);
        }

        // PB 积压的周期补推
        private const float PendingPbRetrySeconds = 300f;
        private float _lastPendingPbPushAt = -999f;

        private void TickPendingPbPush()
        {
            if (!IsCloudConfigured()) return;
            PersonalBestService pb = PersonalBestService.Instance;
            if (pb == null || !pb.HasPendingUpload) return;
            if (Time.realtimeSinceStartup - _lastPendingPbPushAt < PendingPbRetrySeconds) return;
            _lastPendingPbPushAt = Time.realtimeSinceStartup;
            SyncPendingPbs();
        }

        private void Update()
        {
            // 请求闸门泄漏兜底: 必须在加载状态看门狗之前跑, 否则后续请求全卡在排队
            try { CloudLadderClient.TickRequestSlotWatchdog(); } catch { }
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
            if (_pendingReports.Count == 0 || _pendingDrainRunning) return;
            float now = Time.realtimeSinceStartup;
            for (int i = 0; i < _pendingReports.Count; i++)
            {
                if (now >= _pendingReports[i].NextAttemptAt) { DrainPendingReports(); break; }
            }
        }

        private void TickLoadingWatchdog()
        {
            float now = Time.realtimeSinceStartup;
            if (_isLoading && _leaderboardLoadingSince > 0f
                && now - _leaderboardLoadingSince > LoadingWatchdogSeconds)
            {
                _isLoading = false;
                _leaderboardLoadingSince = -1f;
                if (_cloudStatus.Kind == CloudStatusKind.Loading)
                {
                    _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Error, Detail = "timeout" };
                }
                PcsrLog.LogWarning("[PeakCSR] 天梯拉取超过 " + Mathf.RoundToInt(LoadingWatchdogSeconds)
                    + "s 未返回，已强制解除加载态，可手动刷新重试。");
            }

            if (_historyLoading && _historyLoadingSince > 0f
                && now - _historyLoadingSince > LoadingWatchdogSeconds)
            {
                _historyLoading = false;
                _historyLoadingSince = -1f;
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
            if (_versionCheckInFlight) return;
            if (Time.realtimeSinceStartup - _lastVersionCheckAt < VersionCheckRetrySeconds) return;
            RefreshVersionCheck(false);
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
            if (_entries.Count == 0 || _cloudStatus.Kind == CloudStatusKind.Error)
            {
                RefreshLeaderboard(true);
            }
            // 战绩在启动路径里从未拉过, 在就绪后补一次
            RefreshHistory(true);
        }

        // 战报在重试窗口内未结算时由 CloudLadderClient 回调登记
        // integrity 只在内存里保留
        public void EnqueuePendingReport(
            string inviteCode, string opponentSteamId, string opponentName, int opponentElo,
            string winnerSteamId, int seed, int levelIndex, int ascent, PcsrRuleFormat format, int route,
            long durationMs, float myProgress01, float oppProgress01, bool isVoid, string voidReason,
            MatchIntegritySummary integrity = null)
        {
            if (string.IsNullOrEmpty(inviteCode) || string.IsNullOrEmpty(opponentSteamId)) return;
            // 同一场 (房间+种子) 只留一条, 重复登记直接刷新时间戳
            for (int i = 0; i < _pendingReports.Count; i++)
            {
                PendingReport e = _pendingReports[i];
                if (e.InviteCode == inviteCode && e.Seed == seed)
                {
                    e.NextAttemptAt = Time.realtimeSinceStartup + PendingRetryDelay(e.Attempts);
                    // 首次登记可能没赶上摘要, 后续重试才拿到: 有值就补上
                    if (integrity != null && integrity.Present) e.Integrity = integrity;
                    SavePendingReports();
                    return;
                }
            }
            _pendingReports.Add(new PendingReport
            {
                InviteCode = inviteCode,
                OpponentSteamId = opponentSteamId,
                OpponentName = opponentName,
                OpponentElo = opponentElo,
                WinnerSteamId = winnerSteamId,
                Seed = seed,
                LevelIndex = levelIndex,
                Ascent = ascent,
                Format = format,
                Route = route,
                DurationMs = durationMs,
                MyProgress = myProgress01,
                OppProgress = oppProgress01,
                IsVoid = isVoid,
                VoidReason = voidReason ?? "",
                Integrity = integrity,
                Attempts = 0,
                FirstSeenUnixSec = NowUnixSec(),
                NextAttemptAt = Time.realtimeSinceStartup + PendingRetryDelay(0)
            });
            _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Pending };
            PcsrLog.LogInfo("[PeakCSR] 战报已登记待补传队列 (共 " + _pendingReports.Count + " 条)。");
            SavePendingReports();
        }

        public int PendingReportCount { get { return _pendingReports.Count; } }

        // 队列里最久的一条 pending 已经等待了多少秒; 空队列返回 0
        private float OldestPendingAgeSeconds()
        {
            long now = NowUnixSec();
            float oldest = 0f;
            for (int i = 0; i < _pendingReports.Count; i++)
            {
                PendingReport e = _pendingReports[i];
                // 首次登记时刻缺失 (老存档没有该列) 时按当前时间补记
                if (e.FirstSeenUnixSec <= 0) e.FirstSeenUnixSec = now;
                long age = now - e.FirstSeenUnixSec;
                if (age < 0) age = 0;
                if (age > oldest) oldest = age;
            }
            return oldest;
        }

        // 队列里是否还有"仍在密集撮合阶段"的条目
        private bool AllPendingPollsExhausted()
        {
            for (int i = 0; i < _pendingReports.Count; i++)
            {
                if (_pendingReports[i].VerifyPolls < VerifyPollSeconds.Length) return false;
            }
            return true;
        }

        public int DroppedReportCount { get { return _droppedReportCount; } }

        // 把队列里到期的战报逐条重投 (只跑一个协程, 避免并发互踩)
        public void DrainPendingReports()
        {
            if (!IsCloudConfigured()) return;
            if (_pendingDrainRunning) return;
            if (_pendingReports.Count == 0) return;
            StartCoroutine(DrainPendingReportsRoutine());
        }

        private IEnumerator DrainPendingReportsRoutine()
        {
            _pendingDrainRunning = true;
            // 本轮是否有过结算: 只在有成功时才刷榜单/历史
            bool anySettledThisRound = false;
            try
            {
                float now = Time.realtimeSinceStartup;
                // 拷贝一份快照, 回调里可能改动队列
                List<PendingReport> batch = new List<PendingReport>();
                for (int i = 0; i < _pendingReports.Count; i++)
                {
                    if (_pendingReports[i].NextAttemptAt <= now) batch.Add(_pendingReports[i]);
                }

                for (int i = 0; i < batch.Count; i++)
                {
                    PendingReport e = batch[i];
                    e.Attempts++;

                    CloudLadderClient.ReportResult delivered = null;
                    // useRetryLadder: false —— 队列只管单次请求, 重投节奏由 Attempts/NextAttemptAt 控制
                    yield return _client.ReportMatch(
                        e.InviteCode, e.OpponentSteamId, e.OpponentName, e.OpponentElo, e.WinnerSteamId,
                        e.Seed, e.LevelIndex, e.Ascent, e.Format, e.Route, e.DurationMs,
                        e.MyProgress, e.OppProgress, e.IsVoid, e.VoidReason,
                        r => { delivered = r; }, false, null, e.Integrity);

                    if (delivered != null && delivered.HasAuthoritativeElo)
                    {
                        _pendingReports.Remove(e);
                        SavePendingReports();
                        ClearReportFailureStreak();
                        // 与首投路径同一口径: 有权威档案快照就整份收敛,
                        // 只覆盖分数会在这里留下"ELO 跟云端、胜负跟本地"的分裂
                        if (!ApplySettledAuthoritative(delivered.Profile, delivered.AuthElo))
                        {
                            // 分数不可信: 队列条目已移除 (云端确实结算了), 但不污染本地档案
                            PcsrLog.LogWarning("[PeakCSR] 待补传战报补发结算但权威分不可信，保留本地档案。");
                            continue;
                        }
                        _cloudStatus = new CloudStatusView
                        {
                            Kind = delivered.IsVoid ? CloudStatusKind.Voided : CloudStatusKind.Settled,
                            Elo = delivered.AuthElo,
                            Detail = delivered.VerifyMethod
                        };
                        PcsrLog.LogInfo("[PeakCSR] 待补传战报补发成功 (" + delivered.VerifyMethod + ") -> ELO " + delivered.AuthElo);
                        AnnounceCloudSettled(delivered.AuthElo, delivered.VerifyMethod);
                        // 刷新推迟到整轮结束
                        anySettledThisRound = true;
                        continue;
                    }

                    if (delivered == null || delivered.Failed)
                    {
                        NoteReportFailure();
                        // 投递彻底失败: 退回长间隔重试, 不能按"已受理"节奏高频轮询
                        e.CloudAccepted = false;
                    }
                    else
                    {
                        // 云端给了可解析响应 (哪怕是 pending): 链路是通的, 失败连击到此为止
                        ClearReportFailureStreak();
                        e.CloudAccepted = true;
                    }

                    if (!e.CloudAccepted)
                    {
                        // 网络层失败: 沿用指数退避, 且不计入"待核验轮询"额度
                        if (e.Attempts >= MaxPendingAttempts)
                        {
                            _pendingReports.Remove(e);
                            SavePendingReports();
                            _droppedReportCount++;
                            PcsrLog.LogWarning("[PeakCSR] 待补传战报重试 " + e.Attempts + " 次仍失败，已放弃 (房间 " + e.InviteCode
                                + ")。本局本地分已生效, 但云端未认账, 总放弃数: " + _droppedReportCount + "。");
                            continue;
                        }
                        e.NextAttemptAt = Time.realtimeSinceStartup + PendingRetryDelay(e.Attempts);
                        SavePendingReports();
                        continue;
                    }

                    // 云端已受理但还没结算: 用较密的节奏去撮合对手的上报
                    if (e.VerifyPolls >= VerifyPollSeconds.Length)
                    {
                        // 轮询额度用完: 降级到长间隔继续挂着, 直到玩家退出或达到总上限
                        if (e.Attempts >= MaxPendingAttempts)
                        {
                            _pendingReports.Remove(e);
                            SavePendingReports();
                            _droppedReportCount++;
                            PcsrLog.LogWarning("[PeakCSR] 待补传战报重试 " + e.Attempts + " 次仍失败，已放弃 (房间 " + e.InviteCode
                                + ")。本局本地分已生效, 但云端未认账, 总放弃数: " + _droppedReportCount + "。");
                            continue;
                        }
                        e.NextAttemptAt = Time.realtimeSinceStartup + PendingRetryDelay(e.Attempts);
                    }
                    else
                    {
                        float wait = VerifyPollSeconds[e.VerifyPolls];
                        e.VerifyPolls++;
                        e.NextAttemptAt = Time.realtimeSinceStartup + wait;
                        PcsrLog.LogInfo("[PeakCSR] 待核验轮询 " + e.VerifyPolls + "/" + VerifyPollSeconds.Length
                            + " (房间 " + e.InviteCode + ")，" + Mathf.CeilToInt(wait) + "s 后再试探撮合。");
                    }
                    SavePendingReports();
                }

                // 本轮有成功就顺手把整轮缓存刷一次, 失败时完全不刷新:
                // 榜单/历史在离线期间刷新只会白白消耗请求且注定失败
                if (anySettledThisRound)
                {
                    // 补传成功是"云端刚被打通"的最可靠信号, 顺手把积压的 PB 推上去
                    SyncPendingPbs();
                    RefreshLeaderboard();
                    RefreshHistory(true);
                }
            }
            finally
            {
                _pendingDrainRunning = false;
            }
        }

        // 指数退避
        private static float PendingRetryDelay(int attempt)
        {
            if (attempt <= 1) return PendingRetryBaseSeconds;
            float delay = PendingRetryBaseSeconds * (float)System.Math.Pow(2, attempt - 1);
            return delay > PendingRetryMaxSeconds ? PendingRetryMaxSeconds : delay;
        }

        public bool IsCloudConfigured()
        {
            return _client != null && _client.IsCloudConfigured();
        }

        // 玩家在手册里切换接入点后调用
        public void ResetForEndpointSwitch()
        {
            _isLoading = false;
            _leaderboardLoadingSince = -1f;
            _historyLoading = false;
            _historyLoadingSince = -1f;
            _historyForcePending = false;
            _myProfileLoading = false;
            _myProfileLoadingSince = -1f;
            _versionCheckInFlight = false;
            _lastVersionCheckAt = -999f;

            // 旧接入点的数据全部作废, 否则会误以为新节点已有数据
            _entries.Clear();
            _history.Clear();
            _leaderboardResolvedEmpty = false;
            _historyResolvedEmpty = false;
            _profileCache.Clear();
            _profileCacheAt.Clear();

            // 兜底配额一并重置, 允许新节点重新尝试
            _ensureLeaderboardAttempts = 0;
            _ensureHistoryAttempts = 0;
            _lastEnsureLeaderboardAt = -999f;
            _lastEnsureHistoryAt = -999f;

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

        // ===== 云端可达性熔断与提示 =====
        private void NoteReportFailure()
        {
            _consecutiveReportFailures++;
            if (_consecutiveReportFailures < CloudUnreachableWarnThreshold) return;
            if (_cloudUnreachableAnnounced) return;

            _cloudUnreachableAnnounced = true;
            _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Error, Detail = "cloud_unreachable" };
            PcsrLog.LogWarning("[PeakCSR] 连续 " + _consecutiveReportFailures
                + " 次无法连接云端天梯，本局分数暂时只在本机生效，稍后会自动补传。");
            TryAnnounceCloudUnreachable();
        }

        private void ClearReportFailureStreak()
        {
            _consecutiveReportFailures = 0;
            _cloudUnreachableAnnounced = false;
        }

        private static void TryAnnounceCloudUnreachable()
        {
            try
            {
                MatchCoordinator coordinator = MatchCoordinator.Instance;
                if (coordinator == null) return;
                coordinator.Gateway.PushSystemChat(CsrLoc.T("cloud.unreachable"));
            }
            catch
            {
            }
        }

        public static string FormatRefreshClockStatic(long utcMs)
        {
            return CloudLadderClient.FormatRefreshClock(utcMs);
        }

        // 面板缓存为空时的兜底拉取 (打开菜单/面板时调用)
        // 最多重试 EnsureFetchMaxAttempts 次, 间隔指数退避; 用完就交给手动刷新
        public void EnsureLeaderboardLoaded()
        {
            if (!IsCloudConfigured() || _isLoading) return;
            if (_entries.Count > 0 || _leaderboardResolvedEmpty) return;
            if (_ensureLeaderboardAttempts >= EnsureFetchMaxAttempts) return;
            float now = Time.realtimeSinceStartup;
            if (now < EnsureNextAllowedAt(_lastEnsureLeaderboardAt, _ensureLeaderboardAttempts)) return;
            _lastEnsureLeaderboardAt = now;
            _ensureLeaderboardAttempts++;
            StartCoroutine(FetchLeaderboardRoutine());
        }

        // 战绩缓存为空时的兜底拉取 (打开面板时调用), 同样有上限与退避
        public void EnsureHistoryLoaded()
        {
            if (!IsCloudConfigured() || _historyLoading) return;
            if (_history.Count > 0 || _historyResolvedEmpty) return;
            if (_ensureHistoryAttempts >= EnsureFetchMaxAttempts) return;
            float now = Time.realtimeSinceStartup;
            if (now < EnsureNextAllowedAt(_lastEnsureHistoryAt, _ensureHistoryAttempts)) return;
            _lastEnsureHistoryAt = now;
            _ensureHistoryAttempts++;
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
            // 防止连点刷新导致多个协程并发覆盖 _entries
            if (_isLoading) return;
            if (force)
            {
                if (!AllowForceRefresh(ref _lastForceLeaderboardAt)) return;
                // 玩家主动刷新: 重置兜底配额, 允许再试一轮
                ResetEnsureQuota(true);
            }
            else if (Time.realtimeSinceStartup - _lastLeaderboardFetchAt < LeaderboardStaleSeconds)
            {
                return;
            }
            StartCoroutine(FetchLeaderboardRoutine());
        }

        // 强制刷新的最小间隔: 人手连点与连点器都在这里被削平
        private const float ForceRefreshMinSeconds = 3f;
        private float _lastForceLeaderboardAt = -999f;
        private float _lastForceHistoryAt = -999f;

        // 冷却内拒绝; 放行时记录本次时刻
        private static bool AllowForceRefresh(ref float lastAt)
        {
            float now = Time.realtimeSinceStartup;
            if (now - lastAt < ForceRefreshMinSeconds) return false;
            lastAt = now;
            return true;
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
            if (!IsCloudConfigured()) return;
            // 挂起等 Steam 就绪后由 Update 补推
            if (string.IsNullOrEmpty(SafeSteamId()))
            {
                BeginAwaitSteamForPbs();
                return;
            }
            _pbAwaitSteam = false;
            PersonalBestService pb = PersonalBestService.Instance;
            if (pb == null) return;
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
                    // 分段只有归档有, ELO 只有云端权威, 这里各取所长
                    ApplyCloudEloVerdict(hit.Data, entry);
                    if (onDone != null) onDone(hit.Data, "local");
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
            if (data == null || h == null) return;
            // 云端没有有效分数时保留归档原值, 不要凭空写成 0
            if (h.EloAfter <= 0) return;
            data.OldElo = h.EloBefore;
            data.NewElo = h.EloAfter;
            data.TotalDelta = h.Delta;
        }

        // 结算应答落地后的战报校正
        private void ApplySettledVerdictToPostMatch(int authElo)
        {
            CsrPostMatchData data = PostMatchReportView.LastPostMatch;
            if (data == null) return;
            if (authElo <= 0) return;

            // 作废局: 分数不动, 但仍要落"已核验"标记, 回看时才分得清作废与未核验
            if (data.IsVoid)
            {
                data.CloudSettled = true;
                data.AuthNewElo = authElo;
                data.CloudDrift = false;
                PostMatchReportView.RepaintFromData();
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
            PostMatchReportView.RepaintFromData();
        }

        private IEnumerator FetchReportDetailRoutine(CsrHistoryEntry entry, Action<CsrPostMatchData, string> onDone)
        {
            _reportDetailInFlight.Add(entry.MatchKey);
            try
            {
                List<CloudSplitDto> mine = null;
                List<CloudSplitDto> theirs = null;
                yield return _client.FetchReportDetail(entry.MatchKey, delegate (List<CloudSplitDto> m, List<CloudSplitDto> o)
                {
                    mine = m;
                    theirs = o;
                });

                CsrPostMatchData data = BuildReportFromHistory(entry);
                if (mine != null && mine.Count > 0)
                {
                    ApplyCloudSplits(data, mine, theirs);
                    ApplyCloudEloVerdict(data, entry);
                    PcsrLog.LogInfo("[PeakCSR] 战报分段已从云端取回 (" + mine.Count + " 段)。");
                    if (onDone != null) onDone(data, "cloud");
                    yield break;
                }
                if (onDone != null) onDone(data, "history");
            }
            finally
            {
                _reportDetailInFlight.Remove(entry.MatchKey);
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
            return new CsrPostMatchData
            {
                IWon = h.Won,
                IsVoid = h.IsVoid,
                OpponentName = h.OpponentName,
                InviteCode = h.InviteCode,
                LevelIndex = h.LevelIndex,
                BiomeLabel = h.BiomeLabel,
                Seed = h.Seed,
                Ascent = h.Ascent,
                Format = (PcsrRuleFormat)h.Format,
                OldElo = h.EloBefore,
                NewElo = h.EloAfter,
                TotalDelta = h.Delta,
                // 云端只存了总变动与胜者完赛用时, 明细项由本地归档补;
                // 这里不带进度就无法声称登顶, 因此不当成有效成绩
                SelfSummited = h.Won && h.DurationMs > 0 && h.MyProgress >= 0.999f,
                MyTotalMs = h.Won || h.IsVoid ? h.DurationMs : 0L,
                MyProgress = h.MyProgress,
                OppProgress = h.OppProgress
            };
        }

        // 把云端分段套到战报上; 段名真值就是群系英文名, 无需额外映射
        private static void ApplyCloudSplits(CsrPostMatchData data, List<CloudSplitDto> mine, List<CloudSplitDto> theirs)
        {
            if (data == null || mine == null) return;
            data.Splits.Clear();

            // 对手单段耗时先按"对手自己的顺序"算好
            long oppPrev = 0L;
            Dictionary<string, long> oppSegByKey = new Dictionary<string, long>(StringComparer.Ordinal);
            if (theirs != null)
            {
                for (int k = 0; k < theirs.Count; k++)
                {
                    CloudSplitDto o = theirs[k];
                    if (o == null || string.IsNullOrEmpty(o.Key)) continue;
                    long oseg = o.CumMs - oppPrev;
                    // 同段重复出现时保留先到的那个 (云端已按顺序存)
                    if (!oppSegByKey.ContainsKey(o.Key)) oppSegByKey[o.Key] = oseg > 0 ? oseg : 0L;
                    oppPrev = o.CumMs;
                }
            }

            long myPrev = 0L;
            for (int i = 0; i < mine.Count; i++)
            {
                CloudSplitDto m = mine[i];
                if (m == null) continue;
                CsrSplitRow row = new CsrSplitRow
                {
                    Key = m.Key ?? "",
                    Label = BiomeSegmenter.LocalizeKey(m.Key),
                    MyMs = m.CumMs,
                    MyEstimated = m.Estimated,
                    MyReached = m.Reached,
                    IsFinal = i == mine.Count - 1
                };
                long seg = m.CumMs - myPrev;
                row.MySegMs = seg > 0 ? seg : 0L;
                myPrev = m.CumMs;

                // 对手分段按段名对齐
                if (theirs != null)
                {
                    for (int k = 0; k < theirs.Count; k++)
                    {
                        CloudSplitDto o = theirs[k];
                        if (o == null || !string.Equals(o.Key, m.Key, StringComparison.Ordinal)) continue;
                        row.OppMs = o.CumMs;
                        row.OppEstimated = o.Estimated;
                        row.OppReached = o.Reached;
                        long oseg;
                        if (oppSegByKey.TryGetValue(o.Key, out oseg)) row.OppSegMs = oseg;
                        break;
                    }
                }
                data.Splits.Add(row);
            }
        }

        // 拉取自己的云端历史战绩，按时间戳判过期, 只有"刚拉过且没过期"才跳过
        public void RefreshHistory(bool force = false)
        {
            if (!IsCloudConfigured()) return;
            if (_historyLoading)
            {
                // 结算刚落地时正在跑的请求可能读到的是结算前的历史, 必须补一次而不是丢掉
                if (force) _historyForcePending = true;
                return;
            }
            // 玩家主动刷新同样走最小间隔
            if (force)
            {
                if (!AllowForceRefresh(ref _lastForceHistoryAt)) return;
                ResetEnsureQuota(false);
            }
            else if (Time.realtimeSinceStartup - _lastHistoryFetchAt < HistoryStaleSeconds)
            {
                return;
            }
            StartCoroutine(FetchHistoryRoutine());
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
            bool hasCache = _profileCache.TryGetValue(steamId, out cached) && cached != null;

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
            if (!string.IsNullOrEmpty(steamId) && _profileCache.TryGetValue(steamId, out p)) return p;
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
            int disliked = LocalDislikedMap();
            PushProfileInternal(favoriteMap, disliked, favoriteAscent, favoriteFormat, "", true, LocalCountry(), null);
        }

        // 修改 PCSR 昵称, 空串 = 沿用 Steam 昵称
        public void PushNickname(string nickname, int favoriteMap, int favoriteAscent, int favoriteFormat, Action<bool, string> onDone)
        {
            PushProfileInternal(favoriteMap, LocalDislikedMap(), favoriteAscent, favoriteFormat, nickname, false, LocalCountry(), onDone);
        }

        // pushNickname = false 表示本次完全不碰昵称
        public void PushProfile(int favoriteMap, int favoriteAscent, int favoriteFormat, string nickname, Action<bool, string> onDone)
        {
            PushProfileInternal(favoriteMap, LocalDislikedMap(), favoriteAscent, favoriteFormat, nickname, false, LocalCountry(), onDone);
        }

        // 带 dislikedMap 的完整版本 (档案卡保存偏好时用)
        public void PushProfile(int favoriteMap, int dislikedMap, int favoriteAscent, int favoriteFormat,
            string nickname, bool keepNickname, Action<bool, string> onDone)
        {
            PushProfileInternal(favoriteMap, dislikedMap, favoriteAscent, favoriteFormat, nickname, keepNickname,
                LocalCountry(), onDone);
        }

        // 带国籍的完整版本 (偏好页改国籍时用)
        public void PushProfile(int favoriteMap, int dislikedMap, int favoriteAscent, int favoriteFormat,
            string country, string nickname, bool keepNickname, Action<bool, string> onDone)
        {
            PushProfileInternal(favoriteMap, dislikedMap, favoriteAscent, favoriteFormat, nickname, keepNickname,
                country, onDone);
        }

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
        private void PushProfileInternal(int favoriteMap, int dislikedMap, int favoriteAscent, int favoriteFormat,
            string nickname, bool keepNickname, string country, Action<bool, string> onDone)
        {
            if (!IsCloudConfigured())
            {
                if (onDone != null) onDone(false, "cloud_unconfigured");
                return;
            }
            string effectiveNick = keepNickname ? "" : (nickname ?? "");
            StartCoroutine(PushProfileRoutine(favoriteMap, dislikedMap, favoriteAscent, favoriteFormat,
                effectiveNick, keepNickname, country, onDone));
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

        public void SubmitSignedMatchReport(
            string inviteCode,
            string opponentSteamId,
            string opponentName,
            int opponentElo,
            string winnerSteamId,
            int seed,
            int levelIndex,
            int ascent,
            PcsrRuleFormat format,
            int route,
            long durationMs,
            float myProgress01,
            float oppProgress01)
        {
            SubmitSignedMatchReport(inviteCode, opponentSteamId, opponentName, opponentElo, winnerSteamId,
                seed, levelIndex, ascent, format, route, durationMs, myProgress01, oppProgress01, false, "");
        }

        // isVoid = true 时上报作废局 (断线无法确认结果), 双方都不加减分
        public void SubmitSignedMatchReport(
            string inviteCode,
            string opponentSteamId,
            string opponentName,
            int opponentElo,
            string winnerSteamId,
            int seed,
            int levelIndex,
            int ascent,
            PcsrRuleFormat format,
            int route,
            long durationMs,
            float myProgress01,
            float oppProgress01,
            bool isVoid,
            string voidReason)
        {
            SubmitSignedMatchReport(inviteCode, opponentSteamId, opponentName, opponentElo, winnerSteamId,
                seed, levelIndex, ascent, format, route, durationMs, myProgress01, oppProgress01,
                isVoid, voidReason, null);
        }

        // mySplits: 我方分段快照 (可选). 随战报一起上送, 存入 match_splits 供回看
        public void SubmitSignedMatchReport(
            string inviteCode,
            string opponentSteamId,
            string opponentName,
            int opponentElo,
            string winnerSteamId,
            int seed,
            int levelIndex,
            int ascent,
            PcsrRuleFormat format,
            int route,
            long durationMs,
            float myProgress01,
            float oppProgress01,
            bool isVoid,
            string voidReason,
            List<CloudSplitDto> mySplits)
        {
            SubmitSignedMatchReport(inviteCode, opponentSteamId, opponentName, opponentElo, winnerSteamId,
                seed, levelIndex, ascent, format, route, durationMs, myProgress01, oppProgress01,
                isVoid, voidReason, mySplits, null);
        }

        // integrity: RANKED RunSentinel 摘要 (可选, 不参与签名)
        public void SubmitSignedMatchReport(
            string inviteCode,
            string opponentSteamId,
            string opponentName,
            int opponentElo,
            string winnerSteamId,
            int seed,
            int levelIndex,
            int ascent,
            PcsrRuleFormat format,
            int route,
            long durationMs,
            float myProgress01,
            float oppProgress01,
            bool isVoid,
            string voidReason,
            List<CloudSplitDto> mySplits,
            MatchIntegritySummary integrity)
        {
            if (!IsCloudConfigured() || string.IsNullOrEmpty(inviteCode) || string.IsNullOrEmpty(opponentSteamId)) return;
            if (integrity != null && integrity.Present)
            {
                // 留痕即可: 云端会独立重算 Suspicious, 本地结论只用于观测
                PcsrLog.LogInfo("[PeakCSR] 本局完整性摘要: suspicious=" + integrity.Suspicious
                    + " blocking=" + integrity.Blocking
                    + " ticks=" + integrity.FlaggedTicks + "/" + integrity.TotalTicks
                    + " clock=" + integrity.ClockRatio.ToString("F3")
                    + (string.IsNullOrEmpty(integrity.Reason) ? "" : " reason=" + integrity.Reason));
            }
            StartCoroutine(ReportMatchRoutine(inviteCode, opponentSteamId, opponentName, opponentElo, winnerSteamId,
                seed, levelIndex, ascent, format, route, durationMs, myProgress01, oppProgress01,
                isVoid, voidReason, mySplits, integrity));
        }

        // ===== 协程实现 =====

        private IEnumerator FetchLeaderboardRoutine()
        {
            _isLoading = true;
            _leaderboardLoadingSince = Time.realtimeSinceStartup;
            _lastLeaderboardFetchAt = Time.realtimeSinceStartup;
            _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Loading };
            bool done = false;
            try
            {
                yield return _client.FetchLeaderboard(delegate (List<CloudRankEntry> entries, long refreshedAt, string error)
                {
                    done = true;
                    _isLoading = false;
                    if (error != null)
                    {
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Error, Detail = error };
                        return;
                    }
                    try
                    {
                        _entries.Clear();
                        if (entries != null) _entries.AddRange(entries);
                        _leaderboardResolvedEmpty = _entries.Count == 0;
                        // 拉成功就把兜底配额还回去
                        ResetEnsureQuota(true);
                        _lastRefreshedAtMs = refreshedAt;
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Updated, Count = _entries.Count };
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
                _isLoading = false;
                _leaderboardLoadingSince = -1f;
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
            if (_pendingReports.Count > 0)
            {
                // 未结算的对局会让云端权威分暂时落后于本地乐观分, 此时立刻采纳会造成
                // "先回落、补传成功后又弹回"的数字跳动, 所以短窗口内先不采纳分数/战绩
                // 偏好类字段与待核验无关, 任何时候都可以安全合并
                _profile.ApplyCloudPreferences(
                    p.FavoriteMap, p.DislikedMap, p.FavoriteAscent, p.FavoriteFormat, p.Country);

                float oldestAge = OldestPendingAgeSeconds();
                if (oldestAge >= PendingConvergeAgeSeconds && AllPendingPollsExhausted())
                {
                    if (_profile.ApplyCloudAuthoritativeElo(p.Elo))
                    {
                        PcsrLog.LogWarning("[PeakCSR] 有 " + _pendingReports.Count
                            + " 局待云端核验且最久已达 " + Mathf.RoundToInt(oldestAge)
                            + "s，判定不会补回，采纳云端权威分 " + p.Elo
                            + " ELO (胜负统计保留本地)。");
                    }
                }
                else
                {
                    PcsrLog.LogInfo("[PeakCSR] 有 " + _pendingReports.Count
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
            _historyLoading = true;
            _historyLoadingSince = Time.realtimeSinceStartup;
            _lastHistoryFetchAt = Time.realtimeSinceStartup;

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
                        _history.Clear();
                        _history.AddRange(list);
                        _historyResolvedEmpty = _history.Count == 0;
                        // 拉成功就把兜底配额还回去
                        ResetEnsureQuota(false);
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
                _historyLoading = false;
                _historyLoadingSince = -1f;
            }
            if (!ok) PcsrLog.LogInfo("[PeakCSR] 历史战绩拉取失败，保留上一次的结果。");

            // 加载期间被压下的强制刷新, 无条件补跑一次
            if (_historyForcePending)
            {
                _historyForcePending = false;
                StartCoroutine(FetchHistoryRoutine());
            }
        }

        private IEnumerator PushProfileRoutine(
            int favoriteMap, int dislikedMap, int favoriteAscent, int favoriteFormat,
            string nickname, bool keepNickname, string country, Action<bool, string> onDone)
        {
            bool ok = false;
            string errCode = "";
            yield return _client.PushProfile(favoriteMap, dislikedMap, favoriteAscent, favoriteFormat, nickname, keepNickname,
                country, delegate (bool success, string error)
            {
                ok = success;
                errCode = error;
            });

            if (ok)
            {
                InvalidateProfileCache(SafeSteamId());
                RefreshLeaderboard();
                SyncMyCloudProfile();
            }
            if (onDone != null) onDone(ok, errCode);
        }

        private IEnumerator ReportMatchRoutine(
            string inviteCode, string opponentSteamId, string opponentName, int opponentElo,
            string winnerSteamId, int seed, int levelIndex, int ascent, PcsrRuleFormat format, int route,
            long durationMs, float myProgress01, float oppProgress01, bool isVoid, string voidReason,
            List<CloudSplitDto> mySplits, MatchIntegritySummary integrity)
        {
            CloudLadderClient.ReportResult delivered = null;
            // 回调是否真的给过结果: 用它决定协程末尾要不要兜底成 Pending
            bool callbackReturned = false;
            yield return _client.ReportMatch(inviteCode, opponentSteamId, opponentName, opponentElo,
                winnerSteamId, seed, levelIndex, ascent, format, route, durationMs, myProgress01, oppProgress01,
                isVoid, voidReason,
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
                        NoteReportFailure();
                        return;
                    }
                    // 云端给了可解析响应就说明链路是通的, 失败连击到此为止
                    ClearReportFailureStreak();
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
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Voided, Elo = r.AuthElo };
                    }
                    else
                    {
                        _cloudStatus = new CloudStatusView { Kind = CloudStatusKind.Settled, Elo = r.AuthElo, Detail = r.VerifyMethod };
                        // 云端权威分与本地乐观结算不一致时校正战报展示
                        ApplySettledVerdictToPostMatch(r.AuthElo);
                    }
                    // 这一局已经由云端收尾, 后续新局可以重新获得补偿重拉额度
                    ResetMyProfileResyncBudget();
                    PcsrLog.LogInfo("[PeakCSR] 云端天梯权威结算完成 (" + r.VerifyMethod + ") -> 当前 ELO: " + r.AuthElo);
                    AnnounceCloudSettled(r.AuthElo, r.VerifyMethod);
                    RefreshLeaderboard();
                    RefreshHistory(true);
                    // 结算落地后把本轮刷新的 PB 推上去 (只推"更快了"的那几条)
                    SyncPendingPbs();
                }, true, mySplits, integrity);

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
                DrainPendingReports();
            }
        }

        // ===== 辅助 =====

        // 结算应答的权威档案落地
        private bool ApplySettledAuthoritative(CloudProfile snapshot, int authElo)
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
