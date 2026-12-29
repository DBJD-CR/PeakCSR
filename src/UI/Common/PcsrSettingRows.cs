using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 手册设置页的纵向流式布局: 自动测量行高并累积光标, 不依赖滚动列表的行池
    // 文本高度靠 TMP GetPreferredValues 实测, 语言切换后整页重建即可重新排版
    public sealed class PcsrSettingsFlow
    {
        private const float SidePadDefault = 2f;
        // 实例级内边距: 手册页需要一个明显大于默认值的内缩
        private readonly float _sidePad;
        private float SidePad { get { return _sidePad; } }
        private const float RowGap = 16f;
        private const float HeadingGap = 22f;
        private const float DescGap = 6f;
        private const float DescSize = 16f;
        private const float TitleSize = 21f;

        private readonly RectTransform _host;
        private readonly float _width;
        private float _y;

        // 每次重建都要重挂的刷新回调 (开关/选项当前值)
        private readonly List<Action> _refreshers = new List<Action>();

        // sidePad: 内容左右内缩量。滚动区本身要贴满父容器, 内缩只作用在内容上
        public PcsrSettingsFlow(RectTransform host, float width, float sidePad = SidePadDefault)
        {
            _host = host;
            _width = width;
            _sidePad = sidePad;
        }

        // 已用高度, 供外层按需设置滚动内容高度
        public float Height { get { return _y; } }

        // 供外层做分组框时读取宿主与尺寸
        public RectTransform Host { get { return _host; } }
        public float Width { get { return _width; } }
        public float SidePadValue { get { return _sidePad; } }

        // 子 Flow: 在一个已有容器 (分组框内填充) 里单独排版, 坐标相对该容器起排
        // 关键: 必须登记到父级, 否则 RefreshAll 跑不到它的刷新回调
        // (滑条初始值 / 开关选中态 / 键位文案全靠这些回调写入)
        private readonly List<PcsrSettingsFlow> _children = new List<PcsrSettingsFlow>();

        public PcsrSettingsFlow CreateSubFlow(RectTransform host, float width, float sidePad)
        {
            PcsrSettingsFlow sub = new PcsrSettingsFlow(host, width, sidePad);
            _children.Add(sub);
            return sub;
        }

        // 供外层推进游标 (子 Flow 排完后, 越过整个分组框继续往下)
        public void Advance(float px)
        {
            _y += px;
        }

        // 递归刷新: 子 Flow 的行由各自的 refresher 负责
        public void RefreshAll()
        {
            for (int i = 0; i < _refreshers.Count; i++)
            {
                try { _refreshers[i](); }
                catch (Exception ex) { PcsrLog.LogWarning("[PeakCSR] 设置行刷新失败: " + ex.Message); }
            }
            for (int i = 0; i < _children.Count; i++)
            {
                if (_children[i] != null) _children[i].RefreshAll();
            }
        }

        public void Gap(float px)
        {
            _y += px;
        }

        // 中间是一根虚线分隔 (与其它面板视觉一致)
        public void Separator()
        {
            _y += 10f;
            PeakWindowStyle.CreateSeparator(_host, "FlowSep" + Mathf.RoundToInt(_y), SidePad, _y, _width - SidePad * 2f);
            _y += 16f;
        }

        // 分区标题
        public void Heading(string text)
        {
            TextMeshProUGUI label = UiKit.CreateText(_host, "FlowHead" + Mathf.RoundToInt(_y),
                text, 25f, PeakWindowStyle.Heading, SidePad, _y, _width - SidePad * 2f, 32f);
            label.fontStyle = FontStyles.Bold;
            _y += 32f + HeadingGap;
        }

        public void Note(string text, float size = 16f, Color? color = null, float bottomGap = 14f)
        {
            string safe = text ?? "";
            float innerW = _width - SidePad * 2f;
            float h = MeasureText(safe, size, innerW, 4f, 6f);
            TextMeshProUGUI label = UiKit.CreateText(_host, "FlowNote" + Mathf.RoundToInt(_y),
                safe, size, color ?? PeakWindowStyle.TextMuted,
                SidePad, _y, innerW, h, wrap: true);
            label.lineSpacing = 4f;
            label.alignment = TextAlignmentOptions.TopLeft;
            _y += h + bottomGap;
        }

        // 普通正文段落: 高度自动按换行实测; bold 用于小节标题行
        // 套一层浅底卡片作为段落边界, 正文两端对齐让左右边缘齐平
        public void Paragraph(string text, float size = 19f, Color? color = null, float bottomGap = 20f, bool bold = false)
        {
            string safe = text ?? "";
            float innerW = _width - SidePad * 2f;

            if (bold)
            {
                float headH = MeasureText(safe, size, innerW);
                TextMeshProUGUI head = UiKit.CreateText(_host, "FlowBody" + Mathf.RoundToInt(_y),
                    safe, size, color ?? PeakWindowStyle.TextPrimary,
                    SidePad, _y, innerW, headH, wrap: true);
                head.lineSpacing = 6f;
                head.paragraphSpacing = 8f;
                head.fontStyle = FontStyles.Bold;
                _y += headH + bottomGap;
                return;
            }

            float textW = innerW - ParagraphPadX * 2f;
            float h = MeasureText(safe, size, textW);
            float cardH = h + ParagraphPadY * 2f;

            RectTransform card = UiKit.CreateCard(_host, "FlowCard" + Mathf.RoundToInt(_y), "",
                SidePad, _y, innerW, cardH);
            TextMeshProUGUI label = UiKit.CreateText(card, "FlowBody" + Mathf.RoundToInt(_y),
                safe, size, color ?? PeakWindowStyle.TextPrimary,
                ParagraphPadX, ParagraphPadY, textW, h, wrap: true);
            label.lineSpacing = 6f;
            label.paragraphSpacing = 8f;
            label.alignment = TextAlignmentOptions.TopLeft;

            _y += cardH + bottomGap;
        }

        // 正文卡片内边距
        private const float ParagraphPadX = 16f;
        private const float ParagraphPadY = 12f;

        // ===== 只读表格 (天阶倍率表 / 段位表) =====
        private const float TableRowH = 34f;
        // 单元格左右内缩, 避免文字贴到列边界
        private const float TablePadX = 10f;
        // 表头色带与斑马纹
        private static readonly Color TableHeaderBg = new Color(0.84f, 0.88f, 0.90f, 1f);
        private static readonly Color TableStripeBg = new Color(0.94f, 0.96f, 0.95f, 1f);
        // 当前表内的数据行序号, 用于斑马纹交替
        private int _tableRowIndex;

        // 列宽按正文宽度等分, 3 列表格用 3 等分
        private float ColX(int index, int cols)
        {
            return SidePad + (_width - SidePad * 2f) * index / cols;
        }

        private float ColW(int cols)
        {
            return (_width - SidePad * 2f) / cols;
        }

        public void AppendTableHeader(params string[] cells)
        {
            if (cells == null || cells.Length == 0) return;
            int cols = cells.Length;
            _tableRowIndex = 0;

            // 表头色带: 一条圆角浅底, 把表头与数据行在视觉上分开
            Image band = PeakWindowStyle.CreateSurface(_host, "FlowThBg" + Mathf.RoundToInt(_y),
                TableHeaderBg, 8);
            NativeUiFactory.Place((RectTransform)band.transform,
                SidePad, _y, _width - SidePad * 2f, TableRowH);

            for (int i = 0; i < cols; i++)
            {
                TextMeshProUGUI cell = UiKit.CreateText(_host, "FlowTh" + Mathf.RoundToInt(_y) + "_" + i,
                    cells[i], 17f, PeakWindowStyle.Heading,
                    ColX(i, cols) + TablePadX, _y, ColW(cols) - TablePadX * 2f, TableRowH);
                // 首列左对齐, 其余列水平居中, 数字列不会参差
                cell.alignment = i == 0 ? TextAlignmentOptions.Left : TextAlignmentOptions.Center;
                cell.fontStyle = FontStyles.Bold;
            }
            _y += TableRowH;
        }

        public void AppendTableRow(params string[] cells)
        {
            AppendTableRowInternal(PeakWindowStyle.TextPrimary, cells);
        }

        public void AppendTableRow3(string a, string b, string c)
        {
            AppendTableRowInternal(PeakWindowStyle.TextPrimary, new string[] { a, b, c });
        }

        // 段位表表头 (段位 / 门槛 / 小段)
        public void AppendTierHeader()
        {
            AppendTableHeader(
                CsrLoc.T("handbook.rules.tiers.col1"),
                CsrLoc.T("handbook.rules.tiers.col2"),
                CsrLoc.T("handbook.rules.tiers.col3"));
        }

        private void AppendTableRowInternal(Color color, string[] cells)
        {
            if (cells == null || cells.Length == 0) return;
            int cols = cells.Length;

            // 斑马纹: 奇数行铺一层浅底, 长表格更易横向读
            if ((_tableRowIndex & 1) == 1)
            {
                Image stripe = PeakWindowStyle.CreateSurface(_host, "FlowTdStripe" + Mathf.RoundToInt(_y),
                    TableStripeBg, 6);
                NativeUiFactory.Place((RectTransform)stripe.transform,
                    SidePad, _y, _width - SidePad * 2f, TableRowH);
            }

            for (int i = 0; i < cols; i++)
            {
                TextMeshProUGUI cell = UiKit.CreateText(_host, "FlowTd" + Mathf.RoundToInt(_y) + "_" + i,
                    cells[i] ?? "", 17f, color,
                    ColX(i, cols) + TablePadX, _y, ColW(cols) - TablePadX * 2f, TableRowH);
                cell.alignment = i == 0 ? TextAlignmentOptions.Left : TextAlignmentOptions.Center;
            }
            _tableRowIndex++;
            _y += TableRowH;
        }

        // 键值只读行: 左标题右值, 用于"固定项"与系统信息
        public void InfoLine(string title, string value)
        {
            float w = _width - SidePad * 2f;
            float titleW = Mathf.Min(300f, w * 0.55f);
            TextMeshProUGUI key = UiKit.CreateText(_host, "FlowKey" + Mathf.RoundToInt(_y),
                title, 19f, PeakWindowStyle.Heading, SidePad, _y, titleW, 26f);
            key.fontStyle = FontStyles.Bold;
            TextMeshProUGUI val = UiKit.CreateText(_host, "FlowVal" + Mathf.RoundToInt(_y),
                value ?? "", 18f, PeakWindowStyle.TextMuted, SidePad + titleW + 8f, _y, w - titleW - 8f, 26f);
            val.textWrappingMode = TextWrappingModes.Normal;
            _y += 26f + 8f;
        }

        // 值随时会变的键值行
        public void InfoLineRefreshable(string title, Func<string> valueGetter)
        {
            float w = _width - SidePad * 2f;
            bool hasTitle = !string.IsNullOrEmpty(title);
            float titleW = hasTitle ? Mathf.Min(300f, w * 0.55f) : 0f;
            if (hasTitle)
            {
                TextMeshProUGUI key = UiKit.CreateText(_host, "FlowKey" + Mathf.RoundToInt(_y),
                    title, 19f, PeakWindowStyle.Heading, SidePad, _y, titleW, 26f);
                key.fontStyle = FontStyles.Bold;
            }
            float valX = SidePad + (hasTitle ? titleW + 8f : 0f);
            float valW = hasTitle ? (w - titleW - 8f) : w;
            TextMeshProUGUI val = UiKit.CreateText(_host, "FlowVal" + Mathf.RoundToInt(_y),
                "", 18f, PeakWindowStyle.TextMuted, valX, _y, valW, 26f);
            val.textWrappingMode = TextWrappingModes.Normal;
            _refreshers.Add(delegate
            {
                string v = "";
                try { v = valueGetter != null ? (valueGetter() ?? "") : ""; }
                catch { }
                val.text = string.IsNullOrEmpty(v) ? "-" : v;
            });
            _y += 26f + 8f;
        }

        // 开关行: 标题 + 说明 + 右侧 开/关 两个 Pill
        public void Toggle(string title, string desc, Func<bool> getter, Action<bool> setter)
        {
            float labelW = _width - SidePad * 2f - 2f * 96f - 8f;
            float headTop = _y;
            float bodyH = BuildRowLabel(title, desc, labelW, headTop);

            Button onBtn = PeakWindowStyle.CreatePill(_host, "FlowOn" + Mathf.RoundToInt(_y),
                CsrLoc.T("handbook.set.toggle.on"), _width - SidePad - 2f * 96f - 8f, headTop + 2f, 96f, 38f, 17f);
            Button offBtn = PeakWindowStyle.CreatePill(_host, "FlowOff" + Mathf.RoundToInt(_y),
                CsrLoc.T("handbook.set.toggle.off"), _width - SidePad - 96f, headTop + 2f, 96f, 38f, 17f);

            onBtn.onClick.AddListener(new UnityAction(delegate { setter(true); RefreshAll(); }));
            offBtn.onClick.AddListener(new UnityAction(delegate { setter(false); RefreshAll(); }));
            _refreshers.Add(delegate
            {
                bool v = getter();
                PeakWindowStyle.SetPillSelected(onBtn, v);
                PeakWindowStyle.SetPillSelected(offBtn, !v);
            });

            _y = headTop + Mathf.Max(bodyH, 44f) + RowGap;
        }

        // 多选项行: 每条选项一个 Pill, 从右向左排
        public void Choice(string title, string desc, string[] options, Func<int> getter, Action<int> setter, float optionWidth = 0f)
        {
            if (options == null || options.Length == 0) return;
            float optW = optionWidth > 0f ? optionWidth : Mathf.Min(160f, (_width * 0.42f) / options.Length - 8f);
            float totalW = options.Length * optW + (options.Length - 1) * 8f;
            float labelW = Mathf.Max(180f, _width - SidePad * 2f - totalW - 16f);

            float headTop = _y;
            float bodyH = BuildRowLabel(title, desc, labelW, headTop);

            Button[] btns = new Button[options.Length];
            float startX = _width - SidePad - totalW;
            for (int i = 0; i < options.Length; i++)
            {
                int index = i;
                btns[i] = PeakWindowStyle.CreatePill(_host, "FlowOpt" + Mathf.RoundToInt(_y) + "_" + i,
                    options[i], startX + i * (optW + 8f), headTop + 2f, optW, 38f, 16f);
                btns[i].onClick.AddListener(new UnityAction(delegate { setter(index); RefreshAll(); }));
            }
            _refreshers.Add(delegate
            {
                int cur = getter();
                for (int i = 0; i < btns.Length; i++) PeakWindowStyle.SetPillSelected(btns[i], i == cur);
            });

            _y = headTop + Mathf.Max(bodyH, 44f) + RowGap;
        }

        // 滑条行: 右侧 0~1 滑条 + 百分比读数
        public void Slider(string title, string desc, Func<float> getter, Action<float> setter)
        {
            float sliderW = 260f;
            float labelW = Mathf.Max(180f, _width - SidePad * 2f - sliderW - 76f - 16f);
            float headTop = _y;
            float bodyH = BuildRowLabel(title, desc, labelW, headTop);

            Slider slider = PeakWindowStyle.CreateSlider(_host, "FlowSlider" + Mathf.RoundToInt(_y),
                _width - SidePad - sliderW - 64f, headTop + 6f, sliderW, 28f);
            TextMeshProUGUI readout = UiKit.CreateTextRight(_host, "FlowSliderVal" + Mathf.RoundToInt(_y),
                "", 18f, PeakWindowStyle.TextMuted, _width - SidePad - 60f, headTop + 6f, 60f, 28f);

            bool suppress = false;
            slider.onValueChanged.AddListener(new UnityAction<float>(delegate (float v)
            {
                if (suppress) return;
                setter(v);
                if (readout != null) readout.text = Mathf.RoundToInt(v * 100f) + "%";
            }));
            _refreshers.Add(delegate
            {
                float v = Mathf.Clamp01(getter());
                suppress = true;
                slider.SetValueWithoutNotify(v);
                suppress = false;
                if (readout != null) readout.text = Mathf.RoundToInt(v * 100f) + "%";
            });

            _y = headTop + Mathf.Max(bodyH, 44f) + RowGap;
        }

        // 快捷键行: 右侧一个可点击的键位 Pill, 点击后进入捕获态
        public void Key(string title, string desc, ConfigEntry<KeyCode> entry,
            Action<ConfigEntry<KeyCode>, TextMeshProUGUI> beginCapture)
        {
            float keyW = 240f;
            float labelW = Mathf.Max(180f, _width - SidePad * 2f - keyW - 16f);
            float headTop = _y;
            float bodyH = BuildRowLabel(title, desc, labelW, headTop);

            Button keyBtn = PeakWindowStyle.CreatePill(_host, "FlowKeyBtn" + Mathf.RoundToInt(_y),
                DescribeKey(entry != null ? entry.Value : KeyCode.None),
                _width - SidePad - keyW, headTop + 2f, keyW, 38f, 17f);
            TextMeshProUGUI keyLabel = keyBtn.GetComponentInChildren<TextMeshProUGUI>(true);
            keyBtn.onClick.AddListener(new UnityAction(delegate
            {
                if (beginCapture != null) beginCapture(entry, keyLabel);
            }));
            _refreshers.Add(delegate
            {
                if (keyLabel == null || entry == null) return;
                if (keyLabel.text == CsrLoc.T("handbook.set.key.capture")) return;
                keyLabel.text = DescribeKey(entry.Value);
            });

            _y = headTop + Mathf.Max(bodyH, 44f) + RowGap;
        }

        // 文本框行: 左标题说明, 下方整行一个输入框 + 右侧提交按钮
        // 提交后立即清空输入框, 密码类字段不在界面留痕
        public void TextField(string title, string desc, int charLimit, Action<string> onCommit)
        {
            float headTop = _y;
            float labelW = _width - SidePad * 2f;
            float bodyH = BuildRowLabel(title, desc, labelW, headTop);

            float fieldY = headTop + Mathf.Max(bodyH, 0f) + 6f;
            const float btnW = 110f;
            float fieldW = Mathf.Max(120f, labelW - btnW - 10f);

            TMP_InputField input = PeakWindowStyle.CreateInputField(
                _host, "FlowTf" + Mathf.RoundToInt(fieldY), "",
                SidePad, fieldY, fieldW, 40f, 18f);
            UiKit.ConfigurePlainInput(input, Mathf.Max(1, charLimit), false);
            input.text = "";
            // 回车提交: 输入框自带 Submit 事件, 点按钮与回车走同一条路径
            TextMeshProUGUI submitLabel = null;
            Button submit = PeakWindowStyle.CreatePill(_host, "FlowTfBtn" + Mathf.RoundToInt(fieldY),
                CsrLoc.T("handbook.set.dev.submit"),
                SidePad + fieldW + 10f, fieldY, btnW, 40f, 17f);
            submitLabel = submit.GetComponentInChildren<TextMeshProUGUI>(true);

            UnityAction commit = new UnityAction(delegate
            {
                string value = input != null ? input.text : "";
                if (input != null) input.text = "";
                if (onCommit != null) onCommit(value);
            });
            submit.onClick.AddListener(commit);
            if (input != null) input.onSubmit.AddListener(new UnityAction<string>(delegate { commit.Invoke(); }));

            _y = fieldY + 40f + RowGap;
        }

        // ===== 图片块 (赞助/社区二维码) =====
        // sprite 为 null 时整块跳过并返回 false, 调用方据此决定是否补一句"资源缺失"提示
        public bool ImageBlock(Sprite sprite, float maxHeight, float bottomGap = 18f)
        {
            if (sprite == null) return false;

            float innerW = _width - SidePad * 2f;
            float srcW = Mathf.Max(1f, sprite.rect.width);
            float srcH = Mathf.Max(1f, sprite.rect.height);
            float aspect = srcW / srcH;

            // 先按高度约束算宽, 再按可用宽度回夹, 保证整图完整可见不裁切
            float imgW = maxHeight * aspect;
            float imgH = maxHeight;
            if (imgW > innerW - 24f)
            {
                imgW = innerW - 24f;
                imgH = imgW / aspect;
            }

            float cardH = imgH + 24f;
            RectTransform card = UiKit.CreateCard(_host, "FlowImgCard" + Mathf.RoundToInt(_y), "",
                SidePad, _y, innerW, cardH);

            GameObject go = new GameObject("FlowQr", typeof(RectTransform), typeof(Image));
            go.transform.SetParent(card, false);
            Image img = go.GetComponent<Image>();
            img.type = Image.Type.Simple;
            img.sprite = sprite;
            img.color = Color.white;
            img.preserveAspect = true;
            img.raycastTarget = false;
            NativeUiFactory.Place((RectTransform)img.transform,
                (innerW - imgW) * 0.5f, 12f, imgW, imgH);

            _y += cardH + bottomGap;
            return true;
        }

        // ===== 外链行: 点按钮直接拉系统浏览器, 旁边配一键复制 =====
        public void LinkRow(string label, string url, string desc = null)
        {
            float w = _width - SidePad * 2f;

            if (!string.IsNullOrEmpty(desc))
            {
                float dh = MeasureText(desc, DescSize, w);
                TextMeshProUGUI d = UiKit.CreateText(_host, "FlowLinkDesc" + Mathf.RoundToInt(_y),
                    desc, DescSize, PeakWindowStyle.TextMuted, SidePad, _y, w, dh, wrap: true);
                d.lineSpacing = 4f;
                _y += dh + 6f;
            }

            const float copyW = 96f;
            float btnW = Mathf.Max(160f, Mathf.Min(400f, w - copyW - 8f));
            Button open = PeakWindowStyle.CreatePill(_host, "FlowLink" + Mathf.RoundToInt(_y),
                label, SidePad, _y, btnW, 38f, 17f);
            open.onClick.AddListener(new UnityAction(delegate { OpenUrl(url); }));

            Button copy = PeakWindowStyle.CreatePill(_host, "FlowCopy" + Mathf.RoundToInt(_y),
                CsrLoc.T("common.copy"), SidePad + btnW + 8f, _y, copyW, 38f, 16f);
            copy.onClick.AddListener(new UnityAction(delegate { CopyToClipboard(url); }));

            _y += 38f + RowGap;
        }

        // 打开外部网址: 失败(或平台不支持)时退回复制, 玩家至少能手动粘贴打开
        public static void OpenUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            try
            {
                Application.OpenURL(url);
                PcsrSfx.Play(PcsrSfxId.UiClick);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 打开外部链接失败 (" + url + "): " + ex.Message);
                CopyToClipboard(url);
            }
        }

        // 复制到系统剪贴板, 供手册内所有需要抄写的内容统一复用
        public static void CopyToClipboard(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                GUIUtility.systemCopyBuffer = text;
                PcsrSfx.Play(PcsrSfxId.UiClick);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 复制到剪贴板失败: " + ex.Message);
            }
        }

        // 动作按钮行: 整行里放一个左对齐按钮, 用于触发一次性操作
        public void ActionButton(string text, Action onClick, float width = 0f)
        {
            float bw = width > 0f ? width : Mathf.Min(320f, _width - SidePad * 2f);
            Button btn = PeakWindowStyle.CreatePill(_host, "FlowAct" + Mathf.RoundToInt(_y),
                text, SidePad, _y, bw, 40f, 18f);
            btn.onClick.AddListener(new UnityAction(delegate
            {
                if (onClick != null) onClick();
            }));
            _y += 40f + RowGap;
        }

        // 多列动作按钮网格: 按行列号直接定位, 避免行游标推进错误导致叠行
        public void ActionButtonGrid(string[] labels, Action[] onClicks, int columns = 3, float rowHeight = 44f)
        {
            if (labels == null || labels.Length == 0 || onClicks == null) return;
            int cols = Math.Max(1, columns);
            const float colGap = 16f;
            const float rowGap = 12f;
            float totalW = _width - SidePad * 2f;
            float btnW = Mathf.Floor((totalW - colGap * (cols - 1)) / cols);
            float baseY = _y;

            for (int i = 0; i < labels.Length; i++)
            {
                int row = i / cols;
                int col = i % cols;
                float x = SidePad + col * (btnW + colGap);
                float top = baseY + row * (rowHeight + rowGap);
                Button btn = PeakWindowStyle.CreatePill(_host, "FlowGridBtn" + Mathf.RoundToInt(baseY) + "_" + i,
                    labels[i] ?? "", x, top, btnW, rowHeight, 15f);
                TextMeshProUGUI label = btn.GetComponentInChildren<TextMeshProUGUI>();
                if (label != null)
                {
                    label.overflowMode = TextOverflowModes.Overflow;
                    label.textWrappingMode = TextWrappingModes.NoWrap;
                    label.margin = new Vector4(8f, 0f, 8f, 0f);
                }
                Action cb = i < onClicks.Length ? onClicks[i] : null;
                if (cb != null) btn.onClick.AddListener(new UnityAction(delegate { cb(); }));
            }

            int rows = (labels.Length + cols - 1) / cols;
            _y = baseY + rows * rowHeight + (rows - 1) * rowGap + RowGap;
        }

        // 键位显示名: 未绑定给明确文案, 其余直接用 KeyCode 枚举名
        public static string DescribeKey(KeyCode key)
        {
            return key == KeyCode.None ? "—" : key.ToString();
        }

        // 行左半部分: 标题 + 说明, 返回实测总高度
        private float BuildRowLabel(string title, string desc, float labelW, float top)
        {
            float h = 0f;
            if (!string.IsNullOrEmpty(title))
            {
                TextMeshProUGUI lab = UiKit.CreateText(_host, "FlowTitle" + Mathf.RoundToInt(top),
                    title, TitleSize, PeakWindowStyle.Heading, SidePad, top, labelW, TitleSize * 1.4f);
                lab.fontStyle = FontStyles.Bold;
                float th = MeasureLabel(lab, title, labelW, TitleSize);
                NativeUiFactory.Place((RectTransform)lab.transform, SidePad, top, labelW, th);
                h = th;
            }
            if (!string.IsNullOrEmpty(desc))
            {
                TextMeshProUGUI sub = UiKit.CreateText(_host, "FlowDesc" + Mathf.RoundToInt(top),
                    desc, DescSize, PeakWindowStyle.TextMuted, SidePad, top + h + DescGap, labelW, DescSize * 1.4f, wrap: true);
                sub.lineSpacing = 4f;
                float dh = MeasureLabel(sub, desc, labelW, DescSize);
                NativeUiFactory.Place((RectTransform)sub.transform, SidePad, top + h + DescGap, labelW, dh);
                h += DescGap + dh;
            }
            return h;
        }

        // 文本换行实测 (针对已建好的控件): 字体未就绪时退化为单行估算
        private static float MeasureLabel(TextMeshProUGUI label, string text, float width, float fontSize)
        {
            float fallback = fontSize * 1.5f;
            if (label == null || string.IsNullOrEmpty(text)) return fallback;
            try
            {
                Vector2 pref = label.GetPreferredValues(text, Mathf.Max(40f, width), 0f);
                if (pref.y > 0f) return Mathf.Max(pref.y, fontSize * 1.4f);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 文本高度测量失败: " + ex.Message);
            }
            return fallback;
        }

        // 复用同一个隐藏探针做换行实测。
        // 旧实现每段都新建一个临时文本再 SetParent 进卡片, 手册一次要建上千个
        // 临时 GameObject 并触发两次布局, 是打开卡顿的另一半原因。
        private TextMeshProUGUI _measureProbe;
        private static readonly Dictionary<string, float> _measureCache = new Dictionary<string, float>(StringComparer.Ordinal);

        private float MeasureText(string text, float fontSize, float width,
            float lineSpacing = 6f, float paragraphSpacing = 8f)
        {
            float fallback = fontSize * 1.5f;
            if (string.IsNullOrEmpty(text)) return fallback;
            float w = Mathf.Max(40f, width);
            string key = fontSize + "|" + w.ToString("F1") + "|" + lineSpacing + "|" + paragraphSpacing + "|" + text;
            float cached;
            if (_measureCache.TryGetValue(key, out cached)) return cached;

            if (_measureProbe == null)
            {
                // 探针放在内容最上方之外, 被 RectMask2D 裁掉, 只用于测量
                _measureProbe = UiKit.CreateText(_host, "FlowMeasureProbe", "",
                    fontSize, PeakWindowStyle.TextPrimary, 0f, -99999f, w, fontSize * 1.4f, wrap: true);
            }
            try
            {
                _measureProbe.fontSize = fontSize;
                _measureProbe.lineSpacing = lineSpacing;
                _measureProbe.paragraphSpacing = paragraphSpacing;
                RectTransform rt = (RectTransform)_measureProbe.transform;
                rt.sizeDelta = new Vector2(w, fontSize * 1.4f);
                Vector2 pref = _measureProbe.GetPreferredValues(text, w, 0f);
                if (pref.y > 0f)
                {
                    float result = Mathf.Max(pref.y, fontSize * 1.4f);
                    if (_measureCache.Count >= 8192) _measureCache.Clear();
                    _measureCache[key] = result;
                    return result;
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 文本高度测量失败: " + ex.Message);
            }
            return fallback;
        }
    }
}
