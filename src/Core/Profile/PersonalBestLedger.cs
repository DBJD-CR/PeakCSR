using System.Collections.Generic;

namespace PeakCSR
{
    // PB 台账纯领域逻辑: 只做"更优才覆盖"与查询, 不碰 IO / UI / 网络
    // 本地与云端共用同一套合并口径, 保证两边算出来的 PB 完全一致
    public sealed class PersonalBestLedger
    {
        // 通用合理性下限: 防止 0 值与异常跳变污染 PB
        public const long MinPlausibleMs = 60L * 1000L;
        // 全山 PB 的物理下限: 5 分钟以内不可能是真成绩，与云端保持一致
        public const long MinAllPeakMs = 5L * 60L * 1000L;
        // 天阶 PB 的下限: 与全山同口径 5 分钟
        public const long MinAscentPbMs = 5L * 60L * 1000L;
        // 冲刺 PB 的下限: 单群系确实比全山短, 但 1 分钟以内不可能完成
        public const long MinSprintPbMs = 60L * 1000L;
        // 合理性上限: 单局超过 6 小时视为脏数据
        public const long MaxPlausibleMs = 6L * 60L * 60L * 1000L;

        private readonly Dictionary<PbKey, PersonalBest> _map = new Dictionary<PbKey, PersonalBest>();

        public int Count { get { return _map.Count; } }

        public IReadOnlyDictionary<PbKey, PersonalBest> All { get { return _map; } }

        // 某个玩法下的有效条目数 (有最快值或平均样本)
        public int CountForPlaystyle(PcsrPlaystyle playstyle)
        {
            int n = 0;
            foreach (KeyValuePair<PbKey, PersonalBest> kv in _map)
            {
                if (kv.Key.Playstyle != playstyle) continue;
                PersonalBest pb = kv.Value;
                if (pb == null) continue;
                if (pb.IsValid || pb.Finishes > 0) n++;
            }
            return n;
        }

        public bool TryGet(PbKey key, out PersonalBest pb)
        {
            return _map.TryGetValue(key, out pb);
        }

        // 查不到返回 0, 便于 UI 直接判 "未设置"
        public long TimeOrZero(PbKey key)
        {
            PersonalBest pb;
            return _map.TryGetValue(key, out pb) && pb != null ? pb.TimeMs : 0L;
        }

        // 达成时间 (Unix 毫秒); 查不到返回 0
        public long AchievedAtOrZero(PbKey key)
        {
            PersonalBest pb;
            return _map.TryGetValue(key, out pb) && pb != null ? pb.AchievedAtMs : 0L;
        }

        // 单条 PB 是否可信 (UI 与采集共用同一判据)
        public static bool IsPlausible(long timeMs)
        {
            return timeMs >= MinPlausibleMs && timeMs <= MaxPlausibleMs;
        }

        // 按类别取下限: 整局与赛段一律不低于 1 分钟, 全山/天阶再加到 5 分钟
        public static long MinTimeFor(PbCategory category)
        {
            if (category == PbCategory.AllPeak) return MinAllPeakMs;
            if (category == PbCategory.Ascent) return MinAscentPbMs;
            if (category == PbCategory.SprintBiome) return MinSprintPbMs;
            return MinPlausibleMs;
        }

        // 成绩是否通过物理下限 (整局与赛段共用同一套区间判定)
        public static bool IsRunTimePlausible(PbKey key, long timeMs)
        {
            return timeMs >= MinTimeFor(key.Category) && timeMs <= MaxPlausibleMs;
        }

        // 带类别的可信判定
        public static bool IsPlausible(PbKey key, long timeMs)
        {
            return timeMs >= MinTimeFor(key.Category) && timeMs <= MaxPlausibleMs;
        }

        // 更优才覆盖 (严格小于), 同毫秒保留先达成的那条
        // 返回 true 表示本次真的刷新了记录
        //
        // 平均用时原料与最快值互不干扰: 本次没刷新 PB 时也要把累加量写进去,
        // 所以先合并原料再判断最快值, 两条路径都不会把原料清零。
        public bool UpsertIfBetter(PersonalBest candidate)
        {
            if (candidate == null || !candidate.IsValid) return false;
            if (!IsPlausible(candidate.Key, candidate.TimeMs)) return false;

            PersonalBest existing;
            _map.TryGetValue(candidate.Key, out existing);

            bool addStat = candidate.Finishes > 0 && candidate.TotalMs > 0;
            int finishes = (existing != null ? existing.Finishes : 0) + (addStat ? candidate.Finishes : 0);
            long totalMs = (existing != null ? existing.TotalMs : 0L) + (addStat ? candidate.TotalMs : 0L);

            bool improved = existing == null || existing.TimeMs <= 0 || candidate.TimeMs < existing.TimeMs;
            if (improved)
            {
                candidate.Finishes = finishes;
                candidate.TotalMs = totalMs;
                _map[candidate.Key] = candidate;
                return true;
            }

            existing.Finishes = finishes;
            existing.TotalMs = totalMs;
            return false;
        }

        public int CountOf(PbKey key)
        {
            PersonalBest pb;
            return _map.TryGetValue(key, out pb) && pb != null ? pb.Finishes : 0;
        }

        public long TotalMsOf(PbKey key)
        {
            PersonalBest pb;
            return _map.TryGetValue(key, out pb) && pb != null ? pb.TotalMs : 0L;
        }

        public long AverageOf(PbKey key)
        {
            PersonalBest pb;
            if (!_map.TryGetValue(key, out pb) || pb == null || pb.Finishes <= 0) return 0L;
            return pb.TotalMs / pb.Finishes;
        }

        // 云端回灌: 按完赛次数取大做单调合并。
        // 不能直接累加, 否则每次拉取云端都会把平均值翻倍。
        // 返回 true 表示本地原料发生了变化
        public bool MergeStat(PbKey key, int finishes, long totalMs)
        {
            if (finishes <= 0 || totalMs <= 0) return false;
            PersonalBest pb;
            if (!_map.TryGetValue(key, out pb) || pb == null)
            {
                _map[key] = new PersonalBest { Key = key, TimeMs = 0L, Finishes = finishes, TotalMs = totalMs };
                return true;
            }
            if (pb.Finishes >= finishes) return false;
            pb.Finishes = finishes;
            pb.TotalMs = totalMs;
            return true;
        }

        // 从存档 / 云端恢复时直接落位, 不做更优判定 (来源可信由调用方保证)
        // 只有平均用时原料、没有最快值的条目也要收下, 否则换设备后统计会丢
        public void Restore(PersonalBest pb)
        {
            if (pb == null) return;
            if (!pb.IsValid && pb.Finishes <= 0) return;
            _map[pb.Key] = pb;
        }

        // 把一次历史重扫的结果合并进来: 最快值继续走"更优才覆盖"
        public void MergeFromScanned(PersonalBestLedger scanned)
        {
            if (scanned == null) return;
            foreach (KeyValuePair<PbKey, PersonalBest> kv in scanned._map)
            {
                PersonalBest src = kv.Value;
                if (src == null) continue;

                PersonalBest dst;
                if (!_map.TryGetValue(kv.Key, out dst) || dst == null)
                {
                    _map[kv.Key] = src;
                    continue;
                }
                if (src.IsValid && (!dst.IsValid || src.TimeMs < dst.TimeMs))
                {
                    dst.TimeMs = src.TimeMs;
                    dst.LevelIndex = src.LevelIndex;
                    dst.Seed = src.Seed;
                    dst.Ascent = src.Ascent;
                    dst.Format = src.Format;
                    dst.AchievedAtMs = src.AchievedAtMs;
                }
                // 冲刺 PB 历史口径修正 (路线 4 曾把两段总用时合并记进第一段):
                // 重扫样本覆盖同等条数时也以重扫结果为准
                bool preferScannedStats = src.Finishes > dst.Finishes
                    || (src.Finishes == dst.Finishes && src.Finishes > 0
                        && kv.Key.Category == PbCategory.SprintBiome);
                if (preferScannedStats)
                {
                    dst.Finishes = src.Finishes;
                    dst.TotalMs = src.TotalMs;
                }
            }
        }

        public void Clear()
        {
            _map.Clear();
        }
    }
}
