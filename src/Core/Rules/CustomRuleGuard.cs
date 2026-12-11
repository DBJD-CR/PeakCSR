using RankedPeak.Models;
using RankedPeak.Services;

namespace PeakCSR
{
    // 自定义规则闸门: 判定一个房间的规则是否仍是原版
    //
    // 唯一可信判据是 RaceInfo.HasCustomRules (即 CustomRules 非空)
    public static class CustomRuleGuard
    {
        // 本地化解析器由 Boot 层注入 (绑定 CsrLoc.T), Core 不直接依赖 UI 词典
        private static System.Func<string, object[], string> _fmt = delegate (string key, object[] args) { return key; };

        public static void SetLocalizer(System.Func<string, object[], string> fmt)
        {
            if (fmt != null) _fmt = fmt;
        }

        // 详情快照 (RaceInfo): customRules 非空 或 开了复活, 都算非原版
        public static bool IsDirtyRace(RaceInfo race)
        {
            if (race == null) return false;
            try
            {
                if (race.HasCustomRules) return true;
                if (race.ReviveDead) return true;
            }
            catch
            {
                // HasCustomRules 内部读 CustomRules.IsEmpty, 理论上不会抛
                // 但这是每帧路径, 任何异常都不能让对局主循环中断
                return false;
            }
            return false;
        }

        // 大厅条目 (RaceLobbyEntry): CustomRules 是规则条数, ReviveDead 是复活开关
        // 注意两个接口的形状不同, 条目里没有 items/settings 明细, 只有条数
        public static bool IsDirtyLobbyEntry(RaceLobbyEntry e)
        {
            if (e == null) return false;
            return e.CustomRules > 0 || e.ReviveDead;
        }

        // 给日志与聊天提示用的简短描述 (空串表示规则是原版)
        public static string Describe(RaceInfo race)
        {
            if (race == null) return "";
            System.Collections.Generic.List<string> parts = new System.Collections.Generic.List<string>();
            if (race.HasCustomRules)
            {
                RaceRules rules = race.CustomRules;
                int n = rules != null ? rules.Count : 0;
                parts.Add(_fmt("custom_rules.desc.custom", new object[] { n }));
            }
            if (race.ReviveDead) parts.Add(_fmt("custom_rules.desc.revive", new object[0]));
            if (parts.Count == 0) return "";
            return string.Join(" + ", parts.ToArray());
        }
    }
}
