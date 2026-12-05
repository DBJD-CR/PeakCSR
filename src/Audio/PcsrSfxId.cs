using System.Collections.Generic;

namespace PeakCSR
{
    // 音效逻辑 ID: 与 assets/sfx 下的文件名解耦
    // 一个 ID 可能复用同一个音频文件 (note_pling 同时充当倒计时与投票音)
    public enum PcsrSfxId
    {
        // 匹配成功, 5 秒载图倒计时开始
        MatchReady,
        // 进图后服务端倒计时 3 / 2 / 1
        CountTick,
        // 倒计时归零, 正式开赛 (pitch 2.0)
        CountGo,
        // 本局判胜 / 判负
        MatchWin,
        MatchLose,
        // 完赛刷新 PB
        PbBreak,
        // 有玩家掉线导致对局作废
        Disconnect,
        // 对局内玩家聊天
        ChatNotify,
        // 换图投票 发起 / 通过 / 拒绝 / 超时
        VoteStart,
        VotePass,
        VoteReject,
        VoteTimeout,
        // UI 按钮点击
        UiClick,
        // PCSR 窗口 / 弹层 打开 / 关闭
        UiOpen,
        UiClose
    }

    public static class PcsrSfxCatalog
    {
        // ID -> 音频文件基名 (不含扩展名, 与 assets/sfx 一一对应)
        private static readonly Dictionary<PcsrSfxId, string> FileNames =
            new Dictionary<PcsrSfxId, string>
            {
                { PcsrSfxId.MatchReady, "match_ready" },
                { PcsrSfxId.CountTick, "note_pling" },
                { PcsrSfxId.CountGo, "note_pling" },
                { PcsrSfxId.MatchWin, "match_win" },
                { PcsrSfxId.MatchLose, "match_lose" },
                { PcsrSfxId.PbBreak, "pb_break" },
                { PcsrSfxId.Disconnect, "disconnect" },
                { PcsrSfxId.ChatNotify, "chat_notify" },
                { PcsrSfxId.VoteStart, "note_pling" },
                { PcsrSfxId.VotePass, "note_pling" },
                { PcsrSfxId.VoteReject, "vote_reject" },
                { PcsrSfxId.VoteTimeout, "vote_timeout" },
                { PcsrSfxId.UiClick, "ui_click" },
                { PcsrSfxId.UiOpen, "ui_open" },
                { PcsrSfxId.UiClose, "ui_close" }
            };

        // 探测顺序: OGG 优先 (解码器对短音效瞬态处理最好, 无编码前置静音)
        public static readonly string[] Extensions = { ".ogg", ".mp3", ".wav" };

        public static string FileNameOf(PcsrSfxId id)
        {
            string name;
            return FileNames.TryGetValue(id, out name) ? name : null;
        }

        // 同一音频文件可能被多个 ID 共用, 这里给出去重后的基名清单
        public static List<string> DistinctFileNames()
        {
            List<string> list = new List<string>();
            foreach (KeyValuePair<PcsrSfxId, string> kv in FileNames)
            {
                if (!list.Contains(kv.Value)) list.Add(kv.Value);
            }
            return list;
        }
    }
}
