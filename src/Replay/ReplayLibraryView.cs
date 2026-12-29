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


        private static bool Zh => CsrLoc.Current == CsrLanguage.ZhCn;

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
                            ? (Zh ? "双人完整回放" : "Full 2P")
                            : (Zh ? ("仅 " + Remote.TrackCount + " 人视角") : (Remote.TrackCount + " POV only"));
                        CachedSub = FormatMatchDate(Remote.SettledAtMs > 0 ? Remote.SettledAtMs : Remote.UpdatedAtMs)
                            + "  ·  " + (Zh ? "种子 " : "Seed ") + Remote.Seed + "  ·  " + mode + "  ·  "
                            + (Zh ? "用时 " : "") + FormatMs(Remote.DurationMs) + "  ·  " + FormatMb(Remote.TotalBytes);
                    }
                    else
                    {
                        string ownTag = Local.OwnRecording ? (Zh ? "  ·  本机录制" : "  ·  Own") : "";
                        long when = Local.MatchStartAtUnixMs > 0 ? Local.MatchStartAtUnixMs : Local.SavedAtUnixMs;
                        CachedSub = FormatMatchDate(when)
                            + "  ·  " + (Zh ? "种子 " : "Seed ") + Local.Seed + "  ·  " + Local.TrackCount + (Zh ? " 人视角" : " POV") + ownTag
                            + "  ·  " + FormatMb(Local.SizeBytes) + "  ·  " + FormatMs(Local.DurationMs);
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

        private void Awake() { _instance = this; }

        private bool _cursorOverrideActive;

        private void OnDestroy()
        {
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
            SetButtonText(_tabServerBtn, Zh ? "全服公开回放" : "Server Replays");
            SetButtonText(_btnRefresh, Zh ? "刷新列表" : "Refresh");
            SetButtonText(_btnHelp, Zh ? "使用说明" : "Help");
            SetButtonText(_btnSearch, Zh ? "搜索全服" : "Search");
            SetButtonText(_btnByKey, Zh ? "下载并观看" : "Get & Play");
            SetButtonText(_btnImportPath, Zh ? "导入文件" : "Import");
            SetButtonText(_btnImportDir, Zh ? "批量导入 import 目录" : "Batch Import Folder");
            SetButtonText(_btnOpenImport, Zh ? "打开导入目录" : "Import Folder");
            SetButtonText(_btnOpenExport, Zh ? "打开导出目录" : "Export Folder");

            Transform body = _window.Body;
            SetLabelIfExists(body, "BoxServer/Heading", Zh ? "在线搜索与编号下载" : "Browse & Download by ID");
            SetLabelIfExists(body, "BoxImport/Heading", Zh ? "本地导入与导出分享" : "Import & Share Local Files");
            TextMeshProUGUI importTip = body.Find("BoxImport/Tip")?.GetComponent<TextMeshProUGUI>();
            if (importTip != null) importTip.text = Zh
                ? "支持导入好友发来的 .pcrep 单轨或双轨包（导入后自动加入收藏保护）"
                : "Import .pcrep tracks from friends (auto-favorited to protect from LRU cleanup)";
            TextMeshProUGUI colHeadL = body.Find("ListHeaderCol")?.GetComponent<TextMeshProUGUI>();
            if (colHeadL != null) colHeadL.text = Zh ? "对局双方 / 视角与用时信息" : "Players / Track & Time Info";
            TextMeshProUGUI colHeadR = body.Find("ListHeaderRight")?.GetComponent<TextMeshProUGUI>();
            if (colHeadR != null) colHeadR.text = Zh ? "操作" : "Actions";

            SetPlaceholder(_searchInput, Zh ? "输入玩家昵称或 17 位 SteamID 搜索…" : "Player name or 17-digit SteamID...");
            SetPlaceholder(_matchKeyInput, Zh ? "粘贴回放编号：房号|种子 (例 ABC123|12345)" : "Match key: ROOM|SEED (e.g. ABC123|12345)");
            SetPlaceholder(_filePathInput, Zh ? "粘贴 .pcrep 文件完整路径 (例如 D:\\Replays\\abc.pcrep)…" : "Full path to a .pcrep file...");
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
                Zh ? "PCSR 对局回放库" : "PCSR Replay Library",
                Zh ? "双人幽灵 · 第一人称回放" : "Dual Ghost Replay");
            NativeUiFactory.Place((RectTransform)_window.Title.transform, 30f, 0f, 340f, TitleBarH);
            NativeUiFactory.Place((RectTransform)_window.Subtitle.transform, 380f, 0f, 360f, TitleBarH);
            _window.Subtitle.fontSize = 20f;

            Button closeX = PeakWindowStyle.CreatePill(_window.TitleBar, "CloseX", "X", WinW - 14f - 66f, 19f, 48f, 42f, 24f);
            UiKit.TintOnBar(closeX);
            closeX.onClick.AddListener(new UnityAction(CloseInternal));

            RectTransform body = _window.Body;

            // 1) 顶部: 左侧分段式 Tab 底托 + 右侧快捷操作
            Image segBg = PeakWindowStyle.CreateSurface(body, "TabSegmentBg", new Color(0.86f, 0.9f, 0.89f, 1f), 16);
            NativeUiFactory.Place((RectTransform)segBg.transform, 24f, 14f, 456f, 54f);

            _tabServerBtn = MakePill(segBg.rectTransform, "TabServer", Zh ? "全服公开回放" : "Server", 6f, 7f, 218f, 40f, 18f, SwitchTabServer);
            _tabLocalBtn = MakePill(segBg.rectTransform, "TabLocal", Zh ? "我的本地回放" : "Local", 232f, 7f, 218f, 40f, 18f, SwitchTabLocal);

            _btnUploadNow = MakePill(body, "BtnUploadQueue", "", WinW - 24f - 174f, 19f, 174f, 44f, 16f, OnUploadNowClicked);
            _btnRefresh = MakePill(body, "BtnRefresh", Zh ? "刷新列表" : "Refresh", WinW - 24f - 174f - 12f - 140f, 19f, 140f, 44f, 17f, () => { if (_tab == 0) RefreshServerList(); else RebuildLocalRows(); });
            _btnHelp = MakePill(body, "BtnReplayHelp", Zh ? "使用说明" : "Help", WinW - 24f - 174f - 12f - 140f - 12f - 124f, 19f, 124f, 44f, 17f, OnHelpClicked);
            SetButtonSelected(_btnHelp, false, PeakWindowStyle.PillIdle);

            // 2) 双卡片工具区: 左搜索/编号 (w=612), 右导入/分享 (w=602)
            float boxY = 82f, boxH = 168f, leftW = 612f, rightX = 24f + leftW + 18f, rightW = WinW - 24f - rightX;
            PeakWindowStyle.CreateBox(body, "BoxServer", Zh ? "在线搜索与编号下载" : "Browse & Download by ID", 24f, boxY, leftW, boxH);

            _searchInput = MakeLabeledInput(body.Find("BoxServer"), "SearchInput", 22f, 52f, 448f, 44f, 256);
            _btnSearch = MakePill(body.Find("BoxServer"), "BtnSearch", "", 22f + 448f + 10f, 52f, 110f, 44f, 17f, RefreshServerList);

            _matchKeyInput = MakeLabeledInput(body.Find("BoxServer"), "MatchKeyInput", 22f, 110f, 388f, 44f, 64);
            _btnByKey = MakePill(body.Find("BoxServer"), "BtnByKey", "", 22f + 388f + 10f, 110f, 170f, 44f, 17f, DownloadByKeyInput);
            SetButtonSelected(_btnByKey, true, PeakWindowStyle.Positive);

            PeakWindowStyle.CreateBox(body, "BoxImport", Zh ? "本地导入与导出分享" : "Import & Share Local Files", rightX, boxY, rightW, boxH);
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
            RefreshTabsAndBadges();
            if (_tab == 0) RefreshServerList();
            else RebuildLocalRows();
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
                ? (Zh ? ("补传录像 (" + pending + ")") : ("Retry Queue (" + pending + ")"))
                : (Zh ? "补传我的录像" : "Retry Uploads"));
            int localCount = ReplayLocalLibrary.Items.Count;
            SetButtonText(_tabLocalBtn, Zh ? ("我的本地回放 (" + localCount + ")") : ("My Local (" + localCount + ")"));
        }

        private void RefreshServerList()
        {
            string q = _searchInput != null && _searchInput.text != null ? _searchInput.text.Trim() : "";
            bool isSteamId = q.Length == 17 && ulong.TryParse(q, out _);
            string steamFilter = isSteamId ? q : "";
            string nameQuery = isSteamId ? "" : q;
            SetStatus(Zh ? "正在从服务器获取全服回放列表..." : "Loading server replay list...", false);
            int seq = ++_downloadSeq;
            StartCoroutine(ReplayServerClient.FetchList(steamFilter, nameQuery, 80, (ok, list, err) =>
            {
                if (!_open || _tab != 0 || seq != _downloadSeq) return;
                if (!ok)
                {
                    SetStatus((Zh ? "获取全服回放列表失败：" : "Failed to load server list: ") + err, true);
                    return;
                }
                _items.Clear();
                if (list != null)
                    foreach (var r in list) _items.Add(BuildRemoteRowModel(r));
                FillList();
                SetStatus(list == null || list.Count == 0
                    ? (Zh ? "全服回放列表加载完成，暂无符合条件的公开回放" : "Server replay list loaded: no public replays found")
                    : (Zh ? ("已加载 " + list.Count + " 场全服公开回放") : ("Loaded " + list.Count + " public replays")), false);
            }));
        }

        private void RebuildLocalRows()
        {
            _items.Clear();
            foreach (var e in ReplayLocalLibrary.Items) _items.Add(BuildLocalRowModel(e));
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

        private static string PairTitle(string id1, string name1, string id2, string name2, string fallback)
        {
            string a = DisplayNameOf(id1, name1);
            string b = DisplayNameOf(id2, name2);
            if (string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b)) return fallback ?? (a + " vs " + b);
            if (string.IsNullOrEmpty(a)) a = "?";
            if (string.IsNullOrEmpty(b)) b = "?";
            return a + " vs " + b;
        }

        private static RowModel BuildRemoteRowModel(ReplayServerClient.RemoteEntry r)
        {
            var m = new RowModel { Remote = r };
            m.DisplayTitle = PairTitle(r.Player1SteamId, r.Player1Name, r.Player2SteamId, r.Player2Name, r.DisplayTitle);
            m.AccentColor = ComputeRowAccentColor(m);
            string _ = m.Sub;
            return m;
        }

        private static RowModel BuildLocalRowModel(ReplayLocalLibrary.Entry e)
        {
            var m = new RowModel { Local = e };
            m.DisplayTitle = PairTitle(e.Player1SteamId, e.Player1Name, e.Player2SteamId, e.Player2Name, e.DisplayTitle);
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

            // 全服公开回放: 优先用服务端下发赛果, 缺失时回退本机战报归档兜底
            bool rVoid = m.Remote.IsVoid;
            string rWinner = m.Remote.WinnerSteamId;
            if (rVoid) return PeakWindowStyle.Silver;
            if (!string.IsNullOrEmpty(rWinner))
            {
                string p1id = m.Remote.Player1SteamId ?? "";
                string p2id = m.Remote.Player2SteamId ?? "";
                bool mine = !string.IsNullOrEmpty(myId)
                    && (string.Equals(myId, p1id, StringComparison.Ordinal) || string.Equals(myId, p2id, StringComparison.Ordinal));
                if (mine) return string.Equals(myId, rWinner, StringComparison.Ordinal) ? PeakWindowStyle.Positive : PeakWindowStyle.Danger;
                return PeakWindowStyle.Positive;
            }

            if (!string.IsNullOrEmpty(code) && seed != 0 && LocalReportArchive.Instance != null)
            {
                bool v, won;
                if (LocalReportArchive.Instance.TryGetOutcome(code, seed, out v, out won))
                {
                    if (v) return PeakWindowStyle.Silver;
                    return won ? PeakWindowStyle.Positive : PeakWindowStyle.Danger;
                }
            }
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
                    ? (_tab == 0 ? (Zh ? "没有找到符合条件的全服回放" : "No server replays found") : (Zh ? "本地还没有回放" : "No local replays yet"))
                    : "";
            }
            if (_lblEmptySub != null)
            {
                _lblEmptySub.gameObject.SetActive(empty);
                _lblEmptySub.text = !empty ? "" : (_tab == 0
                    ? (Zh ? "可以按玩家名/SteamID 搜索，或在下方粘贴回放编号直接下载\n打完对局后，上传完成的回放会自动收录到这里" : "Search by player name or SteamID, or paste a match key above.")
                    : (Zh ? "打完排位赛会自动录制保存在这里\n也可以在上方「导入与导出分享」卡片中导入好友发来的 .pcrep 文件" : "Finished matches are recorded automatically. Import .pcrep files above."));
            }
            FillVisibleRows();

            RefreshTabsAndBadges();
            int pending = ReplayUploadQueue.PendingCount;
            if (_summaryLabel != null)
            {
                _summaryLabel.text = _tab == 0
                    ? (Zh ? ("共 " + _items.Count + " 场公开回放") : (_items.Count + " public replays"))
                    : (Zh ? ("本地 " + ReplayLocalLibrary.Items.Count + " 场  ·  待上传 " + pending + " 条") : ("Local " + ReplayLocalLibrary.Items.Count + "  ·  Pending " + pending));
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
                string next = m.IsRemote
                    ? PairTitle(m.Remote.Player1SteamId, m.Remote.Player1Name, m.Remote.Player2SteamId, m.Remote.Player2Name, m.Remote.DisplayTitle)
                    : PairTitle(m.Local.Player1SteamId, m.Local.Player1Name, m.Local.Player2SteamId, m.Local.Player2Name, m.Local.DisplayTitle);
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

            w.Title = UiKit.CreateText(cardBg.rectTransform, "Title", "", 19f, PeakWindowStyle.Heading, 26f, 8f, 720f, 28f);
            w.Sub = UiKit.CreateText(cardBg.rectTransform, "Sub", "", 14f, PeakWindowStyle.TextMuted, 26f, 40f, 740f, 24f);

            // 使用右侧锚点排布按钮 (anchor = (1, 0.5)), 与列表实际宽度解耦, 永不错位
            w.BtnDelete = CreateRightPill(cardBg.rectTransform, "Delete", 0f, 76f, Zh ? "删除" : "Delete", () => OnRowButtonAt(w, 3));
            w.BtnRight = CreateRightPill(cardBg.rectTransform, "Export", 86f, 76f, Zh ? "导出" : "Export", () => OnRowButtonAt(w, 2));
            w.BtnMid = CreateRightPill(cardBg.rectTransform, "Mid", 172f, 98f, "", () => OnRowButtonAt(w, 1));
            w.BtnPlay = CreateRightPill(cardBg.rectTransform, "Play", 280f, 110f, Zh ? "观看" : "Watch", () => OnRowButtonAt(w, 0));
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
                    SetTextIfChanged(w.TxtPlay, completeLocal ? (Zh ? "直接观看" : "Play Local") : (hasLocal ? (Zh ? "补齐观看" : "Update") : (Zh ? "观看" : "Watch")));
                    SetColorIfChanged(w.ImgPlay, PeakWindowStyle.Positive);
                    SetTextIfChanged(w.TxtMid, completeLocal ? (Zh ? "已下载" : "Cached") : (hasLocal ? (Zh ? "补双轨" : "Get 2nd") : (Zh ? "仅下载" : "Download")));
                    SetColorIfChanged(w.ImgMid, completeLocal ? PeakWindowStyle.Pill : PeakWindowStyle.PillIdle);
                    if (!w.AppliedMidOn) { w.BtnMid.gameObject.SetActive(true); w.AppliedMidOn = true; }
                    if (w.AppliedRightOn) { w.BtnRight.gameObject.SetActive(false); w.AppliedRightOn = false; }
                    if (w.AppliedDeleteOn) { w.BtnDelete.gameObject.SetActive(false); w.AppliedDeleteOn = false; }
                }
                else
                {
                    SetTextIfChanged(w.TxtPlay, Zh ? "观看" : "Watch");
                    SetColorIfChanged(w.ImgPlay, PeakWindowStyle.Positive);
                    SetTextIfChanged(w.TxtMid, m.Local.Favorite ? (Zh ? "已收藏" : "Saved") : (Zh ? "收藏" : "Save"));
                    SetColorIfChanged(w.ImgMid, m.Local.Favorite ? PeakWindowStyle.Gold : PeakWindowStyle.PillIdle);
                    SetTextIfChanged(w.TxtRight, Zh ? "导出" : "Export");
                    SetColorIfChanged(w.ImgRight, PeakWindowStyle.PillIdle);
                    SetTextIfChanged(w.TxtDelete, Zh ? "删除" : "Delete");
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
                    SetStatus(!oldFav ? (Zh ? "已加入收藏，不会被自动清理" : "Favorited against auto-cleanup") : (Zh ? "已取消收藏" : "Removed from favorites"), false);
                }
            }
            else if (buttonIndex == 2 && !m.IsRemote)
            {
                string exported = ReplayLocalLibrary.ExportEntryToFile(m.Local);
                if (exported != null)
                {
                    SetStatus((Zh ? "已导出回放包：" : "Exported: ") + exported, false);
                    OpenFolder(ReplayLocalLibrary.ExportDir, false);
                }
            }
            else if (buttonIndex == 3 && !m.IsRemote)
            {
                string label = m.Local.DisplayTitle;
                string mk = m.Local.MatchKey;
                PeakCsrPrompt.Confirm(
                    Zh ? ("确定要从本地删除这场回放吗？\n" + label + " (" + mk + ")")
                       : ("Delete this local replay?\n" + label + " (" + mk + ")"),
                    () =>
                    {
                        ReplayLocalLibrary.Delete(m.Local);
                        RebuildLocalRows();
                        SetStatus((Zh ? "已删除本地回放 " : "Deleted local replay ") + mk, false);
                    });
            }
        }

        private void PlayModel(RowModel m)
        {
            if (!m.IsRemote)
            {
                ReplayPackage pkg = LoadPackageFromEntry(m.Local);
                if (pkg == null) { SetStatus(Zh ? "本地回放文件读取失败或已损坏，请尝试删除后重新下载。" : "Local replay file is missing or corrupted.", true); return; }
                CloseInternal();
                if (PcsrMenuWindow.Instance != null && PcsrMenuWindow.Instance.IsOpen) PcsrMenuWindow.Instance.Close();
                ReplayPlaybackService.StartReplay(pkg);
                if (!string.IsNullOrEmpty(ReplayPlaybackService.LastLaunchError))
                    PeakCsrPrompt.Info(Zh ? "无法开始回放" : "Cannot Play Replay", ReplayPlaybackService.LastLaunchError);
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
                        PeakCsrPrompt.Info(Zh ? "无法开始回放" : "Cannot Play Replay", ReplayPlaybackService.LastLaunchError);
                    return;
                }
            }
            DownloadThenOptionalPlay(m.Remote, true);
        }

        private void DownloadThenOptionalPlay(ReplayServerClient.RemoteEntry r, bool playAfter)
        {
            if (string.IsNullOrEmpty(r.MatchKey)) { SetStatus(Zh ? "回放编号为空" : "Empty match key", true); return; }
            SetStatus((Zh ? "正在下载回放 " : "Downloading replay ") + r.DisplayTitle + " ...", false);
            StartCoroutine(ReplayServerClient.DownloadAndCache(r.MatchKey, (ok, entry, err) =>
            {
                if (!ok)
                {
                    SetStatus((Zh ? "下载失败：" : "Download failed: ") + err, true);
                    if (_tab == 1) RebuildLocalRows();
                    return;
                }
                if (playAfter && entry != null)
                {
                    ReplayPackage pkg = LoadPackageFromEntry(entry);
                    if (pkg == null) { SetStatus(Zh ? "下载后的回放包读取失败" : "Downloaded package unreadable", true); return; }
                    CloseInternal();
                    if (PcsrMenuWindow.Instance != null && PcsrMenuWindow.Instance.IsOpen) PcsrMenuWindow.Instance.Close();
                    ReplayPlaybackService.StartReplay(pkg);
                    if (!string.IsNullOrEmpty(ReplayPlaybackService.LastLaunchError))
                        PeakCsrPrompt.Info(Zh ? "无法开始回放" : "Cannot Play Replay", ReplayPlaybackService.LastLaunchError);
                }
                else
                {
                    SetStatus((Zh ? "已下载到本地回放库：" : "Saved to local library: ") + r.DisplayTitle, false);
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
                SetStatus(Zh ? "请输入有效的「房号|种子」编号（可在网站战报详情页点击「复制回放编号」获取）。" : "Enter a valid ROOM|SEED match key.", true);
                return;
            }
            DownloadThenOptionalPlay(new ReplayServerClient.RemoteEntry { MatchKey = mk, TotalBytes = 1024 * 1024 }, true);
        }

        private void ImportSingleFile()
        {
            try
            {
                string p = _filePathInput != null && _filePathInput.text != null ? _filePathInput.text.Trim().Trim('"') : "";
                if (p.Length == 0 || !File.Exists(p)) { SetStatus((Zh ? "找不到该文件：" : "File not found: ") + p, true); return; }
                ReplayLocalLibrary.Entry e = ReplayLocalLibrary.ImportFromFile(p);
                _filePathInput.text = "";
                SetStatus((Zh ? "导入成功并已加入收藏保护：" : "Imported & favorited: ") + e.DisplayTitle, false);
                SwitchTab(1);
            }
            catch (Exception ex) { SetStatus((Zh ? "导入失败：" : "Import failed: ") + ex.Message, true); }
        }

        private void BatchImportFolder()
        {
            string dir = ReplayLocalLibrary.ImportDropDir;
            Directory.CreateDirectory(dir);
            int n = ReplayLocalLibrary.ImportFromDirectory(out string err);
            if (n > 0)
            {
                SetStatus((Zh ? ("成功导入 " + n + " 个回放文件！") : ("Imported " + n + " replay files!")) + (err != null ? ("  (" + err + ")") : ""), false);
            }
            else
            {
                SetStatus(err != null
                    ? (Zh ? "导入失败：" : "Import error: ") + err
                    : (Zh ? "import 目录里还没有 .pcrep 文件，已为你打开该目录。" : "No .pcrep files in import folder yet — opening it now."), err != null);
            }
            OpenFolder(dir, false);
            SwitchTab(1);
        }

        private void OnUploadNowClicked()
        {
            ReplayUploadQueue.DrainNow();
            RefreshTabsAndBadges();
            SetStatus((Zh ? "已触发补传队列，当前待上传 " : "Upload pump triggered. Pending items: ") + ReplayUploadQueue.PendingCount + (Zh ? " 条半轨。" : " half-track(s)."), false);
        }

        private void OnHelpClicked()
        {
            string msg = Zh
                ? "【观看操作】\nSpace 暂停/继续   ·   Tab 切换跟随的选手   ·   F 附着视角 / 自由飞行切换   ·   H 隐藏/显示控制条\n滚轮推拉 0~80m 视距（0 视距即第一人称）   ·   右键拖动环视   ·   ←/→ 快退快进 5 秒   ·   Esc 退出回放\n自由飞行：W/S 沿视线方向移动（抬头按 W 即上升）   ·   Q/E 或 Ctrl 升降\n\n【怎么拿到双人完整回放】\n每场排位由两名玩家各自录制并上传半轨，服务器会自动按「房号|种子」配对。若只显示 1 人视角，说明另一人尚未上传，稍后再下载补齐即可。本地只存了半轨时点击「补齐观看」或「补双轨」即可合并第二人视角。\n\n【回放文件分享】\n「导出」会在本地库 export 目录生成 .pcrep 文件，直接发给好友，好友在上方输入路径导入或丢进 import 目录批量导入即可离线观看。"
                : "[Controls]\nSpace Pause · Tab Switch racer · F Attach/Free cam · H Toggle bar · Scroll 0-80m zoom (0 = 1st person) · Right-drag Look · Left/Right Arrows ±5s · Esc Exit\nFree fly: W/S move along view direction · Q/E or Ctrl up/down\n\n[Two-player Tracks]\nEach racer uploads their own half-track, paired by ROOM|SEED. If only 1 POV is listed, the other player hasn't uploaded yet. Use 'Get 2nd' later to merge it.\n\n[Sharing .pcrep]\nExport saves a .pcrep file in your export folder. Share it with friends — they can paste the path or drop it into the import folder.";
            PeakCsrPrompt.Info(Zh ? "回放库使用说明" : "Replay Library Guide", msg);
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
            if (_statusLabel == null) return;
            _statusLabel.text = text;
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
