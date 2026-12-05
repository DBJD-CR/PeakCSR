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
    // 云端天梯条目 (原 CloudRankEntry; 分赛制战绩按 ModeRecord 语义平铺映射 DB 列)
    public sealed class CloudRankEntry
    {
        public int Rank;
        public string SteamId;
        public string PlayerName;
        // 玩家自定的 PCSR 昵称, 为空时回退到 Steam 昵称
        public string Nickname = "";
        public int Elo;
        public int Wins;
        public int Losses;
        public int Streak;
        public int BestStreak;
        // 分赛制战绩: 0 = 全山, 1 = 高难天阶, 2 = 单群系
        public int WinsAllPeak;
        public int LossesAllPeak;
        // 历史最高分
        public int PeakElo;
        public int WinsHardcore;
        public int LossesHardcore;
        public int WinsSprint;
        public int LossesSprint;
        public int GamesAllPeak;
        public int GamesHardcore;
        public int GamesSprint;
        public int FavoriteMap = -1;
        public int DislikedMap = -1;
        public int FavoriteAscent = -999;
        public int FavoriteFormat = -1;
        // 国籍 (ISO 3166-1 alpha-2 大写), 空串 = 未设置
        public string Country = PcsrCountries.Unset;

        public string DisplayName
        {
            get
            {
                string nick = PlayerNameSanitizer.Clean(Nickname);
                if (!string.IsNullOrEmpty(nick)) return nick;
                string steam = PlayerNameSanitizer.Clean(PlayerName);
                return string.IsNullOrEmpty(steam) ? "" : steam;
            }
        }
    }

    // 云端个人档案 (原 CloudProfile)
    public sealed class CloudProfile
    {
        public string SteamId = "";
        public string PlayerName = "";
        public string Nickname = "";
        public int Elo = 1000;
        public int PeakElo = 1000;
        public int Wins;
        public int Losses;
        public int Draws;
        public int Streak;
        public int BestStreak;
        public int WinsAllPeak;
        public int LossesAllPeak;
        public int WinsHardcore;
        public int LossesHardcore;
        public int WinsSprint;
        public int LossesSprint;
        public int GamesAllPeak;
        public int GamesHardcore;
        public int GamesSprint;
        public int FavoriteMap = -1;
        public int DislikedMap = -1;
        public int FavoriteAscent = -999;
        public int FavoriteFormat = -1;
        public string Country = PcsrCountries.Unset;
        public int GlobalRank;
        public bool Loaded;

        public string DisplayName
        {
            get
            {
                string nick = PlayerNameSanitizer.Clean(Nickname);
                if (!string.IsNullOrEmpty(nick)) return nick;
                string steam = PlayerNameSanitizer.Clean(PlayerName);
                return string.IsNullOrEmpty(steam) ? "" : steam;
            }
        }

        // 工厂: 从天梯行构造档案预览 (取代 UI 层 20 行手工字段搬运)
        public static CloudProfile FromEntry(CloudRankEntry e)
        {
            return new CloudProfile
            {
                SteamId = e.SteamId,
                PlayerName = e.PlayerName,
                Nickname = e.Nickname,
                Elo = e.Elo,
                // 榜单行缺失 peak_elo 时退回当前分, 不能凭空显示成 0
                PeakElo = e.PeakElo > 0 ? e.PeakElo : e.Elo,
                Wins = e.Wins,
                Losses = e.Losses,
                Streak = e.Streak,
                BestStreak = e.BestStreak,
                WinsAllPeak = e.WinsAllPeak,
                LossesAllPeak = e.LossesAllPeak,
                WinsHardcore = e.WinsHardcore,
                LossesHardcore = e.LossesHardcore,
                WinsSprint = e.WinsSprint,
                LossesSprint = e.LossesSprint,
                GamesAllPeak = e.GamesAllPeak,
                GamesHardcore = e.GamesHardcore,
                GamesSprint = e.GamesSprint,
                FavoriteMap = e.FavoriteMap,
                DislikedMap = e.DislikedMap,
                FavoriteAscent = e.FavoriteAscent,
                FavoriteFormat = e.FavoriteFormat,
                Country = e.Country,
                GlobalRank = e.Rank,
                Loaded = true
            };
        }

        public int TotalGames { get { return Wins + Losses + Draws; } }
        public int WinRatePercent
        {
            get
            {
                int total = Wins + Losses;
                return total > 0 ? Mathf.RoundToInt(Wins * 100f / total) : 0;
            }
        }
        public int ModeWinRatePercent(int format)
        {
            int w = format == 2 ? WinsSprint : (format == 1 ? WinsHardcore : WinsAllPeak);
            int l = format == 2 ? LossesSprint : (format == 1 ? LossesHardcore : LossesAllPeak);
            return (w + l) > 0 ? Mathf.RoundToInt(w * 100f / (w + l)) : 0;
        }
    }

    // 云端历史战绩行 (原 CsrHistoryEntry)
    // 云端战报分段行 (与 match_splits 的 JSON 结构一致)
    public sealed class CloudSplitDto
    {
        public string Key = "";
        public long SegMs;
        public long CumMs;
        public bool Estimated;
        public bool Reached;
    }

    public sealed class CsrHistoryEntry
    {
        public string MatchKey = "";
        public string InviteCode = "";
        public int Seed;
        public bool Won;
        public bool IsVoid;
        public string OpponentSteamId = "";
        // 云端 history 现在 LEFT JOIN players 带回对手昵称, 老库没留行时为空
        public string OpponentName = "";
        public int Delta;
        public int EloBefore;
        public int EloAfter;
        public int LevelIndex;
        public string BiomeLabel = "";
        public int Ascent;
        public int Format;
        public int Route;
        public long DurationMs;
        public float MyProgress;
        public float OppProgress;
        public long SettledAtMs;
    }

    // 全服在线聚合 (来自 /api/presence)
    public sealed class PresenceSnapshot
    {
        public int Online;
        public int Waiting;
        public int Active;
        public long RefreshedAtMs;
        public bool Empty;
        public readonly List<PresenceFormatRow> Formats = new List<PresenceFormatRow>();
        public readonly List<PresenceCellRow> Cells = new List<PresenceCellRow>();
    }

    public sealed class PresenceFormatRow
    {
        public int Format;
        public int Waiting;
        public int Active;
        public int Players;
    }

    public sealed class PresenceCellRow
    {
        public int Format;
        public int Ascent;
        public int Waiting;
        public int Active;
        public int Players;
    }

    // 纯 HTTP/JSON API 客户端与请求签名 (原 CloudLeaderboardService 通信部分收口)
    // 只负责"发请求 + 解 DTO", 不产出本地化文案; 文案由 LadderSyncService 转 ViewModel 状态
    public sealed class CloudLadderClient
    {
        private const string SharedCloudSalt = "PEAKCSR_CLOUD_V1_2026";
        // PB 上传的合理区间, 必须与 cloudflare/src/handlers/pbs.js 的 MIN/MAX_TIME_MS 一致
        private const long PbUploadMinMs = 30L * 1000L;
        private const long PbUploadMaxMs = 6L * 60L * 60L * 1000L;
        // 兜底地址与 ModConfig 的默认值保持同一来源, 避免两处漂移
        private static readonly string DefaultWorkerUrl = ModConfig.DefaultCloudApiUrl;
        // 完整天梯窗口的容量上限
        private const int LeaderboardFetchLimit = 50;

        // ===== 超时策略 =====
        private const int PrimaryTimeoutSeconds = 30;
        // 自动模式下若有多条通道, 单条超时缩短
        private const int MultiChannelTimeoutSeconds = 10;

        // 当前应采用的单条请求超时
        private int RequestTimeoutSeconds(int channelCount)
        {
            return channelCount > 1 ? MultiChannelTimeoutSeconds : PrimaryTimeoutSeconds;
        }

        private readonly Func<string> _baseUrlSource;

        public CloudLadderClient(Func<string> baseUrlSource)
        {
            _baseUrlSource = baseUrlSource;
        }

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

        // 内置默认地址
        private static string FallbackUrl()
        {
            string raw = "";
            try
            {
                if (Plugin.Instance != null && Plugin.Instance.CloudApiUrl != null)
                {
                    raw = NormalizeBase(Plugin.Instance.CloudApiUrl.Value);
                }
            }
            catch
            {
            }
            if (string.IsNullOrEmpty(raw))
            {
                raw = DefaultWorkerUrl;
            }
            int apiIdx = raw.IndexOf("/api/", StringComparison.OrdinalIgnoreCase);
            if (apiIdx > 0)
            {
                raw = raw.Substring(0, apiIdx);
            }
            return raw.TrimEnd('/');
        }

        // 读取玩家在手册里选的接入点策略; 任何异常都退回"自动"
        private static int EndpointMode()
        {
            try
            {
                if (Plugin.Instance != null && Plugin.Instance.CloudEndpointMode != null)
                {
                    return Mathf.Clamp(Plugin.Instance.CloudEndpointMode.Value,
                        ModConfig.EndpointAuto, ModConfig.EndpointLegacySelfHost);
                }
            }
            catch
            {
            }
            return ModConfig.EndpointAuto;
        }

        // ===== 通道故障切换状态 =====
        // 记录最近一次成功的地址, 下次请求优先从它开始, 避免每次先撞坏通道
        private static string _lastGoodBase = "";
        // 失败通道的冷却表 (地址 -> 失败时刻), 冷却期内排到链尾
        private static readonly Dictionary<string, float> _channelFailedAt = new Dictionary<string, float>();
        private const float ChannelCooldownSeconds = 60f;

        private static void MarkChannelOk(string baseUrl)
        {
            if (!string.IsNullOrEmpty(baseUrl)) _lastGoodBase = baseUrl;
            _channelFailedAt.Remove(baseUrl);
        }

        private static void MarkChannelFailed(string baseUrl)
        {
            if (string.IsNullOrEmpty(baseUrl)) return;
            _channelFailedAt[baseUrl] = Time.realtimeSinceStartup;
        }

        // 手册切接入点 / 玩家改配置后清掉记忆, 让新策略立即生效
        public static void ResetChannelState()
        {
            _lastGoodBase = "";
            _channelFailedAt.Clear();
        }

        private static void AddChannel(List<string> list, string raw)
        {
            string s = NormalizeBase(raw);
            if (string.IsNullOrEmpty(s)) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], s, StringComparison.OrdinalIgnoreCase)) return;
            }
            list.Add(s);
        }

        // 当前接入模式对应的有序通道链 (索引越小越优先)
        public List<string> ChannelChain()
        {
            List<string> list = new List<string>();
            int mode = EndpointMode();

            if (mode == ModConfig.EndpointDirectCf)
            {
                AddChannel(list, ModConfig.LegacyWorkersDevUrl);
                return SortByHealth(list);
            }
            if (mode == ModConfig.EndpointLegacySelfHost)
            {
                AddChannel(list, ModConfig.LegacySelfHostUrl);
                return SortByHealth(list);
            }

            // 自动: 显式注入 / 玩家手填的地址最优先
            if (_baseUrlSource != null)
            {
                AddChannel(list, _baseUrlSource());
            }
            string fromCfg = "";
            try
            {
                if (Plugin.Instance != null && Plugin.Instance.CloudApiUrl != null)
                {
                    fromCfg = NormalizeBase(Plugin.Instance.CloudApiUrl.Value);
                }
            }
            catch
            {
            }
            // 玩家自己填的地址(非出厂值) -> 只走这一条, 尊重玩家选择
            if (!string.IsNullOrEmpty(fromCfg) && !IsStockBase(fromCfg))
            {
                AddChannel(list, fromCfg);
                return SortByHealth(list);
            }

            // 官方优先中转必须排第一, 再用远程下发补足后续通道
            AddChannel(list, ModConfig.DefaultRelayUrl);
            List<string> remote = CloudEndpointResolver.AutoChannels();
            for (int i = 0; i < remote.Count; i++)
            {
                // 旧自建隧道不在自动链内; Cloudflare 直连固定垫底, 避免远程把它提到中转前面
                if (IsLegacySelfHost(remote[i])) continue;
                if (IsCloudflareDirect(remote[i])) continue;
                AddChannel(list, remote[i]);
            }
            AddChannel(list, ModConfig.LegacyWorkersDevUrl);
            return SortByHealth(list);
        }

        // 按"上次成功优先 + 失败冷却后排"重排通道
        // 只允许非出厂通道被"上次成功"提前: 否则国内裸连失败一次后,
        // Cloudflare 直连会一直顶在中转前面, 首选项就名不副实了
        private static List<string> SortByHealth(List<string> list)
        {
            if (list.Count <= 1) return list;
            float now = Time.realtimeSinceStartup;
            List<string> ordered = new List<string>(list.Count);
            string anchor = _lastGoodBase;
            bool anchorIsStock = string.IsNullOrEmpty(anchor) || IsStockBase(anchor);
            // 1) 上次成功的地址 (仅限非出厂通道)
            if (!anchorIsStock)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (string.Equals(list[i], anchor, StringComparison.OrdinalIgnoreCase))
                    {
                        ordered.Add(list[i]);
                        break;
                    }
                }
            }
            // 2) 其余未在冷却期的地址
            for (int i = 0; i < list.Count; i++)
            {
                string url = list[i];
                if (!anchorIsStock && string.Equals(url, anchor, StringComparison.OrdinalIgnoreCase)) continue;
                float failedAt;
                if (_channelFailedAt.TryGetValue(url, out failedAt) && now - failedAt < ChannelCooldownSeconds) continue;
                ordered.Add(url);
            }
            // 3) 冷却期内的地址垫底
            for (int i = 0; i < list.Count; i++)
            {
                string url = list[i];
                if (ordered.Contains(url)) continue;
                ordered.Add(url);
            }
            return ordered;
        }

        private static bool IsLegacySelfHost(string url)
        {
            return string.Equals(NormalizeBase(url), NormalizeBase(ModConfig.LegacySelfHostUrl),
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsCloudflareDirect(string url)
        {
            return string.Equals(NormalizeBase(url), NormalizeBase(ModConfig.LegacyWorkersDevUrl),
                StringComparison.OrdinalIgnoreCase);
        }

        // 主用地址: 通道链最优先的一条
        public string BaseUrl()
        {
            List<string> chain = ChannelChain();
            if (chain.Count > 0) return chain[0];
            return FallbackUrl();
        }

        // 这个地址是不是"出厂值"(内置默认或旧版默认)
        private static bool IsStockBase(string normalized)
        {
            if (string.IsNullOrEmpty(normalized)) return true;
            string def = NormalizeBase(ModConfig.DefaultCloudApiUrl);
            string legacy = NormalizeBase(ModConfig.LegacyWorkersDevUrl);
            string selfHost = NormalizeBase(ModConfig.LegacySelfHostUrl);
            return string.Equals(normalized, def, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, legacy, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, selfHost, StringComparison.OrdinalIgnoreCase);
        }

        // 当前实际使用的地址 (通道链最优先一条, 供界面显示)
        public string ActiveBaseUrl()
        {
            return BaseUrl();
        }

        private static string NormalizeBase(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.Trim();
            int apiIdx = s.IndexOf("/api/", StringComparison.OrdinalIgnoreCase);
            if (apiIdx > 0) s = s.Substring(0, apiIdx);
            return s.TrimEnd('/');
        }


        // 一次 HTTP 往返的完整快照
        public sealed class HttpResult
        {
            public bool Ok;
            public long Code;
            public string Error = "";
            public string Text = "";
            public string Url = "";
            public int ElapsedMs;
        }

        // 判断一次请求失败是否属于"通道不健康"(值得换通道重试)
        //   4xx   = 业务结论(参数错/签名错/不存在), 通道没问题, 绝不切换
        //   5xx   = 网关/上游故障, 尤其 502/503/504 必须切换
        //   无状态码 = 连接层失败, 切换
        private static bool IsConnectivityError(HttpResult r)
        {
            if (r == null) return true;
            if (r.Ok) return false;

            long code = r.Code;

            // 5xx: 服务端自身或它的上游挂了, 换条路走
            if (code == 502 || code == 503 || code == 504) return true;
            // 其他 5xx 也按"通道不健康"处理: 没理由指望换个地址会更糟
            if (code >= 500 && code <= 599) return true;
            // 4xx: 服务器正常应答并给出了业务结论, 通道是好的
            if (code >= 400 && code <= 499) return false;
            // 其他有状态码(2xx/3xx) 说明其实成功了
            if (code > 0) return false;

            // 没有状态码 = 根本没建立有效对话
            string e = (r.Error ?? "").ToLowerInvariant();
            return e.Contains("cannot resolve") || e.Contains("no address")
                || e.Contains("timeout") || e.Contains("timed out")
                || e.Contains("ssl") || e.Contains("tls") || e.Contains("certificate")
                || e.Contains("connection reset") || e.Contains("cannot connect")
                || e.Contains("network is unreachable") || e.Contains("connection refused");
        }


        public bool IsCloudConfigured()
        {
            string url = BaseUrl();
            return !string.IsNullOrEmpty(url) && url.StartsWith("http", StringComparison.OrdinalIgnoreCase);
        }

        // ===== 请求串行闸门 =====
        private static int _inFlightRequests;
        private static float _lastRequestEndedAt = -999f;
        // 两次请求之间的最小间隔: 给 frpc 留出建数据连接的时间
        private const float MinRequestGapSeconds = 0.35f;

        private IEnumerator AcquireRequestSlot()
        {
            while (_inFlightRequests > 0)
            {
                yield return new WaitForSecondsRealtime(0.1f);
            }
            _inFlightRequests++;
            float gap = Time.realtimeSinceStartup - _lastRequestEndedAt;
            if (gap < MinRequestGapSeconds)
            {
                yield return new WaitForSecondsRealtime(MinRequestGapSeconds - gap);
            }
        }

        // 每帧兜底检查: 超过单次请求最坏耗时的两倍仍未归零, 就强制复位。
        private static float _slotLeakSince = -1f;

        public static void TickRequestSlotWatchdog()
        {
            if (_inFlightRequests <= 0)
            {
                _slotLeakSince = -1f;
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (_slotLeakSince < 0f)
            {
                _slotLeakSince = now;
                return;
            }
            if (now - _slotLeakSince < PrimaryTimeoutSeconds * 2)
            {
                return;
            }
            PcsrLog.LogWarning("[PeakCSR] 请求闸门疑似泄漏 (在途 " + _inFlightRequests
                + ") 已强制复位，避免后续请求全部卡死。");
            _inFlightRequests = 0;
            _slotLeakSince = -1f;
        }

        private static void ReleaseRequestSlot()
        {
            if (_inFlightRequests > 0) _inFlightRequests--;
            _lastRequestEndedAt = Time.realtimeSinceStartup;
        }

        // ===== 所有 GET 端点的统一出口 =====
        // 返回值一定是 HttpResult 快照, 不再是会被 Dispose 的 UnityWebRequest
        private IEnumerator GetWithFailover(string apiPath, Action<HttpResult> onDone)
        {
            yield return AcquireRequestSlot();
            HttpResult snap = null;
            try
            {
                List<string> chain = ChannelChain();
                int timeoutSec = RequestTimeoutSeconds(chain.Count);
                for (int i = 0; i < chain.Count; i++)
                {
                    string baseUrl = chain[i];
                    string fullUrl = baseUrl + apiPath;

                    UnityWebRequest req = UnityWebRequest.Get(fullUrl);
                    req.timeout = timeoutSec;

                    // 让中转节点能在日志里区分"游戏"与"管理页"
                    req.SetRequestHeader("X-Pcsr-Client", "unity/" + Plugin.PluginVersion);

                    float t0 = Time.realtimeSinceStartup;
                    yield return req.SendWebRequest();
                    int elapsedMs = Mathf.RoundToInt((Time.realtimeSinceStartup - t0) * 1000f);

                    // Dispose 之前必须把一切都拷成纯数据, 详见 HttpResult 的注释
                    snap = Snapshot(req, fullUrl, elapsedMs);
                    req.Dispose();

                    if (snap.Ok)
                    {
                        MarkChannelOk(baseUrl);
                        // 成功一律安静: 天梯/战绩每 60s 就会拉一次, 无条件打日志会刷满屏幕
                        LogHttpVerbose("[PeakCSR] GET " + apiPath + " -> " + snap.Code + " " + elapsedMs
                            + "ms res=" + snap.Text.Length + "B @ " + baseUrl);
                        break;
                    }

                    if (IsConnectivityError(snap))
                    {
                        // 通道层失败: 标记冷却并尝试下一条
                        MarkChannelFailed(baseUrl);
                        PcsrLog.LogWarning("[PeakCSR] GET " + apiPath + " 通道失败 " + elapsedMs + "ms @ "
                            + baseUrl + " -> " + (snap.Code > 0 ? ("HTTP " + snap.Code) : snap.Error)
                            + (i + 1 < chain.Count ? ", 切换到下一条通道" : ", 已无可用通道"));
                        continue;
                    }

                    // 4xx 等业务结论: 通道本身没问题, 不再换道
                    break;
                }
            }
            finally
            {
                ReleaseRequestSlot();
            }

            if (onDone != null) onDone(snap);
        }

        // 把一次请求的所有事实拷出来; req 之后随时可以被 Dispose
        private static HttpResult Snapshot(UnityWebRequest req, string url, int elapsedMs)
        {
            HttpResult r = new HttpResult();
            r.Url = url;
            r.ElapsedMs = elapsedMs;
            if (req == null)
            {
                r.Error = "request was null";
                return r;
            }
            try
            {
                r.Ok = req.result == UnityWebRequest.Result.Success;
                r.Code = req.responseCode;
                r.Error = req.error ?? "";
                if (req.downloadHandler != null)
                {
                    string text = req.downloadHandler.text;
                    r.Text = text ?? "";
                }
            }
            catch (Exception ex)
            {
                // 拷贝阶段就炸了: 当成一次失败请求, 绝不把异常漏给协程
                r.Ok = false;
                r.Error = "snapshot failed: " + ex.Message;
                PcsrLog.LogWarning("[PeakCSR] 读取响应内容失败: " + ex.Message + " @ " + url);
            }
            return r;
        }

        // 详细请求日志开关 (cfg Cloud/VerboseHttpLog), 排查期打开
        private static void LogHttpVerbose(string line)
        {
            try
            {
                if (VerboseHttpLog()) PcsrLog.LogInfo(line);
            }
            catch
            {
            }
        }

        private static bool VerboseHttpLog()
        {
            try
            {
                if (Plugin.Instance == null) return false;
                BepInEx.Configuration.ConfigEntry<bool> e = Plugin.Instance.VerboseHttpLog;
                return e != null && e.Value;
            }
            catch
            {
                return false;
            }
        }

        // POST 的串行出口: 按通道链逐条尝试, 只有通道层失败才换道
        private IEnumerator PostWithFailover(string apiPath, JObject payload, Action<bool, string, string> onDone)
        {
            yield return AcquireRequestSlot();
            try
            {
                bool ok = false;
                string body = "";
                string error = null;

                List<string> chain = ChannelChain();
                int timeoutSec = RequestTimeoutSeconds(chain.Count);
                for (int i = 0; i < chain.Count; i++)
                {
                    string baseUrl = chain[i];
                    bool attemptOk = false;
                    string attemptBody = "";
                    string attemptErr = null;
                    long attemptCode = 0;

                    yield return PostJson(baseUrl + apiPath, payload, delegate (bool success, string b, string e, long code)
                    {
                        attemptOk = success; attemptBody = b; attemptErr = e; attemptCode = code;
                    }, timeoutSec);

                    ok = attemptOk; body = attemptBody; error = attemptErr;
                    if (attemptOk)
                    {
                        MarkChannelOk(baseUrl);
                        break;
                    }

                    // 只有连接层失败才值得换下一条; 4xx 等业务错误直接交回调用方
                    HttpResult probe = new HttpResult();
                    probe.Ok = false;
                    probe.Code = attemptCode;
                    probe.Error = attemptErr ?? "";
                    if (IsConnectivityError(probe))
                    {
                        MarkChannelFailed(baseUrl);
                        if (i + 1 < chain.Count)
                        {
                            PcsrLog.LogWarning("[PeakCSR] POST " + apiPath + " 通道失败 @ " + baseUrl
                                + ", 切换到下一条通道");
                            continue;
                        }
                    }
                    break;
                }

                if (onDone != null) onDone(ok, body, error);
            }
            finally
            {
                ReleaseRequestSlot();
            }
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

        // 历史战绩时间戳: 完整到年月日时分秒, 便于跨天回看
        public static string FormatHistoryClock(long utcMs)
        {
            if (utcMs <= 0) return "----";
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToOffset(RefreshClockOffset).ToString("yyyy-MM-dd HH:mm:ss");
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
            // 签名用的规范化串必须与服务端完全一致: 排序后拼 category:subKey:timeMs
            //
            // 剔除规则也要与服务端逐条对齐 (category/subKey 范围、timeMs 区间),
            // 否则服务端多剔除一条就会导致签名集合不同、永远 403。
            List<string> sigParts = new List<string>();
            for (int i = 0; i < pbs.Count; i++)
            {
                PersonalBest pb = pbs[i];
                if (pb == null) continue;
                // 纯平均样本也要能上行, 否则换设备统计会丢
                bool hasStat = pb.Finishes > 0 && pb.TotalMs > 0;
                if (!pb.IsValid && !hasStat) continue;
                // 与服务端 clampCategory / clampSubKey 的取值域一致
                int cat = (int)pb.Key.Category;
                if (cat < 0 || cat > 3) continue;
                if (pb.Key.SubKey < 0 || pb.Key.SubKey > 15) continue;
                // 与服务端 MIN/MAX_TIME_MS 一致 (30s ~ 6h)
                // 纯平均样本没有最快值, 用它自己的平均用时做过筛
                long uploadMs = pb.IsValid ? pb.TimeMs : (pb.TotalMs / pb.Finishes);
                if (uploadMs < PbUploadMinMs || uploadMs > PbUploadMaxMs) continue;

                arr.Add(new JObject
                {
                    ["category"] = cat,
                    ["subKey"] = pb.Key.SubKey,
                    ["timeMs"] = pb.TimeMs,
                    ["levelIndex"] = pb.LevelIndex,
                    ["seed"] = pb.Seed,
                    ["ascent"] = pb.Ascent,
                    ["format"] = (int)pb.Format,
                    ["achievedAt"] = pb.AchievedAtMs,
                    ["finishes"] = pb.Finishes,
                    ["totalMs"] = pb.TotalMs
                });
                sigParts.Add(cat + ":" + pb.Key.SubKey + ":" + pb.TimeMs);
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
                            Key = new PbKey((PbCategory)Int(it, "category", -1), Int(it, "subKey", -1)),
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

        // ===== 实时在线状态 (presence) =====
        public IEnumerator PushPresence(string steamId, string phase, int format, int ascent,
            string roomCode, Action<bool, PresenceSnapshot> onDone)
        {
            if (string.IsNullOrEmpty(steamId))
            {
                if (onDone != null) onDone(false, null);
                yield break;
            }

            JObject payload = new JObject();
            payload["steamId"] = steamId;
            payload["phase"] = phase ?? "queued";
            payload["format"] = format;
            payload["ascent"] = ascent;
            payload["roomCode"] = roomCode ?? "";
            payload["clientVer"] = Plugin.PluginVersion;

            bool ok = false;
            string body = "";
            yield return PostWithFailover("/api/presence", payload,
                delegate (bool success, string b, string e) { ok = success; body = b; });

            PresenceSnapshot snap = null;
            if (ok) snap = ParsePresence(body);
            if (onDone != null) onDone(ok && snap != null, snap);
        }

        // 只读聚合: 面板不排队时也能看到当前在线数
        public IEnumerator FetchPresenceSummary(Action<PresenceSnapshot> onDone)
        {
            HttpResult res = null;
            yield return GetWithFailover("/api/presence/summary", r => res = r);
            PresenceSnapshot snap = (res != null && res.Ok) ? ParsePresence(res.Text) : null;
            if (onDone != null) onDone(snap);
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
                snap.Waiting = Int(src, "waiting", 0);
                snap.Active = Int(src, "active", 0);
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

        // 单场战报分段: 本地归档未命中时才调用
        // onDone(我方分段, 对手分段); 两者都为 null 表示云端也没有
        public IEnumerator FetchReportDetail(string matchKey, Action<List<CloudSplitDto>, List<CloudSplitDto>> onDone)
        {
            string steamId = SteamIdentity.GetSteamId64();
            if (string.IsNullOrEmpty(matchKey) || string.IsNullOrEmpty(steamId))
            {
                if (onDone != null) onDone(null, null);
                yield break;
            }
            string path = "/api/reportdetail?matchKey=" + UnityWebRequest.EscapeURL(matchKey)
                + "&steamId=" + UnityWebRequest.EscapeURL(steamId);
            HttpResult res = null;
            yield return GetWithFailover(path, r => res = r);
            if (res == null || !res.Ok)
            {
                if (onDone != null) onDone(null, null);
                yield break;
            }
            {
                try
                {
                    JObject root = JObject.Parse(res.Text);
                    bool found = root["found"] != null && root["found"].Type != JTokenType.Null
                        && root["found"].Value<bool>();
                    if (!found)
                    {
                        if (onDone != null) onDone(null, null);
                        yield break;
                    }
                    if (onDone != null) onDone(ParseSplits(root["mySplits"] as JArray), ParseSplits(root["oppSplits"] as JArray));
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 解析战报分段失败: " + ex.Message);
                    if (onDone != null) onDone(null, null);
                }
            }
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
                    Reached = Bool(it, "reached")
                });
            }
            return list;
        }

        // 历史单次拉取条数: 与云端 history 接口的上限 500 对齐但留余量
        private const int HistoryFetchLimit = 300;

        public IEnumerator FetchHistory(string steamId, Action<List<CsrHistoryEntry>> onDone)
        {
            string path = "/api/history?limit=" + HistoryFetchLimit
                + "&steamId=" + UnityWebRequest.EscapeURL(steamId);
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
                                Won = Bool(item, "won"),
                                IsVoid = Bool(item, "isVoid"),
                                OpponentSteamId = Str(item, "opponentSteamId"),
                                OpponentName = Str(item, "opponentName"),
                                Delta = Int(item, "delta", 0),
                                EloBefore = Int(item, "eloBefore", 0),
                                EloAfter = Int(item, "eloAfter", 0),
                                LevelIndex = Int(item, "levelIndex", 0),
                                Ascent = Int(item, "ascent", 0),
                                Format = Int(item, "format", 0),
                                Route = Int(item, "route", 0),
                                DurationMs = Long(item, "durationMs", 0),
                                MyProgress = Float(item, "myProgress", 0f),
                                OppProgress = Float(item, "oppProgress", 0f),
                                SettledAtMs = Long(item, "settledAt", 0)
                            };
                            try { e.BiomeLabel = MapCatalogHelper.BiomeLabel(e.LevelIndex); } catch { }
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

        // 兼容旧调用: 不带国籍时按未设置上传
        public IEnumerator PushProfile(
            int favoriteMap, int dislikedMap, int favoriteAscent, int favoriteFormat, string nickname, bool keepNickname,
            Action<bool, string> onDone)
        {
            return PushProfile(favoriteMap, dislikedMap, favoriteAscent, favoriteFormat, nickname, keepNickname,
                PcsrCountries.Unset, onDone);
        }

        // keepNickname = true 时云端完全不碰昵称字段 (昵称编辑器的那条 "" 才是真正的清空)
        // country: 已归一的国籍码, 空串表示未设置
        public IEnumerator PushProfile(
            int favoriteMap, int dislikedMap, int favoriteAscent, int favoriteFormat, string nickname, bool keepNickname,
            string country, Action<bool, string> onDone)
        {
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
            if (s == null || !s.Present) return null;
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
                ["minTimeScale"] = System.Math.Round(s.MinTimeScale, 4),
                ["maxTimeScale"] = System.Math.Round(s.MaxTimeScale, 4),
                ["timeScaleFrames"] = s.TimeScaleFrames,
                ["pausedFrames"] = s.PausedFrames
            };
            return o;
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

        private static JArray BuildSplitsArray(List<CloudSplitDto> splits)
        {
            if (splits == null || splits.Count == 0) return null;
            JArray arr = new JArray();
            for (int i = 0; i < splits.Count && i < 16; i++)
            {
                CloudSplitDto s = splits[i];
                if (s == null || string.IsNullOrEmpty(s.Key) || s.CumMs <= 0) continue;
                arr.Add(new JObject
                {
                    ["key"] = s.Key,
                    ["segMs"] = s.SegMs,
                    ["cumMs"] = s.CumMs,
                    ["est"] = s.Estimated,
                    ["reached"] = s.Reached
                });
            }
            return arr.Count > 0 ? arr : null;
        }

        public IEnumerator ReportMatch(
            string inviteCode, string opponentSteamId, string opponentName, int opponentElo,
            string winnerSteamId, int seed, int levelIndex, int ascent, PcsrRuleFormat format, int route,
            long durationMs, float myProgress01, float oppProgress01, bool isVoid, string voidReason,
            Action<ReportResult> onSettled)
        {
            return ReportMatch(inviteCode, opponentSteamId, opponentName, opponentElo, winnerSteamId,
                seed, levelIndex, ascent, format, route, durationMs, myProgress01, oppProgress01,
                isVoid, voidReason, onSettled, true);
        }

        // singleShot = true: 只请求一次, 由外部队列控制重投节奏
        public IEnumerator ReportMatch(
            string inviteCode, string opponentSteamId, string opponentName, int opponentElo,
            string winnerSteamId, int seed, int levelIndex, int ascent, PcsrRuleFormat format, int route,
            long durationMs, float myProgress01, float oppProgress01, bool isVoid, string voidReason,
            Action<ReportResult> onSettled, bool useRetryLadder)
        {
            return ReportMatch(inviteCode, opponentSteamId, opponentName, opponentElo, winnerSteamId,
                seed, levelIndex, ascent, format, route, durationMs, myProgress01, oppProgress01,
                isVoid, voidReason, onSettled, useRetryLadder, null);
        }

        // mySplits: 我方分段 (可选, 不参与签名). 服务端按上报方身份写入 winner/loser 对应列
        public IEnumerator ReportMatch(
            string inviteCode, string opponentSteamId, string opponentName, int opponentElo,
            string winnerSteamId, int seed, int levelIndex, int ascent, PcsrRuleFormat format, int route,
            long durationMs, float myProgress01, float oppProgress01, bool isVoid, string voidReason,
            Action<ReportResult> onSettled, bool useRetryLadder, List<CloudSplitDto> mySplits)
        {
            return ReportMatch(inviteCode, opponentSteamId, opponentName, opponentElo, winnerSteamId,
                seed, levelIndex, ascent, format, route, durationMs, myProgress01, oppProgress01,
                isVoid, voidReason, onSettled, useRetryLadder, mySplits, null);
        }

        // integrity: RANKED RunSentinel 摘要 (可选)
        public IEnumerator ReportMatch(
            string inviteCode, string opponentSteamId, string opponentName, int opponentElo,
            string winnerSteamId, int seed, int levelIndex, int ascent, PcsrRuleFormat format, int route,
            long durationMs, float myProgress01, float oppProgress01, bool isVoid, string voidReason,
            Action<ReportResult> onSettled, bool useRetryLadder, List<CloudSplitDto> mySplits,
            MatchIntegritySummary integrity)
        {
            string mySteamId = SteamIdentity.GetSteamId64();
            string myName = PlayerNameSanitizer.Current();
            string cleanCode = inviteCode.Trim().ToUpperInvariant();
            int mySeedElo = Mathf.Clamp(PlayerProfileSeed(), EloEngine.MinSeedElo, EloEngine.MaxSeedElo);
            int oppSeedElo = Mathf.Clamp(opponentElo, EloEngine.MinSeedElo, EloEngine.MaxSeedElo);

            // 种子分与作废标记必须纳入签名, 否则可被篡改用于抬高首次建档基数或伪造 void
            // 顺序必须与 worker.js 的 rawSigStr 完全一致
            string rawSigStr = cleanCode + "|" + mySteamId + "|" + opponentSteamId + "|" + (winnerSteamId ?? "")
                + "|" + seed + "|" + ascent + "|" + (int)format
                + "|" + mySeedElo + "|" + oppSeedElo
                + "|" + (isVoid ? 1 : 0)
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
                ["route"] = route,
                ["durationMs"] = durationMs,
                // 进度补偿入参 (不参与签名, 云端会做 0~1 严格钳制)
                ["reporterProgress"] = Mathf.Clamp01(myProgress01),
                ["opponentProgress"] = Mathf.Clamp01(oppProgress01),
                ["isVoid"] = isVoid,
                ["voidReason"] = voidReason ?? "",
                ["signature"] = sig
            };

            // 分段不参与签名: 伪造分段没有收益 (不影响 ELO), 服务端会做长度与类型钳制
            JArray splitsArr = BuildSplitsArray(mySplits);
            if (splitsArr != null) payload["mySplits"] = splitsArr;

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
                if (sync != null)
                {
                    sync.EnqueuePendingReport(inviteCode, opponentSteamId, opponentName, opponentElo, winnerSteamId,
                        seed, levelIndex, ascent, format, route, durationMs, myProgress01, oppProgress01, isVoid, voidReason,
                        integrity);
                }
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

        // onDone(success, body, error, code): code 让调用方区分 4xx 业务错误与 5xx 通道故障
        private static IEnumerator PostJson(string url, JObject payload, Action<bool, string, string, long> onDone, int timeoutSeconds = 10)
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(payload.ToString());
            using (UnityWebRequest req = new UnityWebRequest(url, "POST"))
            {
                req.uploadHandler = new UploadHandlerRaw(bodyBytes);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.SetRequestHeader("X-Pcsr-Client", "unity/" + Plugin.PluginVersion);
                req.timeout = timeoutSeconds;

                float t0 = Time.realtimeSinceStartup;
                yield return req.SendWebRequest();
                int ms = Mathf.RoundToInt((Time.realtimeSinceStartup - t0) * 1000f);

                HttpResult snap = Snapshot(req, url, ms);
                if (snap.Ok) LogHttpVerbose("[PeakCSR] POST " + UrlPath(url) + " -> " + snap.Code + " " + ms
                    + "ms res=" + snap.Text.Length + "B");
                else PcsrLog.LogWarning("[PeakCSR] POST " + UrlPath(url) + " 失败 " + ms + "ms -> "
                    + (snap.Code > 0 ? ("HTTP " + snap.Code) : snap.Error));

                if (onDone != null)
                {
                    if (snap.Ok) onDone(true, snap.Text, null, snap.Code);
                    else onDone(false, snap.Text, snap.Error, snap.Code);
                }
            }
        }

        // 日志里只打路径, 避免把长 query (steamId 等) 刷满屏幕
        private static string UrlPath(string url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            try
            {
                int q = url.IndexOf('?');
                return q > 0 ? url.Substring(0, q) : url;
            }
            catch
            {
                return url;
            }
        }

        // UnityWebRequest 的 SSL 握手失败是"整条连接建不起来", 重发同一条请求多半还是失败。
        // 这里改用一次全新的长连接 (KeepAlive 关掉, 强制重建 TLS 会话) 再试一次
        private static IEnumerator PostJsonFreshTls(string url, JObject payload, Action<bool, string, string, long> onDone)
        {
            yield return new WaitForSecondsRealtime(0.6f);
            byte[] bodyBytes = Encoding.UTF8.GetBytes(payload.ToString());
            using (UnityWebRequest req = new UnityWebRequest(url, "POST"))
            {
                req.uploadHandler = new UploadHandlerRaw(bodyBytes);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.SetRequestHeader("Connection", "close");
                req.SetRequestHeader("X-Pcsr-Client", "unity/" + Plugin.PluginVersion);
                req.disposeCertificateHandlerOnDispose = true;
                req.disposeDownloadHandlerOnDispose = true;
                req.timeout = 15;
                yield return req.SendWebRequest();

                HttpResult snap = Snapshot(req, url, 0);
                if (onDone != null)
                {
                    if (snap.Ok) onDone(true, snap.Text, null, snap.Code);
                    else onDone(false, snap.Text, snap.Error, snap.Code);
                }
            }
        }

        // SSL 握手类错误: 值得换条新连接再试一次 (其他错误如 4xx/403 重试没有意义)
        private static bool IsTransientTlsError(string error)
        {
            if (string.IsNullOrEmpty(error)) return false;
            string e = error.ToLowerInvariant();
            return e.Contains("ssl") || e.Contains("tls") || e.Contains("certificate")
                || e.Contains("connection reset") || e.Contains("cannot connect");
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
                Country = PcsrCountries.Normalize(Str(prof, "country", ""))
            };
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

    // MapCatalog 的安全包装 (Ladder 层不直接 try-catch 游戏类型)
    internal static class MapCatalogHelper
    {
        public static string BiomeLabel(int levelIndex)
        {
            try { return RankedPeak.Services.MapCatalog.GetBiomeLabel(levelIndex) ?? ""; }
            catch { return ""; }
        }

        // 原始群系签名 (未经 S->G 的显示替换)
        // GetBiomeLabel 会把下标 >=1 的 'S' 改成 'G', 按位反查会把非首位的海岸误判成雾沼
        public static string RawBiomeSignature(int levelIndex)
        {
            try { return RankedPeak.Services.MapCatalog.GetBiomeId(levelIndex) ?? ""; }
            catch { return ""; }
        }
    }
}
