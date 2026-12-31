using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx.Configuration;
using RankedPeak.Services;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // PCSR 手册: 4 个 Tab 坐在标题栏里, 正文每页一个独立滚动区, 底部固定版本状态条不参与滚动
    public sealed class HandbookView : MonoBehaviour
    {
        private enum Tab { Quick = 0, Rules = 1, Settings = 2, About = 3 }

        private const float WinW = 1280f;
        private const float WinH = 920f;
        private const float TitleH = 74f;
        private const float BodyPad = 26f;
        private const float FooterH = 30f;
        // 滚动区左右内边距
        private const float FlowPadX = 18f;
        // 正文可视区: body 高 832, 底部状态条占 30 + 间距
        private const float ViewH = 780f;
        private static readonly float BodyW = WinW - BodyPad * 2f;

        private static HandbookView _instance;

        private RectTransform _root;
        private PeakWindowStyle.WindowParts _window;
        private bool _built;
        private bool _open;
        // 窗口关闭时切换语言只打标记, 等下次打开再重建页面
        private bool _pagesDirty;
        private Tab _tab = Tab.Quick;

        // 开发者区域解锁态: 只活在本次会话内, 不落盘
        private static bool _devUnlocked;
        // 仅供本地打开调试面板的门禁, 与任何云端凭据无关
        private const string DevPassword = "pcsr-dev";
        private string _devMessage;

        // 手册内展示给玩家的公开链接 (URL 只在这里维护一份)
        private const string PortalSiteUrl = "https://pcsr.dbjd.cafenya.top";
        private const string GitHubUrl = "https://github.com/DBJD-CR/PeakCSR";
        private const string AfdianUrl = "https://afdian.com/a/pancakeslabs";
        private const string QqGroupId = "2158085874";

        private Button _tabQuick;
        private Button _tabRules;
        private Button _tabSettings;
        private Button _tabAbout;
        private readonly GameObject[] _pages = new GameObject[4];
        // 懒构建: 打开时只建当前 Tab, 其余首次切到再建
        private readonly bool[] _pageBuilt = new bool[4];

        // 底部状态条
        private Image _cloudDot;
        private TextMeshProUGUI _lblCloud;
        private TextMeshProUGUI _lblVersion;
        private TextMeshProUGUI _lblEnv;

        // 键位捕获态
        private static readonly List<KeyCode> _capturable = new List<KeyCode>();
        private ConfigEntry<KeyCode> _captureEntry;
        private TextMeshProUGUI _captureLabel;

        // 捕获期间必须屏蔽 F10 等全局热键, 否则把 F10 绑成菜单键时窗口会自己关掉
        public static bool IsCapturingKey { get; private set; }

        public bool IsOpen { get { return _open; } }

        // 供其它窗口判断是否需要让出 Esc
        public static bool IsAnyOpen { get { return _instance != null && _instance._open; } }

        private void Awake()
        {
            _instance = this;
            CsrLoc.OnLanguageChanged += OnLanguageChanged;
        }

        private void OnDestroy()
        {
            // 捕获态是静态标记, 组件销毁时复位
            CancelCapture();
            CsrLoc.OnLanguageChanged -= OnLanguageChanged;
        }

        private void OnLanguageChanged()
        {
            if (!_built) return;
            // 窗口关着时不能重建
            if (!_open)
            {
                _pagesDirty = true;
                RefreshTabLabels();
                return;
            }
            RebuildPages();
            RefreshFooter();
            RefreshTabLabels();
            SetTabStyle();
            SetTab(_tab);
        }

        public static void ShowWindow()
        {
            if (_instance == null)
            {
                GameObject go = new GameObject("PeakCSR_Handbook");
                DontDestroyOnLoad(go);
                go.AddComponent<HandbookView>();
            }
            _instance.Open();
        }

        public void Open()
        {
            UiKit.EnsureEventSystem();
            NativeUiFactory.GetCanvas();

            bool wasOpen = _open;
            if (_built && _root == null) _built = false;
            if (!_built) BuildUi();
            if (_root == null) return;

            // 先把窗口激活再重建页面
            _root.gameObject.SetActive(true);
            _root.SetAsLastSibling();
            _open = true;
            PcsrSfxUi.Opened(wasOpen);
            NativeUiFactory.EnsureCanvasAlive();
            NativeUiFactory.EnsureTopMost();

            // 关闭期间切过语言: 这里补重建, 保证正文与新语言一致 (需在激活之后)
            if (_pagesDirty)
            {
                RebuildPages();
                _pagesDirty = false;
            }

            RefreshFooter();
            SetTab(_tab);
        }

        public void Close()
        {
            CancelCapture();
            bool wasOpen = _open;
            if (_root != null) _root.gameObject.SetActive(false);
            _open = false;
            PcsrSfxUi.Closed(wasOpen);
        }

        private void Update()
        {
            if (!_open) return;
            if (_captureEntry != null)
            {
                TickKeyCapture();
                return;
            }
            if (Input.GetKeyDown(KeyCode.Escape)) Close();
        }

        // =========================================================
        // 骨架
        // =========================================================
        private void BuildUi()
        {
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) return;

            GameObject rootGo = new GameObject("PcsrHandbookRoot", typeof(RectTransform));
            rootGo.transform.SetParent(canvas.transform, false);
            _root = (RectTransform)rootGo.transform;
            _root.anchorMin = Vector2.zero;
            _root.anchorMax = Vector2.one;
            _root.offsetMin = Vector2.zero;
            _root.offsetMax = Vector2.zero;

            PeakWindowStyle.CreateBackdrop(_root, "HandbookBackdrop");

            // 副标题留空: 标题栏中段要留给 4 个 Tab
            _window = PeakWindowStyle.CreateWindow(_root, "PcsrHandbook", WinW, WinH, TitleH,
                CsrLoc.T("handbook.window.title"), "");

            TextMeshProUGUI title = _window.Title;
            if (title != null)
            {
                RectTransform rt = title.transform as RectTransform;
                if (rt != null) NativeUiFactory.Place(rt, 30f, 0f, 200f, TitleH);
                title.textWrappingMode = TextWrappingModes.NoWrap;
                title.overflowMode = TextOverflowModes.Overflow;
                title.alignment = TextAlignmentOptions.Left;
                LocalizedTextBinder.Bind(title, "handbook.window.title");
            }

            BuildTabs();

            // 关闭按钮右缘与标题栏圆角留出余量
            Button close = PeakWindowStyle.CreatePill(_window.TitleBar, "HandbookCloseX", "X",
                WinW - 14f - 46f - 16f, 18f, 46f, 40f, 24f);
            UiKit.TintOnBar(close);
            close.onClick.AddListener(new UnityAction(Close));

            RebuildPages();
            BuildFooter();

            _built = true;
            _root.gameObject.SetActive(false);
        }

        private void BuildTabs()
        {
            const float tabW = 150f;
            const float tabY = 17f;
            const float tabH = 40f;
            const float step = tabW + 8f;
            const float startX = 250f;

            _tabQuick = PeakWindowStyle.CreatePill(_window.TitleBar, "TabQuick",
                CsrLoc.T("handbook.tab.quick"), startX, tabY, tabW, tabH, 18f);
            _tabQuick.onClick.AddListener(new UnityAction(delegate { SetTab(Tab.Quick); }));
            LocalizedTextBinder.BindPill(_tabQuick, "handbook.tab.quick");

            _tabRules = PeakWindowStyle.CreatePill(_window.TitleBar, "TabRules",
                CsrLoc.T("handbook.tab.rules"), startX + step, tabY, tabW, tabH, 18f);
            _tabRules.onClick.AddListener(new UnityAction(delegate { SetTab(Tab.Rules); }));
            LocalizedTextBinder.BindPill(_tabRules, "handbook.tab.rules");

            _tabSettings = PeakWindowStyle.CreatePill(_window.TitleBar, "TabSettings",
                CsrLoc.T("handbook.tab.settings"), startX + step * 2f, tabY, tabW, tabH, 18f);
            _tabSettings.onClick.AddListener(new UnityAction(delegate { SetTab(Tab.Settings); }));
            LocalizedTextBinder.BindPill(_tabSettings, "handbook.tab.settings");

            _tabAbout = PeakWindowStyle.CreatePill(_window.TitleBar, "TabAbout",
                CsrLoc.T("handbook.tab.about"), startX + step * 3f, tabY, tabW, tabH, 18f);
            _tabAbout.onClick.AddListener(new UnityAction(delegate { SetTab(Tab.About); }));
            LocalizedTextBinder.BindPill(_tabAbout, "handbook.tab.about");

            UiKit.TintOnBar(_tabQuick);
            UiKit.TintOnBar(_tabRules);
            UiKit.TintOnBar(_tabSettings);
            UiKit.TintOnBar(_tabAbout);
        }

        private void RefreshTabLabels()
        {
            PeakWindowStyle.SetPillText(_tabQuick, CsrLoc.T("handbook.tab.quick"));
            PeakWindowStyle.SetPillText(_tabRules, CsrLoc.T("handbook.tab.rules"));
            PeakWindowStyle.SetPillText(_tabSettings, CsrLoc.T("handbook.tab.settings"));
            PeakWindowStyle.SetPillText(_tabAbout, CsrLoc.T("handbook.tab.about"));
        }

        // =========================================================
        // 页面
        // =========================================================
        // 语言切换 / 打开时重建: 丢弃全部页, 只立刻建当前页, 其余等切到时再建
        private void RebuildPages()
        {
            if (_window.Body == null) return;
            for (int i = 0; i < _pages.Length; i++)
            {
                DestroyPage(i);
            }
            EnsurePage((int)_tab);
        }

        private void DestroyPage(int index)
        {
            _pageBuilt[index] = false;
            if (_pages[index] != null)
            {
                _pages[index].SetActive(false);
                Destroy(_pages[index]);
                _pages[index] = null;
            }
        }

        // 按需构建某一页, 只建一次。返回 true 表示本次新建 (调用方据此复位滚动条)
        // 供闲时分帧预热调用, 不发网络、不播音效、不改 _open
        internal bool IsBuiltForPrewarm { get { return _built && _root != null; } }

        internal void PrewarmShell()
        {
            if (!_built || _root == null) BuildUi();
            if (_root != null && _root.gameObject.activeSelf) _root.gameObject.SetActive(false);
        }

        internal void PrewarmPage(int index)
        {
            PrewarmShell();
            if (_window == null || _window.Body == null) return;
            bool fresh = EnsurePage(index);
            if (fresh && _pages[index] != null)
            {
                _pages[index].SetActive(false);
            }
        }

        internal IEnumerator PrewarmRenderPages()
        {
            PrewarmShell();
            if (_root == null || _window == null) yield break;

            // 先确保四页都建好 (BuildUi 内已建当前页)
            for (int i = 0; i < _pages.Length; i++) EnsurePage(i);

            CanvasGroup cg = UiPrewarmService.BeginHiddenActivation(_root.gameObject, out bool addedCg);
            for (int i = 0; i < _pages.Length; i++)
            {
                if (_root != null && !_root.gameObject.activeSelf) _root.gameObject.SetActive(true);
                for (int j = 0; j < _pages.Length; j++)
                {
                    if (_pages[j] != null) _pages[j].SetActive(j == i);
                }
                UiPrewarmService.FlushLabelsUnder(_root);
                yield return null;
            }
            UiPrewarmService.EndHiddenActivation(_root.gameObject, cg, addedCg);
            for (int j = 0; j < _pages.Length; j++)
            {
                if (_pages[j] != null) _pages[j].SetActive(j == (int)_tab);
            }
        }

        private bool EnsurePage(int index)
        {
            if (index < 0 || index >= _pages.Length) return false;
            if (_pageBuilt[index] && _pages[index] != null) return false;
            if (_pages[index] != null)
            {
                DestroyPage(index);
            }

            switch ((Tab)index)
            {
                case Tab.Quick:
                    _pages[index] = NewPage("PageQuick");
                    BuildQuickPage(_pages[index]);
                    break;
                case Tab.Rules:
                    _pages[index] = NewPage("PageRules");
                    BuildRulesPage(_pages[index]);
                    break;
                case Tab.Settings:
                    _pages[index] = NewPage("PageSettings");
                    BuildSettingsPage(_pages[index]);
                    break;
                default:
                    _pages[index] = NewPage("PageAbout");
                    BuildAboutPage(_pages[index]);
                    break;
            }
            _pageBuilt[index] = true;
            return true;
        }

        private GameObject NewPage(string name)
        {
            GameObject page = new GameObject(name, typeof(RectTransform));
            page.transform.SetParent(_window.Body, false);
            RectTransform rt = (RectTransform)page.transform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            return page;
        }

        // 开一个滚动区并把流式布局器挂到 Content 上
        // 滚动区仍贴满整页, 左右内边距交给 flow 自己做
        private PcsrSettingsFlow BeginFlow(GameObject page, out PeakWindowStyle.ScrollArea area)
        {
            RectTransform prt = (RectTransform)page.transform;
            area = PeakWindowStyle.CreateScrollArea(prt, "Scroll", 0f, 0f, BodyW, ViewH, 10f);
            return new PcsrSettingsFlow(area.Content, area.ContentWidth, FlowPadX);
        }

        // 内容构建完才知道真实高度, 这里回写 Content 尺寸让滚动条生效
        private static void EndFlow(PeakWindowStyle.ScrollArea area, PcsrSettingsFlow flow)
        {
            if (area.Content == null || flow == null) return;
            area.Content.sizeDelta = new Vector2(0f, Mathf.Max(flow.Height + 24f, ViewH));
            if (area.Scroll != null)
            {
                area.Scroll.scrollSensitivity = ScrollSensitivity;
            }
            // 滚动复位不能在构建期启动: 构建时页面(或 root)可能尚未激活,
            // StartCoroutine 会直接失效并报警。改由 SetTab 在激活之后负责。
        }

        // 单格滚轮的手册翻页距离 (像素)
        private const float ScrollSensitivity = 18f;

        private static IEnumerator ResetScrollNextFrame(ScrollRect scroll)
        {
            yield return null;
            if (scroll != null) scroll.verticalNormalizedPosition = 1f;
        }

        private void BuildQuickPage(GameObject page)
        {
            PeakWindowStyle.ScrollArea area;
            PcsrSettingsFlow flow = BeginFlow(page, out area);

            flow.Paragraph(CsrLoc.T("handbook.quick.step1"));
            flow.Paragraph(CsrLoc.T("handbook.quick.step2"));
            flow.Paragraph(CsrLoc.T("handbook.quick.step3"));
            flow.Paragraph(CsrLoc.T("handbook.quick.step4"));
            flow.Paragraph(CsrLoc.T("handbook.quick.step5"));
            flow.Paragraph(CsrLoc.T("handbook.quick.step6"), 19f, null, 30f);

            EndFlow(area, flow);
        }

        private void BuildRulesPage(GameObject page)
        {
            PeakWindowStyle.ScrollArea area;
            PcsrSettingsFlow flow = BeginFlow(page, out area);

            // 一、三大核心赛制与难度倍率
            flow.Paragraph(CsrLoc.T("handbook.rules.modes.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.rules.modes.body"));
            flow.AppendTableHeader(CsrLoc.T("handbook.rules.mult.col1"), CsrLoc.T("handbook.rules.mult.col2"));
            for (int ascent = -1; ascent <= 8; ascent++)
            {
                string name = MatchNaming.GetAscentDisplayName(ascent);
                double mult = EloEngine.GetModeMultiplier(PcsrRuleFormat.StandardAllPeak, ascent);
                flow.AppendTableRow(name, mult.ToString("F2") + "x");
            }
            // 单群系冲刺: 按路线号分别列出 (1 海岸 / 2 雨林·森蕈 / 3 雪山·方山 / 4 火山·雾沼)
            int sprintAscent = 0;
            for (int route = 1; route <= EloEngine.SprintRouteMax; route++)
            {
                flow.AppendTableRow(
                    CsrLoc.T("handbook.rules.mult.sprint_r" + route),
                    EloEngine.GetModeMultiplier(PcsrRuleFormat.BiomeSprint, sprintAscent, route).ToString("F2") + "x");
            }
            flow.Paragraph(CsrLoc.T("handbook.rules.mult.sprint_remap"));
            flow.Gap(12f);

            // 二、核心对局法则
            flow.Paragraph(CsrLoc.T("handbook.rules.fair.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.rules.fair.body"));

            // 三、零和 ELO、进度补偿与段位体系
            flow.Paragraph(CsrLoc.T("handbook.rules.elo.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.rules.elo.body"));
            flow.Paragraph(CsrLoc.T("handbook.rules.tiers.caption"), 19f, PeakWindowStyle.Heading, 12f, true);
            flow.AppendTierHeader();
            AppendTierRows(flow);
            flow.Gap(12f);

            // 四、全维度 PB 台账与赛后分段对比
            flow.Paragraph(CsrLoc.T("handbook.rules.record.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.rules.record.body"));

            // 五、公平竞赛与防刷分机制
            flow.Paragraph(CsrLoc.T("handbook.rules.anti.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.rules.anti.body"));

            // 六、全服聊天室、官方通告与高光播报
            flow.Paragraph(CsrLoc.T("handbook.rules.social.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.rules.social.body"), 19f, null, 30f);

            EndFlow(area, flow);
        }

        // 段位表按 TierCatalog 实际阈值生成, 避免文档与代码各写一份
        // 段位名加粗并用该段配色; 门槛与小段全是数字, 一律不加粗
        private static void AppendTierRows(PcsrSettingsFlow flow)
        {
            int[] floors = new int[] { 2000, 1500, 1200, 900, 600, 0 };
            for (int i = 0; i < floors.Length; i++)
            {
                int floor = floors[i];
                TierCatalog.TierDef def = TierCatalog.GetDef(floor);
                if (def.Floor != floor) continue;

                string name = PcsrColors.WrapBold(def.LightHex, TierCatalog.GetTierBaseName(floor));
                if (def.NoDivision)
                {
                    flow.AppendTableRow3(name,
                        CsrLoc.T("handbook.rules.tiers.top", floor),
                        CsrLoc.T("handbook.rules.tiers.nodiv"));
                    continue;
                }

                int upper = i == 0 ? floor + 199 : floors[i - 1] - 1;
                string range = CsrLoc.T("handbook.rules.tiers.range", floor, upper);
                string div = CsrLoc.T("handbook.rules.tiers.div", def.Floor, def.Div2Floor, def.Div3Floor);
                flow.AppendTableRow3(name, range, div);
            }
        }

        // 分组框内外边距
        private const float GroupPadX = 22f;
        private const float GroupTopPad = 16f;
        private const float GroupBottomPad = 18f;
        private const float GroupGap = 16f;

        private void BuildSettingsPage(GameObject page)
        {
            PeakWindowStyle.ScrollArea area;
            PcsrSettingsFlow flow = BeginFlow(page, out area);

            Plugin plugin = Plugin.Instance;

            // 每个分组独立排一遍, 才知道框要画多高; 排完后把内容整体塞进框内
            flow.Advance(BuildSettingGroup(flow,
                CsrLoc.T("handbook.set.sec.regular"),
                delegate (PcsrSettingsFlow g)
                {
                    if (plugin == null) return;
                    g.Choice(CsrLoc.T("handbook.set.lang.title"), CsrLoc.T("handbook.set.lang.desc"),
                        new string[] { CsrLoc.T("handbook.set.lang.on"), CsrLoc.T("handbook.set.lang.off") },
                        delegate { return plugin.PreferChineseUi.Value ? 0 : 1; },
                        delegate (int i)
                        {
                            plugin.PreferChineseUi.Value = i == 0;
                            // 立即切语言: 整本手册会跟着原地重建 (含本行)
                            CsrLoc.Current = i == 0 ? CsrLanguage.ZhCn : CsrLanguage.EnUs;
                        }, 130f);

                    g.Key(CsrLoc.T("handbook.set.menukey.title"), CsrLoc.T("handbook.set.menukey.desc"),
                        plugin.ToggleMenuKey, BeginCapture);

                    g.Toggle(CsrLoc.T("handbook.set.streamer.title"), CsrLoc.T("handbook.set.streamer.desc"),
                        delegate { return plugin.StreamerMode.Value; },
                        delegate (bool v) { plugin.StreamerMode.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.sfx.title"), CsrLoc.T("handbook.set.sfx.desc"),
                        delegate { return plugin.EnableSfx.Value; },
                        delegate (bool v) { plugin.EnableSfx.Value = v; });

                    g.Slider(CsrLoc.T("handbook.set.vol.title"), CsrLoc.T("handbook.set.vol.desc"),
                        delegate { return plugin.SfxVolume.Value; },
                        delegate (float v) { plugin.SfxVolume.Value = v; });
                }));

            // 观战体验设置
            flow.Advance(BuildSettingGroup(flow,
                CsrLoc.T("handbook.set.sec.spectator"),
                delegate (PcsrSettingsFlow g)
                {
                    if (plugin == null) return;
                    g.Note(CsrLoc.T("handbook.set.spectator.hint"), 16f, PeakWindowStyle.TextMuted, 14f);

                    g.Choice(CsrLoc.T("handbook.set.spec.dist.title"), CsrLoc.T("handbook.set.spec.dist.desc"),
                        new string[] { "0 (FP)", "9", "15" },
                        delegate
                        {
                            float v = plugin.SpectatorDefaultAttachDistance != null ? plugin.SpectatorDefaultAttachDistance.Value : 0f;
                            if (v < 4.5f) return 0;
                            if (v < 12f) return 1;
                            return 2;
                        },
                        delegate (int i)
                        {
                            if (plugin.SpectatorDefaultAttachDistance != null)
                            {
                                plugin.SpectatorDefaultAttachDistance.Value = i == 0 ? 0f : (i == 1 ? 9f : 15f);
                            }
                        }, 88f);

                    g.Toggle(CsrLoc.T("handbook.set.spec.fp.title"), CsrLoc.T("handbook.set.spec.fp.desc"),
                        delegate { return plugin.SpectatorFirstPersonLook == null || plugin.SpectatorFirstPersonLook.Value; },
                        delegate (bool v) { if (plugin.SpectatorFirstPersonLook != null) plugin.SpectatorFirstPersonLook.Value = v; });

                    g.Choice(CsrLoc.T("handbook.set.spec.itemop.title"), CsrLoc.T("handbook.set.spec.itemop.desc"),
                        new string[] { "20%", "40%", "60%", "80%", "100%" },
                        delegate
                        {
                            float v = plugin.SpectatorFirstPersonItemOpacity != null ? plugin.SpectatorFirstPersonItemOpacity.Value : 1f;
                            if (v < 0.3f) return 0;
                            if (v < 0.5f) return 1;
                            if (v < 0.7f) return 2;
                            if (v < 0.9f) return 3;
                            return 4;
                        },
                        delegate (int i)
                        {
                            if (plugin.SpectatorFirstPersonItemOpacity != null)
                            {
                                float[] steps = { 0.2f, 0.4f, 0.6f, 0.8f, 1f };
                                if (i >= 0 && i < steps.Length) plugin.SpectatorFirstPersonItemOpacity.Value = steps[i];
                            }
                        }, 64f);

                    g.Toggle(CsrLoc.T("handbook.set.spec.hud.title"), CsrLoc.T("handbook.set.spec.hud.desc"),
                        delegate { return plugin.SpectatorSyncNativeHud == null || plugin.SpectatorSyncNativeHud.Value; },
                        delegate (bool v) { if (plugin.SpectatorSyncNativeHud != null) plugin.SpectatorSyncNativeHud.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.spec.hudsfx.title"), CsrLoc.T("handbook.set.spec.hudsfx.desc"),
                        delegate { return plugin.SpectatorHudStaminaSfx != null && plugin.SpectatorHudStaminaSfx.Value; },
                        delegate (bool v) { if (plugin.SpectatorHudStaminaSfx != null) plugin.SpectatorHudStaminaSfx.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.spec.world.title"), CsrLoc.T("handbook.set.spec.world.desc"),
                        delegate { return plugin.SpectatorWorldSyncEnabled == null || plugin.SpectatorWorldSyncEnabled.Value; },
                        delegate (bool v) { if (plugin.SpectatorWorldSyncEnabled != null) plugin.SpectatorWorldSyncEnabled.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.spec.showall.title"), CsrLoc.T("handbook.set.spec.showall.desc"),
                        delegate { return plugin.SpectatorPlacementShowAll != null && plugin.SpectatorPlacementShowAll.Value; },
                        delegate (bool v) { if (plugin.SpectatorPlacementShowAll != null) plugin.SpectatorPlacementShowAll.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.spec.numb.title"), CsrLoc.T("handbook.set.spec.numb.desc"),
                        delegate { return plugin.SpectatorNumbHudMask == null || plugin.SpectatorNumbHudMask.Value; },
                        delegate (bool v) { if (plugin.SpectatorNumbHudMask != null) plugin.SpectatorNumbHudMask.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.spec.blind.title"), CsrLoc.T("handbook.set.spec.blind.desc"),
                        delegate { return plugin.SpectatorBlindWhiteout != null && plugin.SpectatorBlindWhiteout.Value; },
                        delegate (bool v) { if (plugin.SpectatorBlindWhiteout != null) plugin.SpectatorBlindWhiteout.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.spec.noui.title"), CsrLoc.T("handbook.set.spec.noui.desc"),
                        delegate { return plugin.SpectatorNoUi != null && plugin.SpectatorNoUi.Value; },
                        delegate (bool v) { if (plugin.SpectatorNoUi != null) plugin.SpectatorNoUi.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.spec.nouitop.title"), CsrLoc.T("handbook.set.spec.nouitop.desc"),
                        delegate { return plugin.SpectatorNoUiHideTop == null || plugin.SpectatorNoUiHideTop.Value; },
                        delegate (bool v) { if (plugin.SpectatorNoUiHideTop != null) plugin.SpectatorNoUiHideTop.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.replay.defog.title"), CsrLoc.T("handbook.set.replay.defog.desc"),
                        delegate { return plugin.ReplayDefogEnabled == null || plugin.ReplayDefogEnabled.Value; },
                        delegate (bool v) { if (plugin.ReplayDefogEnabled != null) plugin.ReplayDefogEnabled.Value = v; });
                }));

            // 全服聊天室与播报设置
            flow.Advance(BuildSettingGroup(flow,
                CsrLoc.T("handbook.set.sec.chatroom"),
                delegate (PcsrSettingsFlow g)
                {
                    if (plugin == null) return;
                    g.Note(CsrLoc.T("handbook.set.chatroom.hint"), 16f, PeakWindowStyle.TextMuted, 14f);

                    g.Toggle(CsrLoc.T("handbook.set.gchat.title"), CsrLoc.T("handbook.set.gchat.desc"),
                        delegate { return plugin.EnableGlobalChat != null && plugin.EnableGlobalChat.Value; },
                        delegate (bool v) { if (plugin.EnableGlobalChat != null) plugin.EnableGlobalChat.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.gsfx.title"), CsrLoc.T("handbook.set.gsfx.desc"),
                        delegate { return plugin.EnableGlobalChatSfx != null && plugin.EnableGlobalChatSfx.Value; },
                        delegate (bool v) { if (plugin.EnableGlobalChatSfx != null) plugin.EnableGlobalChatSfx.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.ghl.title"), CsrLoc.T("handbook.set.ghl.desc"),
                        delegate { return plugin.EnableGlobalHighlightDisplay != null && plugin.EnableGlobalHighlightDisplay.Value; },
                        delegate (bool v) { if (plugin.EnableGlobalHighlightDisplay != null) plugin.EnableGlobalHighlightDisplay.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.sharehl.title"), CsrLoc.T("handbook.set.sharehl.desc"),
                        delegate { return plugin.EnableShareHighlights != null && plugin.EnableShareHighlights.Value; },
                        delegate (bool v) { if (plugin.EnableShareHighlights != null) plugin.EnableShareHighlights.Value = v; });
                }));

            flow.Advance(BuildSettingGroup(flow,
                CsrLoc.T("handbook.set.sec.cloud"),
                delegate (PcsrSettingsFlow g)
                {
                    g.Note(CsrLoc.T("handbook.set.endpoint.note"), 17f, PeakWindowStyle.TextMuted, 14f);
                    if (plugin == null) return;

                    // 直接读写 cfg: CloudLadderClient 每次请求都重新解析地址, 所以改完立即生效
                    g.Choice(CsrLoc.T("handbook.set.endpoint.title"), CsrLoc.T("handbook.set.endpoint.desc"),
                        new string[]
                        {
                            CsrLoc.T("handbook.set.endpoint.auto"),
                            CsrLoc.T("handbook.set.endpoint.direct"),
                            CsrLoc.T("handbook.set.endpoint.legacy")
                        },
                        delegate { return plugin.CloudEndpointMode.Value; },
                        delegate (int i)
                        {
                            if (!ClickGuard.Allow("handbook.endpoint", 1.5f)) return;
                            plugin.CloudEndpointMode.Value = i;
                            // 先清掉旧接入点的缓存与在途标记, 否则 Refresh* 会被挡回
                            CloudLadderClient.ResetChannelState();
                            LadderSyncService svc = LadderSyncService.Instance;
                            if (svc != null)
                            {
                                svc.ResetForEndpointSwitch();
                                svc.RefreshLeaderboard(true);
                                svc.RefreshHistory(true);
                                svc.SyncMyCloudProfile();
                                svc.RefreshVersionCheck(true);
                            }
                            PcsrLog.LogInfo("[PeakCSR] 云端接入点已切换: " + DescribeActiveBase());
                        }, 150f);

                    // 这行文本必须进刷新回调: 否则切完接入点还显示旧地址
                    g.InfoLineRefreshable("", delegate { return DescribeActiveBase(); });
                }));

#if PCSR_DEV
            // 高级 · 诊断: 仅开发构建出现的排障入口, 发布包不显示该分组
            flow.Advance(BuildSettingGroup(flow,
                CsrLoc.T("handbook.set.sec.advanced"),
                delegate (PcsrSettingsFlow g)
                {
                    // 用 Note: 分组框本身已有底色, 再套 Paragraph 的卡片就成了框中框
                    g.Note(CsrLoc.T("handbook.set.sec.advanced.hint"), 17f, PeakWindowStyle.TextMuted, 14f);
                    if (plugin == null) return;
                    g.Toggle(CsrLoc.T("handbook.set.logopen.title"), CsrLoc.T("handbook.set.logopen.desc"),
                        delegate { return plugin.LogWindowAutoOpen.Value; },
                        delegate (bool v) { plugin.LogWindowAutoOpen.Value = v; });

                    g.Toggle(CsrLoc.T("handbook.set.logfilter.title"), CsrLoc.T("handbook.set.logfilter.desc"),
                        delegate { return plugin.LogWindowFilterPeakCsr.Value; },
                        delegate (bool v) { plugin.LogWindowFilterPeakCsr.Value = v; });

                    g.Key(CsrLoc.T("handbook.set.logkey.title"), CsrLoc.T("handbook.set.logkey.desc"),
                        plugin.LogWindowHotkey, BeginCapture);
                }));
#endif

            flow.Advance(BuildSettingGroup(flow,
                CsrLoc.T("handbook.set.sec.dev"),
                delegate (PcsrSettingsFlow g) { BuildDevGroup(g); }));

            // 初始选中态/滑条值/键位文案都由刷新回调写入, 内容全部建完跑一次
            flow.RefreshAll();
            EndFlow(area, flow);
        }

        // 开发者区域
        private void BuildDevGroup(PcsrSettingsFlow g)
        {
            if (!_devUnlocked)
            {
                g.Note(CsrLoc.T("handbook.set.dev.hint"), 17f, PeakWindowStyle.TextMuted, 14f);
                g.TextField(CsrLoc.T("handbook.set.dev.pass"), CsrLoc.T("handbook.set.dev.pass.desc"),
                    32, OnDevPasswordCommit);
                // 上一次提交的反馈 (成功/失败) 在整页重建后仍要能看到
                if (!string.IsNullOrEmpty(_devMessage))
                {
                    g.Note(_devMessage, 16f, PeakWindowStyle.TextMuted, 12f);
                }
                return;
            }

            g.Note(CsrLoc.T("handbook.set.dev.behavior.group"), 16f, PeakWindowStyle.TextMuted, 8f);
            g.ActionButtonGrid(new[]
            {
                CsrLoc.T("handbook.set.dev.behavior.warn"),
                CsrLoc.T("handbook.set.dev.behavior.cool"),
                CsrLoc.T("handbook.set.dev.behavior.marked_warn"),
                CsrLoc.T("handbook.set.dev.behavior.marked_cool"),
                CsrLoc.T("handbook.set.dev.behavior.malicious"),
                CsrLoc.T("handbook.set.dev.broadcast")
            }, new Action[]
            {
                delegate { BehaviorPenaltyToast.ShowPreview(0); },
                delegate { BehaviorPenaltyToast.ShowPreview(1); },
                delegate { BehaviorPenaltyToast.ShowPreview(2); },
                delegate { BehaviorPenaltyToast.ShowPreview(3); },
                delegate { BehaviorPenaltyToast.ShowPreview(4); },
                delegate { BroadcastNoticeToast.ShowPreview(); }
            }, 3);

            g.Gap(4f);
            g.Note(CsrLoc.T("handbook.set.dev.preview"), 16f, PeakWindowStyle.TextMuted, 8f);
            g.ActionButtonGrid(new[]
            {
                CsrLoc.T("handbook.set.dev.pb.allpeak"),
                CsrLoc.T("handbook.set.dev.pb.ascent"),
                CsrLoc.T("handbook.set.dev.pb.sprint"),
                CsrLoc.T("handbook.set.dev.pb.segment"),
                CsrLoc.T("handbook.set.dev.pb.purebody_allpeak"),
                CsrLoc.T("handbook.set.dev.pb.purebody_ascent"),
                CsrLoc.T("handbook.set.dev.pb.purebody_segment")
            }, new Action[]
            {
                delegate { PbBreakToast.ShowPreview(PbCategory.AllPeak); },
                delegate { PbBreakToast.ShowPreview(PbCategory.Ascent); },
                delegate { PbBreakToast.ShowPreview(PbCategory.SprintBiome); },
                delegate { PbBreakToast.ShowPreview(PbCategory.BiomeSegment); },
                delegate { PbBreakToast.ShowPreview(PbCategory.AllPeak, PcsrPlaystyle.PureBody); },
                delegate { PbBreakToast.ShowPreview(PbCategory.Ascent, PcsrPlaystyle.PureBody); },
                delegate { PbBreakToast.ShowPreview(PbCategory.BiomeSegment, PcsrPlaystyle.PureBody); }
            }, 3);
        }

        private void OnDevPasswordCommit(string value)
        {
            bool ok = value != null && value.Trim() == DevPassword;
            _devUnlocked = ok;
            _devMessage = CsrLoc.T(ok ? "handbook.set.dev.ok" : "handbook.set.dev.bad");
            PcsrSfx.Play(PcsrSfxId.UiClick);
            // 解锁后要立刻长出功能按钮: 原地销毁并重建设置页
            DestroyPage((int)Tab.Settings);
            SetTab(Tab.Settings);
        }

        // 当前生效的云端地址, 直接问客户端 (它会按接入点策略现算)
        // 自动模式下把整条通道链一起显示, 玩家一眼能看出故障切换顺序
        private static string DescribeActiveBase()
        {
            try
            {
                LadderSyncService svc = LadderSyncService.Instance;
                string url = svc != null ? svc.ActiveEndpointUrl() : "";
                if (string.IsNullOrEmpty(url)) return "-";
                System.Collections.Generic.List<string> chain = svc != null ? svc.EndpointChain() : null;
                if (chain != null && chain.Count > 1)
                {
                    return url + "\n" + string.Join(" → ", chain.ToArray());
                }
                return url;
            }
            catch
            {
                return "-";
            }
        }

        // 画一个分组大框并把内容塞进去; 返回该组占用的总高度 (含组间距)
        private static float BuildSettingGroup(PcsrSettingsFlow flow,
            string title, Action<PcsrSettingsFlow> build)
        {
            float boxW = flow.Width - flow.SidePadValue * 2f;
            float top = flow.Height;

            // 先建成固定高度, 内容排完再回写
            RectTransform box = UiKit.CreateCard(flow.Host, "SetCard" + Mathf.RoundToInt(top), "",
                flow.SidePadValue, top, boxW, 200f);

            // 宽度给满, 内缩完全交给 sidePad
            PcsrSettingsFlow inner = flow.CreateSubFlow(box, boxW, GroupPadX);

            // 分组标题固定在第一行, 正文从它下方开始
            TextMeshProUGUI head = UiKit.CreateText(box, "SetGroupHead", title, 22f,
                PeakWindowStyle.Heading, GroupPadX, GroupTopPad, boxW - GroupPadX * 2f, 30f);
            head.fontStyle = FontStyles.Bold;

            // 内容先用一个零高占位把游标顶到标题下方, 再交给 sub flow
            inner.Advance(GroupTopPad + 30f + 10f);
            build(inner);

            float contentH = inner.Height + GroupBottomPad;
            UiKit.ResizeCard(box, boxW - 6f, contentH - 6f);
            return contentH + GroupGap;
        }

        private void BuildAboutPage(GameObject page)
        {
            PeakWindowStyle.ScrollArea area;
            PcsrSettingsFlow flow = BeginFlow(page, out area);

            flow.Paragraph(CsrLoc.T("handbook.about.why.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.about.why.body"));

            flow.Paragraph(CsrLoc.T("handbook.about.data.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.about.data.body"));

            flow.Paragraph(CsrLoc.T("handbook.about.credit.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.about.credit.body"));

            // ---- 社区、门户与反馈: 真超链接 + 一键复制 ----
            flow.Paragraph(CsrLoc.T("handbook.about.portal.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.about.portal.body"));
            flow.LinkRow(CsrLoc.T("handbook.about.portal.site"), PortalSiteUrl);
            flow.LinkRow(CsrLoc.T("handbook.about.portal.github"), GitHubUrl);
            flow.LinkRow(CsrLoc.T("handbook.about.portal.afdian"), AfdianUrl);

            // QQ 群: 群号只能复制, 但下方的交流群二维码可以直接扫
            flow.InfoLine(CsrLoc.T("handbook.about.portal.qq_hint"), "");
            flow.ActionButton(CsrLoc.T("handbook.about.portal.qq"), delegate
            {
                PcsrSettingsFlow.CopyToClipboard(QqGroupId);
            }, 260f);
            flow.Note(CsrLoc.T("handbook.about.portal.qq_qr"), 17f, PeakWindowStyle.TextMuted, 10f);
            ShowQr(flow, QrSprites.CommunityQqGroup, 300f, CsrLoc.T("handbook.about.sponsor.missing"));

            // ---- 赞助支持: 爱发电 + 微信收款码 ----
            flow.Paragraph(CsrLoc.T("handbook.about.sponsor.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.about.sponsor.body"));
            flow.LinkRow(CsrLoc.T("handbook.about.sponsor.afdian"), AfdianUrl);
            flow.Note(CsrLoc.T("handbook.about.sponsor.wechat"), 17f, PeakWindowStyle.TextMuted, 10f);
            ShowQr(flow, QrSprites.SponsorWechatPay, 380f, CsrLoc.T("handbook.about.sponsor.missing"));

            // ---- 免责声明 ----
            flow.Paragraph(CsrLoc.T("handbook.about.notice.title"), 22f, PeakWindowStyle.Heading, 12f, true);
            flow.Paragraph(CsrLoc.T("handbook.about.notice.affiliation"));
            flow.Paragraph(CsrLoc.T("handbook.about.notice.sfx"));
            flow.LinkRow(CsrLoc.T("handbook.about.notice.credits"), GitHubUrl + "/blob/main/docs/THIRD_PARTY_NOTICES.md");
            flow.Gap(24f);

            EndFlow(area, flow);
        }

        // 统一取二维码并排版; 资源缺失时退化成一句提示, 不会出现空卡片
        private static void ShowQr(PcsrSettingsFlow flow, string resName, float maxHeight, string missingHint)
        {
            Sprite qr = QrSprites.Get(resName);
            if (!flow.ImageBlock(qr, maxHeight))
            {
                flow.Note(missingHint, 16f, PeakWindowStyle.TextMuted, 12f);
            }
        }

        private void SetTab(Tab tab)
        {
            _tab = tab;
            // 目标页可能还没建 (懒构建), 切到才建
            bool fresh = EnsurePage((int)tab);
            for (int i = 0; i < _pages.Length; i++)
            {
                if (_pages[i] != null) _pages[i].SetActive(i == (int)tab);
            }
            SetTabStyle();

            // 新建的页在这里才复位滚动条: 此时层级已激活, 协程能正常执行
            if (fresh && _pages[(int)tab] != null)
            {
                ScrollRect scroll = _pages[(int)tab].GetComponentInChildren<ScrollRect>(true);
                if (scroll != null) scroll.StartCoroutine(ResetScrollNextFrame(scroll));
            }
        }

        // 标题栏是饱和蓝底, 选中态换紫底白字加粗, 未选中态压成半透明白
        private void SetTabStyle()
        {
            ApplyTabStyle(_tabQuick, _tab == Tab.Quick);
            ApplyTabStyle(_tabRules, _tab == Tab.Rules);
            ApplyTabStyle(_tabSettings, _tab == Tab.Settings);
            ApplyTabStyle(_tabAbout, _tab == Tab.About);
        }

        private static void ApplyTabStyle(Button pill, bool selected)
        {
            if (pill == null) return;
            Image img = pill.GetComponent<Image>();
            if (img != null)
            {
                img.color = selected
                    ? new Color(0.38f, 0.20f, 0.72f, 1f)
                    : new Color(1f, 1f, 1f, 0.18f);
            }
            TextMeshProUGUI label = pill.GetComponentInChildren<TextMeshProUGUI>(true);
            if (label != null)
            {
                label.fontStyle = selected ? FontStyles.Bold : FontStyles.Normal;
                label.color = selected ? Color.white : new Color(1f, 1f, 1f, 0.82f);
            }
        }

        // =========================================================
        // 底部版本状态条 (不参与滚动, 四个 Tab 共享)
        // =========================================================
        private void BuildFooter()
        {
            float footerY = ViewH + 16f;

            _cloudDot = PeakWindowStyle.CreateSurface(_window.Body, "CloudDot", CloudStatusColor(), 6);
            NativeUiFactory.Place((RectTransform)_cloudDot.transform, BodyPad, footerY + 9f, 11f, 11f);

            _lblCloud = UiKit.CreateText(_window.Body, "CloudLabel", CloudStatusText(),
                15f, PeakWindowStyle.TextMuted, BodyPad + 18f, footerY, 300f, 26f);

            _lblVersion = PeakWindowStyle.CreateText(_window.Body, "VersionLabel",
                CsrLoc.T("handbook.footer.version", Plugin.PluginVersion),
                15f, PeakWindowStyle.TextMuted, TextAlignmentOptions.Center);
            NativeUiFactory.Place((RectTransform)_lblVersion.transform, BodyPad, footerY, BodyW, 26f);

            _lblEnv = UiKit.CreateTextRight(_window.Body, "EnvLabel", EnvText(),
                15f, PeakWindowStyle.TextMuted, BodyPad + BodyW - 460f, footerY, 460f, 26f);
        }

        private void RefreshFooter()
        {
            if (_lblCloud != null) _lblCloud.text = CloudStatusText();
            if (_cloudDot != null) _cloudDot.color = CloudStatusColor();
            if (_lblVersion != null) _lblVersion.text = CsrLoc.T("handbook.footer.version", Plugin.PluginVersion);
            if (_lblEnv != null) _lblEnv.text = EnvText();
        }

        private static string CloudStatusText()
        {
            LadderSyncService svc = LadderSyncService.Instance;
            if (svc == null || !svc.IsCloudConfigured()) return CsrLoc.T("handbook.footer.cloud.unconfigured");
            VersionCheckInfo info = svc.VersionInfo;
            if (info == null || !info.Known) return CsrLoc.T("handbook.footer.cloud.unknown");
            if (info.IsBlocked) return CsrLoc.T("handbook.footer.cloud.blocked");
            if (info.HasUpdate) return CsrLoc.T("handbook.footer.cloud.outdated");
            return CsrLoc.T("handbook.footer.cloud.online");
        }

        private static Color CloudStatusColor()
        {
            LadderSyncService svc = LadderSyncService.Instance;
            if (svc == null || !svc.IsCloudConfigured()) return new Color(0.60f, 0.64f, 0.69f);
            VersionCheckInfo info = svc.VersionInfo;
            if (info == null || !info.Known) return new Color(0.60f, 0.64f, 0.69f);
            if (info.IsBlocked) return new Color(0.78f, 0.18f, 0.18f);
            if (info.HasUpdate) return new Color(0.85f, 0.66f, 0.10f);
            return new Color(0.12f, 0.55f, 0.29f);
        }

        private static string EnvText()
        {
            MatchCoordinator mc = MatchCoordinator.Instance;
            IRankedPeakGateway gw = mc != null ? mc.Gateway : null;
            if (gw == null) return CsrLoc.T("handbook.footer.env.unknown");

            string game = string.IsNullOrEmpty(gw.GameVersion) ? "--" : gw.GameVersion;
            string mapset = gw.MapSetHash ?? "";
            if (mapset.Length > 8) mapset = mapset.Substring(0, 8);
            if (string.IsNullOrEmpty(mapset)) mapset = "--";
            return CsrLoc.T("handbook.footer.env", game, mapset);
        }

        // =========================================================
        // 键位捕获
        // =========================================================
        private void BeginCapture(ConfigEntry<KeyCode> entry, TextMeshProUGUI label)
        {
            if (entry == null) return;
            _captureEntry = entry;
            _captureLabel = label;
            IsCapturingKey = true;
            if (label != null) label.text = CsrLoc.T("handbook.set.key.capture");
        }

        private void CancelCapture()
        {
            if (_captureEntry != null && _captureLabel != null)
            {
                _captureLabel.text = PcsrSettingsFlow.DescribeKey(_captureEntry.Value);
            }
            _captureEntry = null;
            _captureLabel = null;
            IsCapturingKey = false;
        }

        private void TickKeyCapture()
        {
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                CancelCapture();
                return;
            }
            if (Input.GetKeyDown(KeyCode.Delete) || Input.GetKeyDown(KeyCode.Backspace))
            {
                if (_captureEntry != null) _captureEntry.Value = KeyCode.None;
                CancelCapture();
                return;
            }

            EnsureCapturableKeys();
            for (int i = 0; i < _capturable.Count; i++)
            {
                if (Input.GetKeyDown(_capturable[i]))
                {
                    if (_captureEntry != null) _captureEntry.Value = _capturable[i];
                    CancelCapture();
                    return;
                }
            }
        }

        // 排除 Esc / 退格 / 删除 / 摇杆键, 这些键在捕获态有专门语义
        private static void EnsureCapturableKeys()
        {
            if (_capturable.Count > 0) return;
            foreach (KeyCode key in Enum.GetValues(typeof(KeyCode)))
            {
                if (key == KeyCode.None) continue;
                if (key == KeyCode.Escape || key == KeyCode.Backspace || key == KeyCode.Delete) continue;
                if (key.ToString().StartsWith("Joystick", StringComparison.Ordinal)) continue;
                _capturable.Add(key);
            }
        }
    }
}
