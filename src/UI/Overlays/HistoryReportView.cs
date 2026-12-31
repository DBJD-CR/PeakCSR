using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 历史战报回看宿主: 数据层走 本地归档 -> 云端分段 -> 历史行降级; 渲染与结算战报完全共用 MatchReportCard
    public sealed class HistoryReportView : MonoBehaviour
    {
        private static HistoryReportView _instance;

        private RectTransform _root;
        private PeakWindowStyle.WindowParts _window;
        private MatchReportCard _card;
        private bool _open;
        private CsrPostMatchData _data;
        private string _sourceKey = "history";
        private CsrHistoryEntry _entry;
        private int _requestToken;
        private bool _modalRegistered;
        private bool _cursorOverrideActive;

        public static void Show(CsrHistoryEntry entry)
        {
            if (entry == null) return;
            if (_instance == null)
            {
                GameObject go = new GameObject("PeakCSR_HistoryReport");
                DontDestroyOnLoad(go);
                go.AddComponent<HistoryReportView>();
            }
            if (_instance != null) _instance.OpenInternal(entry);
        }

        private void Awake()
        {
            _instance = this;
            CsrLoc.OnLanguageChanged += OnLanguageChanged;
        }

        private void OnDestroy()
        {
            CsrLoc.OnLanguageChanged -= OnLanguageChanged;
            ReleaseWindowLocks();
            if (ReferenceEquals(_instance, this)) _instance = null;
        }

        private void OnLanguageChanged()
        {
            LocalizedTextBinder.RefreshAll();
            if (_open && _data != null) Render(_data, _sourceKey);
        }

        private void OpenInternal(CsrHistoryEntry entry)
        {
            UiKit.EnsureEventSystem();
            NativeUiFactory.GetCanvas();
            if (_root == null) BuildUi();
            if (_root == null || _card == null) return;

            bool wasOpen = _open;
            _root.gameObject.SetActive(true);
            _root.SetAsLastSibling();
            _open = true;
            if (!wasOpen && !_modalRegistered)
            {
                ModalGuard.Opened();
                _modalRegistered = true;
            }
            SyncCursorSupportForScene(true);
            PcsrSfxUi.Opened(wasOpen);
            NativeUiFactory.EnsureCanvasAlive();
            NativeUiFactory.EnsureTopMost();

            _entry = entry;
            _data = PostMatchReportBuilder.BuildReportFromHistory(entry);
            Render(_data, "history");

            int token = ++_requestToken;
            LadderSyncService svc = LadderSyncService.Instance;
            if (svc != null)
            {
                svc.RequestReportDetail(entry, delegate (CsrPostMatchData data, string source)
                {
                    if (!_open || data == null) return;
                    if (token != _requestToken) return;
                    if (!string.Equals(data.InviteCode, entry.InviteCode, System.StringComparison.Ordinal)
                        || data.Seed != entry.Seed) return;
                    _data = data;
                    Render(data, source);
                });
            }
        }

        private void ReleaseWindowLocks()
        {
            if (_cursorOverrideActive)
            {
                _cursorOverrideActive = false;
                PcsrCursorUnlockHelper.RestoreAfterClose();
            }
            if (_modalRegistered)
            {
                _modalRegistered = false;
                ModalGuard.Closed();
            }
        }

        private void SyncCursorSupportForScene(bool forceUnlock)
        {
            bool want = PcsrCursorUnlockHelper.NeedsInSceneCursorSupport();
            if (want && !_cursorOverrideActive)
            {
                _cursorOverrideActive = true;
                PcsrCursorKeepAliveDriver.EnsureCreated();
                PcsrCursorUnlockHelper.Acquire();
            }
            else if (!want && _cursorOverrideActive)
            {
                // 主界面/大厅本身光标自由, 只清标记不主动锁回光标
                _cursorOverrideActive = false;
                PcsrCursorUnlockHelper.Release();
            }
            else if (want)
            {
                PcsrCursorUnlockHelper.SetNativeWindowCursorFlag(true);
                if (forceUnlock) PcsrCursorUnlockHelper.Unlock();
            }
        }

        private void Close()
        {
            bool wasOpen = _open;
            if (_root != null) _root.gameObject.SetActive(false);
            _open = false;
            ReleaseWindowLocks();
            PcsrSfxUi.Closed(wasOpen);
            _requestToken++;
        }

        private void Update()
        {
            if (!_open) return;
            SyncCursorSupportForScene(false);
            if (Input.GetKeyDown(KeyCode.Escape) && !PeakCsrPrompt.IsOpen
                && Time.frameCount > PcsrInputFocusGuard.LastInputEscapeFrame + 1)
            {
                ChatInputEscapeCapture.SuppressNextEscape();
                Close();
            }
        }

        private void Render(CsrPostMatchData d, string source)
        {
            // 归档对手名缺失或为占位串时回退历史行里的真实昵称 (保持旧回看行为不退化)
            if (d != null && _entry != null)
            {
                if (string.IsNullOrEmpty(d.OpponentName) || d.OpponentName == "Opponent" || d.OpponentName == "Player")
                {
                    if (!string.IsNullOrEmpty(_entry.OpponentName)) d.OpponentName = _entry.OpponentName;
                }
            }
            _sourceKey = string.IsNullOrEmpty(source) ? "history" : source;
            _card.Render(d, _sourceKey, SettledAtText(d), false, Time.unscaledTime, d.OldElo, d.NewElo);
        }

        private string SettledAtText(CsrPostMatchData d)
        {
            long ms = _entry != null ? _entry.SettledAtMs : 0L;
            if (ms <= 0 && d != null) ms = d.CreatedAtMs;
            if (ms <= 0) return "";
            try
            {
                System.DateTimeOffset t = System.DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
                return CsrLoc.T("report.settled_at", t.ToString("yyyy-MM-dd HH:mm"));
            }
            catch { return ""; }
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

            GameObject rootGo = new GameObject("PcsrHistoryReportRoot", typeof(RectTransform));
            rootGo.transform.SetParent(canvas.transform, false);
            _root = (RectTransform)rootGo.transform;
            _root.anchorMin = Vector2.zero;
            _root.anchorMax = Vector2.one;
            _root.offsetMin = Vector2.zero;
            _root.offsetMax = Vector2.zero;

            PeakWindowStyle.CreateBackdrop(_root, "ReportBackdrop");

            _window = PeakWindowStyle.CreateWindow(_root, "PcsrReport", MatchReportCard.WindowWidth, MatchReportCard.WindowHeight,
                MatchReportCard.TitleBarHeight, CsrLoc.T("report.window.title"), "");
            RectTransform titleRt = _window.Title != null ? _window.Title.transform as RectTransform : null;
            if (titleRt != null && _window.Title != null)
            {
                LocalizedTextBinder.Bind(_window.Title, "report.window.title");
                NativeUiFactory.Place(titleRt, 30f, 0f, MatchReportCard.WindowWidth - 200f, MatchReportCard.TitleBarHeight);
                _window.Title.textWrappingMode = TextWrappingModes.NoWrap;
                _window.Title.overflowMode = TextOverflowModes.Overflow;
            }

            Button closeX = PeakWindowStyle.CreatePill(_window.TitleBar, "ReportCloseX", "X",
                MatchReportCard.WindowWidth - 14f - 72f, 20f, 48f, 42f, 24f);
            UiKit.TintOnBar(closeX);
            closeX.onClick.AddListener(new UnityAction(Close));

            RectTransform body = _window.Body;
            _card = new MatchReportCard(body);

            Button closeBtn = PeakWindowStyle.CreatePill(body, "ReportCloseBottom", CsrLoc.T("post.btn.close"),
                (MatchReportCard.WindowWidth - 240f) / 2f + 125f, MatchReportCard.FooterButtonY, 240f, MatchReportCard.FooterButtonHeight, 18f);
            closeBtn.onClick.AddListener(new UnityAction(Close));
            LocalizedTextBinder.BindPill(closeBtn, "post.btn.close");

            Button replayBtn = PeakWindowStyle.CreatePill(body, "ReportWatchReplay",
                CsrLoc.T("report.watch_replay"),
                (MatchReportCard.WindowWidth - 240f) / 2f - 245f, MatchReportCard.FooterButtonY, 240f, MatchReportCard.FooterButtonHeight, 18f);
            LocalizedTextBinder.BindPill(replayBtn, "report.watch_replay");
            PeakWindowStyle.SetPillSelected(replayBtn, true);
            replayBtn.onClick.AddListener(new UnityAction(() =>
            {
                try
                {
                    if (_entry == null) return;
                    string code = (_entry.InviteCode ?? "").Trim().ToUpperInvariant();
                    string matchKey = !string.IsNullOrEmpty(_entry.MatchKey) ? _entry.MatchKey : (code + "|" + _entry.Seed);
                    // 只有本地已有完整双人包才直接本地播放; 半轨走下载页补齐第二人视角
                    if (ReplayLocalLibrary.HasCompleteLocal(matchKey))
                    {
                        ReplayLocalLibrary.Entry local = ReplayLocalLibrary.Find(matchKey);
                        ReplayPackage pkg = ReplayPackage.DeserializeFileBytes(System.IO.File.ReadAllBytes(local.FullPath));
                        Close();
                        if (PcsrMenuWindow.Instance != null && PcsrMenuWindow.Instance.IsOpen) PcsrMenuWindow.Instance.Close();
                        ReplayPlaybackService.StartReplay(pkg);
                        if (!string.IsNullOrEmpty(ReplayPlaybackService.LastLaunchError))
                            PcsrLog.LogWarning("[PeakCSR] 回放启动未成功: " + ReplayPlaybackService.LastLaunchError);
                        return;
                    }
                    ReplayLibraryView.ShowWindow(matchKey);
                }
                catch (System.Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 观看 3D 回放按钮异常: " + ex.Message);
                    try { ReplayLibraryView.ShowWindow(_entry != null ? _entry.MatchKey : ""); } catch { }
                }
            }));

            _root.gameObject.SetActive(false);
        }
    }
}
