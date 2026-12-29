using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;
using TMPro;

namespace PeakCSR
{
    // 主播模式: 只改本地 HUD 上对手的 ID, 数据本体与战报上报一律不动
    //
    // 三个出口分工 (均只在 PCSR 房内生效):
    //   RaceHudOverlay.ShortName -> 悬浮面板每一行的名字 (唯一打名字的必经点)
    //   GhostNameTag.Create      -> 世界里幽灵头顶名牌
    //   NativeTimerPanel         -> 左上计时卡 "正在观战 X"
    // 别名按 (房号 + SteamId) 稳定: 同一间房内每人一个固定编号, 换房换号
    internal static class HudAlias
    {
        // 前缀走 i18n, 编号是四位稳定哈希
        private const string PrefixKey = "hud.alias.opponent";
        private const int AliasNumbers = 10000;

        // 当前房间 key 与它下面的别名表 (一房两人, 必须按人区分)
        private static string _roomKey;
        private static readonly Dictionary<string, string> _aliases = new Dictionary<string, string>(StringComparer.Ordinal);

        // 名字 -> SteamId 反查表, 每帧最多重建一次
        private static readonly Dictionary<string, string> _nameToSteamId = new Dictionary<string, string>(StringComparer.Ordinal);
        private static int _mapFrame = int.MinValue;

        // 本机名字每帧只取一次
        private static string _selfName;
        private static int _selfFrame = int.MinValue;

        public static bool Enabled
        {
            get
            {
                try
                {
                    Plugin p = Plugin.Instance;
                    return p != null && p.StreamerMode != null && p.StreamerMode.Value;
                }
                catch
                {
                    return false;
                }
            }
        }

        // 参赛端与观战端都要脱敏: 观战是主播最常用的场景; 回放中不启用主播别名
        public static bool ShouldAlias()
        {
            return Enabled && PcsrLiveRaceGate.IsPcsrRoom() && !ReplayPlaybackService.Active;
        }

        // 按选手身份取别名; 反查不到 SteamId 时退化为按名字做种子
        public static string ForPlayer(RaceInfo race, string name)
        {
            string seed = SteamIdOf(name);
            if (seed.Length == 0) seed = "name:" + (name ?? "");
            return ForSeed(race, seed);
        }

        private static string ForSeed(RaceInfo race, string seed)
        {
            string room = (race != null ? race.InviteCode : null) ?? "";
            if (room.Length == 0) room = "-";
            if (!string.Equals(room, _roomKey, StringComparison.Ordinal))
            {
                _roomKey = room;
                _aliases.Clear();
            }

            string alias;
            if (_aliases.TryGetValue(seed, out alias)) return alias;
            alias = BuildAlias(room + "|" + seed);
            _aliases[seed] = alias;
            return alias;
        }

        // FNV-1a: 自己算, 不吃 string.GetHashCode 的进程级随机化
        private static string BuildAlias(string key)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < key.Length; i++)
            {
                hash ^= key[i];
                hash *= 16777619u;
            }
            int number = (int)(hash % AliasNumbers);
            string prefix = CsrLoc.T(PrefixKey);
            // 兜底也走词典, 避免英文界面漏出中文
            if (string.IsNullOrEmpty(prefix)) prefix = "Scout";
            return prefix + "#" + number.ToString("D4", CultureInfo.InvariantCulture);
        }

        // 名字 -> SteamId, 走 RaceInfo.Participants 建表
        private static string SteamIdOf(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            EnsureMap();
            string id;
            if (_nameToSteamId.TryGetValue(name, out id)) return id;
            // 名字可能是 PCSR 昵称 (面板等处已替换过), 再按昵称反查一次
            foreach (KeyValuePair<string, string> kv in _nameToSteamId)
            {
                if (kv.Value.Length == 0) continue;
                if (string.Equals(PcsrDisplayName.Lookup(kv.Value), name, StringComparison.Ordinal))
                {
                    return kv.Value;
                }
            }
            return "";
        }

        private static void EnsureMap()
        {
            int frame = UnityEngine.Time.frameCount;
            if (frame == _mapFrame) return;
            _mapFrame = frame;
            _nameToSteamId.Clear();
            try
            {
                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race == null) return;
                List<RaceParticipant> list = race.Participants;
                for (int i = 0; i < list.Count; i++)
                {
                    RaceParticipant p = list[i];
                    if (p == null || string.IsNullOrEmpty(p.PlayerName)) continue;
                    // 同名玩家保留第一个, 极少见且不影响去标识
                    if (!_nameToSteamId.ContainsKey(p.PlayerName)) _nameToSteamId[p.PlayerName] = p.SteamId ?? "";
                }
            }
            catch { }
        }

        // 空名字交给原版显示"匿名", 不替换
        public static bool IsSelfName(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            string self = SelfName();
            if (self.Length > 0 && string.Equals(name, self, StringComparison.Ordinal)) return true;
            // 本机 PCSR 昵称也应视为本人名, 避免合成 RaceInfo 把参与者名字替换后失配
            string myId = PcsrLiveRaceGate.SelfSteamId;
            if (!string.IsNullOrEmpty(myId))
            {
                string myNick = PcsrDisplayName.Lookup(myId);
                if (!string.IsNullOrEmpty(myNick) && string.Equals(name, myNick, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        // 该名字是否属于本机玩家 (自己那一行不该被改成别名, 也不该被当成对手)
        public static bool IsSelfParticipant(RaceParticipant p)
        {
            if (p == null) return false;
            try { if (PcsrLiveRaceGate.IsSelf(p)) return true; }
            catch { }
            return IsSelfName(p.PlayerName);
        }

        // 每帧一次的展示名缓存
        private static readonly Dictionary<string, string> _displayCache = new Dictionary<string, string>(StringComparer.Ordinal);
        private static int _displayFrame = int.MinValue;
        private static RaceInfo _displayRace;

        private static void EnsureDisplayCache()
        {
            int frame = UnityEngine.Time.frameCount;
            RaceInfo race = PcsrLiveRaceGate.CurrentRace;
            if (frame == _displayFrame && ReferenceEquals(race, _displayRace)) return;

            _displayFrame = frame;
            _displayRace = race;
            _displayCache.Clear();
            if (race == null) return;

            try
            {
                List<RaceParticipant> list = race.Participants;
                for (int i = 0; i < list.Count; i++)
                {
                    RaceParticipant p = list[i];
                    if (p == null) continue;
                    string id = p.SteamId ?? "";
                    if (id.Length == 0 || _displayCache.ContainsKey(id)) continue;

                    // 缓存里没有昵称时顺手补拉一次 (每台玩家只会拉一次)
                    string nick = PcsrDisplayName.Lookup(id);
                    if (nick.Length == 0) EnsureNickname(id);
                    _displayCache[id] = nick.Length > 0 ? nick : (p.PlayerName ?? "");
                }
            }
            catch
            {
            }
        }

        // RANKED 的 PlayerName 来自 Photon 房间属性, 永远是 Steam 名
        // 展示层要求"PCSR 昵称优先", 所以这里把 Steam 名换成云端昵称
        // 只有在 PCSR 房内才替换, 普通 RANKED 局不受影响
        public static string PreferredName(RaceParticipant p)
        {
            if (p == null) return "";
            string steamName = p.PlayerName ?? "";
            string steamId = p.SteamId ?? "";
            if (steamId.Length == 0) return steamName;

            EnsureDisplayCache();
            string cached;
            if (_displayCache.TryGetValue(steamId, out cached) && !string.IsNullOrEmpty(cached)) return cached;
            return steamName;
        }

        // 参与者行的展示名: PCSR 昵称优先, 主播模式下对手再叠一层别名, 本人不脱敏
        public static string ResolveParticipantName(RaceParticipant p)
        {
            if (p == null) return "";
            string raw = p.PlayerName ?? "";
            if (raw.Length == 0) return "";
            bool self = IsSelfParticipant(p);
            string display = DisplayNameFor(raw, p.SteamId ?? "");
            if (string.IsNullOrEmpty(display)) display = raw;
            if (!self && ShouldAlias() && display.Length >= 2)
            {
                display = ForSeed(PcsrLiveRaceGate.CurrentRace, p.SteamId ?? display);
            }
            return display;
        }

        // 本机玩家自己的 PCSR 昵称; 没有昵称时返回空串
        public static string SelfNickname()
        {
            string steamId = "";
            try { steamId = SteamIdentity.GetSteamId64() ?? ""; }
            catch { }
            if (steamId.Length == 0) return "";

            string nick = PcsrDisplayName.Lookup(steamId);
            if (!string.IsNullOrEmpty(nick)) return nick;

            // 本机档案可能尚未同步: 主动请求一次, 下一帧就能拿到
            // 走 EnsureNickname 去重, 否则 HUD 每帧调用会重复打请求
            EnsureNickname(steamId);
            return "";
        }

        // 把一个 Steam 名映射成"该行真正该显示的名字"
        //
        // 与 ForDisplayName 的区别: 本人也参与替换 (用本地昵称),
        // 且不要求名字必须能在 Participants 里反查到 SteamId
        public static string DisplayNameFor(string name, string steamIdHint)
        {
            if (string.IsNullOrEmpty(name)) return name;

            // 本人优先: 本机昵称是唯一真值, 不该被 Steam 名盖掉
            if (IsSelfName(name))
            {
                string selfNick = SelfNickname();
                if (!string.IsNullOrEmpty(selfNick)) return selfNick;
                return name;
            }

            // 对手: 有 SteamId 就直接查, 比按名字反查可靠
            if (!string.IsNullOrEmpty(steamIdHint))
            {
                EnsureNickname(steamIdHint);
                string nick = PcsrDisplayName.Lookup(steamIdHint);
                if (!string.IsNullOrEmpty(nick)) return nick;
            }
            return ForDisplayName(name);
        }

        // 云端昵称缓存里还没有这个对手时补一次拉取, 让 HUD 在几秒内自动改对
        // 每个 SteamId 只请求一次, 失败也不重试 (HUD 每帧都会调用这里)
        private static readonly HashSet<string> _nickRequested = new HashSet<string>(StringComparer.Ordinal);

        public static void EnsureNickname(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            if (!_nickRequested.Add(steamId)) return;

            try
            {
                LadderSyncService svc = LadderSyncService.Instance;
                if (svc == null) return;
                // 失败就放弃, 不占着集合重试: 昵称缺失时回退 Steam 名已是合理降级
                svc.RequestProfile(steamId, null);
            }
            catch
            {
            }
        }

        // 只拿名字 (拿不到 SteamId) 的调用点: 按参与者反查对应玩家的展示名
        public static string ForDisplayName(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            try
            {
                // 本人名(Steam名或PCSR昵称)直接优先返回 PCSR 昵称
                if (IsSelfName(name))
                {
                    string selfNick = SelfNickname();
                    if (!string.IsNullOrEmpty(selfNick)) return selfNick;
                }

                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race == null) return name;
                List<RaceParticipant> list = race.Participants;
                for (int i = 0; i < list.Count; i++)
                {
                    RaceParticipant p = list[i];
                    if (p == null || p.IsSpectator) continue;
                    EnsureNickname(p.SteamId);
                    string nick = PcsrDisplayName.Lookup(p.SteamId);
                    if (string.IsNullOrEmpty(nick)) continue;
                    if (string.Equals(name, nick, StringComparison.Ordinal)) return nick;
                    string rawSteam = RawSteamNameOf(p);
                    if (!string.IsNullOrEmpty(rawSteam) && string.Equals(name, rawSteam, StringComparison.Ordinal))
                        return nick;
                    if (string.Equals(name, p.PlayerName, StringComparison.Ordinal)) return nick;
                }
            }
            catch
            {
            }
            return name;
        }

        // 本机 Steam 名优先; 取不到时回退到房里 SteamId 与本地一致的那一行
        private static string SelfName()
        {
            int frame = UnityEngine.Time.frameCount;
            if (frame == _selfFrame) return _selfName;
            _selfFrame = frame;

            string name = "";
            try { name = PlayerNameSanitizer.Current("") ?? ""; }
            catch { }

            if (name.Length == 0)
            {
                try
                {
                    RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                    if (race != null)
                    {
                        List<RaceParticipant> list = race.Participants;
                        for (int i = 0; i < list.Count; i++)
                        {
                            RaceParticipant p = list[i];
                            if (p != null && PcsrLiveRaceGate.IsSelf(p))
                            {
                                name = p.PlayerName ?? "";
                                break;
                            }
                        }
                    }
                }
                catch { }
            }

            _selfName = name;
            return name;
        }

        // 取参与者原始 Steam 名 (回放时合成 Participant.PlayerName 可能被我们改成 PCSR 昵称)
        public static string RawSteamNameOf(RaceParticipant p)
        {
            if (p == null) return "";
            try
            {
                if (ReplayPlaybackService.Active && ReplayPlaybackService.Instance != null
                    && ReplayPlaybackService.Instance.Tracks != null)
                {
                    var tracks = ReplayPlaybackService.Instance.Tracks;
                    for (int i = 0; i < tracks.Count; i++)
                        if (tracks[i] != null && string.Equals(tracks[i].SteamId, p.SteamId, StringComparison.Ordinal))
                            return tracks[i].PlayerName ?? "";
                }
            }
            catch { }
            return p.PlayerName ?? "";
        }

        // 把一段已拼好的文本里的对手真名换掉 (计时卡这类场景)
        //
        // 两步: 先把 Steam 名换成 PCSR 昵称, 再(主播模式下)把昵称换成别名
        public static string MaskText(string text, RaceInfo race)
        {
            if (string.IsNullOrEmpty(text) || race == null) return text;
            string masked = text;
            try
            {
                bool alias = ShouldAlias();
                List<RaceParticipant> list = race.Participants;
                for (int i = 0; i < list.Count; i++)
                {
                    RaceParticipant p = list[i];
                    if (p == null || p.IsSpectator) continue;
                    if (IsSelfParticipant(p))
                    {
                        // 自己的名字也要换成 PCSR 昵称, 只是不参与主播脱敏
                        string selfSteamName = RawSteamNameOf(p);
                        string selfNick = SelfNickname();
                        if (!string.IsNullOrEmpty(selfSteamName) && selfSteamName.Length >= 2
                            && !string.IsNullOrEmpty(selfNick)
                            && !string.Equals(selfSteamName, selfNick, StringComparison.Ordinal))
                        {
                            masked = MapRevealMask.ReplaceToken(masked, selfSteamName, selfNick);
                        }
                        continue;
                    }

                    EnsureNickname(p.SteamId);
                    string steamName = RawSteamNameOf(p);
                    string nick = PcsrDisplayName.Lookup(p.SteamId);
                    string display = !string.IsNullOrEmpty(nick) ? nick : steamName;

                    // 昵称替换: 文本里出现的是 Steam 名
                    if (!string.IsNullOrEmpty(steamName) && steamName.Length >= 2
                        && !string.Equals(steamName, display, StringComparison.Ordinal)
                        && !string.IsNullOrEmpty(display))
                    {
                        masked = MapRevealMask.ReplaceToken(masked, steamName, display);
                    }

                    if (!alias) continue;
                    if (string.IsNullOrEmpty(display) || display.Length < 2) continue;
                    masked = MapRevealMask.ReplaceToken(masked, display, ForSeed(race, p.SteamId ?? display));
                }
            }
            catch
            {
                return text;
            }
            return masked;
        }
    }

    // Race 悬浮面板每行的名字都从这个方法出来, 一个前缀就覆盖全部行
    // 签名里有默认参数 maxChars, 反射按参数名匹配, 只声明 name 即可
    [HarmonyPatch(typeof(RaceHudOverlay), "ShortName")]
    public static class RaceHudAliasPatch
    {
        public static void Prefix(ref string name)
        {
            try
            {
                if (!PcsrLiveRaceGate.IsPcsrRoom() && !ReplayPlaybackService.Active) return;
                // 先做昵称替换 (PCSR 房内与回放中所有玩家, 包含自己), 主播模式别名在此之上再覆盖
                bool self = HudAlias.IsSelfName(name);
                if (self)
                {
                    string selfNick = HudAlias.SelfNickname();
                    if (!string.IsNullOrEmpty(selfNick)) name = selfNick;
                }
                else
                {
                    name = HudAlias.ForDisplayName(name);
                }
                if (!HudAlias.ShouldAlias()) return;
                // 本人不脱敏: 必须在改名之前判定, 改名后 IsSelfName 会失配
                if (self) return;
                name = HudAlias.ForPlayer(PcsrLiveRaceGate.CurrentRace, name);
            }
            catch (Exception ex)
            {
                // HUD 每帧刷新, 确定性异常必须一次性输出
                if (DiagOnce.First("streamer.hudname"))
                {
                    PcsrLog.LogWarning("[PeakCSR] HUD 行名替换异常: " + DiagOnce.Describe(ex, "streamer.hudname"));
                }
            }
        }
    }

    // 幽灵头顶名牌: 观战视角下会显示对手真名
    [HarmonyPatch(typeof(GhostNameTag), "Create")]
    public static class GhostNameTagAliasPatch
    {
        public static void Prefix(ref string name)
        {
            try
            {
                if (!PcsrLiveRaceGate.IsPcsrRoom() && !ReplayPlaybackService.Active) return;
                bool self = HudAlias.IsSelfName(name);
                if (self)
                {
                    string selfNick = HudAlias.SelfNickname();
                    if (!string.IsNullOrEmpty(selfNick)) name = selfNick;
                }
                else
                {
                    name = HudAlias.ForDisplayName(name);
                }
                if (!HudAlias.ShouldAlias()) return;
                if (self) return;
                name = HudAlias.ForPlayer(PcsrLiveRaceGate.CurrentRace, name);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("streamer.ghostname"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 幽灵名牌替换异常: " + DiagOnce.Describe(ex, "streamer.ghostname"));
                }
            }
        }
    }

    // Live Race 排名面板
    //
    // 用 Postfix: 这里读不到局部变量, 按"行 -> SteamId -> 行文本"反查
    [HarmonyPatch(typeof(RaceBoardPanel), "RefreshRows")]
    public static class RaceBoardNamePatch
    {
        // Row 是 RaceBoardPanel 的私有嵌套类, 字段全部反射取
        private static System.Reflection.FieldInfo _steamIdField;
        private static System.Reflection.FieldInfo _nameField;
        private static System.Reflection.FieldInfo _rowsField;

        public static void Postfix(RaceBoardPanel __instance)
        {
            try
            {
                if (__instance == null) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom() && !ReplayPlaybackService.Active) return;

                if (_rowsField == null)
                {
                    _rowsField = AccessTools.Field(typeof(RaceBoardPanel), "_rows");
                }
                if (_rowsField == null) return;

                System.Collections.IEnumerable rows = _rowsField.GetValue(__instance) as System.Collections.IEnumerable;
                if (rows == null) return;

                foreach (object row in rows)
                {
                    if (row == null) continue;
                    if (_steamIdField == null) _steamIdField = AccessTools.Field(row.GetType(), "SteamId");
                    if (_nameField == null) _nameField = AccessTools.Field(row.GetType(), "Name");
                    if (_steamIdField == null || _nameField == null) return;

                    string steamId = _steamIdField.GetValue(row) as string;
                    TextMeshProUGUI name = _nameField.GetValue(row) as TextMeshProUGUI;
                    if (name == null) continue;

                    string raw = name.text;
                    if (string.IsNullOrEmpty(raw)) continue;

                    string replaced = ReplaceLeadingName(raw, steamId);
                    if (replaced != null && !string.Equals(raw, replaced, StringComparison.Ordinal))
                    {
                        name.text = replaced;
                    }
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("streamer.boardname"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 排名面板名字替换异常: " + DiagOnce.Describe(ex, "streamer.boardname"));
                }
            }
        }

        // 只替换行首那段名字, 保留 RANKED 自己拼的房主标记/死亡标记
        private static string ReplaceLeadingName(string raw, string steamId)
        {
            RaceParticipant p = null;
            try
            {
                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race != null && !string.IsNullOrEmpty(steamId))
                {
                    List<RaceParticipant> list = race.Participants;
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] != null && string.Equals(list[i].SteamId, steamId, StringComparison.Ordinal))
                        {
                            p = list[i];
                            break;
                        }
                    }
                }
            }
            catch { }

            string steamName = p != null ? (p.PlayerName ?? "") : "";
            if (!string.IsNullOrEmpty(steamName) && !raw.StartsWith(steamName, StringComparison.Ordinal))
                steamName = "";
            if (string.IsNullOrEmpty(steamName))
            {
                // p.PlayerName 可能已被替换为 PCSR 昵称, 而 UI 行里是缓存的 Steam 名: 按 Track/缓存里的 Steam 名兜底比对
                string steamRaw = FindRawSteamNameById(steamId);
                if (!string.IsNullOrEmpty(steamRaw) && raw.StartsWith(steamRaw, StringComparison.Ordinal))
                    steamName = steamRaw;
                else return null;
            }

            string display = HudAlias.DisplayNameFor(steamName, steamId);
            if (string.IsNullOrEmpty(display) || string.Equals(display, steamName, StringComparison.Ordinal))
            {
                // p.PlayerName 已是昵称时, 仍要检查当前行里写的是不是原始 Steam 名
                string nick = p != null ? PcsrDisplayName.Lookup(steamId) : "";
                if (p != null && string.Equals(steamName, nick, StringComparison.Ordinal))
                {
                    string rawSteam = FindRawSteamNameById(steamId);
                    if (!string.IsNullOrEmpty(rawSteam) && !string.Equals(rawSteam, steamName, StringComparison.Ordinal)
                        && raw.StartsWith(rawSteam, StringComparison.Ordinal))
                    {
                        return nick + raw.Substring(rawSteam.Length);
                    }
                }
                return null;
            }

            // 主播模式下再叠一层别名; 本人不脱敏, 否则自己会看到一串编号
            if (HudAlias.ShouldAlias() && !HudAlias.IsSelfName(steamName))
            {
                display = HudAlias.ForPlayer(PcsrLiveRaceGate.CurrentRace, steamName);
            }

            return display + raw.Substring(steamName.Length);
        }

        private static string FindRawSteamNameById(string steamId)
        {
            try
            {
                if (ReplayPlaybackService.Active && ReplayPlaybackService.Instance != null && ReplayPlaybackService.Instance.Tracks != null)
                {
                    var tracks = ReplayPlaybackService.Instance.Tracks;
                    for (int i = 0; i < tracks.Count; i++)
                        if (tracks[i] != null && string.Equals(tracks[i].SteamId, steamId, StringComparison.Ordinal))
                            return tracks[i].PlayerName;
                }
            }
            catch { }
            return "";
        }
    }

    // 观战提示条
    [HarmonyPatch(typeof(SpectatorService), "HintText")]
    public static class SpectatorHintNamePatch
    {
        // FollowName 是只读属性, 取它的后备字段
        private static System.Reflection.FieldInfo _followNameField;

        public static void Postfix(ref string __result)
        {
            try
            {
                if (string.IsNullOrEmpty(__result)) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;

                if (_followNameField == null)
                {
                    _followNameField = AccessTools.Field(typeof(SpectatorService), "<FollowName>k__BackingField");
                }
                SpectatorService svc = SpectatorService.Instance;
                if (svc == null || _followNameField == null) return;

                string follow = _followNameField.GetValue(svc) as string;
                if (string.IsNullOrEmpty(follow)) return;

                string display = HudAlias.DisplayNameFor(follow, SteamIdOfName(follow));
                if (string.IsNullOrEmpty(display) || string.Equals(display, follow, StringComparison.Ordinal)) return;

                // 文本里出现的是 FollowName 原串, 用独立词替换避免误伤
                string masked = MapRevealMask.ReplaceToken(__result, follow, display);
                if (HudAlias.ShouldAlias()) masked = HudAlias.MaskText(masked, PcsrLiveRaceGate.CurrentRace);
                __result = masked;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("streamer.spectatehint"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战提示名字替换异常: " + DiagOnce.Describe(ex, "streamer.spectatehint"));
                }
            }
        }

        // FollowName 只有名字没有 SteamId, 借参与者表反查一次
        private static string SteamIdOfName(string name)
        {
            try
            {
                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race == null) return "";
                List<RaceParticipant> list = race.Participants;
                for (int i = 0; i < list.Count; i++)
                {
                    RaceParticipant p = list[i];
                    if (p == null || string.IsNullOrEmpty(p.PlayerName)) continue;
                    if (string.Equals(p.PlayerName, name, StringComparison.Ordinal)) return p.SteamId ?? "";
                }
            }
            catch { }
            return "";
        }
    }

    // 左上计时卡的 "观战中" / "切换回自己" 两处都会拼上观战对象的名字
    // 文本已由 RANKED 拼好, 只能按真名替换成别名
    [HarmonyPatch(typeof(NativeTimerPanel), "RefreshContent")]
    public static class TimerPanelAliasPatch
    {
        private static AccessTools.FieldRef<NativeTimerPanel, TextMeshProUGUI> _metaLabel;
        private static string _lastRaw;
        private static string _lastMasked;
        private static string _lastRoomCode;
        private static bool _lastAlias;

        public static void Postfix(NativeTimerPanel __instance)
        {
            try
            {
                if (__instance == null) return;
                // 昵称替换在 PCSR 房内与回放中都生效; 主播别名由 HudAlias.ShouldAlias() 自行排除回放
                if (!PcsrLiveRaceGate.IsPcsrRoom() && !ReplayPlaybackService.Active) return;

                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race == null) return;

                TextMeshProUGUI label = MetaLabel(__instance);
                if (label == null) return;

                string raw = label.text;
                if (string.IsNullOrEmpty(raw)) return;

                string masked = _lastMasked;
                string code = race.InviteCode;
                if (!string.Equals(raw, _lastRaw, StringComparison.Ordinal) || masked == null
                    || _lastRoomCode != code || _lastAlias != HudAlias.Enabled)
                {
                    masked = HudAlias.MaskText(raw, race);
                    _lastRaw = raw;
                    _lastMasked = masked;
                    _lastRoomCode = code;
                    _lastAlias = HudAlias.Enabled;
                }
                if (masked != null && !string.Equals(raw, masked, StringComparison.Ordinal))
                {
                    if (label.text != masked) label.text = masked;
                }
            }
            catch (Exception ex)
            {
                // 计时卡每帧刷新, 确定性异常必须一次性输出
                if (DiagOnce.First("streamer.timer"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 计时卡名字替换异常: " + DiagOnce.Describe(ex, "streamer.timer"));
                }
            }
        }

        private static TextMeshProUGUI MetaLabel(NativeTimerPanel inst)
        {
            if (_metaLabel == null)
            {
                _metaLabel = AccessTools.FieldRefAccess<NativeTimerPanel, TextMeshProUGUI>("_metaLabel");
            }
            return _metaLabel(inst);
        }
    }
}
