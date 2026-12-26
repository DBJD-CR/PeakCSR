using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;

namespace PeakCSR
{
    // 其余 RANKED 界面里的 PCSR 昵称补全
    //
    // Live Race 悬浮面板 / 排名面板 / 计时卡已经由 StreamerAliasHudPatch 覆盖,
    // 这里补齐仍未走 HudAlias 的界面: 结算排名、总结面板、语音混音、玩家列表、
    // 自定义房间名单、聊天行、登机牌名单。统一只在 PCSR 房内生效
    internal static class NicknameUiUtil
    {
        public static RaceInfo ActiveOrLastRace()
        {
            try
            {
                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race != null) return race;
                RaceService svc = RaceService.Instance;
                return svc != null ? svc.LastFinishedRace : null;
            }
            catch
            {
                return null;
            }
        }

        // 结算后 CurrentRace 可能已清空, 房间判定要兼容 LastFinishedRace
        public static RaceInfo PcsrRace()
        {
            RaceInfo race = ActiveOrLastRace();
            if (race == null) return null;
            try
            {
                return RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs) ? race : null;
            }
            catch
            {
                return null;
            }
        }

        // 把文本里出现的参与者 Steam 名逐个换成展示名
        public static string SwapNames(string text, RaceInfo race)
        {
            if (string.IsNullOrEmpty(text) || race == null) return text;
            try
            {
                if (PcsrRace() == null) return text;
                string result = text;
                List<RaceParticipant> list = race.Participants;
                if (list == null) return text;
                for (int i = 0; i < list.Count; i++)
                {
                    RaceParticipant p = list[i];
                    if (p == null) continue;
                    string raw = p.PlayerName ?? "";
                    if (raw.Length < 2) continue;
                    string display = HudAlias.ResolveParticipantName(p);
                    if (string.IsNullOrEmpty(display) || string.Equals(display, raw, StringComparison.Ordinal)) continue;
                    result = MapRevealMask.ReplaceToken(result, raw, display);
                }
                return result;
            }
            catch
            {
                return text;
            }
        }

        public static string SwapNames(string text)
        {
            return SwapNames(text, ActiveOrLastRace());
        }
    }

    // 原版 EndScreen 排名列表
    [HarmonyPatch(typeof(EndScreenTakeover), "RefreshStandings")]
    public static class EndScreenNicknamePatch
    {
        private static FieldInfo _rowsField;

        public static void Postfix(EndScreenTakeover __instance)
        {
            try
            {
                if (__instance == null) return;
                RaceInfo race = NicknameUiUtil.PcsrRace();
                if (race == null) return;
                if (_rowsField == null) _rowsField = AccessTools.Field(typeof(EndScreenTakeover), "_standingRows");
                if (_rowsField == null) return;

                List<TextMeshProUGUI> rows = _rowsField.GetValue(__instance) as List<TextMeshProUGUI>;
                if (rows == null) return;
                for (int i = 0; i < rows.Count; i++)
                {
                    TextMeshProUGUI row = rows[i];
                    if (row == null || string.IsNullOrEmpty(row.text)) continue;
                    string replaced = NicknameUiUtil.SwapNames(row.text, race);
                    if (!string.Equals(replaced, row.text, StringComparison.Ordinal)) row.text = replaced;
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("nickname.endscreen"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 结算排名昵称替换异常: " + DiagOnce.Describe(ex, "nickname.endscreen"));
                }
            }
        }
    }

    // 总结面板里的名字在拼接前会先被 Truncate: 必须先换成昵称再截断, 否则截断后匹配不回原名
    [HarmonyPatch(typeof(RunSummaryPanel), "Truncate")]
    public static class RunSummaryTruncateNicknamePatch
    {
        public static void Prefix(ref string value)
        {
            try
            {
                if (string.IsNullOrEmpty(value)) return;
                string replaced = NicknameUiUtil.SwapNames(value);
                if (!string.IsNullOrEmpty(replaced)) value = replaced;
            }
            catch
            {
            }
        }
    }

    // RunSummaryPanel: 排名列表 / 对手(胜者)对比 / 幻影信息行
    [HarmonyPatch(typeof(RunSummaryPanel), "RefreshStandings")]
    public static class RunSummaryNicknamePatch
    {
        private static FieldInfo _standingField;
        private static FieldInfo _infoField;
        private static FieldInfo _deltaField;

        public static void Postfix(RunSummaryPanel __instance)
        {
            try
            {
                if (__instance == null) return;
                RaceInfo race = NicknameUiUtil.PcsrRace();
                if (race == null) return;

                if (_standingField == null) _standingField = AccessTools.Field(typeof(RunSummaryPanel), "_standingLines");
                if (_infoField == null) _infoField = AccessTools.Field(typeof(RunSummaryPanel), "_infoLines");
                if (_deltaField == null) _deltaField = AccessTools.Field(typeof(RunSummaryPanel), "_deltaLabel");

                SwapList(_standingField != null ? _standingField.GetValue(__instance) as List<TextMeshProUGUI> : null, race);
                SwapList(_infoField != null ? _infoField.GetValue(__instance) as List<TextMeshProUGUI> : null, race);

                TextMeshProUGUI delta = _deltaField != null ? _deltaField.GetValue(__instance) as TextMeshProUGUI : null;
                if (delta != null && !string.IsNullOrEmpty(delta.text))
                {
                    string replaced = NicknameUiUtil.SwapNames(delta.text, race);
                    if (!string.Equals(replaced, delta.text, StringComparison.Ordinal)) delta.text = replaced;
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("nickname.summary"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 总结面板昵称替换异常: " + DiagOnce.Describe(ex, "nickname.summary"));
                }
            }
        }

        private static void SwapList(List<TextMeshProUGUI> list, RaceInfo race)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                TextMeshProUGUI item = list[i];
                if (item == null || string.IsNullOrEmpty(item.text)) continue;
                string replaced = NicknameUiUtil.SwapNames(item.text, race);
                if (!string.Equals(replaced, item.text, StringComparison.Ordinal)) item.text = replaced;
            }
        }
    }

    // 语音混音面板每行
    [HarmonyPatch(typeof(RaceVoiceMixerPanel), "FillRow")]
    public static class VoiceMixerNicknamePatch
    {
        private static FieldInfo _nameField;

        public static void Postfix(object[] __args)
        {
            try
            {
                if (__args == null || __args.Length < 2) return;
                if (NicknameUiUtil.PcsrRace() == null) return;
                RaceParticipant p = __args[1] as RaceParticipant;
                object row = __args[0];
                if (p == null || row == null) return;

                if (_nameField == null) _nameField = AccessTools.Field(row.GetType(), "Name");
                if (_nameField == null) return;
                TextMeshProUGUI name = _nameField.GetValue(row) as TextMeshProUGUI;
                if (name == null || string.IsNullOrEmpty(name.text)) return;

                string raw = p.PlayerName ?? "";
                string display = HudAlias.ResolveParticipantName(p);
                if (string.IsNullOrEmpty(raw) || string.IsNullOrEmpty(display)) return;
                if (string.Equals(raw, display, StringComparison.Ordinal)) return;

                string replaced = MapRevealMask.ReplaceToken(name.text, raw, display);
                if (!string.Equals(replaced, name.text, StringComparison.Ordinal)) name.text = replaced;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("nickname.voicemixer"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 语音面板昵称替换异常: " + DiagOnce.Describe(ex, "nickname.voicemixer"));
                }
            }
        }
    }

    // 玩家列表弹窗 (旁观者/踢人)
    [HarmonyPatch(typeof(RacePlayersModal), "BuildParticipants")]
    public static class PlayersModalNicknamePatch
    {
        public static void Postfix(RectTransform host)
        {
            try
            {
                if (host == null) return;
                RaceInfo race = NicknameUiUtil.PcsrRace();
                if (race == null) return;

                TextMeshProUGUI[] texts = host.GetComponentsInChildren<TextMeshProUGUI>(true);
                if (texts == null) return;
                for (int i = 0; i < texts.Length; i++)
                {
                    TextMeshProUGUI text = texts[i];
                    if (text == null || string.IsNullOrEmpty(text.text)) continue;
                    string replaced = NicknameUiUtil.SwapNames(text.text, race);
                    if (!string.Equals(replaced, text.text, StringComparison.Ordinal)) text.text = replaced;
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("nickname.playersmodal"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 玩家列表昵称替换异常: " + DiagOnce.Describe(ex, "nickname.playersmodal"));
                }
            }
        }
    }

    // 自定义房间名单 (F11 菜单)
    [HarmonyPatch(typeof(CustomRunModal), "RefreshRaceSection")]
    public static class CustomRoomNicknamePatch
    {
        private static FieldInfo _rowsField;
        private static FieldInfo _standingsField;

        public static void Postfix(CustomRunModal __instance, RaceInfo race)
        {
            try
            {
                if (__instance == null || race == null) return;
                if (NicknameUiUtil.PcsrRace() == null) return;

                if (_rowsField == null) _rowsField = AccessTools.Field(typeof(CustomRunModal), "_participantRows");
                if (_standingsField == null) _standingsField = AccessTools.Field(typeof(CustomRunModal), "_standings");
                if (_rowsField == null || _standingsField == null) return;

                List<TextMeshProUGUI> rows = _rowsField.GetValue(__instance) as List<TextMeshProUGUI>;
                List<RaceParticipant> standings = _standingsField.GetValue(__instance) as List<RaceParticipant>;
                if (rows == null || standings == null) return;

                for (int i = 0; i < rows.Count && i < standings.Count; i++)
                {
                    TextMeshProUGUI row = rows[i];
                    RaceParticipant p = standings[i];
                    if (row == null || p == null || string.IsNullOrEmpty(row.text)) continue;
                    string raw = p.PlayerName ?? "";
                    string display = HudAlias.ResolveParticipantName(p);
                    if (arrowEmpty(raw) || string.IsNullOrEmpty(display)) continue;
                    if (string.Equals(raw, display, StringComparison.Ordinal)) continue;
                    string replaced = MapRevealMask.ReplaceToken(row.text, raw, display);
                    if (!string.Equals(replaced, row.text, StringComparison.Ordinal)) row.text = replaced;
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("nickname.customroom"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 房间名单昵称替换异常: " + DiagOnce.Describe(ex, "nickname.customroom"));
                }
            }
        }

        private static bool arrowEmpty(string s)
        {
            return string.IsNullOrEmpty(s) || s.Length < 2;
        }
    }

    // 左下角聊天框文本格式化统一由 LiveChatPresentation 在 Format Prefix 中接管

    // 登机牌上的参赛名单
    [HarmonyPatch(typeof(RankedPeak.Patches.BoardingPassPatch), "ShowRaceInfo")]
    public static class BoardingPassNicknamePatch
    {
        public static void Postfix(BoardingPass boardingPass)
        {
            try
            {
                if ((UnityEngine.Object)(object)boardingPass == (UnityEngine.Object)null) return;
                if (boardingPass.ascentDesc == null) return;
                RaceInfo race = NicknameUiUtil.PcsrRace();
                if (race == null) return;

                string raw = boardingPass.ascentDesc.text;
                if (string.IsNullOrEmpty(raw)) return;
                string replaced = NicknameUiUtil.SwapNames(raw, race);
                if (!string.Equals(replaced, raw, StringComparison.Ordinal))
                {
                    boardingPass.ascentDesc.text = replaced;
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("nickname.boardingpass"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 登机牌昵称替换异常: " + DiagOnce.Describe(ex, "nickname.boardingpass"));
                }
            }
        }
    }
}
