using System;
using System.Collections.Generic;
using UnityEngine;

namespace PeakCSR
{
    // 按钮连点冷却
    //
    // 用法: 在 onClick 回调最前面判一次, 返回 false 就直接 return
    //   if (!ClickGuard.Allow("board.refresh", 3f)) return;
    //
    // 键按"逻辑动作"命名而不是按按钮对象, 这样同一个动作在多个入口出现时能共享冷却
    public static class ClickGuard
    {
        // 冷却表: 键 -> 上次放行的 realtimeSinceStartup
        private static readonly Dictionary<string, float> LastAllowedAt =
            new Dictionary<string, float>(StringComparer.Ordinal);

        // 键数量上限: 普通玩家不会触发, 防的是"动态键名"把表撑爆
        private const int MaxKeys = 256;

        // 返回 true 表示本次点击放行, 并记录时刻; 冷却窗口内重复调用返回 false
        public static bool Allow(string key, float cooldownSeconds)
        {
            if (string.IsNullOrEmpty(key)) return true;
            if (cooldownSeconds <= 0f) return true;

            float now = Time.realtimeSinceStartup;
            float last;
            if (LastAllowedAt.TryGetValue(key, out last) && now - last < cooldownSeconds)
            {
                return false;
            }

            LastAllowedAt[key] = now;
            TrimIfNeeded(now);
            return true;
        }

        // 带参数的键: 用于"同一类操作针对不同目标"的场景 (例如点不同玩家的榜单行)
        // 传入不同 target 时各自独立计冷却
        public static bool Allow(string key, string target, float cooldownSeconds)
        {
            if (string.IsNullOrEmpty(target)) return Allow(key, cooldownSeconds);
            return Allow(key + "|" + target, cooldownSeconds);
        }

        // 清掉某个键的冷却: 用于"操作真的完成/失败后立刻允许重试"的场景
        public static void Reset(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            LastAllowedAt.Remove(key);
        }

        // 表太大时清掉已经过期的键, 仍然过多就整体清空 (代价只是多放行一次)
        private static void TrimIfNeeded(float now)
        {
            if (LastAllowedAt.Count <= MaxKeys) return;

            List<string> expired = null;
            foreach (KeyValuePair<string, float> kv in LastAllowedAt)
            {
                // 最长的冷却也就几十秒, 用 60s 作为统一的过期判据
                if (now - kv.Value < 60f) continue;
                if (expired == null) expired = new List<string>();
                expired.Add(kv.Key);
            }

            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    LastAllowedAt.Remove(expired[i]);
                }
            }
            if (LastAllowedAt.Count > MaxKeys) LastAllowedAt.Clear();
        }
    }
}
