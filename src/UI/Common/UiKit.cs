using System;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCSR
{
    // 通用控件构建辅助与文本截断 FitText (原 PcsrMenuWindow 私有静态工具收口)
    public static class UiKit
    {
        // 字体缓存: 拿到就存住, 拿不到下次再问
        private static TMP_FontAsset _detailFont;

        private static TMP_FontAsset DetailFont()
        {
            if (_detailFont != null) return _detailFont;
            try { _detailFont = NativeUiFactory.GetDetailFont(); }
            catch { _detailFont = null; }
            return _detailFont;
        }

        // 自建文本节点: 与 PeakWindowStyle.CreateText 的默认值保持一致
        // (明细字体 / 常规字重 / 不拦射线 / 开启富文本)
        private static TextMeshProUGUI NewLabel(
            Transform parent, string name, string text, float size, Color color, TextAlignmentOptions align)
        {
            GameObject go = new GameObject(name, typeof(RectTransform), typeof(TextMeshProUGUI));
            go.transform.SetParent(parent, false);
            TextMeshProUGUI label = go.GetComponent<TextMeshProUGUI>();
            TMP_FontAsset font = DetailFont();
            if (font != null) label.font = font;
            label.text = text;
            label.fontSize = size;
            label.color = color;
            label.alignment = align;
            label.fontStyle = FontStyles.Normal;
            label.characterSpacing = 0f;
            label.richText = true;
            label.raycastTarget = false;
            return label;
        }

        public static TextMeshProUGUI CreateText(
            Transform parent, string name, string text, float size, Color color,
            float x, float y, float w, float h, bool wrap = false)
        {
            TextMeshProUGUI label = NewLabel(
                parent, name, text, size, color, TextAlignmentOptions.Left);
            float minHeight = size * 1.35f;
            NativeUiFactory.Place((RectTransform)label.transform, x, y, w, Mathf.Max(h, minHeight));
            label.textWrappingMode = wrap ? TextWrappingModes.Normal : TextWrappingModes.NoWrap;
            label.overflowMode = TextOverflowModes.Overflow;
            label.margin = Vector4.zero;
            return label;
        }

        public static TextMeshProUGUI CreateTextRight(
            Transform parent, string name, string text, float size, Color color,
            float x, float y, float w, float h)
        {
            TextMeshProUGUI label = NewLabel(
                parent, name, text, size, color, TextAlignmentOptions.Right);
            float minHeight = size * 1.35f;
            NativeUiFactory.Place((RectTransform)label.transform, x, y, w, Mathf.Max(h, minHeight));
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.overflowMode = TextOverflowModes.Overflow;
            label.margin = Vector4.zero;
            return label;
        }

        // 自建圆角卡片: 外白描边 + 内缩填充, 与 PeakWindowStyle.CreateBox 观感一致
        public static RectTransform CreateCard(Transform parent, string name, string heading,
            float x, float y, float w, float h)
        {
            Image edge = PeakWindowStyle.CreateSurface(parent, name, PeakWindowStyle.BoxBorder, 20);
            RectTransform rt = (RectTransform)edge.transform;
            NativeUiFactory.Place(rt, x, y, w, h);

            Image fill = PeakWindowStyle.CreateSurface(rt, "Fill", PeakWindowStyle.BoxFill, 18);
            RectTransform fillRt = (RectTransform)fill.transform;
            NativeUiFactory.Place(fillRt, 3f, 3f, w - 6f, h - 6f);

            if (!string.IsNullOrEmpty(heading))
            {
                TextMeshProUGUI cap = NewLabel(fillRt, "Heading", heading, 25f,
                    PeakWindowStyle.Heading, TextAlignmentOptions.Left);
                NativeUiFactory.Place((RectTransform)cap.transform, 21f, 11f, w - 48f, 32f);
                cap.textWrappingMode = TextWrappingModes.NoWrap;
                cap.overflowMode = TextOverflowModes.Overflow;
            }
            return fillRt;
        }

        // 内容构建完才知道真实高度: 回写内填充与外包边 (边距固定 3px)
        public static void ResizeCard(RectTransform fill, float w, float h)
        {
            if (fill == null) return;
            fill.sizeDelta = new Vector2(Mathf.Max(0f, w), Mathf.Max(0f, h));
            RectTransform edge = fill.parent as RectTransform;
            if (edge != null) edge.sizeDelta = new Vector2(Mathf.Max(0f, w + 6f), Mathf.Max(0f, h + 6f));
        }

        // PeakWindowStyle.CreateInputField 内部把 contentType 写死为 IntegerNumber(2),
        // 导致所有输入框都拒收非数字。完全对齐 RANKED 原生 CodeInput 的做法:
        // 只设 characterLimit 和 contentType, 不改 richText/overflowMode/lineType
        // (内层 Text 高度仅 28px, 一旦改成 Truncate 会把超高行连同光标整行裁成空白)。
        public static void ConfigurePlainInput(TMP_InputField input, int characterLimit, bool alphanumericOnly)
        {
            if (input == null) return;

            input.characterLimit = characterLimit;
            input.contentType = alphanumericOnly
                ? TMP_InputField.ContentType.Alphanumeric
                : TMP_InputField.ContentType.Standard;
            input.characterValidation = alphanumericOnly
                ? TMP_InputField.CharacterValidation.Alphanumeric
                : TMP_InputField.CharacterValidation.None;
            input.restoreOriginalTextOnEscape = false;

            // 40px 高的输入框默认上下各留 6px 只剩 28px 文本高度, 边缘字号容易触发 TMP 整行不绘制;
            // 收紧到上下各 2px 并清零 margin, 保持工厂默认的 Overflow 模式
            if (input.textViewport != null)
            {
                input.textViewport.offsetMin = new Vector2(14f, 2f);
                input.textViewport.offsetMax = new Vector2(-14f, -2f);
            }
            if (input.textComponent != null) input.textComponent.margin = Vector4.zero;

            PcsrInputFocusGuard guard = input.GetComponent<PcsrInputFocusGuard>();
            if (guard == null) guard = input.gameObject.AddComponent<PcsrInputFocusGuard>();
            guard.Init(input, alphanumericOnly);
        }

        // 标题行右侧要放刷新按钮时, 把标题可用宽度收窄到按钮左侧, 防止长标题被压住
        public static void ShortenBoxHeading(RectTransform box, float boxW, float rightReserve)
        {
            if (box == null) return;
            Transform heading = box.Find("Heading");
            if (heading == null) return;
            RectTransform rt = heading as RectTransform;
            if (rt == null) return;
            // 与旧版一致: 标题起始于 BoxPad, 右侧也要留出 BoxPad 边距
            float w = boxW - 24f * 2f - rightReserve;
            if (w > 40f) rt.sizeDelta = new Vector2(w, rt.sizeDelta.y);
        }

        // 按目标控件的实际像素宽度截断文本并补省略号, 中文按两倍宽估算
        public static string FitText(TMP_Text target, string text, float reservePx)
        {
            if (target == null || string.IsNullOrEmpty(text)) return text ?? "";

            RectTransform rt = target.transform as RectTransform;
            float available = (rt != null ? rt.rect.width : 200f) - reservePx - 6f;
            if (available <= 0f) return text;

            float fontSize = target.fontSize > 0f ? target.fontSize : 16f;
            float asciiWidth = fontSize * 0.55f;

            float used = 0f;
            int cut = text.Length;
            for (int i = 0; i < text.Length; i++)
            {
                float w = text[i] > 0x2E80 ? asciiWidth * 2f : asciiWidth;
                if (used + w > available)
                {
                    cut = i;
                    break;
                }
                used += w;
            }
            if (cut >= text.Length) return text;
            return cut <= 1 ? "…" : text.Substring(0, cut - 1) + "…";
        }

        public static void SetActive(Component comp, bool active)
        {
            if (comp != null && comp.gameObject.activeSelf != active)
            {
                comp.gameObject.SetActive(active);
            }
        }

        // 面板刷新字段异常统一收口 (保留原 Safe 语义, 日志带上下文)
        public static void Safe(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 面板刷新字段异常: " + ex.Message);
            }
        }

        public static string SafeBiomeLabel(int levelIndex)
        {
            try
            {
                return RankedPeak.Services.MapCatalog.GetBiomeLabel(levelIndex) ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        // 确保存在可用 EventSystem (原 PcsrMenuWindow.EnsureEventSystem 迁移)
        public static void EnsureEventSystem()
        {
            UnityEngine.EventSystems.EventSystem existing =
                UnityEngine.Object.FindAnyObjectByType<UnityEngine.EventSystems.EventSystem>();
            if (existing != null)
            {
                if (!existing.gameObject.activeSelf) existing.gameObject.SetActive(true);
                if (!existing.enabled) existing.enabled = true;
                return;
            }

            GameObject go = new GameObject("PeakCSR_EventSystem");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<UnityEngine.EventSystems.EventSystem>();

            System.Type moduleType = System.Type.GetType("UnityEngine.InputSystem.UI.InputSystemUIInputModule, Unity.InputSystem");
            if (moduleType != null)
            {
                try
                {
                    go.AddComponent(moduleType);
                    return;
                }
                catch (System.Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 挂载 InputSystemUIInputModule 失败: " + ex.Message);
                }
            }

            try
            {
                go.AddComponent<UnityEngine.EventSystems.StandaloneInputModule>();
            }
            catch (System.Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 无可用输入模块, 窗口可能无法点击: " + ex.Message);
            }
        }

        // 标题栏按钮统一半透明白 (浅蓝标题栏上的可读性)
        public static void TintOnBar(Button button)
        {
            Image img = button.GetComponent<Image>();
            if (img != null) img.color = new Color(1f, 1f, 1f, 0.22f);
        }
    }
}
