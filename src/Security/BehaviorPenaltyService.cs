using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace PeakCSR
{
    // 影响游戏体验行为的类型
    public enum BehaviorEventKind
    {
        EarlyForfeit,
        EarlyLeft,
        EarlyDisconnect,
        EarlyVoteReroll,
        EarlyVoteDraw,
        MaliciousPull,
        EarlyFastLoss
    }

    // 单次行为检测结果 (供提示条与收件箱展示)
    public sealed class BehaviorPenaltyResult
    {
        public bool Warning;
        public bool Cooldown;
        public bool Marked;
        public int CooldownMinutes;
        public int NextCooldownMinutes;
        public long CooldownUntilMs;
        public BehaviorEventKind Kind;
        // 提示条展示字段
        public string TitleKey = "";
        public string ReasonKey = "";
        public string ValueKey = "";
        public int ValueMinutes;
    }

    // 行为检测与分级惩罚:
    //  未标记: 窗口内第 2 次警告, 第 3 次标记账号并施加首次 30 分钟冷却
    //  已标记: 每次出现第 1 次警告, 第 2 次施加冷却并递增阶梯 (6h/24h/3d/7d/14d)
    public sealed class BehaviorPenaltyService : MonoBehaviour
    {
        private const string FileName = "behavior_penalty.json";
        private const int CurrentVersion = 1;

        public static BehaviorPenaltyService Instance { get; private set; }

        private sealed class SeenKeyDto
        {
            [JsonProperty("k")] public string Key = "";
            [JsonProperty("t")] public long AtMs;
        }

        private sealed class FileDto
        {
            [JsonProperty("version")] public int Version;
            [JsonProperty("marked")] public bool Marked;
            [JsonProperty("cooldownStage")] public int CooldownStage;
            [JsonProperty("strikesInCycle")] public int StrikesInCycle;
            [JsonProperty("cooldownUntilMs")] public long CooldownUntilMs;
            [JsonProperty("events")] public List<long> Events;
            [JsonProperty("seenKeys")] public List<SeenKeyDto> SeenKeys;
            [JsonProperty("warnings")] public int Warnings;
        }

        private readonly List<long> _events = new List<long>();
        private readonly List<SeenKeyDto> _seenKeys = new List<SeenKeyDto>();
        private bool _marked;
        private int _cooldownStage;
        private int _strikesInCycle;
        private int _warnings;
        private long _cooldownUntilMs;
        private bool _loaded;
        private BehaviorPenaltyResult _pendingToast;

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private static string SavePath
        {
            get { return PcsrDataPaths.Resolve(FileName); }
        }

        public long CooldownUntilMs { get { Load(); return _cooldownUntilMs; } }
        public bool Marked { get { Load(); return _marked; } }
        public int CooldownStage { get { Load(); return _cooldownStage; } }
        public int Warnings { get { Load(); return _warnings; } }
        public int StrikesInCycle { get { Load(); return _strikesInCycle; } }

        public bool IsInCooldown
        {
            get { return CooldownUntilMs > NowMs(); }
        }

        public int CooldownRemainingMinutes
        {
            get
            {
                long remain = CooldownUntilMs - NowMs();
                if (remain <= 0) return 0;
                return (int)Math.Ceiling(remain / 60000.0);
            }
        }

        public void Load()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(SavePath)) return;
                FileDto dto = JsonConvert.DeserializeObject<FileDto>(File.ReadAllText(SavePath));
                if (dto == null) return;
                _marked = dto.Marked;
                _cooldownStage = Mathf.Max(0, dto.CooldownStage);
                _strikesInCycle = Mathf.Max(0, dto.StrikesInCycle);
                _cooldownUntilMs = Math.Max(0L, dto.CooldownUntilMs);
                _warnings = Mathf.Max(0, dto.Warnings);
                if (dto.Events != null)
                {
                    for (int i = 0; i < dto.Events.Count; i++) _events.Add(dto.Events[i]);
                }
                if (dto.SeenKeys != null)
                {
                    for (int i = 0; i < dto.SeenKeys.Count; i++)
                    {
                        SeenKeyDto k = dto.SeenKeys[i];
                        if (k != null && !string.IsNullOrEmpty(k.Key)) _seenKeys.Add(k);
                    }
                }
                Prune(NowMs());
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取行为惩罚状态失败 (按空处理): " + ex.Message);
            }
        }

        private void Save()
        {
            try
            {
                FileDto dto = new FileDto
                {
                    Version = CurrentVersion,
                    Marked = _marked,
                    CooldownStage = _cooldownStage,
                    StrikesInCycle = _strikesInCycle,
                    CooldownUntilMs = _cooldownUntilMs,
                    Events = new List<long>(_events),
                    SeenKeys = new List<SeenKeyDto>(_seenKeys),
                    Warnings = _warnings
                };
                string path = PcsrDataPaths.PrepareSave(FileName);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(dto));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 保存行为惩罚状态失败 (不影响本次惩罚): " + ex.Message);
            }
        }

        private void Prune(long nowMs)
        {
            long cutoff = nowMs - BehaviorRules.ViolationWindowMinutes * 60000L;
            for (int i = _events.Count - 1; i >= 0; i--)
            {
                if (_events[i] < cutoff) _events.RemoveAt(i);
            }
            for (int i = _seenKeys.Count - 1; i >= 0; i--)
            {
                if (_seenKeys[i] == null || _seenKeys[i].AtMs < cutoff) _seenKeys.RemoveAt(i);
            }
            if (_cooldownUntilMs > 0 && _cooldownUntilMs <= nowMs)
            {
                // 冷却到期: 冷却截止清零, 但标记与阶梯保留
                _cooldownUntilMs = 0;
            }
        }

        private bool HasSeenKey(string key, long nowMs, bool dedup)
        {
            if (!dedup || string.IsNullOrEmpty(key)) return false;
            for (int i = 0; i < _seenKeys.Count; i++)
            {
                if (string.Equals(_seenKeys[i].Key, key, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static string ReasonKeyOf(BehaviorEventKind kind)
        {
            switch (kind)
            {
                case BehaviorEventKind.EarlyForfeit: return "behavior.reason.early_forfeit";
                case BehaviorEventKind.EarlyLeft: return "behavior.reason.early_left";
                case BehaviorEventKind.EarlyDisconnect: return "behavior.reason.early_disconnect";
                case BehaviorEventKind.EarlyVoteReroll: return "behavior.reason.early_vote_reroll";
                case BehaviorEventKind.EarlyVoteDraw: return "behavior.reason.early_vote_draw";
                case BehaviorEventKind.MaliciousPull: return "behavior.reason.malicious_pull";
                case BehaviorEventKind.EarlyFastLoss: return "behavior.reason.early_fast_loss";
                default: return "behavior.reason.generic";
            }
        }

        public static string KindCodeOf(BehaviorEventKind kind)
        {
            switch (kind)
            {
                case BehaviorEventKind.EarlyForfeit: return "early_forfeit";
                case BehaviorEventKind.EarlyLeft: return "early_left";
                case BehaviorEventKind.EarlyDisconnect: return "early_disconnect";
                case BehaviorEventKind.EarlyVoteReroll: return "early_vote_reroll";
                case BehaviorEventKind.EarlyVoteDraw: return "early_vote_draw";
                case BehaviorEventKind.MaliciousPull: return "malicious_pull";
                case BehaviorEventKind.EarlyFastLoss: return "early_fast_loss";
                default: return "other";
            }
        }

        // 上报一次违规事件; 返回 null 表示本次不构成惩罚/警告
        public BehaviorPenaltyResult ReportEvent(BehaviorEventKind kind, string matchKey)
        {
            Load();
            long now = NowMs();
            Prune(now);

            // 冷却中不再累加
            if (_cooldownUntilMs > now) return null;

            // 同一局同一类只计一次 (投票按秒级去重, 允许一局内多次发起分别计数)
            bool dedup = kind != BehaviorEventKind.EarlyVoteReroll && kind != BehaviorEventKind.EarlyVoteDraw;
            string dedupPrefix = kind == BehaviorEventKind.EarlyFastLoss ? "early_forfeit" : KindCodeOf(kind);
            string key = dedupPrefix + "|" + (matchKey ?? "");
            if (kind == BehaviorEventKind.EarlyVoteReroll || kind == BehaviorEventKind.EarlyVoteDraw)
            {
                key += "|" + (now / 1000L);
            }
            if (HasSeenKey(key, now, dedup)) return null;

            _events.Add(now);
            _seenKeys.Add(new SeenKeyDto { Key = key, AtMs = now });
            _warnings++;

            BehaviorPenaltyResult result = new BehaviorPenaltyResult { Kind = kind };

            if (!_marked)
            {
                int count = _events.Count;
                if (count == 2)
                {
                    result.Warning = true;
                    result.NextCooldownMinutes = BehaviorRules.FirstCooldownMinutes;
                    result.TitleKey = "behavior.toast.title.warn";
                    result.ReasonKey = ReasonKeyOf(kind);
                    result.ValueKey = "behavior.toast.value.warn_next";
                    result.ValueMinutes = BehaviorRules.FirstCooldownMinutes;
                    PushInbox(false, kind, result);
                }
                else if (count >= 3)
                {
                    _marked = true;
                    _events.Clear();
                    _strikesInCycle = 0;
                    int mins = BehaviorRules.FirstCooldownMinutes;
                    _cooldownUntilMs = now + mins * 60000L;
                    result.Cooldown = true;
                    result.Marked = true;
                    result.CooldownMinutes = mins;
                    result.CooldownUntilMs = _cooldownUntilMs;
                    result.TitleKey = "behavior.toast.title.cooldown";
                    result.ReasonKey = ReasonKeyOf(kind);
                    result.ValueKey = "behavior.toast.value.cooldown";
                    result.ValueMinutes = mins;
                    PushInbox(true, kind, result);
                }
            }
            else
            {
                if (_strikesInCycle < 1)
                {
                    _strikesInCycle = 1;
                    int next = BehaviorRules.StageCooldownMinutes(_cooldownStage);
                    result.Warning = true;
                    result.Marked = true;
                    result.NextCooldownMinutes = next;
                    result.TitleKey = "behavior.toast.title.warn";
                    result.ReasonKey = ReasonKeyOf(kind);
                    result.ValueKey = "behavior.toast.value.warn_next";
                    result.ValueMinutes = next;
                    PushInbox(false, kind, result);
                }
                else
                {
                    _strikesInCycle = 0;
                    int mins = BehaviorRules.StageCooldownMinutes(_cooldownStage);
                    _cooldownStage = Mathf.Min(_cooldownStage + 1, BehaviorRules.MarkedCooldownMinutes.Length - 1);
                    _cooldownUntilMs = now + mins * 60000L;
                    result.Cooldown = true;
                    result.Marked = true;
                    result.CooldownMinutes = mins;
                    result.CooldownUntilMs = _cooldownUntilMs;
                    result.TitleKey = "behavior.toast.title.cooldown";
                    result.ReasonKey = ReasonKeyOf(kind);
                    result.ValueKey = "behavior.toast.value.cooldown";
                    result.ValueMinutes = mins;
                    PushInbox(true, kind, result);
                }
            }

            if (result.Warning || result.Cooldown)
            {
                _pendingToast = result;
                Save();
                TryPushLocalState(kind, matchKey, result);
                if (result.Cooldown)
                {
                    LobbyHighlightService.ReportPenalty(1, result.CooldownMinutes, KindCodeOf(kind), matchKey);
                }
            }
            else
            {
                Save();
            }
            return result;
        }

        private void PushInbox(bool cooldown, BehaviorEventKind kind, BehaviorPenaltyResult result)
        {
            try
            {
                NotificationCenter nc = NotificationCenter.Instance;
                if (nc == null) return;
                if (cooldown)
                {
                    nc.PushLocal("BEHAVIOR", "inbox.behavior.cool.title",
                        "inbox.behavior.cool.body", result.CooldownMinutes);
                }
                else
                {
                    nc.PushLocal("BEHAVIOR", "inbox.behavior.warn.title",
                        "inbox.behavior.warn.body", result.NextCooldownMinutes);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 写入行为通知失败 (可忽略): " + ex.Message);
            }
        }

        public BehaviorPenaltyResult DrainPendingToast()
        {
            BehaviorPenaltyResult r = _pendingToast;
            _pendingToast = null;
            return r;
        }

        // 结算时统一检查: 开局短时间内投降/退出/掉线判负, 或极早期零进度非登顶阵亡
        public static void ReportMatchEnd(MatchSession session, bool isVoid, bool iWon, string endReason)
        {
            if (session == null || isVoid || iWon) return;
            BehaviorPenaltyService inst = Instance;
            if (inst == null) return;
            try
            {
                long elapsed = session.WallClockElapsedMs();
                if (elapsed <= 0L) return;
                string matchKey = session.InviteCode + "|" + session.Seed;
                // 极速低进度阵亡: 只在全程最高进度仍 < 5% 时计入, 不误伤爬了一半失足的正常玩家
                if (endReason == "loser_died"
                    && elapsed <= (long)(BehaviorRules.EarlyFastLossSeconds * 1000f)
                    && session.MyBestProgress >= 0f
                    && session.MyBestProgress < BehaviorRules.EarlyFastLossMaxProgress)
                {
                    // 与 EarlyForfeit 用同一 matchKey 去重键, 防止同一局既算投降又算速死
                    inst.ReportEvent(BehaviorEventKind.EarlyFastLoss, matchKey);
                    return;
                }
                if (elapsed > (long)(BehaviorRules.EarlyEndSeconds * 1000f)) return;
                BehaviorEventKind kind;
                if (endReason == "loser_forfeit") kind = BehaviorEventKind.EarlyForfeit;
                else if (endReason == "loser_left") kind = BehaviorEventKind.EarlyLeft;
                else if (endReason == "loser_dc") kind = BehaviorEventKind.EarlyDisconnect;
                else return;
                inst.ReportEvent(kind, matchKey);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 结算行为检测失败 (不影响结算): " + ex.Message);
            }
        }

        // 掉线判定辅助: 通知行为事件与处罚
        // selfOffline=true 表示本机是掉线方; gap 为掉线方落后比例 (>=0)
        public static void NotifyDisconnect(MatchSession session, bool selfOffline, float gap,
            float opponentProgressOfDisconnected, bool malicious, bool trailing, bool applyLocalPenalty = true)
        {
            if (session == null) return;
            BehaviorPenaltyService inst = Instance;
            string subject = "";
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                if (selfOffline)
                {
                    subject = (mc != null && mc.Gateway != null) ? mc.Gateway.MySteamId : "";
                }
                else
                {
                    subject = session.OpponentSteamId ?? "";
                }
                if (inst != null && selfOffline && malicious && applyLocalPenalty)
                {
                    // 仅对"本机掉线且明显恶意"施加本地惩罚; 对手掉线由云端记录
                    inst.ReportEvent(BehaviorEventKind.MaliciousPull, session.InviteCode + "|" + session.Seed);
                }
                string kind = malicious ? "malicious_pull" : (trailing ? "trailing_pull" : "disconnect");
                string matchKey = session.InviteCode + "|" + session.Seed;
                LadderSyncService ladder = LadderSyncService.Instance;
                if (ladder != null && !string.IsNullOrEmpty(subject))
                {
                    ladder.PushBehaviorEvent(subject, kind, matchKey, gap, opponentProgressOfDisconnected,
                        selfOffline && malicious ? inst : null);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 掉线行为上报失败 (可忽略): " + ex.Message);
            }
        }

        private void TryPushLocalState(BehaviorEventKind kind, string matchKey, BehaviorPenaltyResult result)
        {
            try
            {
                LadderSyncService ladder = LadderSyncService.Instance;
                if (ladder == null) return;
                string myId = "";
                MatchCoordinator mc = MatchCoordinator.Instance;
                if (mc != null && mc.Gateway != null) myId = mc.Gateway.MySteamId;
                if (string.IsNullOrEmpty(myId)) return;
                ladder.PushBehaviorEvent(myId, KindCodeOf(kind), matchKey ?? "", 0f, 0f, this);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 行为状态上报失败 (可忽略): " + ex.Message);
            }
        }

        // 合并云端权威状态 (取更严者)
        public void MergeCloudState(bool marked, long cooldownUntilMs, int cooldownStage, int strikes, int warnings)
        {
            Load();
            bool changed = false;
            if (marked && !_marked) { _marked = true; changed = true; }
            if (cooldownUntilMs > _cooldownUntilMs) { _cooldownUntilMs = cooldownUntilMs; changed = true; }
            if (cooldownStage > _cooldownStage) { _cooldownStage = cooldownStage; changed = true; }
            if (strikes > _strikesInCycle) { _strikesInCycle = strikes; changed = true; }
            if (warnings > _warnings) { _warnings = warnings; changed = true; }
            if (changed) Save();
        }
    }
}
