namespace PeakCSR
{
    // 排位局"地图信息可见性"的唯一判定入口
    //
    // PCSR 反作弊口径: 从建房开始到本局结算完成前, 玩家不得提前得知地图序号与群系类型,
    // 否则能凭记忆预判路线, 形成信息优势
    //
    // RANKED 自带的 SecretSeed 只在 status == "lobby" 期间遮蔽, 一旦开赛就整体解锁;
    // 这里在它之上再加一道"结算前一律遮蔽"的闸门, 所有面向玩家的展示点统一问这里
    public static class MapRevealGate
    {
        // 遮蔽期占位文字: 按语义分开, 避免"种子/地图/路线"全被写成同一个词
        private const string HiddenKey = "hud.map.hidden";
        private const string SeedKey = "hud.seed.hidden";
        private const string RouteKey = "hud.mask.route";

        // 地图 / 群系 / 场景名占位
        public static string HiddenText
        {
            get
            {
                string text = CsrLoc.T(HiddenKey);
                return string.IsNullOrEmpty(text) ? "已隐藏地图" : text;
            }
        }

        // 种子占位: 复用已有的"已隐藏 (盲打)", 与 MatchStatusPanel 保持一致
        public static string SeedText
        {
            get
            {
                string text = CsrLoc.T(SeedKey);
                return string.IsNullOrEmpty(text) ? "已隐藏 (盲打)" : text;
            }
        }

        // 路线占位
        public static string RouteText
        {
            get
            {
                string text = CsrLoc.T(RouteKey);
                return string.IsNullOrEmpty(text) ? "已隐藏路线" : text;
            }
        }

        // 当前是否允许显示地图序号 / 群系
        //
        // 判定分两级:
        //   1) 有本地会话 -> 按会话状态机, 只有 Finished (结算完成) 才放行
        //   2) 无本地会话 (从 RANKED 原生大厅直接进房, 或纯观战) -> 按房级状态兜底
        public static bool IsRevealed()
        {
            // 正在观战别人时一律放行地图/种子信息
            // 且避免上一局未清理的本地会话状态把观战信息遮成占位符
            if (PcsrLiveRaceGate.IsWatchingOthers()) return true;

            MatchCoordinator mc = MatchCoordinator.Instance;
            MatchSession s = mc != null ? mc.CurrentSession : null;
            if (s != null) return IsSessionRevealed(s);

            // 会话缺失不等于"可以看地图"
            if (mc != null && mc.IsWithinQueueIntentWindow) return false;

            // 会话缺失: 用房级状态兜底
            return IsRaceRevealed();
        }

        public static bool IsHidden()
        {
            return !IsRevealed();
        }

        // 按当前闸门返回原文或占位符
        public static string Mask(string raw)
        {
            return IsHidden() ? HiddenText : raw;
        }

        // 白名单枚举进行中的状态, 新增状态默认放行, 避免将来误遮蔽把玩家卡死
        private static bool IsSessionRevealed(MatchSession s)
        {
            switch (s.State)
            {
                case CsMatchState.SearchingLobby:
                case CsMatchState.WaitingOpponent:
                case CsMatchState.LoadingLevel:
                case CsMatchState.Countdown:
                case CsMatchState.Running:
                    return false;
                default:
                    return true;
            }
        }

        // 无本地会话时的房级兜底判定
        //
        // 纯观战 (看别人打) 直接放行
        private static bool IsRaceRevealed()
        {
            try
            {
                if (PcsrLiveRaceGate.IsWatchingOthers()) return true;

                RankedPeak.Services.RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race == null) return true;
                if (!RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs)) return true;

                // 房级状态与 RANKED 一致: 只有 finished 才算本局打完
                return string.Equals(race.Status, "finished", System.StringComparison.Ordinal);
            }
            catch
            {
                // 兜底失败时按"可显示"处理, 宁可漏遮也不要让 UI 卡住
                return true;
            }
        }
    }
}
