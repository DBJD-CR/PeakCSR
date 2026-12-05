using System;

namespace PeakCSR
{
    // 模组版本一致性判定 (测试期强制同版本, 避免新旧混打产生难以复现的问题)
    //
    // 与协议版本的关系:
    //   协议版本 = wire 格式, 不一致时字段布局不同, 按位掩码解析会错位 -> 必须阻断
    //   模组版本 = 具体实现, 不一致时行为差异未知 -> 测试期同样阻断
    // 云端下限 = 云端公告的全局最低版本, 单边硬门槛, 不需要对手参与
    public enum PcsrVersionVerdict
    {
        // 双方一致, 正常开赛
        Ok,
        // 对手版本未知 (包里没有版本段): 信息缺失同样阻断
        Unknown,
        // 模组版本不一致
        PluginMismatch,
        // 协议版本不一致
        ProtocolMismatch,
        // 本机版本低于云端/对手转发的最低版本下限
        BelowMinimum,
        // 判定被配置开关关掉了
        Bypassed
    }

    public static class PcsrVersionGate
    {
        // 版本号可能被塞进以 | 分隔的握手包, 先清掉分隔符与空白
        // semver 本身不含这些字符, 这里只是防御异常客户端
        public static string Sanitize(string version)
        {
            if (string.IsNullOrEmpty(version)) return "";
            char[] buf = new char[version.Length];
            int n = 0;
            for (int i = 0; i < version.Length; i++)
            {
                char c = version[i];
                if (c == '|' || c == '\r' || c == '\n' || c == '\t') continue;
                buf[n++] = c;
            }
            return new string(buf, 0, n).Trim();
        }

        // 合成"有效最低版本下限"
        //
        // 来源有两个:
        //   1) 本机从云端拿到的 minSupported (可能为空: 云端不可达)
        //   2) 对手握手包转发的 minSupported (可能为空: 对手也没拿到)
        //
        // 对手转发值必须先过自洽性检查: 它不能高于对手自己的版本
        // 返回值: 两者中更严格的那个; 都拿不到时返回空串 (不做下限判定)
        public static string ResolveEffectiveMin(
            string localCloudMin, string opponentVersion, string opponentClaimedMin)
        {
            string local = Sanitize(localCloudMin);
            string claim = Sanitize(opponentClaimedMin);
            string opp = Sanitize(opponentVersion);

            // 自洽性: 声明下限不得高于自报版本
            if (claim.Length > 0)
            {
                bool coherent = opp.Length > 0 && !PcsrSemVer.IsLower(opp, claim);
                if (!coherent) claim = "";
            }

            if (local.Length == 0) return claim;
            if (claim.Length == 0) return local;
            // 取更严格的那个: 谁来当门槛都行, 但门槛必须是两边里更高的
            return PcsrSemVer.IsLower(local, claim) ? claim : local;
        }

        // 版本一致性核心判定 (纯函数, 便于单测)
        // allowSkew 为 true 时不看模组版本, 但仍然拦协议不一致
        //
        // effectiveMin 为空表示没有任何下限约束 (本机与对手都没拿到云端数据)
        public static PcsrVersionVerdict Evaluate(
            string localVersion, string opponentVersion, bool opponentVersionKnown,
            int localProtocol, int opponentProtocol, bool allowSkew,
            string effectiveMin)
        {
            // 对手信息未到达时什么都不判
            // opponentProtocol 传非正数即"未知": 不能拿默认值参与比较, 否则开局必报协议不一致
            if (opponentProtocol <= 0 || !opponentVersionKnown || string.IsNullOrEmpty(opponentVersion))
            {
                return PcsrVersionVerdict.Unknown;
            }

            // 协议不一致优先级最高: 字段布局都不同, 放行就是喂垃圾数据
            if (opponentProtocol != localProtocol) return PcsrVersionVerdict.ProtocolMismatch;

            // 云端下限是单边硬门槛, 不看对手是否上报版本
            string min = Sanitize(effectiveMin);
            if (min.Length > 0 && IsBelowMinimum(localVersion, min))
            {
                return PcsrVersionVerdict.BelowMinimum;
            }

            if (allowSkew) return PcsrVersionVerdict.Bypassed;

            string mine = Sanitize(localVersion);
            string theirs = Sanitize(opponentVersion);
            // 完全相等才放行: 0.5.23 与 0.5.24 视为不兼容
            return string.Equals(mine, theirs, StringComparison.Ordinal)
                ? PcsrVersionVerdict.Ok
                : PcsrVersionVerdict.PluginMismatch;
        }

        // 兼容旧签名的重载: 无云端下限约束
        public static PcsrVersionVerdict Evaluate(
            string localVersion, string opponentVersion, bool opponentVersionKnown,
            int localProtocol, int opponentProtocol, bool allowSkew)
        {
            return Evaluate(localVersion, opponentVersion, opponentVersionKnown,
                localProtocol, opponentProtocol, allowSkew, "");
        }

        // 本机版本是否低于下限
        private static bool IsBelowMinimum(string localVersion, string min)
        {
            if (!PcsrSemVer.IsParsable(min)) return false;
            if (!PcsrSemVer.IsParsable(localVersion)) return true;
            return PcsrSemVer.IsLower(localVersion, min);
        }

        // 是否允许继续开赛
        public static bool AllowsStart(PcsrVersionVerdict v)
        {
            return v == PcsrVersionVerdict.Ok
                || v == PcsrVersionVerdict.Bypassed;
        }
    }
}
