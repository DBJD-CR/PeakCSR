using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // RANKED 后端分流: 只有 PCSR 魔数房的房间请求才改道 VPS (/rp), 其余直连 RANKED 官方
    // 路由判定优先级:
    //   1) PushRoute 同步作用域 (StartCoroutine 首次 MoveNext 同步发出请求, 作用域 100% 覆盖)
    //   2) 当前所在房是 PCSR 魔数房且请求房号就是当前房
    //   3) 已知 PCSR 房号表 (来自 VPS 大厅或 PCSR 快照)
    // 其余一切 (榜单/评分/上传/白名单/非 PCSR 普通房操作) 原样直连官方
    public static class RankedRelay
    {
        public const string SourceBase = "https://followme-peak.ddns.net";
        public const string ApiKey = "FMP_2024_PEAK_CLIMB_AUTH_v1_7B8C9D2E";
        private const string SourceHost = "followme-peak.ddns.net";
        private const string PathPrefix = "/rp";
        private const float RoomCacheTtlSeconds = 600f;

        private static readonly Dictionary<string, float> KnownPcsrRooms =
            new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> KnownOfficialRooms =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        [ThreadStatic]
        private static int _routeOverride;

        // 当次 Gateway FetchLobbies 是否明确只要 VPS 池 (由 PushRoute(true) 同步覆盖)
        public static bool IsVpsLobbyScope { get { return _routeOverride == 1; } }

        // 内置开启, 不外置配置
        public static bool Enabled { get { return true; } }

        public static string Base { get { return PcsrRelayFailover.ActiveRelayBase; } }

        public static string BaseWs
        {
            get
            {
                string b = Base;
                if (b.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return "wss://" + b.Substring("https://".Length);
                if (b.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    return "ws://" + b.Substring("http://".Length);
                return b;
            }
        }

        public static IDisposable PushRoute(bool forceVps)
        {
            int prev = _routeOverride;
            _routeOverride = forceVps ? 1 : 2;
            return new RouteScope(prev);
        }

        private sealed class RouteScope : IDisposable
        {
            private readonly int _prev;
            private bool _disposed;
            public RouteScope(int prev) { _prev = prev; }
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _routeOverride = _prev;
            }
        }

        public static void MarkPcsrRoom(string code)
        {
            if (string.IsNullOrEmpty(code)) return;
            string key = code.Trim().ToUpperInvariant();
            if (key.Length == 0) return;
            lock (KnownPcsrRooms)
            {
                KnownPcsrRooms[key] = Time.realtimeSinceStartup + RoomCacheTtlSeconds;
                KnownOfficialRooms.Remove(key);
            }
        }

        public static void MarkOfficialRoom(string code)
        {
            if (string.IsNullOrEmpty(code)) return;
            string key = code.Trim().ToUpperInvariant();
            if (key.Length == 0) return;
            lock (KnownPcsrRooms)
            {
                if (!IsKnownPcsrRoom(key)) KnownOfficialRooms.Add(key);
            }
        }

        public static bool IsKnownPcsrRoom(string code)
        {
            if (string.IsNullOrEmpty(code)) return false;
            string key = code.Trim().ToUpperInvariant();
            lock (KnownPcsrRooms)
            {
                float exp;
                if (!KnownPcsrRooms.TryGetValue(key, out exp)) return false;
                if (Time.realtimeSinceStartup > exp)
                {
                    KnownPcsrRooms.Remove(key);
                    return false;
                }
                return true;
            }
        }

        public static bool IsKnownOfficialRoom(string code)
        {
            if (string.IsNullOrEmpty(code)) return false;
            lock (KnownPcsrRooms) return KnownOfficialRooms.Contains(code.Trim().ToUpperInvariant());
        }

        public static bool CurrentRaceIsPcsr(out string currentCode)
        {
            currentCode = "";
            try
            {
                RaceService svc = RaceService.Instance;
                RaceInfo r = svc != null ? svc.CurrentRace : null;
                if (r == null) return false;
                currentCode = r.InviteCode ?? "";
                return RoomMagicCodec.IsCurrentCsrMagicMs(r.AutoEndMs);
            }
            catch { return false; }
        }

        public static bool DecideRoomToVps(string roomCode)
        {
            if (_routeOverride == 1) return true;
            if (_routeOverride == 2) return false;
            string curCode;
            if (CurrentRaceIsPcsr(out curCode) && string.Equals(curCode, roomCode, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(roomCode)) MarkPcsrRoom(roomCode);
                return true;
            }
            return IsKnownPcsrRoom(roomCode);
        }

        public static string ToVps(string url)
        {
            string rest;
            if (Strip(url, "https://" + SourceHost, out rest)) return Base + PathPrefix + rest;
            if (Strip(url, "http://" + SourceHost, out rest)) return Base + PathPrefix + rest;
            if (Strip(url, "wss://" + SourceHost, out rest)) return BaseWs + PathPrefix + rest;
            if (Strip(url, "ws://" + SourceHost, out rest)) return BaseWs + PathPrefix + rest;
            return url;
        }

        public static string Map(string url)
        {
            if (!Enabled || string.IsNullOrEmpty(url) || string.IsNullOrEmpty(Base)) return url;
            if (!url.StartsWith(SourceBase, StringComparison.OrdinalIgnoreCase)) return url;

            string path = ExtractPathAndCode(url, out string code);
            if (!path.StartsWith("/ranked/races", StringComparison.OrdinalIgnoreCase)) return url;

            if (path.Equals("/ranked/races/lobbies", StringComparison.OrdinalIgnoreCase))
            {
                // Gateway FetchLobbies 包在 PushRoute(true) 里 -> VPS; 其余走双源合并, 这里直连官方做兜底
                if (_routeOverride == 1)
                {
                    string lobbyUrl = ToVps(url);
                    return AppendGameVersionQuery(lobbyUrl);
                }
                return url;
            }

            if (path.Equals("/ranked/races", StringComparison.OrdinalIgnoreCase))
            {
                // 建房路由由 PushRoute 显式决定: PCSR Gateway -> true; 原版 UI -> false (不在作用域内默认官方)
                return _routeOverride == 1 ? ToVps(url) : url;
            }

            if (!string.IsNullOrEmpty(code) && DecideRoomToVps(code)) return ToVps(url);
            return url;
        }

        public static string AppendGameVersionQuery(string url)
        {
            if (string.IsNullOrEmpty(url)) return url;
            int idx = url.IndexOf("/ranked/races/lobbies", StringComparison.OrdinalIgnoreCase);
            if (idx < 0 || url.IndexOf("gameVersion=", StringComparison.OrdinalIgnoreCase) >= 0) return url;
            string ver = Application.version ?? "";
            if (ver.Length == 0) return url;
            char sep = url.IndexOf('?') >= 0 ? '&' : '?';
            return url + sep + "gameVersion=" + Uri.EscapeDataString(ver);
        }

        public static string ExtractPathAndCode(string url, out string code)
        {
            code = "";
            int idx = url.IndexOf("://", StringComparison.Ordinal);
            if (idx < 0) return "";
            int slash = url.IndexOf('/', idx + 3);
            if (slash < 0) return "";
            string tail = url.Substring(slash);
            int q = tail.IndexOf('?');
            if (q >= 0) tail = tail.Substring(0, q);
            const string prefix = "/ranked/races/";
            if (tail.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string rest = tail.Substring(prefix.Length).Trim('/');
                int sub = rest.IndexOf('/');
                string first = sub >= 0 ? rest.Substring(0, sub) : rest;
                if (first.Length == 6) code = first.ToUpperInvariant();
            }
            return tail;
        }

        public static Uri MapUri(Uri uri)
        {
            if (uri == null) return null;
            string raw = uri.ToString();
            string roomCode = ExtractRoomCodeFromWsPath(uri.AbsolutePath);
            bool toVps = DecideRoomToVps(roomCode);
            string mapped = toVps ? ToVps(raw) : raw;
            if (string.Equals(mapped, raw, StringComparison.Ordinal)) return uri;
            Uri result;
            return Uri.TryCreate(mapped, UriKind.Absolute, out result) ? result : uri;
        }

        private static string ExtractRoomCodeFromWsPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            const string key = "/ranked/races/";
            int i = path.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return "";
            string rest = path.Substring(i + key.Length);
            int slash = rest.IndexOf('/');
            return slash >= 0 ? rest.Substring(0, slash) : rest;
        }

        private static bool Strip(string url, string prefix, out string rest)
        {
            rest = null;
            if (url.Length < prefix.Length) return false;
            if (string.Compare(url, 0, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
            rest = url.Substring(prefix.Length);
            return true;
        }
    }

    [HarmonyPatch(typeof(UnityWebRequest), "Get", new Type[] { typeof(string) })]
    public static class RankedRelayGetPatch
    {
        [HarmonyPrefix]
        public static void Prefix(ref string __0)
        {
            try { __0 = RankedRelay.Map(__0); } catch { }
        }
    }

    [HarmonyPatch(typeof(UnityWebRequest), MethodType.Constructor, new Type[] { typeof(string), typeof(string) })]
    public static class RankedRelayCtorPatch
    {
        [HarmonyPrefix]
        public static void Prefix(ref string __0)
        {
            try { __0 = RankedRelay.Map(__0); } catch { }
        }
    }

    [HarmonyPatch(typeof(RaceService), "ApplyState")]
    public static class RankedRelayObserveStatePatch
    {
        [HarmonyPrefix]
        public static void Prefix(string json)
        {
            try
            {
                if (string.IsNullOrEmpty(json)) return;
                JObject root = PcsrLateStateGate.ParseCached(json);
                if (root == null) return;
                JToken race = root["race"];
                if (race == null) return;
                int autoEnd = race["autoEndMs"] != null ? race["autoEndMs"].Value<int>() : 0;
                string code = race["inviteCode"] != null ? race["inviteCode"].ToString() : "";
                if (RoomMagicCodec.IsCurrentCsrMagicMs(autoEnd)) RankedRelay.MarkPcsrRoom(code);
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(ClientWebSocket), "ConnectAsync", new Type[] { typeof(Uri), typeof(CancellationToken) })]
    public static class RankedRelayWsPatch
    {
        [HarmonyPrefix]
        public static void Prefix(ref Uri __0)
        {
            try { __0 = RankedRelay.MapUri(__0); } catch { }
        }
    }
}
