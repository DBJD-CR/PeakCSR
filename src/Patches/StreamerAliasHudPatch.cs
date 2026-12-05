using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;
using RankedPeak.Ui;
using TMPro;

namespace PeakCSR
{
    // 主播模式: 只改本地 HUD 上对手的 ID, 数据本体与战报上报一律不动
    //
    // 三个出口分工 (均只在 PCSR 房内生效):
    //   RaceHudOverlay.ShortName -> 悬浮面板每一行的名字 (唯一打名字的必经点)
    //   GhostNameTag.Create      -> 世界里幽灵头顶名牌
    //   NativeTimerPanel         -> 左上计时卡 "正在观战 X"
    // 别名按对局稳定: 同一间房内始终是同一个 "童子军#XXXX"
    internal static class HudAlias
    {
        // 前缀走 i18n, 编号是四位稳定哈希
        private const string PrefixKey = "hud.alias.opponent";
        private const int AliasNumbers = 10000;

        // 当前别名绑定的房间 key 与结果
        private static string _key;
        private static string _alias;

        // 本机名字每帧只取一次
        private static string _selfName;
        private static int _selfFrame = int.MinValue;

        public static bool Enabled
        {
            get
            {
                try
                {
                    Plugin p = Plugin.Instance;
                    return p != null && p.StreamerMode != null && p.StreamerMode.Value;
                }
                catch
                {
                    return false;
                }
            }
        }

        // 同一间房稳定, 换房换号; 取不到房码时退化为固定别名
        public static string ForOpponent(RaceInfo race)
        {
            string key = (race != null ? race.InviteCode : null) ?? "";
            if (key.Length == 0) key = "-";
            if (!string.Equals(key, _key, StringComparison.Ordinal))
            {
                _key = key;
                _alias = BuildAlias(key);
            }
            return _alias;
        }

        // FNV-1a: 自己算, 不吃 string.GetHashCode 的进程级随机化
        private static string BuildAlias(string key)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < key.Length; i++)
            {
                hash ^= key[i];
                hash *= 16777619u;
            }
            int number = (int)(hash % AliasNumbers);
            string prefix = CsrLoc.T(PrefixKey);
            if (string.IsNullOrEmpty(prefix)) prefix = "童子军";
            return prefix + "#" + number.ToString("D4", CultureInfo.InvariantCulture);
        }

        // 空名字交给原版显示"匿名", 不替换
        public static bool IsSelfName(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            string self = SelfName();
            return self.Length > 0 && string.Equals(name, self, StringComparison.Ordinal);
        }

        // 本机 Steam 名优先; 取不到时回退到房里 SteamId 与本地一致的那一行
        private static string SelfName()
        {
            int frame = UnityEngine.Time.frameCount;
            if (frame == _selfFrame) return _selfName;
            _selfFrame = frame;

            string name = "";
            try { name = PlayerNameSanitizer.Current("") ?? ""; }
            catch { }

            if (name.Length == 0)
            {
                try
                {
                    RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                    if (race != null)
                    {
                        List<RaceParticipant> list = race.Participants;
                        for (int i = 0; i < list.Count; i++)
                        {
                            RaceParticipant p = list[i];
                            if (p != null && PcsrLiveRaceGate.IsSelf(p))
                            {
                                name = p.PlayerName ?? "";
                                break;
                            }
                        }
                    }
                }
                catch { }
            }

            _selfName = name;
            return name;
        }

        // 把一段已拼好的文本里的对手真名换成别名 (计时卡这类场景)
        // 单字名字会命中太多无关文本, 直接跳过不处理
        public static string MaskText(string text, RaceInfo race)
        {
            if (string.IsNullOrEmpty(text) || race == null) return text;
            string alias = ForOpponent(race);
            string masked = text;
            try
            {
                List<RaceParticipant> list = race.Participants;
                for (int i = 0; i < list.Count; i++)
                {
                    RaceParticipant p = list[i];
                    if (p == null || p.IsSpectator) continue;
                    if (PcsrLiveRaceGate.IsSelf(p)) continue;
                    string name = p.PlayerName;
                    if (string.IsNullOrEmpty(name) || name.Length < 2) continue;
                    masked = MapRevealMask.ReplaceToken(masked, name, alias);
                }
            }
            catch
            {
                return text;
            }
            return masked;
        }
    }

    // Race 悬浮面板每行的名字都从这个方法出来, 一个前缀就覆盖全部行
    // 签名里有默认参数 maxChars, 反射按参数名匹配, 只声明 name 即可
    [HarmonyPatch(typeof(RaceHudOverlay), "ShortName")]
    public static class RaceHudAliasPatch
    {
        public static void Prefix(ref string name)
        {
            try
            {
                if (!HudAlias.Enabled) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                if (HudAlias.IsSelfName(name)) return;
                name = HudAlias.ForOpponent(PcsrLiveRaceGate.CurrentRace);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 主播模式 HUD 行名替换异常: " + ex.Message);
            }
        }
    }

    // 幽灵头顶名牌: 观战视角下会显示对手真名
    [HarmonyPatch(typeof(GhostNameTag), "Create")]
    public static class GhostNameTagAliasPatch
    {
        public static void Prefix(ref string name)
        {
            try
            {
                if (!HudAlias.Enabled) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                if (HudAlias.IsSelfName(name)) return;
                name = HudAlias.ForOpponent(PcsrLiveRaceGate.CurrentRace);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 主播模式幽灵名牌替换异常: " + ex.Message);
            }
        }
    }

    // 左上计时卡的 "观战中" / "切换回自己" 两处都会拼上观战对象的名字
    // 文本已由 RANKED 拼好, 只能按真名替换成别名
    [HarmonyPatch(typeof(NativeTimerPanel), "RefreshContent")]
    public static class TimerPanelAliasPatch
    {
        private static AccessTools.FieldRef<NativeTimerPanel, TextMeshProUGUI> _metaLabel;

        public static void Postfix(NativeTimerPanel __instance)
        {
            try
            {
                if (__instance == null) return;
                if (!HudAlias.Enabled) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;

                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race == null) return;

                TextMeshProUGUI label = MetaLabel(__instance);
                if (label == null) return;

                string raw = label.text;
                if (string.IsNullOrEmpty(raw)) return;

                string masked = HudAlias.MaskText(raw, race);
                if (masked != null && !string.Equals(raw, masked, StringComparison.Ordinal))
                {
                    label.text = masked;
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 主播模式计时卡替换异常: " + ex.Message);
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
