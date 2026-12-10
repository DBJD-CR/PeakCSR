using System;
using System.Net.WebSockets;
using System.Threading;
using HarmonyLib;
using UnityEngine.Networking;

namespace PeakCSR
{
    // RANKED 后端改道: followme-peak.ddns.net 在国内有时不可达 (纯 TCP),
    // 把它的 HTTPS / WSS 全部改走我们自己的中转域名
    public static class RankedRelay
    {
        // 只认这一个源域名, 其余 URL 一律原样放行
        private const string SourceHost = "followme-peak.ddns.net";

        // 独立路径前缀, 不能省
        private const string PathPrefix = "/rp";

        private static bool _logged;

        public static bool Enabled
        {
            get
            {
                try
                {
                    Plugin p = Plugin.Instance;
                    return p != null && p.RankedRelayEnabled != null && p.RankedRelayEnabled.Value;
                }
                catch { return false; }
            }
        }

        // 中转基址 (https), 结尾不带斜杠
        private static string Base
        {
            get
            {
                try
                {
                    Plugin p = Plugin.Instance;
                    string v = p != null && p.RankedRelayUrl != null ? p.RankedRelayUrl.Value : null;
                    return (v ?? "").Trim().TrimEnd('/');
                }
                catch { return ""; }
            }
        }

        private static string BaseWs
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

        public static string Map(string url)
        {
            if (string.IsNullOrEmpty(url) || !Enabled) return url;
            string b = Base;
            if (string.IsNullOrEmpty(b)) return url;

            string rest;
            string mapped = null;
            if (Strip(url, "https://" + SourceHost, out rest)) mapped = b + PathPrefix + rest;
            else if (Strip(url, "http://" + SourceHost, out rest)) mapped = b + PathPrefix + rest;
            else if (Strip(url, "wss://" + SourceHost, out rest)) mapped = BaseWs + PathPrefix + rest;
            else if (Strip(url, "ws://" + SourceHost, out rest)) mapped = BaseWs + PathPrefix + rest;

            if (mapped == null) return url;

            if (!_logged)
            {
                _logged = true;
                PcsrLog.LogInfo("[PeakCSR] RANKED 后端改道: " + url + " -> " + mapped);
            }
            return mapped;
        }

        public static Uri MapUri(Uri uri)
        {
            if (uri == null) return null;
            string raw = uri.ToString();
            string mapped = Map(raw);
            if (string.Equals(mapped, raw, StringComparison.Ordinal)) return uri;
            Uri result;
            return Uri.TryCreate(mapped, UriKind.Absolute, out result) ? result : uri;
        }

        // 前缀比对 (忽略大小写), 命中则返回余下部分 (以 / 开头)
        private static bool Strip(string url, string prefix, out string rest)
        {
            rest = null;
            if (url.Length < prefix.Length) return false;
            if (string.Compare(url, 0, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
            rest = url.Substring(prefix.Length);
            return true;
        }
    }

    // GET / POST 之外还有直接 new 的, 三个入口都要堵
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

    [HarmonyPatch(typeof(UnityWebRequest), "set_url")]
    public static class RankedRelayUrlPatch
    {
        [HarmonyPrefix]
        public static void Prefix(ref string __0)
        {
            try { __0 = RankedRelay.Map(__0); } catch { }
        }
    }

    // RaceLiveConnection 的实时通道, wss -> 我们的中转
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
