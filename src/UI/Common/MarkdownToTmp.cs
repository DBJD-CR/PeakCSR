using System;
using System.Text;

namespace PeakCSR
{
    // 轻量 Markdown -> TMP 富文本渲染器 (用于收件箱远端通知)
    // 支持: 标题 / 段落 / 引用 / 无序与有序列表 / 分隔线 / 行内代码 / 围栏代码块 /
    //       表格(降级为列分隔文本) / 粗体 / 斜体 / 删除线 / 链接
    public static class MarkdownToTmp
    {
        private const string CodeColor = PcsrColors.GoldNum;
        private const string MutedColor = PcsrColors.Muted;
        private const string QuoteColor = PcsrColors.VoidTone;

        // 远端正文 -> TMP 富文本
        public static string ToRichText(string markdown)
        {
            if (string.IsNullOrEmpty(markdown)) return "";
            string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            StringBuilder sb = new StringBuilder(markdown.Length + 96);
            bool inFence = false;

            for (int li = 0; li < lines.Length; li++)
            {
                string line = lines[li] ?? "";
                string trimmedStart = line.TrimStart();

                // 围栏代码块
                if (trimmedStart.StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }
                if (inFence)
                {
                    sb.Append("<color=#").Append(CodeColor).Append(">");
                    AppendEscaped(sb, line);
                    sb.Append("</color>\n");
                    continue;
                }

                // 空行: 段落间隔
                if (trimmedStart.Length == 0)
                {
                    sb.Append('\n');
                    continue;
                }

                // 分隔线
                if (IsRule(trimmedStart))
                {
                    sb.Append("<color=#").Append(MutedColor).Append(">--------------------</color>\n");
                    continue;
                }

                // 标题
                int headingLevel = HeadingLevel(trimmedStart);
                if (headingLevel > 0)
                {
                    string heading = trimmedStart.Substring(headingLevel).Trim();
                    heading = TrimTrailingHashes(heading);
                    int pct = headingLevel == 1 ? 145 : headingLevel == 2 ? 128 : headingLevel == 3 ? 116 : 106;
                    sb.Append("<size=").Append(pct).Append("%><b>");
                    sb.Append(RenderInline(heading));
                    sb.Append("</b></size>\n");
                    continue;
                }

                // 表格
                if (trimmedStart.StartsWith("|", StringComparison.Ordinal) && trimmedStart.LastIndexOf('|') > 0)
                {
                    if (IsTableSeparator(trimmedStart)) continue;
                    AppendTableRow(sb, trimmedStart);
                    continue;
                }

                // 引用
                if (trimmedStart.StartsWith(">", StringComparison.Ordinal))
                {
                    int depth = 0;
                    while (depth < trimmedStart.Length && trimmedStart[depth] == '>') depth++;
                    string quote = trimmedStart.Substring(depth);
                    if (quote.Length > 0 && quote[0] == ' ') quote = quote.Substring(1);
                    sb.Append("<color=#").Append(QuoteColor).Append(">| </color>");
                    for (int d = 1; d < depth; d++) sb.Append("  ");
                    sb.Append(RenderInline(quote)).Append('\n');
                    continue;
                }

                // 列表项
                ListItemInfo item = ListItemInfo.Parse(line);
                if (item.IsList)
                {
                    string indent = new string(' ', Math.Min(item.Level, 4) * 2);
                    sb.Append(indent);
                    if (item.Ordered) sb.Append(item.Number).Append(". ");
                    else sb.Append("• ");
                    sb.Append(RenderInline(item.Text)).Append('\n');
                    continue;
                }

                // 普通段落
                sb.Append(RenderInline(line.TrimEnd())).Append('\n');
            }

            return sb.ToString().TrimEnd('\n');
        }

        // 远端正文 -> 单行纯文本 (用于列表行预览, 避免富文本 Ellipsis 空网格)
        public static string ToPlainText(string markdown)
        {
            if (string.IsNullOrEmpty(markdown)) return "";
            string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            StringBuilder sb = new StringBuilder(markdown.Length);
            bool inFence = false;

            for (int li = 0; li < lines.Length; li++)
            {
                string line = lines[li] ?? "";
                string trimmedStart = line.TrimStart();
                if (trimmedStart.StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }

                string piece;
                if (inFence)
                {
                    piece = line;
                }
                else if (trimmedStart.Length == 0)
                {
                    continue;
                }
                else if (IsRule(trimmedStart))
                {
                    piece = "----------";
                }
                else
                {
                    int headingLevel = HeadingLevel(trimmedStart);
                    if (headingLevel > 0)
                    {
                        string heading = trimmedStart.Substring(headingLevel).Trim();
                        piece = StripInline(TrimTrailingHashes(heading));
                    }
                    else if (trimmedStart.StartsWith("|", StringComparison.Ordinal) && trimmedStart.LastIndexOf('|') > 0)
                    {
                        if (IsTableSeparator(trimmedStart)) continue;
                        piece = TableRowPlain(trimmedStart);
                    }
                    else if (trimmedStart.StartsWith(">", StringComparison.Ordinal))
                    {
                        string quote = trimmedStart.TrimStart('>').TrimStart();
                        piece = StripInline(quote);
                    }
                    else
                    {
                        ListItemInfo item = ListItemInfo.Parse(line);
                        if (item.IsList) piece = (item.Ordered ? item.Number + ". " : "• ") + StripInline(item.Text);
                        else piece = StripInline(line.Trim());
                    }
                }

                if (string.IsNullOrEmpty(piece)) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(piece);
            }

            return sb.ToString();
        }

        // 自动识别明显的 Markdown 块级语法 (兼容未声明 content_format 的历史通知)
        public static bool LooksLikeMarkdown(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (text.IndexOf("```", StringComparison.Ordinal) >= 0) return true;
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string t = (lines[i] ?? "").TrimStart();
                if (t.Length == 0) continue;
                if (HeadingLevel(t) > 0) return true;
                if (t.StartsWith("> ", StringComparison.Ordinal)) return true;
                if (t.StartsWith("- ", StringComparison.Ordinal)
                    || t.StartsWith("* ", StringComparison.Ordinal)
                    || t.StartsWith("+ ", StringComparison.Ordinal)) return true;
                if (IsRule(t)) return true;
                if (t.StartsWith("|", StringComparison.Ordinal) && IsTableSeparator(t)) return true;
                ListItemInfo item = ListItemInfo.Parse(lines[i] ?? "");
                if (item.IsList && item.Ordered) return true;
            }
            return text.IndexOf("**", StringComparison.Ordinal) >= 0
                || text.IndexOf("~~", StringComparison.Ordinal) >= 0
                || text.IndexOf('`') >= 0;
        }

        // ===== 块级辅助 =====

        private static int HeadingLevel(string trimmedStart)
        {
            int level = 0;
            while (level < trimmedStart.Length && trimmedStart[level] == '#') level++;
            if (level >= 1 && level <= 6 && level < trimmedStart.Length
                && (trimmedStart[level] == ' ' || trimmedStart[level] == '\t'))
            {
                return level;
            }
            return 0;
        }

        private static string TrimTrailingHashes(string s)
        {
            int end = s.Length;
            while (end > 0 && s[end - 1] == '#') end--;
            return s.Substring(0, end).Trim();
        }

        private static bool IsRule(string trimmedStart)
        {
            if (string.IsNullOrEmpty(trimmedStart)) return false;
            char marker = '\0';
            int count = 0;
            for (int i = 0; i < trimmedStart.Length; i++)
            {
                char c = trimmedStart[i];
                if (c == ' ' || c == '\t') continue;
                if (c != '-' && c != '*' && c != '_') return false;
                if (marker == '\0') marker = c;
                else if (marker != c) return false;
                count++;
            }
            return count >= 3;
        }

        private static bool IsTableSeparator(string trimmedStart)
        {
            if (string.IsNullOrEmpty(trimmedStart) || trimmedStart.IndexOf('-') < 0) return false;
            for (int i = 0; i < trimmedStart.Length; i++)
            {
                char c = trimmedStart[i];
                if (c == '|' || c == '-' || c == ':' || c == ' ' || c == '\t') continue;
                return false;
            }
            return true;
        }

        private static void AppendTableRow(StringBuilder sb, string line)
        {
            string[] cells = SplitTableRow(line);
            for (int i = 0; i < cells.Length; i++)
            {
                if (i > 0) sb.Append("  <color=#").Append(MutedColor).Append(">|</color>  ");
                sb.Append(RenderInline(cells[i]));
            }
            sb.Append('\n');
        }

        private static string TableRowPlain(string line)
        {
            string[] cells = SplitTableRow(line);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < cells.Length; i++)
            {
                if (i > 0) sb.Append(" | ");
                sb.Append(StripInline(cells[i]));
            }
            return sb.ToString();
        }

        private static string[] SplitTableRow(string line)
        {
            string t = line.Trim();
            if (t.StartsWith("|", StringComparison.Ordinal)) t = t.Substring(1);
            if (t.EndsWith("|", StringComparison.Ordinal)) t = t.Substring(0, t.Length - 1);
            string[] raw = t.Split('|');
            for (int i = 0; i < raw.Length; i++) raw[i] = raw[i].Trim();
            return raw;
        }

        private struct ListItemInfo
        {
            public bool IsList;
            public bool Ordered;
            public int Number;
            public int Level;
            public string Text;

            public static ListItemInfo Parse(string line)
            {
                ListItemInfo info = new ListItemInfo { Text = line ?? "" };
                if (string.IsNullOrEmpty(line)) return info;
                int i = 0;
                int indent = 0;
                while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
                {
                    indent += line[i] == '\t' ? 2 : 1;
                    i++;
                }
                info.Level = indent / 2;
                if (i >= line.Length) return info;

                char c = line[i];
                if ((c == '-' || c == '*' || c == '+')
                    && i + 1 < line.Length && (line[i + 1] == ' ' || line[i + 1] == '\t'))
                {
                    info.IsList = true;
                    info.Ordered = false;
                    info.Text = line.Substring(i + 2).TrimStart();
                    return info;
                }

                int num = 0;
                int j = i;
                while (j < line.Length && line[j] >= '0' && line[j] <= '9')
                {
                    num = num * 10 + (line[j] - '0');
                    j++;
                }
                if (j > i && j + 1 < line.Length
                    && (line[j] == '.' || line[j] == ')')
                    && (line[j + 1] == ' ' || line[j + 1] == '\t'))
                {
                    info.IsList = true;
                    info.Ordered = true;
                    info.Number = num;
                    info.Text = line.Substring(j + 2).TrimStart();
                    return info;
                }
                return info;
            }
        }

        // ===== 行内解析 =====

        private static string RenderInline(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length + 16);
            int i = 0;
            int len = text.Length;
            while (i < len)
            {
                char c = text[i];

                // 行内代码
                if (c == '`')
                {
                    int end = text.IndexOf('`', i + 1);
                    if (end > i + 1)
                    {
                        sb.Append("<color=#").Append(CodeColor).Append(">");
                        AppendEscaped(sb, text.Substring(i + 1, end - i - 1));
                        sb.Append("</color>");
                        i = end + 1;
                        continue;
                    }
                }

                // 粗体 ** / __
                if (i + 1 < len
                    && ((c == '*' && text[i + 1] == '*') || (c == '_' && text[i + 1] == '_'))
                    && IsEmphasisStart(text, i))
                {
                    string marker = c == '*' ? "**" : "__";
                    int end = text.IndexOf(marker, i + 2, StringComparison.Ordinal);
                    if (end > i + 1)
                    {
                        sb.Append("<b>");
                        sb.Append(RenderInline(text.Substring(i + 2, end - i - 2)));
                        sb.Append("</b>");
                        i = end + 2;
                        continue;
                    }
                }

                // 删除线 ~~
                if (i + 1 < len && c == '~' && text[i + 1] == '~')
                {
                    int end = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                    if (end > i + 1)
                    {
                        sb.Append("<s>");
                        sb.Append(RenderInline(text.Substring(i + 2, end - i - 2)));
                        sb.Append("</s>");
                        i = end + 2;
                        continue;
                    }
                }

                // 斜体 * / _
                if (c == '*' || c == '_')
                {
                    if (c == '_' && i > 0 && char.IsLetterOrDigit(text[i - 1]))
                    {
                        // snake_case 里的下划线按普通字符处理
                    }
                    else
                    {
                        int end = text.IndexOf(c, i + 1);
                        if (end > i + 1 && !(end + 1 < len && text[end + 1] == c)
                            && !(c == '_' && end + 1 < len && char.IsLetterOrDigit(text[end + 1])))
                        {
                            sb.Append("<i>");
                            sb.Append(RenderInline(text.Substring(i + 1, end - i - 1)));
                            sb.Append("</i>");
                            i = end + 1;
                            continue;
                        }
                    }
                }

                // 链接 [text](url)
                if (c == '[')
                {
                    int close = text.IndexOf(']', i + 1);
                    if (close > i && close + 1 < len && text[close + 1] == '(')
                    {
                        int endParen = text.IndexOf(')', close + 2);
                        if (endParen > close + 1)
                        {
                            string label = text.Substring(i + 1, close - i - 1);
                            string url = text.Substring(close + 2, endParen - close - 2).Trim();
                            if (string.IsNullOrEmpty(label)) label = url;
                            string safeUrl = EscapeAttribute(url);
                            sb.Append("<link=\"").Append(safeUrl).Append("\"><color=#")
                              .Append(PcsrColors.AccentBlue).Append("><u>");
                            sb.Append(RenderInline(label));
                            sb.Append("</u></color></link>");
                            i = endParen + 1;
                            continue;
                        }
                    }
                }

                // 普通字符片段
                int start = i;
                while (i < len)
                {
                    char ch = text[i];
                    if (ch == '`' || ch == '*' || ch == '_' || ch == '~' || ch == '[') break;
                    i++;
                }
                if (i == start)
                {
                    AppendEscaped(sb, c.ToString());
                    i++;
                }
                else
                {
                    AppendEscaped(sb, text.Substring(start, i - start));
                }
            }
            return sb.ToString();
        }

        private static bool IsEmphasisStart(string text, int i)
        {
            // 中文汉字属于 Unicode Letter, 不能用 IsLetterOrDigit 排除前字 (否则 中文**粗体** 会失效)
            if (i > 0)
            {
                char prev = text[i - 1];
                if (prev < 0x2E80 && char.IsLetterOrDigit(prev)) return false;
            }
            return true;
        }

        public static string EscapeAttribute(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            // TMP <link="..."> 不解析 HTML 实体, 仅剔除会破坏标签边界的字符
            return value.Replace("\"", "").Replace("<", "").Replace(">", "").Replace("\n", "").Replace("\r", "");
        }

        private static void AppendEscaped(StringBuilder sb, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '<') sb.Append("<noparse><</noparse>");
                else sb.Append(c);
            }
        }

        // 纯文本预览 (剥离常见行内 Markdown 标记)
        private static string StripInline(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length);
            int i = 0;
            int len = text.Length;
            while (i < len)
            {
                char c = text[i];
                if (c == '`')
                {
                    int end = text.IndexOf('`', i + 1);
                    if (end > i + 1)
                    {
                        sb.Append(text, i + 1, end - i - 1);
                        i = end + 1;
                        continue;
                    }
                }
                if (c == '[')
                {
                    int close = text.IndexOf(']', i + 1);
                    if (close > i && close + 1 < len && text[close + 1] == '(')
                    {
                        int endParen = text.IndexOf(')', close + 2);
                        if (endParen > close + 1)
                        {
                            string label = text.Substring(i + 1, close - i - 1);
                            string url = text.Substring(close + 2, endParen - close - 2).Trim();
                            sb.Append(string.IsNullOrEmpty(label) ? url : label);
                            i = endParen + 1;
                            continue;
                        }
                    }
                }
                if (c == '*' || c == '~' || (c == '_' && !(i > 0 && char.IsLetterOrDigit(text[i - 1]))))
                {
                    if (i + 1 < len && text[i + 1] == c) i += 2;
                    else i++;
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }
    }
}
