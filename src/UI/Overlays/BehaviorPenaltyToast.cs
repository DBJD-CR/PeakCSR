using System.Collections.Generic;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCSR
{
    // 行为惩罚提示条: 复刻 PB 突破条的位置/动效/队列, 改为警告色调与投票提示音
    public sealed class BehaviorPenaltyToast : MonoBehaviour
    {
        private const string RootName = "PcsrBehaviorToastRoot";
        private const string CanvasName = "PeakCSR_BehaviorToastCanvas";
        private const int CanvasOrder = 32767;
        public const float DefaultStartDelaySeconds = 6f;

        private const float CardWidth = 800f;
        private const float CardWidthEn = 950f;
        private const float CardHeight = 140f;
        private const float TopInset = 6f;
        private const float HiddenY = CardHeight + 20f;
        private const float BadgeSize = 90f;
        private const float BadgeX = 25f;
        private const float TextLeft = 145f;
        private const float BadgeGlyphYOffset = -8f;

        private const float SlideInSeconds = 0.26f;
        private const float HoldSeconds = 4.8f;
        private const float SlideOutSeconds = 0.2f;
        private const float BuildRetryInterval = 0.25f;
        private const float MaxWaitedStep = 0.1f;
        private const float OrderCheckInterval = 0.5f;

        private const int EdgeRadius = 16;
        private const int FillRadius = 14;
        private const int BadgeRadius = 12;

        // 警告色调
        private static readonly Color WarnEdge = new Color(0.86f, 0.56f, 0.18f, 0.82f);
        private static readonly Color CoolEdge = new Color(0.85f, 0.28f, 0.24f, 0.85f);
        private static readonly Color FillColor = new Color(0.07f, 0.055f, 0.05f, 0.97f);
        private static readonly Color SheenColor = new Color(1f, 0.85f, 0.7f, 0.035f);
        private static readonly Color WarnBadgeRing = new Color(0.95f, 0.66f, 0.28f, 0.42f);
        private static readonly Color WarnBadgeFill = new Color(0.95f, 0.66f, 0.28f, 0.14f);
        private static readonly Color CoolBadgeRing = new Color(0.95f, 0.35f, 0.3f, 0.45f);
        private static readonly Color CoolBadgeFill = new Color(0.95f, 0.35f, 0.3f, 0.14f);
        private static readonly Color WarnGlyph = new Color(1f, 0.78f, 0.38f);
        private static readonly Color CoolGlyph = new Color(1f, 0.46f, 0.4f);
        private static readonly Color TitleColor = new Color(1f, 0.78f, 0.38f);
        private static readonly Color NameColor = new Color(0.82f, 0.84f, 0.88f);
        private static readonly Color ValueColor = new Color(0.97f, 0.97f, 0.98f);
        private static readonly Color UnderlineColor = new Color(0.82f, 0.77f, 0.74f, 0.14f);
        private static readonly Color AccentLineColor = new Color(0.95f, 0.66f, 0.28f, 0.55f);

        private const float TitleSize = 30f;
        private const float TitleSizeEn = 27f;
        private const float NameSize = 23f;
        private const float ValueSize = 28f;
        private const float ValueSizeEn = 25f;

        private float _cardWidth = CardWidth;

        private void ResolveLayout()
        {
            bool en = CsrLoc.Current != CsrLanguage.ZhCn;
            _cardWidth = en ? CardWidthEn : CardWidth;
        }

        private static BehaviorPenaltyToast _instance;
        private enum Phase { Idle, Waiting, SlideIn, Hold, SlideOut }

        private Queue<BehaviorPenaltyResult> _queue = new Queue<BehaviorPenaltyResult>();
        private Phase _phase = Phase.Idle;
        private float _phaseStartedAt;
        private BehaviorPenaltyResult _current;
        private float _nextBuildTryAt;
        private float _startDelay;
        private float _waited;
        private float _nextOrderCheckAt;
        private bool _sfxPlayed;

        private Canvas _canvas;
        private RectTransform _card;
        private CanvasGroup _group;
        private Image _edge;
        private Image _badgeRing;
        private Image _badge;
        private TextMeshProUGUI _glyph;
        private Image _glyphBar;
        private Image _glyphDot;
        private TextMeshProUGUI _titleLabel;
        private TextMeshProUGUI _nameLabel;
        private TextMeshProUGUI _valueLabel;
        private Image _accentLine;
        private bool _built;

        public static void Ensure()
        {
            if (_instance != null) return;
            GameObject go = new GameObject("PeakCSR_BehaviorToast");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<BehaviorPenaltyToast>();
        }

        public static void Enqueue(BehaviorPenaltyResult result, float startDelaySeconds = DefaultStartDelaySeconds)
        {
            if (result == null) return;
            Ensure();
            if (_instance == null) return;
            _instance.EnqueueInternal(result, startDelaySeconds);
        }

        // 开发者面板预览: kind 0=警告 1=冷却 2=标记后警告(6h) 3=标记后冷却(24h) 4=恶意拔线冷却(3d)
        public static void ShowPreview(int kind)
        {
            Ensure();
            if (_instance == null) return;
            BehaviorPenaltyResult r;
            switch (kind)
            {
                case 1:
                    r = new BehaviorPenaltyResult
                    {
                        Cooldown = true,
                        Marked = true,
                        Kind = BehaviorEventKind.EarlyForfeit,
                        CooldownMinutes = BehaviorRules.FirstCooldownMinutes,
                        TitleKey = "behavior.toast.title.cooldown",
                        ReasonKey = "behavior.reason.early_forfeit",
                        ValueKey = "behavior.toast.value.cooldown",
                        ValueMinutes = BehaviorRules.FirstCooldownMinutes
                    };
                    break;
                case 2:
                    r = new BehaviorPenaltyResult
                    {
                        Warning = true,
                        Marked = true,
                        Kind = BehaviorEventKind.EarlyVoteReroll,
                        NextCooldownMinutes = BehaviorRules.StageCooldownMinutes(0),
                        TitleKey = "behavior.toast.title.warn",
                        ReasonKey = "behavior.reason.early_vote_reroll",
                        ValueKey = "behavior.toast.value.warn_next",
                        ValueMinutes = BehaviorRules.StageCooldownMinutes(0)
                    };
                    break;
                case 3:
                    r = new BehaviorPenaltyResult
                    {
                        Cooldown = true,
                        Marked = true,
                        Kind = BehaviorEventKind.EarlyLeft,
                        CooldownMinutes = BehaviorRules.StageCooldownMinutes(1),
                        TitleKey = "behavior.toast.title.cooldown",
                        ReasonKey = "behavior.reason.early_left",
                        ValueKey = "behavior.toast.value.cooldown",
                        ValueMinutes = BehaviorRules.StageCooldownMinutes(1)
                    };
                    break;
                case 4:
                    r = new BehaviorPenaltyResult
                    {
                        Cooldown = true,
                        Marked = true,
                        Kind = BehaviorEventKind.MaliciousPull,
                        CooldownMinutes = BehaviorRules.StageCooldownMinutes(2),
                        TitleKey = "behavior.toast.title.cooldown",
                        ReasonKey = "behavior.reason.malicious_pull",
                        ValueKey = "behavior.toast.value.cooldown",
                        ValueMinutes = BehaviorRules.StageCooldownMinutes(2)
                    };
                    break;
                default:
                    r = new BehaviorPenaltyResult
                    {
                        Warning = true,
                        Kind = BehaviorEventKind.EarlyDisconnect,
                        NextCooldownMinutes = BehaviorRules.FirstCooldownMinutes,
                        TitleKey = "behavior.toast.title.warn",
                        ReasonKey = "behavior.reason.early_disconnect",
                        ValueKey = "behavior.toast.value.warn_next",
                        ValueMinutes = BehaviorRules.FirstCooldownMinutes
                    };
                    break;
            }
            _instance.EnqueueInternal(r, 0f);
        }

        private void Awake() { _instance = this; }

        private void OnDestroy()
        {
            if (ReferenceEquals(_instance, this)) _instance = null;
            if (_canvas != null) { Destroy(_canvas.gameObject); _canvas = null; }
        }

        private void EnqueueInternal(BehaviorPenaltyResult item, float delay)
        {
            _queue.Enqueue(item);
            if (_phase == Phase.Idle && _queue.Count == 1)
            {
                _startDelay = Mathf.Max(0f, delay);
                _waited = 0f;
                Advance();
            }
        }

        private void Advance()
        {
            if (_queue.Count == 0)
            {
                _phase = Phase.Idle;
                if (_card != null) _card.gameObject.SetActive(false);
                return;
            }
            EnsureHost();
            if (_canvas == null) { _phase = Phase.Idle; return; }
            if (_card == null || _card.parent != _canvas.transform) ResetRefs();

            BehaviorPenaltyResult next = _queue.Dequeue();
            if (!_built && !Build())
            {
                _queue = RequoteFront(_queue, next);
                _phase = Phase.Idle;
                _nextBuildTryAt = Time.unscaledTime + BuildRetryInterval;
                return;
            }
            _current = next;
            _sfxPlayed = false;
            _card.gameObject.SetActive(true);
            _card.SetAsLastSibling();
            ApplyStyle(_current);
            ApplyText(_current);
            ApplyY(HiddenY);
            SetAlpha(0f);
            _phase = Phase.Waiting;
            _phaseStartedAt = Time.unscaledTime;
            _waited = 0f;
        }

        private void StartCurrent()
        {
            _startDelay = 0f;
            if (_card == null)
            {
                _phase = Phase.Idle;
                _nextBuildTryAt = Time.unscaledTime + BuildRetryInterval;
                return;
            }
            if (_canvas != null)
            {
                _canvas.gameObject.SetActive(false);
                _canvas.gameObject.SetActive(true);
                _canvas.sortingOrder = CanvasOrder;
            }
            _card.SetAsLastSibling();
            ApplyY(HiddenY);
            SetAlpha(0f);
            _phase = Phase.SlideIn;
            _phaseStartedAt = Time.unscaledTime;
            if (!_sfxPlayed)
            {
                _sfxPlayed = true;
                // 使用投票提示音, 不用 PB 突破音效
                PcsrSfx.Play(PcsrSfxId.VoteStart);
            }
        }

        private static Queue<BehaviorPenaltyResult> RequoteFront(Queue<BehaviorPenaltyResult> src, BehaviorPenaltyResult head)
        {
            List<BehaviorPenaltyResult> rest = new List<BehaviorPenaltyResult>(src.Count);
            while (src.Count > 0) rest.Add(src.Dequeue());
            Queue<BehaviorPenaltyResult> rebuilt = new Queue<BehaviorPenaltyResult>(rest.Count + 1);
            rebuilt.Enqueue(head);
            for (int i = 0; i < rest.Count; i++) rebuilt.Enqueue(rest[i]);
            return rebuilt;
        }

        private void Update()
        {
            if (_phase == Phase.Idle)
            {
                if (_queue.Count > 0 && Time.unscaledTime >= _nextBuildTryAt) Advance();
                return;
            }
            if (_phase == Phase.Waiting)
            {
                _waited += Mathf.Min(Time.unscaledDeltaTime, MaxWaitedStep);
                if (_waited >= _startDelay) StartCurrent();
                return;
            }
            if (Time.unscaledTime >= _nextOrderCheckAt)
            {
                _nextOrderCheckAt = Time.unscaledTime + OrderCheckInterval;
                ReassertOnTopIfShadowed();
            }
            float t = Time.unscaledTime - _phaseStartedAt;
            switch (_phase)
            {
                case Phase.SlideIn:
                    {
                        float k = Mathf.Clamp01(t / SlideInSeconds);
                        float e = EaseOutCubic(k);
                        ApplyY(Mathf.Lerp(HiddenY, TopInset, e));
                        SetAlpha(Mathf.Clamp01(k * 1.6f));
                        if (k >= 1f) EnterPhase(Phase.Hold);
                        break;
                    }
                case Phase.Hold:
                    {
                        ApplyY(TopInset);
                        SetAlpha(1f);
                        if (t >= HoldSeconds) EnterPhase(Phase.SlideOut);
                        break;
                    }
                case Phase.SlideOut:
                    {
                        float k = Mathf.Clamp01(t / SlideOutSeconds);
                        ApplyY(Mathf.Lerp(TopInset, -HiddenY, EaseInCubic(k)));
                        SetAlpha(1f - k);
                        if (k >= 1f) { _phase = Phase.Idle; Advance(); }
                        break;
                    }
            }
        }

        private void EnterPhase(Phase next) { _phase = next; _phaseStartedAt = Time.unscaledTime; }
        private static float EaseOutCubic(float t) { float inv = 1f - t; return 1f - inv * inv * inv; }
        private static float EaseInCubic(float t) { return t * t * t; }

        private void ApplyY(float inset)
        {
            if (_card == null) return;
            _card.anchoredPosition = new Vector2(0f, -inset);
        }

        private void SetAlpha(float a) { if (_group != null) _group.alpha = a; }

        private void ReassertOnTopIfShadowed()
        {
            if (_canvas == null || !_canvas.isActiveAndEnabled) return;
            bool shadowed = false;
            try
            {
                Canvas[] all = UnityEngine.Object.FindObjectsByType<Canvas>(FindObjectsSortMode.None);
                for (int i = 0; i < all.Length; i++)
                {
                    Canvas c = all[i];
                    if (c == null || c == _canvas) continue;
                    if (!c.isActiveAndEnabled) continue;
                    if (c.renderMode != RenderMode.ScreenSpaceOverlay) continue;
                    if (c.sortingOrder >= CanvasOrder) { shadowed = true; break; }
                }
            }
            catch { return; }
            if (!shadowed) return;
            _canvas.sortingOrder = CanvasOrder;
            _canvas.gameObject.SetActive(false);
            _canvas.gameObject.SetActive(true);
            if (_card != null) _card.SetAsLastSibling();
        }

        private void EnsureHost()
        {
            if (_canvas == null)
            {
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
                ResetRefs();
            }
            else if (!_canvas.gameObject.activeSelf)
            {
                _canvas.gameObject.SetActive(true);
            }
        }

        private void ResetRefs()
        {
            _built = false;
            _card = null;
            _group = null;
            _titleLabel = null;
            _nameLabel = null;
            _valueLabel = null;
            _edge = null;
            _badgeRing = null;
            _badge = null;
            _glyph = null;
            _glyphBar = null;
            _glyphDot = null;
            _accentLine = null;
        }

        private bool Build()
        {
            EnsureHost();
            if (_canvas == null) return false;
            ResolveLayout();
            GameObject rootGo = new GameObject(RootName, typeof(RectTransform));
            rootGo.transform.SetParent(_canvas.transform, false);
            _card = (RectTransform)rootGo.transform;
            _card.anchorMin = new Vector2(0.5f, 1f);
            _card.anchorMax = new Vector2(0.5f, 1f);
            _card.pivot = new Vector2(0.5f, 1f);
            _card.sizeDelta = new Vector2(_cardWidth, CardHeight);
            _card.anchoredPosition = new Vector2(0f, -HiddenY);

            _group = rootGo.AddComponent<CanvasGroup>();
            _group.alpha = 0f;
            _group.blocksRaycasts = false;
            _group.interactable = false;

            _edge = PeakWindowStyle.CreateSurface(_card, "Edge", WarnEdge, EdgeRadius);
            NativeUiFactory.Place((RectTransform)_edge.transform, 0f, 0f, _cardWidth, CardHeight);
            RectTransform fillRt = (RectTransform)_edge.transform;

            Image fill = PeakWindowStyle.CreateSurface(fillRt, "Fill", FillColor, FillRadius);
            NativeUiFactory.Place((RectTransform)fill.transform, 2f, 2f, _cardWidth - 4f, CardHeight - 4f);

            Image sheen = PeakWindowStyle.CreateSurface((RectTransform)fill.transform, "Sheen", SheenColor, FillRadius - 2);
            NativeUiFactory.Place((RectTransform)sheen.transform, 2f, 2f, _cardWidth - 8f, 34f);

            _badgeRing = PeakWindowStyle.CreateSurface((RectTransform)fill.transform, "BadgeRing", WarnBadgeRing, BadgeRadius + 2);
            NativeUiFactory.Place((RectTransform)_badgeRing.transform, BadgeX - 4f, (CardHeight - BadgeSize - 4f) / 2f - 2f, BadgeSize + 4f, BadgeSize + 4f);

            _badge = PeakWindowStyle.CreateSurface((RectTransform)_badgeRing.transform, "Badge", WarnBadgeFill, BadgeRadius);
            NativeUiFactory.Place((RectTransform)_badge.transform, 2f, 2f, BadgeSize, BadgeSize);

            // 感叹号: 上宽下细圆润锥形竖条 (专用抗锯齿贴图) + 正圆点, 精确居中不受字体基线影响
            if (_glyph != null) { UnityEngine.Object.Destroy(_glyph.gameObject); _glyph = null; }
            const float barW = 17f;
            const float barH = 40f;
            const float dotSize = 11.5f;
            const float barDotGap = 7f;
            float totalGlyphH = barH + barDotGap + dotSize;
            float topOffset = (BadgeSize - totalGlyphH) * 0.5f - 1.5f;

            GameObject barGo = new GameObject("GlyphBar", typeof(RectTransform), typeof(Image));
            barGo.transform.SetParent(_badge.transform, false);
            _glyphBar = barGo.GetComponent<Image>();
            _glyphBar.sprite = GetTaperedBarSprite();
            _glyphBar.type = Image.Type.Simple;
            _glyphBar.color = WarnGlyph;
            _glyphBar.raycastTarget = false;
            NativeUiFactory.Place((RectTransform)barGo.transform,
                (BadgeSize - barW) * 0.5f, topOffset, barW, barH);

            GameObject dotGo = new GameObject("GlyphDot", typeof(RectTransform), typeof(Image));
            dotGo.transform.SetParent(_badge.transform, false);
            _glyphDot = dotGo.GetComponent<Image>();
            _glyphDot.sprite = GetCircleSprite();
            _glyphDot.type = Image.Type.Simple;
            _glyphDot.color = WarnGlyph;
            _glyphDot.raycastTarget = false;
            NativeUiFactory.Place((RectTransform)dotGo.transform,
                (BadgeSize - dotSize) * 0.5f, topOffset + barH + barDotGap, dotSize, dotSize);

            bool en = CsrLoc.Current != CsrLanguage.ZhCn;
            float textLeft = TextLeft - 2f;
            float textRight = _cardWidth - 28f;
            float textW = textRight - textLeft;
            float titleSize = en ? TitleSizeEn : TitleSize;
            float valueSize = en ? ValueSizeEn : ValueSize;

            // 第一行: 左侧标题 + 右侧冷却后果 (各占固定份额且互不越界, 杜绝重叠)
            float valueW = textW * 0.46f;
            float valueX = textRight - valueW;
            float titleW = valueX - textLeft - 20f;

            _titleLabel = UiKit.CreateText((RectTransform)fill.transform, "Title", "", titleSize, TitleColor, textLeft, 18f, titleW, 40f);
            _titleLabel.alignment = TextAlignmentOptions.Left;
            _titleLabel.fontStyle = FontStyles.Bold;
            _titleLabel.richText = false;
            _titleLabel.overflowMode = TextOverflowModes.Overflow;
            _titleLabel.textWrappingMode = TextWrappingModes.NoWrap;
            _titleLabel.margin = Vector4.zero;

            _valueLabel = UiKit.CreateText((RectTransform)fill.transform, "Value", "", valueSize, ValueColor, valueX, 20f, valueW, 38f);
            _valueLabel.alignment = TextAlignmentOptions.Right;
            _valueLabel.fontStyle = FontStyles.Normal;
            _valueLabel.richText = false;
            _valueLabel.overflowMode = TextOverflowModes.Overflow;
            _valueLabel.textWrappingMode = TextWrappingModes.NoWrap;
            _valueLabel.margin = Vector4.zero;

            // 第二行: 触发原因独占整行全宽
            _nameLabel = UiKit.CreateText((RectTransform)fill.transform, "Name", "", NameSize, NameColor, textLeft, 66f, textW, 36f);
            _nameLabel.alignment = TextAlignmentOptions.Left;
            _nameLabel.fontStyle = FontStyles.Normal;
            _nameLabel.richText = false;
            _nameLabel.overflowMode = TextOverflowModes.Overflow;
            _nameLabel.textWrappingMode = TextWrappingModes.NoWrap;
            _nameLabel.margin = Vector4.zero;

            Image underline = PeakWindowStyle.CreateSurface((RectTransform)fill.transform, "Underline", UnderlineColor, 0);
            NativeUiFactory.Place((RectTransform)underline.transform, textLeft, CardHeight - 20f, textW, 2f);
            _accentLine = PeakWindowStyle.CreateSurface((RectTransform)fill.transform, "AccentLine", AccentLineColor, 0);
            NativeUiFactory.Place((RectTransform)_accentLine.transform, textLeft, CardHeight - 20f, 84f, 2f);

            rootGo.SetActive(false);
            _built = true;
            return true;
        }

        private static Sprite _taperedBarSprite;
        private static Sprite _circleSprite;

        // 生成上宽下细的圆润感叹号竖条贴图 (顶部半圆 r1, 底部半圆 r2)
        private static Sprite GetTaperedBarSprite()
        {
            if (_taperedBarSprite != null) return _taperedBarSprite;
            const int W = 40;
            const int H = 100;
            float topR = W * 0.5f - 1f;
            float botR = W * 0.31f;
            Texture2D tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            float topCenterY = H - 1f - topR;
            float botCenterY = botR;

            // 中心线段 y 范围 [botCenterY, topCenterY], 半径沿线性渐变:
            // 像素到该中心线段的距离减去插值半径, 两端自动形成正圆头, 侧边平滑收细
            float segLen = Mathf.Max(1f, topCenterY - botCenterY);
            for (int y = 0; y < H; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    float px = x + 0.5f - W * 0.5f;
                    float py = y + 0.5f;
                    float clampedY = Mathf.Clamp(py, botCenterY, topCenterY);
                    float t = (clampedY - botCenterY) / segLen;
                    float r = Mathf.Lerp(botR, topR, t);
                    float dy = py - clampedY;
                    float dist = Mathf.Sqrt(px * px + dy * dy);
                    float alpha = Mathf.Clamp01(r - dist + 0.5f);
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }
            tex.Apply();
            _taperedBarSprite = Sprite.Create(tex, new Rect(0f, 0f, W, H), new Vector2(0.5f, 0.5f), 100f);
            return _taperedBarSprite;
        }

        private static Sprite GetCircleSprite()
        {
            if (_circleSprite != null) return _circleSprite;
            const int S = 32;
            Texture2D tex = new Texture2D(S, S, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            float r = S * 0.5f - 0.5f;
            float cx = S * 0.5f - 0.5f;
            float cy = S * 0.5f - 0.5f;
            for (int y = 0; y < S; y++)
            {
                for (int x = 0; x < S; x++)
                {
                    float dx = x - cx;
                    float dy = y - cy;
                    float alpha = Mathf.Clamp01(r - Mathf.Sqrt(dx * dx + dy * dy) + 0.5f);
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }
            tex.Apply();
            _circleSprite = Sprite.Create(tex, new Rect(0f, 0f, S, S), new Vector2(0.5f, 0.5f), 100f);
            return _circleSprite;
        }

        private void ApplyStyle(BehaviorPenaltyResult r)
        {
            bool cool = r != null && r.Cooldown;
            Color edge = cool ? CoolEdge : WarnEdge;
            Color ring = cool ? CoolBadgeRing : WarnBadgeRing;
            Color fill = cool ? CoolBadgeFill : WarnBadgeFill;
            Color glyph = cool ? CoolGlyph : WarnGlyph;
            if (_edge != null) _edge.color = edge;
            if (_badgeRing != null) _badgeRing.color = ring;
            if (_badge != null) _badge.color = fill;
            if (_glyph != null) _glyph.color = glyph;
            if (_glyphBar != null) _glyphBar.color = glyph;
            if (_glyphDot != null) _glyphDot.color = glyph;
        }

        private void ApplyText(BehaviorPenaltyResult r)
        {
            // 语言切换后卡片宽度需同步更新, 防止窄卡片配长英文文案
            float prevWidth = _cardWidth;
            ResolveLayout();
            if (Mathf.Abs(prevWidth - _cardWidth) > 0.5f && _card != null)
            {
                _card.sizeDelta = new Vector2(_cardWidth, CardHeight);
            }
            if (_titleLabel != null) _titleLabel.text = CsrLoc.T(r.TitleKey);
            if (_nameLabel != null) _nameLabel.text = CsrLoc.T(r.ReasonKey);
            if (_valueLabel != null)
            {
                _valueLabel.text = CsrLoc.T(r.ValueKey, BehaviorRules.FormatMinutes(r.ValueMinutes));
            }
        }
    }
}
