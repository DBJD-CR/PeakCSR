using System.Collections.Generic;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 全服高优通告横幅 Toast:
    //   - 独立置顶 ScreenSpaceOverlay 画布, 对局中/主菜单/加载中均可见, 跨场景常驻
    //   - 顶部滑入 -> 停留 (默认 12s) -> 滑出, 多条排队播放
    //   - 横幅本体只展示纯文本摘要 (避免富文本与省略号组合空网格), 右侧提供「详情」按钮打开 Markdown 详情弹窗
    //   - 滑入完成时播放 vote start 音效 (PcsrSfxId.VoteStart), 与对局投票提示音一致
    public sealed class BroadcastNoticeToast : MonoBehaviour
    {
        private const string CanvasName = "PeakCSR_BroadcastToastCanvas";
        private const int CanvasOrder = 32767;

        private const float CardWidth = 980f;
        private const float CardHeight = 168f;
        private const float TopInset = 10f;
        private const float HiddenY = CardHeight + 30f;

        private const float SlideInSeconds = 0.28f;
        private const float SlideOutSeconds = 0.22f;

        private static readonly Color EdgeColor = new Color(0.98f, 0.68f, 0.18f, 0.95f);
        private static readonly Color FillColor = new Color(0.08f, 0.06f, 0.05f, 0.97f);
        private static readonly Color BadgeColor = new Color(0.98f, 0.68f, 0.18f, 0.18f);
        private static readonly Color TitleColor = new Color(1f, 0.80f, 0.32f, 1f);
        private static readonly Color BodyColor = new Color(0.97f, 0.97f, 0.98f, 1f);
        private static readonly Color TagColor = new Color(1f, 0.62f, 0.2f, 1f);

        private sealed class NoticeCardData
        {
            public string DedupKey;
            public string Tag;
            public string Title;
            public string Body;
            public bool Markdown;
            public float HoldSeconds;
            public bool PlaySound;
            public string DetailRichText;
            public string PlainSummary;
        }

        private static BroadcastNoticeToast _instance;
        private enum Phase { Idle, SlideIn, Hold, SlideOut }

        private readonly Queue<NoticeCardData> _queue = new Queue<NoticeCardData>();
        private readonly HashSet<string> _sessionShown = new HashSet<string>();
        private Phase _phase = Phase.Idle;
        private float _phaseStartedAt;
        private float _holdSeconds = 12f;
        private float _nextOrderCheckAt;
        private NoticeCardData _current;

        private Canvas _canvas;
        private RectTransform _card;
        private CanvasGroup _group;
        private Image _edge;
        private Image _badge;
        private TextMeshProUGUI _tagLabel;
        private TextMeshProUGUI _titleLabel;
        private TextMeshProUGUI _bodyLabel;
        private bool _built;

        public static void Ensure()
        {
            if (_instance != null) return;
            GameObject go = new GameObject("PeakCSR_BroadcastToast");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<BroadcastNoticeToast>();
        }

        // 投递一条高优通告; dedupKey 非空时同次游戏会话内只播一次
        public static void Enqueue(string dedupKey, string tag, string title, string plainSummary,
            string detailRichText, float holdSeconds, bool playSound, bool markdown)
        {
            Ensure();
            if (_instance == null) return;
            _instance.EnqueueInternal(dedupKey, tag, title, plainSummary, detailRichText, holdSeconds, playSound, markdown);
        }

        public static void ShowPreview()
        {
            Enqueue("preview:" + Time.realtimeSinceStartup, CsrLoc.T("broadcast.tag.test"),
                CsrLoc.T("broadcast.preview.title"), CsrLoc.T("broadcast.preview.body"),
                null, 10f, true, false);
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }
            _instance = this;
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(_instance, this)) _instance = null;
            if (_canvas != null) { Destroy(_canvas.gameObject); _canvas = null; }
        }

        private void EnqueueInternal(string dedupKey, string tag, string title, string plainSummary,
            string detailRichText, float holdSeconds, bool playSound, bool markdown)
        {
            if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(plainSummary)) return;
            if (!string.IsNullOrEmpty(dedupKey) && !_sessionShown.Add(dedupKey)) return;

            _queue.Enqueue(new NoticeCardData
            {
                DedupKey = dedupKey,
                Tag = string.IsNullOrEmpty(tag) ? CsrLoc.T("broadcast.tag.notice") : tag,
                Title = title ?? "",
                Body = plainSummary ?? "",
                DetailRichText = detailRichText ?? "",
                PlainSummary = plainSummary ?? "",
                Markdown = markdown,
                HoldSeconds = holdSeconds < 3f ? 3f : (holdSeconds > 60f ? 60f : holdSeconds),
                PlaySound = playSound
            });
            if (_phase == Phase.Idle) Advance();
        }

        private void Advance()
        {
            if (_queue.Count == 0)
            {
                _phase = Phase.Idle;
                _current = null;
                if (_card != null) _card.gameObject.SetActive(false);
                return;
            }

            EnsureHost();
            if (_canvas == null) { _phase = Phase.Idle; return; }
            if (_card == null || _card.parent != _canvas.transform) ResetRefs();
            if (!_built && !Build())
            {
                _phase = Phase.Idle;
                _queue.Clear();
                return;
            }

            _current = _queue.Dequeue();
            _holdSeconds = _current.HoldSeconds;
            _card.gameObject.SetActive(true);
            _card.SetAsLastSibling();
            if (_tagLabel != null) _tagLabel.text = _current.Tag;
            if (_titleLabel != null)
            {
                _titleLabel.text = UiKit.FitText(_titleLabel, _current.Title, 0f);
                if (_titleLabel.text != _current.Title) _titleLabel.text = _current.Title;
            }
            if (_bodyLabel != null) _bodyLabel.text = _current.Body;

            _canvas.sortingOrder = CanvasOrder;
            _canvas.gameObject.SetActive(false);
            _canvas.gameObject.SetActive(true);
            _card.SetAsLastSibling();

            ApplyY(HiddenY);
            SetAlpha(0f);
            _phase = Phase.SlideIn;
            _phaseStartedAt = Time.unscaledTime;

            if (_current.PlaySound)
            {
                PcsrSfx.Play(PcsrSfxId.VoteStart);
            }
        }

        private void Update()
        {
            if (_phase == Phase.Idle) return;

            if (Time.unscaledTime >= _nextOrderCheckAt)
            {
                _nextOrderCheckAt = Time.unscaledTime + 0.5f;
                if (_canvas != null && _canvas.sortingOrder != CanvasOrder)
                {
                    _canvas.sortingOrder = CanvasOrder;
                }
            }

            float t = Time.unscaledTime - _phaseStartedAt;
            switch (_phase)
            {
                case Phase.SlideIn:
                    {
                        float k = Mathf.Clamp01(t / SlideInSeconds);
                        float inv = 1f - k;
                        float e = 1f - inv * inv * inv;
                        ApplyY(Mathf.Lerp(HiddenY, TopInset, e));
                        SetAlpha(Mathf.Clamp01(k * 1.5f));
                        if (k >= 1f) { _phase = Phase.Hold; _phaseStartedAt = Time.unscaledTime; }
                        break;
                    }
                case Phase.Hold:
                    {
                        ApplyY(TopInset);
                        SetAlpha(1f);
                        if (t >= _holdSeconds) { _phase = Phase.SlideOut; _phaseStartedAt = Time.unscaledTime; }
                        break;
                    }
                case Phase.SlideOut:
                    {
                        float k = Mathf.Clamp01(t / SlideOutSeconds);
                        ApplyY(Mathf.Lerp(TopInset, -HiddenY, k * k * k));
                        SetAlpha(1f - k);
                        if (k >= 1f) { _phase = Phase.Idle; Advance(); }
                        break;
                    }
            }
        }

        private void ApplyY(float inset)
        {
            if (_card != null) _card.anchoredPosition = new Vector2(0f, -inset);
        }

        private void SetAlpha(float a)
        {
            if (_group != null) _group.alpha = a;
        }

        private void EnsureHost()
        {
            if (_canvas != null)
            {
                if (!_canvas.gameObject.activeSelf) _canvas.gameObject.SetActive(true);
                return;
            }
            GameObject go = new GameObject(CanvasName);
            DontDestroyOnLoad(go);
            _canvas = go.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = CanvasOrder;
            CanvasScaler scaler = go.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;
            _canvas.gameObject.AddComponent<GraphicRaycaster>();
            ResetRefs();
        }

        private void ResetRefs()
        {
            _built = false;
            _card = null;
            _group = null;
            _edge = null;
            _badge = null;
            _tagLabel = null;
            _titleLabel = null;
            _bodyLabel = null;
        }

        private bool Build()
        {
            if (_canvas == null) return false;
            GameObject rootGo = new GameObject("PcsrBroadcastToastRoot", typeof(RectTransform));
            rootGo.transform.SetParent(_canvas.transform, false);
            _card = (RectTransform)rootGo.transform;
            _card.anchorMin = new Vector2(0.5f, 1f);
            _card.anchorMax = new Vector2(0.5f, 1f);
            _card.pivot = new Vector2(0.5f, 1f);
            _card.sizeDelta = new Vector2(CardWidth, CardHeight);
            _card.anchoredPosition = new Vector2(0f, -HiddenY);

            _group = rootGo.AddComponent<CanvasGroup>();
            _group.alpha = 0f;
            // 必须开启 blocksRaycasts 让子级「详情」按钮能点击; 非按钮装饰图 raycastTarget 全部置 false, 避免挡住周围
            _group.blocksRaycasts = true;
            _group.interactable = true;

            _edge = PeakWindowStyle.CreateSurface(_card, "Edge", EdgeColor, 18);
            NativeUiFactory.Place(_edge.rectTransform, 0f, 0f, CardWidth, CardHeight);
            _edge.raycastTarget = true;
            Button cardBtn = _edge.gameObject.AddComponent<Button>();
            cardBtn.transition = Selectable.Transition.None;
            cardBtn.onClick.AddListener(new UnityAction(OnDetailClicked));

            Image fill = PeakWindowStyle.CreateSurface(_edge.rectTransform, "Fill", FillColor, 16);
            NativeUiFactory.Place(fill.rectTransform, 3f, 3f, CardWidth - 6f, CardHeight - 6f);
            fill.raycastTarget = true;
            Button fillBtn = fill.gameObject.AddComponent<Button>();
            fillBtn.transition = Selectable.Transition.None;
            fillBtn.onClick.AddListener(new UnityAction(OnDetailClicked));

            // 左侧色条与标签
            Image stripe = PeakWindowStyle.CreateSurface(fill.rectTransform, "Stripe", EdgeColor, 3);
            NativeUiFactory.Place(stripe.rectTransform, 22f, 20f, 7f, CardHeight - 40f);
            stripe.raycastTarget = false;

            _badge = PeakWindowStyle.CreateSurface(fill.rectTransform, "TagBadge", BadgeColor, 10);
            NativeUiFactory.Place(_badge.rectTransform, 46f, 20f, 118f, 32f);
            _badge.raycastTarget = false;
            _tagLabel = UiKit.CreateText(_badge.rectTransform, "TagText", "", 18f, TitleColor, 0f, 1f, 118f, 30f);
            _tagLabel.alignment = TextAlignmentOptions.Center;
            _tagLabel.fontStyle = FontStyles.Normal;

            _titleLabel = UiKit.CreateText(fill.rectTransform, "Title", "", 27f, TitleColor,
                180f, 16f, CardWidth - 180f - 190f, 40f, wrap: true);
            _titleLabel.overflowMode = TextOverflowModes.Ellipsis;
            _titleLabel.fontStyle = FontStyles.Normal;
            _titleLabel.richText = false;

            _bodyLabel = UiKit.CreateText(fill.rectTransform, "Body", "", 21f, BodyColor,
                46f, 66f, CardWidth - 46f - 190f, CardHeight - 66f - 20f, wrap: true);
            _bodyLabel.overflowMode = TextOverflowModes.Ellipsis;
            _bodyLabel.richText = false;

            Button detailBtn = PeakWindowStyle.CreatePill(fill.rectTransform, "BtnDetail",
                CsrLoc.T("broadcast.detail"), CardWidth - 166f, CardHeight - 66f, 132f, 42f, 19f);
            NativeUiFactory.Place(detailBtn.GetComponent<RectTransform>(), CardWidth - 168f, 20f, 132f, 42f);
            Image btnImg = detailBtn.GetComponent<Image>();
            if (btnImg != null) btnImg.color = new Color(0.95f, 0.66f, 0.22f, 0.92f);
            detailBtn.onClick.AddListener(new UnityAction(OnDetailClicked));

            rootGo.SetActive(false);
            _built = true;
            return true;
        }

        private void OnDetailClicked()
        {
            NoticeCardData data = _current;
            if (data == null) return;
            // 弹出详情后立刻收掉当前横幅继续下一条
            _phase = Phase.Idle;
            if (_card != null) _card.gameObject.SetActive(false);
            Advance();

            string title = string.IsNullOrEmpty(data.Title) ? data.Tag : data.Title;
            string body = string.IsNullOrEmpty(data.DetailRichText) ? data.Body : data.DetailRichText;
            if (string.IsNullOrEmpty(body)) body = CsrLoc.T("inbox.empty");
            if (data.Markdown) PeakCsrPrompt.Markdown(title, body);
            else PeakCsrPrompt.Info(title, body);
        }
    }
}
