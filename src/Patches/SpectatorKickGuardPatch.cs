using HarmonyLib;
using RankedPeak.Services;

namespace PeakCSR
{
    // 观战者防踢
    //
    // 刻意不改写 RaceService.IsSpectator, 也不去拦 LeaveRace 本身
    public static class SpectatorKickGuard
    {
        // 本机是否已经不在跑图 (已完赛 / 已判负 / 根本不在选手名单里)
        public static bool SelfRunOver()
        {
            try
            {
                RaceService svc = RaceService.Instance;
                if (svc == null) return false;
                // 外部观战者: RANKED 自己就是这么标的, 直接采信
                if (svc.IsSpectator) return true;

                RaceInfo race = svc.CurrentRace;
                if (race == null || race.Participants == null) return false;

                string me = SteamIdentity.GetSteamId64();
                if (string.IsNullOrEmpty(me)) return false;

                for (int i = 0; i < race.Participants.Count; i++)
                {
                    RaceParticipant p = race.Participants[i];
                    if (p == null || p.Removed) continue;
                    if (p.SteamId != me) continue;
                    if (p.State == "finished" || p.State == "dnf") return true;
                    // 还在 running/joined: 这是真正的参赛者, 绝不能当成观战者
                    return false;
                }
                // 不在参与者表里: 本机没有选手身份
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    // 让 180s 就绪超时对本机失效
    [HarmonyPatch(typeof(RaceService), "NotReadyReason")]
    public static class SpectatorReadyTimeoutPatch
    {
        private static bool _logged;

        public static bool Prefix(ref string __result)
        {
            try
            {
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return true;

                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race == null) return true;
                // 房间已经不在 running: 超时踢人是原版的正常收尾, 不动
                if (race.Status != "running" && race.Status != "countdown") return true;

                // 必须真的在地图里, 否则是还没开始加载的阶段
                if (!MatchTeardownService.IsInMatchScene()) return true;

                if (!SpectatorKickGuard.SelfRunOver()) return true;

                __result = null;
                if (!_logged)
                {
                    _logged = true;
                    PcsrLog.LogInfo("[PeakCSR] 观战防踢: 本机已不跑图, 就绪超时判定改为直接通过。");
                }
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    // 对局仍在 running 时, 针对观战者的 kick 通知一律不采信
    [HarmonyPatch(typeof(RaceService), "OnKicked")]
    public static class SpectatorKickSwallowPatch
    {
        public static bool Prefix(string __0)
        {
            try
            {
                // ban 是更强的手段, 不在这里吞 (PCSR 房内的 ban 已被 RankedKickGuard 拦掉)
                if (__0 == "ban") return true;
                // PCSR 自己发起的清理必须放行
                if (PcsrInternalAction.IsActive) return true;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return true;
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return true;

                // 房间已经不在 running: 服务端正常收尾, 观战者该走就走
                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race == null) return true;
                if (race.Status != "running") return true;

                PcsrLog.LogWarning("[PeakCSR] 已忽略对观战者的移出通知 (方式=" + (__0 ?? "?")
                    + ", 房间=" + race.InviteCode
                    + ", 状态=" + race.Status + ")。");
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
