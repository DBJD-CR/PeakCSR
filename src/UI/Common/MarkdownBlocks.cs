using System;
using System.Collections.Generic;

namespace PeakCSR
{
    public enum MdBlockKind
    {
        Heading,
        Paragraph,
        Quote,
        List,
        Rule,
        CodeBlock,
        Table
    }

    public sealed class MdQuoteLine
    {
        public int Depth;
        public string Text = "";
    }

    public sealed class MdListItem
    {
        public int Level;
        public bool Ordered;
        public int Number;
        public string Text = "";
    }

    public sealed class MdBlock
    {
        public MdBlockKind Kind;
        public int Level;
        public string Text = "";
        public string Language = "";
        public string FenceMarker = "```";
        public readonly List<MdQuoteLine> QuoteLines = new List<MdQuoteLine>();
        public readonly List<MdListItem> ListItems = new List<MdListItem>();
        public string[] Headers = new string[0];
        // 0=左对齐 1=居中 2=右对齐
        public int[] Aligns = new int[0];
        public readonly List<string[]> Rows = new List<string[]>();
    }

    // Markdown 块级结构解析: 连续同组行合并为块, 供原生 UI 构建器按块布局
    public static class MarkdownBlocks
    {
        public static List<MdBlock> Parse(string markdown)
        {
            List<MdBlock> blocks = new List<MdBlock>();
            if (string.IsNullOrEmpty(markdown)) return blocks;

            string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            List<string> paraLines = new List<string>();
            MdBlock listBlock = null;
            MdBlock quoteBlock = null;
            MdBlock codeBlock = null;
            MdBlock tableBlock = null;

            Action flushPara = delegate
            {
                if (paraLines.Count == 0) return;
                blocks.Add(new MdBlock { Kind = MdBlockKind.Paragraph, Text = string.Join("\n", paraLines.ToArray()) });
                paraLines.Clear();
            };
            Action resetInlineGroups = delegate
            {
                listBlock = null;
                quoteBlock = null;
            };

            for (int li = 0; li < lines.Length; li++)
            {
                string line = lines[li] ?? "";
                string trimmed = line.TrimStart();

                // 代码围栏
                if (codeBlock != null)
                {
                    if (trimmed.StartsWith(codeBlock.FenceMarker, StringComparison.Ordinal))
                    {
                        codeBlock = null;
                    }
                    else
                    {
                        codeBlock.Text = codeBlock.Text.Length == 0 ? line : codeBlock.Text + "\n" + line;
                    }
                    continue;
                }

                if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                {
                    flushPara();
                    resetInlineGroups();
                    tableBlock = null;
                    string fence = trimmed.StartsWith("```", StringComparison.Ordinal) ? "```" : "~~~";
                    string lang = trimmed.Substring(3).Trim();
                    int spaceIdx = lang.IndexOfAny(new[] { ' ', '\t' });
                    if (spaceIdx >= 0) lang = lang.Substring(0, spaceIdx);
                    codeBlock = new MdBlock { Kind = MdBlockKind.CodeBlock, Language = lang, FenceMarker = fence };
                    blocks.Add(codeBlock);
                    continue;
                }

                // 表格: 表头行 + 下一行分隔线, 或紧跟前一张表格行的连续表格行 (空行即断表)
                bool tableLine = trimmed.StartsWith("|", StringComparison.Ordinal) && trimmed.LastIndexOf('|') > 0;
                if (tableLine && IsTableSeparator(trimmed))
                {
                    if (tableBlock != null) continue; // 已消费过分隔行, 多余的分隔行忽略
                    // 孤立的 |---| 分隔行: 若前一行也是表格行则跳过, 否则当普通文本
                    bool prevWasTable = li > 0 && (lines[li - 1] ?? "").TrimStart().StartsWith("|", StringComparison.Ordinal);
                    if (prevWasTable) continue;
                    tableBlock = null;
                }
                else if (tableLine)
                {
                    string[] cells = SplitTableRow(trimmed);
                    if (tableBlock != null)
                    {
                        tableBlock.Rows.Add(NormalizeCells(cells, tableBlock.Headers.Length));
                        continue;
                    }

                    bool nextIsSep = li + 1 < lines.Length && IsTableSeparator((lines[li + 1] ?? "").TrimStart());
                    if (nextIsSep)
                    {
                        flushPara();
                        resetInlineGroups();
                        tableBlock = new MdBlock { Kind = MdBlockKind.Table, Headers = cells, Aligns = ParseAlignments(lines[li + 1], cells.Length) };
                        blocks.Add(tableBlock);
                        li++;
                        continue;
                    }
                    // 不满足表格语法则按普通段落处理, 落到下方段落分支
                    tableBlock = null;
                }
                else
                {
                    tableBlock = null;
                }

                if (trimmed.Length == 0)
                {
                    flushPara();
                    resetInlineGroups();
                    continue;
                }

                // 分隔线
                if (IsRule(trimmed))
                {
                    flushPara();
                    resetInlineGroups();
                    blocks.Add(new MdBlock { Kind = MdBlockKind.Rule });
                    continue;
                }

                // 标题
                int hl = HeadingLevel(trimmed);
                if (hl > 0)
                {
                    flushPara();
                    resetInlineGroups();
                    string hText = TrimTrailingHashes(trimmed.Substring(hl).Trim());
                    blocks.Add(new MdBlock { Kind = MdBlockKind.Heading, Level = hl, Text = hText });
                    continue;
                }

                // 引用
                if (trimmed.StartsWith(">", StringComparison.Ordinal))
                {
                    flushPara();
                    listBlock = null;
                    int depth = 0;
                    while (depth < trimmed.Length && trimmed[depth] == '>') depth++;
                    string q = trimmed.Substring(depth);
                    if (q.StartsWith(" ", StringComparison.Ordinal)) q = q.Substring(1);
                    if (quoteBlock == null)
                    {
                        quoteBlock = new MdBlock { Kind = MdBlockKind.Quote };
                        blocks.Add(quoteBlock);
                    }
                    quoteBlock.QuoteLines.Add(new MdQuoteLine { Depth = Math.Min(depth, 4), Text = q });
                    continue;
                }

                // 列表
                MdListItem item = ParseListItem(line);
                if (item != null)
                {
                    flushPara();
                    quoteBlock = null;
                    if (listBlock == null
                        || (listBlock.ListItems.Count > 0 && listBlock.ListItems[0].Ordered != item.Ordered))
                    {
                        listBlock = new MdBlock { Kind = MdBlockKind.List };
                        blocks.Add(listBlock);
                    }
                    listBlock.ListItems.Add(item);
                    continue;
                }

                // 普通段落行: 连续非特殊行合并为一个段落
                resetInlineGroups();
                paraLines.Add(line.TrimEnd());
            }

            flushPara();
            return blocks;
        }

        private static int[] ParseAlignments(string separatorLine, int count)
        {
            int[] aligns = new int[count];
            if (string.IsNullOrEmpty(separatorLine) || count <= 0) return aligns;
            string[] parts = SplitTableRow(separatorLine);
            for (int i = 0; i < count && i < parts.Length; i++)
            {
                string p = parts[i].Trim();
                bool leftColon = p.StartsWith(":", StringComparison.Ordinal);
                bool rightColon = p.EndsWith(":", StringComparison.Ordinal);
                if (leftColon && rightColon) aligns[i] = 1;
                else if (rightColon) aligns[i] = 2;
                else aligns[i] = 0;
            }
            return aligns;
        }

        private static string[] NormalizeCells(string[] cells, int cols)
        {
            if (cols <= 0) return cells;
            string[] result = new string[cols];
            for (int i = 0; i < cols; i++) result[i] = i < cells.Length ? cells[i] : "";
            return result;
        }

        private static string[] SplitTableRow(string line)
        {
            string t = (line ?? "").Trim();
            if (t.StartsWith("|", StringComparison.Ordinal)) t = t.Substring(1);
            if (t.EndsWith("|", StringComparison.Ordinal)) t = t.Substring(0, t.Length - 1);
            string[] raw = t.Split('|');
            for (int i = 0; i < raw.Length; i++) raw[i] = raw[i].Trim();
            return raw;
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
            string t = s.Substring(0, end).Trim();
            return t.Length == 0 ? s.Trim() : t;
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

        private static MdListItem ParseListItem(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            int i = 0;
            int indent = 0;
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
            {
                indent += line[i] == '\t' ? 2 : 1;
                i++;
            }
            int level = Math.Min(indent / 2, 4);
            if (i >= line.Length) return null;

            char c = line[i];
            if ((c == '-' || c == '*' || c == '+') && i + 1 < line.Length && (line[i + 1] == ' ' || line[i + 1] == '\t'))
            {
                return new MdListItem { Level = level, Ordered = false, Text = line.Substring(i + 2).TrimStart() };
            }

            int num = 0;
            int j = i;
            while (j < line.Length && line[j] >= '0' && line[j] <= '9')
            {
                num = num * 10 + (line[j] - '0');
                j++;
            }
            if (j > i && j + 1 < line.Length && (line[j] == '.' || line[j] == ')')
                && (line[j + 1] == ' ' || line[j + 1] == '\t'))
            {
                return new MdListItem { Level = level, Ordered = true, Number = num, Text = line.Substring(j + 2).TrimStart() };
            }
            return null;
        }
    }
}
