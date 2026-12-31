using System;
using System.Collections.Generic;
using RankedPeak.Live;
using RankedPeak.Services;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 屏幕底部回放控制条: 放在左下角或底部偏上位置以避开原生腰带/背包 HUD
    public sealed class ReplayHudOverlay : MonoBehaviour
    {
        private static ReplayHudOverlay _instance;
        public static ReplayHudOverlay Instance => _instance;
        public static RectTransform BarRect => _instance != null ? _instance._bar : null;

        private static Material _labelFontMat;
        private RectTransform _hiddenHintRect;

        public static ReplayHudOverlay EnsureInstance()
        {
            if (_instance != null) return _instance;
            GameObject go = new GameObject("PeakCSR_ReplayControlBar");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<ReplayHudOverlay>();
            return _instance;
        }

        public static void ClearInstance()
        {
            if (_instance != null)
            {
                _instance.HideBar();
                Destroy(_instance.gameObject);
                _instance = null;
            }
        }

        private RectTransform _bar;
        private Slider _slider;
        private bool _suppressCallback;
        private TextMeshProUGUI _titleLabel, _timeLabel, _hintLabel, _focusLabel, _segLabel, _hiddenHintLabel;
        private Button _playBtn, _focusBtn, _attachBtn, _worldBtn, _hideBtn, _exitBtn;
        private Button[] _speedBtns;
        private float _nextRefresh;
        private bool _built;

        // 时间轴分段装饰 (不占用额外面板高度, 叠加在滑条及其上方空隙)
        private const float TimelineX = 24f;
        private const float TimelineY = 112f;
        private const float TimelineW = 1512f;
        private const float BarHeight = 218f;
        private const float MarkerTopY = 68f;
        private RectTransform _decorRoot;
        private readonly List<TrackMarker> _markers = new List<TrackMarker>();
        private List<SpectatorSplitLedger.WatchSegment> _watchSegs;
        private ReplayPackage _markerPkg;
        private long _markerLengthMs = -1;
        private int _markerFocusIndex = -1;
        private int _markerSplitCount = -1;
        private readonly LiveState _segSample = new LiveState();
        private static Sprite _fallbackFireSprite, _flagSprite;

        private sealed class TrackMarker
        {
            public RectTransform Root;
            public Image Icon;
            public Image OwnerBar;
            public long TimeMs;
            public bool IsFinish;
        }

        public void ShowBar()
        {
            if (!_built) BuildUi();
            if (_bar != null)
            {
                _bar.gameObject.SetActive(true);
                _bar.SetAsLastSibling();
                NativeUiFactory.EnsureCanvasAlive();
            }
            ReplayPlaybackService activeSvc = ReplayPlaybackService.Instance;
            if (activeSvc != null)
                RebuildTrackMarkers(activeSvc);
            if (_hiddenHintRect != null)
            {
                _hiddenHintRect.gameObject.SetActive(false);
                _hiddenHintRect.SetAsLastSibling();
            }
        }

        public void HideBar()
        {
            bool noUi = SpectatorNoUi.NoUiEnabled;
            if (_bar != null) _bar.gameObject.SetActive(false);
            if (_hiddenHintRect != null && _instance != null && ReferenceEquals(this, _instance)
                && ReplayPlaybackService.Active && !noUi)
            {
                _hiddenHintRect.gameObject.SetActive(true);
                _hiddenHintRect.SetAsLastSibling();
            }
            else if (_hiddenHintRect != null && _hiddenHintRect.gameObject.activeSelf)
            {
                _hiddenHintRect.gameObject.SetActive(false);
            }
        }

        private void LateUpdate()
        {
            if (_hiddenHintRect != null && _hiddenHintRect.gameObject.activeSelf && SpectatorNoUi.NoUiEnabled)
                _hiddenHintRect.gameObject.SetActive(false);
        }

        public void ToggleBar()
        {
            if (_bar == null) return;
            if (_bar.gameObject.activeSelf) HideBar();
            else ShowBar();
        }

        private void OnEnable()
        {
            CsrLoc.OnLanguageChanged += OnLanguageChanged;
        }

        private void OnDisable()
        {
            CsrLoc.OnLanguageChanged -= OnLanguageChanged;
        }

        private void OnLanguageChanged()
        {
            if (!_built) return;
            if (_hintLabel != null) _hintLabel.text = CsrLoc.T("replay.hud.hint");
            if (_hiddenHintLabel != null) _hiddenHintLabel.text = CsrLoc.T("replay.hud.hidden_hint");
            PeakWindowStyle.SetPillText(_hideBtn, CsrLoc.T("replay.hud.hide"));
            PeakWindowStyle.SetPillText(_exitBtn, CsrLoc.T("replay.hud.exit"));
            ReplayPlaybackService svc = ReplayPlaybackService.Instance;
            if (svc != null && svc.Meta != null) RefreshBarTexts(svc);
        }

        private void OnDestroy()
        {
            CsrLoc.OnLanguageChanged -= OnLanguageChanged;
            if (ReferenceEquals(_instance, this)) _instance = null;
            if (_hiddenHintRect != null)
            {
                Destroy(_hiddenHintRect.gameObject);
                _hiddenHintRect = null;
            }
        }

        private void BuildUi()
        {
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) return;

            // 放在底部居中但抬高到 y=200: 原生腰带/背包 HUD 位于底部中央 (y 0~170), 上移避免遮挡
            Image bg = PeakWindowStyle.CreateSurface(canvas.transform, "PCSR_ReplayBarBg", new Color(0.05f, 0.06f, 0.08f, 0.86f), 14);
            bg.raycastTarget = true;
            _bar = (RectTransform)bg.transform;
            _bar.anchorMin = new Vector2(0.5f, 0f);
            _bar.anchorMax = new Vector2(0.5f, 0f);
            _bar.pivot = new Vector2(0.5f, 0f);
            _bar.anchoredPosition = new Vector2(0f, 200f);
            _bar.sizeDelta = new Vector2(1560f, BarHeight);
            _bar.gameObject.AddComponent<CanvasGroup>();

            _titleLabel = MakeText("Title", "", 18f, new Color(0.55f, 0.8f, 1f), 24f, 8f, 1120f, 28f);
            _timeLabel = MakeText("Time", "", 20f, Color.white, 1190f, 8f, 346f, 28f, TextAlignmentOptions.MidlineRight);
            _hintLabel = MakeText("Hint", CsrLoc.T("replay.hud.hint"), 13.5f, new Color(0.78f, 0.82f, 0.88f), 24f, 184f, 1512f, 24f);
            _segLabel = MakeText("SegRoute", "", 14f, Color.white, 24f, 38f, 948f, 24f);
            _segLabel.raycastTarget = false;
            _focusLabel = MakeText("Focus", "", 15f, new Color(1f, 0.85f, 0.35f), 980f, 38f, 556f, 24f, TextAlignmentOptions.MidlineRight);

            _hiddenHintRect = MakeCanvasHint(canvas.transform);

            _slider = PeakWindowStyle.CreateSlider(_bar, "Timeline", TimelineX, TimelineY, TimelineW, 22f);
            // 禁用键盘/手柄方向导航, 防止 Slider 保持焦点时拦截左右方向键并回调 SeekTo
            _slider.navigation = new Navigation { mode = Navigation.Mode.None };
            _slider.onValueChanged.AddListener(val =>
            {
                if (_suppressCallback) return;
                ReplayPlaybackService svc = ReplayPlaybackService.Instance;
                if (svc != null) svc.SeekTo((long)(val * svc.LengthMs));
            });

            GameObject decorGo = new GameObject("TimelineDecor", typeof(RectTransform));
            decorGo.transform.SetParent(_bar, false);
            _decorRoot = (RectTransform)decorGo.transform;
            NativeUiFactory.Place(_decorRoot, 0f, 0f, 1560f, BarHeight);

            // 按钮行 y=144, 高 32; 上方留出独立图标展示带 (y 66~108)
            float bx = 24f, by = 144f, bh = 32f;
            _playBtn = MakePill("Play", CsrLoc.T("replay.hud.pause"), bx, by, 96f, bh, () => ReplayPlaybackService.Instance?.TogglePause()); bx += 106f;
            _speedBtns = new Button[5];
            float[] sp = { 0.25f, 0.5f, 1f, 2f, 4f };
            for (int i = 0; i < sp.Length; i++)
            {
                int idx = i;
                string label = sp[i].ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "x";
                _speedBtns[i] = MakePill("Spd" + i, label, bx, by, 64f, bh, () => SetSpeedByIndex(idx));
                bx += 72f;
            }
            bx += 10f;
            _focusBtn = MakePill("Focus", CsrLoc.T("replay.hud.focus_init"), bx, by, 150f, bh, () => ReplayPlaybackService.Instance?.SwitchFocus()); bx += 160f;
            _attachBtn = MakePill("Attach", CsrLoc.T("replay.hud.attach_off"), bx, by, 124f, bh, () => ReplayPlaybackService.Instance?.ToggleAttach()); bx += 134f;
            _worldBtn = MakePill("World", CsrLoc.T("replay.hud.world_focus"), bx, by, 164f, bh, () => ReplayPlaybackService.Instance?.ToggleShowAllWorld()); bx += 174f;
            MakePill("Back5", "-5s", bx, by, 68f, bh, () => ReplayPlaybackService.Instance?.SeekRelative(-5000)); bx += 76f;
            MakePill("Fwd5", "+5s", bx, by, 68f, bh, () => ReplayPlaybackService.Instance?.SeekRelative(5000));
            _hideBtn = MakePill("HideBar", CsrLoc.T("replay.hud.hide"), 1124f, by, 104f, bh, () => HideBar());

            _exitBtn = PeakWindowStyle.CreatePill(_bar, "Exit", CsrLoc.T("replay.hud.exit"), 1334f, 142f, 202f, 34f, 17f);
            _exitBtn.onClick.AddListener(new UnityAction(() => ReplayPlaybackService.Instance?.RequestExitConfirm()));

            _built = true;
            _bar.gameObject.SetActive(false);
        }

        private void SetSpeedByIndex(int idx)
        {
            if (ReplayPlaybackService.Instance != null)
                ReplayPlaybackService.Instance.SetSpeedIndex(idx);
        }

        private static string SpeedLabelOf(int idx)
        {
            float[] sp = { 0.25f, 0.5f, 1f, 2f, 4f };
            return sp[Mathf.Clamp(idx, 0, 4)].ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "x";
        }

        private TextMeshProUGUI MakeText(string name, string text, float size, Color color, float x, float y, float w, float h, TextAlignmentOptions align = TextAlignmentOptions.MidlineLeft)
        {
            TextMeshProUGUI t = NativeUiFactory.CreateLabel(_bar, name, text, size, color, false, align, true);
            if (t.font != null)
            {
                if (_labelFontMat == null)
                {
                    _labelFontMat = new Material(t.font.material);
                    _labelFontMat.SetFloat("_OutlineWidth", 0.04f);
                    _labelFontMat.SetColor("_OutlineColor", new Color(0f, 0f, 0f, 0.7f));
                    _labelFontMat.EnableKeyword("OUTLINE_ON");
                }
                t.fontSharedMaterial = _labelFontMat;
            }
            NativeUiFactory.Place((RectTransform)t.transform, x, y, w, h);
            return t;
        }

        private RectTransform MakeCanvasHint(Transform canvasTransform)
        {
            TextMeshProUGUI t = NativeUiFactory.CreateLabel(canvasTransform, "PCSR_ReplayHiddenHint",
                CsrLoc.T("replay.hud.hidden_hint"), 14f, new Color(0.85f, 0.9f, 0.95f, 0.85f), false, TextAlignmentOptions.Center, true);
            _hiddenHintLabel = t;
            if (t.font != null && _labelFontMat != null) t.fontSharedMaterial = _labelFontMat;
            RectTransform rt = (RectTransform)t.transform;
            rt.anchorMin = new Vector2(0.5f, 0f);
            rt.anchorMax = new Vector2(0.5f, 0f);
            rt.pivot = new Vector2(0.5f, 0f);
            rt.anchoredPosition = new Vector2(0f, 18f);
            rt.sizeDelta = new Vector2(700f, 24f);
            t.raycastTarget = false;
            t.gameObject.SetActive(false);
            return rt;
        }

        private Button MakePill(string name, string text, float x, float y, float w, float h, Action onClick)
        {
            Button b = PeakWindowStyle.CreatePill(_bar, name, text, x, y, w, h, 15f);
            b.onClick.AddListener(new UnityAction(() => onClick()));
            return b;
        }

        private void Update()
        {
            if (_bar == null || !_bar.gameObject.activeSelf) return;
            ReleaseStaleBarFocus();
            if (Time.unscaledTime < _nextRefresh) return;
            _nextRefresh = Time.unscaledTime + 0.1f;

            ReplayPlaybackService svc = ReplayPlaybackService.Instance;
            if (svc == null || svc.Meta == null) return;
            int focusTrack = svc.Tracks.Count > 0 ? Mathf.Clamp(svc.FocusIndex, 0, svc.Tracks.Count - 1) : 0;
            int focusSplits = svc.Tracks.Count > 0 && svc.Tracks[focusTrack].Splits != null
                ? svc.Tracks[focusTrack].Splits.Count : 0;
            if (svc.Package != _markerPkg || svc.LengthMs != _markerLengthMs
                || _markerFocusIndex != focusTrack || _markerSplitCount != focusSplits)
                RebuildTrackMarkers(svc);

            _suppressCallback = true;
            _slider.SetValueWithoutNotify(svc.LengthMs > 0 ? Mathf.Clamp01((float)svc.ElapsedMs / svc.LengthMs) : 0f);
            _suppressCallback = false;
            RefreshTrackDecor(svc);

            RefreshBarTexts(svc);
        }

        private void RefreshBarTexts(ReplayPlaybackService svc)
        {
            string p1 = TrackName(0), p2 = TrackName(1);
            var meta = svc.Meta;
            string ps = meta.Playstyle == (int)PcsrPlaystyle.PureBody ? CsrLoc.T("playstyle.short.purebody") : CsrLoc.T("playstyle.standard");
            string fmt = meta.Format == (int)PcsrRuleFormat.BiomeSprint ? CsrLoc.T("format.short.sprint")
                : meta.Format == (int)PcsrRuleFormat.HardcoreAscent4 ? CsrLoc.T("format.short.hardcore")
                : CsrLoc.T("format.short.standard");
            string modeTag = ps + " · " + fmt + " · " + MatchNaming.GetAscentShortName(meta.Ascent);
            string title = CsrLoc.T("replay.hud.title", p1, p2, svc.Meta.InviteCode, svc.Meta.Seed)
                + "   <color=#FFD56B>" + modeTag + "</color>";
            _titleLabel.rectTransform.sizeDelta = new Vector2(1240f, 28f);
            if (_timeLabel != null)
            {
                _timeLabel.rectTransform.anchoredPosition = new Vector2(1260f, 8f);
                _timeLabel.rectTransform.sizeDelta = new Vector2(276f, 28f);
            }
            if (_titleLabel.text != title) _titleLabel.text = title;
            string timeText = FormatMs(svc.ElapsedMs) + " / " + FormatMs(svc.LengthMs);
            if (_timeLabel.text != timeText) _timeLabel.text = timeText;

            PeakWindowStyle.SetPillText(_playBtn, svc.Paused ? CsrLoc.T("replay.hud.play") : CsrLoc.T("replay.hud.pause"));
            for (int i = 0; i < _speedBtns.Length; i++)
                PeakWindowStyle.SetPillSelected(_speedBtns[i], svc.SpeedLabel == SpeedLabelOf(i));
            PeakWindowStyle.SetPillText(_focusBtn, CsrLoc.T("replay.hud.focus_follow", svc.FocusIndex == 0 ? p1 : p2));
            PeakWindowStyle.SetPillText(_attachBtn, svc.Attached ? CsrLoc.T("replay.hud.attach_on") : CsrLoc.T("replay.hud.attach_off"));
            PeakWindowStyle.SetPillText(_worldBtn, svc.ShowAllWorld ? CsrLoc.T("replay.hud.world_all") : CsrLoc.T("replay.hud.world_focus"));
            string fp = svc.Attached && svc.Tracks.Count > 0 ? FormatMs((long)(svc.Tracks[Mathf.Clamp(svc.FocusIndex, 0, svc.Tracks.Count - 1)].TotalMs)) : "";
            string suffix = svc.Attached
                ? (string.IsNullOrEmpty(fp) ? "" : CsrLoc.T("replay.hud.view_duration", fp))
                : CsrLoc.T("replay.hud.free_look_suffix");
            string focusText = CsrLoc.T("replay.hud.focus_view", svc.FocusIndex == 0 ? p1 : p2, suffix);
            if (_focusLabel.text != focusText) _focusLabel.text = focusText;
        }

        // 滑条装饰只画当前跟随选手 (FocusIndex) 的打卡/完赛轨迹, 按 Tab 切人或点"切人"按钮时整体重绘
        private void RebuildTrackMarkers(ReplayPlaybackService svc)
        {
            _markerPkg = svc != null ? svc.Package : null;
            _markerLengthMs = svc != null ? svc.LengthMs : -1;
            _markerFocusIndex = -1;
            _markerSplitCount = -1;
            for (int i = _decorRoot.childCount - 1; i >= 0; i--)
            {
                Transform child = _decorRoot.GetChild(i);
                child.gameObject.SetActive(false);
                Destroy(child.gameObject);
            }
            _markers.Clear();
            _watchSegs = null;
            if (svc == null || svc.Meta == null || svc.Tracks.Count == 0) return;

            int ti = Mathf.Clamp(svc.FocusIndex, 0, svc.Tracks.Count - 1);
            ReplayTrack track = svc.Tracks[ti];
            _markerFocusIndex = ti;
            _markerSplitCount = track.Splits != null ? track.Splits.Count : 0;

            RaceInfo routeRef = new RaceInfo
            {
                Route = svc.Meta.Route,
                LevelIndex = svc.Meta.LevelIndex,
                Ascent = svc.Meta.Ascent
            };
            _watchSegs = SpectatorSplitLedger.GetWatchSegments(routeRef);

            Color ownerColor = ti == 0 ? new Color(0.35f, 0.85f, 1f, 1f) : new Color(1f, 0.72f, 0.3f, 1f);
            List<float> placedX = new List<float>();
            float lastTickX = -999f;

            if (track.Splits != null)
            {
                for (int k = 0; k < track.Splits.Count; k++)
                {
                    ReplaySplit sp = track.Splits[k];
                    if (sp == null || sp.CumMs <= 0 || sp.CumMs >= svc.LengthMs) continue;
                    // 完赛 split 统一由 TotalMs 处的终点旗表示, 避免同位置叠一堆图标
                    if (track.Summited && track.TotalMs > 0 && sp.CumMs >= track.TotalMs - 800) continue;

                    bool isNadir = string.Equals(sp.Key, "NADIR", StringComparison.OrdinalIgnoreCase);
                    int biomeIdx = isNadir ? 10 : PcsrBiomes.IndexOfEnglish(sp.Key);
                    float u = Mathf.Clamp01((float)sp.CumMs / svc.LengthMs);
                    float x = TimelineX + u * TimelineW;

                    // 短刻度引线: 从图标下方连到滑条轨道顶, 分界一目了然且不遮挡滑条
                    if (Mathf.Abs(x - lastTickX) > 4f)
                    {
                        Color tickColor = biomeIdx >= 0
                            ? Color.Lerp(HexColor(PcsrBiomes.HexOf(biomeIdx)), Color.white, 0.25f)
                            : new Color(0.92f, 0.95f, 1f, 0.8f);
                        tickColor.a = 0.9f;
                        Image tick = PeakWindowStyle.CreateSurface(_decorRoot, "SegTick", tickColor, 1);
                        NativeUiFactory.Place((RectTransform)tick.transform, x - 1f, MarkerTopY + 36f, 2f, TimelineY - (MarkerTopY + 36f) + 5f);
                        tick.raycastTarget = false;
                        lastTickX = x;
                    }

                    float iconX = x - 14f;
                    for (int p = 0; p < placedX.Count; p++)
                        if (Mathf.Abs(placedX[p] - (iconX + 14f)) < 30f)
                            iconX = placedX[p] + 16f;
                    iconX = Mathf.Clamp(iconX, TimelineX - 6f, TimelineX + TimelineW - 28f);
                    placedX.Add(iconX + 14f);

                    // 图标独立摆在滑条上方展示带: 28x28 图标 + 群系色底条, 点击跳到打卡前 1.5s
                    GameObject hitGo = new GameObject("FireMark", new Type[] { typeof(RectTransform), typeof(Image), typeof(Button) });
                    hitGo.transform.SetParent(_decorRoot, false);
                    RectTransform hitRt = (RectTransform)hitGo.transform;
                    NativeUiFactory.Place(hitRt, iconX - 3f, MarkerTopY - 2f, 34f, 38f);
                    Image hitImg = hitGo.GetComponent<Image>();
                    hitImg.color = new Color(1f, 1f, 1f, 0f);
                    Button btn = hitGo.GetComponent<Button>();
                    btn.navigation = new Navigation { mode = Navigation.Mode.None };
                    long jumpMs = Math.Max(0L, sp.CumMs - 1500L);
                    btn.onClick.AddListener(new UnityAction(() =>
                    {
                        if (ReplayPlaybackService.Instance != null)
                            ReplayPlaybackService.Instance.SeekTo(jumpMs);
                    }));

                    Image fire = CreateSpriteImage(hitRt, "Icon", CampfireIcon(), new Vector2(28f, 28f));
                    NativeUiFactory.Place((RectTransform)fire.transform, 3f, 0f, 28f, 28f);
                    fire.preserveAspect = true;

                    Color segColor = biomeIdx >= 0 ? HexColor(PcsrBiomes.HexOf(biomeIdx)) : ownerColor;
                    Image bar = PeakWindowStyle.CreateSurface(hitRt, "SegBar", segColor, 2);
                    NativeUiFactory.Place((RectTransform)bar.transform, 5f, 30f, 24f, 4f);

                    _markers.Add(new TrackMarker
                    {
                        Root = hitRt,
                        Icon = fire,
                        OwnerBar = bar,
                        TimeMs = sp.CumMs,
                        IsFinish = false
                    });
                }
            }

            if (track.Summited && track.TotalMs > 0 && track.TotalMs <= svc.LengthMs)
            {
                float uEnd = Mathf.Clamp01((float)track.TotalMs / svc.LengthMs);
                float fx = Mathf.Clamp(TimelineX + uEnd * TimelineW - 14f, TimelineX, TimelineX + TimelineW - 28f);
                for (int p = 0; p < placedX.Count; p++)
                    if (Mathf.Abs(placedX[p] - (fx + 14f)) < 28f)
                        fx = Mathf.Clamp(placedX[p] + 14f, TimelineX, TimelineX + TimelineW - 28f);

                Image flag = CreateSpriteImage(_decorRoot, "FinishFlag", FinishFlagSprite(), new Vector2(28f, 28f));
                NativeUiFactory.Place((RectTransform)flag.transform, fx, MarkerTopY, 28f, 28f);
                flag.preserveAspect = true;

                Image fbar = PeakWindowStyle.CreateSurface(_decorRoot, "FinishBar", ownerColor, 2);
                NativeUiFactory.Place((RectTransform)fbar.transform, fx + 2f, MarkerTopY + 30f, 24f, 4f);

                _markers.Add(new TrackMarker
                {
                    Root = (RectTransform)flag.transform,
                    Icon = flag,
                    OwnerBar = fbar,
                    TimeMs = track.TotalMs,
                    IsFinish = true
                });
            }
        }

        private static Color HexColor(string hex)
        {
            Color c;
            return ColorUtility.TryParseHtmlString("#" + hex, out c) ? c : Color.white;
        }

        private static Image CreateSpriteImage(Transform parent, string name, Sprite sprite, Vector2 size)
        {
            GameObject go = new GameObject(name, new Type[] { typeof(RectTransform), typeof(Image) });
            go.transform.SetParent(parent, false);
            Image img = go.GetComponent<Image>();
            img.sprite = sprite;
            img.raycastTarget = false;
            ((RectTransform)img.transform).sizeDelta = size;
            return img;
        }

        private void RefreshTrackDecor(ReplayPlaybackService svc)
        {
            long nowMs = svc.ElapsedMs;
            for (int i = 0; i < _markers.Count; i++)
            {
                TrackMarker m = _markers[i];
                bool reached = nowMs >= m.TimeMs;
                if (m.Icon != null)
                    m.Icon.color = reached ? Color.white : new Color(0.62f, 0.66f, 0.74f, 0.45f);
                if (m.OwnerBar != null)
                {
                    Color c = m.OwnerBar.color;
                    c.a = reached ? 1f : 0.35f;
                    m.OwnerBar.color = c;
                }
            }
            RefreshSegmentLabel(svc);
        }

        private void RefreshSegmentLabel(ReplayPlaybackService svc)
        {
            if (_segLabel == null) return;
            string text = "";
            if (_watchSegs != null && _watchSegs.Count > 0 && svc.Tracks.Count > 0)
            {
                int idx = Mathf.Clamp(svc.FocusIndex, 0, svc.Tracks.Count - 1);
                string hex = idx == 0 ? "#59D9FF" : "#FFB84D";
                string prefix = "<color=" + hex + ">" + (idx == 0 ? "P1" : "P2") + "</color>";
                text = BuildTrackSegmentChain(svc, idx, prefix);
            }
            if (_segLabel.text != text) _segLabel.text = text;
        }

        // 把整条路线的分段按顺序串成一行: 已通过段染群系色, 当前段加粗带括号, 未到达段暗灰, 一眼看出选手跑到哪段
        private string BuildTrackSegmentChain(ReplayPlaybackService svc, int trackIdx, string prefix)
        {
            ReplayTrack track = svc.Tracks[trackIdx];
            long nowMs = svc.ElapsedMs;
            bool finished = track.Summited && track.TotalMs > 0 && nowMs >= track.TotalMs;
            int curIdx = finished ? _watchSegs.Count : ResolveCurrentWatchSegment(track, nowMs);

            System.Text.StringBuilder sb = new System.Text.StringBuilder(256);
            sb.Append(prefix).Append(' ');
            for (int s = 0; s < _watchSegs.Count; s++)
            {
                if (s > 0) sb.Append(" <color=#5A6472>›</color> ");
                string key = _watchSegs[s].Key;
                int bIdx = string.Equals(key, "NADIR", StringComparison.OrdinalIgnoreCase) ? 10 : PcsrBiomes.IndexOfEnglish(key);
                string label = bIdx >= 0 ? PcsrBiomes.Label(bIdx, CsrLoc.Current == CsrLanguage.ZhCn) : BiomeSegmenter.LocalizeKey(key);
                bool isCur = !finished && s == curIdx;
                bool passed = finished || s < curIdx;
                if (isCur)
                    sb.Append("<b><color=#FFFFFF>[</color>").Append(PcsrBiomes.ColoredByKey(_watchSegs[s].Key, label, CsrLoc.Current == CsrLanguage.ZhCn))
                        .Append("<color=#FFFFFF>]</color></b>");
                else if (passed)
                    sb.Append(PcsrBiomes.ColoredByKey(_watchSegs[s].Key, label, CsrLoc.Current == CsrLanguage.ZhCn));
                else
                    sb.Append("<color=#7E8896>").Append(label).Append("</color>");
            }
            if (finished) sb.Append(CsrLoc.T("replay.hud.summit_tag"));
            return sb.ToString();
        }

        private int ResolveCurrentWatchSegment(ReplayTrack track, long nowMs)
        {
            // 天底入口打卡时刻到达后即视为身处天底段
            if (_watchSegs.Count > 0 && _watchSegs[_watchSegs.Count - 1].IsNadir && track.Splits != null)
            {
                for (int k = track.Splits.Count - 1; k >= 0; k--)
                {
                    ReplaySplit sp = track.Splits[k];
                    if (sp != null && string.Equals(sp.Key, "NADIR", StringComparison.OrdinalIgnoreCase) && nowMs >= sp.CumMs)
                        return _watchSegs.Count - 1;
                }
            }

            int pointIdx = 0;
            if (track.TrySampleInto(nowMs, _segSample))
                pointIdx = Mathf.Max(0, _segSample.Flags >> 4);

            int found = 0;
            for (int s = 0; s < _watchSegs.Count; s++)
            {
                if (_watchSegs[s].IsNadir) continue;
                if (pointIdx >= _watchSegs[s].FirstPointIdx) found = s;
            }
            // 打卡记录比进度点索引更权威 (进度点可能因跳点/下山滞后): 已完成前 k 段时至少身处第 k 段
            int completed = CountCompletedNonFinal(track, nowMs);
            if (completed > found) found = Mathf.Min(completed, LastNonNadirIndex());
            return found;
        }

        private int LastNonNadirIndex()
        {
            int last = 0;
            for (int s = 0; s < _watchSegs.Count; s++)
                if (!_watchSegs[s].IsNadir) last = s;
            return last;
        }

        private static int CountCompletedNonFinal(ReplayTrack track, long nowMs)
        {
            if (track.Splits == null) return 0;
            int n = 0;
            for (int k = 0; k < track.Splits.Count; k++)
            {
                ReplaySplit sp = track.Splits[k];
                if (sp == null || sp.CumMs > nowMs) continue;
                if (string.Equals(sp.Key, "NADIR", StringComparison.OrdinalIgnoreCase)) continue;
                if (track.Summited && track.TotalMs > 0 && sp.CumMs >= track.TotalMs - 800) continue;
                n++;
            }
            return n;
        }

        private static Sprite CampfireIcon()
        {
            Sprite s = AfflictionPalette.CampfireSprite;
            return s != null ? s : FallbackFireSprite();
        }

        private static Sprite FallbackFireSprite()
        {
            if (_fallbackFireSprite != null) return _fallbackFireSprite;
            const int S = 32;
            Texture2D tex = new Texture2D(S, S, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
            Color[] px = new Color[S * S];
            Color wood = new Color(0.42f, 0.25f, 0.14f, 1f);
            Color flameOuter = new Color(1f, 0.45f, 0.12f, 1f);
            Color flameInner = new Color(1f, 0.86f, 0.3f, 1f);
            for (int y = 0; y < S; y++)
            {
                for (int x = 0; x < S; x++)
                {
                    Color c = Color.clear;
                    if (y >= 3 && y <= 8 && x >= 5 && x < 27 && ((x + y) % 7 < 5)) c = wood;
                    float dx = Mathf.Abs(x - 15.5f) / 11f;
                    float dy = (y - 5f) / 22f;
                    if (dy >= 0f && dy <= 1f && dx <= (1f - dy) * 1.15f) c = flameOuter;
                    if (dy >= 0f && dy <= 0.6f && dx <= (1f - dy) * 0.6f) c = flameInner;
                    px[y * S + x] = c;
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            _fallbackFireSprite = Sprite.Create(tex, new Rect(0f, 0f, S, S), new Vector2(0.5f, 0.5f), 100f);
            return _fallbackFireSprite;
        }

        private static Sprite FinishFlagSprite()
        {
            if (_flagSprite != null) return _flagSprite;
            const int S = 32;
            Texture2D tex = new Texture2D(S, S, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point };
            Color[] px = new Color[S * S];
            Color dark = new Color(0.13f, 0.14f, 0.17f, 1f);
            for (int y = 0; y < S; y++)
            {
                for (int x = 0; x < S; x++)
                {
                    Color c = Color.clear;
                    if (x >= 3 && x <= 5 && y >= 2 && y < 30) c = Color.white;
                    else if (y >= 13 && y < 29 && x >= 6 && x < 30)
                    {
                        int gx = (x - 6) / 6;
                        int gy = (y - 13) / 5;
                        c = ((gx + gy) % 2 == 0) ? Color.white : dark;
                    }
                    px[y * S + x] = c;
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            _flagSprite = Sprite.Create(tex, new Rect(0f, 0f, S, S), new Vector2(0.5f, 0.5f), 100f);
            return _flagSprite;
        }

        // 鼠标点过进度条/按钮后松手即释放 EventSystem 选中态, 避免后续 Left/Right/Space 被 Slider/Button 截走触发跳转
        private void ReleaseStaleBarFocus()
        {
            if (Input.GetMouseButton(0)) return;
            if (ReplayPlaybackService.IsUiCursorMode) return;
            EventSystem es = EventSystem.current;
            if (es == null || es.currentSelectedGameObject == null) return;
            Transform sel = es.currentSelectedGameObject.transform;
            if (sel == null || (sel != _bar && !sel.IsChildOf(_bar))) return;
            es.SetSelectedGameObject(null);
        }

        private static string TrackName(int idx)
        {
            ReplayPlaybackService svc = ReplayPlaybackService.Instance;
            if (svc == null || idx < 0 || idx >= svc.Tracks.Count) return "-";
            ReplayTrack t = svc.Tracks[idx];
            string nick = PcsrDisplayName.Lookup(t.SteamId);
            if (string.IsNullOrEmpty(nick)) HudAlias.EnsureNickname(t.SteamId);
            string n = !string.IsNullOrEmpty(nick) ? nick : t.PlayerName;
            return string.IsNullOrEmpty(n) ? ("Player " + (idx + 1)) : n;
        }

        private static string FormatMs(long ms)
        {
            if (ms <= 0) return "--:--";
            TimeSpan ts = TimeSpan.FromMilliseconds(ms);
            return string.Format("{0}:{1:00}.{2}", (int)ts.TotalMinutes, ts.Seconds, ts.Milliseconds / 100);
        }
    }
}
