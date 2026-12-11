using System;
using HarmonyLib;
using RankedPeak.Live;
using UnityEngine;

namespace PeakCSR
{
    // 观战跟随手感优化, 对齐原版 PEAK 死亡后的幽灵观看
    //
    // 原版 specCharacter 模式下可以用滚轮推拉视距, RANKED 的自由飞行相机没有这个能力,
    // 这里补一个纯本地的视距偏移: 只改相机 rig 到附着点的距离, 不碰任何网络状态
    internal static class SpectatorFollowZoom
    {
        public const float MinOffset = 1.5f;
        public const float MaxOffset = 18f;
        public const float Step = 0.9f;

        private static float _offset = -1f;

        public static float Offset
        {
            get { return _offset > 0f ? _offset : 9f; }
            set { _offset = Mathf.Clamp(value, MinOffset, MaxOffset); }
        }

        public static void Scroll(float delta)
        {
            Offset = Offset - delta * Step;
        }

        public static void Reset()
        {
            _offset = -1f;
        }
    }

    // 附着点上推拉视距
    [HarmonyPatch(typeof(SpectatorService), "DriveCamera")]
    public static class SpectatorFollowZoomPatch
    {
        private static AccessTools.FieldRef<SpectatorService, bool> _attached;
        private static AccessTools.FieldRef<SpectatorService, Transform> _rig;
        private static AccessTools.FieldRef<SpectatorService, float> _pitch;
        private static AccessTools.FieldRef<SpectatorService, float> _yaw;
        private static AccessTools.FieldRef<SpectatorService, int> _followSlot;

        private static bool _logged;

        private static bool EnsureRefs()
        {
            if (_attached != null && _rig != null && _pitch != null && _yaw != null && _followSlot != null)
            {
                return true;
            }
            try
            {
                if (_attached == null) _attached = AccessTools.FieldRefAccess<SpectatorService, bool>("_attached");
                if (_rig == null) _rig = AccessTools.FieldRefAccess<SpectatorService, Transform>("_rig");
                if (_pitch == null) _pitch = AccessTools.FieldRefAccess<SpectatorService, float>("_pitch");
                if (_yaw == null) _yaw = AccessTools.FieldRefAccess<SpectatorService, float>("_yaw");
                if (_followSlot == null) _followSlot = AccessTools.FieldRefAccess<SpectatorService, int>("_followSlot");
            }
            catch
            {
                return false;
            }
            return _attached != null && _rig != null && _pitch != null && _yaw != null && _followSlot != null;
        }

        public static void Postfix(SpectatorService __instance)
        {
            try
            {
                if (__instance == null || !__instance.Active) return;
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return;
                if (!EnsureRefs()) return;
                if (!_attached(__instance)) return;

                Transform rig = _rig(__instance);
                if (rig == null) return;

                int slot = _followSlot(__instance);
                LiveGhostManager ghosts = LiveGhostManager.Instance;
                if (slot < 0 || ghosts == null) return;

                // PositionOf 声明为 Nullable (RANKED 自己用了 using 别名), 这里按 Vector3? 接
                Vector3? target = ghosts.PositionOf((byte)slot);
                if (!target.HasValue) return;

                float scroll = Input.GetAxis("Mouse ScrollWheel");
                if (Mathf.Abs(scroll) > 0.001f) SpectatorFollowZoom.Scroll(scroll);

                // 原方法用的是 FollowOffset = (0, 4, -9), 这里只缩放后向分量, 高度与原版一致
                float distance = SpectatorFollowZoom.Offset;
                Quaternion rot = Quaternion.Euler(_pitch(__instance), _yaw(__instance), 0f);
                rig.position = target.Value + rot * new Vector3(0f, 4f, -distance);

                if (!_logged)
                {
                    _logged = true;
                    PcsrLog.LogInfo("[PeakCSR] 观战跟随: 已启用滚轮视距调整。");
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.follow.zoom"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战视距补丁异常: " + DiagOnce.Describe(ex, "spectator.follow.zoom"));
                }
            }
        }

        public static void Forget()
        {
            SpectatorFollowZoom.Reset();
        }
    }

    // Tab 切到下一个选手时默认直接附着, 不再需要额外按 F
    [HarmonyPatch(typeof(SpectatorService), "JumpToSlot")]
    public static class SpectatorAutoAttachPatch
    {
        private static AccessTools.FieldRef<SpectatorService, bool> _attached;

        public static void Postfix(SpectatorService __instance)
        {
            try
            {
                if (__instance == null || !__instance.Active) return;
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return;

                if (_attached == null) _attached = AccessTools.FieldRefAccess<SpectatorService, bool>("_attached");
                if (_attached == null) return;

                // RANKED 在切换后会把 _attached 置 false, 这里直接抬回 true
                _attached(__instance) = true;
                SpectatorFollowZoom.Reset();
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.follow.attach"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战自动附着补丁异常: " + DiagOnce.Describe(ex, "spectator.follow.attach"));
                }
            }
        }
    }
}
