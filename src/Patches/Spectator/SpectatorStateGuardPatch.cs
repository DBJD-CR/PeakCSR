using System;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PeakCSR
{
    // 观战态兜底清理
    //
    // RANKED 的 SpectatorService.ResetOnSceneChange 用场景名字符串判断换场,
    // 同场景名重载时不会触发 StopWatching, 导致 Active 与 SpectatorHazards 快照跨局残留。
    // 这里补三件事: 场景加载兜底退出、退出观战强制 Restore、局内巡检清脏态
    internal static class SpectatorStateGuard
    {
        private static FieldInfo _hazardsField;
        private static FieldInfo _segmentsField;
        private static FieldInfo _armedField;
        private static FieldInfo _worldHeldField;
        private static FieldInfo _attachedField;
        private static FieldInfo _followSlotField;
        private static FieldInfo _finalBoardShownField;
        private static MethodInfo _activeSetter;
        private static bool _activeBackingLookedUp;
        private static FieldInfo _activeBackingField;

        private static float _nextTick;

        // 场景加载兜底: 任何场景加载时若还挂着观战态, 一律视为上一局残留
        public static void OnSceneLoaded(string sceneName)
        {
            try
            {
                // 跨局静态锚点先清掉, 与场景是否合法无关
                SpectatorClock.Forget();
                SpectatorWindZonePatch.Forget();
                SpectatorFollowZoomPatch.Forget();
                try { SpectatorHeldItemOverride.ClearAll(); } catch { }
                try { SpectatorWorldView.ClearAll(); } catch { }

                SpectatorService svc = SpectatorService.Instance;
                if (svc == null) return;

                bool active = false;
                bool holding = false;
                bool worldHeld = false;
                try { active = svc.Active; } catch { }
                try { holding = svc.Holding; } catch { }
                try { worldHeld = svc.WorldHeld; } catch { }

                if (active || holding || worldHeld)
                {
                    PcsrLog.LogWarning("[PeakCSR] 场景加载时检测到残留观战态 (scene=" + (sceneName ?? "?")
                        + ", Active=" + active + ", Holding=" + holding + ", WorldHeld=" + worldHeld
                        + "), 已强制退出观战并恢复场景状态。");
                    try { svc.StopWatching("PeakCSR scene-load cleanup"); }
                    catch (Exception ex)
                    {
                        PcsrLog.LogWarning("[PeakCSR] 场景加载强制退出观战异常: " + ex.Message);
                    }
                }

                // 幂等恢复: 防止上一次 StopWatching 中途抛异常留下脏快照
                ForceRestore(svc, "scene-load");
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.guard.scene"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战场景加载清理异常: " + DiagOnce.Describe(ex, "spectator.guard.scene"));
                }
            }
        }

        // 局内低频巡检: 参赛视角下仍有观战态就是脏数据
        public static void Tick()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextTick) return;
                _nextTick = now + 1f;

                SpectatorService svc = SpectatorService.Instance;
                if (svc == null || !svc.Active) return;

                if (!PcsrLiveRaceGate.SelfIsActiveRacer()) return;

                PcsrLog.LogWarning("[PeakCSR] 检测到参赛视角下仍残留观战态, 已强制退出观战并恢复场景状态。");
                try { svc.StopWatching("PeakCSR stale spectator cleanup"); }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 残留观战态清理异常: " + ex.Message);
                }
                ForceRestore(svc, "stale-tick");
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.guard.tick"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战巡检查异常: " + DiagOnce.Describe(ex, "spectator.guard.tick"));
                }
            }
        }

        // 无条件把观战改过的场景状态还原, 并把观战标志清零
        public static void ForceRestore(SpectatorService svc, string why)
        {
            try { SpectatorHeldItemOverride.ClearAll(); } catch { }
            try { SpectatorWorldView.ClearAll(); } catch { }
            if (svc == null) return;

            try
            {
                if (_hazardsField == null) _hazardsField = AccessTools.Field(typeof(SpectatorService), "_hazards");
                SpectatorHazards hazards = _hazardsField != null ? _hazardsField.GetValue(svc) as SpectatorHazards : null;
                if (hazards != null) hazards.Restore();
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.guard.hazards"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战场景状态强制恢复异常: " + DiagOnce.Describe(ex, "spectator.guard.hazards"));
                }
            }

            try
            {
                if (_segmentsField == null) _segmentsField = AccessTools.Field(typeof(SpectatorService), "_segments");
                SpectatorSegments segments = _segmentsField != null ? _segmentsField.GetValue(svc) as SpectatorSegments : null;
                if (segments != null) segments.Restore();
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.guard.segments"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战分段状态强制恢复异常: " + DiagOnce.Describe(ex, "spectator.guard.segments"));
                }
            }

            try
            {
                ClearFlags(svc);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.guard.flags"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战标志强制清零异常: " + DiagOnce.Describe(ex, "spectator.guard.flags"));
                }
            }
        }

        private static void ClearFlags(SpectatorService svc)
        {
            // 不清 _leaving: 它是 LeaveToMainMenu 的重入保护, 由场景切换后的原版逻辑负责复位
            SetBool(svc, ref _armedField, "_armed", false);
            SetBool(svc, ref _worldHeldField, "_worldHeld", false);
            SetBool(svc, ref _attachedField, "_attached", false);
            SetBool(svc, ref _finalBoardShownField, "_finalBoardShown", false);
            SetInt(svc, ref _followSlotField, "_followSlot", -1);
            ClearActive(svc);
        }

        private static void SetBool(SpectatorService svc, ref FieldInfo cache, string name, bool value)
        {
            if (cache == null) cache = AccessTools.Field(typeof(SpectatorService), name);
            if (cache != null) cache.SetValue(svc, value);
        }

        private static void SetInt(SpectatorService svc, ref FieldInfo cache, string name, int value)
        {
            if (cache == null) cache = AccessTools.Field(typeof(SpectatorService), name);
            if (cache != null) cache.SetValue(svc, value);
        }

        private static void ClearActive(SpectatorService svc)
        {
            if (!_activeBackingLookedUp)
            {
                _activeBackingLookedUp = true;
                PropertyInfo prop = AccessTools.Property(typeof(SpectatorService), "Active");
                if (prop != null) _activeSetter = prop.GetSetMethod(true);
                if (_activeSetter == null)
                {
                    _activeBackingField = AccessTools.Field(typeof(SpectatorService), "<Active>k__BackingField");
                }
            }
            if (_activeSetter != null)
            {
                _activeSetter.Invoke(svc, new object[] { false });
            }
            else if (_activeBackingField != null)
            {
                _activeBackingField.SetValue(svc, false);
            }
        }
    }

    // 场景加载即清理: 覆盖同场景名重载时 RANKED 自己跳过 StopWatching 的缺口
    [HarmonyPatch(typeof(SceneManager), "Internal_SceneLoaded")]
    public static class SpectatorSceneLoadCleanupPatch
    {
        public static void Postfix(Scene __0)
        {
            try
            {
                string name = (__0.IsValid() && __0.name != null) ? __0.name : "";
                SpectatorStateGuard.OnSceneLoaded(name);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.guard.scenepatch"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战场景加载清理补丁异常: " + DiagOnce.Describe(ex, "spectator.guard.scenepatch"));
                }
            }
        }
    }

    // 退出观战两个出口都做强制 Restore: 原方法中途抛异常也能兜住
    [HarmonyPatch(typeof(SpectatorService), "StopWatching")]
    public static class SpectatorStopForceRestorePatch
    {
        public static Exception Finalizer(SpectatorService __instance, Exception __exception)
        {
            SpectatorStateGuard.ForceRestore(__instance, "stop-watching");
            return __exception;
        }
    }

    [HarmonyPatch(typeof(SpectatorService), "LeaveToMainMenu")]
    public static class SpectatorLeaveForceRestorePatch
    {
        public static Exception Finalizer(SpectatorService __instance, Exception __exception)
        {
            SpectatorStateGuard.ForceRestore(__instance, "leave-main-menu");
            return __exception;
        }
    }
}
