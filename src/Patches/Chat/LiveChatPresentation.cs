using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using RankedPeak.Live;
using RankedPeak.Services;
using RankedPeak.Ui;
using UnityEngine;

namespace PeakCSR
{
    // 聊天室统一展示层:
    //   1) [HH:mm:ss] 本地时区自适应时间戳与跨日分割线 (全服与原版房间频道共用)
    //   2) 玩家昵称统一按 PCSR ELO 段位色上色 (支持服务端下发 elo, 本地缓存/榜单反查与异步补拉)
    //   3) 高光播报与进出房系统消息中的玩家昵称同步上色, ELO 补拉完成后自动重渲染
    public static class LiveChatPresentation
    {
        private const string TimestampColor = "8A93A5";
        private const string BodyColor = "F5F7FA";
        private const string SystemColor = "B8C2D1";
        private const string UnknownNameColor = "8CCBFF";
        // 观战发言配色: 冷雾蓝标签 + 柔和灰蓝正文, 与选手亮白正文拉开层次
        private const string SpectatorTagColor = "7FA6C9";
        private const string SpectatorBodyColor = "B9C7D6";

        public sealed class EntryMeta
        {
            public long UnixMs;
            public bool HasUnixMs;
            public int Elo;
            public bool IsDivider;
            public bool FromSpectator;
            // 仅打字态展示的上下文历史: 常态界面永不渲染, 不随切频道克隆被当作新消息点亮
            public bool ContextOnly;
            public JObject HighlightEv;
            public string HighlightRendered;
            public string HighlightLang;
            public string NoticeTitle;
            public string NoticeBody;
            public string NoticeRendered;
            public string NoticeLang;
            public string FormatCache;
            public string FormatKey;
            // 缓存命中判定的字段级快照 (避免每帧 string.Concat 拼比较键产生垃圾)
            public int CacheKind = -1;
            public long CacheLong;
            public string F_SteamId, F_Name, F_Body, F_Extra, F_Lang;
            public int F_Elo = -1;
            public bool F_Flags, F_Hl;
        }

        private static readonly ConditionalWeakTable<ChatEntry, EntryMeta> Metas
            = new ConditionalWeakTable<ChatEntry, EntryMeta>();

        // 已知昵称 -> ELO 补充索引 (用于高光里只有名字的 target 等场景)
        private static readonly Dictionary<string, int> EloByName = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly HashSet<string> EloRequestedIds = new HashSet<string>(StringComparer.Ordinal);

        public static EntryMeta GetOrCreateMeta(ChatEntry entry)
        {
            if (entry == null) return new EntryMeta();
            EntryMeta meta;
            if (!Metas.TryGetValue(entry, out meta) || meta == null)
            {
                meta = new EntryMeta();
                Metas.Add(entry, meta);
            }
            return meta;
        }

        public static void CopyMeta(ChatEntry from, ChatEntry to)
        {
            if (from == null || to == null) return;
            EntryMeta fm;
            if (!Metas.TryGetValue(from, out fm) || fm == null) return;
            EntryMeta tm = GetOrCreateMeta(to);
            tm.UnixMs = fm.UnixMs;
            tm.HasUnixMs = fm.HasUnixMs;
            tm.Elo = fm.Elo;
            tm.IsDivider = fm.IsDivider;
            tm.FromSpectator = fm.FromSpectator;
            tm.ContextOnly = fm.ContextOnly;
            tm.HighlightEv = fm.HighlightEv;
            tm.HighlightRendered = fm.HighlightRendered;
            tm.HighlightLang = fm.HighlightLang;
            tm.NoticeTitle = fm.NoticeTitle;
            tm.NoticeBody = fm.NoticeBody;
            tm.NoticeRendered = fm.NoticeRendered;
            tm.NoticeLang = fm.NoticeLang;
        }

        public static bool TryGetStampedUnixMs(ChatEntry entry, out long unixMs)
        {
            unixMs = 0L;
            if (entry == null) return false;
            EntryMeta meta;
            if (!Metas.TryGetValue(entry, out meta) || meta == null || !meta.HasUnixMs) return false;
            unixMs = meta.UnixMs;
            return true;
        }

        public static long ResolveUnixMs(ChatEntry entry)
        {
            if (entry == null) return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            EntryMeta meta = GetOrCreateMeta(entry);
            if (meta.HasUnixMs && meta.UnixMs > 0L) return meta.UnixMs;
            // 未显式盖章的条目兜底为当前时刻, 并落章一次保证时间戳稳定
            meta.UnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            meta.HasUnixMs = true;
            return meta.UnixMs;
        }

        public static void Stamp(ChatEntry entry, long unixMs, int elo)
        {
            if (entry == null) return;
            EntryMeta meta = GetOrCreateMeta(entry);
            if (unixMs > 0L)
            {
                meta.UnixMs = unixMs;
                meta.HasUnixMs = true;
            }
            if (elo > 0)
            {
                meta.Elo = elo;
                if (!string.IsNullOrEmpty(entry.Name)) RememberElo(entry.Name, elo);
            }
        }

        public static void MarkContextOnly(ChatEntry entry, bool contextOnly)
        {
            if (entry == null) return;
            GetOrCreateMeta(entry).ContextOnly = contextOnly;
        }

        public static bool IsContextOnly(ChatEntry entry)
        {
            EntryMeta meta;
            return entry != null && Metas.TryGetValue(entry, out meta) && meta != null && meta.ContextOnly;
        }

        private static string LocalDayOf(long unixMs)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        }

        public static bool SameLocalDay(long a, long b)
        {
            return LocalDayOf(a) == LocalDayOf(b);
        }

        // 为绕过 OnEntry 直接塞进 native 列表的本地提示补盖时间戳
        public static void StampIfMissing(ChatEntry entry)
        {
            if (entry == null) return;
            EntryMeta meta = GetOrCreateMeta(entry);
            if (meta.IsDivider || meta.HasUnixMs) return;
            // 若该条目原本处于刚收到状态, 以当前时刻盖章; 若是很久前的提示则用其 ReceivedAt 反推近似时间
            float ageSec = Mathf.Max(0f, Time.realtimeSinceStartup - entry.ReceivedAt);
            if (ageSec < 0f || float.IsNaN(ageSec)) ageSec = 0f;
            long approxMs = DateTimeOffset.UtcNow.AddSeconds(-ageSec).ToUnixTimeMilliseconds();
            Stamp(entry, approxMs, 0);
        }

        private static string LocalDateKey(long unixMs)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        }

        private static ChatEntry RentDivider(List<ChatEntry> pool, int index, long unixMs)
        {
            while (pool.Count <= index)
            {
                ChatEntry fresh = new ChatEntry
                {
                    Kind = ChatEntryKind.Local,
                    Seen = true,
                    ReceivedAt = Time.realtimeSinceStartup - 3600f
                };
                EntryMeta m = GetOrCreateMeta(fresh);
                m.IsDivider = true;
                pool.Add(fresh);
            }
            ChatEntry div = pool[index];
            EntryMeta meta = GetOrCreateMeta(div);
            meta.UnixMs = unixMs;
            meta.HasUnixMs = true;
            div.Body = "";
            div.Seen = true;
            div.ReceivedAt = Time.realtimeSinceStartup - 3600f;
            return div;
        }

        // 渲染时纯函数构造显示序列 (包含虚拟日期分割线, 不修改源列表):
        //   - 每次按当前本地时区重新计算, 天然免疫孤儿线/重复线/裁剪残留/时区变更漂移
        //   - dividerPool 复用对象实例, 保证 Measure 的 LayoutText 缓存有效
        public static int BuildDisplayList(
            List<ChatEntry> archive, List<ChatEntry> entries,
            List<ChatEntry> output, List<ChatEntry> dividerPool)
        {
            output.Clear();
            int divUsed = 0;
            string prevDay = null;
            long prevMs = 0L;

            Action<ChatEntry> visit = delegate (ChatEntry e)
            {
                if (e == null) return;
                StampIfMissing(e);
                long ms = ResolveUnixMs(e);
                string day = LocalDateKey(ms);
                if (prevDay != null && day != prevDay)
                {
                    ChatEntry div = RentDivider(dividerPool, divUsed++, ms);
                    output.Add(div);
                }
                output.Add(e);
                prevDay = day;
                prevMs = ms;
            };

            if (archive != null)
            {
                for (int i = 0; i < archive.Count; i++) visit(archive[i]);
            }
            if (entries != null)
            {
                for (int i = 0; i < entries.Count; i++) visit(entries[i]);
            }
            return output.Count;
        }

        public static string FormatTimestamp(long unixMs)
        {
            DateTime dt = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime;
            string text = dt.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            return "<color=#" + TimestampColor + ">[" + text + "]</color>";
        }

        // ===== ELO 查询与缓存 =====

        private static int SelfElo()
        {
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                if (mc != null && mc.Profile != null && mc.Profile.CurrentElo > 0)
                {
                    return mc.Profile.CurrentElo;
                }
            }
            catch { }
            try
            {
                LadderSyncService svc = LadderSyncService.Instance;
                if (svc != null && svc.MyProfile != null && svc.MyProfile.Elo > 0) return svc.MyProfile.Elo;
            }
            catch { }
            return 1000;
        }

        public static void RememberElo(string name, int elo)
        {
            if (string.IsNullOrEmpty(name) || elo <= 0) return;
            EloByName[name] = elo;
        }

        public static int ResolveElo(string steamId, string name, int eloHint, bool allowFetch = true)
        {
            if (eloHint > 0)
            {
                if (!string.IsNullOrEmpty(name)) RememberElo(name, eloHint);
                return eloHint;
            }

            string myId = LobbyChatService.SafeSteamId();
            if (!string.IsNullOrEmpty(steamId) && steamId == myId) return SelfElo();
            if (!string.IsNullOrEmpty(name) && name.Length > 0)
            {
                int cachedByName;
                if (EloByName.TryGetValue(name, out cachedByName) && cachedByName > 0) return cachedByName;
            }

            LadderSyncService svc = LadderSyncService.Instance;
            if (svc != null)
            {
                if (!string.IsNullOrEmpty(steamId))
                {
                    CloudProfile p = svc.CachedProfile(steamId);
                    if (p != null && p.Elo > 0)
                    {
                        if (!string.IsNullOrEmpty(p.Nickname)) RememberElo(p.Nickname, p.Elo);
                        return p.Elo;
                    }
                }

                try
                {
                    IReadOnlyList<CloudRankEntry> entries = svc.Entries;
                    if (entries != null)
                    {
                        for (int i = 0; i < entries.Count; i++)
                        {
                            CloudRankEntry e = entries[i];
                            if (e == null || e.Elo <= 0) continue;
                            bool hit = (!string.IsNullOrEmpty(steamId) && e.SteamId == steamId)
                                || (!string.IsNullOrEmpty(name) && (e.Nickname == name || e.PlayerName == name || e.DisplayName == name));
                            if (hit)
                            {
                                RememberElo(e.DisplayName, e.Elo);
                                if (!string.IsNullOrEmpty(e.PlayerName)) RememberElo(e.PlayerName, e.Elo);
                                if (!string.IsNullOrEmpty(e.Nickname)) RememberElo(e.Nickname, e.Elo);
                                return e.Elo;
                            }
                        }
                    }
                }
                catch { }
            }

            // 通过房内参与者表把名字换成 SteamId 再查一次
            if (string.IsNullOrEmpty(steamId) && !string.IsNullOrEmpty(name))
            {
                try
                {
                    RaceService rs = RaceService.Instance;
                    RaceInfo race = rs != null ? rs.CurrentRace : null;
                    if (race != null && race.Participants != null)
                    {
                        for (int i = 0; i < race.Participants.Count; i++)
                        {
                            RaceParticipant p = race.Participants[i];
                            if (p != null && p.PlayerName == name && !string.IsNullOrEmpty(p.SteamId))
                            {
                                steamId = p.SteamId;
                                if (p.SteamId == myId) return SelfElo();
                                if (svc != null)
                                {
                                    CloudProfile cp = svc.CachedProfile(steamId);
                                    if (cp != null && cp.Elo > 0)
                                    {
                                        RememberElo(name, cp.Elo);
                                        return cp.Elo;
                                    }
                                }
                                break;
                            }
                        }
                    }
                }
                catch { }
            }

            if (allowFetch && !string.IsNullOrEmpty(steamId) && EloRequestedIds.Add(steamId) && svc != null)
            {
                try
                {
                    string capturedName = name;
                    svc.RequestProfile(steamId, delegate (CloudProfile p)
                    {
                        if (p != null && p.Elo > 0)
                        {
                            RememberElo(capturedName, p.Elo);
                            if (!string.IsNullOrEmpty(p.Nickname)) RememberElo(p.Nickname, p.Elo);
                        }
                    });
                }
                catch { }
            }

            return 0;
        }

        public static string WrapNameByElo(string plainName, string steamId, int eloHint)
        {
            string safe = Escape(plainName);
            if (string.IsNullOrEmpty(safe)) return safe;
            int elo = ResolveElo(steamId, plainName, eloHint);
            string hex = elo > 0 ? TierCatalog.GetTierHexColor(elo) : UnknownNameColor;
            return "<color=#" + hex + ">" + safe + "</color>";
        }

        public static string Escape(string raw)
        {
            return (raw ?? "").Replace("<", "‹").Replace(">", "›");
        }

        // 替换富文本标签之外文本段里的已知玩家昵称 (跳过 <...> 标签内容防止破坏色值)
        public static string ColorizeNamesInPlainSegments(string richText, IEnumerable<KeyValuePair<string, KeyValuePair<string, int>>> nameTable)
        {
            if (string.IsNullOrEmpty(richText) || nameTable == null) return richText;
            StringBuilder sb = new StringBuilder(richText.Length + 32);
            int i = 0;
            while (i < richText.Length)
            {
                if (richText[i] == '<')
                {
                    int close = richText.IndexOf('>', i);
                    if (close > i)
                    {
                        sb.Append(richText, i, close - i + 1);
                        i = close + 1;
                        continue;
                    }
                }
                int nextTag = richText.IndexOf('<', i);
                if (nextTag < 0) nextTag = richText.Length;
                string segment = richText.Substring(i, nextTag - i);
                foreach (KeyValuePair<string, KeyValuePair<string, int>> kv in nameTable)
                {
                    string nm = kv.Key;
                    if (string.IsNullOrEmpty(nm) || nm.Length < 2) continue;
                    segment = RegexReplaceTokenSafe(segment, nm, kv.Value.Key, kv.Value.Value);
                }
                sb.Append(segment);
                i = nextTag;
            }
            return sb.ToString();
        }

        private static string RegexReplaceTokenSafe(string segment, string rawName, string steamId, int eloHint)
        {
            string display = HudAlias.DisplayNameFor(rawName, steamId);
            if (string.IsNullOrEmpty(display)) display = rawName;
            string colored = WrapNameByElo(display, steamId, eloHint);
            return ReplaceTokenOutsideTags(segment, rawName, colored);
        }

        public static string ReplaceTokenOutsideTags(string text, string token, string replacement)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token)) return text;
            StringBuilder sb = null;
            int start = 0;
            while (start <= text.Length - token.Length)
            {
                int idx = text.IndexOf(token, start, StringComparison.Ordinal);
                if (idx < 0) break;
                int after = idx + token.Length;
                bool okBefore = idx == 0 || (text[idx - 1] != '#' && !IsAsciiWordChar(text[idx - 1]));
                bool okAfter = after >= text.Length || !IsAsciiWordChar(text[after]);
                if (okBefore && okAfter)
                {
                    if (sb == null) sb = new StringBuilder(text.Length + 64);
                    sb.Append(text, start, idx - start).Append(replacement);
                    start = after;
                }
                else
                {
                    if (sb != null) sb.Append(text, start, idx - start);
                    start = idx + 1;
                }
            }
            if (sb == null) return text;
            sb.Append(text, start, text.Length - start);
            return sb.ToString();
        }

        private static bool IsAsciiWordChar(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
        }

        // 采集当前系统消息里可能出现的玩家名, 用于进出房/对局提示里的昵称上色
        private static List<KeyValuePair<string, KeyValuePair<string, int>>> CollectSystemNames()
        {
            List<KeyValuePair<string, KeyValuePair<string, int>>> result = new List<KeyValuePair<string, KeyValuePair<string, int>>>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                string myId = LobbyChatService.SafeSteamId();
                string myName = PlayerNameSanitizer.Current("") ?? "";
                if (myName.Length >= 2 && seen.Add(myName))
                {
                    string nick = PcsrDisplayName.Resolve(myId, myName);
                    result.Add(new KeyValuePair<string, KeyValuePair<string, int>>(myName, new KeyValuePair<string, int>(nick != myName ? nick : myName, SelfElo())));
                }
            }
            catch { }

            try
            {
                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race != null && race.Participants != null)
                {
                    for (int i = 0; i < race.Participants.Count; i++)
                    {
                        RaceParticipant p = race.Participants[i];
                        if (p == null || string.IsNullOrEmpty(p.PlayerName) || p.PlayerName.Length < 2) continue;
                        if (!seen.Add(p.PlayerName)) continue;
                        int elo = ResolveElo(p.SteamId, p.PlayerName, 0);
                        string display = HudAlias.DisplayNameFor(p.PlayerName, p.SteamId);
                        if (string.IsNullOrEmpty(display)) display = p.PlayerName;
                        result.Add(new KeyValuePair<string, KeyValuePair<string, int>>(p.PlayerName, new KeyValuePair<string, int>(display, elo)));
                    }
                }
            }
            catch { }
            return result;
        }

        private static readonly Dictionary<long, string> _stampCache = new Dictionary<long, string>();
        private static string _sysNamesCacheStampRoom;
        private static float _sysNamesCacheAt;
        private static List<KeyValuePair<string, KeyValuePair<string, int>>> _sysNamesCache;

        private static string CachedStamp(long unixMs)
        {
            string s;
            if (_stampCache.TryGetValue(unixMs, out s)) return s;
            s = FormatTimestamp(unixMs);
            if (_stampCache.Count > 1024) _stampCache.Clear();
            _stampCache[unixMs] = s;
            return s;
        }

        private static List<KeyValuePair<string, KeyValuePair<string, int>>> GetCachedSystemNames()
        {
            RaceInfo race = PcsrLiveRaceGate.CurrentRace;
            string roomKey = race != null ? (race.InviteCode ?? "") + "|" + race.Participants.Count : "";
            float now = Time.unscaledTime;
            if (_sysNamesCache != null && string.Equals(roomKey, _sysNamesCacheStampRoom, StringComparison.Ordinal)
                && now - _sysNamesCacheAt < 1f)
            {
                return _sysNamesCache;
            }
            _sysNamesCacheStampRoom = roomKey;
            _sysNamesCacheAt = now;
            _sysNamesCache = CollectSystemNames();
            return _sysNamesCache;
        }

        // 主格式化入口: 供 LiveChatOverlay.Format 的 Prefix 调用 (格式化结果按条目与内容指纹缓存)
        public static bool TryFormat(ChatEntry entry, ref string result)
        {
            if (entry == null) return true;
            EntryMeta meta = GetOrCreateMeta(entry);

            CsrLanguage curLang = CsrLoc.Current;

            if (meta.IsDivider)
            {
                long dms = meta.HasUnixMs ? meta.UnixMs : ResolveUnixMs(entry);
                if (meta.FormatCache != null && meta.CacheKind == 0
                    && meta.CacheLong == dms && meta.F_Lang == curLang.ToString())
                {
                    result = meta.FormatCache;
                    return false;
                }
                DateTime ddt = DateTimeOffset.FromUnixTimeMilliseconds(dms).LocalDateTime;
                string label = CsrLoc.T("chat.date.divider",
                    ddt.Year, ddt.Month.ToString("00", CultureInfo.InvariantCulture), ddt.Day.ToString("00", CultureInfo.InvariantCulture));
                meta.CacheKind = 0;
                meta.CacheLong = dms;
                meta.F_Lang = curLang.ToString();
                meta.FormatCache = result = "<color=#8A93A5>" + Escape(label) + "</color>";
                return false;
            }

            if (entry.Kind == ChatEntryKind.Player)
            {
                string rawName = entry.Name ?? "";
                string body = entry.Body ?? "";
                if (meta.FormatCache != null && meta.CacheKind == 1
                    && meta.F_Elo == meta.Elo && meta.F_Flags == meta.FromSpectator
                    && meta.F_Lang == curLang.ToString()
                    && meta.F_Extra == (HudAlias.Enabled ? "1" : "0")
                    && string.Equals(meta.F_SteamId, entry.SteamId, StringComparison.Ordinal)
                    && string.Equals(meta.F_Name, rawName, StringComparison.Ordinal)
                    && string.Equals(meta.F_Body, body, StringComparison.Ordinal))
                {
                    result = meta.FormatCache;
                    return false;
                }

                long unixMs = ResolveUnixMs(entry);
                string stamp = CachedStamp(unixMs);

                string displayName = rawName;
                try
                {
                    if (NicknameUiUtil.PcsrRace() != null)
                    {
                        displayName = HudAlias.DisplayNameFor(rawName, entry.SteamId);
                    }
                    else if (!string.IsNullOrEmpty(entry.SteamId))
                    {
                        displayName = PcsrDisplayName.Resolve(entry.SteamId, rawName);
                    }
                }
                catch { }
                if (string.IsNullOrEmpty(displayName)) displayName = rawName;

                int elo = meta.Elo > 0 ? ResolveElo(entry.SteamId, displayName, meta.Elo, false) : ResolveElo(entry.SteamId, displayName, 0, true);
                string nameHex = elo > 0 ? TierCatalog.GetTierHexColor(elo) : UnknownNameColor;
                string formatted;
                if (meta.FromSpectator)
                {
                    string tag = CsrLoc.T("chat.tag.spectator");
                    formatted = stamp + " <color=#" + SpectatorTagColor + ">" + Escape(tag) + "</color> "
                        + "<color=#" + nameHex + ">" + Escape(displayName) + "</color>  "
                        + "<color=#" + SpectatorBodyColor + ">" + body + "</color>";
                }
                else
                {
                    formatted = stamp + " <color=#" + nameHex + ">" + Escape(displayName) + "</color>  <color=#" + BodyColor + ">" + body + "</color>";
                }
                meta.CacheKind = 1;
                meta.F_Elo = meta.Elo;
                meta.F_Flags = meta.FromSpectator;
                meta.F_Lang = curLang.ToString();
                meta.F_Extra = HudAlias.Enabled ? "1" : "0";
                meta.F_SteamId = entry.SteamId;
                meta.F_Name = rawName;
                meta.F_Body = body;
                meta.FormatKey = null;
                meta.FormatCache = result = formatted;
                return false;
            }

            // 系统/本地消息: 高光与公告保留自身配色, 普通系统文本里的玩家昵称再按段位色点亮
            string langKey = curLang.ToString();
            if (meta.FormatCache != null && meta.CacheKind == 2
                && string.Equals(meta.F_Body, entry.Body, StringComparison.Ordinal)
                && string.Equals(meta.F_Lang, langKey, StringComparison.Ordinal)
                && string.Equals(meta.F_Extra, meta.NoticeBody, StringComparison.Ordinal)
                && meta.F_Hl == (meta.HighlightEv != null))
            {
                result = meta.FormatCache;
                return false;
            }

            long sysUnixMs = ResolveUnixMs(entry);
            string sysStamp = CachedStamp(sysUnixMs);

            string sysBody = entry.Body ?? "";
            if (meta.HighlightEv != null)
            {
                string formatted = LobbyHighlightService.FormatHighlightLine(meta.HighlightEv);
                if (!string.IsNullOrEmpty(formatted)) sysBody = formatted;
            }
            else if (meta.NoticeBody != null)
            {
                sysBody = FormatNoticeText(meta.NoticeTitle, meta.NoticeBody);
            }
            else
            {
                List<KeyValuePair<string, KeyValuePair<string, int>>> names = GetCachedSystemNames();
                if (names.Count > 0) sysBody = ColorizeNamesInPlainSegments(sysBody, names);
            }
            // 服务端/本地系统播报一律不加粗 (圆体字体加粗后笔画粘连看不清): 统一剥除残留的 <b> 标签
            sysBody = StripBoldTags(sysBody);
            meta.CacheKind = 2;
            meta.F_Body = entry.Body;
            meta.F_Lang = langKey;
            meta.F_Extra = meta.NoticeBody;
            meta.F_Hl = meta.HighlightEv != null;
            meta.FormatKey = null;
            meta.FormatCache = result = sysStamp + " <color=#" + SystemColor + ">" + sysBody + "</color>";
            return false;
        }

        public static void AttachHighlight(ChatEntry entry, JObject ev)
        {
            if (entry == null) return;
            EntryMeta meta = GetOrCreateMeta(entry);
            meta.HighlightEv = ev;
            meta.HighlightRendered = null;
        }

        public static void AttachNotice(ChatEntry entry, string title, string body)
        {
            if (entry == null) return;
            EntryMeta meta = GetOrCreateMeta(entry);
            meta.NoticeTitle = title ?? "";
            meta.NoticeBody = body ?? "";
            meta.NoticeRendered = null;
            entry.Body = FormatNoticeText(meta.NoticeTitle, meta.NoticeBody);
        }

        public static string FormatNoticeText(string title, string body)
        {
            string cleanBody = body ?? "";
            string prefix = "【" + (title ?? "") + "】";
            if (!string.IsNullOrEmpty(title) && cleanBody.StartsWith(prefix, StringComparison.Ordinal))
            {
                cleanBody = cleanBody.Substring(prefix.Length);
            }
            string safeTitle = Escape(title);
            string safeBody = Escape(cleanBody);
            string tag = CsrLoc.T("broadcast.tag.notice");
            string head = PcsrColors.Wrap("FFCC40", "【" + tag + "】");
            string titlePart = string.IsNullOrEmpty(safeTitle) ? "" : (PcsrColors.Wrap("FFD86B", safeTitle) + "  ");
            return head + " " + titlePart + PcsrColors.Wrap("FFE8A3", safeBody);
        }

        public static string StripBoldTags(string rich)
        {
            if (string.IsNullOrEmpty(rich)) return rich;
            if (rich.IndexOf("<b", StringComparison.OrdinalIgnoreCase) < 0) return rich;
            return rich
                .Replace("<b>", "").Replace("</b>", "")
                .Replace("<B>", "").Replace("</B>", "");
        }
    }

    [HarmonyPatch(typeof(LiveChatOverlay), "Format")]
    public static class LiveChatFormatPresentationPatch
    {
        public static bool Prefix(ChatEntry entry, ref string __result)
        {
            try
            {
                return LiveChatPresentation.TryFormat(entry, ref __result);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("chat.format.presentation"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 聊天格式化异常: " + DiagOnce.Describe(ex, "chat.format.presentation"));
                }
                return true;
            }
        }
    }
}
