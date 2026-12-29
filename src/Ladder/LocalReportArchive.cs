using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using Newtonsoft.Json;

namespace PeakCSR
{
    // 本地战报归档
    //
    // 用途: 战绩历史点击回看时, 优先从这里取完整分段
    // 云端 match_splits 只作为跨设备兜底, 本地命中时不必发请求
    // 保留最近 N 局: 既避免无限增长 (分段数据比 PB 大得多)
    public sealed class LocalReportArchive
    {
        private const int MaxEntries = 1000;
        // v2 增补了 ELO 明细字段; v3 增补止步比例 (fraction); v4 增补完赛/作废原因码与异常摘要
        private const int CurrentVersion = 4;
        private const int MinSupportedVersion = 1;
        private const string FileName = "report_archive.json";
        private string _ownerSteamId = "";

        private sealed class SplitDto
        {
            [JsonProperty("k")] public string Key;
            [JsonProperty("seg")] public long SegMs;
            [JsonProperty("cum")] public long CumMs;
            [JsonProperty("est")] public bool Estimated;
            [JsonProperty("reach")] public bool Reached;
            // 对手半边: 本地归档是唯一零请求的完整来源, 丢掉对手会让回看页面信息更少
            [JsonProperty("oseg")] public long OppSegMs;
            [JsonProperty("ocum")] public long OppCumMs;
            [JsonProperty("oest")] public bool OppEstimated;
            [JsonProperty("oreach")] public bool OppReached;
            // 未到达时的段内爬升比例: 不落盘回看就只能退化成"未到达"
            [JsonProperty("myf")] public float MyFraction;
            [JsonProperty("oppf")] public float OppFraction;
            [JsonProperty("nc", DefaultValueHandling = DefaultValueHandling.Ignore)] public bool MyNoCampfire;
            [JsonProperty("onc", DefaultValueHandling = DefaultValueHandling.Ignore)] public bool OppNoCampfire;
        }

        private sealed class ReportDto
        {
            [JsonProperty("code")] public string InviteCode;
            [JsonProperty("seed")] public int Seed;
            // 本局宝石类型 (0 黄 / 1 蓝 / 2 红 / 3 绿, -1 未知)
            [JsonProperty("stype")] public int SeedType = -1;
            [JsonProperty("won")] public bool Won;
            [JsonProperty("void")] public bool IsVoid;
            [JsonProperty("reason")] public string Reason;
            [JsonProperty("localDetail")] public string LocalDetail;
            [JsonProperty("oppName")] public string OpponentName;
            [JsonProperty("oppElo")] public int OpponentElo;
            [JsonProperty("lv")] public int LevelIndex;
            [JsonProperty("biome")] public string BiomeLabel;
            [JsonProperty("asc")] public int Ascent;
            [JsonProperty("fmt")] public int Format;
            // 玩法维度 (0 标准 / 1 纯体术); 历史重扫与回看都需要它
            [JsonProperty("ps")] public int Playstyle;
            // 单群系冲刺的本局路线号
            [JsonProperty("rt")] public int Route;
            [JsonProperty("oldElo")] public int OldElo;
            [JsonProperty("newElo")] public int NewElo;
            [JsonProperty("delta")] public int TotalDelta;
            // ELO 明细: 云端权威分回填会覆盖总变动, 但基础分/进度补偿/保底修正
            // 是本地唯一一次算出来的, 不落盘就永久丢失
            [JsonProperty("base")] public int BaseDelta;
            [JsonProperty("bonus")] public int ProgressBonus;
            [JsonProperty("floor")] public int FloorAdjust;
            [JsonProperty("minWin")] public int MinWinDelta;
            [JsonProperty("modeMul")] public double ModeMultiplier;
            [JsonProperty("antiBoost")] public string AntiBoostNote;
            [JsonProperty("rated")] public bool IsRatedMatch;
            [JsonProperty("summited")] public bool SelfSummited;
            [JsonProperty("myMs")] public long MyTotalMs;
            [JsonProperty("oppMs")] public long OppTotalMs;
            [JsonProperty("myProg")] public float MyProgress;
            [JsonProperty("oppProg")] public float OppProgress;
            [JsonProperty("ne", DefaultValueHandling = DefaultValueHandling.Ignore)] public long NadirEntryMs;
            [JsonProperty("one", DefaultValueHandling = DefaultValueHandling.Ignore)] public long OppNadirEntryMs;
            [JsonProperty("at")] public long CreatedAtMs;
            [JsonProperty("endReason")] public string EndReason;
            [JsonProperty("voidCode")] public string VoidCode;
            [JsonProperty("verifyMethod")] public string VerifyMethod;
            [JsonProperty("antiBoostWeight")] public double? AntiBoostWeight;
            [JsonProperty("integrity")] public IntegrityDto Integrity;
            [JsonProperty("softKinds")] public string[] SoftExploitKinds;
            [JsonProperty("cloudIntegrity")] public List<CloudIntegrityDto> CloudIntegrity;
            [JsonProperty("splits")] public List<SplitDto> Splits;
        }

        // 归档紧凑序列化 ( Newtonsoft 直接内联 MatchIntegritySummary 即可, 但为兼容与瘦身用显式小 DTO 只存判定相关字段 )
        private sealed class IntegrityDto
        {
            [JsonProperty("p")] public bool Present;
            [JsonProperty("r")] public string Reason = "";
            [JsonProperty("e")] public string[] ExploitKinds;
            [JsonProperty("f")] public string[] ForeignItemSamples;
            [JsonProperty("cs")] public string[] ConsoleSamples;
            [JsonProperty("s")] public bool Suspicious;
            [JsonProperty("b")] public bool Blocking;
            [JsonProperty("cr")] public double ClockRatio = 1.0;
            [JsonProperty("ft")] public int FlaggedTicks;
            [JsonProperty("tt")] public int TotalTicks;
            [JsonProperty("ge")] public long GameElapsedMs;
            [JsonProperty("re")] public long RealElapsedMs;
        }

        private sealed class CloudIntegrityDto
        {
            [JsonProperty("id")] public string SubmitterSteamId = "";
            [JsonProperty("self")] public bool IsSelf;
            [JsonProperty("r")] public string Reason = "";
            [JsonProperty("e")] public string ExploitKinds = "";
            [JsonProperty("cs")] public string ConsoleSamples = "";
            [JsonProperty("s")] public bool Suspicious;
            [JsonProperty("b")] public bool Blocking;
        }

        private sealed class FileDto
        {
            [JsonProperty("version")] public int Version;
            [JsonProperty("reports")] public List<ReportDto> Reports;
        }

        private readonly List<ReportDto> _reports = new List<ReportDto>();

        private static string SavePath(string steamId)
        {
            return PcsrDataPaths.ResolvePlayer(FileName, steamId);
        }

        public static LocalReportArchive Instance { get; private set; }

        public static void Initialize()
        {
            if (Instance != null) return;
            Instance = new LocalReportArchive();
            Instance.EnsureLoaded();
        }

        // Steam 身份就绪或换号时切换到对应玩家的归档目录; 返回是否已绑定有效身份
        public bool EnsureLoaded()
        {
            string current = "";
            try { current = RankedPeak.Services.SteamIdentity.GetSteamId64() ?? ""; } catch { }
            current = current.Trim();
            if (current.Length == 0) return false;
            if (string.Equals(_ownerSteamId, current, StringComparison.Ordinal)) return true;

            _reports.Clear();
            _byMatchKeyDirty = true;
            _ownerSteamId = current;
            BackupLegacyArchiveOnce();
            Load();
            return true;
        }

        private void BackupLegacyArchiveOnce()
        {
            try
            {
                string legacy = PcsrDataPaths.Resolve(FileName);
                if (File.Exists(legacy))
                {
                    string bak = legacy + ".shared_legacy.bak";
                    if (!File.Exists(bak)) File.Copy(legacy, bak, false);
                }
            }
            catch { }
        }

        // 归档键: 与云端 match_key 同构 (房间号|种子), 双方一致
        public static string ArchiveKey(string inviteCode, int seed)
        {
            return (inviteCode ?? "").Trim().ToUpperInvariant() + "|" + seed;
        }

        public void Append(CsrPostMatchData data)
        {
            if (data == null) return;
            if (!EnsureLoaded()) return;
            // 作废局也存, 回看时能看到"本局作废"的完整信息
            string code = data.InviteCode ?? "";
            if (string.IsNullOrEmpty(code)) return;

            ReportDto dto = BuildDto(data);
            if (dto == null) return;

            // 同一局重复归档 (重开战报窗口) 时先删旧的
            for (int i = _reports.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_reports[i].InviteCode, dto.InviteCode, StringComparison.OrdinalIgnoreCase)
                    && _reports[i].Seed == dto.Seed)
                {
                    _reports.RemoveAt(i);
                }
            }
            // 最新的放最前
            _reports.Insert(0, dto);
            while (_reports.Count > MaxEntries) _reports.RemoveAt(_reports.Count - 1);
            _byMatchKeyDirty = true;

            Save();

            // 若本局回放先封口、后出结算结论, 用归档的权威本地结论回填回放赛果
            try
            {
                string myId = RankedPeak.Services.SteamIdentity.GetSteamId64() ?? "";
                string winner = data.IsVoid ? "" : (data.IWon ? myId : FindOpponentSteamIdForMatch(code));
                if (data.IsVoid || !string.IsNullOrEmpty(winner))
                    ReplayLocalLibrary.BackfillSettledOutcome(LocalReportArchive.ArchiveKey(code, data.Seed), winner, data.IsVoid);
            }
            catch { }
        }

        private string FindOpponentSteamIdForMatch(string inviteCode)
        {
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                MatchSession session = mc != null ? mc.CurrentSession : null;
                if (session != null && string.Equals(session.InviteCode, inviteCode, StringComparison.OrdinalIgnoreCase)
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
                        if (hist[i] != null && string.Equals(hist[i].InviteCode, inviteCode, StringComparison.OrdinalIgnoreCase))
                            return hist[i].OpponentSteamId ?? "";
                }
            }
            catch { }
            return "";
        }

        private static ReportDto BuildDto(CsrPostMatchData data)
        {
            ReportDto dto = new ReportDto
            {
                InviteCode = data.InviteCode ?? "",
                Seed = data.Seed,
                SeedType = data.SeedType,
                Won = data.IWon,
                IsVoid = data.IsVoid,
                Reason = data.Reason ?? "",
                LocalDetail = data.LocalDetail ?? "",
                OpponentName = data.OpponentName ?? "",
                OpponentElo = data.OpponentElo,
                LevelIndex = data.LevelIndex,
                BiomeLabel = data.BiomeLabel ?? "",
                Ascent = data.Ascent,
                Format = (int)data.Format,
                Playstyle = (int)data.Playstyle,
                Route = data.Route,
                OldElo = data.OldElo,
                NewElo = data.NewElo,
                TotalDelta = data.TotalDelta,
                BaseDelta = data.BaseDelta,
                ProgressBonus = data.ProgressBonus,
                FloorAdjust = data.FloorAdjust,
                MinWinDelta = data.MinWinDelta,
                ModeMultiplier = data.ModeMultiplier,
                AntiBoostNote = data.AntiBoostNote ?? "",
                IsRatedMatch = data.IsRatedMatch,
                SelfSummited = data.SelfSummited,
                MyTotalMs = data.MyTotalMs,
                OppTotalMs = data.OppTotalMs,
                MyProgress = data.MyProgress,
                OppProgress = data.OppProgress,
                NadirEntryMs = data.NadirEntryMs,
                OppNadirEntryMs = data.OppNadirEntryMs,
                EndReason = data.EndReason ?? "",
                VoidCode = data.VoidCode ?? "",
                VerifyMethod = data.VerifyMethod ?? "",
                AntiBoostWeight = data.AntiBoostWeight,
                SoftExploitKinds = data.SoftExploitKinds,
                Integrity = PackIntegrity(data.Integrity),
                CloudIntegrity = PackCloudIntegrity(data.CloudIntegrity),
                // 优先用快照自带的真实发生时刻, 缺失时(老调用方)再退回当前时间
                CreatedAtMs = data.CreatedAtMs > 0
                    ? data.CreatedAtMs
                    : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Splits = new List<SplitDto>()
            };

            if (data.Splits != null)
            {
                for (int i = 0; i < data.Splits.Count; i++)
                {
                    CsrSplitRow row = data.Splits[i];
                    if (row == null) continue;
                    dto.Splits.Add(new SplitDto
                    {
                        Key = row.Key ?? "",
                        SegMs = row.MyReached ? row.MySegMs : 0L,
                        CumMs = row.MyReached ? row.MyMs : 0L,
                        Estimated = row.MyEstimated,
                        Reached = row.MyReached,
                        OppSegMs = row.OppReached ? row.OppSegMs : 0L,
                        OppCumMs = row.OppReached ? row.OppMs : 0L,
                        OppEstimated = row.OppEstimated,
                        OppReached = row.OppReached,
                        MyFraction = row.MyFraction,
                        OppFraction = row.OppFraction,
                        MyNoCampfire = row.MyNoCampfire,
                        OppNoCampfire = row.OppNoCampfire
                    });
                }
            }
            return dto;
        }

        // 供历史数据重扫使用: 把归档里每一局都投影成战报快照
        public List<CsrPostMatchData> ExportAll()
        {
            List<CsrPostMatchData> result = new List<CsrPostMatchData>();
            if (!EnsureLoaded()) return result;
            for (int i = 0; i < _reports.Count; i++)
            {
                CsrPostMatchData data = ToPostMatch(_reports[i]);
                if (data != null) result.Add(data);
            }
            return result;
        }

        private readonly Dictionary<string, ReportDto> _byMatchKey = new Dictionary<string, ReportDto>(StringComparer.OrdinalIgnoreCase);
        private bool _byMatchKeyDirty = true;

        // O(1) 键查找缓存: 回放库列表色条等 UI 高频调用 TryFind 时不再线性扫全部 1000 条归档
        private void EnsureMatchKeyIndex()
        {
            if (!_byMatchKeyDirty) return;
            _byMatchKeyDirty = false;
            _byMatchKey.Clear();
            for (int i = _reports.Count - 1; i >= 0; i--)
            {
                ReportDto r = _reports[i];
                if (r == null || string.IsNullOrEmpty(r.InviteCode)) continue;
                _byMatchKey[ArchiveKey(r.InviteCode, r.Seed)] = r;
            }
        }

        public CsrReportLookup TryFind(string inviteCode, int seed)
        {
            if (!EnsureLoaded()) return CsrReportLookup.Miss();
            EnsureMatchKeyIndex();
            ReportDto r;
            if (_byMatchKey.TryGetValue(ArchiveKey(inviteCode, seed), out r) && r != null)
                return CsrReportLookup.Hit(ToPostMatch(r));
            return CsrReportLookup.Miss();
        }

        // 极轻量赛果查询: 直接读归档 DTO 的两个布尔值, 不构造 CsrPostMatchData/Splits/Integrity 对象图, 供列表 UI 高频使用
        public bool TryGetOutcome(string inviteCode, int seed, out bool isVoid, out bool won)
        {
            isVoid = false; won = false;
            if (string.IsNullOrEmpty(inviteCode)) return false;
            if (!EnsureLoaded()) return false;
            EnsureMatchKeyIndex();
            ReportDto r;
            if (_byMatchKey.TryGetValue(ArchiveKey(inviteCode, seed), out r) && r != null)
            {
                isVoid = r.IsVoid;
                won = r.Won;
                return true;
            }
            return false;
        }

        private static CsrPostMatchData ToPostMatch(ReportDto r)
        {
            CsrPostMatchData data = new CsrPostMatchData
            {
                IWon = r.Won,
                IsVoid = r.IsVoid,
                Reason = r.Reason ?? "",
                // 旧版归档只有 Reason (当时存的是本地中文详细句): 放到 LocalDetail 供括号补充展示
                LocalDetail = !string.IsNullOrEmpty(r.LocalDetail) ? r.LocalDetail
                    : (r.EndReason == null && !string.IsNullOrEmpty(r.Reason) && r.Reason.IndexOf(':') < 0 ? r.Reason : ""),
                OpponentName = r.OpponentName ?? "",
                OpponentElo = r.OpponentElo,
                InviteCode = r.InviteCode ?? "",
                LevelIndex = r.LevelIndex,
                BiomeLabel = r.BiomeLabel ?? "",
                Seed = r.Seed,
                SeedType = r.SeedType,
                Ascent = r.Ascent,
                Format = (PcsrRuleFormat)r.Format,
                Playstyle = Playstyles.FromInt(r.Playstyle),
                Route = r.Route,
                OldElo = r.OldElo,
                NewElo = r.NewElo,
                TotalDelta = r.TotalDelta,
                // 云端权威分只覆盖总分, 明细三项原样还原, 战报因此不会变成"只剩结论"
                BaseDelta = r.BaseDelta,
                ProgressBonus = r.ProgressBonus,
                FloorAdjust = r.FloorAdjust,
                // 归档是唯一存着明细的地方, 回看必须据此标记
                HasBreakdown = true,
                MinWinDelta = r.MinWinDelta,
                ModeMultiplier = r.ModeMultiplier > 0 ? r.ModeMultiplier : 1.0,
                AntiBoostNote = r.AntiBoostNote ?? "",
                IsRatedMatch = r.IsRatedMatch,
                SelfSummited = r.SelfSummited,
                MyTotalMs = r.MyTotalMs,
                OppTotalMs = r.OppTotalMs,
                MyProgress = r.MyProgress,
                OppProgress = r.OppProgress,
                NadirEntryMs = r.NadirEntryMs,
                OppNadirEntryMs = r.OppNadirEntryMs,
                EndReason = r.EndReason ?? "",
                VoidCode = r.VoidCode ?? "",
                VerifyMethod = r.VerifyMethod ?? "",
                AntiBoostWeight = r.AntiBoostWeight.HasValue ? r.AntiBoostWeight.Value : InferLegacyAntiBoostWeight(r),
                SoftExploitKinds = r.SoftExploitKinds ?? new string[0],
                Integrity = UnpackIntegrity(r.Integrity),
                // 还原原始发生时刻: 历史重扫据此写回正确的 PB 达成时间, 而不是"今天"
                CreatedAtMs = r.CreatedAtMs
            };
            List<CloudIntegrityEntry> restoredCloud = UnpackCloudIntegrity(r.CloudIntegrity);
            data.CloudIntegrity.AddRange(restoredCloud);

            if (r.Splits != null)
            {
                for (int i = 0; i < r.Splits.Count; i++)
                {
                    SplitDto s = r.Splits[i];
                    CsrSplitRow row = new CsrSplitRow
                    {
                        Key = s.Key ?? "",
                        Label = BiomeSegmenter.LocalizeKey(s.Key),
                        MyMs = s.CumMs,
                        MySegMs = s.SegMs,
                        MyEstimated = s.Estimated,
                        MyReached = s.Reached,
                        MyFraction = s.MyFraction,
                        // 对手半边
                        OppMs = s.OppCumMs,
                        OppSegMs = s.OppSegMs,
                        OppEstimated = s.OppEstimated,
                        OppReached = s.OppReached,
                        OppFraction = s.OppFraction,
                        MyNoCampfire = s.MyNoCampfire || i == r.Splits.Count - 1 || string.Equals(s.Key, "NADIR", StringComparison.Ordinal),
                        OppNoCampfire = s.OppNoCampfire || i == r.Splits.Count - 1 || string.Equals(s.Key, "NADIR", StringComparison.Ordinal),
                        IsFinal = i == r.Splits.Count - 1 || string.Equals(s.Key, "NADIR", StringComparison.Ordinal)
                    };
                    data.Splits.Add(row);
                }
            }
            return data;
        }

        private static double InferLegacyAntiBoostWeight(ReportDto r)
        {
            if (r == null || r.IsVoid || !r.IsRatedMatch) return 0.0;
            string note = r.AntiBoostNote ?? "";
            if (note.Contains("antiboost.") || note.IndexOf("0 ELO", StringComparison.OrdinalIgnoreCase) >= 0
                || note.Contains("不计 ELO") || note.Contains("不计分")) return 0.0;
            if (note.IndexOf("减半", StringComparison.Ordinal) >= 0 || note.IndexOf("weight", StringComparison.OrdinalIgnoreCase) >= 0)
                return 0.5;
            return 1.0;
        }

        private static IntegrityDto PackIntegrity(MatchIntegritySummary s)
        {
            if (s == null) return null;
            return new IntegrityDto
            {
                Present = s.Present,
                Reason = s.Reason ?? "",
                ExploitKinds = s.ExploitKinds,
                ForeignItemSamples = s.ForeignItemSamples,
                ConsoleSamples = s.ConsoleSamples,
                Suspicious = s.Suspicious,
                Blocking = s.Blocking,
                ClockRatio = s.ClockRatio,
                FlaggedTicks = s.FlaggedTicks,
                TotalTicks = s.TotalTicks,
                GameElapsedMs = s.GameElapsedMs,
                RealElapsedMs = s.RealElapsedMs
            };
        }

        private static MatchIntegritySummary UnpackIntegrity(IntegrityDto d)
        {
            if (d == null) return null;
            return new MatchIntegritySummary
            {
                Present = d.Present,
                Reason = d.Reason ?? "",
                ExploitKinds = d.ExploitKinds ?? new string[0],
                ForeignItemSamples = d.ForeignItemSamples ?? new string[0],
                ConsoleSamples = d.ConsoleSamples ?? new string[0],
                Suspicious = d.Suspicious,
                Blocking = d.Blocking,
                ClockRatio = d.ClockRatio,
                FlaggedTicks = d.FlaggedTicks,
                TotalTicks = d.TotalTicks,
                GameElapsedMs = d.GameElapsedMs,
                RealElapsedMs = d.RealElapsedMs
            };
        }

        private static List<CloudIntegrityDto> PackCloudIntegrity(List<CloudIntegrityEntry> list)
        {
            if (list == null || list.Count == 0) return null;
            List<CloudIntegrityDto> result = new List<CloudIntegrityDto>();
            for (int i = 0; i < list.Count; i++)
            {
                CloudIntegrityEntry c = list[i];
                if (c == null) continue;
                result.Add(new CloudIntegrityDto
                {
                    SubmitterSteamId = c.SubmitterSteamId,
                    IsSelf = c.IsSelf,
                    Reason = c.Reason,
                    ExploitKinds = c.ExploitKinds,
                    ConsoleSamples = c.ConsoleSamples,
                    Suspicious = c.Suspicious,
                    Blocking = c.Blocking
                });
            }
            return result.Count > 0 ? result : null;
        }

        private static List<CloudIntegrityEntry> UnpackCloudIntegrity(List<CloudIntegrityDto> list)
        {
            List<CloudIntegrityEntry> result = new List<CloudIntegrityEntry>();
            if (list == null) return result;
            for (int i = 0; i < list.Count; i++)
            {
                CloudIntegrityDto c = list[i];
                if (c == null) continue;
                result.Add(new CloudIntegrityEntry
                {
                    SubmitterSteamId = c.SubmitterSteamId ?? "",
                    IsSelf = c.IsSelf,
                    Reason = c.Reason ?? "",
                    ExploitKinds = c.ExploitKinds ?? "",
                    ConsoleSamples = c.ConsoleSamples ?? "",
                    Suspicious = c.Suspicious,
                    Blocking = c.Blocking
                });
            }
            return result;
        }

        private void Load()
        {
            try
            {
                string path = SavePath(_ownerSteamId);
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                FileDto dto = JsonConvert.DeserializeObject<FileDto>(File.ReadAllText(path));
                if (dto == null || dto.Reports == null) return;
                // 低版本仍然可读: 缺失的明细字段反序列化后为 0/默认值,
                // 只是那几局的战报不再显示修正项, 没必要因此清空整份归档
                if (dto.Version < MinSupportedVersion || dto.Version > CurrentVersion)
                {
                    PcsrLog.LogWarning("[PeakCSR] 战报归档版本 " + dto.Version + " 不受支持，按空归档重建。");
                    return;
                }
                _reports.AddRange(dto.Reports);
                _byMatchKeyDirty = true;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取战报归档失败 (按空归档处理): " + ex.Message);
            }
        }

        private void Save()
        {
            if (!EnsureLoaded()) return;
            string path = PcsrDataPaths.PrepareSavePlayer(FileName, _ownerSteamId);
            if (string.IsNullOrEmpty(path)) return;
            string tmpPath = path + ".tmp";
            try
            {
                FileDto dto = new FileDto { Version = CurrentVersion, Reports = _reports };
                File.WriteAllText(tmpPath, JsonConvert.SerializeObject(dto));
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
                PcsrLog.LogError("[PeakCSR] 保存战报归档失败: " + ex.Message);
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

    // 战报查找结果: Hit 区分"本地命中"与"未命中需走云端"
    public struct CsrReportLookup
    {
        public bool Found;
        public CsrPostMatchData Data;

        public static CsrReportLookup Hit(CsrPostMatchData data)
        {
            return new CsrReportLookup { Found = true, Data = data };
        }

        public static CsrReportLookup Miss()
        {
            return new CsrReportLookup { Found = false, Data = null };
        }
    }
}
