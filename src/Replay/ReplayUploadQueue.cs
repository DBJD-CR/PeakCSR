using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Newtonsoft.Json;
using RankedPeak.Live;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 回放半轨上传持久化队列: 后台低频自动补传 (断网/超时/5xx/429 退避重试, 最长保留 7 天)
    // 队列目录按玩家隔离, Tick 由常驻 Plugin.Update 驱动 (不依赖打开过回放窗口或回放引擎)
    public static class ReplayUploadQueue
    {
        private const string SharedCloudSalt = "PEAKCSR_CLOUD_V1_2026";
        private const long MaxAgeMs = 7L * 24 * 3600 * 1000;

        public sealed class Item
        {
            [JsonProperty("id")] public string Id = "";
            [JsonProperty("mk")] public string MatchKey = "";
            [JsonProperty("steamId")] public string SteamId = "";
            [JsonProperty("file")] public string FileName = "";
            [JsonProperty("attempts")] public int Attempts;
            [JsonProperty("nextAt")] public long NextAttemptAtMs;
            [JsonProperty("createdAt")] public long CreatedAtMs;
            // 已注入到本地队列文件的赛果标记: "none" 未注入 / "void" 作废 / 17位 SteamID 胜者
            [JsonProperty("outcome")] public string InjectedOutcome = "none";

            [JsonIgnore] public string FullPath = "";
        }

        private sealed class QueueDto
        {
            [JsonProperty("version")] public int Version = 1;
            [JsonProperty("items")] public List<Item> Items = new List<Item>();
        }

        private static readonly List<Item> Items = new List<Item>();
        private static bool _loaded;
        private static string _loadedSid = "";
        private static bool _uploading;
        private static MonoBehaviour _host;
        private static float _nextTickAt;

        private static string CurrentDirSid = "";

        private static string QueueDir
        {
            get
            {
                // 目录与 _loadedSid 保持一致: 当前加载了哪个玩家的队列, Save/读取就都写进哪个目录
                string sid = string.IsNullOrEmpty(CurrentDirSid) ? PcsrLiveRaceGate.SelfSteamId : CurrentDirSid;
                string root = PcsrDataPaths.PlayerDataDir(sid) ?? PcsrDataPaths.DataDir;
                return Path.Combine(root, "replay_upload_queue");
            }
        }

        private static string QueueJsonPath { get { return Path.Combine(QueueDir, "queue.json"); } }

        public static int PendingCount { get { EnsureLoaded(); return Items.Count; } }

        private static void EnsureLoaded()
        {
            string sid = PcsrLiveRaceGate.SelfSteamId ?? "";
            if (_loaded && string.Equals(sid, _loadedSid, StringComparison.Ordinal)) return;
            _loaded = true;
            _loadedSid = sid;
            CurrentDirSid = sid;
            Items.Clear();
            _nextTickAt = 0f;
            try
            {
                Directory.CreateDirectory(QueueDir);
                if (!File.Exists(QueueJsonPath)) return;
                QueueDto dto = JsonConvert.DeserializeObject<QueueDto>(File.ReadAllText(QueueJsonPath));
                if (dto == null || dto.Items == null) return;
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                for (int i = 0; i < dto.Items.Count; i++)
                {
                    Item it = dto.Items[i];
                    if (it == null || string.IsNullOrEmpty(it.FileName)) continue;
                    if (now - it.CreatedAtMs > MaxAgeMs)
                    {
                        TryDeleteQuiet(Path.Combine(QueueDir, Path.GetFileName(it.FileName)));
                        continue;
                    }
                    string p = Path.Combine(QueueDir, Path.GetFileName(it.FileName));
                    if (!File.Exists(p)) continue;
                    it.FullPath = p;
                    Items.Add(it);
                }
                Save();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取回放上传队列失败: " + ex.Message);
            }
        }

        private static void Save()
        {
            try
            {
                Directory.CreateDirectory(QueueDir);
                string tmp = QueueJsonPath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(new QueueDto { Items = Items }, Formatting.Indented));
                if (File.Exists(QueueJsonPath)) File.Replace(tmp, QueueJsonPath, null);
                else File.Move(tmp, QueueJsonPath);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 保存回放上传队列失败: " + ex.Message);
            }
        }

        public static void EnqueueHalfTrack(string matchKey, string steamId, byte[] fileBytes)
        {
            if (!ReplayConfigFlags.UploadEnabled) return;
            if (string.IsNullOrEmpty(matchKey) || string.IsNullOrEmpty(steamId) || fileBytes == null || fileBytes.Length == 0) return;
            EnqueueWithMeta(matchKey, steamId, fileBytes, 0, 0);
        }

        public static void EnqueueWithMeta(string matchKey, string steamId, byte[] fileBytes, long trackEndMs)
        {
            EnqueueWithMeta(matchKey, steamId, fileBytes, trackEndMs, 0);
        }

        public static void EnqueueWithMeta(string matchKey, string steamId, byte[] fileBytes, long trackEndMs, int knownFrameCount)
        {
            if (!ReplayConfigFlags.UploadEnabled) return;
            if (string.IsNullOrEmpty(matchKey) || string.IsNullOrEmpty(steamId) || fileBytes == null || fileBytes.Length == 0) return;
            // 入队前做一次轻量元数据校验: 非 PCSR 1v1 半轨直接拒绝落盘排队
            try
            {
                ReplayPackage incoming = ReplayPackage.DeserializeFileBytes(fileBytes);
                if (incoming == null || incoming.Meta == null
                    || !incoming.Meta.IsPcsr || !RoomMagicCodec.IsCurrentCsrMagicMs(incoming.Meta.AutoEndMs)
                    || incoming.Meta.MaxPlayers != 2)
                {
                    PcsrLog.LogWarning("[PeakCSR] 拒绝入队非 PCSR 1v1 回放: " + matchKey);
                    return;
                }
            }
            catch { return; }
            EnsureLoaded();

            // 若启动早期 SelfSteamId 为空导致加载了共享目录, 而入队携带了有效 SteamID, 统一切到该玩家隔离目录
            if (string.IsNullOrEmpty(PcsrLiveRaceGate.SelfSteamId) && PcsrDataPaths.PlayerDataDir(steamId) != null
                && !string.Equals(CurrentDirSid, steamId, StringComparison.Ordinal))
            {
                CurrentDirSid = steamId;
                _loadedSid = steamId;
                _loaded = false;
                Items.Clear();
                EnsureLoaded();
            }

            string id = CloudLadderClient.ComputeSha256Hex16(matchKey + "|" + steamId);
            string fileName = id + ".pcrep";
            string full = Path.Combine(QueueDir, fileName);

            long incomingEnd = trackEndMs;
            int incomingFrames = knownFrameCount;
            if (incomingEnd <= 0 || incomingFrames <= 0)
                TryExtractTrackStats(fileBytes, out incomingEnd, out incomingFrames);
            if (incomingEnd <= 0) incomingEnd = trackEndMs;

            // 同一场对局重开/分段补传时, 绝不用更短的碎片覆盖队列里更长的完整半轨
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                Item it = Items[i];
                if (string.Equals(it.MatchKey, matchKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(it.SteamId, steamId, StringComparison.Ordinal))
                {
                    long existingEnd = 0;
                    int existingFrames = 0;
                    if (File.Exists(it.FullPath))
                        TryExtractTrackStats(File.ReadAllBytes(it.FullPath), out existingEnd, out existingFrames);
                    bool shorterTime = existingEnd > incomingEnd + 5000L;
                    // 完赛静止碎片共享同一冻结 TimeMs, 仅靠时间戳无法区分, 必须同时比较帧数
                    bool fewerFrames = existingFrames >= 100 && incomingFrames * 2 < existingFrames
                        && existingEnd >= incomingEnd - 5000L;
                    if ((shorterTime || fewerFrames) && File.Exists(it.FullPath))
                    {
                        return;
                    }
                    if (!string.Equals(it.FullPath, full, StringComparison.OrdinalIgnoreCase))
                        TryDeleteQuiet(it.FullPath);
                    Items.RemoveAt(i);
                }
            }

            File.WriteAllBytes(full, fileBytes);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Items.Add(new Item
            {
                Id = id,
                MatchKey = matchKey,
                SteamId = steamId,
                FileName = fileName,
                FullPath = full,
                CreatedAtMs = now,
                NextAttemptAtMs = now + 4000,
                InjectedOutcome = "none"
            });
            Save();
            EnsureHost().StartCoroutine(PumpRoutine());
        }

        private static long ExtractTrackEndMsFromFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return 0;
                return ExtractTrackEndMs(File.ReadAllBytes(path));
            }
            catch { return 0; }
        }

        private static long ExtractTrackEndMs(byte[] fileBytes)
        {
            long maxMs;
            int frames;
            TryExtractTrackStats(fileBytes, out maxMs, out frames);
            return maxMs;
        }

        private static void TryExtractTrackStats(byte[] fileBytes, out long maxMs, out int maxFrames)
        {
            maxMs = 0;
            maxFrames = 0;
            try
            {
                ReplayPackage pkg = ReplayPackage.DeserializeFileBytes(fileBytes);
                for (int i = 0; i < pkg.Tracks.Count; i++)
                {
                    long tMs;
                    int fCount;
                    if (pkg.Tracks[i].TryGetLastFrameTime(out tMs, out fCount))
                    {
                        if (tMs > maxMs) maxMs = tMs;
                    }
                    if (fCount > maxFrames) maxFrames = fCount;
                }
            }
            catch { }
        }

        private static void TryDeleteQuiet(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static MonoBehaviour EnsureHost()
        {
            if (_host == null)
            {
                GameObject go = new GameObject("PeakCSR_ReplayUploadHost");
                UnityEngine.Object.DontDestroyOnLoad(go);
                _host = go.AddComponent<ReplayUploadHost>();
            }
            return _host;
        }

        public static void Tick()
        {
            EnsureLoaded();
            if (_uploading || Items.Count == 0) return;
            if (Time.realtimeSinceStartup < _nextTickAt) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool anyDue = false;
            for (int i = 0; i < Items.Count; i++)
                if (Items[i].NextAttemptAtMs <= now) { anyDue = true; break; }
            _nextTickAt = Time.realtimeSinceStartup + (anyDue ? 2f : 5f);
            if (anyDue) EnsureHost().StartCoroutine(PumpRoutine());
        }

        public static void DrainNow()
        {
            EnsureLoaded();
            if (_uploading || Items.Count == 0) return;
            EnsureHost().StartCoroutine(PumpRoutine());
        }

        private static IEnumerator PumpRoutine()
        {
            if (_uploading) yield break;
            _uploading = true;
            try
            {
                while (Items.Count > 0)
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    Item due = null;
                    for (int i = 0; i < Items.Count; i++)
                    {
                        if (Items[i].NextAttemptAtMs <= now) { due = Items[i]; break; }
                    }
                    if (due == null) break;

                    if (now - due.CreatedAtMs > MaxAgeMs || !File.Exists(due.FullPath))
                    {
                        RemoveItem(due);
                        continue;
                    }

                    byte[] body = null;
                    try { body = File.ReadAllBytes(due.FullPath); } catch { RemoveItem(due); continue; }
                    // 已注入赛果或已校验过 (空串标记) 的条目重试时直接复用磁盘字节, 不重复解压/重压缩
                    if (string.IsNullOrEmpty(due.InjectedOutcome) || due.InjectedOutcome == "none")
                    {
                        string state = null;
                        try { body = EnsureOutcomeInjected(due, body, out state); }
                        catch { RemoveItem(due); continue; }
                        if (body == null)
                        {
                            PcsrLog.LogWarning("[PeakCSR] 队列中的回放不满足 PCSR 1v1 条件，丢弃不上传: " + due.MatchKey);
                            RemoveItem(due);
                            continue;
                        }
                        due.InjectedOutcome = state ?? "checked";
                        Save();
                    }
                    string sha256 = Sha256Hex(body);
                    string sig = CloudLadderClient.ComputeSha256Hex16(due.SteamId + "|" + due.MatchKey + "|" + sha256 + "|" + SharedCloudSalt);

                    string url = ReplayServerClient.ResolveDownloadBase() + "/dl/replays/upload"
                        + "?matchKey=" + UnityWebRequest.EscapeURL(due.MatchKey)
                        + "&steamId=" + UnityWebRequest.EscapeURL(due.SteamId)
                        + "&sha256=" + sha256 + "&sig=" + sig;

                    long code = 0;
                    string err = null;
                    bool ok = false;
                    using (UnityWebRequest req = new UnityWebRequest(url, "POST"))
                    {
                        req.uploadHandler = new UploadHandlerRaw(body);
                        req.downloadHandler = new DownloadHandlerBuffer();
                        req.SetRequestHeader("Content-Type", "application/octet-stream");
                        req.SetRequestHeader("X-Pcsr-Client", "unity/" + Plugin.PluginVersion);
                        req.timeout = 45;
                        yield return req.SendWebRequest();
                        code = req.responseCode;
                        ok = req.result == UnityWebRequest.Result.Success && code >= 200 && code < 300;
                        err = req.error;
                    }

                    // 若上传期间条目已被更新的录制替换, 不要误删新文件
                    if (!Items.Contains(due))
                    {
                        yield return new WaitForSecondsRealtime(1.2f);
                        continue;
                    }

                    due.Attempts++;
                    if (ok)
                    {
                        PcsrLog.LogInfo("[PeakCSR] 回放半轨上传成功: " + due.MatchKey);
                        RemoveItem(due);
                        yield return new WaitForSecondsRealtime(1.2f);
                    }
                    else
                    {
                        // 429 限频必须重试 (带 Retry-After 或指数退避), 只有参数/鉴权类 4xx 才丢弃
                        if (code >= 400 && code < 500 && code != 408 && code != 429)
                        {
                            PcsrLog.LogWarning("[PeakCSR] 回放半轨上传被拒绝 (HTTP " + code + ")，丢弃队列项: " + due.MatchKey);
                            RemoveItem(due);
                        }
                        else
                        {
                            PcsrLog.LogWarning("[PeakCSR] 回放半轨上传失败 (HTTP " + code + " " + (err ?? "") + ")，稍后补传: " + due.MatchKey);
                            double delaySec = code == 429
                                ? Math.Max(60, Math.Min(600, 60 * Math.Pow(2, Math.Min(3, due.Attempts - 1))))
                                : Math.Min(1800, 30 * Math.Pow(2, Math.Min(6, due.Attempts - 1)));
                            due.NextAttemptAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)(delaySec * 1000);
                            Save();
                        }
                    }
                }
            }
            finally
            {
                _uploading = false;
            }
        }

        // 上传前若本地战报归档已有最终胜负且半轨尚未带赛果, 注入 meta 并写回队列文件 (仅写回时重编码一次, 重试直接复用)
        // 返回 null 表示该包不满足 PCSR 1v1 条件, 调用方应丢弃队列项
        private static byte[] EnsureOutcomeInjected(Item due, byte[] body, out string injectedState)
        {
            injectedState = null;
            try
            {
                if (body == null || due == null || string.IsNullOrEmpty(due.MatchKey)) return null;

                ReplayPackage pkg = ReplayPackage.DeserializeFileBytes(body);
                if (pkg == null || pkg.Meta == null
                    || !pkg.Meta.IsPcsr || !RoomMagicCodec.IsCurrentCsrMagicMs(pkg.Meta.AutoEndMs)
                    || pkg.Meta.MaxPlayers != 2)
                    return null;

                string winner = "";
                bool isVoid = false, found = false;
                string[] parts = due.MatchKey.Split('|');
                if (parts.Length == 2 && int.TryParse(parts[1], out int seed) && LocalReportArchive.Instance != null)
                {
                    CsrReportLookup lookup = LocalReportArchive.Instance.TryFind(parts[0], seed);
                    if (lookup.Found && lookup.Data != null)
                    {
                        isVoid = lookup.Data.IsVoid;
                        if (!isVoid)
                        {
                            string selfId = due.SteamId ?? "";
                            winner = lookup.Data.IWon ? selfId : ResolveOpponentSteamId(due.MatchKey, selfId, pkg);
                        }
                        if (isVoid || !string.IsNullOrEmpty(winner)) found = true;
                    }
                }

                if (!found && string.IsNullOrEmpty(pkg.Meta.BiomeCode) == false && !string.IsNullOrEmpty(pkg.Meta.EndReason)) return body;

                string archiveEr = "";
                string archiveBio = "";
                if (parts.Length == 2 && int.TryParse(parts[1], out int seed2) && LocalReportArchive.Instance != null)
                {
                    CsrReportLookup lookup = LocalReportArchive.Instance.TryFind(parts[0], seed2);
                    if (lookup.Found && lookup.Data != null)
                    {
                        archiveEr = lookup.Data.IsVoid ? "void" : (lookup.Data.EndReason ?? "");
                        archiveBio = lookup.Data.BiomeLabel ?? "";
                    }
                }

                string nextEr = isVoid ? "void" : (!string.IsNullOrEmpty(archiveEr) ? archiveEr : (pkg.Meta.EndReason ?? ""));
                string nextBio = !string.IsNullOrEmpty(pkg.Meta.BiomeCode) ? pkg.Meta.BiomeCode : archiveBio;
                bool sameOutcome = pkg.Meta.IsVoid == isVoid
                    && (isVoid || string.Equals(pkg.Meta.WinnerSteamId ?? "", winner, StringComparison.Ordinal));
                bool sameExtra = string.Equals(pkg.Meta.EndReason ?? "", nextEr, StringComparison.Ordinal)
                    && string.Equals(pkg.Meta.BiomeCode ?? "", nextBio, StringComparison.Ordinal);
                if (sameOutcome && sameExtra)
                {
                    injectedState = isVoid ? "void" : winner;
                    return body;
                }

                pkg.Meta.IsVoid = isVoid;
                pkg.Meta.WinnerSteamId = winner;
                if (!string.IsNullOrEmpty(nextEr)) pkg.Meta.EndReason = nextEr;
                if (!string.IsNullOrEmpty(nextBio)) pkg.Meta.BiomeCode = nextBio;
                byte[] updated = pkg.SerializeToFileBytes();
                try { File.WriteAllBytes(due.FullPath, updated); } catch { }
                injectedState = isVoid ? "void" : winner;
                return updated;
            }
            catch { return body; }
        }

        private static string ResolveOpponentSteamId(string matchKey, string selfSteamId, ReplayPackage pkg)
        {
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                MatchSession session = mc != null ? mc.CurrentSession : null;
                if (session != null && string.Equals(
                    (session.InviteCode ?? "") + "|" + session.Seed, matchKey, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(session.OpponentSteamId))
                    return session.OpponentSteamId;
            }
            catch { }

            try
            {
                LadderSyncService svc = LadderSyncService.Instance;
                IReadOnlyList<CsrHistoryEntry> hist = svc != null ? svc.History : null;
                if (hist != null)
                {
                    for (int i = 0; i < hist.Count; i++)
                        if (hist[i] != null && string.Equals(hist[i].MatchKey, matchKey, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrEmpty(hist[i].OpponentSteamId))
                            return hist[i].OpponentSteamId;
                }
            }
            catch { }

            return OpponentIdInPackage(pkg, selfSteamId);
        }

        private static string OpponentIdInPackage(ReplayPackage pkg, string selfSteamId)
        {
            try
            {
                if (pkg != null)
                    if (pkg != null)
                    {
                        for (int i = 0; i < pkg.Tracks.Count; i++)
                            if (pkg.Tracks[i] != null && !string.IsNullOrEmpty(pkg.Tracks[i].SteamId)
                                && !string.Equals(pkg.Tracks[i].SteamId, selfSteamId, StringComparison.Ordinal))
                                return pkg.Tracks[i].SteamId;
                        if (!string.IsNullOrEmpty(pkg.Meta.Player2SteamId)
                            && !string.Equals(pkg.Meta.Player2SteamId, selfSteamId, StringComparison.Ordinal))
                            return pkg.Meta.Player2SteamId;
                        if (!string.IsNullOrEmpty(pkg.Meta.Player1SteamId)
                            && !string.Equals(pkg.Meta.Player1SteamId, selfSteamId, StringComparison.Ordinal))
                            return pkg.Meta.Player1SteamId;
                    }
            }
            catch { }
            return "";
        }

        private static void RemoveItem(Item due)
        {
            Items.Remove(due);
            TryDeleteQuiet(due.FullPath);
            Save();
        }

        internal static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
                return sha.ComputeHash(data).ToHexLower();
        }

        private sealed class ReplayUploadHost : MonoBehaviour { }
    }
}
