using System;
using System.Collections.Generic;
using System.Reflection;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 进场资源快照
    //
    // 唯一能覆盖"改资源文件"这类模组的手段: 它们可能完全没有插件入口,
    // 也可能压根不打 Harmony 补丁, 因此 ModQuarantine 与插件名单都看不到它们。
    //
    // 只记录, 不阻断:
    //   ItemDatabase 的内容变化和"游戏版本更新"是同一个现象. 版本桶缺失时
    //   VanillaItemBaseline 会直接返回 Unavailable, 这里也就不会产生任何判定
    public static class ItemDatabaseSnapshot
    {
        // 一次快照最多记这么多名字, 防止异常局面撑爆日志
        private const int MaxLoggedNames = 40;

        // 导出基线用: 输出一段可直接粘贴进 vanilla-items.json 的 JSON 片段
        //
        // 压成单行: PcsrLog 每次调用只产生一条日志, 而 tail 窗口默认
        // 只显示含 [PeakCSR] 的行, 多行内容的后续行会被过滤器吃掉
        public static string ExportBucketJson()
        {
            try
            {
                List<string> names = ReadItemNames();
                if (names.Count == 0) return "";

                names.Sort(StringComparer.OrdinalIgnoreCase);
                string gameVersion = "";
                try { gameVersion = MapCatalog.GameVersion ?? ""; } catch { }
                gameVersion = VanillaItemBaseline.SanitizeGameVersion(gameVersion);
                if (string.IsNullOrEmpty(gameVersion)) gameVersion = "unknown";

                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.Append('"').Append(gameVersion).Append("\": {");
                sb.Append("\"count\": ").Append(names.Count).Append(", ");
                sb.Append("\"names\": [");
                for (int i = 0; i < names.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append('"').Append(names[i]).Append('"');
                }
                sb.Append("]}");
                return sb.ToString();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 导出原版道具基线失败: " + ex.Message);
                return "";
            }
        }

        // 进场时调用一次: 把当前版本的 ItemDatabase 内容对照基线
        //
        // 采样本身不产生任何判定副作用, 所以不受"是否 PCSR 排位视角"限制:
        // 基线导出是维护者动作, 判定结论只用于日志
        public static void CaptureOnce()
        {
            try
            {
                List<string> names = ReadItemNames();
                if (names.Count == 0)
                {
                    PcsrLog.LogInfo("[PeakCSR] 道具数据库快照: 场景内读不到 ItemDatabase, 跳过。");
                    return;
                }

                string gameVersion = "";
                try { gameVersion = MapCatalog.GameVersion ?? ""; } catch { }

                List<string> unknown;
                VanillaItemBaseline.Verdict v = VanillaItemBaseline.Check(gameVersion, names, out unknown);

                // 基线不可用 = 不做任何判定 (游戏刚更新 / 基线未随包更新)
                if (v == VanillaItemBaseline.Verdict.Unavailable)
                {
                    // 这里是基线维护的唯一入口: 版本桶缺失时把当前数据库原样导出,
                    // 维护者从日志抄进 shared/vanilla-items.json 即可
                    PcsrLog.LogInfo("[PeakCSR] 道具数据库快照: 版本 " + gameVersion
                        + " 无对应基线, 跳过判定 (本次共 " + names.Count + " 个道具)。");
                    string bucket = ExportBucketJson();
                    if (!string.IsNullOrEmpty(bucket))
                    {
                        // 单行输出: 粘贴进 shared/vanilla-items.json 的 buckets 内即可
                        PcsrLog.LogInfo("[PeakCSR] 原版道具基线导出 (单行, 直接粘进 buckets): " + bucket);
                    }
                    return;
                }

                if (v == VanillaItemBaseline.Verdict.Clean)
                {
                    PcsrLog.LogInfo("[PeakCSR] 道具数据库快照: " + names.Count + " 个道具全部命中基线。");
                    return;
                }

                // 有多余名字: 只留痕 (L0), 不进战报
                int shown = 0;
                List<string> log = new List<string>();
                for (int i = 0; i < unknown.Count && shown < MaxLoggedNames; i++, shown++)
                {
                    log.Add(unknown[i]);
                }
                PcsrLog.LogWarning("[PeakCSR] 道具数据库快照: 有 " + unknown.Count
                    + " 个名字不在基线中 (L0 观察, 不判定): "
                    + string.Join(", ", log.ToArray())
                    + (unknown.Count > shown ? " ..." : ""));
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 道具数据库快照失败 (不影响对局): " + ex.Message);
            }
        }

        // 读取 ItemDatabase 里全部 prefab 名
        private static List<string> ReadItemNames()
        {
            List<string> result = new List<string>();
            try
            {
                Type dbType = FindType("ItemDatabase");
                if (dbType == null) return result;

                // 优先读 itemLookup (Dictionary<ushort, Item>)
                FieldInfo lookup = dbType.GetField("itemLookup",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object instance = GetSingletonInstance(dbType);
                if (lookup != null && instance != null)
                {
                    object dict = lookup.GetValue(instance);
                    if (dict is System.Collections.IDictionary map && map.Count > 0)
                    {
                        foreach (object v in map.Values)
                        {
                            string n = ReadItemName(v);
                            if (n.Length > 0) result.Add(n);
                        }
                        if (result.Count > 0) return result;
                    }
                }

                // 兜底读 Objects (List<Item>), 两种布局在新旧版本间可能互换
                FieldInfo objects = dbType.GetField("Objects",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (objects != null && instance != null)
                {
                    object list = objects.GetValue(instance);
                    if (list is System.Collections.IEnumerable seq)
                    {
                        foreach (object item in seq)
                        {
                            string n = ReadItemName(item);
                            if (n.Length > 0) result.Add(n);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取道具数据库失败: " + ex.Message);
            }
            return result;
        }

        private static string ReadItemName(object item)
        {
            try
            {
                if (item == null) return "";
                // Item 是 MonoBehaviour: 优先取它挂载的 GameObject 名 (即 prefab 名)
                Component comp = item as Component;
                if (comp != null) return comp.gameObject != null ? (comp.gameObject.name ?? "") : "";
                UnityEngine.Object uo = item as UnityEngine.Object;
                return uo != null ? (uo.name ?? "") : "";
            }
            catch
            {
                return "";
            }
        }

        // 取 SingletonAsset<T>.Instance (静态属性)
        private static object GetSingletonInstance(Type dbType)
        {
            try
            {
                PropertyInfo p = dbType.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
                return p != null ? p.GetValue(null) : null;
            }
            catch
            {
                return null;
            }
        }

        private static Type FindType(string name)
        {
            try
            {
                Assembly game = typeof(Character).Assembly;
                return game.GetType(name, false);
            }
            catch
            {
                return null;
            }
        }
    }

    // 进场触发: 只要进了任意 Level_* 场景就采样一次
    // 采样本身是纯只读, 不产生任何判定副作用, 因此放宽到"任何对局场景"是安全的
    //
    // 真正的判定门槛留在 CaptureOnce 里: 只有 IsRacerView() 为真才做基线比对
    public static class ItemDatabaseSnapshotDriver
    {
        private static bool _capturedThisMatch;
        private static float _nextAttempt = -1f;
        private static string _lastSceneName = "";

        // 场景轮询间隔
        private const float ScenePollSeconds = 0.25f;
        private static float _nextScenePoll = -1f;

        // 由 Plugin.Update 驱动
        public static void Tick()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextScenePoll) return;
                _nextScenePoll = now + ScenePollSeconds;

                UnityEngine.SceneManagement.Scene scene =
                    UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                string sceneName = (scene.IsValid() && scene.name != null) ? scene.name : "";

                // 离开对局场景 (回主菜单/机场) 就允许下次重新采样
                bool inLevel = sceneName.StartsWith("Level_", StringComparison.Ordinal);
                if (!inLevel)
                {
                    if (_capturedThisMatch) Reset();
                    _lastSceneName = sceneName;
                    return;
                }

                // 换了另一张关卡图 (换图重开): 也要重新采样
                if (_capturedThisMatch && sceneName != _lastSceneName)
                {
                    Reset();
                }
                _lastSceneName = sceneName;

                if (_capturedThisMatch) return;

                // 延迟 1 秒: 等场景内的生成器把 ItemDatabase 引用全部就位
                if (_nextAttempt < 0f)
                {
                    _nextAttempt = Time.realtimeSinceStartup + 1f;
                    return;
                }
                if (Time.realtimeSinceStartup < _nextAttempt) return;

                _capturedThisMatch = true;
                ItemDatabaseSnapshot.CaptureOnce();
            }
            catch
            {
            }
        }

        // 离局后允许下一局重新采样
        public static void Reset()
        {
            _capturedThisMatch = false;
            _nextAttempt = -1f;
            ItemSpawnAudit.Reset();
        }
    }
}
