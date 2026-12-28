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
            EnqueueWithMeta(matchKey, steamId, fileBytes, ExtractTrackEndMs(fileBytes));
        }

        public static void EnqueueWithMeta(string matchKey, string steamId, byte[] fileBytes, long trackEndMs)
        {
            if (!ReplayConfigFlags.UploadEnabled) return;
            if (string.IsNullOrEmpty(matchKey) || string.IsNullOrEmpty(steamId) || fileBytes == null || fileBytes.Length == 0) return;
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

            // 同一场对局重开/分段补传时, 绝不用更短的碎片覆盖队列里更长的完整半轨
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                Item it = Items[i];
                if (string.Equals(it.MatchKey, matchKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(it.SteamId, steamId, StringComparison.Ordinal))
                {
                    long existingEnd = ExtractTrackEndMsFromFile(it.FullPath);
                    if (existingEnd > trackEndMs + 5000L && File.Exists(it.FullPath))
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
                NextAttemptAtMs = now + 4000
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
            try
            {
                ReplayPackage pkg = ReplayPackage.DeserializeFileBytes(fileBytes);
                long maxMs = 0;
                for (int i = 0; i < pkg.Tracks.Count; i++)
                {
                    pkg.Tracks[i].EnsureDecoded();
                    List<LiveState> f = pkg.Tracks[i].DecodedFrames;
                    if (f != null && f.Count > 0 && f[f.Count - 1].TimeMs > maxMs) maxMs = f[f.Count - 1].TimeMs;
                }
                return maxMs;
            }
            catch { return 0; }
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
