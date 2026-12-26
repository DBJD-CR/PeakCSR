using System;

namespace PeakCSR
{
    // 进度点的轻量投影 (避免 Core 层反射游戏类型)
    public struct ProgressPointInfo
    {
        public bool HasPosition;
        // 3D 坐标: 平路段与垂直段都要参与归一化
        public float X;
        public float Y;
        public float Z;
        public bool IsNadir;
        // 该点所属群系在本次地图中的序号 (用于按群系统计段数)
        public int Biome;
        // 段名真值
        public string Title;
        // 群系枚举原始值, 用于反查该点属于本次地图的第几个 Segment
        public int BiomeRaw;
    }

    // 路线锚点: 本局必须依次经过的一个真实世界坐标
    //
    // PointIndex >= 0 表示来自某个进度点; -1 表示来自篝火或出生点。
    // IsSummit 表示"到达这里就等于登顶完赛"。
    public struct ProgressAnchor
    {
        public float X;
        public float Y;
        public float Z;
        public int PointIndex;
        public bool IsSummit;
    }

    // 一次采样结果 (含诊断字段)
    public struct ProgressSample
    {
        public bool Valid;
        public float Progress;
        public float Travelled;
        public float Total;
        // 玩家落在第几段 (清洗后主轴链的下标, 1 起)
        public int SegmentIndex;
        // 段内位置 (代价比, 0..1)
        public float SegmentT;
        // 诊断: 本次采样使用的主轴 (AxisZ / AxisY)
        public int Axis;
        // 诊断: 被清洗掉的"沿主轴不推进"锚点数
        public int DroppedAnchors;
    }

    // 起终点直线代价轴: 全山主山段与单群系共用 (天底阶段仍由独立 Y 区间接管)
    // 纯函数、无中间段号切换; S 与 T 固定后, 进度 = 1 - 玩家到 T 的加权剩余代价 / S->T 总代价。
    // 对 X/Y/Z 全局 Lipschitz 连续, 绕路偏离峰顶连线会有轻微代价, 跨群系/点灯不触发跳变。
    public struct LineProgressAxis
    {
        public bool Valid;
        public float Sx;
        public float Sy;
        public float Sz;
        public float Tx;
        public float Ty;
        public float Tz;
        public float Total;
        public float ClimbWeight;
        public float DownWeight;

        public static bool TryCreate(
            float sx, float sy, float sz, float tx, float ty, float tz,
            float climbWeight, float downWeight, out LineProgressAxis axis)
        {
            axis = new LineProgressAxis();
            if (float.IsNaN(sx) || float.IsNaN(sy) || float.IsNaN(sz)
                || float.IsNaN(tx) || float.IsNaN(ty) || float.IsNaN(tz)) return false;
            if (float.IsInfinity(sx) || float.IsInfinity(sy) || float.IsInfinity(sz)
                || float.IsInfinity(tx) || float.IsInfinity(ty) || float.IsInfinity(tz)) return false;
            if (climbWeight <= 0f || downWeight <= 0f || float.IsNaN(climbWeight) || float.IsNaN(downWeight)) return false;

            float dz = tz - sz;
            float dy = ty - sy;
            // 终点必须显著高于且在 Z 向位于起点前方 (兼容全山与单段路线跨度), 否则说明点表尚未就绪或取错终点
            if (dz < 10f || dy < 20f) return false;

            axis.Valid = true;
            axis.Sx = sx;
            axis.Sy = sy;
            axis.Sz = sz;
            axis.Tx = tx;
            axis.Ty = ty;
            axis.Tz = tz;
            axis.ClimbWeight = climbWeight;
            axis.DownWeight = downWeight;
            axis.Total = axis.RemainingCost(sx, sy, sz);
            return axis.Total > 1f;
        }

        private float RemainingCost(float px, float py, float pz)
        {
            float dy = Ty - py;
            float weightedY = dy >= 0f ? dy * ClimbWeight : -dy * DownWeight;
            return Math.Abs(Tx - px) + Math.Abs(Tz - pz) + weightedY;
        }

        // 累计已付代价 (与 SegmentProgressPlan.Bound 同一量纲)
        public float CostAt(float px, float py, float pz)
        {
            if (!Valid) return 0f;
            float cost = Total - RemainingCost(px, py, pz);
            if (float.IsNaN(cost) || float.IsInfinity(cost)) return 0f;
            if (cost < 0f) cost = 0f;
            if (cost > Total) cost = Total;
            return cost;
        }

        public float Compute(float px, float py, float pz)
        {
            if (!Valid || Total <= 0f) return 0f;
            if (float.IsNaN(px) || float.IsNaN(py) || float.IsNaN(pz)) return 0f;
            return CostAt(px, py, pz) / Total;
        }
    }

    public static class LineProgressRoute
    {
        // 按路线语义解析直线轴起终点:
        //   起点 S: 链首入口篝火 (route=0 为海岸入口篝火; 单群系为本段入口篝火)
        //   终点 T: route<=0 或 route>=4 (全山/火山/雾沼) 取 IsSummit 的 PEAK 峰顶进度点;
        //           route 1..3 (海岸/雨林森蕈/雪山方山) 取链尾点亮即完赛的出口篝火 (非 summit)
        // 若终点类型与路线语义不符 (例如出口篝火尚未加载), 返回 false 由调用方回退原锚点链。
        public static bool TryBuildAxis(ProgressAnchor[] anchors, int route, out LineProgressAxis axis)
        {
            axis = new LineProgressAxis();
            if (route < 0 || anchors == null || anchors.Length < 2) return false;

            bool needSummitEnd = route <= 0 || route >= 4;
            ProgressAnchor s = anchors[0];
            ProgressAnchor t;
            if (needSummitEnd)
            {
                t = new ProgressAnchor();
                bool foundSummit = false;
                for (int i = anchors.Length - 1; i >= 0; i--)
                {
                    if (anchors[i].IsSummit)
                    {
                        t = anchors[i];
                        foundSummit = true;
                        break;
                    }
                }
                if (!foundSummit) return false;
            }
            else
            {
                // 单段篝火收尾路线: 末锚点必须是出口篝火, 不能是峰顶点
                t = anchors[anchors.Length - 1];
                if (t.IsSummit) return false;
            }

            return LineProgressAxis.TryCreate(
                s.X, s.Y, s.Z, t.X, t.Y, t.Z,
                ProgressProjection.ClimbWeight, ProgressProjection.DownWeight, out axis);
        }
    }

    // 进度几何计算，度量用可加的线性代价
    public static class ProgressProjection
    {
        // 垂直位移权重: 每 1 米"向上"海拔按这么多米路程计入
        public const float ClimbWeight = 5f;

        // 下降权重: 下坡也要花时间(控速防摔), 但远小于爬升
        public const float DownWeight = 1f;

        // 沿主轴推进量小于此值的锚点视为"原地重复点", 不单独成段
        // 海岸路线入口篝火压在首个进度点上 (z -363 -> -364) 就是这种点
        public const float MinAxisAdvance = 5f;

        public const int AxisZ = 0;
        public const int AxisY = 1;

        // 复用缓冲区: 本方法每帧会被 UI 多次调用, 避免持续分配
        private const int MaxChain = 64;

        // 预计算链
        public sealed class PreparedChain
        {
            public ProgressAnchor[] Source;
            public int Axis;
            public int Count;
            public int Dropped;
            public float Total;
            public float[] AxisPos;
            public float[] Cum;
            public float[] Own;
            public ProgressAnchor[] Kept;
        }

        // 构建一次成本与 BuildMonotonicChain 相当, 但之后每帧只需常数级工作
        public static bool TryPrepare(ProgressAnchor[] anchors, out PreparedChain chain)
        {
            chain = null;
            if (anchors == null || anchors.Length < 2) return false;

            int axis = ChooseAxis(anchors);
            int cap = anchors.Length < MaxChain ? anchors.Length : MaxChain;

            float[] axisPos = new float[cap];
            float[] cum = new float[cap];
            float[] own = new float[cap];
            ProgressAnchor[] kept = new ProgressAnchor[cap];

            kept[0] = anchors[0];
            axisPos[0] = AxisValue(anchors[0], axis);
            cum[0] = 0f;
            own[0] = 0f;
            int count = 1;
            int dropped = 0;

            for (int k = 1; k < anchors.Length; k++)
            {
                float here = AxisValue(anchors[k], axis);

                // 与 BuildMonotonicChain 完全同一口径
                if (here - axisPos[count - 1] < MinAxisAdvance)
                {
                    dropped++;
                    continue;
                }

                if (count >= MaxChain) return false;

                cum[count] = cum[count - 1] + own[count - 1];
                own[count] = StepCost(kept[count - 1], anchors[k]);
                axisPos[count] = here;
                kept[count] = anchors[k];
                count++;
            }

            if (count < 2) return false;

            float total = cum[count - 1] + own[count - 1];
            if (total <= 1f) return false;

            PreparedChain built = new PreparedChain();
            built.Source = anchors;
            built.Axis = axis;
            built.Count = count;
            built.Dropped = dropped;
            built.Total = total;
            built.AxisPos = axisPos;
            built.Cum = cum;
            built.Own = own;
            built.Kept = kept;
            chain = built;
            return true;
        }

        // 世界坐标 -> 沿链累计代价
        public static bool TryProjectToCost(PreparedChain chain, float py, float pz, out float cost)
        {
            cost = 0f;
            if (chain == null || chain.Count < 2) return false;
            if (float.IsNaN(py) || float.IsNaN(pz)) return false;

            float playerAxis = chain.Axis == AxisZ ? pz : py;
            int seg = LocateSegmentIn(chain.AxisPos, chain.Count, playerAxis);
            float t = SegmentCostRatioIn(chain.Own, chain.Kept, seg, py, pz);
            float paid = chain.Cum[seg] + t * chain.Own[seg];

            if (float.IsNaN(paid) || float.IsInfinity(paid)) return false;
            if (paid < 0f) paid = 0f;
            if (paid > chain.Total) paid = chain.Total;
            cost = paid;
            return true;
        }

        // 与 ComputeByAnchors 数值完全一致, 只是跳过了链构建
        public static ProgressSample ComputeByPrepared(PreparedChain chain, float px, float py, float pz)
        {
            ProgressSample sample = new ProgressSample();
            if (chain == null || chain.Count < 2) return sample;
            if (float.IsNaN(px) || float.IsNaN(py) || float.IsNaN(pz)) return sample;

            sample.Axis = chain.Axis;
            sample.DroppedAnchors = chain.Dropped;

            float playerAxis = chain.Axis == AxisZ ? pz : py;

            int seg = LocateSegmentIn(chain.AxisPos, chain.Count, playerAxis);
            float t = SegmentCostRatioIn(chain.Own, chain.Kept, seg, py, pz);

            float travelled = chain.Cum[seg] + t * chain.Own[seg];
            float result = travelled / chain.Total;
            if (float.IsNaN(result) || float.IsInfinity(result)) return sample;
            if (result < 0f) result = 0f;
            if (result > 1f) result = 1f;

            sample.Valid = true;
            sample.Progress = result;
            sample.Travelled = travelled;
            sample.Total = chain.Total;
            sample.SegmentIndex = seg;
            sample.SegmentT = t;
            return sample;
        }
        private static readonly ProgressAnchor[] _keptBuf = new ProgressAnchor[MaxChain];
        private static readonly float[] _axisBuf = new float[MaxChain];
        // _cumBuf[i]: 第 i 段起点的累积代价
        private static readonly float[] _cumBuf = new float[MaxChain];
        // _ownBuf[i]: 第 i 段自身的代价 (上一保留点 -> 本保留点)
        private static readonly float[] _ownBuf = new float[MaxChain];

        // 采样进度。纯函数, 不依赖上一帧状态
        public static ProgressSample ComputeByAnchors(ProgressAnchor[] anchors, float px, float py, float pz)
        {
            ProgressSample sample = new ProgressSample();
            if (anchors == null || anchors.Length < 2) return sample;
            if (float.IsNaN(px) || float.IsNaN(py) || float.IsNaN(pz)) return sample;

            // 主轴: 跨度大的那个轴就是推进方向 (仅用于定段与清洗, 不参与代价)
            int axis = ChooseAxis(anchors);
            sample.Axis = axis;
            float playerAxis = axis == AxisZ ? pz : py;

            // 清洗锚点, 得到严格递增的主轴链
            int count;
            int dropped;
            if (!BuildMonotonicChain(anchors, axis, out count, out dropped)) return sample;
            sample.DroppedAnchors = dropped;

            float total = _cumBuf[count - 1] + _ownBuf[count - 1];
            // 锚点几乎全部重合说明链取错了 (例如入口/出口篝火查成同一个)
            if (total <= 1f) return sample;

            // 1) 主轴决定段号
            int seg = LocateSegment(count, playerAxis);

            // 2) 段内用代价比决定走了多少 (与段长同一口径, 天然对齐)
            float t = SegmentCostRatio(seg, py, pz);

            float travelled = _cumBuf[seg] + t * _ownBuf[seg];
            float result = travelled / total;
            // 坐标异常 (NaN) 会让整条计算链产出 NaN, 这里判定为本次采样无效,
            // 交给调用方回退, 而不是把一个 NaN 当成合法进度往上传
            if (float.IsNaN(result) || float.IsInfinity(result)) return sample;
            if (result < 0f) result = 0f;
            if (result > 1f) result = 1f;

            sample.Valid = true;
            sample.Progress = result;
            sample.Travelled = travelled;
            sample.Total = total;
            sample.SegmentIndex = seg;
            sample.SegmentT = t;
            return sample;
        }

        // 主轴 = 跨度更大的那个轴。Z 是常规水平推进方向,
        // 纯竖井/竖直路线 Z 跨度小, 会自动切到 Y 当主轴
        private static int ChooseAxis(ProgressAnchor[] anchors)
        {
            float zMin = float.MaxValue, zMax = float.MinValue;
            float yMin = float.MaxValue, yMax = float.MinValue;
            for (int i = 0; i < anchors.Length; i++)
            {
                float z = anchors[i].Z;
                float y = anchors[i].Y;
                if (z < zMin) zMin = z;
                if (z > zMax) zMax = z;
                if (y < yMin) yMin = y;
                if (y > yMax) yMax = y;
            }
            return (zMax - zMin) >= (yMax - yMin) ? AxisZ : AxisY;
        }

        private static float AxisValue(ProgressAnchor a, int axis)
        {
            return axis == AxisZ ? a.Z : a.Y;
        }

        // 保留首点, 之后只保留"沿主轴推进 >= MinAxisAdvance"的点。
        //
        // 被丢弃锚点只做去重, 不贡献任何代价
        private static bool BuildMonotonicChain(ProgressAnchor[] src, int axis, out int count, out int dropped)
        {
            count = 0;
            dropped = 0;
            if (src == null || src.Length < 2) return false;

            _keptBuf[0] = src[0];
            _axisBuf[0] = AxisValue(src[0], axis);
            _cumBuf[0] = 0f;
            _ownBuf[0] = 0f;
            count = 1;

            for (int k = 1; k < src.Length; k++)
            {
                float here = AxisValue(src[k], axis);

                // 反向点 (here < last) 与原地重复点一样不单独成段
                if (here - _axisBuf[count - 1] < MinAxisAdvance)
                {
                    dropped++;
                    continue;
                }

                if (count >= MaxChain) return false;

                _cumBuf[count] = _cumBuf[count - 1] + _ownBuf[count - 1];
                // 段代价 = 上一保留点到本保留点的直线代价, 与分子口径完全一致
                _ownBuf[count] = StepCost(_keptBuf[count - 1], src[k]);
                _axisBuf[count] = here;
                _keptBuf[count] = src[k];
                count++;
            }

            return count >= 2;
        }

        // 主轴严格递增, 玩家落点唯一确定一段 (只返回段号, 段内位置交给代价比)
        private static int LocateSegment(int count, float playerAxis)
        {
            return LocateSegmentIn(_axisBuf, count, playerAxis);
        }

        // 共用实现: 数组版与静态缓冲版必须是同一套判定, 否则两条路径会给出不同段号
        private static int LocateSegmentIn(float[] axisBuf, int count, float playerAxis)
        {
            int last = count - 1;
            if (playerAxis <= axisBuf[0]) return 1;
            if (playerAxis >= axisBuf[last]) return last;

            for (int i = 1; i <= last; i++)
            {
                if (playerAxis < axisBuf[i]) return i;
            }
            return last;
        }

        // 段内位置 = 玩家已付代价 / 本段总代价
        //
        // 分子与分母用同一个 StepCost, 所以:
        //   玩家正好在段起点 -> 0
        //   玩家正好在段终点 -> 1 (与下一段的 0 无缝衔接)
        // 横向偏离不产生任何代价, 不会让进度虚高
        private static float SegmentCostRatio(int seg, float py, float pz)
        {
            return SegmentCostRatioIn(_ownBuf, _keptBuf, seg, py, pz);
        }

        private static float SegmentCostRatioIn(float[] ownBuf, ProgressAnchor[] keptBuf, int seg, float py, float pz)
        {
            float own = ownBuf[seg];
            if (own <= 0.0001f) return 0f;

            ProgressAnchor a = keptBuf[seg - 1];
            float paid = StepCost(pz - a.Z, py - a.Y);

            float t = paid / own;
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;
            return t;
        }

        // 单腿代价: 水平推进按 1 计, 爬升按 ClimbWeight 计, 下降按 DownWeight 计
        //
        // 只用 Z 作为水平项, 不用 X
        private static float StepCost(float dz, float dy)
        {
            return Math.Abs(dz) + WeightedDy(dy);
        }

        private static float StepCost(ProgressAnchor a, ProgressAnchor b)
        {
            return StepCost(b.Z - a.Z, b.Y - a.Y);
        }

        private static float WeightedDy(float dy)
        {
            return dy >= 0f ? dy * ClimbWeight : -dy * DownWeight;
        }

        // 诊断用: 完整描述真实计算口径 (主轴 / 丢弃点 / 每段 dy dz 与代价占比)
        // 只读, 不参与任何判定
        public static string ChainSummary(ProgressAnchor[] anchors)
        {
            if (anchors == null || anchors.Length < 2) return "(锚点不足)";

            int axis = ChooseAxis(anchors);
            int count;
            int dropped;
            if (!BuildMonotonicChain(anchors, axis, out count, out dropped)) return "(清洗后不足 2 点)";

            float total = _cumBuf[count - 1] + _ownBuf[count - 1];
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("主轴=").Append(axis == AxisZ ? "Z" : "Y");
            sb.Append(" 丢弃=").Append(dropped);
            sb.Append(" 锚点=").Append(count);
            sb.Append(" 总代价=").Append(total.ToString("F0"));
            for (int i = 1; i < count; i++)
            {
                float dy = _keptBuf[i].Y - _keptBuf[i - 1].Y;
                float dz = _keptBuf[i].Z - _keptBuf[i - 1].Z;
                float pct = total > 0.01f ? _ownBuf[i] / total * 100f : 0f;
                sb.Append(" | 段").Append(i)
                  .Append(" dy=").Append(dy.ToString("F0"))
                  .Append(" dz=").Append(dz.ToString("F0"))
                  .Append(" 占").Append(pct.ToString("F0")).Append('%');
            }
            return sb.ToString();
        }

        // 锚点链总代价 (诊断用, 与 ComputeByAnchors 的 total 口径一致)
        public static float TotalLength(ProgressAnchor[] anchors)
        {
            if (anchors == null || anchors.Length < 2) return 0f;
            int count;
            int dropped;
            if (!BuildMonotonicChain(anchors, ChooseAxis(anchors), out count, out dropped)) return 0f;
            return _cumBuf[count - 1] + _ownBuf[count - 1];
        }

        // 未加权 3D 欧氏总长 (诊断用, 用于对比加权前后的量级)
        public static float RawLength(ProgressAnchor[] anchors)
        {
            if (anchors == null || anchors.Length < 2) return 0f;
            float total = 0f;
            for (int k = 1; k < anchors.Length; k++)
            {
                float dx = anchors[k].X - anchors[k - 1].X;
                float dy = anchors[k].Y - anchors[k - 1].Y;
                float dz = anchors[k].Z - anchors[k - 1].Z;
                total += (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
            }
            return total;
        }

        // 单段代价 (诊断用, 与段长完全一致)
        public static float SegmentLength(ProgressAnchor a, ProgressAnchor b)
        {
            return StepCost(a, b);
        }
    }
}
