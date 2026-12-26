using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // ELO 结算明细值对象 (原 EloSettlementDetail)
    public struct SettlementDetail
    {
        public int OldElo;
        public int NewElo;
        public int TotalDelta;
        public int BaseDelta;
        public int ProgressBonus;
        // 保底 / 上限钳制带来的附加修正 (总变动 - 基础 - 进度补偿)
        public int FloorAdjust;
        public int MinWinDelta;
        public double ModeMultiplier;
        public double AntiBoostWeight;
        public bool IsPlacement;
        public string OldTierFull;
        public string NewTierFull;
        public string AntiBoostNote;
        // 断线 / 无法确认结果时置位: 不改变 ELO, 也不计入胜负
        public bool Void;
        // 本局结算前后的连胜快照 (正数连胜 / 负数连败 / 0), 供赛后连胜高光使用
        public int OldStreak;
        public int NewStreak;
    }

    // 赛后战报中的单个赛段对比行
    // Label 是稳定段名 (progressPoints[i].title), 可直接当 best time 字典的 key
    public class CsrSplitRow
    {
        // 屏幕显示名 (中文)
        public string Label;
        // 稳定英文段名: best time / 历史比对一律用它, 不受本地化影响
        public string Key;
        // 该段累计用时 (不是净用时), 与计时器口径一致
        public long MyMs;
        public long OppMs;
        // 该段单独用时 (本段累计 - 上一段累计), 首次计算后缓存
        public long MySegMs;
        public long OppSegMs;
        // true 表示这条时间来自"跳帧回填", UI 上用 ~ 前缀提示精度略低
        public bool MyEstimated;
        public bool OppEstimated;
        // false 表示该玩家没到达这一段 (区别于"到达但没记录")
        public bool MyReached;
        public bool OppReached;
        // 未到达时该段内的爬升比例 (0..1)
        public float MyFraction;
        public float OppFraction;
        // 本局路线终点段 (单群系迷你跑通常只有这一段)
        public bool IsFinal;
        // 非篝火事件段 (如天底入口过渡/完赛终点), 曲线绘制不应画成篝火
        public bool MyNoCampfire;
        public bool OppNoCampfire;
        // 天底入口累计毫秒 (若有, 天底单段净用时直接用它相减而不依赖前一可见行)
        public long NadirEntryMs;
    }

    // PCSR 专属赛后战报数据快照 (原 MatchController.CsrPostMatchData, 零行为变化)
    public class CsrPostMatchData
    {
        public bool IWon;
        // 作废局: 不分胜负、不加减分
        public bool IsVoid;
        // 我方是否真的登顶完赛 (到顶峰点信号棒触发 stats.won → SelfPeakMs > 0)
        // 唯一可信的"有效成绩"判据: 我方赢下这局不代表我方爬到过顶
        // (对手阵亡/掉线/投降时我方也可能只跑到半山腰)
        public bool SelfSummited;
        // 非计分局永远不会上报云端, 也不会出现"待云端核验", 战报需要区分
        public bool IsRatedMatch = true;
        public string Reason = "";
        // 结算时的原始详细描述 (未做码翻译, 供补充上下文)
        public string LocalDetail = "";
        public string OpponentName = "";
        public int OpponentElo = 1000;
        public string InviteCode = "";
        public int LevelIndex;
        public string BiomeLabel = "";
        public int Seed;
        // 本局宝石类型 (0 黄 / 1 蓝 / 2 红 / 3 绿, -1 未知)
        public int SeedType = -1;
        public int Ascent;
        // 单群系冲刺的本局路线号 (1 起, 0 = 全山)
        // 冲刺局的群系归属靠它反查地图签名串, 不能取签名首字符
        public int Route;
        public PcsrRuleFormat Format;
        // 玩法维度: PB 台账按玩法独立统计, 战报与云端同步同样携带
        public PcsrPlaystyle Playstyle;
        public int OldElo;
        public int NewElo;
        public int TotalDelta;
        // 本局结算前后的连胜快照 (赛后连胜高光上报用)
        public int OldStreak;
        public int NewStreak;
        // 云端权威结算回来后的最终值: 与本地预估不一致时用它重绘战报
        public int AuthNewElo;
        public bool CloudSettled;
        // 权威分落在本地预估区间外 (算分基点漂移, 典型: 对手本地分与云端分不同源)
        // 一旦置位, 战报必须同时展示"本地预估"与"云端权威"两个值, 不允许静默丢弃权威分
        public bool CloudDrift;
        // 本地预估的赛后分, 漂移时用于和权威分并列展示
        public int LocalEstimateNewElo;
        public int BaseDelta;
        public int ProgressBonus;
        // 算分明细是否真的存在
        public bool HasBreakdown;
        // 保底 / 上限钳制带来的附加修正 (总变动 - 基础 - 进度补偿)
        public int FloorAdjust;
        public int MinWinDelta;
        public float MyProgress;
        public float OppProgress;
        // 强制天底局: 双方是否进入过天底 (ELO 进度补偿维度)
        public bool SelfEnteredNadir;
        public bool OppEnteredNadir;
        public long NadirEntryMs;
        public long OppNadirEntryMs;
        public double ModeMultiplier = 1.0;
        public bool IsPlacement;
        public string OldTier = "";
        public string NewTier = "";
        public string AntiBoostNote = "";
        // 本地算出的防刷分权重 (1=正常, 0.5=减半, 0=不计分) 与完赛/作废原因代码
        public double AntiBoostWeight = 1.0;
        public string EndReason = "";
        // 稳定作废原因码 (如 peak_tie / disconnect / boost_fast_ring), 区别于本地化的 Reason 显示文案
        public string VoidCode = "";
        // 云端结算核验方式 (如 dual_client_consensus / client_void:xxx), 云端回填后写入
        public string VerifyMethod = "";
        // 本局 RANKED 完整性摘要 + 软观察漏洞特征 (本地采集, 归档与云端上报共用)
        public MatchIntegritySummary Integrity;
        public string[] SoftExploitKinds = new string[0];
        // 云端详情补回的我方/对手完整性记录 (含对手端上报的异常标记)
        public readonly List<CloudIntegrityEntry> CloudIntegrity = new List<CloudIntegrityEntry>();
        public long MyTotalMs;
        public long OppTotalMs;
        public readonly List<CsrSplitRow> Splits = new List<CsrSplitRow>();
        public float CreatedAt;
        // 本局真实发生时刻 (Unix 毫秒), 用于 PB 达成时间
        public long CreatedAtMs;
    }
}
