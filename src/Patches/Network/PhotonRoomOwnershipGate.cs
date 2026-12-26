using System;
using PeakCSR.Practice;
using Photon.Pun;
using Photon.Realtime;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 对局房间归属检查
    //
    // 要拦的事情:
    //   有人先用游戏的普通联机功能 (8 位房间码) 把选手拉进他自己的房间,
    //   然后再让排位赛把选手送进地图。结果就是两个人进了同一张图,
    //   而不是各自单独跑图。RANKED 那边只是把"房间不再对外招人"打开,
    //   已经在屋里的人它管不着, 所以刷道具、刀人全都拦不住
    //
    // 判断依据来自正常情况长什么样:
    //   排位赛会把房间人数上限压成 1, 而且每台电脑各开各的房间,
    //   两个人并不共用同一个房间。所以正常打一局的时候,
    //   本机看到的应该是"屋里 1 个人, 上限 1 人"
    //
    // 两档判据, 用的时机不同:
    //   严格档: 屋里超过 1 人或上限超过 1 就算异常. 依赖排位房保护已生效,
    //           这个前提只有跑图期间才成立, 所以只给定时检查用
    //   保守档: 只认"屋里超过 2 人"或"多人房且不止自己". 进图那一刻
    //           排位保护还没挂上, 只能退到这一档
    //
    // 特意不去比对房间名: 游戏建房用的是随机串, 我们这侧拿不到那个名字,
    // 硬要比会把全部正常对局都判成异常
    public static class PhotonRoomOwnershipGate
    {
        // 排位房的房间人数上限恒为 1 (RankedRoomPrivacyPatches 强制压到 1),
        // 所以一个正常对局的屋里只该有自己一个人
        private const int OwnRoomCapacity = 1;
        private const int OwnRoomPlayers = 1;

        public enum Verdict
        {
            // 不归我们管: 观战 / 练习 / 离线 / 还没进对局 / 读不到房间信息
            NotApplicable,
            // 房间正常
            Clean,
            // 屋里挤进了第三个人
            IntruderPresent,
            // 屋里是多人的普通房间, 说明本机不是在自己的单人对局房里
            HijackedMultiplayerRoom
        }

        // 只有准备进图或已经在图里才需要检查
        private static bool IsMatchPhaseSession(MatchSession s)
        {
            if (s == null) return false;
            if (s.State != CsMatchState.LoadingLevel
                && s.State != CsMatchState.Countdown
                && s.State != CsMatchState.Running) return false;
            return !string.IsNullOrEmpty(s.InviteCode);
        }

        // 自己跑完之后按观战键留下来看别人时, 屋里本来就会坐进好几个观众
        // 这种情况必须整体跳过, 否则会把正常观战堵死
        private static bool IsSpectatingNow()
        {
            try { return PcsrLiveRaceGate.IsWatchingOthers(); }
            catch { return false; }
        }

        // RANKED 的排位房保护是否正在生效
        private static bool IsRatingRoomPatchActive()
        {
            try { return RankedRunGate.MayInterfere; }
            catch { return false; }
        }

        private static bool TryReadRoom(out int players, out int capacity)
        {
            players = 0;
            capacity = 0;
            try
            {
                if (!PhotonNetwork.InRoom) return false;
                Room room = PhotonNetwork.CurrentRoom;
                if (room == null) return false;
                players = PhotonNetwork.PlayerList != null ? PhotonNetwork.PlayerList.Length : 0;
                capacity = room.MaxPlayers;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // 主判断. 返回 NotApplicable 表示这次不该做任何事
        // strict: true 用严格档 (跑图期间), false 用保守档 (进图前)
        public static Verdict Evaluate(MatchSession session, bool strict)
        {
            try
            {
                if (PhotonNetwork.OfflineMode) return Verdict.NotApplicable;
                // 练习模式自己的流程, 不套排位规则
                if (PracticeRunFlag.IsActive) return Verdict.NotApplicable;
                if (!IsMatchPhaseSession(session)) return Verdict.NotApplicable;
                if (IsSpectatingNow()) return Verdict.NotApplicable;

                int players;
                int capacity;
                if (!TryReadRoom(out players, out capacity)) return Verdict.NotApplicable;

                // 还在进图过程中, 屋里没人, 没什么可查的
                if (players <= 0) return Verdict.NotApplicable;

                // 严格档: 排位房保护生效时, 排位房必然被压成"只能坐 1 个人"
                if (strict && IsRatingRoomPatchActive())
                {
                    if (players > OwnRoomPlayers) return Verdict.IntruderPresent;
                    if (capacity > OwnRoomCapacity) return Verdict.HijackedMultiplayerRoom;
                    return Verdict.Clean;
                }

                // 保守档: 只认明显不属于单人对局的形态
                if (players > 2) return Verdict.IntruderPresent;
                if (capacity > 2 && players >= 2) return Verdict.HijackedMultiplayerRoom;
                return Verdict.Clean;
            }
            catch
            {
                // 判断不出来就什么都不做
                return Verdict.NotApplicable;
            }
        }

        // 发现问题后的处理: 记日志、留证据、退出那个房间、把这一局作废
        // 返回 true 表示已经处理过, 调用方要把这次进图拦下来
        public static bool HandleViolation(MatchSession session, Verdict verdict, string source)
        {
            PcsrLog.LogWarning("[PeakCSR] 对局房间异常 (" + source + "): " + Describe(verdict)
                + " | 房间号=" + SafeRoomName()
                + " | 屋内人数=" + SafePlayerCount()
                + " | 人数上限=" + SafeCapacity()
                + " | 我是房主=" + SafeIsMaster()
                + " | 排位房号=" + (session != null ? session.InviteCode : "?"));

            if (session != null)
            {
                // 记进漏洞硬证据: 这一局结算时会被直接判作废, 一分不留
                try
                {
                    ExploitGuard.ReportHard("photon_room_hijack", Vector3.zero, Describe(verdict));
                }
                catch
                {
                }
                session.StatusMessage = CsrLoc.T("status.room_hijacked_void");
            }

            // 退出这个不该呆的房间. 只退房不切场景,
            // 后面的收尾交给原有的离场/观察窗逻辑
            try
            {
                if (PhotonNetwork.InRoom) PhotonNetwork.LeaveRoom();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 退出异常房间失败: " + ex.Message);
            }

            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                if (mc != null && session != null && ReferenceEquals(mc.CurrentSession, session))
                {
                    mc.Settlement.ConcludeVoid(session, CsrLoc.T("status.room_hijacked_void"), "room_hijack");
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 房间异常作废失败: " + ex.Message);
            }

            try
            {
                MatchCoordinator mc2 = MatchCoordinator.Instance;
                if (mc2 != null) mc2.NotifyStateChanged();
            }
            catch
            {
            }
            return true;
        }

        public static string Describe(Verdict verdict)
        {
            switch (verdict)
            {
                case Verdict.IntruderPresent:
                    return "对局房间里挤进了第三个人";
                case Verdict.HijackedMultiplayerRoom:
                    return "本机被拉进了别人开的多人房间";
                case Verdict.Clean:
                    return "正常";
                default:
                    return "不适用";
            }
        }

        private static string SafeRoomName()
        {
            try
            {
                return PhotonNetwork.InRoom && PhotonNetwork.CurrentRoom != null
                    ? PhotonNetwork.CurrentRoom.Name : "-";
            }
            catch { return "-"; }
        }

        private static int SafePlayerCount()
        {
            try { return PhotonNetwork.PlayerList != null ? PhotonNetwork.PlayerList.Length : 0; }
            catch { return 0; }
        }

        private static int SafeCapacity()
        {
            try
            {
                return PhotonNetwork.InRoom && PhotonNetwork.CurrentRoom != null
                    ? PhotonNetwork.CurrentRoom.MaxPlayers : 0;
            }
            catch { return 0; }
        }

        private static string SafeIsMaster()
        {
            try { return PhotonNetwork.IsMasterClient ? "是" : "否"; }
            catch { return "?"; }
        }

        // 进图之后也定期再看一眼: 有人可能中途挤进来
        // 由 Plugin.Update 每秒驱动一次, 只在对局阶段生效
        private static float _nextSweep = -1f;
        private const float SweepSeconds = 1f;

        public static void Tick()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextSweep) return;
                _nextSweep = now + SweepSeconds;

                MatchCoordinator mc = MatchCoordinator.Instance;
                if (mc == null) return;
                MatchSession s = mc.CurrentSession;
                if (!IsMatchPhaseSession(s)) return;
                if (s.SwitchingRerollRoom) return;
                if (s.RerollMigrating) return;
                if (s.VoidSubmitted) return;

                // 跑图期间排位保护必然已生效, 用严格档
                Verdict v = Evaluate(s, strict: true);
                if (v == Verdict.Clean || v == Verdict.NotApplicable) return;
                HandleViolation(s, v, "定时检查");
            }
            catch
            {
            }
        }
    }

    // 进图前最后一道检查
    //
    // 卡在 RaceService.LoadRaceLevel 这里的原因:
    //   1) 这是排位赛决定"把世界切成这张图"的唯一出口, 卡住它等于卡住整条路子
    //   2) 时机够晚, 房间形态已经稳定, 不会因为正在进房间而误判
    //   3) 早于选图和加载场景, 作废时本地还没有任何进度被弄脏
    [HarmonyLib.HarmonyPatch(typeof(RaceService), "LoadRaceLevel")]
    public static class PhotonRoomOwnershipLoadGatePatch
    {
        public static bool Prefix(RaceInfo __0)
        {
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                if (mc == null) return true;
                MatchSession s = mc.CurrentSession;
                if (s == null) return true;

                // 这个时机 RankedRunGate.Select 还没跑, 排位保护尚未生效,
                // 只能用保守档; 严格判定留给进图后的定时检查
                PhotonRoomOwnershipGate.Verdict v = PhotonRoomOwnershipGate.Evaluate(s, strict: false);
                if (v == PhotonRoomOwnershipGate.Verdict.Clean
                    || v == PhotonRoomOwnershipGate.Verdict.NotApplicable)
                {
                    return true;
                }

                PhotonRoomOwnershipGate.HandleViolation(s, v, "进图检查");
                return false;   // 跳过原方法: 这次进图不生效
            }
            catch
            {
                // 检查本身出错就放行, 宁可漏拦也不能让正常对局进不去图
                return true;
            }
        }
    }
}
