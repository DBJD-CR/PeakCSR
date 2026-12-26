using System.Collections.Generic;

namespace PeakCSR
{
    // 漏洞/完整性异常内部码 -> 玩家可读名称 (支持中英文)
    // 与后端 exploit_kinds / reason 字段编码保持一致
    public static class IntegrityReasonLabels
    {
        private static readonly Dictionary<string, string> Zh = new Dictionary<string, string>
        {
            { "exploit", "利用游戏漏洞" },
            { "exploit:cannon_backpack", "童子军大炮+背包弹射漏洞" },
            { "cannon_backpack", "童子军大炮+背包弹射漏洞" },
            { "playdead_while_climbing", "攀爬中装死布娃娃加速漏洞" },
            { "drop_during_consume", "使用消耗品瞬间丢弃复制漏洞" },
            { "consume_drop_race_master", "消耗品复制实体生成(房主端)" },
            { "consume_drop_race_master_blocked", "消耗品复制被房主拦截" },
            { "revive_consumed_item", "已消耗道具异常复活复制" },
            { "illegal_end_game_rpc", "非终点伪造完赛 RPC (已被拦截)" },
            { "clock_speedup", "游戏时钟流速异常加速 (Speedhack)" },
            { "wallclock_too_fast", "真实完赛墙钟低于物理下限" },
            { "peak_below_summit_height", "低于峰顶高度伪登顶" },
            { "peak_summit_height_unlatch", "绕过登顶高度判定" },
            { "ranked_kick_in_pcsr", "排位中恶意踢人指令" },
            { "photon_room_hijack", "劫持排位房间所有权" },
            { "live_race_bypass_while_matching", "匹配期间绕过实时通道" },
            { "force_win", "强制获胜指令 (ForceWin)" },
            { "teleport", "异常瞬移轨迹" },
            { "flight", "异常飞行轨迹" },
            { "kinematic", "无外力驱动位移" },
            { "speed_impossible", "超出物理极限的速度" },
            { "stamina_no_drain", "攀爬体力不消耗异常" },
            { "stamina_over_max", "体力超出上限异常" },
            { "time_scale", "游戏时间流速篡改" },
            { "clock_mismatch", "本地与游戏时钟比异常 (卡顿/加载/变速)" },
            { "flagged_ratio", "多项异常状态采样占比偏高" },
            { "console_event", "控制台指令调用记录" },
            { "warp_event", "跨点传送事件记录 (含换图/出生点重置)" },
            { "missing_anchors", "哨兵检测锚点缺失 (环境兼容性标记)" },
            { "item_spawn", "异常道具生成记录" },
            { "foreign_item", "非原版道具来源记录" },
            { "duration_impossible", "完赛用时低于物理下限" },
            { "boost_fast_ring", "防刷分：高频低进度互刷环" },
            { "boost_volume_cap", "防刷分：同对手超量交手" },
            { "bounce_ragdoll", "弹床布娃娃弹射观察" },
            { "mushroom_ragdoll", "蘑菇击退布娃娃观察" },
            { "soft_observation", "漏洞软状态观察" },
            { "bounce_while_ragdoll_climbing", "布娃娃挂载中受击退加速 (软观察)" },
            { "drop_during_consume_depleted", "耗尽道具清理期丢弃 (软观察)" },
            { "consume_drop_race_master_untrusted", "来源存疑的消耗品复制实例 (软观察)" }
        };

        private static readonly Dictionary<string, string> En = new Dictionary<string, string>
        {
            { "exploit", "Exploit usage" },
            { "exploit:cannon_backpack", "Scout Cannon + Backpack exploit" },
            { "cannon_backpack", "Scout Cannon + Backpack exploit" },
            { "playdead_while_climbing", "Climb + Play Dead ragdoll exploit" },
            { "drop_during_consume", "Consume-drop item duplication exploit" },
            { "consume_drop_race_master", "Duplicate item spawned (host verified)" },
            { "consume_drop_race_master_blocked", "Duplicate item blocked by host" },
            { "revive_consumed_item", "Consumed item respawn duplication" },
            { "illegal_end_game_rpc", "Forged finish RPC outside goal (blocked)" },
            { "clock_speedup", "Game clock speedhack detected" },
            { "wallclock_too_fast", "Real-time finish below physical limit" },
            { "peak_below_summit_height", "Fake summit below peak height" },
            { "peak_summit_height_unlatch", "Summit height check bypass" },
            { "ranked_kick_in_pcsr", "Ranked kick command abuse" },
            { "photon_room_hijack", "Photon room ownership hijack" },
            { "live_race_bypass_while_matching", "Live race bypass while queueing" },
            { "force_win", "Force-win RPC signal" },
            { "teleport", "Abnormal teleport movement" },
            { "flight", "Abnormal flight trajectory" },
            { "kinematic", "Uncaused kinematic movement" },
            { "speed_impossible", "Impossible movement speed" },
            { "stamina_no_drain", "No stamina drain while climbing" },
            { "stamina_over_max", "Stamina above maximum" },
            { "time_scale", "Time-scale tampering" },
            { "clock_mismatch", "Clock ratio anomaly (lag/load/timescale)" },
            { "flagged_ratio", "High anomaly tick ratio" },
            { "console_event", "Console command event" },
            { "warp_event", "Warp event (map transition/spawn reset)" },
            { "missing_anchors", "Missing sentinel hooks (compatibility)" },
            { "item_spawn", "Item spawn record" },
            { "foreign_item", "Non-vanilla item source record" },
            { "duration_impossible", "Finish time below physical limit" },
            { "boost_fast_ring", "Anti-boost: fast-loss ring" },
            { "boost_volume_cap", "Anti-boost: excessive rematches" },
            { "bounce_ragdoll", "Bounce ragdoll observation" },
            { "mushroom_ragdoll", "Mushroom ragdoll observation" },
            { "soft_observation", "Soft exploit observation" },
            { "bounce_while_ragdoll_climbing", "Knockback during ragdoll climb (soft observation)" },
            { "drop_during_consume_depleted", "Drop during depleted item cleanup (soft observation)" },
            { "consume_drop_race_master_untrusted", "Untrusted consume-drop instance (soft observation)" }
        };

        public static string Describe(string raw, bool zh)
        {
            if (string.IsNullOrWhiteSpace(raw)) return zh ? "未知异常" : "Unknown";
            string key = raw.Trim();
            Dictionary<string, string> dict = zh ? Zh : En;
            string mapped;
            if (dict.TryGetValue(key, out mapped)) return mapped;
            if (key.StartsWith("exploit:", System.StringComparison.OrdinalIgnoreCase))
            {
                string sub = key.Substring("exploit:".Length);
                return DescribeList(sub, "+", zh);
            }
            return key;
        }

        public static string DescribeList(string raw, string separator, bool zh)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "-";
            string sep = string.IsNullOrEmpty(separator) ? "," : separator;
            string[] parts = raw.Split(sep.ToCharArray(), System.StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return raw;
            List<string> labels = new List<string>();
            HashSet<string> seen = new HashSet<string>();
            for (int i = 0; i < parts.Length; i++)
            {
                string label = Describe(parts[i], zh);
                if (seen.Add(label)) labels.Add(label);
            }
            return string.Join(zh ? "、" : ", ", labels.ToArray());
        }
    }
}
