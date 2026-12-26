using System;
using System.Collections.Generic;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // PB 采集与查询服务 (应用层)
    //
    // 数据来源刻意选 CsrPostMatchData 而不是游戏原生 RunRecord:
    //   - 战报快照已经包含赛制/天阶/地图/种子/总用时/分段, 字段完整且都是我们自己的口径
    //   - 不依赖 RankedPeak.Models 里未知的内部字段, 也不受游戏版本改动影响
    //   - 练习局的快照 IsRatedMatch = false, 天然可在这里过滤
    //
    // 台账按 steamId 隔离:
    //   本地玩家的台账会落盘; 别人的台账只存在内存里 (从云端拉来供档案卡展示),
    //   且永不影响本地玩家的 PB。
    public sealed class PersonalBestService
    {
        public static PersonalBestService Instance { get; private set; }

        // 本人的台账: 唯一会写盘的
        private readonly PersonalBestLedger _local = new PersonalBestLedger();
        // 他人台账: 纯内存缓存, 按需从云端拉取
        private readonly Dictionary<string, PersonalBestLedger> _remote =
            new Dictionary<string, PersonalBestLedger>(StringComparer.Ordinal);
        private readonly LocalPbStore _store = new LocalPbStore();
        // 当前 _local 绑定的 SteamID; 空表示 Steam 身份尚未就绪 (此时禁止落盘与采集)
        private string _ownerSteamId = "";
        // 一次性把旧共享台账备份留底, 不再把混合数据灌给任何一个账号
        private bool _legacyBackupChecked;

        // 本轮有刷新时置位, 供云端同步服务取走
        private readonly List<PersonalBest> _pendingUpload = new List<PersonalBest>();

        // 本局结算真实突破的 PB (不含首次记录), 供 toast 与音效消费
        // 由 ObservePostMatch 填充, 由 MatchSettlementService 在结算后取走并清空
        private readonly List<PbBreakage> _lastBreakages = new List<PbBreakage>();

        public static void Initialize()
        {
            if (Instance != null) return;
            Instance = new PersonalBestService();
            Instance.Load();
        }

        private void Load()
        {
            string current = ResolveCurrentSteamId();
            if (string.IsNullOrEmpty(current)) return;
            if (string.Equals(_ownerSteamId, current, StringComparison.Ordinal)) return;

            // 切换账号前先落盘旧账号台账 (仅当旧归属仍有效)
            if (!string.IsNullOrEmpty(_ownerSteamId) && _local.Count > 0)
            {
                _store.Save(_ownerSteamId, _local, _pendingUpload);
            }

            _local.Clear();
            _pendingUpload.Clear();
            _lastBreakages.Clear();
            _ownerSteamId = current;
            BackupLegacySharedStoreOnce();

            int dropped = _store.Load(_ownerSteamId, _local);
            List<PersonalBest> restored = _store.LoadPending(_ownerSteamId);
            if (restored != null) _pendingUpload.AddRange(restored);

            if (dropped > 0)
            {
                PcsrLog.LogWarning("[PeakCSR] PB 台账在载入时剔除了 " + dropped
                    + " 条低于物理下限的脏数据, 已按干净台账重新落盘。");
                PersistAll();
            }

            PcsrLog.LogInfo("[PeakCSR] 已加载玩家 " + _ownerSteamId + " 的独立 PB 台账 ("
                + _local.Count + " 条, 待补传 " + _pendingUpload.Count + " 条)。");
        }

        // 外部在轮询/结算前主动调用: 保证 Steam 就绪后或换号后及时切换台账
        public void EnsureLoadedForCurrentPlayer()
        {
            Load();
        }

        // 当前台账是否已绑定到有效 SteamID (未绑定前禁止上传, 避免推错号)
        public bool IsBoundToCurrentPlayer
        {
            get
            {
                Load();
                string current = ResolveCurrentSteamId();
                return !string.IsNullOrEmpty(current)
                    && string.Equals(_ownerSteamId, current, StringComparison.Ordinal);
            }
        }

        private static string ResolveCurrentSteamId()
        {
            try
            {
                string id = SteamIdentity.GetSteamId64();
                return string.IsNullOrEmpty(id) ? "" : id.Trim();
            }
            catch { return ""; }
        }

        private void BackupLegacySharedStoreOnce()
        {
            if (_legacyBackupChecked) return;
            _legacyBackupChecked = true;
            try
            {
                string legacy = PcsrDataPaths.Resolve("personal_best.json");
                if (System.IO.File.Exists(legacy))
                {
                    string bak = legacy + ".shared_legacy.bak";
                    if (!System.IO.File.Exists(bak))
                    {
                        System.IO.File.Copy(legacy, bak, false);
                        PcsrLog.LogInfo("[PeakCSR] 已备份旧共享 PB 存档 (不再直接继承以避免串号): " + bak);
                    }
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 备份旧共享 PB 存档失败 (不影响独立存档): " + ex.Message);
            }
        }

        // 把台账与待补传队列一起落盘 (严格写回归属账号目录)
        private void PersistAll()
        {
            if (string.IsNullOrEmpty(_ownerSteamId)) return;
            _store.Save(_ownerSteamId, _local, _pendingUpload);
        }

        // 单例生命周期收尾: 退出前把待补传队列落盘
        public void FlushOnQuit()
        {
            if (!IsBoundToCurrentPlayer) return;
            PersistAll();
        }

        // 某个玩家的 PB 快照; steamId 为空或等于自己时返回本地台账
        public PersonalBestSnapshot SnapshotFor(string steamId)
        {
            if (string.IsNullOrEmpty(steamId) || IsSelf(steamId)) return new PersonalBestSnapshot(_local);
            PersonalBestLedger ledger;
            if (_remote.TryGetValue(steamId, out ledger) && ledger != null) return new PersonalBestSnapshot(ledger);
            return PersonalBestSnapshot.Empty;
        }

        public PersonalBestSnapshot LocalSnapshot { get { return new PersonalBestSnapshot(_local); } }

        // 读取本人台账中某键当前的完整记录 (含已累加的完赛次数与总用时, 供上报与 Top1 预同步使用)
        public bool TryGetLocalPb(PbKey key, out PersonalBest pb)
        {
            Load();
            return _local.TryGet(key, out pb) && pb != null;
        }

        private static bool IsSelf(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return false;
            try { return string.Equals(steamId, SteamIdentity.GetSteamId64(), StringComparison.Ordinal); }
            catch { return false; }
        }

        // ===== 采集入口 =====

        // 从战报快照推算并合并 PB (只写本地台账)
        // 返回本次刷新的 PB 条数
        public int ObservePostMatch(CsrPostMatchData data)
        {
            _lastBreakages.Clear();
            if (data == null) return 0;
            if (!IsBoundToCurrentPlayer) return 0;
            if (data.IsVoid) return 0;
            // 非计分/练习局不计入 PB
            if (!data.IsRatedMatch) return 0;

            long achievedAt = ResolveAchievedAt(data);

            // 候选投影统一走 PbProjector (与历史重扫同口径)
            bool dirtyRun;
            List<PersonalBest> candidates = PbProjector.Project(data, achievedAt, out dirtyRun);
            if (dirtyRun)
            {
                PcsrLog.LogWarning("[PeakCSR] 整局用时 " + data.MyTotalMs + "ms 未达物理下限 ("
                    + data.Format + " 天阶" + data.Ascent + " 玩法=" + data.Playstyle
                    + ")，本局 PB 与赛段全部丢弃。");
                return 0;
            }

            int refreshed = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                refreshed += Upsert(candidates[i]);
            }

            // 判据是 _dirty 而不是 refreshed: 只累加平均样本的局刷新数是 0,
            // 但样本必须落盘并进上传队列, 否则退出即丢
            if (_dirty)
            {
                _dirty = false;
                // 台账与待上传队列一起写, 保证崩溃/退出都不丢
                PersistAll();
                PcsrLog.LogInfo("[PeakCSR] PB 台账更新 (刷新 " + refreshed
                    + " 条, 台账共 " + _local.Count + " 条)。");
            }
            return refreshed;
        }


        // 只补达成时间, 不动成绩 (重扫专用)
        private bool BackfillAchievedAt(PbKey key, long timeMs, long achievedAtMs)
        {
            if (achievedAtMs <= 0) return false;
            PersonalBest existing;
            if (!_local.TryGet(key, out existing) || existing == null) return false;
            // 只有"同一个成绩"才认为是同一次达成, 避免把别的局的时刻错挂上来
            if (existing.TimeMs != timeMs) return false;
            if (existing.AchievedAtMs > 0) return false;
            existing.AchievedAtMs = achievedAtMs;
            // 补上的时间也推云端
            for (int i = _pendingUpload.Count - 1; i >= 0; i--)
            {
                if (_pendingUpload[i].Key.Equals(existing.Key)) _pendingUpload.RemoveAt(i);
            }
            _pendingUpload.Add(existing);
            return true;
        }

        // 台账是否有变化待落盘/上传，与"刷新条数"分开:
        // 只累加平均原料而没破纪录时刷新条数为 0, 但样本同样要落盘并上云
        private bool _dirty;

        // 返回本条的刷新条数 (0 或 1), 便于调用方直接累加
        //
        // 刷新成功时会记一条 PbBreakage: 只有"有旧值且更快"才算真正的突破,
        // 首次记录旧值为 0, 由 PbBreakage.IsImprovement 判定为 false
        private int Upsert(PersonalBest pb)
        {
            return UpsertInto(_local, pb);
        }

        // 重扫专用: 样本累加到独立台账, 不碰实时台账, 扫完再按"只增不减"合并回去。
        // 这样既能避免与实时采集重复累加, 归档容量不足时也不会把长期统计改小。
        private int UpsertInto(PersonalBestLedger target, PersonalBest pb)
        {
            if (target == null || pb == null) return 0;
            // 旧值必须在写入前取, UpsertIfBetter 之后就查不到了
            PersonalBest existing;
            long oldMs = 0L;
            if (target.TryGet(pb.Key, out existing) && existing != null) oldMs = existing.TimeMs;
            // 原料变化要单独判定: UpsertIfBetter 返回 false 时原料仍可能已累加
            int beforeCount = target.CountOf(pb.Key);
            long beforeTotal = target.TotalMsOf(pb.Key);

            bool improved = target.UpsertIfBetter(pb);
            bool statChanged = target.CountOf(pb.Key) != beforeCount
                || target.TotalMsOf(pb.Key) != beforeTotal;
            if (!improved && !statChanged) return 0;

            _dirty = true;
            // 入队要用台账里的最新条目: 它同时带着最新最快值和累加后的原料
            PersonalBest latest;
            if (!target.TryGet(pb.Key, out latest) || latest == null) latest = pb;
            // 同一批里同一 Key 只留最后一条, 避免重复上传
            for (int i = _pendingUpload.Count - 1; i >= 0; i--)
            {
                if (_pendingUpload[i].Key.Equals(pb.Key)) _pendingUpload.RemoveAt(i);
            }
            _pendingUpload.Add(latest);

            if (improved) RecordBreakage(pb, oldMs);
            return improved ? 1 : 0;
        }

        // 记一次刷新; 同一 Key 只保留提升幅度最大的一条, 避免重扫历史时刷屏
        private void RecordBreakage(PersonalBest pb, long oldMs)
        {
            PbBreakage item = new PbBreakage
            {
                Key = pb.Key,
                Playstyle = pb.Key.Playstyle,
                OldTimeMs = oldMs,
                NewTimeMs = pb.TimeMs,
                BiomeIndex = ResolveBreakageBiome(pb.Key),
                Ascent = pb.Key.Category == PbCategory.Ascent ? pb.Key.SubKey : 0
            };

            for (int i = 0; i < _lastBreakages.Count; i++)
            {
                if (!_lastBreakages[i].Key.Equals(pb.Key)) continue;
                // 已有同 Key: 只留更好的那条
                if (item.NewTimeMs >= _lastBreakages[i].NewTimeMs) return;
                _lastBreakages[i] = item;
                return;
            }
            _lastBreakages.Add(item);
        }

        // 赛段 / 冲刺的群系索引; 整局与天阶不挂在群系上
        private static int ResolveBreakageBiome(PbKey key)
        {
            if (key.Category == PbCategory.BiomeSegment || key.Category == PbCategory.SprintBiome)
            {
                return key.SubKey;
            }
            return -1;
        }

        // 取走本局真实突破的 PB 列表 (已拷贝, 调用方可自由排序/裁剪)
        // 首次记录不在其中; 没有突破时返回空列表而不是 null
        public List<PbBreakage> DrainBreakages()
        {
            List<PbBreakage> copy = new List<PbBreakage>(_lastBreakages);
            _lastBreakages.Clear();
            return copy;
        }


        // 段名 -> 群系索引 (段名真值就是群系英文名)
        //
        // 这里不能用 BiomeSegmenter.NormalizeTitle: 它把 NADIR 归一成空串,
        // 天底的赛段 PB 会被整条丢掉。天底有独立统计价值, 必须能识别出来。
        public static int ResolveBiomeFromSegmentKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return -1;
            string normalized = key.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(normalized)) return -1;
            for (int i = 0; i < PcsrBiomes.All.Length; i++)
            {
                if (string.Equals(PcsrBiomes.All[i].En, normalized, StringComparison.Ordinal))
                {
                    return i;
                }
            }
            return -1;
        }

        // 达成时间取值: 优先快照记录的真实发生时刻, 缺失时才退回当前时间
        private static long ResolveAchievedAt(CsrPostMatchData data)
        {
            if (data != null && data.CreatedAtMs > 0) return data.CreatedAtMs;
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        // ===== 历史数据重扫 =====

        // 用本地战报归档按当前口径补全 PB
        public int RescanArchive()
        {
            if (!IsBoundToCurrentPlayer) return 0;
            LocalReportArchive archive = LocalReportArchive.Instance;
            if (archive == null) return 0;
            List<CsrPostMatchData> all = archive.ExportAll();
            if (all == null || all.Count == 0) return 0;

            int refreshed = 0;
            // 诊断计数: 刷新 0 条时必须能看出是哪一层过滤掉的
            int ratedCount = 0;
            int summitedCount = 0;
            int segRowCount = 0;
            int timeBackfill = 0;
            // 因用时低于物理下限而被整局丢弃的伪完赛局数
            int dirtyRuns = 0;
            // 重扫全程只写临时台账
            PersonalBestLedger scanned = new PersonalBestLedger();
            for (int i = 0; i < all.Count; i++)
            {
                CsrPostMatchData data = all[i];
                if (data == null || data.IsVoid) continue;
                if (!data.IsRatedMatch) continue;
                ratedCount++;

                // 达成时间按这一局真实发生的时刻写回, 不能统一成"扫描时的当前时间"
                long achievedAt = ResolveAchievedAt(data);

                // 候选投影与实时采集同口径
                bool dirtyRun;
                List<PersonalBest> candidates = PbProjector.Project(data, achievedAt, out dirtyRun);
                if (dirtyRun)
                {
                    dirtyRuns++;
                    continue;
                }
                if (PbProjector.IsSummitedRun(data)) summitedCount++;
                for (int c = 0; c < candidates.Count; c++)
                {
                    PersonalBest candidate = candidates[c];
                    if (candidate == null) continue;
                    if (candidate.Key.Category == PbCategory.BiomeSegment) segRowCount++;
                    UpsertRunPb(scanned, candidate, ref refreshed, ref timeBackfill);
                }
            }

            // 合并回实时台账: 最快值仍走"更优才覆盖", 样本只增不减
            int sampleKeys = CountStatKeys(scanned);
            _local.MergeFromScanned(scanned);
            // 时间补全也算一次变更, 必须落盘, 否则下次启动又要重算
            PersistAll();
            PcsrLog.LogInfo("[PeakCSR] 历史重扫完成, PB 刷新 " + refreshed + " 条, 补达成时间 "
                + timeBackfill + " 条 (归档 " + all.Count + " 局, 计分 " + ratedCount + " 局, 登顶 "
                + summitedCount + " 局, 丢弃伪完赛 " + dirtyRuns + " 局, 有效赛段行 " + segRowCount
                + ", 平均样本 " + sampleKeys + " 项, 台账共 " + _local.Count + " 条)。");
            // 返回值要含平均样本: 只有样本变化时必须触发一次云端补传
            return refreshed + timeBackfill + sampleKeys;
        }

        // 重扫结果里有多少个 Key 真的带上了平均样本
        private static int CountStatKeys(PersonalBestLedger scanned)
        {
            if (scanned == null) return 0;
            int n = 0;
            foreach (KeyValuePair<PbKey, PersonalBest> kv in scanned.All)
            {
                if (kv.Value != null && kv.Value.Finishes > 0) n++;
            }
            return n;
        }

        // 整局 PB 的重扫入库: 先试更优覆盖, 再试"只补时间"
        // 走 UpsertInto: 它会把这一局的完赛样本累加进平均用时原料
        private void UpsertRunPb(PersonalBestLedger target, PersonalBest pb,
            ref int refreshed, ref int timeBackfill)
        {
            if (pb == null) return;
            if (UpsertInto(target, pb) > 0)
            {
                refreshed++;
                return;
            }
            if (BackfillAchievedAt(pb.Key, pb.TimeMs, pb.AchievedAtMs)) timeBackfill++;
        }

        // ===== 云端同步支持 =====
        // 是否还有 PB 躺在待补传队列里
        public bool HasPendingUpload { get { return _pendingUpload.Count > 0; } }

        public int PendingUploadCount { get { return _pendingUpload.Count; } }

        // 取出并清空本轮待上传的 PB
        // 注意: 取出后就从持久化队列里移除了, 上传失败必须 Requeue, 否则这一批会丢
        public List<PersonalBest> DrainPendingUpload()
        {
            if (!IsBoundToCurrentPlayer) return null;
            if (_pendingUpload.Count == 0) return null;
            // 拷贝时带上台账里已累加完整的原料, 避免上传只带走"本轮增量"
            List<PersonalBest> copy = new List<PersonalBest>(_pendingUpload.Count);
            for (int i = 0; i < _pendingUpload.Count; i++)
            {
                PersonalBest pb = _pendingUpload[i];
                if (pb == null) continue;
                PersonalBest live;
                if (_local.TryGet(pb.Key, out live) && live != null)
                {
                    pb.Finishes = live.Finishes;
                    pb.TotalMs = live.TotalMs;
                    if (live.TimeMs > 0 && (pb.TimeMs <= 0 || live.TimeMs < pb.TimeMs))
                    {
                        pb.TimeMs = live.TimeMs;
                    }
                }
                copy.Add(pb);
            }
            _pendingUpload.Clear();
            PersistAll();
            return copy;
        }

        // 上传失败时放回队列并立即落盘, 下次结算/启动再推一次
        public void RequeuePendingUpload(List<PersonalBest> items)
        {
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                PersonalBest pb = items[i];
                if (pb == null || !pb.IsValid) continue;
                bool exists = false;
                for (int k = 0; k < _pendingUpload.Count; k++)
                {
                    if (_pendingUpload[k].Key.Equals(pb.Key)) { exists = true; break; }
                }
                if (!exists) _pendingUpload.Add(pb);
            }
            PersistAll();
        }

        // 云端回灌: 自己的 PB 合并进本地台账并落盘; 别人的只做内存缓存
        public void MergeFromCloud(string steamId, IEnumerable<PersonalBest> remote)
        {
            if (remote == null) return;
            // 本人回灌前确保绑定到当前账号台账, 绝不写进上一个账号的 _local
            if (string.IsNullOrEmpty(steamId) || IsSelf(steamId))
            {
                if (!IsBoundToCurrentPlayer) return;
            }

            bool self = string.IsNullOrEmpty(steamId) || IsSelf(steamId);
            PersonalBestLedger target;
            if (self)
            {
                target = _local;
            }
            else
            {
                if (!_remote.TryGetValue(steamId, out target) || target == null)
                {
                    target = new PersonalBestLedger();
                    _remote[steamId] = target;
                }
            }

            int added = 0;
            foreach (PersonalBest pb in remote)
            {
                if (pb == null) continue;
                // 带类别判定: 云端残留的脏值不得灌进本地台账
                // 有最快值就用完整区间判定, 只有平均原料时只用上限兜底
                if (pb.IsValid && !PersonalBestLedger.IsRunTimePlausible(pb.Key, pb.TimeMs)) continue;
                if (!pb.IsValid)
                {
                    if (pb.Finishes <= 0 || pb.TotalMs <= 0) continue;
                    if (pb.TotalMs / pb.Finishes > PersonalBestLedger.MaxPlausibleMs) continue;
                }

                // 平均用时原料先做单调合并 (按完赛次数取大), 与最快值互不干扰
                if (pb.Finishes > 0 && pb.TotalMs > 0)
                {
                    target.MergeStat(pb.Key, pb.Finishes, pb.TotalMs);
                    added++;
                }

                PersonalBest local;
                if (target.TryGet(pb.Key, out local) && local != null && local.TimeMs > 0)
                {
                    // 已有记录: 只有云端更优才采用
                    if (local.TimeMs <= pb.TimeMs) continue;
                    // 云端成绩更好但缺达成时间(老数据 achieved_at 为 0)时,
                    // 沿用本地的达成时间, 避免时间列凭空消失
                    if (pb.AchievedAtMs <= 0 && local.AchievedAtMs > 0)
                    {
                        pb.AchievedAtMs = local.AchievedAtMs;
                    }
                    // 原料已在上面合并过, 这里不要用云端的原料覆盖本地
                    pb.Finishes = local.Finishes;
                    pb.TotalMs = local.TotalMs;
                }
                else
                {
                    pb.Finishes = target.CountOf(pb.Key);
                    pb.TotalMs = target.TotalMsOf(pb.Key);
                }
                target.Restore(pb);
                added++;
            }

            // 只有本人的台账才落盘
            if (self && added > 0) PersistAll();
        }

        // 清掉某个他人的缓存 (退出档案卡时可选调用)
        public void ForgetRemote(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            _remote.Remove(steamId);
        }
    }
}
