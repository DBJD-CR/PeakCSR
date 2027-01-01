using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 赛中实时赛况旁路推送服务 (直连 VPS 本机 Go SSE 服务, 0 Cloudflare Worker / D1 消耗)
    //
    // 设计约束:
    //   1) 独立传输: 不共用 CloudHttpTransport 串行队列, 失败静默退避, 绝不影响排位与结算
    //   2) 严守盲打红线 (MapRevealGate): 绝不上报 seed / levelIndex / 未到达的后续群系
    //   3) 反射兜底读取原版体力/异常/手槽/背包: 兼容游戏版本更新, 缺失字段安全降级
    //   4) 附带 oppHint: 即使对手未更新客户端, 网页仍能完整展示 1v1 双人卡片
    public sealed class LiveMatchFeedService : MonoBehaviour
    {
        public static LiveMatchFeedService Instance { get; private set; }

        private const string SharedCloudSalt = "PEAKCSR_CLOUD_V1_2026";
        // 基础心跳与曲线采样间隔 (1.5s): 与服务端 curveBaseGapMs 及网页 CURVE_SAMPLE_GAP_MS 对齐
        private const float ActivePushIntervalSeconds = 1.5f;
        private const float MinEventPushIntervalSeconds = 0.6f;
        private const float MinPushIntervalByGuardSeconds = 6f;
        private float _minPushIntervalSeconds = MinEventPushIntervalSeconds;
        private float _activePushIntervalSeconds = ActivePushIntervalSeconds;
        private const float SpectatorPushIntervalSeconds = 15f;
        private const int RequestTimeoutSeconds = 5;
        private static readonly float[] RetryBackoffSeconds = { 5f, 15f, 30f, 60f };

        private PlayerProfileBridge _profile;
        private bool _inFlight;
        private float _inFlightStartedAt = -1f;
        private float _nextPushAt;
        private float _retryAfterAt;
        private float _lastSentAt = -999f;
        private float _nextAffSampleAt;
        private int _consecutiveFailures;

        // 上次上报的事件指纹 (不含纯进度): 变化时立刻触发快速补推 (受 MinEventPushIntervalSeconds 防抖与失败退避约束)
        private string _lastRoomCode = "";
        private string _lastPhase = "";
        private string _lastEventSig = "";
        private string _lastHardEventSig = "";
        private string _ackedFinishedRoomCode = "";

        // 遥测采样缓存: CaptureTelemetry 涉及反射读背包/体征, 不能每帧跑
        private LiveTelemetrySnapshot _snapCache;
        private float _snapCacheAt = -999f;
        private MatchSession _snapCacheSession;
        private string _snapCachePhase = "";
        private const float TelemetrySampleSeconds = 0.2f;

        // 本地曲线事件边沿追踪: 避免持续石化/倒地期间重复触发事件刷满 32 条上限
        private MatchSession _lastEventSession;
        private bool _lastSelfDown;
        private int _lastSelfPetPct;
        private MatchSession _segmentWeightsSession;
        private JArray _segmentWeightsCache;

        public void Initialize(PlayerProfileBridge profile)
        {
            Instance = this;
            _profile = profile;
            _nextPushAt = 0f;
        }

        private void Awake()
        {
            if (Instance == null) Instance = this;
        }

        private void OnApplicationQuit()
        {
            // 退出前尽量标记离开，不阻塞退出流程
            if (!string.IsNullOrEmpty(_lastRoomCode) && _lastPhase != "finished" && _lastPhase != "leave")
            {
                _lastPhase = "leave";
            }
        }

        private void Update()
        {
            float now = Time.realtimeSinceStartup;

            // 在途看门狗: 协程异常退出时强制解锁
            if (_inFlight && _inFlightStartedAt > 0f && now - _inFlightStartedAt > RequestTimeoutSeconds + 3f)
            {
                _inFlight = false;
                _inFlightStartedAt = -1f;
                _consecutiveFailures++;
                ScheduleNext(now, ActivePushIntervalSeconds);
            }

            if (_inFlight) return;

            string liveBaseUrl = ResolveLiveBaseUrl();
            if (string.IsNullOrEmpty(liveBaseUrl)) return;

            string mySteamId = SafeSteamId();
            if (string.IsNullOrEmpty(mySteamId)) return;

            // 1) 观战者轻量心跳 (统计房内观战人数)
            if (TryBuildSpectatorPush(mySteamId, out string specRoom, out JObject specPayload))
            {
                if (now < _retryAfterAt) return;
                bool roomChanged = !string.Equals(specRoom, _lastRoomCode, StringComparison.OrdinalIgnoreCase)
                    || _lastPhase != "spectating";
                if (!roomChanged && now < _nextPushAt) return;
                Dispatch(liveBaseUrl, specRoom, "spectating", specPayload, SpectatorPushIntervalSeconds, now);
                return;
            }

            // 2) 参赛对局状态采集
            MatchCoordinator mc = MatchCoordinator.Instance;
            MatchSession s = mc != null ? mc.CurrentSession : null;

            // 私密邀请房严禁推送到公开实时观战流 (不以 IsRatedMatch 代替: 公开不计分局仍可观战)
            bool eligibleForPublicFeed = s != null && !s.IsPrivateLobby;
            string phase = eligibleForPublicFeed ? ResolveMatchPhase(s) : "";
            string roomCode = eligibleForPublicFeed ? NormalizeRoomCode(s.InviteCode) : "";

            // 刚离开之前的活跃公开房间 -> 补发一次 leave 通知服务端清理/标离线
            if ((string.IsNullOrEmpty(phase) || string.IsNullOrEmpty(roomCode))
                && !string.IsNullOrEmpty(_lastRoomCode)
                && _lastPhase != "leave"
                && _lastPhase != "finished")
            {
                if (now < _retryAfterAt) return;
                JObject leavePayload = BuildLeavePayload(mySteamId, _lastRoomCode);
                string leavingRoom = _lastRoomCode;
                _lastRoomCode = "";
                _lastPhase = "leave";
                _lastEventSig = "";
                _ackedFinishedRoomCode = "";
                _lastEventSession = null;
                _lastSelfDown = false;
                _lastSelfPetPct = 0;
                Dispatch(liveBaseUrl, leavingRoom, "leave", leavePayload, ActivePushIntervalSeconds, now);
                return;
            }

            if (string.IsNullOrEmpty(phase) || string.IsNullOrEmpty(roomCode))
            {
                _lastEventSession = null;
                _lastSelfDown = false;
                _lastSelfPetPct = 0;
                return;
            }

            // 换房重置终局确认标记与事件边沿状态
            if (!string.Equals(roomCode, _lastRoomCode, StringComparison.OrdinalIgnoreCase))
            {
                _ackedFinishedRoomCode = "";
                _lastEventSig = "";
                _lastEventSession = null;
                _lastSelfDown = false;
                _lastSelfPetPct = 0;
            }

            // 终局仅在服务端 2xx 确认后停止补推，失败时按退避用新鲜时间戳与签名重试
            bool finishedAcked = string.Equals(_ackedFinishedRoomCode, roomCode, StringComparison.OrdinalIgnoreCase);
            if (phase == "finished" && finishedAcked)
            {
                return;
            }

            // 还没配到对手前不公开空房
            if (string.IsNullOrEmpty(s.OpponentSteamId))
            {
                return;
            }

            // 每 ~0.5s 采样一次本机浮点异常增量与昏迷次数 (比 1.5s 网络推送更精准, 避免漏掉短暂异常跳升)
            if ((phase == "running" || phase == "finishing") && now >= _nextAffSampleAt)
            {
                _nextAffSampleAt = now + 0.5f;
                SampleSelfAfflictionStats(s);
            }

            // 遥测采集限频到 0.2s: 1.5s 推送节奏下完全够用, 彻底消除每帧反射读背包/体征的开销
            bool snapFresh = ReferenceEquals(s, _snapCacheSession)
                && string.Equals(phase, _snapCachePhase, StringComparison.Ordinal)
                && now - _snapCacheAt < TelemetrySampleSeconds;
            if (!snapFresh)
            {
                _snapCache = CaptureTelemetry(s, mySteamId, phase);
                _snapCacheAt = now;
                _snapCacheSession = s;
                _snapCachePhase = phase;
            }
            LiveTelemetrySnapshot snap = _snapCache;
            if (phase == "running" || phase == "finishing")
            {
                if (!ReferenceEquals(s, _lastEventSession))
                {
                    _lastEventSession = s;
                    _lastSelfDown = false;
                    _lastSelfPetPct = 0;
                }
                long elapsedMs = s.WallClockElapsedMs();
                bool isDownNow = snap.Down && s.SelfDeaths == 0;
                if (elapsedMs > 0L && isDownNow && !_lastSelfDown)
                {
                    s.Curves.RecordSelfEvent("down", elapsedMs, snap.Progress);
                }
                _lastSelfDown = isDownNow;

                // 仅在体征快照可用时更新边沿状态，避免读帧临时失败导致恢复后误触发重复石化事件
                if (snap.StaminaJson != null)
                {
                    JObject stObj = snap.StaminaJson["st"] as JObject;
                    int petPct = stObj != null && stObj["pet"] != null ? stObj["pet"].Value<int>() : 0;
                    // 额外体力条被石化占满 (100%) 才算触发一次石化
                    if (elapsedMs > 0L && petPct >= 100 && _lastSelfPetPct < 100)
                    {
                        s.Curves.RecordSelfEvent("petrify", elapsedMs, snap.Progress);
                    }
                    _lastSelfPetPct = petPct;
                }
            }
            else
            {
                _lastEventSession = null;
                _lastSelfDown = false;
                _lastSelfPetPct = 0;
            }

            // 失败退避优先于任何事件防抖或心跳分支，避免服务端 503 期间进度变化持续刷请求
            if (now < _retryAfterAt)
            {
                return;
            }

            // 纯进度变化走 1.5s 基础心跳, 保证曲线点距均匀; 仅死亡/倒地/打卡/切群系/体征/阶段等事件走 0.6s 快推
            bool hardEventChanged =
                !string.Equals(roomCode, _lastRoomCode, StringComparison.OrdinalIgnoreCase)
                || phase != _lastPhase
                || (phase == "finished" && !finishedAcked)
                || !string.Equals(snap.HardEventSignature, _lastHardEventSig, StringComparison.Ordinal);
            bool softChanged = !string.Equals(snap.EventSignature, _lastEventSig, StringComparison.Ordinal);

            if (hardEventChanged)
            {
                // 死亡/倒地/石化/登顶/分段/换群系/背包切换走 0.6s 快推, 不受节能降频影响
                if (now - _lastSentAt < _minPushIntervalSeconds && phase != "finished") return;
            }
            else if (softChanged)
            {
                // 纯体力/进度数值变化按基础心跳节奏发, 避免攀爬时因体力微变退化成 1s 内连推
                if (now < _nextPushAt) return;
            }
            else if (now < _nextPushAt)
            {
                return;
            }

            float pushInterval = VpsTrafficGuard.LivePushIntervalSeconds(ActivePushIntervalSeconds);
            _activePushIntervalSeconds = pushInterval;
            _minPushIntervalSeconds = Mathf.Min(MinPushIntervalByGuardSeconds, MinEventPushIntervalSeconds * (pushInterval / ActivePushIntervalSeconds));

            JObject payload = BuildMatchPayload(s, mySteamId, roomCode, phase, snap);
            _lastEventSig = snap.EventSignature;
            _lastHardEventSig = snap.HardEventSignature;

            Dispatch(liveBaseUrl, roomCode, phase, payload, pushInterval, now);
        }

        private void Dispatch(string baseUrl, string roomCode, string phase, JObject payload, float baseInterval, float now)
        {
            _inFlight = true;
            _inFlightStartedAt = now;
            _lastSentAt = now;
            if (phase != "leave")
            {
                _lastRoomCode = roomCode;
                _lastPhase = phase;
            }
            StartCoroutine(SendPushRoutine(baseUrl + "/api/live/push", roomCode, phase, payload, baseInterval));
        }

        private IEnumerator SendPushRoutine(string url, string roomCode, string phase, JObject payload, float baseInterval)
        {
            string json = payload.ToString(Newtonsoft.Json.Formatting.None);
            byte[] bodyRaw = Encoding.UTF8.GetBytes(json);

            bool ok = false;
            using (UnityWebRequest req = new UnityWebRequest(url, "POST"))
            {
                req.uploadHandler = new UploadHandlerRaw(bodyRaw);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.SetRequestHeader("Accept", "application/json");
                req.timeout = RequestTimeoutSeconds;

                yield return req.SendWebRequest();
                try { VpsTrafficGuard.ObserveHeader(req.GetResponseHeader("X-PCSR-Traffic-Level")); } catch { }
                ok = req.result == UnityWebRequest.Result.Success && req.responseCode >= 200 && req.responseCode < 300;
            }

            _inFlight = false;
            _inFlightStartedAt = -1f;
            if (ok)
            {
                _consecutiveFailures = 0;
                _retryAfterAt = 0f;
                if (phase == "finished" && !string.IsNullOrEmpty(roomCode))
                {
                    _ackedFinishedRoomCode = roomCode;
                }
            }
            else
            {
                _consecutiveFailures++;
                if (DiagOnce.First("live.push.fail"))
                {
                    PcsrLog.LogInfo("[PeakCSR] 实时赛况旁路推送暂不可达 (不影响排位与结算), 将自动退避重试。");
                }
            }
            ScheduleNext(Time.realtimeSinceStartup, baseInterval);
        }

        private void ScheduleNext(float now, float normalInterval)
        {
            if (_consecutiveFailures > 0)
            {
                int idx = Mathf.Min(_consecutiveFailures - 1, RetryBackoffSeconds.Length - 1);
                float backoffUntil = now + RetryBackoffSeconds[idx];
                _retryAfterAt = backoffUntil;
                _nextPushAt = backoffUntil;
                return;
            }
            _retryAfterAt = 0f;
            _nextPushAt = now + Mathf.Max(normalInterval, VpsTrafficGuard.LivePushIntervalSeconds(ActivePushIntervalSeconds));
        }

        // 只往支持 Go 实时服务的节点发，绝不把高频实时包打到 Cloudflare Workers 消耗免费额度
        private static string ResolveLiveBaseUrl()
        {
            try
            {
                string primary = CloudEndpointResolver.Primary;
                if (!string.IsNullOrEmpty(primary) && !IsWorkersDev(primary))
                {
                    return primary.TrimEnd('/');
                }
            }
            catch
            {
            }
            string def = ModConfig.DefaultRelayUrl;
            if (!string.IsNullOrEmpty(def) && !IsWorkersDev(def))
            {
                return def.TrimEnd('/');
            }
            return "";
        }

        private static bool IsWorkersDev(string url)
        {
            return !string.IsNullOrEmpty(url)
                && url.IndexOf(".workers.dev", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ResolveMatchPhase(MatchSession s)
        {
            if (s == null) return "";
            switch (s.State)
            {
                case CsMatchState.LoadingLevel: return "loading";
                case CsMatchState.Countdown: return "countdown";
                case CsMatchState.Running: return s.SelfPeakMs > 0 || s.OppPeakMs > 0 ? "finishing" : "running";
                case CsMatchState.Finished: return "finished";
                default: return "";
            }
        }

        private static bool TryBuildSpectatorPush(string steamId, out string roomCode, out JObject payload)
        {
            roomCode = "";
            payload = null;
            try
            {
                if (!PcsrLiveRaceGate.IsWatchingOthers() || !PcsrLiveRaceGate.IsPcsrRoom()) return false;
                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race == null) return false;
                bool raceIsPublic;
                if (TryReadRaceIsPublic(race, out raceIsPublic) && !raceIsPublic) return false;
                roomCode = NormalizeRoomCode(race.InviteCode);
                if (string.IsNullOrEmpty(roomCode)) return false;

                long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                payload = new JObject
                {
                    ["steamId"] = steamId,
                    ["roomCode"] = roomCode,
                    ["phase"] = "spectating",
                    ["ts"] = ts,
                    ["sig"] = SignPush(roomCode, steamId, "spectating", ts)
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static JObject BuildLeavePayload(string steamId, string roomCode)
        {
            long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return new JObject
            {
                ["steamId"] = steamId,
                ["roomCode"] = roomCode,
                ["phase"] = "leave",
                ["ts"] = ts,
                ["sig"] = SignPush(roomCode, steamId, "leave", ts)
            };
        }

        private JObject BuildMatchPayload(MatchSession s, string steamId, string roomCode, string phase, LiveTelemetrySnapshot snap)
        {
            long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long startedAtMs = 0L;
            if (s.MatchStartTime > 0f)
            {
                long elapsedMs = (long)((Time.realtimeSinceStartup - s.MatchStartTime) * 1000f);
                if (elapsedMs >= 0L && elapsedMs < 12L * 60L * 60L * 1000L)
                {
                    startedAtMs = ts - elapsedMs;
                }
            }

            string myName = "";
            try
            {
                string vanillaName = MatchCoordinator.Instance != null && MatchCoordinator.Instance.Gateway != null
                    ? MatchCoordinator.Instance.Gateway.VanillaPlayerName
                    : "";
                myName = PcsrDisplayName.Resolve(steamId, vanillaName);
            }
            catch
            {
            }

            int myElo = _profile != null ? _profile.CurrentElo : 1000;

            JObject root = new JObject
            {
                ["steamId"] = steamId,
                ["roomCode"] = roomCode,
                ["opponentSteamId"] = s.OpponentSteamId ?? "",
                ["phase"] = phase,
                ["format"] = (int)s.Format,
                ["ascent"] = s.Ascent,
                ["route"] = s.Route,
                ["playstyle"] = (int)s.Playstyle,
                ["rated"] = s.IsRatedMatch,
                ["progress"] = Math.Round(Mathf.Clamp01(snap.Progress), 3),
                ["nadir"] = s.SelfEnteredNadir,
                ["down"] = snap.Down,
                ["deaths"] = s.SelfDeaths,
                ["name"] = myName ?? "",
                ["elo"] = myElo,
                ["ts"] = ts,
                ["sig"] = SignPush(roomCode, steamId, phase, ts)
            };
            if (_profile != null) root["games"] = _profile.TotalGames;
            // 开局宝石类型: 仅在客户端已从雕像预测出来后上报, 未预测则不报
            if (s.SeedType >= 0) root["seedType"] = s.SeedType;

            if (startedAtMs > 0) root["startedAtMs"] = startedAtMs;
            if (!string.IsNullOrEmpty(snap.CurrentBiome)) root["biome"] = snap.CurrentBiome;
            if (s.SelfPeakMs > 0) root["peakMs"] = s.SelfPeakMs;
            if (snap.StaminaJson != null) root["stamina"] = snap.StaminaJson;
            if (snap.InvJson != null) root["inv"] = snap.InvJson;
            if (snap.SplitsJson != null && snap.SplitsJson.Count > 0) root["splits"] = snap.SplitsJson;
            if (s.NadirEntryMs > 0L) root["nadirEntryMs"] = s.NadirEntryMs;
            if (!ReferenceEquals(_segmentWeightsSession, s))
            {
                _segmentWeightsSession = s;
                _segmentWeightsCache = null;
            }
            if (_segmentWeightsCache == null && s.CurrentSegmentPlan != null && s.CurrentSegmentPlan.Valid)
            {
                int[] sw = PostMatchReportFactory.BuildSegmentWeights(s.CurrentSegmentPlan, s.BuildRouteSegments());
                if (sw != null && sw.Length >= 2)
                {
                    JArray wArr = new JArray();
                    for (int wi = 0; wi < sw.Length; wi++) wArr.Add(sw[wi]);
                    _segmentWeightsCache = wArr;
                }
            }
            if (_segmentWeightsCache != null) root["segmentWeights"] = _segmentWeightsCache;
            AffStatsDto affStats = s.AffStats != null ? s.AffStats.ExportSelf() : null;
            if (affStats != null)
            {
                JObject affJson = new JObject
                {
                    ["downs"] = affStats.Downs,
                    ["deaths"] = affStats.Deaths
                };
                if (affStats.Aff != null && affStats.Aff.Count > 0)
                {
                    JObject map = new JObject();
                    foreach (KeyValuePair<string, int> kv in affStats.Aff)
                    {
                        if (kv.Value > 0) map[kv.Key] = kv.Value;
                    }
                    if (map.Count > 0) affJson["aff"] = map;
                }
                root["affStats"] = affJson;
            }

            if (phase == "finished")
            {
                string winner = ResolveFinishedWinner(s, steamId);
                if (!string.IsNullOrEmpty(winner)) root["winner"] = winner;
                string endReason = ResolveFinishedEndReason(s);
                if (!string.IsNullOrEmpty(endReason)) root["endReason"] = endReason;
            }

            // 对手兜底快照: 让单方更新新客户端时网页依然完整显示 1v1 双方进度
            if (!string.IsNullOrEmpty(s.OpponentSteamId))
            {
                JObject hint = new JObject
                {
                    ["steamId"] = s.OpponentSteamId,
                    ["name"] = s.OpponentName ?? "",
                    ["elo"] = s.OpponentElo,
                    ["progress"] = Math.Round(Mathf.Clamp01(s.OpponentProgress), 3),
                    ["stamina"] = Mathf.RoundToInt(Mathf.Clamp01(s.OpponentStamina) * 100f),
                    ["health"] = Mathf.RoundToInt(Mathf.Clamp01(s.OpponentHealth) * 100f),
                    ["nadir"] = s.OppEnteredNadir,
                    ["down"] = s.OpponentDown,
                    ["deaths"] = s.OppDeaths
                };
                if (s.OppPeakMs > 0) hint["peakMs"] = s.OppPeakMs;
                JArray oppSplits = ExportSplitsArray(s, s.OpponentSteamId);
                if (oppSplits != null && oppSplits.Count > 0) hint["splits"] = oppSplits;
                if (s.OppNadirEntryMs > 0L) hint["nadirEntryMs"] = s.OppNadirEntryMs;
                root["oppHint"] = hint;
            }

            return root;
        }

        // 反射安全读取 RaceInfo 的公开性标记 (兼容不同版本 RankedPeak 契约)
        internal static bool TryReadRaceIsPublic(RaceInfo race, out bool isPublic)
        {
            isPublic = false;
            if (race == null) return false;
            try
            {
                Type t = race.GetType();
                PropertyInfo prop = t.GetProperty("IsPublic", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (prop != null && prop.PropertyType == typeof(bool))
                {
                    isPublic = (bool)prop.GetValue(race, null);
                    return true;
                }
                FieldInfo field = t.GetField("IsPublic", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    ?? t.GetField("isPublic", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field != null && field.FieldType == typeof(bool))
                {
                    isPublic = (bool)field.GetValue(race);
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        private static string ResolveFinishedWinner(MatchSession s, string mySteamId)
        {
            if (s.MatchVoided || string.Equals(s.SettledEndReason, "void", StringComparison.OrdinalIgnoreCase)) return "";
            if (!string.IsNullOrEmpty(s.SettledWinnerSteamId)) return s.SettledWinnerSteamId;
            if (s.SelfPeakMs > 0 && (s.OppPeakMs <= 0 || s.SelfPeakMs < s.OppPeakMs)) return mySteamId;
            if (s.OppPeakMs > 0 && (s.SelfPeakMs <= 0 || s.OppPeakMs < s.SelfPeakMs)) return s.OpponentSteamId ?? "";
            if (s.OppDiedReceived && s.SelfDeaths == 0) return mySteamId;
            if (s.SelfDeaths > 0 && !s.OppDiedReceived) return s.OpponentSteamId ?? "";
            return "";
        }

        private static string ResolveFinishedEndReason(MatchSession s)
        {
            if (s.MatchVoided || string.Equals(s.SettledEndReason, "void", StringComparison.OrdinalIgnoreCase)) return "void";
            if (!string.IsNullOrEmpty(s.SettledEndReason)) return s.SettledEndReason;
            if (s.SelfPeakMs > 0 || s.OppPeakMs > 0) return "summit";
            if (s.SelfDeaths > 0 || s.OppDeaths > 0 || s.OppDiedReceived) return "loser_died";
            return "";
        }

        private static string SignPush(string roomCode, string steamId, string phase, long ts)
        {
            return CloudLadderClient.ComputeSha256Hex16(roomCode + "|" + steamId + "|" + phase + "|" + ts + "|" + SharedCloudSalt);
        }

        private static string NormalizeRoomCode(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            StringBuilder sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length && sb.Length < 16; i++)
            {
                char ch = raw[i];
                if (char.IsLetterOrDigit(ch)) sb.Append(char.ToUpperInvariant(ch));
            }
            return sb.ToString();
        }

        private static string SafeSteamId()
        {
            try { return SteamIdentity.GetSteamId64() ?? ""; }
            catch { return ""; }
        }

        // ===== 本机实时体征 / 异常状态 / 物品栏 / 分段采集 =====

        private struct LiveTelemetrySnapshot
        {
            public float Progress;
            public string CurrentBiome;
            public bool Down;
            public JObject StaminaJson;
            public JObject InvJson;
            public JArray SplitsJson;
            public string EventSignature;
            public string HardEventSignature;
        }

        private static void SampleSelfAfflictionStats(MatchSession s)
        {
            if (s == null || s.AffStats == null) return;
            try
            {
                Character local = Character.localCharacter;
                if (local == null) return;
                bool passedOut = LocalCharacterReader.IsPassedOut(local);
                bool hasFullStatuses;
                Dictionary<string, float> raw = LocalCharacterReader.ReadRawStatuses(local, out hasFullStatuses);
                s.AffStats.ObserveSelf(raw, passedOut, s.SelfDeaths, hasFullStatuses);
            }
            catch
            {
            }
        }

        private static LiveTelemetrySnapshot CaptureTelemetry(MatchSession s, string mySteamId, string phase)
        {
            LiveTelemetrySnapshot snap = new LiveTelemetrySnapshot
            {
                Progress = Mathf.Clamp01(s.SelfProgress),
                CurrentBiome = "",
                Down = false
            };

            // 分段打卡 (仅包含已通过的赛段, 绝不泄露未到达路线)
            snap.SplitsJson = ExportSplitsArray(s, mySteamId);
            if (s.SelfEnteredNadir)
            {
                snap.CurrentBiome = "NADIR";
            }
            else
            {
                // 优先取玩家当前所在段: 跨段瞬间就能切到新群系标签
                string sceneBiome = ResolveSceneCurrentBiome(s);
                if (!string.IsNullOrEmpty(sceneBiome))
                {
                    snap.CurrentBiome = sceneBiome;
                }
                else if (snap.SplitsJson != null && snap.SplitsJson.Count > 0)
                {
                    // 回退: 最近一个已通过的群系, 严守盲打不剧透后续原则
                    snap.CurrentBiome = ResolveCurrentReachedBiome(s, snap.SplitsJson);
                }
                else if (s.Format != PcsrRuleFormat.BiomeSprint)
                {
                    // 全山局开局起跑必然在海岸 SHORE (无剧透风险)
                    snap.CurrentBiome = "SHORE";
                }
            }

            Character local = null;
            try { local = Character.localCharacter; } catch { }

            string staminaSig = "";
            string invSig = "";

            if (local != null)
            {
                snap.Down = LocalCharacterReader.IsDownOrDead(local);
                snap.StaminaJson = LocalCharacterReader.ReadStamina(local, out staminaSig);
                snap.InvJson = LocalCharacterReader.ReadInventory(local, out invSig);
            }
            else if (s.Gateway != null && s.Gateway.Self != null)
            {
                RaceParticipant selfP = s.Gateway.Self;
                snap.Down = selfP.Down;
                int mainPct = Mathf.RoundToInt(Mathf.Clamp01(selfP.Stamina ?? 1f) * 100f);
                int healthPct = Mathf.RoundToInt(Mathf.Clamp01(selfP.Health ?? 1f) * 100f);
                JObject st = new JObject { ["s"] = mainPct };
                if (healthPct < 100)
                {
                    st["st"] = new JObject { ["inj"] = Mathf.Clamp(100 - healthPct, 0, 100) };
                }
                snap.StaminaJson = st;
            }

            int splitCount = snap.SplitsJson != null ? snap.SplitsJson.Count : 0;
            snap.HardEventSignature = phase + "|" + snap.Down + "|" + s.SelfDeaths + "|" + s.SelfPeakMs + "|" + s.OppPeakMs
                + "|" + splitCount + "|" + snap.CurrentBiome + "|" + invSig + "|st" + s.SeedType;
            snap.EventSignature = snap.HardEventSignature + "|" + staminaSig;
            return snap;
        }

        private static string ResolveCurrentReachedBiome(MatchSession s, JArray splits)
        {
            try
            {
                // 从最后一条已打卡分段取群系作为已到达标识，避免暴露尚未到达的下一段群系
                JObject last = splits[splits.Count - 1] as JObject;
                string lastKey = last != null && last["k"] != null ? last["k"].ToString() : "";
                return lastKey ?? "";
            }
            catch
            {
                return "";
            }
        }

        // 当前场景所在段, 仅上报玩家已经身处其中的群系, 不剧透后续未到达段
        // 权威来源是 MapHandler.currentSegment: 点亮篝火时单调递增, 不受下山高度回落影响,
        // 也不受直线代价轴边界与锚点链口径差异影响。绝不拿最高攀爬进度去越过段边界数组猜段
        // 注意: 城塞与雾沼共用 BiomeType.Swamp, 熔炉与火山共用 BiomeType.Volcano,
        // 同样不能拿 map.segments[cur].biome 去匹配 progressPoints 猜分支
        private static string ResolveSceneCurrentBiome(MatchSession s)
        {
            try
            {
                if (s == null) return "";
                if (s.State != CsMatchState.Running && s.State != CsMatchState.Finished) return "";

                string slotKey = ResolveBiomeFromCurrentSegmentSlot(s);
                if (!string.IsNullOrEmpty(slotKey)) return slotKey;

                // 兜底: maxProgressPointReached 指向的进度点 title 本身就是真实段名 (THE CITADEL / THE KILN)
                MountainProgressHandler handler = MountainProgressHandler.Instance;
                if (handler != null && handler.progressPoints != null && handler.progressPoints.Length > 0)
                {
                    int reached = handler.maxProgressPointReached;
                    if (reached >= 0 && reached < handler.progressPoints.Length)
                    {
                        MountainProgressHandler.ProgressPoint p = handler.progressPoints[reached];
                        string key = p != null ? SplitCapturePatch.ResolveCaptureKey(p.title) : "";
                        if (!string.IsNullOrEmpty(key)) return key;
                    }
                }
                return "";
            }
            catch
            {
                return "";
            }
        }

        private static string ResolveBiomeFromCurrentSegmentSlot(MatchSession s)
        {
            try
            {
                MapHandler map = MapHandler.Instance;
                if (map == null || map.inNadir) return "";
                int cur = (int)map.GetCurrentSegment();
                if (cur < 0 || cur == (int)Segment.Void) return "";
                return ResolveSegmentKeyForMapSlot(s.BuildRouteSegments(), cur);
            }
            catch
            {
                return "";
            }
        }

        // currentSegment 槽位: 0=海岸 1=雨林/森蕈 2=雪山/方山 3=火山/雾沼 4=熔炉/城塞 5=顶峰(并入第5段)
        // 全山段模型的非天底段顺序与上述槽位一一对应; 单群系段模型仅 1 段, 玩家在完赛/进天底前始终身处该段
        internal static string ResolveSegmentKeyForMapSlot(List<BiomeSegment> segs, int mapSegmentSlot)
        {
            if (segs == null || segs.Count == 0 || mapSegmentSlot < 0) return "";
            List<string> keys = new List<string>(segs.Count);
            for (int i = 0; i < segs.Count; i++)
            {
                string key = SplitCapturePatch.ResolveCaptureKey(segs[i].Key);
                if (string.IsNullOrEmpty(key) || string.Equals(key, "NADIR", StringComparison.Ordinal)) continue;
                keys.Add(key);
            }
            if (keys.Count == 0) return "";
            if (keys.Count == 1) return keys[0];

            int slot = mapSegmentSlot >= 4 ? 4 : mapSegmentSlot;
            if (slot >= keys.Count) slot = keys.Count - 1;
            string chosen = keys[slot];
            if (string.Equals(chosen, "PEAK", StringComparison.Ordinal) && slot > 0) chosen = keys[slot - 1];
            return chosen;
        }

        private static JArray ExportSplitsArray(MatchSession s, string steamId)
        {
            try
            {
                if (s == null || s.Splits == null || string.IsNullOrEmpty(steamId)) return null;
                List<SplitEntry> entries = s.Splits.Export(steamId);
                if (entries == null || entries.Count == 0) return null;
                JArray arr = new JArray();
                for (int i = 0; i < entries.Count; i++)
                {
                    SplitEntry e = entries[i];
                    if (string.IsNullOrEmpty(e.Key) || e.ElapsedMs <= 0) continue;
                    JObject row = new JObject
                    {
                        ["k"] = e.Key,
                        ["ms"] = e.ElapsedMs
                    };
                    if (e.Estimated) row["est"] = true;
                    if (!e.FromCampfire || e.Source == SplitSource.Completion) row["nc"] = true;
                    if (string.Equals(e.Key, "NADIR", StringComparison.Ordinal))
                    {
                        long entryMs = string.Equals(steamId, s.Gateway != null ? s.Gateway.MySteamId : "", StringComparison.Ordinal)
                            ? s.NadirEntryMs : s.OppNadirEntryMs;
                        if (entryMs > 0) row["ne"] = entryMs;
                    }
                    arr.Add(row);
                }
                return arr;
            }
            catch
            {
                return null;
            }
        }

        // ===== 缓存反射读取 PEAK 原版角色体征与背包 (版本变更安全降级) =====
        private static class LocalCharacterReader
        {
            private const BindingFlags InstFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            private const BindingFlags StaticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;

            // 分项探测标记: 避免加载前某一帧对象为空时永久锁死整个进程
            private static bool _dataProbed;
            private static bool _affProbed;
            private static bool _itemsProbed;
            private static bool _charPlayerProbed;
            private static bool _playerProbed;
            private static bool _localPlayerStaticProbed;

            // CharacterData 字段
            private static MemberInfo _mCurrentStamina;
            private static MemberInfo _mExtraStamina;
            private static MemberInfo _mPetrifyAmount;
            private static MemberInfo _mPassedOut;
            private static MemberInfo _mDead;

            // Character.refs -> afflictions / items
            private static MemberInfo _mAfflictions;
            private static MemberInfo _mCurrentStatuses;
            private static Type _statusEnumType;
            private static string[] _statusEnumNames;

            // Character.player / Player.localPlayer -> itemSlots / backpackSlot / tempFullSlot
            private static MemberInfo _mPlayer;
            private static MemberInfo _mLocalPlayerStatic;
            private static MemberInfo _mItemSlots;
            private static MemberInfo _mBackpackSlot;
            private static MemberInfo _mTempFullSlot;
            private static MemberInfo _mSelectedSlot;

            private static bool IsUnityNull(object obj)
            {
                if (obj == null) return true;
                UnityEngine.Object uo = obj as UnityEngine.Object;
                if (obj is UnityEngine.Object) return uo == null;
                return false;
            }

            private static MemberInfo FindMember(Type type, string name, BindingFlags flags = InstFlags)
            {
                for (Type t = type; t != null; t = t.BaseType)
                {
                    FieldInfo f = t.GetField(name, flags);
                    if (f != null) return f;
                    PropertyInfo p = t.GetProperty(name, flags);
                    if (p != null && p.GetIndexParameters().Length == 0) return p;
                }
                return null;
            }

            // 反射查找结果缓存: 槽位/物品类型在运行期高度稳定, 沿继承链反复扫描是纯浪费
            private static readonly Dictionary<Type, Dictionary<string, MemberInfo>> _memberCache =
                new Dictionary<Type, Dictionary<string, MemberInfo>>();
            private static readonly Dictionary<Type, MethodInfo> _isEmptyCache =
                new Dictionary<Type, MethodInfo>();

            private static MemberInfo FindMemberCached(Type type, string name, BindingFlags flags = InstFlags)
            {
                if (type == null) return null;
                Dictionary<string, MemberInfo> map;
                if (!_memberCache.TryGetValue(type, out map))
                {
                    map = new Dictionary<string, MemberInfo>(StringComparer.Ordinal);
                    _memberCache[type] = map;
                }
                string key = (flags == StaticFlags ? "s:" : "i:") + name;
                MemberInfo cached;
                if (map.TryGetValue(key, out cached)) return cached;
                MemberInfo found = FindMember(type, name, flags);
                map[key] = found;
                return found;
            }

            private static object ReadMember(object target, MemberInfo member)
            {
                if (member == null) return null;
                FieldInfo f = member as FieldInfo;
                if (f != null) return f.GetValue(target);
                PropertyInfo p = member as PropertyInfo;
                if (p != null) return p.GetValue(target, null);
                return null;
            }

            private static object ReadMemberByName(object target, string name)
            {
                if (IsUnityNull(target)) return null;
                MemberInfo m = FindMemberCached(target.GetType(), name);
                return ReadMember(target, m);
            }

            private static bool TryInvokeIsEmpty(object slotObj, out bool isEmpty)
            {
                isEmpty = false;
                if (slotObj == null) return false;
                try
                {
                    Type t0 = slotObj.GetType();
                    MethodInfo mi;
                    if (!_isEmptyCache.TryGetValue(t0, out mi))
                    {
                        mi = null;
                        for (Type t = t0; t != null; t = t.BaseType)
                        {
                            MethodInfo cand = t.GetMethod("IsEmpty", InstFlags, null, Type.EmptyTypes, null);
                            if (cand != null && cand.ReturnType == typeof(bool))
                            {
                                mi = cand;
                                break;
                            }
                        }
                        _isEmptyCache[t0] = mi;
                    }
                    if (mi == null) return false;
                    isEmpty = Convert.ToBoolean(mi.Invoke(slotObj, null));
                    return true;
                }
                catch
                {
                }
                return false;
            }

            private static object ResolvePlayerObject(Character c)
            {
                try
                {
                    if (c != null)
                    {
                        if (!_charPlayerProbed)
                        {
                            _charPlayerProbed = true;
                            _mPlayer = FindMember(c.GetType(), "player");
                        }
                        object pl = ReadMember(c, _mPlayer);
                        if (!IsUnityNull(pl)) return pl;
                    }

                    if (!_localPlayerStaticProbed)
                    {
                        _localPlayerStaticProbed = true;
                        _mLocalPlayerStatic = FindMember(typeof(Player), "localPlayer", StaticFlags);
                    }
                    object localPl = ReadMember(null, _mLocalPlayerStatic);
                    if (!IsUnityNull(localPl)) return localPl;
                }
                catch
                {
                }
                return null;
            }

            private static void EnsureProbed(Character c)
            {
                if (c == null) return;
                try
                {
                    if (!_dataProbed && c.data != null)
                    {
                        _dataProbed = true;
                        Type dt = c.data.GetType();
                        _mCurrentStamina = FindMember(dt, "currentStamina");
                        _mExtraStamina = FindMember(dt, "extraStamina");
                        _mPetrifyAmount = FindMember(dt, "petrifyAmount");
                        _mPassedOut = FindMember(dt, "passedOut");
                        _mDead = FindMember(dt, "dead");
                    }
                    if (c.refs != null)
                    {
                        if (!_affProbed)
                        {
                            if (_mAfflictions == null)
                            {
                                _mAfflictions = FindMember(c.refs.GetType(), "afflictions");
                            }
                            object aff = ReadMember(c.refs, _mAfflictions);
                            if (!IsUnityNull(aff))
                            {
                                _affProbed = true;
                                Type at = aff.GetType();
                                _mCurrentStatuses = FindMember(at, "currentStatuses");
                                _statusEnumType = at.GetNestedType("STATUSTYPE", BindingFlags.Public | BindingFlags.NonPublic);
                                if (_statusEnumType != null && _statusEnumType.IsEnum)
                                {
                                    _statusEnumNames = Enum.GetNames(_statusEnumType);
                                }
                            }
                        }
                        if (!_itemsProbed && c.refs.items != null)
                        {
                            _itemsProbed = true;
                            _mSelectedSlot = FindMember(c.refs.items.GetType(), "currentSelectedSlot");
                        }
                    }

                    if (!_playerProbed)
                    {
                        object pl = ResolvePlayerObject(c);
                        if (!IsUnityNull(pl))
                        {
                            _playerProbed = true;
                            Type pt = pl.GetType();
                            _mItemSlots = FindMember(pt, "itemSlots");
                            _mBackpackSlot = FindMember(pt, "backpackSlot");
                            _mTempFullSlot = FindMember(pt, "tempFullSlot");
                            if (_mItemSlots == null && DiagOnce.First("live.inv.probe_missing"))
                            {
                                PcsrLog.LogWarning("[PeakCSR] 实时物品栏探测未找到 itemSlots (Player=" + pt.FullName + ")。");
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            public static bool IsDownOrDead(Character c)
            {
                try
                {
                    EnsureProbed(c);
                    if (c == null || c.data == null) return false;
                    if (_mDead != null && Convert.ToBoolean(ReadMember(c.data, _mDead))) return true;
                    if (_mPassedOut != null && Convert.ToBoolean(ReadMember(c.data, _mPassedOut))) return true;
                }
                catch
                {
                }
                return false;
            }

            public static bool IsPassedOut(Character c)
            {
                try
                {
                    EnsureProbed(c);
                    if (c == null || c.data == null) return false;
                    if (_mDead != null && Convert.ToBoolean(ReadMember(c.data, _mDead))) return false;
                    return _mPassedOut != null && Convert.ToBoolean(ReadMember(c.data, _mPassedOut));
                }
                catch
                {
                    return false;
                }
            }

            private static bool TryReadPetrifyPercent(Character c, out int petPct)
            {
                petPct = 0;
                try
                {
                    if (c == null || c.data == null || _mPetrifyAmount == null) return false;
                    object raw = ReadMember(c.data, _mPetrifyAmount);
                    if (raw == null) return false;
                    petPct = Mathf.Clamp(Convert.ToInt32(raw), 0, 100);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            public static Dictionary<string, float> ReadRawStatuses(Character c, out bool hasFullStatuses)
            {
                hasFullStatuses = false;
                try
                {
                    EnsureProbed(c);
                    if (c == null) return null;
                    float[] statuses = null;
                    if (c.refs != null && _mAfflictions != null && _mCurrentStatuses != null)
                    {
                        object aff = ReadMember(c.refs, _mAfflictions);
                        statuses = !IsUnityNull(aff) ? ReadMember(aff, _mCurrentStatuses) as float[] : null;
                    }
                    hasFullStatuses = statuses != null && statuses.Length > 0;
                    int petPct;
                    bool hasPet = TryReadPetrifyPercent(c, out petPct);
                    if (!hasFullStatuses && !hasPet) return null;

                    Dictionary<string, float> res = new Dictionary<string, float>(StringComparer.Ordinal);
                    if (hasFullStatuses)
                    {
                        for (int i = 0; i < statuses.Length; i++)
                        {
                            float v = Mathf.Clamp01(statuses[i]);
                            if (v <= 0f) continue;
                            string key = MapStatusKey(i);
                            if (string.IsNullOrEmpty(key)) continue;
                            float prev;
                            res.TryGetValue(key, out prev);
                            res[key] = Mathf.Clamp01(prev + v);
                        }
                    }
                    if (hasPet)
                    {
                        if (petPct > 0)
                        {
                            float pet01 = petPct / 100f;
                            float prevPet;
                            res.TryGetValue("pet", out prevPet);
                            res["pet"] = Mathf.Clamp01(Mathf.Max(prevPet, pet01));
                        }
                        else if (!hasFullStatuses)
                        {
                            // 常规状态数组暂不可用但已确认石化为 0: 显式写入 0 以重置旧石化基准,
                            // 搭配 allowClearMissing=false 避免误清其他持续中的异常
                            res["pet"] = 0f;
                        }
                    }
                    return res;
                }
                catch
                {
                    hasFullStatuses = false;
                    return null;
                }
            }

            public static JObject ReadStamina(Character c, out string sig)
            {
                sig = "";
                try
                {
                    EnsureProbed(c);
                    if (c == null || c.data == null) return null;

                    int mainPct = 100;
                    int extraPct = 0;
                    if (_mCurrentStamina != null)
                    {
                        mainPct = Mathf.RoundToInt(Mathf.Clamp01(Convert.ToSingle(ReadMember(c.data, _mCurrentStamina))) * 100f);
                    }
                    if (_mExtraStamina != null)
                    {
                        extraPct = Mathf.RoundToInt(Mathf.Clamp(Convert.ToSingle(ReadMember(c.data, _mExtraStamina)), 0f, 1f) * 100f);
                    }

                    JObject affObj = null;
                    StringBuilder sigBuilder = new StringBuilder(32);
                    // 体力每 5% 量化进事件指纹，避免微小抖动导致高频重推
                    sigBuilder.Append(mainPct / 5).Append(':').Append(extraPct / 5);

                    bool petInSig = false;
                    int prevPet = 0;
                    if (c.refs != null && _mAfflictions != null && _mCurrentStatuses != null)
                    {
                        object aff = ReadMember(c.refs, _mAfflictions);
                        float[] statuses = !IsUnityNull(aff) ? ReadMember(aff, _mCurrentStatuses) as float[] : null;
                        if (statuses != null && statuses.Length > 0)
                        {
                            for (int i = 0; i < statuses.Length; i++)
                            {
                                int pct = Mathf.RoundToInt(Mathf.Clamp01(statuses[i]) * 100f);
                                if (pct <= 0) continue;
                                string shortKey = MapStatusKey(i);
                                if (string.IsNullOrEmpty(shortKey)) continue;
                                if (affObj == null) affObj = new JObject();
                                int prev = affObj[shortKey] != null ? affObj[shortKey].Value<int>() : 0;
                                int merged = Mathf.Clamp(prev + pct, 0, 100);
                                affObj[shortKey] = merged;
                                sigBuilder.Append(',').Append(shortKey).Append('=').Append(pct / 5);
                                if (shortKey == "pet")
                                {
                                    petInSig = true;
                                    prevPet = merged;
                                }
                            }
                        }
                    }

                    // PEAK 3.20 中石化不写入 currentStatuses[13]，而是独立存储在 CharacterData.petrifyAmount (0..100)
                    int petPct;
                    if (TryReadPetrifyPercent(c, out petPct) && petPct > 0)
                    {
                        if (affObj == null) affObj = new JObject();
                        int finalPet = Mathf.Clamp(Mathf.Max(prevPet, petPct), 0, 100);
                        affObj["pet"] = finalPet;
                        if (!petInSig || finalPet > prevPet)
                        {
                            sigBuilder.Append(",pet=").Append(finalPet / 5);
                        }
                    }

                    JObject res = new JObject { ["s"] = mainPct };
                    if (extraPct > 0) res["ex"] = extraPct;
                    if (affObj != null && affObj.Count > 0) res["st"] = affObj;
                    if (c.data != null && IsInvincibleData(c.data))
                    {
                        res["inv"] = true;
                        sigBuilder.Append("|inv1");
                    }
                    sig = sigBuilder.ToString();
                    return res;
                }
                catch
                {
                    return null;
                }
            }

            private static string MapStatusKey(int index)
            {
                string rawName = null;
                if (_statusEnumType != null && _statusEnumType.IsEnum)
                {
                    try { rawName = Enum.GetName(_statusEnumType, index); }
                    catch { }
                }
                if (string.IsNullOrEmpty(rawName) && _statusEnumNames != null && index >= 0 && index < _statusEnumNames.Length)
                {
                    rawName = _statusEnumNames[index];
                }
                if (!string.IsNullOrEmpty(rawName))
                {
                    string name = rawName.ToLowerInvariant();
                    if (name.Contains("injur")) return "inj";
                    if (name.Contains("hung")) return "hun";
                    if (name.Contains("cold") || name.Contains("freez")) return "cld";
                    if (name.Contains("pois")) return "poi";
                    if (name.Contains("crab")) return "crab";
                    if (name.Contains("curs")) return "cur";
                    if (name.Contains("drows") || name.Contains("sleep")) return "drw";
                    if (name.Contains("weight")) return "wt";
                    if (name.Contains("hot") || name.Contains("burn") || name.Contains("heat")) return "hot";
                    if (name.Contains("thorn")) return "thn";
                    if (name.Contains("spore")) return "spr";
                    if (name.Contains("web")) return "web";
                    if (name.Contains("arrow")) return "arr";
                    if (name.Contains("petrif")) return "pet";
                    if (name.Contains("flytrap")) return "fly";
                }
                // 兜底索引映射 (严格对齐 CharacterAfflictions.STATUSTYPE 0..14)
                switch (index)
                {
                    case 0: return "inj";
                    case 1: return "hun";
                    case 2: return "cld";
                    case 3: return "poi";
                    case 4: return "crab";
                    case 5: return "cur";
                    case 6: return "drw";
                    case 7: return "wt";
                    case 8: return "hot";
                    case 9: return "thn";
                    case 10: return "spr";
                    case 11: return "web";
                    case 12: return "arr";
                    case 13: return "pet";
                    case 14: return "fly";
                    default: return "";
                }
            }

            public static JObject ReadInventory(Character c, out string sig)
            {
                sig = "";
                try
                {
                    EnsureProbed(c);
                    if (c == null) return null;

                    int selected = ReadSelectedSlotIndex(c);
                    StringBuilder sigBuilder = new StringBuilder(64);
                    sigBuilder.Append(selected);

                    JArray slotsArr = new JArray();
                    JArray bagArr = null;
                    JObject heldJson = null;
                    bool hasBag = false;

                    object playerObj = ResolvePlayerObject(c);
                    if (!IsUnityNull(playerObj))
                    {
                        if (_mItemSlots != null)
                        {
                            Array slots = ReadMember(playerObj, _mItemSlots) as Array;
                            if (slots != null)
                            {
                                int n = Math.Min(slots.Length, 4);
                                for (int i = 0; i < n; i++)
                                {
                                    JObject itemJson = ReadSlotObject(slots.GetValue(i), sigBuilder);
                                    slotsArr.Add(itemJson != null ? (JToken)itemJson : JValue.CreateNull());
                                }
                            }
                        }

                        if (_mTempFullSlot != null)
                        {
                            object tempSlot = ReadMember(playerObj, _mTempFullSlot);
                            if (tempSlot != null)
                            {
                                sigBuilder.Append("|H");
                                heldJson = ReadSlotObject(tempSlot, sigBuilder);
                            }
                        }

                        if (_mBackpackSlot != null)
                        {
                            object bpSlot = ReadMember(playerObj, _mBackpackSlot);
                            if (bpSlot != null)
                            {
                                hasBag = ReadBackpackSlots(bpSlot, out bagArr, sigBuilder);
                            }
                        }
                    }

                    // 兜底: 若未从 tempFullSlot 读到，但当前手持的 currentItem 不在 0..2 主槽中 (如临时抱着第 4 件物品)
                    if (heldJson == null && c.data != null && c.data.currentItem != null)
                    {
                        bool inMainSlot = selected >= 0 && selected < slotsArr.Count
                            && slotsArr[selected] != null && slotsArr[selected].Type == JTokenType.Object;
                        if (!inMainSlot)
                        {
                            sigBuilder.Append("|HC");
                            heldJson = ReadItemInstance(c.data.currentItem, sigBuilder);
                        }
                    }

                    // 若当前正举着槽外手持物，取消主槽高亮避免出现两个选中框
                    if (heldJson != null && (selected < 0 || selected >= slotsArr.Count))
                    {
                        selected = -1;
                    }

                    JObject res = new JObject
                    {
                        ["sel"] = selected,
                        ["slots"] = slotsArr
                    };
                    if (heldJson != null) res["held"] = heldJson;
                    if (hasBag)
                    {
                        res["hasBag"] = true;
                        if (bagArr != null && bagArr.Count > 0) res["bag"] = bagArr;
                    }
                    sig = sigBuilder.ToString();
                    return res;
                }
                catch
                {
                    return null;
                }
            }

            private static int ReadSelectedSlotIndex(Character c)
            {
                try
                {
                    if (c.refs == null || c.refs.items == null || _mSelectedSlot == null) return -1;
                    object opt = ReadMember(c.refs.items, _mSelectedSlot);
                    if (opt == null) return -1;
                    Type ot = opt.GetType();
                    MemberInfo isSomeMem = FindMemberCached(ot, "IsSome");
                    if (isSomeMem != null && !Convert.ToBoolean(ReadMember(opt, isSomeMem))) return -1;
                    MemberInfo valMem = FindMemberCached(ot, "Value");
                    if (valMem != null) return Convert.ToInt32(ReadMember(opt, valMem));
                }
                catch
                {
                }
                return -1;
            }

            private static JObject ReadSlotObject(object slotObj, StringBuilder sig)
            {
                if (slotObj == null) { sig.Append("|_"); return null; }
                try
                {
                    bool empty;
                    if (TryInvokeIsEmpty(slotObj, out empty) && empty)
                    {
                        sig.Append("|_");
                        return null;
                    }

                    // 优先沿继承链读 prefab (Item) 与 data (ItemInstanceData)
                    object prefabObj = ReadMemberByName(slotObj, "prefab");
                    if (IsUnityNull(prefabObj))
                    {
                        sig.Append("|_");
                        return null;
                    }

                    Item item = prefabObj as Item;
                    string key = ExtractItemKey(prefabObj);
                    if (string.IsNullOrEmpty(key)) { sig.Append("|_"); return null; }

                    int itemId = ExtractItemId(prefabObj);
                    object instData = ReadMemberByName(slotObj, "data") ?? (item != null ? item.data : null);
                    int uses = ExtractItemUses(instData);
                    int usePct = ExtractItemUsePercent(instData);
                    int cook = ExtractItemCookAmount(instData);

                    sig.Append('|').Append(key).Append(':').Append(uses);
                    if (usePct >= 0) sig.Append('@').Append(usePct);
                    if (cook > 0) sig.Append('~').Append(cook);
                    JObject obj = new JObject { ["k"] = key };
                    if (itemId >= 0) obj["id"] = itemId;
                    if (uses > 0) obj["u"] = uses;
                    if (usePct >= 0) obj["p"] = usePct;
                    if (cook > 0) obj["c"] = cook;
                    return obj;
                }
                catch
                {
                    sig.Append("|_");
                    return null;
                }
            }

            private static bool ReadBackpackSlots(object bpSlot, out JArray bagArr, StringBuilder sig)
            {
                bagArr = null;
                try
                {
                    // 检查是否背着背包: 优先采信权威状态 (hasBackpack / IsEmpty()), 仅在两者均不可用时才回退检查 prefab
                    bool hasBag = false;
                    object rawHas = ReadMemberByName(bpSlot, "hasBackpack");
                    if (rawHas != null)
                    {
                        hasBag = Convert.ToBoolean(rawHas);
                    }
                    else
                    {
                        bool empty;
                        if (TryInvokeIsEmpty(bpSlot, out empty))
                        {
                            hasBag = !empty;
                        }
                        else
                        {
                            object prefabObj = ReadMemberByName(bpSlot, "prefab");
                            hasBag = !IsUnityNull(prefabObj);
                        }
                    }
                    if (!hasBag) return false;

                    sig.Append("|B");
                    object instData = ReadMemberByName(bpSlot, "data");
                    object bpData = ExtractBackpackData(instData);
                    if (bpData == null) return true;

                    Array innerSlots = ReadMemberByName(bpData, "itemSlots") as Array;
                    if (innerSlots == null) return true;

                    bagArr = new JArray();
                    int n = Math.Min(innerSlots.Length, 6);
                    for (int i = 0; i < n; i++)
                    {
                        JObject itemJson = ReadSlotObject(innerSlots.GetValue(i), sig);
                        bagArr.Add(itemJson != null ? (JToken)itemJson : JValue.CreateNull());
                    }
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            private static object ExtractBackpackData(object instData)
            {
                if (instData == null) return null;
                try
                {
                    IDictionary dict = ReadMemberByName(instData, "data") as IDictionary;
                    if (dict == null) return null;
                    foreach (DictionaryEntry kv in dict)
                    {
                        if (kv.Value == null) continue;
                        Type vt = kv.Value.GetType();
                        if (vt.Name.IndexOf("Backpack", StringComparison.OrdinalIgnoreCase) >= 0
                            || FindMemberCached(vt, "itemSlots") != null)
                        {
                            return kv.Value;
                        }
                    }
                }
                catch
                {
                }
                return null;
            }

            private static bool IsInvincibleData(CharacterData data)
            {
                try
                {
                    MemberInfo m = FindMemberCached(data.GetType(), "isInvincible", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    object v = ReadMember(data, m);
                    return v is bool && (bool)v;
                }
                catch { return false; }
            }

            private static JObject ReadItemInstance(Item item, StringBuilder sig)
            {
                if (item == null) return null;
                string key = ExtractItemKey(item);
                if (string.IsNullOrEmpty(key)) return null;
                int id = ExtractItemId(item);
                int uses = ExtractItemUses(item.data);
                int usePct = ExtractItemUsePercent(item.data);
                int cook = ExtractItemCookAmount(item.data);
                sig.Append('|').Append(key).Append(':').Append(uses);
                if (usePct >= 0) sig.Append('@').Append(usePct);
                if (cook > 0) sig.Append('~').Append(cook);
                JObject obj = new JObject { ["k"] = key };
                if (id >= 0) obj["id"] = id;
                if (uses > 0) obj["u"] = uses;
                if (usePct >= 0) obj["p"] = usePct;
                if (cook > 0) obj["c"] = cook;
                return obj;
            }

            private static string ExtractItemKey(object itemObj)
            {
                try
                {
                    Component comp = itemObj as Component;
                    string raw = comp != null && comp.gameObject != null ? comp.gameObject.name : "";
                    if (string.IsNullOrEmpty(raw))
                    {
                        UnityEngine.Object uo = itemObj as UnityEngine.Object;
                        if (uo != null) raw = uo.name;
                    }
                    if (string.IsNullOrEmpty(raw)) return "";
                    int cloneIdx = raw.IndexOf("(Clone)", StringComparison.OrdinalIgnoreCase);
                    if (cloneIdx >= 0) raw = raw.Substring(0, cloneIdx);
                    return raw.Trim();
                }
                catch
                {
                    return "";
                }
            }

            private static int ExtractItemId(object itemObj)
            {
                try
                {
                    object raw = ReadMemberByName(itemObj, "itemID");
                    if (raw != null) return Convert.ToInt32(raw);
                }
                catch
                {
                }
                return -1;
            }

            private static int ExtractItemUses(object instData)
            {
                try
                {
                    ItemInstanceData data = instData as ItemInstanceData;
                    if (data == null || data.data == null) return 0;
                    DataEntryValue raw;
                    if (data.data.TryGetValue(DataEntryKey.ItemUses, out raw))
                    {
                        OptionableIntItemData uses = raw as OptionableIntItemData;
                        if (uses != null && uses.HasData && uses.Value > 0) return uses.Value;
                    }
                }
                catch
                {
                }
                return 0;
            }

            // 与游戏内道具栏进度条同源: UseRemainingPercentage (0..1) 转为 0..100 整数百分比
            private static int ExtractItemUsePercent(object instData)
            {
                try
                {
                    ItemInstanceData data = instData as ItemInstanceData;
                    if (data == null || data.data == null) return -1;
                    DataEntryValue raw;
                    if (data.data.TryGetValue(DataEntryKey.UseRemainingPercentage, out raw))
                    {
                        FloatItemData pct = raw as FloatItemData;
                        if (pct != null) return Mathf.Clamp(Mathf.RoundToInt(pct.Value * 100f), 0, 100);
                    }
                }
                catch
                {
                }
                return -1;
            }

            private static int ExtractItemCookAmount(object instData)
            {
                try
                {
                    ItemInstanceData data = instData as ItemInstanceData;
                    if (data == null) return 0;
                    IntItemData val;
                    if (data.TryGetDataEntry<IntItemData>(DataEntryKey.CookedAmount, out val) && val != null)
                        return Mathf.Clamp(val.Value, 0, 12);
                }
                catch { }
                return 0;
            }
        }
    }
}
