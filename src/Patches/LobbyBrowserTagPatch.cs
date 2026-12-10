using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RankedPeak.Services;
using RankedPeak.Ui.Native;

namespace PeakCSR
{
    // 在原版大厅浏览器中为 PCSR 房间打上专属标识
    //
    // 文本按信息价值从高到低排, 长度压进可见区
    //   Title  -> 赛制短名 · 难度短名 · 房主名   (纯文本, 房主名放最后可被省略)
    //   Detail -> PCSR 1v1 · 计分/不计分 · 无幽灵 [· 自定义规则][· 语音]
    [HarmonyPatch(typeof(RaceLobbyBrowser), "FillRow")]
    public static class LobbyBrowserRowRenderPatch
    {
        // Row 是 RaceLobbyBrowser 的私有嵌套类, 只能反射取字段
        private static FieldInfo _rowTitle;
        private static FieldInfo _rowDetail;
        private static FieldInfo _rowEntry;
        private static bool _fieldsResolved;
        private static bool _fieldsMissing;

        public static void Postfix(object row)
        {
            try
            {
                if (row == null) return;
                if (!ResolveFields(row.GetType())) return;

                RaceLobbyEntry entry = _rowEntry.GetValue(row) as RaceLobbyEntry;
                if (entry == null) return;
                if (!RoomMagicCodec.IsCurrentCsrMagicMs(entry.AutoEndMs)) return;
                // 版本不兼容的房: 原版会用 Reason 控件写明原因并把标题变灰,
                // 这里不接管, 免得盖掉那句最需要被看到的提示
                if (!entry.Compatible) return;

                PcsrRuleFormat format;
                int ascent;
                bool rated;
                RoomMagicCodec.ParseMagicAutoEndMs(entry.AutoEndMs, out format, out ascent, out rated);

                object titleObj = _rowTitle.GetValue(row);
                if (titleObj != null)
                {
                    // Title 是 TextMeshProUGUI, richText=false, 只能写纯文本
                    SetPlainText(titleObj, BuildTitle(entry, format, ascent));
                }

                object detailObj = _rowDetail.GetValue(row);
                if (detailObj != null)
                {
                    // Detail 没关 richText, 可以用颜色区分计分状态
                    SetPlainText(detailObj, BuildDetail(rated, entry));
                }
            }
            catch
            {
                // 展示层补丁绝不能让原版渲染崩掉
            }
        }

        // Row 的私有字段只在第一次用时反射一次
        private static bool ResolveFields(Type rowType)
        {
            if (_fieldsResolved) return !_fieldsMissing;
            _fieldsResolved = true;
            try
            {
                _rowTitle = rowType.GetField("Title", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                _rowDetail = rowType.GetField("Detail", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                _rowEntry = rowType.GetField("Entry", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            }
            catch
            {
            }
            if (_rowTitle == null || _rowDetail == null || _rowEntry == null)
            {
                _fieldsMissing = true;
                PcsrLog.LogWarning("[PeakCSR] 大厅标识补丁: 未能反射到 Row 字段, PCSR 标识不会显示。");
                return false;
            }
            return true;
        }

        // 赛制短名: 与赛制全名区分, 不用 "局 (难度)" 这种长句
        private static string ShortFormatName(PcsrRuleFormat format)
        {
            switch (format)
            {
                case PcsrRuleFormat.HardcoreAscent4:
                    return CsrLoc.T("format.short.hardcore");
                case PcsrRuleFormat.BiomeSprint:
                    return CsrLoc.T("format.short.sprint");
                default:
                    return CsrLoc.T("format.short.standard");
            }
        }

        // 标题: 赛制短名 · 难度短名 · 房主名
        // 房主名刻意放最后: 超宽时被省略的是它, 赛制与难度永远可见
        private static string BuildTitle(RaceLobbyEntry entry, PcsrRuleFormat format, int ascent)
        {
            string host = string.IsNullOrEmpty(entry.HostName) ? "?" : entry.HostName;
            return ShortFormatName(format) + " · " + MatchNaming.GetAscentShortName(ascent) + " · " + host;
        }

        // 详情行: 完全替换原版长串, 只保留 PCSR 语义上的关键信息
        private static string BuildDetail(bool rated, RaceLobbyEntry entry)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(PcsrColors.WrapBold(PcsrColors.AccentBlue, "PCSR 1v1"));
            sb.Append(" · ");
            sb.Append(rated
                ? PcsrColors.Wrap(PcsrColors.Positive, CsrLoc.T("browse.pcsr.rated"))
                : PcsrColors.Wrap(PcsrColors.Muted, CsrLoc.T("browse.pcsr.unrated")));
            sb.Append(" · ");
            sb.Append(CsrLoc.T("browse.pcsr.noghost"));

            // 房主能改规则/开语音时, 这是玩家进房前唯一能看到的警讯
            if (entry.CustomRules > 0)
            {
                sb.Append(" · ");
                sb.Append(PcsrColors.Wrap(PcsrColors.Danger, CsrLoc.T("browse.pcsr.custom")));
            }
            if (entry.VoiceChat)
            {
                sb.Append(" · ");
                sb.Append(CsrLoc.T("browse.pcsr.voice"));
            }
            return sb.ToString();
        }

        private static void SetPlainText(object textMeshPro, string value)
        {
            // TextMeshProUGUI.text 是属性, 拖一个 setter 出来
            PropertyInfo prop = textMeshPro.GetType().GetProperty("text");
            if (prop != null && prop.CanWrite)
            {
                prop.SetValue(textMeshPro, value, null);
            }
        }
    }
}
