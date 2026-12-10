using System;
using System.Collections.Generic;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Seeds;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 观战端的天气/光照时钟
    //
    // 这里给观战态补一条只读时钟: 种子取房间种子, 秒数取 Live 流里领先者的已跑时长,
    // 再用本地实时做平滑, 避免 10Hz 采样直接驱动造成抖动
    internal static class SpectatorClock
    {
        private static long _anchorMs = -1;
        private static float _anchorAt;
        private static int _anchorSeed;
        private static string _anchorRoom;

        public static bool TryGet(out int seed, out float seconds)
        {
            seed = 0;
            seconds = 0f;

            if (!PcsrLiveRaceGate.IsWatchingOthers()) return false;

            RaceInfo race = PcsrLiveRaceGate.CurrentRace;
            if (race == null) return false;
            if (race.Seed <= 0) return false;

            long peerMs = LeadingTimeMs();
            if (peerMs < 0) return false;

            string room = race.InviteCode ?? "";

            if (_anchorMs < 0
                || race.Seed != _anchorSeed
                || !string.Equals(room, _anchorRoom, StringComparison.Ordinal)
                || peerMs < _anchorMs)
            {
                // 换房/换种子/时钟回退: 直接重锚
                _anchorMs = peerMs;
                _anchorAt = Time.realtimeSinceStartup;
                _anchorSeed = race.Seed;
                _anchorRoom = room;
            }
            else if (peerMs - _anchorMs > 600)
            {
                // 落后超过 0.6 秒才重锚 (掉线重连/长时间未收包), 小偏差留给平滑吞掉
                _anchorMs = peerMs;
                _anchorAt = Time.realtimeSinceStartup;
            }

            float elapsed = Time.realtimeSinceStartup - _anchorAt;
            seconds = Mathf.Max(0f, _anchorMs / 1000f + elapsed);
            seed = race.Seed;
            return true;
        }

        // Live 流里所有 peer 的最大已跑时长; 没有任何 peer 数据时返回 -1
        private static long LeadingTimeMs()
        {
            RaceLiveConnection conn = RaceLiveConnection.Instance;
            if (conn == null) return -1L;

            IReadOnlyDictionary<byte, LiveState> peers = conn.Peers;
            if (peers == null) return -1L;

            long best = -1L;
            foreach (KeyValuePair<byte, LiveState> pair in peers)
            {
                LiveState st = pair.Value;
                if (st == null) continue;
                long ms = st.TimeMs;
                if (ms > best) best = ms;
            }
            return best;
        }
    }

    // 观战态接管 WeatherSync 的时钟来源, 参赛端完全不受影响
    //
    // 用 return false 短路原方法
    [HarmonyPatch(typeof(WeatherSync), "TryGetClock")]
    public static class SpectatorWeatherClockPatch
    {
        public static bool Prefix(ref int seed, ref float seconds, ref bool __result)
        {
            try
            {
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return true;
                int s;
                float sec;
                if (!SpectatorClock.TryGet(out s, out sec)) return true;
                seed = s;
                seconds = sec;
                __result = true;
                return false;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.clock"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战时钟覆盖异常: " + DiagOnce.Describe(ex, "spectator.clock"));
                }
                return true;
            }
        }
    }

    // 观战端不自己生成龙卷: 选手生成的龙卷是 Photon 物体, 会同步过来
    [HarmonyPatch(typeof(WeatherSync), "DriveSpawner")]
    public static class SpectatorTornadoSuppressPatch
    {
        public static bool Prefix(ref bool __result)
        {
            try
            {
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return true;
                __result = true;
                return false;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.tornado"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战龙卷抑制异常: " + DiagOnce.Describe(ex, "spectator.tornado"));
                }
                return true;
            }
        }
    }

    // 观战端风区: 用同一套种子计划本地驱动, 但绝不发 RPC
    //
    // WeatherSync.DriveZone 里的 RPCA_ToggleWind 会广播给房内所有人,
    // 观战者调用会把观战端的相位灌回选手端, 所以只能直接写本地字段
    [HarmonyPatch(typeof(WeatherSync), "DriveZone")]
    public static class SpectatorWindZonePatch
    {
        private sealed class Phase
        {
            public float Start;
            public float End;
            public bool Active;
            public Vector3 Direction;
        }

        private sealed class ZonePlan
        {
            public int Seed;
            public readonly List<Phase> Phases = new List<Phase>();
            public System.Random Random;
        }

        private static readonly Dictionary<WindChillZone, ZonePlan> Plans = new Dictionary<WindChillZone, ZonePlan>();
        private static int _planSeed = int.MinValue;

        private static AccessTools.FieldRef<WindChillZone, bool> _windActive;
        private static AccessTools.FieldRef<WindChillZone, Vector3> _windDirection;
        private static AccessTools.FieldRef<WindChillZone, float> _untilSwitch;
        private static AccessTools.FieldRef<WindChillZone, float> _timeUntilNextWind;

        // 字段绑定失败是确定性事实 (游戏版本不符 / 字段改名), 绑定一次就够
        // 绑定失败后本补丁整体退出, 把风区驱动交还 RANKED 原实现
        private static bool _refsBroken;

        public static bool Prefix(WindChillZone __instance, ref bool __result)
        {
            try
            {
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return true;

                // 无论时钟是否就绪都不让 RANKED 的 DriveZone 跑:
                // 它会发 RPC, 观战端不能往选手端写相位
                __result = true;

                // 场景正在卸载时 zone 已被销毁, 此时任何字段访问都会抛, 直接放行
                if (__instance == null) return true;

                // 字段绑定失败过就不再插手
                if (!EnsureRefs()) return true;

                int seed;
                float seconds;
                if (!SpectatorClock.TryGet(out seed, out seconds)) return false;

                ZonePlan plan = Plan(__instance, seed);
                if (plan == null) return false;
                Extend(__instance, plan, seconds);
                if (plan.Phases.Count == 0) return false;

                Phase phase = plan.Phases[plan.Phases.Count - 1];
                for (int i = 0; i < plan.Phases.Count; i++)
                {
                    if (seconds < plan.Phases[i].End)
                    {
                        phase = plan.Phases[i];
                        break;
                    }
                }

                WindActive(__instance) = phase.Active;
                WindDirection(__instance) = phase.Direction;
                UntilSwitch(__instance) = Mathf.Max(0.01f, phase.End - seconds);
                TimeUntilNextWind(__instance) = Mathf.Max(0.01f, phase.End - phase.Start);
                return false;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.wind"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战风区驱动异常: " + DiagOnce.Describe(ex, "spectator.wind"));
                }
                return true;
            }
        }

        // 四个只读/只写字段引用一次性解析, 失败即封盘
        private static bool EnsureRefs()
        {
            if (_refsBroken) return false;
            if (_windActive != null && _windDirection != null && _untilSwitch != null && _timeUntilNextWind != null)
            {
                return true;
            }
            try
            {
                // windActive 是 public, currentWindDirection 是 internal,
                // untilSwitch / timeUntilNextWind 是 private, 都必须按名称反射取
                if (_windActive == null) _windActive = AccessTools.FieldRefAccess<WindChillZone, bool>("windActive");
                if (_windDirection == null) _windDirection = AccessTools.FieldRefAccess<WindChillZone, Vector3>("currentWindDirection");
                if (_untilSwitch == null) _untilSwitch = AccessTools.FieldRefAccess<WindChillZone, float>("untilSwitch");
                if (_timeUntilNextWind == null) _timeUntilNextWind = AccessTools.FieldRefAccess<WindChillZone, float>("timeUntilNextWind");
            }
            catch (Exception ex)
            {
                MarkRefsBroken(ex);
                return false;
            }
            if (_windActive == null || _windDirection == null || _untilSwitch == null || _timeUntilNextWind == null)
            {
                MarkRefsBroken(null);
                return false;
            }
            return true;
        }

        private static void MarkRefsBroken(Exception ex)
        {
            if (_refsBroken) return;
            _refsBroken = true;
            // 绑定失败后彻底退出本地驱动: 让 DriveZone 走 RANKED 原实现,
            // 观战端至少不会卡住风区时钟 (代价是可能多发一条 RPC, 由上层观战抑制兜住)
            string detail = ex != null ? (" " + DiagOnce.Describe(ex, "spectator.wind.refs")) : "";
            PcsrLog.LogWarning("[PeakCSR] 观战风区字段绑定失败, 本次运行不再本地驱动风区"
                + " (已回退给 RANKED 原实现)" + detail);
        }

        private static ZonePlan Plan(WindChillZone zone, int seed)
        {
            // 换图换种子: 旧图的 zone 已经销毁, 直接整表清掉避免悬挂引用
            if (seed != _planSeed)
            {
                _planSeed = seed;
                Plans.Clear();
            }

            ZonePlan plan;
            if (Plans.TryGetValue(zone, out plan) && plan != null && plan.Seed == seed) return plan;

            plan = new ZonePlan
            {
                Seed = seed,
                Random = new System.Random(WeatherSync.Hash(seed, "wind|" + SceneKey(zone)))
            };
            Plans[zone] = plan;
            return plan;
        }

        private static void Extend(WindChillZone zone, ZonePlan plan, float t)
        {
            int guard = 0;
            while ((plan.Phases.Count == 0 || plan.Phases[plan.Phases.Count - 1].End <= t) && guard++ < 10000)
            {
                Phase last = plan.Phases.Count > 0 ? plan.Phases[plan.Phases.Count - 1] : null;
                bool active = last == null || !last.Active;
                Vector2 range = active ? zone.windTimeRangeOn : zone.windTimeRangeOff;
                float dur = Mathf.Max(1f, Mathf.Lerp(range.x, range.y, (float)plan.Random.NextDouble()));
                Vector3 dir = Vector3.Lerp(
                    Vector3.right * (plan.Random.NextDouble() > 0.5 ? 1f : -1f),
                    Vector3.forward, 0.2f).normalized;
                float start = last != null ? last.End : 0f;
                plan.Phases.Add(new Phase
                {
                    Start = start,
                    End = start + dur,
                    Active = active,
                    Direction = dir
                });
            }
        }

        // 与 WeatherSync.ZoneKey 同构: 名字 + 取整坐标, 保证两端算出同一个计划
        private static string SceneKey(Component zone)
        {
            Vector3 p = zone.transform.position;
            return zone.gameObject.name + "@" + Mathf.RoundToInt(p.x) + "," + Mathf.RoundToInt(p.y) + "," + Mathf.RoundToInt(p.z);
        }

        private static ref bool WindActive(WindChillZone zone)
        {
            return ref _windActive(zone);
        }

        private static ref Vector3 WindDirection(WindChillZone zone)
        {
            return ref _windDirection(zone);
        }

        private static ref float UntilSwitch(WindChillZone zone)
        {
            return ref _untilSwitch(zone);
        }

        private static ref float TimeUntilNextWind(WindChillZone zone)
        {
            return ref _timeUntilNextWind(zone);
        }

        // 换图时旧 zone 已销毁, 整表清掉: 销毁的 Unity 对象做字典键会留下悬挂条目
        public static void Forget()
        {
            Plans.Clear();
            _planSeed = int.MinValue;
        }

        [HarmonyPatch(typeof(UnityEngine.SceneManagement.SceneManager), "Internal_SceneLoaded")]
        public static class SceneResetPatch
        {
            public static void Postfix()
            {
                Forget();
            }
        }
    }
}
