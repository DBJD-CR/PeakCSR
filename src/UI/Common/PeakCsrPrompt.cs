using System;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 极简原生风格确认/提示弹窗 (原 PcsrMenuWindow 内嵌 PeakCsrPrompt 拆分为独立文件)
    public static class PeakCsrPrompt
    {
        private static GameObject _root;

        public static bool IsOpen
        {
            get { return _root != null; }
        }

        public static int LastClosedFrame { get; private set; } = -100;

        public static void Close()
        {
            Destroy();
        }

        private sealed class EscCloser : MonoBehaviour
        {
            private void Update()
            {
                if (Input.GetKeyDown(KeyCode.Escape))
                {
                    PeakCsrPrompt.Destroy();
                }
            }
        }

        public static void Confirm(string message, Action onConfirm)
        {
            Show(CsrLoc.T("app.brand"), message, new[]
            {
                new Option(CsrLoc.T("win.btn.confirm"), onConfirm),
                new Option(CsrLoc.T("win.btn.cancel"), null)
            }, false, 780f, 400f);
        }

        public static void Info(string title, string message)
        {
            Show(title, message, new[] { new Option(CsrLoc.T("win.btn.ok"), null) }, false, 1240f, 820f);
        }

        // 富文本提示弹窗 (已渲染好的 TMP 富文本)
        public static void InfoRich(string title, string richMessage)
        {
            Show(title, richMessage, new[] { new Option(CsrLoc.T("win.btn.ok"), null) }, true, 1240f, 820f);
        }

        // Markdown 原生块渲染弹窗 (收件箱与高优通告详情共用)
        public static void Markdown(string title, string markdown)
        {
            ShowMarkdown(title, markdown ?? "", new[] { new Option(CsrLoc.T("win.btn.ok"), null) }, 1280f, 860f);
        }

        private static void ShowMarkdown(string title, string markdown, Option[] options, float w, float h)
        {
            Destroy();
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) return;
            UiKit.EnsureEventSystem();
            PcsrSfx.Play(PcsrSfxId.UiOpen);

            _root = new GameObject("PcsrPromptRoot", typeof(RectTransform));
            _root.AddComponent<EscCloser>();
            _root.transform.SetParent(canvas.transform, false);
            RectTransform rootRt = (RectTransform)_root.transform;
            rootRt.anchorMin = Vector2.zero;
            rootRt.anchorMax = Vector2.one;
            rootRt.offsetMin = Vector2.zero;
            rootRt.offsetMax = Vector2.zero;

            PeakWindowStyle.CreateBackdrop(rootRt, "Backdrop");
            PeakWindowStyle.WindowParts win = PeakWindowStyle.CreateWindow(
                rootRt, "PcsrPrompt", w, h, 74f, title, "");
            _root.transform.SetAsLastSibling();
            NativeUiFactory.EnsureCanvasAlive();
            NativeUiFactory.EnsureTopMost();

            TextMeshProUGUI titleText = win.Title;
            if (titleText != null)
            {
                RectTransform titleRt = titleText.transform as RectTransform;
                if (titleRt != null) NativeUiFactory.Place(titleRt, 30f, 0f, w - 60f - 110f, 74f);
                titleText.textWrappingMode = TextWrappingModes.NoWrap;
                titleText.overflowMode = TextOverflowModes.Ellipsis;
                titleText.alignment = TextAlignmentOptions.Left;
            }

            float viewX = 28f;
            float viewY = 22f;
            float viewW = w - viewX * 2f;
            float viewH = h - 196f - 18f;
            PeakWindowStyle.ScrollArea area = PeakWindowStyle.CreateScrollArea(win.Body, "MdScroll", viewX, viewY, viewW, viewH, viewH);
            float contentH = MarkdownNativeView.Build(area.Content, markdown, area.ContentWidth);
            area.Content.sizeDelta = new Vector2(0f, Mathf.Max(contentH, viewH));
            area.Scroll.scrollSensitivity = 28f;
            area.Scroll.verticalNormalizedPosition = 1f;
            // 布局稳定后再置一次顶部, 避免首帧位置偏移
            Canvas.ForceUpdateCanvases();
            area.Scroll.verticalNormalizedPosition = 1f;

            LayoutOptions(win.Body, options, w, h);
        }

        private static void LayoutOptions(Transform body, Option[] options, float w, float h)
        {
            if (body == null || options == null) return;

            float btnW = 180f;
            float totalW = options.Length * btnW + (options.Length - 1) * 14f;
            float startX = (w - totalW) / 2f;
            for (int i = 0; i < options.Length; i++)
            {
                Option opt = options[i];
                Button btn = PeakWindowStyle.CreatePill(
                    body, "PromptBtn" + i, opt.Label,
                    startX + i * (btnW + 14f), h - 74f - 88f, btnW, 46f, 19f);
                if (opt.Callback != null)
                {
                    Action cb = opt.Callback;
                    btn.onClick.AddListener(new UnityAction(() =>
                    {
                        Destroy();
                        cb();
                    }));
                }
                else
                {
                    btn.onClick.AddListener(new UnityAction(Destroy));
                }
            }
        }

        private struct Option
        {
            public string Label;
            public Action Callback;
            public Option(string label, Action callback)
            {
                Label = label;
                Callback = callback;
            }
        }

        private static void Show(string title, string message, Option[] options, bool richText, float w, float h)
        {
            Destroy();
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) return;
            // 弹窗每次都是新建, 一定是从无到有
            PcsrSfx.Play(PcsrSfxId.UiOpen);

            _root = new GameObject("PcsrPromptRoot", typeof(RectTransform));
            _root.AddComponent<EscCloser>();
            _root.transform.SetParent(canvas.transform, false);
            RectTransform rootRt = (RectTransform)_root.transform;
            rootRt.anchorMin = Vector2.zero;
            rootRt.anchorMax = Vector2.one;
            rootRt.offsetMin = Vector2.zero;
            rootRt.offsetMax = Vector2.zero;

            PeakWindowStyle.CreateBackdrop(rootRt, "Backdrop");

            PeakWindowStyle.WindowParts win = PeakWindowStyle.CreateWindow(
                rootRt, "PcsrPrompt", w, h, 74f, title, "");
            _root.transform.SetAsLastSibling();
            NativeUiFactory.EnsureCanvasAlive();
            NativeUiFactory.EnsureTopMost();

            TextMeshProUGUI titleText = win.Title;
            if (titleText != null)
            {
                RectTransform titleRt = titleText.transform as RectTransform;
                if (titleRt != null)
                {
                    NativeUiFactory.Place(titleRt, 30f, 0f, w - 60f - 110f, 74f);
                }
                titleText.textWrappingMode = TextWrappingModes.NoWrap;
                titleText.overflowMode = TextOverflowModes.Overflow;
                titleText.alignment = TextAlignmentOptions.Left;
            }

            float bodyWidth = w - 56f;
            float bodyHeight = h - 196f;
            TextMeshProUGUI body = PeakWindowStyle.CreateScrollingText(
                win.Body, "Body", message, 21f, PeakWindowStyle.TextPrimary,
                28f, 20f, bodyWidth, bodyHeight, 3f, 8f);
            if (body != null)
            {
                // RANKED DetailFont 在 richText=false 时中文字形回退可能整段空白, 统一保持富文本开启
                body.richText = true;
                body.margin = new Vector4(8f, 4f, 8f, 8f);
                RectTransform bodyRt = body.rectTransform;
                // CreateScrollingText 默认是上下拉伸锚点, 改成顶部锚点再按首选高度计算, 防止正文被撑出裁剪区
                bodyRt.anchorMin = new Vector2(0f, 1f);
                bodyRt.anchorMax = new Vector2(1f, 1f);
                bodyRt.pivot = new Vector2(0.5f, 1f);
                bodyRt.offsetMin = new Vector2(0f, -bodyHeight);
                bodyRt.offsetMax = new Vector2(0f, 0f);

                RectTransform content = body.transform.parent as RectTransform;
                if (content != null)
                {
                    Canvas.ForceUpdateCanvases();
                    float contentWidth = Mathf.Max(40f, bodyWidth - 20f - body.margin.x - body.margin.z);
                    float preferred = body.GetPreferredValues(message ?? "", contentWidth, 0f).y;
                    bodyRt.sizeDelta = new Vector2(0f, Mathf.Max(preferred + 24f, bodyHeight));
                    content.sizeDelta = new Vector2(0f, Mathf.Max(preferred + 32f, bodyHeight));
                }
                ScrollRect sr = body.GetComponentInParent<ScrollRect>();
                if (sr != null)
                {
                    sr.scrollSensitivity = 18f;
                    sr.verticalNormalizedPosition = 1f;
                }
            }

            float btnW = 180f;
            float totalW = options.Length * btnW + (options.Length - 1) * 14f;
            float startX = (w - totalW) / 2f;
            for (int i = 0; i < options.Length; i++)
            {
                Option opt = options[i];
                Button btn = PeakWindowStyle.CreatePill(
                    win.Body, "PromptBtn" + i, opt.Label,
                    startX + i * (btnW + 14f), h - 74f - 88f, btnW, 46f, 19f);
                if (opt.Callback != null)
                {
                    Action cb = opt.Callback;
                    btn.onClick.AddListener(new UnityAction(() =>
                    {
                        Destroy();
                        cb();
                    }));
                }
                else
                {
                    btn.onClick.AddListener(new UnityAction(Destroy));
                }
            }
        }

        private static void Destroy()
        {
            if (_root != null)
            {
                LastClosedFrame = Time.frameCount;
                UnityEngine.Object.Destroy(_root);
                _root = null;
                PcsrSfx.Play(PcsrSfxId.UiClose);
            }
        }
    }
}
