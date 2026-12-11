using RankedPeak.Live;
using UnityEngine;
using Zorro.Core;

namespace PeakCSR
{
    // 观战焦点: 给所有"离观察者多远"的视觉判定提供一个正确的位置
    //
    // 本类只读, 不写任何角色状态, 对参赛端零影响。
    internal static class SpectatorFocus
    {
        // 取观战焦点; 非观战态返回 false, 调用方应退回原逻辑
        public static bool TryGet(out Vector3 position)
        {
            position = Vector3.zero;
            try
            {
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return false;

                // 附着在选手身上时, 观察点是那位选手, 而不是身后的相机
                if (TryFollowedTarget(out position)) return true;

                MainCamera cam = MainCamera.instance;
                if (cam == null) return false;
                position = cam.transform.position;
                return true;
            }
            catch
            {
                return false;
            }
        }

        // 焦点是否落在某个风区的范围内 (观战视觉判定的核心)
        public static bool IsInside(WindChillZone zone, out Vector3 position)
        {
            position = Vector3.zero;
            if (zone == null) return false;
            if (!TryGet(out position)) return false;
            return zone.windZoneBounds.Contains(position);
        }

        // 通过 SteamId 反查跟随对象在当前 Live 流里的位置
        private static bool TryFollowedTarget(out Vector3 position)
        {
            position = Vector3.zero;

            SpectatorService spec = SpectatorService.Instance;
            if (spec == null || !spec.Attached) return false;

            string steamId = spec.FollowSteamId;
            if (string.IsNullOrEmpty(steamId)) return false;

            LiveGhostManager ghosts = LiveGhostManager.Instance;
            RaceLiveConnection conn = RaceLiveConnection.Instance;
            if (ghosts == null || conn == null) return false;

            foreach (var pair in conn.PeerSteamIds)
            {
                if (pair.Value != steamId) continue;

                Vector3? pos = ghosts.PositionOf(pair.Key);
                if (!pos.HasValue) return false;

                position = pos.Value;
                return true;
            }
            return false;
        }
    }
}
