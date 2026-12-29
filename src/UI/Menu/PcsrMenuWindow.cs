using System.Reflection;
using PeakCSR.Practice;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using Zorro.ControllerSupport;

namespace PeakCSR
{
    // 排位中心主窗口骨架: 窗口外框、标题栏与打开/关闭生命周期
    // 继承 MenuWindow 以压入游戏原生 INavigationContainer 导航栈, 防止主菜单抢输入框焦点
    public class PcsrMenuWindow : MenuWindow, Zorro.ControllerSupport.INavigationContainer
    {
        private const float RefreshInterval = 0.2f;

        // 布局常量全部收敛到 MenuLayout, 这里只做别名
        private const float WindowWidth = MenuLayout.WindowWidth;
        private const float WindowHeight = MenuLayout.WindowHeight;
        private const float TitleBarHeight = MenuLayout.TitleBarHeight;
        private const float ColGap = MenuLayout.ColGap;
        private const float LeftX = MenuLayout.LeftX;
        private const float LeftW = MenuLayout.LeftW;
        private const float RightX = MenuLayout.RightX;
        private const float RightW = MenuLayout.RightW;
        private const float Row1Y = MenuLayout.Row1Y;
        private const float Row1H = MenuLayout.Row1H;
        private const float Row2Y = MenuLayout.Row2Y;
        private const float Row2H = MenuLayout.Row2H;
        private const float Row3Y = MenuLayout.Row3Y;
        private const float Row3H = MenuLayout.Row3H;
        private const float Row3W = MenuLayout.Row3W;
        private const float HistoryH = MenuLayout.HistoryH;

        private static PcsrMenuWindow _instance;
        public static PcsrMenuWindow Instance { get { return _instance; } }

        private static readonly MethodInfo BaseOpenMethod = typeof(MenuWindow)
            .GetMethod("Open", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo BaseCloseMethod = typeof(MenuWindow)
            .GetMethod("Close", BindingFlags.Instance | BindingFlags.NonPublic);

        private RectTransform _root;
        private PeakWindowStyle.WindowParts _window;
        private RectTransform _body;
        private bool _built;
        private bool _modalRegistered;
        private float _nextRefresh;

        // 5 大子面板 (练习入口内嵌在 RulesetPanel 的按钮行, 状态复用 MatchStatusPanel)
        private RulesetPanel _rulesPanel;
        private MatchStatusPanel _statusPanel;
        private LiveQueuePanel _queuePanel;
        private MatchHistoryPanel _historyPanel;
        private LeaderboardPanel _boardPanel;

        // 收件箱按钮与未读红点
        private Button _inboxBtn;
        private GameObject _inboxRedDot;
        private RectTransform _inboxDotInner;
        private TextMeshProUGUI _inboxDotLabel;
        private int _lastUnread = -1;
        private string _lastUnreadText = "";

        public bool IsOpen { get { return isOpen; } }

        // panel 必须是窗口根节点 _root, 绝不能是宿主 PeakCSR_Runtime.gameObject (否则会被基类关窗逻辑整体禁用)
        public override GameObject panel => _root != null ? _root.gameObject : null;
        public override bool openOnStart => false;
        public override bool selectOnOpen => false;

        // 基类以 final virtual 方式实现接口方法, 派生类在基列表重新声明 INavigationContainer 并显式实现以覆盖接口分派
        int Zorro.ControllerSupport.INavigationContainer.GetContainerPriority() { return 50; }

        GameObject Zorro.ControllerSupport.INavigationContainer.GetDefaultSelection() { return null; }

        bool Zorro.ControllerSupport.INavigationContainer.IsValidSelection(GameObject selection)
        {
            return selection != null && _root != null && selection.transform.IsChildOf(_root);
        }

        private void Awake()
        {
            _instance = this;
            EventBus.OnMatchStateChanged += OnMatchStateChanged;
            CsrLoc.OnLanguageChanged += OnLanguageChanged;
            NotificationCenter.OnChanged += OnNotificationCenterChanged;
        }

        private void OnDestroy()
        {
            ReleaseModalGuard();
            EventBus.OnMatchStateChanged -= OnMatchStateChanged;
            CsrLoc.OnLanguageChanged -= OnLanguageChanged;
            NotificationCenter.OnChanged -= OnNotificationCenterChanged;
        }

        private void ReleaseModalGuard()
        {
            if (!_modalRegistered) return;
            _modalRegistered = false;
            ModalGuard.Closed();
        }

        protected override void OnOpen()
        {
            if (!_modalRegistered)
            {
                _modalRegistered = true;
                ModalGuard.Opened();
            }
            CloudPresenceService presence = CloudPresenceService.Instance;
            if (presence != null) presence.SetPanelOpen(true);
            UnlockCursorForWindow();
        }

        protected override void OnClose()
        {
            ReleaseModalGuard();
            CloudPresenceService presence = CloudPresenceService.Instance;
            if (presence != null) presence.SetPanelOpen(false);
            RestoreCursorAfterClose();
        }

        private static System.Reflection.PropertyInfo _windowShowingCursorProp;

        // F10 打开面板时立即呼出自由光标, 并提前写好 GUIManager 状态位供本体 CursorHandler 采用
        private static void UnlockCursorForWindow()
        {
            try
            {
                GUIManager gui = GUIManager.instance;
                if (gui != null)
                {
                    if (_windowShowingCursorProp == null)
                    {
                        _windowShowingCursorProp = typeof(GUIManager).GetProperty("windowShowingCursor",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    }
                    if (_windowShowingCursorProp != null) _windowShowingCursorProp.SetValue(gui, true, null);
                }
                if (Cursor.lockState != CursorLockMode.None || !Cursor.visible)
                {
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }
            }
            catch { }
        }

        private static void RestoreCursorAfterClose()
        {
            try
            {
                // 还有其它菜单/弹窗开着或处于主菜单时交给游戏原生 CursorHandler 决定
                if (HandbookView.IsAnyOpen || PeakCsrPrompt.IsOpen || InboxView.IsAnyOpen) return;
                if (GUIManager.InPauseMenu || MenuWindow.AllActiveWindows.Count > 0) return;
                string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                if (LiveChatChannelController.IsMainMenuSceneName(scene)) return;

                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
            catch { }
        }

        private void OnNotificationCenterChanged()
        {
            RefreshInboxBadge();
        }

        // 进入跑图阶段时自动收起, 但每局只收一次
        private bool _autoClosedForThisMatch;

        private void OnMatchStateChanged()
        {
            MatchCoordinator mc = MatchCoordinator.Instance;
            PracticeCoordinator pc = PracticeCoordinator.Instance;
            // 练习一旦开始进图 (Preparing 的加载阶段) 就收起面板
            bool practicing = pc != null && pc.IsActive
                && pc.Phase != PracticePhase.Inactive
                && pc.Phase != PracticePhase.Switching;
            bool inGame = practicing || (mc != null && mc.IsInGamePhase);

            // 阶段恢复为非对局: 复位标记, 让下一局仍能享受一次自动收起
            // 必须在 _open 判断之前复位: 面板关着时事件先到, 否则标记会卡在 true
            if (!inGame)
            {
                _autoClosedForThisMatch = false;
                return;
            }
            if (!isOpen) return;
            if (_autoClosedForThisMatch) return;
            _autoClosedForThisMatch = true;
            Close();
        }

        // 原地热切语言: 刷新全部 LocalizedTextBinder 绑定与动态数据, 不再 Destroy 重建整棵 UI 树
        private void OnLanguageChanged()
        {
            if (!_built) return;
            LocalizedTextBinder.RefreshAll();
            if (_window.Subtitle != null)
            {
                _window.Subtitle.text = CsrLoc.T("win.subtitle");
            }
            if (_replaysBtn != null)
            {
                PeakWindowStyle.SetPillText(_replaysBtn, CsrLoc.Current == CsrLanguage.ZhCn ? "回放库" : "Replays");
            }
            if (isOpen) RefreshAll();
        }

        public static void ShowWindow()
        {
            if (_instance == null)
            {
                GameObject go = new GameObject("PeakCSR_MenuWindow");
                DontDestroyOnLoad(go);
                go.AddComponent<PcsrMenuWindow>();
            }
            _instance.Open();
        }

        // F10 热键入口: 真正的开/关切换 (窗口开着就关)
        public static void ToggleWindow()
        {
            if (_instance == null)
            {
                ShowWindow();
                return;
            }
            if (_instance.isOpen) _instance.Close();
            else _instance.Open();
        }

        protected override void Start()
        {
            // 不调用 base.Start(): 基类默认 openOnStart 会立即弹出窗口, 这里保持惰性构建
        }

        public void Open()
        {
            UiKit.EnsureEventSystem();
            NativeUiFactory.GetCanvas();

            bool wasOpen = isOpen;

            if (_built && _root == null)
            {
                _built = false;
            }
            if (!_built) BuildUi();
            if (_root == null) return;

            // 走 MenuWindow.Open 注册进游戏 INavigationContainer 栈
            BaseOpenMethod.Invoke(this, null);
            _root.gameObject.SetActive(true);
            _root.SetAsLastSibling();
            PcsrSfxUi.Opened(wasOpen);
            NativeUiFactory.EnsureCanvasAlive();
            NativeUiFactory.EnsureTopMost();
            RefreshAll();
        }

        public void Close()
        {
            bool wasOpen = isOpen;
            if (BaseCloseMethod != null) BaseCloseMethod.Invoke(this, null);
            else if (_root != null) _root.gameObject.SetActive(false);
            if (wasOpen) PcsrSfxUi.Closed(true);
        }

        public void Toggle()
        {
            if (isOpen) Close();
            else Open();
        }

        protected override void Update()
        {
            // 基类 Update 每帧将本窗口 PushActive 到 NavigationContainerHandler
            base.Update();

            if (!isOpen) return;
            // 手册/详情弹窗叠在本窗口之上时, Esc 只关上层弹窗; 输入框消费 Esc 只收起光标不关窗
            if (!HandbookView.IsAnyOpen && !PeakCsrPrompt.IsOpen && !InboxView.IsAnyOpen && Input.GetKeyDown(KeyCode.Escape))
            {
                if (Time.frameCount <= PcsrInputFocusGuard.LastInputEscapeFrame + 1) return;
                ChatInputEscapeCapture.SuppressNextEscape();
                Close();
                return;
            }
            if (Time.unscaledTime < _nextRefresh) return;
            _nextRefresh = Time.unscaledTime + RefreshInterval;
            RefreshDynamic();
        }

        private void LateUpdate()
        {
            // GUIManager.LateUpdate 会重算 windowShowingCursor, 这里在其后再次确保窗口期间光标不会被观战控制抢锁
            if (isOpen) UnlockCursorForWindow();
        }

        // =========================================================
        // 骨架
        // =========================================================
        // 供闲时预热: 建好整棵 UI 树但保持关闭, 不触发开窗口音效/拉取/补传
        public void PrewarmUi()
        {
            if (!_built || _root == null) BuildUi();
            if (_root != null && _root.gameObject.activeSelf) _root.gameObject.SetActive(false);
        }

        private void BuildUi()
        {
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) return;

            GameObject rootGo = new GameObject("PcsrMenuRoot", typeof(RectTransform));
            rootGo.transform.SetParent(canvas.transform, false);
            _root = (RectTransform)rootGo.transform;
            _root.anchorMin = Vector2.zero;
            _root.anchorMax = Vector2.one;
            _root.offsetMin = Vector2.zero;
            _root.offsetMax = Vector2.zero;

            PeakWindowStyle.CreateBackdrop(_root, "Backdrop");

            _window = PeakWindowStyle.CreateWindow(
                _root, "PcsrWindow", WindowWidth, WindowHeight, TitleBarHeight,
                CsrLoc.T("app.brand"), CsrLoc.T("win.subtitle"));
            _body = _window.Body;

            BuildTitleBar();
            _rulesPanel = new RulesetPanel(this, _body, LeftX, Row1Y, LeftW, Row1H);
            _statusPanel = new MatchStatusPanel(this, _body, RightX, Row1Y, RightW, Row1H);
            _queuePanel = new LiveQueuePanel(this, _body, LeftX, Row2Y, LeftW, Row2H);
            // 历史战绩纵向贯穿 Row2 + Row3, 与左列天梯底边对齐
            _historyPanel = new MatchHistoryPanel(this, _body, RightX, Row2Y, RightW, HistoryH);
            // 天梯速览收成单列宽, 吃掉实时匹配下方的空白区
            _boardPanel = new LeaderboardPanel(this, _body, LeftX, Row3Y, Row3W, Row3H);

            _built = true;
            _root.gameObject.SetActive(false);
        }

        private void BuildTitleBar()
        {
            // 品牌字样与副标题完全保持 CreateWindow 原生位置不动; 右侧按钮保持原生坐标
            Button close = PeakWindowStyle.CreatePill(
                _window.TitleBar, "BtnClose", "X",
                WindowWidth - 14f - 72f, 20f, 48f, 42f, 24f);
            UiKit.TintOnBar(close);
            close.onClick.AddListener(new UnityAction(Close));

            Button help = PeakWindowStyle.CreatePill(
                _window.TitleBar, "BtnHelp", CsrLoc.T("win.btn.help"),
                WindowWidth - 14f - 72f - 12f - 178f, 20f, 178f, 42f, 19f);
            UiKit.TintOnBar(help);
            help.onClick.AddListener(new UnityAction(OnHelpClicked));
            LocalizedTextBinder.BindPill(help, "win.btn.help");

            Button profile = PeakWindowStyle.CreatePill(
                _window.TitleBar, "BtnProfile", CsrLoc.T("win.btn.profile"),
                WindowWidth - 14f - 72f - 12f - 178f - 12f - 178f, 20f, 178f, 42f, 19f);
            UiKit.TintOnBar(profile);
            profile.onClick.AddListener(new UnityAction(OnMyProfileClicked));
            LocalizedTextBinder.BindPill(profile, "win.btn.profile");

            // 左侧按钮组 (原中文/EN 一带): 左「收件箱」右「回放库」, 均在副标题文字左侧不重叠
            Button inbox = PeakWindowStyle.CreatePill(
                _window.TitleBar, "BtnInbox", CsrLoc.T("win.btn.inbox"),
                224f, 20f, 124f, 42f, 18f);
            UiKit.TintOnBar(inbox);
            inbox.onClick.AddListener(new UnityAction(OnInboxClicked));
            LocalizedTextBinder.BindPill(inbox, "win.btn.inbox");
            _inboxBtn = inbox;
            BuildInboxRedDot(inbox);

            Button replays = PeakWindowStyle.CreatePill(
                _window.TitleBar, "BtnReplays", CsrLoc.Current == CsrLanguage.ZhCn ? "回放库" : "Replays",
                356f, 20f, 120f, 42f, 18f);
            UiKit.TintOnBar(replays);
            replays.onClick.AddListener(new UnityAction(OnReplaysClicked));
            _replaysBtn = replays;
        }

        private Button _replaysBtn;

        private void OnReplaysClicked()
        {
            if (!ClickGuard.Allow("menu.replays", 1f)) return;
            ReplayLibraryView.ShowWindow();
        }

        private void BuildInboxRedDot(Button host)
        {
            if (host == null) return;
            Image dot = PeakWindowStyle.CreateSurface(
                (RectTransform)host.transform, "InboxRedDot", new Color(0.92f, 0.2f, 0.18f, 1f), 11);
            RectTransform rt = (RectTransform)dot.transform;
            rt.anchorMin = new Vector2(1f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = new Vector2(-2f, 2f);
            rt.sizeDelta = new Vector2(22f, 22f);
            dot.raycastTarget = false;
            _inboxDotInner = rt;

            TextMeshProUGUI label = UiKit.CreateText(
                rt, "Count", "", 13f, Color.white, 0f, 0f, 22f, 22f);
            label.alignment = TextAlignmentOptions.Center;
            label.fontStyle = TMPro.FontStyles.Normal;
            label.characterSpacing = 0f;
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.overflowMode = TextOverflowModes.Overflow;
            RectTransform lrt = (RectTransform)label.transform;
            lrt.anchorMin = Vector2.zero;
            lrt.anchorMax = Vector2.one;
            lrt.offsetMin = Vector2.zero;
            lrt.offsetMax = Vector2.zero;
            _inboxDotLabel = label;

            _inboxRedDot = dot.gameObject;
            _lastUnreadText = "";
            _inboxRedDot.SetActive(false);
        }

        private void OnInboxClicked()
        {
            if (!ClickGuard.Allow("menu.inbox", 1f)) return;
            InboxView.ShowWindow();
        }

        private void RefreshInboxBadge()
        {
            if (_inboxRedDot == null)
            {
                // 通知事件先于面板构建到达时, 在面板建好后兜底补建一次
                if (_inboxBtn != null) BuildInboxRedDot(_inboxBtn);
                else return;
            }

            int unread = NotificationCenter.Instance != null ? NotificationCenter.Instance.UnreadCount : 0;
            bool show = unread > 0;
            _lastUnread = unread;

            // 显隐状态每次按真实值校准, 不能用缓存提前 return 导致初始 false 卡死
            if (_inboxRedDot.activeSelf != show) _inboxRedDot.SetActive(show);
            if (!show) return;

            string text = unread > 99 ? "99+" : unread.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (text != _lastUnreadText)
            {
                _lastUnreadText = text;
                if (_inboxDotLabel != null) _inboxDotLabel.text = text;
                float sizeW = unread < 10 ? 22f : (unread < 100 ? 28f : 36f);
                ((RectTransform)_inboxRedDot.transform).sizeDelta = new Vector2(sizeW, 22f);
                if (_inboxDotInner != null) _inboxDotInner.sizeDelta = new Vector2(sizeW, 22f);
            }
        }

        // 手册是独立窗口, 这里只负责拉起, 不占用主窗口的 UI 树
        private void OnHelpClicked()
        {
            HandbookView.ShowWindow();
        }

        private void OnMyProfileClicked()
        {
            // 打开档案会拉自身档案 + PB, 连点会连发两条读请求
            if (!ClickGuard.Allow("menu.myprofile", 1f)) return;
            ProfileCardView.ShowMyProfile();
        }

        // 供 LeaderboardPanel 打开他人档案
        internal void OpenProfileCard(CloudRankEntry entry)
        {
            ProfileCardView.ShowProfileByEntry(entry);
        }

        // =========================================================
        // 刷新
        // =========================================================

        public void RefreshAll()
        {
            RefreshSelection();
            RefreshDynamic();

            // 打开/刷新面板时顺手把待补传战报推一次
            LadderSyncService sync = LadderSyncService.Instance;
            if (sync != null) sync.DrainPendingReports();
        }

        private void RefreshSelection()
        {
            if (_rulesPanel != null) _rulesPanel.RefreshSelection();
        }

        public void RefreshDynamic()
        {
            RefreshInboxBadge();
            MatchCoordinator mc = MatchCoordinator.Instance;
            // 练习开关的显隐随"计分/练习"模式与练习态变化, 走高频刷新即时反映
            if (_rulesPanel != null) _rulesPanel.RefreshPracticeButton();
            if (_statusPanel != null) _statusPanel.RefreshStatus(mc);
            if (_queuePanel != null) _queuePanel.Refresh(mc);
            if (_statusPanel != null) _statusPanel.RefreshMatchInfo(mc);
            if (_statusPanel != null) _statusPanel.RefreshActionButtons(mc);
            if (_historyPanel != null) _historyPanel.Refresh(mc);
            if (_boardPanel != null) _boardPanel.Refresh(mc);
        }

        // 供 LeaderboardPanel 打开完整天梯独立窗口
        internal void OpenFullBoard()
        {
            LadderBoardView.ShowWindow();
        }

        // 供 MatchHistoryPanel 打开战报回看
        internal void OpenHistoryReport(CsrHistoryEntry entry)
        {
            HistoryReportView.Show(entry);
        }
    }
}
