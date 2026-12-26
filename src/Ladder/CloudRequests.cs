using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // 战报上报命令对象: 取代 SubmitSignedMatchReport / ReportMatch / EnqueuePendingReport 的 20+ 参数重载链
    public sealed class MatchReportRequest
    {
        public string InviteCode = "";
        public string OpponentSteamId = "";
        public string OpponentName = "";
        public int OpponentElo;
        public string WinnerSteamId = "";
        public int Seed;
        public int LevelIndex;
        public int Ascent;
        public PcsrRuleFormat Format = PcsrRuleFormat.StandardAllPeak;
        public int Route;
        public long DurationMs;
        public float MyProgress01;
        public float OppProgress01;
        public bool IsVoid;
        public string VoidReason = "";
        public PcsrPlaystyle Playstyle = PcsrPlaystyle.Standard;
        public int SeedType = -1;
        // 本局群系路线代码 (如 "SRMV" / "STAG", 仅展示用, 不参与签名)
        public string BiomeCode = "";
        // 精确结束原因 ("summit" / "loser_died" / "loser_forfeit" / "loser_left", 仅展示用)
        public string EndReason = "";
        // 真实锚点链各段代价权值 (供网站进度条精确切段, 仅展示用)
        public int[] SegmentWeights;
        public bool SelfEnteredNadir;
        public bool OppEnteredNadir;
        // 本局权威开赛时间 Unix 毫秒 (T_start): 纳入签名, 云端据此锁定防刷分窗口右端
        public long MatchStartAtUnixMs;
        // 本局从开赛到结算的墙钟毫秒: 与 T_start 配对供云端交叉校验 T_start 未被回拉
        public long MatchElapsedMs;
        public List<CloudSplitDto> MySplits;
        // 赛中观测到的对手分段 (可选): 仅作云端兜底, 绝不覆盖对手本人实报
        public List<CloudSplitDto> OppSplits;
        // 攀爬曲线 [[相对开赛毫秒, 进度千分比], ...] (仅展示用, 不参与签名); 对手侧同样仅作兜底
        public long[][] MyCurve;
        public long[][] OppCurve;
        public List<ClimbCurveEvent> MyEvents;
        public List<ClimbCurveEvent> OppEvents;
        public AffStatsDto MyAffStats;
        public AffStatsDto OppAffStats;
        public MatchIntegritySummary Integrity;
    }

    // 行为事件上报命令对象
    public sealed class BehaviorEventRequest
    {
        public string ReporterSteamId = "";
        public string SteamId = "";
        public string Kind = "";
        public string MatchKey = "";
        public float Gap;
        public float OpponentProgress;
        public bool Marked;
        public int CooldownStage;
        public int StrikesInCycle;
        public int Warnings;
        public long CooldownUntilMs;
    }

    // 档案推送命令对象: 取代 PushProfile 的多重载链
    public sealed class ProfilePushRequest
    {
        public int FavoriteMap = -1;
        public int DislikedMap = -1;
        public int FavoriteAscent = -999;
        public int FavoriteFormat = -1;
        public string Country = PcsrCountries.Unset;
        public string Nickname = "";
        public bool KeepNickname = true;
        public Action<bool, string> OnDone;
    }
}
