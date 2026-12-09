using System;
using System.Collections.Generic;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 观战光照修正
    //
    // RANKED 的 SpectatorHazards 为了让观战能看远, 把光照相关参数一律拉满
    //
    // 这里改为温和版: 雾密度与昼夜参数保持原值, 距离上限只适度放宽而不是拉满
    // 实体遮挡 (FogSphere / 假山 / 岩浆) 仍交给 RANKED 处理, 不做干预
    internal static class SpectatorLighting
    {
        // 温和的可见距离: 原版观战用 8000, 这里收到能看清地形即可, 不至于破坏远景层次
        public const float SoftMaxFog = 2600f;

        // 观战端相机适度放宽, 不追 12000 那种极端值
        public const float SoftFarClip = 5200f;

        // FindObjectsByType 是全场景扫描, 不能每帧做
        private static float _nextAmbienceScan;
        private static int _ambienceScene = int.MinValue;

        public static void Apply()
        {
            try
            {
                DayNightManager dn = DayNightManager.instance;
                if (dn != null)
                {
                    // 昼夜时间由观战时钟校正后, 这里只把"被 RANKED 清掉的雾"补回一个合理下限,
                    // 避免观战端完全无雾导致远景发灰
                    float fog = Shader.GetGlobalFloat("EXTRAFOG");
                    if (fog <= 0.001f)
                    {
                        Shader.SetGlobalFloat("EXTRAFOG", 0.12f);
                    }
                }

                float maxFog = Shader.GetGlobalFloat("MAXFOG");
                if (maxFog > SoftMaxFog || maxFog <= 0f)
                {
                    Shader.SetGlobalFloat("MAXFOG", SoftMaxFog);
                }

                // FogHeight 被压到 -10000 时天空雾会整片消失, 抬回到可观测量级
                float fogHeight = Shader.GetGlobalFloat("FogHeight");
                if (fogHeight < -2000f)
                {
                    Shader.SetGlobalFloat("FogHeight", -200f);
                }

                ClampCameras();
                ClampAmbience();
            }
            catch (Exception ex)
            {
                // 每帧调用, 确定性异常必须一次性输出
                if (DiagOnce.First("spectator.light"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战光照修正异常: " + DiagOnce.Describe(ex, "spectator.light"));
                }
            }
        }

        private static void ClampCameras()
        {
            Camera[] all = Camera.allCameras;
            for (int i = 0; i < all.Length; i++)
            {
                Camera cam = all[i];
                if (cam == null || cam.orthographic) continue;
                if (cam.farClipPlane > SoftFarClip) cam.farClipPlane = SoftFarClip;
            }
        }

        // 全场景扫描按"场景 + 1 秒"节流
        private static void ClampAmbience()
        {
            float now = Time.realtimeSinceStartup;
            int scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;

            if (scene == _ambienceScene && now < _nextAmbienceScan) return;
            _ambienceScene = scene;
            _nextAmbienceScan = now + 1f;

            AmbienceManager[] all = UnityEngine.Object.FindObjectsByType<AmbienceManager>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < all.Length; i++)
            {
                AmbienceManager am = all[i];
                if (am == null) continue;
                if (am.maxFog > SoftMaxFog) am.maxFog = SoftMaxFog;
            }
        }
    }

    // 在 RANKED 完成它的 SuppressLate 之后再把参数拉回温和区间
    // LateUpdate 顺序不保证, 这里挂在 SpectatorService.LateUpdate 之后, 每帧最后一次生效
    [HarmonyPatch(typeof(SpectatorService), "LateUpdate")]
    public static class SpectatorLightingPatch
    {
        public static void Postfix(SpectatorService __instance)
        {
            try
            {
                if (__instance == null || !__instance.Active) return;
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return;
                SpectatorLighting.Apply();
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.light.patch"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战光照补丁异常: " + DiagOnce.Describe(ex, "spectator.light.patch"));
                }
            }
        }
    }
}
