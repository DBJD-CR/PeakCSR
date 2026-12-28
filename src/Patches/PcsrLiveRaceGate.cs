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

        public static string SelfSteamId
        {
            get
            {
                if (string.IsNullOrEmpty(_cachedSteamId))
                {
                    try { _cachedSteamId = SteamIdentity.GetSteamId64() ?? ""; }
                    catch { return ""; }
                }
                return _cachedSteamId;
            }
        }

        // 活跃参赛选手数 (排除观战者与已移除成员; 原版 RunnerCount 未过滤 Removed)
        public static int CountActiveRunners(RaceInfo race)
        {
            if (race == null || race.Participants == null) return 0;
            int count = 0;
            for (int i = 0; i < race.Participants.Count; i++)
            {
                RaceParticipant p = race.Participants[i];
                if (p == null || p.Removed || p.IsSpectator) continue;
                count++;
            }
            return count;
        }

        // 房间是不是本版本的 PCSR 房: AutoEndMs 编了赛制魔数 (下方带帧缓存重载)

        private static int _identityFrame = int.MinValue;
        private static bool _selfActiveCached;
        private static bool _watchingCached;

        private static void EnsureFrameIdentity()
        {
            int frame = UnityEngine.Time.frameCount;
            if (frame == _identityFrame) return;
            _identityFrame = frame;

            RaceInfo race = CurrentRace;
            bool activeRacer = false;
            try
            {
                if (race != null && race.Participants != null)
                {
                    for (int i = 0; i < race.Participants.Count; i++)
                    {
                        RaceParticipant p = race.Participants[i];
                        if (p == null || p.Removed) continue;
                        if (!IsSelf(p)) continue;
                        if (p.IsSpectator) { activeRacer = false; break; }
                        if (p.State == "finished" || p.State == "dnf" || p.State == "disconnected") activeRacer = false;
                        else activeRacer = true;
                        break;
                    }
                }
            }
            catch { activeRacer = false; }
            _selfActiveCached = activeRacer;

            bool watching = false;
            try
            {
                RaceService svc = RaceService.Instance;
                if (race != null && !activeRacer)
                {
                    if (svc != null && svc.IsSpectator) watching = true;
                    else
                    {
                        SpectatorService spec = SpectatorService.Instance;
                        watching = spec != null && spec.Active;
                    }
                }
            }
            catch { watching = false; }
            _watchingCached = watching;
        }

        // 本机在当前房里是否仍是活跃参赛者 (未完赛/未退赛, 也不是观战角色; 帧内缓存)
        public static bool SelfIsActiveRacer()
        {
            EnsureFrameIdentity();
            return _selfActiveCached;
        }

        // 本地处于"看别人"的状态 (纯观战 或 跑完后转观战; 帧内缓存)
        public static bool IsWatchingOthers()
        {
            EnsureFrameIdentity();
            return _watchingCached;
        }

        // 是否正在观看一场仍然有效进行中的对局 (用于 Presence 上报, 排除已结算/无活跃选手的死房间)
        public static bool IsEffectivelyWatchingLiveRace()
        {
            try
            {
                if (!IsWatchingOthers()) return false;
                RaceInfo race = CurrentRace;
                if (race == null) return false;
                string st = race.Status ?? "";
                if (st != "running" && st != "countdown" && st != "loading") return false;

                // 场上至少还有一名未退赛/未完赛/未掉线的活跃选手 (刚完赛瞬间到 finished 广播前可容忍宽限, 由 finished 状态最终收敛)
                if (race.Runners != null)
                {
                    foreach (RaceParticipant p in race.Runners)
                    {
                        if (p == null || p.IsSpectator || p.Removed) continue;
                        if (p.State == "dnf" || p.State == "disconnected") continue;
                        if (p.State == "finished") continue;
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static int _roomMagicFrame = int.MinValue;
        private static RaceInfo _roomMagicRace;
        private static int _roomMagicAutoEnd;
        private static bool _roomMagicResult;

        public static bool IsPcsrRoom()
        {
            try
            {
                if (ReplayPlaybackService.Active || ReplayPlaybackService.Preparing) return false;
                RaceInfo race = CurrentRace;
                if (race == null) return false;
                int autoEnd = race.AutoEndMs;
                int frame = UnityEngine.Time.frameCount;
                if (frame == _roomMagicFrame && ReferenceEquals(race, _roomMagicRace) && autoEnd == _roomMagicAutoEnd)
                    return _roomMagicResult;
                bool ok = RoomMagicCodec.IsCurrentCsrMagicMs(autoEnd);
                _roomMagicFrame = frame;
                _roomMagicRace = race;
                _roomMagicAutoEnd = autoEnd;
                _roomMagicResult = ok;
                return ok;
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

        // 房间当前是否存在观战者 (由服务端 hasSpectators 字段提供)
        // 默认 true: 兼容尚未下发该字段的旧后端, 保持原行为
        private static bool _hasActiveSpectators = true;

        public static bool HasActiveSpectators
        {
            get { return _hasActiveSpectators; }
        }

        public static void ObserveRaceJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            int idx = json.IndexOf("\"hasSpectators\"", System.StringComparison.Ordinal);
            if (idx < 0)
            {
                // 旧后端不带该字段: 退回原行为, 始终上报幽灵字段
                _hasActiveSpectators = true;
                return;
            }
            int colon = json.IndexOf(':', idx + 1);
            if (colon < 0) return;
            int p = colon + 1;
            while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
            _hasActiveSpectators = p + 4 <= json.Length
                && string.CompareOrdinal(json, p, "true", 0, 4) == 0;
        }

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
