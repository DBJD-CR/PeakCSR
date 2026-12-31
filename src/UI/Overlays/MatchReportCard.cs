using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCSR
{
    // 统一战报卡片: 结算弹窗与历史回看共用同一棵 UI 树与渲染逻辑
    // 布局自上而下: 概要+宝石徽章 -> 标题/来源 -> ELO 卡 -> 原因/防刷/核验/异常卡 -> 赛段表 -> (宿主按钮区)
    public sealed class MatchReportCard
    {
        public const float WindowWidth = 1280f;
        public const float WindowHeight = 1020f;
        public const float TitleBarHeight = 78f;
        // 底部按钮统一放在 body 坐标 y=868 (body 高约 WindowHeight - TitleBarHeight - 16 = 926)
        public const float FooterButtonY = 868f;
        public const float FooterButtonHeight = 46f;

        private const float Pad = 22f;
        private const int SplitRowCapacity = 10;
        private const float BoxPad = MenuLayout.BoxPad;

        private static readonly Color[] GemColors =
        {
            new Color(0.68f, 0.46f, 0f, 1f),
            new Color(0.10f, 0.42f, 0.78f, 1f),
            new Color(0.80f, 0.14f, 0.14f, 1f),
            new Color(0.14f, 0.54f, 0.26f, 1f)
        };

        private static readonly Color VoidAmber = new Color(0.62f, 0.33f, 0f, 1f);
        private static readonly Color AnomalyRed = new Color(0.78f, 0.15f, 0.15f, 1f);
        private static readonly Color TrackBackColor = new Color(0.82f, 0.85f, 0.83f, 1f);
        private static readonly Color BarOldColor = new Color(0.62f, 0.66f, 0.65f, 1f);
        private static readonly Color BarWinColor = new Color(0.11f, 0.51f, 0.29f, 1f);
        private static readonly Color BarLoseColor = new Color(0.78f, 0.20f, 0.18f, 1f);
        private static readonly Color BarVoidColor = new Color(0.35f, 0.38f, 0.44f, 1f);

        private TextMeshProUGUI _subtitle;
        private Image _gemIcon;
        private TextMeshProUGUI _gemBadge;
        private TextMeshProUGUI _title;
        private TextMeshProUGUI _sourceBadge;
        private TextMeshProUGUI _eloBig;
        private TextMeshProUGUI _tierLabel;
        private RectTransform _barOldRt;
        private RectTransform _barNewRt;
        private Image _barNewImage;
        private float _barTotalWidth = 1f;
        private TextMeshProUGUI _runSummary;
        private TextMeshProUGUI _eloDetail;
        private TextMeshProUGUI _reasonLine;
        private TextMeshProUGUI _scoringLine;
        private TextMeshProUGUI _verifyLine;
        private TextMeshProUGUI _integrityLine;
        private TextMeshProUGUI _splitHeader;
        private readonly TextMeshProUGUI[] _splitRows = new TextMeshProUGUI[SplitRowCapacity];
        private TextMeshProUGUI _splitsEmpty;

        private float _animOldWidth;
        private float _animNewWidth;
        private bool _crossedTier;
        private string _tierText = "";
        private string _sourceKey = "history";

        public MatchReportCard(Transform body)
        {
            float w = WindowWidth;
            float inner = w - 52f;

            // 1. 概要行 (y=6) + 右侧宝石徽章 (图标紧贴“XX宝石开”)
            _subtitle = UiKit.CreateText(body, "Sub", "", 16f, PeakWindowStyle.TextMuted, 26f, 6f, inner - 250f, 26f);
            _subtitle.overflowMode = TextOverflowModes.Ellipsis;

            float gemIconX = 26f + inner - 200f;
            GameObject gemGo = new GameObject("GemIcon", typeof(RectTransform), typeof(Image));
            gemGo.transform.SetParent(body, false);
            RectTransform gemRt = (RectTransform)gemGo.transform;
            gemRt.anchorMin = new Vector2(0f, 1f);
            gemRt.anchorMax = new Vector2(0f, 1f);
            gemRt.pivot = new Vector2(0f, 1f);
            NativeUiFactory.Place(gemRt, gemIconX, 5f, 26f, 26f);
            _gemIcon = gemGo.GetComponent<Image>();
            _gemIcon.preserveAspect = true;
            _gemIcon.raycastTarget = false;

            _gemBadge = UiKit.CreateText(body, "GemBadge", "", 18f, PeakWindowStyle.Heading, gemIconX + 32f, 6f, 170f, 26f);
            _gemBadge.overflowMode = TextOverflowModes.Overflow;

            // 2. 标题 + 右侧来源/结算时间 (y=32)
            _title = UiKit.CreateText(body, "Title", "", 29f, PeakWindowStyle.Positive, 26f, 32f, inner - 600f, 40f);
            _sourceBadge = UiKit.CreateTextRight(body, "Source", "", 14f, PeakWindowStyle.TextMuted, w - 26f - 620f, 44f, 620f, 24f);

            // 3. ELO 结算卡 (y=74, h=188, 底 262)
            RectTransform eloBox = PeakWindowStyle.CreateBox(body, "EloBox", CsrLoc.T("post.box.elo"), 26f, 74f, inner, 188f);
            LocalizedTextBinder.BindBoxHeading(eloBox, "post.box.elo");
            float eloInner = inner - BoxPad * 2f;

            _eloBig = UiKit.CreateText(eloBox, "EloBig", "", 32f, PeakWindowStyle.TextPrimary, Pad, 42f, 370f, 42f);
            _tierLabel = UiKit.CreateText(eloBox, "Tier", "", 22f, PeakWindowStyle.Heading, Pad + 380f, 46f, 600f, 36f);

            Image back = PeakWindowStyle.CreateSurface(eloBox, "BarBack", TrackBackColor, 8);
            NativeUiFactory.Place((RectTransform)back.transform, Pad, 92f, eloInner, 14f);
            _barTotalWidth = Mathf.Max(1f, eloInner);

            Image oldFill = PeakWindowStyle.CreateSurface(eloBox, "BarOld", BarOldColor, 8);
            _barOldRt = (RectTransform)oldFill.transform;
            NativeUiFactory.Place(_barOldRt, Pad, 93f, 0f, 12f);

            Image newFill = PeakWindowStyle.CreateSurface(eloBox, "BarNew", BarWinColor, 8);
            _barNewImage = newFill;
            _barNewRt = (RectTransform)newFill.transform;
            NativeUiFactory.Place(_barNewRt, Pad, 93f, 0f, 12f);

            _runSummary = UiKit.CreateText(eloBox, "RunSummary", "", 15f, PeakWindowStyle.TextMuted, Pad, 110f, eloInner, 22f);
            _eloDetail = UiKit.CreateText(eloBox, "EloDetail", "", 15f, PeakWindowStyle.TextPrimary, Pad, 134f, eloInner, 46f, true);
            _eloDetail.textWrappingMode = TextWrappingModes.Normal;
            _eloDetail.overflowMode = TextOverflowModes.Ellipsis;

            // 4. 结论 / 防刷 / 核验 / 异常卡 (y=270, h=178, 底 448)
            RectTransform infoBox = PeakWindowStyle.CreateBox(body, "ContextBox", CsrLoc.T("report.box.context"), 26f, 270f, inner, 178f);
            LocalizedTextBinder.BindBoxHeading(infoBox, "report.box.context");
            float infoInner = inner - BoxPad * 2f;

            _reasonLine = MakeLine(infoBox, "Reason", 42f, 17f, infoInner);
            _scoringLine = MakeLine(infoBox, "Scoring", 71f, 15f, infoInner);
            _verifyLine = MakeLine(infoBox, "Verify", 98f, 14f, infoInner);
            _integrityLine = MakeLine(infoBox, "Integrity", 123f, 14f, infoInner);
            _integrityLine.textWrappingMode = TextWrappingModes.Normal;
            _integrityLine.overflowMode = TextOverflowModes.Ellipsis;
            NativeUiFactory.Place((RectTransform)_integrityLine.transform, Pad, 123f, infoInner, 42f);

            // 5. 赛段对比表 (y=456, h=400, 底 856; 上方留给底部按钮 868)
            RectTransform splitBox = PeakWindowStyle.CreateBox(body, "SplitsBox", CsrLoc.T("post.box.splits"), 26f, 456f, inner, 400f);
            LocalizedTextBinder.BindBoxHeading(splitBox, "post.box.splits");
            float spInner = inner - BoxPad * 2f;

            _splitHeader = UiKit.CreateText(splitBox, "Header", BuildSplitHeader(), 16f, PeakWindowStyle.Heading, Pad, 46f, spInner, 26f);
            PeakWindowStyle.CreateSeparator(splitBox, "Sep", Pad, 72f, spInner);

            const float rowH = 31f;
            for (int i = 0; i < SplitRowCapacity; i++)
            {
                _splitRows[i] = UiKit.CreateText(splitBox, "Row" + i, "", 17f, PeakWindowStyle.TextPrimary, Pad, 78f + i * rowH, spInner, rowH);
                _splitRows[i].textWrappingMode = TextWrappingModes.NoWrap;
            }

            _splitsEmpty = UiKit.CreateText(splitBox, "Empty", CsrLoc.T("post.splits.empty"), 16f, PeakWindowStyle.TextMuted, Pad, 86f, spInner, 40f, true);
        }

        private static TextMeshProUGUI MakeLine(Transform parent, string name, float y, float size, float w)
        {
            TextMeshProUGUI t = UiKit.CreateText(parent, name, "", size, PeakWindowStyle.TextPrimary, Pad, y, w, 24f);
            t.overflowMode = TextOverflowModes.Ellipsis;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            return t;
        }

        // 渲染完整战报; animate=false 时立即落到最终值, animate=true 时由宿主 Update 调 TickAnimation 补间
        public void Render(CsrPostMatchData d, string sourceKey, string settledAtText, bool animate, float animStart, float animFrom, float animTo)
        {
            if (d == null) return;
            _sourceKey = sourceKey ?? "history";

            if (d.IsVoid)
            {
                _title.text = CsrLoc.T("post.title.void");
                _title.color = PeakWindowStyle.TextMuted;
            }
            else
            {
                _title.text = d.IWon ? CsrLoc.T("post.title.win") : CsrLoc.T("post.title.loss");
                _title.color = d.IWon ? PeakWindowStyle.Positive : PeakWindowStyle.Danger;
            }

            string psLabel = CsrLoc.T("post.playstyle",
                CsrLoc.T(d.Playstyle == PcsrPlaystyle.PureBody ? "playstyle.purebody" : "playstyle.standard"));
            string sub = psLabel + "  ·  " + CsrLoc.T("post.subtitle",
                d.InviteCode, MatchNaming.GetAscentShortName(d.Ascent), d.LevelIndex, d.BiomeLabel, d.Seed);
            if (!string.IsNullOrEmpty(d.OpponentName)) sub += "  ·  " + CsrLoc.T("report.opponent", d.OpponentName);
            _subtitle.text = sub;

            // 宝石徽章: 图标 + “XX宝石开” (与网站 seedTypeStartName 一致)
            Sprite gemSprite = GemSprites.Get(d.SeedType);
            bool hasGem = gemSprite != null && d.SeedType >= 0 && d.SeedType < GemColors.Length;
            _gemIcon.sprite = gemSprite;
            _gemIcon.gameObject.SetActive(hasGem);
            _gemBadge.text = hasGem ? ReportReasonText.DescribeGemDistribution(d.SeedType) : "";
            _gemBadge.color = hasGem ? GemColors[d.SeedType] : PeakWindowStyle.TextMuted;

            string srcText = CsrLoc.T("report.source." + _sourceKey);
            // 未知 source key 时回退为原始码, 不显示 key 本身
            if (srcText == "report.source." + _sourceKey) srcText = "";
            _sourceBadge.text = string.IsNullOrEmpty(settledAtText) ? srcText
                : (string.IsNullOrEmpty(srcText) ? settledAtText : srcText + "  |  " + settledAtText);

            string tierName = d.NewElo > 0 ? TierCatalog.GetTierName(d.NewElo) : CsrLoc.LocalizeStored(d.NewTier);
            _tierText = PcsrColors.Wrap(TierCatalog.GetTierHexColorOnLight(d.NewElo), tierName);

            _runSummary.text = CsrLoc.T("report.used_time", d.MyTotalMs > 0 ? CsrFormat.FormatClockMs(d.MyTotalMs) : "-")
                + "   ·   " + CsrLoc.T("report.progress", Mathf.RoundToInt(d.MyProgress * 100f), Mathf.RoundToInt(d.OppProgress * 100f));

            _eloDetail.text = BuildEloDetail(d);

            int oldFloor, oldCeil, newFloor, newCeil;
            float oldRatio = TierCatalog.GetTierProgress01(d.OldElo, out oldFloor, out oldCeil);
            float newRatio = TierCatalog.GetTierProgress01(d.NewElo, out newFloor, out newCeil);
            _crossedTier = oldFloor != newFloor || oldCeil != newCeil;

            _barNewImage.color = d.IsVoid ? BarVoidColor : (d.TotalDelta >= 0 ? BarWinColor : BarLoseColor);
            SetWidth(_barOldRt, oldRatio * _barTotalWidth);
            _animOldWidth = oldRatio * _barTotalWidth;
            _animNewWidth = (d.IsVoid ? oldRatio : newRatio) * _barTotalWidth;

            if (animate)
            {
                _eloBig.text = FormatEloBig(d, Mathf.RoundToInt(animFrom));
                SetWidth(_barNewRt, _animOldWidth);
            }
            else
            {
                _eloBig.text = FormatEloBig(d, d.NewElo);
                SetWidth(_barNewRt, _animNewWidth);
                _tierLabel.text = _tierText + (_crossedTier ? CsrLoc.T("post.tier.changed") : "");
            }

            // 原因 / 防刷 / 核验 / 异常
            _reasonLine.text = d.IsVoid
                ? CsrLoc.T("report.line.void_reason", ReportReasonText.ResolveVoidLine(d))
                : CsrLoc.T("report.line.end_reason", ReportReasonText.ResolveEndReasonLine(d));
            _reasonLine.color = d.IsVoid ? VoidAmber : PeakWindowStyle.TextPrimary;

            string scoring = ReportReasonText.BuildScoringLine(d);
            bool antiTriggered = !d.IsVoid && d.IsRatedMatch && d.AntiBoostWeight < 0.999;
            _scoringLine.text = CsrLoc.T("report.line.scoring", string.IsNullOrEmpty(scoring) ? "-" : scoring);
            _scoringLine.color = antiTriggered ? VoidAmber : PeakWindowStyle.TextPrimary;

            string verify = ReportReasonText.DescribeVerifyMethod(d.VerifyMethod);
            if (string.IsNullOrEmpty(verify))
            {
                verify = d.IsRatedMatch ? CsrLoc.T("report.verify.local_pending") : CsrLoc.T("report.scoring.unrated_room");
            }
            _verifyLine.text = CsrLoc.T("report.line.verify", verify);
            _verifyLine.color = PeakWindowStyle.TextMuted;

            string integrity = ReportReasonText.BuildIntegritySummary(d);
            bool hasIntegrity = !string.IsNullOrEmpty(integrity);
            _integrityLine.text = CsrLoc.T("report.line.integrity",
                hasIntegrity ? integrity.Replace("\n", "   |   ") : CsrLoc.T("report.integrity.clean"));
            _integrityLine.color = hasIntegrity ? AnomalyRed : PeakWindowStyle.TextMuted;

            RenderSplitsOnly(d);
        }

        public void RenderSplitsOnly(CsrPostMatchData d)
        {
            if (d == null) return;
            _splitHeader.text = BuildSplitHeader();
            bool has = d.Splits != null && d.Splits.Count > 0;
            _splitsEmpty.gameObject.SetActive(!has);
            if (!has)
            {
                // 回看云端降级行没有分段时说明“未存档”; 本地/结算说明无打卡记录
                bool cloudMissing = _sourceKey == "history" || _sourceKey == "cloud";
                _splitsEmpty.text = CsrLoc.T(cloudMissing ? "report.splits.missing" : "post.splits.empty");
            }

            for (int i = 0; i < SplitRowCapacity; i++)
            {
                if (!has || i >= d.Splits.Count)
                {
                    _splitRows[i].gameObject.SetActive(false);
                    continue;
                }
                CsrSplitRow row = d.Splits[i];
                bool zh = CsrLoc.Current == CsrLanguage.ZhCn;
                string segLabel = PcsrBiomes.ColoredByKey(row.Key, row.Label, zh);
                string mySeg = FormatSegmentCell(row.MySegMs, row.MyEstimated, row.MyReached, row.MyFraction);
                string oppSeg = FormatSegmentCell(row.OppSegMs, row.OppEstimated, row.OppReached, row.OppFraction);
                string myCum = FormatCumCell(row.MyMs, row.MyEstimated, row.MyReached);
                string oppCum = FormatCumCell(row.OppMs, row.OppEstimated, row.OppReached);
                string segDelta, segHex, cumDelta, cumHex;
                BuildDelta(row.MySegMs, row.OppSegMs, out segDelta, out segHex);
                BuildDelta(row.MyMs, row.OppMs, out cumDelta, out cumHex);

                _splitRows[i].gameObject.SetActive(true);
                _splitRows[i].text = ColSeg + (i + 1) + " " + segLabel
                    + ColMySeg + mySeg + ColOppSeg + oppSeg + ColSegDelta + PcsrColors.WrapNum(segHex, segDelta)
                    + ColMyCum + myCum + ColOppCum + oppCum + ColCumDelta + PcsrColors.WrapNum(cumHex, cumDelta);
            }
        }

        // 驱动 ELO 数字与进度条补间 (结算窗口 Update 调用)
        public void TickAnimation(CsrPostMatchData d, float animStart, float animFrom, float animTo, float animSeconds)
        {
            if (d == null) return;
            float t = Mathf.Clamp01((Time.unscaledTime - animStart) / Mathf.Max(0.01f, animSeconds));
            float eased = 1f - Mathf.Pow(1f - t, 3f);
            int shown = Mathf.RoundToInt(Mathf.Lerp(animFrom, animTo, eased));
            _eloBig.text = FormatEloBig(d, shown);
            SetWidth(_barNewRt, Mathf.Lerp(_animOldWidth, _animNewWidth, eased));

            if (t >= 1f)
            {
                _tierLabel.text = _tierText + (_crossedTier ? CsrLoc.T("post.tier.changed") : "");
            }
        }

        private static string FormatEloBig(CsrPostMatchData d, int shown)
        {
            if (d.IsVoid)
                return PcsrColors.Wrap("2A3441", shown.ToString()) + "  " + PcsrColors.Wrap(PcsrColors.VoidTone, "±0");
            string sign = d.TotalDelta >= 0 ? "+" : "";
            string hex = d.TotalDelta >= 0 ? PcsrColors.Positive : PcsrColors.Danger;
            return PcsrColors.Wrap("2A3441", shown.ToString()) + "  " + PcsrColors.Wrap(hex, sign + d.TotalDelta);
        }

        private static string BuildEloDetail(CsrPostMatchData d)
        {
            if (d.IsVoid)
            {
                return CsrLoc.T("post.elo.void_detail", d.OldElo, Mathf.RoundToInt(d.MyProgress * 100f), Mathf.RoundToInt(d.OppProgress * 100f));
            }
            if (!d.HasBreakdown)
            {
                return CsrLoc.T("report.detail.total_only", (d.TotalDelta >= 0 ? "+" : "") + d.TotalDelta, d.NewElo);
            }
            string baseSign = d.BaseDelta >= 0 ? "+" : "";
            string bonusSign = d.ProgressBonus >= 0 ? "+" : "";
            string floorText = d.IWon ? ((d.FloorAdjust >= 0 ? "+" : "") + d.FloorAdjust) : "—";
            string detail = CsrLoc.T("post.elo.detail2", d.OldElo, d.NewElo,
                baseSign + d.BaseDelta, bonusSign + d.ProgressBonus, floorText,
                Mathf.RoundToInt(d.MyProgress * 100f), Mathf.RoundToInt(d.OppProgress * 100f));
            if (d.CloudSettled && d.AuthNewElo > 0)
            {
                detail += "\n" + CsrLoc.T("post.elo.auth_suffix", (d.TotalDelta >= 0 ? "+" : "") + d.TotalDelta)
                    + "  " + CsrLoc.T("report.detail.estimated");
                if (d.CloudDrift && d.LocalEstimateNewElo != d.NewElo)
                {
                    int localDelta = d.LocalEstimateNewElo - d.OldElo;
                    detail += "  |  " + CsrLoc.T("report.elo.drift_short", (localDelta >= 0 ? "+" : "") + localDelta, d.LocalEstimateNewElo);
                }
            }
            else if (d.IsRatedMatch)
            {
                detail += "\n" + CsrLoc.T("post.elo.pending", (d.TotalDelta >= 0 ? "+" : "") + d.TotalDelta, d.NewElo);
            }
            return detail;
        }

        private const string ColSeg = "<pos=0%>";
        private const string ColMySeg = "<pos=16%>";
        private const string ColOppSeg = "<pos=30%>";
        private const string ColSegDelta = "<pos=44%>";
        private const string ColMyCum = "<pos=57%>";
        private const string ColOppCum = "<pos=71%>";
        private const string ColCumDelta = "<pos=86%>";

        private static string BuildSplitHeader()
        {
            return ColSeg + CsrLoc.T("post.splits.col_seg")
                + ColMySeg + CsrLoc.T("post.splits.col_my_seg")
                + ColOppSeg + CsrLoc.T("post.splits.col_opp_seg")
                + ColSegDelta + CsrLoc.T("post.splits.col_seg_delta")
                + ColMyCum + CsrLoc.T("post.splits.col_my_cum")
                + ColOppCum + CsrLoc.T("post.splits.col_opp_cum")
                + ColCumDelta + CsrLoc.T("post.splits.col_cum_delta");
        }

        private static void SetWidth(RectTransform rt, float w)
        {
            Vector2 size = rt.sizeDelta;
            size.x = Mathf.Max(0f, w);
            rt.sizeDelta = size;
        }

        internal static string FormatCumCell(long ms, bool estimated, bool reached)
        {
            if (ms > 0) return (estimated ? "~" : "") + CsrFormat.FormatClockMs(ms);
            return reached ? CsrLoc.T("post.splits.missing") : "-";
        }

        internal static string FormatSegmentCell(long ms, bool estimated, bool reached, float fraction)
        {
            if (ms > 0) return (estimated ? "~" : "") + CsrFormat.FormatClockMs(ms);
            if (reached) return CsrLoc.T("post.splits.missing");
            float shown = Mathf.Clamp(fraction, 0f, 0.99f);
            int percent = Mathf.RoundToInt(shown * 100f);
            if (percent <= 0) return CsrLoc.T("post.splits.unreached");
            return CsrLoc.T("post.splits.stopped", percent);
        }

        private static void BuildDelta(long mine, long theirs, out string text, out string hex)
        {
            text = "-";
            hex = PcsrColors.VoidTone;
            if (mine <= 0 || theirs <= 0) return;
            long delta = mine - theirs;
            if (delta < 0)
            {
                text = "-" + CsrFormat.FormatClockMs(System.Math.Abs(delta));
                hex = PcsrColors.Positive;
            }
            else if (delta > 0)
            {
                text = "+" + CsrFormat.FormatClockMs(delta);
                hex = PcsrColors.Danger;
            }
            else
            {
                text = "±0.000";
            }
        }
    }
}
