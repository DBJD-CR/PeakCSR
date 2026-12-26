using System;

namespace PeakCSR
{
    // RANKED RunSentinel 完整性报告的摘要 (Core 层零外部依赖纯数据)
    //
    // 职责: 把 RANKED 的 IntegrityReport (含 base64 tick 位图与 events 列表)
    // 压成一份可随战报上送的小对象, 让云端能在结算时看到"这局跑得干不干净"
    //
    // 判定原则 (误判代价 >> 漏判代价):
    //   只有 forceWin 这类"正常流程绝不可能出现"的证据才够格拒绝结算
    //   其余全部只做标记, 由 admin 事后按 verify_method 过滤人工复核
    public sealed class MatchIntegritySummary
    {
        public const int CurrentVersion = 1;

        // 摘要版本号: 云端据此判断"这个字段是否可信"
        public int Version = CurrentVersion;
        // 是否真的拿到了 RANKED 的完整性报告 (false = 本局没有可用数据)
        public bool Present;

        public long GameElapsedMs;
        public long RealElapsedMs;
        // RANKED 用 unscaled/real 的比值衡量时钟是否被加速
        public double ClockRatio = 1.0;

        public int SampleCount;
        // 排除 NoObservation 之后的可疑 tick 数
        public int FlaggedTicks;
        public int TotalTicks;

        // 按 IntegrityFlags 逐位统计的命中帧数
        public int StaminaNoDrainTicks;
        public int StaminaOverMaxTicks;
        public int StatusFrozenTicks;
        public int SpeedModTicks;
        public int SpeedImpossibleTicks;
        public int TeleportTicks;
        public int FlightTicks;
        public int KinematicTicks;
        public int TimeScaleTicks;
        public int ClockMismatchTicks;
        public int GroundedNoGroundTicks;

        // PCSR 自身封堵补丁命中的漏洞特征 (与大炮/装死/蘑菇相关)
        // 本机触发即 L2 认定: 玩家主动构造了该组合操作, 且该组合没有任何正当玩法
        public string[] ExploitKinds = new string[0];

        // 本局由"外来程序集"生成、且不在当前游戏版本原版清单里的道具名样本
        // 软证据: 只标记不阻断, 因为远端同步与版本差异都能造出同样的现象
        public string[] ForeignItemSamples = new string[0];

        // 控制台指令样本 (形如 "Character.InfiniteStamina via Foo.Bar", 最多 8 条)
        // 软证据: 仅用于定位触发了哪个控制台方法, 不改变可疑判定口径
        public string[] ConsoleSamples = new string[0];

        // 关键事件计数 (来自 IntegrityReport.events)
        public int ForceWinEvents;
        public int WarpEvents;
        public int WarpRpcEvents;
        public int ItemSpawnEvents;
        public int ConsoleEvents;
        public int ReviveEvents;

        // 补丁清单指纹: 记录本局存在哪些非 RANKED 的 Harmony 补丁
        public string CensusHash = "";
        public int CensusCount;
        // 哨兵锚点缺失数: > 0 说明部分检测项根本没挂上, 数据可信度下降
        public int MissingAnchors;
        public int GuardedCommands;

        public float MinTimeScale = 1f;
        public float MaxTimeScale = 1f;
        public int TimeScaleFrames;
        public int PausedFrames;

        // ===== 判定结果 =====
        // 是否需要在云端标记待审 (不影响是否结算)
        public bool Suspicious;
        // 是否达到"拒绝结算"的强度 (目前只有 forceWin)
        public bool Blocking;
        // 判定原因 (英文短串, 便于云端日志聚合)
        public string Reason = "";

        // 可疑 tick 占比阈值: 5% 已经远超正常波动
        private const double FlaggedRatioThreshold = 0.05;
        // 完赛用时物理下限按赛制区分
        //
        // 不能统一用全山 5 分钟: 单群系冲刺正常就是 2~3 分钟,
        // 一刀切会把所有合法冲刺局都标成 duration_impossible。
        private const long MinPlausibleAllPeakMs = 5 * 60 * 1000L;
        private const long MinPlausibleSprintMs = 60 * 1000L;

        // 客户端本地判定: 只用于日志与 UI 提示, 云端会独立重算一遍
        // 不信任客户端给出的结论 (作弊者可以把它改成 false)
        //
        // format: 需要赛制才能挑对物理下限, 传 null 表示未知 -> 跳过时长判定
        public void Evaluate(PcsrRuleFormat? format = null)
        {
            Suspicious = false;
            Blocking = false;
            Reason = "";

            // L2 认定: PCSR 封堵补丁被触发
            // 放在 Present 检查之前, 因为它不依赖 RANKED 哨兵是否可用
            // 这里的 ExploitKinds 只承载硬证据, 软观察项不会走到这个字段
            if (ExploitKinds != null && ExploitKinds.Length > 0)
            {
                Blocking = true;
                Suspicious = true;
                Reason = string.IsNullOrEmpty(Reason) ? "exploit" : Reason + ",exploit";
            }

            // L1 软证据: 外来程序集生成了原版清单外的道具
            if (ForeignItemSamples != null && ForeignItemSamples.Length > 0)
            {
                Suspicious = true;
                Reason = string.IsNullOrEmpty(Reason) ? "foreign_item" : Reason + ",foreign_item";
            }

            if (!Present)
            {
                // 没有数据不等于作弊: 老版本 RANKED、非排位局、SealRun 失败都会走到这里
                return;
            }

            // 唯一够格阻断的证据: RPCEndGame_ForceWin 只有调试/作弊才会调用
            if (ForceWinEvents > 0)
            {
                Blocking = true;
                Suspicious = true;
                Reason = "force_win";
                return;
            }

            Mark(TeleportTicks > 0, "teleport");
            Mark(FlightTicks > 0, "flight");
            Mark(KinematicTicks > 0, "kinematic");
            Mark(SpeedImpossibleTicks > 0, "speed_impossible");
            Mark(StaminaNoDrainTicks > 0, "stamina_no_drain");
            Mark(StaminaOverMaxTicks > 0, "stamina_over_max");
            Mark(ConsoleEvents > 0, "console_event");

            // warp 不计入可疑, 只保留诊断计数, 不参与 Suspicious
            // 真正的传送作弊由 TeleportTicks 覆盖, 那是基于位移速度的判定, 比事件计数硬得多
            // 物品生成事件: 正常玩法也会产生 (吃消耗品换新/烹饪替换),
            // 因此只作为可疑计数, 不单独阻断
            Mark(ItemSpawnEvents > 0, "item_spawn");

            // 时钟异常只标记不阻断
            Mark(ClockMismatchTicks > 0 || Math.Abs(ClockRatio - 1.0) > 0.02, "clock_mismatch");

            bool concreteFlag = TeleportTicks > 0 || FlightTicks > 0 || KinematicTicks > 0
                || SpeedImpossibleTicks > 0 || StaminaNoDrainTicks > 0 || StaminaOverMaxTicks > 0
                || TimeScaleTicks > 0 || ClockMismatchTicks > 0;
            if (concreteFlag && TotalTicks > 0 && (double)FlaggedTicks / TotalTicks > FlaggedRatioThreshold)
            {
                Mark(true, "flagged_ratio");
            }

            // 完赛用时短于物理下限 (赛制未知时不判, 避免误伤)
            if (format.HasValue && GameElapsedMs > 0)
            {
                long floor = format.Value == PcsrRuleFormat.BiomeSprint
                    ? MinPlausibleSprintMs
                    : MinPlausibleAllPeakMs;
                Mark(GameElapsedMs < floor, "duration_impossible");
            }
        }

        private void Mark(bool condition, string tag)
        {
            if (!condition) return;
            Suspicious = true;
            Reason = string.IsNullOrEmpty(Reason) ? tag : Reason + "," + tag;
        }
    }
}
