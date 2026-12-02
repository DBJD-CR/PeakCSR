using System.Collections.Generic;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCSR
{
    // PB 突破 toast: 独立置顶画布, 顶部滑入, 停留后滑出, 逐条排队播放
    //
    // 时间全部用 Time.unscaledTime 驱动; 画布与宿主都 DontDestroyOnLoad,
    // 玩家在战报上点"返回主菜单"(切场景)之后仍能把剩余条目放完
    public sealed class PbBreakToast : MonoBehaviour
    {
        private const string RootName = "PcsrPbToastRoot";
        private const string CanvasName = "PeakCSR_PbToastCanvas";
        // Canvas.sortingOrder 的上限; 与战报画布撞值时靠重新注册抢绘制顺序
        private const int CanvasOrder = 32767;

        // 战报弹出后静置这么久再开播, 避开 ELO 滚动与进度条补间
        public const float DefaultStartDelaySeconds = 3f;

        // 布局: 宽度与左列按语言分档, 英文完整文案在 800 下放不开
        private const float CardWidth = 800f;
        private const float CardWidthEn = 950f;
        private const float CardHeight = 148f;
        private const float TopInset = 10f;
        // 滑出时藏到屏幕外需要超过卡片高度, 多留 40 保证连外圈光晕都看不见
        private const float HiddenY = CardHeight + 40f;

        // 徽章尺寸与左边距
        private const float BadgeSize = 92f;
        private const float BadgeX = 24f;
        private const float TextLeft = 148f;

        // 节奏
        private const float SlideInSeconds = 0.30f;
        private const float HoldSeconds = 4.8f;
        private const float SlideOutSeconds = 0.22f;
        // 画布不可用时的重试节流, 避免每帧重建队列
        private const float BuildRetryInterval = 0.25f;
        // 滑入时从 0.94 弹回 1.0, 让卡片"落定"
        private const float PopScale = 0.94f;

        // 圆角: 外光晕 > 金边 > 内底, 一层比一层收
        private const int GlowRadius = 26;
        private const int EdgeRadius = 20;
        private const int FillRadius = 18;

        // 描边金 / 底色 / 徽章底: 一层比一层浅, 形成有厚度的金边
        private static readonly Color GlowColor = new Color(0.95f, 0.75f, 0.35f, 0.10f);
        private static readonly Color EdgeColor = new Color(0.85f, 0.68f, 0.30f, 0.95f);
        private static readonly Color FillColor = new Color(0.043f, 0.036f, 0.024f, 0.96f);
        private static readonly Color SheenColor = new Color(1f, 0.92f, 0.72f, 0.045f);
        private static readonly Color BadgeRing = new Color(0.85f, 0.68f, 0.30f, 0.45f);
        private static readonly Color BadgeFill = new Color(0.85f, 0.68f, 0.30f, 0.13f);
        private static readonly Color BadgeGlyph = new Color(1f, 0.85f, 0.42f);
        private static readonly Color TitleColor = new Color(1f, 0.85f, 0.42f);
        private static readonly Color TimeColor = new Color(0.97f, 0.97f, 0.98f);
        private static readonly Color GainColor = new Color(0.38f, 0.92f, 0.48f);
        private static readonly Color SpineColor = new Color(0.85f, 0.68f, 0.30f, 0.55f);
        private static readonly Color UnderlineColor = new Color(0.85f, 0.68f, 0.30f, 0.26f);

        // 右列起始占文本区宽度的比例 (时间从这里起排)
        private const float TimeColumnRatio = 0.30f;
        private const float TimeColumnRatioEn = 0.435f;
        // 增益列在"时间控件内"的百分比, 跨小时的时间串最长, 取这里才不贴边
        private const string ColValueGain = "<pos=45%>";
        private const string ColValueGainEn = "<pos=42.5%>";

        // 左列两行字号; 右侧时间与增益同高, 用较大的字号撑视觉重心
        private const float TitleSize = 36f;
        private const float NameSize = 28f;
        private const float ValueSize = 34f;
        // 左列可用宽度: 中文到 30% 列位之前, 英文要装下完整群系名
        private const float LeftColumnWidth = 190f;
        private const float LeftColumnWidthEn = 340f;

        // 语言相关布局的当前取值, Build 时按 CsrLoc.Current 定一次
        private float _cardWidth = CardWidth;
        private float _leftColumnWidth = LeftColumnWidth;
        private float _timeColumnRatio = TimeColumnRatio;
        private string _colValueGain = ColValueGain;

        private void ResolveLayout()
        {
            bool en = CsrLoc.Current != CsrLanguage.ZhCn;
            _cardWidth = en ? CardWidthEn : CardWidth;
            _leftColumnWidth = en ? LeftColumnWidthEn : LeftColumnWidth;
            _timeColumnRatio = en ? TimeColumnRatioEn : TimeColumnRatio;
            _colValueGain = en ? ColValueGainEn : ColValueGain;
        }

        private static PbBreakToast _instance;

        private enum Phase { Idle, Waiting, SlideIn, Hold, SlideOut }

        // 待播队列; Build 失败时要回插队首, 因此不能是 readonly
        private Queue<PbBreakage> _queue = new Queue<PbBreakage>();

        private Phase _phase = Phase.Idle;
        private float _phaseStartedAt;
        private PbBreakage _current;
        private float _nextBuildTryAt;
        // 等待阶段要凑够的"观感时间": 用逐帧累加
        private float _startDelay;
        private float _waited;
        // 单帧计入等待的上限: 长卡顿不该替玩家把延迟"过完"
        private const float MaxWaitedStep = 0.1f;
        // 播放期间的重申/冲突检测间隔
        private const float OrderCheckInterval = 0.5f;
        private float _nextOrderCheckAt;
        // 当前这条的音效是否已经播过, 重建后续播时不能再响一次
        private bool _sfxPlayed;

        private Canvas _canvas;
        private RectTransform _card;
        private CanvasGroup _group;
        private TextMeshProUGUI _titleLabel;
        private TextMeshProUGUI _nameLabel;
        private TextMeshProUGUI _valueLabel;
        private bool _built;

        public static void Ensure()
        {
            if (_instance != null) return;
            GameObject go = new GameObject("PeakCSR_PbToast");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<PbBreakToast>();
        }

        // 对外入口: 一次性投入本局所有突破项 (首次记录已在领域层被过滤掉)
        // startDelaySeconds: 从投入时刻算起, 多久之后才开始播第一条
        public static void EnqueueAll(List<PbBreakage> items, float startDelaySeconds = DefaultStartDelaySeconds)
        {
            if (items == null || items.Count == 0) return;
            Ensure();
            if (_instance == null) return;
            _instance.Enqueue(items, startDelaySeconds);
        }

        private void Awake()
        {
            _instance = this;
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(_instance, this)) _instance = null;
            // 画布是我们自己的, 宿主销毁时一并带走, 避免重载后留残影
            if (_canvas != null)
            {
                Destroy(_canvas.gameObject);
                _canvas = null;
            }
        }

        private void Enqueue(List<PbBreakage> items, float startDelaySeconds)
        {
            List<PbBreakage> sorted = new List<PbBreakage>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].IsImprovement) sorted.Add(items[i]);
            }
            if (sorted.Count == 0) return;
            sorted.Sort(CompareBreakage);

            for (int i = 0; i < sorted.Count; i++) _queue.Enqueue(sorted[i]);

            // 只有队列本来是空的才吃延迟: 追击的条目直接接在后面, 不打乱优先级
            if (_phase == Phase.Idle && _queue.Count == sorted.Count)
            {
                _startDelay = Mathf.Max(0f, startDelaySeconds);
                _waited = 0f;
                Advance();
            }
        }

        // 整局 PB 优先, 其次按提升量降序
        private static int CompareBreakage(PbBreakage a, PbBreakage b)
        {
            bool aRun = a.Key.Category == PbCategory.AllPeak;
            bool bRun = b.Key.Category == PbCategory.AllPeak;
            if (aRun != bRun) return aRun ? -1 : 1;
            return b.GainMs.CompareTo(a.GainMs);
        }

        private void Advance()
        {
            if (_queue.Count == 0)
            {
                _phase = Phase.Idle;
                if (_card != null) _card.gameObject.SetActive(false);
                return;
            }

            // 画布/卡片可能被场景切换或别处的逻辑销毁过, 每次开播前自保
            EnsureHost();
            if (_canvas == null)
            {
                _phase = Phase.Idle;
                return;
            }
            if (_card == null || _card.parent != _canvas.transform) ResetRefs();

            PbBreakage next = _queue.Dequeue();
            if (!_built && !Build())
            {
                // 构建失败不能吞掉这条记录: 回插队首, 节流后再试
                _queue = RequoteFront(_queue, next);
                _phase = Phase.Idle;
                _nextBuildTryAt = Time.unscaledTime + BuildRetryInterval;
                return;
            }

            _current = next;
            _sfxPlayed = false;

            _card.gameObject.SetActive(true);
            _card.SetAsLastSibling();
            ApplyText(_current);
            ApplyY(HiddenY);
            SetAlpha(0f);
            ApplyScale(PopScale);

            // 先挂在等待阶段, 到点才真正滑入 (音效跟着滑入走)
            _phase = Phase.Waiting;
            _phaseStartedAt = Time.unscaledTime;
            _waited = 0f;
        }

        // 到点开播: 重新注册画布, 再走滑入
        private void StartCurrent()
        {
            // 延迟是本批第一条的待遇: 消费掉之后再进来的条目立刻接播
            _startDelay = 0f;

            if (_card == null)
            {
                // 卡片被销毁: 退回 Idle 让 Update 的自愈路径重建, 避免原地空转
                _phase = Phase.Idle;
                _nextBuildTryAt = Time.unscaledTime + BuildRetryInterval;
                return;
            }

            // ScreenSpaceOverlay 在 sortingOrder 相同时按注册先后绘制,
            // 关再开等于把画布重新排到最末, 保证这一条盖在战报之上
            if (_canvas != null)
            {
                _canvas.gameObject.SetActive(false);
                _canvas.gameObject.SetActive(true);
                _canvas.sortingOrder = CanvasOrder;
            }
            _card.SetAsLastSibling();

            ApplyY(HiddenY);
            SetAlpha(0f);
            ApplyScale(PopScale);

            _phase = Phase.SlideIn;
            _phaseStartedAt = Time.unscaledTime;

            // 滑入瞬间配音效, 与视觉起点同步
            if (!_sfxPlayed)
            {
                _sfxPlayed = true;
                PcsrSfx.Play(PcsrSfxId.PbBreak);
            }
        }

        // 队首回插: Queue 没有 push-front, 重建一次
        private static Queue<PbBreakage> RequoteFront(Queue<PbBreakage> src, PbBreakage head)
        {
            List<PbBreakage> rest = new List<PbBreakage>(src.Count);
            while (src.Count > 0) rest.Add(src.Dequeue());
            Queue<PbBreakage> rebuilt = new Queue<PbBreakage>(rest.Count + 1);
            rebuilt.Enqueue(head);
            for (int i = 0; i < rest.Count; i++) rebuilt.Enqueue(rest[i]);
            return rebuilt;
        }

        private void Update()
        {
            if (_phase == Phase.Idle)
            {
                // 自愈: 队列还有内容却停在 Idle, 多半是画布未就绪导致 Advance 失败
                if (_queue.Count > 0 && Time.unscaledTime >= _nextBuildTryAt) Advance();
                return;
            }

            if (_phase == Phase.Waiting)
            {
                // 逐帧累加并钳制单帧步长: 掉帧时延迟不会被"跳过"
                _waited += Mathf.Min(Time.unscaledDeltaTime, MaxWaitedStep);
                if (_waited >= _startDelay) StartCurrent();
                return;
            }

            // 别的面板可能在我们播放期间抬高自己 (EnsureTopMost), 撞到同序就重新注册
            // 只在真正显形后检查: 等待阶段的重新注册由 StartCurrent 负责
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
                        // 淡入比位移收得早一点, 避免"半透明卡片悬在半空"
                        SetAlpha(Mathf.Clamp01(k * 1.6f));
                        ApplyScale(Mathf.Lerp(PopScale, 1f, e));
                        if (k >= 1f) EnterPhase(Phase.Hold);
                        break;
                    }
                case Phase.Hold:
                    {
                        ApplyY(TopInset);
                        SetAlpha(1f);
                        ApplyScale(1f);
                        if (t >= HoldSeconds) EnterPhase(Phase.SlideOut);
                        break;
                    }
                case Phase.SlideOut:
                    {
                        float k = Mathf.Clamp01(t / SlideOutSeconds);
                        // ApplyY 内部取 -inset, 传负值才是向上越过屏幕顶边淡出
                        ApplyY(Mathf.Lerp(TopInset, -HiddenY, EaseInCubic(k)));
                        SetAlpha(1f - k);
                        if (k >= 1f)
                        {
                            // 上一条完全缩回并淡出之后, 再弹下一条
                            _phase = Phase.Idle;
                            Advance();
                        }
                        break;
                    }
            }
        }

        private void EnterPhase(Phase next)
        {
            _phase = next;
            _phaseStartedAt = Time.unscaledTime;
        }

        private static float EaseOutCubic(float t)
        {
            float inv = 1f - t;
            return 1f - inv * inv * inv;
        }

        private static float EaseInCubic(float t)
        {
            return t * t * t;
        }

        private void ApplyY(float inset)
        {
            if (_card == null) return;
            _card.anchoredPosition = new Vector2(0f, -inset);
        }

        private void ApplyScale(float s)
        {
            if (_card == null) return;
            _card.localScale = new Vector3(s, s, 1f);
        }

        private void SetAlpha(float a)
        {
            if (_group != null) _group.alpha = a;
        }

        // 有别的 overlay 画布排到我们同序或更高时, 关再开把自己重新排到最后
        // (仅在播放期间低频调用, 不做逐帧开关, 避免闪烁和额外开销)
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
            catch
            {
                return;
            }

            if (!shadowed) return;

            _canvas.sortingOrder = CanvasOrder;
            _canvas.gameObject.SetActive(false);
            _canvas.gameObject.SetActive(true);
            if (_card != null) _card.SetAsLastSibling();
        }

        // ===== 宿主画布 =====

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
                // 纯展示层, 不挂 GraphicRaycaster: 永远不会挡住底下的按钮
                ResetRefs();
            }
            else if (!_canvas.gameObject.activeSelf)
            {
                _canvas.gameObject.SetActive(true);
            }
        }

        // ===== 构建 =====

        private void ResetRefs()
        {
            _built = false;
            _card = null;
            _group = null;
            _titleLabel = null;
            _nameLabel = null;
            _valueLabel = null;
        }

        private bool Build()
        {
            EnsureHost();
            if (_canvas == null) return false;

            // 语言决定卡片宽度与列位
            ResolveLayout();

            GameObject rootGo = new GameObject(RootName, typeof(RectTransform));
            rootGo.transform.SetParent(_canvas.transform, false);
            _card = (RectTransform)rootGo.transform;

            // 贴顶居中: 锚点与 pivot 都在顶部中点
            _card.anchorMin = new Vector2(0.5f, 1f);
            _card.anchorMax = new Vector2(0.5f, 1f);
            _card.pivot = new Vector2(0.5f, 1f);
            _card.sizeDelta = new Vector2(_cardWidth, CardHeight);
            _card.anchoredPosition = new Vector2(0f, -HiddenY);

            // 淡入淡出走 CanvasGroup, 比逐个改颜色省事且不影响子元素色值
            _group = rootGo.AddComponent<CanvasGroup>();
            _group.alpha = 0f;
            // 不拦射线: toast 只是展示, 不能挡住底下的战报按钮
            _group.blocksRaycasts = false;
            _group.interactable = false;

            float w = _cardWidth;
            float h = CardHeight;

            // 外圈光晕: 让卡片在深色战报上"浮起来"
            Image glow = PeakWindowStyle.CreateSurface(_card, "Glow", GlowColor, GlowRadius);
            NativeUiFactory.Place((RectTransform)glow.transform, -5f, -5f, w + 10f, h + 10f);

            // 金色描边 + 内底
            Image edge = PeakWindowStyle.CreateSurface(_card, "Edge", EdgeColor, EdgeRadius);
            NativeUiFactory.Place((RectTransform)edge.transform, 0f, 0f, w, h);
            RectTransform edgeRt = (RectTransform)edge.transform;

            Image fill = PeakWindowStyle.CreateSurface(edgeRt, "Fill", FillColor, FillRadius);
            NativeUiFactory.Place((RectTransform)fill.transform, 2f, 2f, w - 4f, h - 4f);
            RectTransform inner = (RectTransform)fill.transform;

            // 顶部极淡高光: 纯色底不至于"死平"
            Image sheen = PeakWindowStyle.CreateSurface(inner, "Sheen", SheenColor, FillRadius - 2);
            NativeUiFactory.Place((RectTransform)sheen.transform, 2f, 2f, w - 8f, 44f);

            // 左侧竖向金条: 视觉锚点, 让卡片像一页"纪录"
            Image spine = PeakWindowStyle.CreateSurface(inner, "Spine", SpineColor, 0);
            NativeUiFactory.Place((RectTransform)spine.transform, 11f, 22f, 4f, h - 48f);

            // 徽章: 金环 + 内底 + 星标, 充当"纪录"的视觉锚点
            Image badgeRing = PeakWindowStyle.CreateSurface(inner, "BadgeRing", BadgeRing, 20);
            NativeUiFactory.Place((RectTransform)badgeRing.transform,
                BadgeX, (h - BadgeSize) / 2f - 2f, BadgeSize, BadgeSize);

            Image badge = PeakWindowStyle.CreateSurface((RectTransform)badgeRing.transform, "Badge", BadgeFill, 17);
            NativeUiFactory.Place((RectTransform)badge.transform, 2f, 2f, BadgeSize - 4f, BadgeSize - 4f);
            RectTransform badgeRt = (RectTransform)badge.transform;

            TextMeshProUGUI star = UiKit.CreateText(
                badgeRt, "Star", "★", 54f, BadgeGlyph, 0f, 0f, BadgeSize - 4f, BadgeSize - 4f);
            star.alignment = TextAlignmentOptions.Center;
            star.fontStyle = FontStyles.Bold;
            star.margin = Vector4.zero;

            // 左列第一行: 标题 (纯文字, 唯一保留加粗的地方)
            float textW = w - TextLeft - 20f;
            _titleLabel = UiKit.CreateText(
                inner, "Title", "", TitleSize, TitleColor,
                TextLeft - 2f, 18f, _leftColumnWidth, 46f);
            _titleLabel.alignment = TextAlignmentOptions.Left;
            _titleLabel.fontStyle = FontStyles.Normal;
            _titleLabel.overflowMode = TextOverflowModes.Ellipsis;
            _titleLabel.textWrappingMode = TextWrappingModes.NoWrap;
            _titleLabel.characterSpacing = 3f;
            _titleLabel.margin = Vector4.zero;

            // 左列第二行: 名称
            _nameLabel = UiKit.CreateText(
                inner, "Name", "", NameSize, TimeColor,
                TextLeft - 2f, 68f, _leftColumnWidth, 38f);
            _nameLabel.alignment = TextAlignmentOptions.Left;
            _nameLabel.fontStyle = FontStyles.Normal;
            _nameLabel.overflowMode = TextOverflowModes.Ellipsis;
            _nameLabel.textWrappingMode = TextWrappingModes.NoWrap;
            _nameLabel.margin = Vector4.zero;

            // 右侧: 时间与增益共用一条基线, 从时间列位起排, 靠 <pos=%> 分列
            float valueX = TextLeft - 2f + textW * _timeColumnRatio;
            _valueLabel = UiKit.CreateText(
                inner, "Value", "", ValueSize, TimeColor,
                valueX, 44f, textW - (valueX - (TextLeft - 2f)), 52f);
            _valueLabel.alignment = TextAlignmentOptions.Left;
            _valueLabel.fontStyle = FontStyles.Normal;
            _valueLabel.overflowMode = TextOverflowModes.Ellipsis;
            _valueLabel.textWrappingMode = TextWrappingModes.NoWrap;
            _valueLabel.margin = Vector4.zero;

            // 底部装饰细线: 与金边呼应, 让卡片看起来"有收边"
            Image underline = PeakWindowStyle.CreateSurface(inner, "Underline", UnderlineColor, 0);
            NativeUiFactory.Place((RectTransform)underline.transform, TextLeft - 2f, h - 28f, textW, 2f);

            rootGo.SetActive(false);
            _built = true;
            return true;
        }

        private void ApplyText(PbBreakage item)
        {
            // 标题是纯文字, 保留加粗; 含数字的一律不加粗
            if (_titleLabel != null)
            {
                _titleLabel.text = PcsrColors.WrapBold(HexOf(TitleColor), CsrLoc.T("toast.pb.title"));
            }
            if (_nameLabel != null)
            {
                _nameLabel.text = PcsrColors.Wrap(PcsrColors.AccentBlue,
                    DescribeKey(item.Key, item.BiomeIndex, item.Ascent));
            }
            if (_valueLabel != null)
            {
                string time = PcsrColors.WrapNum(HexOf(TimeColor), CsrFormat.FormatClockMs(item.NewTimeMs));
                string gain = PcsrColors.Wrap(HexOf(GainColor), "▲ -" + CsrFormat.FormatClockMs(item.GainMs));
                _valueLabel.text = time + _colValueGain + gain;
            }
        }

        // "标准全山" / "天阶 7" / "冲刺 · 雨林" / "赛段 · 雨林"
        private static string DescribeKey(PbKey key, int biomeIndex, int ascent)
        {
            bool zh = CsrLoc.Current == CsrLanguage.ZhCn;
            switch (key.Category)
            {
                case PbCategory.AllPeak:
                    return CsrLoc.T("profile.pb.allpeak");
                case PbCategory.Ascent:
                    return CsrLoc.T("toast.pb.ascent", ascent);
                case PbCategory.SprintBiome:
                    return CsrLoc.T("toast.pb.sprint", BiomeName(biomeIndex, zh));
                case PbCategory.BiomeSegment:
                    return CsrLoc.T("toast.pb.segment", BiomeName(biomeIndex, zh));
                default:
                    return key.ToString();
            }
        }

        private static string BiomeName(int biomeIndex, bool zh)
        {
            try
            {
                if (biomeIndex >= 0 && biomeIndex < PcsrBiomes.All.Length)
                {
                    PcsrBiomes.Biome bio = PcsrBiomes.All[biomeIndex];
                    return zh ? bio.Zh : bio.En;
                }
            }
            catch
            {
            }
            return "";
        }

        private static string HexOf(Color c)
        {
            return ColorUtility.ToHtmlStringRGB(c);
        }
    }
}
