using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 客户端访问 VPS download-server (/dl/replays/*) 的查询与下载封装
    public static class ReplayServerClient
    {
        public const string DirectHostBase = "https://pcsr.dbjd.cafenya.top";

        public static string ResolveDownloadBase()
        {
            // 回放下载必须走 VPS download-server (/dl/*), 不能走 Cloudflare Worker 直连域名 (Worker 不托管回放文件)
            // 若玩家自建了非默认 CloudApiUrl 且该地址提供 /dl/replays/health, 优先尝试默认 VPS 域名
            return ModConfig.DefaultRelayUrl.TrimEnd('/');
        }

        public sealed class RemoteEntry
        {
            public string MatchKey = "";
            public string InviteCode = "";
            public string Player1Name = "";
            public string Player2Name = "";
            public string Player1SteamId = "";
            public string Player2SteamId = "";
            public int Seed;
            public int LevelIndex;
            public int Ascent;
            public int Format;
            public int Playstyle;
            public long DurationMs;
            public long SettledAtMs;
            public long UpdatedAtMs;
            public long TotalBytes;
            public int TrackCount;
            public long Downloads;
            public string WinnerSteamId = "";
            public bool IsVoid;
            public string EndReason = "";
            public string BiomeCode = "";
            public int Route;
            public bool Complete => TrackCount >= 2;

            public string DisplayTitle
            {
                get
                {
                    string a = string.IsNullOrEmpty(Player1Name) ? "Player 1" : Player1Name;
                    if (!Complete || string.IsNullOrEmpty(Player2Name)) return a;
                    string b = string.IsNullOrEmpty(Player2Name) ? "Player 2" : Player2Name;
                    return a + " vs " + b;
                }
            }
        }

        // 从半轨 zip 包或单轨 .pcrep 合并读取 ReplayPackage
        public static ReplayPackage ParseDownloadedBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 4) throw new InvalidDataException("empty download");

            // 1) ZIP 包 (PK\x03\x04): 提取里面所有 .pcrep 条目合并
            if (bytes[0] == 'P' && bytes[1] == 'K')
            {
                using (MemoryStream ms = new MemoryStream(bytes))
                using (System.IO.Compression.ZipArchive zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read))
                {
                    List<ReplayPackage> parts = new List<ReplayPackage>();
                    ReplayMeta metaFromJson = null;
                    foreach (var entry in zip.Entries)
                    {
                        if (entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        {
                            using (Stream s = entry.Open())
                            using (StreamReader sr = new StreamReader(s))
                            {
                                string txt = sr.ReadToEnd();
                                JObject obj = JObject.Parse(txt);
                                if (obj["meta"] != null) metaFromJson = JsonConvert.DeserializeObject<ReplayMeta>(obj["meta"].ToString());
                            }
                        }
                        else if (entry.Name.EndsWith(".pcrep", StringComparison.OrdinalIgnoreCase))
                        {
                            using (MemoryStream ms2 = new MemoryStream())
                            using (Stream s = entry.Open())
                            {
                                s.CopyTo(ms2);
                                parts.Add(ReplayPackage.DeserializeFileBytes(ms2.ToArray()));
                            }
                        }
                    }
                    if (parts.Count == 0) throw new InvalidDataException("zip has no .pcrep tracks");
                    ReplayPackage merged = ReplayPackage.Merge(parts);
                    if (metaFromJson != null)
                    {
                        if (string.IsNullOrEmpty(merged.Meta.InviteCode) || merged.Meta.DurationMs <= 0)
                            merged.Meta = metaFromJson;
                        else
                        {
                            if (string.IsNullOrEmpty(merged.Meta.EndReason) && !string.IsNullOrEmpty(metaFromJson.EndReason))
                                merged.Meta.EndReason = metaFromJson.EndReason;
                            if (string.IsNullOrEmpty(merged.Meta.BiomeCode) && !string.IsNullOrEmpty(metaFromJson.BiomeCode))
                                merged.Meta.BiomeCode = metaFromJson.BiomeCode;
                            if (merged.Meta.Route == 0) merged.Meta.Route = metaFromJson.Route;
                        }
                    }
                    return merged;
                }
            }

            // 2) 单份 .pcrep (内可能已含 1 或 2 条 track)
            return ReplayPackage.DeserializeFileBytes(bytes);
        }

        public static IEnumerator FetchList(string steamIdFilter, string playerNameQuery, int limit,
            Action<bool, List<RemoteEntry>, string> onDone, List<string> candidateSteamIds = null, string roomFilter = null)
        {
            string url = ResolveDownloadBase() + "/dl/replays/list?limit=" + Mathf.Clamp(limit, 1, 100);
            if (!string.IsNullOrEmpty(roomFilter))
                url += "&room=" + UnityWebRequest.EscapeURL(roomFilter);
            if (!string.IsNullOrEmpty(steamIdFilter))
                url += "&steamId=" + UnityWebRequest.EscapeURL(steamIdFilter);
            else if (!string.IsNullOrEmpty(playerNameQuery) && string.IsNullOrEmpty(roomFilter))
                url += "&q=" + UnityWebRequest.EscapeURL(playerNameQuery);
            if (candidateSteamIds != null && candidateSteamIds.Count > 0 && string.IsNullOrEmpty(steamIdFilter) && string.IsNullOrEmpty(roomFilter))
            {
                string joined = string.Join(",", candidateSteamIds.ToArray());
                url += "&steamIds=" + UnityWebRequest.EscapeURL(joined);
            }

            using (UnityWebRequest req = UnityWebRequest.Get(url))
            {
                req.timeout = 15;
                req.SetRequestHeader("X-Pcsr-Client", "unity/" + Plugin.PluginVersion);
                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    onDone?.Invoke(false, null, FormatHttpError(req));
                    yield break;
                }
                try
                {
                    JObject root = JObject.Parse(req.downloadHandler.text);
                    List<RemoteEntry> list = new List<RemoteEntry>();
                    if (root["items"] is JArray arr)
                    {
                        foreach (JToken t in arr)
                        {
                            list.Add(new RemoteEntry
                            {
                                MatchKey = t.Value<string>("matchKey") ?? "",
                                InviteCode = t.Value<string>("inviteCode") ?? "",
                                Player1Name = t.Value<string>("p1n") ?? "",
                                Player2Name = t.Value<string>("p2n") ?? "",
                                Player1SteamId = t.Value<string>("p1") ?? "",
                                Player2SteamId = t.Value<string>("p2") ?? "",
                                Seed = t.Value<int?>("seed") ?? 0,
                                LevelIndex = t.Value<int?>("lv") ?? 0,
                                Ascent = t.Value<int?>("asc") ?? 0,
                                Format = t.Value<int?>("fmt") ?? 0,
                                Playstyle = t.Value<int?>("ps") ?? 0,
                                DurationMs = t.Value<long?>("dur") ?? 0,
                                SettledAtMs = t.Value<long?>("settledAt") ?? 0,
                                UpdatedAtMs = t.Value<long?>("updatedAt") ?? 0,
                                TotalBytes = t.Value<long?>("bytes") ?? 0,
                                TrackCount = t.Value<int?>("tracks") ?? 1,
                                Downloads = t.Value<long?>("downloads") ?? 0,
                                WinnerSteamId = t.Value<string>("winnerSteamId") ?? "",
                                IsVoid = t.Value<bool?>("isVoid") ?? false,
                                EndReason = t.Value<string>("endReason") ?? "",
                                BiomeCode = t.Value<string>("biomeCode") ?? "",
                                Route = t.Value<int?>("route") ?? 0
                            });
                        }
                    }
                    onDone?.Invoke(true, list, null);
                }
                catch (Exception ex)
                {
                    onDone?.Invoke(false, null, CsrLoc.T("replay.err.list_parse", ex.Message));
                }
            }
        }

        // 把输入的昵称/Steam名解析成候选 SteamId (PCSR 昵称在云端 players 表, 回放索引里存的是 Steam 名):
        // 本地天梯缓存 + 云端 /api/search 并集, 云端搜索失败时退回本地缓存结果
        public static IEnumerator ResolvePlayerSteamIds(string query, Action<List<string>> onDone)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string q = (query ?? "").Trim();
            string qLower = q.ToLowerInvariant();

            void AddId(string sid)
            {
                if (!string.IsNullOrEmpty(sid) && sid.Length == 17 && seen.Add(sid)) result.Add(sid);
            }

            try
            {
                LadderSyncService ladder = LadderSyncService.Instance;
                var entries = ladder != null ? ladder.Entries : null;
                if (entries != null)
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        CloudRankEntry e = entries[i];
                        if (e == null) continue;
                        bool hit = (!string.IsNullOrEmpty(e.Nickname) && e.Nickname.ToLowerInvariant().Contains(qLower))
                            || (!string.IsNullOrEmpty(e.PlayerName) && e.PlayerName.ToLowerInvariant().Contains(qLower));
                        if (hit) AddId(e.SteamId);
                    }
                }
            }
            catch { }

            if (q.Length >= 1)
            {
                HttpResult res = null;
                yield return CloudHttpTransport.GetWithFailover("/api/search?q=" + UnityWebRequest.EscapeURL(q), null, r => res = r);
                if (res != null && res.Ok && !string.IsNullOrEmpty(res.Text))
                {
                    try
                    {
                        JObject root = JObject.Parse(res.Text);
                        if (root["entries"] is JArray arr)
                        {
                            foreach (JToken item in arr)
                            {
                                string sid = item.Value<string>("steam_id") ?? item.Value<string>("steamId") ?? "";
                                AddId(sid);
                                if (result.Count >= 20) break;
                            }
                        }
                    }
                    catch { }
                }
            }
            onDone?.Invoke(result);
        }

        // 检查指定 matchKey 在服务器上是否有回放
        public static IEnumerator FetchStatus(string matchKey, Action<bool, RemoteEntry> onDone)
        {
            string url = ResolveDownloadBase() + "/dl/replays/status?matchKey=" + UnityWebRequest.EscapeURL(matchKey ?? "");
            using (UnityWebRequest req = UnityWebRequest.Get(url))
            {
                req.timeout = 10;
                yield return req.SendWebRequest();
                if (req.result != UnityWebRequest.Result.Success)
                {
                    onDone?.Invoke(false, null);
                    yield break;
                }
                try
                {
                    JObject root = JObject.Parse(req.downloadHandler.text);
                    if (root["ok"] != null && root["ok"].Value<bool>())
                    {
                        JToken it = root["item"] ?? root;
                        onDone?.Invoke(true, new RemoteEntry
                        {
                            MatchKey = it.Value<string>("matchKey") ?? matchKey,
                            Player1Name = it.Value<string>("p1n") ?? "",
                            Player2Name = it.Value<string>("p2n") ?? "",
                            Player1SteamId = it.Value<string>("p1") ?? "",
                            Player2SteamId = it.Value<string>("p2") ?? "",
                            Seed = it.Value<int?>("seed") ?? 0,
                            LevelIndex = it.Value<int?>("lv") ?? 0,
                            Ascent = it.Value<int?>("asc") ?? 0,
                            Format = it.Value<int?>("fmt") ?? 0,
                            Playstyle = it.Value<int?>("ps") ?? 0,
                            DurationMs = it.Value<long?>("dur") ?? 0,
                            TrackCount = it.Value<int?>("tracks") ?? 1,
                            TotalBytes = it.Value<long?>("bytes") ?? 0,
                            Downloads = it.Value<long?>("downloads") ?? 0
                        });
                    }
                    else onDone?.Invoke(false, null);
                }
                catch { onDone?.Invoke(false, null); }
            }
        }

        // 清洗 HTTP 失败信息: req.error 常自带 "HTTP/1.1 404 Not Found", 直接拼 responseCode 会重复;
        // 404 单独返回「服务器暂未收录」友好文案 (带词条原文, 外层 LocalizeStored 可随语言切换重译)
        private static string FormatHttpError(UnityWebRequest req)
        {
            long code = req != null ? req.responseCode : 0;
            if (code == 404) return CsrLoc.T("replay.err.not_found");

            string detail = "";
            try
            {
                string body = req != null && req.downloadHandler != null ? req.downloadHandler.text : "";
                if (!string.IsNullOrEmpty(body) && body.TrimStart().StartsWith("{"))
                {
                    JObject obj = JObject.Parse(body);
                    detail = obj.Value<string>("error") ?? "";
                }
            }
            catch { }

            if (string.IsNullOrEmpty(detail) && req != null && !string.IsNullOrEmpty(req.error))
            {
                string e = req.error.Trim();
                if (e.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
                {
                    int firstSpace = e.IndexOf(' ');
                    string rest = firstSpace >= 0 ? e.Substring(firstSpace + 1).Trim() : "";
                    string codePrefix = code.ToString();
                    detail = rest.StartsWith(codePrefix, StringComparison.Ordinal)
                        ? rest.Substring(codePrefix.Length).Trim()
                        : rest;
                }
                else
                {
                    detail = e;
                }
            }

            if (string.IsNullOrEmpty(detail)) return CsrLoc.T("replay.err.http_status", code);
            return CsrLoc.T("replay.err.download_http", code, detail);
        }

        // 下载并合并写入本地回放库, 返回本地条目
        public static IEnumerator DownloadAndCache(string matchKey, Action<bool, ReplayLocalLibrary.Entry, string> onDone)
        {
            string url = ResolveDownloadBase() + "/dl/replays/download?matchKey=" + UnityWebRequest.EscapeURL(matchKey ?? "");
            using (UnityWebRequest req = UnityWebRequest.Get(url))
            {
                req.timeout = 60;
                req.SetRequestHeader("X-Pcsr-Client", "unity/" + Plugin.PluginVersion);
                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    onDone?.Invoke(false, null, FormatHttpError(req));
                    yield break;
                }
                try
                {
                    byte[] raw = req.downloadHandler.data;
                    ReplayPackage pkg = ParseDownloadedBytes(raw);
                    ReplayLocalLibrary.Entry entry = ReplayLocalLibrary.SavePackage(pkg,
                        ReplayRecorderDriver.SafeFileName(matchKey) + ".pcrep", false, false);
                    onDone?.Invoke(true, entry, null);
                }
                catch (Exception ex)
                {
                    onDone?.Invoke(false, null, CsrLoc.T("replay.err.pkg_parse", ex.Message));
                }
            }
        }
    }
}
