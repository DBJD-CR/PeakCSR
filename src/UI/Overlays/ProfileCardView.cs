using System;
using RankedPeak.Services;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 玩家资料卡 (Tab 化: 概览 / 最佳时间 / 偏好)
    public sealed class ProfileCardView : MonoBehaviour
    {
        private enum Tab { Overview = 0, Bests = 1, Prefs = 2 }

        private static ProfileCardView _instance;
        public static ProfileCardView Instance { get { return _instance; } }

        private RectTransform _profileRoot;
        private PeakWindowStyle.WindowParts _profileWindow;
        private bool _profileOpen;
        private string _profileSteamId = "";
        private bool _profileIsSelf;
        private bool _profileNickBusy;
        private Tab _tab = Tab.Overview;

        // Tab 按钮
        private Button _tabOverview;
        private Button _tabBests;
        private Button _tabPrefs;
        private readonly GameObject[] _tabPages = new GameObject[3];

        // ---- 概览页 ----
        private TextMeshProUGUI _profileTitle;
        private TextMeshProUGUI _profileMeta;
        private TextMeshProUGUI _profileBody;
        private TextMeshProUGUI _profileModes;
        private TextMeshProUGUI _profileFav;
        private TextMeshProUGUI _profileAcctStatus;
        private TextMeshProUGUI _profileAcctDetail;

        // ---- 最佳时间页 ----
        private TextMeshProUGUI _lblAllPeakPb;
        private TextMeshProUGUI _lblAllPeakAt;
        private TextMeshProUGUI _lblAllPeakAvg;
        private TextMeshProUGUI _lblBpt;
        private TextMeshProUGUI _lblBptRoute;
        private TextMeshProUGUI _lblAscent7;
        private TextMeshProUGUI _lblAscent7At;
        private TextMeshProUGUI _lblAscent8;
        private TextMeshProUGUI _lblAscent8At;
        // 卡片标题随"最佳 / 平均"视图切换, 构建期缓存引用, 不做每帧 Find
        private TextMeshProUGUI _lblModesHeader;
        private TextMeshProUGUI _lblAllPeakCaption;
        private TextMeshProUGUI _lblBptCaption;
        private TextMeshProUGUI _lblAscent7Caption;
        private TextMeshProUGUI _lblAscent8Caption;
        private Button _btnModeBest;
        private Button _btnModeAvg;
        private Button _btnPlaystyleStd;
        private Button _btnPlaystylePure;
        // false = 最佳时间, true = 平均时间 (表头与数据行同时切换)
        private bool _showAverages;
        // 玩法视图: 标准 / 纯体术各自独立台账
        private PcsrPlaystyle _playstyle = PcsrPlaystyle.Standard;
        private TextMeshProUGUI _lblPbTableHeader;
        private TextMeshProUGUI _lblPbSource;
        // 固定行渲染: 行数与 TrackableBiomes 一样多即可
        private readonly System.Collections.Generic.List<TextMeshProUGUI> _pbRows
            = new System.Collections.Generic.List<TextMeshProUGUI>();

        // ---- 偏好页 ----
        private TextMeshProUGUI _profileNickLabel;
        private TextMeshProUGUI _profileNickHint;
        private TMP_InputField _profileNickInput;
        private Button _profileNickSave;
        private TextMeshProUGUI _profileBiomeLabel;
        private PcsrDropdown _profileBiomeDropdown;
        private TextMeshProUGUI _profileDislikedLabel;
        private PcsrDropdown _profileDislikedDropdown;
        private TextMeshProUGUI _profileCountryLabel;
        private PcsrDropdown _profileCountryDropdown;
        private TextMeshProUGUI _profilePrefHint;

        // PB 来源状态, 按 steamId 分开记
        private enum PbSourceState { Loading = 0, Ok = 1, Failed = 2 }
        private readonly System.Collections.Generic.Dictionary<string, PbSourceState> _pbSourceStates
            = new System.Collections.Generic.Dictionary<string, PbSourceState>(StringComparer.Ordinal);

        private void Awake()
        {
            _instance = this;
            CsrLoc.OnLanguageChanged += OnLanguageChanged;
            EventBus.OnPbsUpdated += OnPbsUpdated;
            EventBus.OnPbsFetchCompleted += OnPbsFetchCompleted;
        }

        private void OnDestroy()
        {
            CsrLoc.OnLanguageChanged -= OnLanguageChanged;
            EventBus.OnPbsUpdated -= OnPbsUpdated;
            EventBus.OnPbsFetchCompleted -= OnPbsFetchCompleted;
        }

        // 云端 PB 异步到位: 只有当前档案正好是这个人且正停在"最佳时间"页才重绘
        private void OnPbsUpdated(string steamId)
        {
            if (!_profileOpen || _profileRoot == null) return;
            if (!string.Equals(steamId, _profileSteamId, StringComparison.Ordinal)) return;
            if (_tab != Tab.Bests) return;
            RefreshBests();
        }

        // 拉取结束 (成功/失败都给): 切状态并重绘来源小字
        // 状态按 steamId 落档, 即使结果在"看别人"期间到达也不会丢
        private void OnPbsFetchCompleted(string steamId, bool ok)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            _pbSourceStates[steamId] = ok ? PbSourceState.Ok : PbSourceState.Failed;
            if (!_profileOpen || _profileRoot == null) return;
            if (!string.Equals(steamId, _profileSteamId, StringComparison.Ordinal)) return;
            // 来源行只存在于"最佳时间"页, 停在其他页等切页时自然生效
            if (_tab == Tab.Bests) RefreshBests();
        }

        public bool IsOpen { get { return _profileOpen; } }

        private void OnLanguageChanged()
        {
            // 未构建的页在下次切到时会按新语言直接建好
            if (_profileBiomeDropdown != null)
            {
                _profileBiomeDropdown.SetOptions(PcsrBiomes.ColoredLabels(CsrLoc.Current == CsrLanguage.ZhCn));
            }
            if (_profileDislikedDropdown != null)
            {
                _profileDislikedDropdown.SetOptions(PcsrBiomes.ColoredLabels(CsrLoc.Current == CsrLanguage.ZhCn));
            }
            // 国籍选项名含中英文, 切语言必须一起重建, 否则会停在上一种语言
            if (_profileCountryDropdown != null)
            {
                _profileCountryDropdown.SetOptions(
                    PcsrCountries.Labels(CsrLoc.Current == CsrLanguage.ZhCn, CsrLoc.T("profile.country.unset")));
            }
            if (_profileOpen && _profileRoot != null && _profileSteamId != "")
            {
                LadderSyncService svc = LadderSyncService.Instance;
                CloudProfile cached = svc != null ? svc.CachedProfile(_profileSteamId) : null;
                if (cached != null) RenderProfile(_profileSteamId, cached);
                RefreshBests();
            }
        }

        public static void ShowProfileByEntry(CloudRankEntry entry)
        {
            Ensure();
            _instance.ShowProfileCard(entry);
        }

        public static void ShowMyProfile()
        {
            Ensure();
            _instance.OpenMyProfile();
        }

        private static void Ensure()
        {
            if (_instance == null)
            {
                GameObject go = new GameObject("PeakCSR_ProfileCard");
                DontDestroyOnLoad(go);
                go.AddComponent<ProfileCardView>();
            }
        }

        private void ShowProfileCard(CloudRankEntry entry)
        {
            if (_profileRoot == null) BuildProfileUi();
            if (_profileRoot == null) return;

            bool wasOpen = _profileOpen;
            _profileRoot.gameObject.SetActive(true);
            _profileRoot.SetAsLastSibling();
            _profileOpen = true;
            PcsrSfxUi.Opened(wasOpen);
            NativeUiFactory.EnsureCanvasAlive();
            NativeUiFactory.EnsureTopMost();

            _showAverages = false;
            _playstyle = PcsrPlaystyle.Standard;
            // 同一玩家重复打开时保留已有结果, 只有首次或上次失败的才重新进入加载态
            PbSourceState prev;
            if (!_pbSourceStates.TryGetValue(entry.SteamId, out prev) || prev == PbSourceState.Failed)
            {
                _pbSourceStates[entry.SteamId] = PbSourceState.Loading;
            }
            RenderProfile(entry.SteamId, CloudProfile.FromEntry(entry));
            RefreshBests();
            SetTab(Tab.Overview);

            LadderSyncService svc = LadderSyncService.Instance;
            if (svc != null)
            {
                svc.RequestProfile(entry.SteamId, p =>
                {
                    if (p != null && _profileOpen && _profileSteamId == p.SteamId) RenderProfile(p.SteamId, p);
                });
                // 看别人的 PB 也从云端拉
                svc.PullPbs(entry.SteamId);
            }
        }

        private void RenderProfile(string steamId, CloudProfile p)
        {
            if (p == null) return;
            _profileSteamId = steamId;

            string tierHex = TierCatalog.GetTierHexColorOnLight(p.Elo);
            string tierName = TierCatalog.GetTierName(p.Elo);
            string name = p.DisplayName;
            if (string.IsNullOrEmpty(name)) name = CsrLoc.T("common.anonymous");

            string mySteamId = "";
            try { mySteamId = SteamIdentity.GetSteamId64(); } catch { }
            bool isSelf = !string.IsNullOrEmpty(mySteamId) && steamId == mySteamId;
            _profileIsSelf = isSelf;
            EnsurePageBuilt(0);
            EnsurePageBuilt((int)_tab);
            ShowSelfEditors(isSelf);
            if (isSelf && _profileNickInput != null && !_profileNickInput.isFocused)
            {
                _profileNickInput.text = p.Nickname ?? "";
            }
            if (_profileBiomeDropdown != null && !_profileBiomeDropdown.IsOpen)
            {
                int biomeIdx = p.FavoriteMap >= 0 && p.FavoriteMap < PcsrBiomes.Count ? p.FavoriteMap : -1;
                _profileBiomeDropdown.SetValue(biomeIdx, false);
            }
            if (_profileCountryDropdown != null)
            {
                _profileCountryDropdown.SetValue(PcsrCountries.ToDropdownIndex(p.Country), false);
            }
            if (_profileDislikedDropdown != null && !_profileDislikedDropdown.IsOpen)
            {
                int idx = p.DislikedMap >= 0 && p.DislikedMap < PcsrBiomes.Count ? p.DislikedMap : -1;
                _profileDislikedDropdown.SetValue(idx, false);
            }

            if (_profileTitle != null) _profileTitle.text = CsrLoc.T("profile.title", name);
            if (_profileMeta != null)
            {
                string rank = p.GlobalRank > 0 ? ("#" + p.GlobalRank) : "-";
                string peakHex = TierCatalog.GetTierHexColorOnLight(p.PeakElo);
                _profileMeta.text = CsrLoc.T("profile.meta", rank, tierHex, tierName, p.Elo, peakHex, p.PeakElo);
            }
            if (_profileBody != null)
            {
                string streakHex = p.Streak > 0 ? PcsrColors.Positive : (p.Streak < 0 ? PcsrColors.Danger : PcsrColors.StreakNeutral);
                // 自己的最长连胜本地记录最权威 (云端可能还没回灌), 取两者较大值
                int bestStreak = p.BestStreak;
                if (isSelf)
                {
                    MatchCoordinator mc = MatchCoordinator.Instance;
                    if (mc != null && mc.Profile.BestStreak > bestStreak) bestStreak = mc.Profile.BestStreak;
                }
                _profileBody.text = CsrLoc.T("profile.body",
                    p.Wins, p.Losses, p.WinRatePercent, streakHex, p.Streak, bestStreak, p.TotalGames);
            }
            if (_profileModes != null)
            {
                _profileModes.text = CsrLoc.T("profile.modes",
                    p.WinsAllPeak + p.LossesAllPeak, p.WinsAllPeak, p.LossesAllPeak, p.ModeWinRatePercent(0),
                    p.WinsHardcore + p.LossesHardcore, p.WinsHardcore, p.LossesHardcore, p.ModeWinRatePercent(1),
                    p.WinsSprint + p.LossesSprint, p.WinsSprint, p.LossesSprint, p.ModeWinRatePercent(2));
            }
            if (_profileFav != null) _profileFav.text = BuildFavoriteLine(p, isSelf);
            RenderAccountStatus(p.AccountStatus);
        }

        private void RenderAccountStatus(CloudAccountStatus s)
        {
            if (_profileAcctStatus == null) return;
            CloudAccountStatus st = s ?? new CloudAccountStatus();
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string hex = PcsrColors.Positive;
            string labelKey = "profile.acct.good";
            if (st.Status == "banned" || st.Banned) { labelKey = "profile.acct.banned"; hex = PcsrColors.Danger; }
            else if (st.Status == "cooldown" || (st.CooldownActive && st.CooldownUntilMs > nowMs)) { labelKey = "profile.acct.cooldown"; hex = PcsrColors.GoldNum; }
            else if (st.Status == "marked" || st.Marked) { labelKey = "profile.acct.marked"; hex = PcsrColors.GoldNum; }

            string head = CsrLoc.T("profile.acct.title") + ":  " + PcsrColors.WrapBold(hex, CsrLoc.T(labelKey));
            if (st.Marked && labelKey != "profile.acct.marked")
            {
                head += PcsrColors.Wrap(PcsrColors.GoldNum, "  [" + CsrLoc.T("profile.acct.marked") + "]");
            }
            _profileAcctStatus.text = head;

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            if (labelKey == "profile.acct.banned")
            {
                sb.Append(st.Permanent ? CsrLoc.T("profile.acct.permanent") : CsrLoc.T("profile.acct.until", FormatStamp(st.BanUntilAtMs)));
                sb.Append("  ·  ");
            }
            else if (st.CooldownActive && st.CooldownUntilMs > nowMs)
            {
                long remainMs = Math.Max(0L, st.CooldownUntilMs - nowMs);
                sb.Append(CsrLoc.T("profile.acct.cooluntil",
                    BehaviorRules.FormatMinutes(Math.Max(1, (int)Math.Ceiling(remainMs / 60000.0))),
                    FormatStamp(st.CooldownUntilMs)));
                sb.Append("  ·  ");
            }
            if (labelKey == "profile.acct.banned" || labelKey == "profile.acct.cooldown")
            {
                string r = string.IsNullOrEmpty(st.Reason) ? CsrLoc.T("profile.acct.noReason") : st.Reason;
                sb.AppendLine(CsrLoc.T("profile.acct.reason", r));
            }
            else
            {
                sb.Append(CsrLoc.T("profile.acct.warns", st.Warnings, st.CooldownStage)).AppendLine();
            }

            sb.AppendLine(CsrLoc.T("profile.acct.exploit", st.HardHits, st.SuspiciousRows, st.ForceWinEvents));
            long lastAt = st.LastRecordAtMs > 0 ? st.LastRecordAtMs : st.LastExploitAtMs;
            string lastRaw = !string.IsNullOrEmpty(st.LastReasons) ? st.LastReasons : st.LastExploitKinds;
            if (lastAt > 0 && !string.IsNullOrEmpty(lastRaw))
            {
                bool zh = CsrLoc.Current == CsrLanguage.ZhCn;
                string sep = lastRaw.IndexOf(',') >= 0 ? "," : "+";
                string readable = IntegrityReasonLabels.DescribeList(lastRaw, sep, zh);
                sb.Append(CsrLoc.T("profile.acct.lastExploit", FormatStamp(lastAt), readable));
            }
            _profileAcctDetail.text = sb.ToString();
        }

        private static string FormatStamp(long utcMs)
        {
            if (utcMs <= 0) return "-";
            try { return DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm"); }
            catch { return "-"; }
        }


        // ===== 最佳时间页 =====

        private void RefreshBests()
        {
            PersonalBestService svc = PersonalBestService.Instance;
            if (svc == null) return;
            bool zh = CsrLoc.Current == CsrLanguage.ZhCn;

            // 关键: 按"当前档案是谁"取快照, 不能直接用单例台账
            PersonalBestSnapshot pb = svc.SnapshotFor(_profileSteamId);
            if (_lblPbSource != null)
            {
                _lblPbSource.text = RenderPbSource(pb);
            }

            // 标题/表头/按钮状态先刷: 即使后面算数值时抛异常, 玩家也能看到"视图确实切了"
            RefreshCaptionTexts();
            RefreshModesHeader();

            // 主数值两个视图共用同一个位置, 只换数字来源与副行内容
            long allPeak = pb.AllPeakMsOf(_playstyle);
            long allPeakAvg = pb.AvgAllPeakMsOf(_playstyle);
            if (_lblAllPeakPb != null)
            {
                // 全山是档案主展示字段, 用金色强调; 数字走 WrapNum 避免笔画粘连
                long headline = _showAverages ? allPeakAvg : allPeak;
                _lblAllPeakPb.text = headline > 0
                    ? PcsrColors.WrapNum(PcsrColors.GoldNum, CsrFormat.FormatClockMs(headline))
                    : CsrLoc.T("profile.pb.unset");
            }
            if (_lblAllPeakAt != null)
            {
                _lblAllPeakAt.text = FormatAchievedAt(allPeak, pb.AllPeakAtMsOf(_playstyle));
                UiKit.SetActive(_lblAllPeakAt, !_showAverages);
            }
            if (_lblAllPeakAvg != null)
            {
                // 右侧副行只在平均视图出现 (样本数)。
                // 最佳视图必须整条隐藏, 否则会与左侧达成时间显示成同一行重复内容
                _lblAllPeakAvg.text = FormatSamples(pb.AllPeakSamplesOf(_playstyle), true);
                UiKit.SetActive(_lblAllPeakAvg, _showAverages);
            }

            // 最佳可能时间 (BPT) 不跟随视图切换
            long bpt = pb.BestPossibleMsOf(_playstyle);
            if (_lblBpt != null)
            {
                _lblBpt.text = bpt > 0
                    ? PcsrColors.WrapNum(PcsrColors.Positive, CsrFormat.FormatClockMs(bpt))
                    : CsrLoc.T("profile.pb.unset");
            }
            if (_lblBptRoute != null)
            {
                // 算不出来时要说清缺哪一层, 否则玩家分不清"没跑过"与"只差熔炉"
                if (bpt > 0)
                {
                    string desc = pb.DescribeBptRouteOf(_playstyle, zh);
                    _lblBptRoute.text = string.IsNullOrEmpty(desc) ? "" : CsrLoc.T("profile.bpt.route", desc);
                }
                else
                {
                    string missing = pb.DescribeMissingBptLayerOf(_playstyle, zh);
                    _lblBptRoute.text = string.IsNullOrEmpty(missing)
                        ? "" : CsrLoc.T("profile.bpt.missing", missing);
                }
            }

            // 天阶卡: 数值与附加行各只有一个位置, 按视图切换内容
            long ascent7 = pb.AscentMsOf(7, _playstyle);
            long ascent8 = pb.AscentMsOf(8, _playstyle);
            long ascent7Avg = pb.AvgAscentMsOf(7, _playstyle);
            long ascent8Avg = pb.AvgAscentMsOf(8, _playstyle);
            if (_lblAscent7 != null) _lblAscent7.text = FormatPb(_showAverages ? ascent7Avg : ascent7);
            if (_lblAscent8 != null) _lblAscent8.text = FormatPb(_showAverages ? ascent8Avg : ascent8);
            // 平均视图小字说明"完成次数", 最佳视图说明"达成于..."
            if (_lblAscent7At != null) _lblAscent7At.text = _showAverages
                ? FormatRuns(pb.AscentSamplesOf(7, _playstyle))
                : FormatAchievedAt(ascent7, pb.AscentAtMsOf(7, _playstyle));
            if (_lblAscent8At != null) _lblAscent8At.text = _showAverages
                ? FormatRuns(pb.AscentSamplesOf(8, _playstyle))
                : FormatAchievedAt(ascent8, pb.AscentAtMsOf(8, _playstyle));

            // 赛段表数据行
            FillPbRows();
        }

        // 来源小字: 拉取中/失败/云端无记录/已同步
        private string RenderPbSource(PersonalBestSnapshot pb)
        {
            // 本人档案的数据在本地台账, 永远可用
            if (_profileIsSelf) return CsrLoc.T("profile.pb.source");
            PbSourceState state;
            if (!_pbSourceStates.TryGetValue(_profileSteamId, out state)) state = PbSourceState.Loading;
            if (state == PbSourceState.Loading) return CsrLoc.T("profile.pb.source.loading");
            if (state == PbSourceState.Failed) return CsrLoc.T("profile.pb.source.failed");
            if (pb == null || pb.Count <= 0) return CsrLoc.T("profile.pb.source.empty");
            return CsrLoc.T("profile.pb.source");
        }

        // 卡片标题与主卡副行一起跟随视图切换, 避免"数字变了标题没变"
        private void RefreshCaptionTexts()
        {
            // 平均视图下每张卡标题带具体对象
            bool pureBody = _playstyle == PcsrPlaystyle.PureBody;
            if (_lblAllPeakCaption != null)
            {
                string baseKey = _showAverages ? "profile.avg.allpeak" : "profile.pb.allpeak";
                string text = CsrLoc.T(baseKey);
                if (pureBody) text = CsrLoc.T("profile.pb.purebody_prefix", text);
                _lblAllPeakCaption.text = text;
            }
            // BPT 卡片标题不随视图变, 与数值语义保持一致
            if (_lblBptCaption != null)
            {
                _lblBptCaption.text = CsrLoc.T("profile.pb.bpt");
            }
            if (_lblAscent7Caption != null)
            {
                _lblAscent7Caption.text = CsrLoc.T(_showAverages ? "profile.avg.ascent7" : "profile.pb.ascent7");
            }
            if (_lblAscent8Caption != null)
            {
                _lblAscent8Caption.text = CsrLoc.T(_showAverages ? "profile.avg.ascent8" : "profile.pb.ascent8");
            }
        }

        // 表头与两个切换按钮的状态
        private void RefreshModesHeader()
        {
            if (_lblModesHeader != null)
            {
                _lblModesHeader.text = _showAverages
                    ? BuildTableHeader(CsrLoc.T("profile.avg.time"), CsrLoc.T("profile.pb.col_segment_avg"),
                        CsrLoc.T("profile.avg.runs_col"), CsrLoc.T("profile.avg.runs_col"))
                    : BuildTableHeader(CsrLoc.T("profile.pb.col_sprint"), CsrLoc.T("profile.pb.col_segment"),
                        CsrLoc.T("profile.pb.col_at"), CsrLoc.T("profile.pb.col_at"));
            }
            // 按钮文案不挂 binder, 切语言时要自己重写
            SetPillText(_btnModeBest, CsrLoc.T("profile.pb.mode.best"));
            SetPillText(_btnModeAvg, CsrLoc.T("profile.pb.mode.avg"));
            ApplyModeButtonStyle(_btnModeBest, !_showAverages);
            ApplyModeButtonStyle(_btnModeAvg, _showAverages);
            SetPillText(_btnPlaystyleStd, CsrLoc.T("profile.pb.mode.standard"));
            SetPillText(_btnPlaystylePure, CsrLoc.T("profile.pb.mode.purebody"));
            ApplyModeButtonStyle(_btnPlaystyleStd, _playstyle == PcsrPlaystyle.Standard);
            ApplyModeButtonStyle(_btnPlaystylePure, _playstyle == PcsrPlaystyle.PureBody);
        }


        // 切视图不能"状态相同就提前返回"
        //
        // 顺序很重要: 表头 / 卡片标题 / 按钮态这些"无论数据如何都必须变"的部分
        // 先无条件刷掉, 再尝试刷数值。这样即使取数或渲染抛异常, 玩家也能看到视图确实切了。
        // 切换玩法视图: 与最佳/平均正交, 只换数据来源和玩法按钮高亮
        private void SetPlaystyle(PcsrPlaystyle playstyle)
        {
            _playstyle = Playstyles.Clamp(playstyle);
            if (_lblModesHeader == null && _btnPlaystyleStd == null && _btnPlaystylePure == null) return;
            RefreshCaptionTexts();
            RefreshModesHeader();
            try
            {
                RefreshBests();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] PB 玩法视图刷新失败 (" + _playstyle + "): " + ex.Message);
            }
        }

        private void SetShowAverages(bool show)
        {
            _showAverages = show;

            // 三个关键引用同时为空, 说明档案页 UI 已被重建/销毁
            if (_lblModesHeader == null && _btnModeBest == null && _btnModeAvg == null) return;

            RefreshCaptionTexts();
            RefreshModesHeader();
            try
            {
                RefreshBests();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] PB 视图刷新失败 (" + (show ? "avg" : "best") + "): " + ex.Message);
            }
        }

        // 逐行填充全部可采集群系 (固定行, 无滚动/无虚拟起点)
        private void FillPbRows()
        {
            PersonalBestService svc = PersonalBestService.Instance;
            if (svc == null) return;

            PersonalBestSnapshot pb = svc.SnapshotFor(_profileSteamId);
            bool zh = CsrLoc.Current == CsrLanguage.ZhCn;
            int[] biomes = BptCalculator.TrackableBiomes();

            for (int i = 0; i < _pbRows.Count; i++)
            {
                TextMeshProUGUI label = _pbRows[i];
                if (label == null) continue;

                if (i >= biomes.Length)
                {
                    UiKit.SetActive(label, false);
                    label.text = string.Empty;
                    continue;
                }
                UiKit.SetActive(label, true);
                int dataIndex = i;

                int biome = biomes[dataIndex];
                string biomeName = PcsrBiomes.ColoredLabel(biome, zh);

                long sprintMs = pb.SprintMsOf(biome, _playstyle);
                long segmentMs = pb.SegmentMsOf(biome, _playstyle);
                int sprintSamples = pb.SprintSamplesOf(biome, _playstyle);
                int segmentSamples = pb.SegmentSamplesOf(biome, _playstyle);

                // 列布局两视图共用: 群系 | 冲刺值 | 次列 | 赛段值 | 次列
                // 第二/五列在最佳视图显示达成时间, 在平均视图显示样本数
                label.text = biomeName;
                if (_showAverages)
                {
                    label.text += PbColumn(PbColSprint, FormatAverage(pb.AvgSprintMsOf(biome, _playstyle), sprintSamples))
                        + PbColumn(PbColSprintAt, FormatSamples(sprintSamples))
                        + PbColumn(PbColSegment, FormatAverage(pb.AvgSegmentMsOf(biome, _playstyle), segmentSamples))
                        + PbColumn(PbColSegmentAt, FormatSamples(segmentSamples));
                }
                else
                {
                    label.text += PbColumn(PbColSprint, FormatPb(sprintMs))
                        + PbColumn(PbColSprintAt, FormatAtCell(sprintMs, pb.SprintAtMsOf(biome, _playstyle)))
                        + PbColumn(PbColSegment, FormatPb(segmentMs))
                        + PbColumn(PbColSegmentAt, FormatAtCell(segmentMs, pb.SegmentAtMsOf(biome, _playstyle)));
                }
            }
        }


        // ===== 偏好 =====

        private void OnBiomeChanged(int biomeIndex)
        {
            if (!_profileIsSelf) return;
            MatchCoordinator mc = MatchCoordinator.Instance;
            if (mc == null) return;

            mc.Profile.SetFavoriteMap(biomeIndex);
            LadderSyncService svc = LadderSyncService.Instance;
            if (svc != null)
            {
                svc.PushProfile(new ProfilePushRequest
                {
                    FavoriteMap = biomeIndex,
                    DislikedMap = mc.Profile.DislikedMap,
                    FavoriteAscent = mc.Profile.FavoriteAscent,
                    FavoriteFormat = mc.Profile.FavoriteFormat,
                    Nickname = "",
                    KeepNickname = true
                });
            }
            // 最爱可能顶掉了原有的最讨厌, 下拉要跟着同步
            if (_profileDislikedDropdown != null)
            {
                _profileDislikedDropdown.SetValue(mc.Profile.DislikedMap, false);
            }
            RefreshPrefPreview();
        }

        private void OnCountryChanged(int dropdownIndex)
        {
            if (!_profileIsSelf) return;
            MatchCoordinator mc = MatchCoordinator.Instance;
            if (mc == null) return;

            // 下拉索引 0 = 未设置, 其余映射到国家码
            string country = PcsrCountries.FromDropdownIndex(dropdownIndex);
            mc.Profile.Country = country;

            LadderSyncService svc = LadderSyncService.Instance;
            if (svc != null)
            {
                // 只改国籍, 昵称保持云端现值
                svc.PushProfile(new ProfilePushRequest
                {
                    FavoriteMap = mc.Profile.FavoriteMap,
                    DislikedMap = mc.Profile.DislikedMap,
                    FavoriteAscent = mc.Profile.FavoriteAscent,
                    FavoriteFormat = mc.Profile.FavoriteFormat,
                    Country = country,
                    Nickname = "",
                    KeepNickname = true
                });
            }
            if (_profilePrefHint != null) _profilePrefHint.text = CsrLoc.T("profile.country.saved");
        }

        private void OnDislikedChanged(int biomeIndex)
        {
            if (!_profileIsSelf) return;
            MatchCoordinator mc = MatchCoordinator.Instance;
            if (mc == null) return;

            if (!mc.Profile.SetDislikedMap(biomeIndex))
            {
                // 与最爱冲突: 回退到当前值并提示
                if (_profileDislikedDropdown != null)
                {
                    _profileDislikedDropdown.SetValue(mc.Profile.DislikedMap, false);
                }
                if (_profilePrefHint != null)
                {
                    _profilePrefHint.text = CsrLoc.T("profile.disliked.conflict");
                }
                return;
            }

            LadderSyncService svc = LadderSyncService.Instance;
            if (svc != null)
            {
                svc.PushProfile(new ProfilePushRequest
                {
                    FavoriteMap = mc.Profile.FavoriteMap,
                    DislikedMap = biomeIndex,
                    FavoriteAscent = mc.Profile.FavoriteAscent,
                    FavoriteFormat = mc.Profile.FavoriteFormat,
                    Nickname = "",
                    KeepNickname = true
                });
            }
            RefreshPrefPreview();
        }

        private void RefreshPrefPreview()
        {
            MatchCoordinator mc = MatchCoordinator.Instance;
            if (mc == null || _profileFav == null) return;
            CloudProfile preview = new CloudProfile
            {
                FavoriteMap = mc.Profile.FavoriteMap,
                DislikedMap = mc.Profile.DislikedMap,
                FavoriteAscent = mc.Profile.FavoriteAscent,
                FavoriteFormat = mc.Profile.FavoriteFormat
            };
            _profileFav.text = BuildFavoriteLine(preview, true);
            if (_profilePrefHint != null) _profilePrefHint.text = CsrLoc.T("profile.pref.saved");
        }

        // ===== 构建 UI =====

        private void BuildProfileUi()
        {
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) return;

            GameObject rootGo = new GameObject("PcsrProfileRoot", typeof(RectTransform));
            rootGo.transform.SetParent(canvas.transform, false);
            _profileRoot = (RectTransform)rootGo.transform;
            _profileRoot.anchorMin = Vector2.zero;
            _profileRoot.anchorMax = Vector2.one;
            _profileRoot.offsetMin = Vector2.zero;
            _profileRoot.offsetMax = Vector2.zero;

            PeakWindowStyle.CreateBackdrop(_profileRoot, "ProfileBackdrop");

            const float w = 840f;
            const float h = 760f;
            const float titleH = 74f;
            _profileWindow = PeakWindowStyle.CreateWindow(_profileRoot, "PcsrProfile", w, h, titleH,
                CsrLoc.T("profile.window.title"), "");

            TextMeshProUGUI title = _profileWindow.Title;
            if (title != null)
            {
                RectTransform rt = title.transform as RectTransform;
                // 标题只占到 Tab 起始位置之前
                if (rt != null) NativeUiFactory.Place(rt, 30f, 0f, 200f, titleH);
                title.textWrappingMode = TextWrappingModes.NoWrap;
                title.overflowMode = TextOverflowModes.Overflow;
                title.alignment = TextAlignmentOptions.Left;
                LocalizedTextBinder.Bind(title, "profile.window.title");
            }

            // Tab 直接坐在标题栏里: 页面内容从 body 顶部起排
            const float tabW = 150f;
            const float tabY = 17f;
            const float tabH = 40f;
            _tabOverview = PeakWindowStyle.CreatePill(_profileWindow.TitleBar, "TabOverview",
                CsrLoc.T("profile.tab.overview"), 240f, tabY, tabW, tabH, 18f);
            _tabOverview.onClick.AddListener(new UnityAction(() => SetTab(Tab.Overview)));
            _tabBests = PeakWindowStyle.CreatePill(_profileWindow.TitleBar, "TabBests",
                CsrLoc.T("profile.tab.bests"), 400f, tabY, tabW, tabH, 18f);
            _tabBests.onClick.AddListener(new UnityAction(() => SetTab(Tab.Bests)));
            _tabPrefs = PeakWindowStyle.CreatePill(_profileWindow.TitleBar, "TabPrefs",
                CsrLoc.T("profile.tab.prefs"), 560f, tabY, tabW, tabH, 18f);
            _tabPrefs.onClick.AddListener(new UnityAction(() => SetTab(Tab.Prefs)));
            LocalizedTextBinder.BindPill(_tabOverview, "profile.tab.overview");
            LocalizedTextBinder.BindPill(_tabBests, "profile.tab.bests");
            LocalizedTextBinder.BindPill(_tabPrefs, "profile.tab.prefs");
            UiKit.TintOnBar(_tabOverview);
            UiKit.TintOnBar(_tabBests);
            UiKit.TintOnBar(_tabPrefs);

            Button close = PeakWindowStyle.CreatePill(_profileWindow.TitleBar, "ProfCloseX", "X",
                w - 14f - 68f, 18f, 46f, 40f, 24f);
            UiKit.TintOnBar(close);
            close.onClick.AddListener(new UnityAction(CloseProfileCard));

            // 页面按需构建: 首次打开只建当前页 (默认概览), 其余切到或闲时预热再建
            EnsurePageBuilt((int)_tab);
            _profileRoot.gameObject.SetActive(false);
        }

        private void EnsurePageBuilt(int index)
        {
            if (_profileWindow == null || index < 0 || index >= _tabPages.Length) return;
            if (_tabPages[index] != null) return;
            float w = 840f, h = 760f, titleH = 74f;
            float inner = w - 52f;
            RectTransform body = _profileWindow.Body;
            if (index == 0) _tabPages[index] = BuildOverviewPage(body, inner, h, titleH);
            else if (index == 1) _tabPages[index] = BuildBestsPage(body, inner, h, titleH);
            else _tabPages[index] = BuildPrefsPage(body, inner, h, titleH);
        }

        // 供闲时预热: 只建壳或指定页, 不触发网络/音效/状态位
        public void PrewarmShell()
        {
            if (_profileRoot == null) BuildProfileUi();
        }

        public void PrewarmPage(int index)
        {
            if (_profileRoot == null) BuildProfileUi();
            EnsurePageBuilt(index);
        }

        public void PrewarmDropdownRows()
        {
            if (_profileBiomeDropdown != null) _profileBiomeDropdown.PrewarmRows();
            if (_profileDislikedDropdown != null) _profileDislikedDropdown.PrewarmRows();
            if (_profileCountryDropdown != null) _profileCountryDropdown.PrewarmRows();
        }

        public System.Collections.IEnumerator PrewarmRenderPages()
        {
            PrewarmShell();
            if (_profileRoot == null || _profileWindow == null) yield break;
            for (int i = 0; i < _tabPages.Length; i++) EnsurePageBuilt(i);

            CanvasGroup cg = UiPrewarmService.BeginHiddenActivation(_profileRoot.gameObject, out bool addedCg);
            for (int i = 0; i < _tabPages.Length; i++)
            {
                if (_profileRoot != null && !_profileRoot.gameObject.activeSelf) _profileRoot.gameObject.SetActive(true);
                for (int j = 0; j < _tabPages.Length; j++)
                {
                    if (_tabPages[j] != null) _tabPages[j].SetActive(j == i);
                }
                UiPrewarmService.FlushLabelsUnder(_profileRoot);
                yield return null;
            }
            UiPrewarmService.EndHiddenActivation(_profileRoot.gameObject, cg, addedCg);
            for (int j = 0; j < _tabPages.Length; j++)
            {
                if (_tabPages[j] != null) _tabPages[j].SetActive(j == (int)_tab);
            }
        }

        private GameObject BuildOverviewPage(RectTransform body, float inner, float w, float titleH)
        {
            GameObject page = NewPage(body, "PageOverview", titleH);
            RectTransform pt = (RectTransform)page.transform;

            // 标题内容是动态的 (玩家名), 不能挂 binder
            _profileTitle = UiKit.CreateText(pt, "ProfName", "", 34f, PeakWindowStyle.Heading, 26f, 8f, inner, 44f);

            _profileMeta = UiKit.CreateText(pt, "ProfMeta", "", 22f, PeakWindowStyle.TextPrimary, 26f, 58f, inner, 30f);
            PeakWindowStyle.CreateSeparator(pt, "ProfSep1", 26f, 92f, inner);

            _profileBody = UiKit.CreateText(pt, "ProfBody", "", 22f, PeakWindowStyle.TextPrimary, 26f, 104f, inner, 32f);
            PeakWindowStyle.CreateSeparator(pt, "ProfSep2", 26f, 142f, inner);

            _profileModes = UiKit.CreateText(pt, "ProfModes", "", 21f, PeakWindowStyle.TextPrimary, 26f, 154f, inner, 132f, wrap: true);
            PeakWindowStyle.CreateSeparator(pt, "ProfSep3", 26f, 292f, inner);

            // 最常玩难度/模式已独立成第二行, 这里留够两行高度
            _profileFav = UiKit.CreateText(pt, "ProfFav", "", 21f, PeakWindowStyle.TextMuted, 26f, 304f, inner, 56f, wrap: true);
            PeakWindowStyle.CreateSeparator(pt, "ProfSep4", 26f, 364f, inner);

            // 账号状态卡: 状态标签 + 原因/时长 + 漏洞利用证据统计
            RectTransform box = PeakWindowStyle.CreateBox(pt, "ProfAcctBox", CsrLoc.T("profile.acct.title"), 26f, 378f, inner, 248f);
            _profileAcctStatus = UiKit.CreateText(box, "ProfAcctStatus", "", 22f, PeakWindowStyle.TextPrimary, 22f, 38f, inner - 44f, 32f, wrap: true);
            _profileAcctDetail = UiKit.CreateText(box, "ProfAcctDetail", "", 17f, PeakWindowStyle.TextMuted, 22f, 80f, inner - 44f, 152f, wrap: true);
            return page;
        }

        private GameObject BuildBestsPage(RectTransform body, float inner, float w, float titleH)
        {
            GameObject page = NewPage(body, "PageBests", titleH);
            RectTransform pt = (RectTransform)page.transform;

            // 主展示字段: 全山标准 PB — 标签与时间同一行, 超大字号的视觉重心
            RectTransform mainBox = PeakWindowStyle.CreateBox((RectTransform)pt, "AllPeakBox",
                "", 26f, 8f, inner, 114f);
            _lblAllPeakCaption = UiKit.CreateText(mainBox, "AllPeakLabel", CsrLoc.T("profile.pb.allpeak"), 32f,
                PeakWindowStyle.Heading, 24f, 18f, 320f, 60f);
            // 标题随视图在 "全山标准 PB / 平均完赛时间" 之间切换, 不能挂 binder
            // 达成时间靠左, 平均完赛时间靠右, 同一行不抢超大号时间的位置
            _lblAllPeakAt = UiKit.CreateText(mainBox, "AllPeakAt", "", 13f,
                PeakWindowStyle.TextMuted, 24f, 90f, (inner - 48f) * 0.55f, 20f);
            _lblAllPeakAt.alignment = TextAlignmentOptions.Left;
            _lblAllPeakAvg = UiKit.CreateTextRight(mainBox, "AllPeakAvg", "", 14f,
                PeakWindowStyle.TextMuted, 24f, 90f, inner - 48f, 20f);
            _lblAllPeakAvg.alignment = TextAlignmentOptions.Right;
            _lblAllPeakPb = UiKit.CreateTextRight(mainBox, "AllPeakVal", "", 54f,
                PeakWindowStyle.TextPrimary, 24f, 14f, inner - 48f, 72f);
            _lblAllPeakPb.alignment = TextAlignmentOptions.Right;

            // 次行: BPT + 天阶7 + 天阶8 (三卡等分, 吃掉最后一卡的右侧余量)
            float cardW = (inner - 24f) / 3f;
            TextMeshProUGUI asc7Hint;
            TextMeshProUGUI asc8Hint;
            _lblBpt = BuildStatCard(pt, "BptBox", "profile.pb.bpt", 26f, 134f, cardW,
                out _lblBptRoute, out _lblBptCaption);
            _lblAscent7 = BuildStatCard(pt, "Asc7Box", "profile.pb.ascent7", 26f + cardW + 12f, 134f, cardW,
                out asc7Hint, out _lblAscent7Caption);
            _lblAscent8 = BuildStatCard(pt, "Asc8Box", "profile.pb.ascent8", 26f + (cardW + 12f) * 2f, 134f, cardW,
                out asc8Hint, out _lblAscent8Caption);
            // 天阶卡不需要说明行, 直接隐掉, 把位置让给达成时间
            UiKit.SetActive(asc7Hint, false);
            UiKit.SetActive(asc8Hint, false);
            // 天阶卡同样补达成时间 (小字放在数值下方)
            _lblAscent7At = BuildStatCardAt(pt, "Asc7Box", cardW, "Asc7At", PeakWindowStyle.TextMuted);
            _lblAscent8At = BuildStatCardAt(pt, "Asc8Box", cardW, "Asc8At", PeakWindowStyle.TextMuted);

            // BPT 说明行是"最优路线: 海岸 + 森蕈 + 雪山 + 火山 → ..."这种长文本,
            // 单行且限宽必然溢出。这里放开换行并给出两行高度, 卡片也相应加高
            ConfigureBptRouteHint(_lblBptRoute, cardW);
            float tableTop = 134f + StatCardHeight + 8f;

            // 视图切换贴在表头行右缘
            const float modeBtnW = 72f;
            const float modeBtnGap = 6f;
            float modeRight = 26f + inner;
            float modeY = tableTop + 3f;

            // 赛段表表头: 文字由 RefreshModesHeader 按当前视图写入
            _lblPbTableHeader = UiKit.CreateText(pt, "PbTableHeader",
                BuildTableHeader(CsrLoc.T("profile.pb.col_sprint"), CsrLoc.T("profile.pb.col_segment"),
                    CsrLoc.T("profile.pb.col_at"), CsrLoc.T("profile.pb.col_at")),
                17f, PeakWindowStyle.Heading, 26f, tableTop, inner, 30f);
            _lblPbTableHeader.textWrappingMode = TextWrappingModes.NoWrap;
            _lblPbTableHeader.overflowMode = TextOverflowModes.Overflow;
            _lblModesHeader = _lblPbTableHeader;

            // 最佳在左 / 平均在右, 紧贴表头行右侧
            _btnModeBest = PeakWindowStyle.CreatePill((RectTransform)pt, "PbModeBest",
                CsrLoc.T("profile.pb.mode.best"), modeRight - modeBtnW * 2f - modeBtnGap, modeY, modeBtnW, 26f, 14f);
            _btnModeBest.onClick.AddListener(new UnityAction(() => SetShowAverages(false)));
            _btnModeAvg = PeakWindowStyle.CreatePill((RectTransform)pt, "PbModeAvg",
                CsrLoc.T("profile.pb.mode.avg"), modeRight - modeBtnW, modeY, modeBtnW, 26f, 14f);
            _btnModeAvg.onClick.AddListener(new UnityAction(() => SetShowAverages(true)));

            // 玩法互斥单选 (标准 / 纯体术): 独立台账, 放在来源行左侧
            float playW = 76f;
            float playGap = 6f;
            float playX = 26f;
            float playY = 644f;
            _btnPlaystyleStd = PeakWindowStyle.CreatePill((RectTransform)pt, "PbPlayStd",
                CsrLoc.T("profile.pb.mode.standard"), playX, playY, playW, 24f, 13f);
            _btnPlaystyleStd.onClick.AddListener(new UnityAction(() => SetPlaystyle(PcsrPlaystyle.Standard)));
            _btnPlaystylePure = PeakWindowStyle.CreatePill((RectTransform)pt, "PbPlayPure",
                CsrLoc.T("profile.pb.mode.purebody"), playX + playW + playGap, playY, playW + 10f, 24f, 13f);
            _btnPlaystylePure.onClick.AddListener(new UnityAction(() => SetPlaystyle(PcsrPlaystyle.PureBody)));

            // 来源提示固定在表格区右下角落
            _lblPbSource = UiKit.CreateTextRight(pt, "PbSource", CsrLoc.T("profile.pb.source"),
                13f, PeakWindowStyle.TextMuted, 26f + (inner - 240f), 644f, 240f, 20f);
            PeakWindowStyle.CreateSeparator(pt, "PbTableSep", 26f, tableTop + 36f, inner);

            // 赛段 PB 用固定行渲染, 不走虚拟滚动池
            _pbRows.Clear();
            float rowTop = tableTop + 44f;
            for (int i = 0; i < PbMaxRows; i++)
            {
                TextMeshProUGUI row = UiKit.CreateText(pt, "PbRow" + i, "", 17f,
                    PeakWindowStyle.TextPrimary, 26f, rowTop + i * PbRowHeight, inner, PbRowHeight);
                row.textWrappingMode = TextWrappingModes.NoWrap;
                row.overflowMode = TextOverflowModes.Overflow;
                row.margin = Vector4.zero;
                UiKit.SetActive(row, false);
                _pbRows.Add(row);
            }
            return page;
        }

        // 可采集群系最多 11 个, 留一格余量
        private const int PbMaxRows = 11;
        private const float PbRowHeight = 30f;

        // 统计小卡: 返回数值控件, 可选说明行
        private const float StatCardHeight = 116f;

        // 文字统一由 RefreshCaptionTexts 按视图写入。
        private static TextMeshProUGUI BuildStatCard(RectTransform parent, string name, string locKey,
            float x, float y, float w, out TextMeshProUGUI hint, out TextMeshProUGUI caption)
        {
            RectTransform box = PeakWindowStyle.CreateBox(parent, name, CsrLoc.T(locKey), x, y, w, StatCardHeight);
            caption = FindBoxHeading(box);
            TextMeshProUGUI val = UiKit.CreateText(box, name + "Val", "", 26f, PeakWindowStyle.TextPrimary, 20f, 44f, w - 40f, 34f);
            hint = UiKit.CreateText(box, name + "Hint", "", 13f, PeakWindowStyle.TextMuted, 20f, 74f, w - 40f, 34f, wrap: true);
            return val;
        }

        // 统计小卡的标题 (CreateBox 生成的第一个文本子节点)
        private static TextMeshProUGUI FindBoxHeading(Transform box)
        {
            if (box == null || box.childCount == 0) return null;
            return box.GetChild(0).GetComponent<TextMeshProUGUI>();
        }

        // 天阶卡的附加小字行 (达成时间 / 样本数共用)
        private static TextMeshProUGUI BuildStatCardAt(RectTransform parent, string boxName, float cardW,
            string labelName, Color color)
        {
            Transform found = parent.Find(boxName);
            RectTransform box = found as RectTransform;
            if (box == null) return null;
            return UiKit.CreateText(box, labelName, "", 13f, color, 20f, 74f, cardW - 40f, 18f);
        }

        // BPT 路线说明: 允许换行并压到 12px, 两行内可容纳完整路线描述
        private static void ConfigureBptRouteHint(TextMeshProUGUI hint, float cardWidth)
        {
            if (hint == null) return;
            hint.textWrappingMode = TextWrappingModes.Normal;
            hint.overflowMode = TextOverflowModes.Ellipsis;
            hint.fontSize = 12f;
            RectTransform rt = hint.transform as RectTransform;
            if (rt != null) rt.sizeDelta = new Vector2(cardWidth - 40f, 34f);
        }

        private GameObject BuildPrefsPage(RectTransform body, float inner, float w, float titleH)
        {
            GameObject page = NewPage(body, "PagePrefs", titleH);
            RectTransform pt = (RectTransform)page.transform;

            _profileNickLabel = UiKit.CreateText(pt, "ProfNickLabel", CsrLoc.T("profile.nick.label"),
                20f, PeakWindowStyle.Heading, 26f, 8f, inner, 28f);
            LocalizedTextBinder.Bind(_profileNickLabel, "profile.nick.label");
            _profileNickInput = PeakWindowStyle.CreateInputField((RectTransform)pt, "ProfNickInput", "", 26f, 40f, 380f, 42f, 18f);
            UiKit.ConfigurePlainInput(_profileNickInput, 16, false);
            _profileNickSave = PeakWindowStyle.CreatePill((RectTransform)pt, "ProfNickSave", CsrLoc.T("profile.nick.save"),
                418f, 40f, 150f, 42f, 17f);
            _profileNickSave.onClick.AddListener(new UnityAction(OnSaveNicknameClicked));
            LocalizedTextBinder.BindPill(_profileNickSave, "profile.nick.save");

            _profileNickHint = UiKit.CreateText(pt, "ProfNickHint", CsrLoc.T("profile.nick.hint"),
                15f, PeakWindowStyle.TextMuted, 26f, 88f, inner, 36f, wrap: true);
            LocalizedTextBinder.Bind(_profileNickHint, "profile.nick.hint");

            PeakWindowStyle.CreateSeparator(pt, "PrefSep", 26f, 130f, inner);

            // 群系三列并排: 最爱 | 最讨厌 | 国籍, 高度一致不多占纵向空间
            const float prefColW = 240f;
            const float prefColGap = 14f;
            const float prefCol2X = 26f + prefColW + prefColGap;
            const float prefCol3X = prefCol2X + prefColW + prefColGap;

            _profileBiomeLabel = UiKit.CreateText(pt, "ProfBiomeLabel", CsrLoc.T("profile.biome.label"),
                20f, PeakWindowStyle.Heading, 26f, 142f, prefColW, 28f);
            LocalizedTextBinder.Bind(_profileBiomeLabel, "profile.biome.label");
            _profileBiomeDropdown = PcsrDropdown.Create((RectTransform)pt, "ProfBiomeDropdown",
                26f, 174f, prefColW, 42f, PcsrBiomes.ColoredLabels(CsrLoc.Current == CsrLanguage.ZhCn), -1, 17f);
            _profileBiomeDropdown.OnValueChanged = OnBiomeChanged;
            _profileBiomeDropdown.SetValue(-1, false);

            _profileDislikedLabel = UiKit.CreateText(pt, "ProfDislikedLabel", CsrLoc.T("profile.disliked.label"),
                20f, PeakWindowStyle.Heading, prefCol2X, 142f, prefColW, 28f);
            LocalizedTextBinder.Bind(_profileDislikedLabel, "profile.disliked.label");
            _profileDislikedDropdown = PcsrDropdown.Create((RectTransform)pt, "ProfDislikedDropdown",
                prefCol2X, 174f, prefColW, 42f, PcsrBiomes.ColoredLabels(CsrLoc.Current == CsrLanguage.ZhCn), -1, 17f);
            _profileDislikedDropdown.OnValueChanged = OnDislikedChanged;
            _profileDislikedDropdown.SetValue(-1, false);

            // 国籍: 索引 0 固定为"未设置", 与 PcsrCountries.ToDropdownIndex 对应
            _profileCountryLabel = UiKit.CreateText(pt, "ProfCountryLabel", CsrLoc.T("profile.country.label"),
                20f, PeakWindowStyle.Heading, prefCol3X, 142f, prefColW, 28f);
            LocalizedTextBinder.Bind(_profileCountryLabel, "profile.country.label");
            _profileCountryDropdown = PcsrDropdown.Create((RectTransform)pt, "ProfCountryDropdown",
                prefCol3X, 174f, prefColW, 42f,
                PcsrCountries.Labels(CsrLoc.Current == CsrLanguage.ZhCn, CsrLoc.T("profile.country.unset")), 0, 17f);
            _profileCountryDropdown.OnValueChanged = OnCountryChanged;
            _profileCountryDropdown.SetValue(0, false);

            _profilePrefHint = UiKit.CreateText(pt, "ProfPrefHint", "", 15f, PeakWindowStyle.TextMuted,
                26f, 232f, inner, 40f, wrap: true);
            return page;
        }

        private static GameObject NewPage(RectTransform body, string name, float titleH)
        {
            GameObject page = new GameObject(name, typeof(RectTransform));
            page.transform.SetParent(body, false);
            RectTransform rt = (RectTransform)page.transform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            return page;
        }

        private void SetTab(Tab tab)
        {
            _tab = tab;
            EnsurePageBuilt((int)tab);
            for (int i = 0; i < _tabPages.Length; i++)
            {
                if (_tabPages[i] != null) _tabPages[i].SetActive(i == (int)tab);
            }
            ApplyTabStyle(_tabOverview, tab == Tab.Overview);
            ApplyTabStyle(_tabBests, tab == Tab.Bests);
            ApplyTabStyle(_tabPrefs, tab == Tab.Prefs);

            // 切到"最佳时间"页时才刷新一次, 避免每帧计算 BPT
            if (tab == Tab.Bests) RefreshBests();
        }

        // Tab 选中态对比度调优:
        // 标题栏本身是饱和蓝, 选中态再用默认 Pill 蓝几乎看不出差别,
        // 因此选中态换紫色强调底 + 白字加粗, 未选中态压成半透明白, 靠明度差拉开层次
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

        private void OpenMyProfile()
        {
            string mySteamId = "";
            try { mySteamId = SteamIdentity.GetSteamId64(); } catch { }
            if (string.IsNullOrEmpty(mySteamId))
            {
                PeakCsrPrompt.Info(CsrLoc.T("profile.window.title"), CsrLoc.T("profile.no_steam"));
                return;
            }

            LadderSyncService svc = LadderSyncService.Instance;
            if (svc == null)
            {
                PeakCsrPrompt.Info(CsrLoc.T("profile.window.title"), CsrLoc.T("profile.steam_only"));
                return;
            }

            if (_profileRoot == null) BuildProfileUi();
            if (_profileRoot == null) return;

            _profileRoot.gameObject.SetActive(true);
            _profileRoot.SetAsLastSibling();
            _profileOpen = true;
            _profileIsSelf = true;
            _profileSteamId = mySteamId;
            _showAverages = false;
            _playstyle = PcsrPlaystyle.Standard;
            NativeUiFactory.EnsureCanvasAlive();
            NativeUiFactory.EnsureTopMost();
            SetTab(Tab.Overview);

            CloudProfile cached = svc.CachedProfile(mySteamId);
            if (cached != null)
            {
                RenderProfile(mySteamId, cached);
                ShowSelfEditors(true);
            }
            else
            {
                ShowSelfEditors(false);
                RenderSelfLoading();
            }
            RefreshBests();

            svc.RequestMyProfile(p =>
            {
                if (p != null && _profileOpen && _profileSteamId == p.SteamId)
                {
                    RenderProfile(p.SteamId, p);
                    ShowSelfEditors(true);
                }
            });
            // 先推本地新刷出的, 再从云端把已有的拉回来合并
            svc.SyncPendingPbs();
            svc.PullPbs(mySteamId);
        }

        private void ShowSelfEditors(bool enabled)
        {
            // 偏好 Tab 只对自己的档案可见
            if (_tabPrefs != null) _tabPrefs.gameObject.SetActive(enabled);
            if (!enabled && _tab == Tab.Prefs) SetTab(Tab.Overview);
            UiKit.SetActive(_profileNickLabel, enabled);
            UiKit.SetActive(_profileNickInput, enabled);
            UiKit.SetActive(_profileNickSave, enabled);
            UiKit.SetActive(_profileNickHint, enabled);
            UiKit.SetActive(_profileBiomeLabel, enabled);
            UiKit.SetActive(_profileBiomeDropdown, enabled);
            UiKit.SetActive(_profileDislikedLabel, enabled);
            UiKit.SetActive(_profileDislikedDropdown, enabled);
            UiKit.SetActive(_profileCountryLabel, enabled);
            UiKit.SetActive(_profileCountryDropdown, enabled);
            if (enabled && _profileNickSave != null) _profileNickSave.interactable = !_profileNickBusy;
        }

        private void RenderSelfLoading()
        {
            if (_profileTitle != null) _profileTitle.text = CsrLoc.T("profile.window.title");
            if (_profileMeta != null) _profileMeta.text = CsrLoc.T("cloud.loading");
            if (_profileBody != null) _profileBody.text = "";
            if (_profileModes != null) _profileModes.text = "";
            if (_profileFav != null) _profileFav.text = "";
            if (_profileAcctStatus != null) _profileAcctStatus.text = CsrLoc.T("cloud.loading");
            if (_profileAcctDetail != null) _profileAcctDetail.text = "";
            if (_profileNickInput != null && !_profileNickInput.isFocused) _profileNickInput.text = "";
        }

        private void OnSaveNicknameClicked()
        {
            if (!_profileIsSelf || _profileNickBusy) return;

            string mySteamId = "";
            try { mySteamId = SteamIdentity.GetSteamId64(); } catch { }
            if (string.IsNullOrEmpty(mySteamId))
            {
                PeakCsrPrompt.Info(CsrLoc.T("profile.window.title"), CsrLoc.T("profile.no_steam"));
                return;
            }
            LadderSyncService svc = LadderSyncService.Instance;
            if (svc == null || !svc.IsCloudConfigured())
            {
                PeakCsrPrompt.Info(CsrLoc.T("profile.window.title"), CsrLoc.T("profile.nick.offline"));
                return;
            }

            string raw = _profileNickInput != null ? _profileNickInput.text : "";
            string nick = NicknamePolicy.Sanitize(raw);
            if (!string.IsNullOrEmpty(raw) && string.IsNullOrEmpty(nick))
            {
                PeakCsrPrompt.Info(CsrLoc.T("profile.nick.label"), CsrLoc.T("profile.nick.failed", "invalid"));
                return;
            }

            _profileNickBusy = true;
            if (_profileNickSave != null) _profileNickSave.interactable = false;

            MatchCoordinator mc = MatchCoordinator.Instance;
            int favMap = mc != null ? mc.Profile.FavoriteMap : -1;
            int dislikeMap = mc != null ? mc.Profile.DislikedMap : -1;
            int favAsc = mc != null ? mc.Profile.FavoriteAscent : -999;
            int favFmt = mc != null ? mc.Profile.FavoriteFormat : -1;
            string country = mc != null ? mc.Profile.Country : PcsrCountries.Unset;
            svc.PushProfile(new ProfilePushRequest
            {
                FavoriteMap = favMap,
                DislikedMap = dislikeMap,
                FavoriteAscent = favAsc,
                FavoriteFormat = favFmt,
                Country = country,
                Nickname = nick,
                KeepNickname = false,
                OnDone = (ok, err) =>
                {
                    _profileNickBusy = false;
                    if (_profileNickSave != null) _profileNickSave.interactable = true;
                    if (ok)
                    {
                        PeakCsrPrompt.Info(CsrLoc.T("profile.nick.label"), CsrLoc.T("profile.nick.saved"));
                        PcsrMenuWindow host = PcsrMenuWindow.Instance;
                        if (host != null) host.RefreshAll();
                        return;
                    }
                    PeakCsrPrompt.Info(CsrLoc.T("profile.nick.label"),
                        CsrLoc.T("profile.nick.failed", DescribeProfileError(err)));
                }
            });
        }

        // ===== 展示格式化 (委托 ProfileCardFormatting) =====
        private const float PbColSprint = ProfileCardFormatting.PbColSprint;
        private const float PbColSprintAt = ProfileCardFormatting.PbColSprintAt;
        private const float PbColSegment = ProfileCardFormatting.PbColSegment;
        private const float PbColSegmentAt = ProfileCardFormatting.PbColSegmentAt;

        private static string FormatPb(long ms) { return ProfileCardFormatting.FormatPb(ms); }
        private static string FormatAverage(long avgMs, int samples) { return ProfileCardFormatting.FormatAverage(avgMs, samples); }
        private static string FormatSamples(int samples, bool withSuffix = false) { return ProfileCardFormatting.FormatSamples(samples, withSuffix); }
        private static string FormatRuns(int samples) { return ProfileCardFormatting.FormatRuns(samples); }
        private static string FormatAtCell(long pbMs, long atMs) { return ProfileCardFormatting.FormatAtCell(pbMs, atMs); }
        private static string FormatAchievedAt(long pbMs, long atMs) { return ProfileCardFormatting.FormatAchievedAt(pbMs, atMs); }
        private static string PbColumn(float x, string text) { return ProfileCardFormatting.PbColumn(x, text); }
        private string BuildTableHeader(string sprintCol, string segmentCol, string sprintAtCol, string segmentAtCol)
        {
            return ProfileCardFormatting.BuildTableHeader(sprintCol, segmentCol, sprintAtCol, segmentAtCol);
        }
        private static void SetPillText(Button pill, string text) { ProfileCardFormatting.SetPillText(pill, text); }
        private static void ApplyModeButtonStyle(Button pill, bool selected) { ProfileCardFormatting.ApplyModeButtonStyle(pill, selected); }
        private static Color HexColor(string hex) { return ProfileCardFormatting.HexColor(hex); }
        private static string BuildFavoriteLine(CloudProfile p, bool isSelf) { return ProfileCardFormatting.BuildFavoriteLine(p, isSelf); }

        private static string DescribeProfileError(string err)
        {
            if (string.IsNullOrEmpty(err)) return "unknown";
            if (err.StartsWith("Nickname cooldown:", StringComparison.Ordinal))
            {
                string h = err.Substring("Nickname cooldown:".Length);
                int hours = 0;
                int.TryParse(h, out hours);
                if (hours >= 48)
                {
                    int days = Mathf.CeilToInt(hours / 24f);
                    return CsrLoc.Current == CsrLanguage.ZhCn
                        ? ("昵称 " + days + " 天后再改")
                        : ("cooldown, retry in " + days + " days");
                }
                return CsrLoc.Current == CsrLanguage.ZhCn
                    ? ("昵称 " + h + " 小时后再改")
                    : ("cooldown, retry in " + h + "h");
            }
            if (err == "Nickname already taken")
            {
                return CsrLoc.Current == CsrLanguage.ZhCn ? "该昵称已被占用" : "nickname already taken";
            }
            return err;
        }

        public void CloseProfileCard()
        {
            if (_profileBiomeDropdown != null) _profileBiomeDropdown.Close();
            if (_profileDislikedDropdown != null) _profileDislikedDropdown.Close();
            if (_profileCountryDropdown != null) _profileCountryDropdown.Close();
            bool wasOpen = _profileOpen;
            if (_profileRoot != null) _profileRoot.gameObject.SetActive(false);
            // 别人的 PB 只是展示用, 关窗就释放, 避免内存长期累积
            PersonalBestService pb = PersonalBestService.Instance;
            if (pb != null && !_profileIsSelf) pb.ForgetRemote(_profileSteamId);
            _profileOpen = false;
            _profileSteamId = "";
            PcsrSfxUi.Closed(wasOpen);
        }
    }
}
