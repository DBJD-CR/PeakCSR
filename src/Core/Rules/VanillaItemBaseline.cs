using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PeakCSR
{
    // 原版道具基线 (纯数据 + 纯判定, 不碰 Unity)
    //
    // 基线按 gameVersion 分桶。查不到当前版本的桶时一律"不判定"
    public static class VanillaItemBaseline
    {
        // 基线文件相对插件目录的位置 (与 rating-rules.json 同级)
        private const string FileName = "vanilla-items.json";

        // 判定结论三态
        public enum Verdict
        {
            // 基线不可用 (文件缺失/版本桶缺失/解析失败): 不下结论
            Unavailable,
            // 全部命中基线
            Clean,
            // 出现基线之外的名字
            Suspicious
        }

        private static bool _loaded;
        private static string _loadedPath = "";
        // gameVersion -> 该版本的原版 prefab 名集合
        private static readonly Dictionary<string, HashSet<string>> _buckets =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        // 已解析但判定为可疑的名字缓存: 同一个名字只报一次, 避免刷爆日志与上报
        private static readonly HashSet<string> _reportedNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 嵌入资源名 (必须与 csproj 里的 LogicalName 一致)
        public const string EmbeddedResourceName = "PeakCSR.vanilla-items.json";

        // 探不到基线后的重试间隔
        private const int RetryIntervalMs = 5000;
        private static long _lastAttemptTicks;
        private static bool _missingLogged;

        // 加载基线。多次调用只做一次
        //
        // 三级回退:
        //   1) 磁盘文件 (可编辑, 维护者手改优先)
        //   2) DLL 内嵌副本 (随包必达, 与 rating-rules.json 同一套做法)
        //   3) 均不可用 -> 不判定, 只报一次
        public static void EnsureLoaded(string pluginDirOrFilePath)
        {
            if (_loaded) return;

            long now = Environment.TickCount;
            if (_lastAttemptTicks != 0 && now - _lastAttemptTicks < RetryIntervalMs) return;
            _lastAttemptTicks = now;

            string diskPath = ResolveDiskPath(pluginDirOrFilePath);
            _loadedPath = diskPath ?? "";

            if (!string.IsNullOrEmpty(diskPath) && File.Exists(diskPath))
            {
                try
                {
                    if (TryParse(File.ReadAllText(diskPath), diskPath)) return;
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 原版道具基线读取失败 (" + diskPath + "): " + ex.Message);
                }
            }

            if (TryParseEmbedded()) return;

            if (!_missingLogged)
            {
                _missingLogged = true;
                PcsrLog.LogWarning("[PeakCSR] 原版道具基线在磁盘与内嵌资源中均不可用 ("
                    + (string.IsNullOrEmpty(_loadedPath) ? "?" : _loadedPath)
                    + "), 道具校验将不产生任何判定。请重装本模组版本。");
            }
        }

        // 传目录就按约定文件名拼; 传文件就直接用
        public static string ResolveDiskPath(string pathOrDir)
        {
            if (string.IsNullOrEmpty(pathOrDir)) return "";
            try
            {
                if (Directory.Exists(pathOrDir)) return Path.Combine(pathOrDir, FileName);
            }
            catch
            {
            }
            return pathOrDir;
        }

        private static bool TryParseEmbedded()
        {
            try
            {
                System.Reflection.Assembly asm = typeof(VanillaItemBaseline).Assembly;
                using (Stream stream = asm.GetManifestResourceStream(EmbeddedResourceName))
                {
                    if (stream == null) return false;
                    using (StreamReader reader = new StreamReader(stream))
                    {
                        return TryParse(reader.ReadToEnd(), "内嵌资源");
                    }
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取内嵌道具基线失败: " + ex.Message);
                return false;
            }
        }

        // 解析一份基线文本; source 只用于日志溯源
        private static bool TryParse(string text, string source)
        {
            _buckets.Clear();
            try
            {
                JObject root = JObject.Parse(text);
                // 支持两种形态: { "buckets": { "0.9.0": { "names": [...] } } }
                // 以及单桶 { "gameVersion": "0.9.0", "names": [...] }
                JObject buckets = root["buckets"] as JObject;
                if (buckets != null)
                {
                    foreach (KeyValuePair<string, JToken> kv in buckets)
                    {
                        HashSet<string> set = ReadNames(kv.Value as JObject);
                        if (set != null && set.Count > 0)
                        {
                            // 桶名统一清洗: 手工填进去的脏 key 也能正确命中
                            string key = SanitizeGameVersion(kv.Key);
                            if (string.IsNullOrEmpty(key)) key = kv.Key;
                            _buckets[key] = set;
                        }
                    }
                }
                else
                {
                    string version = (string)root["gameVersion"];
                    HashSet<string> set = ReadNames(root);
                    if (!string.IsNullOrEmpty(version) && set != null && set.Count > 0)
                    {
                        string key = SanitizeGameVersion(version);
                        if (string.IsNullOrEmpty(key)) key = version;
                        _buckets[key] = set;
                    }
                }
            }
            catch (Exception ex)
            {
                // 解析失败等同于没有基线: 只记录, 不影响对局
                PcsrLog.LogWarning("[PeakCSR] 原版道具基线解析失败 (" + source + "), 道具校验不产生判定: " + ex.Message);
                _buckets.Clear();
                return false;
            }

            if (_buckets.Count == 0)
            {
                PcsrLog.LogInfo("[PeakCSR] 原版道具基线文件存在, 但还没有任何版本桶"
                    + " (道具校验暂不判定, 进对局后会自动导出可粘贴的桶)。来源=" + source);
                return false;
            }

            _loaded = true;
            _loadedPath = source;
            PcsrLog.LogInfo("[PeakCSR] 原版道具基线已加载: " + _buckets.Count + " 个版本桶 ["
                + string.Join(", ", new List<string>(_buckets.Keys).ToArray()) + "] 来源=" + source);
            return true;
        }

        private static HashSet<string> ReadNames(JObject bucket)
        {
            if (bucket == null) return null;
            JArray names = bucket["names"] as JArray;
            if (names == null) return null;
            HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < names.Count; i++)
            {
                string n = (string)names[i];
                if (!string.IsNullOrEmpty(n)) set.Add(n.Trim());
            }
            return set;
        }

        // 版本号清洗
        //
        // PEAK 的 Application.version 会被启动参数污染: 带 --logFile 之类
        // 参数启动时会拿到 "3.1.0--logFile" 这种串。直接当基线 key 用会导致
        // 每次启动参数不同就匹配不上, 基线永远失效。
        // 这里只取开头符合 数字[.数字[.数字]] 的部分
        public static string SanitizeGameVersion(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.Trim();

            int end = 0;
            int dots = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '0' && c <= '9')
                {
                    end = i + 1;
                    continue;
                }
                if (c == '.' && dots < 2)
                {
                    dots++;
                    end = i + 1;
                    continue;
                }
                break;
            }

            // 去掉尾部的点 ("3.1." -> "3.1")
            while (end > 0 && s[end - 1] == '.') end--;
            // 完全不是版本号: 原样返回, 让上层按"无桶"处理
            if (end == 0) return s;
            return s.Substring(0, end);
        }

        // 判定一批实际生成出来的道具名
        //
        // gameVersion: 当前游戏版本 (取 MapCatalog.GameVersion), 内部先清洗
        // 返回 Unavailable 表示"没有对应版本的基线", 调用方必须就此打住
        public static Verdict Check(string gameVersion, IEnumerable<string> itemNames,
            out List<string> unknown)
        {
            unknown = new List<string>();
            if (string.IsNullOrEmpty(gameVersion)) return Verdict.Unavailable;

            string key = SanitizeGameVersion(gameVersion);
            HashSet<string> set;
            if (string.IsNullOrEmpty(key) || !_buckets.TryGetValue(key, out set))
            {
                // 容错: 历史基线可能按脏版本号存过, 再试一次原始值
                if (!_buckets.TryGetValue(gameVersion.Trim(), out set)) return Verdict.Unavailable;
            }
            if (set == null || set.Count == 0) return Verdict.Unavailable;
            if (itemNames == null) return Verdict.Clean;

            bool suspicious = false;
            foreach (string raw in itemNames)
            {
                string name = Normalize(raw);
                if (name.Length == 0) continue;
                if (set.Contains(name)) continue;
                suspicious = true;
                unknown.Add(name);
            }
            return suspicious ? Verdict.Suspicious : Verdict.Clean;
        }

        // 名字清洗: 去掉 Unity 的 (Clone) 后缀与首尾空白
        // 不用 string 直比是为了兼容实例化后 Unity 自动加的后缀
        public static string Normalize(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            string s = name.Trim();
            const string clone = "(Clone)";
            if (s.EndsWith(clone, StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(0, s.Length - clone.Length).Trim();
            }
            return s;
        }

        // 去重上报: 同一个未知名只返回一次 true
        // 保证日志与战报不会被同一个名字刷爆
        public static bool MarkReported(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return _reportedNames.Add(name);
        }

        public static void ResetReported()
        {
            _reportedNames.Clear();
        }

        // 当前是否有任何可用基线 (供诊断面板展示)
        public static bool HasAnyBucket { get { return _buckets.Count > 0; } }
    }
}
