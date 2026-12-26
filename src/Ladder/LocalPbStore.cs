using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace PeakCSR
{
    // PB 台账持久化 (按 SteamID 分目录隔离, 文件内带归属标记)
    //
    // 刻意与 elo_profile.json 分离:
    //   - PB 体积比档案大得多, 且是只读统计, 不该进 ELO 签名体系
    //   - 存档损坏时不应该连累分数, 反之亦然
    public sealed class LocalPbStore
    {
        // v2 新增玩法维度; v1 存档仍可读, 缺失字段按标准玩法处理
        private const int CurrentVersion = 2;
        private const int MinSupportedVersion = 1;
        private const string FileName = "personal_best.json";

        private sealed class EntryDto
        {
            [JsonProperty("c")] public int Category;
            [JsonProperty("k")] public int SubKey;
            [JsonProperty("ps")] public int Playstyle;
            [JsonProperty("ms")] public long TimeMs;
            [JsonProperty("lv")] public int LevelIndex;
            [JsonProperty("sd")] public int Seed;
            [JsonProperty("asc")] public int Ascent;
            [JsonProperty("fmt")] public int Format;
            [JsonProperty("at")] public long AchievedAtMs;
            [JsonProperty("n")] public int Finishes;
            [JsonProperty("tm")] public long TotalMs;
        }

        private sealed class FileDto
        {
            [JsonProperty("version")] public int Version;
            [JsonProperty("owner")] public string OwnerSteamId;
            [JsonProperty("entries")] public List<EntryDto> Entries;
            // 尚未成功同步到云端的 PB: 退出游戏也不丢, 下次启动继续补传
            [JsonProperty("pending")] public List<EntryDto> Pending;
        }

        private static string SavePath(string steamId)
        {
            return PcsrDataPaths.ResolvePlayer(FileName, steamId);
        }

        // 读取待补传队列 (与台账同口径校验归属)
        public List<PersonalBest> LoadPending(string steamId)
        {
            List<PersonalBest> result = new List<PersonalBest>();
            FileDto dto = ReadDto(steamId);
            if (dto == null || dto.Pending == null) return result;
            for (int i = 0; i < dto.Pending.Count; i++)
            {
                PersonalBest pb = FromDto(dto.Pending[i]);
                if (pb == null) continue;
                if (pb.TimeMs > 0 && !PersonalBestLedger.IsRunTimePlausible(pb.Key, pb.TimeMs))
                {
                    continue;
                }
                result.Add(pb);
            }
            return result;
        }

        private static PersonalBest FromDto(EntryDto e)
        {
            // 只要最快值或平均用时原料有一项就收下
            if (e == null || (e.TimeMs <= 0 && e.Finishes <= 0)) return null;
            return new PersonalBest
            {
                Key = new PbKey((PbCategory)e.Category, e.SubKey, Playstyles.FromInt(e.Playstyle)),
                TimeMs = e.TimeMs,
                LevelIndex = e.LevelIndex,
                Seed = e.Seed,
                Ascent = e.Ascent,
                Format = (PcsrRuleFormat)e.Format,
                AchievedAtMs = e.AchievedAtMs,
                Finishes = e.Finishes > 0 ? e.Finishes : 0,
                TotalMs = e.TotalMs > 0 ? e.TotalMs : 0L
            };
        }

        private static EntryDto ToDto(PersonalBest pb)
        {
            if (pb == null) return null;
            if (!pb.IsValid && pb.Finishes <= 0) return null;
            return new EntryDto
            {
                Category = (int)pb.Key.Category,
                SubKey = pb.Key.SubKey,
                Playstyle = (int)pb.Key.Playstyle,
                TimeMs = pb.TimeMs,
                LevelIndex = pb.LevelIndex,
                Seed = pb.Seed,
                Ascent = pb.Ascent,
                Format = (int)pb.Format,
                AchievedAtMs = pb.AchievedAtMs,
                Finishes = pb.Finishes,
                TotalMs = pb.TotalMs
            };
        }

        // 返回被剔除的脏数据条数; steamId 无效时不读档直接返回 0
        public int Load(string steamId, PersonalBestLedger ledger)
        {
            if (ledger == null || PcsrDataPaths.PlayerDataDir(steamId) == null) return 0;
            FileDto dto = ReadDto(steamId);
            if (dto == null || dto.Entries == null) return 0;

            int dropped = 0;
            for (int i = 0; i < dto.Entries.Count; i++)
            {
                PersonalBest pb = FromDto(dto.Entries[i]);
                if (pb == null) continue;
                dropped += SanitizeInto(ledger, pb);
            }
            return dropped;
        }

        private static FileDto ReadDto(string steamId)
        {
            string path = SavePath(steamId);
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                FileDto dto = JsonConvert.DeserializeObject<FileDto>(File.ReadAllText(path));
                if (dto == null) return null;
                if (dto.Version < MinSupportedVersion || dto.Version > CurrentVersion)
                {
                    PcsrLog.LogWarning("[PeakCSR] PB 存档版本为 " + dto.Version + " (支持 "
                        + MinSupportedVersion + ".." + CurrentVersion + ")，按空台账重建。");
                    return null;
                }
                // 文件内归属与当前玩家不一致时拒绝加载, 防止手拷或串目录污染
                if (!string.IsNullOrEmpty(dto.OwnerSteamId)
                    && !string.Equals(dto.OwnerSteamId, steamId, StringComparison.Ordinal))
                {
                    PcsrLog.LogWarning("[PeakCSR] PB 存档归属 (" + dto.OwnerSteamId
                        + ") 与当前玩家 (" + steamId + ") 不一致，已拒绝加载。");
                    return null;
                }
                return dto;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取 PB 存档失败 (按空台账处理): " + ex.Message);
                return null;
            }
        }

        // 把一条存档记录并入台账, 同时剔除脏数据
        //
        // 返回 1 表示这条被判定为脏数据并丢弃, 0 表示正常收下
        private static int SanitizeInto(PersonalBestLedger ledger, PersonalBest pb)
        {
            if (pb == null) return 0;

            if (pb.TimeMs > 0)
            {
                if (!PersonalBestLedger.IsRunTimePlausible(pb.Key, pb.TimeMs))
                {
                    // 最快值非法: 平均原料也来自同一批脏局, 整条丢弃
                    return 1;
                }
                ledger.Restore(pb);
                return 0;
            }

            // 没有最快值: 只保留平均原料, 上限兜底
            if (pb.Finishes <= 0 || pb.TotalMs <= 0) return 1;
            long avg = pb.TotalMs / pb.Finishes;
            if (avg > PersonalBestLedger.MaxPlausibleMs) return 1;
            ledger.Restore(pb);
            return 0;
        }

        public void Save(string steamId, PersonalBestLedger ledger)
        {
            Save(steamId, ledger, null);
        }

        // pending 一并落盘: 上传失败的那几条 PB 退出游戏后不会丢
        public void Save(string steamId, PersonalBestLedger ledger, IEnumerable<PersonalBest> pending)
        {
            if (ledger == null || PcsrDataPaths.PlayerDataDir(steamId) == null) return;
            string path = PcsrDataPaths.PrepareSavePlayer(FileName, steamId);
            if (string.IsNullOrEmpty(path)) return;
            string tmpPath = path + ".tmp";
            try
            {
                FileDto dto = new FileDto
                {
                    Version = CurrentVersion,
                    OwnerSteamId = steamId,
                    Entries = new List<EntryDto>(),
                    Pending = new List<EntryDto>()
                };

                foreach (KeyValuePair<PbKey, PersonalBest> kv in ledger.All)
                {
                    EntryDto entry = ToDto(kv.Value);
                    if (entry != null) dto.Entries.Add(entry);
                }

                if (pending != null)
                {
                    foreach (PersonalBest pb in pending)
                    {
                        EntryDto entry = ToDto(pb);
                        if (entry != null) dto.Pending.Add(entry);
                    }
                }

                File.WriteAllText(tmpPath, JsonConvert.SerializeObject(dto, Formatting.Indented));
                if (File.Exists(path))
                {
                    File.Replace(tmpPath, path, null);
                }
                else
                {
                    File.Move(tmpPath, path);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogError("[PeakCSR] 保存 PB 存档失败: " + ex.Message);
                try
                {
                    if (File.Exists(tmpPath)) File.Delete(tmpPath);
                }
                catch
                {
                }
            }
        }
    }
}
