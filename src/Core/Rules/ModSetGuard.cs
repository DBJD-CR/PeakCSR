using System;
using System.Collections.Generic;
using RankedPeak.Services;

namespace PeakCSR
{
    // 白名单可用性三态: 决定"能不能下结论"
    //
    // 白名单由 ModAllowlistStore 自持 (内置保底 + 在线更新), 正常启动即就绪;
    // 保留 Loaded/NeverLoaded 区分作为防御性兜底
    public enum ModAllowlistState
    {
        // 从未成功拉到过: 无权判定, 一律放行
        NeverLoaded,
        // 拉到过至少一次: 可以判定 (用过期的旧值也比不判强)
        Loaded
    }

    // 一条违规记录: GUID 用于判定, Name/Version 用于给玩家看
    public sealed class ModViolation
    {
        public string Guid = "";
        public string Name = "";
        public string Version = "";

        public override string ToString()
        {
            if (string.IsNullOrEmpty(Name)) return Guid;
            return Name + " (" + Guid + ")";
        }
    }

    // 模组集校验纯逻辑 (无状态, 同输入必同输出, 不碰 Unity)
    //
    // 判据: 已加载集合 - 允许集合 - 自身/宿主 = 违规集合
    // 只回答"要不要拦", 不负责收集数据也不负责提示文案
    public static class ModSetGuard
    {
        // RANKED 本体: ModQuarantine.Engage 里显式跳过它, 这里必须同样跳过,
        // 否则 IsAllowed 一旦没包含它就会把自己宿主判成违规
        public const string RankedGuid = "com.rankedpeak.mod";

        // 核心判定
        //
        // loaded:        当前进程内实际加载的插件
        // isAllowed:     白名单查询 (通常就是 ModAllowlistService.IsAllowed)
        // state:         白名单可用性三态
        // selfGuid:      PCSR 自身 GUID, 永远不会在自己的检查里违规
        // selfAsRoot:    是否把 PCSR 自己也算进"宿主豁免" (练习/调试时为 true)
        //
        // 返回 true 表示"可以下结论"; violations 可能为空 (全部合规)
        // 返回 false 表示"数据不足, 不应判定"
        public static bool TryEvaluate(
            List<ModEntry> loaded, Func<string, bool> isAllowed, ModAllowlistState state,
            string selfGuid, out List<ModViolation> violations)
        {
            violations = new List<ModViolation>();

            // 数据不足: 不判定, 放行
            if (state != ModAllowlistState.Loaded) return false;
            if (isAllowed == null) return false;
            if (loaded == null) return true;   // 空集合且白名单已知 = 合规

            for (int i = 0; i < loaded.Count; i++)
            {
                ModEntry m = loaded[i];
                if (m == null || string.IsNullOrEmpty(m.guid)) continue;
                // 自身与宿主永远豁免
                if (string.Equals(m.guid, RankedGuid, StringComparison.Ordinal)) continue;
                if (!string.IsNullOrEmpty(selfGuid)
                    && string.Equals(m.guid, selfGuid, StringComparison.Ordinal)) continue;

                bool allowed;
                try { allowed = isAllowed(m.guid); }
                catch { allowed = true; }   // 查询异常按"未知"处理, 绝不因此误伤
                if (allowed) continue;

                violations.Add(new ModViolation
                {
                    Guid = m.guid ?? "",
                    Name = m.name ?? "",
                    Version = m.version ?? ""
                });
            }

            violations.Sort((a, b) => string.CompareOrdinal(a.Guid, b.Guid));
            return true;
        }

        // 违规集是否非空 (语义糖: 调用方通常只关心这个)
        public static bool HasViolation(List<ModViolation> violations)
        {
            return violations != null && violations.Count > 0;
        }

        // 摘要文本: 最多列 max 个, 其余折叠成 +N
        public static string Describe(List<ModViolation> violations, int max)
        {
            if (violations == null || violations.Count == 0) return "";
            if (max < 1) max = 1;
            List<string> parts = new List<string>();
            for (int i = 0; i < violations.Count && i < max; i++)
            {
                parts.Add(violations[i].ToString());
            }
            if (violations.Count > max)
            {
                parts.Add("+" + (violations.Count - max));
            }
            return string.Join(", ", parts.ToArray());
        }

        // 紧凑编码: 用于握手包传输 (GUID 之间用逗号)
        // GUID 只含字母数字和点, 不含竖线, 因此可安全塞进 __PCSR1V1| 包段
        public static string EncodeViolations(List<ModViolation> violations, int max)
        {
            if (violations == null || violations.Count == 0) return "";
            if (max < 1) max = 1;
            List<string> guids = new List<string>();
            for (int i = 0; i < violations.Count && i < max; i++)
            {
                string g = SanitizeGuid(violations[i].Guid);
                if (g.Length > 0) guids.Add(g);
            }
            return string.Join(",", guids.ToArray());
        }

        // 解码对端上报的违规 GUID 列表
        public static List<string> DecodeViolations(string packed)
        {
            List<string> result = new List<string>();
            if (string.IsNullOrEmpty(packed)) return result;
            string[] parts = packed.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                string g = SanitizeGuid(parts[i]);
                if (g.Length > 0 && !result.Contains(g)) result.Add(g);
            }
            return result;
        }

        // GUID 清洗: 去掉包分隔符, 限制长度, 防对端塞垃圾
        private static string SanitizeGuid(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return "";
            char[] buf = new char[guid.Length];
            int n = 0;
            for (int i = 0; i < guid.Length && n < 64; i++)
            {
                char c = guid[i];
                if (c == '|' || c == ',' || c == '\r' || c == '\n' || c == '\t' || c == ' ') continue;
                buf[n++] = c;
            }
            return new string(buf, 0, n);
        }
    }
}
