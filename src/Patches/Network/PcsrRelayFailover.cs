using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 中继线路健康度与备用直连中转域名故障切换骨架:
    // 1) 记录对局通道 HTTP 存活证据 (FetchRoutine / PostRoutine 收到 2xx 的时刻)
    //    与服务端快照里对手的最后活跃时间 lastSeenAt, 区分"仅 WS 抖动但 HTTP 仍通"与"真断网"。
    // 2) 预留独立备用中转域名列表 (不走 Cloudflare Worker)。填入域名后, 主线路对局 WS 连续失败时
    //    自动把对局 HTTP/WS (/rp/*) 与全服聊天 WS (/api/chat/ws) 切到备用中转, 切后保持粘性不来回跳线。
    //
    // 备用域名部署要求: 与主站 pcsr.dbjd.cafenya.top 的 Caddy 配置一致 (反代 /rp/*, /api/chat/*, /api/live/* 到 8788)。
    public static class PcsrRelayFailover
    {
        // ==================== 配置入口: 填入备用域名即可启用 ====================
        // 只在这里填一行 URL (例如 "https://pcsr-bak.example.com", 末尾不带斜杠) 即可生效。
        private static readonly string[] BackupRelayUrls = new string[]
        {
            // "https://你的备用域名",
        };

        public const float HttpAliveWindowSeconds = 20f;
        public const float OpponentHttpAliveWindowSeconds = 25f;

        // 对局 WS 从未连上时认为持续中断的计时 (连上后清零, 断开后累加)
        private static float _wsOutageAccumSeconds;
        private static float _lastTickAt = -1f;
        private const float WsOutageBeforeSwitchSeconds = 12f;
        private const float BackupOutageBeforeNextSeconds = 25f;

        private static int _activeBackupIndex = -1; // -1 = 主线路
        private static bool _everConnectedLiveInRoom;

        public static float LastHttpSuccessAt = -999f;
        private static readonly Dictionary<string, long> LastSeenUnixMsBySid =
            new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        public static bool HasBackups { get { return GetBackupCount() > 0; } }
        public static bool IsOnBackup { get { return _activeBackupIndex >= 0 && _activeBackupIndex < GetBackupCount(); } }
        public static int ActiveBackupIndex { get { return _activeBackupIndex; } }

        private static int GetBackupCount()
        {
            if (BackupRelayUrls == null) return 0;
            int n = 0;
            for (int i = 0; i < BackupRelayUrls.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(BackupRelayUrls[i])) break;
                n++;
            }
            return n;
        }

        private static string CleanBase(string url)
        {
            return string.IsNullOrWhiteSpace(url) ? "" : url.Trim().TrimEnd('/');
        }

        // 当前对局实时通道 (/rp 与对局 WS) 应使用的基础地址
        public static string ActiveRelayBase
        {
            get
            {
                if (IsOnBackup) return CleanBase(BackupRelayUrls[_activeBackupIndex]);
                return CleanBase(ModConfig.DefaultRankedRelayUrl);
            }
        }

        // 全服大厅聊天 WS 应使用的基础地址
        public static string ActiveChatBaseUrl(string defaultPrimary)
        {
            if (IsOnBackup) return CleanBase(BackupRelayUrls[_activeBackupIndex]);
            return CleanBase(defaultPrimary);
        }

        public static void NoteChannelHttpSuccess()
        {
            LastHttpSuccessAt = Time.realtimeSinceStartup;
        }

        // 检查快照中的对手 lastSeenAt 是否新鲜 (服务端新二进制下发 lastSeenAt; 老服务端未下发则返回 false 走原逻辑)
        public static bool IsOpponentHttpActive(string opponentSteamId)
        {
            if (string.IsNullOrEmpty(opponentSteamId)) return false;
            long lastMs;
            if (!LastSeenUnixMsBySid.TryGetValue(opponentSteamId, out lastMs) || lastMs <= 0L) return false;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long diffMs = nowMs - lastMs;
            return diffMs <= (long)(OpponentHttpAliveWindowSeconds * 1000f) && diffMs >= -30000L;
        }

        public static bool IsLocalHttpFresh()
        {
            if (LastHttpSuccessAt <= 0f) return false;
            return Time.realtimeSinceStartup - LastHttpSuccessAt <= HttpAliveWindowSeconds;
        }

        internal static void NoteSnapshotJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            try
            {
                Newtonsoft.Json.Linq.JObject root = Newtonsoft.Json.Linq.JObject.Parse(json);
                Newtonsoft.Json.Linq.JArray parts = root["participants"] as Newtonsoft.Json.Linq.JArray;
                if (parts == null) return;
                for (int i = 0; i < parts.Count; i++)
                {
                    Newtonsoft.Json.Linq.JObject p = parts[i] as Newtonsoft.Json.Linq.JObject;
                    if (p == null) continue;
                    string sid = p.Value<string>("steamId");
                    long ls = p.Value<long?>("lastSeenAt") ?? 0L;
                    if (!string.IsNullOrEmpty(sid) && ls > 0L)
                    {
                        LastSeenUnixMsBySid[sid] = ls;
                    }
                }
            }
            catch { }
        }

        // 每帧由故障切换驱动器调用
        public static void TickAutoFailover()
        {
            float now = Time.realtimeSinceStartup;
            float dt = _lastTickAt > 0f ? Mathf.Clamp(now - _lastTickAt, 0f, 1f) : 0f;
            _lastTickAt = now;

            RaceLiveConnection conn = RaceLiveConnection.Instance;
            if (conn != null && conn.IsConnected)
            {
                _wsOutageAccumSeconds = 0f;
                _everConnectedLiveInRoom = true;
                return;
            }

            if (!HasBackups || !_everConnectedLiveInRoom) return;
            if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
            MatchCoordinator mc = MatchCoordinator.Instance;
            MatchSession s = mc != null ? mc.CurrentSession : null;
            if (s == null || s.MatchVoided || s.VoidSubmitted) return;
            if (s.State != CsMatchState.Running && s.State != CsMatchState.Countdown && s.State != CsMatchState.LoadingLevel)
            {
                return;
            }

            _wsOutageAccumSeconds += dt;
            float threshold = IsOnBackup ? BackupOutageBeforeNextSeconds : WsOutageBeforeSwitchSeconds;
            if (_wsOutageAccumSeconds >= threshold)
            {
                SwitchToNextBackup("对局 WS 连续断开 " + _wsOutageAccumSeconds.ToString("F0") + "s");
            }
        }

        public static void SwitchToNextBackup(string reason)
        {
            int count = GetBackupCount();
            if (count == 0) return;
            int next = _activeBackupIndex + 1;
            if (next >= count) next = -1; // 备用轮完一圈回到主线路
            _activeBackupIndex = next;
            _wsOutageAccumSeconds = 0f;

            string label = IsOnBackup ? BackupRelayUrls[_activeBackupIndex] : ModConfig.DefaultRankedRelayUrl + " (主线路)";
            PcsrLog.LogWarning("[PeakCSR] 实时中继线路切换: " + reason + " -> " + label);

            // 重启对局 WS 到新地址 (保留 _wantedCode, 只关底层 socket 并清退避, 下一帧 UpdateCore 立刻 BeginConnect)
            RestartLiveSocketKeepingRoom();

            // 让大厅聊天也切到新线路 (若当前正连在旧线路上则断开重连)
            try
            {
                if (LobbyChatService.Instance != null)
                {
                    LobbyChatService.Instance.ForceReconnectForRelaySwitch();
                }
            }
            catch { }
        }

        public static void RestartLiveSocketKeepingRoom()
        {
            try
            {
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn == null) return;
                Type t = typeof(RaceLiveConnection);
                MethodInfo closeM = t.GetMethod("CloseSocket", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo retryAtF = t.GetField("_retryAt", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo attemptF = t.GetField("_attempt", BindingFlags.Instance | BindingFlags.NonPublic);
                if (closeM != null) closeM.Invoke(conn, null);
                if (retryAtF != null) retryAtF.SetValue(conn, 0f);
                if (attemptF != null) attemptF.SetValue(conn, 0);
            }
            catch { }
        }
    }

    public sealed class PcsrRelayFailoverDriver : MonoBehaviour
    {
        public static void Ensure(GameObject host)
        {
            if (host == null || host.GetComponent<PcsrRelayFailoverDriver>() != null) return;
            host.AddComponent<PcsrRelayFailoverDriver>();
        }

        private void Update()
        {
            try { PcsrRelayFailover.TickAutoFailover(); } catch { }
        }
    }

    // 通过 HarmonyPrefix 包装 UnityWebRequest 构造器捕获发往 VPS /ranked/races 的请求 URL:
    // 采用轻量包装迭代器并在 yield 前清除标志、MoveNext 恢复前重置的精确作用域方式
    internal static class PcsrHttpLivenessProbe
    {
        [ThreadStatic]
        public static int HttpScopeDepth;

        public static IEnumerator Wrap(IEnumerator inner)
        {
            bool done = false;
            try
            {
                while (true)
                {
                    HttpScopeDepth++;
                    bool hasNext;
                    try
                    {
                        hasNext = inner.MoveNext();
                    }
                    finally
                    {
                        HttpScopeDepth--;
                    }
                    if (!hasNext)
                    {
                        done = true;
                        break;
                    }
                    yield return inner.Current;
                }
            }
            finally
            {
                if (!done && inner is IDisposable disp)
                {
                    try { disp.Dispose(); } catch { }
                }
            }
        }
    }

    [HarmonyPatch(typeof(RaceService), "ApplyState")]
    public static class PcsrHttpLivenessApplyStatePatch
    {
        public static void Prefix(string __0)
        {
            try
            {
                if (PcsrHttpLivenessProbe.HttpScopeDepth > 0)
                {
                    PcsrRelayFailover.NoteChannelHttpSuccess();
                    PcsrRelayFailover.NoteSnapshotJson(__0);
                }
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(RaceService), "FetchRoutine")]
    public static class PcsrHttpLivenessFetchPatch
    {
        public static void Postfix(ref IEnumerator __result)
        {
            try { if (__result != null) __result = PcsrHttpLivenessProbe.Wrap(__result); } catch { }
        }
    }

    [HarmonyPatch(typeof(RaceService), "PostRoutine")]
    public static class PcsrHttpLivenessPostPatch
    {
        public static void Postfix(ref IEnumerator __result)
        {
            try { if (__result != null) __result = PcsrHttpLivenessProbe.Wrap(__result); } catch { }
        }
    }
}
