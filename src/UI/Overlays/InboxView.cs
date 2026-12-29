using System;
using System.Collections.Generic;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 收件箱窗口: 标题栏未读红点按钮拉起的通知列表
    public sealed class InboxView : MonoBehaviour
    {
        private const float WinW = 980f;
        private const float WinH = 760f;
        private const float TitleH = 74f;
        private const float BodyPad = 24f;
        private const float RowH = 78f;
        private const float RowGap = 8f;
        private const float ListH = 560f;

        private static InboxView _instance;
        private RectTransform _root;
        private PeakWindowStyle.WindowParts _window;
        private PcsrScrollList _list;
        private TextMeshProUGUI _emptyLabel;
        private readonly List<InboxItem> _items = new List<InboxItem>();
        private bool _open;

        public static bool IsAnyOpen
        {
            get { return _instance != null && _instance._open; }
        }

        private sealed class RowWidgets
        {
            public Image Stripe;
            public TextMeshProUGUI Title;
            public TextMeshProUGUI Meta;
            public TextMeshProUGUI Body;
            public Image ReadBg;
        }
        private readonly List<RowWidgets> _rows = new List<RowWidgets>();

        public static void ShowWindow()
        {
            if (_instance == null)
            {
                GameObject go = new GameObject("PeakCSR_Inbox");
                DontDestroyOnLoad(go);
                go.AddComponent<InboxView>();
            }
            if (_instance != null) _instance.Open();
        }

        private void Awake()
        {
            _instance = this;
            NotificationCenter.OnChanged += OnCenterChanged;
            CsrLoc.OnLanguageChanged += OnLanguageChanged;
        }

        private void OnDestroy()
        {
            NotificationCenter.OnChanged -= OnCenterChanged;
            CsrLoc.OnLanguageChanged -= OnLanguageChanged;
            if (ReferenceEquals(_instance, this)) _instance = null;
        }

        private void OnCenterChanged()
        {
            if (_open) Refresh();
        }

        private void OnLanguageChanged()
        {
            if (!_open) return;
            LocalizedTextBinder.RefreshAll();
            Refresh();
        }

        private void Open()
        {
            UiKit.EnsureEventSystem();
            NativeUiFactory.GetCanvas();
            if (_root == null) BuildUi();
            if (_root == null) return;
            bool wasOpen = _open;
            _root.gameObject.SetActive(true);
            _root.SetAsLastSibling();
            _open = true;
            PcsrSfxUi.Opened(wasOpen);
            NativeUiFactory.EnsureCanvasAlive();
            NativeUiFactory.EnsureTopMost();
            if (NotificationCenter.Instance != null) NotificationCenter.Instance.RefreshNow(true);
            Refresh();
        }

        private void Close()
        {
            bool wasOpen = _open;
            if (_root != null) _root.gameObject.SetActive(false);
            _open = false;
            PcsrSfxUi.Closed(wasOpen);
        }

        private void Update()
        {
            if (!_open) return;
            if (!PeakCsrPrompt.IsOpen && Input.GetKeyDown(KeyCode.Escape)) Close();
        }

        internal void PrewarmUi()
        {
            if (_root == null) BuildUi();
            if (_list != null)
            {
                // 只填本地已缓存的通知, 不触发 RefreshNow 云端拉取
                Refresh();
            }
            if (_root != null && _root.gameObject.activeSelf) _root.gameObject.SetActive(false);
        }

        private void BuildUi()
        {
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) return;
            GameObject rootGo = new GameObject("PcsrInboxRoot", typeof(RectTransform));
            rootGo.transform.SetParent(canvas.transform, false);
            _root = (RectTransform)rootGo.transform;
            _root.anchorMin = Vector2.zero;
            _root.anchorMax = Vector2.one;
            _root.offsetMin = Vector2.zero;
            _root.offsetMax = Vector2.zero;
            PeakWindowStyle.CreateBackdrop(_root, "InboxBackdrop");

            _window = PeakWindowStyle.CreateWindow(_root, "PcsrInbox", WinW, WinH, TitleH,
                CsrLoc.T("inbox.title"), "");
            TextMeshProUGUI title = _window.Title;
            if (title != null)
            {
                RectTransform rt = title.transform as RectTransform;
                if (rt != null) NativeUiFactory.Place(rt, 30f, 0f, WinW - 60f - 180f, TitleH);
                title.textWrappingMode = TextWrappingModes.NoWrap;
                title.overflowMode = TextOverflowModes.Overflow;
                title.alignment = TextAlignmentOptions.Left;
                LocalizedTextBinder.Bind(title, "inbox.title");
            }

            Button close = PeakWindowStyle.CreatePill(_window.TitleBar, "InboxClose", "X",
                WinW - 14f - 72f, 20f, 48f, 42f, 24f);
            UiKit.TintOnBar(close);
            close.onClick.AddListener(new UnityAction(Close));

            RectTransform body = _window.Body;
            float inner = WinW - 48f;
            Button markAll = PeakWindowStyle.CreatePill(_window.TitleBar, "InboxMarkAll",
                CsrLoc.T("inbox.mark_all"), WinW - 14f - 72f - 12f - 176f, 20f, 176f, 42f, 17f);
            UiKit.TintOnBar(markAll);
            markAll.onClick.AddListener(new UnityAction(OnMarkAllClicked));
            LocalizedTextBinder.BindPill(markAll, "inbox.mark_all");

            _emptyLabel = UiKit.CreateText(body, "InboxEmpty", CsrLoc.T("inbox.empty"),
                18f, PeakWindowStyle.TextMuted, 26f, 40f, inner, 28f);
            LocalizedTextBinder.Bind(_emptyLabel, "inbox.empty");

            _list = PcsrScrollList.Create(body, "InboxList", 24f, 78f, inner, ListH, RowH, 3);
            _list.SetRowBinder(BindRow);
            _list.SetClickHandler(OnRowClicked);
            _list.SetScrollChangedHandler(Refill);

            _root.gameObject.SetActive(false);
        }

        private void BindRow(int rowIndex, RectTransform row)
        {
            while (_rows.Count <= rowIndex)
            {
                RowWidgets w = new RowWidgets();
                w.ReadBg = PeakWindowStyle.CreateSurface(row, "ReadBg", new Color(1f, 1f, 1f, 0.04f), 8);
                w.ReadBg.raycastTarget = false;
                RectTransform rt = (RectTransform)w.ReadBg.transform;
                rt.anchorMin = new Vector2(0f, 1f);
                rt.anchorMax = new Vector2(1f, 1f);
                rt.pivot = new Vector2(0f, 1f);
                rt.anchoredPosition = Vector2.zero;
                rt.sizeDelta = new Vector2(0f, RowH - RowGap);

                w.Stripe = PeakWindowStyle.CreateSurface(rt, "Stripe", new Color(0.95f, 0.72f, 0.24f, 1f), 2);
                NativeUiFactory.Place((RectTransform)w.Stripe.transform, 0f, 4f, 5f, RowH - RowGap - 8f);
                w.Stripe.raycastTarget = false;

                w.Title = UiKit.CreateText(rt, "Title", "", 19f, PeakWindowStyle.TextPrimary, 16f, 6f, 720f, 26f);
                w.Meta = UiKit.CreateTextRight(rt, "Meta", "", 13f, PeakWindowStyle.TextMuted, 720f, 8f, 190f, 22f);
                w.Body = UiKit.CreateText(rt, "Body", "", 14f, PeakWindowStyle.TextMuted, 16f, 34f, 880f, 34f, wrap: true);
                w.Body.overflowMode = TextOverflowModes.Ellipsis;
                _rows.Add(w);
            }
        }

        private void OnRowClicked(int dataIndex)
        {
            if (dataIndex < 0 || dataIndex >= _items.Count) return;
            InboxItem it = _items[dataIndex];
            if (it == null) return;
            if (NotificationCenter.Instance != null) NotificationCenter.Instance.MarkRead(it.Id);
            ShowDetail(it);
            Refresh();
        }

        private void ShowDetail(InboxItem it)
        {
            if (it.Local)
            {
                PeakCsrPrompt.Info(CsrLoc.T(it.TitleKey), CsrLoc.T(it.BodyKey, BehaviorRules.FormatMinutes(it.Arg)));
                return;
            }
            if (it.Markdown)
            {
                PeakCsrPrompt.Markdown(it.Title, it.Body);
                return;
            }
            PeakCsrPrompt.Info(it.Title, it.Body ?? "");
        }

        // 列表行只做纯文本单行预览 (富文本与 Ellipsis 组合会生成空网格)
        private static string PreviewBody(InboxItem it)
        {
            if (it == null) return "";
            if (it.Local) return CsrLoc.T(it.BodyKey, BehaviorRules.FormatMinutes(it.Arg));
            string body = it.Markdown ? MarkdownToTmp.ToPlainText(it.Body) : (it.Body ?? "");
            return body.Replace("\r", " ").Replace("\n", " ");
        }

        private void OnMarkAllClicked()
        {
            if (!ClickGuard.Allow("inbox.markall", 1f)) return;
            if (NotificationCenter.Instance != null) NotificationCenter.Instance.MarkAllReadInclMail();
            Refresh();
        }

        private void Refresh()
        {
            _items.Clear();
            if (NotificationCenter.Instance != null) _items.AddRange(NotificationCenter.Instance.GetItems());
            if (_emptyLabel != null) _emptyLabel.gameObject.SetActive(_items.Count == 0);
            _list.SetItemCount(_items.Count);
            Refill();
        }

        private void Refill()
        {
            int first = _list.VisibleStartIndex;
            for (int i = 0; i < _rows.Count; i++)
            {
                int dataIndex = first + i;
                RowWidgets w = _rows[i];
                if (dataIndex >= _items.Count)
                {
                    if (w.ReadBg != null) w.ReadBg.gameObject.SetActive(false);
                    continue;
                }
                InboxItem it = _items[dataIndex];
                if (w.ReadBg != null) w.ReadBg.gameObject.SetActive(true);
                bool read = NotificationCenter.Instance != null && NotificationCenter.Instance.IsRead(it.Id);
                if (w.Stripe != null) w.Stripe.color = read ? new Color(0.45f, 0.5f, 0.56f, 0.7f) : new Color(0.95f, 0.72f, 0.24f, 1f);
                if (w.Title != null)
                {
                    w.Title.text = it.Local ? CsrLoc.T(it.TitleKey) : it.Title;
                    w.Title.color = read ? PeakWindowStyle.TextMuted : PeakWindowStyle.TextPrimary;
                }
                if (w.Meta != null)
                {
                    w.Meta.text = CloudLadderClient.FormatHistoryClock(it.CreatedAtMs);
                }
                if (w.Body != null)
                {
                    w.Body.text = PreviewBody(it);
                }
            }
        }
    }
}
