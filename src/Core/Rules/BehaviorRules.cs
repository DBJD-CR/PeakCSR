using System;
using UnityEngine;

namespace PeakCSR
{
    // 影响玩家体验行为的统一阈值与时长
    public static class BehaviorRules
    {
        // 赛内投票 / 投降 / ESC 退出统一解锁时长 (开赛满 60 秒)
        public const float ActionUnlockSeconds = 60f;
        // 开局短时间内结束比赛的判定窗口 (秒)
        public const float EarlyEndSeconds = 120f;
        // 开局 90 秒内全程最高进度 < 5% 的非登顶阵亡视为速败刷分局
        public const float EarlyFastLossSeconds = 90f;
        public const float EarlyFastLossMaxProgress = 0.05f;

        // 行为统计窗口 (分钟)
        public const int ViolationWindowMinutes = 120;
        // 首次施加的匹配冷却时长 (分钟)
        public const int FirstCooldownMinutes = 30;
        // 账号被标记后, 后续每次冷却时长的阶梯 (分钟): 6h / 24h / 3d / 7d / 14d
        public static readonly int[] MarkedCooldownMinutes = new int[] { 360, 1440, 4320, 10080, 20160 };

        // 掉线方落后超过该比例即按判负处理 (胜方正常加分)
        public const float DisconnectLossGap = 0.20f;
        // 掉线方落后 >= 该比例: 留证供后台统计
        public const float DisconnectTrailingGap = 0.05f;
        // 落后超过 10% 且对手接近登顶时掉线: 认定明显恶意行为
        public const float DisconnectMaliciousGap = 0.10f;
        // 对手接近登顶的进度阈值
        public const float DisconnectNearSummitProgress = 0.90f;

        public static int StageCooldownMinutes(int stage)
        {
            if (stage < 0) stage = 0;
            if (stage >= MarkedCooldownMinutes.Length) stage = MarkedCooldownMinutes.Length - 1;
            return MarkedCooldownMinutes[stage];
        }

        // 分钟时长本地化: 30 分钟 / 6 小时 / 3 天
        public static string FormatMinutes(int minutes)
        {
            if (minutes <= 0) return "0";
            if (minutes < 60) return CsrLoc.T("duration.minutes", minutes);
            if (minutes % 1440 == 0) return CsrLoc.T("duration.days", minutes / 1440);
            if (minutes % 60 == 0) return CsrLoc.T("duration.hours", minutes / 60);
            int d = minutes / 1440;
            int h = (minutes % 1440) / 60;
            int m = minutes % 60;
            string s = "";
            if (d > 0) s += CsrLoc.T("duration.days", d);
            if (h > 0) s += CsrLoc.T("duration.hours", h);
            if (m > 0) s += CsrLoc.T("duration.minutes", m);
            return s;
        }
    }

    // 掉线行为判定 (纯函数)
    public static class DisconnectPolicy
    {
        // 掉线方落后超过 20% 时判负, 其余情况仍按作废
        public static bool ShouldJudgeLoss(float gapBehind)
        {
            return gapBehind > BehaviorRules.DisconnectLossGap;
        }

        // 掉线方落后 >= 5%: 留证统计
        public static bool IsTrailingPull(float gapBehind)
        {
            return gapBehind >= BehaviorRules.DisconnectTrailingGap;
        }

        // 落后超过 10% 且对手已接近登顶: 明显恶意拔线
        public static bool IsMaliciousPull(float gapBehind, float opponentProgress)
        {
            return gapBehind > BehaviorRules.DisconnectMaliciousGap
                && opponentProgress >= BehaviorRules.DisconnectNearSummitProgress;
        }
    }
}
