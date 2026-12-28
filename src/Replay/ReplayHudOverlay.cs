using System;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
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
        private TextMeshProUGUI _titleLabel, _timeLabel, _hintLabel, _focusLabel;
        private Button _playBtn, _focusBtn, _attachBtn, _worldBtn;
        private Button[] _speedBtns;
        private float _nextRefresh;
        private bool _built;

        public void ShowBar()
        {
            if (!_built) BuildUi();
            if (_bar != null)
            {
                _bar.gameObject.SetActive(true);
                _bar.SetAsLastSibling();
                NativeUiFactory.EnsureCanvasAlive();
            }
        }

        public void HideBar()
        {
            if (_bar != null) _bar.gameObject.SetActive(false);
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(_instance, this)) _instance = null;
        }

        private void BuildUi()
        {
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) return;

            // 放在底部居中但抬高到 y=205: 原生腰带/背包 HUD 位于底部中央 (y 0~170), 上移避免遮挡
            Image bg = PeakWindowStyle.CreateSurface(canvas.transform, "PCSR_ReplayBarBg", new Color(0.05f, 0.06f, 0.08f, 0.86f), 14);
            bg.raycastTarget = true;
            _bar = (RectTransform)bg.transform;
            _bar.anchorMin = new Vector2(0.5f, 0f);
            _bar.anchorMax = new Vector2(0.5f, 0f);
            _bar.pivot = new Vector2(0.5f, 0f);
            _bar.anchoredPosition = new Vector2(0f, 200f);
            _bar.sizeDelta = new Vector2(1560f, 168f);
            _bar.gameObject.AddComponent<CanvasGroup>();

            _titleLabel = MakeText("Title", "", 18f, new Color(0.45f, 0.72f, 1f), 24f, 8f, 1120f, 28f);
            _timeLabel = MakeText("Time", "", 20f, Color.white, 1190f, 8f, 346f, 28f, TextAlignmentOptions.MidlineRight);
            _hintLabel = MakeText("Hint", "Space 暂停 · Tab 切人 · F 附着/自由飞 · 滚轮 0~80m 视距 · 右键环视 · 方向键 ±5s · Esc 退出", 13.5f, new Color(0.68f, 0.72f, 0.78f), 24f, 134f, 1512f, 24f);
            _focusLabel = MakeText("Focus", "", 15f, new Color(1f, 0.82f, 0.25f), 980f, 38f, 556f, 24f, TextAlignmentOptions.MidlineRight);

            _slider = PeakWindowStyle.CreateSlider(_bar, "Timeline", 24f, 68f, 1512f, 22f);
            _slider.onValueChanged.AddListener(val =>
            {
                if (_suppressCallback) return;
                ReplayPlaybackService svc = ReplayPlaybackService.Instance;
                if (svc != null) svc.SeekTo((long)(val * svc.LengthMs));
            });

            // 按钮行 y=100, 高 32; 左侧起点 x=24 顺序排布, 与上方 _focusLabel(y=38) 完全分离不重叠
            float bx = 24f, by = 100f, bh = 32f;
            _playBtn = MakePill("Play", "暂停", bx, by, 96f, bh, () => ReplayPlaybackService.Instance?.TogglePause()); bx += 106f;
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
            _focusBtn = MakePill("Focus", "切人 Tab", bx, by, 150f, bh, () => ReplayPlaybackService.Instance?.SwitchFocus()); bx += 160f;
            _attachBtn = MakePill("Attach", "自由飞 F", bx, by, 124f, bh, () => ReplayPlaybackService.Instance?.ToggleAttach()); bx += 134f;
            _worldBtn = MakePill("World", "放置物: 跟随者", bx, by, 164f, bh, () => ReplayPlaybackService.Instance?.ToggleShowAllWorld()); bx += 174f;
            MakePill("Back5", "-5s", bx, by, 68f, bh, () => ReplayPlaybackService.Instance?.SeekRelative(-5000)); bx += 76f;
            MakePill("Fwd5", "+5s", bx, by, 68f, bh, () => ReplayPlaybackService.Instance?.SeekRelative(5000));

            Button exit = PeakWindowStyle.CreatePill(_bar, "Exit", "退出回放", 1334f, 98f, 202f, 34f, 17f);
            exit.onClick.AddListener(new UnityAction(() => ReplayPlaybackService.StopCurrentAndLeave()));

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
            TextMeshProUGUI t = NativeUiFactory.CreateLabel(_bar, name, text, size, color, false, align, false);
            NativeUiFactory.Place((RectTransform)t.transform, x, y, w, h);
            return t;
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
            if (Time.unscaledTime < _nextRefresh) return;
            _nextRefresh = Time.unscaledTime + 0.1f;

            ReplayPlaybackService svc = ReplayPlaybackService.Instance;
            if (svc == null || svc.Meta == null) return;

            _suppressCallback = true;
            _slider.SetValueWithoutNotify(svc.LengthMs > 0 ? Mathf.Clamp01((float)svc.ElapsedMs / svc.LengthMs) : 0f);
            _suppressCallback = false;

            string p1 = TrackName(0), p2 = TrackName(1);
            string title = "PCSR 回放 · " + p1 + " vs " + p2 + "   <color=#9EA8B8>" + svc.Meta.InviteCode + " · 种子 " + svc.Meta.Seed + "</color>";
            if (_titleLabel.text != title) _titleLabel.text = title;
            string timeText = FormatMs(svc.ElapsedMs) + " / " + FormatMs(svc.LengthMs);
            if (_timeLabel.text != timeText) _timeLabel.text = timeText;

            PeakWindowStyle.SetPillText(_playBtn, svc.Paused ? "播放" : "暂停");
            for (int i = 0; i < _speedBtns.Length; i++)
                PeakWindowStyle.SetPillSelected(_speedBtns[i], svc.SpeedLabel == SpeedLabelOf(i));
            PeakWindowStyle.SetPillText(_focusBtn, "跟随: " + (svc.FocusIndex == 0 ? p1 : p2));
            PeakWindowStyle.SetPillText(_attachBtn, svc.Attached ? "附着中 F" : "自由飞 F");
            PeakWindowStyle.SetPillText(_worldBtn, svc.ShowAllWorld ? "放置物: 双方" : "放置物: 跟随者");
            string fp = svc.Attached && svc.Tracks.Count > 0 ? FormatMs((long)(svc.Tracks[Mathf.Clamp(svc.FocusIndex, 0, svc.Tracks.Count - 1)].TotalMs)) : "";
            string focusText = "当前视角: " + (svc.FocusIndex == 0 ? p1 : p2) + (svc.Attached ? (string.IsNullOrEmpty(fp) ? "" : " (完赛 " + fp + ")") : " · 自由飞行视角");
            if (_focusLabel.text != focusText) _focusLabel.text = focusText;
        }

        private static string TrackName(int idx)
        {
            ReplayPlaybackService svc = ReplayPlaybackService.Instance;
            if (svc == null || idx < 0 || idx >= svc.Tracks.Count) return "-";
            string n = svc.Tracks[idx].PlayerName;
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
