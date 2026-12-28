using System;
using HarmonyLib;
using RankedPeak.Ui;
using TMPro;

namespace PeakCSR
{
    // 左上计时卡第二行默认是 "RTA · PEAK RANKED <版本>", 这里在其后补上 PeakCSR 版本
    // 只改展示文本, 不改任何计时与网络状态
    [HarmonyPatch(typeof(NativeTimerPanel), "RefreshContent")]
    public static class TimerPanelPcsrVersionPatch
    {
        private static AccessTools.FieldRef<NativeTimerPanel, TextMeshProUGUI> _metaLabel;
        private static string _lastRaw;
        private static string _lastOut;

        public static void Postfix(NativeTimerPanel __instance)
        {
            try
            {
                if (__instance == null) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;

                TextMeshProUGUI label = MetaLabel(__instance);
                if (label == null) return;

                string raw = label.text;
                if (string.IsNullOrEmpty(raw)) return;
                // 已追加过就不再重复
                if (raw.IndexOf(" · PeakCSR ", StringComparison.Ordinal) >= 0) return;

                string outText = _lastOut;
                if (!string.Equals(raw, _lastRaw, StringComparison.Ordinal) || outText == null)
                {
                    string rateToken = "PEAK RANKED " + RankedPeak.Plugin.DisplayVersion;
                    int idx = raw.IndexOf(rateToken, StringComparison.Ordinal);
                    if (idx < 0) return;

                    string insert = " · PeakCSR " + Plugin.PluginVersion;
                    int at = idx + rateToken.Length;
                    outText = raw.Substring(0, at) + insert + raw.Substring(at);
                    _lastRaw = raw;
                    _lastOut = outText;
                }
                if (label.text != outText) label.text = outText;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("timer.pcsrver"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 计时卡版本号追加异常: " + DiagOnce.Describe(ex, "timer.pcsrver"));
                }
            }
        }

        private static TextMeshProUGUI MetaLabel(NativeTimerPanel inst)
        {
            if (_metaLabel == null)
            {
                _metaLabel = AccessTools.FieldRefAccess<NativeTimerPanel, TextMeshProUGUI>("_metaLabel");
            }
            return _metaLabel(inst);
        }
    }
}
