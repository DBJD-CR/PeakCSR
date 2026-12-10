using System;
using HarmonyLib;
using RankedPeak.Live;
using UnityEngine;

namespace PeakCSR
{
    // 观战天气视觉修正
    //
    // 只在观战态把 public 字段重算成"观战焦点在不在风区里"
    internal static class SpectatorStormVisual
    {
        private static AccessTools.FieldRef<StormVisual, float> _windIntensity;
        private static AccessTools.FieldRef<StormVisual, float> _windFactor;
        private static AccessTools.FieldRef<StormVisual, WindChillZone> _zone;
        private static AccessTools.FieldRef<WindChillZone, Vector3> _direction;
        private static AccessTools.FieldRef<WindChillZone, float> _activeFor;

        // 绑定失败是确定性事实 (RANKED 改了字段名), 封盘一次就够
        private static bool _refsBroken;

        private static AccessTools.FieldRef<T, F> Bind<T, F>(string name)
        {
            if (_refsBroken) return null;
            try
            {
                AccessTools.FieldRef<T, F> r = AccessTools.FieldRefAccess<T, F>(name);
                if (r != null) return r;
            }
            catch { }

            if (!_refsBroken)
            {
                _refsBroken = true;
                PcsrLog.LogWarning("[PeakCSR] 观战风暴视觉字段绑定失败 (" + name + "), 本次运行不再修正风暴视觉。");
            }
            return null;
        }

        // zone / currentWindDirection / hasBeenActiveFor 都跨程序集不可见, 一律走反射
        public static void Apply(StormVisual sv)
        {
            if (_refsBroken) return;

            if (_zone == null) _zone = Bind<StormVisual, WindChillZone>("zone");
            if (_zone == null) return;

            if (_windIntensity == null) _windIntensity = Bind<StormVisual, float>("windIntensity");
            if (_windFactor == null) _windFactor = Bind<StormVisual, float>("windFactor");
            if (_windIntensity == null || _windFactor == null) return;

            WindChillZone zone = _zone(sv);
            if (zone == null) return;

            if (_direction == null) _direction = Bind<WindChillZone, Vector3>("currentWindDirection");
            if (_activeFor == null) _activeFor = Bind<WindChillZone, float>("hasBeenActiveFor");
            if (_direction == null || _activeFor == null) return;

            Vector3 focus;
            bool inside = SpectatorFocus.IsInside(zone, out focus);
            sv.observedPlayerInWindZone = inside && zone.windActive;
            if (!inside) return;

            // 雨幕/雪幕的贴片要贴到焦点上, 否则天空里会挂着一片静止的粒子
            Vector3 dir = _direction(zone);
            if (dir != Vector3.zero)
            {
                sv.transform.SetPositionAndRotation(focus, Quaternion.LookRotation(dir));
            }
            else
            {
                sv.transform.position = focus;
            }

            float intensity = Mathf.Clamp01(_windIntensity(sv));
            float factor = Mathf.Clamp01(zone.windActive
                ? Mathf.Max(intensity, Mathf.Clamp01(_activeFor(zone) * 0.2f))
                : 0f);
            _windFactor(sv) = factor;

            if (sv.part != null)
            {
                bool wantPlay = zone.windActive && intensity > 0.1f;
                for (int i = 0; i < sv.part.Length; i++)
                {
                    if (sv.part[i] == null) continue;
                    if (wantPlay && !sv.part[i].isPlaying) sv.part[i].Play();
                    if (!zone.windActive && sv.part[i].isPlaying) sv.part[i].Stop();
                }
            }
            Shader.SetGlobalFloat("GlobalWind", zone.windActive ? intensity : 0f);

            if (sv.quadRend != null)
            {
                bool show = zone.windActive && factor > 0.01f;
                if (sv.quadRend.enabled != show) sv.quadRend.enabled = show;
                if (show)
                {
                    // sharedMaterial: material 每次访问都会克隆一份, 这里只改透明度无需实例
                    Material mat = sv.quadRend.sharedMaterial;
                    if (mat != null) mat.SetFloat("_Alpha", factor);
                }
            }
        }
    }

    // 风区 Update 末尾重算两个"在不在范围内"的公众字段
    [HarmonyPatch(typeof(WindChillZone), "Update")]
    public static class SpectatorWindZoneBoundsPatch
    {
        public static void Postfix(WindChillZone __instance)
        {
            try
            {
                if (__instance == null) return;
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return;

                Vector3 focus;
                bool inside = SpectatorFocus.IsInside(__instance, out focus);
                __instance.observedCharacterInsideBounds = inside;

                // localCharacterInsideBounds 必须压住:
                // 它一旦为真, Update 就会给本地角色推状态/挂力, 观战端不该吃伤害也不该被吹
                __instance.localCharacterInsideBounds = false;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.storm.zone"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战风区范围修正异常: " + DiagOnce.Describe(ex, "spectator.storm.zone"));
                }
            }
        }
    }

    // 观战端不参与风区物理: 本地角色只是留在原地的躯壳, 被推被吹毫无意义
    [HarmonyPatch(typeof(WindChillZone), "FixedUpdate")]
    public static class SpectatorWindZoneForcePatch
    {
        public static bool Prefix()
        {
            try
            {
                return !PcsrLiveRaceGate.IsWatchingOthers();
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.storm.force"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战风区受力屏蔽异常: " + DiagOnce.Describe(ex, "spectator.storm.force"));
                }
                return true;
            }
        }
    }

    // StormVisual 的 LateUpdate 跑完之后再校正一次, 盖掉它基于错误观测者的收尾
    [HarmonyPatch(typeof(StormVisual), "LateUpdate")]
    public static class SpectatorStormVisualPatch
    {
        public static void Postfix(StormVisual __instance)
        {
            try
            {
                if (__instance == null) return;
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return;
                SpectatorStormVisual.Apply(__instance);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.storm.visual"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战风暴视觉修正异常: " + DiagOnce.Describe(ex, "spectator.storm.visual"));
                }
            }
        }
    }

    // 粒子按 observedCharacter 距离裁剪, 观战时会误杀远处的风暴/龙卷粒子
    [HarmonyPatch(typeof(ParticleCuller), "Scan")]
    public static class SpectatorParticleCullerPatch
    {
        public static bool Prefix(ParticleCuller __instance)
        {
            try
            {
                if (__instance == null || __instance.systems == null) return true;

                Vector3 focus;
                if (!SpectatorFocus.TryGet(out focus)) return true;

                bool near = Vector3.Distance(focus, __instance.transform.position) < __instance.cullDistance;
                for (int i = 0; i < __instance.systems.Length; i++)
                {
                    ParticleSystem ps = __instance.systems[i];
                    if (ps == null) continue;
                    if (near && !ps.isPlaying) ps.Play();
                    else if (!near && ps.isPlaying) ps.Stop();
                }
                return false;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.storm.culler"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战粒子裁剪修正异常: " + DiagOnce.Describe(ex, "spectator.storm.culler"));
                }
                return true;
            }
        }
    }
}
