using System.Collections.Generic;
using PeakCSR.Practice;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace PeakCSR
{
    // 右上分区: 当前状态、房间/对手信息、进度对比、投票/投降按钮 (原 BuildMatchBox + 刷新收口)
    public sealed class MatchStatusPanel
    {
        private const float BoxPad = MenuLayout.BoxPad;

        private readonly PcsrMenuWindow _host;
        public readonly RectTransform Box;

        private TextMeshProUGUI _lblStatus;
        private TextMeshProUGUI _lblEnv;
        private TextMeshProUGUI _lblRoom;
        private TextMeshProUGUI _lblOpponent;
        private TextMeshProUGUI _lblProgress;
        private TextMeshProUGUI _lblVitals;
        private Button _btnAction;
        private Button _btnReroll;
        private Button _btnRerollAccept;
        private Button _btnRerollDecline;
        private Button _btnForfeit;

        public MatchStatusPanel(PcsrMenuWindow host, RectTransform body, float x, float y, float w, float h)
        {
            _host = host;
            float inner = w - BoxPad * 2f;
            Box = PeakWindowStyle.CreateBox(body, "BoxMatch", CsrLoc.T("win.box.match"), x, y, w, h);
            LocalizedTextBinder.BindBoxHeading(Box, "win.box.match");

            _lblStatus = UiKit.CreateText(Box, "LblStatus", "", 19f, PeakWindowStyle.TextPrimary, BoxPad, 54f, inner, 52f, wrap: true);
            _lblEnv = UiKit.CreateText(Box, "LblEnv", "", 15f, PeakWindowStyle.TextMuted, BoxPad, 108f, inner, 22f);
            _lblRoom = UiKit.CreateText(Box, "LblRoom", "", 17f, PeakWindowStyle.TextMuted, BoxPad, 132f, inner, 24f);
            _lblOpponent = UiKit.CreateText(Box, "LblOpponent", "", 17f, PeakWindowStyle.TextMuted, BoxPad, 158f, inner, 24f);
            _lblProgress = UiKit.CreateText(Box, "LblProgress", "", 17f, PeakWindowStyle.TextPrimary, BoxPad, 184f, inner, 24f);
            _lblVitals = UiKit.CreateText(Box, "LblVitals", "", 17f, PeakWindowStyle.TextMuted, BoxPad, 210f, inner, 24f);

            _btnAction = PeakWindowStyle.CreatePill(Box, "BtnAction", CsrLoc.T("hud.btn.queue"), BoxPad, 240f, 300f, 42f, 18f);
            _btnAction.onClick.AddListener(new UnityAction(OnActionClicked));

            // 换图行三段贴排, 投降放最右且给足宽度
            const float rowY = 296f;
            const float rowH = 40f;
            const float rerollW = 232f;
            const float rerollGap = 12f;
            const float declineW = 150f;
            const float forfeitW = 176f;

            _btnReroll = PeakWindowStyle.CreatePill(Box, "BtnReroll", CsrLoc.T("hud.btn.reroll"), BoxPad, rowY, rerollW, rowH, 17f);
            _btnReroll.onClick.AddListener(new UnityAction(OnRerollClicked));
            _btnRerollAccept = PeakWindowStyle.CreatePill(Box, "BtnRerollAccept", CsrLoc.T("hud.btn.reroll_accept"), BoxPad, rowY, rerollW, rowH, 17f);
            _btnRerollAccept.onClick.AddListener(new UnityAction(OnRerollAcceptClicked));
            _btnRerollDecline = PeakWindowStyle.CreatePill(Box, "BtnRerollDecline", CsrLoc.T("hud.btn.reroll_decline"),
                BoxPad + rerollW + rerollGap, rowY, declineW, rowH, 17f);
            _btnRerollDecline.onClick.AddListener(new UnityAction(OnRerollDeclineClicked));
            _btnForfeit = PeakWindowStyle.CreatePill(Box, "BtnForfeit", CsrLoc.T("hud.btn.forfeit"),
                BoxPad + rerollW + rerollGap + declineW + rerollGap, rowY, forfeitW, rowH, 16f);
            _btnForfeit.onClick.AddListener(new UnityAction(OnForfeitClicked));
            // 投降文案较长, 强制单行
            TMP_Text forfeitLabel = _btnForfeit.GetComponentInChildren<TMP_Text>(true);
            if (forfeitLabel != null)
            {
                forfeitLabel.textWrappingMode = TextWrappingModes.NoWrap;
                forfeitLabel.overflowMode = TextOverflowModes.Ellipsis;
            }
            // 换图/投降按钮文字由 RefreshActionButtons 按状态动态改写, 这里只绑初始 key,
            // 语言切换时先恢复默认文案, 随后 0.2s 内动态刷新会按当前状态重写
            LocalizedTextBinder.BindPill(_btnReroll, "hud.btn.reroll");
            LocalizedTextBinder.BindPill(_btnRerollAccept, "hud.btn.reroll_accept");
            LocalizedTextBinder.BindPill(_btnRerollDecline, "hud.btn.reroll_decline");
            LocalizedTextBinder.BindPill(_btnForfeit, "hud.btn.forfeit");
        }

        private static MatchCoordinator Mc { get { return MatchCoordinator.Instance; } }

        private void OnActionClicked()
        {
            if (Mc == null) return;
            if (!ClickGuard.Allow("match.action", 1.5f)) return;
            switch (Mc.State)
            {
                case CsMatchState.SearchingLobby:
                case CsMatchState.WaitingOpponent:
                    Mc.LeaveMatch();
                    break;
                case CsMatchState.Finished:
                    Mc.LeaveMatch();
                    Mc.Queue1v1();
                    break;
                default:
                    Mc.Queue1v1();
                    break;
            }
            _host.RefreshAll();
        }

        private void OnRerollClicked()
        {
            if (Mc == null) return;
            if (!ClickGuard.Allow("match.reroll", 1f)) return;
            Mc.InitiateRerollVote();
            _host.RefreshAll();
        }

        private void OnRerollAcceptClicked()
        {
            if (Mc == null) return;
            if (!ClickGuard.Allow("match.reroll.answer", 1f)) return;
            Mc.RespondRerollVote(true);
            _host.RefreshAll();
        }

        private void OnRerollDeclineClicked()
        {
            if (Mc == null) return;
            if (!ClickGuard.Allow("match.reroll.answer", 1f)) return;
            Mc.RespondRerollVote(false);
            _host.RefreshAll();
        }

        // 投降确认的一次性闸门
        private bool _forfeitSubmitted;

        private void OnForfeitClicked()
        {
            if (Mc == null) return;
            if (_forfeitSubmitted) return;
            if (!ClickGuard.Allow("match.forfeit", 1f)) return;
            PeakCsrPrompt.Confirm(CsrLoc.T("win.prompt.forfeit"), () =>
            {
                if (Mc == null || _forfeitSubmitted) return;
                _forfeitSubmitted = true;
                Mc.ForfeitMatch();
                _host.RefreshAll();
            });
        }

        // 离开对局阶段时复位投降闸门, 否则下一局就再也投不了降
        private void ResetForfeitGateIfNeeded(CsMatchState state)
        {
            if (!_forfeitSubmitted) return;
            if (state == CsMatchState.Idle
                || state == CsMatchState.SearchingLobby
                || state == CsMatchState.WaitingOpponent)
            {
                _forfeitSubmitted = false;
                ClickGuard.Reset("match.forfeit");
            }
        }

        public void RefreshStatus(MatchCoordinator mc)
        {
            if (_lblStatus != null)
            {
                // 练习期间的状态由游戏内 PracticeHud 承担, 面板只反映排位状态机
                _lblStatus.text = mc != null
                    ? CsrLoc.T("hud.status", mc.StatusMessage)
                    : CsrLoc.T("status.not_ready");
            }
            if (_lblEnv != null && mc != null)
            {
                IRankedPeakGateway gw = mc.Gateway;
                _lblEnv.text = CsrLoc.T("win.lbl.env", gw.GameVersion, gw.MapSetHash);
            }
        }

        public void RefreshMatchInfo(MatchCoordinator mc)
        {
            UiKit.Safe(delegate
            {
                if (_lblRoom == null || mc == null) return;
                PlayerProfileBridge profile = mc.Profile;
                int elo = profile.CurrentElo;
                MatchSession s = mc.CurrentSession;
                if (s == null || string.IsNullOrEmpty(s.InviteCode))
                {
                    _lblRoom.text = CsrLoc.T("win.room.none",
                        TierCatalog.GetTierHexColorOnLight(elo),
                        TierCatalog.GetTierName(elo),
                        elo,
                        profile.WinRatePercent);
                }
                else
                {
                    // 结算前一律遮蔽地图序号/群系/种子: 开到一半也能按 F10 看面板, 不能给信息优势
                    bool revealed = MapRevealGate.IsRevealed();
                    if (revealed)
                    {
                        _lblRoom.text = CsrLoc.T("win.room.info", s.InviteCode,
                            s.LevelIndex.ToString(),
                            UiKit.SafeBiomeLabel(s.LevelIndex),
                            MatchNaming.GetAscentShortName(s.Ascent),
                            s.Seed.ToString());
                    }
                    else
                    {
                        // 遮蔽期直接不显示地图与种子两项
                        _lblRoom.text = CsrLoc.T("win.room.blind", s.InviteCode,
                            MatchNaming.GetAscentShortName(s.Ascent));
                    }
                }
            });

            UiKit.Safe(delegate
            {
                if (_lblOpponent == null || mc == null) return;
                MatchSession s = mc.CurrentSession;
                string oppName = s != null ? s.OpponentName : "";
                int oppElo = s != null ? s.OpponentElo : 1000;
                bool verified = s != null && s.OpponentVerified;
                if (string.IsNullOrEmpty(oppName)) oppName = CsrLoc.T("win.opponent.placeholder");
                string verify = verified ? CsrLoc.T("hud.verified.ok") : CsrLoc.T("hud.verified.wait");
                string oppTier = TierCatalog.GetTierName(oppElo);
                // 统一走 PcsrDisplayName: PCSR 昵称优先, 回退握手包里的 Steam 名
                string oppSteamId = s != null ? s.OpponentSteamId : "";
                if (!string.IsNullOrEmpty(oppSteamId))
                {
                    oppName = PcsrDisplayName.Resolve(oppSteamId, oppName);
                    if (string.IsNullOrEmpty(oppName)) oppName = CsrLoc.T("win.opponent.placeholder");
                }
                _lblOpponent.text = CsrLoc.T("hud.opponent", oppName, oppElo, verify, oppTier);
            });

            UiKit.Safe(delegate
            {
                if (_lblProgress == null || mc == null) return;
                MatchSession s = mc.CurrentSession;
                float mine = (s != null ? s.SelfProgress : 0f) * 100f;
                float theirs = (s != null ? s.OpponentProgress : 0f) * 100f;
                float diff = mine - theirs;
                string color = diff >= 0f ? PcsrColors.Positive : PcsrColors.Danger;
                string sign = diff >= 0f ? "+" : "";
                _lblProgress.text = CsrLoc.T("hud.progress",
                    mine.ToString("F1"), theirs.ToString("F1"), color, sign, diff.ToString("F1"),
                    mc.Profile.WinRatePercent);
            });

            UiKit.Safe(delegate
            {
                if (_lblVitals == null || mc == null) return;
                MatchSession s = mc.CurrentSession;
                if (s == null)
                {
                    _lblVitals.text = "";
                    return;
                }
                // 作废局的提示优先于生命体征 (结算后该行不再显示对手状态)
                if (s.State == CsMatchState.Finished && s.MatchVoided)
                {
                    _lblVitals.text = CsrLoc.T("hud.void.notice");
                    return;
                }
                if (s.State != CsMatchState.Running)
                {
                    _lblVitals.text = "";
                    return;
                }
                _lblVitals.text = CsrLoc.T("hud.vitals",
                    Mathf.RoundToInt(s.OpponentHealth * 100f),
                    Mathf.RoundToInt(s.OpponentStamina * 100f),
                    s.OpponentDown ? CsrLoc.T("hud.state.down") : CsrLoc.T("hud.state.climbing"));
            });
        }

        public void RefreshActionButtons(MatchCoordinator mc)
        {
            // 练习态: 排位动作按钮全部隐藏, 练习开关在左侧赛制框里
            //
            // 注意这里的条件是"真的在练习", 而不是只看 IsActive
            PracticeCoordinator pc = PracticeCoordinator.Instance;
            bool practicing = pc != null
                && pc.IsActive
                && pc.Phase != PracticePhase.Inactive
                && pc.Phase != PracticePhase.Switching;
            if (practicing)
            {
                UiKit.SetActive(_btnAction, false);
                UiKit.SetActive(_btnReroll, false);
                UiKit.SetActive(_btnRerollAccept, false);
                UiKit.SetActive(_btnRerollDecline, false);
                UiKit.SetActive(_btnForfeit, false);
                return;
            }

            // 练习结束/交棒失败后必须把动作按钮重新打开:
            // 上面那条分支只关不开, 少了这一句按钮会永久消失直到重建整棵 UI 树
            UiKit.SetActive(_btnAction, true);

            string actionText;
            bool actionInteractable = true;
            CsMatchState state = mc != null ? mc.State : CsMatchState.Idle;
            ResetForfeitGateIfNeeded(state);
            bool matchVoided = mc != null && mc.CurrentSession != null && mc.CurrentSession.MatchVoided;
            switch (state)
            {
                case CsMatchState.Idle:
                    actionText = CsrLoc.T("hud.btn.queue");
                    break;
                case CsMatchState.SearchingLobby:
                case CsMatchState.WaitingOpponent:
                    actionText = CsrLoc.T("hud.btn.cancel_queue");
                    break;
                case CsMatchState.Finished:
                    // 作废局换个说法, 避免"继续匹配下一局"让人误以为这局算过了
                    actionText = CsrLoc.T(matchVoided ? "hud.btn.void_requeue" : "hud.btn.queue_next");
                    break;
                default:
                    actionText = CsrLoc.T("hud.btn.reroll");
                    actionInteractable = false;
                    break;
            }
            if (_btnAction != null)
            {
                PeakWindowStyle.SetPillText(_btnAction, actionText);
                _btnAction.interactable = actionInteractable;
            }

            bool inMatch = state == CsMatchState.LoadingLevel
                || state == CsMatchState.Countdown
                || state == CsMatchState.Running;
            // 赛前等待期也保留换图区, 让玩家知道这功能存在, 只是暂时不可用
            bool showRerollZone = inMatch || state == CsMatchState.WaitingOpponent;

            bool myVoting = mc != null && mc.CurrentSession != null && mc.CurrentSession.MyRerollVoteActive;
            bool oppVoting = mc != null && mc.CurrentSession != null && mc.CurrentSession.OppRerollVoteActive;
            int rerollRemain = mc != null ? Mathf.CeilToInt(mc.RerollVoteRemainingSeconds) : 0;
            // 发起门槛: 双方进图 + 开赛满 15 秒; 应答不受限 (对方能发起就说明它已解锁)
            bool rerollUnlocked = mc != null && mc.CanInitiateReroll;
            int rerollUnlockRemain = mc != null ? mc.RerollUnlockRemainingSeconds : 0;

            // 收到对手换图请求时, 拆成 同意 / 拒绝 双按钮
            bool voting = showRerollZone && oppVoting;
            UiKit.SetActive(_btnReroll, showRerollZone && !voting);
            UiKit.SetActive(_btnRerollAccept, voting);
            UiKit.SetActive(_btnRerollDecline, voting);
            UiKit.SetActive(_btnForfeit, inMatch);

            if (voting)
            {
                if (_btnRerollAccept != null) PeakWindowStyle.SetPillText(_btnRerollAccept, CsrLoc.T("hud.btn.reroll_accept"));
                if (_btnRerollDecline != null) PeakWindowStyle.SetPillText(_btnRerollDecline, CsrLoc.T("hud.btn.reroll_decline"));
            }
            else if (_btnReroll != null)
            {
                if (myVoting)
                {
                    PeakWindowStyle.SetPillText(_btnReroll, CsrLoc.T("hud.btn.reroll_waiting", rerollRemain));
                    _btnReroll.interactable = false;
                }
                else if (!rerollUnlocked)
                {
                    // 未解锁时明确告诉玩家还差多久, 而不是给个点不动的按钮
                    PeakWindowStyle.SetPillText(_btnReroll, rerollUnlockRemain > 0
                        ? CsrLoc.T("hud.btn.reroll_unlock", rerollUnlockRemain)
                        : CsrLoc.T("hud.btn.reroll_locked"));
                    _btnReroll.interactable = false;
                }
                else
                {
                    PeakWindowStyle.SetPillText(_btnReroll, CsrLoc.T("hud.btn.reroll"));
                    _btnReroll.interactable = true;
                }
            }
        }
    }
}
