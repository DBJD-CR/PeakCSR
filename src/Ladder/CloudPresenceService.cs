using System;
using System.Collections;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 在线状态上报与聚合拉取 (取代原来拉 RANKED 大厅的队列心跳)
    //
    // 三个设计目标:
    //   1) 自己一定在统计里 —— 上报本身就是把自己写进库里, 不依赖服务端回显
    //   2) 面板不能冻结 —— 每次请求都有硬超时, 失败指数退避但永不放弃
    //   3) 请求要少 —— 上报即回执, 一次往返既写又读; 面板关了就降频
    //
    // 乐观更新: 面板打开/排队/开战的瞬间本地先把自机算进去, 不等云端回执,
    // 这样"我点匹配"到"面板显示 1 人"之间没有可感知延迟
    public sealed class CloudPresenceService : MonoBehaviour
    {
        public static CloudPresenceService Instance { get; private set; }

        // 面板开着时的高频心跳: 5s 一次, 平均延迟 2.5s
        private const float HeartbeatOpenSeconds = 5f;
        // 面板关闭但状态没变: 45s 一次
        private const float SteadyHeartbeatSeconds = 45f;
        // 已主动下线: 只做低频兜底 (万一那次 DELETE 丢了), 绝不周期性空转
        private const float IdleReconcileSeconds = 300f;
        private const int RequestTimeoutSeconds = 6;
        // 失败退避阶梯 (秒), 走到尽头后固定 60s 再试, 绝不永久停摆
        private static readonly float[] RetryBackoffSeconds = { 5f, 10f, 20f, 40f, 60f };

        private CloudLadderClient _client;
        private float _nextHeartbeatAt;
        private float _heartbeatStartedAt = -1f;
        private bool _inFlight;
        private int _consecutiveFailures;
        // 状态变化时置脏: 下一次 Tick 立刻发, 不等心跳周期
        private bool _dirty = true;
        // 最近一次成功拿到的聚合 (用于 UI 快速渲染, 避免等待请求)
        private PresenceSnapshot _lastSnapshot;
        private long _lastSnapshotAtMs;
        // 面板是否开着: 由 PcsrMenuWindow 设置, 决定心跳频率
        private bool _panelOpen;
        // 上次上报的 phase, 用于判断是否需要立刻补发 (状态跳变)
        private string _lastSentPhase = "";
        // 上次上报时自己是否占了一个在线名额 (queued / active), 供离线兜底扣减
        private bool _lastSentWasCounted;

        public PresenceSnapshot LastSnapshot { get { return _lastSnapshot; } }
        public bool HasFreshData
        {
            get
            {
                if (_lastSnapshot == null) return false;
                return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _lastSnapshotAtMs < 30000;
            }
        }

        // 云端是否健康 (用于 UI 上"本地兜底"提示)
        public bool CloudHealthy { get { return _consecutiveFailures == 0; } }

        public void Initialize(CloudLadderClient client)
        {
            Instance = this;
            _client = client;
            _nextHeartbeatAt = 0f;
        }

        private void Awake()
        {
            if (Instance == null) Instance = this;
        }

        // 面板开关时调用: 打开立刻补一次, 关闭则降频
        public void SetPanelOpen(bool open)
        {
            if (_panelOpen == open) return;
            _panelOpen = open;
            if (open)
            {
                _dirty = true;
                // 面板刚打开: 立刻放行一次请求, 不等可能还很远的兜底间隔
                _nextHeartbeatAt = 0f;
            }
        }

        // 两次"立即上报"之间的最小间隔: 阻止"开始/取消匹配"被连点时的上报抖动
        private const float MinDirtyIntervalSeconds = 2f;
        private float _lastDirtyFlushAt = -999f;

        // 状态机变化时调用 (排队/开战/回主菜单): 尽快上报, 但受最小间隔约束
        public void MarkDirty()
        {
            _dirty = true;
            float now = Time.realtimeSinceStartup;
            // 距上次真实上报不足 2s: 只置脏标记, 交给下一次周期心跳带走
            if (now - _lastDirtyFlushAt < MinDirtyIntervalSeconds) return;
            _nextHeartbeatAt = 0f;
        }

        private void Update()
        {
            if (_client == null) return;
            float now = Time.realtimeSinceStartup;

            // 在途超时: 回调丢失时自己解锁, 这是旧心跳卡死的直接修复
            if (_inFlight && _heartbeatStartedAt > 0f
                && now - _heartbeatStartedAt > RequestTimeoutSeconds + 2f)
            {
                _inFlight = false;
                _heartbeatStartedAt = -1f;
                _consecutiveFailures++;
                ScheduleNext(now, _lastSentPhase);
            }

            if (_inFlight) return;
            if (!_client.IsCloudConfigured()) return;

            string steamId = SafeSteamId();
            if (string.IsNullOrEmpty(steamId)) return;

            string phase;
            PcsrRuleFormat format;
            int ascent;
            string roomCode;
            ResolveLocalState(out phase, out format, out ascent, out roomCode);
            // 状态解析不出来不去动脏标记: 保留到下一帧再试, 否则这次跳变会凭空丢失
            if (string.IsNullOrEmpty(phase)) return;

            bool phaseChanged = phase != _lastSentPhase;
            if (!phaseChanged && phase == "idle")
            {
                // idle 不需要写库, 但面板开着时仍要读聚合:
                // 否则别人在排队我看不到, 快照过期后还会退化成本地兜底
                if (!_panelOpen) return;
                if (!_dirty && now < _nextHeartbeatAt) return;
                _inFlight = true;
                _heartbeatStartedAt = now;
                _dirty = false;
                _lastDirtyFlushAt = now;
                StartCoroutine(SummaryRoutine());
                return;
            }
            if (!_dirty && !phaseChanged && now < _nextHeartbeatAt) return;

            _inFlight = true;
            _heartbeatStartedAt = now;
            _dirty = false;
            _lastDirtyFlushAt = now;
            _lastSentPhase = phase;
            _lastSentWasCounted = phase == "queued" || phase == "active";
            StartCoroutine(HeartbeatRoutine(steamId, phase, (int)format, ascent, roomCode));
        }

        private IEnumerator HeartbeatRoutine(string steamId, string phase, int format, int ascent, string roomCode)
        {
            bool ok = false;
            PresenceSnapshot snap = null;
            yield return _client.PushPresence(steamId, phase, format, ascent, roomCode,
                delegate (bool success, PresenceSnapshot s) { ok = success; snap = s; });

            _inFlight = false;
            _heartbeatStartedAt = -1f;
            if (ok && snap != null)
            {
                _lastSnapshot = snap;
                _lastSnapshotAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _consecutiveFailures = 0;
            }
            else
            {
                _consecutiveFailures++;
            }
            ScheduleNext(Time.realtimeSinceStartup, phase);
        }

        // 只读聚合: 不写库, 只刷新快照, 供 idle 时持续显示他人在线
        private IEnumerator SummaryRoutine()
        {
            PresenceSnapshot snap = null;
            yield return _client.FetchPresenceSummary(delegate (PresenceSnapshot s) { snap = s; });

            _inFlight = false;
            _heartbeatStartedAt = -1f;
            if (snap != null)
            {
                _lastSnapshot = snap;
                _lastSnapshotAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _consecutiveFailures = 0;
            }
            else
            {
                _consecutiveFailures++;
            }
            ScheduleNext(Time.realtimeSinceStartup, "idle");
        }

        private void ScheduleNext(float now, string phase)
        {
            if (_consecutiveFailures > 0)
            {
                int idx = Mathf.Min(_consecutiveFailures - 1, RetryBackoffSeconds.Length - 1);
                _nextHeartbeatAt = now + RetryBackoffSeconds[idx];
                return;
            }
            // 已下线: 面板开着就按读聚合节奏持续刷新, 否则只留一次很久之后的兜底
            if (phase == "idle")
            {
                _nextHeartbeatAt = now + (_panelOpen ? HeartbeatOpenSeconds : IdleReconcileSeconds);
                return;
            }
            _nextHeartbeatAt = now + (_panelOpen ? HeartbeatOpenSeconds : SteadyHeartbeatSeconds);
        }

        // 主动离线: 回主菜单 / 退出游戏时调用, 不等 TTL
        public void ReportOffline()
        {
            if (_client == null) return;
            string steamId = SafeSteamId();
            if (string.IsNullOrEmpty(steamId)) return;
            if (_lastSentPhase == "idle")
            {
                // 已经下线过: 只在兜底间隔到了才补一次, 否则每次拆会话都白发一条
                if (Time.realtimeSinceStartup < _nextHeartbeatAt) return;
            }
            // 记住自己上一刻还占着在线名额, 兜底扣减靠它判断
            _lastSentWasCounted = _lastSentPhase == "queued" || _lastSentPhase == "active";
            _lastSentPhase = "idle";
            _dirty = false;
            _nextHeartbeatAt = Time.realtimeSinceStartup + IdleReconcileSeconds;
            StartCoroutine(OfflineRoutine(steamId));
        }

        private IEnumerator OfflineRoutine(string steamId)
        {
            PresenceSnapshot snap = null;
            yield return _client.PushPresence(steamId, "idle", -1, -1, "", delegate (bool ok, PresenceSnapshot s) { snap = s; });

            // DELETE 的回执本身就是删完后的聚合: 采纳它, 面板才能立刻回落,
            // 而不是继续渲染那份还带着自己 active=1 的旧快照
            if (snap != null)
            {
                _lastSnapshot = snap;
                _lastSnapshotAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _consecutiveFailures = 0;
            }
            else if (_lastSnapshot != null && _lastSentWasCounted)
            {
                // 回执没拿到: 至少把自己从旧快照里扣掉, 别让残影挂十几秒
                _lastSnapshot.Online = Mathf.Max(0, _lastSnapshot.Online - 1);
            }
        }

        // 不再排队/不再对局但仍在游戏里: 也要把自己从计数中摘掉
        public void SyncWithState()
        {
            string phase;
            PcsrRuleFormat format;
            int ascent;
            string roomCode;
            ResolveLocalState(out phase, out format, out ascent, out roomCode);
            if (!string.IsNullOrEmpty(phase) && phase != _lastSentPhase) MarkDirty();
        }

        // 本机当前状态 -> (phase, format, ascent, roomCode)
        // phase: "queued" 排队中 / "active" 激战中 / "idle" 不在玩
        private void ResolveLocalState(out string phase, out PcsrRuleFormat format, out int ascent, out string roomCode)
        {
            phase = "";
            format = PcsrRuleFormat.StandardAllPeak;
            ascent = 0;
            roomCode = "";

            MatchCoordinator mc = MatchCoordinator.Instance;
            if (mc == null) return;
            MatchSession s = mc.CurrentSession;
            if (s == null)
            {
                // 没有会话 = 在主菜单干看着, 不占在线名额
                phase = "idle";
                return;
            }

            format = s.Format;
            ascent = s.Ascent;
            roomCode = s.InviteCode ?? "";

            switch (s.State)
            {
                case CsMatchState.SearchingLobby:
                case CsMatchState.WaitingOpponent:
                    phase = "queued";
                    break;
                case CsMatchState.LoadingLevel:
                case CsMatchState.Countdown:
                case CsMatchState.Running:
                    phase = "active";
                    break;
                case CsMatchState.Finished:
                    // 打完还停在结算页: 不算在玩, 但要触发一次 idle 上报收尾
                    phase = "idle";
                    break;
                default:
                    phase = "idle";
                    break;
            }
        }

        private static string SafeSteamId()
        {
            try { return SteamIdentity.GetSteamId64() ?? ""; }
            catch { return ""; }
        }
    }
}
