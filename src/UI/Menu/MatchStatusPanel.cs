using System;
using System.Collections.Generic;
using PeakCSR.Practice;
using RankedPeak.Services;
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
        private Button _btnSpectate;
        private Button _btnReroll;
        private Button _btnRerollAccept;
        private Button _btnRerollDecline;
        private Button _btnDraw;
        private Button _btnDrawAccept;
        private Button _btnDrawDecline;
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

            // 观战其他对局: 紧挨开始匹配, 一步打开 RANKED 实时竞速窗口的加入/观战页
            _btnSpectate = PeakWindowStyle.CreatePill(Box, "BtnSpectateLive", CsrLoc.T("hud.btn.spectate_live"),
                BoxPad + 300f + 8f, 240f, Mathf.Max(120f, inner - 300f - 8f), 42f, 17f);
            _btnSpectate.onClick.AddListener(new UnityAction(OnSpectateClicked));
            LocalizedTextBinder.BindPill(_btnSpectate, "hud.btn.spectate_live");

            // 换图行三段贴排, 投降放最右且给足宽度; 平局单独占下面一行
            const float rowY = 288f;
            const float rowH = 32f;
            const float row2Y = 324f;
            const float row2H = 30f;
            const float rerollW = 220f;
            const float rerollGap = 8f;
            const float declineW = 130f;
            const float forfeitW = 186f;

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
            _btnDraw = PeakWindowStyle.CreatePill(Box, "BtnDraw", CsrLoc.T("hud.btn.draw"), BoxPad, row2Y, rerollW, row2H, 15f);
            _btnDraw.onClick.AddListener(new UnityAction(OnDrawClicked));
            _btnDrawAccept = PeakWindowStyle.CreatePill(Box, "BtnDrawAccept", CsrLoc.T("hud.btn.draw_accept"), BoxPad, row2Y, rerollW, row2H, 15f);
            _btnDrawAccept.onClick.AddListener(new UnityAction(OnDrawAcceptClicked));
            _btnDrawDecline = PeakWindowStyle.CreatePill(Box, "BtnDrawDecline", CsrLoc.T("hud.btn.draw_decline"),
                BoxPad + rerollW + rerollGap, row2Y, declineW, row2H, 15f);
            _btnDrawDecline.onClick.AddListener(new UnityAction(OnDrawDeclineClicked));
            // 投降文案较长, 强制单行
            TMP_Text forfeitLabel = _btnForfeit.GetComponentInChildren<TMP_Text>(true);
            if (forfeitLabel != null)
            {
                forfeitLabel.textWrappingMode = TextWrappingModes.NoWrap;
                forfeitLabel.overflowMode = TextOverflowModes.Ellipsis;
            }
            // 投票/投降按钮文字由 RefreshActionButtons 按状态动态改写, 这里只绑初始 key,
            // 语言切换时先恢复默认文案, 随后 0.2s 内动态刷新会按当前状态重写
            LocalizedTextBinder.BindPill(_btnReroll, "hud.btn.reroll");
            LocalizedTextBinder.BindPill(_btnRerollAccept, "hud.btn.reroll_accept");
            LocalizedTextBinder.BindPill(_btnRerollDecline, "hud.btn.reroll_decline");
            LocalizedTextBinder.BindPill(_btnDraw, "hud.btn.draw");
            LocalizedTextBinder.BindPill(_btnDrawAccept, "hud.btn.draw_accept");
            LocalizedTextBinder.BindPill(_btnDrawDecline, "hud.btn.draw_decline");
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

        private void OnSpectateClicked()
        {
            if (!ClickGuard.Allow("match.spectate_live", 1f)) return;
            // 先收起排位中心: 否则 Esc 会同时关掉排位中心和原版竞速窗口
            if (_host != null) _host.Close();
            LiveRaceSpectateLauncher.Open();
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

        private void OnDrawClicked()
        {
            if (Mc == null) return;
            if (!ClickGuard.Allow("match.draw", 1f)) return;
            Mc.InitiateDrawVote();
            _host.RefreshAll();
        }

        private void OnDrawAcceptClicked()
        {
            if (Mc == null) return;
            if (!ClickGuard.Allow("match.draw.answer", 1f)) return;
            Mc.RespondDrawVote(true);
            _host.RefreshAll();
        }

        private void OnDrawDeclineClicked()
        {
            if (Mc == null) return;
            if (!ClickGuard.Allow("match.draw.answer", 1f)) return;
            Mc.RespondDrawVote(false);
            _host.RefreshAll();
        }

        // 投降确认的一次性闸门
        private bool _forfeitSubmitted;

        private void OnForfeitClicked()
        {
            if (Mc == null) return;
            if (_forfeitSubmitted) return;
            if (!ClickGuard.Allow("match.forfeit", 1f)) return;
            if (!Mc.CanForfeitNow)
            {
                Mc.NotifyForfeitLocked();
                _host.RefreshAll();
                return;
            }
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
                // 状态文案里的对手 Steam 名统一替换为 PCSR 昵称 (防止握手包或缓存晚到导致 "vs <Steam名>")
                string msg = mc != null ? mc.StatusMessage : "";
                MatchSession cur = mc != null ? mc.CurrentSession : null;
                if (cur != null && !string.IsNullOrEmpty(cur.OpponentSteamId) && !string.IsNullOrEmpty(msg))
                {
                    string preferred = PcsrDisplayName.Resolve(cur.OpponentSteamId, cur.OpponentName);
                    if (!string.IsNullOrEmpty(preferred) && !string.Equals(preferred, cur.OpponentName, StringComparison.Ordinal))
                    {
                        if (!string.IsNullOrEmpty(cur.OpponentName)) msg = MapRevealMask.ReplaceToken(msg, cur.OpponentName, preferred);
                        cur.OpponentName = preferred;
                    }
                    // 昵称已知时额外把房里 Participant.PlayerName (Steam 名) 一并替换
                    RaceInfo race = RankedPeak.Services.RaceService.Instance != null
                        ? RankedPeak.Services.RaceService.Instance.CurrentRace : null;
                    if (race != null && race.Participants != null)
                    {
                        for (int i = 0; i < race.Participants.Count; i++)
                        {
                            RaceParticipant p = race.Participants[i];
                            if (p == null || p.SteamId != cur.OpponentSteamId) continue;
                            if (!string.IsNullOrEmpty(p.PlayerName) && p.PlayerName != preferred)
                            {
                                msg = MapRevealMask.ReplaceToken(msg, p.PlayerName, preferred);
                            }
                            break;
                        }
                    }
                }
                // 练习期间的状态由游戏内 PracticeHud 承担, 面板只反映排位状态机
                _lblStatus.text = mc != null
                    ? CsrLoc.T("hud.status", msg)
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
                UiKit.SetActive(_btnSpectate, false);
                UiKit.SetActive(_btnReroll, false);
                UiKit.SetActive(_btnRerollAccept, false);
                UiKit.SetActive(_btnRerollDecline, false);
                UiKit.SetActive(_btnDraw, false);
                UiKit.SetActive(_btnDrawAccept, false);
                UiKit.SetActive(_btnDrawDecline, false);
                UiKit.SetActive(_btnForfeit, false);
                return;
            }

            // 练习结束/交棒失败后必须把动作按钮重新打开:
            // 上面那条分支只关不开, 少了这一句按钮会永久消失直到重建整棵 UI 树
            UiKit.SetActive(_btnAction, true);
            UiKit.SetActive(_btnSpectate, true);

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
            // 观战只在空闲时可点: 匹配/对局期间打开竞速窗口没意义
            if (_btnSpectate != null)
            {
                _btnSpectate.interactable = state == CsMatchState.Idle;
            }

            bool inMatch = state == CsMatchState.LoadingLevel
                || state == CsMatchState.Countdown
                || state == CsMatchState.Running;
            // 投降按钮 60 秒解锁提示
            bool canForfeit = mc != null && mc.CanForfeitNow;
            int forfeitRemain = mc != null ? mc.ForfeitUnlockRemainingSeconds : 0;
            // 赛前等待期也保留换图区, 让玩家知道这功能存在, 只是暂时不可用
            bool showRerollZone = inMatch || state == CsMatchState.WaitingOpponent;

            bool myVoting = mc != null && mc.CurrentSession != null && mc.CurrentSession.MyRerollVoteActive;
            bool oppVoting = mc != null && mc.CurrentSession != null && mc.CurrentSession.OppRerollVoteActive;
            bool myDrawVoting = mc != null && mc.CurrentSession != null && mc.CurrentSession.MyDrawVoteActive;
            bool oppDrawVoting = mc != null && mc.CurrentSession != null && mc.CurrentSession.OppDrawVoteActive;
            int rerollRemain = mc != null ? Mathf.CeilToInt(mc.RerollVoteRemainingSeconds) : 0;
            int drawRemain = mc != null ? Mathf.CeilToInt(mc.DrawVoteRemainingSeconds) : 0;
            // 发起门槛: 双方进图 + 开赛满 15 秒; 应答不受限 (对方能发起就说明它已解锁)
            bool rerollUnlocked = mc != null && mc.CanInitiateReroll;
            bool drawUnlocked = mc != null && mc.CanInitiateDraw;
            int unlockRemain = mc != null ? mc.RerollUnlockRemainingSeconds : 0;

            // 收到对手请求时, 拆成 同意 / 拒绝 双按钮; 两种票型互斥, 同一时间只露一种
            bool voting = showRerollZone && oppVoting;
            bool drawVoting = showRerollZone && oppDrawVoting;
            bool rerollBusy = showRerollZone && (myVoting || oppVoting);
            bool drawBusy = showRerollZone && (myDrawVoting || oppDrawVoting);
            UiKit.SetActive(_btnReroll, showRerollZone && !voting && !drawBusy);
            UiKit.SetActive(_btnRerollAccept, voting);
            UiKit.SetActive(_btnRerollDecline, voting);
            UiKit.SetActive(_btnDraw, showRerollZone && !drawVoting && !rerollBusy);
            UiKit.SetActive(_btnDrawAccept, drawVoting);
            UiKit.SetActive(_btnDrawDecline, drawVoting);
            UiKit.SetActive(_btnForfeit, inMatch);
            if (_btnForfeit != null)
            {
                if (inMatch && !canForfeit)
                {
                    PeakWindowStyle.SetPillText(_btnForfeit, forfeitRemain > 0
                        ? CsrLoc.T("hud.btn.forfeit_unlock", forfeitRemain)
                        : CsrLoc.T("hud.btn.forfeit_locked"));
                    _btnForfeit.interactable = false;
                }
                else
                {
                    PeakWindowStyle.SetPillText(_btnForfeit, CsrLoc.T("hud.btn.forfeit"));
                    _btnForfeit.interactable = inMatch;
                }
            }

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
                    PeakWindowStyle.SetPillText(_btnReroll, unlockRemain > 0
                        ? CsrLoc.T("hud.btn.reroll_unlock", unlockRemain)
                        : CsrLoc.T("hud.btn.reroll_locked"));
                    _btnReroll.interactable = false;
                }
                else
                {
                    PeakWindowStyle.SetPillText(_btnReroll, CsrLoc.T("hud.btn.reroll"));
                    _btnReroll.interactable = true;
                }
            }

            if (drawVoting)
            {
                if (_btnDrawAccept != null) PeakWindowStyle.SetPillText(_btnDrawAccept, CsrLoc.T("hud.btn.draw_accept"));
                if (_btnDrawDecline != null) PeakWindowStyle.SetPillText(_btnDrawDecline, CsrLoc.T("hud.btn.draw_decline"));
            }
            else if (_btnDraw != null)
            {
                if (myDrawVoting)
                {
                    PeakWindowStyle.SetPillText(_btnDraw, CsrLoc.T("hud.btn.draw_waiting", drawRemain));
                    _btnDraw.interactable = false;
                }
                else if (!drawUnlocked)
                {
                    PeakWindowStyle.SetPillText(_btnDraw, unlockRemain > 0
                        ? CsrLoc.T("hud.btn.draw_unlock", unlockRemain)
                        : CsrLoc.T("hud.btn.draw_locked"));
                    _btnDraw.interactable = false;
                }
                else
                {
                    PeakWindowStyle.SetPillText(_btnDraw, CsrLoc.T("hud.btn.draw"));
                    _btnDraw.interactable = true;
                }
            }
        }
    }
}
