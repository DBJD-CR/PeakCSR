namespace PeakCSR
{
    // 一次 PB 刷新的语义载体
    //
    // 存在的理由: PersonalBestService 原先只返回"刷新了几条", 无法区分
    //   a) 首次记录成绩 (之前没有这条 PB)
    //   b) 真正突破旧记录
    // 而 UI 的 toast 与音效只该为 (b) 播放, 否则每个新玩家第一次跑完就会被
    // 满屏"新纪录"刷脸。判定在领域层做, 因为只有那里知道旧值。
    public struct PbBreakage
    {
        // 哪一项 PB (整局 / 赛段 / 冲刺 / 天阶)
        public PbKey Key;
        // 旧成绩, 0 表示之前没有记录
        public long OldTimeMs;
        // 新成绩
        public long NewTimeMs;
        // 群系索引, 仅赛段与冲刺有意义; 整局 PB 为 -1
        public int BiomeIndex;
        // 天阶号, 仅天阶 PB 有意义; 其余为 0
        public int Ascent;

        // 是否是"真正突破" (有旧记录且更快)
        // 首次记录返回 false, 这样 toast 与音效都能靠它一句判掉
        public bool IsImprovement
        {
            get { return OldTimeMs > 0 && NewTimeMs > 0 && NewTimeMs < OldTimeMs; }
        }

        // 提升量 (毫秒), 无旧记录时为 0
        public long GainMs
        {
            get { return IsImprovement ? OldTimeMs - NewTimeMs : 0L; }
        }
    }
}
