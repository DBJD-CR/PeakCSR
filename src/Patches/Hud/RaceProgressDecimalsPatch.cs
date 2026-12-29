using System;
using System.Globalization;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;

namespace PeakCSR
{
    // Live Race 进度百分比精度提升: 整数百分比 (xx %) -> 一位小数百分比 (xx.x %)
    //
    // 数据源 p.Progress 来自 LiveFrame 的 16 位 ushort 进度 (精度约 0.0015%), 足够支撑一位小数
    // 只在 PCSR 对局/观战 PCSR 房内生效, 不影响普通 RANKED 房间
    internal static class RaceProgressPercentFormat
    {
        public static bool IsActive
        {
            get
            {
                try { return ReplayPlaybackService.Active || PcsrLiveRaceGate.IsPcsrRoom(); }
                catch { return ReplayPlaybackService.Active; }
            }
        }

        public static string Format(float progress01)
        {
            float clamped = Mathf.Clamp01(progress01);
            // MidpointRounding.AwayFromZero 避免 12.25 被银行家舍入成 12.2
            float rounded = (float)Math.Round(clamped * 100.0, 1, MidpointRounding.AwayFromZero);
            return rounded.ToString("0.0", CultureInfo.InvariantCulture) + " %";
        }
    }

    // 右上角 Live Race 悬浮 HUD (RaceHudOverlay)
    // 私有静态 DescribeState(RaceParticipant p, bool hideProgress): 状态分支含完赛用时/DNF/准备/加载/倒地, 仅运行中分支输出 xx %
    [HarmonyPatch(typeof(RaceHudOverlay), "DescribeState")]
    public static class RaceHudDecimalsPatch
    {
        public static void Postfix(RaceParticipant p, bool hideProgress, ref string __result)
        {
            try
            {
                if (!RaceProgressPercentFormat.IsActive) return;
                if (p == null || __result == null) return;
                if (hideProgress || p.Down) return;
                if (p.State == "finished" || p.State == "dnf" || p.State == "race_ready" || p.State == "loading") return;

                string suffix = p.DeathTagShort ?? string.Empty;
                __result = RaceProgressPercentFormat.Format(p.Progress) + suffix;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("hud.decimals.hudrow"))
                {
                    PcsrLog.LogWarning("[PeakCSR] HUD 进度小数补丁异常: " + DiagOnce.Describe(ex, "hud.decimals.hudrow"));
                }
            }
        }
    }

    // F 键排名面板 (RaceBoardPanel)
    // 进度文本只在 RefreshRows 中生成, 在 Postfix 按行反查 p.Progress 重写百分文本并加宽文本框防换行
    [HarmonyPatch(typeof(RaceBoardPanel), "RefreshRows")]
    public static class RaceBoardDecimalsPatch
    {
        private const float PercentColWidth = 72f;

        private static System.Reflection.FieldInfo _rowsField;
        private static System.Reflection.FieldInfo _steamIdField;
        private static System.Reflection.FieldInfo _percentField;

        public static void Postfix(RaceBoardPanel __instance)
        {
            try
            {
                if (!RaceProgressPercentFormat.IsActive || __instance == null) return;

                RaceService rs = RaceService.Instance;
                RaceInfo race = rs != null ? rs.CurrentRace : null;
                if (race == null || race.Status == "lobby") return;
                bool finishedRace = race.Status == "finished";

                if (_rowsField == null) _rowsField = AccessTools.Field(typeof(RaceBoardPanel), "_rows");
                if (_rowsField == null || !(_rowsField.GetValue(__instance) is System.Collections.IEnumerable rows)) return;

                RaceParticipant[] sorted = null;
                foreach (object row in rows)
                {
                    if (row == null) continue;
                    if (_steamIdField == null) _steamIdField = AccessTools.Field(row.GetType(), "SteamId");
                    if (_percentField == null) _percentField = AccessTools.Field(row.GetType(), "Percent");
                    if (_steamIdField == null || _percentField == null) return;

                    string steamId = _steamIdField.GetValue(row) as string;
                    TextMeshProUGUI percentText = _percentField.GetValue(row) as TextMeshProUGUI;
                    if (string.IsNullOrEmpty(steamId) || percentText == null || !percentText.gameObject.activeSelf) continue;

                    if (sorted == null)
                    {
                        sorted = BuildSortedRunners(race);
                    }

                    RaceParticipant participant = FindParticipant(sorted, steamId);
                    if (participant == null) continue;
                    if (participant.Down) continue;

                    if (!finishedRace && participant.State != "dnf" && percentText.text != null && !percentText.text.Contains("%"))
                    {
                        // "??" 隐藏态
                        continue;
                    }
                    if (!finishedRace && participant.State != "dnf")
                    {
                        percentText.text = RaceProgressPercentFormat.Format(participant.Progress);
                    }
                    else if (participant.State == "dnf" || finishedRace)
                    {
                        // dnf / finished 态原文本也是 xx % 时改一位小数; 完赛差距文本 (如 +01:23) 没有 % 不动
                        if (percentText.text != null && percentText.text.TrimEnd().EndsWith("%", StringComparison.Ordinal))
                        {
                            percentText.text = RaceProgressPercentFormat.Format(participant.Progress);
                        }
                    }

                    // 保持右缘不动向左扩宽, 避开右侧 Segments 列, 并禁止换行
                    RectTransform rect = percentText.rectTransform;
                    float rightEdge = rect.anchoredPosition.x + rect.sizeDelta.x;
                    percentText.textWrappingMode = TextWrappingModes.NoWrap;
                    NativeUiFactory.Place(rect, rightEdge - PercentColWidth, -rect.anchoredPosition.y, PercentColWidth, rect.sizeDelta.y);
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("hud.decimals.board"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 排名面板进度小数补丁异常: " + DiagOnce.Describe(ex, "hud.decimals.board"));
                }
            }
        }

        private static RaceParticipant[] BuildSortedRunners(RaceInfo race)
        {
            System.Collections.Generic.List<RaceParticipant> list = new System.Collections.Generic.List<RaceParticipant>();
            if (race.Runners != null) list.AddRange(race.Runners);
            list.Sort(RaceParticipant.CompareByStanding);
            return list.ToArray();
        }

        private static RaceParticipant FindParticipant(RaceParticipant[] sorted, string steamId)
        {
            if (sorted == null) return null;
            for (int i = 0; i < sorted.Length; i++)
            {
                if (sorted[i] != null && string.Equals(sorted[i].SteamId, steamId, StringComparison.Ordinal)) return sorted[i];
            }
            return null;
        }
    }

    // 观战计时卡底部 "进度" 行 (原生 NativeTimerPanel.RefreshWatchedFooter 路径兜底; PCSR 观战卡自身另有覆盖)
    [HarmonyPatch(typeof(NativeTimerPanel), "RefreshContent")]
    [HarmonyPriority(600)]
    public static class SpectatorProgressDecimalsPatch
    {
        private static AccessTools.FieldRef<NativeTimerPanel, TextMeshProUGUI> _sobLabel;

        public static void Postfix(NativeTimerPanel __instance)
        {
            try
            {
                if (!RaceProgressPercentFormat.IsActive || __instance == null) return;
                // 已被 SpectatorTimerContentPatch (Priority 450) 重写的观战卡在 Postfix 阶段已写好文本, 只需处理仍含整数百分比的行
                if (_sobLabel == null) _sobLabel = AccessTools.FieldRefAccess<NativeTimerPanel, TextMeshProUGUI>("_sobLabel");
                TextMeshProUGUI sob = _sobLabel(__instance);
                if (sob == null || !sob.gameObject.activeSelf || string.IsNullOrEmpty(sob.text)) return;
                if (sob.text.IndexOf(" %", StringComparison.Ordinal) < 0) return;
                // 已带一位小数则跳过 (纯字符扫描, 避免每帧跑正则引擎)
                if (HasDecimalPercent(sob.text)) return;

                RaceParticipant target = SpectatorTimerHelper.ResolveTarget(SpectatorService.Instance, RaceService.Instance?.CurrentRace);
                if (target == null) return;
                int pos = sob.text.IndexOf("<pos=", StringComparison.Ordinal);
                if (pos < 0) return;
                int end = sob.text.IndexOf('>', pos);
                if (end < 0) return;
                sob.text = sob.text.Substring(0, end + 1) + RaceProgressPercentFormat.Format(target.Progress);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("hud.decimals.sob"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战进度小数补丁异常: " + DiagOnce.Describe(ex, "hud.decimals.sob"));
                }
            }
        }

        private static bool HasDecimalPercent(string s)
        {
            int len = s.Length;
            for (int i = 0; i + 3 < len; i++)
            {
                if (s[i] < '0' || s[i] > '9') continue;
                if (s[i + 1] == '.' && s[i + 2] >= '0' && s[i + 2] <= '9' && s[i + 3] == '%') return true;
            }
            return false;
        }
    }
}
