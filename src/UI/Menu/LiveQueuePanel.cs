using System.Collections.Generic;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 左中分区: 实时在线人数 + 三赛制汇总 + 各赛制天阶分布
    //
    // 面板高度由 Row2H 锁死, 内容按两个视图切换显示, 任一视图都不溢出:
    //   汇总视图: 原样排版 (刷新行 / 总人数 / 我的状态 / 三条赛制比例条)
    //   天阶视图: 单独一层, 用一个滚动列表平铺所有"有人排队的档位"
    // 切换按钮放在标题右侧, 按钮文字表示"点它会切到哪个视图"。
    public sealed class LiveQueuePanel
    {
        private const float BoxPad = MenuLayout.BoxPad;

        // 队列行三段式: 赛制名 | 人数文案 | 比例条
        private const float QueueLabelW = 96f;
        private const float QueueCellX = QueueLabelW + 10f;
        private const float QueueCellW = 200f;
        private const float QueueBarX = QueueCellX + QueueCellW + 12f;

        // 汇总视图纵向断点 (相对 Box 左上角)
        // MineY: 本机当前状态独占一行; TotalY: 总人数; SplitY: 四态人数拆分; 下面三条赛制比例条
        private const float MineY = 54f;
        private const float TotalY = 80f;
        private const float SplitY = 108f;
        private const float RowTopY = 140f;
        private const float RowH = 31f;

        // 天阶视图: 标题栏下方整块交给滚动列表
        private const float DetailTopY = 50f;
        private const float DetailRowH = 22f;

        // 视图切换 pill 与标题栏右侧刷新时间
        private const float ViewPillW = 124f;
        private const float ViewPillH = 32f;
        private const float HeadTimeW = 196f;

        private readonly PcsrMenuWindow _host;
        public readonly RectTransform Box;
        private readonly float _queueBarW;

        private TextMeshProUGUI _lblQueueHead;
        private TextMeshProUGUI _lblQueueTotal;
        private TextMeshProUGUI _lblQueueSplit;
        private TextMeshProUGUI _lblQueueStd;
        private TextMeshProUGUI _lblQueueAsc;
        private TextMeshProUGUI _lblQueueSpr;
        private TextMeshProUGUI _lblQueueMine;
        private Image _barQueueStd;
        private Image _barQueueAsc;
        private Image _barQueueSpr;

        // 两个视图各占一层, 整层显隐切换, 坐标仍然从 Box 左上角起算
        private RectTransform _summaryRoot;
        private RectTransform _detailRoot;

        // 天阶视图
        private PcsrScrollList _detailList;
        private TextMeshProUGUI _lblDetailEmpty;
        private readonly List<TextMeshProUGUI> _detailCells = new List<TextMeshProUGUI>();

        private struct DetailKey
        {
            public PcsrRuleFormat Format;
            public int Ascent;
            public PcsrPlaystyle Playstyle;

            public DetailKey(PcsrRuleFormat format, int ascent, PcsrPlaystyle playstyle)
            {
                Format = format;
                Ascent = ascent;
                Playstyle = playstyle;
            }
        }

        private readonly List<DetailKey> _detailItems = new List<DetailKey>();
        private int _detailHash = -1;
        // 滚动回调拿不到 q, 这里留一份当前快照
        private CsrQueueStats _stats;

        // 视图状态: false = 汇总 (默认), true = 天阶
        private bool _detailView;
        private TextMeshProUGUI _viewBtnLabel;

        public LiveQueuePanel(PcsrMenuWindow host, RectTransform body, float x, float y, float w, float h)
        {
            _host = host;
            float inner = w - BoxPad * 2f;
            _queueBarW = w - BoxPad * 2f - QueueBarX;
            Box = PeakWindowStyle.CreateBox(body, "BoxQueue", CsrLoc.T("win.box.queue"), x, y, w, h);

            LocalizedTextBinder.BindBoxHeading(Box, "win.box.queue");

            // 视图切换: 放在标题右侧, 与历史战绩的刷新按钮同一惯例
            Button btnView = PeakWindowStyle.CreatePill(
                Box, "BtnQueueView", "", w - BoxPad - ViewPillW, 12f, ViewPillW, ViewPillH, 15f);
            btnView.onClick.AddListener(new UnityAction(OnToggleView));
            _viewBtnLabel = btnView.GetComponentInChildren<TextMeshProUGUI>(true);

            // 标题让开右侧刷新时间与切换 pill: 标题 "实时匹配情况" 仅约 150px, 剩余约 160px 给刷新时间绰绰有余
            UiKit.ShortenBoxHeading(Box, w, ViewPillW + HeadTimeW + 22f);

            _summaryRoot = MakeLayer("QueueSummary");
            _detailRoot = MakeLayer("QueueDetail");

            // 刷新时间放标题栏右侧 (切换 pill 左侧), 两个视图常驻, 不占正文行
            _lblQueueHead = UiKit.CreateTextRight(Box, "QueueHead", "", 14f, PeakWindowStyle.TextMuted,
                w - BoxPad - ViewPillW - 12f - HeadTimeW, 18f, HeadTimeW, 20f);
            _lblQueueTotal = UiKit.CreateText(_summaryRoot, "QueueTotal", "", 20f, PeakWindowStyle.TextPrimary, BoxPad, TotalY, inner, 26f);
            _lblQueueSplit = UiKit.CreateText(_summaryRoot, "QueueSplit", "", 16f, PeakWindowStyle.TextPrimary, BoxPad, SplitY, inner, 24f);
            _lblQueueMine = UiKit.CreateText(_summaryRoot, "QueueMine", "", 15f, PeakWindowStyle.TextMuted, BoxPad, MineY, inner, 22f);

            _lblQueueStd = BuildQueueRow(_summaryRoot, "QueueStd", CsrLoc.T("win.queue.mode.std"), BoxPad, RowTopY, _queueBarW, out _barQueueStd);
            _lblQueueAsc = BuildQueueRow(_summaryRoot, "QueueAsc", CsrLoc.T("win.queue.mode.asc"), BoxPad, RowTopY + RowH, _queueBarW, out _barQueueAsc);
            _lblQueueSpr = BuildQueueRow(_summaryRoot, "QueueSpr", CsrLoc.T("win.queue.mode.spr"), BoxPad, RowTopY + RowH * 2f, _queueBarW, out _barQueueSpr);
            LocalizedTextBinder.Bind(_summaryRoot.Find("QueueStd_Label").GetComponent<TMP_Text>(), "win.queue.mode.std");
            LocalizedTextBinder.Bind(_summaryRoot.Find("QueueAsc_Label").GetComponent<TMP_Text>(), "win.queue.mode.asc");
            LocalizedTextBinder.Bind(_summaryRoot.Find("QueueSpr_Label").GetComponent<TMP_Text>(), "win.queue.mode.spr");

            BuildDetailView(inner, h);
            SetView(false);
        }

        // 与 Box 同尺寸的透明层: 内部控件之前用的 Box 相对坐标可以原样沿用
        private RectTransform MakeLayer(string name)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(Box, false);
            RectTransform rt = (RectTransform)go.transform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            return rt;
        }

        // 天阶视图: 刷新行下方一条滚动列表, 只列有人排队的档位
        private void BuildDetailView(float inner, float h)
        {
            // 视口取行高整数倍: 否则底部会露出半行, 观感像被裁掉
            float avail = h - DetailTopY - 14f;
            int rows = Mathf.FloorToInt(avail / DetailRowH);
            if (rows < 3) rows = 3;
            float listH = rows * DetailRowH;
            _detailList = PcsrScrollList.Create(_detailRoot, "QueueAscentList",
                BoxPad, DetailTopY, inner, listH, DetailRowH, 4, 0f);

            _detailList.SetRowBinder(delegate (int index, RectTransform row)
            {
                while (_detailCells.Count <= index)
                {
                    TextMeshProUGUI lbl = UiKit.CreateText(row, "Cell" + index, "",
                        13f, PeakWindowStyle.TextPrimary, 2f, 1f, inner - 8f, 20f);
                    lbl.enableAutoSizing = true;
                    lbl.fontSizeMin = 10f;
                    lbl.fontSizeMax = 13f;
                    _detailCells.Add(lbl);
                }
            });
            // 滚轮改变可视起点后必须重绘, 否则池行保留旧档位
            _detailList.SetScrollChangedHandler(BindDetailRows);

            _lblDetailEmpty = UiKit.CreateText(_detailRoot, "QueueDetailEmpty",
                CsrLoc.T("win.queue.detail.empty_all"), 14f, PeakWindowStyle.TextMuted,
                BoxPad, DetailTopY + 4f, inner, 24f);
            LocalizedTextBinder.Bind(_lblDetailEmpty, "win.queue.detail.empty_all");
        }

        private TextMeshProUGUI BuildQueueRow(
            RectTransform parent, string name, string label, float x, float y, float barW, out Image bar)
        {
            TextMeshProUGUI lbl = UiKit.CreateText(parent, name + "_Label", label, 16f, PeakWindowStyle.TextPrimary, x, y, QueueLabelW, 24f);
            lbl.enableAutoSizing = true;
            lbl.fontSizeMin = 12f;
            lbl.fontSizeMax = 16f;

            TextMeshProUGUI val = UiKit.CreateText(parent, name + "_Val", "", 15f, PeakWindowStyle.TextMuted,
                x + QueueCellX, y, QueueCellW, 24f);
            // 文案超宽时自动缩号, 不再压到右边比例条
            val.enableAutoSizing = true;
            val.fontSizeMin = 10f;
            val.fontSizeMax = 15f;

            Color trackColor = new Color(0.82f, 0.85f, 0.83f, 1f);
            Color fillColor = new Color(0.16f, 0.42f, 0.9f, 1f);
            Image back = PeakWindowStyle.CreateSurface(parent, name + "_BarBack", trackColor, 7);
            NativeUiFactory.Place((RectTransform)back.transform, x + QueueBarX, y + 7f, barW, 12f);
            bar = PeakWindowStyle.CreateSurface(parent, name + "_BarFill", fillColor, 7);
            NativeUiFactory.Place((RectTransform)bar.transform, x + QueueBarX, y + 7f, 0f, 12f);
            bar.name = name + "_BarFill";
            return val;
        }

        // ===== 视图切换 =====
        private void OnToggleView()
        {
            SetView(!_detailView);
            BindDetailRows();
        }

        private void SetView(bool detail)
        {
            _detailView = detail;
            UiKit.SetActive(_summaryRoot, !detail);
            UiKit.SetActive(_detailRoot, detail);
            ApplyViewButtonText();
        }

        // 按钮文字表示"点它会切到哪": 汇总时显示"天阶明细", 天阶时显示"汇总"
        private void ApplyViewButtonText()
        {
            if (_viewBtnLabel == null) return;
            string text = CsrLoc.T(_detailView ? "win.queue.view.summary" : "win.queue.view.detail");
            if (_viewBtnLabel.text != text) _viewBtnLabel.text = text;
        }

        public void Refresh(MatchCoordinator mc)
        {
            CsrQueueStats q = mc.QueueStats;
            _stats = q;
            int maxPlayers = Mathf.Max(1, Mathf.Max(q.StdPlayers, Mathf.Max(q.AscPlayers, q.SprPlayers)));

            MatchSession s = mc.CurrentSession;
            bool queuing = s != null && (s.State == CsMatchState.SearchingLobby || s.State == CsMatchState.WaitingOpponent);

            UiKit.Safe(delegate
            {
                if (_lblQueueHead == null) return;
                if (q.HasData && q.FromCloud)
                {
                    _lblQueueHead.text = CsrLoc.T("win.queue.refreshed", q.RefreshedClock);
                    _lblQueueHead.fontSize = 14f;
                }
                else if (q.HasData)
                {
                    _lblQueueHead.text = CsrLoc.T("win.queue.local_only");
                    _lblQueueHead.fontSize = 12f;
                }
                else
                {
                    _lblQueueHead.text = CsrLoc.T("win.queue.no_data");
                    _lblQueueHead.fontSize = 12f;
                }
            });

            UiKit.Safe(delegate
            {
                bool empty = q.HasData && q.FromCloud && q.OnlinePlayers == 0;
                if (_lblQueueTotal != null)
                {
                    _lblQueueTotal.text = empty
                        ? CsrLoc.T("win.queue.empty")
                        : CsrLoc.T("win.queue.total", q.OnlinePlayers);
                }
                if (_lblQueueSplit != null)
                {
                    UiKit.SetActive(_lblQueueSplit, !empty);
                    _lblQueueSplit.text = CsrLoc.T("win.queue.total_split",
                        q.LobbyPlayers, q.WaitingPlayers, q.ActivePlayers, q.SpectatingPlayers);
                }
            });

            UiKit.Safe(delegate
            {
                if (_lblQueueMine == null) return;
                _lblQueueMine.text = queuing
                    ? CsrLoc.T("win.queue.mine_queuing", mc.GetCurrentFormatDisplayName(),
                        CsrFormat.FormatElapsed(mc.QueueElapsedSeconds))
                    : CsrLoc.T("win.queue.mine_idle", mc.GetCurrentFormatDisplayName());
            });

            UiKit.Safe(delegate
            {
                if (_lblQueueStd != null)
                {
                    _lblQueueStd.text = CsrLoc.T("win.queue.cell", q.StdPlayers, q.StdWaiting, q.StdActive);
                }
                FillRatioBar(_barQueueStd, q.StdPlayers / (float)maxPlayers);
            });

            UiKit.Safe(delegate
            {
                if (_lblQueueAsc != null)
                {
                    _lblQueueAsc.text = CsrLoc.T("win.queue.cell", q.AscPlayers, q.AscWaiting, q.AscActive);
                }
                FillRatioBar(_barQueueAsc, q.AscPlayers / (float)maxPlayers);
            });

            UiKit.Safe(delegate
            {
                if (_lblQueueSpr != null)
                {
                    _lblQueueSpr.text = CsrLoc.T("win.queue.cell", q.SprPlayers, q.SprWaiting, q.SprActive);
                }
                FillRatioBar(_barQueueSpr, q.SprPlayers / (float)maxPlayers);
            });

            UiKit.Safe(delegate { ApplyViewButtonText(); });
            UiKit.Safe(delegate { RefreshDetail(q); });
        }

        // 逐赛制收集"有人的档位", 顺序即滚动顺序
        private void RefreshDetail(CsrQueueStats q)
        {
            if (_detailList == null) return;

            _detailItems.Clear();
            CollectFormat(q, PcsrRuleFormat.StandardAllPeak);
            CollectFormat(q, PcsrRuleFormat.HardcoreAscent4);
            CollectFormat(q, PcsrRuleFormat.BiomeSprint);

            // 指纹没变就不重设条数, 避免 0.2s 一次的无谓重排
            int hash = 17;
            for (int i = 0; i < _detailItems.Count; i++)
            {
                hash = hash * 31 + ((int)_detailItems[i].Format + 2) * 97 + _detailItems[i].Ascent
                    + (int)_detailItems[i].Playstyle * 13;
            }
            if (hash != _detailHash)
            {
                _detailHash = hash;
                _detailList.SetItemCount(_detailItems.Count);
            }

            BindDetailRows();
        }

        private void CollectFormat(CsrQueueStats q, PcsrRuleFormat format)
        {
            if (q == null) return;
            List<AscentsCell> occupied = q.OccupiedCells(format);
            if (occupied == null) return;
            for (int i = 0; i < occupied.Count; i++)
            {
                _detailItems.Add(new DetailKey(format, occupied[i].Ascent, occupied[i].Playstyle));
            }
        }

        // 滚动与刷新共用: 按当前可视起点回填行文本
        private void BindDetailRows()
        {
            if (_detailList == null) return;
            bool empty = _detailItems.Count == 0;
            UiKit.SetActive(_lblDetailEmpty, empty);
            UiKit.SetActive(_detailList, !empty);

            for (int row = 0; row < _detailList.RowCount; row++)
            {
                int dataIndex = _detailList.VisibleStartIndex + row;
                TextMeshProUGUI lbl = row < _detailCells.Count ? _detailCells[row] : null;
                if (lbl == null) continue;
                if (empty || dataIndex < 0 || dataIndex >= _detailItems.Count)
                {
                    lbl.text = string.Empty;
                    continue;
                }

                DetailKey key = _detailItems[dataIndex];
                string head = FormatTitle(key.Format) + " · " + MatchNaming.GetAscentDisplayName(key.Ascent);
                if (key.Playstyle == PcsrPlaystyle.PureBody)
                {
                    head = CsrLoc.T("playstyle.short.purebody") + " · " + head;
                }
                CsrQueueStats q = _stats;
                if (q == null)
                {
                    lbl.text = head;
                    continue;
                }
                lbl.text = CsrLoc.T("win.queue.detail.row", head,
                    q.CellPlayers(key.Format, key.Ascent, key.Playstyle),
                    q.CellWaiting(key.Format, key.Ascent, key.Playstyle),
                    q.CellActive(key.Format, key.Ascent, key.Playstyle));
            }
        }

        private static string FormatTitle(PcsrRuleFormat format)
        {
            if (format == PcsrRuleFormat.StandardAllPeak) return CsrLoc.T("win.queue.mode.std");
            if (format == PcsrRuleFormat.HardcoreAscent4) return CsrLoc.T("win.queue.mode.asc");
            return CsrLoc.T("win.queue.mode.spr");
        }

        private void FillRatioBar(Image bar, float ratio)
        {
            if (bar == null) return;
            float full = _queueBarW;
            RectTransform rt = (RectTransform)bar.transform;
            Vector2 size = rt.sizeDelta;
            size.x = Mathf.Clamp01(ratio) * full;
            rt.sizeDelta = size;
        }
    }
}
