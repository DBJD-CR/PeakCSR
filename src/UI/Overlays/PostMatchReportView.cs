using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 赛后战报宿主: 负责窗口壳、底部操作按钮与 ELO 补间节奏; 卡片内容由 MatchReportCard 统一渲染
    public sealed class PostMatchReportView : MonoBehaviour
    {
        private const float EloAnimSeconds = 1.35f;

        public static PostMatchReportView Instance { get; private set; }
        public static CsrPostMatchData LastPostMatch
        {
            get { return PostMatchSnapshotStore.Last; }
            set { PostMatchSnapshotStore.Last = value; }
        }

        private RectTransform _root;
        private PeakWindowStyle.WindowParts _window;
        private MatchReportCard _card;
        private bool _open;
        private CsrPostMatchData _data;

        private float _eloAnimStart;
        private float _eloAnimFrom;
        private float _eloAnimTo;

        public bool IsOpen { get { return _open; } }

        private void Awake()
        {
            Instance = this;
            EventBus.OnAuthoritativeEloApplied += OnAuthoritativeElo;
            EventBus.OnPostMatchRepaint += RepaintFromData;
            EventBus.OnPostMatchSplitsRepaint += RepaintSplits;
            CsrLoc.OnLanguageChanged += OnLanguageChanged;
        }

        private void OnDestroy()
        {
            EventBus.OnAuthoritativeEloApplied -= OnAuthoritativeElo;
            EventBus.OnPostMatchRepaint -= RepaintFromData;
            EventBus.OnPostMatchSplitsRepaint -= RepaintSplits;
            CsrLoc.OnLanguageChanged -= OnLanguageChanged;
            if (_open) ClosePostMatch();
            if (ReferenceEquals(Instance, this)) Instance = null;
        }

        private void OnLanguageChanged()
        {
            LocalizedTextBinder.RefreshAll();
            if (_open && _data != null) RenderFull(false);
        }

        private void OnAuthoritativeElo(int authElo)
        {
            if (!_open || _data == null || authElo <= 0) return;
            if (_data.CloudSettled && _data.AuthNewElo == authElo) return;

            if (!_data.IsVoid)
            {
                int expectedLow = Mathf.Min(_data.OldElo, _data.NewElo);
                int expectedHigh = Mathf.Max(_data.OldElo, _data.NewElo);
                bool drifted = authElo < expectedLow || authElo > expectedHigh;
                if (drifted)
                {
                    PcsrLog.LogWarning("[PeakCSR] 云端权威分 " + authElo + " 落在本局区间 "
                        + _data.OldElo + ".." + _data.NewElo + " 之外，判定为算分基点漂移，按云端权威分修正战报。");
                }
                _data.LocalEstimateNewElo = _data.NewElo;
                _data.CloudDrift = drifted;
                _data.NewElo = authElo;
                _data.TotalDelta = authElo - _data.OldElo;
                _data.NewTier = TierCatalog.GetTierName(authElo);
            }
            _data.CloudSettled = true;
            _data.AuthNewElo = authElo;
            RenderFull(true);
        }

        public static void RepaintFromData()
        {
            PostMatchReportView inst = Instance;
            if (inst == null || !inst._open || inst._data == null) return;
            inst.RenderFull(true);
        }

        public static void RepaintSplits()
        {
            PostMatchReportView inst = Instance;
            if (inst == null || !inst._open || inst._data == null) return;
            if (inst._card != null) inst._card.RenderSplitsOnly(inst._data);
        }

        private void Update()
        {
            if (!_open) return;
            if (_card != null && _data != null)
                _card.TickAnimation(_data, _eloAnimStart, _eloAnimFrom, _eloAnimTo, EloAnimSeconds);

            // 避免每帧重抢窗口层级的 ModalGuard 栈, 只在打开时登记; 光标保持由 PcsrCursorUnlockHelper 每帧维护
            if (Time.frameCount % 10 == 0) PcsrCursorUnlockHelper.SetNativeWindowCursorFlag(true);

            if (Input.GetKeyDown(KeyCode.Escape) && !PeakCsrPrompt.IsOpen
                && Time.frameCount > PcsrInputFocusGuard.LastInputEscapeFrame + 1)
            {
                ChatInputEscapeCapture.SuppressNextEscape();
                ClosePostMatch();
            }
        }

        public static bool ShowPostMatchWindow()
        {
            if (LastPostMatch == null)
            {
                PcsrLog.LogWarning("[PeakCSR] 战报快照为空，跳过展示。");
                return false;
            }
            if (Instance == null)
            {
                GameObject go = new GameObject("PeakCSR_PostMatchReport");
                DontDestroyOnLoad(go);
                go.AddComponent<PostMatchReportView>();
            }
            if (Instance == null) return false;
            Instance.ShowPostMatch(LastPostMatch);
            return Instance._open;
        }

        public void ShowPostMatch(CsrPostMatchData data)
        {
            if (data == null) return;
            UiKit.EnsureEventSystem();
            NativeUiFactory.GetCanvas();
            if (_root == null) BuildUi();
            if (_root == null || _card == null) return;

            if (!ReferenceEquals(data, _data) && !data.CloudSettled)
            {
                data.AuthNewElo = 0;
            }
            _data = data;

            bool wasOpen = _open;
            _root.gameObject.SetActive(true);
            _root.SetAsLastSibling();
            _open = true;
            if (!wasOpen)
            {
                ModalGuard.Opened();
                PcsrCursorKeepAliveDriver.EnsureCreated();
                PcsrCursorUnlockHelper.Acquire();
            }
            else
            {
                PcsrCursorUnlockHelper.Unlock();
            }
            PcsrSfxUi.Opened(wasOpen);
            NativeUiFactory.EnsureCanvasAlive();
            NativeUiFactory.EnsureTopMost();

            RenderFull(true);
        }

        private void RenderFull(bool animate)
        {
            if (_card == null || _data == null) return;
            _eloAnimFrom = _data.OldElo;
            _eloAnimTo = _data.NewElo;
            _eloAnimStart = Time.unscaledTime;
            _card.Render(_data, "local", "", animate, _eloAnimStart, _eloAnimFrom, _eloAnimTo);
        }

        public void PrewarmUi()
        {
            if (_root == null) BuildUi();
            if (_root != null && _root.gameObject.activeSelf) _root.gameObject.SetActive(false);
        }

        private void BuildUi()
        {
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) return;

            GameObject rootGo = new GameObject("PcsrPostRoot", typeof(RectTransform));
            rootGo.transform.SetParent(canvas.transform, false);
            _root = (RectTransform)rootGo.transform;
            _root.anchorMin = Vector2.zero;
            _root.anchorMax = Vector2.one;
            _root.offsetMin = Vector2.zero;
            _root.offsetMax = Vector2.zero;

            PeakWindowStyle.CreateBackdrop(_root, "PostBackdrop");

            _window = PeakWindowStyle.CreateWindow(_root, "PcsrPost", MatchReportCard.WindowWidth, MatchReportCard.WindowHeight,
                MatchReportCard.TitleBarHeight, CsrLoc.T("app.brand"), "");
            RectTransform titleRt = _window.Title != null ? _window.Title.transform as RectTransform : null;
            if (titleRt != null && _window.Title != null)
            {
                LocalizedTextBinder.Bind(_window.Title, "app.brand");
                NativeUiFactory.Place(titleRt, 30f, 0f, MatchReportCard.WindowWidth - 200f, MatchReportCard.TitleBarHeight);
                _window.Title.textWrappingMode = TextWrappingModes.NoWrap;
                _window.Title.overflowMode = TextOverflowModes.Overflow;
            }

            RectTransform body = _window.Body;
            _card = new MatchReportCard(body);

            Button closeBtn = PeakWindowStyle.CreatePill(body, "PostClose", CsrLoc.T("post.btn.close"), 250f, MatchReportCard.FooterButtonY, 240f, MatchReportCard.FooterButtonHeight, 18f);
            Button menuBtn = PeakWindowStyle.CreatePill(body, "PostMenu", CsrLoc.T("post.btn.menu"), 510f, MatchReportCard.FooterButtonY, 240f, MatchReportCard.FooterButtonHeight, 18f);
            Button rematchBtn = PeakWindowStyle.CreatePill(body, "PostRematch", CsrLoc.T("post.btn.rematch"), 770f, MatchReportCard.FooterButtonY, 260f, MatchReportCard.FooterButtonHeight, 18f);
            closeBtn.onClick.AddListener(new UnityAction(ClosePostMatch));
            menuBtn.onClick.AddListener(new UnityAction(OnPostMenuClicked));
            rematchBtn.onClick.AddListener(new UnityAction(OnPostRematchClicked));
            LocalizedTextBinder.BindPill(closeBtn, "post.btn.close");
            LocalizedTextBinder.BindPill(menuBtn, "post.btn.menu");
            LocalizedTextBinder.BindPill(rematchBtn, "post.btn.rematch");

            _root.gameObject.SetActive(false);
        }

        private void OnPostRematchClicked()
        {
            ClosePostMatch();
            MatchTeardownService.EnsureInitialized();
            MatchTeardownService.ReturnToMainMenu(true);
        }

        private void OnPostMenuClicked()
        {
            ClosePostMatch();
            MatchTeardownService.EnsureInitialized();
            MatchTeardownService.ReturnToMainMenu(false);
        }

        public void ClosePostMatch()
        {
            bool wasOpen = _open;
            if (_root != null) _root.gameObject.SetActive(false);
            _open = false;
            if (wasOpen)
            {
                ModalGuard.Closed();
                PcsrCursorUnlockHelper.RestoreAfterClose();
            }
            PcsrSfxUi.Closed(wasOpen);
        }
    }
}
