using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace PeakCSR
{
    // 开赛冷知识词库
    //
    // 数据来源两级, 后者覆盖前者:
    //   1. DLL 内嵌的 assets/tips/vanilla-tips.txt (随版本发布的默认词库)
    //   2. config/PeakCSR/vanilla-tips.txt (玩家可直接编辑, 存在即生效)
    //
    // 行格式 (坏行跳过不中断, 只记 warning):
    //   普通一行                          -> 一条文案
    //   # 或 // 开头                      -> 注释
    //   [分类名]                          -> 分类标签
    //   新手:: / 进阶:: / 资深:: / 彩蛋::  -> 受众前缀, 解析时剥掉
    //   ! 开头                            -> 该条禁用
    //   行尾两空格 + //                    -> 行尾注释, 解析时剥掉
    public static class VanillaTipCatalog
    {
        public const string ResourceName = "PeakCSR.vanilla-tips.txt";
        public const string ConfigFileName = "vanilla-tips.txt";

        private static readonly List<Tip> _tips = new List<Tip>();
        private static bool _loaded;

        // 单条文案上限: 聊天浮层 8 行可见, 中文约 28 字/行,
        // 超过该长度会把开赛播报挤出可视区
        private const int MaxBodyLength = 240;

        // 受众前缀, 只作为元数据, 不进入播报正文
        private static readonly string[] AudiencePrefixes =
        {
            "新手::", "进阶::", "资深::", "彩蛋::"
        };

        private struct Tip
        {
            public string Body;
            public string Category;
            public string Audience;
        }

        public static int Count
        {
            get { return _tips.Count; }
        }

        // 幂等加载: 第一次访问时读盘, 之后走缓存
        public static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;

            // 内嵌词库是每个版本随 DLL 走的基准值
            string embedded = TryReadEmbedded();

            // 没有玩家的 config 副本: 释放一份出来供编辑
            if (embedded != null && !File.Exists(SafeResolveConfigPath()))
            {
                WriteConfigCopy(embedded);
            }

            // config 副本存在就用它 (玩家的修改优先), 但解析结果为空时必须回退内嵌,
            // 否则玩家改坏格式/清空文件就会彻底没有 tips, 且看起来像模组坏了
            string fromConfig = TryReadConfigFile();
            if (fromConfig != null)
            {
                int before = _tips.Count;
                Parse(fromConfig);
                if (_tips.Count > 0)
                {
                    PcsrLog.LogInfo("[PeakCSR] 使用玩家的冷知识词库: " + PcsrDataPaths.Resolve(ConfigFileName));
                    return;
                }
                // 回退内嵌前先清掉可能残留的部分解析结果, 避免两份混在一起
                _tips.Clear();
                PcsrLog.LogWarning("[PeakCSR] config 冷知识词库解析后没有任何可用条目 ("
                    + before + " 条), 已回退到内嵌默认词库。请检查文件格式。");
            }

            if (embedded == null)
            {
                PcsrLog.LogWarning("[PeakCSR] 未能加载冷知识词库 (内嵌资源缺失), 本局不播报 tips。");
                return;
            }

            Parse(embedded);
        }

        private static string SafeResolveConfigPath()
        {
            try { return PcsrDataPaths.Resolve(ConfigFileName); }
            catch { return ""; }
        }

        // 强制重新加载 (改完词库不必重启游戏, 下一个对局即生效)
        public static void Reload()
        {
            _tips.Clear();
            _loaded = false;
            EnsureLoaded();
            PcsrLog.LogInfo("[PeakCSR] 冷知识词库已重新加载, 可用条目 " + _tips.Count + " 条。");
        }

        // 按稳定种子取一条
        public static bool TryPick(string sessionKey, out string body)
        {
            body = null;
            EnsureLoaded();
            if (_tips.Count == 0) return false;

            int index = (int)(StableHash(sessionKey) % (uint)_tips.Count);
            body = _tips[index].Body;
            return !string.IsNullOrEmpty(body);
        }

        private static uint StableHash(string text)
        {
            // FNV-1a 32 位: 跨进程/跨平台结果一致, 足够做选条
            //
            // 关键: 按 UTF-8 字节而不是 UTF-16 码元哈希
            unchecked
            {
                uint hash = 2166136261u;
                if (!string.IsNullOrEmpty(text))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(text);
                    for (int i = 0; i < bytes.Length; i++)
                    {
                        hash ^= bytes[i];
                        hash *= 16777619u;
                    }
                }
                return hash;
            }
        }

        private static string TryReadConfigFile()
        {
            try
            {
                string path = PcsrDataPaths.Resolve(ConfigFileName);
                if (!File.Exists(path)) return null;
                string text = File.ReadAllText(path, Encoding.UTF8);
                return string.IsNullOrEmpty(text) ? null : text;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取冷知识词库失败, 改用内嵌默认值: " + ex.Message);
                return null;
            }
        }

        private static string TryReadEmbedded()
        {
            try
            {
                Assembly asm = typeof(VanillaTipCatalog).Assembly;
                using (Stream stream = asm.GetManifestResourceStream(ResourceName))
                {
                    if (stream == null) return null;
                    using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        return reader.ReadToEnd();
                    }
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取内嵌冷知识词库失败: " + ex.Message);
                return null;
            }
        }

        private static void WriteConfigCopy(string text)
        {
            try
            {
                string path = PcsrDataPaths.PrepareSave(ConfigFileName);
                if (File.Exists(path)) return;
                File.WriteAllText(path, text, new UTF8Encoding(false));
                PcsrLog.LogInfo("[PeakCSR] 已释放可编辑的冷知识词库: " + path);
            }
            catch (Exception ex)
            {
                // 释放失败不影响播报: 内嵌内容已经在内存里了
                PcsrLog.LogWarning("[PeakCSR] 释放冷知识词库到 config 失败: " + ex.Message);
            }
        }

        private static void Parse(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            string currentCategory = "";
            int disabled = 0;
            int skipped = 0;

            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                if (raw == null) continue;
                string line = raw.Trim();
                if (line.Length == 0) continue;

                // 整行注释: # 开头或 // 开头
                if (line[0] == '#' || line.StartsWith("//", StringComparison.Ordinal)) continue;

                // 分类标签
                if (line[0] == '[' && line[line.Length - 1] == ']')
                {
                    currentCategory = line.Substring(1, line.Length - 2).Trim();
                    continue;
                }

                // 禁用条目: 剥掉 ! 后仍然解析, 只是不入库
                bool isDisabled = false;
                if (line[0] == '!')
                {
                    isDisabled = true;
                    line = line.Substring(1).TrimStart();
                    if (line.Length == 0) { disabled++; continue; }
                }

                // 剥掉行尾 "  //备注"
                int commentAt = line.IndexOf("  //", StringComparison.Ordinal);
                if (commentAt >= 0) line = line.Substring(0, commentAt).TrimEnd();
                if (line.Length == 0) { skipped++; continue; }

                // 剥掉受众前缀
                string audience = "";
                for (int p = 0; p < AudiencePrefixes.Length; p++)
                {
                    if (line.StartsWith(AudiencePrefixes[p], StringComparison.Ordinal))
                    {
                        audience = AudiencePrefixes[p].Substring(0, AudiencePrefixes[p].Length - 2);
                        line = line.Substring(AudiencePrefixes[p].Length).Trim();
                        break;
                    }
                }
                if (line.Length == 0) { skipped++; continue; }

                // 正文安全校验: 竖线是 PCSR 协议分隔符, 混进来会污染识别;
                // 协议前缀则会被 ChatProtocolFilterPatch 当协议包吞掉
                if (line.IndexOf('|') >= 0
                    || line.IndexOf(PcsrProtocol.PacketPrefix, StringComparison.Ordinal) >= 0)
                {
                    PcsrLog.LogWarning("[PeakCSR] 冷知识词库第 " + (i + 1) + " 行含非法字符, 已跳过。");
                    skipped++;
                    continue;
                }

                if (line.Length > MaxBodyLength)
                {
                    PcsrLog.LogWarning("[PeakCSR] 冷知识词库第 " + (i + 1) + " 行过长 (" + line.Length
                        + " 字), 已跳过。");
                    skipped++;
                    continue;
                }

                if (isDisabled) { disabled++; continue; }

                _tips.Add(new Tip
                {
                    Body = line,
                    Category = currentCategory,
                    Audience = audience
                });
            }

            PcsrLog.LogInfo("[PeakCSR] 冷知识词库加载完成: 可用 " + _tips.Count
                + " 条, 禁用 " + disabled + " 条, 跳过 " + skipped + " 条。");
        }
    }
}
