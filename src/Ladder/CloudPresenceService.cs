using System;
using System.Collections;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 实时在线状态上报与聚合拉取
    //
    // 设计目标:
    //   1) 四态互斥, online = lobby + waiting + active + spectating, 不含聊天开关影响
    //   2) 面板不能冻结: 每次请求硬超时 + 指数退避重试
    //   3) 上报即回执: 一次 POST 同时返回全服聚合; 面板打开 5s 心跳, 关闭 45s 稳态心跳
    public sealed class CloudPresenceService : MonoBehaviour
    {
        public static CloudPresenceService Instance { get; private set; }

        private const float HeartbeatOpenSeconds = 5f;
        private const float SteadyHeartbeatSeconds = 45f;
        private const float IdleReadIntervalSeconds = 30f;
        private const int RequestTimeoutSeconds = 9;
        private static readonly float[] RetryBackoffSeconds = { 5f, 10f, 20f, 40f, 60f };

        private CloudLadderClient _client;
        private float _nextHeartbeatAt;
        private float _heartbeatStartedAt = -1f;
        private bool _inFlight;
        private int _consecutiveFailures;
        private bool _dirty = true;
        private PresenceSnapshot _lastSnapshot;
        private long _lastSnapshotAtMs;
        private bool _panelOpen;
        private string _lastSentPhase = "";
        private bool _lastSentWasCounted;
        private bool _quitting;
        // 离线心跳代次: 退出游戏前的最后一次 idle 请求不要被普通心跳逻辑覆盖
        private bool _sentOfflineDelete;

        public PresenceSnapshot LastSnapshot { get { return _lastSnapshot; } }
        public bool HasFreshData
        {
            get
            {
                if (_lastSnapshot == null) return false;
                return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _lastSnapshotAtMs < 30000;
            }
        }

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

        public void SetPanelOpen(bool open)
        {
            if (_panelOpen == open) return;
            _panelOpen = open;
            if (open)
            {
                _dirty = true;
                _nextHeartbeatAt = 0f;
            }
        }

        private const float MinDirtyIntervalSeconds = 2f;
        private float _lastDirtyFlushAt = -999f;

        public void MarkDirty()
        {
            _dirty = true;
            float now = Time.realtimeSinceStartup;
            if (now - _lastDirtyFlushAt < MinDirtyIntervalSeconds) return;
            _nextHeartbeatAt = 0f;
        }

        private void Update()
        {
            if (_client == null || _quitting) return;
            float now = Time.realtimeSinceStartup;

            if (_inFlight && _heartbeatStartedAt > 0f
                && now - _heartbeatStartedAt > RequestTimeoutSeconds + 2f)
            {
                _inFlight = false;
                _heartbeatStartedAt = -1f;
                _consecutiveFailures++;
                ScheduleNext(now, _lastSentPhase);
            }

            if (_inFlight) return;

            string steamId = SafeSteamId();
            if (string.IsNullOrEmpty(steamId)) return;

            string phase;
            PcsrRuleFormat format;
            int ascent;
            string roomCode;
            PcsrPlaystyle playstyle;
            ResolveLocalState(out phase, out format, out ascent, out roomCode, out playstyle);
            if (string.IsNullOrEmpty(phase)) return;

            // 每次从 idle/offline 回到四态之一都视为需要重新建立在线行
            if (_sentOfflineDelete && phase != "idle")
            {
                _sentOfflineDelete = false;
                _dirty = true;
            }

            bool phaseChanged = phase != _lastSentPhase;
            if (!phaseChanged && phase == "idle")
            {
                // 纯离线状态仅面板打开时低频拉取聚合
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
            _lastSentWasCounted = phase != "idle";
            StartCoroutine(HeartbeatRoutine(steamId, phase, (int)format, ascent, roomCode, (int)playstyle));
        }

        private IEnumerator HeartbeatRoutine(string steamId, string phase, int format, int ascent, string roomCode, int playstyle)
        {
            bool ok = false;
            PresenceSnapshot snap = null;
            yield return _client.PushPresence(steamId, phase, format, ascent, roomCode, playstyle,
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
            _nextHeartbeatAt = Time.realtimeSinceStartup + (_panelOpen ? HeartbeatOpenSeconds : IdleReadIntervalSeconds);
        }

        private void ScheduleNext(float now, string phase)
        {
            if (_consecutiveFailures > 0)
            {
                int idx = Mathf.Min(_consecutiveFailures - 1, RetryBackoffSeconds.Length - 1);
                _nextHeartbeatAt = now + RetryBackoffSeconds[idx];
                return;
            }
            if (phase == "idle")
            {
                _nextHeartbeatAt = now + IdleReadIntervalSeconds;
                return;
            }
            _nextHeartbeatAt = now + (_panelOpen ? HeartbeatOpenSeconds : SteadyHeartbeatSeconds);
        }

        // 仅在游戏真正退出时主动下线删除在线行; 平时取消匹配/回主菜单走 lobby 状态
        public void ReportOffline()
        {
            if (_client == null) return;
            string steamId = SafeSteamId();
            if (string.IsNullOrEmpty(steamId)) return;
            _quitting = true;
            _lastSentPhase = "idle";
            _sentOfflineDelete = true;
            _dirty = false;
            if (!_inFlight) StartCoroutine(OfflineRoutine(steamId));
        }

        private void OnApplicationQuit()
        {
            ReportOffline();
        }

        private IEnumerator OfflineRoutine(string steamId)
        {
            PresenceSnapshot snap = null;
            yield return _client.PushPresence(steamId, "idle", -1, -1, "", 0, delegate (bool ok, PresenceSnapshot s) { snap = s; });

            if (snap != null)
            {
                _lastSnapshot = snap;
                _lastSnapshotAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            else if (_lastSnapshot != null && _lastSentWasCounted)
            {
                _lastSnapshot.Online = Mathf.Max(0, _lastSnapshot.Online - 1);
            }
        }

        public void SyncWithState()
        {
            string phase;
            PcsrRuleFormat format;
            int ascent;
            string roomCode;
            PcsrPlaystyle playstyle;
            ResolveLocalState(out phase, out format, out ascent, out roomCode, out playstyle);
            if (!string.IsNullOrEmpty(phase) && (phase != _lastSentPhase || _sentOfflineDelete)) MarkDirty();
        }

        // phase: "lobby" 在大厅(空闲/主菜单/结算页) / "queued" 匹配中 / "active" 激战中 / "spectating" 观战中
        private void ResolveLocalState(out string phase, out PcsrRuleFormat format, out int ascent, out string roomCode,
            out PcsrPlaystyle playstyle)
        {
            phase = "lobby";
            format = PcsrRuleFormat.StandardAllPeak;
            ascent = 0;
            roomCode = "";
            playstyle = PcsrPlaystyle.Standard;

            try
            {
                // 只在房间仍在进行且场上有活跃选手时上报 spectating;
                // 避免房间 finished 被服务端删除后, 本地残留的 CurrentRace 与 IsSpectator 无限续期成"虚空观战"
                if (PcsrLiveRaceGate.IsEffectivelyWatchingLiveRace() && PcsrLiveRaceGate.IsPcsrRoom())
                {
                    RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                    if (race != null)
                    {
                        PcsrRuleFormat fmt;
                        int asc;
                        bool rated;
                        PcsrPlaystyle ps;
                        RoomMagicCodec.ParseMagicAutoEndMs(race.AutoEndMs, out fmt, out asc, out rated, out ps);
                        phase = "spectating";
                        format = fmt;
                        ascent = asc;
                        playstyle = ps;
                        roomCode = race.InviteCode ?? "";
                        return;
                    }
                }
            }
            catch
            {
            }

            MatchCoordinator mc = MatchCoordinator.Instance;
            MatchSession s = mc != null ? mc.CurrentSession : null;
            if (s == null) return;

            format = s.Format;
            ascent = s.Ascent;
            playstyle = s.Playstyle;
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
                default:
                    // Finished / Idle / 结算页停留都算作在大厅
                    phase = "lobby";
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
