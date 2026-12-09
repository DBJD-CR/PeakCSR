using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // 诊断日志一次性闸门
    //
    // 这里按 key 只放行第一次, 后续仅计数, 兼顾"看得到"与"不刷屏"
    public static class DiagOnce
    {
        private static readonly Dictionary<string, int> _seen = new Dictionary<string, int>(StringComparer.Ordinal);

        // 返回 true 表示这个 key 第一次出现, 调用方应当输出日志
        public static bool First(string key)
        {
            if (string.IsNullOrEmpty(key)) return true;
            int n;
            if (_seen.TryGetValue(key, out n))
            {
                _seen[key] = n + 1;
                return false;
            }
            _seen[key] = 1;
            return true;
        }

        // 同一 key 已被 First 记录过的次数 (0 表示从未记录)
        public static int Count(string key)
        {
            int n;
            return !string.IsNullOrEmpty(key) && _seen.TryGetValue(key, out n) ? n : 0;
        }

        // 异常描述: 只取首行并附上被吞掉的重复次数
        public static string Describe(Exception ex, string key)
        {
            string msg = ex == null ? "?" : (ex.Message ?? "");
            int nl = msg.IndexOfAny(new char[] { '\r', '\n' });
            if (nl >= 0) msg = msg.Substring(0, nl).Trim();
            if (string.IsNullOrEmpty(msg)) msg = ex == null ? "?" : ex.GetType().Name;
            int n = Count(key);
            if (n > 1) msg += " (同类异常已忽略 " + (n - 1) + " 次)";
            return msg;
        }
    }
}
