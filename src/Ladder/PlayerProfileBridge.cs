using System;
using System.Collections.Generic;
using PeakCSR.Practice;
using RankedPeak.Live;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 本地玩家档案门面 (原 EloCalculator 静态门面的保留外观)
    // UI / 结算服务经由它访问 PlayerRecord, 内部状态全部收进 Ladder 模块的记录实体
    public sealed class PlayerProfileBridge : IEncounterLedger
    {
        private readonly PlayerRecord _record;
        private readonly LocalProfileStore _store;
        // 落盘近期交手台账
        private readonly System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<EncounterSample>> _recentOpponents
            = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<EncounterSample>>(StringComparer.Ordinal);
        private bool _encounterDirty;

        public PlayerProfileBridge(PlayerRecord record, LocalProfileStore store)
        {
            _record = record;
            _store = store;
            LoadEncounters();
        }

        public PlayerRecord Record { get { return _record; } }

        public int CurrentElo { get { return _record.Elo; } }
        public int PeakElo { get { return _record.PeakElo; } }
        public int SeedElo { get { return _record.SeedElo; } }
        public bool SeededFromVanilla { get { return _record.SeededFromVanilla; } }
        public int Wins { get { return _record.Wins; } }
        public int Losses { get { return _record.Losses; } }
        public int Draws { get { return _record.Draws; } }
        public int Streak { get { return _record.Streak; } }
        public int BestStreak { get { return _record.BestStreak; } }
        public int TotalGames { get { return _record.TotalGames; } }
        public int WinRatePercent { get { return _record.WinRatePercent; } }
        public int FavoriteMap { get { return _record.FavoriteMap; } }
        public int DislikedMap { get { return _record.DislikedMap; } }
        public string Country
        {
            get { return _record.Country; }
            set
            {
                _record.Country = value;
                _store.Save(_record);
            }
        }
        public int FavoriteAscent { get { return _record.FavoriteAscentEffective; } }
        public int FavoriteFormat { get { return _record.FavoriteFormatEffective; } }

        public int ModeWins(PcsrRuleFormat format) { return _record.ModeWins(format); }
        public int ModeLosses(PcsrRuleFormat format) { return _record.ModeLosses(format); }
        public int ModeGames(PcsrRuleFormat format) { return _record.ModeGames(format); }
        public int ModeWinRatePercent(PcsrRuleFormat format) { return _record.ModeWinRatePercent(format); }

        // 保存玩家自选的群系索引 (见 PcsrBiomes.All), -1 表示未设置
        public void SetFavoriteMap(int biomeIndex)
        {
            _record.SetFavoriteMap(biomeIndex, PcsrBiomes.Count);
            _store.Save(_record);
        }

        // 保存"最讨厌群系", 返回 false 表示与最爱冲突被拒
        public bool SetDislikedMap(int biomeIndex)
        {
            if (!_record.SetDislikedMap(biomeIndex, PcsrBiomes.Count)) return false;
            _store.Save(_record);
            return true;
        }

        // ===== Anti-Boost 近期交手台账 (Unix 毫秒, 与云端 settled_at / T_start 同精度) =====
        int IEncounterLedger.PruneAndCount(string opponentSteamId, long refUnixMsUtc)
        {
            System.Collections.Generic.List<EncounterSample> history;
            if (!_recentOpponents.TryGetValue(opponentSteamId, out history))
            {
                return 0;
            }
            long realNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long keepWindowMs = Math.Max(RatingRules.Instance.AntiBoost.WindowMinutes, RatingRules.Instance.AntiBoost.FastLossWindowMinutes) * 60000L;
            int removed = history.RemoveAll(s => realNowMs - s.UnixMs > keepWindowMs);
            if (removed > 0) _encounterDirty = true;
            int countInWindow = 0;
            long wMs = RatingRules.Instance.AntiBoost.WindowMinutes * 60000L;
            for (int i = 0; i < history.Count; i++)
            {
                long age = refUnixMsUtc - history[i].UnixMs;
                if (age >= 0 && age <= wMs) countInWindow++;
            }
            return countInWindow;
        }

        void IEncounterLedger.RecordEncounter(string opponentSteamId, long nowUnixMsUtc, float loserProgress, string endReason)
        {
            System.Collections.Generic.List<EncounterSample> history;
            if (!_recentOpponents.TryGetValue(opponentSteamId, out history))
            {
                history = new System.Collections.Generic.List<EncounterSample>();
                _recentOpponents[opponentSteamId] = history;
            }
            history.Add(new EncounterSample(nowUnixMsUtc, loserProgress, endReason ?? ""));
            _encounterDirty = true;
            SaveEncounters();
        }

        System.Collections.Generic.List<EncounterSample> IEncounterLedger.GetSamples(string opponentSteamId, long nowUnixMsUtc, int windowMinutes)
        {
            System.Collections.Generic.List<EncounterSample> result = new System.Collections.Generic.List<EncounterSample>();
            System.Collections.Generic.List<EncounterSample> history;
            if (string.IsNullOrEmpty(opponentSteamId) || !_recentOpponents.TryGetValue(opponentSteamId, out history)) return result;
            long windowMs = windowMinutes * 60000L;
            for (int i = 0; i < history.Count; i++)
            {
                long age = nowUnixMsUtc - history[i].UnixMs;
                if (age >= 0 && age <= windowMs) result.Add(history[i]);
            }
            return result;
        }

        // 台账路径与本地档案同目录 (config), 独立成文件, 不与签名档案耦合
        private static string EncounterPath
        {
            get
            {
                try
                {
                    return PcsrDataPaths.Resolve("encounters.json");
                }
                catch
                {
                    return "";
                }
            }
        }

        private void LoadEncounters()
        {
            try
            {
                string path = EncounterPath;
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return;
                string json = System.IO.File.ReadAllText(path);
                var loaded = Newtonsoft.Json.JsonConvert.DeserializeObject<
                    System.Collections.Generic.Dictionary<string, Newtonsoft.Json.Linq.JToken>>(json);
                if (loaded == null) return;
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long windowMs = Math.Max(RatingRules.Instance.AntiBoost.WindowMinutes, RatingRules.Instance.AntiBoost.FastLossWindowMinutes) * 60000L;
                foreach (var kv in loaded)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null || kv.Value.Type != Newtonsoft.Json.Linq.JTokenType.Array) continue;
                    System.Collections.Generic.List<EncounterSample> list = new System.Collections.Generic.List<EncounterSample>();
                    foreach (Newtonsoft.Json.Linq.JToken item in kv.Value)
                    {
                        long tsMs;
                        float prog;
                        string er;
                        if (item.Type == Newtonsoft.Json.Linq.JTokenType.Integer)
                        {
                            // 旧版 List<long> 存的是分钟
                            tsMs = Convert.ToInt64(item) * 60000L;
                            prog = 1f;
                            er = "summit";
                        }
                        else
                        {
                            // 优先读新版毫秒 UnixMs, 缺失时回退旧字段 MinutesUtc (分钟)
                            Newtonsoft.Json.Linq.JToken msTok = item["UnixMs"];
                            if (msTok != null && msTok.Type == Newtonsoft.Json.Linq.JTokenType.Integer)
                            {
                                tsMs = Convert.ToInt64(msTok);
                            }
                            else
                            {
                                Newtonsoft.Json.Linq.JToken minTok = item["MinutesUtc"];
                                tsMs = (minTok != null ? Convert.ToInt64(minTok) : 0L) * 60000L;
                            }
                            prog = item["LoserProgress"] != null ? Convert.ToSingle(item["LoserProgress"]) : 1f;
                            er = item["EndReason"] != null ? Convert.ToString(item["EndReason"]) : "summit";
                        }
                        if (tsMs > 0 && nowMs - tsMs >= 0 && nowMs - tsMs <= windowMs) list.Add(new EncounterSample(tsMs, prog, er));
                    }
                    if (list.Count > 0) _recentOpponents[kv.Key] = list;
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取交手台账失败 (按空台账处理): " + ex.Message);
            }
        }

        private void SaveEncounters()
        {
            if (!_encounterDirty) return;
            try
            {
                string path = EncounterPath;
                if (string.IsNullOrEmpty(path)) return;
                string dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))
                {
                    System.IO.Directory.CreateDirectory(dir);
                }
                string json = Newtonsoft.Json.JsonConvert.SerializeObject(_recentOpponents);
                System.IO.File.WriteAllText(path, json);
                _encounterDirty = false;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 保存交手台账失败 (不影响本局结算): " + ex.Message);
            }
        }

        // ===== 结算入口 =====
        public SettlementDetail RecordMatchResultDetailed(
            string opponentSteamId,
            int opponentElo,
            double actualScore,
            PcsrRuleFormat format,
            int ascent,
            int route,
            bool isRated,
            float selfProgress01,
            float oppProgress01,
            PcsrPlaystyle playstyle = PcsrPlaystyle.Standard,
            bool selfEnteredNadir = false,
            bool oppEnteredNadir = false,
            long? matchStartAtUnixMs = null)
        {
            PlayerRecord rec = _record;
            int oldElo = rec.Elo;
            int oldStreak = rec.Streak;
            string oldTier = TierCatalog.GetTierName(oldElo);

            string antiBoostKey;
            string localEndReason = actualScore >= 0.5 ? (oppProgress01 >= 0.999f ? "summit" : "loser_died") : (selfProgress01 >= 0.999f ? "summit" : "loser_died");
            double antiBoostWeight = AntiBoostPolicy.Evaluate(
                isRated, _store.SelfSteamId, opponentSteamId, opponentElo, rec.Elo, this, out antiBoostKey,
                actualScore >= 0.5 ? oppProgress01 : selfProgress01, localEndReason, matchStartAtUnixMs);
            string antiBoostNote = string.IsNullOrEmpty(antiBoostKey) ? "" : CsrLoc.T(antiBoostKey);

            // 玩法倍率只作用于基础分权重: totalWeight 传给 ComputeDelta 的 weightFactor,
            // 保底由 minWinDelta/minLoseDelta 独立控制, 进度补偿不随玩法缩放
            double modeMult = EloEngine.GetModeMultiplier(format, ascent, route, playstyle);
            double totalWeight = antiBoostWeight * modeMult;

            int totalGames = rec.TotalGames;
            bool isPlacement = totalGames < EloEngine.PlacementMatchesCount;
            int baseK = EloEngine.GetBaseKFactor(totalGames, rec.Elo);

            int progressBonus = isRated
                ? EloEngine.ComputeProgressModifier(actualScore, selfProgress01, oppProgress01, format, ascent, isPlacement, antiBoostWeight, rec.Elo,
                    selfEnteredNadir, oppEnteredNadir)
                : 0;

            int minWinDelta = EloEngine.GetMinWinDelta(format, ascent, rec.Elo);
            // 失败保底按 antiBoostWeight 缩放: 分差减半时 6 分变 3 分, 保留弱方保护
            int minLoseDelta = EloEngine.ScaleMinLoseDelta(EloEngine.GetMinLoseDelta(format), antiBoostWeight);

            int baseDelta;
            int delta;
            if (isRated)
            {
                delta = EloEngine.ComputeDelta(rec.Elo, opponentElo, actualScore, baseK, totalWeight, antiBoostWeight,
                    minWinDelta, minLoseDelta, progressBonus, out baseDelta);
            }
            else
            {
                baseDelta = 0;
                delta = 0;
            }

            if (isRated)
            {
                rec.ApplyRatedResult(format, ascent, actualScore, delta);
            }
            else
            {
                rec.ApplyUnratedResult(delta);
            }

            // 落地后的真实变化: 战报与云端历史都必须记录"实际发生了多少"
            int appliedDelta = rec.Elo - oldElo;
            int floorAdjust = appliedDelta - baseDelta - progressBonus;

            _store.Save(rec);
            // 本地结算同样改动了权威记录，推进修订号
            _ratingRevision++;
            EventBus.PublishRatingChanged();

            return new SettlementDetail
            {
                OldElo = oldElo,
                NewElo = rec.Elo,
                TotalDelta = appliedDelta,
                BaseDelta = baseDelta,
                ProgressBonus = progressBonus,
                FloorAdjust = floorAdjust,
                MinWinDelta = minWinDelta,
                ModeMultiplier = modeMult,
                AntiBoostWeight = antiBoostWeight,
                IsPlacement = isPlacement,
                OldTierFull = oldTier,
                NewTierFull = TierCatalog.GetTierName(rec.Elo),
                AntiBoostNote = antiBoostNote,
                Void = false,
                OldStreak = oldStreak,
                NewStreak = rec.Streak
            };
        }

        // 断线 / 无法确认结果的作废局: 不改动 ELO, 也不计入胜负场次
        public SettlementDetail RecordVoid(PcsrRuleFormat format, int ascent, int route, string reason,
            PcsrPlaystyle playstyle = PcsrPlaystyle.Standard)
        {
            PlayerRecord rec = _record;
            return new SettlementDetail
            {
                OldElo = rec.Elo,
                NewElo = rec.Elo,
                TotalDelta = 0,
                BaseDelta = 0,
                ProgressBonus = 0,
                FloorAdjust = 0,
                MinWinDelta = EloEngine.GetMinWinDelta(format, ascent, rec.Elo),
                ModeMultiplier = EloEngine.GetModeMultiplier(format, ascent, route, playstyle),
                AntiBoostWeight = 1.0,
                IsPlacement = rec.TotalGames < EloEngine.PlacementMatchesCount,
                OldTierFull = TierCatalog.GetTierName(rec.Elo),
                NewTierFull = TierCatalog.GetTierName(rec.Elo),
                AntiBoostNote = reason,
                Void = true,
                OldStreak = rec.Streak,
                NewStreak = rec.Streak
            };
        }

        // 云端权威分数覆盖
        // 返回 false 表示云端分数不可信, 本地档案保持原样
        public bool ApplyCloudAuthoritativeElo(int cloudElo)
        {
            if (!_record.ApplyCloudAuthoritativeElo(cloudElo)) return false;
            _store.Save(_record);
            // 每次权威分落地都推进一次修订号
            _ratingRevision++;
            EventBus.PublishRatingChanged();
            // 战报可能已用本地预估渲染过: 广播权威分, 让它在屏幕上直接改写成最终值
            EventBus.PublishAuthoritativeEloApplied(cloudElo);
            return true;
        }

        // 评分修订号: 递增即代表本地权威分发生了变化
        public int RatingRevision { get { return _ratingRevision; } }
        private int _ratingRevision;
        // 云端权威档案覆盖 (含分赛制战绩)
        // draws: 云端平局数, 传 -1 表示本次没有拿到权威档案
        // 返回 false 表示云端分数不可信, 整份档案未采纳
        public bool ApplyCloudAuthoritativeState(
            int elo, int peak, int wins, int losses, int draws, int streak, int bestStreak,
            int winsAllPeak, int lossesAllPeak,
            int winsHardcore, int lossesHardcore,
            int winsSprint, int lossesSprint,
            int favoriteMap, int dislikedMap, int favoriteAscent, int favoriteFormat,
            string country)
        {
            if (!_record.ApplyCloudAuthoritativeState(elo, peak, wins, losses, draws, streak,
                winsAllPeak, lossesAllPeak,
                winsHardcore, lossesHardcore,
                winsSprint, lossesSprint,
                favoriteMap, dislikedMap, favoriteAscent, favoriteFormat, PcsrBiomes.Count, country))
            {
                return false;
            }
            // 云端最长连胜是异地/重装后唯一能恢复口径的来源, 只取更大值
            if (bestStreak > _record.BestStreak) _record.BestStreak = bestStreak;
            _store.Save(_record);
            _ratingRevision++;
            EventBus.PublishRatingChanged();
            return true;
        }
        // 只合并偏好类字段 (云端快照的分数已过期时用)
        // 偏好与战绩无关, 不该因为"期间结算过"就跟着一起丢掉
        public bool ApplyCloudPreferences(
            int favoriteMap, int dislikedMap, int favoriteAscent, int favoriteFormat,
            string country)
        {
            if (!_record.ApplyCloudPreferences(favoriteMap, dislikedMap, favoriteAscent, favoriteFormat,
                PcsrBiomes.Count, country))
            {
                return false;
            }
            _store.Save(_record);
            return true;
        }

        public void Save()
        {
            _store.Save(_record);
        }
    }
}
