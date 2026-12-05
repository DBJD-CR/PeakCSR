using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Localization;
using RankedPeak.Services;
using RankedPeak.Ui.Native;

namespace PeakCSR
{
    // 在原版大厅浏览器中为 PCSR 房间打上专属标识
    //
    // 用 Postfix 直接改写渲染后的两个文本字段:
    //   Title  -> 换成我们自己的赛制名 (原版只有 "xxx 的竞速", 不含赛制信息)
    //   Detail -> 前缀追加 PCSR 标记 (原版那串地图/天阶/路线常常全是占位符)
    [HarmonyPatch(typeof(RaceLobbyBrowser), "SetEntries")]
    public static class LobbyBrowserTagPatch
    {
        public static void Prefix(List<RaceLobbyEntry> entries)
        {
            if (entries == null) return;
            for (int i = 0; i < entries.Count; i++)
            {
                RaceLobbyEntry entry = entries[i];
                // 只给本版本写入的 PCSR 房打标签, 避免把原版房误标成排位房
                if (entry != null && RoomMagicCodec.IsCurrentCsrMagicMs(entry.AutoEndMs))
                {
                    if (!string.IsNullOrEmpty(entry.HostName) && !entry.HostName.StartsWith("[PCSR 1v1] ", StringComparison.Ordinal))
                    {
                        entry.HostName = "[PCSR 1v1] " + entry.HostName;
                    }
                }
            }
        }
    }

    // FillRow 的 Postfix: 改写已经算好的 Title / Detail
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

                PcsrRuleFormat format;
                int ascent;
                bool rated;
                RoomMagicCodec.ParseMagicAutoEndMs(entry.AutoEndMs, out format, out ascent, out rated);

                object titleObj = _rowTitle.GetValue(row);
                if (titleObj != null)
                {
                    // Title 是 TextMeshProUGUI, richText=false, 只能写纯文本
                    SetPlainText(titleObj, BuildTitle(entry, format, ascent, rated));
                }

                object detailObj = _rowDetail.GetValue(row);
                if (detailObj != null)
                {
                    // Detail 没关 richText, 可以用来上色
                    AppendDetail(detailObj, BuildTag(format, ascent, rated, entry));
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

        // 标题: 赛制全名 + 房主名
        private static string BuildTitle(RaceLobbyEntry entry, PcsrRuleFormat format, int ascent, bool rated)
        {
            string fmtName = MatchNaming.GetFormatDisplayName(format, ascent);
            string host = string.IsNullOrEmpty(entry.HostName) ? "?" : entry.HostName;
            // 去掉 Prefix 里加过的旧前缀, 避免 "PCSR" 重复出现
            const string oldPrefix = "[PCSR 1v1] ";
            if (host.StartsWith(oldPrefix, StringComparison.Ordinal)) host = host.Substring(oldPrefix.Length);
            return "[PCSR 1v1] " + fmtName + " · " + host;
        }

        // 详情行: PCSR 标记 + 是否计分 + 原版那串信息
        private static string BuildTag(PcsrRuleFormat format, int ascent, bool rated, RaceLobbyEntry entry)
        {
            string tag = PcsrColors.WrapBold(PcsrColors.AccentBlue, "PCSR 1v1");
            string rating = rated
                ? PcsrColors.Wrap(PcsrColors.Positive, "计分")
                : PcsrColors.Wrap(PcsrColors.Muted, "不计分");
            string asc = MatchNaming.GetAscentDisplayName(ascent);
            return tag + "   " + rating + "   " + asc + "   ";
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

        private static void AppendDetail(object textMeshPro, string prefix)
        {
            PropertyInfo prop = textMeshPro.GetType().GetProperty("text");
            if (prop == null) return;
            string current = prop.GetValue(textMeshPro, null) as string;
            if (string.IsNullOrEmpty(current))
            {
                if (prop.CanWrite) prop.SetValue(textMeshPro, prefix, null);
                return;
            }
            // 已经加过就不要重复叠加 (Render 会被反复调用)
            if (current.StartsWith(prefix, StringComparison.Ordinal)) return;
            if (prop.CanWrite) prop.SetValue(textMeshPro, prefix + current, null);
        }
    }
}
