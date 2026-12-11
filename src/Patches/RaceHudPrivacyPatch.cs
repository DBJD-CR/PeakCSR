using System;
using System.Collections.Generic;
using HarmonyLib;
using RankedPeak.Services;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;

namespace PeakCSR
{
    // 帧内判定缓存
    internal static class HudPrivacyFrameGate
    {
        private static int _frame = int.MinValue;
        private static bool _racerView;

        public static bool IsRacerView()
        {
            int frame = UnityEngine.Time.frameCount;
            if (frame == _frame) return _racerView;
            _frame = frame;
            _racerView = PcsrLiveRaceGate.IsRacerView();
            return _racerView;
        }

        // 本帧已压制过的行位图
        private static int _suppressedFrame = int.MinValue;
        private static uint _iconSuppressed;
        private static uint _barSuppressed;

        public static bool TryMarkIcon(int index)
        {
            EnsureFrame();
            uint bit = 1u << (index & 31);
            if ((_iconSuppressed & bit) != 0) return false;
            _iconSuppressed |= bit;
            return true;
        }

        public static bool TryMarkBar(int index)
        {
            EnsureFrame();
            uint bit = 1u << (index & 31);
            if ((_barSuppressed & bit) != 0) return false;
            _barSuppressed |= bit;
            return true;
        }

        private static void EnsureFrame()
        {
            int frame = UnityEngine.Time.frameCount;
            if (frame == _suppressedFrame) return;
            _suppressedFrame = frame;
            _iconSuppressed = 0u;
            _barSuppressed = 0u;
        }
    }

    // PCSR 房的 Live Race 面板不展示对手物品与额外体力条
    //
    // 只清控件, 不动数据来源:
    //   进度% / 主状态条(体力+异常) / 分段刻度 由 RefreshBars 独立绘制, 全部保留
    //   自己那行照常显示, 观战视角双方都保留
    // 注: 这只是 UI 不画, 物品 ID 与额外体力仍在 Live 流里下发 (服务端裁剪我们改不了)
    [HarmonyPatch(typeof(RaceHudOverlay), "RefreshIcons")]
    public static class RaceHudPrivacyPatch
    {
        private static AccessTools.FieldRef<RaceHudOverlay, List<ItemIconRow>> _iconRows;

        public static void Postfix(RaceHudOverlay __instance, int index, RaceParticipant p)
        {
            try
            {
                if (p == null || __instance == null) return;
                if (!HudPrivacyFrameGate.IsRacerView()) return;
                if (PcsrLiveRaceGate.IsSelf(p)) return;
                if (!HudPrivacyFrameGate.TryMarkIcon(index)) return;

                List<ItemIconRow> rows = IconRows(__instance);
                if (rows == null || index < 0 || index >= rows.Count) return;
                rows[index].ShowSlots(0);
            }
            catch (Exception ex)
            {
                // HUD 每帧刷新, 确定性异常必须一次性输出
                if (DiagOnce.First("hud.privacy.icons"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 对手物品隐藏补丁异常: " + DiagOnce.Describe(ex, "hud.privacy.icons"));
                }
            }
        }

        // _iconRows 是 readonly 私有字段, 首次用到时取引用缓存
        private static List<ItemIconRow> IconRows(RaceHudOverlay inst)
        {
            if (_iconRows == null)
            {
                _iconRows = AccessTools.FieldRefAccess<RaceHudOverlay, List<ItemIconRow>>("_iconRows");
            }
            return _iconRows(inst);
        }
    }

    // 对手的额外体力(肾上腺素)条不画, 主状态条照常保留
    [HarmonyPatch(typeof(RaceHudOverlay), "RefreshBars")]
    public static class RaceHudBarPrivacyPatch
    {
        private static AccessTools.FieldRef<RaceHudOverlay, List<HudBar>> _adrenalineBars;

        public static void Postfix(RaceHudOverlay __instance, int index, RaceParticipant p)
        {
            try
            {
                if (p == null || __instance == null) return;
                if (!HudPrivacyFrameGate.IsRacerView()) return;
                if (PcsrLiveRaceGate.IsSelf(p)) return;
                if (!HudPrivacyFrameGate.TryMarkBar(index)) return;

                List<HudBar> bars = AdrenalineBars(__instance);
                if (bars == null || index < 0 || index >= bars.Count) return;
                bars[index].SetActive(false);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("hud.privacy.bars"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 对手额外体力条隐藏补丁异常: " + DiagOnce.Describe(ex, "hud.privacy.bars"));
                }
            }
        }

        // _adrenalineBars 是 readonly 私有字段, 与 _iconRows 同一套取引用写法
        private static List<HudBar> AdrenalineBars(RaceHudOverlay inst)
        {
            if (_adrenalineBars == null)
            {
                _adrenalineBars = AccessTools.FieldRefAccess<RaceHudOverlay, List<HudBar>>("_adrenalineBars");
            }
            return _adrenalineBars(inst);
        }
    }
}
