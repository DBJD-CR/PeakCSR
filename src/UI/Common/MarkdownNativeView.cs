using System;
using System.Collections.Generic;
using System.Text;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace PeakCSR
{
    // Markdown 原生 UI 构建器: 将块级结构摆成 ScrollRect.Content 下的原生控件
    // 支持: 真表格网格 / 圆角代码卡片(语言标签+语法着色+一键复制) / 引用卡片 / 悬挂缩进列表 / 点线分隔线 / 可点击悬停变色链接
    public static class MarkdownNativeView
    {
        private const float BodySize = 21f;
        private const float CodeSize = 19f;
        private const float BlockGap = 14f;

        private static readonly Color HeadingBlue = PeakWindowStyle.Heading;
        private static readonly Color LinkBlue = new Color(0.043f, 0.373f, 0.647f, 1f); // #0B5FA5
        private static readonly Color LinkHover = new Color(0.753f, 0.416f, 0f, 1f);    // #C06A00
        private const string LinkHex = "0B5FA5";
        private const string LinkHoverHex = "C06A00";
        private const string CodeHex = "A86500";

        private static readonly Color CodeCardBg = new Color(0.945f, 0.957f, 0.973f, 1f);
        private static readonly Color CodeBorder = new Color(0.84f, 0.88f, 0.93f, 1f);
        private static readonly Color CodeHeaderBg = new Color(0.895f, 0.918f, 0.953f, 1f);
        private static readonly Color CodeTextColor = new Color(0.16f, 0.2f, 0.27f, 1f);
        private static readonly Color QuoteBg = new Color(0.935f, 0.95f, 0.98f, 1f);
        private static readonly Color TableHeaderBg = new Color(0.835f, 0.89f, 0.975f, 1f);
        private static readonly Color TableRowAlt = new Color(0.955f, 0.968f, 0.982f, 1f);
        private static readonly Color TableLine = new Color(0.83f, 0.86f, 0.89f, 1f);

        private static readonly HashSet<string> CSharpKeywords = new HashSet<string>(StringComparer.Ordinal)
        {
            "using", "public", "private", "protected", "internal", "static", "class", "struct", "void",
            "int", "float", "double", "bool", "string", "char", "long", "short", "byte", "var", "new",
            "return", "if", "else", "for", "foreach", "in", "while", "do", "switch", "case", "break",
            "continue", "true", "false", "null", "this", "namespace", "override", "virtual", "readonly",
            "async", "await", "try", "catch", "finally", "throw", "const", "sealed", "base", "is", "as"
        };

        private sealed class MeasureProbe
        {
            public TextMeshProUGUI Label;
            private Transform _parent;

            public MeasureProbe(Transform parent)
            {
                _parent = parent;
            }

            // 用实际排版行数估算高度: GetPreferredValues 对 CJK 单行偶发返回虚高, 这里按行数折算更紧凑稳定
            public float Measure(string richText, float fontSize, float width, float lineSpacing, FontStyles style)
            {
                float fallback = fontSize * 1.4f;
                if (string.IsNullOrEmpty(richText)) return fallback;
                if (Label == null)
                {
                    Label = UiKit.CreateText(_parent, "MdMeasureProbe", "", fontSize, Color.white, 0f, -99999f, width, fallback, wrap: true);
                }
                Label.fontSize = fontSize;
                Label.lineSpacing = lineSpacing;
                Label.paragraphSpacing = 0f;
                Label.fontStyle = style;
                float w = Mathf.Max(40f, width);
                ((RectTransform)Label.transform).sizeDelta = new Vector2(w, fontSize * 4f);
                try
                {
                    TMP_TextInfo info = Label.GetTextInfo(richText);
                    int lines = info != null && info.lineCount > 0 ? info.lineCount : 1;
                    float perLine = fontSize * 1.34f + lineSpacing;
                    float extra = richText.Contains("\n") ? 4f * (richText.Split('\n').Length - 1) : 0f;
                    return Mathf.Max(fontSize * 1.38f, lines * perLine + 4f + extra);
                }
                catch { }
                return fallback;
            }
        }

        // 在 content 下构建全部 Markdown 块, 返回内容总高度
        public static float Build(RectTransform content, string markdown, float width)
        {
            if (content == null) return 0f;
            for (int i = content.childCount - 1; i >= 0; i--)
            {
                GameObject child = content.GetChild(i).gameObject;
                child.SetActive(false);
                UnityEngine.Object.Destroy(child);
            }

            List<MdBlock> blocks = MarkdownBlocks.Parse(markdown);
            MeasureProbe probe = new MeasureProbe(content);
            float y = 6f;
            float contentW = Mathf.Max(200f, width);

            for (int bi = 0; bi < blocks.Count; bi++)
            {
                MdBlock b = blocks[bi];
                if (b == null) continue;
                switch (b.Kind)
                {
                    case MdBlockKind.Heading:
                        y += BuildHeading(content, b, y, contentW, probe);
                        break;
                    case MdBlockKind.Paragraph:
                        y += BuildParagraph(content, b.Text, y, contentW, BodySize, probe);
                        break;
                    case MdBlockKind.Quote:
                        y += BuildQuote(content, b, y, contentW, probe);
                        break;
                    case MdBlockKind.List:
                        y += BuildList(content, b, y, contentW, probe);
                        break;
                    case MdBlockKind.Rule:
                        BuildRule(content, y, contentW);
                        y += 26f + BlockGap * 0.5f;
                        break;
                    case MdBlockKind.CodeBlock:
                        y += BuildCodeCard(content, b, y, contentW, probe);
                        break;
                    case MdBlockKind.Table:
                        y += BuildTable(content, b, y, contentW, probe);
                        break;
                }
                y += BlockGap;
            }

            if (probe.Label != null)
            {
                probe.Label.text = "";
            }
            return Mathf.Max(y + 8f, 40f);
        }

        private static float BuildHeading(RectTransform parent, MdBlock b, float y, float w, MeasureProbe probe)
        {
            int lvl = Mathf.Clamp(b.Level, 1, 6);
            float fontSize = lvl == 1 ? 32f : lvl == 2 ? 26f : lvl == 3 ? 23f : lvl == 4 ? 21.5f : 21f;
            // 标题中文加粗, 英文/数字走深色+微字距避免圆体叠粗糊字
            string headingInner = RenderEmphasisContent(b.Text, fontSize, true, "#1A3385");
            string rich = lvl == 1 ? headingInner : "<color=#1A3385>" + headingInner + "</color>";
            float textH = probe.Measure(rich, fontSize, w - (lvl <= 2 ? 0f : 14f), 2f, FontStyles.Normal);
            float x = lvl <= 2 ? 0f : 14f;

            if (lvl >= 3)
            {
                Image bar = PeakWindowStyle.CreateSurface(parent, "MdHBar", PeakWindowStyle.Pill, 2);
                NativeUiFactory.Place((RectTransform)bar.transform, 0f, y + 6f, 5f, Mathf.Max(20f, textH - 12f));
            }

            NewRichLabel(parent, "MdH", rich, fontSize, HeadingBlue, x, y, w - x, textH);

            float total = textH;
            if (lvl == 1)
            {
                Image underline = PeakWindowStyle.CreateSurface(parent, "MdH1Line", new Color(0.16f, 0.42f, 0.898f, 0.28f), 2);
                NativeUiFactory.Place((RectTransform)underline.transform, x, y + textH + 5f, w - x, 2.5f);
                total += 10f;
            }
            return total + 2f;
        }

        private static float BuildParagraph(RectTransform parent, string text, float y, float w,
            float fontSize, MeasureProbe probe)
        {
            string rich = RenderInline(text, fontSize, false);
            float th = probe.Measure(rich, fontSize, w, 4f, FontStyles.Normal);
            NewRichLabel(parent, "MdP", rich, fontSize, PeakWindowStyle.TextPrimary, 0f, y, w, th);
            return th;
        }

        private static float BuildQuote(RectTransform parent, MdBlock b, float y, float w, MeasureProbe probe)
        {
            float padX = 20f;
            float textW = w - padX - 16f;
            List<Tuple<float, string, int>> lineHeights = new List<Tuple<float, string, int>>();
            float innerH = 10f;
            for (int i = 0; i < b.QuoteLines.Count; i++)
            {
                MdQuoteLine ql = b.QuoteLines[i];
                string rich = RenderInline(ql.Text, 20f, false);
                float indent = (ql.Depth - 1) * 20f;
                string prefix = ql.Depth > 1 ? "<color=#8A93A5>» </color>" : "";
                string full = prefix + "<color=#4A5568>" + rich + "</color>";
                float lh = probe.Measure(full, 20f, textW - indent, 3f, FontStyles.Normal);
                lineHeights.Add(Tuple.Create(lh, full, ql.Depth));
                innerH += lh + 3f;
            }
            innerH += 8f;

            Image card = PeakWindowStyle.CreateSurface(parent, "MdQuoteCard", QuoteBg, 10);
            NativeUiFactory.Place((RectTransform)card.transform, 0f, y, w, innerH);
            Image stripe = PeakWindowStyle.CreateSurface(card.rectTransform, "Stripe", PeakWindowStyle.Pill, 3);
            NativeUiFactory.Place((RectTransform)stripe.transform, 0f, 0f, 6f, innerH);
            stripe.raycastTarget = false;

            float offsetY = 10f;
            for (int i = 0; i < lineHeights.Count; i++)
            {
                float indent = (lineHeights[i].Item3 - 1) * 20f;
                NewRichLabel(card.rectTransform, "QLine" + i, lineHeights[i].Item2, 20f,
                    new Color(0.29f, 0.33f, 0.41f), padX + indent, offsetY, textW - indent, lineHeights[i].Item1);
                offsetY += lineHeights[i].Item1 + 3f;
            }
            return innerH;
        }

        private static float BuildList(RectTransform parent, MdBlock b, float y, float w, MeasureProbe probe)
        {
            float cy = 0f;
            for (int i = 0; i < b.ListItems.Count; i++)
            {
                MdListItem item = b.ListItems[i];
                float indent = item.Level * 24f;
                string bullet = item.Ordered
                    ? "<color=#" + ColorUtility.ToHtmlStringRGB(HeadingBlue) + "><b>" + item.Number + ".</b></color>"
                    : "<size=125%><color=#296BE6><b>•</b></color></size>";
                string rich = RenderInline(item.Text, BodySize, false);
                float textX = indent + 30f;
                float textW = w - textX;
                float th = probe.Measure(rich, BodySize, textW, 4f, FontStyles.Normal);

                TextMeshProUGUI bLabel = NewRichLabel(parent, "MdBullet", bullet, BodySize, PeakWindowStyle.TextPrimary,
                    indent, y + cy, 20f, BodySize * 1.4f);
                bLabel.alignment = TextAlignmentOptions.Right;

                NewRichLabel(parent, "MdLi", rich, BodySize, PeakWindowStyle.TextPrimary, textX, y + cy, textW, th);
                cy += th + 3f;
            }
            return Mathf.Max(cy - 3f, BodySize * 1.4f);
        }

        private static void BuildRule(RectTransform parent, float y, float w)
        {
            Image sep = PeakWindowStyle.CreateSeparator(parent, "MdRule", 0f, y + 12f, w);
            if (sep != null) sep.color = new Color(0.75f, 0.79f, 0.84f, 1f);
        }

        private static float BuildCodeCard(RectTransform parent, MdBlock b, float y, float w, MeasureProbe probe)
        {
            string raw = b.Text ?? "";
            string highlighted = HighlightCode(raw, b.Language);
            float codeTextW = w - 32f;
            float textH = probe.Measure(highlighted, CodeSize, codeTextW, 3f, FontStyles.Normal);
            textH = Mathf.Max(textH, CodeSize * 1.5f);

            const float headerH = 38f;
            float cardH = headerH + textH + 22f;

            Image card = PeakWindowStyle.CreateSurface(parent, "MdCodeCard", CodeBorder, 12);
            NativeUiFactory.Place((RectTransform)card.transform, 0f, y, w, cardH);
            Image inner = PeakWindowStyle.CreateSurface(card.rectTransform, "Fill", CodeCardBg, 11);
            NativeUiFactory.Place((RectTransform)inner.transform, 1.5f, 1.5f, w - 3f, cardH - 3f);

            Image header = PeakWindowStyle.CreateSurface(inner.rectTransform, "Header", CodeHeaderBg, 10);
            NativeUiFactory.Place((RectTransform)header.transform, 0f, 0f, w - 3f, headerH);
            // 用同底色方条盖住 header 底部圆角, 与代码区衔接为直边
            Image headerSquare = PeakWindowStyle.CreateSurface(header.rectTransform, "Square", CodeHeaderBg, 1);
            NativeUiFactory.Place((RectTransform)headerSquare.transform, 0f, headerH - 10f, w - 3f, 10f);

            string langText = string.IsNullOrEmpty(b.Language) ? "code" : b.Language;
            TextMeshProUGUI langLabel = NewRichLabel(header.rectTransform, "Lang",
                "<b>" + EscapePlain(langText) + "</b>", 16f, HeadingBlue, 16f, 7f, w - 140f, 24f);
            langLabel.overflowMode = TextOverflowModes.Ellipsis;

            Button copyBtn = PeakWindowStyle.CreatePill(header.rectTransform, "CopyBtn",
                CsrLoc.T("common.copy"), w - 3f - 92f, 5f, 78f, 28f, 14f);
            MdCopyButton copyComp = copyBtn.gameObject.AddComponent<MdCopyButton>();
            copyComp.Init(raw);

            TextMeshProUGUI codeLabel = NewRichLabel(inner.rectTransform, "Code", highlighted,
                CodeSize, CodeTextColor, 16f, headerH + 10f, codeTextW, textH);
            codeLabel.lineSpacing = 3f;
            codeLabel.characterSpacing = 2f;
            codeLabel.textWrappingMode = TextWrappingModes.Normal;

            return cardH;
        }

        private static float BuildTable(RectTransform parent, MdBlock b, float y, float w, MeasureProbe probe)
        {
            int cols = b.Headers != null ? b.Headers.Length : 0;
            if (cols == 0) return 0f;

            // 按各列内容显示宽度估算列宽权重, 最小 110px, 归一化到总宽
            float[] weights = new float[cols];
            for (int c = 0; c < cols; c++)
            {
                float best = DisplayWidth(b.Headers[c]);
                for (int r = 0; r < b.Rows.Count; r++)
                {
                    string cell = c < b.Rows[r].Length ? b.Rows[r][c] : "";
                    // 链接与长代码不无限撑大列宽
                    best = Mathf.Max(best, Mathf.Min(DisplayWidth(cell), 36f));
                }
                weights[c] = Mathf.Clamp(best, 10f, 36f);
            }
            float weightSum = 0f;
            for (int c = 0; c < cols; c++) weightSum += weights[c];

            float[] colX = new float[cols];
            float[] colW = new float[cols];
            float accX = 0f;
            for (int c = 0; c < cols; c++)
            {
                colX[c] = accX;
                colW[c] = w * (weights[c] / weightSum);
                accX += colW[c];
            }
            colW[cols - 1] = w - colX[cols - 1];

            float padX = 14f;
            float padY = 10f;
            List<float> rowHeights = new List<float>();

            float headerH = CalcRowHeight(b.Headers, cols, colW, padX, 20f, probe, true) + padY * 2f;
            rowHeights.Add(headerH);
            for (int r = 0; r < b.Rows.Count; r++)
            {
                float rh = CalcRowHeight(b.Rows[r], cols, colW, padX, 19.5f, probe, false) + padY * 2f;
                rowHeights.Add(Mathf.Max(rh, 46f));
            }

            float totalH = 0f;
            for (int r = 0; r < rowHeights.Count; r++) totalH += rowHeights[r];

            Image frame = PeakWindowStyle.CreateSurface(parent, "MdTable", TableLine, 10);
            NativeUiFactory.Place((RectTransform)frame.transform, 0f, y, w, totalH + 2f);
            Image bodyBg = PeakWindowStyle.CreateSurface(frame.rectTransform, "InnerBg", Color.white, 9);
            NativeUiFactory.Place((RectTransform)bodyBg.transform, 1f, 1f, w - 2f, totalH);

            float ry = y;
            for (int r = 0; r < rowHeights.Count; r++)
            {
                float rh = rowHeights[r];
                string[] cells = r == 0 ? b.Headers : b.Rows[r - 1];
                bool isHeader = r == 0;

                Image rowBg = PeakWindowStyle.CreateSurface(parent, "MdTR" + r, isHeader ? TableHeaderBg : (r % 2 == 0 ? TableRowAlt : Color.white), isHeader ? 8 : 0);
                NativeUiFactory.Place((RectTransform)rowBg.transform, 1f, ry, w - 2f, rh);

                for (int c = 0; c < cols; c++)
                {
                    string cellText = c < cells.Length ? cells[c] : "";
                    string rich = RenderInline(cellText, isHeader ? 20f : 19.5f, isHeader);
                    if (isHeader) rich = "<color=#1A3385>" + RenderEmphasisContent(cellText, 20f, true, "#1A3385") + "</color>";
                    else rich = "<color=#3F4954>" + rich + "</color>";

                    TextAlignmentOptions align = TextAlignmentOptions.Left;
                    if (b.Aligns != null && c < b.Aligns.Length)
                    {
                        if (b.Aligns[c] == 1) align = TextAlignmentOptions.Center;
                        else if (b.Aligns[c] == 2) align = TextAlignmentOptions.Right;
                    }

                    TextMeshProUGUI cellLabel = NewRichLabel(parent, "Cell" + r + "_" + c, rich,
                        isHeader ? 20f : 19.5f, PeakWindowStyle.TextPrimary,
                        colX[c] + padX, ry + padY - 2f, colW[c] - padX * 2f, rh - padY * 2f + 4f);
                    cellLabel.alignment = align;

                    if (c > 0)
                    {
                        Image vline = PeakWindowStyle.CreateSurface(parent, "VLine", TableLine, 0);
                        NativeUiFactory.Place((RectTransform)vline.transform, colX[c], ry, 1f, rh);
                    }
                }

                if (r > 0)
                {
                    Image hline = PeakWindowStyle.CreateSurface(parent, "HLine" + r, TableLine, 0);
                    NativeUiFactory.Place((RectTransform)hline.transform, 1f, ry, w - 2f, 1f);
                }
                ry += rh;
            }

            return totalH + 2f;
        }

        private static float CalcRowHeight(string[] cells, int cols, float[] colW, float padX, float fontSize, MeasureProbe probe, bool header)
        {
            float maxH = fontSize * 1.4f;
            for (int c = 0; c < cols; c++)
            {
                string raw = c < cells.Length ? cells[c] : "";
                string rich = RenderInline(raw, fontSize, header);
                float h = probe.Measure(rich, fontSize, Mathf.Max(40f, colW[c] - padX * 2f), 3f, header ? FontStyles.Bold : FontStyles.Normal);
                maxH = Mathf.Max(maxH, h);
            }
            return maxH;
        }

        private static float DisplayWidth(string mdText)
        {
            string plain = MarkdownToTmp.ToPlainText(mdText);
            float width = 0f;
            for (int i = 0; i < plain.Length; i++) width += plain[i] > 0x2E80 ? 2f : 1f;
            return width;
        }

        // 中文与拉丁字符分开处理强调: 圆体英文/数字叠 <b> 容易笔画粘连,
        // 因此拉丁段不加粗, 改用深色 + 微字距 (<cspace>) 强调; 中文段正常加粗
        private static string RenderEmphasisContent(string raw, float baseSize, bool headingContext, string latinColorHex)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            StringBuilder sb = new StringBuilder(raw.Length + 24);
            int i = 0;
            while (i < raw.Length)
            {
                bool cjk = IsWideChar(raw[i]);
                int start = i++;
                while (i < raw.Length && IsWideChar(raw[i]) == cjk) i++;
                string seg = raw.Substring(start, i - start);
                string inner = RenderInline(seg, baseSize, headingContext);
                if (cjk)
                {
                    sb.Append("<b>").Append(inner).Append("</b>");
                }
                else
                {
                    if (headingContext) sb.Append("<cspace=1.5px>").Append(inner).Append("</cspace>");
                    else sb.Append("<color=#").Append(latinColorHex.TrimStart('#')).Append("><cspace=1px>")
                          .Append(inner).Append("</cspace></color>");
                }
            }
            return sb.ToString();
        }

        private static bool IsWideChar(char c)
        {
            return c >= 0x2E80;
        }

        private static TextMeshProUGUI NewRichLabel(Transform parent, string name, string rich, float size,
            Color color, float x, float y, float w, float h)
        {
            TextMeshProUGUI label = UiKit.CreateText(parent, name, rich, size, color, x, y, w, Mathf.Max(h, size * 1.35f), wrap: true);
            label.richText = true;
            label.lineSpacing = 4f;
            label.overflowMode = TextOverflowModes.Overflow;
            AttachLinkHandler(label, rich);
            return label;
        }

        private static void AttachLinkHandler(TextMeshProUGUI label, string rich)
        {
            List<MdLinkEntry> entries = ParseLinkEntries(rich);
            if (entries.Count == 0) return;
            label.raycastTarget = true;
            MdLinkHandler handler = label.gameObject.AddComponent<MdLinkHandler>();
            handler.Init(label, rich, entries);
        }

        // 从富文本里提取 <link="url"><color=#0B5FA5><u>label</u></color></link> 片段, 用于悬停换色与点击打开
        internal static List<MdLinkEntry> ParseLinkEntries(string rich)
        {
            List<MdLinkEntry> result = new List<MdLinkEntry>();
            if (string.IsNullOrEmpty(rich)) return result;
            const string openTag = "<link=\"";
            int pos = 0;
            while (pos < rich.Length)
            {
                int start = rich.IndexOf(openTag, pos, StringComparison.Ordinal);
                if (start < 0) break;
                int attrEnd = rich.IndexOf("\">", start + openTag.Length, StringComparison.Ordinal);
                if (attrEnd < 0) break;
                int end = rich.IndexOf("</link>", attrEnd + 2, StringComparison.Ordinal);
                if (end < 0) break;

                string url = rich.Substring(start + openTag.Length, attrEnd - (start + openTag.Length));
                int fullEnd = end + "</link>".Length;
                string original = rich.Substring(start, fullEnd - start);
                string hover = original.Replace("<color=#" + LinkHex + ">", "<color=#" + LinkHoverHex + ">");
                if (!string.IsNullOrEmpty(url) && hover != original)
                {
                    result.Add(new MdLinkEntry { Url = url, Original = original, Hover = hover });
                }
                pos = fullEnd;
            }
            return result;
        }

        // ===== 行内 Markdown -> TMP 富文本 =====

        internal static string RenderInline(string text, float baseSize, bool headingContext)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length + 32);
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
                        string code = text.Substring(i + 1, end - i - 1);
                        // 不使用 <mark>: 当前 TMP/字体 SubMesh 下高亮块会遮挡 Pangolin 拉丁字符
                        // 不加粗, 用暖金色 + 字距保持拉丁代码清晰
                        sb.Append("<color=#").Append(CodeHex).Append("><cspace=1px>")
                          .Append(EscapePlain(code)).Append("</cspace></color>");
                        i = end + 1;
                        continue;
                    }
                }

                if (i + 1 < len && ((c == '*' && text[i + 1] == '*') || (c == '_' && text[i + 1] == '_'))
                    && IsEmphasisStart(text, i))
                {
                    string marker = c == '*' ? "**" : "__";
                    int end = FindClosing(text, marker, i + 2);
                    if (end > i + 2)
                    {
                        sb.Append(RenderEmphasisContent(text.Substring(i + 2, end - i - 2), baseSize, headingContext, "1A3385"));
                        i = end + 2;
                        continue;
                    }
                }

                if (i + 1 < len && c == '~' && text[i + 1] == '~')
                {
                    int end = FindClosing(text, "~~", i + 2);
                    if (end > i + 2)
                    {
                        sb.Append("<s><color=#8A93A5>").Append(RenderInline(text.Substring(i + 2, end - i - 2), baseSize, headingContext)).Append("</color></s>");
                        i = end + 2;
                        continue;
                    }
                }

                if (c == '*' || c == '_')
                {
                    if (!(c == '_' && i > 0 && IsAsciiAlnum(text[i - 1])))
                    {
                        int end = FindSingleEmphasisEnd(text, c, i + 1);
                        if (end > i + 1)
                        {
                            sb.Append("<i>").Append(RenderInline(text.Substring(i + 1, end - i - 1), baseSize, headingContext)).Append("</i>");
                            i = end + 1;
                            continue;
                        }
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
                            if (string.IsNullOrEmpty(label)) label = url;
                            string safeUrl = MarkdownToTmp.EscapeAttribute(url);
                            sb.Append("<link=\"").Append(safeUrl).Append("\"><color=#")
                              .Append(LinkHex).Append("><u>")
                              .Append(RenderInline(label, baseSize, headingContext))
                              .Append("</u></color></link>");
                            i = endParen + 1;
                            continue;
                        }
                    }
                }

                int start = i;
                while (i < len)
                {
                    char ch = text[i];
                    if (ch == '`' || ch == '*' || ch == '_' || ch == '~' || ch == '[') break;
                    i++;
                }
                if (i == start)
                {
                    sb.Append(EscapePlain(c.ToString()));
                    i++;
                }
                else
                {
                    sb.Append(EscapePlain(text.Substring(start, i - start)));
                }
            }
            return sb.ToString();
        }

        private static bool IsAsciiAlnum(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
        }

        private static bool IsEmphasisStart(string text, int i)
        {
            if (i > 0 && text[i - 1] < 0x2E80 && IsAsciiAlnum(text[i - 1])) return false;
            return true;
        }

        private static int FindClosing(string text, string marker, int from)
        {
            int idx = from;
            while (idx < text.Length)
            {
                int found = text.IndexOf(marker, idx, StringComparison.Ordinal);
                if (found < 0) return -1;
                if (found > from - marker.Length)
                {
                    // 结束符后不能紧跟字母(避免单词内下划线误判), 汉字不受限
                    int after = found + marker.Length;
                    if (after >= text.Length || text[after] >= 0x2E80 || !IsAsciiAlnum(text[after]) || marker != "__")
                    {
                        return found;
                    }
                }
                idx = found + marker.Length;
            }
            return -1;
        }

        private static int FindSingleEmphasisEnd(string text, char marker, int from)
        {
            for (int k = from; k < text.Length; k++)
            {
                if (text[k] != marker) continue;
                if (marker == '*' && k + 1 < text.Length && text[k + 1] == '*') { k++; continue; }
                if (marker == '_' && ((k > 0 && IsAsciiAlnum(text[k - 1])) || (k + 1 < text.Length && IsAsciiAlnum(text[k + 1])))) continue;
                return k;
            }
            return -1;
        }

        private static string EscapePlain(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("<", "<noparse><</noparse>");
        }

        private static string HighlightCode(string code, string language)
        {
            if (string.IsNullOrEmpty(code)) return "";
            bool isCSharp = string.IsNullOrEmpty(language)
                || language.Equals("csharp", StringComparison.OrdinalIgnoreCase)
                || language.Equals("cs", StringComparison.OrdinalIgnoreCase)
                || language.Equals("c#", StringComparison.OrdinalIgnoreCase);

            string baseHex = ColorUtility.ToHtmlStringRGB(CodeTextColor);
            StringBuilder sb = new StringBuilder(code.Length + 128);
            string[] lines = code.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int li = 0; li < lines.Length; li++)
            {
                if (li > 0) sb.Append('\n');
                string line = lines[li];
                int idx = 0;
                while (idx < line.Length)
                {
                    // 单行注释
                    if (idx + 1 < line.Length && line[idx] == '/' && line[idx + 1] == '/')
                    {
                        sb.Append("<color=#6E7B8B>").Append(EscapePlain(line.Substring(idx))).Append("</color>");
                        break;
                    }
                    // 字符串字面量
                    if (line[idx] == '"' || (line[idx] == '$' && idx + 1 < line.Length && line[idx + 1] == '"')
                        || (line[idx] == '@' && idx + 1 < line.Length && line[idx + 1] == '"'))
                    {
                        int q = line[idx] == '"' ? idx : idx + 1;
                        int endQ = q + 1;
                        while (endQ < line.Length)
                        {
                            if (line[endQ] == '\\' && endQ + 1 < line.Length) { endQ += 2; continue; }
                            if (line[endQ] == '"') break;
                            endQ++;
                        }
                        int count = Mathf.Min(endQ, line.Length - 1) - idx + 1;
                        sb.Append("<color=#1E7E45>").Append(EscapePlain(line.Substring(idx, count))).Append("</color>");
                        idx += count;
                        continue;
                    }
                    if (char.IsLetter(line[idx]) || line[idx] == '_')
                    {
                        int endId = idx + 1;
                        while (endId < line.Length && (char.IsLetterOrDigit(line[endId]) || line[endId] == '_')) endId++;
                        string word = line.Substring(idx, endId - idx);
                        if (isCSharp && CSharpKeywords.Contains(word))
                        {
                            sb.Append("<color=#1A5FB4><cspace=1px>").Append(word).Append("</cspace></color>");
                        }
                        else
                        {
                            sb.Append("<color=#").Append(baseHex).Append(">").Append(EscapePlain(word)).Append("</color>");
                        }
                        idx = endId;
                        continue;
                    }
                    if (char.IsDigit(line[idx]))
                    {
                        int endNum = idx + 1;
                        while (endNum < line.Length && (char.IsDigit(line[endNum]) || line[endNum] == '.')) endNum++;
                        sb.Append("<color=#C06A00>").Append(line.Substring(idx, endNum - idx)).Append("</color>");
                        idx = endNum;
                        continue;
                    }
                    sb.Append(EscapePlain(line[idx].ToString()));
                    idx++;
                }
            }
            return "<color=#" + baseHex + ">" + sb + "</color>";
        }
    }

    public sealed class MdLinkEntry
    {
        public string Url;
        public string Original;
        public string Hover;
    }

    // 富文本链接交互: 悬停变色, 左键点击且未拖动时调系统浏览器打开
    public sealed class MdLinkHandler : MonoBehaviour
    {
        private TextMeshProUGUI _label;
        private string _baseRich;
        private List<MdLinkEntry> _links;
        private int _hoverIndex = -1;
        private Vector3 _pressPos;
        private bool _pressedOnLink;

        public void Init(TextMeshProUGUI label, string baseRich, List<MdLinkEntry> links)
        {
            _label = label;
            _baseRich = baseRich;
            _links = links;
        }

        private void OnDisable()
        {
            ApplyHover(-1);
            _pressedOnLink = false;
        }

        private void Update()
        {
            if (_label == null || _links == null || _links.Count == 0 || !gameObject.activeInHierarchy)
            {
                ApplyHover(-1);
                return;
            }

            // 指针不在本控件矩形内或被上层弹窗遮挡时不响应
            Camera cam = null;
            Canvas canvas = GetComponentInParent<Canvas>();
            if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay) cam = canvas.worldCamera;

            int found = -1;
            if (RectTransformUtility.RectangleContainsScreenPoint((RectTransform)_label.transform, Input.mousePosition, cam))
            {
                int linkIndex = TMP_TextUtilities.FindIntersectingLink(_label, Input.mousePosition, cam);
                if (linkIndex >= 0)
                {
                    // linkId 即 URL 原文, 在 _links 中匹配对应条目
                    TMP_LinkInfo info = _label.textInfo.linkInfo[linkIndex];
                    string linkId = info.GetLinkID();
                    for (int i = 0; i < _links.Count; i++)
                    {
                        if (_links[i].Url == linkId) { found = i; break; }
                    }
                }
            }

            ApplyHover(found);

            if (Input.GetMouseButtonDown(0))
            {
                _pressedOnLink = found >= 0 && IsTopMostAtPointer();
                _pressPos = Input.mousePosition;
            }
            else if (Input.GetMouseButtonUp(0))
            {
                bool click = _pressedOnLink && found >= 0 && (Input.mousePosition - _pressPos).sqrMagnitude < 144f;
                _pressedOnLink = false;
                if (click)
                {
                    string url = _links[found].Url;
                    if (IsSafeHttpUrl(url)) PcsrSettingsFlow.OpenUrl(url);
                    else PcsrSettingsFlow.CopyToClipboard(url);
                }
            }
        }

        private bool IsTopMostAtPointer()
        {
            if (EventSystem.current == null) return true;
            PointerEventData ped = new PointerEventData(EventSystem.current) { position = Input.mousePosition };
            List<RaycastResult> results = new List<RaycastResult>();
            EventSystem.current.RaycastAll(ped, results);
            if (results.Count == 0) return true;
            GameObject hit = results[0].gameObject;
            return hit == _label.gameObject || (hit != null && hit.transform.IsChildOf(_label.transform));
        }

        private static bool IsSafeHttpUrl(string url)
        {
            return !string.IsNullOrEmpty(url)
                && (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase));
        }

        private void ApplyHover(int index)
        {
            if (_hoverIndex == index || _label == null) return;
            _hoverIndex = index;
            string text = _baseRich;
            if (index >= 0 && index < _links.Count)
            {
                text = text.Replace(_links[index].Original, _links[index].Hover);
            }
            _label.text = text;
        }
    }

    // 代码卡片右上角复制按钮: 点击后短暂显示「已复制」
    public sealed class MdCopyButton : MonoBehaviour
    {
        private string _code;
        private TextMeshProUGUI _label;
        private string _defaultText;
        private float _resetAt;

        public void Init(string code)
        {
            _code = code ?? "";
            _label = GetComponentInChildren<TextMeshProUGUI>();
            _defaultText = _label != null ? _label.text : CsrLoc.T("common.copy");
            Button btn = GetComponent<Button>();
            if (btn != null)
            {
                btn.onClick.AddListener(delegate
                {
                    PcsrSettingsFlow.CopyToClipboard(_code);
                    _defaultText = CsrLoc.T("common.copy");
                    if (_label != null) _label.text = "✓ " + CsrLoc.T("common.copy");
                    _resetAt = Time.unscaledTime + 1.8f;
                });
            }
        }

        private void Update()
        {
            if (_resetAt > 0f && Time.unscaledTime >= _resetAt)
            {
                _resetAt = 0f;
                if (_label != null) _label.text = _defaultText;
            }
        }
    }
}
