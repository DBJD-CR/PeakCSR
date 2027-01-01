using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // 赛段进度边界快照 (代价轴口径)
    //
    // 职责: 把"第 i 段在整条路线代价轴上的起点/终点"预先算好, 供战报的
    //       "止步 XX%" 使用。
    //
    // 使用边界坐标 -> 累计代价 (与主进度同一个 TryProjectToCost),
    //   玩家位置 -> 累计代价 (同一个函数)。两边同一把尺子, 段内比例不可能打架
    public sealed class SegmentProgressPlan
    {
        // 段数, 与 BiomeSegmenter.Build 的输出一一对应
        public int Count;

        // 段 i 在代价轴上的起止, 长度 = Count + 1
        // Bound[i] 是第 i 段的起点代价, Bound[i + 1] 是第 i 段的终点代价
        //
        // 注意 Bound[0] 不一定是 0: 单群系赛制下路线起点本身就在某个进度点上,
        // 出生点到该点之间没有任何"本局赛段", 那一段代价不属于任何一段
        public float[] Bound;

        // 锚点链总代价 (与主进度 Total 完全一致)
        public float Total;

        // 边界是否可信。false 表示锚点链取不到或边界退化成零宽, 调用方必须放弃计算
        public bool Valid;

        // 每段至少保留的代价宽度: 低于它的段无法定义段内比例
        private const float MinSpanCost = 1f;

        public static readonly SegmentProgressPlan Invalid = new SegmentProgressPlan();

        private SegmentProgressPlan()
        {
            Count = 0;
            Bound = new float[0];
            Total = 0f;
            Valid = false;
        }

        private SegmentProgressPlan(int count)
        {
            Count = count;
            Bound = new float[count + 1];
            Total = 0f;
            Valid = false;
        }

        // 构建参数全部来自赛中一定可用的数据源
        //
        // segments: 本局段模型 (顺序与路线一致)
        // anchors:  本局路线锚点链 (与主攀爬进度用的是同一条)
        public static SegmentProgressPlan Build(List<BiomeSegment> segments, ProgressAnchor[] anchors)
        {
            if (segments == null || segments.Count == 0 || anchors == null || anchors.Length < 2)
            {
                return Invalid;
            }

            // 天底是独立坐标空间, 不在主山锚点链上, 不能参与代价轴投影
            int usable = segments.Count;
            while (usable > 0 && string.Equals(segments[usable - 1].Key, "NADIR", StringComparison.Ordinal))
            {
                usable--;
            }
            if (usable <= 0) return Invalid;

            // 与主进度共用同一条预计算链, 数值保证逐位一致
            ProgressProjection.PreparedChain chain;
            if (!ProgressProjection.TryPrepare(anchors, out chain) || chain == null
                || chain.Count < 2 || chain.Total <= 1f)
            {
                return Invalid;
            }

            SegmentProgressPlan plan = new SegmentProgressPlan(usable);
            plan.Total = chain.Total;

            // 段 0 的起点: 用段模型自己的起点坐标, 而不是硬编码 0
            // 全山赛制下它是首个进度点 (紧邻入口篝火), 单群系下它就是跳段落点
            float firstStart;
            if (!TryCostAt(chain, segments[0], true, out firstStart)) return Invalid;
            plan.Bound[0] = firstStart;

            // 段 i 的终点 = 段 i+1 的起点, 全部投影到同一条代价轴
            for (int i = 0; i < usable; i++)
            {
                float endCost;
                if (!TryCostAt(chain, segments[i], false, out endCost)) return Invalid;
                plan.Bound[i + 1] = endCost;
            }

            // 末段终点必须落在链末端: 登顶/点亮出口篝火时主进度就是 1.0
            plan.Bound[plan.Count] = chain.Total;

            // 到这一步所有边界都在 [0, Total] 内, 但仍可能因为边界过密而退化
            for (int i = 0; i <= plan.Count; i++)
            {
                if (float.IsNaN(plan.Bound[i])) return Invalid;
                if (plan.Bound[i] < 0f) plan.Bound[i] = 0f;
                if (plan.Bound[i] > chain.Total) plan.Bound[i] = chain.Total;
            }

            // 严格单调化: 段边界必须至少相差 MinSpanCost, 否则相除会爆
            // 末段不允许被推移 (它必须精确等于 Total), 所以从后往前收紧
            for (int i = plan.Count - 1; i >= 0; i--)
            {
                float limit = plan.Bound[i + 1] - MinSpanCost;
                if (plan.Bound[i] > limit) plan.Bound[i] = limit;
            }
            // 反向收紧可能把段 0 推到负数, 说明段数超过了链能表达的分辨力
            if (plan.Bound[0] < 0f) return Invalid;
            // 再正向确认一次严格递增
            for (int i = 1; i <= plan.Count; i++)
            {
                if (plan.Bound[i] <= plan.Bound[i - 1]) return Invalid;
            }

            plan.Valid = true;
            return plan;
        }

        // 主山直线代价轴版本: 与主山 LineProgressRoute 主进度共用同一把尺,
        // 单群系主进度走锚点链, 不调用本方法, 仍走上面的 Build (避免单群系止步比例回归)。
        public static SegmentProgressPlan BuildLinear(List<BiomeSegment> segments, LineProgressAxis axis)
        {
            if (!axis.Valid || axis.Total <= 1f || segments == null || segments.Count == 0) return Invalid;

            int usable = segments.Count;
            while (usable > 0 && string.Equals(segments[usable - 1].Key, "NADIR", StringComparison.Ordinal))
            {
                usable--;
            }
            if (usable <= 0) return Invalid;

            SegmentProgressPlan plan = new SegmentProgressPlan(usable);
            plan.Total = axis.Total;
            if (!TryLineCostAt(axis, segments[0], true, out plan.Bound[0])) return Invalid;
            for (int i = 0; i < usable; i++)
            {
                float endCost;
                if (!TryLineCostAt(axis, segments[i], false, out endCost)) return Invalid;
                plan.Bound[i + 1] = endCost;
            }
            plan.Bound[plan.Count] = axis.Total;
            NormalizeBounds(plan, axis.Total);
            return plan;
        }

        private static bool TryLineCostAt(LineProgressAxis axis, BiomeSegment seg, bool atStart, out float cost)
        {
            cost = 0f;
            if (atStart && !seg.HasStartPos) return false;
            if (!atStart && !seg.HasEndPos) return false;

            // 边界坐标与玩家坐标同尺: LineProgressAxis.CostAt 含 |Tx - x| 项,
            // 用真实 X 投影才能与 lineAxis.Compute(center.x, ...) 严格对齐
            float x = atStart ? seg.StartX : seg.EndX;
            float z = atStart ? seg.StartZ : seg.EndZ;
            float y = atStart ? seg.StartY : seg.EndY;
            cost = axis.CostAt(x, y, z);
            return true;
        }

        private static void NormalizeBounds(SegmentProgressPlan plan, float total)
        {
            for (int i = 0; i <= plan.Count; i++)
            {
                if (float.IsNaN(plan.Bound[i])) plan.Bound[i] = 0f;
                if (plan.Bound[i] < 0f) plan.Bound[i] = 0f;
                if (plan.Bound[i] > total) plan.Bound[i] = total;
            }
            for (int i = plan.Count - 1; i >= 0; i--)
            {
                float limit = plan.Bound[i + 1] - MinSpanCost;
                if (plan.Bound[i] > limit) plan.Bound[i] = limit;
            }
            if (plan.Bound[0] < 0f)
            {
                plan.Valid = false;
                return;
            }
            for (int i = 1; i <= plan.Count; i++)
            {
                if (plan.Bound[i] <= plan.Bound[i - 1])
                {
                    plan.Valid = false;
                    return;
                }
            }
            plan.Valid = true;
        }

        // 段端点 -> 累计代价
        //
        // 端点坐标缺失时返回 false: 宁可整份快照作废也不外推
        private static bool TryCostAt(
            ProgressProjection.PreparedChain chain, BiomeSegment seg, bool atStart, out float cost)
        {
            cost = 0f;
            bool hasPos = atStart ? seg.HasStartPos : seg.HasEndPos;
            if (!hasPos) return false;
            float y = atStart ? seg.StartY : seg.EndY;
            float z = atStart ? seg.StartZ : seg.EndZ;
            return ProgressProjection.TryProjectToCost(chain, y, z, out cost);
        }

        // 计算"未到达某段"时该段内的爬升比例
        //
        // travelledCost: 玩家当前沿链的累计代价 (ProgressSample.Travelled)
        //
        // 三种结果严格互斥, 覆盖整个实数轴, 不会出现自相矛盾的 "止步 100%":
        //   travelled <= 段起点  -> 0   (这段一步没走)
        //   travelled >= 段终点  -> 0   (这段已经走完, 不该显示"止步")
        //   其余                 -> 段内线性比例 (0,1) 开区间
        public float FractionWithin(int index, float travelledCost)
        {
            if (!Valid) return 0f;
            if (index < 0 || index >= Count) return 0f;
            if (float.IsNaN(travelledCost)) return 0f;

            float start = Bound[index];
            float end = Bound[index + 1];
            float span = end - start;
            // 零长度段无法定义段内比例
            if (span <= 0.0001f) return 0f;

            if (travelledCost <= start) return 0f;
            // 越过段终点说明这一段已经通过, 没有"止步"可言
            if (travelledCost >= end) return 0f;

            float fraction = (travelledCost - start) / span;
            if (fraction < 0f) return 0f;
            if (fraction > 1f) return 1f;
            return fraction;
        }

        // 主进度 (0..1) -> 累计代价
        public float ProgressToCost(float progress01)
        {
            if (!Valid || Total <= 0.01f) return 0f;
            if (float.IsNaN(progress01)) return 0f;
            if (progress01 < 0f) progress01 = 0f;
            if (progress01 > 1f) progress01 = 1f;
            return progress01 * Total;
        }

        // 诊断用: 段 i 在整条路线上的进度区间 (0..1), 便于与主进度对照
        public bool TryGetProgressSpan(int index, out float start01, out float end01)
        {
            start01 = 0f;
            end01 = 0f;
            if (!Valid || Total <= 0.01f) return false;
            if (index < 0 || index >= Count) return false;
            start01 = Bound[index] / Total;
            end01 = Bound[index + 1] / Total;
            return true;
        }
    }
}
