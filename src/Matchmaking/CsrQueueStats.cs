using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // 实时队列情报快照, 客户端按自己的状态机上报 (排队中 / 激战中)
    // 
    // 云端按 format + ascent 分桶聚合
    //
    // 口径统一: 全部字段都是"人数"语义, 一个 2 人房里的两个玩家算 2 人
    public class CsrQueueStats
    {
        // 正在玩 PCSR 的总人数 (匹配中 + 激战中)
        public int OnlinePlayers;
        // 匹配中人数 (还在 lobby 等对手, 含自己)
        public int WaitingPlayers;
        // 激战中人数 (已开打/载图/倒计时的房内玩家, 含自己)
        public int ActivePlayers;

        // ===== 分赛制人数 =====
        public int StdPlayers;
        public int AscPlayers;
        public int SprPlayers;
        public int StdWaiting;
        public int AscWaiting;
        public int SprWaiting;
        public int StdActive;
        public int AscActive;
        public int SprActive;

        // ===== 分赛制 x 天阶的人数分布 =====
        // key = 赛制 * 100 + 天阶偏移: 天阶 -1..8 映射到 0..9, 保证不同天阶不会撞 key。
        // 用 Dictionary 而不是二维数组: 天阶区间随赛制不同, 而且绝大多数档位长期为空,
        // 稀疏存储省内存也让 UI 能直接遍历"有人排的档位"。
        private readonly Dictionary<int, int> _cellWaiting = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _cellActive = new Dictionary<int, int>();

        public static int CellKey(PcsrRuleFormat format, int ascent)
        {
            int fmt = AscentBounds.FormatIndex(format);
            if (fmt < 0) fmt = 0;
            return fmt * 100 + RoomMagicCodec.EncodeAscent(ascent);
        }

        public void SetCell(PcsrRuleFormat format, int ascent, int waiting, int active)
        {
            int key = CellKey(format, ascent);
            if (waiting > 0) _cellWaiting[key] = waiting; else _cellWaiting.Remove(key);
            if (active > 0) _cellActive[key] = active; else _cellActive.Remove(key);
        }

        public int CellWaiting(PcsrRuleFormat format, int ascent)
        {
            int v;
            return _cellWaiting.TryGetValue(CellKey(format, ascent), out v) ? v : 0;
        }

        public int CellActive(PcsrRuleFormat format, int ascent)
        {
            int v;
            return _cellActive.TryGetValue(CellKey(format, ascent), out v) ? v : 0;
        }

        public int CellPlayers(PcsrRuleFormat format, int ascent)
        {
            return CellWaiting(format, ascent) + CellActive(format, ascent);
        }

        public void ClearCells()
        {
            _cellWaiting.Clear();
            _cellActive.Clear();
        }

        // 某赛制下"有人"的天阶档位, 按天阶升序 (菜鸟新人 -1 排最前)
        public List<int> OccupiedAscents(PcsrRuleFormat format)
        {
            List<int> list = new List<int>();
            int fmt = AscentBounds.FormatIndex(format);
            if (fmt < 0) return list;
            int min, max;
            AscentBounds.GetRange(format, out min, out max);
            for (int asc = min; asc <= max; asc++)
            {
                if (CellPlayers(format, asc) > 0) list.Add(asc);
            }
            return list;
        }

        public float UpdatedAt;
        // 云端聚合时间戳 (UTC 毫秒), 供 UI 显示"最近刷新 HH:mm:ss"
        public long RefreshedAtUtcMs;
        public bool HasData;
        // 数据是否来自云端而非本地兜底 (本地兜底时只有自己 1 人, UI 要提示)
        public bool FromCloud;

        public string RefreshedClock
        {
            get { return CloudLadderClient.FormatRefreshClock(RefreshedAtUtcMs); }
        }

        // 本地兜底: 只算自己, 用于云端不可达时面板不至于全 0 什么都不显示
        public void ResetToSelf(int online, int waiting, int active)
        {
            OnlinePlayers = online;
            WaitingPlayers = waiting;
            ActivePlayers = active;
            StdPlayers = AscPlayers = SprPlayers = 0;
            StdWaiting = AscWaiting = SprWaiting = 0;
            StdActive = AscActive = SprActive = 0;
            ClearCells();
            FromCloud = false;
        }
    }
}
