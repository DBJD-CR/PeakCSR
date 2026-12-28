using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace PeakCSR
{
    // 本机回放库持久化: 存放已下载/本机录制/导入的完整或半轨 .pcrep 包
    // 同 matchKey 重复保存时自动做轨道级合并 (绝不用单轨包把已有双轨包降级覆盖)
    public static class ReplayLocalLibrary
    {
        private const string IndexFileName = "index.json";
        private const long DefaultMaxCacheBytes = 800L * 1024 * 1024;
        private const int MaxEntries = 200;

        public sealed class Entry
        {
            [JsonProperty("mk")] public string MatchKey = "";
            [JsonProperty("file")] public string FileName = "";
            [JsonProperty("title")] public string Title = "";
            [JsonProperty("p1")] public string Player1Name = "";
            [JsonProperty("p2")] public string Player2Name = "";
            [JsonProperty("p1id")] public string Player1SteamId = "";
            [JsonProperty("p2id")] public string Player2SteamId = "";
            [JsonProperty("seed")] public int Seed;
            [JsonProperty("lv")] public int LevelIndex;
            [JsonProperty("asc")] public int Ascent;
            [JsonProperty("dur")] public long DurationMs;
            [JsonProperty("startAt")] public long MatchStartAtUnixMs;
            [JsonProperty("size")] public long SizeBytes;
            [JsonProperty("at")] public long SavedAtUnixMs;
            [JsonProperty("keep")] public bool Favorite;
            [JsonProperty("own")] public bool OwnRecording;
            [JsonProperty("tracks")] public int TrackCount = 1;

            [JsonIgnore] public string FullPath = "";

            public string DisplayTitle
            {
                get
                {
                    if (!string.IsNullOrEmpty(Player1Name) || !string.IsNullOrEmpty(Player2Name))
                    {
                        string a = string.IsNullOrEmpty(Player1Name) ? "?" : Player1Name;
                        string b = string.IsNullOrEmpty(Player2Name) ? "?" : Player2Name;
                        return a + " vs " + b;
                    }
                    return string.IsNullOrEmpty(Title) ? MatchKey : Title;
                }
            }
        }

        private sealed class IndexDto
        {
            [JsonProperty("version")] public int Version = 1;
            [JsonProperty("entries")] public List<Entry> Entries = new List<Entry>();
        }

        private static string _ownerSteamId = "";
        private static readonly List<Entry> Entries = new List<Entry>();
        private static bool _loaded;
        private static readonly object SaveLock = new object();

        public static string LibraryDir
        {
            get
            {
                string root = PcsrDataPaths.PlayerDataDir(PcsrLiveRaceGate.SelfSteamId) ?? PcsrDataPaths.DataDir;
                return Path.Combine(root, "replays");
            }
        }

        public static string PackagesDir { get { return Path.Combine(LibraryDir, "packages"); } }

        private static string IndexPath { get { return Path.Combine(LibraryDir, IndexFileName); } }

        public static IReadOnlyList<Entry> Items
        {
            get { EnsureLoaded(); return Entries; }
        }

        private static void EnsureLoaded()
        {
            string sid = PcsrLiveRaceGate.SelfSteamId ?? "";
            if (_loaded && string.Equals(sid, _ownerSteamId, StringComparison.Ordinal)) return;
            _ownerSteamId = sid;
            _loaded = true;
            Entries.Clear();
            try
            {
                Directory.CreateDirectory(PackagesDir);
                if (!File.Exists(IndexPath)) return;
                IndexDto dto = JsonConvert.DeserializeObject<IndexDto>(File.ReadAllText(IndexPath));
                if (dto == null || dto.Entries == null) return;
                for (int i = 0; i < dto.Entries.Count; i++)
                {
                    Entry e = dto.Entries[i];
                    if (e == null || string.IsNullOrEmpty(e.FileName)) continue;
                    string full = Path.Combine(PackagesDir, Path.GetFileName(e.FileName));
                    if (!File.Exists(full)) continue;
                    e.FullPath = full;
                    e.SizeBytes = new FileInfo(full).Length;
                    Entries.Add(e);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取本地回放库索引失败: " + ex.Message);
            }
        }

        private static void SaveIndex()
        {
            lock (SaveLock)
            {
                try
                {
                    Directory.CreateDirectory(LibraryDir);
                    string tmp = IndexPath + ".tmp";
                    File.WriteAllText(tmp, JsonConvert.SerializeObject(new IndexDto { Entries = Entries }, Formatting.Indented));
                    if (File.Exists(IndexPath)) File.Replace(tmp, IndexPath, null);
                    else File.Move(tmp, IndexPath);
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 保存本地回放库索引失败: " + ex.Message);
                }
            }
        }

        public static Entry Find(string matchKey)
        {
            EnsureLoaded();
            for (int i = 0; i < Entries.Count; i++)
                if (string.Equals(Entries[i].MatchKey, matchKey, StringComparison.OrdinalIgnoreCase))
                    return Entries[i];
            return null;
        }

        // 本地是否有该场完整双人包 (供远端列表一键决定是否还需下载)
        public static bool HasCompleteLocal(string matchKey)
        {
            Entry e = Find(matchKey);
            if (e == null) return false;
            if (e.TrackCount >= 2) return true;
            try
            {
                if (!File.Exists(e.FullPath)) return false;
                ReplayPackage pkg = ReplayPackage.DeserializeFileBytes(File.ReadAllBytes(e.FullPath));
                return pkg.Tracks.Count >= 2;
            }
            catch { return e.TrackCount >= 2; }
        }

        public static Entry SavePackage(ReplayPackage pkg, string fileNameHint, bool favorite, bool ownRecording)
        {
            if (pkg == null || pkg.Meta == null || pkg.Tracks.Count == 0) throw new InvalidDataException("empty replay package");
            EnsureLoaded();

            string matchKey = ResolveMatchKey(pkg.Meta);
            pkg.Meta.MatchKey = matchKey;
            if (string.IsNullOrEmpty(pkg.Meta.InviteCode) && matchKey.Contains("|"))
                pkg.Meta.InviteCode = matchKey.Split('|')[0];

            // 已存在同 matchKey 时先在内存合并 (取每条轨道更长版本, 合并双方姓名/元数据), 再落盘
            Entry existing = Find(matchKey);
            if (existing != null && !string.IsNullOrEmpty(existing.FullPath) && File.Exists(existing.FullPath))
            {
                try
                {
                    ReplayPackage old = ReplayPackage.DeserializeFileBytes(File.ReadAllBytes(existing.FullPath));
                    pkg = ReplayPackage.Merge(new[] { old, pkg });
                    pkg.Meta.MatchKey = matchKey;
                    existing.Favorite = existing.Favorite || favorite;
                }
                catch { }
            }

            byte[] bytes = pkg.SerializeToFileBytes();
            Directory.CreateDirectory(PackagesDir);

            string cleanName = ReplayRecorderDriver.SafeFileName(matchKey);
            string fileName = cleanName + ".pcrep";
            if (!string.IsNullOrEmpty(fileNameHint) && existing == null)
            {
                string candidate = Path.GetFileName(fileNameHint);
                if (candidate.IndexOfAny(new[] { '/', '\\' }) < 0) fileName = candidate;
            }
            if (!fileName.EndsWith(".pcrep", StringComparison.OrdinalIgnoreCase)) fileName += ".pcrep";
            string fullPath = Path.Combine(PackagesDir, fileName);
            // 若同名文件属于不同 matchKey 则加哈希后缀
            for (int i = 0; i < Entries.Count; i++)
            {
                if (string.Equals(Entries[i].FullPath, fullPath, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(Entries[i].MatchKey, matchKey, StringComparison.OrdinalIgnoreCase))
                {
                    fileName = cleanName + "_" + CloudLadderClient.ComputeSha256Hex16(matchKey).Substring(0, 6) + ".pcrep";
                    fullPath = Path.Combine(PackagesDir, fileName);
                    break;
                }
            }

            // 先写临时文件再原子替换, 防止写盘中断产生损坏文件
            string tmpPath = fullPath + ".tmp";
            File.WriteAllBytes(tmpPath, bytes);
            if (File.Exists(fullPath)) File.Replace(tmpPath, fullPath, null);
            else File.Move(tmpPath, fullPath);

            if (existing != null)
            {
                if (!string.Equals(existing.FullPath, fullPath, StringComparison.OrdinalIgnoreCase) && File.Exists(existing.FullPath))
                {
                    try { File.Delete(existing.FullPath); } catch { }
                }
                FillEntry(existing, pkg, fileName, fullPath, bytes.Length, ownRecording);
                existing.Favorite = existing.Favorite || favorite;
            }
            else
            {
                Entry ne = new Entry { Favorite = favorite };
                FillEntry(ne, pkg, fileName, fullPath, bytes.Length, ownRecording);
                Entries.Insert(0, ne);
            }

            EnforceLimits(DefaultMaxCacheBytes);
            SaveIndex();
            return Find(matchKey);
        }

        private static string ResolveMatchKey(ReplayMeta meta)
        {
            string code = (meta.InviteCode ?? "").Trim().ToUpperInvariant();
            if (code.Length > 0 && meta.Seed != 0) return code + "|" + meta.Seed;
            if (!string.IsNullOrEmpty(meta.MatchKey)) return meta.MatchKey.Trim().ToUpperInvariant();
            return code + "|" + meta.Seed;
        }

        private static void FillEntry(Entry e, ReplayPackage pkg, string fileName, string fullPath, long size, bool own)
        {
            e.MatchKey = ResolveMatchKey(pkg.Meta);
            e.FileName = fileName;
            e.FullPath = fullPath;
            e.SizeBytes = size;
            e.Seed = pkg.Meta.Seed;
            e.LevelIndex = pkg.Meta.LevelIndex;
            e.Ascent = pkg.Meta.Ascent;
            e.DurationMs = pkg.Meta.DurationMs;
            e.MatchStartAtUnixMs = pkg.Meta.MatchStartAtUnixMs;
            e.SavedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            e.OwnRecording = e.OwnRecording || own;
            e.TrackCount = pkg.Tracks.Count;
            e.Player1SteamId = pkg.Meta.Player1SteamId;
            e.Player1Name = pkg.Meta.Player1Name;
            e.Player2SteamId = pkg.Meta.Player2SteamId;
            e.Player2Name = pkg.Meta.Player2Name;
            for (int i = 0; i < pkg.Tracks.Count; i++)
            {
                ReplayTrack t = pkg.Tracks[i];
                if (i == 0) { e.Player1SteamId = t.SteamId; e.Player1Name = t.PlayerName; }
                if (i == 1) { e.Player2SteamId = t.SteamId; e.Player2Name = t.PlayerName; }
            }
        }

        public static void SaveOwnTrackToLibrary(ReplayPackage pkg)
        {
            try
            {
                SavePackage(pkg, ReplayRecorderDriver.SafeFileName(pkg.Meta.MatchKey) + ".pcrep", false, true);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 保存本机录制回放到本地库失败: " + ex.Message);
            }
        }

        public static Entry ImportFromFile(string sourceFilePath)
        {
            byte[] bytes = File.ReadAllBytes(sourceFilePath);
            ReplayPackage pkg = ReplayPackage.DeserializeFileBytes(bytes);
            return SavePackage(pkg, Path.GetFileName(sourceFilePath), true, false);
        }

        public static void SetFavorite(Entry entry, bool fav)
        {
            if (entry == null) return;
            entry.Favorite = fav;
            SaveIndex();
        }

        public static string ExportDir
        {
            get { return Path.Combine(LibraryDir, "export"); }
        }

        public static string ExportEntryToFile(Entry entry)
        {
            if (entry == null || !File.Exists(entry.FullPath)) return null;
            Directory.CreateDirectory(ExportDir);
            string dest = Path.Combine(ExportDir, ReplayRecorderDriver.SafeFileName(entry.MatchKey) + ".pcrep");
            File.Copy(entry.FullPath, dest, true);
            return dest;
        }

        public static string ImportDropDir
        {
            get { return Path.Combine(LibraryDir, "import"); }
        }

        public static int ImportFromDirectory(out string firstError)
        {
            firstError = null;
            string dir = ImportDropDir;
            Directory.CreateDirectory(dir);
            string[] files = Directory.GetFiles(dir, "*.pcrep");
            int count = 0;
            for (int i = 0; i < files.Length; i++)
            {
                try
                {
                    ImportFromFile(files[i]);
                    string doneDir = Path.Combine(dir, "imported");
                    Directory.CreateDirectory(doneDir);
                    string destName = Path.Combine(doneDir, Path.GetFileName(files[i]) + "." + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ".bak");
                    if (File.Exists(destName)) File.Delete(destName);
                    File.Move(files[i], destName);
                    count++;
                }
                catch (Exception ex)
                {
                    firstError = ex.Message;
                }
            }
            return count;
        }

        public static void Delete(Entry entry)
        {
            if (entry == null) return;
            EnsureLoaded();
            Entries.Remove(entry);
            try { if (File.Exists(entry.FullPath)) File.Delete(entry.FullPath); } catch { }
            SaveIndex();
        }

        private static void EnforceLimits(long maxBytes)
        {
            long total = 0;
            for (int i = 0; i < Entries.Count; i++) total += Entries[i].SizeBytes;
            for (int i = Entries.Count - 1; i >= 0 && (total > maxBytes || Entries.Count > MaxEntries); i--)
            {
                if (Entries[i].Favorite) continue;
                long freed = Entries[i].SizeBytes;
                try { if (File.Exists(Entries[i].FullPath)) File.Delete(Entries[i].FullPath); } catch { }
                Entries.RemoveAt(i);
                total -= freed;
            }
        }

        public static void RecoverStaleCheckpoints()
        {
            try
            {
                string dir = ReplayRecorderDriver.CheckpointDir();
                if (!Directory.Exists(dir)) return;
                string[] files = Directory.GetFiles(dir, "*.ckpt");
                for (int i = 0; i < files.Length; i++)
                {
                    try
                    {
                        byte[] body = File.ReadAllBytes(files[i]);
                        ReplayPackage pkg = ReplayPackage.DeserializeFileBytes(body);
                        if (pkg.Tracks.Count > 0 && pkg.Tracks[0].FrameCount >= 20)
                        {
                            SaveOwnTrackToLibrary(pkg);
                            // 崩溃恢复的本机半轨也尝试补传 (仅在 body 未损坏且 SteamID 合法时)
                            string sid = pkg.Tracks[0].SteamId;
                            if (!string.IsNullOrEmpty(sid) && pkg.Tracks[0].FrameCount >= 50)
                            {
                                byte[] fileBytes = pkg.SerializeToFileBytes();
                                long endMs = pkg.Tracks[0].TotalMs;
                                ReplayUploadQueue.EnqueueWithMeta(pkg.Meta.MatchKey, sid, fileBytes, endMs);
                            }
                            PcsrLog.LogInfo("[PeakCSR] 已从崩溃 checkpoint 恢复回放: " + pkg.Meta.MatchKey);
                        }
                        File.Delete(files[i]);
                    }
                    catch
                    {
                        try { File.Delete(files[i]); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 恢复 checkpoint 回放失败: " + ex.Message);
            }
        }
    }
}
