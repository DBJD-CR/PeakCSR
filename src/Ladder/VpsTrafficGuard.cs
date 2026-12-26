namespace PeakCSR
{
    // VPS 流量分区保护客户端节拍器: 读取 VPS 下发的降级档位响应头, 自动放缓非核心请求
    // 档位: 0 = normal 全速, 1 = eco 轻度节能, 2 = lowpower 深度省电; 对局 WS 与结算战报永远不受它影响
    public static class VpsTrafficGuard
    {
        private static int _level;
        private static float _lastHintAt = -999f;

        public static int Level { get { return _level; } }

        public static void ObserveHeader(string headerValue)
        {
            if (string.IsNullOrWhiteSpace(headerValue)) return;
            int parsed;
            if (!int.TryParse(headerValue.Trim(), out parsed)) return;
            int next = parsed < 0 ? 0 : (parsed > 2 ? 2 : parsed);
            if (next != _level)
            {
                _level = next;
                _lastHintAt = UnityEngine.Time.realtimeSinceStartup;
                PcsrLog.LogInfo("[PeakCSR] VPS 流量保护档位切换 -> " + next);
            }
        }

        public static void Touch()
        {
            if (_level != 0) _lastHintAt = UnityEngine.Time.realtimeSinceStartup;
        }

        // 大厅列表轮询间隔: normal 2.5s, eco 4s, lowpower 6s
        public static float LobbyPollSeconds(float normalSeconds)
        {
            if (_level <= 0) return normalSeconds;
            if (_level == 1) return normalSeconds * 1.6f;
            return normalSeconds * 2.5f;
        }

        // 赛中旁路推送间隔倍率: 只拉长纯心跳间隔, 死亡/结算等重要事件仍按原快推触发
        public static float LivePushIntervalSeconds(float normalSeconds)
        {
            if (_level <= 0) return normalSeconds;
            if (_level == 1) return normalSeconds * 2f;
            return normalSeconds * 4f;
        }
    }
}
