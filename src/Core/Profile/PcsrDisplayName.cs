using System;
using System.Collections.Generic;
using RankedPeak.Services;

namespace PeakCSR
{
    // PCSR 展示名的单一事实源
    //
    // 口径: PCSR 昵称 > 云端 Steam 名 > 调用方给的兜底 (握手包里的 Steam 名)
    // 所有面向玩家的展示点 (对局面板 / 聊天系统消息 / 战报 / 日志) 都走这里
    public static class PcsrDisplayName
    {
        // 解析一个 SteamId 的展示名; 找不到任何资料时返回 fallback
        public static string Resolve(string steamId, string fallback)
        {
            string nick = Lookup(steamId);
            if (nick.Length > 0) return nick;
            return fallback ?? "";
        }

        private static readonly System.Collections.Generic.Dictionary<string, string> _nickCache =
            new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly System.Collections.Generic.Dictionary<string, float> _nickCacheAt =
            new System.Collections.Generic.Dictionary<string, float>(StringComparer.Ordinal);
        private const float NickCacheTtlSeconds = 10f;

        // 只查 PCSR 昵称, 查不到返回空串 (带 10s 短 TTL 缓存, 避免每次遍历整张 50 人榜单)
        public static string Lookup(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return "";
            float now = UnityEngine.Time.realtimeSinceStartup;
            string cachedNick;
            float cachedAt;
            if (_nickCache.TryGetValue(steamId, out cachedNick) && _nickCacheAt.TryGetValue(steamId, out cachedAt)
                && now - cachedAt < NickCacheTtlSeconds)
            {
                return cachedNick;
            }

            string result = LookupUncached(steamId);
            _nickCache[steamId] = result;
            _nickCacheAt[steamId] = now;
            return result;
        }

        private static string LookupUncached(string steamId)
        {
            try
            {
                LadderSyncService svc = LadderSyncService.Instance;
                if (svc == null) return "";

                // 1) 单玩家档案缓存 (最权威, 带昵称字段)
                CloudProfile cached = svc.CachedProfile(steamId);
                if (cached != null)
                {
                    string nick = PlayerNameSanitizer.Clean(cached.Nickname);
                    if (!string.IsNullOrEmpty(nick)) return nick;
                }

                // 2) 天梯榜单条目 (面板里正好有榜时能省一次请求)
                IReadOnlyList<CloudRankEntry> entries = svc.Entries;
                if (entries != null)
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        CloudRankEntry e = entries[i];
                        if (e == null || !string.Equals(e.SteamId, steamId, StringComparison.Ordinal)) continue;
                        string nick = PlayerNameSanitizer.Clean(e.Nickname);
                        return string.IsNullOrEmpty(nick) ? "" : nick;
                    }
                }
            }
            catch
            {
            }
            return "";
        }

        // 日志用: 不暴露 SteamId 明文, 只留昵称/Steam 名, 拿不到就写占位
        public static string ForLog(string steamId, string fallback)
        {
            string name = Resolve(steamId, fallback);
            if (!string.IsNullOrEmpty(name)) return name;
            return string.IsNullOrEmpty(steamId) ? "?" : "unknown";
        }
    }
}
