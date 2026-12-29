using System.Collections.Generic;
using RankedPeak.Services;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 全服速通榜独立窗口
    //
    // 榜单类型: 全山标准 / 天阶 7 / 天阶 8 / BPT / 冲刺 / 赛段
    // 玩法: 标准 / 纯体术; 视图: 最佳 / 平均
    // 冲刺与赛段顶部为 5x2 群系概览网格, 默认选中海岸
    public sealed class PbBoardView : MonoBehaviour
    {
        private const float BoxPad = 26f;
        private const float RowH = 40f;
        private const float VisibleRows = 14f;

        // 顶部工具栏与网格布局常量 (窗口内容区宽 1248)
        private const float ToolbarY = 6f;
        private const float GridTopY = 94f;
        private const float GridCellW = 232f;
        private const float GridCellH = 66f;
        private const float GridGapX = 12f;
        private const float GridGapY = 10f;
        private const float GridRows = 2f;
        private const float GridTotalH = GridCellH * GridRows + GridGapY;
        private const float TableTopBase = GridTopY;
        private const float TableTopWithGrid = GridTopY + GridTotalH + 14f;
        private const float BptRuleTop = TableTopBase - 2f;
        private const float BptRuleH = 26f;

        // 列表列坐标 (相对内容区左边缘)
        private const float ColRankX = 0f;
        private const float ColRankW = 60f;
        private const float ColNameX = 60f;
        private const float ColNameW = 330f;
        private const float ColTimeX = 400f;
        private const float ColTimeW = 180f;
        private const float ColAuxX = 600f;
        private const float ColAuxW = 160f;
        private const float ColFinX = 770f;
        private const float ColFinW = 140f;
        private const float ColRouteX = 600f;
        private const float ColRouteW = 622f;
        private const string RouteInkHex = "233444";

        private const float FlagGap = 6f;
        private const float NameInset = FlagSprites.IconWidth + FlagGap;

        private enum BoardKind { AllPeak = 0, Ascent7 = 1, Ascent8 = 2, Bpt = 3, Sprint = 4, Segment = 5 }

        private static PbBoardView _instance;

        private RectTransform _root;
        private PeakWindowStyle.WindowParts _window;
        private PcsrScrollList _list;
        private TextMeshProUGUI _lblMeta;
        private TextMeshProUGUI _lblEmpty;
        private Button _btnRefresh;

        private readonly Button[] _kindButtons = new Button[6];
        private readonly string[] _kindKeys =
        {
            "win.pbb.kind.allpeak", "win.pbb.kind.ascent7", "win.pbb.kind.ascent8",
            "win.pbb.kind.bpt", "win.pbb.kind.sprint", "win.pbb.kind.segment"
        };
        private Button _btnPlayStd;
        private Button _btnPlayPure;
        private Button _btnViewBest;
        private Button _btnViewAvg;

        // 5x2 群系概览网格
        private RectTransform _gridRoot;
        private readonly GameObject[] _gridCells = new GameObject[10];
        private readonly Button[] _gridButtons = new Button[10];
        private readonly TextMeshProUGUI[] _gridBiomeLabels = new TextMeshProUGUI[10];
        private readonly TextMeshProUGUI[] _gridPlayerLabels = new TextMeshProUGUI[10];
        private readonly TextMeshProUGUI[] _gridTimeLabels = new TextMeshProUGUI[10];
        private readonly int[] _gridBiomeIndex = new int[10];
        private readonly PbBoardEntry[] _gridEntries = new PbBoardEntry[10];

        private readonly List<TextMeshProUGUI> _headerCells = new List<TextMeshProUGUI>();
        private readonly string[] _headerKeys =
        {
            "win.pbb.col.rank", "win.pbb.col.player", "win.pbb.col.time_best",
            "win.pbb.col.achieved", "win.pbb.col.finishes"
        };
        private TextMeshProUGUI _headerTimeCell;
        private TextMeshProUGUI _headerAuxCell;
        private TextMeshProUGUI _headerFinCell;
        private TextMeshProUGUI _headerRouteCell;
        private GameObject _bptRuleGo;
        private TextMeshProUGUI _bptRuleLabel;

        private readonly List<RowWidgets> _rows = new List<RowWidgets>();
        private readonly List<PbBoardEntry> _entries = new List<PbBoardEntry>();

        private BoardKind _kind = BoardKind.AllPeak;
        private PcsrPlaystyle _playstyle = PcsrPlaystyle.Standard;
        private bool _averages;
        private int _biome = 0;
        private bool _open;
        private bool _loading;
        private string _error = "";
        private long _refreshedAtMs;
        private int _requestToken;

        private sealed class RowWidgets
        {
            public Image Stripe;
            public Image Flag;
            public RectTransform FlagRt;
            public TextMeshProUGUI Rank;
            public TextMeshProUGUI Name;
            public RectTransform NameRt;
            public TextMeshProUGUI Time;
            public TextMeshProUGUI Aux;
            public TextMeshProUGUI Finishes;
            public TextMeshProUGUI Route;
        }

        public static void ShowWindow()
        {
            if (_instance == null)
            {
                GameObject go = new GameObject("PeakCSR_PbBoard");
                DontDestroyOnLoad(go);
                go.AddComponent<PbBoardView>();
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
            RefreshHeaderText();
            RefreshControlText();
            RefreshGridLabels();
            FillGridData();
            RefreshTableTop();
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
            RequestBoard();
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

            GameObject rootGo = new GameObject("PcsrPbBoardRoot", typeof(RectTransform));
            rootGo.transform.SetParent(canvas.transform, false);
            _root = (RectTransform)rootGo.transform;
            _root.anchorMin = Vector2.zero;
            _root.anchorMax = Vector2.one;
            _root.offsetMin = Vector2.zero;
            _root.offsetMax = Vector2.zero;

            PeakWindowStyle.CreateBackdrop(_root, "PbBoardBackdrop");

            const float w = MenuLayout.BoardWindowWidth;
            const float h = MenuLayout.BoardWindowHeight;
            const float titleH = MenuLayout.BoardTitleBarHeight;
            _window = PeakWindowStyle.CreateWindow(_root, "PcsrPbBoard", w, h, titleH,
                CsrLoc.T("win.pbb.title"), "");

            TextMeshProUGUI title = _window.Title;
            if (title != null)
            {
                RectTransform rt = title.transform as RectTransform;
                if (rt != null) NativeUiFactory.Place(rt, 30f, 0f, w - 60f - 130f, titleH);
                title.textWrappingMode = TextWrappingModes.NoWrap;
                title.overflowMode = TextOverflowModes.Overflow;
                title.alignment = TextAlignmentOptions.Left;
                LocalizedTextBinder.Bind(title, "win.pbb.title");
            }

            Button close = PeakWindowStyle.CreatePill(_window.TitleBar, "PbBoardClose", "X",
                w - 14f - 72f, 20f, 48f, 42f, 24f);
            UiKit.TintOnBar(close);
            close.onClick.AddListener(new UnityAction(Close));

            RectTransform body = _window.Body;
            float inner = w - 52f;

            BuildToolbar(body, w, inner);
            BuildKindButtons(body, inner);
            BuildGrid(body);
            BuildTable(body, w, h, titleH, inner);

            RefreshControlText();
            RefreshHeaderText();
            RefreshGridVisibility();
            RefreshGridLabels();
            FillGridData();

            _root.gameObject.SetActive(false);
        }

        private void BuildToolbar(RectTransform body, float w, float inner)
        {
            _lblMeta = UiKit.CreateText(body, "PbBoardMeta", "", 17f, PeakWindowStyle.TextMuted,
                26f, 8f, inner - 220f, 26f);
            _btnRefresh = PeakWindowStyle.CreatePill(body, "PbBoardRefresh", CsrLoc.T("hud.btn.refresh_board"),
                w - 52f - 200f, 4f, 200f, 36f, 17f);
            _btnRefresh.onClick.AddListener(new UnityAction(OnRefreshClicked));
            LocalizedTextBinder.BindPill(_btnRefresh, "hud.btn.refresh_board");
        }

        private void BuildKindButtons(RectTransform body, float inner)
        {
            float y = 46f;
            float btnW = 128f;
            float gap = 8f;
            for (int i = 0; i < _kindButtons.Length; i++)
            {
                int captured = i;
                Button btn = PeakWindowStyle.CreatePill(body, "Kind" + i, CsrLoc.T(_kindKeys[i]),
                    26f + i * (btnW + gap), y, btnW, 36f, 16f);
                btn.onClick.AddListener(new UnityAction(() => OnKindClicked(captured)));
                _kindButtons[i] = btn;
            }

            // 玩法与视图切换放在右侧
            float right = 26f + inner;
            float smallW = 86f;
            _btnViewAvg = PeakWindowStyle.CreatePill(body, "PbViewAvg", CsrLoc.T("win.pbb.view.avg"),
                right - smallW, y, smallW, 36f, 15f);
            _btnViewAvg.onClick.AddListener(new UnityAction(() => OnViewClicked(true)));
            _btnViewBest = PeakWindowStyle.CreatePill(body, "PbViewBest", CsrLoc.T("win.pbb.view.best"),
                right - smallW * 2f - gap, y, smallW, 36f, 15f);
            _btnViewBest.onClick.AddListener(new UnityAction(() => OnViewClicked(false)));

            float playW = 92f;
            _btnPlayPure = PeakWindowStyle.CreatePill(body, "PbPlayPure", CsrLoc.T("win.pbb.playstyle.purebody"),
                right - smallW * 2f - gap * 2f - playW, y, playW, 36f, 15f);
            _btnPlayPure.onClick.AddListener(new UnityAction(() => OnPlaystyleClicked(PcsrPlaystyle.PureBody)));
            _btnPlayStd = PeakWindowStyle.CreatePill(body, "PbPlayStd", CsrLoc.T("win.pbb.playstyle.standard"),
                right - smallW * 2f - gap * 2f - playW * 2f - gap, y, playW, 36f, 15f);
            _btnPlayStd.onClick.AddListener(new UnityAction(() => OnPlaystyleClicked(PcsrPlaystyle.Standard)));
        }

        private void BuildGrid(RectTransform body)
        {
            GameObject gridGo = new GameObject("PbBoardGrid", typeof(RectTransform));
            gridGo.transform.SetParent(body, false);
            _gridRoot = (RectTransform)gridGo.transform;
            NativeUiFactory.Place(_gridRoot, 26f, GridTopY, 1248f, GridTotalH);

            int[] biomes = BptCalculator.TrackableBiomes();
            for (int i = 0; i < 10; i++)
            {
                _gridBiomeIndex[i] = i < biomes.Length ? biomes[i] : -1;
                int captured = i;
                int col = i % 5;
                int row = i / 5;
                float x = col * (GridCellW + GridGapX);
                float y = row * (GridCellH + GridGapY);

                Image cell = PeakWindowStyle.CreateSurface(_gridRoot, "Cell" + i, PeakWindowStyle.BoxFill, 10);
                RectTransform cellRt = (RectTransform)cell.transform;
                NativeUiFactory.Place(cellRt, x, y, GridCellW, GridCellH);
                cell.raycastTarget = true;
                Button btn = cell.gameObject.AddComponent<Button>();
                btn.targetGraphic = cell;
                btn.transition = Selectable.Transition.None;
                btn.onClick.AddListener(new UnityAction(() => OnGridClicked(captured)));

                _gridBiomeLabels[i] = UiKit.CreateText(cellRt, "Biome", "", 15f, PeakWindowStyle.Heading,
                    12f, 6f, GridCellW - 24f, 20f);
                // 时间在上, 选手在下
                _gridTimeLabels[i] = UiKit.CreateText(cellRt, "Time", "", 15f, PeakWindowStyle.Positive,
                    12f, 26f, GridCellW - 24f, 20f);
                _gridPlayerLabels[i] = UiKit.CreateText(cellRt, "Player", "", 14f, PeakWindowStyle.TextPrimary,
                    12f, 44f, GridCellW - 24f, 18f);

                _gridCells[i] = cell.gameObject;
                _gridButtons[i] = btn;
            }
            RefreshGridLabels();
        }

        private void BuildTable(RectTransform body, float w, float h, float titleH, float inner)
        {
            // 表头
            float headY = TableTopBase;
            MakeHeaderCell(body, "HeadRank", ColRankX, ColRankW, "win.pbb.col.rank");
            MakeHeaderCell(body, "HeadPlayer", ColNameX, ColNameW, "win.pbb.col.player");
            _headerTimeCell = MakeHeaderCell(body, "HeadTime", ColTimeX, ColTimeW, "win.pbb.col.time_best");
            _headerAuxCell = MakeHeaderCell(body, "HeadAux", ColAuxX, ColAuxW, "win.pbb.col.achieved");
            _headerFinCell = MakeHeaderCell(body, "HeadFin", ColFinX, ColFinW, "win.pbb.col.finishes");
            _headerRouteCell = MakeHeaderCell(body, "HeadRoute", ColRouteX, ColRouteW, "win.pbb.col.route");

            Image ruleBg = PeakWindowStyle.CreateSurface(body, "BptRuleBar", PeakWindowStyle.BoxFill, 8);
            NativeUiFactory.Place((RectTransform)ruleBg.transform, 26f, BptRuleTop, inner, BptRuleH);
            ruleBg.raycastTarget = false;
            _bptRuleGo = ruleBg.gameObject;
            _bptRuleLabel = UiKit.CreateText(ruleBg.transform as RectTransform, "RuleText", "", 15f,
                PeakWindowStyle.TextPrimary, 10f, 1f, inner - 20f, BptRuleH - 2f);
            _bptRuleLabel.textWrappingMode = TextWrappingModes.NoWrap;
            _bptRuleLabel.overflowMode = TextOverflowModes.Ellipsis;
            _bptRuleGo.SetActive(false);

            float listTop = headY + 30f;
            float listH = h - titleH - listTop - 30f;
            _list = PcsrScrollList.Create(body, "PbBoardList", 26f, listTop, inner, listH,
                RowH, Mathf.RoundToInt(VisibleRows));
            _list.SetRowBinder(delegate (int idx, RectTransform rowRt)
            {
                EnsureRowWidgets(idx, rowRt);
            });
            _list.SetClickHandler(OnRowClicked);
            _list.SetScrollChangedHandler(FillRows);

            _lblEmpty = UiKit.CreateText(body, "PbBoardEmpty", CsrLoc.T("win.pbb.empty"),
                20f, PeakWindowStyle.TextMuted, 26f, listTop + 14f, inner, 30f);
        }

        private TextMeshProUGUI MakeHeaderCell(RectTransform body, string name, float relX, float relW, string locKey)
        {
            TextMeshProUGUI t = PeakWindowStyle.CreateText(body, name, CsrLoc.T(locKey), 17f,
                PeakWindowStyle.Heading, TextAlignmentOptions.Left);
            NativeUiFactory.Place((RectTransform)t.transform, 26f + relX, TableTopBase, relW, 28f);
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.overflowMode = TextOverflowModes.Overflow;
            t.margin = Vector4.zero;
            LocalizedTextBinder.Bind(t, locKey);
            _headerCells.Add(t);
            // 保存该单元格的 x/w 以便网格显隐时移动
            HeaderCellInfo info = new HeaderCellInfo
            {
                Label = t,
                X = 26f + relX,
                W = relW
            };
            _headerInfos.Add(info);
            return t;
        }

        private struct HeaderCellInfo
        {
            public TextMeshProUGUI Label;
            public float X;
            public float W;
        }

        private readonly List<HeaderCellInfo> _headerInfos = new List<HeaderCellInfo>();

        private void EnsureRowWidgets(int idx, RectTransform rowRt)
        {
            while (_rows.Count <= idx)
            {
                RowWidgets rw = new RowWidgets();

                Image stripe = PeakWindowStyle.CreateSurface(rowRt, "Stripe",
                    new Color(0.86f, 0.89f, 0.88f, 1f), 5);
                RectTransform strt = (RectTransform)stripe.transform;
                strt.anchorMin = Vector2.zero;
                strt.anchorMax = Vector2.one;
                strt.offsetMin = Vector2.zero;
                strt.offsetMax = Vector2.zero;
                stripe.raycastTarget = false;
                rw.Stripe = stripe;

                GameObject flagGo = new GameObject("Flag", typeof(RectTransform), typeof(Image));
                flagGo.transform.SetParent(rowRt, false);
                Image flag = flagGo.GetComponent<Image>();
                flag.type = Image.Type.Simple;
                flag.color = Color.white;
                RectTransform flagRt = (RectTransform)flag.transform;
                flagRt.anchorMin = new Vector2(0f, 0.5f);
                flagRt.anchorMax = new Vector2(0f, 0.5f);
                flagRt.pivot = new Vector2(0f, 0.5f);
                flagRt.sizeDelta = new Vector2(FlagSprites.IconWidth, FlagSprites.IconHeight);
                flagRt.anchoredPosition = new Vector2(ColNameX, 0f);
                flag.raycastTarget = false;
                flag.preserveAspect = true;
                flag.enabled = false;
                rw.Flag = flag;
                rw.FlagRt = flagRt;

                rw.Rank = MakeCell(rowRt, "Rank", ColRankX, ColRankW, 20f);
                rw.Name = MakeCell(rowRt, "Name", ColNameX, ColNameW, 20f);
                rw.NameRt = (RectTransform)rw.Name.transform;
                rw.Time = MakeCell(rowRt, "Time", ColTimeX, ColTimeW, 20f);
                rw.Aux = MakeCell(rowRt, "Aux", ColAuxX, ColAuxW, 17f);
                rw.Finishes = MakeCell(rowRt, "Fin", ColFinX, ColFinW, 17f);
                rw.Route = MakeCell(rowRt, "Route", ColRouteX, ColRouteW, 16f);
                _rows.Add(rw);
            }
        }

        private static TextMeshProUGUI MakeCell(RectTransform row, string name, float x, float w, float size)
        {
            TextMeshProUGUI t = PeakWindowStyle.CreateText(row, name, "", size, PeakWindowStyle.TextPrimary,
                TextAlignmentOptions.Left);
            RectTransform rt = (RectTransform)t.transform;
            rt.anchorMin = new Vector2(0f, 0f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 0.5f);
            rt.offsetMin = new Vector2(x, 0f);
            rt.offsetMax = new Vector2(x + w, 0f);
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.overflowMode = TextOverflowModes.Ellipsis;
            t.margin = Vector4.zero;
            return t;
        }

        // ===== 交互 =====

        private bool IsBptKind()
        {
            return _kind == BoardKind.Bpt;
        }

        private void OnKindClicked(int index)
        {
            BoardKind nextKind = (BoardKind)index;
            // BPT 只有最佳视图语义: 切到 BPT 时强制回到最佳
            if (nextKind == BoardKind.Bpt && _averages) _averages = false;
            _kind = nextKind;
            RefreshControlText();
            RefreshGridVisibility();
            RefreshHeaderText();
            RequestBoard();
        }

        private void OnPlaystyleClicked(PcsrPlaystyle playstyle)
        {
            _playstyle = Playstyles.Clamp(playstyle);
            RefreshControlText();
            RequestBoard();
        }

        private void OnViewClicked(bool average)
        {
            if (IsBptKind()) return;
            if (_averages == average) return;
            _averages = average;
            RefreshControlText();
            RefreshHeaderText();
            RequestBoard();
        }

        private void OnGridClicked(int index)
        {
            if (!HasGrid()) return;
            int biome = _gridBiomeIndex[index];
            if (biome < 0) return;
            if (_biome == biome) return;
            _biome = biome;
            RefreshGridSelection();
            RequestBoard();
        }

        private void OnRefreshClicked()
        {
            if (!ClickGuard.Allow("pbb.refresh", 1.5f)) return;
            RequestBoard();
        }

        private void OnRowClicked(int dataIndex)
        {
            if (dataIndex < 0 || dataIndex >= _entries.Count) return;
            PbBoardEntry e = _entries[dataIndex];
            if (e == null || string.IsNullOrEmpty(e.SteamId)) return;
            if (!ClickGuard.Allow("board.podium", e.SteamId, 1f)) return;
            ProfileCardView.ShowProfileByEntry(e.ToRankEntry());
        }

        // ===== 数据 =====

        private bool HasGrid()
        {
            return _kind == BoardKind.Sprint || _kind == BoardKind.Segment;
        }

        private string CurrentKindWire()
        {
            switch (_kind)
            {
                case BoardKind.AllPeak: return "allpeak";
                case BoardKind.Ascent7:
                case BoardKind.Ascent8: return "ascent";
                case BoardKind.Bpt: return "bpt";
                case BoardKind.Sprint: return "sprint";
                default: return "segment";
            }
        }

        private int CurrentSubKey()
        {
            if (_kind == BoardKind.Ascent7) return 7;
            if (_kind == BoardKind.Ascent8) return 8;
            if (_kind == BoardKind.Bpt) return 0;
            if (_kind == BoardKind.Sprint || _kind == BoardKind.Segment) return _biome;
            return 0;
        }

        private void RequestBoard()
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
            string kind = CurrentKindWire();
            int subKey = CurrentSubKey();
            int playstyle = (int)_playstyle;
            bool avg = _averages && !IsBptKind();
            Refresh();
            svc.FetchPbBoard(kind, subKey, playstyle, avg, delegate (PbBoardResult res)
            {
                if (token != _requestToken) return;
                _loading = false;
                if (res == null || !res.Ok)
                {
                    _error = res != null ? res.Error : "request_failed";
                    _entries.Clear();
                    _refreshedAtMs = 0;
                    Refresh();
                    return;
                }
                _error = "";
                _refreshedAtMs = res.RefreshedAtMs;
                _entries.Clear();
                _entries.AddRange(res.Entries);
                if (HasGrid())
                {
                    for (int i = 0; i < _gridEntries.Length; i++) _gridEntries[i] = null;
                    for (int i = 0; i < res.Overview.Count; i++)
                    {
                        PbBoardEntry e = res.Overview[i];
                        if (e == null) continue;
                        for (int g = 0; g < _gridBiomeIndex.Length; g++)
                        {
                            if (_gridBiomeIndex[g] == e.SubKey)
                            {
                                _gridEntries[g] = e;
                                break;
                            }
                        }
                    }
                }
                FillGridData();
                Refresh();
            });
        }

        // ===== 刷新绘制 =====

        private void Refresh()
        {
            UiKit.Safe(delegate
            {
                if (_lblMeta != null)
                {
                    if (_loading)
                    {
                        _lblMeta.text = CsrLoc.T("win.pbb.loading");
                    }
                    else if (!string.IsNullOrEmpty(_error))
                    {
                        _lblMeta.text = CsrLoc.T("win.pbb.error", _error);
                    }
                    else
                    {
                        string clock = CloudLadderClient.FormatRefreshClock(_refreshedAtMs);
                        bool isAvg = _averages && !IsBptKind();
                        _lblMeta.text = CsrLoc.T("win.pbb.updated", _entries.Count, clock)
                            + (isAvg ? CsrLoc.T("win.pbb.avg_min_samples") : "");
                    }
                }
                if (_lblEmpty != null)
                {
                    bool isAvg = _averages && !IsBptKind();
                    _lblEmpty.text = CsrLoc.T(isAvg ? "win.pbb.empty_avg" : "win.pbb.empty");
                    _lblEmpty.gameObject.SetActive(!_loading && string.IsNullOrEmpty(_error) && _entries.Count == 0);
                }
                if (_list == null) return;
                _list.SetItemCount(_entries.Count);
                FillRows();
            });
        }

        private void FillRows()
        {
            string mySteamId = "";
            try { mySteamId = SteamIdentity.GetSteamId64(); } catch { }
            int first = _list != null ? _list.VisibleStartIndex : 0;
            bool isBpt = IsBptKind();

            for (int i = 0; i < _rows.Count; i++)
            {
                RowWidgets rw = _rows[i];
                int dataIndex = first + i;
                bool has = dataIndex < _entries.Count;
                if (rw.Name == null) continue;

                if (rw.Stripe != null)
                {
                    bool striped = has && (dataIndex & 1) == 1;
                    if (rw.Stripe.enabled != striped) rw.Stripe.enabled = striped;
                }

                UiKit.SetActive(rw.Route, isBpt && has);
                UiKit.SetActive(rw.Aux, !isBpt && has);
                UiKit.SetActive(rw.Finishes, !isBpt && has);

                if (!has)
                {
                    if (rw.Rank != null) rw.Rank.text = "";
                    rw.Name.text = "";
                    if (rw.Time != null) rw.Time.text = "";
                    if (rw.Aux != null) rw.Aux.text = "";
                    if (rw.Finishes != null) rw.Finishes.text = "";
                    if (rw.Route != null) rw.Route.text = "";
                    if (rw.Flag != null) rw.Flag.enabled = false;
                    SetNameInset(rw, false);
                    continue;
                }

                PbBoardEntry e = _entries[dataIndex];
                string tierHex = TierCatalog.GetTierHexColorOnLight(e.Elo);
                string name = e.DisplayName;
                if (string.IsNullOrEmpty(name)) name = CsrLoc.T("common.anonymous");
                bool isMe = !string.IsNullOrEmpty(mySteamId) && e.SteamId == mySteamId;
                string meTag = isMe ? CsrLoc.T("win.board.you_tag") : "";

                Sprite flag = FlagSprites.Get(e.Country);
                bool showFlag = flag != null;
                if (rw.Flag != null)
                {
                    rw.Flag.enabled = showFlag;
                    if (showFlag) rw.Flag.sprite = flag;
                }
                SetNameInset(rw, showFlag);

                string shown = UiKit.FitText(rw.Name, name, meTag.Length * 2.6f);
                if (rw.Rank != null) rw.Rank.text = "#" + e.Rank;
                rw.Name.text = PcsrColors.Wrap(tierHex, shown) + meTag;

                string timeText = e.ValueMs > 0 ? CsrFormat.FormatClockMs(e.ValueMs) : "--:--.---";
                if (rw.Time != null) rw.Time.text = PcsrColors.WrapNum(PcsrColors.Positive, timeText);

                // BPT 是赛段 PB 拼合的理论值, 右侧改展示最优群系组合
                if (isBpt)
                {
                    if (rw.Route != null) rw.Route.text = FormatBptRoute(e);
                    continue;
                }

                if (_averages)
                {
                    if (rw.Aux != null) rw.Aux.text = CsrLoc.T("profile.pb.at_unset");
                    if (rw.Finishes != null) rw.Finishes.text = CsrLoc.T("profile.avg.samples", e.Finishes);
                }
                else
                {
                    string at = CsrFormat.FormatAchievedAt(e.AchievedAtMs);
                    if (rw.Aux != null) rw.Aux.text = string.IsNullOrEmpty(at) ? CsrLoc.T("profile.pb.at_unset") : at;
                    if (rw.Finishes != null) rw.Finishes.text = CsrLoc.T("profile.pb.at_unset");
                }
            }
        }

        private static void SetNameInset(RowWidgets rw, bool withFlag)
        {
            if (rw.NameRt == null) return;
            float x = withFlag ? ColNameX + NameInset : ColNameX;
            float w = withFlag ? ColNameW - NameInset : ColNameW;
            rw.NameRt.offsetMin = new Vector2(x, 0f);
            rw.NameRt.offsetMax = new Vector2(x + w, 0f);
        }

        private void RefreshControlText()
        {
            for (int i = 0; i < _kindButtons.Length; i++)
            {
                if (_kindButtons[i] != null)
                {
                    PeakWindowStyle.SetPillText(_kindButtons[i], CsrLoc.T(_kindKeys[i]));
                    PeakWindowStyle.SetPillSelected(_kindButtons[i], i == (int)_kind);
                }
            }
            if (_btnPlayStd != null)
            {
                PeakWindowStyle.SetPillText(_btnPlayStd, CsrLoc.T("win.pbb.playstyle.standard"));
                PeakWindowStyle.SetPillSelected(_btnPlayStd, _playstyle == PcsrPlaystyle.Standard);
            }
            if (_btnPlayPure != null)
            {
                PeakWindowStyle.SetPillText(_btnPlayPure, CsrLoc.T("win.pbb.playstyle.purebody"));
                PeakWindowStyle.SetPillSelected(_btnPlayPure, _playstyle == PcsrPlaystyle.PureBody);
            }
            bool isBpt = IsBptKind();
            if (_btnViewBest != null)
            {
                UiKit.SetActive(_btnViewBest, true);
                _btnViewBest.interactable = !isBpt;
                PeakWindowStyle.SetPillText(_btnViewBest, CsrLoc.T("win.pbb.view.best"));
                PeakWindowStyle.SetPillSelected(_btnViewBest, !_averages);
            }
            if (_btnViewAvg != null)
            {
                UiKit.SetActive(_btnViewAvg, true);
                _btnViewAvg.interactable = !isBpt;
                PeakWindowStyle.SetPillText(_btnViewAvg, CsrLoc.T("win.pbb.view.avg"));
                PeakWindowStyle.SetPillSelected(_btnViewAvg, _averages && !isBpt);
            }
        }

        private void RefreshGridVisibility()
        {
            bool show = HasGrid();
            if (_gridRoot != null && _gridRoot.gameObject.activeSelf != show)
            {
                _gridRoot.gameObject.SetActive(show);
            }
            // 切类别时先清空旧网格内容, 避免短暂残留上一分类的榜首
            if (show)
            {
                for (int i = 0; i < _gridEntries.Length; i++) _gridEntries[i] = null;
                FillGridData();
            }
            RefreshTableTop();
        }

        private void RefreshTableTop()
        {
            bool isBpt = IsBptKind();
            if (_bptRuleGo != null && _bptRuleGo.activeSelf != isBpt) _bptRuleGo.SetActive(isBpt);
            if (isBpt && _bptRuleLabel != null) _bptRuleLabel.text = BuildBptRuleText();
            float top = HasGrid() ? TableTopWithGrid : (isBpt ? BptRuleTop + BptRuleH + 8f : TableTopBase);
            ApplyTableTop(top);
        }

        private static string ColoredBiomeTag(int biome)
        {
            bool zh = CsrLoc.Current == CsrLanguage.ZhCn;
            string swatch = "<color=#" + PcsrBiomes.HexOf(biome) + ">●</color>";
            return swatch + PcsrColors.Wrap(RouteInkHex, PcsrBiomes.Label(biome, zh));
        }

        private static string BuildBptRuleText()
        {
            return PcsrColors.Wrap(PcsrColors.Muted, CsrLoc.T("win.pbb.rule_label"))
                + ColoredBiomeTag(0)
                + "  →  " + ColoredBiomeTag(1) + "/" + ColoredBiomeTag(2)
                + "  →  " + ColoredBiomeTag(3) + "/" + ColoredBiomeTag(4)
                + "  →  (" + ColoredBiomeTag(5) + "+" + ColoredBiomeTag(6) + ")"
                + CsrLoc.T("win.pbb.rule_or") + "(" + ColoredBiomeTag(7) + "+" + ColoredBiomeTag(8) + ")";
        }

        private static string FormatBptRoute(PbBoardEntry e)
        {
            if (e == null || e.Segments.Count == 0)
                return PcsrColors.Wrap(PcsrColors.Muted, CsrLoc.T("win.pbb.route_pending"));

            // 按 4 个互斥层分组: 1 / 1 / 1 / 2 段, 组内 + 相连, 组间 → 相连
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            int cursor = 0;
            int[] groupSizes = { 1, 1, 1, 2 };
            for (int g = 0; g < groupSizes.Length && cursor < e.Segments.Count; g++)
            {
                int end = cursor + groupSizes[g];
                if (end > e.Segments.Count) end = e.Segments.Count;
                if (g > 0) sb.Append(" <color=#5A6270>→</color> ");
                for (int i = cursor; i < end; i++)
                {
                    if (i > cursor) sb.Append(" <color=#5A6270>+</color> ");
                    PbBoardRouteItem seg = e.Segments[i];
                    sb.Append(ColoredBiomeTag(seg.Biome)).Append(' ')
                        .Append(PcsrColors.WrapNum(PcsrColors.Muted, FormatShortSplitMs(seg.Ms)));
                }
                cursor = end;
            }
            return sb.ToString();
        }

        private static string FormatShortSplitMs(long ms)
        {
            long tenths = ms > 0 ? ms / 100 : 0;
            long minutes = tenths / 600;
            long seconds = (tenths % 600) / 10;
            return minutes + ":" + seconds.ToString("00") + "." + (tenths % 10);
        }

        private void ApplyTableTop(float top)
        {
            if (_window == null) return;
            float bodyH = MenuLayout.BoardWindowHeight - MenuLayout.BoardTitleBarHeight - 14f;
            float listH = bodyH - top - 60f;
            if (_list != null) _list.SetViewHeight(Mathf.Max(80f, listH));

            // 表头 / 空提示跟随
            for (int i = 0; i < _headerInfos.Count; i++)
            {
                HeaderCellInfo info = _headerInfos[i];
                if (info.Label == null) continue;
                NativeUiFactory.Place((RectTransform)info.Label.transform, info.X, top, info.W, 28f);
            }
            if (_lblEmpty != null)
            {
                RectTransform rt = (RectTransform)_lblEmpty.transform;
                NativeUiFactory.Place(rt, 26f, top + 14f, rt.sizeDelta.x, 30f);
            }
            // 列表本体位置也跟随
            if (_list != null)
            {
                RectTransform rt = _list.transform as RectTransform;
                if (rt != null) NativeUiFactory.Place(rt, 26f, top + 30f, rt.sizeDelta.x, rt.sizeDelta.y);
            }
        }

        private void RefreshHeaderText()
        {
            for (int i = 0; i < _headerCells.Count && i < _headerKeys.Length; i++)
            {
                if (_headerCells[i] != null) _headerCells[i].text = CsrLoc.T(_headerKeys[i]);
            }
            bool isBpt = IsBptKind();
            if (_headerTimeCell != null)
            {
                string key = isBpt ? "win.pbb.col.time_bpt" : (_averages ? "win.pbb.col.time_avg" : "win.pbb.col.time_best");
                _headerTimeCell.text = CsrLoc.T(key);
            }
            if (_headerAuxCell != null) UiKit.SetActive(_headerAuxCell, !isBpt);
            if (_headerFinCell != null) UiKit.SetActive(_headerFinCell, !isBpt);
            if (_headerRouteCell != null) UiKit.SetActive(_headerRouteCell, isBpt);
        }

        private void RefreshGridLabels()
        {
            bool zh = CsrLoc.Current == CsrLanguage.ZhCn;
            for (int i = 0; i < _gridBiomeLabels.Length; i++)
            {
                int biome = _gridBiomeIndex[i];
                if (_gridBiomeLabels[i] != null)
                {
                    _gridBiomeLabels[i].text = biome >= 0 ? PcsrBiomes.ColoredLabel(biome, zh) : "";
                }
            }
            RefreshGridSelection();
        }

        private void RefreshGridSelection()
        {
            Color selected = PeakWindowStyle.Pill;
            Color idle = PeakWindowStyle.BoxFill;
            for (int i = 0; i < _gridButtons.Length; i++)
            {
                if (_gridButtons[i] == null) continue;
                Image img = _gridButtons[i].targetGraphic as Image;
                if (img == null) img = _gridButtons[i].GetComponent<Image>();
                if (img != null)
                {
                    img.color = _gridBiomeIndex[i] == _biome ? selected : idle;
                }
                if (_gridBiomeLabels[i] != null)
                {
                    _gridBiomeLabels[i].color = _gridBiomeIndex[i] == _biome
                        ? PeakWindowStyle.TextOnBar
                        : PeakWindowStyle.Heading;
                }
                if (_gridPlayerLabels[i] != null)
                {
                    _gridPlayerLabels[i].color = _gridBiomeIndex[i] == _biome
                        ? PeakWindowStyle.TextOnBar
                        : PeakWindowStyle.TextPrimary;
                }
                if (_gridTimeLabels[i] != null)
                {
                    _gridTimeLabels[i].color = _gridBiomeIndex[i] == _biome
                        ? PeakWindowStyle.TextOnBar
                        : PeakWindowStyle.Positive;
                }
            }
        }

        private void FillGridData()
        {
            if (!HasGrid()) return;
            for (int i = 0; i < _gridPlayerLabels.Length; i++)
            {
                PbBoardEntry e = _gridEntries[i];
                bool has = e != null && e.ValueMs > 0;
                if (_gridPlayerLabels[i] != null)
                {
                    string name = has ? e.DisplayName : "";
                    if (string.IsNullOrEmpty(name)) name = has ? CsrLoc.T("common.anonymous") : CsrLoc.T("win.pbb.no_record");
                    _gridPlayerLabels[i].text = name;
                }
                if (_gridTimeLabels[i] != null)
                {
                    _gridTimeLabels[i].text = has ? CsrFormat.FormatClockMs(e.ValueMs) : "--:--.---";
                }
            }
            RefreshGridSelection();
        }
    }
}
