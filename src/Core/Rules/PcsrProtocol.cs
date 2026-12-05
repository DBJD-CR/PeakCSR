using System;

namespace PeakCSR
{
    // 协议包种类 (Unknown 兼容旧客户端任意扩展命令: 只要带 elo 字段就按同步数据处理)
    public enum PcsrPacketKind
    {
        Syn,
        Ack,
        VoteReq,
        VoteYes,
        VoteNo,
        RerollRoom,
        // 换图四段握手第 3 步: 加入方确认"我已就绪, 房主可以建房了"
        RerollReady,
        Void,
        Forfeit,
        // 我方登顶完赛宣告, 携带真实完赛用时。
        // 这是唯一可信的胜负依据: 游戏本体 stats.won 只代表"我到终点了",
        // 不代表"我是第一名", 双方先后点亮篝火时它两边都为 true。
        Peak,
        // 我方阵亡宣告 (本局禁止复活时等同于判负)。
        // 死亡者的角色会立刻退出房间, 心跳随之停止, 对端无法用
        // "心跳是否新鲜"区分阵亡与掉线, 所以必须由死者主动宣告
        Died,
        // 存活探测: 开赛前双方每 2 秒互发一次
        Ping,
        // 主动退出宣告: 玩家用 ESC -> 返回主菜单离开对局时由本机主动广播
        // 与 Forfeit 的区别是"意图来源"不同: Forfeit 是玩家在 PCSR 菜单里点投降,
        // Leave 是玩家走游戏本体的退出流程。语义上等同认输, 所以按判负处理
        // 关键价值: 拔线/断网/崩溃不会走到这里, 因此它能把"主动退出"和"掉线"彻底区分开
        Leave,
        Unknown
    }

    // 强类型协议包 (wire 格式与旧版逐字节兼容, 新老客户端混飞无感知)
    public struct PcsrPacket
    {
        public PcsrPacketKind Kind;
        // SYN/ACK/Unknown 的 elo 同步字段
        public bool HasElo;
        public int OpponentElo;
        public string PluginVersion;
        public bool HasRatedFlag;
        public bool RatedFlag;
        public PcsrRuleFormat Format;
        // 对端自报的"本机违规模组 GUID"紧凑列表 (逗号分隔, 空串表示合规)
        // 仅作对端自述, 本端仍要用自己的白名单复核, 见 ModSetGuard
        public string ModViolations;
        // 是否真的从对手包里读到过违规模组段
        public bool HasModViolations;
        // VOTE_REQ / VOTE_YES / REROLL_ROOM 载荷
        public int Seed;
        public int LevelIndex;
        public int Route;
        public string RoomCode;
        // PEAK 载荷: 完赛用时 (毫秒), 双方用它做先后判定
        public bool HasPeakMs;
        public long PeakMs;
        // DIED 载荷: 累计死亡次数
        public int Deaths;
        // 握手能力位: 对端是否支持 PING 存活探测 (旧客户端没有这一位)
        public bool HasPingCap;
        // 本端观测到的房间是否带自定义规则 (0/1)
        public bool HasDirtyRulesFlag;
        public bool DirtyRulesFlag;
        // 协议版本: 只有 wire 格式变化时才递增, 与模组版本号无关
        public int ProtocolVersion;
        public bool HasProtocolVersion;
        // 对手自报的云端最低版本下限
        // 用途: 本机云端不可达时, 由已连上云端的对手把全局下限转发过来
        public string MinSupported;
    }

    // __PCSR1V1| 协议编解码统一收口 (取代散落各处的字符串拼接与 Split('|') 分支链)
    public static class PcsrProtocol
    {
        public const string PacketPrefix = "__PCSR1V1|";

        // 能力位: p = 支持 PING 存活探测
        public const string CapPing = "p";

        // 当前协议版本
        //
        // 只描述 wire 格式 (包结构/字段语义), 与 manifest 的模组版本解耦
        // 握手双方协议版本不一致时直接阻断开赛
        public const int CurrentProtocolVersion = 2;

        // 旧客户端 (没有第 8 段) 的隐含协议版本
        public const int LegacyProtocolVersion = 1;

        // "尚未收到握手包"的占位值
        public const int UnknownProtocolVersion = -1;

        // 协议版本；云端最低版本下限；本机违规模组 GUID 列表；本端观测到的房间是否带自定义规则
        public static string EncodeSyn(int elo, string version, PcsrRuleFormat format, bool rated,
            string minSupported, string modViolations, bool dirtyRules)
        {
            return PacketPrefix + "SYN|" + elo + "|" + version + "|" + (int)format + "|" + (rated ? "1" : "0")
                + "|" + CapPing + "|" + CurrentProtocolVersion + "|" + (minSupported ?? "")
                + "|" + (modViolations ?? "") + "|" + (dirtyRules ? "1" : "0");
        }

        public static string EncodeAck(int elo, string version, PcsrRuleFormat format, bool rated,
            string minSupported, string modViolations, bool dirtyRules)
        {
            return PacketPrefix + "ACK|" + elo + "|" + version + "|" + (int)format + "|" + (rated ? "1" : "0")
                + "|" + CapPing + "|" + CurrentProtocolVersion + "|" + (minSupported ?? "")
                + "|" + (modViolations ?? "") + "|" + (dirtyRules ? "1" : "0");
        }

        // 存活探测包: 无载荷, 只为刷新对端的"最近一次收到包"时间
        public static string EncodePing()
        {
            return PacketPrefix + "PING";
        }

        public static string EncodeVoteReq(int seed, int levelIndex, int route)
        {
            return PacketPrefix + "VOTE_REQ|" + seed + "|" + levelIndex + "|" + route;
        }

        public static string EncodeVoteYes(int seed, int levelIndex, int route)
        {
            return PacketPrefix + "VOTE_YES|" + seed + "|" + levelIndex + "|" + route;
        }

        public static string EncodeVoteNo()
        {
            return PacketPrefix + "VOTE_NO";
        }

        public static string EncodeRerollRoom(string roomCode, int seed, int levelIndex, int route)
        {
            return PacketPrefix + "REROLL_ROOM|" + roomCode + "|" + seed + "|" + levelIndex + "|" + route;
        }

        // 加入方就绪确认: 房主见到它才建新房
        public static string EncodeRerollReady()
        {
            return PacketPrefix + "REROLL_READY";
        }

        // 登顶宣告: 只带用时, 不带名次 (名次由双方用时比较得出, 不信任单方自述)
        public static string EncodePeak(long elapsedMs)
        {
            if (elapsedMs < 0) elapsedMs = 0;
            return PacketPrefix + "PEAK|" + elapsedMs;
        }

        // 阵亡宣告: 只带累计死亡次数 (用于对端区分"真阵亡"与"超时 dnf")
        public static string EncodeDied(int deaths)
        {
            if (deaths < 0) deaths = 0;
            return PacketPrefix + "DIED|" + deaths;
        }

        public static string EncodeVoid()
        {
            return PacketPrefix + "VOID";
        }

        public static string EncodeForfeit()
        {
            return PacketPrefix + "FORFEIT";
        }

        // 主动退出宣告 (ESC -> 返回主菜单)。无载荷: 语义固定为"我方主动离场, 等同认输"
        public static string EncodeLeave()
        {
            return PacketPrefix + "LEAVE";
        }

        // 解码规则与旧 OnLiveChatReceived 分支链严格对齐:
        // 未识别命令但带 elo 字段时返回 Kind=Unknown, 供握手同步逻辑复用
        public static bool TryDecode(string body, out PcsrPacket packet)
        {
            packet = new PcsrPacket();
            packet.Format = PcsrRuleFormat.StandardAllPeak;
            if (string.IsNullOrEmpty(body)) return false;
            if (!body.StartsWith(PacketPrefix, StringComparison.Ordinal)) return false;

            string[] parts = body.Split('|');
            if (parts.Length < 2) return false;

            string cmd = parts[1];

            if (cmd == "VOTE_REQ" && parts.Length >= 5)
            {
                packet.Kind = PcsrPacketKind.VoteReq;
                packet.Seed = ParseInt(parts[2]);
                packet.LevelIndex = ParseInt(parts[3]);
                packet.Route = ParseInt(parts[4]);
                return true;
            }
            if (cmd == "VOTE_NO")
            {
                packet.Kind = PcsrPacketKind.VoteNo;
                return true;
            }
            if (cmd == "VOTE_YES" && parts.Length >= 5)
            {
                packet.Kind = PcsrPacketKind.VoteYes;
                packet.Seed = ParseInt(parts[2]);
                packet.LevelIndex = ParseInt(parts[3]);
                packet.Route = ParseInt(parts[4]);
                return true;
            }
            if (cmd == "REROLL_READY")
            {
                packet.Kind = PcsrPacketKind.RerollReady;
                return true;
            }
            if (cmd == "REROLL_ROOM" && parts.Length >= 6)
            {
                packet.Kind = PcsrPacketKind.RerollRoom;
                packet.RoomCode = SanitizeRoomCode(parts[2]);
                packet.Seed = ParseInt(parts[3]);
                packet.LevelIndex = ParseInt(parts[4]);
                packet.Route = ParseInt(parts[5]);
                return true;
            }
            if (cmd == "PEAK" && parts.Length >= 3)
            {
                packet.Kind = PcsrPacketKind.Peak;
                long ms;
                if (long.TryParse(parts[2], out ms))
                {
                    packet.HasPeakMs = true;
                    packet.PeakMs = ms < 0 ? 0 : ms;
                }
                return true;
            }
            if (cmd == "DIED")
            {
                packet.Kind = PcsrPacketKind.Died;
                if (parts.Length >= 3) packet.Deaths = ParseInt(parts[2]);
                return true;
            }
            if (cmd == "PING")
            {
                packet.Kind = PcsrPacketKind.Ping;
                return true;
            }
            if (cmd == "VOID")
            {
                packet.Kind = PcsrPacketKind.Void;
                return true;
            }
            if (cmd == "FORFEIT")
            {
                packet.Kind = PcsrPacketKind.Forfeit;
                return true;
            }
            if (cmd == "LEAVE")
            {
                packet.Kind = PcsrPacketKind.Leave;
                return true;
            }

            // SYN/ACK/未知命令: elo 与 rated 为可选同步字段 (旧协议向后兼容)
            if (parts.Length < 4) return false;
            if (cmd == "SYN") packet.Kind = PcsrPacketKind.Syn;
            else if (cmd == "ACK") packet.Kind = PcsrPacketKind.Ack;
            else packet.Kind = PcsrPacketKind.Unknown;

            int elo;
            if (int.TryParse(parts[2], out elo))
            {
                packet.HasElo = true;
                packet.OpponentElo = elo;
            }
            // 字段 3 是插件版本 (EncodeSyn / EncodeAck 会写), 解码时也要还原, 否则收包侧永远拿不到
            if (!string.IsNullOrEmpty(parts[3]))
            {
                packet.PluginVersion = parts[3];
            }
            if (parts.Length >= 6)
            {
                packet.HasRatedFlag = true;
                packet.RatedFlag = parts[5] != "0";
                int fmtIdx = ParseInt(parts[4]);
                if (fmtIdx < 0) fmtIdx = 0;
                if (fmtIdx > 2) fmtIdx = 2;
                packet.Format = (PcsrRuleFormat)fmtIdx;
            }
            // 第 7 段是能力位 (旧对端没有这一段, 此时 HasPingCap 保持 false)
            if (parts.Length >= 7 && !string.IsNullOrEmpty(parts[6]))
            {
                packet.HasPingCap = parts[6].IndexOf(CapPing[0]) >= 0;
            }
            // 第 8 段是协议版本
            if (parts.Length >= 8 && !string.IsNullOrEmpty(parts[7]))
            {
                int proto = ParseInt(parts[7]);
                if (proto > 0)
                {
                    packet.HasProtocolVersion = true;
                    packet.ProtocolVersion = proto;
                }
            }
            // 第 9 段是对手转发的云端下限 (旧客户端没有这一段)
            if (parts.Length >= 9 && !string.IsNullOrEmpty(parts[8]))
            {
                packet.MinSupported = PcsrVersionGate.Sanitize(parts[8]);
            }
            // 第 10 段是对手自报的违规模组 GUID 列表
            if (parts.Length >= 10)
            {
                packet.HasModViolations = true;
                packet.ModViolations = parts[9] ?? "";
            }
            // 第 11 段是对手观测到的"房间带自定义规则"标志
            if (parts.Length >= 11 && !string.IsNullOrEmpty(parts[10]))
            {
                packet.HasDirtyRulesFlag = true;
                packet.DirtyRulesFlag = parts[10] != "0";
            }
            if (!packet.HasProtocolVersion)
            {
                packet.ProtocolVersion = LegacyProtocolVersion;
            }
            return true;
        }

        // 房间码清洗: 只保留字母数字并统一大写
        public static string SanitizeRoomCode(string code)
        {
            if (string.IsNullOrEmpty(code)) return "";
            char[] buf = new char[code.Length];
            int n = 0;
            for (int i = 0; i < code.Length; i++)
            {
                char c = code[i];
                if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))
                {
                    buf[n++] = char.ToUpperInvariant(c);
                }
            }
            return new string(buf, 0, n);
        }

        private static int ParseInt(string s)
        {
            int v;
            return int.TryParse(s, out v) ? v : 0;
        }
    }
}
