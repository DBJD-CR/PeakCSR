using System;

namespace PeakCSR
{
    // 语义化版本比较 (major.minor.patch, 允许 -suffix 预发布段)
    public static class PcsrSemVer
    {
        // 解析结果: 前三段数值 + 预发布标记
        private struct Parsed
        {
            public int Major;
            public int Minor;
            public int Patch;
            public bool HasPreRelease;
            public bool Ok;
        }

        // 比较两个版本号
        // 返回 -1 (a < b) / 0 (相等) / 1 (a > b)
        // 任一方解析失败时返回 null, 让调用方决定"未知"该怎么处理
        public static int? Compare(string a, string b)
        {
            Parsed pa, pb;
            if (!TryParse(a, out pa) || !TryParse(b, out pb)) return null;

            if (pa.Major != pb.Major) return pa.Major < pb.Major ? -1 : 1;
            if (pa.Minor != pb.Minor) return pa.Minor < pb.Minor ? -1 : 1;
            if (pa.Patch != pb.Patch) return pa.Patch < pb.Patch ? -1 : 1;

            // 主版本号相同时, 预发布版 (0.6.0-beta) 低于正式版 (0.6.0)
            if (pa.HasPreRelease != pb.HasPreRelease) return pa.HasPreRelease ? -1 : 1;
            return 0;
        }

        // 版本 a 是否严格低于 b
        // 解析失败一律返回 false: 宁可不拦, 也不能因为版本号格式异常把玩家锁死在主菜单
        public static bool IsLower(string a, string b)
        {
            int? c = Compare(a, b);
            return c.HasValue && c.Value < 0;
        }

        // 版本 a 是否等于 b (数值语义, 忽略前导零)
        public static bool IsSame(string a, string b)
        {
            int? c = Compare(a, b);
            return c.HasValue && c.Value == 0;
        }

        // 版本号能否被正常解析
        public static bool IsParsable(string raw)
        {
            Parsed p;
            return TryParse(raw, out p);
        }

        // 解析 major.minor.patch[-pre][+build]
        private static bool TryParse(string raw, out Parsed result)
        {
            result = default(Parsed);
            if (string.IsNullOrEmpty(raw)) return false;

            string s = raw.Trim();
            // 去掉连接串残留的分隔符, 与 PcsrVersionGate.Sanitize 同口径
            s = PcsrVersionGate.Sanitize(s);
            if (s.Length == 0) return false;

            // 剥掉 build 元数据 (+ 之后)
            int plus = s.IndexOf('+');
            if (plus >= 0) s = s.Substring(0, plus);
            // 记录预发布标记 (- 之后), 数值段只取前面部分
            int dash = s.IndexOf('-');
            if (dash >= 0)
            {
                result.HasPreRelease = dash + 1 < s.Length;
                s = s.Substring(0, dash);
            }

            string[] parts = s.Split('.');
            if (parts.Length == 0) return false;

            int major, minor = 0, patch = 0;
            if (!TryParsePart(parts[0], out major)) return false;
            if (parts.Length > 1 && !TryParsePart(parts[1], out minor)) return false;
            if (parts.Length > 2 && !TryParsePart(parts[2], out patch)) return false;

            result.Major = major;
            result.Minor = minor;
            result.Patch = patch;
            result.Ok = true;
            return true;
        }

        // 单段转整数: 只接受纯数字, 拒绝 "0abc" 这类脏数据
        private static bool TryParsePart(string s, out int value)
        {
            value = 0;
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] < '0' || s[i] > '9') return false;
            }
            return int.TryParse(s, out value);
        }
    }

    // 云端版本公告的本地快照
    public sealed class VersionCheckInfo
    {
        public const string StateUnknown = "unknown";
        public const string StateOk = "ok";
        // 低于 minSupported: 必须拦住
        public const string StateBlocked = "blocked";
        // 低于 latest 但可联机: 弱提示
        public const string StateOutdated = "outdated";

        public string Latest = "";
        public string MinSupported = "";
        public int ProtocolVersion;
        public string WebsiteUrl = "";
        // State* 常量之一
        public string State = StateUnknown;
        public long CheckedAtMs;

        public bool IsBlocked { get { return State == StateBlocked; } }
        public bool HasUpdate { get { return State == StateOutdated; } }
        public bool Known { get { return State != StateUnknown; } }
    }
}
