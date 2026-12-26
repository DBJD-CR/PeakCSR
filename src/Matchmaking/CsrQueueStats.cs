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
        // 当前实时在线总人数 (在大厅 + 匹配中 + 激战中 + 观战中)
        public int OnlinePlayers;
        // 在大厅人数 (在线但未在排队/激战/观战, 含主菜单与结算页)
        public int LobbyPlayers;
        // 匹配中人数 (还在 lobby 等对手, 含自己)
        public int WaitingPlayers;
        // 激战中人数 (已开打/载图/倒计时的房内玩家, 含自己)
        public int ActivePlayers;
        // 观战中人数 (只统计总数, 不细分赛制/天阶)
        public int SpectatingPlayers;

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

        public static int CellKey(PcsrRuleFormat format, int ascent, PcsrPlaystyle playstyle = PcsrPlaystyle.Standard)
        {
            int fmt = AscentBounds.FormatIndex(format);
            if (fmt < 0) fmt = 0;
            int ps = (int)Playstyles.Clamp(playstyle);
            return ps * 1000 + fmt * 100 + RoomMagicCodec.EncodeAscent(ascent);
        }

        public void SetCell(PcsrRuleFormat format, int ascent, int waiting, int active,
            PcsrPlaystyle playstyle = PcsrPlaystyle.Standard)
        {
            int key = CellKey(format, ascent, playstyle);
            if (waiting > 0) _cellWaiting[key] = waiting; else _cellWaiting.Remove(key);
            if (active > 0) _cellActive[key] = active; else _cellActive.Remove(key);
        }

        public int CellWaiting(PcsrRuleFormat format, int ascent, PcsrPlaystyle playstyle = PcsrPlaystyle.Standard)
        {
            int v;
            return _cellWaiting.TryGetValue(CellKey(format, ascent, playstyle), out v) ? v : 0;
        }

        public int CellActive(PcsrRuleFormat format, int ascent, PcsrPlaystyle playstyle = PcsrPlaystyle.Standard)
        {
            int v;
            return _cellActive.TryGetValue(CellKey(format, ascent, playstyle), out v) ? v : 0;
        }

        public int CellPlayers(PcsrRuleFormat format, int ascent, PcsrPlaystyle playstyle = PcsrPlaystyle.Standard)
        {
            return CellWaiting(format, ascent, playstyle) + CellActive(format, ascent, playstyle);
        }

        public void ClearCells()
        {
            _cellWaiting.Clear();
            _cellActive.Clear();
        }

        // 某赛制下"有人"的 (天阶, 玩法) 档位, 按天阶升序 (菜鸟新人 -1 排最前)
        // 返回的列表带玩法维度, 面板天阶明细会分列显示标准与纯体术
        public List<AscentsCell> OccupiedCells(PcsrRuleFormat format)
        {
            List<AscentsCell> list = new List<AscentsCell>();
            int fmt = AscentBounds.FormatIndex(format);
            if (fmt < 0) return list;
            int min, max;
            AscentBounds.GetRange(format, out min, out max);
            for (int asc = min; asc <= max; asc++)
            {
                if (CellPlayers(format, asc, PcsrPlaystyle.Standard) > 0)
                {
                    list.Add(new AscentsCell { Ascent = asc, Playstyle = PcsrPlaystyle.Standard });
                }
                if (CellPlayers(format, asc, PcsrPlaystyle.PureBody) > 0)
                {
                    list.Add(new AscentsCell { Ascent = asc, Playstyle = PcsrPlaystyle.PureBody });
                }
            }
            return list;
        }

        // 兼容旧调用: 标准玩法的有人档位
        public List<int> OccupiedAscents(PcsrRuleFormat format)
        {
            List<int> list = new List<int>();
            int fmt = AscentBounds.FormatIndex(format);
            if (fmt < 0) return list;
            int min, max;
            AscentBounds.GetRange(format, out min, out max);
            for (int asc = min; asc <= max; asc++)
            {
                if (CellPlayers(format, asc, PcsrPlaystyle.Standard) > 0) list.Add(asc);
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
            LobbyPlayers = 0;
            WaitingPlayers = waiting;
            ActivePlayers = active;
            SpectatingPlayers = 0;
            StdPlayers = AscPlayers = SprPlayers = 0;
            StdWaiting = AscWaiting = SprWaiting = 0;
            StdActive = AscActive = SprActive = 0;
            ClearCells();
            FromCloud = false;
        }
    }

    // 天阶明细里的一格: 赛制 x 天阶 x 玩法
    public struct AscentsCell
    {
        public int Ascent;
        public PcsrPlaystyle Playstyle;
    }
}
