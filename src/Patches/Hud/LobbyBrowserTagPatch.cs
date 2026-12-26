using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using RankedPeak.Services;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;

namespace PeakCSR
{
    // 大厅浏览器行渲染增强 (所有房间来源)
    //
    // 1) PCSR 房: 替换成专属标题/详情 (赛制 · 难度 · 计分 · 玩法)
    // 2) 其他房: 保留 RANKED 原文, 只做排版修复
    // 3) 修复 TMP 在「中文 fallback + Ellipsis」组合下生成空网格:
    //    行内文字全部改为 Overflow, 由这里按像素宽度手工截断
    // 4) 兜底给详情字体挂上中文 fallback (RANKED 的动态字库会让它的探测失效)
    [HarmonyPatch(typeof(RaceLobbyBrowser), "FillRow")]
    public static class LobbyBrowserRowRenderPatch
    {
        // Row 是 RaceLobbyBrowser 的私有嵌套类, 只能反射取字段
        private static FieldInfo _rowTitle;
        private static FieldInfo _rowDetail;
        private static FieldInfo _rowEntry;
        private static bool _fieldsResolved;
        private static bool _fieldsMissing;

        internal readonly struct LobbyParticipantName
        {
            public readonly string SteamId;
            public readonly string Name;

            public LobbyParticipantName(string steamId, string name)
            {
                SteamId = steamId ?? "";
                Name = name ?? "";
            }
        }

        // 大厅响应里 participants 字段的解析缓存: inviteCode -> (名单, 更新时间)
        // 只保留最近一轮拉取刷新过的房间名单, 防止房号复用/旧快照残留导致标题玩家名对不上
        private sealed class ParticipantCacheEntry
        {
            public List<LobbyParticipantName> List;
            public float At;
        }
        private const float ParticipantCacheTtlSeconds = 15f;
        private static readonly Dictionary<string, ParticipantCacheEntry> _participantsByCode
            = new Dictionary<string, ParticipantCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly object _participantsLock = new object();

        internal static void CacheParticipants(Dictionary<string, List<LobbyParticipantName>> map)
        {
            if (map == null) return;
            float now = Time.realtimeSinceStartup;
            lock (_participantsLock)
            {
                // 淘汰超过 TTL 的旧条目 (上次打开窗口留下的残名单)
                List<string> expired = null;
                foreach (KeyValuePair<string, ParticipantCacheEntry> kv in _participantsByCode)
                {
                    if (kv.Value == null || now - kv.Value.At > ParticipantCacheTtlSeconds)
                    {
                        if (expired == null) expired = new List<string>();
                        expired.Add(kv.Key);
                    }
                }
                if (expired != null)
                {
                    for (int i = 0; i < expired.Count; i++) _participantsByCode.Remove(expired[i]);
                }
                foreach (KeyValuePair<string, List<LobbyParticipantName>> kv in map)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    _participantsByCode[kv.Key] = new ParticipantCacheEntry { List = kv.Value, At = now };
                }
            }
        }

        internal static void MergeParticipants(Dictionary<string, List<LobbyParticipantName>> map)
        {
            CacheParticipants(map);
        }

        private static List<LobbyParticipantName> GetParticipants(string inviteCode)
        {
            if (string.IsNullOrEmpty(inviteCode)) return null;
            lock (_participantsLock)
            {
                ParticipantCacheEntry e;
                if (_participantsByCode.TryGetValue(inviteCode, out e) && e != null
                    && Time.realtimeSinceStartup - e.At <= ParticipantCacheTtlSeconds)
                {
                    return e.List;
                }
                return null;
            }
        }

        // 参与者展示名: 优先本地已知的 PCSR 昵称, 回退服务端下发的名字
        private static string ResolveLobbyName(LobbyParticipantName p)
        {
            string raw = string.IsNullOrEmpty(p.Name) ? "" : p.Name;
            string nick = PcsrDisplayName.Resolve(p.SteamId, raw);
            return string.IsNullOrEmpty(nick) ? raw : nick;
        }

        // 把参与者名单拼成 "A vs B" (两人是常态; 多人取前两位并加 +N)
        private static string FormatParticipantsVs(List<LobbyParticipantName> list)
        {
            if (list == null || list.Count == 0) return "";
            if (list.Count == 1) return ResolveLobbyName(list[0]);
            string first = ResolveLobbyName(list[0]);
            string second = ResolveLobbyName(list[1]);
            string vs = first + " vs " + second;
            if (list.Count > 2) vs += " +" + (list.Count - 2);
            return vs;
        }

        // 字体 -> 是否已确认能显示中文
        private static readonly Dictionary<TMP_FontAsset, bool> _cjkFontState = new Dictionary<TMP_FontAsset, bool>();
        private static readonly char[] _cjkProbes = { '中', '进', '行', '开', '放' };
        // 探测失败后的重试节流: 避免列表每次重绘都全量遍历字体资源
        private static float _cjkRetryAt;
        private const float CjkRetrySeconds = 2f;
        private static bool _cjkWarned;

        public static void Postfix(object row)
        {
            try
            {
                if (row == null) return;
                if (!ResolveFields(row.GetType())) return;

                RaceLobbyEntry entry = _rowEntry.GetValue(row) as RaceLobbyEntry;
                if (entry == null) return;

                TMP_Text title = _rowTitle.GetValue(row) as TMP_Text;
                TMP_Text detail = _rowDetail.GetValue(row) as TMP_Text;
                if (title != null) FixOverflow(title);
                if (detail != null) FixOverflow(detail);

                bool isPcsr = RoomMagicCodec.IsCurrentCsrMagicMs(entry.AutoEndMs);
                List<LobbyParticipantName> participants = GetParticipants(entry.InviteCode);
                string playersText = FormatParticipantsVs(participants);

                if (isPcsr && entry.Compatible)
                {
                    PcsrRuleFormat format;
                    int ascent;
                    bool rated;
                    PcsrPlaystyle playstyle;
                    RoomMagicCodec.ParseMagicAutoEndMs(entry.AutoEndMs, out format, out ascent, out rated, out playstyle);

                    if (title != null)
                    {
                        title.richText = false;
                        title.text = FitPlain(title, BuildTitle(entry, format, ascent, playstyle, playersText), 4f);
                    }
                    if (detail != null)
                    {
                        detail.richText = true;
                        detail.text = FitRich(detail, BuildDetail(rated, entry), 4f);
                    }
                }
                else
                {
                    // 原版/其他模组房间: 有参与者名单就换成双方 vs 展示, 否则保留原版标题
                    if (title != null)
                    {
                        title.richText = false;
                        string text = string.IsNullOrEmpty(playersText) ? title.text : playersText;
                        title.text = FitPlain(title, text, 4f);
                    }
                    if (detail != null)
                    {
                        detail.text = FitRich(detail, detail.text, 4f);
                    }
                }

                if (title != null) EnsureCjkFont(title);
                if (detail != null) EnsureCjkFont(detail);
            }
            catch
            {
                // 展示层补丁绝不能让原版渲染崩掉
            }
        }

        // Row 的私有字段只在第一次用时反射一次
        private static bool ResolveFields(Type rowType)
        {
            if (_fieldsResolved) return !_fieldsMissing;
            _fieldsResolved = true;
            try
            {
                _rowTitle = rowType.GetField("Title", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                _rowDetail = rowType.GetField("Detail", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                _rowEntry = rowType.GetField("Entry", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            }
            catch
            {
            }
            if (_rowTitle == null || _rowDetail == null || _rowEntry == null)
            {
                _fieldsMissing = true;
                PcsrLog.LogWarning("[PeakCSR] 大厅标识补丁: 未能反射到 Row 字段, 大厅行修复不会生效。");
                return false;
            }
            return true;
        }

        // Ellipsis + 中文 fallback 会生成空网格, 统一改 Overflow 后手工截断
        private static void FixOverflow(TMP_Text label)
        {
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.overflowMode = TextOverflowModes.Overflow;
            label.enableAutoSizing = false;
            label.margin = Vector4.zero;
        }

        // 赛制短名: 与赛制全名区分, 不用 "局 (难度)" 这种长句
        private static string ShortFormatName(PcsrRuleFormat format)
        {
            switch (format)
            {
                case PcsrRuleFormat.HardcoreAscent4:
                    return CsrLoc.T("format.short.hardcore");
                case PcsrRuleFormat.BiomeSprint:
                    return CsrLoc.T("format.short.sprint");
                default:
                    return CsrLoc.T("format.short.standard");
            }
        }

        // 标题: [玩法 ·] 赛制短名 · 难度短名 · 双方玩家 vs
        // 玩家段刻意放最后: 超宽时被省略的是它, 赛制与难度永远可见
        private static string BuildTitle(RaceLobbyEntry entry, PcsrRuleFormat format, int ascent, PcsrPlaystyle playstyle,
            string playersText)
        {
            string players = string.IsNullOrEmpty(playersText)
                ? (string.IsNullOrEmpty(entry.HostName) ? "?" : entry.HostName)
                : playersText;
            string playPrefix = playstyle == PcsrPlaystyle.PureBody
                ? (CsrLoc.T("playstyle.short.purebody") + " · ")
                : "";
            return playPrefix + ShortFormatName(format) + " · " + MatchNaming.GetAscentShortName(ascent) + " · " + players;
        }

        // 详情行: 完全替换原版长串, 只保留 PCSR 语义上的关键信息
        private static string BuildDetail(bool rated, RaceLobbyEntry entry)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(PcsrColors.WrapBold(PcsrColors.AccentBlue, "PCSR 1v1"));
            sb.Append(" · ");
            sb.Append(rated
                ? PcsrColors.Wrap(PcsrColors.Positive, CsrLoc.T("browse.pcsr.rated"))
                : PcsrColors.Wrap(PcsrColors.Muted, CsrLoc.T("browse.pcsr.unrated")));
            sb.Append(" · ");
            sb.Append(CsrLoc.T("browse.pcsr.noghost"));

            // 房主能改规则/开语音时, 这是玩家进房前唯一能看到的警讯
            if (entry.CustomRules > 0)
            {
                sb.Append(" · ");
                sb.Append(PcsrColors.Wrap(PcsrColors.Danger, CsrLoc.T("browse.pcsr.custom")));
            }
            if (entry.VoiceChat)
            {
                sb.Append(" · ");
                sb.Append(CsrLoc.T("browse.pcsr.voice"));
            }
            return sb.ToString();
        }

        // 纯文本按宽度截断, 超宽补省略号 (中文按 1.02em, ASCII 按 0.56em 估宽)
        private static string FitPlain(TMP_Text label, string raw, float reservePx)
        {
            if (label == null || string.IsNullOrEmpty(raw)) return raw ?? "";
            RectTransform rt = label.rectTransform;
            float avail = (rt != null ? rt.rect.width : 600f) - reservePx;
            if (avail <= 0f) return raw;
            float fontSize = label.fontSize > 0f ? label.fontSize : 16f;
            float cjkW = fontSize * 1.02f;
            float asciiW = fontSize * 0.56f;
            float used = 0f;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                float w = c > 0x2E80 ? cjkW : asciiW;
                if (used + w > avail)
                {
                    if (i <= 1) return "…";
                    return raw.Substring(0, i - 1) + "…";
                }
                used += w;
            }
            return raw;
        }

        // 富文本按可见字符宽度截断, 保留并正确闭合未完的 color / b 标签
        private static string FitRich(TMP_Text label, string raw, float reservePx)
        {
            if (label == null || string.IsNullOrEmpty(raw)) return raw ?? "";
            if (raw.IndexOf('<') < 0) return FitPlain(label, raw, reservePx);
            RectTransform rt = label.rectTransform;
            float avail = (rt != null ? rt.rect.width : 600f) - reservePx;
            if (avail <= 0f) return raw;
            float fontSize = label.fontSize > 0f ? label.fontSize : 16f;
            float cjkW = fontSize * 1.02f;
            float asciiW = fontSize * 0.56f;
            StringBuilder sb = new StringBuilder(raw.Length + 16);
            int openColors = 0;
            int openBolds = 0;
            float used = 0f;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '<')
                {
                    int close = raw.IndexOf('>', i + 1);
                    if (close > i)
                    {
                        string tag = raw.Substring(i, close - i + 1);
                        string lower = tag.ToLowerInvariant();
                        if (lower.StartsWith("<color")) openColors++;
                        else if (lower.StartsWith("</color")) openColors = Mathf.Max(0, openColors - 1);
                        else if (lower.StartsWith("<b>") || lower.StartsWith("<b ")) openBolds++;
                        else if (lower.StartsWith("</b")) openBolds = Mathf.Max(0, openBolds - 1);
                        sb.Append(tag);
                        i = close;
                        continue;
                    }
                }
                float w = c > 0x2E80 ? cjkW : asciiW;
                if (used + w > avail)
                {
                    sb.Append('…');
                    for (int k = 0; k < openBolds; k++) sb.Append("</b>");
                    for (int k = 0; k < openColors; k++) sb.Append("</color>");
                    return sb.ToString();
                }
                sb.Append(c);
                used += w;
            }
            return raw;
        }

        // 给详情字体补挂中文字体 fallback; 成功一次后对同一字体永久跳过
        private static void EnsureCjkFont(TMP_Text label)
        {
            if (label == null) return;
            TMP_FontAsset font = label.font;
            if (font == null) return;
            bool ok;
            if (_cjkFontState.TryGetValue(font, out ok))
            {
                if (ok) return;
            }
            if (Time.unscaledTime < _cjkRetryAt) return;
            ok = AttachCjkFallback(font);
            if (ok)
            {
                _cjkFontState[font] = true;
                try { label.ForceMeshUpdate(false, false); } catch { }
            }
            else
            {
                _cjkRetryAt = Time.unscaledTime + CjkRetrySeconds;
                if (!_cjkWarned)
                {
                    _cjkWarned = true;
                    string fonts = "";
                    try
                    {
                        TMP_FontAsset[] all = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
                        if (all != null)
                        {
                            for (int i = 0; i < all.Length; i++)
                            {
                                if (all[i] != null) fonts += all[i].name + ", ";
                            }
                        }
                    }
                    catch
                    {
                    }
                    PcsrLog.LogWarning("[PeakCSR] 大厅行字体缺少中文字形且未找到可挂载的中文字体 (detail font="
                        + font.name + ", 可用字体: " + fonts + ")。");
                }
            }
        }

        private static bool AttachCjkFallback(TMP_FontAsset font)
        {
            try
            {
                // 已有可用中文 (含 fallback 链) 就不再动
                if (font.HasCharacter('中', true, false)) return true;
                TMP_FontAsset[] all = Resources.FindObjectsOfTypeAll<TMP_FontAsset>();
                if (all == null || all.Length == 0) return false;
                if (font.fallbackFontAssetTable == null) font.fallbackFontAssetTable = new List<TMP_FontAsset>();
                bool added = false;
                for (int i = 0; i < all.Length; i++)
                {
                    TMP_FontAsset donor = all[i];
                    if (donor == null || ReferenceEquals(donor, font)) continue;
                    string name = donor.name.ToLowerInvariant();
                    if (name.Contains("icon") || name.Contains("emoji") || name.Contains("sprite")) continue;
                    if (!HasCjk(donor)) continue;
                    if (!font.fallbackFontAssetTable.Contains(donor))
                    {
                        font.fallbackFontAssetTable.Add(donor);
                    }
                    added = true;
                }
                if (!added) return false;
                font.ReadFontAssetDefinition();
                TMPro_EventManager.ON_FONT_PROPERTY_CHANGED(true, font);
                return font.HasCharacter('中', true, false);
            }
            catch
            {
                return false;
            }
        }

        // donor 是否含有中文: tryAddCharacter=true 才能让动态字库真正出字
        private static bool HasCjk(TMP_FontAsset donor)
        {
            for (int i = 0; i < _cjkProbes.Length; i++)
            {
                try
                {
                    if (donor.HasCharacter(_cjkProbes[i], false, true)) return true;
                }
                catch
                {
                }
            }
            return false;
        }
    }

    // 捕获大厅响应里的 participants 名单
    // RaceService.ParseLobbies 是私有静态解析器, 只吃原始 JSON 字符串;
    // 它的 DTO 不读 participants 字段, 这里在它返回后单独解析一份留给 FillRow 展示
    [HarmonyPatch(typeof(RaceService), "ParseLobbies")]
    public static class LobbyBrowserParticipantsCapturePatch
    {
        public static void Postfix(string __0)
        {
            try
            {
                var parsed = ParseParticipants(__0);
                LobbyBrowserRowRenderPatch.CacheParticipants(parsed);
                // 单源拉取时同步标记已知 PCSR 房号, 加速后续加入/观战路由
                if (parsed.Count > 0 && __0 != null && __0.IndexOf("1501", StringComparison.Ordinal) >= 0)
                {
                    try
                    {
                        JArray lobbies = JObject.Parse(__0)["lobbies"] as JArray;
                        if (lobbies != null)
                        {
                            for (int i = 0; i < lobbies.Count; i++)
                            {
                                JToken it = lobbies[i];
                                int ae = it != null && it["autoEndMs"] != null ? it["autoEndMs"].Value<int>() : 0;
                                string code = it != null && it["inviteCode"] != null ? it["inviteCode"].ToString() : "";
                                if (RoomMagicCodec.IsCurrentCsrMagicMs(ae)) RankedRelay.MarkPcsrRoom(code);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch
            {
            }
        }

        private static Dictionary<string, List<LobbyBrowserRowRenderPatch.LobbyParticipantName>> ParseParticipants(string json)
        {
            Dictionary<string, List<LobbyBrowserRowRenderPatch.LobbyParticipantName>> map =
                new Dictionary<string, List<LobbyBrowserRowRenderPatch.LobbyParticipantName>>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(json)) return map;
            JToken root = JToken.Parse(json);
            JArray lobbies = root["lobbies"] as JArray;
            if (lobbies == null) return map;
            for (int i = 0; i < lobbies.Count; i++)
            {
                JToken item = lobbies[i];
                if (item == null || item.Type != JTokenType.Object) continue;
                string code = item["inviteCode"] != null ? item["inviteCode"].ToString() : "";
                if (string.IsNullOrEmpty(code)) continue;
                List<LobbyBrowserRowRenderPatch.LobbyParticipantName> list = null;
                JArray arr = item["participants"] as JArray;
                if (arr != null)
                {
                    for (int j = 0; j < arr.Count; j++)
                    {
                        JToken p = arr[j];
                        if (p == null || p.Type != JTokenType.Object) continue;
                        string sid = p["steamId"] != null ? p["steamId"].ToString() : "";
                        string name = p["name"] != null ? p["name"].ToString() : "";
                        if (list == null) list = new List<LobbyBrowserRowRenderPatch.LobbyParticipantName>();
                        list.Add(new LobbyBrowserRowRenderPatch.LobbyParticipantName(sid, name));
                    }
                }
                if (list != null) map[code] = list;
            }
            return map;
        }
    }
}
