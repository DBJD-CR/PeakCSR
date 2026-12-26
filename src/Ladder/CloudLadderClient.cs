using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 纯 HTTP/JSON API 客户端与请求签名 (原 CloudLeaderboardService 通信部分收口)
    // 只负责"发请求 + 解 DTO", 不产出本地化文案; 文案由 LadderSyncService 转 ViewModel 状态
    public sealed class CloudLadderClient
    {
        private const string SharedCloudSalt = "PEAKCSR_CLOUD_V1_2026";
        // PB 上传的合理区间, 必须与 cloudflare/src/handlers/pbs.js 的 MIN/MAX_TIME_MS 完全一致
        // 服务端先按各类别下限剔除再验签, 客户端若用更宽的下限放进 arr 会导致整批 403
        private const long PbUploadMinMs = 60L * 1000L;
        private const long PbUploadMinRunMs = 5L * 60L * 1000L;
        private const long PbUploadMaxMs = 6L * 60L * 60L * 1000L;
        // 完整天梯窗口的容量上限
        private const int LeaderboardFetchLimit = 50;

        private readonly Func<string> _baseUrlSource;

        public CloudLadderClient(Func<string> baseUrlSource)
        {
            _baseUrlSource = baseUrlSource;
        }

        // ===== 传输层委托 (CloudHttpTransport) =====
        private int RequestTimeoutSeconds(int channelCount) { return CloudHttpTransport.RequestTimeoutSeconds(channelCount); }
        public List<string> ChannelChain() { return CloudHttpTransport.ChannelChain(_baseUrlSource); }
        public string BaseUrl()
        {
            List<string> chain = ChannelChain();
            if (chain.Count > 0) return chain[0];
            return CloudHttpTransport.FallbackUrl();
        }
        public string ActiveBaseUrl() { return BaseUrl(); }
        public static void ResetChannelState() { CloudHttpTransport.ResetChannelState(); }
        public static void TickRequestSlotWatchdog() { CloudHttpTransport.TickRequestSlotWatchdog(); }
        private IEnumerator AcquireRequestSlot() { return CloudHttpTransport.AcquireRequestSlot(); }
        private IEnumerator GetWithFailover(string apiPath, Action<HttpResult> onDone)
        {
            return CloudHttpTransport.GetWithFailover(apiPath, _baseUrlSource, onDone);
        }
        private static bool IsConnectivityError(HttpResult r) { return CloudHttpTransport.IsConnectivityError(r); }
        private static bool IsTransientTlsError(string error) { return CloudHttpTransport.IsTransientTlsError(error); }
        private static void MarkChannelOk(string baseUrl) { CloudHttpTransport.MarkChannelOk(baseUrl); }
        private static void MarkChannelFailed(string baseUrl) { CloudHttpTransport.MarkChannelFailed(baseUrl); }
        private static IEnumerator PostJson(string url, JObject payload, Action<bool, string, string, long> onDone, int timeoutSeconds = 10)
        {
            return CloudHttpTransport.PostJson(url, payload, onDone, timeoutSeconds);
        }
        private static IEnumerator PostJsonFreshTls(string url, JObject payload, Action<bool, string, string, long> onDone)
        {
            return CloudHttpTransport.PostJsonFreshTls(url, payload, onDone);
        }
        private IEnumerator PostWithFailover(string apiPath, JObject payload, Action<bool, string, string> onDone)
        {
            return CloudHttpTransport.PostWithFailover(apiPath, payload, _baseUrlSource, onDone);
        }
        private static void ReleaseRequestSlot() { CloudHttpTransport.ReleaseRequestSlot(); }

        public static string ComputeSha256Hex16(string raw)
        {
            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
                StringBuilder sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }




        public bool IsCloudConfigured()
        {
            string url = BaseUrl();
            return !string.IsNullOrEmpty(url) && url.StartsWith("http", StringComparison.OrdinalIgnoreCase);
        }



        // 最近刷新时间, 统一按 UTC+8 (北京时间) 显示, 24 小时制 HH:mm:ss
        // 不用主机本地时区: 不同玩家时区不同会导致看板时间对不上, 云端的 refreshedAt 也统一是 UTC 毫秒
        private static readonly TimeSpan RefreshClockOffset = TimeSpan.FromHours(8);

        public static string FormatRefreshClock(long utcMs)
        {
            if (utcMs <= 0) return "--:--:--";
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToOffset(RefreshClockOffset).ToString("HH:mm:ss");
            }
            catch
            {
                return "--:--:--";
            }
        }

        // 历史战绩时间戳: 只保留月日与时分, 表格列宽有限
        public static string FormatHistoryClock(long utcMs)
        {
            if (utcMs <= 0) return "----";
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToOffset(RefreshClockOffset).ToString("MM-dd HH:mm");
            }
            catch
            {
                return "----";
            }
        }


        public IEnumerator FetchLeaderboard(Action<List<CloudRankEntry>, long, string> onDone)
        {
            HttpResult res = null;
            yield return GetWithFailover("/api/leaderboard?limit=" + LeaderboardFetchLimit, r => res = r);
            if (res == null || !res.Ok)
            {
                if (onDone != null) onDone(null, 0, res != null ? res.Error : "request failed");
                yield break;
            }
            {
                try
                {
                    JObject root = JObject.Parse(res.Text);
                    long refreshedAt = root["refreshedAt"] != null && root["refreshedAt"].Type != JTokenType.Null
                        ? root["refreshedAt"].Value<long>()
                        : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                    List<CloudRankEntry> entries = new List<CloudRankEntry>();
                    JArray arr = root["entries"] as JArray;
                    if (arr != null)
                    {
                        for (int i = 0; i < arr.Count; i++)
                        {
                            JToken item = arr[i];
                            entries.Add(new CloudRankEntry
                            {
                                Rank = i + 1,
                                SteamId = Str(item, "steam_id"),
                                PlayerName = Str(item, "player_name", "Player"),
                                Nickname = Str(item, "nickname", ""),
                                Elo = Int(item, "elo", 1000),
                                PeakElo = Int(item, "peak_elo", 0),
                                Wins = Int(item, "wins", 0),
                                Losses = Int(item, "losses", 0),
                                Streak = Int(item, "streak", 0),
                                BestStreak = Int(item, "best_streak", 0),
                                WinsAllPeak = Int(item, "wins_all_peak", 0),
                                LossesAllPeak = Int(item, "losses_all_peak", 0),
                                WinsHardcore = Int(item, "wins_hardcore", 0),
                                LossesHardcore = Int(item, "losses_hardcore", 0),
                                WinsSprint = Int(item, "wins_sprint", 0),
                                LossesSprint = Int(item, "losses_sprint", 0),
                                GamesAllPeak = Int(item, "games_all_peak", 0),
                                GamesHardcore = Int(item, "games_hardcore", 0),
                                GamesSprint = Int(item, "games_sprint", 0),
                                FavoriteMap = Int(item, "favorite_map", -1),
                                DislikedMap = Int(item, "disliked_map", -1),
                                FavoriteAscent = Int(item, "favorite_ascent", -999),
                                FavoriteFormat = Int(item, "favorite_format", -1),
                                Country = PcsrCountries.Normalize(Str(item, "country", ""))
                            });
                        }
                    }
                    if (onDone != null) onDone(entries, refreshedAt, null);
                }
                catch (Exception ex)
                {
                    if (onDone != null) onDone(null, 0, ex.Message);
                }
            }
        }

        // ===== 全服速通榜 =====

        private const int PbBoardFetchLimit = 50;

        public IEnumerator FetchPbBoard(string kind, int subKey, int playstyle, bool average,
            Action<PbBoardResult> onDone)
        {
            string path = "/api/pbs/board?kind=" + UnityWebRequest.EscapeURL(kind ?? "allpeak")
                + "&subKey=" + subKey
                + "&playstyle=" + playstyle
                + "&view=" + (average ? "avg" : "best")
                + "&limit=" + PbBoardFetchLimit;

            PbBoardResult result = new PbBoardResult();
            HttpResult res = null;
            yield return GetWithFailover(path, r => res = r);
            if (res == null || !res.Ok)
            {
                result.Ok = false;
                result.Error = res != null && !string.IsNullOrEmpty(res.Error)
                    ? res.Error
                    : ("HTTP " + (res != null ? res.Code : 0));
                if (onDone != null) onDone(result);
                yield break;
            }
            try
            {
                JObject root = JObject.Parse(res.Text);
                result.RefreshedAtMs = root["refreshedAt"] != null && root["refreshedAt"].Type != JTokenType.Null
                    ? root["refreshedAt"].Value<long>()
                    : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                result.Total = Int(root, "total", 0);

                JArray arr = root["entries"] as JArray;
                if (arr != null)
                {
                    for (int i = 0; i < arr.Count; i++)
                    {
                        result.Entries.Add(ParsePbBoardEntry(arr[i], i + 1));
                    }
                }
                JArray overview = root["overview"] as JArray;
                if (overview != null)
                {
                    for (int i = 0; i < overview.Count; i++)
                    {
                        result.Overview.Add(ParsePbBoardEntry(overview[i], 0));
                    }
                }
                result.Ok = true;
            }
            catch (Exception ex)
            {
                result.Ok = false;
                result.Error = ex.Message;
            }
            if (onDone != null) onDone(result);
        }

        private static PbBoardEntry ParsePbBoardEntry(JToken item, int fallbackRank)
        {
            PbBoardEntry entry = new PbBoardEntry
            {
                Rank = Int(item, "rank", fallbackRank),
                SteamId = Str(item, "steam_id"),
                PlayerName = Str(item, "player_name", "Player"),
                Nickname = Str(item, "nickname", ""),
                Country = PcsrCountries.Normalize(Str(item, "country", "")),
                Elo = Int(item, "elo", 1000),
                SubKey = Int(item, "sub_key", 0),
                ValueMs = Long(item, "value_ms", 0),
                Finishes = Int(item, "finishes", 0),
                TotalMs = Long(item, "total_ms", 0),
                AchievedAtMs = Long(item, "achieved_at", 0)
            };

            JArray segments = item["segments"] as JArray;
            if (segments != null)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    int biome = Int(segments[i], "biome", -1);
                    long ms = Long(segments[i], "ms", 0L);
                    if (biome >= 0 && ms > 0L)
                    {
                        entry.Segments.Add(new PbBoardRouteItem { Biome = biome, Ms = ms });
                    }
                }
            }
            return entry;
        }

        public IEnumerator FetchProfile(string steamId, Action<CloudProfile, int> onDone)
        {
            yield return FetchProfileEx(steamId, delegate (CloudProfile p, int rank, bool requestFailed)
            {
                if (onDone != null) onDone(p, rank);
            });
        }

        // 三态版本: 额外告诉调用方"这次是请求失败, 还是云端确实没有该档案"
        public IEnumerator FetchProfileEx(string steamId, Action<CloudProfile, int, bool> onDone)
        {
            HttpResult res = null;
            yield return GetWithFailover("/api/profile?steamId=" + UnityWebRequest.EscapeURL(steamId), r => res = r);
            if (res == null || !res.Ok)
            {
                if (onDone != null) onDone(null, 0, true);
                yield break;
            }
            try
            {
                JObject root = JObject.Parse(res.Text);
                JToken prof = root["profile"];
                if (prof != null && prof.Type == JTokenType.Object)
                {
                    CloudProfile p = ParseProfile(prof);
                    p.GlobalRank = root["rank"] != null && root["rank"].Type != JTokenType.Null
                        ? root["rank"].Value<int>() : 0;
                    p.Loaded = true;
                    if (onDone != null) onDone(p, p.GlobalRank, false);
                    yield break;
                }
                // HTTP 成功 + profile 为空 = 云端确实没有这个玩家
                if (onDone != null) onDone(null, 0, false);
                yield break;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 解析玩家档案失败: " + ex.Message);
            }
            // 响应无法解析: 按请求失败处理, 不给调用方"云端无档案"的错误信号
            if (onDone != null) onDone(null, 0, true);
        }

        // ===== PB 同步 =====

        // 批量上传 PB: 服务端按"更快才覆盖"幂等处理, 重复提交无害
        public IEnumerator PushPbs(List<PersonalBest> pbs, Action<bool, string> onDone)
        {
            string steamId = SteamIdentity.GetSteamId64();
            if (string.IsNullOrEmpty(steamId))
            {
                if (onDone != null) onDone(false, "no_steam_id");
                yield break;
            }
            if (pbs == null || pbs.Count == 0)
            {
                if (onDone != null) onDone(true, "");
                yield break;
            }

            JArray arr = new JArray();
            // 签名用的规范化串必须与服务端完全一致: 排序后拼 category:subKey:playstyle:timeMs
            //
            // 剔除规则也要与服务端逐条对齐 (category/subKey/playstyle 范围、timeMs 区间),
            // 否则服务端多剔除一条就会导致签名集合不同、永远 403。
            List<string> sigParts = new List<string>();
            for (int i = 0; i < pbs.Count; i++)
            {
                PersonalBest pb = pbs[i];
                if (pb == null) continue;
                // 只上传带有效最快值的 PB, 与服务端按 timeMs 过滤和签名的口径严格一致
                if (!pb.IsValid) continue;
                // 与服务端 clampCategory / clampSubKey 的取值域一致
                int cat = (int)pb.Key.Category;
                if (cat < 0 || cat > 3) continue;
                if (pb.Key.SubKey < 0 || pb.Key.SubKey > 15) continue;
                int playstyle = (int)Playstyles.Clamp(pb.Key.Playstyle);
                long minMs = cat == 0 ? PbUploadMinRunMs : (cat == 1 ? PbUploadMinRunMs : PbUploadMinMs);
                long uploadMs = pb.TimeMs;
                if (uploadMs < minMs || uploadMs > PbUploadMaxMs) continue;

                arr.Add(new JObject
                {
                    ["category"] = cat,
                    ["subKey"] = pb.Key.SubKey,
                    ["playstyle"] = playstyle,
                    ["timeMs"] = pb.TimeMs,
                    ["levelIndex"] = pb.LevelIndex,
                    ["seed"] = pb.Seed,
                    ["ascent"] = pb.Ascent,
                    ["format"] = (int)pb.Format,
                    ["achievedAt"] = pb.AchievedAtMs,
                    ["finishes"] = pb.Finishes,
                    ["totalMs"] = pb.TotalMs
                });
                sigParts.Add(cat + ":" + pb.Key.SubKey + ":" + playstyle + ":" + pb.TimeMs);
            }
            if (arr.Count == 0)
            {
                // 全部被剔除: 返回失败让调用方 RequeuePendingUpload
                // 同时留一条日志便于定位区间漂移
                PcsrLog.LogWarning("[PeakCSR] PB 上传候选全部被本地区间校验剔除 ("
                    + pbs.Count + " 条), 回退到待补传队列。");
                if (onDone != null) onDone(false, "all_entries_filtered");
                yield break;
            }
            sigParts.Sort(StringComparer.Ordinal);
            string rawSigStr = steamId + "|" + string.Join(",", sigParts.ToArray()) + "|" + SharedCloudSalt;
            string sig = ComputeSha256Hex16(rawSigStr);

            JObject payload = new JObject
            {
                ["steamId"] = steamId,
                ["pbs"] = arr,
                ["signature"] = sig
            };

            bool ok = false;
            string err = "";
            // PB 是幂等的(服务端按"更快才覆盖"), 换通道重投不会造成脏数据
            yield return PostWithFailover("/api/pbs", payload, delegate (bool success, string body, string error)
            {
                ok = success;
                if (!success) err = ParseProfileError(body) ?? error;
            });
            if (onDone != null) onDone(ok, err);
        }

        // 拉取某个玩家的全部 PB
        public IEnumerator FetchPbs(string steamId, Action<List<PersonalBest>> onDone)
        {
            if (string.IsNullOrEmpty(steamId))
            {
                if (onDone != null) onDone(null);
                yield break;
            }
            HttpResult res = null;
            yield return GetWithFailover("/api/pbs?steamId=" + UnityWebRequest.EscapeURL(steamId), r => res = r);
            if (res == null || !res.Ok)
            {
                if (onDone != null) onDone(null);
                yield break;
            }
            {
                try
                {
                    JObject root = JObject.Parse(res.Text);
                    JArray arr = root["pbs"] as JArray;
                    if (arr == null)
                    {
                        if (onDone != null) onDone(null);
                        yield break;
                    }
                    List<PersonalBest> list = new List<PersonalBest>();
                    for (int i = 0; i < arr.Count; i++)
                    {
                        JToken it = arr[i];
                        list.Add(new PersonalBest
                        {
                            Key = new PbKey((PbCategory)Int(it, "category", -1), Int(it, "subKey", -1),
                                Playstyles.FromInt(Int(it, "playstyle", 0))),
                            TimeMs = Long(it, "timeMs", 0),
                            LevelIndex = Int(it, "levelIndex", 0),
                            Seed = Int(it, "seed", 0),
                            Ascent = Int(it, "ascent", 0),
                            Format = (PcsrRuleFormat)Int(it, "format", 0),
                            AchievedAtMs = Long(it, "achievedAt", 0),
                            Finishes = Int(it, "finishes", 0),
                            TotalMs = Long(it, "totalMs", 0)
                        });
                    }
                    if (onDone != null) onDone(list);
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 解析云端 PB 失败: " + ex.Message);
                    if (onDone != null) onDone(null);
                }
            }
        }

        // ===== 行为事件与封禁状态 =====

        public sealed class BanStatus
        {
            public bool Banned;
            public long UntilAtMs;
            public string Reason = "";
            public bool HasBehavior;
            public bool Marked;
            public long CooldownUntilMs;
            public int CooldownStage;
            public int StrikesInCycle;
            public int Warnings;
        }

        public IEnumerator FetchBanStatus(string steamId, Action<BanStatus> onDone)
        {
            if (string.IsNullOrEmpty(steamId))
            {
                if (onDone != null) onDone(null);
                yield break;
            }
            HttpResult res = null;
            yield return GetWithFailover("/api/ban?steamId=" + UnityWebRequest.EscapeURL(steamId), r => res = r);
            if (res == null || !res.Ok)
            {
                if (onDone != null) onDone(null);
                yield break;
            }
            try
            {
                JObject root = JObject.Parse(res.Text);
                BanStatus s = new BanStatus();
                s.Banned = Bool(root, "banned");
                s.UntilAtMs = Long(root, "untilAt", 0);
                s.Reason = Str(root, "reason", "");
                s.HasBehavior = Bool(root, "hasBehavior");
                s.Marked = Bool(root, "marked");
                s.CooldownUntilMs = Long(root, "cooldownUntil", 0);
                s.CooldownStage = Int(root, "cooldownStage", 0);
                s.StrikesInCycle = Int(root, "strikesInCycle", 0);
                s.Warnings = Int(root, "warnings", 0);
                if (onDone != null) onDone(s);
            }
            catch
            {
                if (onDone != null) onDone(null);
            }
        }

        public IEnumerator PushBehaviorEvent(BehaviorEventRequest req, Action<bool, string> onDone)
        {
            if (req == null || string.IsNullOrEmpty(req.SteamId))
            {
                if (onDone != null) onDone(false, "invalid_request");
                yield break;
            }
            string reporterId = string.IsNullOrEmpty(req.ReporterSteamId) ? req.SteamId : req.ReporterSteamId;
            string gapStr = Mathf.Round(req.Gap * 1000f).ToString();
            string rawSigStr = reporterId + "|" + req.SteamId + "|" + req.Kind + "|" + req.MatchKey + "|" + gapStr + "|" + SharedCloudSalt;
            string sig = ComputeSha256Hex16(rawSigStr);
            JObject payload = new JObject
            {
                ["reporterSteamId"] = reporterId,
                ["steamId"] = req.SteamId,
                ["kind"] = req.Kind,
                ["matchKey"] = req.MatchKey,
                ["gap"] = req.Gap,
                ["opponentProgress"] = req.OpponentProgress,
                ["marked"] = req.Marked,
                ["cooldownStage"] = req.CooldownStage,
                ["strikesInCycle"] = req.StrikesInCycle,
                ["warnings"] = req.Warnings,
                ["cooldownUntilMs"] = req.CooldownUntilMs,
                ["signature"] = sig
            };
            bool ok = false;
            string err = "";
            yield return PostWithFailover("/api/behavior", payload, delegate (bool success, string body, string error)
            {
                ok = success;
                if (!success) err = error ?? "";
            });
            if (onDone != null) onDone(ok, err);
        }

        // ===== 版本公告 =====

        // 拉取云端最新版本公告
        // onDone(null) 表示请求或解析失败
        public IEnumerator FetchVersionCheck(Action<VersionCheckInfo> onDone)
        {
            HttpResult res = null;
            yield return GetWithFailover("/api/version", r => res = r);
            if (res == null || !res.Ok)
            {
                if (onDone != null) onDone(null);
                yield break;
            }
            {
                VersionCheckInfo info = null;
                try
                {
                    JObject root = JObject.Parse(res.Text);
                    if (Bool(root, "ok"))
                    {
                        info = new VersionCheckInfo
                        {
                            Latest = Str(root, "latest", ""),
                            MinSupported = Str(root, "minSupported", ""),
                            ProtocolVersion = Int(root, "protocolVersion", 0),
                            WebsiteUrl = Str(root, "websiteUrl", ""),
                            CheckedAtMs = Long(root, "checkedAt", 0)
                        };
                    }
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 解析版本公告失败: " + ex.Message);
                }
                if (onDone != null) onDone(info);
            }
        }

        // ===== 实时在线状态 (presence, 托管在 VPS Go 内存聚合, 不走 D1) =====
        // 固定打 VPS 节点, 不走多通道 failover: 避免部分玩家漂到 workers.dev 造成两个统计池
        private static string PresenceBaseUrl()
        {
            return LobbyChatService.ResolveLiveBaseUrl();
        }

        public IEnumerator PushPresence(string steamId, string phase, int format, int ascent,
            string roomCode, Action<bool, PresenceSnapshot> onDone)
        {
            return PushPresence(steamId, phase, format, ascent, roomCode, 0, onDone);
        }

        public IEnumerator PushPresence(string steamId, string phase, int format, int ascent,
            string roomCode, int playstyle, Action<bool, PresenceSnapshot> onDone)
        {
            string baseUrl = PresenceBaseUrl();
            if (string.IsNullOrEmpty(steamId) || string.IsNullOrEmpty(baseUrl))
            {
                if (onDone != null) onDone(false, null);
                yield break;
            }

            JObject payload = new JObject();
            payload["steamId"] = steamId;
            payload["phase"] = phase ?? "lobby";
            payload["format"] = format;
            payload["ascent"] = ascent;
            payload["playstyle"] = playstyle;
            payload["roomCode"] = roomCode ?? "";
            payload["clientVer"] = Plugin.PluginVersion;

            bool ok = false;
            string body = "";
            string trafficLevel = "";
            using (UnityWebRequest req = new UnityWebRequest(baseUrl + "/api/presence", "POST"))
            {
                byte[] bodyBytes = Encoding.UTF8.GetBytes(payload.ToString());
                req.uploadHandler = new UploadHandlerRaw(bodyBytes);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.timeout = 8;
                yield return req.SendWebRequest();
                ok = req.result == UnityWebRequest.Result.Success && req.responseCode >= 200 && req.responseCode < 300;
                if (req.downloadHandler != null) body = req.downloadHandler.text ?? "";
                try { trafficLevel = req.GetResponseHeader("X-PCSR-Traffic-Level"); } catch { }
            }
            VpsTrafficGuard.ObserveHeader(trafficLevel);

            PresenceSnapshot snap = null;
            if (ok) snap = ParsePresence(body);
            if (onDone != null) onDone(ok && snap != null, snap);
        }

        // 只读聚合: 不占用全局请求串行槽位, 直接读 VPS
        public IEnumerator FetchPresenceSummary(Action<PresenceSnapshot> onDone)
        {
            string baseUrl = PresenceBaseUrl();
            if (string.IsNullOrEmpty(baseUrl))
            {
                if (onDone != null) onDone(null);
                yield break;
            }
            string url = baseUrl + "/api/presence/summary";
            using (UnityWebRequest req = UnityWebRequest.Get(url))
            {
                req.timeout = 8;
                req.SetRequestHeader("X-Pcsr-Client", "unity/" + Plugin.PluginVersion);
                yield return req.SendWebRequest();
                PresenceSnapshot snap = req.result == UnityWebRequest.Result.Success
                    ? ParsePresence(req.downloadHandler != null ? req.downloadHandler.text : null)
                    : null;
                if (onDone != null) onDone(snap);
            }
        }

        // 解析 { stats: { online, waiting, active, byFormat[], ascents[] } }
        // 兼容两种包裹: POST 回 { ok, stats } 与 GET 回扁平的 { ok, online, ... }
        private static PresenceSnapshot ParsePresence(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                JObject root = JObject.Parse(json);
                if (!Bool(root, "ok")) return null;
                JToken stats = root["stats"];
                JToken src = (stats != null && stats.Type == JTokenType.Object) ? stats : root;

                PresenceSnapshot snap = new PresenceSnapshot();
                snap.Online = Int(src, "online", 0);
                snap.Lobby = Int(src, "lobby", 0);
                snap.Waiting = Int(src, "waiting", 0);
                snap.Active = Int(src, "active", 0);
                snap.Spectating = Int(src, "spectating", 0);
                snap.RefreshedAtMs = Long(src, "refreshedAt", 0);
                snap.Empty = Bool(src, "empty");

                JArray byFormat = src["byFormat"] as JArray;
                if (byFormat != null)
                {
                    for (int i = 0; i < byFormat.Count; i++)
                    {
                        JToken row = byFormat[i];
                        if (row == null) continue;
                        PresenceFormatRow f = new PresenceFormatRow();
                        f.Format = Int(row, "format", -1);
                        f.Waiting = Int(row, "waiting", 0);
                        f.Active = Int(row, "active", 0);
                        f.Players = Int(row, "players", f.Waiting + f.Active);
                        snap.Formats.Add(f);
                    }
                }

                JArray ascents = src["ascents"] as JArray;
                if (ascents != null)
                {
                    for (int i = 0; i < ascents.Count; i++)
                    {
                        JToken row = ascents[i];
                        if (row == null) continue;
                        PresenceCellRow c = new PresenceCellRow();
                        c.Format = Int(row, "format", -1);
                        c.Ascent = Int(row, "ascent", -1);
                        c.Playstyle = Int(row, "playstyle", 0);
                        c.Waiting = Int(row, "waiting", 0);
                        c.Active = Int(row, "active", 0);
                        c.Players = Int(row, "players", c.Waiting + c.Active);
                        snap.Cells.Add(c);
                    }
                }
                return snap;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 解析在线聚合失败: " + ex.Message);
                return null;
            }
        }

        // ===== 战报分段详情 =====

        // 单场战报详情负载: 分段 + 云端补充元数据 + 双方完整性记录
        public sealed class ReportDetailPayload
        {
            public List<CloudSplitDto> Mine;
            public List<CloudSplitDto> Theirs;
            public string VerifyMethod = "";
            public string EndReason = "";
            public bool IsVoid;
            public bool HasMeta;
            public int SeedType = -1;
            public List<CloudIntegrityEntry> Integrity = new List<CloudIntegrityEntry>();
        }

        // 单场战报详情: 本地归档未命中时才调用
        public IEnumerator FetchReportDetail(string matchKey, Action<ReportDetailPayload> onDone)
        {
            string steamId = SteamIdentity.GetSteamId64();
            if (string.IsNullOrEmpty(matchKey) || string.IsNullOrEmpty(steamId))
            {
                if (onDone != null) onDone(null);
                yield break;
            }
            string path = "/api/reportdetail?matchKey=" + UnityWebRequest.EscapeURL(matchKey)
                + "&steamId=" + UnityWebRequest.EscapeURL(steamId);
            HttpResult res = null;
            yield return GetWithFailover(path, r => res = r);
            if (res == null || !res.Ok)
            {
                if (onDone != null) onDone(null);
                yield break;
            }
            {
                try
                {
                    JObject root = JObject.Parse(res.Text);
                    ReportDetailPayload payload = new ReportDetailPayload();
                    JToken meta = root["meta"];
                    if (meta != null && meta.Type == JTokenType.Object)
                    {
                        payload.HasMeta = true;
                        payload.VerifyMethod = Str(meta, "verifyMethod");
                        payload.EndReason = Str(meta, "endReason");
                        payload.IsVoid = Bool(meta, "isVoid");
                        payload.SeedType = Int(meta, "seedType", -1);
                    }
                    JArray integrityArr = root["integrity"] as JArray;
                    if (integrityArr != null)
                    {
                        for (int i = 0; i < integrityArr.Count; i++)
                        {
                            JToken it = integrityArr[i];
                            if (it == null || it.Type != JTokenType.Object) continue;
                            string submitter = Str(it, "submitterSteamId");
                            payload.Integrity.Add(new CloudIntegrityEntry
                            {
                                SubmitterSteamId = submitter,
                                IsSelf = string.Equals(submitter, steamId, StringComparison.Ordinal),
                                Reason = Str(it, "reason"),
                                ExploitKinds = Str(it, "exploitKinds"),
                                ConsoleSamples = Str(it, "consoleSamples"),
                                Suspicious = Bool(it, "suspicious"),
                                Blocking = Bool(it, "blocking"),
                                ClockRatio = Double(it, "clockRatio", 1.0),
                                FlaggedTicks = Int(it, "flaggedTicks", 0),
                                TotalTicks = Int(it, "totalTicks", 0)
                            });
                        }
                    }
                    bool found = root["found"] != null && root["found"].Type != JTokenType.Null
                        && root["found"].Value<bool>();
                    if (found)
                    {
                        payload.Mine = ParseSplits(root["mySplits"] as JArray);
                        payload.Theirs = ParseSplits(root["oppSplits"] as JArray);
                    }
                    if (onDone != null) onDone(payload);
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 解析战报详情失败: " + ex.Message);
                    if (onDone != null) onDone(null);
                }
            }
        }

        private static double Double(JToken obj, string name, double fallback)
        {
            try
            {
                JToken t = obj != null ? obj[name] : null;
                return t != null && t.Type != JTokenType.Null ? t.Value<double>() : fallback;
            }
            catch { return fallback; }
        }

        private static List<CloudSplitDto> ParseSplits(JArray arr)
        {
            if (arr == null) return null;
            List<CloudSplitDto> list = new List<CloudSplitDto>();
            for (int i = 0; i < arr.Count; i++)
            {
                JToken it = arr[i];
                list.Add(new CloudSplitDto
                {
                    Key = Str(it, "key"),
                    SegMs = Long(it, "segMs", 0),
                    CumMs = Long(it, "cumMs", 0),
                    Estimated = Bool(it, "est"),
                    Reached = Bool(it, "reached"),
                    NoCampfire = Bool(it, "nc"),
                    NadirEntryMs = Long(it, "ne", 0)
                });
            }
            return list;
        }

        // 历史首屏拉取 60 条 (足够 30 点走势图 + 6 行可视列表), 更早战绩由滚到底分页按需拉取
        public const int HistoryPageSize = 60;

        public IEnumerator FetchHistory(string steamId, Action<List<CsrHistoryEntry>> onDone)
        {
            return FetchHistoryPage(steamId, 0L, onDone);
        }

        public IEnumerator FetchHistoryPage(string steamId, long beforeMs, Action<List<CsrHistoryEntry>> onDone)
        {
            string path = "/api/history?limit=" + HistoryPageSize
                + "&steamId=" + UnityWebRequest.EscapeURL(steamId);
            if (beforeMs > 0L) path += "&beforeMs=" + beforeMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
            HttpResult res = null;
            yield return GetWithFailover(path, r => res = r);
            if (res == null || !res.Ok)
            {
                if (onDone != null) onDone(null);
                yield break;
            }
            {
                List<CsrHistoryEntry> list = new List<CsrHistoryEntry>();
                bool parsed = false;
                try
                {
                    JObject root = JObject.Parse(res.Text);
                    JArray arr = root["history"] as JArray;
                    parsed = arr != null;
                    if (arr != null)
                    {
                        for (int i = 0; i < arr.Count; i++)
                        {
                            JToken item = arr[i];
                            // 非对象元素说明响应已经不可信, 不能再把"读到一半的列表"当成完整历史发布出去
                            if (item == null || item.Type != JTokenType.Object)
                            {
                                parsed = false;
                                break;
                            }
                            CsrHistoryEntry e = new CsrHistoryEntry
                            {
                                MatchKey = Str(item, "matchKey"),
                                InviteCode = Str(item, "inviteCode"),
                                Seed = Int(item, "seed", 0),
                                SeedType = Int(item, "seedType", -1),
                                Won = Bool(item, "won"),
                                IsVoid = Bool(item, "isVoid"),
                                EndReason = Str(item, "endReason"),
                                VoidReason = Str(item, "voidReason"),
                                VerifyMethod = Str(item, "verifyMethod"),
                                MyEnteredNadir = Bool(item, "myEnteredNadir"),
                                OppEnteredNadir = Bool(item, "oppEnteredNadir"),
                                OpponentSteamId = Str(item, "opponentSteamId"),
                                OpponentName = Str(item, "opponentName"),
                                Delta = Int(item, "delta", 0),
                                EloBefore = Int(item, "eloBefore", 0),
                                EloAfter = Int(item, "eloAfter", 0),
                                OpponentEloAfter = Int(item, "opponentEloAfter", 0),
                                LevelIndex = Int(item, "levelIndex", 0),
                                Ascent = Int(item, "ascent", 0),
                                Format = Int(item, "format", 0),
                                Playstyle = Int(item, "playstyle", 0),
                                Route = Int(item, "route", 0),
                                DurationMs = Long(item, "durationMs", 0),
                                MyProgress = Float(item, "myProgress", 0f),
                                OppProgress = Float(item, "oppProgress", 0f),
                                SettledAtMs = Long(item, "settledAt", 0)
                            };
                            // 优先用云端保存的本局真实路线签名: 地图槽位会随轮换变化,
                            // 用当前 LevelIndex 重算会把历史对局的群系算错
                            string cloudBiome = Str(item, "biomeCode");
                            if (!string.IsNullOrEmpty(cloudBiome))
                            {
                                e.BiomeLabel = cloudBiome;
                            }
                            else
                            {
                                try { e.BiomeLabel = MapCatalogHelper.BiomeLabel(e.LevelIndex); } catch { }
                            }
                            list.Add(e);
                        }
                    }
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 解析历史战绩失败: " + ex.Message);
                    parsed = false;
                }
                // 解析失败返回 null (保留调用方缓存); 合法的空数组仍然返回空列表 (清空面板)
                if (onDone != null) onDone(parsed ? list : null);
            }
        }

        // ===== 全服公开战报流 =====
        // limit 走服务端固定档位 5/20/40/100, 这里固定拉满 100 条
        private const int RecentMatchesFetchLimit = 100;

        public IEnumerator FetchRecentMatches(int limit, Action<RecentMatchesResult> onDone)
        {
            if (limit <= 0) limit = RecentMatchesFetchLimit;
            string path = "/api/matches/recent?limit=" + limit;
            RecentMatchesResult result = new RecentMatchesResult();
            HttpResult res = null;
            yield return GetWithFailover(path, r => res = r);
            if (res == null || !res.Ok)
            {
                result.Ok = false;
                result.Error = res != null && !string.IsNullOrEmpty(res.Error)
                    ? res.Error
                    : ("HTTP " + (res != null ? res.Code : 0));
                if (onDone != null) onDone(result);
                yield break;
            }
            try
            {
                JObject root = JObject.Parse(res.Text);
                result.RefreshedAtMs = root["refreshedAt"] != null && root["refreshedAt"].Type != JTokenType.Null
                    ? root["refreshedAt"].Value<long>()
                    : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                JArray arr = root["matches"] as JArray;
                if (arr == null)
                {
                    result.Ok = false;
                    result.Error = "invalid_matches_payload";
                    if (onDone != null) onDone(result);
                    yield break;
                }
                for (int i = 0; i < arr.Count; i++)
                {
                    JToken item = arr[i];
                    if (item == null || item.Type != JTokenType.Object)
                    {
                        result.Ok = false;
                        result.Error = "invalid_match_entry";
                        result.Matches.Clear();
                        if (onDone != null) onDone(result);
                        yield break;
                    }
                    result.Matches.Add(new CloudRecentMatch
                    {
                        MatchKey = Str(item, "matchKey"),
                        InviteCode = Str(item, "inviteCode"),
                        Seed = Int(item, "seed", 0),
                        WinnerSteamId = Str(item, "winnerSteamId"),
                        LoserSteamId = Str(item, "loserSteamId"),
                        WinnerName = Str(item, "winnerName"),
                        LoserName = Str(item, "loserName"),
                        WinnerDelta = Int(item, "winnerDelta", 0),
                        LoserDelta = Int(item, "loserDelta", 0),
                        WinnerEloBefore = Int(item, "winnerEloBefore", 0),
                        WinnerEloAfter = Int(item, "winnerEloAfter", 0),
                        LoserEloBefore = Int(item, "loserEloBefore", 0),
                        LoserEloAfter = Int(item, "loserEloAfter", 0),
                        LevelIndex = Int(item, "levelIndex", 0),
                        Ascent = Int(item, "ascent", 0),
                        Format = Int(item, "format", 0),
                        Playstyle = Int(item, "playstyle", 0),
                        Route = Int(item, "route", 0),
                        SeedType = Int(item, "seedType", -1),
                        BiomeCode = Str(item, "biomeCode"),
                        EndReason = Str(item, "endReason"),
                        DurationMs = Long(item, "durationMs", 0),
                        WinnerProgress = Float(item, "winnerProgress", 0f),
                        LoserProgress = Float(item, "loserProgress", 0f),
                        WinnerEnteredNadir = Bool(item, "winnerEnteredNadir"),
                        LoserEnteredNadir = Bool(item, "loserEnteredNadir"),
                        VerifyMethod = Str(item, "verifyMethod"),
                        SettledAtMs = Long(item, "settledAt", 0)
                    });
                }
                result.Ok = true;
            }
            catch (Exception ex)
            {
                result.Ok = false;
                result.Error = ex.Message;
                result.Matches.Clear();
            }
            if (onDone != null) onDone(result);
        }

        // 档案推送唯一实现: 入参走命令对象, 取代原先 2 个位置参数重载
        // keepNickname = true 时云端完全不碰昵称字段 (昵称编辑器的那条 "" 才是真正的清空)
        // country: 已归一的国籍码, 空串表示未设置
        public IEnumerator PushProfile(ProfilePushRequest request)
        {
            if (request == null) yield break;
            int favoriteMap = request.FavoriteMap;
            int dislikedMap = request.DislikedMap;
            int favoriteAscent = request.FavoriteAscent;
            int favoriteFormat = request.FavoriteFormat;
            string nickname = request.Nickname ?? "";
            bool keepNickname = request.KeepNickname;
            string country = request.Country;
            Action<bool, string> onDone = request.OnDone;

            string steamId = SteamIdentity.GetSteamId64();
            if (string.IsNullOrEmpty(steamId))
            {
                if (onDone != null) onDone(false, "no_steam_id");
                yield break;
            }

            // 国籍在客户端先归一, 非主权代码根本不会离开本机
            string safeCountry = PcsrCountries.Normalize(country);

            // 签名顺序与 Worker 的 handleProfileUpdate 完全一致
            string rawSigStr = steamId + "|" + favoriteMap + "|" + dislikedMap + "|" + favoriteAscent + "|" + favoriteFormat
                + "|" + nickname + "|" + (keepNickname ? 1 : 0) + "|" + safeCountry + "|" + SharedCloudSalt;
            string sig = ComputeSha256Hex16(rawSigStr);

            JObject payload = new JObject
            {
                ["steamId"] = steamId,
                ["playerName"] = PlayerNameSanitizer.Current("") ?? "",
                // 首次建档时云端用它作为初始 ELO; 从原版 RANKED 软折算的种子分必须带上,
                // 否则新建档会被写死成 1000, 再回灌就把本地继承来的基础分覆盖掉了
                ["seedElo"] = Mathf.Clamp(PlayerProfileSeed(), EloEngine.MinSeedElo, EloEngine.MaxSeedElo),
                ["nickname"] = nickname ?? "",
                ["keepNickname"] = keepNickname,
                ["favoriteMap"] = favoriteMap,
                ["dislikedMap"] = dislikedMap,
                ["favoriteAscent"] = favoriteAscent,
                ["favoriteFormat"] = favoriteFormat,
                ["country"] = safeCountry,
                ["signature"] = sig
            };

            bool ok = false;
            string errCode = "";
            // 档案写入是覆盖式的, 重投安全
            yield return PostWithFailover("/api/profile", payload, delegate (bool success, string body, string error)
            {
                ok = success;
                if (!success)
                {
                    errCode = ParseProfileError(body) ?? error;
                }
            });

            if (ok)
            {
                if (onDone != null) onDone(true, "");
                yield break;
            }
            if (onDone != null) onDone(false, errCode);
        }

        // 上报重试节奏 (秒)
        private static readonly float[] ReportRetryOffsets = { 0f, 3f, 10f, 25f };

        // 完整性摘要 -> 上行 JSON
        private static JObject BuildIntegrityJson(MatchIntegritySummary s)
        {
            if (s == null) return null;
            bool hasExploit = s.ExploitKinds != null && s.ExploitKinds.Length > 0;
            bool hasForeign = s.ForeignItemSamples != null && s.ForeignItemSamples.Length > 0;
            if (!s.Present && !hasExploit && !hasForeign) return null;
            JObject o = new JObject
            {
                ["v"] = s.Version,
                ["gameElapsedMs"] = s.GameElapsedMs,
                ["realElapsedMs"] = s.RealElapsedMs,
                ["clockRatio"] = System.Math.Round(s.ClockRatio, 4),
                ["sampleCount"] = s.SampleCount,
                ["flaggedTicks"] = s.FlaggedTicks,
                ["totalTicks"] = s.TotalTicks,
                ["staminaNoDrainTicks"] = s.StaminaNoDrainTicks,
                ["staminaOverMaxTicks"] = s.StaminaOverMaxTicks,
                ["statusFrozenTicks"] = s.StatusFrozenTicks,
                ["speedModTicks"] = s.SpeedModTicks,
                ["speedImpossibleTicks"] = s.SpeedImpossibleTicks,
                ["teleportTicks"] = s.TeleportTicks,
                ["flightTicks"] = s.FlightTicks,
                ["kinematicTicks"] = s.KinematicTicks,
                ["timeScaleTicks"] = s.TimeScaleTicks,
                ["clockMismatchTicks"] = s.ClockMismatchTicks,
                ["groundedNoGroundTicks"] = s.GroundedNoGroundTicks,
                ["forceWinEvents"] = s.ForceWinEvents,
                ["warpEvents"] = s.WarpEvents,
                ["warpRpcEvents"] = s.WarpRpcEvents,
                ["itemSpawnEvents"] = s.ItemSpawnEvents,
                ["consoleEvents"] = s.ConsoleEvents,
                ["reviveEvents"] = s.ReviveEvents,
                ["censusHash"] = s.CensusHash ?? "",
                ["censusCount"] = s.CensusCount,
                ["missingAnchors"] = s.MissingAnchors,
                ["guardedCommands"] = s.GuardedCommands,
                ["exploitKinds"] = BuildExploitKindsArray(s.ExploitKinds),
                ["foreignItemSamples"] = BuildForeignItemArray(s.ForeignItemSamples),
                ["consoleSamples"] = BuildConsoleSampleArray(s.ConsoleSamples),
                ["minTimeScale"] = System.Math.Round(s.MinTimeScale, 4),
                ["maxTimeScale"] = System.Math.Round(s.MaxTimeScale, 4),
                ["timeScaleFrames"] = s.TimeScaleFrames,
                ["pausedFrames"] = s.PausedFrames
            };
            return o;
        }

        private static JArray BuildConsoleSampleArray(string[] samples)
        {
            if (samples == null || samples.Length == 0) return null;
            JArray arr = new JArray();
            for (int i = 0; i < samples.Length && i < 8; i++)
            {
                if (string.IsNullOrEmpty(samples[i])) continue;
                arr.Add(samples[i].Length > 120 ? samples[i].Substring(0, 120) : samples[i]);
            }
            return arr.Count > 0 ? arr : null;
        }

        // 原版清单外的道具样本: 空数组不上送, 避免正常局带冗余字段
        private static JArray BuildForeignItemArray(string[] names)
        {
            if (names == null || names.Length == 0) return null;
            JArray arr = new JArray();
            for (int i = 0; i < names.Length && i < 16; i++)
            {
                if (string.IsNullOrEmpty(names[i])) continue;
                arr.Add(names[i].Length > 48 ? names[i].Substring(0, 48) : names[i]);
            }
            return arr.Count > 0 ? arr : null;
        }

        // 漏洞特征清单: 空清单不上送, 避免所有正常局都带个空数组
        private static JArray BuildExploitKindsArray(string[] kinds)
        {
            if (kinds == null || kinds.Length == 0) return null;
            JArray arr = new JArray();
            for (int i = 0; i < kinds.Length && i < 8; i++)
            {
                if (string.IsNullOrEmpty(kinds[i])) continue;
                arr.Add(kinds[i].Length > 48 ? kinds[i].Substring(0, 48) : kinds[i]);
            }
            return arr.Count > 0 ? arr : null;
        }

        // [[t, p], ...] -> JSON; 点数不足 2 不上送
        private static JArray BuildCurveArray(long[][] curve)
        {
            if (curve == null || curve.Length < 2) return null;
            JArray arr = new JArray();
            for (int i = 0; i < curve.Length && i < 400; i++)
            {
                long[] pt = curve[i];
                if (pt == null || pt.Length < 2) continue;
                arr.Add(new JArray(pt[0], pt[1]));
            }
            return arr.Count >= 2 ? arr : null;
        }

        private static JArray BuildCurveEventsArray(List<ClimbCurveEvent> events)
        {
            if (events == null || events.Count == 0) return null;
            JArray arr = new JArray();
            for (int i = 0; i < events.Count && i < ClimbCurveTracker.MaxEvents; i++)
            {
                ClimbCurveEvent ev = events[i];
                if (ev == null || string.IsNullOrEmpty(ev.K) || ev.T <= 0) continue;
                arr.Add(new JObject
                {
                    ["k"] = ev.K,
                    ["t"] = ev.T,
                    ["p"] = ev.P
                });
            }
            return arr.Count > 0 ? arr : null;
        }

        private static JObject BuildAffStatsJson(AffStatsDto stats)
        {
            if (stats == null) return null;
            JObject obj = new JObject
            {
                ["downs"] = Mathf.Clamp(stats.Downs, 0, 999),
                ["deaths"] = Mathf.Clamp(stats.Deaths, 0, 999)
            };
            if (stats.Aff != null && stats.Aff.Count > 0)
            {
                JObject map = new JObject();
                foreach (KeyValuePair<string, int> kv in stats.Aff)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && kv.Value > 0)
                    {
                        map[kv.Key] = Mathf.Clamp(kv.Value, 0, 99999);
                    }
                }
                if (map.Count > 0) obj["aff"] = map;
            }
            return obj;
        }

        private static JArray BuildSplitsArray(List<CloudSplitDto> splits)
        {
            if (splits == null || splits.Count == 0) return null;
            JArray arr = new JArray();
            for (int i = 0; i < splits.Count && i < 16; i++)
            {
                CloudSplitDto s = splits[i];
                if (s == null || string.IsNullOrEmpty(s.Key) || s.CumMs <= 0) continue;
                JObject obj = new JObject
                {
                    ["key"] = s.Key,
                    ["segMs"] = s.SegMs,
                    ["cumMs"] = s.CumMs,
                    ["est"] = s.Estimated,
                    ["reached"] = s.Reached
                };
                if (s.NoCampfire) obj["nc"] = true;
                if (s.NadirEntryMs > 0) obj["ne"] = s.NadirEntryMs;
                arr.Add(obj);
            }
            return arr.Count > 0 ? arr : null;
        }

        // 战报上报唯一实现: 入参走命令对象, 取代原先 4 个超长参数重载
        // request: 战报字段; onSettled: 结果回调; useRetryLadder = true 走完整重试阶梯并失败入队
        public IEnumerator ReportMatch(MatchReportRequest request, Action<ReportResult> onSettled, bool useRetryLadder = true)
        {
            if (request == null) yield break;
            string inviteCode = request.InviteCode;
            string opponentSteamId = request.OpponentSteamId;
            string opponentName = request.OpponentName;
            int opponentElo = request.OpponentElo;
            string winnerSteamId = request.WinnerSteamId;
            int seed = request.Seed;
            int levelIndex = request.LevelIndex;
            int ascent = request.Ascent;
            PcsrRuleFormat format = request.Format;
            int route = request.Route;
            long durationMs = request.DurationMs;
            float myProgress01 = request.MyProgress01;
            float oppProgress01 = request.OppProgress01;
            bool isVoid = request.IsVoid;
            string voidReason = request.VoidReason;
            PcsrPlaystyle playstyle = request.Playstyle;
            int seedType = request.SeedType;
            string biomeCode = request.BiomeCode ?? "";
            string endReason = request.EndReason ?? "";
            int[] segmentWeights = request.SegmentWeights;
            bool selfEnteredNadir = request.SelfEnteredNadir;
            bool oppEnteredNadir = request.OppEnteredNadir;
            long matchStartAt = request.MatchStartAtUnixMs;
            long matchElapsedMs = request.MatchElapsedMs > 0L ? request.MatchElapsedMs : 0L;
            List<CloudSplitDto> mySplits = request.MySplits;
            List<CloudSplitDto> oppSplits = request.OppSplits;
            long[][] myCurve = request.MyCurve;
            long[][] oppCurve = request.OppCurve;
            List<ClimbCurveEvent> myEvents = request.MyEvents;
            List<ClimbCurveEvent> oppEvents = request.OppEvents;
            AffStatsDto myAffStats = request.MyAffStats;
            AffStatsDto oppAffStats = request.OppAffStats;
            MatchIntegritySummary integrity = request.Integrity;

            string mySteamId = SteamIdentity.GetSteamId64();
            string myName = PlayerNameSanitizer.Current();
            string cleanCode = inviteCode.Trim().ToUpperInvariant();
            int mySeedElo = Mathf.Clamp(PlayerProfileSeed(), EloEngine.MinSeedElo, EloEngine.MaxSeedElo);
            int oppSeedElo = Mathf.Clamp(opponentElo, EloEngine.MinSeedElo, EloEngine.MaxSeedElo);
            int playstyleInt = (int)Playstyles.Clamp(playstyle);

            // 种子分/玩法与作废标记必须纳入签名, 否则可被篡改用于抬高首次建档基数或伪造 void
            // 顺序必须与 cloudflare/src/handlers/report.js 的 rawSigStr 完全一致
            string rawSigStr = cleanCode + "|" + mySteamId + "|" + opponentSteamId + "|" + (winnerSteamId ?? "")
                + "|" + seed + "|" + ascent + "|" + (int)format + "|" + playstyleInt
                + "|" + mySeedElo + "|" + oppSeedElo
                + "|" + (isVoid ? 1 : 0)
                + "|" + matchStartAt
                + "|" + matchElapsedMs
                + "|" + SharedCloudSalt;
            string sig = ComputeSha256Hex16(rawSigStr);

            JObject payload = new JObject
            {
                ["inviteCode"] = cleanCode,
                ["reporterSteamId"] = mySteamId,
                ["opponentSteamId"] = opponentSteamId,
                ["reporterName"] = myName,
                ["opponentName"] = opponentName,
                ["reporterSeedElo"] = mySeedElo,
                ["opponentSeedElo"] = oppSeedElo,
                ["winnerSteamId"] = winnerSteamId ?? "",
                ["seed"] = seed,
                ["levelIndex"] = levelIndex,
                ["ascent"] = ascent,
                ["format"] = (int)format,
                ["playstyle"] = playstyleInt,
                ["route"] = route,
                // 宝石类型不参与签名: 只作展示统计用, 伪造无收益
                ["seedType"] = seedType,
                ["durationMs"] = durationMs,
                ["matchStartAt"] = matchStartAt,
                ["matchElapsedMs"] = matchElapsedMs,
                // 进度补偿入参 (不参与签名, 云端会做 0~1 严格钳制)
                ["reporterProgress"] = Mathf.Clamp01(myProgress01),
                ["opponentProgress"] = Mathf.Clamp01(oppProgress01),
                // 强制天底局维度 (不参与签名)
                ["reporterEnteredNadir"] = selfEnteredNadir,
                ["opponentEnteredNadir"] = oppEnteredNadir,
                ["isVoid"] = isVoid,
                ["voidReason"] = voidReason ?? "",
                ["signature"] = sig
            };

            // 群系路线代码 / 精确结束原因 / 真实锚点链段权值 (不参与签名, 仅用于战报与进度条展示)
            if (!string.IsNullOrEmpty(biomeCode)) payload["biomeCode"] = biomeCode;
            if (!string.IsNullOrEmpty(endReason)) payload["endReason"] = endReason;
            if (segmentWeights != null && segmentWeights.Length > 0)
            {
                JArray wArr = new JArray();
                for (int i = 0; i < segmentWeights.Length && i < 8; i++)
                {
                    // 边界数组首项必须保留 0 (格式特征为 [0, ..., 1000]), 滤掉 0 会被前端误当各段权重
                    if (i == 0 && segmentWeights[i] == 0) wArr.Add(0);
                    else if (segmentWeights[i] > 0) wArr.Add(segmentWeights[i]);
                }
                if (wArr.Count > 0) payload["segmentWeights"] = wArr;
            }

            // 分段不参与签名: 伪造分段没有收益 (不影响 ELO), 服务端会做长度与类型钳制
            JArray splitsArr = BuildSplitsArray(mySplits);
            if (splitsArr != null) payload["mySplits"] = splitsArr;
            // 对手观测分段作为兜底一并上报, 服务端优先采纳对手本人实报
            JArray oppSplitsArr = BuildSplitsArray(oppSplits);
            if (oppSplitsArr != null) payload["oppSplits"] = oppSplitsArr;

            // 攀爬曲线同样不参与签名: 仅供网站绘图, 云端会逐点钳制; 对手曲线只作兜底
            JArray myCurveArr = BuildCurveArray(myCurve);
            if (myCurveArr != null) payload["myCurve"] = myCurveArr;
            JArray oppCurveArr = BuildCurveArray(oppCurve);
            if (oppCurveArr != null) payload["oppCurve"] = oppCurveArr;
            JArray myEvArr = BuildCurveEventsArray(myEvents);
            if (myEvArr != null) payload["myEvents"] = myEvArr;
            JArray oppEvArr = BuildCurveEventsArray(oppEvents);
            if (oppEvArr != null) payload["oppEvents"] = oppEvArr;
            JObject myAffObj = BuildAffStatsJson(myAffStats);
            if (myAffObj != null) payload["myAffStats"] = myAffObj;
            JObject oppAffObj = BuildAffStatsJson(oppAffStats);
            if (oppAffObj != null) payload["oppAffStats"] = oppAffObj;

            // 完整性摘要 (可选): 云端只做标记, 不据此改分
            JObject integrityJson = BuildIntegrityJson(integrity);
            if (integrityJson != null) payload["integrity"] = integrityJson;

            int attempts = useRetryLadder ? ReportRetryOffsets.Length : 1;
            ReportResult lastResult = null;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                if (useRetryLadder && attempt > 0)
                {
                    float gap = ReportRetryOffsets[attempt] - ReportRetryOffsets[attempt - 1];
                    if (gap > 0f) yield return new WaitForSecondsRealtime(gap);
                }

                ReportResult result = null;
                string lastError = null;
                long lastCode = 0;
                // 战报同样要过串行闸门: 结算瞬间可能同时有 PB/档案/补传队列在跑
                yield return AcquireRequestSlot();

                // 战报是链路可用性的唯一硬指标: 单条给正常超时, 多通道时压缩到 10s
                List<string> chain = ChannelChain();
                int reportTimeoutSec = RequestTimeoutSeconds(chain.Count);
                for (int ci = 0; ci < chain.Count; ci++)
                {
                    string baseUrl = chain[ci];
                    string reportUrl = baseUrl + "/api/report";
                    result = null;
                    lastError = null;
                    lastCode = 0;

                    yield return PostJson(reportUrl, payload, delegate (bool success, string body, string error, long code)
                    {
                        if (success)
                        {
                            result = ParseReportResponse(body);
                            if (result == null)
                            {
                                // 解析失败也要留痕, 否则线上只看到"没结算"却不知道为什么
                                string raw = body ?? "";
                                lastError = "unparsable response: " + raw.Substring(0, System.Math.Min(160, raw.Length));
                            }
                        }
                        else
                        {
                            lastError = error;
                            lastCode = code;
                        }
                    }, reportTimeoutSec);

                    // SSL/TLS 握手失败就地抢修一次: 换全新 TLS 连接重发
                    if (result == null && IsTransientTlsError(lastError))
                    {
                        PcsrLog.LogInfo("[PeakCSR] 战报 SSL 握手失败，重建 TLS 连接重试: " + lastError);
                        lastError = null;
                        yield return PostJsonFreshTls(reportUrl, payload, delegate (bool success, string body, string error, long code)
                        {
                            if (success)
                            {
                                result = ParseReportResponse(body);
                                if (result == null)
                                {
                                    string raw = body ?? "";
                                    lastError = "unparsable response: " + raw.Substring(0, System.Math.Min(160, raw.Length));
                                }
                            }
                            else
                            {
                                lastError = error;
                                lastCode = code;
                            }
                        });
                    }

                    if (result != null)
                    {
                        MarkChannelOk(baseUrl);
                        break;
                    }

                    // 连接层失败才换下一条通道; 可解析响应(待对手)不换道
                    HttpResult probe = new HttpResult();
                    probe.Ok = false;
                    probe.Code = lastCode;
                    probe.Error = lastError ?? "";
                    if (IsConnectivityError(probe))
                    {
                        MarkChannelFailed(baseUrl);
                        if (ci + 1 < chain.Count)
                        {
                            PcsrLog.LogWarning("[PeakCSR] 战报通道失败 @ " + baseUrl + ", 切换到下一条通道");
                            continue;
                        }
                    }
                    break;
                }
                ReleaseRequestSlot();


                if (result != null && result.Settled)
                {
                    PcsrLog.LogInfo("[PeakCSR] 战报上报成功 (第 " + (attempt + 1) + " 次, "
                        + result.VerifyMethod + "): ELO " + result.AuthElo);
                    if (onSettled != null) onSettled(result);
                    yield break;
                }

                // 服务器给过可解析响应 (待对手/待上游) 就记住, 之后用来区分"等对手"与"根本打不通"
                if (result != null) lastResult = result;

                PcsrLog.LogInfo("[PeakCSR] 战报第 " + (attempt + 1) + "/" + attempts
                    + " 次上报未结算 (等待对手上报或上游核验)"
                    + (lastError != null ? "，错误: " + lastError : "")
                    + "，将在后续重试。");
            }

            // 只有"首次完整阶梯"才入队; 队列自己的单次重投失败了由队列自己安排下次
            if (useRetryLadder)
            {
                PcsrLog.LogWarning("[PeakCSR] 战报重试窗口内始终未结算，已登记为待补传 (房间 " + inviteCode + ", 种子 " + seed + ")。");
                LadderSyncService sync = LadderSyncService.Instance;
                if (sync != null) sync.EnqueuePendingReport(request);
            }

            if (lastResult != null)
            {
                // 云端已受理, 只是还没结算
                if (onSettled != null) onSettled(lastResult);
                yield break;
            }
            // 一次可用响应都没拿到: 明确回一个"投递失败", 让界面显示真实状态而不是"待结算"
            ReportResult failed = new ReportResult();
            failed.Failed = true;
            failed.VerifyMethod = "report_failed";
            failed.AuthElo = -1;
            if (onSettled != null) onSettled(failed);
        }

        public sealed class ReportResult
        {
            public bool Settled;
            public bool IsVoid;
            // 云端给出 pending 时的具体原因 (上游未通过的环节), 用于线上定位
            public string UpstreamReason = "";
            // -1 表示响应里没有权威分 (云端仍在等对手/待上游核验)。
            public int AuthElo = -1;
            public string VerifyMethod = "cloud";
            // 防刷环拦截原因 (boost_fast_ring / boost_volume_cap)
            public string AntiBoostBlock = "";
            // 服务器根本没有给出可用响应 (网络失败/无法解析): 与"已受理但等对手"必须区分开
            public bool Failed;

            // 云端顺带回带的权威档案快照 (分数 + 胜负统计)
            public CloudProfile Profile;

            // 只有"已结算 + 拿到合法权威分"才允许覆盖本地档案
            public bool HasAuthoritativeElo
            {
                get { return Settled && AuthElo > 0; }
            }

            // 拿到完整权威档案才算"可整份收敛"
            public bool HasAuthoritativeProfile
            {
                get { return HasAuthoritativeElo && Profile != null; }
            }
        }

        private static ReportResult ParseReportResponse(string body)
        {
            try
            {
                JObject resp = JObject.Parse(body);
                string status = resp["status"] != null ? resp["status"].ToString() : "";
                bool settled = status == "settled" || status == "already_settled" || status == "settled_void";
                ReportResult r = new ReportResult();
                r.Settled = settled;
                r.IsVoid = resp["isVoid"] != null && resp["isVoid"].Type != JTokenType.Null && resp["isVoid"].Value<bool>();
                // pending_opponent_or_upstream 响应里没有 elo 字段, 必须保持 -1 而不是 0
                JToken eloToken = resp["elo"];
                if (eloToken != null && eloToken.Type != JTokenType.Null)
                {
                    try { r.AuthElo = eloToken.Value<int>(); }
                    catch { r.AuthElo = -1; }
                }
                r.VerifyMethod = resp["verifyMethod"] != null ? resp["verifyMethod"].ToString() : "cloud";
                r.UpstreamReason = resp["upstreamReason"] != null ? resp["upstreamReason"].ToString() : "";
                r.AntiBoostBlock = resp["antiBoostBlock"] != null && resp["antiBoostBlock"].Type != JTokenType.Null
                    ? resp["antiBoostBlock"].ToString() : "";

                // 权威档案快照: 老云端没有该字段时保持 null, 调用方退化处理
                JToken prof = resp["profile"];
                if (prof != null && prof.Type == JTokenType.Object)
                {
                    try
                    {
                        CloudProfile p = ParseProfile(prof);
                        p.Loaded = true;
                        r.Profile = p;
                    }
                    catch (Exception ex)
                    {
                        PcsrLog.LogWarning("[PeakCSR] 解析结算应答档案快照失败: " + ex.Message);
                        r.Profile = null;
                    }
                }
                return r;
            }
            catch
            {
                return null;
            }
        }

        private static int PlayerProfileSeed()
        {
            MatchCoordinator c = MatchCoordinator.Instance;
            return c != null ? c.Profile.SeedElo : 1000;
        }

        // 从错误响应里取出可读错误码, 便于界面翻译 (Nickname already taken / Nickname cooldown)
        private static string ParseProfileError(string body)
        {
            if (string.IsNullOrEmpty(body)) return null;
            try
            {
                JObject root = JObject.Parse(body);
                string err = root["error"] != null ? root["error"].ToString() : null;
                if (err == "Nickname cooldown" && root["cooldownHours"] != null)
                {
                    return "Nickname cooldown:" + root["cooldownHours"].Value<int>();
                }
                return err;
            }
            catch
            {
                return null;
            }
        }

        private static CloudProfile ParseProfile(JToken prof)
        {
            return new CloudProfile
            {
                SteamId = Str(prof, "steam_id"),
                PlayerName = Str(prof, "player_name", "Player"),
                Nickname = Str(prof, "nickname", ""),
                Elo = Int(prof, "elo", 1000),
                PeakElo = Int(prof, "peak_elo", 1000),
                Wins = Int(prof, "wins", 0),
                Losses = Int(prof, "losses", 0),
                Draws = Int(prof, "draws", 0),
                Streak = Int(prof, "streak", 0),
                BestStreak = Int(prof, "best_streak", 0),
                WinsAllPeak = Int(prof, "wins_all_peak", 0),
                LossesAllPeak = Int(prof, "losses_all_peak", 0),
                WinsHardcore = Int(prof, "wins_hardcore", 0),
                LossesHardcore = Int(prof, "losses_hardcore", 0),
                WinsSprint = Int(prof, "wins_sprint", 0),
                LossesSprint = Int(prof, "losses_sprint", 0),
                GamesAllPeak = Int(prof, "games_all_peak", 0),
                GamesHardcore = Int(prof, "games_hardcore", 0),
                GamesSprint = Int(prof, "games_sprint", 0),
                FavoriteMap = Int(prof, "favorite_map", -1),
                DislikedMap = Int(prof, "disliked_map", -1),
                FavoriteAscent = Int(prof, "favorite_ascent", -999),
                FavoriteFormat = Int(prof, "favorite_format", -1),
                Country = PcsrCountries.Normalize(Str(prof, "country", "")),
                AccountStatus = ParseAccountStatus(prof["account_status"] as JObject)
            };
        }

        private static CloudAccountStatus ParseAccountStatus(JObject o)
        {
            if (o == null) return null;
            CloudAccountStatus s = new CloudAccountStatus
            {
                Status = Str(o, "status", "good"),
                Reason = Str(o, "reason", ""),
                Banned = Bool(o, "banned"),
                Permanent = Bool(o, "permanent"),
                BanUntilAtMs = Long(o, "banUntilAt", 0),
                CooldownUntilMs = Long(o, "cooldownUntil", 0),
                CooldownActive = Bool(o, "cooldownActive"),
                RemainingMs = Long(o, "remainingMs", 0),
                CooldownStage = Int(o, "cooldownStage", 0),
                Marked = Bool(o, "marked"),
                Warnings = Int(o, "warnings", 0),
                StrikesInCycle = Int(o, "strikesInCycle", 0)
            };
            JToken ex = o["exploitStats"];
            if (ex != null && ex.Type == JTokenType.Object)
            {
                s.HardHits = Int(ex, "hardHits", 0);
                s.BlockingHits = Int(ex, "blockingHits", 0);
                s.SuspiciousRows = Int(ex, "suspiciousRows", 0);
                s.ForceWinEvents = Int(ex, "forceWinEvents", 0);
                s.LastExploitAtMs = Long(ex, "lastExploitAt", 0);
                JArray kindsArr = ex["lastExploitKinds"] as JArray;
                if (kindsArr != null) s.LastExploitKinds = string.Join("+", kindsArr.ToObject<string[]>());
                s.LastRecordAtMs = Long(ex, "lastRecordAt", 0);
                JArray reasonsArr = ex["lastReasons"] as JArray;
                if (reasonsArr != null) s.LastReasons = string.Join(",", reasonsArr.ToObject<string[]>());
                JArray kinds = ex["kinds"] as JArray;
                if (kinds != null)
                {
                    for (int i = 0; i < kinds.Count; i++)
                    {
                        string k = Str(kinds[i], "kind", "");
                        if (!string.IsNullOrEmpty(k)) s.KindCounts.Add(new KeyValuePair<string, int>(k, Int(kinds[i], "count", 0)));
                    }
                }
            }
            return s;
        }

        public IEnumerator FetchInboxMessages(string steamId, Action<List<CloudInboxMessage>> onDone)
        {
            if (string.IsNullOrEmpty(steamId))
            {
                if (onDone != null) onDone(null);
                yield break;
            }
            HttpResult res = null;
            yield return GetWithFailover("/api/inbox?steamId=" + UnityWebRequest.EscapeURL(steamId), r => res = r);
            if (res == null || !res.Ok)
            {
                if (onDone != null) onDone(null);
                yield break;
            }
            try
            {
                JObject root = JObject.Parse(res.Text);
                List<CloudInboxMessage> list = new List<CloudInboxMessage>();
                JArray arr = root["messages"] as JArray;
                if (arr != null)
                {
                    for (int i = 0; i < arr.Count; i++)
                    {
                        list.Add(new CloudInboxMessage
                        {
                            Id = Str(arr[i], "id", ""),
                            Title = Str(arr[i], "title", ""),
                            Body = Str(arr[i], "body", ""),
                            Type = Str(arr[i], "type", "SYSTEM"),
                            Markdown = Bool(arr[i], "markdown"),
                            CreatedAtMs = Long(arr[i], "createdAt", 0)
                        });
                    }
                }
                if (onDone != null) onDone(list);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 解析定向收件箱失败: " + ex.Message);
                if (onDone != null) onDone(null);
            }
        }

        private static string Str(JToken t, string key, string fallback = "")
        {
            JToken v = t[key];
            return (v != null && v.Type != JTokenType.Null) ? v.ToString() : fallback;
        }

        private static int Int(JToken t, string key, int fallback)
        {
            JToken v = t[key];
            if (v == null || v.Type == JTokenType.Null) return fallback;
            try { return v.Value<int>(); } catch { return fallback; }
        }

        private static long Long(JToken t, string key, long fallback)
        {
            JToken v = t[key];
            if (v == null || v.Type == JTokenType.Null) return fallback;
            try { return v.Value<long>(); } catch { return fallback; }
        }

        private static float Float(JToken t, string key, float fallback)
        {
            JToken v = t[key];
            if (v == null || v.Type == JTokenType.Null) return fallback;
            try { return v.Value<float>(); } catch { return fallback; }
        }

        private static bool Bool(JToken t, string key)
        {
            JToken v = t[key];
            if (v == null || v.Type == JTokenType.Null) return false;
            try { return v.Value<bool>(); } catch { return false; }
        }
    }
}
