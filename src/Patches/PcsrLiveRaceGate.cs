using RankedPeak.Live;
using RankedPeak.Services;

namespace PeakCSR
{
    // PCSR 房内 Live 流的三条身份判别, 观战可见性与 HUD 隐私共用
    //
    // 观战者有两种来源:
    //   1) 外部从大厅 WATCH 直接进房: RaceService.IsSpectator = true, 本地无 MatchCoordinator 会话
    //   2) 自己跑完后按观战键留下来看别人: SpectatorService.Active = true, IsSpectator 仍为 false
    public static class PcsrLiveRaceGate
    {
        public static RaceInfo CurrentRace
        {
            get
            {
                try
                {
                    RaceService svc = RaceService.Instance;
                    return svc != null ? svc.CurrentRace : null;
                }
                catch
                {
                    return null;
                }
            }
        }

        // 房间是不是本版本的 PCSR 房: AutoEndMs 编了赛制魔数
        public static bool IsPcsrRoom()
        {
            try
            {
                RaceInfo race = CurrentRace;
                return race != null && RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs);
            }
            catch
            {
                return false;
            }
        }

        // 本地处于"看别人"的状态 (纯观战 或 跑完后转观战)
        public static bool IsWatchingOthers()
        {
            try
            {
                RaceService svc = RaceService.Instance;
                if (svc != null && svc.IsSpectator) return true;
                SpectatorService spec = SpectatorService.Instance;
                return spec != null && spec.Active;
            }
            catch
            {
                return false;
            }
        }

        // 本地是参赛玩家视角: PCSR 房 + 不在看别人
        public static bool IsRacerView()
        {
            return IsPcsrRoom() && !IsWatchingOthers();
        }

        // 本机 SteamId 缓存, 只在拿到非空值时才缓存
        // Steam 未初始化时会返回空串, 那时继续重试
        private static string _cachedSteamId = "";

        // 该参与者是不是我自己 (观战补丁与 HUD 裁剪共用)
        public static bool IsSelf(RaceParticipant p)
        {
            try
            {
                if (p == null) return false;
                string me = _cachedSteamId;
                if (string.IsNullOrEmpty(me))
                {
                    me = SteamIdentity.GetSteamId64();
                    if (string.IsNullOrEmpty(me)) return false;
                    _cachedSteamId = me;
                }
                return p.SteamId == me;
            }
            catch
            {
                return false;
            }
        }
    }
}
