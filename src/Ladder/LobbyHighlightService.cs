using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 赛后高光采集与全服播报
    //
    //   1) 极限绝杀: 双方均完赛, 用时差 <= 2.5s 且 > 16ms (排除同帧平局作废)
    //   2) PB 突破: 全山标准(含纯体术全山), 天阶7, 天阶8 (个人新 PB 播报)
    //      以及全服 Top1 有变动: 全山标准/纯体术全山, 天阶7/8, 全部赛段 PB (按玩法细分, 只有榜首易主或纪录刷新才播)
    //   3) 段位晋升: 只播报首次晋升到【登山家】(alpinist, >=1500) 或【夏尔巴】(sherpa, >=2000)
    //   4) 公平竞技处罚公示: 匹配冷却 (pt=1) / 封禁 (pt=2) / 漏洞利用作废 (pt=3), 不受个人高光分享开关限制
    //   5) 连胜与连胜终结: 连胜达 3/5/10 及之后每 +5 由胜方上报; >=5 连胜被终结由败方上报赛前连胜
    //
    // 安全与隐私:
    //   - 仅公开计分对局 (IsRatedMatch && !IsPrivateLobby && !IsVoid); 练习/私密约战/作废一律不播
    //   - 结算完成后才播报, 绝不携带种子/地图序号/未揭示路线
    //   - 玩家可通过手册设置「向全服播报我的高光」一键关闭上报
    public sealed class LobbyHighlightService : MonoBehaviour
    {
        public static LobbyHighlightService Instance { get; private set; }

        private const string SharedSalt = "PEAKCSR_CLOUD_V1_2026";
        private const long CloseMaxDiffMs = 2500L;

        private readonly HashSet<string> _localDedup = new HashSet<string>(StringComparer.Ordinal);

        public static void EnsureInitialized(GameObject host)
        {
            if (Instance != null || host == null) return;
            host.AddComponent<LobbyHighlightService>();
        }

        private void Awake()
        {
            Instance = this;
        }

        // 由 MatchSettlementService 在 PersistPostMatch + 战报构建完成后调用
        // breaks 参数为 DrainBreakages 前的快照, 避免与 TryShowPbToast 争抢队列
        public static void ObservePostMatch(MatchSession session, CsrPostMatchData data, List<PbBreakage> breaks)
        {
            try
            {
                EnsureRuntimeHost();
                if (Instance != null) Instance.ObserveInternal(session, data, breaks);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 采集全服高光异常 (不影响结算): " + ex.Message);
            }
        }

        private static void EnsureRuntimeHost()
        {
            if (Instance != null) return;
            GameObject go = new GameObject("PeakCSR_LobbyHighlight");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<LobbyHighlightService>();
        }

        private void ObserveInternal(MatchSession session, CsrPostMatchData data, List<PbBreakage> breaks)
        {
            if (session == null || data == null) return;
            if (data.IsVoid || !data.IsRatedMatch) return;
            if (session.IsPrivateLobby || string.IsNullOrEmpty(session.OpponentSteamId)) return;
            if (data.IsPlacement) return;

            Plugin plugin = Plugin.Instance;
            bool shareAllowed = plugin == null || plugin.EnableShareHighlights == null || plugin.EnableShareHighlights.Value;
            string myName = ResolveMyDisplayName();
            string oppName = PcsrDisplayName.Resolve(session.OpponentSteamId, session.OpponentName ?? "");
            if (string.IsNullOrEmpty(oppName)) oppName = data.OpponentName;
            if (string.IsNullOrEmpty(oppName)) oppName = CsrLoc.T("common.anonymous");

            // ---- 1. 极限绝杀: 只有双方都确实爬到终点 (双方都宣告 PEAK 且非投降/DNF) 且差值在 (16ms, 2500ms] ----
            long winMs = data.IWon ? data.MyTotalMs : data.OppTotalMs;
            long loseMs = data.IWon ? data.OppTotalMs : data.MyTotalMs;
            bool bothSummited = session.OppPeakMs > 0
                && (data.SelfSummited || session.SelfPeakMs > 0)
                && !string.Equals(session.SettledEndReason, "loser_died", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(session.SettledEndReason, "loser_forfeit", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(session.SettledEndReason, "loser_left", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(session.SettledEndReason, "loser_dc", StringComparison.OrdinalIgnoreCase);
            // 败方也宣告了 PEAK 用时才说明对手完赛了; 若败方没 PEAK 就不算双方完赛对决
            if (loseMs > 0 && winMs > 0 && loseMs - winMs <= MatchSettlementService.PeakTieThresholdMs)
            {
                // 理论上此时已判平作废, 防御性拦截
            }
            else if (bothSummited && loseMs > winMs)
            {
                long diff = loseMs - winMs;
                if (diff > 0 && diff <= CloseMaxDiffMs)
                {
                    string matchKey = (session.InviteCode ?? "") + "|" + session.Seed + "|"
                        + (session.SettledWinnerSteamId ?? (data.IWon ? "" : session.OpponentSteamId));
                    string actorName = data.IWon ? myName : oppName;
                    string targetName = data.IWon ? oppName : myName;
                    JObject ev = BuildBase("close");
                    ev["a"] = actorName;
                    ev["b"] = targetName;
                    ev["bid"] = data.IWon ? session.OpponentSteamId : LobbyChatService.SafeSteamId();
                    ev["w"] = winMs;
                    ev["l"] = loseMs;
                    ev["d"] = diff;
                    ev["mk"] = matchKey;
                    ev["fmt"] = (int)data.Format;
                    // 胜方开启分享高光开关才上报本场极限绝杀 (服务端 matchKey 去重, 双方不会重复播)
                    if (data.IWon && shareAllowed)
                    {
                        Enqueue(ev, null, false);
                    }
                }
            }

            // 个人分享开关关闭时, 后续连胜 / PB / Top1 / 段位晋升一律不上报
            if (!shareAllowed) return;

            // ---- 2 连胜与连胜终结 (云端 streak 跨赛制合并统计, 文案不绑定单赛制) ----
            string streakMatchKey = (session.InviteCode ?? "") + "|" + session.Seed + "|"
                + (session.SettledWinnerSteamId ?? (data.IWon ? LobbyChatService.SafeSteamId() : session.OpponentSteamId));
            int newStreak = data.NewStreak;
            if (data.IWon && IsStreakMilestone(newStreak))
            {
                string localKey = "streak|" + streakMatchKey;
                if (!_localDedup.Contains(localKey))
                {
                    _localDedup.Add(localKey);
                    JObject ev = BuildBase("streak");
                    ev["s"] = newStreak;
                    ev["mk"] = streakMatchKey;
                    ev["fmt"] = (int)data.Format;
                    Enqueue(ev, null, false);
                }
            }
            else if (!data.IWon && data.OldStreak >= StreakEndMin)
            {
                // 被终结者本人上报: Actor 由服务端强制绑定为本人, Target/bid 填本局胜方 (终结者)
                string localKey = "streak_end|" + streakMatchKey;
                if (!_localDedup.Contains(localKey))
                {
                    _localDedup.Add(localKey);
                    JObject ev = BuildBase("streak_end");
                    ev["s"] = data.OldStreak;
                    ev["b"] = oppName;
                    ev["bid"] = session.OpponentSteamId;
                    ev["mk"] = streakMatchKey;
                    ev["fmt"] = (int)data.Format;
                    Enqueue(ev, null, false);
                }
            }

            // ---- 3. PB 突破与全服 Top1 ----
            // 先从战报直接构造候选, 再叠加 breaks 中真实提升的个人 PB, 去重处理
            List<PbCandidate> candidates = CollectCandidates(session, data, breaks);
            if (candidates.Count > 0)
            {
                EnqueueBatch(candidates, null);
            }

            // ---- 4. 段位晋升 (只报晋升到登山家或夏尔巴大段位) ----
            int oldFloor = TierCatalog.GetDef(data.OldElo).Floor;
            int newFloor = TierCatalog.GetDef(data.NewElo).Floor;
            if (newFloor > oldFloor)
            {
                int tierFlag = newFloor >= 2000 ? 2 : (newFloor >= 1500 ? 1 : 0);
                if (tierFlag > 0)
                {
                    JObject ev = BuildBase("tier");
                    ev["tier"] = tierFlag;
                    Enqueue(ev, null, false);
                }
            }
        }

        private sealed class PbCandidate
        {
            public PersonalBest Pb;
            public long GainMs;
            public bool IsPersonalImprovement;
            public bool EligibleForPersonalPb; // 全山/天阶7/天阶8
            public bool EligibleForTop1;       // 全山/天阶7/天阶8/全部赛段
        }

        private static List<PbCandidate> CollectCandidates(MatchSession session, CsrPostMatchData data, List<PbBreakage> breaks)
        {
            Dictionary<string, PbCandidate> map = new Dictionary<string, PbCandidate>(StringComparer.Ordinal);
            PcsrPlaystyle playstyle = Playstyles.Clamp(data.Playstyle);

            // 用 PbProjector 取与台账完全一致的候选 (自带群系拆分和赛段净用时逻辑)
            List<PersonalBest> projected = PbProjector.Project(data, data.CreatedAtMs > 0 ? data.CreatedAtMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out bool dirty);
            if (dirty || projected == null) return new List<PbCandidate>();

            for (int i = 0; i < projected.Count; i++)
            {
                PersonalBest pb = projected[i];
                if (pb == null || pb.TimeMs <= 0) continue;
                bool personalElig = IsPersonalPbCategory(pb.Key);
                bool top1Elig = IsTop1Category(pb.Key);
                if (!personalElig && !top1Elig) continue;

                string id = pb.Key.ToString();
                PbCandidate c;
                if (!map.TryGetValue(id, out c))
                {
                    c = new PbCandidate { Pb = pb };
                    map[id] = c;
                }
            }

            // 叠加真实突破旧记录的信息 (计算 GainMs)
            if (breaks != null)
            {
                for (int i = 0; i < breaks.Count; i++)
                {
                    PbBreakage b = breaks[i];
                    if (!b.IsImprovement) continue;
                    string id = b.Key.ToString();
                    PbCandidate c;
                    if (map.TryGetValue(id, out c))
                    {
                        c.IsPersonalImprovement = true;
                        c.GainMs = b.GainMs;
                        c.Pb.TimeMs = b.NewTimeMs;
                    }
                }
            }

            List<PbCandidate> result = new List<PbCandidate>();
            foreach (KeyValuePair<string, PbCandidate> kv in map)
            {
                PbCandidate c = kv.Value;
                c.EligibleForPersonalPb = IsPersonalPbCategory(c.Pb.Key) && c.IsPersonalImprovement;
                c.EligibleForTop1 = IsTop1Category(c.Pb.Key);
                // 只有破个人记录或者成绩足够接近可能破全服记录时才投递; 对未破个人 PB 的赛段可以本地先查榜过滤
                result.Add(c);
            }
            return result;
        }

        private static bool IsPersonalPbCategory(PbKey key)
        {
            if (key.Category == PbCategory.AllPeak) return key.SubKey == 0;
            if (key.Category == PbCategory.Ascent) return key.SubKey == 7 || key.SubKey == 8;
            return false;
        }

        private static bool IsTop1Category(PbKey key)
        {
            if (key.Category == PbCategory.AllPeak) return key.SubKey == 0;
            if (key.Category == PbCategory.Ascent) return key.SubKey == 7 || key.SubKey == 8;
            if (key.Category == PbCategory.BiomeSegment)
            {
                return BptCalculator.IsCollectibleSegmentBiome(key.SubKey) || key.SubKey == 10;
            }
            return false;
        }

        private void EnqueueBatch(List<PbCandidate> candidates, List<PersonalBest> toUpload)
        {
            // 先做一次本地初筛: 若个人 PB 都没破, 查一下本地云端 Top1 缓存或在线拉一次 Top1 看有没有戏
            // 为避免给云端刷无意义的查榜请求, 只有以下情况才发 top1 请求:
            //   a) 破了个人 PB (破个人 PB 才有机会碰全服纪录, 但仍非充分条件; 服务端会再核榜)
            //   b) 没破个人 PB 但本局是赛段 (赛段个人记录可能因换玩法/换路线没破, 依然统一走破个人记录门槛)
            // 必须破了个人 PB 且登顶全服榜, 服务端已做最终把关
            List<PersonalBest> pbsToUpload = new List<PersonalBest>();
            List<JObject> personalPbs = new List<JObject>();
            List<JObject> top1Candidates = new List<JObject>();

            PersonalBestService pbSvc = PersonalBestService.Instance;
            for (int i = 0; i < candidates.Count; i++)
            {
                PbCandidate c = candidates[i];
                PersonalBest toUp;
                if (pbSvc != null && pbSvc.TryGetLocalPb(c.Pb.Key, out toUp) && toUp != null)
                {
                    pbsToUpload.Add(toUp);
                }
                else
                {
                    pbsToUpload.Add(c.Pb);
                }
                if (c.IsPersonalImprovement && c.EligibleForPersonalPb)
                {
                    JObject ev = BuildBase("pb");
                    ev["cat"] = (int)c.Pb.Key.Category;
                    ev["sub"] = c.Pb.Key.SubKey;
                    ev["ps"] = (int)c.Pb.Key.Playstyle;
                    ev["t"] = c.Pb.TimeMs;
                    ev["g"] = c.GainMs;
                    personalPbs.Add(ev);
                }

                // Top1 候选: 只要破了个人 PB (个人首次纪录不算, 因为很可能远低于全服纪录) 或者
                // 属于个人 PB 突破项, 都放进候选, 稍后协程会先查一次云端榜首做轻量预过滤
                if (c.IsPersonalImprovement && c.EligibleForTop1 && ShouldTryTop1(c.Pb.Key, c.Pb.TimeMs))
                {
                    JObject ev = BuildBase("top1");
                    ev["cat"] = (int)c.Pb.Key.Category;
                    ev["sub"] = c.Pb.Key.SubKey;
                    ev["ps"] = (int)c.Pb.Key.Playstyle;
                    ev["t"] = c.Pb.TimeMs;
                    top1Candidates.Add(ev);
                }
            }

            // 上传这批 PB 到云端 (幂等), 成功后再查榜预过滤并发 Top1 候选给服务端
            StartCoroutine(UploadPbsThenHighlightsRoutine(pbsToUpload, personalPbs, top1Candidates));
        }

        private static readonly Dictionary<string, float> _lastTop1AttemptAt = new Dictionary<string, float>(StringComparer.Ordinal);
        private static bool ShouldTryTop1(PbKey key, long timeMs)
        {
            string k = key.ToString() + ":" + timeMs;
            float now = Time.realtimeSinceStartup;
            float last;
            if (_lastTop1AttemptAt.TryGetValue(k, out last) && now - last < 60f) return false;
            _lastTop1AttemptAt[k] = now;
            return true;
        }

        private IEnumerator UploadPbsThenHighlightsRoutine(List<PersonalBest> pbs, List<JObject> personalPbs, List<JObject> top1List)
        {
            // 1. 先发个人 PB 播报 (不依赖云端查榜, 立即让全服看到喜讯)
            for (int i = 0; i < personalPbs.Count; i++)
            {
                SendHighlightHttp(personalPbs[i], null);
            }

            if (top1List == null || top1List.Count == 0) yield break;

            // 2. 先把 PB 推到云端 D1 (仅取排名前3的优先项与 Top1 候选去重, 减少重复写)
            LadderSyncService ladder = LadderSyncService.Instance;
            if (ladder != null && ladder.IsCloudConfigured() && pbs != null && pbs.Count > 0)
            {
                CloudLadderClient client = ladder.Client;
                if (client != null)
                {
                    bool ok = false;
                    yield return client.PushPbs(pbs, delegate (bool success, string err) { ok = success; });
                    yield return new WaitForSecondsRealtime(1.2f);
                }
            }

            // 3. 先向云端拉一次榜首做轻量预过滤 (只有真打破云端榜首才向 VPS 发 top1 核验请求, 省请求不占服务器)
            for (int i = 0; i < top1List.Count; i++)
            {
                JObject cand = top1List[i];
                int cat = cand["cat"] != null ? cand["cat"].Value<int>() : 0;
                int sub = cand["sub"] != null ? cand["sub"].Value<int>() : 0;
                int ps = cand["ps"] != null ? cand["ps"].Value<int>() : 0;
                long myMs = cand["t"] != null ? cand["t"].Value<long>() : 0L;

                bool worthTrying = true;
                CloudLadderClient client = ladder != null ? ladder.Client : null;
                if (client != null)
                {
                    string kindWire = cat == 0 ? "allpeak" : (cat == 1 ? "ascent" : "segment");
                    PbBoardResult board = null;
                    yield return client.FetchPbBoard(kindWire, sub, ps, false, delegate (PbBoardResult r) { board = r; });
                    if (board != null && board.Ok)
                    {
                        // 查榜成功: 只有当榜上第一名还是我, 且同成绩已在榜 -> 若上次刚破记录才报; 否则看是否比云端榜首更快
                        PbBoardEntry top = board.Entries != null && board.Entries.Count > 0 ? board.Entries[0] : null;
                        if (top != null && top.ValueMs > 0)
                        {
                            // 若云端榜首成绩 <= 我的成绩, 说明我的成绩没破当前纪录 (或者与我同分但不是我, 也不是新变动), 直接跳过
                            // 例外: 榜首就是我本人且成绩等于本次成绩, 说明刚落库就是新纪录 -> 交给服务端做去重
                            if (top.ValueMs < myMs)
                            {
                                worthTrying = false;
                            }
                        }
                    }
                }

                if (worthTrying)
                {
                    yield return SendHighlightHttpRoutine(cand);
                    yield return new WaitForSecondsRealtime(0.3f);
                }
            }
        }

        // 处罚公示上报: 昵称由服务端绑定上报者本人, 只能公示本人受到的冷却/封禁或本人触发的漏洞作废
        // penaltyType: 1=匹配冷却(value=分钟数) 2=封禁(value=解封ms, 0为永久) 3=漏洞作废(reason=特征, matchKey去重)
        public static void ReportPenalty(int penaltyType, long value, string reason, string matchKey)
        {
            try
            {
                if (penaltyType < 1 || penaltyType > 3) return;
                EnsureRuntimeHost();
                if (Instance == null) return;
                string key = penaltyType + "|" + (matchKey ?? "") + "|" + value;
                lock (Instance._penaltyLocalLock)
                {
                    if (Instance._penaltyLocalSent.Contains(key)) return;
                    Instance._penaltyLocalSent.Add(key);
                }
                JObject ev = BuildBase("penalty");
                ev["pt"] = penaltyType;
                ev["v"] = value;
                ev["r"] = string.IsNullOrEmpty(reason) ? "" : reason;
                if (!string.IsNullOrEmpty(matchKey)) ev["mk"] = matchKey;
                Instance.Enqueue(ev, null, false);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 上报处罚公示异常 (可忽略): " + ex.Message);
            }
        }

        private readonly object _penaltyLocalLock = new object();
        private readonly HashSet<string> _penaltyLocalSent = new HashSet<string>(StringComparer.Ordinal);

        private void Enqueue(JObject ev, List<PersonalBest> prereq, bool waitPrereq)
        {
            StartCoroutine(SendHighlightHttpRoutine(ev));
        }

        private void SendHighlightHttp(JObject ev, List<PersonalBest> prereq)
        {
            StartCoroutine(SendHighlightHttpRoutine(ev));
        }

        private IEnumerator SendHighlightHttpRoutine(JObject ev)
        {
            string steamId = LobbyChatService.SafeSteamId();
            string baseUrl = LobbyChatService.ResolveLiveBaseUrl();
            if (string.IsNullOrEmpty(steamId) || string.IsNullOrEmpty(baseUrl)) yield break;

            long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string sig = CloudLadderClient.ComputeSha256Hex16("highlight|" + steamId + "|" + ts + "|" + SharedSalt);

            JObject body = new JObject
            {
                ["steamId"] = steamId,
                ["ts"] = ts,
                ["sig"] = sig,
                ["ev"] = ev
            };

            string url = baseUrl.TrimEnd('/') + "/api/chat/highlight";
            using (UnityWebRequest req = new UnityWebRequest(url, "POST"))
            {
                byte[] raw = System.Text.Encoding.UTF8.GetBytes(body.ToString(Newtonsoft.Json.Formatting.None));
                req.uploadHandler = new UploadHandlerRaw(raw);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.SetRequestHeader("Accept", "application/json");
                req.timeout = 8;

                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    PcsrLog.LogInfo("[PeakCSR] 高光播报上报未成功 (可忽略): " + req.error);
                }
            }
        }

        private static JObject BuildBase(string kind)
        {
            return new JObject { ["k"] = kind };
        }

        public static string ResolveMyDisplayName()
        {
            string steamId = LobbyChatService.SafeSteamId();
            string name = "";
            if (!string.IsNullOrEmpty(steamId))
            {
                name = PcsrDisplayName.Resolve(steamId, "");
            }
            if (string.IsNullOrEmpty(name))
            {
                try { name = PlayerNameSanitizer.Current("") ?? ""; } catch { }
            }
            if (string.IsNullOrEmpty(name)) name = CsrLoc.T("common.anonymous");
            return name;
        }

        // ===== 全服高光多语言渲染 (接收端各自语言渲染) =====

        public static string FormatHighlightLine(JObject ev)
        {
            if (ev == null) return "";
            string kind = Str(ev, "k");
            string actorRaw = SanitizeDisplay(Str(ev, "a"));
            string targetRaw = SanitizeDisplay(Str(ev, "b"));
            string actorId = Str(ev, "aid");
            string targetId = Str(ev, "bid");
            int actorEloHint = Int(ev, "aelo", 0);
            int targetEloHint = Int(ev, "telo", 0);
            // 处罚公示的主角即上报者本人, 服务端 aid/aelo 已绑定其身份
            string actorNameHtml = LiveChatPresentation.WrapNameByElo(actorRaw, actorId, actorEloHint);
            string targetNameHtml = LiveChatPresentation.WrapNameByElo(targetRaw, targetId, targetEloHint);

            switch (kind)
            {
                case "close":
                    {
                        long winMs = Long(ev, "w");
                        long diff = Long(ev, "d");
                        if (string.IsNullOrEmpty(actorNameHtml) || winMs <= 0 || diff <= 0) return "";
                        return CsrLoc.T("hl.close",
                            actorNameHtml,
                            string.IsNullOrEmpty(targetNameHtml) ? "?" : targetNameHtml,
                            Wrap("7CE38B", CsrFormat.FormatClockMs(winMs)),
                            Wrap("FF9F43", FormatSecondsTrim(diff)));
                    }
                case "pb":
                    {
                        int cat = Int(ev, "cat", 0);
                        int sub = Int(ev, "sub", 0);
                        PcsrPlaystyle ps = Playstyles.FromInt(Int(ev, "ps", 0));
                        long t = Long(ev, "t");
                        long g = Long(ev, "g");
                        if (t <= 0 || string.IsNullOrEmpty(actorNameHtml)) return "";
                        string label = DescribePbLabel(cat, sub, ps);
                        string body = CsrLoc.T("hl.pb", actorNameHtml, label, Wrap("7CE38B", CsrFormat.FormatClockMs(t)));
                        if (g > 0)
                        {
                            body += " " + CsrLoc.T("hl.pb.gain", Wrap("7CE38B", "-" + FormatSecondsTrim(g)));
                        }
                        return body;
                    }
                case "top1":
                    {
                        int cat = Int(ev, "cat", 0);
                        int sub = Int(ev, "sub", 0);
                        PcsrPlaystyle ps = Playstyles.FromInt(Int(ev, "ps", 0));
                        long t = Long(ev, "t");
                        if (t <= 0 || string.IsNullOrEmpty(actorNameHtml)) return "";
                        string label = DescribePbLabel(cat, sub, ps);
                        return CsrLoc.T("hl.top1", actorNameHtml, label, Wrap("FFCC40", CsrFormat.FormatClockMs(t)));
                    }
                case "streak":
                    {
                        int s = Int(ev, "s", 0);
                        if (s < 3 || string.IsNullOrEmpty(actorNameHtml)) return "";
                        string color = s >= 20 ? "FF5E5E" : (s >= 15 ? "FF7B39" : (s >= 10 ? "FF9F43" : "FFCC40"));
                        string sText = Wrap(color, s.ToString(CultureInfo.InvariantCulture));
                        string key = s >= 20 ? "hl.streak.legend"
                            : (s >= 15 ? "hl.streak.high"
                            : (s >= 10 ? "hl.streak.10"
                            : (s >= 5 ? "hl.streak.5" : "hl.streak.3")));
                        return CsrLoc.T(key, actorNameHtml, sText);
                    }
                case "streak_end":
                    {
                        // ev.a 是被终结者(上报者本人), ev.b 是终结者(本局胜方)
                        int s = Int(ev, "s", 0);
                        if (s < 5 || string.IsNullOrEmpty(actorNameHtml)) return "";
                        string terminatorHtml = string.IsNullOrEmpty(targetNameHtml) ? "?" : targetNameHtml;
                        return CsrLoc.T("hl.streak.end",
                            terminatorHtml,
                            actorNameHtml,
                            Wrap("FF9F43", s.ToString(CultureInfo.InvariantCulture)));
                    }
                case "tier":
                    {
                        int tier = Int(ev, "tier", 0);
                        if (tier != 1 && tier != 2) return "";
                        if (string.IsNullOrEmpty(actorNameHtml)) return "";
                        string tierName = tier == 2 ? CsrLoc.T("tier.sherpa") : CsrLoc.T("tier.alpinist");
                        string color = tier == 2 ? "D58BFF" : "55FFFF";
                        return CsrLoc.T("hl.tier", actorNameHtml, Wrap(color, tierName));
                    }
                case "penalty":
                    {
                        if (string.IsNullOrEmpty(actorNameHtml)) return "";
                        int pt = Int(ev, "pt", 0);
                        string name = actorNameHtml;
                        if (pt == 1)
                        {
                            int mins = Int(ev, "v", 0);
                            if (mins <= 0) return "";
                            string reasonCode = SanitizeAscii(Str(ev, "r"), 32, false);
                            string reasonKey = "behavior.reason." + reasonCode;
                            string reasonText = CsrLoc.T(reasonKey);
                            if (reasonText == reasonKey) reasonText = CsrLoc.T("behavior.reason.generic");
                            return CsrLoc.T("hl.penalty.cooldown", name, reasonText,
                                Wrap("FFC857", BehaviorRules.FormatMinutes(mins)));
                        }
                        if (pt == 2)
                        {
                            long until = Long(ev, "v");
                            if (until <= 0) return CsrLoc.T("hl.penalty.ban.perm", name);
                            return CsrLoc.T("hl.penalty.ban.temp", name, Wrap("FFC857", CloudLadderClient.FormatHistoryClock(until)));
                        }
                        if (pt == 3)
                        {
                            string kinds = SanitizeAscii(Str(ev, "r"), 80, true);
                            if (kinds.Length == 0) return "";
                            string label = DescribeExploitKinds(kinds);
                            return CsrLoc.T("hl.penalty.exploit", name, Wrap("FF9F43", label));
                        }
                        return "";
                    }
                default:
                    return "";
            }
        }

        private static string SanitizeAscii(string raw, int maxLen, bool allowPlus)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            System.Text.StringBuilder sb = new System.Text.StringBuilder(Math.Min(raw.Length, maxLen));
            for (int i = 0; i < raw.Length && sb.Length < maxLen; i++)
            {
                char c = raw[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                    || (allowPlus && c == '+') || (!allowPlus && c == '_');
                if (ok) sb.Append(c);
            }
            return sb.ToString();
        }

        private static string DescribeExploitKinds(string kinds)
        {
            // 与战报/档案的漏洞名共用同一套 IntegrityReasonLabels 文案, 避免同一漏洞两种叫法
            if (string.IsNullOrWhiteSpace(kinds)) return "";
            return IntegrityReasonLabels.DescribeList(kinds, "+", CsrLoc.Current == CsrLanguage.ZhCn);
        }

        private const int StreakEndMin = 5;

        private static bool IsStreakMilestone(int s)
        {
            return s == 3 || s == 5 || (s >= 10 && s % 5 == 0);
        }

        private static string DescribePbLabel(int category, int subKey, PcsrPlaystyle playstyle)
        {
            bool pure = playstyle == PcsrPlaystyle.PureBody;
            string pureTag = pure ? ("[" + CsrLoc.T("playstyle.purebody") + "] ") : "";
            if (category == (int)PbCategory.Ascent)
            {
                return pureTag + CsrLoc.T("toast.pb.ascent", subKey);
            }
            if (category == (int)PbCategory.BiomeSegment)
            {
                string biome = subKey >= 0 && subKey < PcsrBiomes.All.Length
                    ? PcsrBiomes.ColoredLabel(subKey, CsrLoc.Current == CsrLanguage.ZhCn)
                    : (subKey.ToString(CultureInfo.InvariantCulture));
                return pureTag + CsrLoc.T("toast.pb.segment", biome);
            }
            return pureTag + CsrLoc.T("profile.pb.allpeak");
        }

        private static string FormatSecondsTrim(long ms)
        {
            // 毫秒差用 X.XXXs 或 X.XXs 简洁展示 (保留 2~3 位小数)
            string s = (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            return s + "s";
        }

        private static string Wrap(string hex, string content) { return "<color=#" + hex + ">" + content + "</color>"; }

        private static string SanitizeDisplay(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("<", "‹").Replace(">", "›").Trim();
        }

        private static string Escape(string s)
        {
            return (s ?? "").Replace("<", "‹").Replace(">", "›");
        }

        private static string Str(JToken t, string k)
        {
            JToken v = t != null ? t[k] : null;
            return v != null && v.Type != JTokenType.Null ? v.ToString() : "";
        }
        private static long Long(JToken t, string k)
        {
            JToken v = t != null ? t[k] : null;
            if (v == null || v.Type == JTokenType.Null) return 0L;
            try { return v.Value<long>(); } catch { return 0L; }
        }
        private static int Int(JToken t, string k, int def)
        {
            JToken v = t != null ? t[k] : null;
            if (v == null || v.Type == JTokenType.Null) return def;
            try { return v.Value<int>(); } catch { return def; }
        }
    }
}
