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
        private readonly System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<long>> _recentOpponents
            = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<long>>(StringComparer.Ordinal);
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

        // ===== Anti-Boost 近期交手台账 =====
        int IEncounterLedger.PruneAndCount(string opponentSteamId, long nowMinutesUtc)
        {
            System.Collections.Generic.List<long> history;
            if (!_recentOpponents.TryGetValue(opponentSteamId, out history))
            {
                return 0;
            }
            int removed = history.RemoveAll(t => nowMinutesUtc - t > RatingRules.Instance.AntiBoost.WindowMinutes);
            if (removed > 0) _encounterDirty = true;
            return history.Count;
        }

        void IEncounterLedger.Record(string opponentSteamId, long nowMinutesUtc)
        {
            System.Collections.Generic.List<long> history;
            if (!_recentOpponents.TryGetValue(opponentSteamId, out history))
            {
                history = new System.Collections.Generic.List<long>();
                _recentOpponents[opponentSteamId] = history;
            }
            history.Add(nowMinutesUtc);
            _encounterDirty = true;
            // 每次交手都立刻落盘: 玩家打完一局很可能直接退出游戏
            SaveEncounters();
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
                var loaded = Newtonsoft.Json.JsonConvert
                    .DeserializeObject<System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<long>>>(json);
                if (loaded == null) return;
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
                int window = RatingRules.Instance.AntiBoost.WindowMinutes;
                foreach (var kv in loaded)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    kv.Value.RemoveAll(t => now - t > window);
                    if (kv.Value.Count > 0) _recentOpponents[kv.Key] = kv.Value;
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
            float oppProgress01)
        {
            PlayerRecord rec = _record;
            int oldElo = rec.Elo;
            string oldTier = TierCatalog.GetTierName(oldElo);

            string antiBoostKey;
            double antiBoostWeight = AntiBoostPolicy.Evaluate(
                isRated, _store.SelfSteamId, opponentSteamId, opponentElo, rec.Elo, this, out antiBoostKey);
            string antiBoostNote = string.IsNullOrEmpty(antiBoostKey) ? "" : CsrLoc.T(antiBoostKey);

            double modeMult = EloEngine.GetModeMultiplier(format, ascent, route);
            double totalWeight = antiBoostWeight * modeMult;

            int totalGames = rec.TotalGames;
            bool isPlacement = totalGames < EloEngine.PlacementMatchesCount;
            int baseK = EloEngine.GetBaseKFactor(totalGames, rec.Elo);

            int progressBonus = isRated
                ? EloEngine.ComputeProgressModifier(actualScore, selfProgress01, oppProgress01, format, ascent, isPlacement, antiBoostWeight)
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
                Void = false
            };
        }

        // 断线 / 无法确认结果的作废局: 不改动 ELO, 也不计入胜负场次
        public SettlementDetail RecordVoid(PcsrRuleFormat format, int ascent, int route, string reason)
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
                ModeMultiplier = EloEngine.GetModeMultiplier(format, ascent, route),
                AntiBoostWeight = 1.0,
                IsPlacement = rec.TotalGames < EloEngine.PlacementMatchesCount,
                OldTierFull = TierCatalog.GetTierName(rec.Elo),
                NewTierFull = TierCatalog.GetTierName(rec.Elo),
                AntiBoostNote = reason,
                Void = true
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

    // 顶层对局协调器 (< 250 行核心逻辑):
    //  - 面板偏好 (PreferredFormat/PreferredAscent/PreferredIsRated) 留在本层
    //  - 全局后台任务 (队列心跳/延迟退房) 留在本层 TickGlobalServices
    //  - 单局 30+ 状态全部封装进 MatchSession, 每局 new, 结束置 null, 零残留风险
    public sealed class MatchCoordinator : IDisposable
    {
        // 顶层单例 (供 Patches 静态闸门与 UI 访问)
        private static MatchCoordinator _instance;
        public static MatchCoordinator Instance { get { return _instance; } }

        public readonly IRankedPeakGateway Gateway;
        public readonly LobbyMatchmaker Matchmaker;
        public readonly HandshakeNegotiator Handshake;
        public readonly RerollVoteManager Reroll;
        public readonly ConnectivityGuardian Guardian;
        public readonly MatchSettlementService Settlement;
        public readonly PlayerProfileBridge Profile;

        // 天梯同步服务引用 (结算上报用; 由 Boot 装配时注入)
        public LadderSyncService Ladder { get; set; }

        // 面板选择意图值: 与"当前房间赛制"分离, 避免对局结束后 Selection 被静默丢弃
        private PcsrRuleFormat _preferredFormat = PcsrRuleFormat.StandardAllPeak;
        private int _preferredAscent = 0;
        private bool _preferredIsRated = true;

        private MatchSession _currentSession;
        private readonly SessionPhaseMachine _phaseMachine;
        private bool _raceEventsHooked;

        public MatchCoordinator(IRankedPeakGateway gateway, PlayerProfileBridge profile)
        {
            _instance = this;
            Gateway = gateway;
            Profile = profile;
            Matchmaker = new LobbyMatchmaker(gateway, this);
            Handshake = new HandshakeNegotiator(gateway, this);
            Reroll = new RerollVoteManager(gateway, this);
            Guardian = new ConnectivityGuardian(gateway, this);
            Settlement = new MatchSettlementService(gateway, this);
            _phaseMachine = new SessionPhaseMachine(new IdlePhase());
            _phaseMachine.Register(CsMatchState.SearchingLobby, new SearchingPhase(this));
            _phaseMachine.Register(CsMatchState.WaitingOpponent, new WaitingPhase(this));
            _phaseMachine.Register(CsMatchState.LoadingLevel, new LoadingPhase(this));

            HookRaceEvents();

            // Gateway 需要知道当前会话赛制来编码房间魔数
            gateway.CoordinatorFormat = delegate
            {
                MatchSession s = _currentSession;
                return s != null ? s.Format : _preferredFormat;
            };

            // 计分属性同样编入魔数
            gateway.CoordinatorRated = delegate
            {
                MatchSession s = _currentSession;
                return s != null ? s.IsRatedMatch : _preferredIsRated;
            };
        }

        private void HookRaceEvents()
        {
            if (_raceEventsHooked) return;
            _raceEventsHooked = true;
            Gateway.RaceUpdated += OnRaceUpdated;
            Gateway.ChatEntryReceived += OnLiveChatReceived;
        }

        public void Dispose()
        {
            if (_raceEventsHooked)
            {
                _raceEventsHooked = false;
                Gateway.RaceUpdated -= OnRaceUpdated;
                Gateway.ChatEntryReceived -= OnLiveChatReceived;
            }
            if (ReferenceEquals(_instance, this)) _instance = null;
        }

        // ===== 静态闸门 (护栏 2): 补丁判定当前是否 PCSR 对局的唯一入口 =====
        //
        // 语义拆分说明:
        //   IsCurrentPeakCsrMatch  = "这是一个有对手、会产生 ELO 的排位对局"
        //                            -> 胜负仲裁 / 登顶后回主菜单 / 战报 用它
        //   IsCurrentCsrRun        = "这是一个 PCSR 赛制下的爬图过程" (含练习)
        //                            -> 分段采集用它, 练习局也必须采到分段
        public static bool IsCurrentPeakCsrMatch()
        {
            MatchCoordinator mc = _instance;
            if (mc == null) return false;
            // 练习局永远不会被当作排位对局
            if (PracticeRunFlag.IsActive) return false;
            MatchSession s = mc._currentSession;
            if (s == null) return false;
            // 不在这里排除 Finished
            if (s.State == CsMatchState.SearchingLobby || s.State == CsMatchState.WaitingOpponent) return false;
            try
            {
                RaceInfo race = mc.Gateway.CurrentRace;
                if (race == null && s.State != CsMatchState.Finished)
                {
                    // LastFinishedRace 只在"仍在对局阶段"作为兜底;
                    // 已结算后回主菜单时不拿它冒充在局
                    race = mc.Gateway.LastFinishedRace;
                }
                if (race != null && RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs)) return true;
            }
            catch
            {
            }
            // 兜底: 状态机已在 PCSR 对局中且持有 PCSR 房间码
            return !string.IsNullOrEmpty(s.InviteCode);
        }

        // 分段采集专用闸门: 练习局也要采集 (需求 1: 练习时一切照常计算)
        public static bool IsCurrentCsrRun()
        {
            if (PracticeRunFlag.IsActive) return true;
            return IsCurrentPeakCsrMatch();
        }

        // ===== 换图流程锁 =====
        private float _rerollLockUntil = -1f;
        // 内部重开自用的闸门: 换图自身要调 ReturnToMainMenu -> LeaveMatch
        private bool _internalRematchTeardown;

        // 换图重开自身走收尾链路时临时放行流程锁
        public void BeginInternalRematchTeardown()
        {
            _internalRematchTeardown = true;
        }

        public void EndInternalRematchTeardown()
        {
            _internalRematchTeardown = false;
        }

        // 投票期间或回城重开期间为 true
        public bool RerollFlowLocked
        {
            get
            {
                MatchSession s = _currentSession;
                if (s != null)
                {
                    if (s.MyRerollVoteActive || s.OppRerollVoteActive) return true;
                    if (s.RerollRematchArmed) return true;
                }
                return _rerollLockUntil > 0f && Time.realtimeSinceStartup < _rerollLockUntil;
            }
        }

        // 换图重开正在等待"撞回原对手": 这一状态下的自动排队必须放行
        public bool HasRematchExpectation
        {
            get
            {
                if (string.IsNullOrEmpty(_rematchExpectSteamId)) return false;
                if (_rematchExpectUntil > 0f && Time.realtimeSinceStartup > _rematchExpectUntil) return false;
                return true;
            }
        }

        // 由 RerollVoteManager 在"发起投票/收到投票"时调用, 覆盖 30 秒投票期
        public void LockRerollFlow(float seconds)
        {
            if (seconds <= 0f) return;
            float until = Time.realtimeSinceStartup + seconds;
            if (until > _rerollLockUntil) _rerollLockUntil = until;
        }

        private void ClearRerollFlowLock()
        {
            _rerollLockUntil = -1f;
        }

        // 拦截换图期间的流程变更, 返回 true 表示已拦下
        //
        // 面板每次重绘都可能走一遍 setter, 提示必须节流, 否则聊天框会被同一条刷屏
        private float _nextRerollLockHintAt;

        private bool BlockedByRerollFlow(string what)
        {
            if (!RerollFlowLocked) return false;
            if (Time.realtimeSinceStartup >= _nextRerollLockHintAt)
            {
                _nextRerollLockHintAt = Time.realtimeSinceStartup + 3f;
                string reason = CsrLoc.T("status.reroll_locked_flow");
                PublishIdleStatus(reason);
                try { Gateway.PushSystemChat(reason); } catch { }
            }
            PcsrLog.LogWarning("[PeakCSR] 换图流程进行中，已拒绝 " + what + "。");
            return true;
        }

        // ===== 面板偏好 =====
        // 每个赛制各自记住最后选的难度, 来回切赛制不会被强行重置
        // 下标 = PcsrRuleFormat, 初值取各赛制默认档
        private readonly int[] _ascentPerFormat = new int[]
        {
            AscentBounds.GetDefault(PcsrRuleFormat.StandardAllPeak),
            AscentBounds.GetDefault(PcsrRuleFormat.HardcoreAscent4),
            AscentBounds.GetDefault(PcsrRuleFormat.BiomeSprint)
        };

        // 切换赛制: 当前难度仍在新区间内就保留, 否则恢复该赛制上次记住的档位
        private void ApplyFormat(PcsrRuleFormat format)
        {
            if (_preferredFormat == format)
            {
                _preferredAscent = NormalizeAscent(format, _preferredAscent);
                return;
            }

            int leaving = AscentBounds.FormatIndex(_preferredFormat);
            if (leaving >= 0) _ascentPerFormat[leaving] = _preferredAscent;

            _preferredFormat = format;

            int idx = AscentBounds.FormatIndex(format);
            int remembered = idx >= 0 ? _ascentPerFormat[idx] : AscentBounds.GetDefault(format);
            _preferredAscent = NormalizeAscent(format, remembered);

            if (idx >= 0) _ascentPerFormat[idx] = _preferredAscent;
        }

        // 设置难度: 一律收敛到当前赛制的合法区间
        private void ApplyAscent(int ascent)
        {
            _preferredAscent = NormalizeAscent(_preferredFormat, ascent);
            int idx = AscentBounds.FormatIndex(_preferredFormat);
            if (idx >= 0) _ascentPerFormat[idx] = _preferredAscent;
        }

        // 未知赛制不能沿用完整区间的兜底分支, 直接回落到默认档
        private static int NormalizeAscent(PcsrRuleFormat format, int ascent)
        {
            if (!AscentBounds.IsKnownFormat(format)) return AscentBounds.GetDefault(format);
            return AscentBounds.Clamp(format, ascent);
        }

        // UI 已经把按钮置灰, 这里再兜一层,
        // 防止任何其它调用方绕过 UI 把偏好改掉
        private bool BlockedByActiveQueue(string what)
        {
            MatchSession s = _currentSession;
            if (s == null) return false;
            if (s.State != CsMatchState.SearchingLobby && s.State != CsMatchState.WaitingOpponent) return false;
            PcsrLog.LogInfo("[PeakCSR] 匹配进行中，已忽略 " + what + " 的切换请求。");
            return true;
        }

        public PcsrRuleFormat PreferredFormat
        {
            get { return _preferredFormat; }
            set
            {
                if (value != _preferredFormat)
                {
                    if (BlockedByRerollFlow("切换赛制")) return;
                    if (BlockedByActiveQueue("切换赛制")) return;
                }
                ApplyFormat(value);
            }
        }

        public int PreferredAscent
        {
            get { return _preferredAscent; }
            set
            {
                if (value != _preferredAscent)
                {
                    if (BlockedByRerollFlow("切换难度")) return;
                    if (BlockedByActiveQueue("切换难度")) return;
                }
                ApplyAscent(value);
            }
        }

        public bool PreferredIsRated
        {
            get { return _preferredIsRated; }
            set
            {
                if (value != _preferredIsRated)
                {
                    if (BlockedByRerollFlow("切换计分模式")) return;
                    if (BlockedByActiveQueue("切换计分模式")) return;
                }
                _preferredIsRated = value;
            }
        }

        // UI 兼容外观: Selected* 永远读写偏好值 (旧行为: Idle 才同步到房间值, 新架构里房间值在 Session 内)
        public PcsrRuleFormat SelectedFormat
        {
            get { return _preferredFormat; }
            set { PreferredFormat = value; }
        }

        public int SelectedAscent
        {
            get { return _preferredAscent; }
            set { PreferredAscent = value; }
        }

        public bool IsRatedMatch
        {
            get { return _preferredIsRated; }
            set { PreferredIsRated = value; }
        }

        // ===== UI 只读视图 =====
        public MatchSession CurrentSession { get { return _currentSession; } }

        public CsMatchState State
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null ? s.State : CsMatchState.Idle;
            }
        }

        public string StatusMessage
        {
            get
            {
                MatchSession s = _currentSession;
                if (s == null)
                {
                    // Idle: 优先展示最后一条错误/提示, 无则回退"准备就绪"
                    return string.IsNullOrEmpty(_idleStatusMessage)
                        ? CsrLoc.T("status.ready")
                        : _idleStatusMessage;
                }
                if (string.IsNullOrEmpty(s.StatusMessage))
                {
                    return CsrLoc.T("status.ready");
                }
                return s.StatusMessage;
            }
        }

        public CsrQueueStats QueueStats { get { return Matchmaker.QueueStats; } }

        // 在线状态上报服务 (由 Boot 注入; 未注入时面板走本地兜底)
        public CloudPresenceService Presence { get; set; }

        public string GetCurrentFormatDisplayName()
        {
            return MatchNaming.GetFormatDisplayName(PreferredFormat, PreferredAscent);
        }

        public float QueueElapsedSeconds
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null ? s.QueueElapsedSeconds : 0f;
            }
        }

        public float RerollVoteRemainingSeconds
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null ? s.RerollVoteRemainingSeconds : 0;
            }
        }

        // 换图投票是否已解锁 (双方进图 + 开赛满 15 秒)
        public bool CanInitiateReroll
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null && s.CanInitiateReroll;
            }
        }

        public int RerollUnlockRemainingSeconds
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null ? s.RerollUnlockRemainingSeconds : 0;
            }
        }

        // 对局过程中收起窗口用 (原 OnMatchStateChanged 读取的派生状态)
        public bool IsInGamePhase
        {
            get
            {
                MatchSession s = _currentSession;
                return s != null
                    && (s.State == CsMatchState.LoadingLevel || s.State == CsMatchState.Countdown || s.State == CsMatchState.Running);
            }
        }

        // ===== 公共 API (UI 命令入口) =====

        // 1. 一键搜索同赛制公开 1v1 房间，若无则创建带专属魔数与规则的排位房
        public void Queue1v1()
        {
            if (Gateway.ServiceAvailable == false)
            {
                PublishIdleStatus(CsrLoc.T("status.not_ready"));
                return;
            }
            // 换图重开的自动重排必须放行: 那是流程自身的一步
            bool rematchRequeue = _internalRematchTeardown || HasRematchExpectation;
            if (!rematchRequeue && BlockedByRerollFlow("发起匹配")) return;
            // 观战态 / 已有在局: 一律不许再发起匹配
            if (BlockedBySpectatingOrInMatch()) return;
            // 版本过低直接拦在排队前: 让玩家先更新, 而不是进房才发现打不了
            if (BlockedByOutdatedVersion()) return;
            // 模组门禁: 只有计分排队才拦, 非计分房放行
            bool ratedQueue = _preferredIsRated;
            if (BlockedByUnallowedMods(ratedQueue)) return;
            // 场景闸门: 停在原版的 Level_* 里排队会让本局无法重载到新图
            if (BlockedByForeignScene()) return;

            StartNewSession(_preferredFormat, _preferredAscent, _preferredIsRated, strictRuleset: true);
            MatchSession s = _currentSession;
            s.State = CsMatchState.SearchingLobby;
            s.PendingFormat = _preferredFormat;
            s.PendingAscent = _preferredAscent;
            s.StatusMessage = CsrLoc.T("status.searching", GetCurrentFormatDisplayName(), CsrFormat.FormatElapsed(0f));
            PcsrLog.LogInfo("[PeakCSR] 开始搜索 PCSR 1v1 排位队列，当前赛制: " + GetCurrentFormatDisplayName());
            NotifyStateChanged();

            Matchmaker.TickQueuePoll(s);
        }

        // 2. 创建私密好友 1v1 房间, 私密房一律不计分
        public void CreatePrivate1v1Room()
        {
            if (Gateway.ServiceAvailable == false)
            {
                PublishIdleStatus(CsrLoc.T("status.not_ready"));
                return;
            }
            if (BlockedByRerollFlow("创建私房")) return;
            if (BlockedByOutdatedVersion()) return;
            if (BlockedByForeignScene()) return;

            StartNewSession(_preferredFormat, _preferredAscent, rated: false, strictRuleset: false);
            Matchmaker.CreateNew1v1Lobby(_currentSession, isPublicLobby: false);
        }

        // 3. 通过好友分享的房间邀请码直接加入 1v1 房间
        public void JoinByInviteCode(string code)
        {
            if (Gateway.ServiceAvailable == false)
            {
                PublishIdleStatus(CsrLoc.T("status.not_ready"));
                return;
            }
            if (BlockedByRerollFlow("邀请码加入")) return;
            if (BlockedByOutdatedVersion()) return;
            // 邀请码进入的房可能是计分房: 按当前计分偏好判定
            if (BlockedByUnallowedMods(_preferredIsRated)) return;
            if (BlockedByForeignScene()) return;

            string cleanCode = PcsrProtocol.SanitizeRoomCode(code);
            if (string.IsNullOrEmpty(cleanCode))
            {
                PublishIdleStatus(CsrLoc.T("status.code_empty"));
                return;
            }

            StartNewSession(_preferredFormat, _preferredAscent, _preferredIsRated, strictRuleset: false);
            MatchSession s = _currentSession;
            s.StatusMessage = CsrLoc.T("status.joining_code", cleanCode);
            PcsrLog.LogInfo("[PeakCSR] 正在通过邀请码加入 1v1 房间: " + cleanCode);
            NotifyStateChanged();

            Gateway.JoinRace(cleanCode, race => OnRaceJoined(s, race), err => Matchmaker.OnLobbyError(s, err));
        }

        // ===== 练习模式交棒入口 =====
        //
        // 练习期间后台探针命中后, 由 PracticeOrchestrator 回调到这里:
        // 复用排位那条已经打磨过的 join -> 握手 -> 5 秒倒计时 -> 载图链路
        // 调用前 Photon 必须已恢复在线, 且玩家已回到主菜单。
        //
        // onResult: 必须且只会被调用一次。
        //   true  = join 真的成功, 排位链路已接管
        //   false = 当场拒绝或 join 失败, 携带可展示原因, 由练习侧回退
        public bool BeginMatchFromPractice(string inviteCode, System.Action<bool, string> onResult)
        {
            System.Action<bool, string> report = OnceResult(onResult);

            string cleanCode = PcsrProtocol.SanitizeRoomCode(inviteCode);
            if (string.IsNullOrEmpty(cleanCode))
            {
                PublishIdleStatus(CsrLoc.T("status.code_empty"));
                report(false, CsrLoc.T("status.code_empty"));
                return false;
            }

            if (Gateway.ServiceAvailable == false)
            {
                PublishIdleStatus(CsrLoc.T("status.not_ready"));
                report(false, CsrLoc.T("status.not_ready"));
                return false;
            }

            // 交棒接续的恒为计分对局, 门禁必须过
            List<ModViolation> violations;
            if (ModGateService.HasConfirmedViolations(out violations))
            {
                string detail = ModSetGuard.Describe(violations, 3);
                string reason = CsrLoc.T("status.mod_block", detail);
                PublishIdleStatus(reason);
                PcsrLog.LogWarning("[PeakCSR] 模组门禁拦截练习交棒: " + detail);
                report(false, reason);
                return false;
            }

            // 残留会话先彻底收干净 (练习期间理论上不会有, 但换图/异常退出的补做路径要稳)
            if (_currentSession != null)
            {
                TearDownSession("practice_handoff");
            }

            PcsrLog.LogInfo("[PeakCSR] 练习模式交棒: 接续加入房间 [" + cleanCode + "]。");
            // 交棒接续的是真排位对局, 一律按计分处理
            StartNewSession(_preferredFormat, _preferredAscent, true, strictRuleset: false);
            MatchSession s = _currentSession;
            s.PendingFormat = _preferredFormat;
            s.PendingAscent = _preferredAscent;
            s.StatusMessage = CsrLoc.T("status.joining_code", cleanCode);
            s.RoomOpInFlight = true;
            s.RoomOpStartedAt = Time.realtimeSinceStartup;
            NotifyStateChanged();

            Gateway.JoinRace(cleanCode,
                race =>
                {
                    s.RoomOpInFlight = false;
                    s.RoomOpStartedAt = -1f;
                    // 交棒成功: 解冻 RANKED 的退房判定, 让正常的对局收尾逻辑接管
                    PracticeHandoffGuard.EndSwitch();
                    OnRaceJoined(s, race);
                    // 幽灵房/赛制不一致会在 OnRaceJoined 里当场拆掉会话,
                    // 这里必须复查: 会话没了就等于没接管成功
                    if (ReferenceEquals(_currentSession, s) && s.State != CsMatchState.Idle)
                    {
                        report(true, "");
                    }
                    else
                    {
                        PcsrLog.LogWarning("[PeakCSR] 练习交棒后被幽灵房/赛制校验拒绝。");
                        report(false, string.IsNullOrEmpty(_idleStatusMessage)
                            ? CsrLoc.T("status.ghost_room_skipped")
                            : _idleStatusMessage);
                    }
                },
                err =>
                {
                    s.RoomOpInFlight = false;
                    s.RoomOpStartedAt = -1f;
                    PracticeHandoffGuard.EndSwitch();
                    PcsrLog.LogWarning("[PeakCSR] 练习交棒加入失败: " + err);
                    TearDownSession("practice_join_failed");
                    PublishIdleStatus(CsrLoc.T("practice.status.handoff_join_failed", err ?? ""));
                    report(false, err ?? "");
                });
            return true;
        }

        // 结果回调只允许生效一次: 成功/失败回调都可能被重入
        private static System.Action<bool, string> OnceResult(System.Action<bool, string> onResult)
        {
            bool fired = false;
            return delegate (bool ok, string err)
            {
                if (fired) return;
                fired = true;
                if (onResult == null) return;
                try { onResult(ok, err); }
                catch (Exception ex) { PcsrLog.LogWarning("[PeakCSR] 交棒结果回调异常: " + ex.Message); }
            };
        }

        public void InitiateRerollVote()
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            // 已进入换图收尾流程: 不再接受新的投票
            if (s.RerollRematchArmed) return;
            if (!s.CanInitiateReroll)
            {
                // 门槛未到: 给一条可读回执, 而不是点了没反应
                int remain = s.RerollUnlockRemainingSeconds;
                Gateway.PushSystemChat(remain > 0
                    ? CsrLoc.T("chat.reroll.too_early", remain)
                    : CsrLoc.T("chat.reroll.not_running"));
                return;
            }
            Reroll.InitiateVote(s);
        }

        public void RespondRerollVote(bool accept)
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            Reroll.RespondVote(s, accept);
        }

        // 主动退出宣告 (ESC -> 返回主菜单)
        //
        // 不做任何广播的情况 (保持现状):
        //   1) 本局已出结论/已作废 -> 退出只是正常收尾, 不是认输
        //   2) 我方已登顶完赛 -> 那是正常完赛离场
        //   3) 还没真正开打 (建房/等人) -> 谈不上认输
        public void AnnounceVoluntaryLeave()
        {
            MatchSession s = _currentSession;
            // 没有会话时人可能仍在 PCSR 房里 (旧版客户端的房/本机丢会话)
            // 对手同样在等同一条 LEAVE, 必须照样广播
            if (s == null)
            {
                AnnounceLeaveWithoutSession();
                return;
            }
            if (s.State == CsMatchState.Finished) return;
            if (s.MatchVoided || s.VoidSubmitted || s.OutcomeDecided) return;
            if (s.SelfPeakMs > 0) return;   // 我已登顶: 正常完赛, 不是认输
            if (s.State != CsMatchState.Running
                && s.State != CsMatchState.Countdown
                && s.State != CsMatchState.LoadingLevel) return;

            bool sent = false;
            try
            {
                sent = Gateway.SendChat(PcsrProtocol.EncodeLeave());
            }
            catch
            {
            }
            PcsrLog.LogInfo("[PeakCSR] 本机主动退出对局 (ESC 返回主菜单)，已向对手广播 LEAVE 宣告: " + (sent ? "成功" : "未送达"));

            // 关键: 本地必须按"判负"结算, 绝不能走随后 OnLeftMatchScene 的作废路径
            if (Settlement.ConcludeLocalLoss(s, CsrLoc.T("status.loss.quit")))
            {
                PcsrLog.LogInfo("[PeakCSR] 主动退出已按判负结算。");
            }
        }

        // 无会话下的退出宣告: 只广播, 不结算
        private void AnnounceLeaveWithoutSession()
        {
            try
            {
                RaceInfo race = Gateway.CurrentRace;
                if (race == null) return;
                if (!RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs)) return;
                string st = race.Status ?? "";
                if (st != "running" && st != "countdown" && st != "loading") return;

                bool sent = Gateway.SendChat(PcsrProtocol.EncodeLeave());
                PcsrLog.LogInfo("[PeakCSR] 无会话但在 PCSR 房内退出, 已广播 LEAVE: "
                    + (sent ? "成功" : "未送达"));
            }
            catch
            {
            }
        }

        public void ForfeitMatch()
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            // 换图流程锁: 投票/回城期间不接受投降
            if (BlockedByRerollFlow("投降")) return;
            if (s.State == CsMatchState.Idle || s.State == CsMatchState.SearchingLobby || s.State == CsMatchState.Finished) return;

            if (s.State == CsMatchState.WaitingOpponent)
            {
                LeaveMatch();
                return;
            }

            // 主动通知对手我方投降, 免得对方只能等轮询 DNF
            try
            {
                Gateway.SendChat(PcsrProtocol.EncodeForfeit());
            }
            catch
            {
            }

            if (Gateway.InRace)
            {
                RaceInfo race = Gateway.CurrentRace;
                if (race != null && race.Status == "running")
                {
                    Gateway.Forfeit();
                }
                else
                {
                    if (Gateway.TimerState == RankedPeak.Timer.TimerState.Running)
                    {
                        try { RankedPeak.Timer.RaceTimer.Instance.AbortRun(); } catch { }
                    }
                    Gateway.LeaveRace();
                }
            }

            Gateway.PushSystemChat(CsrLoc.T("chat.forfeit.self"));
            Settlement.ConcludeMatch(s, false, CsrLoc.T("status.loss.forfeit"));
        }

        public void LeaveMatch()
        {
            MatchSession s = _currentSession;
            // 换图流程锁: 内部重开 (换图自己要走这条) 放行, 玩家手动取消则拦下
            if (!_internalRematchTeardown && BlockedByRerollFlow("取消匹配/离开房间")) return;
            // 串行化: 若已有过渡动作在飞 (加入/退房/换房), 先等它结束, 避免 join 与 leave 响应乱序互相覆盖
            if (s != null && s.TransitionInFlight && Time.realtimeSinceStartup < s.TransitionDeadline)
            {
                // 记下离开意图
                s.PendingLeaveRequest = true;
                s.StatusMessage = CsrLoc.T("status.leaving");
                s.Notify();
                return;
            }

            // 取消等待中的公开房时先置私密
            if (s != null && s.State == CsMatchState.WaitingOpponent && Gateway.IsHost)
            {
                try
                {
                    Gateway.SetPublic(false, err =>
                    {
                        PcsrLog.LogInfo("[PeakCSR] 取消匹配: 公开房已置为私密 " + err);
                    });
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 取消匹配时置私密失败: " + ex.Message);
                }
            }

            if (Gateway.InRace || Gateway.RaceIsOver)
            {
                Gateway.LeaveRace();
            }
            TearDownSession("leave");
            PublishIdleStatus(CsrLoc.T("status.ready"));
            PcsrLog.LogInfo("[PeakCSR] 已离开排位房间并返回待机状态。");
            NotifyStateChanged();
        }

        // ===== 顶层协调逻辑 =====

        private void StartNewSession(PcsrRuleFormat format, int ascent, bool rated, bool strictRuleset)
        {
            // 旧会话还挂着"过渡中被延后的离开请求"时, 先把旧房真的退掉
            FlushPendingLeaveBeforeNewSession();

            // 每次开启新匹配直接 new 会话, 旧会话对象整个丢弃 (零残留风险)
            // 难度按赛制区间收敛: 防止外部调用方 (存档/旧版本兼容) 带进非法组合
            ClearIdleStatus();
            MarkQueueIntent();
            int safeAscent = AscentBounds.IsKnownFormat(format)
                ? AscentBounds.Clamp(format, ascent)
                : AscentBounds.GetDefault(format);
            _currentSession = new MatchSession(Gateway, format, safeAscent, rated,
                Time.realtimeSinceStartup, NotifyStateChanged);
            _currentSession.StrictRulesetJoin = strictRuleset;
            _currentSession.PendingFormat = format;
            _currentSession.PendingAscent = safeAscent;
            // 换图重开: 把跨会话的"期望对手"落到新会话上, 由握手分支事后校验
            if (TryTakeRematchExpectation(format, safeAscent, rated, _currentSession))
            {
                PcsrLog.LogInfo("[PeakCSR] 换图重开: 本次匹配期望对手 "
                    + PcsrDisplayName.ForLog(_currentSession.ExpectedOpponentSteamId, "") + "。");
            }
            // 开新局前重置进度修正状态、分段采集游标与原版分段兜底
            ProgressMonotonicState.Reset();
            SplitCapturePatch.ResetTracking();
            // 漏洞特征清单按局隔离: 这是权威重置点, 上一局命中不能带进新一局
            ExploitGuard.Reset();
            // 道具观测样本同样按局隔离
            ItemSpawnAudit.Reset();
            // 已消耗实例台账同样按局清空: 上一局的终结 guid 不能影响新一局重开的同一套物品
            ConsumedItemLedger.Reset();
            Gateway.ClearLiveSplits();
        }

        // ===== 换图重开: 跨会话的期望对手 =====
        private string _rematchExpectSteamId = "";
        private PcsrRuleFormat _rematchExpectFormat;
        private int _rematchExpectAscent;
        private bool _rematchExpectRated;
        private float _rematchExpectUntil = -1f;

        // 双方同意换图时调用: 记下期望对手, 并开一个有限窗口
        public void ArmRematchExpectation(string opponentSteamId, PcsrRuleFormat format, int ascent, bool rated)
        {
            if (string.IsNullOrEmpty(opponentSteamId))
            {
                PcsrLog.LogInfo("[PeakCSR] 换图重开: 对手 SteamId 未知，本次按普通匹配处理。");
                _rematchExpectSteamId = "";
                _rematchExpectUntil = -1f;
                return;
            }
            _rematchExpectSteamId = opponentSteamId;
            _rematchExpectFormat = format;
            _rematchExpectAscent = ascent;
            _rematchExpectRated = rated;
            _rematchExpectUntil = Time.realtimeSinceStartup + MatchSession.RematchExpectWindowSeconds;
        }

        // 期望对手不符: 退掉当前房间并回到搜索队列, 让下一次轮询重新找房
        private void DropMismatchedRematchRoom(MatchSession session)
        {
            if (session == null) return;
            if (!ReferenceEquals(session, _currentSession)) return;

            session.StatusMessage = CsrLoc.T("status.reroll_mismatch_requeue");
            Gateway.PushSystemChat(CsrLoc.T("chat.reroll.mismatch_requeue"));
            try
            {
                if (Gateway.InRace || Gateway.RaceIsOver) Gateway.LeaveRace();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 换图重开退房失败 (可忽略): " + ex.Message);
            }

            session.OpponentSteamId = "";
            session.OpponentName = "";
            session.OpponentVerified = false;
            session.HandshakeAcked = false;
            session.InviteCode = "";
            session.StartCountdownUntil = -1f;
            session.HostStartRequested = false;
            session.State = CsMatchState.SearchingLobby;
            session.NextLobbyPollTime = 0f;
            session.Notify();
        }

        // 新会话建立时取用: 命中即写入 ExpectedOpponentSteamId, 并消耗掉这份期望
        private bool TryTakeRematchExpectation(PcsrRuleFormat format, int ascent, bool rated, MatchSession session)
        {
            if (session == null) return false;
            if (string.IsNullOrEmpty(_rematchExpectSteamId)) return false;
            if (_rematchExpectUntil > 0f && Time.realtimeSinceStartup > _rematchExpectUntil)
            {
                PcsrLog.LogInfo("[PeakCSR] 换图重开的期望对手已过期，按普通匹配处理。");
                _rematchExpectSteamId = "";
                _rematchExpectUntil = -1f;
                return false;
            }
            // 赛制/难度/计分变了就不再约束: 玩家中途改了偏好, 说明他不在乎对手是谁
            if (format != _rematchExpectFormat || ascent != _rematchExpectAscent || rated != _rematchExpectRated)
            {
                PcsrLog.LogInfo("[PeakCSR] 赛制已变更，换图重开的期望对手不再生效。");
                _rematchExpectSteamId = "";
                _rematchExpectUntil = -1f;
                return false;
            }
            session.ExpectedOpponentSteamId = _rematchExpectSteamId;
            _rematchExpectSteamId = "";
            _rematchExpectUntil = -1f;
            return true;
        }

        // 握手拿到对手后的身份校验: 返回 true 表示对手不符, 本机应退房重排
        public bool RejectMismatchedOpponent(MatchSession session, string opponentSteamId)
        {
            if (session == null) return false;
            if (string.IsNullOrEmpty(session.ExpectedOpponentSteamId)) return false;
            if (string.IsNullOrEmpty(opponentSteamId)) return false;
            if (string.Equals(opponentSteamId, session.ExpectedOpponentSteamId, StringComparison.Ordinal))
            {
                PcsrLog.LogInfo("[PeakCSR] 换图重开成功: 已重新匹配到原对手。");
                session.ExpectedOpponentSteamId = "";
                // 约束已达成: 立刻解除流程锁, 恢复正常操作
                ClearRerollFlowLock();
                return false;
            }

            session.RematchMismatchDrops++;
            if (session.RematchMismatchDrops > MatchSession.MaxRematchMismatchDrops)
            {
                PcsrLog.LogWarning("[PeakCSR] 换图重开已放弃 " + MatchSession.MaxRematchMismatchDrops
                    + " 次不符的对手，解除约束按普通匹配继续。");
                session.ExpectedOpponentSteamId = "";
                _rematchExpectSteamId = "";
                _rematchExpectUntil = -1f;
                ClearRerollFlowLock();
                return false;
            }

            PcsrLog.LogWarning("[PeakCSR] 换图重开: 本次撞到的不是原对手 (期望 "
                + PcsrDisplayName.ForLog(session.ExpectedOpponentSteamId, "")
                + ", 实际 " + PcsrDisplayName.ForLog(opponentSteamId, "")
                + ")，退房重排 (第 " + session.RematchMismatchDrops
                + "/" + MatchSession.MaxRematchMismatchDrops + " 次)。");
            return true;
        }

        // 开新会话前补做被延后的离开: 只在过渡已经结束时才动网关,
        // 仍在过渡中则保持原样 (让 Tick 里的延迟执行逻辑接手)
        private void FlushPendingLeaveBeforeNewSession()
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            if (!s.PendingLeaveRequest) return;
            if (s.TransitionInFlight && Time.realtimeSinceStartup < s.TransitionDeadline) return;

            s.PendingLeaveRequest = false;
            s.TransitionInFlight = false;
            try
            {
                if (Gateway.InRace || Gateway.RaceIsOver) Gateway.LeaveRace();
            }
            catch
            {
            }
            PcsrLog.LogInfo("[PeakCSR] 开新匹配前补做被延后的离开请求。");
        }

        // 离开房间时直接置 null: 单局状态随对象一起蒸发
        // reason 时的最后一条文案保留给 UI: 置 null 前先写入 _idleStatusMessage,
        // 否则"赛制不一致/环境不一致"等错误提示会跟着会话对象一起蒸发。
        public void TearDownSession(string reason)
        {
            MatchSession s = _currentSession;
            if (s != null)
            {
                // 兜底: 会话一旦销毁, 观察窗与所有结算路径都会跟着失效
                // 因此只要这一局真的开打过却还没结论, 先当场给出结论再拆
                try
                {
                    if (s.EnteredMatchSceneOnce
                        && s.State != CsMatchState.Finished
                        && !s.VoidSubmitted
                        && !s.SwitchingRerollRoom
                        && !s.RerollMigrating)
                    {
                        PcsrLog.LogWarning("[PeakCSR] 销毁会话前检测到未结算对局 (" + reason + ")，先补做结算。");
                        // 只有确定阵亡才判负, 其余一律作废 (不计分)
                        if (s.SelfDiedConcluded)
                        {
                            Settlement.ConcludeLocalLoss(s, CsrLoc.T("status.loss.dnf"));
                        }
                        else if (IsLocalPlayerDeadInGame())
                        {
                            Settlement.ConcludeSelfDeath(s);
                        }
                        else
                        {
                            Settlement.ConcludeVoid(s, CsrLoc.T("status.void_left_map"));
                        }
                    }
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 拆会话前补结算失败: " + ex.Message);
                }

                _idleStatusMessage = s.StatusMessage;
                s.Splits.Clear();
            }
            _currentSession = null;
            // 会话销毁 = 不再排队/不再对局: 立刻主动下线
            if (Presence != null) Presence.ReportOffline();
        }

        // 排队前置版本拦截: 版本过低时给出提示并返回 true
        private bool BlockedByOutdatedVersion()
        {
            LadderSyncService ladder = Ladder;
            if (ladder == null) return false;
            string reason = ladder.BlockReasonForQueue();
            if (string.IsNullOrEmpty(reason)) return false;
            PublishIdleStatus(reason);
            PcsrLog.LogWarning("[PeakCSR] 版本过低，已阻止联机: " + reason);
            return true;
        }

        // 排队前置"观战/在局"门禁
        private bool BlockedBySpectatingOrInMatch()
        {
            try
            {
                MatchSession cur = _currentSession;

                // 同一进程同时只能有一局: 本机会话已在实打实的对局阶段就不要再开新的
                // 这一条比观战判定更硬, 先判它: 正在跑图的会话绝不允许被新匹配顶掉
                if (cur != null
                    && (cur.State == CsMatchState.LoadingLevel
                        || cur.State == CsMatchState.Countdown
                        || cur.State == CsMatchState.Running))
                {
                    string reason = CsrLoc.T("status.blocked_in_match");
                    PublishIdleStatus(reason);
                    PcsrLog.LogWarning("[PeakCSR] 排队前检测到本机已有进行中的对局 (状态 " + cur.State
                        + "，房间=" + cur.InviteCode + ")，已拒绝本次排队。");
                    return true;
                }

                // 纯观战 / 旁观别人的局: 本机没有参赛资格
                //
                // 例外: 自己那一局已经结算完 (Finished), 只是跑完顺手转了观战,
                // 这时点"再来一局"放行, 否则玩家会被自己的观战态锁死
                if (PcsrLiveRaceGate.IsWatchingOthers()
                    && !(cur != null && cur.State == CsMatchState.Finished))
                {
                    string reason = CsrLoc.T("status.blocked_spectating");
                    PublishIdleStatus(reason);
                    PcsrLog.LogWarning("[PeakCSR] 排队前检测到本机正在观战，已拒绝本次排队"
                        + " (观战态不能同时参赛)。");
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                // 判定本身出错时放行: 宁可漏拦一次, 也不要让正常匹配进不去
                PcsrLog.LogWarning("[PeakCSR] 观战/在局闸门判定异常 (放行): " + ex.Message);
                return false;
            }
        }

        // 排队前置场景门禁
        //
        // 处理: 只拒绝这一次排队, 不替玩家退出当前地图
        // 返回 true 表示已拦截, 调用方必须立即返回
        private bool BlockedByForeignScene()
        {
            try
            {
                if (!MatchTeardownService.IsInMatchScene()) return false;
                // 已经在 PCSR 对局里: 这不是"从原版模式偷跑", 交给正常流程
                if (PcsrLiveRaceGate.IsPcsrRoom()) return false;

                string scene = "";
                try { scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? ""; }
                catch { }

                string reason = CsrLoc.T("status.blocked_foreign_scene");
                PublishIdleStatus(reason);
                try { Gateway.PushSystemChat(reason); } catch { }
                PcsrLog.LogWarning("[PeakCSR] 排队前检测到本机仍停留在对局地图场景 [" + scene
                    + "]，已拒绝本次排队。玩家需要自己返回主菜单后再匹配"
                    + " (否则本局无法重载到新地图)。");
                return true;
            }
            catch (Exception ex)
            {
                // 判定本身出错时放行: 宁可漏拦一次, 也不要让正常匹配进不去
                PcsrLog.LogWarning("[PeakCSR] 场景门禁判定异常 (放行): " + ex.Message);
                return false;
            }
        }

        // 排队前置模组门禁: 发现不在白名单的模组时给出提示并返回 true
        private bool BlockedByUnallowedMods(bool rated)
        {
            if (!rated) return false;

            List<ModViolation> violations;
            if (!ModGateService.HasConfirmedViolations(out violations)) return false;

            string detail = ModSetGuard.Describe(violations, 3);
            string reason = CsrLoc.T("status.mod_block", detail);
            PublishIdleStatus(reason);
            PcsrLog.LogWarning("[PeakCSR] 模组门禁拦截排队: " + detail
                + " (已加载 " + ModGateService.LoadedModCount + " 个插件, 违规 " + violations.Count + " 个)");
            return true;
        }

        // Idle 状态下的最后一次可见文案 (错误提示/幽灵房跳过提示等)
        private string _idleStatusMessage = "";

        // 排队/建房意图窗口截止时刻
        private float _queueIntentUntil = -1f;

        // 本机是否已经表达了"要再打一局"的意图, 让观战收尾让位逻辑排除这种情况
        public bool HasPendingMatchIntent()
        {
            MatchSession cur = _currentSession;
            if (cur != null
                && (cur.State == CsMatchState.SearchingLobby || cur.State == CsMatchState.WaitingOpponent))
            {
                return true;
            }
            return _queueIntentUntil > 0f && Time.realtimeSinceStartup < _queueIntentUntil;
        }

        public bool IsWithinQueueIntentWindow
        {
            get
            {
                if (_queueIntentUntil > 0f && Time.realtimeSinceStartup < _queueIntentUntil) return true;
                MatchSession cur = _currentSession;
                if (cur == null) return false;
                return cur.State == CsMatchState.SearchingLobby || cur.State == CsMatchState.WaitingOpponent;
            }
        }

        // 只要发起了排队/建房/进房, 就刷新一次意图窗口
        private void MarkQueueIntent()
        {
            _queueIntentUntil = Time.realtimeSinceStartup + MatchSession.QueueIntentHideSeconds;
        }

        private void PublishIdleStatus(string msg)
        {
            // Idle 状态没有会话容器: 文案存本层, StatusMessage 属性读取时兜底展示
            _idleStatusMessage = msg;
            NotifyStateChanged();
        }

        // 开新会话时清掉上一局的遗留文案, 避免旧错误串台
        private void ClearIdleStatus()
        {
            _idleStatusMessage = "";
        }

        public void NotifyStateChanged()
        {
            // 状态跳变立刻补报一次在线状态, 不等心跳周期
            if (Presence != null) Presence.SyncWithState();
            EventBus.PublishMatchStateChanged();
        }

        // ===== join 结果统一入口 (原 OnRaceJoined 幽灵房/赛制校验逻辑) =====
        public void OnRaceJoined(MatchSession session, RaceInfo race)
        {
            if (race == null) return;
            // 迟到的 join 结果: 玩家已经开了新会话, 旧结果不拿来处理 (幽灵房分支会顺手拆掉新会话)
            if (session != null && !ReferenceEquals(session, _currentSession)) return;

            // 幽灵房防护: 通过大厅/邀请码进来时, 只接受还在 lobby 状态的房间。
            // 掉线遗留的公开房在服务端可能仍是 "1/2 等待中", 只有真正 join 进来才看得到 status,
            // 这一步是最后一道闸: 一旦发现已经开赛就立刻退出, 绝不掺和别人的残局。
            if (!session.IsJoiningOwnActiveRace(race) && race.Status != null && race.Status != "lobby")
            {
                PcsrLog.LogWarning("[PeakCSR] 拒绝加入已开赛的房间 [" + race.InviteCode + "] status=" + race.Status
                    + "，这是掉线残留的幽灵房，立即退出。");
                try { Gateway.LeaveRace(); } catch { }
                TearDownSession("ghost_room");
                PublishIdleStatus(CsrLoc.T("status.ghost_room_skipped"));
                NotifyStateChanged();
                return;
            }

            if (session.StrictRulesetJoin)
            {
                PcsrRuleFormat hostFormat;
                int hostAscent;
                if (RoomMagicCodec.TryDecodeRuleset(race.Ascent, race.Route, out hostFormat, out hostAscent)
                    && (hostFormat != session.PendingFormat || hostAscent != session.PendingAscent))
                {
                    session.StrictRulesetJoin = false;
                    PcsrLog.LogWarning("[PeakCSR] 赛制不一致，退出房间 [" + race.InviteCode + "]: 房主="
                        + MatchNaming.GetFormatDisplayName(hostFormat, hostAscent) + ", 本地="
                        + MatchNaming.GetFormatDisplayName(session.PendingFormat, session.PendingAscent));
                    Gateway.LeaveRace();
                    TearDownSession("ruleset_mismatch");
                    PublishIdleStatus(CsrLoc.T("status.ruleset_mismatch",
                        MatchNaming.GetFormatDisplayName(hostFormat, hostAscent),
                        MatchNaming.GetFormatDisplayName(session.PendingFormat, session.PendingAscent)));
                    NotifyStateChanged();
                    return;
                }
            }
            session.StrictRulesetJoin = false;

            // 房间身份闸门: 非本版本 PCSR 房一律不进
            // 覆盖三条路径: 大厅匹配 / 邀请码 / 练习交棒
            if (!RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs))
            {
                bool legacy = RoomMagicCodec.IsLegacyCsrMagicMs(race.AutoEndMs);
                PcsrLog.LogWarning("[PeakCSR] 拒绝加入非本版本 PCSR 房 [" + race.InviteCode + "] autoEnd="
                    + race.AutoEndMs + (legacy ? " (旧版魔数)" : " (非 PCSR 房)") + "，立即退出。");
                session.StatusMessage = legacy
                    ? CsrLoc.T("status.legacy_room_skipped")
                    : CsrLoc.T("status.non_pcsr_room_skipped");
                try { Gateway.LeaveRace(); } catch { }
                TearDownSession("non_pcsr_room");
                NotifyStateChanged();
                return;
            }

            // 自定义规则闸门: 房间规则不是原版时立刻把本局降为不计分
            ApplyCustomRuleGate(session, race);

            Matchmaker.RegisterRoomEntry(session, race);
            NotifyStateChanged();
        }

        // 房间规则快照 -> 本局计分属性
        public bool ApplyCustomRuleGate(MatchSession session, RaceInfo race)
        {
            if (session == null || race == null) return false;
            if (!CustomRuleGuard.IsDirtyRace(race)) return false;

            string desc = CustomRuleGuard.Describe(race);
            bool turned = session.DowngradeToUnrated(desc);
            if (!turned) return false;

            PcsrLog.LogWarning("[PeakCSR] 房间 [" + race.InviteCode + "] 规则非原版 (" + desc
                + ")，本局强制改为不计分。状态=" + session.State);
            // 提示只在真正发生转变时推一次, 避免每帧刷屏
            Gateway.PushSystemChat(CsrLoc.T("chat.custom_rules.unrated", desc));
            session.StatusMessage = CsrLoc.T("status.custom_rules_unrated");
            NotifyStateChanged();
            return true;
        }

        // 对局中被切出地图场景 (掉线 / 被踢 / 读图失败) 的统一收尾入口
        public void OnLeftMatchScene(string sceneName)
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            // 已经结算过 (含正常完赛) 就不再插手
            if (s.State == CsMatchState.Finished) return;
            if (s.SwitchingRerollRoom) return;
            if (s.VoidSubmitted) return;

            // 观察窗正在走: 不要抢判
            if (s.ObservingDisconnect)
            {
                PcsrLog.LogWarning("[PeakCSR] 离开地图场景 (" + sceneName
                    + ") 时观察窗仍在进行，等待观察窗到期再统一结算。");
                return;
            }
            // 只处理真正进入过对局阶段的会话; 建房/等人阶段的场景切换不算
            if (s.State != CsMatchState.LoadingLevel
                && s.State != CsMatchState.Countdown
                && s.State != CsMatchState.Running) return;
            // 必须真的进过地图: 跳过机场直连时 race.Status 先变成 loading,
            // 本地场景此刻还是 Title, 切场景回调会立刻打到 OnLeftMatchScene。
            // 若在此处判死, 会在载图请求发出前就把整局作废掉。
            if (!s.EnteredMatchSceneOnce) return;

            // 本机已阵亡后离场是正常流程 (死亡即退图), 按判负收场而不是作废
            if (s.SelfDiedConcluded)
            {
                if (Settlement.ConcludeLocalLoss(s, CsrLoc.T("status.loss.dnf")))
                {
                    PcsrLog.LogInfo("[PeakCSR] 本机阵亡后离开地图场景 (" + sceneName + ")，按判负结算。");
                }
                return;
            }
            if (IsLocalPlayerDeadInGame())
            {
                if (Settlement.ConcludeSelfDeath(s))
                {
                    PcsrLog.LogInfo("[PeakCSR] 本机阵亡后离开地图场景 (" + sceneName + ")，按判负结算。");
                }
                return;
            }

            PcsrLog.LogWarning("[PeakCSR] 对局中离开地图场景 (" + sceneName + ")，本局无法续接，立即作废。");
            Settlement.ConcludeVoid(s, CsrLoc.T("status.void_left_map"));
        }

        // 是否处于异步房间过渡中 (join/create/leave 在飞)
        public bool IsTransitionBusy(MatchSession s)
        {
            if (s == null) return false;
            if (s.TransitionInFlight && Time.realtimeSinceStartup < s.TransitionDeadline) return true;
            if (s.RoomOpInFlight && s.RoomOpStartedAt > 0f
                && Time.realtimeSinceStartup - s.RoomOpStartedAt < MatchSession.RoomOpTimeoutSeconds) return true;
            return false;
        }

        // 房间已结束: 自动把玩家送回主菜单, 不让任何人卡在结算场景里
        private void TickAutoReturnToMainMenu(MatchSession s)
        {
            if (s == null) return;
            if (s.State != CsMatchState.Finished) return;
            if (s.SwitchingRerollRoom) return;
            if (s.RerollMigrating) return;
            if (MatchTeardownService.AutoReturnRequested) return;

            // 还没离开房间时不抢跑: LeaveRace 走完 (InRace/RaceIsOver 都为 false) 才切场景
            if (Gateway.InRace || Gateway.RaceIsOver)
            {
                // 结算后等太久仍然没退房: 不再等 AutoEndMs, 自己收场
                if (s.SettledAt < 0f) return;
                float waited = Time.realtimeSinceStartup - s.SettledAt;
                if (waited < MatchSession.AutoReturnAfterSettleSeconds) return;

                // 例外: 本机正在主动观战就让位, 但"点了匹配的观战者"不能算例外
                if (PcsrLiveRaceGate.IsWatchingOthers() && !HasPendingMatchIntent()) return;

                PcsrLog.LogWarning("[PeakCSR] 结算完成已 " + (int)waited
                    + "s 仍未退房 (服务端 AutoEndMs 尚未到期)，强制执行返回主菜单。");
                // ReturnToMainMenu 内部会 LeaveMatch + 断实时连接 + LoadScene("Title")
                MatchTeardownService.ReturnToMainMenu(false);
                return;
            }

            PcsrLog.LogInfo("[PeakCSR] 房间已收尾且玩家仍停留在结算场景，自动返回主菜单。");
            MatchTeardownService.ReturnToMainMenu(false);
        }

        // ===== RaceUpdated 事件 (原 OnRaceUpdated) =====
        private void OnRaceUpdated(RaceInfo race)
        {
            MatchSession s = _currentSession;
            if (s == null) return;

            if (race == null)
            {
                // 迁移期旧房被丢弃是预期的, 不能当成房间消失去收尾
                if (s.SwitchingRerollRoom || s.RerollMigrating)
                {
                    return;
                }
                // 主动清理迟到房间产生的空回调
                if (s.SuppressRaceClosedTeardown)
                {
                    PcsrLog.LogInfo("[PeakCSR] 清理迟到房间产生的空回调，忽略。");
                    return;
                }
                // 过渡动作在飞时, 旧的 null 回调属于"上一次房间关闭", 不能当成当前房间已关
                if (IsTransitionBusy(s))
                {
                    PcsrLog.LogInfo("[PeakCSR] 过渡期收到旧房关闭回调，忽略。");
                    return;
                }
                // 建房/换房前的主动退房同样是预期内的关闭
                if (s.SuppressRaceClosedUntil > 0f
                    && Time.realtimeSinceStartup < s.SuppressRaceClosedUntil)
                {
                    PcsrLog.LogInfo("[PeakCSR] 预期内的退房回调 (建房/换房前清理)，忽略。");
                    return;
                }
                // 关键修正: race 消失绝不等于判负。
                // 掉线 / 被踢 / Photo 房间断线 / socket 看门狗重连 / 换图过程 都会让 CurrentRace 变 null。
                if (s.State == CsMatchState.LoadingLevel || s.State == CsMatchState.Countdown || s.State == CsMatchState.Running)
                {
                    Guardian.BeginDisconnectObservation(s, s.DisconnectReason.Length > 0 ? s.DisconnectReason : "race disappeared");
                }
                else if (s.State != CsMatchState.Idle && s.State != CsMatchState.Finished && !s.ObservingDisconnect)
                {
                    TearDownSession("race_closed");
                    PublishIdleStatus(CsrLoc.T("status.closed"));
                    NotifyStateChanged();
                }
                return;
            }

            // 房间回来了: 与 guardian tick 用同一套恢复证据 (实时连接 + 未完赛房间)
            if (Guardian.TryRecoverFromObservation(s, race))
            {
                PcsrLog.LogInfo("[PeakCSR] 观察窗内房间已恢复，继续对局。");
            }
            else if (s.ObservingDisconnect)
            {
                // 恢复被拒: 观察窗仍有效, 这份快照不参与结算
                return;
            }

            // 房间真的回来了: 之前的退房抑制到此为止。
            // 这里不能刷新排队意图窗口: 房间快照每秒都在更新,
            // 一直延长会让结算后的地图遮蔽白白多持续一整个窗口。
            s.SuppressRaceClosedUntil = -1f;

            TrackOpponentKickOutcome(s, race);
            s.SyncFromRaceInfo(race);
        }

        // 服务端快照是移除是否生效的唯一可靠证据:
        //   - 待确认的对手已从成员表消失 -> 移除确实落地, 冷却正式保留
        //   - 超过移除超时仍挂在房里    -> 移除失败/回调丢失, 撤销冷却以便重试
        private static void TrackOpponentKickOutcome(MatchSession s, RaceInfo race)
        {
            if (s == null) return;
            if (string.IsNullOrEmpty(s.PendingKickSteamId)) return;

            bool stillPresent = false;
            if (race != null && race.Participants != null)
            {
                for (int i = 0; i < race.Participants.Count; i++)
                {
                    RaceParticipant p = race.Participants[i];
                    if (p == null || p.Removed || p.IsSpectator) continue;
                    if (!string.Equals(p.SteamId, s.PendingKickSteamId, StringComparison.Ordinal)) continue;
                    stillPresent = true;
                    break;
                }
            }

            if (!stillPresent)
            {
                s.ConfirmOpponentKick();
                return;
            }

            if (s.PendingKickAt > 0f
                && Time.realtimeSinceStartup - s.PendingKickAt > MatchSession.RoomOpTimeoutSeconds)
            {
                PcsrLog.LogWarning("[PeakCSR] 移出对手后 " + MatchSession.RoomOpTimeoutSeconds
                    + "s 仍未在服务端快照中消失，撤销本次冷却以便重新尝试。");
                s.RollbackOpponentKick();
            }
        }

        // ===== 协议消息派发 (原 OnLiveChatReceived 的 Split('|') 分支链 => 强类型路由) =====
        private void OnLiveChatReceived(ChatEntry entry)
        {
            MatchSession s = _currentSession;
            if (s == null) return;
            if (entry == null || string.IsNullOrEmpty(entry.Body)) return;
            if (!entry.Body.StartsWith(PcsrProtocol.PacketPrefix, StringComparison.Ordinal)) return;
            if (entry.Mine) return;

            // 包能到就证明对端装了 PCSR 且实时通道是通的
            // 这条存活证据与"本地能否解析"解耦
            s.OpponentLastPacketAt = Time.realtimeSinceStartup;
            s.EverReceivedPcsrPacket = true;

            PcsrPacket packet;
            if (!PcsrProtocol.TryDecode(entry.Body, out packet))
            {
                // 只影响语义解析, 不影响存活判定; 打出来便于发现版本/字段漂移
                PcsrLog.LogWarning("[PeakCSR] 收到无法解析的 PCSR 包 (仍按存活证据处理): " + entry.Body);
                return;
            }

            // 存活探测: 只刷新上方已记录的时间戳, 不回包
            if (packet.Kind == PcsrPacketKind.Ping)
            {
                return;
            }

            // 来源校验: 有结算副作用的包必须是当前对手发出的
            //
            // 必要性: PCSR 的 PEAK/DIED/VOID/FORFEIT 都会直接驱动结算。
            // 若不校验来源, 房间里任何一方(包括作废房残留、换图过渡期的旧连接)
            // 都能替对手"宣告"结果, 最典型的是必输时发一条 VOID 让本局作废。
            //
            // 安全边界:
            //   1) SteamId 由服务端写入消息体, 客户端无法伪造发送者
            //   2) 握手包(SYN/ACK/Unknown)与 PING 不参与校验: 握手正是用来确立
            //      OpponentSteamId 的, 此时它可能为空或还是上一任对手
            //   3) 换图过渡期放宽: 那时新旧房间的包会短暂交错
            //   4) 丢弃的后果是"该分支不触发", 即退化为改动前的行为, 不会误结算
            //   5) entry.SteamId 为空时不做判定, 避免老客户端/服务端字段缺失时误杀
            bool isHandshakeOrPing = packet.Kind == PcsrPacketKind.Syn
                || packet.Kind == PcsrPacketKind.Ack
                || packet.Kind == PcsrPacketKind.Unknown;
            if (!isHandshakeOrPing
                && !string.IsNullOrEmpty(entry.SteamId)
                && !string.IsNullOrEmpty(s.OpponentSteamId)
                && !s.SwitchingRerollRoom
                && !s.RerollMigrating
                && !string.Equals(entry.SteamId, s.OpponentSteamId, System.StringComparison.Ordinal))
            {
                PcsrLog.LogWarning("[PeakCSR] 丢弃来源不符的协议包: 类型=" + packet.Kind
                    + " 期望=" + s.OpponentSteamId + " 实际=" + entry.SteamId
                    + " (房间 " + s.InviteCode + ")");
                return;
            }

            // 赛前或赛中换图投票
            if (packet.Kind == PcsrPacketKind.VoteReq)
            {
                // 已进入换图收尾流程: 忽略重复投票请求
                if (s.RerollRematchArmed) return;
                s.ProposedSeed = packet.Seed;
                s.ProposedLevelIndex = packet.LevelIndex;
                s.ProposedRoute = packet.Route;
                s.OppRerollVoteActive = true;
                s.RerollVoteDeadline = Time.realtimeSinceStartup + MatchSession.RerollVoteTimeoutSeconds;
                // 投票期同样锁住流程变更, 与发起方保持一致
                LockRerollFlow(MatchSession.RerollVoteTimeoutSeconds);
                // 地图身份不落日志也不进聊天, 只报"有人请求换图"
                PcsrLog.LogInfo("[PeakCSR] 收到对手的换图投票请求。");
                Gateway.PushSystemChat(CsrLoc.T("chat.reroll.req_recv", s.OpponentName));
                PcsrSfx.Play(PcsrSfxId.VoteStart);
                NotifyStateChanged();
                return;
            }
            if (packet.Kind == PcsrPacketKind.VoteNo)
            {
                s.MyRerollVoteActive = false;
                s.OppRerollVoteActive = false;
                s.StatusMessage = CsrLoc.T("status.reroll_declined");
                PcsrLog.LogInfo("[PeakCSR] 对手拒绝了换图投票。");
                Gateway.PushSystemChat(CsrLoc.T("chat.reroll.declined"));
                PcsrSfx.Play(PcsrSfxId.VoteReject);
                NotifyStateChanged();
                return;
            }
            if (packet.Kind == PcsrPacketKind.VoteYes)
            {
                s.ProposedSeed = packet.Seed;
                s.ProposedLevelIndex = packet.LevelIndex;
                s.ProposedRoute = packet.Route;
                Reroll.ExecuteAgreedReroll(s);
                return;
            }

            if (packet.Kind == PcsrPacketKind.RerollReady
                || packet.Kind == PcsrPacketKind.RerollRoom)
            {
                if (DiagOnce.First("reroll.legacy_packet"))
                {
                    PcsrLog.LogInfo("[PeakCSR] 收到旧版换图握手包 (" + packet.Kind + ")，新流程已不再使用，忽略。");
                }
                return;
            }

            // 对手宣告登顶: 记录用时, 胜负交给 ArbitratePeak 统一裁定
            // 只有本地比赛真的跑起来 (Running) 才允许它参与裁定
            // 赛前状态收到 PEAK 只做记录, 由 TickActiveSession 在进入 Running 后统一裁决
            if (packet.Kind == PcsrPacketKind.Peak)
            {
                if (s.State != CsMatchState.Finished && !s.OutcomeDecided && packet.HasPeakMs)
                {
                    PcsrLog.LogInfo("[PeakCSR] 收到对手登顶宣告: " + s.OpponentName + " 用时 " + packet.PeakMs + "ms (当前状态 " + s.State + ")。");
                    s.NoteOpponentPeak(packet.PeakMs);
                    if (s.State == CsMatchState.Running)
                    {
                        Settlement.ArbitratePeak(s);
                    }
                    else
                    {
                        PcsrLog.LogInfo("[PeakCSR] 本地比赛尚未进入 Running，PEAK 仅记录不裁定，稍后统一仲裁。");
                    }
                }
                return;
            }

            // 对手宣告本局作废 (掉线等无法确认结果的情况)
            // 立刻跟进作废, 不必干等观察窗到期
            if (packet.Kind == PcsrPacketKind.Void)
            {
                if (s.State != CsMatchState.Idle && !s.MatchVoided)
                {
                    PcsrLog.LogWarning("[PeakCSR] 收到对手的作废协议，本局同步作废。");
                    Settlement.ConcludeVoid(s, CsrLoc.T("status.void_opp_dc", s.OpponentName));
                }
                return;
            }

            // 对手阵亡宣告: 本局禁止复活时, 阵亡等同判负, 我方立即判胜
            if (packet.Kind == PcsrPacketKind.Died)
            {
                s.NoteOpponentDied(packet.Deaths);
                if (s.State != CsMatchState.Finished && s.State != CsMatchState.Idle && !s.MatchVoided)
                {
                    PcsrLog.LogInfo("[PeakCSR] 对手阵亡，本局判胜。");
                    Settlement.ConcludeMatch(s, true, CsrLoc.T("status.win.opp_died", s.OpponentName));
                }
                return;
            }

            // 对手主动退出对局 (ESC 返回主菜单): 这是确定性证据, 等同于认输
            // 与掉线的本质区别: 只有玩家真的点了"确认退出"才会发出这个包
            if (packet.Kind == PcsrPacketKind.Leave)
            {
                if (s.State != CsMatchState.Finished && s.State != CsMatchState.Idle && !s.MatchVoided)
                {
                    PcsrLog.LogInfo("[PeakCSR] 对手主动退出对局 (LEAVE)，判定我方胜利。");
                    Gateway.PushSystemChat(CsrLoc.T("chat.leave.opp", s.OpponentName));
                    Settlement.ConcludeMatch(s, true, CsrLoc.T("status.win.opp_left", s.OpponentName));
                }
                return;
            }

            // 对手主动投降: 直接判我方胜利
            if (packet.Kind == PcsrPacketKind.Forfeit)
            {
                if (s.State != CsMatchState.Finished && s.State != CsMatchState.Idle)
                {
                    PcsrLog.LogInfo("[PeakCSR] 收到对手投降协议，本局判胜。");
                    Gateway.PushSystemChat(CsrLoc.T("chat.forfeit.opp", s.OpponentName));
                    Settlement.ConcludeMatch(s, true, CsrLoc.T("status.win.opp_dnf", s.OpponentName));
                }
                return;
            }

            // 握手同步: 只按包种类判定
            bool isHandshakePacket = packet.Kind == PcsrPacketKind.Syn
                || packet.Kind == PcsrPacketKind.Ack
                || packet.Kind == PcsrPacketKind.Unknown;
            if (isHandshakePacket)
            {
                // ===== 对手身份锁定 (安全级) =====
                bool fromKnownOpponent = string.IsNullOrEmpty(entry.SteamId)
                    || string.IsNullOrEmpty(s.OpponentSteamId)
                    || string.Equals(entry.SteamId, s.OpponentSteamId, StringComparison.Ordinal);

                if (!fromKnownOpponent && IsOpponentIdentityLocked(s))
                {
                    string intruderKey = "match.intruder." + entry.SteamId;
                    if (DiagOnce.First(intruderKey))
                    {
                        PcsrLog.LogWarning("[PeakCSR] 丢弃第三方握手包: 本局对手已确立为 "
                            + PcsrDisplayName.ForLog(s.OpponentSteamId, s.OpponentName)
                            + "，但收到来自 " + PcsrDisplayName.ForLog(entry.SteamId, entry.Name)
                            + " 的 " + packet.Kind + " 包 (房间 " + s.InviteCode
                            + ")，该玩家可能是观战者误点了匹配，已忽略。");
                    }
                    Gateway.PushSystemChat(CsrLoc.T("chat.intruder_ignored"));
                    return;
                }

                if (packet.HasElo && packet.OpponentElo > 0)
                {
                    int clamped = packet.OpponentElo;
                    if (clamped < 100) clamped = 100;
                    if (clamped > 5000) clamped = 5000;
                    s.OpponentElo = clamped;
                }
                // 双向校验, 不区分房主或加入方
                if (packet.HasRatedFlag && s.IsRatedMatch != packet.RatedFlag)
                {
                    PcsrLog.LogWarning("[PeakCSR] 计分设置不一致 (本机=" + s.IsRatedMatch
                        + ", 对手=" + packet.RatedFlag + "), 本局按不计分处理。");
                    s.IsRatedMatch = false;
                    Gateway.PushSystemChat(CsrLoc.T("chat.rated.mismatch"));
                    NotifyStateChanged();
                }

                // 自定义规则双端印证: 对手看到房间带自定义规则时, 本端立刻跟着降级
                if (packet.HasDirtyRulesFlag && packet.DirtyRulesFlag && s.DowngradeToUnrated(CsrLoc.T("custom_rules.opp_reported")))
                {
                    PcsrLog.LogWarning("[PeakCSR] 对手报告本局房间带自定义规则，本局强制改为不计分。");
                    Gateway.PushSystemChat(CsrLoc.T("chat.custom_rules.opp_dirty"));
                    NotifyStateChanged();
                }

                // 换图重开的事后校验: 期望对手不符就退房重排
                if (!string.IsNullOrEmpty(entry.SteamId)
                    && RejectMismatchedOpponent(s, entry.SteamId))
                {
                    DropMismatchedRematchRoom(s);
                    return;
                }

                // 身份赋值只允许在"尚未确立"时发生, 否则等于把对手换掉
                if (!IsOpponentIdentityLocked(s))
                {
                    if (!string.IsNullOrEmpty(entry.SteamId))
                    {
                        s.OpponentSteamId = entry.SteamId;
                    }
                }
                if (!string.IsNullOrEmpty(entry.Name)
                    && string.Equals(entry.SteamId, s.OpponentSteamId, StringComparison.Ordinal))
                {
                    s.OpponentName = entry.Name;
                }

                // 算分基数以云端档案为准, 但缓存必须新鲜
                if (!string.IsNullOrEmpty(s.OpponentSteamId) && Ladder != null)
                {
                    bool cacheFresh = Ladder.IsOpponentProfileFresh(s.OpponentSteamId);
                    CloudProfile cloudOpp = cacheFresh ? Ladder.CachedProfile(s.OpponentSteamId) : null;
                    if (cloudOpp != null && cloudOpp.Elo > 0)
                    {
                        int cloudElo = cloudOpp.Elo;
                        if (cloudElo < 100) cloudElo = 100;
                        if (cloudElo > 5000) cloudElo = 5000;
                        if (cloudElo != s.OpponentElo)
                        {
                            PcsrLog.LogInfo("[PeakCSR] 对手算分基数以云端档案为准: 自报 "
                                + s.OpponentElo + " -> 云端 " + cloudElo);
                            s.OpponentElo = cloudElo;
                        }
                    }
                    else if (!s.OpponentCloudEloRequested)
                    {
                        // 缓存缺失或已过期: 立刻拉一次最新档案, 回来后原地修正算分基数
                        s.OpponentCloudEloRequested = true;
                        string requestSteamId = s.OpponentSteamId;
                        Ladder.RequestProfile(requestSteamId, p =>
                        {
                            if (p == null || p.Elo <= 0) return;
                            MatchSession cur = _currentSession;
                            if (!ReferenceEquals(cur, s)) return;
                            if (!string.Equals(cur.OpponentSteamId, requestSteamId, StringComparison.Ordinal)) return;
                            if (cur.OpponentVerified && cur.State != CsMatchState.WaitingOpponent) return;
                            int cloudElo = p.Elo;
                            if (cloudElo < 100) cloudElo = 100;
                            if (cloudElo > 5000) cloudElo = 5000;
                            cur.OpponentElo = cloudElo;
                            PcsrLog.LogInfo("[PeakCSR] 对手云端档案已刷新, 算分基数取云端值 " + cloudElo + "。");
                            NotifyStateChanged();
                        });
                    }
                }

                bool wasVerified = s.OpponentVerified;
                s.OpponentVerified = true;

                if (packet.Kind == PcsrPacketKind.Syn)
                {
                    Handshake.SendHandshakePacket(s, "ACK");
                    s.HandshakeAcked = true;
                }
                else if (packet.Kind == PcsrPacketKind.Ack)
                {
                    s.HandshakeAcked = true;
                }

                // 对端支持存活探测时才启用严格判定
                if (packet.HasPingCap) s.OpponentPingCapable = true;

                // 版本协商: 协议版本 + 模组版本都必须过闸才允许开赛
                // 协议不一致时字段布局不同, 位掩码解析会错位, 所以不管计分与否都拦
                s.OpponentProtocolVersionKnown = true;
                s.OpponentProtocolVersion = packet.ProtocolVersion;
                if (!string.IsNullOrEmpty(packet.PluginVersion))
                {
                    s.OpponentPluginVersionKnown = true;
                    s.OpponentPluginVersion = PcsrVersionGate.Sanitize(packet.PluginVersion);
                }
                // 对手转发的云端下限: 本机拿不到云端数据时靠它兜底
                s.OpponentMinSupported = PcsrVersionGate.Sanitize(packet.MinSupported);
                EvaluateVersionGate(s);

                // 模组集合规复判: 只在本端用"我自己的白名单"复核对手自报的违规清单
                // 对手改客户端让自己"总是通过"是无效的, 因为判定发生在这里
                if (packet.HasModViolations)
                {
                    s.OpponentModViolationsKnown = true;
                    s.OpponentModViolations = packet.ModViolations ?? "";
                }
                EvaluateModSetGate(s);

                if (!wasVerified)
                {
                    PcsrLog.LogInfo("[PeakCSR] 对手握手校验成功: " + s.OpponentName + " (ELO: " + s.OpponentElo + ")");
                    if (s.State == CsMatchState.WaitingOpponent)
                    {
                        s.StatusMessage = CsrLoc.T("status.matched_starting", s.OpponentName, s.OpponentElo);
                    }
                    NotifyStateChanged();
                }
            }
        }

        // 对手身份是否已经锁定: 锁定后不再接受任何其它 SteamId 的握手包
        //
        // 判据: 对手已完成握手校验, 或者本局已经越过"等人"阶段真正开打
        private static bool IsOpponentIdentityLocked(MatchSession s)
        {
            if (s == null) return false;
            if (string.IsNullOrEmpty(s.OpponentSteamId)) return false;
            if (s.OpponentVerified) return true;
            return s.State == CsMatchState.LoadingLevel
                || s.State == CsMatchState.Countdown
                || s.State == CsMatchState.Running
                || s.State == CsMatchState.Finished;
        }

        // ===== 存活探测 (PING) =====
        // 服务端在对手离开后会短暂保留成员快照, 只靠 RunnerCount 无法区分
        // "对手真在房里" 与 "只剩残留成员", 幽灵开赛正是这么来的。
        // 实时包的到达时间是唯一能戳穿残留的证据。
        public void TickPing(MatchSession s, bool force = false)
        {
            if (s == null) return;
            if (string.IsNullOrEmpty(s.OpponentSteamId)) return;
            if (s.State == CsMatchState.Finished) return;
            if (s.State != CsMatchState.WaitingOpponent
                && s.State != CsMatchState.Countdown
                && s.State != CsMatchState.LoadingLevel
                && s.State != CsMatchState.Running) return;
            if (s.MatchVoided) return;

            float now = Time.realtimeSinceStartup;
            if (!force && now < s.NextPingSendAt) return;
            s.NextPingSendAt = now + MatchSession.PingIntervalSeconds;
            try
            {
                Gateway.SendChat(PcsrProtocol.EncodePing());
            }
            catch
            {
            }
        }

        // ===== 版本一致性闸门 =====
        // 每次握手包都重算, 只在判定结论变化时才提示
        private void EvaluateVersionGate(MatchSession s)
        {
            if (s == null) return;
            try
            {
                // 对手握手信息还没到: 手上只有默认值, 任何判定都是假的
                // 三个信号任一成立即视为"已收到过握手包"
                bool handshakeSeen = s.OpponentPluginVersionKnown
                    || s.OpponentProtocolVersionKnown
                    || !string.IsNullOrEmpty(s.OpponentPluginVersion);
                if (!handshakeSeen) return;

                string myCloudMin = Ladder != null ? Ladder.MinSupported : "";
                string effectiveMin = PcsrVersionGate.ResolveEffectiveMin(
                    myCloudMin, s.OpponentPluginVersion, s.OpponentMinSupported);
                s.EffectiveMinSupported = effectiveMin;

                // 版本一致性恒为强制: 允许跨版本开赛会让不同步的赛制与反作弊逻辑混进排位
                PcsrVersionVerdict verdict = PcsrVersionGate.Evaluate(
                    Plugin.PluginVersion,
                    s.OpponentPluginVersion,
                    s.OpponentPluginVersionKnown,
                    PcsrProtocol.CurrentProtocolVersion,
                    s.OpponentProtocolVersion,
                    false,
                    effectiveMin);

                s.VersionVerdict = verdict;
                s.ProtocolMismatch = verdict == PcsrVersionVerdict.ProtocolMismatch;

                if (PcsrVersionGate.AllowsStart(verdict))
                {
                    // 之前被拦过、现在恢复了 (对手升级/换人): 复位开赛状态
                    if (!string.IsNullOrEmpty(s.VersionBlockReason))
                    {
                        string staleBlock = s.VersionBlockReason;
                        s.VersionBlockReason = "";
                        s.HostStartRequested = false;
                        s.StartCountdownUntil = -1f;
                        s.LastCountdownShown = -1f;
                        s.StartAttempts = 0;
                        s.StartAttemptAt = -1f;
                        // 版本阻塞解除后, 合成闸门要跟着重算
                        RecomputeBlockReason(s);
                        // 状态栏也要跟着复位
                        if (string.IsNullOrEmpty(s.BlockReason)
                            && string.Equals(s.StatusMessage, staleBlock, StringComparison.Ordinal))
                        {
                            s.StatusMessage = "";
                            RefreshQueueStatusText(s);
                        }
                        PcsrLog.LogInfo("[PeakCSR] 版本已恢复一致，重新进入开赛流程。");
                        NotifyStateChanged();
                    }
                    else
                    {
                        s.VersionBlockReason = "";
                        RecomputeBlockReason(s);
                    }
                    // 开关关掉后放行了不同版本: 照样降级不计分, 避免旧实现污染 ELO
                    if (verdict == PcsrVersionVerdict.Bypassed && s.IsRatedMatch
                        && !string.Equals(PcsrVersionGate.Sanitize(Plugin.PluginVersion),
                                          PcsrVersionGate.Sanitize(s.OpponentPluginVersion),
                                          StringComparison.Ordinal))
                    {
                        s.IsRatedMatch = false;
                        PcsrLog.LogWarning("[PeakCSR] 版本不一致但已放行 (开关关闭), 本局降级为不计分。"
                            + " 本机=" + Plugin.PluginVersion + " 对手=" + s.OpponentPluginVersion);
                        Gateway.PushSystemChat(CsrLoc.T("chat.rated.mismatch"));
                        NotifyStateChanged();
                    }
                    return;
                }

                string reason = verdict.ToStatusText(
                    Plugin.PluginVersion, s.OpponentPluginVersion, effectiveMin,
                    PcsrProtocol.CurrentProtocolVersion, s.OpponentProtocolVersion);
                if (s.VersionBlockReason == reason) return;

                s.VersionBlockReason = reason;
                RecomputeBlockReason(s);
                s.StatusMessage = reason;
                PcsrLog.LogWarning("[PeakCSR] 版本闸门拦截开赛: " + reason
                    + " 本机=" + Plugin.PluginVersion
                    + " 对手=" + s.OpponentPluginVersion
                    + " 下限=" + (string.IsNullOrEmpty(effectiveMin) ? "-" : effectiveMin)
                    + " (本机云端=" + (string.IsNullOrEmpty(myCloudMin) ? "-" : myCloudMin)
                    + " 对手转发=" + (string.IsNullOrEmpty(s.OpponentMinSupported) ? "-" : s.OpponentMinSupported) + ")"
                    + " 协议 本机=" + PcsrProtocol.CurrentProtocolVersion
                    + " 对手=" + s.OpponentProtocolVersion);
                Gateway.PushSystemChat(reason);
                NotifyStateChanged();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 版本闸门判定异常: " + ex.Message);
            }
        }

        // 本机云端下限的最近一次已知值, 用于判断"云端数据到货"
        // null 表示尚未同步过一次: 首次拉到的值 (即使是空) 也触发一次复判
        private string _lastKnownCloudMin = null;

        // 版本闸门复检
        //
        // 触发条件: 本机云端下限发生变化 (从空变为有值 / 值被更新)
        // 不触发: 本机下限没变 (绝大多数帧)
        private void TickVersionReevaluate(MatchSession s)
        {
            if (s == null) return;
            if (Ladder == null) return;

            string cloudMin = Ladder.MinSupported;
            if (string.Equals(cloudMin, _lastKnownCloudMin, StringComparison.Ordinal)) return;
            _lastKnownCloudMin = cloudMin;

            // 只对还没定局的会话重判; 已开打的局不追溯
            if (s.State == CsMatchState.Finished || s.State == CsMatchState.Running) return;
            EvaluateVersionGate(s);
        }

        // ===== 模组集合规闸门 =====
        //
        // 判定权在本端: 对手自报的违规模组清单只作为"线索",
        // 用我自己的白名单复核一遍才算数
        //
        // 数据不足时一律放行: 我方白名单没到货就无权判别人
        private void EvaluateModSetGate(MatchSession s)
        {
            if (s == null) return;
            try
            {
                // 本机一侧的判定: 与对手是否上报无关, 每局开头先算一次
                // 计分局才拦; 私密房/练习放行
                if (s.IsRatedMatch && !s.SelfModBlocked)
                {
                    List<ModViolation> mine;
                    if (ModGateService.HasConfirmedViolations(out mine))
                    {
                        string myDetail = ModSetGuard.Describe(mine, 3);
                        s.SelfModBlocked = true;
                        s.SelfModBlockReason = CsrLoc.T("status.mod_block", myDetail);
                        PcsrLog.LogWarning("[PeakCSR] 本机模组门禁: " + myDetail);
                    }
                }

                // 对手一侧的判定
                if (s.OpponentModViolationsKnown)
                {
                    List<string> claimed = ModSetGuard.DecodeViolations(s.OpponentModViolations);
                    if (claimed.Count == 0)
                    {
                        ClearOpponentModBlock(s);
                    }
                    // 我方没有白名单就没有裁决权: 放行 (不清对手的旧记录之外什么也不做)
                    else if (ModGateService.AllowlistEverLoaded)
                    {
                        List<string> confirmed = new List<string>();
                        for (int i = 0; i < claimed.Count; i++)
                        {
                            string guid = claimed[i];
                            if (string.IsNullOrEmpty(guid)) continue;
                            // 对手把自己或 RANKED 本体的 GUID 报上来是无效的
                            if (string.Equals(guid, ModSetGuard.RankedGuid, StringComparison.Ordinal)) continue;
                            if (string.Equals(guid, Plugin.PluginGuid, StringComparison.Ordinal)) continue;
                            bool allowed;
                            try { allowed = RankedPeak.Services.ModAllowlistService.IsAllowed(guid); }
                            catch { allowed = true; }
                            if (!allowed) confirmed.Add(guid);
                        }

                        if (confirmed.Count == 0)
                        {
                            // 对手自报有违规, 但我方白名单认为合规 (名单口径不同): 以我为准
                            ClearOpponentModBlock(s);
                        }
                        else
                        {
                            string detail = ModSetGuard.Describe(
                                confirmed.ConvertAll(g => new ModViolation { Guid = g }), 2);
                            string reason = CsrLoc.T("status.mod_opponent_block", detail);
                            if (s.ModSetBlockReason != reason)
                            {
                                s.ModSetMismatch = true;
                                s.ModSetBlockReason = reason;
                                PcsrLog.LogWarning("[PeakCSR] 模组闸门拦截开赛: 对手端存在 " + confirmed.Count
                                    + " 个未授权模组 (" + detail + ") 对手=" + s.OpponentName);
                                NotifyStateChanged();
                            }
                        }
                    }
                }

                // 统一刷新状态文案与倒计时闸门
                RecomputeBlockReason(s);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 模组闸门判定异常: " + ex.Message);
            }
        }

        // 解除对手侧的模组拦截 (本机一侧的拦截不受影响)
        private void ClearOpponentModBlock(MatchSession s)
        {
            if (!s.ModSetMismatch) return;
            s.ModSetMismatch = false;
            s.ModSetBlockReason = "";
            PcsrLog.LogInfo("[PeakCSR] 对手端模组已恢复合规，解除对手侧拦截。");
            RecomputeBlockReason(s);
        }

        // 把三路独立的阻塞源合成对外状态
        //
        // 优先级: 本机模组 > 对手模组 > 版本
        // 本机违规排最前, 因为那是玩家自己能立刻解决的事
        private void RecomputeBlockReason(MatchSession s)
        {
            if (s == null) return;
            string block = s.SelfModBlocked ? s.SelfModBlockReason
                : (s.ModSetMismatch ? s.ModSetBlockReason
                : (s.VersionBlockReason ?? ""));

            if (s.BlockReason == block) return;
            s.BlockReason = block;
            if (string.IsNullOrEmpty(block)) return;

            s.StatusMessage = block;
            // 开赛倒计时与看门狗都靠这一个字段, 阻断出现时必须把倒计时清掉
            s.HostStartRequested = false;
            s.StartCountdownUntil = -1f;
            s.LastCountdownShown = -1f;
            Gateway.PushSystemChat(block);
            NotifyStateChanged();
        }

        // ===== 开赛 5 秒倒计时 (纯提示) =====
        private void BeginStartCountdown(MatchSession s)
        {
            if (s.StartCountdownUntil > 0f) return;
            // 版本或模组不一致: 不进倒计时, 否则会被开赛看门狗当成"开赛失败"反复重试
            if (!string.IsNullOrEmpty(s.BlockReason)) return;
            // 瞬态网络错误后的退避窗口内不重新发起
            if (s.NextLobbyRetryAt > 0f && Time.realtimeSinceStartup < s.NextLobbyRetryAt) return;
            s.StartCountdownUntil = Time.realtimeSinceStartup + MatchSession.StartCountdownSeconds;
            PcsrLog.LogInfo("[PeakCSR] 双方就绪，开始 " + MatchSession.StartCountdownSeconds + " 秒开赛倒计时。");
            Gateway.PushSystemChat(CsrLoc.T("chat.start_countdown", Mathf.RoundToInt(MatchSession.StartCountdownSeconds)));
            // 5 秒载图倒计时开始的瞬间, 本函数有幂等闸门, 每局只进一次
            PcsrSfx.Play(PcsrSfxId.MatchReady);
            NotifyStateChanged();
        }

        private void TickStartCountdown(MatchSession s)
        {
            if (s.StartCountdownUntil < 0f) return;

            // 对手掉了/换了人: 倒计时作废, 等新的握手完成再重来
            if (!s.OpponentVerified || string.IsNullOrEmpty(s.OpponentSteamId))
            {
                s.StartCountdownUntil = -1f;
                s.HostStartRequested = false;
                s.LastCountdownShown = -1f;
                return;
            }

            float remain = s.StartCountdownUntil - Time.realtimeSinceStartup;
            if (remain > 0f)
            {
                int seconds = Mathf.CeilToInt(remain);
                s.StatusMessage = CsrLoc.T("status.start_countdown", seconds, s.OpponentName);
                // 秒数变化才重绘面板, 否则每帧 NotifyStateChanged 会拖垮 UI
                if (Mathf.Abs(s.LastCountdownShown - seconds) > 0.01f)
                {
                    s.LastCountdownShown = seconds;
                    NotifyStateChanged();
                }
                return;
            }

            // 倒计时归零: 房主发起开赛
            s.StartCountdownUntil = -1f;

            // 版本/模组闸门拦截: 不发起开赛, 也不进看门狗
            if (!string.IsNullOrEmpty(s.BlockReason))
            {
                s.StatusMessage = s.BlockReason;
                NotifyStateChanged();
                return;
            }

            // 记录这次开赛请求的时刻, 由 TickStartWatchdog 判断它到底有没有生效
            s.StartAttemptAt = Time.realtimeSinceStartup;
            if (Gateway.IsHost && Gateway.CurrentRace != null && Gateway.CurrentRace.RunnerCount >= 2)
            {
                s.StatusMessage = CsrLoc.T("status.verified_starting", s.OpponentElo);
                PcsrLog.LogInfo("[PeakCSR] 倒计时结束，房主发起同步开赛。");
                Gateway.StartRace(err => Matchmaker.OnLobbyError(s, err));
            }
            else if (Gateway.ServiceAvailable && Gateway.IsHost == false)
            {
                // 非房主无法自己开赛, 明确告知"是版本问题导致房主不开"
                s.StatusMessage = string.IsNullOrEmpty(s.BlockReason)
                    ? CsrLoc.T("status.waiting_host_start")
                    : s.BlockReason;
                PcsrLog.LogInfo("[PeakCSR] 倒计时结束，等待房主开赛。");
            }
            NotifyStateChanged();
        }

        // ===== 开赛看门狗 =====
        //
        // 倒计时归零后如果迟迟没进图, 说明这次开赛请求没生效
        // 返回 true 表示已经放弃本房间并离开 (调用方不要再继续处理这个会话)
        public bool TickStartWatchdog(MatchSession s)
        {
            if (s == null) return false;
            if (s.State != CsMatchState.WaitingOpponent) return false;
            // 版本或模组不一致是确定性的阻塞, 不是"开赛请求丢失", 看门狗不许介入重试
            if (!string.IsNullOrEmpty(s.BlockReason)) return false;
            if (!s.HostStartRequested) return false;
            if (s.StartCountdownUntil > 0f) return false;
            if (s.StartAttemptAt < 0f) return false;
            if (Time.realtimeSinceStartup - s.StartAttemptAt < MatchSession.StartRetryGraceSeconds) return false;

            // 对手已经不在了: 由 ResetOpponentInfo / 掉线流程接管, 这里不抢判
            if (!s.OpponentVerified || string.IsNullOrEmpty(s.OpponentSteamId)) return false;

            s.StartAttempts++;
            s.StartAttemptAt = -1f;

            if (s.StartAttempts >= MatchSession.MaxStartAttempts)
            {
                PcsrLog.LogWarning("[PeakCSR] 开赛连续 " + s.StartAttempts
                    + " 次未生效，放弃本房间并返回匹配队列。");
                s.StatusMessage = CsrLoc.T("status.start_failed");
                NotifyStateChanged();
                LeaveMatch();
                return true;
            }

            PcsrLog.LogWarning("[PeakCSR] 开赛请求未生效 (" + s.StartAttempts + "/"
                + MatchSession.MaxStartAttempts + ")，重新握手并重试开赛。");
            s.StatusMessage = CsrLoc.T("status.start_retrying", s.StartAttempts, MatchSession.MaxStartAttempts);
            // 复位闸门让 TickActiveSession 重新起倒计时; 房主会再发一次 StartRace, 加入方重新等 running 快照
            s.HostStartRequested = false;
            s.StartCountdownUntil = -1f;
            s.LastCountdownShown = -1f;
            // 立刻补发握手, 顺便确认对手心跳还在
            s.NextHandshakeSendTime = 0f;
            // 重试同样要清掉可能残留的退避截止时刻, 否则 BeginStartCountdown 会被挡住
            if (s.NextLobbyRetryAt > 0f && s.NextLobbyRetryAt > Time.realtimeSinceStartup)
            {
                s.NextLobbyRetryAt = 0f;
            }
            s.Notify();
            return false;
        }

        // ===== LoadingLevel 看门狗 =====
        public void TickLoadingWatchdog(MatchSession s)
        {
            if (s.State != CsMatchState.LoadingLevel) return;

            if (s.LoadingSince < 0f) s.LoadingSince = Time.realtimeSinceStartup;

            // 已经进入地图场景就不算加载超时。
            if (s.EnteredMatchSceneOnce)
            {
                s.LoadingSince = -1f;
                return;
            }

            if (Time.realtimeSinceStartup - s.LoadingSince > MatchSession.LoadingWatchdogSeconds)
            {
                s.LoadingSince = -1f;
                s.StatusMessage = CsrLoc.T("status.loading_stuck", Mathf.RoundToInt(MatchSession.LoadingWatchdogSeconds));
                PcsrLog.LogWarning("[PeakCSR] 加载超时 " + MatchSession.LoadingWatchdogSeconds
                    + "s 仍未进入对局场景，本局无法续接。");
                NotifyStateChanged();
                Settlement.ConcludeVoid(s, CsrLoc.T("status.void_left_map"));
            }
        }

        // 排队状态文案实时刷新已匹配时长 (倒计时中不覆盖)
        private void RefreshQueueStatusText(MatchSession s)
        {
            // 版本/模组阻断是必须让玩家看到的原因, 不能被"房间等待对手"刷掉
            if (!string.IsNullOrEmpty(s.BlockReason))
            {
                s.StatusMessage = s.BlockReason;
                return;
            }
            if (s.State == CsMatchState.SearchingLobby)
            {
                s.StatusMessage = CsrLoc.T("status.searching",
                    MatchNaming.GetFormatDisplayName(s.PendingFormat, s.PendingAscent), CsrFormat.FormatElapsed(s.QueueElapsedSeconds));
            }
            else if (s.State == CsMatchState.WaitingOpponent)
            {
                s.StatusMessage = CsrLoc.T("status.waiting_opp", s.InviteCode, CsrFormat.FormatElapsed(s.QueueElapsedSeconds));
            }
        }

        // =====================================================
        // 双轨 Tick 管道 (由 Boot 层的 MonoBehaviour 驱动)
        // =====================================================

        // 全局服务: 无论当前处于什么状态 (Idle/Finished) 都要驱动
        // 游戏本体登顶信号读取 (与 EndScreen banner 使用的 stats.won 同源)
        private static bool IsLocalPlayerWonInGame()
        {
            try
            {
                Character c = Character.localCharacter;
                if (c == null || c.refs == null || c.refs.stats == null) return false;
                return c.refs.stats.won;
            }
            catch
            {
                return false;
            }
        }

        // 本机角色是否已阵亡
        private static bool IsLocalPlayerDeadInGame()
        {
            try
            {
                Character c = Character.localCharacter;
                if (c == null || c.data == null) return false;
                return c.data.dead;
            }
            catch
            {
                return false;
            }
        }

        // 供对局收尾链路判断"这次离图是不是阵亡导致的"
        public bool IsLocalDead()
        {
            return IsLocalPlayerDeadInGame();
        }

        public void TickGlobalServices()
        {
            MatchSession s = _currentSession;

            // 聊天框晚就绪时补推积压的系统消息
            Gateway.TickPendingSystemChat();
            Matchmaker.TickQueueHeartbeat();

            // 在途请求看门狗: 回调丢失时必须能自己解锁, 否则匹配会永久静默
            Matchmaker.TickInFlightWatchdog();
            if (s != null)
            {
                // 延迟退房必须在状态判断之前驱动:
                // 作废后 _state 立刻变成 Finished, 如果放在后面就永远不会被执行。
                Guardian.TickRetireLobby(s);
                // VOID 未送达时持续补发, 且房主侧主动把掉线对手移出房间
                Guardian.TickVoidResend(s);
                Guardian.TickHostOpponentRemoval(s);
                // 收尾回主菜单也走全局管道
                TickAutoReturnToMainMenu(s);
            }
        }

        // 离开当前场景/回主菜单前的统一结算闸门
        public bool TrySettlePendingBeforeExit()
        {
            MatchSession s = _currentSession;
            if (s == null) return false;
            if (s.State == CsMatchState.Finished) return false;
            if (s.VoidSubmitted) return false;
            if (!s.EnteredMatchSceneOnce) return false;

            // 本机已阵亡: 这是确定性负局, 必须走判负而不是作废
            if (s.SelfDiedConcluded)
            {
                return Settlement.ConcludeLocalLoss(s, CsrLoc.T("status.loss.dnf"));
            }
            if (IsLocalPlayerDeadInGame())
            {
                return Settlement.ConcludeSelfDeath(s);
            }

            // 其余情况无法确认结果, 走作废 (双方不计分)
            PcsrLog.LogWarning("[PeakCSR] 离开前本局仍未结算，按作废收场。");
            Settlement.ConcludeVoid(s, CsrLoc.T("status.void_left_map"));
            return true;
        }

        // 活动会话: 仅当 CurrentSession 存在时驱动
        public void TickActiveSession()
        {
            MatchSession s = _currentSession;
            if (s == null) return;

            // 记录实时 socket 首次可用的时刻, 握手的宽限期从这里起算
            if (s.LiveConnectedSince < 0f && Gateway.LiveConnected) s.LiveConnectedSince = Time.realtimeSinceStartup;

            // 过渡动作期间记下的离开意图: 过渡结束 (或超时作废) 后立刻执行
            if (s.PendingLeaveRequest
                && (!s.TransitionInFlight || Time.realtimeSinceStartup >= s.TransitionDeadline))
            {
                s.PendingLeaveRequest = false;
                s.TransitionInFlight = false;
                PcsrLog.LogInfo("[PeakCSR] 执行过渡期间记下的离开请求。");
                LeaveMatch();
                return;
            }

            _phaseMachine.Tick(s);

            // 本机登顶信号: 只作为"我方已完赛"的事实, 广播 PEAK 给对手
            if (s.State == CsMatchState.Running
                && !s.MatchVoided && !s.DisconnectConfirmed && !s.VoidSubmitted
                && !s.SelfPeaked
                && IsLocalPlayerWonInGame())
            {
                long elapsedMs = Gateway.TimerElapsedMs;
                if (elapsedMs <= 0 && s.MatchStartTime > 0f)
                {
                    elapsedMs = (long)((Time.realtimeSinceStartup - s.MatchStartTime) * 1000f);
                }
                PcsrLog.LogInfo("[PeakCSR] 检测到游戏本体登顶信号 (stats.won), 用时 " + elapsedMs + "ms, 广播 PEAK 等待仲裁。");

                // 终段落笔: stats.won 是直升机倒计时结束后的真实完赛时刻
                try
                {
                    s.EnsureRouteSpanRegistered();
                    s.Splits.ObserveCompletion(Gateway.MySteamId, s.Splits.FinalSegmentKey,
                        s.Splits.FinalBoundaryIndex, elapsedMs);
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 我方终段记录失败: " + ex.Message);
                }

                s.AnnounceSelfPeak(elapsedMs);
            }

            // PEAK 重发: socket 可能在我方登顶那一刻还没就绪, 未确认送达前持续补发
            if (s.SelfPeaked && !s.SelfPeakBroadcasted && !s.OutcomeDecided)
            {
                s.SelfPeakBroadcastAt = -1f;
                s.AnnounceSelfPeak(s.SelfPeakMs);
            }

            // 段边界快照补建
            if (s.State == CsMatchState.Running) s.TickSegmentPlan();

            // 服务端提前收尾 race 后, RANKED 自己的 UpdateCore 会因 RaceIsOver 停摆,
            // 右上角状态面板与双端进度上报都会冻结。这里每帧补驱动一次, 直到本局真正结算
            RaceAbortGuard.PumpLiveWhileRetired();

            // 本机阵亡信号: 本局禁止复活时阵亡即判负
            if (s.State == CsMatchState.Running
                && !s.MatchVoided && !s.VoidSubmitted
                && IsLocalPlayerDeadInGame())
            {
                if (!s.SelfDiedBroadcasted)
                {
                    int deaths = 1;
                    try
                    {
                        RaceParticipant me = Gateway.Self;
                        if (me != null && me.Deaths > 0) deaths = me.Deaths;
                    }
                    catch
                    {
                    }
                    s.SelfDeaths = deaths;
                    PcsrLog.LogInfo("[PeakCSR] 检测到本机阵亡 (deaths=" + deaths + ")，广播 DIED 宣告。");
                    s.SendDied();
                }
                // 阵亡已是确定性事实, 不必等服务端 dnf 快照或观察窗
                Settlement.ConcludeSelfDeath(s);
            }

            // 登顶先后仲裁 (含双方都到 / 只有我方到 / 只有对手到三种情形)
            if (Settlement.ArbitratePeak(s)) return;

            // 版本闸门复检
            TickVersionReevaluate(s);

            // 开赛倒计时: 双方各自本地起算, 不区分房主/加入方,
            // 否则加入方既看不到聊天框提示也看不到面板秒数
            if (s.State == CsMatchState.WaitingOpponent && s.OpponentVerified && !s.HostStartRequested)
            {
                RaceInfo race = Gateway.CurrentRace;
                if (race != null && race.RunnerCount >= 2)
                {
                    s.HostStartRequested = true;
                    BeginStartCountdown(s);
                }
            }
            TickStartCountdown(s);
            if (TickStartWatchdog(s)) return;

            // 排队状态文案实时刷新已匹配时长 (倒计时中不覆盖)
            if (s.StartCountdownUntil < 0f
                && (s.State == CsMatchState.SearchingLobby || s.State == CsMatchState.WaitingOpponent))
            {
                RefreshQueueStatusText(s);
            }

            Guardian.TickConnectivityWatch(s);
            // 幽灵开赛: 已进倒计时/载图却始终没有对手握手, 说明对端从未连进来
            Guardian.TickGhostStartGuard(s);
            Guardian.TickOpponentHeartbeat(s);
            Guardian.TickDisconnectObserver(s);
            Reroll.Tick(s);
            Handshake.Tick(s);
            TickPing(s);
        }

        // 兼容旧 UI: MatchController.Instance.StatusMessage 的替代读取
        public static string CurrentStatusText
        {
            get
            {
                MatchCoordinator c = _instance;
                return c != null ? c.StatusMessage : CsrLoc.T("status.not_ready");
            }
        }
    }
}
