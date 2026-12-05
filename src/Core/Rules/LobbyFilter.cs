using System;
using System.Collections.Generic;
using RankedPeak.Services;

namespace PeakCSR
{
    // 大厅房间过滤与双房收敛的纯函数集合 (无状态, 同输入必同输出)
    // 注: RaceLobbyEntry 是 RANKED 服务端快照的纯数据类型, 不依赖 UnityEngine
    public static class LobbyFilter
    {
        // PCSR 专属可加入房间的通用形态: 2 人房且当前 1 人, 关闭复活/幽灵, 盲打种子
        // 另外必须没有自定义规则: 房主能在 lobby 阶段改写 items/settings 而保持魔数不变
        public static bool IsJoinableCsrWaitingRoom(RaceLobbyEntry e)
        {
            if (e == null) return false;
            if (CustomRuleGuard.IsDirtyLobbyEntry(e)) return false;
            return e.MaxPlayers == 2 && e.Players == 1 && !e.ReviveDead && e.SecretSeed;
        }

        // 排队主轮询的房间匹配判定
        // lastOwnedRaceCode: 自己刚作废的房间在服务端可能还挂着, 绝不能再把自己送回去
        // wantRated: 计分属性必须与房间一致
        public static bool MatchesQueue(RaceLobbyEntry item, PcsrRuleFormat wantFormat, int wantAscent,
            string lastOwnedRaceCode, bool wantRated = true)
        {
            if (item == null) return false;
            if (!item.IsLobby || item.IsFull || !item.Compatible) return false;
            // 只接受仍在 lobby 的房间: 已开赛/加载中的房间是别人的进行时,
            // 掉线残留的公开房正是靠这一条挡在门外
            if (item.Status != "lobby") return false;
            if (item.MaxPlayers != 2 || item.Players != 1) return false;
            // ghostsVisible 不参与判定: PCSR 房建房时恒为 true, 参赛者侧的防透视
            // 由 SpectatorVisibilityPatch 本地压制, 与房级开关无关
            if (item.ReviveDead || !item.SecretSeed) return false;
            if (string.IsNullOrEmpty(item.InviteCode)) return false;
            // 带自定义规则的房间不进匹配池: 魔数合法不代表规则合法
            if (CustomRuleGuard.IsDirtyLobbyEntry(item)) return false;
            // 旧基址房 (老客户端建) 与原生实时竞速房无法区分, 一律不进匹配池
            if (RoomMagicCodec.IsLegacyCsrMagicMs(item.AutoEndMs)) return false;
            if (!string.IsNullOrEmpty(lastOwnedRaceCode)
                && string.Equals(item.InviteCode, lastOwnedRaceCode, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // 精确匹配必须 rated 也一致 (严格版: 只认新基址 + 结构自洽)
            if (RoomMagicCodec.IsCurrentCsrMagicMs(item.AutoEndMs)
                && item.AutoEndMs == RoomMagicCodec.GetMagicAutoEndMs(wantFormat, wantAscent, wantRated))
            {
                return true;
            }

            // 是本版本的 PCSR 房但不是我们要的那一池 (含赛制/难度/计分任一不符): 一律不匹配
            if (RoomMagicCodec.IsCurrentCsrMagicMs(item.AutoEndMs)) return false;

            // 无魔数房的兜底
            if (wantRated) return false;

            PcsrRuleFormat fmt;
            int asc;
            if (!RoomMagicCodec.TryDecodeRuleset(item.Ascent, item.Route, out fmt, out asc)) return false;
            return fmt == wantFormat && asc == wantAscent;
        }

        // 双房收敛选房规则 (保证任意两台机器计算结果一致, 不依赖本地 SteamId 之外的时序):
        //   1) 优先选"非我、赛制完全一致、1/2 人可以加入"的房间
        //   2) 若双方都是房主, 用房号字典序决定谁搬家: 房号更大的主动迁移到更小的
        //      (房间号由服务端生成, 随机性足够, 双方看到同一对房号时结论必然一致)
        public static RaceLobbyEntry FindConvergeTarget(
            List<RaceLobbyEntry> entries, string myRoomCode, PcsrRuleFormat wantFormat, int wantAscent,
            bool wantRated = true)
        {
            if (entries == null) return null;

            int wantMagic = RoomMagicCodec.GetMagicAutoEndMs(wantFormat, wantAscent, wantRated);
            RaceLobbyEntry best = null;
            for (int i = 0; i < entries.Count; i++)
            {
                RaceLobbyEntry e = entries[i];
                if (e == null) continue;
                if (string.Equals(e.InviteCode, myRoomCode, StringComparison.OrdinalIgnoreCase)) continue;
                if (!RoomMagicCodec.IsCurrentCsrMagicMs(e.AutoEndMs)) continue;
                // 收敛也只在同一 rated 池内进行
                if (e.AutoEndMs != wantMagic) continue;
                if (!e.Compatible) continue;
                if (e.Status != "lobby" || e.IsFull) continue;
                if (e.MaxPlayers != 2 || e.Players != 1) continue;
                // 同 MatchesQueue: 收敛目标也不能用 ghostsVisible 筛选
                if (e.ReviveDead || !e.SecretSeed) continue;
                // 收敛目标同样必须是原版规则, 否则等于主动搬进脏房
                if (CustomRuleGuard.IsDirtyLobbyEntry(e)) continue;

                // 谁搬家: 房号字典序更大的一方迁移, 双方结论一致
                bool myRoomKnown = !string.IsNullOrEmpty(myRoomCode);
                if (myRoomKnown && string.Compare(myRoomCode, e.InviteCode, StringComparison.OrdinalIgnoreCase) <= 0)
                {
                    continue;   // 我的房号更小, 我不动
                }

                if (best == null
                    || string.Compare(e.InviteCode, best.InviteCode, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    best = e;
                }
            }
            return best;
        }

        // 在大厅列表里按房号查找
        public static RaceLobbyEntry FindByCode(List<RaceLobbyEntry> entries, string code)
        {
            if (entries == null || string.IsNullOrEmpty(code)) return null;
            for (int i = 0; i < entries.Count; i++)
            {
                RaceLobbyEntry e = entries[i];
                if (e == null) continue;
                if (string.Equals(e.InviteCode, code, StringComparison.OrdinalIgnoreCase)) return e;
            }
            return null;
        }
    }
}
