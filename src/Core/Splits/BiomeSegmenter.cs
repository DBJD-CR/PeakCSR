using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // 一个群系赛段 (本局路线上的一段)
    //
    // Key 取自 progressPoints[i].title, 这是唯一可靠的段名来源。
    // 不能用 MapCatalog.SegmentBiomeName: 它是拿 biomeId 字符串下标做字符映射,
    // 而 biomeId 只有 4 个字符 (例如 SRAV), 进度点却有 6 个, 后半段的段名永远取不到,
    // 而且 'K' (THE KILN) 在它的 switch 里根本不存在
    // 段端点的世界坐标 (只保留参与代价计算的 Y 与主轴 Z)
    //
    // X 不参与任何代价: ProgressProjection.StepCost 只用 dz 与 dy
    // 这里刻意与它保持同一维度, 避免"边界用 X 而进度不用"的口径分裂
    public struct SegmentPoint
    {
        public float X;
        public float Y;
        public float Z;
    }

    public struct BiomeSegment
    {
        // 稳定段名 (SHORE / TROPICS / ROOTS / ALPINE / MESA / CALDERA / THE KILN / GLOOM / PEAK)
        public string Key;
        // 该段在绝对进度点数组里的首个 / 末个索引
        public int FirstPointIdx;
        public int LastPointIdx;
        // 该段的起点 / 终点世界坐标 (终点优先取篝火坐标, 取不到才回退到下一个进度点)
        public bool HasStartPos;
        public float StartX;
        public float StartZ;
        public float StartY;
        public bool HasEndPos;
        public float EndX;
        public float EndZ;
        public float EndY;
        // 终点是否来自真实篝火 (false 表示回退到了下一进度点, 精度较差)
        public bool EndFromCampfire;
        // 是否为本局路线的终点段
        public bool IsFinal;
        // 该段在路线内的序号 (0 起)
        public int Ordinal;
    }

    // 把"进度点 + 篝火"投影成"群系赛段"
    //
    // 这是赛段统计的唯一权威口径, 本地与对手共用:
    //   - 段名一律取 progressPoints[i].title
    //   - 段终点优先取该段出口篝火的实际坐标, 这是登顶能到 100% 的关键
    //   - 单群系迷你跑整局只有 1 段: 起点由 JumpToSegment 决定, 终点就是迷你跑终点篝火
    public static class BiomeSegmenter
    {
        // 进度点输入 (由 Patch 层从游戏本体类型投影过来, Core 不直接引用游戏类型)
        public struct PointInput
        {
            public string Title;
            public bool HasPosition;
            public float X;
            public float Y;
            public float Z;
            public bool IsNadir;
        }

        // 构建本局路线的赛段列表
        //
        // pts:            绝对进度点数组 (已按本局地图顺序排好, 含尾部 NADIR 等辅助点)
        // routeStartIdx:  本局起点进度点索引 (全山传 0)
        // routeEndIdx:    本局终点进度点索引 (全山传 -1 表示到最后一个有效点)
        // campfireAt:     给定"段终点进度点索引 -> 篝火坐标", 取不到返回 null
        public static List<BiomeSegment> Build(
            PointInput[] pts,
            int routeStartIdx,
            int routeEndIdx,
            Func<int, SegmentPoint?> campfireAt,
            bool forceNadirSegment = false)
        {
            List<BiomeSegment> result = new List<BiomeSegment>();
            if (pts == null || pts.Length < 2) return result;

            // 尾部 NADIR 是独立坐标点: 非强制天底局不参与段划分,
            // 天阶 8 强制天底时即便进度点表里没有独立 NADIR 点也必须补出天底段
            int lastNonNadir = pts.Length - 1;
            while (lastNonNadir > 0 && pts[lastNonNadir].IsNadir) lastNonNadir--;
            if (lastNonNadir < 1) return result;

            int startIdx = routeStartIdx < 0 ? 0 : routeStartIdx;
            if (startIdx > lastNonNadir) startIdx = lastNonNadir;
            int requestedEnd = routeEndIdx < 0 ? lastNonNadir : routeEndIdx;
            bool includeNadir = forceNadirSegment || requestedEnd > lastNonNadir;
            int endIdx = includeNadir ? lastNonNadir : Math.Min(requestedEnd, lastNonNadir);
            if (endIdx > lastNonNadir) endIdx = lastNonNadir;
            // 单群系迷你跑: 起点=终点是合法配置 (整局只有这一段)
            if (endIdx < startIdx) endIdx = startIdx;

            // 顶点段归一: 熔炉/城塞与顶峰是连通的 (中间没有篝火), 玩家爬到顶部点信号棒
            // 触发飞机动画即为完赛。因此终点群系 (PEAK / 熔炉 / 城塞) 的耗时就是
            // "到达该群系 -> 触发完赛" 这一整段, 不能把 PEAK 再切成一个 0 秒尾巴。
            // 这里把从"最后一个非 PEAK 群系"之后的所有点视为同一段。
            int mergeFromIdx = endIdx + 1;
            if (endIdx >= startIdx)
            {
                string endTitle = NormalizeTitle(pts[endIdx].Title);
                if (endTitle == "PEAK")
                {
                    // 从终点往回找到第一个非 PEAK 点, 它的下一个点就是合并段起点
                    int k = endIdx;
                    while (k > startIdx && NormalizeTitle(pts[k - 1].Title) == "PEAK") k--;
                    if (k > startIdx) mergeFromIdx = k;
                }
            }

            int ordinal = 0;
            for (int i = startIdx; i <= endIdx; i++)
            {
                string title = NormalizeTitle(pts[i].Title);
                // 段边界 = 段名真值点。这里每个点本身就是一个群系段起点,
                // 段数量因此与进度点数量一致 (单群系跳段后自然只剩 1 段)。
                int segLastIdx = i;
                // 相邻同名点合并: 同一群系可能出现多个进度点 (例如 Alpine 段内多个 Checkpoint),
                // 它们属于同一个赛段, 不能拆成多段。
                while (segLastIdx + 1 <= endIdx
                       && string.Equals(NormalizeTitle(pts[segLastIdx + 1].Title), title, StringComparison.Ordinal))
                {
                    segLastIdx++;
                }

                // 顶点段并入前一段: 不新增行, 只把上一段的终点坐标延伸到真实登顶点。
                // 注意绝不能改 LastPointIdx: 它同时是分段打卡对齐的 keyIndex,
                // 改到天底/重复 PEAK 索引会让城塞段与真实出口篝火错位、并与进度点兜底产生双份记录。
                if (mergeFromIdx <= endIdx && i >= mergeFromIdx)
                {
                    if (result.Count > 0)
                    {
                        BiomeSegment tail = result[result.Count - 1];
                        // 含天底时主山最后一段不是终段, 终段是天底
                        tail.IsFinal = !includeNadir;
                        if (pts[endIdx].HasPosition)
                        {
                            tail.HasEndPos = true;
                            tail.EndX = pts[endIdx].X;
                            tail.EndZ = pts[endIdx].Z;
                            tail.EndY = pts[endIdx].Y;
                            tail.EndFromCampfire = false;
                        }
                        result[result.Count - 1] = tail;
                    }
                    break;
                }

                BiomeSegment seg = new BiomeSegment();
                seg.Key = string.IsNullOrEmpty(title) ? ("SEG" + ordinal) : title;
                seg.FirstPointIdx = i;
                seg.LastPointIdx = segLastIdx;
                seg.Ordinal = ordinal;
                seg.IsFinal = !includeNadir && (segLastIdx >= endIdx);

                if (pts[i].HasPosition)
                {
                    seg.HasStartPos = true;
                    seg.StartX = pts[i].X;
                    seg.StartZ = pts[i].Z;
                    seg.StartY = pts[i].Y;
                }

                // 终点坐标: 优先篝火。段终点进度点索引 = 下一段起点,
                // 坐标换成该处篝火的真实位置, 这样点亮篝火时进度正好收敛到 1.0。
                // 主山最后一段并入 PEAK 时终点统一延伸到真实峰顶/路线终点, 不取出口篝火。
                int boundaryIdx = segLastIdx + 1;
                SegmentPoint? fire = null;
                bool isMainLastBeforePeak = mergeFromIdx <= endIdx && segLastIdx + 1 >= mergeFromIdx && segLastIdx < mergeFromIdx;
                if (campfireAt != null && !isMainLastBeforePeak)
                {
                    try { fire = campfireAt(boundaryIdx); }
                    catch { fire = null; }
                }
                if (fire.HasValue)
                {
                    seg.HasEndPos = true;
                    seg.EndX = fire.Value.X;
                    seg.EndZ = fire.Value.Z;
                    seg.EndY = fire.Value.Y;
                    seg.EndFromCampfire = true;
                }
                else if (boundaryIdx < pts.Length && pts[boundaryIdx].HasPosition)
                {
                    seg.HasEndPos = true;
                    seg.EndX = pts[boundaryIdx].X;
                    seg.EndZ = pts[boundaryIdx].Z;
                    seg.EndY = pts[boundaryIdx].Y;
                    seg.EndFromCampfire = false;
                }
                else if (pts[segLastIdx].HasPosition)
                {
                    seg.HasEndPos = true;
                    seg.EndX = pts[segLastIdx].X;
                    seg.EndZ = pts[segLastIdx].Z;
                    seg.EndY = pts[segLastIdx].Y;
                    seg.EndFromCampfire = false;
                }
                result.Add(seg);
                ordinal++;
                i = segLastIdx;
            }

            // 强制天底局: 天底自己成一段, 作为真正终段 (不占用任何主山段的 LastPointIdx)
            if (includeNadir)
            {
                int nadirIdx = requestedEnd > lastNonNadir ? requestedEnd : lastNonNadir + 1;
                BiomeSegment nadir = new BiomeSegment();
                nadir.Key = "NADIR";
                nadir.FirstPointIdx = nadirIdx;
                nadir.LastPointIdx = nadirIdx;
                nadir.Ordinal = ordinal;
                nadir.IsFinal = true;
                nadir.HasEndPos = false;
                nadir.EndFromCampfire = false;
                result.Add(nadir);
            }

            return result;
        }

        // 段名中文化: 直接反查 PcsrBiomes 单一事实源, 查不到时回退英文 key
        public static string LocalizeKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return "";
            string normalized = NormalizeTitle(key);
            if (string.IsNullOrEmpty(normalized))
            {
                // NormalizeTitle 刻意把 NADIR 归一成空串以保持段划分口径,
                // 但展示层必须能把它翻译成"天底"
                if (string.Equals(key.Trim(), "NADIR", StringComparison.OrdinalIgnoreCase))
                {
                    normalized = "NADIR";
                }
                else
                {
                    return "";
                }
            }
            for (int i = 0; i < PcsrBiomes.All.Length; i++)
            {
                if (string.Equals(PcsrBiomes.All[i].En, normalized, StringComparison.Ordinal))
                {
                    return PcsrBiomes.All[i].Zh;
                }
            }
            return normalized;
        }

        // 段名清洗: 进度点 title 是大写英文 (SHORE / THE KILN ...),
        // 去掉可能存在的本地化前缀, 统一成稳定的 key
        public static string NormalizeTitle(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.Trim().ToUpperInvariant();
            if (s == "NADIR") return "";
            return s;
        }

        // 段在按 Z 跨度的比例轴上占的权重
        private static float RoughSpan(BiomeSegment seg)
        {
            if (!seg.HasStartPos || !seg.HasEndPos) return 1f;
            float d = seg.EndZ - seg.StartZ;
            return d > 0.5f ? d : 0.5f;
        }

        // 按进度值 0..1 找到所属段
        public static int IndexAtProgress(List<BiomeSegment> segs, float progress01)
        {
            if (segs == null || segs.Count == 0) return -1;
            if (progress01 <= 0f) return 0;
            if (progress01 >= 1f) return segs.Count - 1;

            float total = 0f;
            for (int i = 0; i < segs.Count; i++) total += RoughSpan(segs[i]);
            if (total <= 0.01f) return 0;

            float target = progress01 * total;
            float acc = 0f;
            for (int i = 0; i < segs.Count; i++)
            {
                acc += RoughSpan(segs[i]);
                if (target <= acc) return i;
            }
            return segs.Count - 1;
        }
    }
}
