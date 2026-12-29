using System;
using HarmonyLib;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PeakCSR
{
    // RANKED ModQuarantine.QuarantineSweeper 每 2 秒对全场 (含未激活) MonoBehaviour 做一次
    // FindObjectsByType 扫描。当本机装有非白名单程序集时, 这个全场景扫描会在对局内形成规律性的帧时间尖峰。
    // 这里只在 Level_* 地图场景内把扫描频率降为每 30 秒一次 (最多再扫到下次切场景);
    // 每次进入新场景后首次立即放行扫描, 非地图场景保持原版 2 秒节奏, 不影响任何隔离/禁用动作本身。
    [HarmonyPatch(typeof(ModQuarantine), "Sweep")]
    public static class ModQuarantineSweepThrottlePatch
    {
        private const float InMapSweepIntervalSeconds = 30f;

        private static float _nextAllowedAt = -1f;
        private static string _lastSceneName = "";

        public static bool Prefix(ref int __result)
        {
            try
            {
                if (!ModQuarantine.IsEngaged) return true;

                string sceneName = "";
                try { sceneName = SceneManager.GetActiveScene().name ?? ""; } catch { }
                if (!sceneName.StartsWith("Level_", StringComparison.Ordinal))
                {
                    _lastSceneName = sceneName;
                    _nextAllowedAt = -1f;
                    return true;
                }

                float now = Time.realtimeSinceStartup;
                if (!string.Equals(sceneName, _lastSceneName, StringComparison.Ordinal) || _nextAllowedAt < 0f)
                {
                    _lastSceneName = sceneName;
                    _nextAllowedAt = now + InMapSweepIntervalSeconds;
                    return true;
                }
                if (now >= _nextAllowedAt)
                {
                    _nextAllowedAt = now + InMapSweepIntervalSeconds;
                    return true;
                }

                __result = 0;
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
