using System;
using System.Collections.Generic;
using System.IO;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 回放库窗口: 结构化分区布局
    // [顶部分段 Tab + 右侧快捷按钮] -> [左卡: 搜索与编号 | 右卡: 导入与分享] -> [带表头圆角列表] -> [底部状态与统计栏]
    public sealed class ReplayLibraryView : MonoBehaviour
    {
        private static ReplayLibraryView _instance;

        private const float WinW = 1280f;
        private const float WinH = 920f;
        private const float TitleBarH = 80f;
        private const float CardH = 76f;
        private const float CardGap = 8f;

        private RectTransform _root;
        private PeakWindowStyle.WindowParts _window;
        private bool _built;
        private bool _open;
        private int _tab; // 0 全服, 1 本地

        private TMP_InputField _searchInput, _matchKeyInput, _filePathInput;
        private TextMeshProUGUI _statusLabel, _summaryLabel;
        private Button _tabServerBtn, _tabLocalBtn, _btnRefresh, _btnHelp, _btnUploadNow;
        private Button _btnSearch, _btnByKey, _btnImportPath, _btnImportDir, _btnOpenImport, _btnOpenExport;

        private PcsrScrollList _list;
        private TextMeshProUGUI _lblEmpty, _lblEmptySub;
        private readonly List<RowModel> _items = new List<RowModel>();
        private readonly List<RowWidgets> _pool = new List<RowWidgets>();
        private int _downloadSeq;
        private string _localFilter = "";


        private string _lastStatusText = "";
        private bool _lastStatusError;

        private sealed class RowModel
        {
            public ReplayServerClient.RemoteEntry Remote;
            public ReplayLocalLibrary.Entry Local;
            public string DisplayTitle;
            public string CachedSub;
            public Color AccentColor;
            public bool IsRemote => Remote != null;

            public string Title => !string.IsNullOrEmpty(DisplayTitle)
                ? DisplayTitle
                : (IsRemote ? Remote.DisplayTitle : Local.DisplayTitle);
            public string Sub
            {
                get
                {
                    if (CachedSub != null) return CachedSub;
                    if (IsRemote)
                    {
                        string mode = Remote.Complete
                            ? CsrLoc.T("replay.lib.sub_full_2p")
                            : CsrLoc.T("replay.lib.sub_pov_only", Remote.TrackCount);
                        CachedSub = CsrLoc.T("replay.lib.sub_remote",
                            FormatMatchDate(Remote.SettledAtMs > 0 ? Remote.SettledAtMs : Remote.UpdatedAtMs),
                            Remote.Seed, mode, FormatMs(Remote.DurationMs), FormatMb(Remote.TotalBytes))
                            + "  ·  " + CsrLoc.T("replay.lib.downloads", Remote.Downloads);
                    }
                    else
                    {
                        string ownTag = Local.OwnRecording ? CsrLoc.T("replay.lib.sub_own_tag") : "";
                        long when = Local.MatchStartAtUnixMs > 0 ? Local.MatchStartAtUnixMs : Local.SavedAtUnixMs;
                        CachedSub = CsrLoc.T("replay.lib.sub_local",
                            FormatMatchDate(when), Local.Seed, Local.TrackCount, ownTag,
                            FormatMb(Local.SizeBytes), FormatMs(Local.DurationMs));
                    }
                    return CachedSub;
                }
            }
        }

        private sealed class RowWidgets
        {
            public GameObject RowCard;
            public Image CardBg, AccentBar;
            public TextMeshProUGUI Title, Sub;
            public Button BtnPlay, BtnMid, BtnRight, BtnDelete;
            public TextMeshProUGUI TxtPlay, TxtMid, TxtRight, TxtDelete;
            public Image ImgPlay, ImgMid, ImgRight, ImgDelete;
            public bool AppliedMidOn, AppliedRightOn, AppliedDeleteOn;
        }

        public static void ShowWindow(string presetMatchKey = null)
        {
            if (_instance == null)
            {
                GameObject go = new GameObject("PeakCSR_ReplayLibraryWindow");
                DontDestroyOnLoad(go);
                _instance = go.AddComponent<ReplayLibraryView>();
            }
            _instance.OpenInternal(presetMatchKey);
        }

        private void Awake()
        {
            _instance = this;
            CsrLoc.OnLanguageChanged += OnLanguageChanged;
        }

        private void OnLanguageChanged()
        {
            if (!_built || _root == null) return;
            LocalizedTextBinder.RefreshAll();
            RefreshStaticTexts();
            if (_window != null)
            {
                if (_window.Title != null) _window.Title.text = CsrLoc.T("replay.lib.window_title");
                if (_window.Subtitle != null) _window.Subtitle.text = CsrLoc.T("replay.lib.window_subtitle");
            }
            for (int i = 0; i < _items.Count; i++)
            {
                _items[i].CachedSub = null;
                _items[i].DisplayTitle = null;
            }
            FillList();
            SetStatus(CsrLoc.LocalizeStored(_lastStatusText), _lastStatusError);
        }

        private bool _cursorOverrideActive;

        private void OnDestroy()
        {
            CsrLoc.OnLanguageChanged -= OnLanguageChanged;
            if (ReferenceEquals(_instance, this)) _instance = null;
            if (_open) CloseInternal();
            else if (_cursorOverrideActive) { _cursorOverrideActive = false; PcsrCursorUnlockHelper.RestoreAfterClose(); }
        }

        private void SyncCursorSupportForScene()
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
                _cursorOverrideActive = false;
                PcsrCursorUnlockHelper.Release();
            }
            else if (want && _open)
            {
                PcsrCursorUnlockHelper.SetNativeWindowCursorFlag(true);
            }
        }

        private void OpenInternal(string presetMatchKey)
        {
            UiKit.EnsureEventSystem();
            NativeUiFactory.GetCanvas();
            if (!_built || _root == null) BuildUi();
            if (_root == null) return;

            bool wasOpen = _open;
            _open = true;
            _root.gameObject.SetActive(true);
            _root.SetAsLastSibling();
            PcsrSfxUi.Opened(wasOpen);
            NativeUiFactory.EnsureCanvasAlive();
            NativeUiFactory.EnsureTopMost();
            if (!wasOpen) ModalGuard.Opened();
            _cursorOverrideActive = false;
            SyncCursorSupportForScene();

            RefreshStaticTexts();
            ReplayUploadQueue.DrainNow();

            if (!string.IsNullOrEmpty(presetMatchKey))
            {
                string mk = presetMatchKey.Trim().ToUpperInvariant();
                if (_matchKeyInput != null) _matchKeyInput.text = mk;
                // 从战报「观看 3D 回放」带编号进入: 默认停在全服 Tab, 本地完整直接秒开, 否则在线拉取
                if (_tab != 0) SwitchTab(0);
                else RefreshServerList();

                if (ReplayLocalLibrary.HasCompleteLocal(mk))
                {
                    ReplayLocalLibrary.Entry local = ReplayLocalLibrary.Find(mk);
                    ReplayPackage pkg = LoadPackageFromEntry(local);
                    if (pkg != null)
                    {
                        CloseInternal();
                        if (PcsrMenuWindow.Instance != null && PcsrMenuWindow.Instance.IsOpen) PcsrMenuWindow.Instance.Close();
                        ReplayPlaybackService.StartReplay(pkg);
                        return;
                    }
                }
                DownloadThenOptionalPlay(new ReplayServerClient.RemoteEntry { MatchKey = mk, TotalBytes = 1024 * 1024 }, true);
            }
            else if (_tab == 0) RefreshServerList();
            else RebuildLocalRows();
        }

        public static void CloseWindow()
        {
            if (_instance != null) _instance.CloseInternal();
        }

        private void CloseInternal()
        {
            if (!_open) return;
            _open = false;
            if (_root != null) _root.gameObject.SetActive(false);
            ModalGuard.Closed();
            if (_cursorOverrideActive)
            {
                _cursorOverrideActive = false;
                PcsrCursorUnlockHelper.RestoreAfterClose();
            }
            PcsrSfxUi.Closed(true);
        }

        private float _nextNickRefreshAt;

        private void Update()
        {
            if (!_open) return;
            if (Time.unscaledTime >= _nextNickRefreshAt)
            {
                _nextNickRefreshAt = Time.unscaledTime + 2f;
                RefreshVisibleTitlesIfNicknameChanged();
            }
            SyncCursorSupportForScene();
            if (ModalGuard.AnyOpen) PcsrCursorUnlockHelper.KeepUnlocked();
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                if (PeakCsrPrompt.IsOpen) return;
                if (Time.frameCount <= PcsrInputFocusGuard.LastInputEscapeFrame + 1) return;
                ChatInputEscapeCapture.SuppressNextEscape();
                CloseInternal();
            }
        }

        private void RefreshStaticTexts()
        {
            SetButtonText(_tabServerBtn, CsrLoc.T("replay.lib.tab_server_full"));
            SetButtonText(_btnRefresh, CsrLoc.T("replay.lib.refresh"));
            SetButtonText(_btnHelp, CsrLoc.T("replay.lib.help"));
            SetButtonText(_btnSearch, CsrLoc.T("replay.lib.search"));
            SetButtonText(_btnByKey, CsrLoc.T("replay.lib.get_play"));
            SetButtonText(_btnImportPath, CsrLoc.T("replay.lib.import_file"));
            SetButtonText(_btnImportDir, CsrLoc.T("replay.lib.import_batch"));
            SetButtonText(_btnOpenImport, CsrLoc.T("replay.lib.open_import"));
            SetButtonText(_btnOpenExport, CsrLoc.T("replay.lib.open_export"));

            Transform body = _window.Body;
            SetLabelIfExists(body, "BoxServer/Heading", CsrLoc.T("replay.lib.box_server"));
            SetLabelIfExists(body, "BoxImport/Heading", CsrLoc.T("replay.lib.box_import"));
            TextMeshProUGUI importTip = body.Find("BoxImport/Tip")?.GetComponent<TextMeshProUGUI>();
            if (importTip != null) importTip.text = CsrLoc.T("replay.lib.import_tip");
            TextMeshProUGUI colHeadL = body.Find("ListHeaderCol")?.GetComponent<TextMeshProUGUI>();
            if (colHeadL != null) colHeadL.text = CsrLoc.T("replay.lib.col_main");
            TextMeshProUGUI colHeadR = body.Find("ListHeaderRight")?.GetComponent<TextMeshProUGUI>();
            if (colHeadR != null) colHeadR.text = CsrLoc.T("replay.lib.col_actions");

            SetPlaceholder(_searchInput, CsrLoc.T("replay.lib.ph_search"));
            ApplyLocalFilterPlaceholder();
            SetPlaceholder(_matchKeyInput, CsrLoc.T("replay.lib.ph_matchkey"));
            SetPlaceholder(_filePathInput, CsrLoc.T("replay.lib.ph_filepath"));
            RefreshTabsAndBadges();
        }

        public void PrewarmUi()
        {
            if (!_built || _root == null) BuildUi();
            // 用本地索引驱动一次本地列表填充 (不触发 DrainNow 上传队列和在线搜索请求)
            try { ReplayLocalLibrary.EnsureLoadedForUi(); } catch { }
            if (_root != null && _root.gameObject.activeSelf) _root.gameObject.SetActive(false);
        }

        private void BuildUi()
        {
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) return;

            GameObject rootGo = new GameObject("PCSR_ReplayLibraryRoot", typeof(RectTransform));
            rootGo.transform.SetParent(canvas.transform, false);
            _root = (RectTransform)rootGo.transform;
            _root.anchorMin = Vector2.zero;
            _root.anchorMax = Vector2.one;
            _root.offsetMin = Vector2.zero;
            _root.offsetMax = Vector2.zero;

            PeakWindowStyle.CreateBackdrop(_root, "Backdrop");
            _window = PeakWindowStyle.CreateWindow(
                _root, "ReplayLibWin", WinW, WinH, TitleBarH,
                CsrLoc.T("replay.lib.window_title"),
                CsrLoc.T("replay.lib.window_subtitle"));
            NativeUiFactory.Place((RectTransform)_window.Title.transform, 30f, 0f, 340f, TitleBarH);
            NativeUiFactory.Place((RectTransform)_window.Subtitle.transform, 380f, 0f, 360f, TitleBarH);
            _window.Subtitle.fontSize = 20f;
            LocalizedTextBinder.Bind(_window.Title, "replay.lib.window_title");
            LocalizedTextBinder.Bind(_window.Subtitle, "replay.lib.window_subtitle");

            Button closeX = PeakWindowStyle.CreatePill(_window.TitleBar, "CloseX", "X", WinW - 14f - 66f, 19f, 48f, 42f, 24f);
            UiKit.TintOnBar(closeX);
            closeX.onClick.AddListener(new UnityAction(CloseInternal));

            RectTransform body = _window.Body;

            // 1) 顶部: 左侧分段式 Tab 底托 + 右侧快捷操作
            Image segBg = PeakWindowStyle.CreateSurface(body, "TabSegmentBg", new Color(0.86f, 0.9f, 0.89f, 1f), 16);
            NativeUiFactory.Place((RectTransform)segBg.transform, 24f, 14f, 456f, 54f);

            _tabServerBtn = MakePill(segBg.rectTransform, "TabServer", CsrLoc.T("replay.lib.tab_server"), 6f, 7f, 218f, 40f, 18f, SwitchTabServer);
            _tabLocalBtn = MakePill(segBg.rectTransform, "TabLocal", CsrLoc.T("replay.lib.tab_local"), 232f, 7f, 218f, 40f, 18f, SwitchTabLocal);

            _btnUploadNow = MakePill(body, "BtnUploadQueue", "", WinW - 24f - 174f, 19f, 174f, 44f, 16f, OnUploadNowClicked);
            _btnRefresh = MakePill(body, "BtnRefresh", CsrLoc.T("replay.lib.refresh"), WinW - 24f - 174f - 12f - 140f, 19f, 140f, 44f, 17f, () => { if (_tab == 0) RefreshServerList(); else ApplyLocalSearch(); });
            _btnHelp = MakePill(body, "BtnReplayHelp", CsrLoc.T("replay.lib.help"), WinW - 24f - 174f - 12f - 140f - 12f - 124f, 19f, 124f, 44f, 17f, OnHelpClicked);
            SetButtonSelected(_btnHelp, false, PeakWindowStyle.PillIdle);

            // 2) 双卡片工具区: 左搜索/编号 (w=612), 右导入/分享 (w=602)
            float boxY = 82f, boxH = 168f, leftW = 612f, rightX = 24f + leftW + 18f, rightW = WinW - 24f - rightX;
            PeakWindowStyle.CreateBox(body, "BoxServer", CsrLoc.T("replay.lib.box_server"), 24f, boxY, leftW, boxH);

            _searchInput = MakeLabeledInput(body.Find("BoxServer"), "SearchInput", 22f, 52f, 448f, 44f, 256);
            _btnSearch = MakePill(body.Find("BoxServer"), "BtnSearch", "", 22f + 448f + 10f, 52f, 110f, 44f, 17f, RefreshServerList);

            _matchKeyInput = MakeLabeledInput(body.Find("BoxServer"), "MatchKeyInput", 22f, 110f, 388f, 44f, 64);
            _btnByKey = MakePill(body.Find("BoxServer"), "BtnByKey", "", 22f + 388f + 10f, 110f, 170f, 44f, 17f, DownloadByKeyInput);
            SetButtonSelected(_btnByKey, true, PeakWindowStyle.Positive);
            // 用 TMP onSubmit 提交回车: 输入法拼音组合态下的回车是上屏选词, TMP 不会触发 onSubmit, 不会误搜
            _searchInput.onSubmit.AddListener(OnSearchSubmit);
            _matchKeyInput.onSubmit.AddListener(OnMatchKeySubmit);

            PeakWindowStyle.CreateBox(body, "BoxImport", CsrLoc.T("replay.lib.box_import"), rightX, boxY, rightW, boxH);
            Transform boxImport = body.Find("BoxImport");
            TextMeshProUGUI tip = UiKit.CreateText(boxImport, "Tip", "", 13f, PeakWindowStyle.TextMuted, 22f, 44f, rightW - 44f, 20f);
            tip.name = "Tip";

            _filePathInput = MakeLabeledInput(boxImport, "FilePathInput", 22f, 68f, rightW - 44f - 122f, 42f, 512);
            _btnImportPath = MakePill(boxImport, "BtnImportPath", "", rightW - 22f - 112f, 68f, 112f, 42f, 16f, ImportSingleFile);
            SetButtonSelected(_btnImportPath, true, PeakWindowStyle.Pill);

            float auxY = 120f;
            _btnImportDir = MakePill(boxImport, "BtnImportDir", "", 22f, auxY, 214f, 34f, 14.5f, BatchImportFolder);
            SetButtonSelected(_btnImportDir, false, PeakWindowStyle.PillIdle);
            _btnOpenImport = MakePill(boxImport, "BtnOpenImportDir", "", 22f + 214f + 10f, auxY, 152f, 34f, 14.5f, () => OpenFolder(ReplayLocalLibrary.ImportDropDir, true));
            SetButtonSelected(_btnOpenImport, false, PeakWindowStyle.PillIdle);
            _btnOpenExport = MakePill(boxImport, "BtnOpenExportDir", "", 22f + 214f + 10f + 152f + 10f, auxY, rightW - 22f - (22f + 214f + 10f + 152f + 10f), 34f, 14.5f, () => OpenFolder(ReplayLocalLibrary.ExportDir, true));
            SetButtonSelected(_btnOpenExport, false, PeakWindowStyle.PillIdle);

            // 3) 带表头的圆角列表面板
            float listPanelY = boxY + boxH + 14f; // 264
            float listPanelH = 490f;
            PeakWindowStyle.CreateBox(body, "ListPanel", "", 24f, listPanelY, WinW - 48f, listPanelH);

            Image headerBg = PeakWindowStyle.CreateSurface(body, "ListHeaderBg", new Color(0.82f, 0.87f, 0.88f, 1f), 10);
            NativeUiFactory.Place((RectTransform)headerBg.transform, 34f, listPanelY + 10f, WinW - 68f, 32f);
            TextMeshProUGUI hl = UiKit.CreateText(headerBg.rectTransform, "ListHeaderCol", "", 13.5f, PeakWindowStyle.Heading, 18f, 5f, 820f, 22f);
            TextMeshProUGUI hr = UiKit.CreateText(body, "ListHeaderRight", "", 13.5f, PeakWindowStyle.Heading, WinW - 300f, listPanelY + 15f, 260f, 22f);
            hr.alignment = TextAlignmentOptions.Right;

            float listY = listPanelY + 50f;
            float listH = listPanelH - 60f;
            _list = PcsrScrollList.Create(body, "ReplayList", 34f, listY, WinW - 68f, listH, CardH, Mathf.CeilToInt(listH / (CardH + CardGap)) + 2, CardGap);
            _list.SetRowBinder(BuildRowWidgets);
            _list.SetClickHandler(idx => { });
            _list.SetScrollChangedHandler(FillVisibleRows);

            // 空状态居中提示 (标题 + 副说明)
            _lblEmpty = UiKit.CreateText(body, "EmptyTitle", "", 21f, PeakWindowStyle.Heading, 100f, listY + 130f, WinW - 200f, 34f);
            _lblEmpty.alignment = TextAlignmentOptions.Center;
            _lblEmptySub = UiKit.CreateText(body, "EmptySub", "", 15f, PeakWindowStyle.TextMuted, 100f, listY + 170f, WinW - 200f, 48f, true);
            _lblEmptySub.alignment = TextAlignmentOptions.Center;

            // 4) 底部独立状态栏与统计栏 (互不覆盖)
            PeakWindowStyle.CreateSeparator(body, "FooterLine", 26f, WinH - TitleBarH - 76f, WinW - 52f);
            _statusLabel = UiKit.CreateText(body, "StatusMsg", "", 13.5f, PeakWindowStyle.TextMuted, 28f, WinH - TitleBarH - 64f, 900f, 52f, true);
            _summaryLabel = UiKit.CreateTextRight(body, "Summary", "", 13.5f, PeakWindowStyle.TextMuted, WinW - 28f - 340f, WinH - TitleBarH - 58f, 340f, 28f);

            _built = true;
            RefreshStaticTexts();
            _root.gameObject.SetActive(false);
        }

        private void SetLabelIfExists(Transform parent, string name, string text)
        {
            Transform t = parent.Find(name);
            if (t != null)
            {
                TextMeshProUGUI tmp = t.GetComponent<TextMeshProUGUI>();
                if (tmp != null) tmp.text = text;
            }
        }

        private static void SetButtonText(Button b, string text)
        {
            if (b == null) return;
            PeakWindowStyle.SetPillText(b, text);
        }

        private static void SetButtonSelected(Button b, bool selected, Color? selectedColor = null)
        {
            PeakWindowStyle.SetPillSelected(b, selected, selectedColor);
        }

        private Button MakePill(Transform parent, string name, string text, float x, float y, float w, float h, float fontSize, Action onClick)
        {
            Button b = PeakWindowStyle.CreatePill(parent, name, text, x, y, w, h, fontSize);
            b.onClick.AddListener(new UnityAction(() => onClick()));
            return b;
        }

        private TMP_InputField MakeLabeledInput(Transform parent, string name, float x, float y, float w, float h, int limit)
        {
            TMP_InputField input = PeakWindowStyle.CreateInputField(parent, name, "", x, y, w, h, 16.5f);
            UiKit.ConfigurePlainInput(input, limit, false);
            input.text = "";
            BuildPlaceholder(input, "");
            return input;
        }

        private static void BuildPlaceholder(TMP_InputField input, string text)
        {
            GameObject go = new GameObject("PlaceholderHint", typeof(RectTransform));
            go.transform.SetParent(input.transform, false);
            TextMeshProUGUI ph = go.AddComponent<TextMeshProUGUI>();
            if (input.textComponent != null && input.textComponent.font != null) ph.font = input.textComponent.font;
            ph.fontSize = 15f;
            ph.color = new Color(0.52f, 0.57f, 0.63f, 0.85f);
            ph.text = text;
            ph.richText = false;
            ph.alignment = TextAlignmentOptions.MidlineLeft;
            ph.textWrappingMode = TextWrappingModes.NoWrap;
            ph.overflowMode = TextOverflowModes.Ellipsis;
            ph.raycastTarget = false;

            RectTransform rt = (RectTransform)go.transform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(16f, 0f);
            rt.offsetMax = new Vector2(-16f, 0f);

            input.placeholder = ph;
            // 放在输入文本下层渲染 (先绘制占位, 输入文字在上层覆盖)
            rt.SetSiblingIndex(0);
            ph.enabled = string.IsNullOrEmpty(input.text);
        }

        private static void SetPlaceholder(TMP_InputField input, string text)
        {
            if (input == null || input.placeholder == null) return;
            if (input.placeholder is TextMeshProUGUI ph) ph.text = text;
        }

        private void SwitchTabServer() => SwitchTab(0);
        private void SwitchTabLocal() => SwitchTab(1);

        private void SwitchTab(int tab)
        {
            _tab = tab;
            ApplyLocalFilterPlaceholder();
            RefreshTabsAndBadges();
            if (_tab == 0) RefreshServerList();
            else RebuildLocalRows();
        }

        private void ApplyLocalFilterPlaceholder()
        {
            if (_searchInput == null) return;
            SetPlaceholder(_searchInput, CsrLoc.T(_tab == 1
                ? "replay.lib.ph_local_filter"
                : "replay.lib.ph_search"));
        }

        private static string ExtractRoomQuery(string q)
        {
            q = (q ?? "").Trim();
            if (q.Length == 0) return "";
            string roomPart = q.Contains("|") ? q.Split('|')[0] : q;
            // 房号为 2~16 位纯字母数字, 且不含完整 17 位纯数字 SteamID
            if (roomPart.Length < 2 || roomPart.Length > 16) return "";
            bool allDigit = true, allAlnum = true;
            for (int i = 0; i < roomPart.Length; i++)
            {
                char c = roomPart[i];
                bool digit = c >= '0' && c <= '9';
                bool alnum = digit || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
                if (!digit) allDigit = false;
                if (!alnum) allAlnum = false;
            }
            if (allDigit && roomPart.Length >= 10) return "";
            return allAlnum ? roomPart.ToUpperInvariant() : "";
        }

        private void ApplyLocalSearch()
        {
            _localFilter = _searchInput != null && _searchInput.text != null ? _searchInput.text.Trim() : "";
            RebuildLocalRows();
            int n = _items.Count;
            if (!string.IsNullOrEmpty(_localFilter))
            {
                SetStatus(CsrLoc.T("replay.lib.search_local_hint", _localFilter, n), false);
                FillList();
            }
            else
            {
                FillList();
            }
        }

        private void RefreshTabsAndBadges()
        {
            if (_tabServerBtn == null || _tabLocalBtn == null) return;
            SetButtonSelected(_tabServerBtn, _tab == 0, PeakWindowStyle.Pill);
            SetButtonSelected(_tabLocalBtn, _tab == 1, PeakWindowStyle.Pill);
            // 未选中的 Tab 用柔和灰白底色区分选中态
            Image imgL = _tabLocalBtn.GetComponent<Image>();
            if (imgL != null && _tab != 1) imgL.color = new Color(0.78f, 0.82f, 0.82f, 1f);
            Image imgS = _tabServerBtn.GetComponent<Image>();
            if (imgS != null && _tab != 0) imgS.color = new Color(0.78f, 0.82f, 0.82f, 1f);

            int pending = ReplayUploadQueue.PendingCount;
            SetButtonText(_btnUploadNow, pending > 0
                ? CsrLoc.T("replay.lib.upload_btn_count", pending)
                : CsrLoc.T("replay.lib.upload_btn"));
            int localCount = ReplayLocalLibrary.Items.Count;
            SetButtonText(_tabLocalBtn, CsrLoc.T("replay.lib.tab_local_count", localCount));
        }

        private void OnSearchSubmit(string _)
        {
            if (!_open || PeakCsrPrompt.IsOpen) return;
            if (_tab == 1) ApplyLocalSearch();
            else RefreshServerList();
        }

        private void OnMatchKeySubmit(string _)
        {
            if (!_open || PeakCsrPrompt.IsOpen) return;
            DownloadByKeyInput();
        }

        private void RefreshServerList()
        {
            string q = _searchInput != null && _searchInput.text != null ? _searchInput.text.Trim() : "";
            bool isSteamId = q.Length == 17 && ulong.TryParse(q, out _);
            string roomQuery = isSteamId ? "" : ExtractRoomQuery(q);
            SetStatus(CsrLoc.T("replay.lib.loading_server"), false);
            int seq = ++_downloadSeq;
            if (isSteamId || roomQuery.Length > 0 || q.Length == 0)
            {
                FetchServerListWithCandidates(seq, q, isSteamId ? q : "", null, roomQuery);
            }
            else
            {
                // 先解析 PCSR 昵称 -> 候选 SteamId (并查 Steam 名模糊匹配兜底), 再查回放列表
                StartCoroutine(ReplayServerClient.ResolvePlayerSteamIds(q, ids =>
                {
                    FetchServerListWithCandidates(seq, q, "", ids, "");
                }));
            }
        }

        private void FetchServerListWithCandidates(int seq, string rawQuery, string steamFilter, List<string> candidateSteamIds, string roomQuery)
        {
            StartCoroutine(ReplayServerClient.FetchList(steamFilter, roomQuery.Length > 0 ? "" : (steamFilter.Length == 0 ? rawQuery : ""), 80, (ok, list, err) =>
            {
                if (!_open || _tab != 0 || seq != _downloadSeq) return;
                if (!ok)
                {
                    SetStatus(CsrLoc.T("replay.lib.load_fail", err), true);
                    return;
                }
                _items.Clear();
                if (list != null)
                    foreach (var r in list) _items.Add(BuildRemoteRowModel(r));
                FillList();
                if (!string.IsNullOrEmpty(roomQuery))
                    SetStatus(CsrLoc.T("replay.lib.search_room_hint", roomQuery) + (list == null || list.Count == 0 ? " · " + CsrLoc.T("replay.lib.loaded_empty") : " · " + CsrLoc.T("replay.lib.loaded_count", list.Count)), false);
                else
                    SetStatus(list == null || list.Count == 0
                        ? CsrLoc.T("replay.lib.loaded_empty")
                        : CsrLoc.T("replay.lib.loaded_count", list.Count), false);
            }, candidateSteamIds, roomQuery));
        }

        private void RebuildLocalRows()
        {
            _items.Clear();
            string filter = (_localFilter ?? "").Trim();
            string filterRoom = filter.Contains("|") ? filter.Split('|')[0].Trim() : filter;
            foreach (var e in ReplayLocalLibrary.Items)
            {
                if (!string.IsNullOrEmpty(filter))
                {
                    string mk = e.MatchKey ?? "";
                    string inv = (e.Player1SteamId != null ? mk.Split('|')[0] : "");
                    if (mk.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0
                        && inv.IndexOf(filterRoom, StringComparison.OrdinalIgnoreCase) < 0
                        && (e.Player1Name ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0
                        && (e.Player2Name ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                }
                _items.Add(BuildLocalRowModel(e));
            }
            if (_lblEmpty != null && _tab == 1 && _items.Count == 0 && !string.IsNullOrEmpty(filter))
                _lblEmpty.text = CsrLoc.T("replay.lib.empty_local_filter");
            if (_open && _tab == 1) FillList();
            RefreshTabsAndBadges();
        }

        private static string DisplayNameOf(string steamId, string rawName)
        {
            string nick = PcsrDisplayName.Lookup(steamId);
            if (string.IsNullOrEmpty(nick))
            {
                HudAlias.EnsureNickname(steamId);
                nick = PcsrDisplayName.Lookup(steamId);
            }
            return string.IsNullOrEmpty(nick) ? (rawName ?? "") : nick;
        }

        // 单轨半轨未收到第二人上传时显示「某某（单人视角）」，不再拼无意义的 "vs ?"
        private static string PairTitle(string id1, string name1, string id2, string name2, string fallback, bool complete)
        {
            string a = DisplayNameOf(id1, name1);
            string b = DisplayNameOf(id2, name2);
            if (!complete || string.IsNullOrEmpty(b))
            {
                if (string.IsNullOrEmpty(a)) a = !string.IsNullOrEmpty(b) ? b : (fallback ?? "");
                if (!string.IsNullOrEmpty(a)) return CsrLoc.T("replay.lib.solo_pov_title", a);
                return fallback ?? "";
            }
            if (string.IsNullOrEmpty(a)) a = "?";
            return a + " vs " + b;
        }

        private static string ModeTagSuffix(int format, int ascent, int playstyle)
        {
            string fmt = format == (int)PcsrRuleFormat.BiomeSprint ? CsrLoc.T("format.short.sprint")
                : format == (int)PcsrRuleFormat.HardcoreAscent4 ? CsrLoc.T("format.short.hardcore")
                : CsrLoc.T("format.short.standard");
            string ps = playstyle == (int)PcsrPlaystyle.PureBody ? CsrLoc.T("playstyle.short.purebody") : CsrLoc.T("playstyle.standard");
            return ps + " · " + fmt + " · " + MatchNaming.GetAscentShortName(ascent);
        }

        private static string RoomCodeOf(string matchKey, string inviteCode)
        {
            string code = (inviteCode ?? "").Trim();
            if (string.IsNullOrEmpty(code) && !string.IsNullOrEmpty(matchKey))
            {
                int bar = matchKey.IndexOf('|');
                code = (bar > 0 ? matchKey.Substring(0, bar) : matchKey).Trim();
            }
            return code.ToUpperInvariant();
        }

        private static string RoomTagPrefix(string matchKey, string inviteCode)
        {
            string code = RoomCodeOf(matchKey, inviteCode);
            return string.IsNullOrEmpty(code) ? "" : CsrLoc.T("replay.lib.room_tag", code);
        }

        private static string BuildRowTitleText(RowModel m)
        {
            if (m.IsRemote)
                return RoomTagPrefix(m.Remote.MatchKey, m.Remote.InviteCode)
                    + PairTitle(m.Remote.Player1SteamId, m.Remote.Player1Name, m.Remote.Player2SteamId, m.Remote.Player2Name, m.Remote.DisplayTitle, m.Remote.Complete)
                    + "   ·   " + ModeTagSuffix(m.Remote.Format, m.Remote.Ascent, m.Remote.Playstyle)
                    + ExtraTagSuffix(m.Remote.BiomeCode, m.Remote.EndReason, m.Remote.LevelIndex, m.Remote.Route, m.Remote.IsVoid, m.Remote.MatchKey, m.Remote.InviteCode, m.Remote.Seed);
            string mk = m.Local.MatchKey;
            return RoomTagPrefix(mk, null)
                + PairTitle(m.Local.Player1SteamId, m.Local.Player1Name, m.Local.Player2SteamId, m.Local.Player2Name, m.Local.DisplayTitle, m.Local.TrackCount >= 2)
                + "   ·   " + ModeTagSuffix(m.Local.Format, m.Local.Ascent, m.Local.Playstyle)
                + ExtraTagSuffix(m.Local.BiomeCode, m.Local.EndReason, m.Local.LevelIndex, m.Local.Route, m.Local.IsVoid, mk, null, m.Local.Seed);
        }

        // 标题尾部追加「群系路线签名 · 结束原因」: 旧包没有 bio/er 字段时回退本地战报归档或地图槽位签名
        private static string ExtraTagSuffix(string bioCode, string endReason, int levelIndex, int route, bool isVoid, string matchKey, string inviteCode, int seed)
        {
            string code = (inviteCode ?? "").Trim();
            if (string.IsNullOrEmpty(code) && !string.IsNullOrEmpty(matchKey))
            {
                int bar = matchKey.IndexOf('|');
                code = bar > 0 ? matchKey.Substring(0, bar) : matchKey;
            }
            bool hasArchive = false;
            CsrPostMatchData archiveData = null;
            if (LocalReportArchive.Instance != null && code.Length > 0 && seed != 0)
            {
                CsrReportLookup lk = LocalReportArchive.Instance.TryFind(code, seed);
                if (lk.Found && lk.Data != null)
                {
                    hasArchive = true;
                    archiveData = lk.Data;
                }
            }

            string bio = bioCode;
            if (string.IsNullOrEmpty(bio) && hasArchive) bio = archiveData.BiomeLabel;
            if (string.IsNullOrEmpty(bio))
            {
                try { bio = MapCatalogHelper.RawBiomeSignature(levelIndex) ?? ""; } catch { }
            }

            // 全山标题优先用真实路线 4 字母签名着色, 冲刺局直接标出本局路线群系名
            string bioText = "";
            bool zh = CsrLoc.Current == CsrLanguage.ZhCn;
            if (!string.IsNullOrEmpty(bio))
            {
                if (route > 0)
                {
                    string rawSig = null;
                    try { rawSig = MapCatalogHelper.RawBiomeSignature(levelIndex); } catch { }
                    int sigIdx = route - 1;
                    int biomeIdx = (!string.IsNullOrEmpty(rawSig) && sigIdx >= 0 && sigIdx < rawSig.Length)
                        ? PcsrBiomes.IndexOfSig(rawSig[sigIdx]) : -1;
                    if (biomeIdx < 0) biomeIdx = PcsrBiomes.IndexOfSig(bio.Length == 1 ? bio[0] : '\0');
                    bioText = biomeIdx >= 0 ? PcsrBiomes.ColoredLabel(biomeIdx, zh) : bio;
                }
                else if (bio.IndexOf('X') < 0 || bio.Length <= 6)
                {
                    bioText = PcsrBiomes.ColorizeSignature(bio);
                }
            }

            string er = endReason;
            if (string.IsNullOrEmpty(er) && hasArchive)
                er = archiveData.IsVoid ? "void" : (archiveData.EndReason ?? "");
            string erText = ResolveEndReasonLabel(er, isVoid || (hasArchive && archiveData.IsVoid), matchKey, archiveData != null ? archiveData.SelfSummited : false);
            if (string.IsNullOrEmpty(erText) && !isVoid) erText = ResolveTrackSummitFallback(matchKey, CsrLoc.T("replay.er.unknown"));

            if (string.IsNullOrEmpty(bioText)) return "   ·   " + erText;
            return "   ·   " + bioText + " · " + erText;
        }

        private static string ResolveTrackSummitFallback(string matchKey, string fallbackText)
        {
            try
            {
                if (ReplayLocalLibrary.Find(matchKey) is ReplayLocalLibrary.Entry e && File.Exists(e.FullPath))
                {
                    ReplayPackage pkg = ReplayPackage.DeserializeFileBytes(File.ReadAllBytes(e.FullPath));
                    for (int i = 0; i < pkg.Tracks.Count; i++)
                        if (pkg.Tracks[i] != null && pkg.Tracks[i].Summited)
                            return CsrLoc.T("replay.er.summit");
                }
            }
            catch { }
            return fallbackText;
        }

        private static string ResolveEndReasonLabel(string er, bool isVoid, string matchKey, bool archiveSummited)
        {
            if (isVoid) return CsrLoc.T("replay.er.void");
            string s = (er ?? "").Trim().ToLowerInvariant();
            switch (s)
            {
                case "summit":
                case "peak": return CsrLoc.T("replay.er.summit");
                case "loser_died":
                case "opp_died":
                case "died":
                case "death":
                case "dnf":
                case "loser_dnf": return CsrLoc.T("replay.er.died");
                case "loser_forfeit":
                case "forfeit":
                case "surrender": return CsrLoc.T("replay.er.forfeit");
                case "loser_left":
                case "opp_left":
                case "left":
                case "quit":
                case "loser_quit": return CsrLoc.T("replay.er.left");
                case "loser_dc":
                case "disconnect":
                case "local_disconnect": return CsrLoc.T("replay.er.dc");
                case "loser_timeout":
                case "timeout": return CsrLoc.T("replay.er.timeout");
                case "void": return CsrLoc.T("replay.er.void");
            }
            if (archiveSummited) return CsrLoc.T("replay.er.summit");
            return ResolveTrackSummitFallback(matchKey, CsrLoc.T("replay.er.unknown"));
        }

        private static RowModel BuildRemoteRowModel(ReplayServerClient.RemoteEntry r)
        {
            var m = new RowModel { Remote = r };
            m.DisplayTitle = BuildRowTitleText(m);
            m.AccentColor = ComputeRowAccentColor(m);
            string _ = m.Sub;
            return m;
        }

        private static RowModel BuildLocalRowModel(ReplayLocalLibrary.Entry e)
        {
            ReplayLocalLibrary.EnsureFormatInfo(e);
            var m = new RowModel { Local = e };
            m.DisplayTitle = BuildRowTitleText(m);
            m.AccentColor = ComputeRowAccentColor(m);
            string _ = m.Sub;
            return m;
        }

        // 色条语义: 本地回放优先按本机战报归档视角 (胜绿/负红/作废银灰); 远端回放优先服务端赛果, 未知赛果退回主题蓝。
        private static void CacheAccentColor(RowModel m)
        {
            if (m.AccentColor != default(Color)) return;
            m.AccentColor = ComputeRowAccentColor(m);
        }

        private static Color ComputeRowAccentColor(RowModel m)
        {
            string matchKey = m.IsRemote ? m.Remote.MatchKey : m.Local.MatchKey;
            string code = m.IsRemote ? m.Remote.InviteCode : null;
            if (string.IsNullOrEmpty(code) && !string.IsNullOrEmpty(matchKey))
            {
                int bar = matchKey.IndexOf('|');
                if (bar > 0) code = matchKey.Substring(0, bar);
            }
            int seed = m.IsRemote ? m.Remote.Seed : m.Local.Seed;
            string myId = PcsrLiveRaceGate.SelfSteamId ?? "";

            // 本地回放: 本机自己的对局优先用本机战报归档视角 (胜绿 / 负红 / 作废银灰), 最贴合玩家直觉
            if (!m.IsRemote)
            {
                bool v, won;
                if (!string.IsNullOrEmpty(code) && seed != 0 && LocalReportArchive.Instance != null
                    && LocalReportArchive.Instance.TryGetOutcome(code, seed, out v, out won))
                {
                    if (v) return PeakWindowStyle.Silver;
                    return won ? PeakWindowStyle.Positive : PeakWindowStyle.Danger;
                }

                if (m.Local.IsVoid) return PeakWindowStyle.Silver;
                string winnerId = m.Local.WinnerSteamId;
                if (!string.IsNullOrEmpty(winnerId))
                {
                    // 下载/导入的他人回放若没查到本机归档, 本机是参与者按本机视角, 否则胜者绿
                    string p1id = m.Local.Player1SteamId ?? "";
                    string p2id = m.Local.Player2SteamId ?? "";
                    bool mine = !string.IsNullOrEmpty(myId)
                        && (string.Equals(myId, p1id, StringComparison.Ordinal) || string.Equals(myId, p2id, StringComparison.Ordinal));
                    if (mine) return string.Equals(myId, winnerId, StringComparison.Ordinal) ? PeakWindowStyle.Positive : PeakWindowStyle.Danger;
                    return PeakWindowStyle.Positive;
                }

                // 仅自己录制且本机名列在轨道里时, 若已知本机 SteamId 但归档还没出(如中途退出重开), 不猜胜负, 保持中性色
                return PeakWindowStyle.Pill;
            }

            // 全服公开回放: 只有与我自己相关的局才标胜绿/负红, 作废标灰, 其余一律默认蓝
            if (m.Remote.IsVoid) return PeakWindowStyle.Silver;
            string rp1 = m.Remote.Player1SteamId ?? "";
            string rp2 = m.Remote.Player2SteamId ?? "";
            bool rMine = !string.IsNullOrEmpty(myId)
                && (string.Equals(myId, rp1, StringComparison.Ordinal) || string.Equals(myId, rp2, StringComparison.Ordinal));
            if (!rMine)
            {
                if (!string.IsNullOrEmpty(code) && seed != 0 && LocalReportArchive.Instance != null
                    && LocalReportArchive.Instance.TryGetOutcome(code, seed, out bool av, out bool _w))
                    return av ? PeakWindowStyle.Silver : PeakWindowStyle.Pill;
                return PeakWindowStyle.Pill;
            }

            string rWinner = m.Remote.WinnerSteamId;
            if (!string.IsNullOrEmpty(rWinner))
                return string.Equals(myId, rWinner, StringComparison.Ordinal) ? PeakWindowStyle.Positive : PeakWindowStyle.Danger;
            if (!string.IsNullOrEmpty(code) && seed != 0 && LocalReportArchive.Instance != null
                && LocalReportArchive.Instance.TryGetOutcome(code, seed, out bool isV, out bool wonRemote))
                return isV ? PeakWindowStyle.Silver : (wonRemote ? PeakWindowStyle.Positive : PeakWindowStyle.Danger);
            return PeakWindowStyle.Pill;
        }

        private void FillList()
        {
            if (_list == null) return;
            _list.SetItemCount(_items.Count);
            bool empty = _items.Count == 0;
            if (_lblEmpty != null)
            {
                _lblEmpty.gameObject.SetActive(empty);
                _lblEmpty.text = empty
                    ? CsrLoc.T(_tab == 0
                        ? "replay.lib.empty_server"
                        : (!string.IsNullOrEmpty(_localFilter) ? "replay.lib.empty_local_filter" : "replay.lib.empty_local"))
                    : "";
            }
            if (_lblEmptySub != null)
            {
                _lblEmptySub.gameObject.SetActive(empty);
                _lblEmptySub.text = !empty ? "" : CsrLoc.T(
                    _tab == 0 ? "replay.lib.empty_server_sub" : "replay.lib.empty_local_sub");
            }
            FillVisibleRows();

            RefreshTabsAndBadges();
            int pending = ReplayUploadQueue.PendingCount;
            if (_summaryLabel != null)
            {
                _summaryLabel.text = _tab == 0
                    ? CsrLoc.T("replay.lib.summary_server", _items.Count)
                    : CsrLoc.T("replay.lib.summary_local", ReplayLocalLibrary.Items.Count, pending);
            }
        }

        private void RefreshVisibleTitlesIfNicknameChanged()
        {
            if (_list == null || _pool.Count == 0) return;
            int start = _list.VisibleStartIndex;
            for (int i = 0; i < _pool.Count; i++)
            {
                int dataIdx = start + i;
                if (dataIdx < 0 || dataIdx >= _items.Count) continue;
                RowModel m = _items[dataIdx];
                string next = BuildRowTitleText(m);
                if (!string.Equals(next, m.DisplayTitle, StringComparison.Ordinal))
                {
                    m.DisplayTitle = next;
                    if (_pool[i].CardBg != null && _pool[i].CardBg.gameObject.activeSelf)
                        _pool[i].Title.text = m.Title;
                }
            }
        }

        private void BuildRowWidgets(int poolIdx, RectTransform rowRt)
        {
            if (poolIdx >= _pool.Count) BuildOneRow(poolIdx, rowRt);
        }

        private void BuildOneRow(int poolIdx, RectTransform rowRt)
        {
            RowWidgets w = new RowWidgets();
            Image cardBg = PeakWindowStyle.CreateSurface(rowRt, "CardBg", new Color(0.895f, 0.925f, 0.905f, 1f), 12);
            RectTransform crt = cardBg.rectTransform;
            crt.anchorMin = new Vector2(0f, 0f); crt.anchorMax = new Vector2(1f, 1f);
            crt.offsetMin = new Vector2(2f, 0f); crt.offsetMax = new Vector2(-2f, 0f);
            cardBg.raycastTarget = false;
            w.RowCard = cardBg.gameObject;
            w.CardBg = cardBg;

            // 左侧 6px 强调色条区分视角类型/归属
            Image bar = PeakWindowStyle.CreateSurface(cardBg.rectTransform, "AccentBar", PeakWindowStyle.Pill, 4);
            NativeUiFactory.Place(bar.rectTransform, 8f, 10f, 6f, CardH - 20f);
            w.AccentBar = bar;

            w.Title = UiKit.CreateText(cardBg.rectTransform, "Title", "", 17.5f, PeakWindowStyle.Heading, 26f, 8f, 756f, 28f);
            w.Title.textWrappingMode = TextWrappingModes.NoWrap;
            w.Title.overflowMode = TextOverflowModes.Ellipsis;
            w.Sub = UiKit.CreateText(cardBg.rectTransform, "Sub", "", 14f, PeakWindowStyle.TextMuted, 26f, 40f, 756f, 24f);
            w.Sub.textWrappingMode = TextWrappingModes.NoWrap;
            w.Sub.overflowMode = TextOverflowModes.Ellipsis;

            // 使用右侧锚点排布按钮 (anchor = (1, 0.5)), 与列表实际宽度解耦, 永不错位
            w.BtnDelete = CreateRightPill(cardBg.rectTransform, "Delete", 0f, 76f, CsrLoc.T("replay.lib.btn_delete"), () => OnRowButtonAt(w, 3));
            w.BtnRight = CreateRightPill(cardBg.rectTransform, "Export", 86f, 76f, CsrLoc.T("replay.lib.btn_export"), () => OnRowButtonAt(w, 2));
            w.BtnMid = CreateRightPill(cardBg.rectTransform, "Mid", 172f, 98f, "", () => OnRowButtonAt(w, 1));
            w.BtnPlay = CreateRightPill(cardBg.rectTransform, "Play", 280f, 110f, CsrLoc.T("replay.lib.btn_watch"), () => OnRowButtonAt(w, 0));
            // 播放主按钮略微加宽到 112: 右锚点 x 从右边距起算
            PlaceRightPill(w.BtnPlay, 282f, 110f);
            CacheWidgetRefs(w);
            _pool.Add(w);
        }

        private static void CacheWidgetRefs(RowWidgets w)
        {
            if (w.BtnPlay != null)
            {
                w.TxtPlay = w.BtnPlay.GetComponentInChildren<TextMeshProUGUI>(true);
                w.ImgPlay = w.BtnPlay.GetComponent<Image>();
            }
            if (w.BtnMid != null)
            {
                w.TxtMid = w.BtnMid.GetComponentInChildren<TextMeshProUGUI>(true);
                w.ImgMid = w.BtnMid.GetComponent<Image>();
            }
            if (w.BtnRight != null)
            {
                w.TxtRight = w.BtnRight.GetComponentInChildren<TextMeshProUGUI>(true);
                w.ImgRight = w.BtnRight.GetComponent<Image>();
            }
            if (w.BtnDelete != null)
            {
                w.TxtDelete = w.BtnDelete.GetComponentInChildren<TextMeshProUGUI>(true);
                w.ImgDelete = w.BtnDelete.GetComponent<Image>();
            }
            w.AppliedMidOn = true; w.AppliedRightOn = true; w.AppliedDeleteOn = true;
        }

        private Button CreateRightPill(RectTransform parent, string name, float rightOffset, float width, string text, Action onClick)
        {
            Button b = PeakWindowStyle.CreatePill(parent, name, text, 0f, 0f, width, 40f, 15.5f);
            PlaceRightPill(b, rightOffset, width);
            b.onClick.AddListener(new UnityAction(() => onClick()));
            return b;
        }

        private static void PlaceRightPill(Button b, float rightOffset, float width)
        {
            RectTransform rt = (RectTransform)b.transform;
            rt.anchorMin = new Vector2(1f, 0.5f);
            rt.anchorMax = new Vector2(1f, 0.5f);
            rt.pivot = new Vector2(1f, 0.5f);
            rt.anchoredPosition = new Vector2(-rightOffset - width, 0f);
            rt.sizeDelta = new Vector2(width, 40f);
        }

        private int DataIndexOfRowWidget(RowWidgets w)
        {
            for (int i = 0; i < _pool.Count; i++) if (ReferenceEquals(_pool[i], w)) return _list.VisibleStartIndex + i;
            return -1;
        }

        private void OnRowButtonAt(RowWidgets w, int buttonIndex)
        {
            int dataIdx = DataIndexOfRowWidget(w);
            if (dataIdx < 0 || dataIdx >= _items.Count) return;
            HandleRowAction(_items[dataIdx], buttonIndex);
        }

        private void FillVisibleRows()
        {
            if (_list == null) return;
            int start = _list.VisibleStartIndex;
            for (int i = 0; i < _pool.Count; i++)
            {
                RowWidgets w = _pool[i];
                int dataIdx = start + i;
                bool show = dataIdx >= 0 && dataIdx < _items.Count;
                w.CardBg.gameObject.SetActive(show);
                if (!show) continue;

                RowModel m = _items[dataIdx];
                if (w.Title.text != m.Title) w.Title.text = m.Title;
                string sub = m.Sub;
                if (w.Sub.text != sub) w.Sub.text = sub;
                CacheAccentColor(m);
                if (w.AccentBar.color != m.AccentColor) w.AccentBar.color = m.AccentColor;

                if (m.IsRemote)
                {
                    bool completeLocal = ReplayLocalLibrary.HasCompleteLocal(m.Remote.MatchKey);
                    bool hasLocal = !completeLocal && ReplayLocalLibrary.Find(m.Remote.MatchKey) != null;
                    SetTextIfChanged(w.TxtPlay, completeLocal ? CsrLoc.T("replay.lib.btn_play_local") : (hasLocal ? CsrLoc.T("replay.lib.btn_update_watch") : CsrLoc.T("replay.lib.btn_watch")));
                    SetColorIfChanged(w.ImgPlay, PeakWindowStyle.Positive);
                    SetTextIfChanged(w.TxtMid, completeLocal ? CsrLoc.T("replay.lib.btn_cached") : (hasLocal ? CsrLoc.T("replay.lib.btn_get_2nd") : CsrLoc.T("replay.lib.btn_download_only")));
                    SetColorIfChanged(w.ImgMid, completeLocal ? PeakWindowStyle.Pill : PeakWindowStyle.PillIdle);
                    if (!w.AppliedMidOn) { w.BtnMid.gameObject.SetActive(true); w.AppliedMidOn = true; }
                    if (w.AppliedRightOn) { w.BtnRight.gameObject.SetActive(false); w.AppliedRightOn = false; }
                    if (w.AppliedDeleteOn) { w.BtnDelete.gameObject.SetActive(false); w.AppliedDeleteOn = false; }
                }
                else
                {
                    SetTextIfChanged(w.TxtPlay, CsrLoc.T("replay.lib.btn_watch"));
                    SetColorIfChanged(w.ImgPlay, PeakWindowStyle.Positive);
                    SetTextIfChanged(w.TxtMid, m.Local.Favorite ? CsrLoc.T("replay.lib.btn_favorited") : CsrLoc.T("replay.lib.btn_favorite"));
                    SetColorIfChanged(w.ImgMid, m.Local.Favorite ? PeakWindowStyle.Gold : PeakWindowStyle.PillIdle);
                    SetTextIfChanged(w.TxtRight, CsrLoc.T("replay.lib.btn_export"));
                    SetColorIfChanged(w.ImgRight, PeakWindowStyle.PillIdle);
                    SetTextIfChanged(w.TxtDelete, CsrLoc.T("replay.lib.btn_delete"));
                    SetColorIfChanged(w.ImgDelete, PeakWindowStyle.Danger);
                    if (!w.AppliedMidOn) { w.BtnMid.gameObject.SetActive(true); w.AppliedMidOn = true; }
                    if (!w.AppliedRightOn) { w.BtnRight.gameObject.SetActive(true); w.AppliedRightOn = true; }
                    if (!w.AppliedDeleteOn) { w.BtnDelete.gameObject.SetActive(true); w.AppliedDeleteOn = true; }
                }
            }
        }

        private void HandleRowAction(RowModel m, int buttonIndex)
        {
            if (buttonIndex == 0)
            {
                PlayModel(m);
            }
            else if (buttonIndex == 1)
            {
                if (m.IsRemote)
                {
                    if (ReplayLocalLibrary.HasCompleteLocal(m.Remote.MatchKey)) return;
                    DownloadThenOptionalPlay(m.Remote, false);
                }
                else
                {
                    bool oldFav = m.Local.Favorite;
                    ReplayLocalLibrary.SetFavorite(m.Local, !oldFav);
                    RebuildLocalRows();
                    SetStatus(!oldFav ? CsrLoc.T("replay.lib.fav_added") : CsrLoc.T("replay.lib.fav_removed"), false);
                }
            }
            else if (buttonIndex == 2 && !m.IsRemote)
            {
                string exported = ReplayLocalLibrary.ExportEntryToFile(m.Local);
                if (exported != null)
                {
                    SetStatus(CsrLoc.T("replay.lib.exported", exported), false);
                    OpenFolder(ReplayLocalLibrary.ExportDir, false);
                }
            }
            else if (buttonIndex == 3 && !m.IsRemote)
            {
                string label = m.Local.DisplayTitle;
                string mk = m.Local.MatchKey;
                PeakCsrPrompt.Confirm(
                    CsrLoc.T("replay.lib.confirm_delete", label, mk),
                    () =>
                    {
                        ReplayLocalLibrary.Delete(m.Local);
                        RebuildLocalRows();
                        SetStatus(CsrLoc.T("replay.lib.deleted", mk), false);
                    });
            }
        }

        private void PlayModel(RowModel m)
        {
            if (!m.IsRemote)
            {
                ReplayPackage pkg = LoadPackageFromEntry(m.Local);
                if (pkg == null) { SetStatus(CsrLoc.T("replay.lib.corrupted"), true); return; }
                CloseInternal();
                if (PcsrMenuWindow.Instance != null && PcsrMenuWindow.Instance.IsOpen) PcsrMenuWindow.Instance.Close();
                ReplayPlaybackService.StartReplay(pkg);
                if (!string.IsNullOrEmpty(ReplayPlaybackService.LastLaunchError))
                    PeakCsrPrompt.Info(CsrLoc.T("replay.lib.launch_fail_title"), CsrLoc.LocalizeStored(ReplayPlaybackService.LastLaunchError));
                return;
            }

            if (ReplayLocalLibrary.HasCompleteLocal(m.Remote.MatchKey))
            {
                ReplayLocalLibrary.Entry local = ReplayLocalLibrary.Find(m.Remote.MatchKey);
                ReplayPackage pkg = LoadPackageFromEntry(local);
                if (pkg != null && pkg.Tracks.Count >= 2)
                {
                    CloseInternal();
                    if (PcsrMenuWindow.Instance != null && PcsrMenuWindow.Instance.IsOpen) PcsrMenuWindow.Instance.Close();
                    ReplayPlaybackService.StartReplay(pkg);
                    if (!string.IsNullOrEmpty(ReplayPlaybackService.LastLaunchError))
                        PeakCsrPrompt.Info(CsrLoc.T("replay.lib.launch_fail_title"), CsrLoc.LocalizeStored(ReplayPlaybackService.LastLaunchError));
                    return;
                }
            }
            DownloadThenOptionalPlay(m.Remote, true);
        }

        private void DownloadThenOptionalPlay(ReplayServerClient.RemoteEntry r, bool playAfter)
        {
            if (string.IsNullOrEmpty(r.MatchKey)) { SetStatus(CsrLoc.T("replay.lib.empty_key"), true); return; }
            SetStatus(CsrLoc.T("replay.lib.downloading", r.DisplayTitle), false);
            StartCoroutine(ReplayServerClient.DownloadAndCache(r.MatchKey, (ok, entry, err) =>
            {
                if (!ok)
                {
                    // err 已是完整错误说明 (404 走未收录词条, 其它 HTTP 错误自带「下载失败」前缀), 直接本地化展示
                    string msg = CsrLoc.LocalizeStored(err);
                    SetStatus(string.IsNullOrEmpty(msg) ? CsrLoc.T("replay.lib.download_fail", "") : msg, true);
                    if (_tab == 1) RebuildLocalRows();
                    return;
                }
                r.Downloads++;
                foreach (var m in _items)
                    if (m.IsRemote && string.Equals(m.Remote.MatchKey, r.MatchKey, StringComparison.OrdinalIgnoreCase))
                        m.CachedSub = null;
                if (playAfter && entry != null)
                {
                    ReplayPackage pkg = LoadPackageFromEntry(entry);
                    if (pkg == null) { SetStatus(CsrLoc.T("replay.lib.pkg_unreadable"), true); return; }
                    CloseInternal();
                    if (PcsrMenuWindow.Instance != null && PcsrMenuWindow.Instance.IsOpen) PcsrMenuWindow.Instance.Close();
                    ReplayPlaybackService.StartReplay(pkg);
                    if (!string.IsNullOrEmpty(ReplayPlaybackService.LastLaunchError))
                        PeakCsrPrompt.Info(CsrLoc.T("replay.lib.launch_fail_title"), CsrLoc.LocalizeStored(ReplayPlaybackService.LastLaunchError));
                }
                else
                {
                    SetStatus(CsrLoc.T("replay.lib.saved_local", r.DisplayTitle), false);
                    if (_tab == 0) FillVisibleRows();
                    if (_tab == 1) RebuildLocalRows();
                    RefreshTabsAndBadges();
                }
            }));
        }

        private void DownloadByKeyInput()
        {
            string mk = _matchKeyInput != null && _matchKeyInput.text != null ? _matchKeyInput.text.Trim().ToUpperInvariant() : "";
            if (mk.Length < 4 || mk.IndexOf('|') < 0)
            {
                SetStatus(CsrLoc.T("replay.lib.invalid_key"), true);
                return;
            }
            DownloadThenOptionalPlay(new ReplayServerClient.RemoteEntry { MatchKey = mk, TotalBytes = 1024 * 1024 }, true);
        }

        private void ImportSingleFile()
        {
            try
            {
                string p = _filePathInput != null && _filePathInput.text != null ? _filePathInput.text.Trim().Trim('"') : "";
                if (p.Length == 0 || !File.Exists(p)) { SetStatus(CsrLoc.T("replay.lib.file_not_found", p), true); return; }
                ReplayLocalLibrary.Entry e = ReplayLocalLibrary.ImportFromFile(p);
                _filePathInput.text = "";
                SetStatus(CsrLoc.T("replay.lib.imported_ok", e.DisplayTitle), false);
                SwitchTab(1);
            }
            catch (Exception ex) { SetStatus(CsrLoc.T("replay.lib.import_fail", ex.Message), true); }
        }

        private void BatchImportFolder()
        {
            string dir = ReplayLocalLibrary.ImportDropDir;
            Directory.CreateDirectory(dir);
            int n = ReplayLocalLibrary.ImportFromDirectory(out string err);
            if (n > 0)
            {
                string okText = CsrLoc.T("replay.lib.import_batch_ok", n);
                SetStatus(err != null ? okText + "  (" + err + ")" : okText, false);
            }
            else
            {
                SetStatus(err != null
                    ? CsrLoc.T("replay.lib.import_fail", err)
                    : CsrLoc.T("replay.lib.import_empty"), err != null);
            }
            OpenFolder(dir, false);
            SwitchTab(1);
        }

        private void OnUploadNowClicked()
        {
            ReplayUploadQueue.DrainNow();
            RefreshTabsAndBadges();
            SetStatus(CsrLoc.T("replay.lib.upload_pump", ReplayUploadQueue.PendingCount), false);
        }

        private void OnHelpClicked()
        {
            PeakCsrPrompt.Info(CsrLoc.T("replay.lib.help_title"), CsrLoc.T("replay.lib.help_msg"));
        }

        private static void OpenFolder(string path, bool createOnly)
        {
            try
            {
                Directory.CreateDirectory(path);
                string full = new DirectoryInfo(path).FullName.Replace('\\', '/');
                Application.OpenURL("file:///" + full);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 打开目录失败: " + ex.Message);
            }
        }

        private static ReplayPackage LoadPackageFromEntry(ReplayLocalLibrary.Entry e)
        {
            try
            {
                if (e == null || !File.Exists(e.FullPath)) return null;
                return ReplayPackage.DeserializeFileBytes(File.ReadAllBytes(e.FullPath));
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取本地回放包失败: " + ex.Message);
                return null;
            }
        }

        private void SetStatus(string text, bool isError)
        {
            _lastStatusText = text ?? "";
            _lastStatusError = isError;
            if (_statusLabel == null) return;
            _statusLabel.text = text ?? "";
            _statusLabel.color = isError ? new Color(0.73f, 0.196f, 0.176f, 1f) : PeakWindowStyle.TextMuted;
        }

        private static void SetTextIfChanged(TextMeshProUGUI t, string text)
        {
            if (t != null && t.text != text) t.text = text;
        }

        private static void SetColorIfChanged(Image img, Color c)
        {
            if (img != null && img.color != c) img.color = c;
        }

        private static string FormatMs(long ms)
        {
            if (ms <= 0) return "--:--";
            TimeSpan ts = TimeSpan.FromMilliseconds(ms);
            return ((int)ts.TotalMinutes) + ":" + ts.Seconds.ToString("00");
        }

        private static string FormatMatchDate(long unixMs)
        {
            if (unixMs <= 0) return "--";
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            }
            catch { return "--"; }
        }

        private static string FormatMb(long bytes)
        {
            if (bytes <= 0) return "0.00 MB";
            double mb = bytes / (1024.0 * 1024.0);
            return (mb > 0 && mb < 0.01 ? 0.01 : mb).ToString("0.00") + " MB";
        }
    }
}
