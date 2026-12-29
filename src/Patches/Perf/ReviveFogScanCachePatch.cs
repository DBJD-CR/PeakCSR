using System;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // RANKED ReviveController.InFog(Vector3) 原版每次调用都会执行 FindObjectsByType<Fog>
    // 与 FindObjectsByType<FogSphere> 两次全场景扫描。安全点采样每秒 1 次触发它, 而倒地后 PickSafeSpot
    // 最坏情况会连续循环调用 InFog 上百次, 在倒地/复活瞬间形成巨大的主线程扫描尖峰
    //
    // 这里只缓存 Fog / FogSphere 组件引用数组 (5s 低频刷新), 数组内每个对象的 isActiveAndEnabled / y / ENABLE /
    // fogPoint / currentSize 仍每次实时读取并按原公式计算, 判定结果与原版完全一致
    [HarmonyPatch(typeof(ReviveController), "InFog", new Type[] { typeof(Vector3) })]
    public static class ReviveFogScanCachePatch
    {
        private static Fog[] _fogCache;
        private static FogSphere[] _sphereCache;
        private static float _nextCacheAt = -1f;
        private static int _cacheSceneHandle;

        private static MethodInfo _inFogMethod;

        public static bool Prefix(Vector3 position, ref bool __result)
        {
            try
            {
                _inFogMethod = _inFogMethod ?? AccessTools.Method(typeof(ReviveController), "InFog", new Type[] { typeof(Vector3) });
                if (_inFogMethod == null || !_inFogMethod.IsStatic) return true;
            }
            catch { return true; }

            float now = Time.unscaledTime;
            int sceneHandle = 0;
            try { sceneHandle = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle; } catch { }

            if (_fogCache == null || _sphereCache == null || sceneHandle != _cacheSceneHandle || now >= _nextCacheAt)
            {
                _cacheSceneHandle = sceneHandle;
                _nextCacheAt = now + 5f;
                _fogCache = UnityEngine.Object.FindObjectsByType<Fog>(FindObjectsSortMode.None);
                _sphereCache = UnityEngine.Object.FindObjectsByType<FogSphere>(FindObjectsSortMode.None);
            }

            Fog[] fogs = _fogCache;
            for (int i = 0; i < fogs.Length; i++)
            {
                Fog f = fogs[i];
                if (f != null && f.isActiveAndEnabled && position.y < f.transform.position.y)
                {
                    __result = true;
                    return false;
                }
            }

            FogSphere[] spheres = _sphereCache;
            for (int i = 0; i < spheres.Length; i++)
            {
                FogSphere s = spheres[i];
                if (s != null && s.isActiveAndEnabled && Mathf.Approximately(s.ENABLE, 1f) && Vector3.Distance(s.fogPoint, position) > s.currentSize)
                {
                    __result = true;
                    return false;
                }
            }

            __result = false;
            return false;
        }
    }
}
