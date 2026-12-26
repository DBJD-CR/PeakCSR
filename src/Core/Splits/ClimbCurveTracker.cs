using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // 攀爬曲线采样点: T = 开赛后经过的毫秒, P = 进度千分比 (0..1000)
    public struct ClimbCurvePoint
    {
        public long T;
        public int P;
    }

    // 攀爬曲线关键事件节点: K = "death" | "petrify" | "down", T = 相对开赛毫秒, P = 进度千分比
    public sealed class ClimbCurveEvent
    {
        public string K = "";
        public long T;
        public int P;
    }

    // 本局双方的"进度-时间"曲线采集器 (网站战报详情的攀爬曲线数据源)
    //
    // 设计约束:
    //   1) 只存进度千分比与相对时间, 不含坐标 / 种子 / 后续路线, 不会剧透地图
    //   2) 采样稀疏 (>= 2s 一个点, 进度突变时放宽), 单局上限固定, 内存与上传体积都有界
    //   3) 上传前等距抽稀, 首尾点必保留; 登顶时刻由 Seal*Finish 以权威用时补一个 100% 终点
    public sealed class ClimbCurveTracker
    {
        // 两个相邻采样的最小间隔; 进度跳变超过 MinJumpPermille 时不受此限
        private const long MinIntervalMs = 2000L;
        private const int MinJumpPermille = 15;
        // 孤立回退毛刺判定: 骤降超过该千分比后短时间内恢复则丢弃
        private const int SpikeDropPermille = 100;
        // 单人原始采样上限 (2s 一个点约 2 小时)
        private const int MaxRawPoints = 3600;
        // 上传点数上限 (与云端 sanitizeCurveJson 的 400 保持余量)
        public const int MaxUploadPoints = 240;
        public const int MaxEvents = 32;
        private const long MinEventGapMs = 10000L;

        private readonly List<ClimbCurvePoint> _self = new List<ClimbCurvePoint>();
        private readonly List<ClimbCurvePoint> _opp = new List<ClimbCurvePoint>();
        private readonly List<ClimbCurveEvent> _selfEvents = new List<ClimbCurveEvent>();
        private readonly List<ClimbCurveEvent> _oppEvents = new List<ClimbCurveEvent>();

        public int SelfCount { get { return _self.Count; } }
        public int OppCount { get { return _opp.Count; } }

        public void Clear()
        {
            _self.Clear();
            _opp.Clear();
            _selfEvents.Clear();
            _oppEvents.Clear();
        }

        public void RecordSelf(long elapsedMs, float progress01)
        {
            Add(_self, elapsedMs, progress01);
        }

        public void RecordOpp(long elapsedMs, float progress01)
        {
            Add(_opp, elapsedMs, progress01);
        }

        public void RecordSelfEvent(string kind, long elapsedMs, float progress01)
        {
            AddEvent(_selfEvents, kind, elapsedMs, progress01);
        }

        public void RecordOppEvent(string kind, long elapsedMs, float progress01)
        {
            AddEvent(_oppEvents, kind, elapsedMs, progress01);
        }

        // 我方登顶: 用权威完赛用时补一个 100% 终点
        public void SealSelfFinish(long peakMs)
        {
            Seal(_self, peakMs);
        }

        // 对手登顶 (对手 PEAK 包用时)
        public void SealOppFinish(long peakMs)
        {
            Seal(_opp, peakMs);
        }

        public long[][] ExportSelf()
        {
            return Export(_self);
        }

        public long[][] ExportOpp()
        {
            return Export(_opp);
        }

        public List<ClimbCurveEvent> ExportSelfEvents()
        {
            return _selfEvents.Count > 0 ? new List<ClimbCurveEvent>(_selfEvents) : null;
        }

        public List<ClimbCurveEvent> ExportOppEvents()
        {
            return _oppEvents.Count > 0 ? new List<ClimbCurveEvent>(_oppEvents) : null;
        }

        private static void AddEvent(List<ClimbCurveEvent> list, string kind, long elapsedMs, float progress01)
        {
            if (string.IsNullOrEmpty(kind) || elapsedMs <= 0L) return;
            if (kind != "death" && kind != "petrify" && kind != "down") return;
            if (list.Count >= MaxEvents) return;
            if (float.IsNaN(progress01) || float.IsInfinity(progress01)) progress01 = 0f;
            int p = (int)Math.Round(Math.Min(1f, Math.Max(0f, progress01)) * 1000f);
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].K == kind)
                {
                    if (kind == "death" && elapsedMs - list[i].T < 3000L) return;
                    if (kind != "death" && elapsedMs - list[i].T < MinEventGapMs) return;
                    break;
                }
            }
            list.Add(new ClimbCurveEvent { K = kind, T = elapsedMs, P = p });
        }

        private static void Add(List<ClimbCurvePoint> list, long elapsedMs, float progress01)
        {
            if (elapsedMs <= 0L) return;
            if (float.IsNaN(progress01) || float.IsInfinity(progress01)) return;
            int p = (int)Math.Round(Math.Min(1f, Math.Max(0f, progress01)) * 1000f);
            if (list.Count > 0)
            {
                ClimbCurvePoint last = list[list.Count - 1];
                if (elapsedMs <= last.T) return;
                if (elapsedMs - last.T < MinIntervalMs && Math.Abs(p - last.P) < MinJumpPermille) return;
            }
            if (list.Count >= MaxRawPoints) return;
            list.Add(new ClimbCurvePoint { T = elapsedMs, P = p });
        }

        private static void Seal(List<ClimbCurvePoint> list, long peakMs)
        {
            if (peakMs <= 0L) return;
            // 终点必须晚于最后一个采样点, 否则丢掉该采样点 (权威用时优先)
            while (list.Count > 0 && list[list.Count - 1].T >= peakMs)
            {
                list.RemoveAt(list.Count - 1);
            }
            list.Add(new ClimbCurvePoint { T = peakMs, P = 1000 });
        }

        // 剔除孤立回退毛刺: 骤降后极短时间内恢复原高位视为脏采样
        // 窗口只覆盖单次瞬时脏采样; 摔落后的真实回落 (哪怕几秒后爬回) 必须原样保留
        private const long SpikeRecoverMaxMs = 5000L;

        private static List<ClimbCurvePoint> DropIsolatedDips(List<ClimbCurvePoint> src)
        {
            int n = src.Count;
            if (n < 3) return src;
            List<ClimbCurvePoint> outList = new List<ClimbCurvePoint>(n);
            outList.Add(src[0]);
            int i = 1;
            while (i < n)
            {
                ClimbCurvePoint prev = outList[outList.Count - 1];
                ClimbCurvePoint beforePrev = outList.Count >= 2 ? outList[outList.Count - 2] : prev;
                ClimbCurvePoint cur = src[i];
                int dip = prev.P - cur.P;
                bool sudden = outList.Count < 2 || prev.P >= beforePrev.P - 1;
                if (dip < SpikeDropPermille || !sudden)
                {
                    outList.Add(cur);
                    i++;
                    continue;
                }
                int j = i + 1;
                while (j < n && src[j].P < prev.P - SpikeDropPermille && src[j].T - cur.T <= SpikeRecoverMaxMs)
                {
                    j++;
                }
                bool recovered = j < n
                    && src[j].T - cur.T <= SpikeRecoverMaxMs
                    && src[j].P >= prev.P - SpikeDropPermille;
                if (recovered)
                {
                    i = j;
                    continue;
                }
                outList.Add(cur);
                i++;
            }
            return outList;
        }

        // 导出为 [[t, p], ...]; 点数不足 2 不上传 (画不出曲线)
        private static long[][] Export(List<ClimbCurvePoint> list)
        {
            if (list == null) return null;
            List<ClimbCurvePoint> cleaned = DropIsolatedDips(list);
            int n = cleaned.Count;
            if (n < 2) return null;
            int take = n <= MaxUploadPoints ? n : MaxUploadPoints;
            long[][] result = new long[take][];
            for (int i = 0; i < take; i++)
            {
                int idx = take == n ? i : (int)Math.Round(i * (double)(n - 1) / (take - 1));
                ClimbCurvePoint pt = cleaned[idx];
                result[i] = new long[] { pt.T, pt.P };
            }
            return result;
        }
    }
}
