using System;
using System.Collections.Generic;
using HarmonyLib;
using Peak;
using RankedPeak.Seeds;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 受 RNG 影响但 RANKED 没做统一的事件补丁
    //
    // RANKED 只统一了风区/龙卷/昼夜, 雾沼的大幽灵 (GhostBallSpawner) 仍是各端本地 Random:
    //   Awake 里的首次延迟、每次刷新间隔、落点都是随机 -> 双方一边早一边晚
    // 这里用与 WeatherSync 相同的 Hash(seed, key) 接管这几处随机
    //
    // 只在有房间种子的排位房里生效, 参与者与观战者都算
    internal static class SeedSyncRandom
    {
        // 种子来源: 优先房间种子 (观战端也有), 拿不到再退回 RANKED 的 SeedService
        public static bool TryGetSeed(out int seed)
        {
            seed = 0;
            try
            {
                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race != null && race.Seed > 0)
                {
                    seed = race.Seed;
                    return true;
                }
            }
            catch { }

            try
            {
                SeedService svc = SeedService.Instance;
                if (svc != null && svc.TryGetSeed(out seed) && seed != 0) return true;
            }
            catch { }
            return false;
        }

        // 与 WeatherSync.ZoneKey 同构的稳定键: 物体名 + 取整坐标
        public static string ObjectKey(Component c)
        {
            if (c == null) return "?";
            Vector3 p = c.transform.position;
            return c.gameObject.name + "@" + Mathf.RoundToInt(p.x) + "," + Mathf.RoundToInt(p.y) + "," + Mathf.RoundToInt(p.z);
        }

        // 用可复现的 System.Random 取值, 不碰 UnityEngine.Random 的全局状态
        public static bool TryRoll(string key, int salt, out double value)
        {
            value = 0.0;
            int seed;
            if (!TryGetSeed(out seed)) return false;
            System.Random rng = new System.Random(WeatherSync.Hash(seed, key, salt));
            value = rng.NextDouble();
            return true;
        }
    }

    // 大幽灵刷新节奏
    //
    // 三处随机统一:
    //   Awake   首次延迟
    //   刷新后   下一次间隔与落点偏移 (按第几只做 salt)
    [HarmonyPatch(typeof(GhostBallSpawner))]
    public static class GhostBallSeedPatch
    {
        // 下一只的序号: 间隔与落点共用, 保证两端一致
        private static readonly Dictionary<GhostBallSpawner, int> NextIndex = new Dictionary<GhostBallSpawner, int>();

        // Prefix 记住原生重掷前的间隔, Postfix 用它判断"这一帧真的刷出来了"
        private static readonly Dictionary<GhostBallSpawner, float> PrevSpawnTime = new Dictionary<GhostBallSpawner, float>();

        private static AccessTools.FieldRef<GhostBallSpawner, float> _currentSpawnTime;

        [HarmonyPatch("Awake")]
        [HarmonyPostfix]
        public static void AwakePostfix(GhostBallSpawner __instance)
        {
            try
            {
                if (__instance == null) return;
                NextIndex[__instance] = 0;

                double r;
                if (!SeedSyncRandom.TryRoll(SeedSyncRandom.ObjectKey(__instance) + "|first", 0, out r)) return;

                Vector2 range = __instance.timeBetweenSpawns;
                CurrentSpawnTime(__instance) = Mathf.Lerp(range.x, range.y, (float)r);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("seedspawn.first"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 大幽灵首刷同步异常: " + DiagOnce.Describe(ex, "seedspawn.first"));
                }
            }
        }

        [HarmonyPatch("UpdateSpawning")]
        [HarmonyPrefix]
        public static void UpdateSpawningPrefix(GhostBallSpawner __instance)
        {
            try
            {
                if (__instance == null) return;
                PrevSpawnTime[__instance] = CurrentSpawnTime(__instance);
            }
            catch { }
        }

        // 原生在成功生成后会重掷 currentSpawnTime 并把 tick 归零;
        // 这里检测到那次重掷, 用种子值覆盖, 并推进序号
        [HarmonyPatch("UpdateSpawning")]
        [HarmonyPostfix]
        public static void UpdateSpawningPostfix(GhostBallSpawner __instance)
        {
            try
            {
                if (__instance == null) return;

                float prev;
                if (!PrevSpawnTime.TryGetValue(__instance, out prev)) return;
                if (Mathf.Approximately(prev, CurrentSpawnTime(__instance))) return;

                int index;
                if (!NextIndex.TryGetValue(__instance, out index)) index = 0;

                double r;
                if (SeedSyncRandom.TryRoll(SeedSyncRandom.ObjectKey(__instance) + "|interval", index, out r))
                {
                    Vector2 range = __instance.timeBetweenSpawns;
                    CurrentSpawnTime(__instance) = Mathf.Lerp(range.x, range.y, (float)r);
                }

                NextIndex[__instance] = index + 1;
            }
            catch (Exception ex)
            {
                // UpdateSpawning 每帧调用, 确定性异常必须一次性输出
                if (DiagOnce.First("seedspawn.interval"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 大幽灵刷新间隔同步异常: " + DiagOnce.Describe(ex, "seedspawn.interval"));
                }
            }
        }

        // 落点偏移: 把 insideUnitSphere 的随机换成种子决定的方向与半径
        [HarmonyPatch("GetSpawn")]
        [HarmonyPostfix]
        public static void GetSpawnPostfix(GhostBallSpawner __instance, Character target, ref Vector3 __result)
        {
            try
            {
                if (__instance == null || target == null) return;

                int index;
                if (!NextIndex.TryGetValue(__instance, out index)) index = 0;

                string key = SeedSyncRandom.ObjectKey(__instance) + "|pos";
                double rx, rz;
                if (!SeedSyncRandom.TryRoll(key, index * 2, out rx)) return;
                if (!SeedSyncRandom.TryRoll(key, index * 2 + 1, out rz)) return;

                // 圆周内均匀分布: 半径取 sqrt(rand) 才不会都挤在中心
                double radius = __instance.spawnOffsetRandomization * Math.Sqrt(rx);
                double angle = rz * Math.PI * 2.0;
                Vector3 offset = new Vector3(
                    (float)(Math.Cos(angle) * radius), 0f, (float)(Math.Sin(angle) * radius));

                __result = target.Center
                    + Vector3.forward * __instance.spawnOffset
                    + offset;
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("seedspawn.pos"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 大幽灵落点同步异常: " + DiagOnce.Describe(ex, "seedspawn.pos"));
                }
            }
        }

        private static ref float CurrentSpawnTime(GhostBallSpawner inst)
        {
            if (_currentSpawnTime == null) _currentSpawnTime = AccessTools.FieldRefAccess<GhostBallSpawner, float>("currentSpawnTime");
            return ref _currentSpawnTime(inst);
        }

        // 换图后旧 spawner 已销毁, 清字典避免悬挂引用
        public static void Forget()
        {
            NextIndex.Clear();
            PrevSpawnTime.Clear();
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
