using System;
using System.Collections.Generic;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 全服公开对局记录窗口 (复刻网站战报页: 四格 KPI + 筛选胶囊 + 单栏卡片流)
    //
    // 数据来自 /api/matches/recent (服务端固定档位 5/20/40/100), 这里固定拉 100 条
    // 卡片点击: 名字区打开档案卡, 其余区域提示去网站看完整抽屉战报
    public sealed class GlobalMatchesView : MonoBehaviour
    {
        private const float CardH = 74f;
        private const float CardGap = 8f;
        private const float RowH = CardH + CardGap;

        // 顶部纵向布局 (相对 body 顶边)
        private const float KpiY = 48f;
        private const float KpiH = 86f;
        private const float FilterY = KpiY + KpiH + 10f;
        private const float FilterH = 34f;
        private const float ListTopY = FilterY + FilterH + 10f;

        // 四格 KPI 列坐标 (相对内容区左缘, 内容区宽 1248)
        private const float KpiCellW = 300f;
        private const float KpiGap = 16f;

        // 筛选胶囊: 与 MatchHistoryPanel 的 FilterChip 同风格
        private const int FilterCount = 5;
        private const float FilterChipW = 112f;
        private const float FilterGap = 6f;

        private static readonly string[] FilterKeys =
        {
            "win.gm.filter.all", "win.gm.filter.standard", "win.gm.filter.hardcore",
            "win.gm.filter.sprint", "win.gm.filter.pure"
        };

        private static GlobalMatchesView _instance;

        private RectTransform _root;
        private PeakWindowStyle.WindowParts _window;
        private TextMeshProUGUI _lblMeta;
        private PcsrScrollList _list;
        private TextMeshProUGUI _lblEmpty;

        // KPI 控件
        private TextMeshProUGUI _kpiFastestClock;
        private TextMeshProUGUI _kpiFastestWho;
        private TextMeshProUGUI _kpiAvgClock;
        private TextMeshProUGUI _kpiAvgSample;
        private TextMeshProUGUI _kpiHardcoreCount;
        private TextMeshProUGUI _kpiHardcorePct;
        private TextMeshProUGUI _kpiPureCount;
        private TextMeshProUGUI _kpiPurePct;

        // 筛选胶囊与当前筛选 (-1 = 全部)
        private readonly Button[] _filterButtons = new Button[FilterCount];
        private int _filter = -1;

        private readonly List<CloudRecentMatch> _all = new List<CloudRecentMatch>();
        private readonly List<CloudRecentMatch> _visible = new List<CloudRecentMatch>();
        private readonly List<RowWidgets> _rows = new List<RowWidgets>();

        private bool _open;
        private bool _loading;
        private string _error = "";
        private long _refreshedAtMs;
        private int _requestToken;
        // 上次绘制指纹: 条数 + 加载态 + 错误 + 筛选 + 语言
        private int _boundCount = -1;
        private bool _boundLoading;
        private string _boundError = null;
        private int _boundFilter = -2;
        private long _boundClock = -1;
        private CsrLanguage _boundLang = CsrLanguage.ZhCn;

        private sealed class RowWidgets
        {
            public Image Stripe;
            public TextMeshProUGUI WinnerName;
            public TextMeshProUGUI WinnerElo;
            public TextMeshProUGUI Vs;
            public TextMeshProUGUI LoserName;
            public TextMeshProUGUI LoserElo;
            public TextMeshProUGUI Outcome;
            public TextMeshProUGUI Time;
            public TextMeshProUGUI Meta;
        }

        public static void ShowWindow()
        {
            if (_instance == null)
            {
                GameObject go = new GameObject("PeakCSR_GlobalMatches");
                DontDestroyOnLoad(go);
                go.AddComponent<GlobalMatchesView>();
            }
            if (_instance != null) _instance.Open();
        }

        private void Awake()
        {
            _instance = this;
            CsrLoc.OnLanguageChanged += OnLanguageChanged;
        }

        private void OnDestroy()
        {
            CsrLoc.OnLanguageChanged -= OnLanguageChanged;
            if (ReferenceEquals(_instance, this)) _instance = null;
        }

        private void OnLanguageChanged()
        {
            if (!_open) return;
            LocalizedTextBinder.RefreshAll();
            _boundCount = -1;
            Refresh();
        }

        private void Open()
        {
            UiKit.EnsureEventSystem();
            NativeUiFactory.GetCanvas();
            if (_root == null) BuildUi();
            if (_root == null) return;

            bool wasOpen = _open;
            _root.gameObject.SetActive(true);
            _root.SetAsLastSibling();
            _open = true;
            PcsrSfxUi.Opened(wasOpen);
            NativeUiFactory.EnsureCanvasAlive();
            NativeUiFactory.EnsureTopMost();

            Refresh();
            RequestMatches();
        }

        private void Close()
        {
            bool wasOpen = _open;
            if (_root != null) _root.gameObject.SetActive(false);
            _open = false;
            _requestToken++;
            PcsrSfxUi.Closed(wasOpen);
        }

        private void Update()
        {
            if (!_open) return;
            if (Input.GetKeyDown(KeyCode.Escape)) Close();
        }

        // =========================================================
        // 骨架
        // =========================================================
        internal void PrewarmUi()
        {
            if (_root == null) BuildUi();
            Refresh();
            if (_root != null && _root.gameObject.activeSelf) _root.gameObject.SetActive(false);
        }

        private void BuildUi()
        {
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) return;

            GameObject rootGo = new GameObject("PcsrGlobalMatchesRoot", typeof(RectTransform));
            rootGo.transform.SetParent(canvas.transform, false);
            _root = (RectTransform)rootGo.transform;
            _root.anchorMin = Vector2.zero;
            _root.anchorMax = Vector2.one;
            _root.offsetMin = Vector2.zero;
            _root.offsetMax = Vector2.zero;

            PeakWindowStyle.CreateBackdrop(_root, "GlobalMatchesBackdrop");

            const float w = MenuLayout.BoardWindowWidth;
            const float h = MenuLayout.BoardWindowHeight;
            const float titleH = MenuLayout.BoardTitleBarHeight;
            _window = PeakWindowStyle.CreateWindow(_root, "PcsrGlobalMatches", w, h, titleH,
                CsrLoc.T("win.gm.title"), "");

            TextMeshProUGUI title = _window.Title;
            if (title != null)
            {
                RectTransform rt = title.transform as RectTransform;
                if (rt != null) NativeUiFactory.Place(rt, 30f, 0f, w - 60f - 130f, titleH);
                title.textWrappingMode = TextWrappingModes.NoWrap;
                title.overflowMode = TextOverflowModes.Overflow;
                title.alignment = TextAlignmentOptions.Left;
                LocalizedTextBinder.Bind(title, "win.gm.title");
            }

            Button close = PeakWindowStyle.CreatePill(_window.TitleBar, "GlobalMatchesClose", "X",
                w - 14f - 72f, 20f, 48f, 42f, 24f);
            UiKit.TintOnBar(close);
            close.onClick.AddListener(new UnityAction(Close));

            RectTransform body = _window.Body;
            float inner = w - 52f;

            BuildToolbar(body, w, inner);
            BuildKpi(body, inner);
            BuildFilters(body, inner);
            BuildList(body, h, titleH, inner);

            _root.gameObject.SetActive(false);
        }

        private void BuildToolbar(RectTransform body, float w, float inner)
        {
            _lblMeta = UiKit.CreateText(body, "GlobalMatchesMeta", "", 17f, PeakWindowStyle.TextMuted,
                26f, 8f, inner - 220f, 26f);
            Button refresh = PeakWindowStyle.CreatePill(body, "GlobalMatchesRefresh",
                CsrLoc.T("win.gm.refresh"), w - 52f - 200f, 4f, 200f, 36f, 17f);
            refresh.onClick.AddListener(new UnityAction(OnRefreshClicked));
            LocalizedTextBinder.BindPill(refresh, "win.gm.refresh");
        }

        private void BuildKpi(RectTransform body, float inner)
        {
            float totalW = KpiCellW * 4f + KpiGap * 3f;
            float gap = totalW < inner ? (inner - KpiCellW * 4f) / 3f : KpiGap;
            for (int i = 0; i < 4; i++)
            {
                float x = 26f + i * (KpiCellW + gap);
                Image cell = PeakWindowStyle.CreateSurface(body, "KpiCell" + i, PeakWindowStyle.BoxFill, 10);
                RectTransform cellRt = (RectTransform)cell.transform;
                NativeUiFactory.Place(cellRt, x, KpiY, KpiCellW, KpiH);
                cell.raycastTarget = false;

                TextMeshProUGUI cap = UiKit.CreateText(cellRt, "KpiCap" + i, "", 14f,
                    PeakWindowStyle.TextMuted, 16f, 10f, KpiCellW - 32f, 20f);
                LocalizedTextBinder.Bind(cap, KpiCapKey(i));

                TextMeshProUGUI val = UiKit.CreateText(cellRt, "KpiVal" + i, "—", 26f,
                    PeakWindowStyle.TextPrimary, 16f, 32f, KpiCellW - 32f, 34f);
                TextMeshProUGUI sub = UiKit.CreateText(cellRt, "KpiSub" + i, "", 13f,
                    PeakWindowStyle.TextMuted, 16f, 64f, KpiCellW - 32f, 18f);
                if (i == 0)
                {
                    _kpiFastestClock = val;
                    _kpiFastestWho = sub;
                }
                else if (i == 1)
                {
                    _kpiAvgClock = val;
                    _kpiAvgSample = sub;
                }
                else if (i == 2)
                {
                    _kpiHardcoreCount = val;
                    _kpiHardcorePct = sub;
                }
                else
                {
                    _kpiPureCount = val;
                    _kpiPurePct = sub;
                }
            }
        }

        private static string KpiCapKey(int index)
        {
            switch (index)
            {
                case 0: return "win.gm.kpi.fastest";
                case 1: return "win.gm.kpi.avg";
                case 2: return "win.gm.kpi.hardcore";
                default: return "win.gm.kpi.pure";
            }
        }

        private void BuildFilters(RectTransform body, float inner)
        {
            for (int i = 0; i < FilterCount; i++)
            {
                int captured = i;
                Button btn = PeakWindowStyle.CreatePill(body, "GlobalMatchesFilter" + i,
                    CsrLoc.T(FilterKeys[i]), 26f + i * (FilterChipW + FilterGap), FilterY, FilterChipW, FilterH, 15f);
                btn.onClick.AddListener(new UnityAction(() => OnFilterClicked(captured)));
                LocalizedTextBinder.BindPill(btn, FilterKeys[i]);
                _filterButtons[i] = btn;
            }
        }

        private void BuildList(RectTransform body, float h, float titleH, float inner)
        {
            float listH = h - titleH - ListTopY - 30f;
            // 行高 = 卡片高, 行间距 = CardGap, stride 与 RowH 一致
            _list = PcsrScrollList.Create(body, "GlobalMatchesList", 26f, ListTopY, inner, listH,
                CardH, Mathf.CeilToInt(listH / RowH) + 1, CardGap);
            _list.SetRowBinder(delegate (int idx, RectTransform rowRt)
            {
                EnsureRowWidgets(idx, rowRt);
            });
            _list.SetClickHandler(OnRowClicked);
            _list.SetScrollChangedHandler(FillRows);

            _lblEmpty = UiKit.CreateText(body, "GlobalMatchesEmpty", CsrLoc.T("win.gm.empty"),
                20f, PeakWindowStyle.TextMuted, 26f, ListTopY + 14f, inner, 30f);
            LocalizedTextBinder.Bind(_lblEmpty, "win.gm.empty");
        }

        private void EnsureRowWidgets(int idx, RectTransform rowRt)
        {
            while (_rows.Count <= idx)
            {
                int poolIdx = _rows.Count;
                RowWidgets rw = new RowWidgets();

                // 卡片底板: 固定浅色块, 斑马纹只区分奇偶行, 不挡点击
                Image stripe = PeakWindowStyle.CreateSurface(rowRt, "Stripe", PeakWindowStyle.BoxFill, 8);
                RectTransform strt = (RectTransform)stripe.transform;
                strt.anchorMin = Vector2.zero;
                strt.anchorMax = Vector2.one;
                strt.offsetMin = Vector2.zero;
                strt.offsetMax = Vector2.zero;
                stripe.raycastTarget = false;
                rw.Stripe = stripe;

                // 列坐标一律是「卡片宽度百分比」(左缘, 右缘), 左右颠倒会导致矩形宽度为负整格消失
                // 左侧胜方: 姓名靠右对齐, ELO 行在其下
                rw.WinnerName = MakeCell(rowRt, "WinnerName", 0.02f, 0.31f, TextAlignmentOptions.Right, 19f, 10f, 28f);
                AddNameHit(rowRt, "WinnerHit", 0.02f, 0.31f, 10f, 28f, poolIdx, true);
                rw.WinnerElo = MakeCell(rowRt, "WinnerElo", 0.02f, 0.31f, TextAlignmentOptions.Right, 14f, 40f, 22f);
                rw.WinnerElo.margin = new Vector4(0f, 0f, 14f, 0f);

                rw.Vs = MakeCell(rowRt, "Vs", 0.32f, 0.38f, TextAlignmentOptions.Center, 15f, 22f, 24f);

                // 右侧败方: 姓名靠左对齐
                rw.LoserName = MakeCell(rowRt, "LoserName", 0.39f, 0.68f, TextAlignmentOptions.Left, 19f, 10f, 28f);
                AddNameHit(rowRt, "LoserHit", 0.39f, 0.68f, 10f, 28f, poolIdx, false);
                rw.LoserElo = MakeCell(rowRt, "LoserElo", 0.39f, 0.68f, TextAlignmentOptions.Left, 14f, 40f, 22f);
                rw.LoserElo.margin = new Vector4(18f, 0f, 0f, 0f);

                // 右列: 用时 / 结束原因 + 结算时间 + 模式信息
                rw.Outcome = MakeCell(rowRt, "Outcome", 0.70f, 0.98f, TextAlignmentOptions.Right, 20f, 8f, 26f);
                rw.Time = MakeCell(rowRt, "Time", 0.70f, 0.98f, TextAlignmentOptions.Right, 12f, 35f, 17f);
                rw.Meta = MakeCell(rowRt, "Meta", 0.70f, 0.98f, TextAlignmentOptions.Right, 12f, 53f, 16f);

                _rows.Add(rw);
            }
        }

        // xLeftPct / xRightPct 均为卡片宽度百分比 (左缘与右缘, 必须左 < 右)
        // 用 Overflow + 手工截断: 中文 fallback 与 Ellipsis 组合会导致整行变成空网格
        private static TextMeshProUGUI MakeCell(RectTransform row, string name,
            float xLeftPct, float xRightPct, TextAlignmentOptions align, float size,
            float yTopPx = 12f, float heightPx = 28f)
        {
            TextMeshProUGUI t = PeakWindowStyle.CreateText(row, name, "", size, PeakWindowStyle.TextPrimary, align);
            PlaceCellRect((RectTransform)t.transform, xLeftPct, xRightPct, yTopPx, heightPx);
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.overflowMode = TextOverflowModes.Overflow;
            t.margin = Vector4.zero;
            return t;
        }

        private static void PlaceCellRect(RectTransform rt, float xLeftPct, float xRightPct,
            float yTopPx, float heightPx)
        {
            rt.anchorMin = new Vector2(xLeftPct, 1f);
            rt.anchorMax = new Vector2(xRightPct, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.offsetMin = new Vector2(0f, -(yTopPx + heightPx));
            rt.offsetMax = new Vector2(0f, -yTopPx);
        }

        // 名字透明点击层: 点在名字上打开对应选手的档案卡, 不触发整行点击
        private void AddNameHit(RectTransform row, string name, float xLeftPct, float xRightPct,
            float yTopPx, float heightPx, int poolIdx, bool winner)
        {
            Image hit = PeakWindowStyle.CreateSurface(row, name, new Color(1f, 1f, 1f, 0f), 4);
            PlaceCellRect((RectTransform)hit.transform, xLeftPct, xRightPct, yTopPx, heightPx);
            hit.raycastTarget = true;
            Button btn = hit.gameObject.AddComponent<Button>();
            btn.targetGraphic = hit;
            btn.transition = Selectable.Transition.None;
            btn.onClick.AddListener(new UnityAction(() => OnNameClicked(poolIdx, winner)));
        }

        private void OnNameClicked(int poolIdx, bool winner)
        {
            int dataIndex = (_list != null ? _list.VisibleStartIndex : 0) + poolIdx;
            if (dataIndex < 0 || dataIndex >= _visible.Count) return;
            CloudRecentMatch m = _visible[dataIndex];
            if (m == null) return;
            string steamId = winner ? m.WinnerSteamId : m.LoserSteamId;
            string name = winner ? m.WinnerName : m.LoserName;
            if (string.IsNullOrEmpty(steamId)) return;
            if (!ClickGuard.Allow("gm.name", steamId, 1f)) return;
            ProfileCardView.ShowProfileByEntry(new CloudRankEntry
            {
                SteamId = steamId,
                Nickname = name,
                PlayerName = name
            });
        }

        // =========================================================
        // 交互
        // =========================================================
        private void OnFilterClicked(int index)
        {
            int next = index == 0 ? -1 : index - 1;
            if (next == _filter) return;
            _filter = next;
            RefreshChipStates();
            RebuildVisible();
            _boundCount = -1;
            if (_list != null) _list.ScrollBy(-_list.ScrollOffset);
            Refresh();
        }

        private void RefreshChipStates()
        {
            PeakWindowStyle.SetPillSelected(_filterButtons[0], _filter < 0);
            PeakWindowStyle.SetPillSelected(_filterButtons[1], _filter == 0);
            PeakWindowStyle.SetPillSelected(_filterButtons[2], _filter == 1);
            PeakWindowStyle.SetPillSelected(_filterButtons[3], _filter == 2);
            PeakWindowStyle.SetPillSelected(_filterButtons[4], _filter == 3);
        }

        private void OnRefreshClicked()
        {
            if (!ClickGuard.Allow("gm.refresh", 1.5f)) return;
            RequestMatches();
        }

        private void OnRowClicked(int dataIndex)
        {
            if (dataIndex < 0 || dataIndex >= _visible.Count) return;
            CloudRecentMatch m = _visible[dataIndex];
            if (m == null) return;
            // 卡片点击默认打开胜方档案 (与网站卡片点名字一致); 详情提示去网站
            if (string.IsNullOrEmpty(m.WinnerSteamId)) return;
            if (!ClickGuard.Allow("gm.card", m.WinnerSteamId, 1f)) return;
            ProfileCardView.ShowProfileByEntry(new CloudRankEntry
            {
                SteamId = m.WinnerSteamId,
                Nickname = m.WinnerName,
                PlayerName = m.WinnerName
            });
        }

        // =========================================================
        // 数据
        // =========================================================
        private void RequestMatches()
        {
            LadderSyncService svc = LadderSyncService.Instance;
            if (svc == null)
            {
                _loading = false;
                _error = "service_not_ready";
                Refresh();
                return;
            }
            _loading = true;
            _error = "";
            int token = ++_requestToken;
            Refresh();
            svc.FetchRecentMatches(100, delegate (RecentMatchesResult res)
            {
                if (token != _requestToken) return;
                _loading = false;
                if (res == null || !res.Ok)
                {
                    _error = res != null ? res.Error : "request_failed";
                    Refresh();
                    return;
                }
                _error = "";
                _refreshedAtMs = res.RefreshedAtMs;
                _all.Clear();
                _all.AddRange(res.Matches);
                RebuildVisible();
                Refresh();
            });
        }

        private void RebuildVisible()
        {
            _visible.Clear();
            for (int i = 0; i < _all.Count; i++)
            {
                CloudRecentMatch m = _all[i];
                if (m == null) continue;
                if (_filter == 0 && m.Format != 0) continue;
                if (_filter == 1 && m.Format != 1) continue;
                if (_filter == 2 && m.Format != 2) continue;
                if (_filter == 3 && m.Playstyle != 1) continue;
                _visible.Add(m);
            }
        }

        // =========================================================
        // 刷新绘制
        // =========================================================
        private void Refresh()
        {
            UiKit.Safe(delegate
            {
                CsrLanguage lang = CsrLoc.Current;
                if (_boundCount == _all.Count && _boundLoading == _loading
                    && _boundError == _error && _boundFilter == _filter
                    && _boundClock == _refreshedAtMs && _boundLang == lang)
                {
                    return;
                }
                _boundCount = _all.Count;
                _boundLoading = _loading;
                _boundError = _error;
                _boundFilter = _filter;
                _boundClock = _refreshedAtMs;
                _boundLang = lang;

                RefreshChipStates();
                RefreshMeta();
                RefreshKpi();

                if (_list != null)
                {
                    _list.SetItemCount(_visible.Count);
                }
                // 首帧 rect 宽度还没布局算出来时 FitText 无法截断, 强制刷新一次
                Canvas.ForceUpdateCanvases();
                if (_lblEmpty != null)
                {
                    bool empty = !_loading && string.IsNullOrEmpty(_error) && _visible.Count == 0;
                    if (_lblEmpty.gameObject.activeSelf != empty) _lblEmpty.gameObject.SetActive(empty);
                }
                FillRows();
            });
        }

        private void RefreshMeta()
        {
            if (_lblMeta == null) return;
            if (_loading)
            {
                _lblMeta.text = CsrLoc.T("win.gm.loading");
            }
            else if (!string.IsNullOrEmpty(_error))
            {
                _lblMeta.text = CsrLoc.T("win.gm.error", _error);
            }
            else
            {
                string clock = CloudLadderClient.FormatRefreshClock(_refreshedAtMs);
                _lblMeta.text = CsrLoc.T("win.gm.updated", _all.Count, clock);
            }
        }

        private void RefreshKpi()
        {
            // 与网站 matchesSummaryStrip 同口径:
            // 最快冲线 = 全山标准 + 标准玩法; 平均完赛用时 = 全山标准 + 高难天阶(含所有玩法, 排除单群系冲刺)
            CloudRecentMatch fastest = null;
            int avgCount = 0;
            long avgTotalMs = 0;
            int hardcore = 0;
            int pure = 0;
            int total = _all.Count;
            for (int i = 0; i < total; i++)
            {
                CloudRecentMatch m = _all[i];
                if (m == null) continue;
                if (m.Format == 0 && m.Playstyle == 0 && m.DurationMs > 0)
                {
                    if (fastest == null || m.DurationMs < fastest.DurationMs) fastest = m;
                }
                if (m.Format != 2 && m.DurationMs > 0)
                {
                    avgCount++;
                    avgTotalMs += m.DurationMs;
                }
                if (m.Format == 1) hardcore++;
                if (m.Playstyle == 1) pure++;
            }

            if (_kpiFastestClock != null)
            {
                _kpiFastestClock.text = fastest != null
                    ? PcsrColors.WrapNum(PcsrColors.GoldNum, CsrFormat.FormatClockMs(fastest.DurationMs))
                    : "—";
            }
            if (_kpiFastestWho != null)
            {
                _kpiFastestWho.text = fastest != null
                    ? fastest.WinnerName + " · " + CsrLoc.T("format.short.standard")
                    : CsrLoc.T("win.gm.kpi.notime");
            }
            if (_kpiAvgClock != null)
            {
                long avg = avgCount > 0 ? (long)Math.Round(avgTotalMs / (double)avgCount) : 0L;
                _kpiAvgClock.text = avg > 0
                    ? PcsrColors.WrapNum(PcsrColors.GoldNum, CsrFormat.FormatClockMs(avg))
                    : "—";
            }
            if (_kpiAvgSample != null)
            {
                _kpiAvgSample.text = CsrLoc.T("win.gm.kpi.avg_samples", avgCount);
            }
            if (_kpiHardcoreCount != null) _kpiHardcoreCount.text = hardcore.ToString();
            if (_kpiHardcorePct != null)
            {
                _kpiHardcorePct.text = total > 0
                    ? CsrLoc.T("win.gm.kpi.pct", Mathf.RoundToInt(hardcore * 100f / total))
                    : "";
            }
            if (_kpiPureCount != null) _kpiPureCount.text = pure.ToString();
            if (_kpiPurePct != null)
            {
                _kpiPurePct.text = total > 0
                    ? CsrLoc.T("win.gm.kpi.pct", Mathf.RoundToInt(pure * 100f / total))
                    : "";
            }
        }

        private void FillRows()
        {
            int first = _list != null ? _list.VisibleStartIndex : 0;
            bool zh = CsrLoc.Current == CsrLanguage.ZhCn;
            for (int i = 0; i < _rows.Count; i++)
            {
                RowWidgets rw = _rows[i];
                if (rw.WinnerName == null) continue;
                int dataIndex = first + i;
                bool has = dataIndex < _visible.Count;
                if (!has)
                {
                    ClearRow(rw);
                    continue;
                }
                CloudRecentMatch m = _visible[dataIndex];
                FillRow(rw, m, zh, (dataIndex & 1) == 1);
            }
        }

        private static void ClearRow(RowWidgets rw)
        {
            rw.Stripe.enabled = false;
            rw.WinnerName.text = "";
            rw.WinnerElo.text = "";
            rw.Vs.text = "";
            rw.LoserName.text = "";
            rw.LoserElo.text = "";
            rw.Outcome.text = "";
            rw.Time.text = "";
            rw.Meta.text = "";
        }

        private void FillRow(RowWidgets rw, CloudRecentMatch m, bool zh, bool striped)
        {
            rw.Stripe.enabled = true;
            rw.Stripe.color = striped ? PeakWindowStyle.BoxFill : PeakWindowStyle.WindowFill;

            string wName = string.IsNullOrEmpty(m.WinnerName) ? CsrLoc.T("common.anonymous") : m.WinnerName;
            string lName = string.IsNullOrEmpty(m.LoserName) ? CsrLoc.T("common.anonymous") : m.LoserName;
            string wTier = TierCatalog.GetTierHexColorOnLight(m.WinnerEloAfter > 0 ? m.WinnerEloAfter : m.WinnerEloBefore);
            string lTier = TierCatalog.GetTierHexColorOnLight(m.LoserEloBefore);

            rw.WinnerName.text = PcsrColors.WrapBold(wTier, UiKit.FitText(rw.WinnerName, wName, 0f));
            rw.LoserName.text = PcsrColors.Wrap(lTier, UiKit.FitText(rw.LoserName, lName, 0f));
            rw.Vs.text = PcsrColors.Wrap(PcsrColors.Muted, "vs");

            rw.WinnerElo.text = EloLine(m.WinnerEloBefore, m.WinnerEloAfter, m.WinnerDelta, true);
            rw.LoserElo.text = EloLine(m.LoserEloBefore, m.LoserEloAfter, m.LoserDelta, false);

            // 右列: 用时优先, 无用时显示结束原因 (先按纯文本截断再套色标)
            if (m.DurationMs > 0)
            {
                rw.Outcome.text = PcsrColors.WrapNum(PcsrColors.GoldNum,
                    UiKit.FitText(rw.Outcome, CsrFormat.FormatClockMs(m.DurationMs), 0f));
            }
            else
            {
                rw.Outcome.text = PcsrColors.Wrap(PcsrColors.Muted,
                    UiKit.FitText(rw.Outcome, EndReasonLabel(m.EndReason, zh), 0f));
            }
            rw.Time.text = PcsrColors.Wrap(PcsrColors.Muted, CloudLadderClient.FormatHistoryClock(m.SettledAtMs));
            rw.Meta.text = PcsrColors.Wrap(PcsrColors.Muted, ModeLabel(m, zh));
        }

        // 胜负双方 ELO 行: 胜方显示 "before → after +delta" 三色, 败方同构但用灰/红
        private static string EloLine(int before, int after, int delta, bool winner)
        {
            string seq = before > 0 && after > 0 ? (before + " → " + after) : (after > 0 ? after.ToString() : "");
            string deltaText = (delta >= 0 ? "+" : "") + delta;
            string deltaHex = winner ? PcsrColors.Positive : PcsrColors.Danger;
            string s = PcsrColors.Wrap(PcsrColors.Muted, seq);
            if (!string.IsNullOrEmpty(seq)) s += "  ";
            return s + PcsrColors.WrapNum(deltaHex, deltaText);
        }

        private static string EndReasonLabel(string endReason, bool zh)
        {
            string r = (endReason ?? "").ToLowerInvariant();
            if (r == "summit") return zh ? "登顶完赛" : "Summit";
            if (r == "loser_died") return zh ? "对手阵亡" : "Opponent died";
            if (r == "loser_forfeit") return zh ? "对手投降" : "Opponent forfeit";
            if (r == "loser_timeout") return zh ? "对手超时" : "Opponent timeout";
            if (r == "loser_left") return zh ? "对手离开" : "Opponent left";
            if (r == "void") return zh ? "本局作废" : "Void";
            return zh ? "未记录原因" : "No reason";
        }

        private static string ModeLabel(CloudRecentMatch m, bool zh)
        {
            string mode = FormatShortName(m.Format) + "·" + MatchNaming.GetAscentShortName(m.Ascent);
            if (m.Playstyle == (int)PcsrPlaystyle.PureBody)
            {
                mode = CsrLoc.T("playstyle.short.purebody") + "·" + mode;
            }
            string biome;
            if (m.Route > 0)
            {
                int routeBiome = ResolveRouteBiomeIndex(m.LevelIndex, m.Route);
                biome = routeBiome >= 0 ? PcsrBiomes.ColoredLabel(routeBiome, zh) : ("#" + m.LevelIndex);
            }
            else
            {
                biome = string.IsNullOrEmpty(m.BiomeCode) ? ("#" + m.LevelIndex) : PcsrBiomes.ColorizeSignature(m.BiomeCode);
            }
            return mode + "·" + biome;
        }

        private static string FormatShortName(int format)
        {
            switch (format)
            {
                case 1: return CsrLoc.T("format.short.hardcore");
                case 2: return CsrLoc.T("format.short.sprint");
                default: return CsrLoc.T("format.short.standard");
            }
        }

        // 把本局路线在本地图里的第几个群系查回全局群系索引, 找不到返回 -1
        private static int ResolveRouteBiomeIndex(int levelIndex, int route)
        {
            try
            {
                string sig = MapCatalogHelper.RawBiomeSignature(levelIndex);
                int idx = route - 1;
                if (!string.IsNullOrEmpty(sig) && idx >= 0 && idx < sig.Length)
                {
                    return PcsrBiomes.IndexOfSig(sig[idx]);
                }
            }
            catch
            {
            }
            return -1;
        }
    }
}
