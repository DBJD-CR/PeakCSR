using System;
using System.Collections.Generic;
using RankedPeak.Live;
using RankedPeak.Models;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PeakCSR
{
    // 地图几何查询: 进度点 / 篝火 / 锚点链 / 天底上下界 / 路线区间
    // 从 RankedPeakGateway 抽离, 只依赖游戏本体场景对象与当前 race 快照
    public sealed class MapRouteGeometry
    {
        private readonly Func<RaceInfo> _raceSource;

        // 锚点链缓存
        private int _anchorCacheRoute = int.MinValue;
        private int _anchorCacheLevel = int.MinValue;
        private int _anchorCacheSeed = int.MinValue;
        private ProgressAnchor[] _anchorCache;
        private bool _anchorCacheValid;

        // 天底阶段的几何上下界 (Y 轴爬升量)
        // 天底 GameObject 只在整局里初始化一次。
        private bool _nadirBoundsValid;
        private float _nadirSpawnY;
        private float _nadirExitY;

        // 场景静态几何缓存: 进度点与篝火位置在一张图加载完成后不再移动,
        // 避免段模型/边界回调反复做全场景 FindObjectsByType 与 ProgressPointEx 数组分配
        private int _geoCacheScene = int.MinValue;
        private ProgressPointInfo[] _progressPointsCache;
        private MountainProgressHandler _progressPointsSource;
        private Campfire[] _campfiresCache;
        private readonly Dictionary<int, SegmentPoint?> _campfirePointCache = new Dictionary<int, SegmentPoint?>();

        private void EnsureSceneCache()
        {
            int scene = SceneManager.GetActiveScene().handle;
            if (scene == _geoCacheScene) return;
            _geoCacheScene = scene;
            _progressPointsCache = null;
            _progressPointsSource = null;
            _campfiresCache = null;
            _campfirePointCache.Clear();
            _anchorCacheValid = false;
            _nadirBoundsValid = false;
        }

        public MapRouteGeometry(Func<RaceInfo> raceSource)
        {
            _raceSource = raceSource;
        }

        // 读取真实进度点: 段名一律取 title, 不做任何字符映射
        public ProgressPointInfo[] GetProgressPoints()
        {
            try
            {
                EnsureSceneCache();
                MountainProgressHandler handler = MountainProgressHandler.Instance;
                if (handler == null || handler.progressPoints == null) return new ProgressPointInfo[0];
                if (_progressPointsCache != null && ReferenceEquals(_progressPointsSource, handler))
                    return _progressPointsCache;

                ProgressPointEx[] pts = ProgressPointEx.From(handler.progressPoints);
                ProgressPointInfo[] result = new ProgressPointInfo[pts.Length];
                for (int i = 0; i < pts.Length; i++)
                {
                    result[i].HasPosition = pts[i].HasPosition;
                    result[i].X = pts[i].X;
                    result[i].Y = pts[i].Y;
                    result[i].Z = pts[i].Z;
                    result[i].IsNadir = pts[i].IsNadir;
                    result[i].Biome = pts[i].BiomeOrdinal;
                    result[i].BiomeRaw = pts[i].BiomeRaw;
                    result[i].Title = pts[i].Title;
                }
                _progressPointsCache = result;
                _progressPointsSource = handler;
                return result;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取进度点失败: " + ex.Message);
                return new ProgressPointInfo[0];
            }
        }

        // 查找"某段终点"对应的出口篝火 Z
        public bool TryGetCampfireZ(int boundaryPointIndex, out float z)
        {
            z = 0f;
            SegmentPoint point;
            if (!TryGetCampfirePoint(boundaryPointIndex, out point)) return false;
            z = point.Z;
            return true;
        }

        // 出口篝火的完整 (Y, Z)
        public bool TryGetCampfirePoint(int boundaryPointIndex, out SegmentPoint point)
        {
            point = new SegmentPoint();
            try
            {
                EnsureSceneCache();
                SegmentPoint? cached;
                if (_campfirePointCache.TryGetValue(boundaryPointIndex, out cached))
                {
                    if (!cached.HasValue) return false;
                    point = cached.Value;
                    return true;
                }

                MountainProgressHandler handler = MountainProgressHandler.Instance;
                MapHandler map = MapHandler.Instance;
                if (handler == null || handler.progressPoints == null || map == null) return false;

                ProgressPointInfo[] info = GetProgressPoints();
                if (boundaryPointIndex < 0 || boundaryPointIndex >= info.Length) return false;

                // 段出口对应的目标 Segment: 用目标进度点的 biome 反查该群系在本次地图里的段序号
                Segment targetSegment = SegmentOfPoint(boundaryPointIndex, info, map);
                if (targetSegment == Segment.Void)
                {
                    _campfirePointCache[boundaryPointIndex] = null;
                    return false;
                }

                Campfire fire = FindCampfireAdvancingTo(targetSegment);
                if (fire == null)
                {
                    // 篝火尚未生成时不缓存空结果, 允许稍后自动找到
                    return false;
                }

                Vector3 p = fire.transform.position;
                point.X = p.x;
                point.Y = p.y;
                point.Z = p.z;
                _campfirePointCache[boundaryPointIndex] = point;
                return true;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 查询出口篝火失败: " + ex.Message);
                return false;
            }
        }

        // 进度点 -> 该点所属的 Segment
        //
        // 不能用 map.biomes 的下标当 Segment 枚举值:
        //   Segment 是固定枚举 (Beach/Tropics/Alpine/Caldera/TheKiln/Peak),
        //   而 BiomeType 是另一套编号 (Mesa=6, Roots=7, Swamp=8...),
        //   当这张图没有 Tropics 时两套序号就错位, 会指到错误的篝火。
        // 正确做法: 用地图自己的 segments[i].biome 反查段号 (游戏本体的 GetBiomeForSegment 同源)
        private static Segment SegmentOfPoint(int pointIndex, ProgressPointEx[] pts, MapHandler map)
        {
            if (pts == null) return Segment.Void;
            int[] raws = new int[pts.Length];
            for (int i = 0; i < pts.Length; i++) raws[i] = pts[i].BiomeRaw;
            return SegmentOfBiomeRaws(pointIndex, raws, map);
        }

        private static Segment SegmentOfPoint(int pointIndex, ProgressPointInfo[] pts, MapHandler map)
        {
            if (pts == null) return Segment.Void;
            int[] raws = new int[pts.Length];
            for (int i = 0; i < pts.Length; i++) raws[i] = pts[i].BiomeRaw;
            return SegmentOfBiomeRaws(pointIndex, raws, map);
        }

        private static Segment SegmentOfBiomeRaws(int pointIndex, int[] raws, MapHandler map)
        {
            if (raws == null || map == null || pointIndex < 0 || pointIndex >= raws.Length) return Segment.Void;
            try
            {
                Biome.BiomeType biome = (Biome.BiomeType)raws[pointIndex];

                // 该点在本局同 biome 进度点里排第几个 (0 起)
                // 一个群系可能横跨多个 Segment (火山群系同时包含 CALDERA 与 THE KILN),
                // 只按 biome 反查会永远命中第一个, 把出口篝火错认成入口篝火
                int occurrence = 0;
                for (int i = 0; i < pointIndex && i < raws.Length; i++)
                {
                    if ((Biome.BiomeType)raws[i] == biome) occurrence++;
                }

                // 权威映射: segments[] 的下标即 Segment 枚举值
                MapHandler.MapSegment[] segments = map.segments;
                if (segments != null && segments.Length > 0)
                {
                    int seen = 0;
                    for (int i = 0; i < segments.Length; i++)
                    {
                        MapHandler.MapSegment seg = segments[i];
                        if (seg == null || seg.biome != biome) continue;
                        if (seen < occurrence)
                        {
                            seen++;
                            continue;
                        }
                        // 段号必须落在 Segment 枚举合法区间内
                        if (i > (int)Segment.Peak) return Segment.Void;
                        return (Segment)i;
                    }
                }

                // 兜底: 退回 biomes 下标 (仅当上面拿不到 segments 时)
                List<Biome.BiomeType> mapBiomes = map.biomes;
                if (mapBiomes == null) return Segment.Void;
                int idx = mapBiomes.IndexOf(biome);
                if (idx < 0 || idx > (int)Segment.Peak) return Segment.Void;
                return (Segment)idx;
            }
            catch
            {
                return Segment.Void;
            }
        }

        private Campfire FindCampfireAdvancingTo(Segment segment)
        {
            try
            {
                if (_campfiresCache == null)
                    _campfiresCache = UnityEngine.Object.FindObjectsByType<Campfire>(FindObjectsSortMode.None);
                Campfire[] all = _campfiresCache;
                for (int i = 0; i < all.Length; i++)
                {
                    Campfire f = all[i];
                    if (f == null || f.advanceToSegment != segment) continue;
                    // 迷你跑终点篝火的 advanceToSegment 也指向下一段, 同样被命中
                    return f;
                }
            }
            catch
            {
            }
            return null;
        }

        public void InvalidateAnchorCache()
        {
            _anchorCacheValid = false;
            _anchorCache = null;
            _anchorCacheRoute = int.MinValue;
            _anchorCacheLevel = int.MinValue;
            _anchorCacheSeed = int.MinValue;
            _campfiresCache = null;
            _campfirePointCache.Clear();
        }

        // 缓存版: 每帧调用安全
        public bool TryGetRouteAnchors(int route, out ProgressAnchor[] anchors)
        {
            int level = -1;
            int seed = 0;
            try
            {
                MountainProgressHandler handler = MountainProgressHandler.Instance;
                if (handler != null && handler.progressPoints != null) level = handler.progressPoints.Length;
                RaceInfo race = _raceSource != null ? _raceSource() : null;
                if (race != null)
                {
                    seed = race.Seed;
                    level = level * 31 + race.LevelIndex;
                }
            }
            catch
            {
            }

            if (_anchorCacheValid && _anchorCache != null
                && route == _anchorCacheRoute && level == _anchorCacheLevel && seed == _anchorCacheSeed)
            {
                anchors = _anchorCache;
                return true;
            }

            ProgressAnchor[] built;
            if (!BuildRouteAnchors(route, out built))
            {
                // 构建失败也不要每帧重试: 失败同样按地图维度缓存
                _anchorCacheRoute = route;
                _anchorCacheLevel = level;
                _anchorCacheSeed = seed;
                _anchorCache = null;
                _anchorCacheValid = true;
                anchors = null;
                return false;
            }

            _anchorCacheRoute = route;
            _anchorCacheLevel = level;
            _anchorCacheSeed = seed;
            _anchorCache = built;
            _anchorCacheValid = true;
            anchors = built;
            return true;
        }

        // 本局路线的"锚点链": 沿途必须依次经过的真实世界坐标, 用于 3D 弧长归一化
        //
        // 终点锚点按路线区分, 判据是游戏自己的 EndGame 触发方式:
        //   Campfire.IsMiniRunEndingCampfire 的 switch 只有 0/1/2 三个分支
        //   (MiniRunBiome 0=Tropics 1=Alpine 2=Caldera), 3 落进 _ => false。
        //   所以只有单群系海岸/雨林/雪山/森蕈/方山 (route 1..3) 是"点亮出口篝火即完赛"
        //   全山 (route 0) 没有终点篝火, 要点顶峰信号棒才 EndGame;
        //   火山/雾沼 (route 4/5) 同理, 点亮熔炉/城塞入口篝火只会 GoToSegment 到 Peak 段。
        //   这两类都以 PEAK 进度点为终点锚点。
        private bool BuildRouteAnchors(int route, out ProgressAnchor[] anchors)
        {
            anchors = null;
            try
            {
                MountainProgressHandler handler = MountainProgressHandler.Instance;
                if (handler == null || handler.progressPoints == null) return false;
                ProgressPointEx[] pts = ProgressPointEx.From(handler.progressPoints);
                if (pts.Length < 2) return false;

                int last = pts.Length - 1;
                while (last > 0 && pts[last].IsNadir) last--;
                if (last < 1) return false;

                int startIdx;
                int endIdx;
                if (!TryResolveRouteSpanFor(route, out startIdx, out endIdx)) return false;
                // 天底点属于独立坐标空间, 锚点链只取主山部分
                if (endIdx > last) endIdx = last;
                if (endIdx < startIdx || endIdx > last) return false;

                List<ProgressAnchor> list = new List<ProgressAnchor>();

                // 入口篝火: 本路线的真实出生点, 必须作为第 0 个锚点
                // 缺了它, 出生点到首个进度点这一段就是盲区
                Campfire entry = FindCampfireAdvancingTo(SegmentOfPoint(startIdx, pts, MapHandler.Instance));
                if (entry != null)
                {
                    Vector3 p = entry.transform.position;
                    ProgressAnchor a0 = new ProgressAnchor();
                    a0.X = p.x;
                    a0.Y = p.y;
                    a0.Z = p.z;
                    a0.PointIndex = -1;
                    list.Add(a0);
                }

                // 路线覆盖的进度点
                for (int i = startIdx; i <= endIdx; i++)
                {
                    if (!pts[i].HasPosition) continue;
                    ProgressAnchor ap = new ProgressAnchor();
                    ap.X = pts[i].X;
                    ap.Y = pts[i].Y;
                    ap.Z = pts[i].Z;
                    ap.PointIndex = i;
                    list.Add(ap);
                }

                if (list.Count < 1) return false;

                // 终点锚点
                if (IsSummitRoute(route))
                {
                    // 全山/火山/雾沼: 终点是顶峰, 不是篝火
                    int peakIdx = FindSummitPointIndex(pts, last);
                    if (peakIdx < 0) return false;

                    // 峰顶点可能已经随区间加入链内 (全山覆盖到 PEAK), 就地打标记;
                    // 只有它不在链里时才追加, 否则会多出一条反向尾巴
                    int at = IndexOfPointIndex(list, peakIdx);
                    if (at >= 0)
                    {
                        ProgressAnchor marked = list[at];
                        marked.IsSummit = true;
                        list[at] = marked;
                    }
                    else if (pts[peakIdx].HasPosition)
                    {
                        ProgressAnchor summit = new ProgressAnchor();
                        summit.X = pts[peakIdx].X;
                        summit.Y = pts[peakIdx].Y;
                        summit.Z = pts[peakIdx].Z;
                        summit.PointIndex = peakIdx;
                        summit.IsSummit = true;
                        list.Add(summit);
                    }
                }
                else
                {
                    // 海岸/雨林/森蕈/雪山/方山: 终点是点亮后即完赛的出口篝火。
                    // 出口 = "推进到本路线之后那一段"的篝火, 段号由起点段 +1 得到;
                    // 不能用进度点索引推算, 两者在本图并不等价
                    Segment startSeg = SegmentOfPoint(startIdx, pts, MapHandler.Instance);
                    if (startSeg != Segment.Void && (int)startSeg + 1 <= (int)Segment.TheKiln)
                    {
                        Campfire exit = FindCampfireAdvancingTo((Segment)((int)startSeg + 1));
                        if (exit != null)
                        {
                            Vector3 p = exit.transform.position;
                            ProgressAnchor aEnd = new ProgressAnchor();
                            aEnd.X = p.x;
                            aEnd.Y = p.y;
                            aEnd.Z = p.z;
                            aEnd.PointIndex = -1;
                            list.Add(aEnd);
                        }
                    }
                }

                if (list.Count < 2) return false;
                anchors = list.ToArray();
                return true;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 构建路线锚点链失败: " + ex.Message);
                anchors = null;
                return false;
            }
        }

        public void InvalidateNadirBounds()
        {
            _nadirBoundsValid = false;
        }

        public bool TryGetNadirBounds(out float spawnY, out float exitY)
        {
            spawnY = 0f;
            exitY = 0f;
            if (_nadirBoundsValid)
            {
                spawnY = _nadirSpawnY;
                exitY = _nadirExitY;
                return true;
            }

            try
            {
                Peak.VoidBiome voidBiome = Peak.VoidBiome.instance;
                if (voidBiome == null) return false;

                // 出口: 天底里唯一会调 EndGame 的交互物件
                Peak.PeakGatePortal portal = UnityEngine.Object.FindAnyObjectByType<Peak.PeakGatePortal>();
                if (portal == null) return false;

                // 入口: 优先取本机座位的出生点, 与玩家实际落地位置一致
                UnityEngine.Vector3 spawn;
                try { spawn = voidBiome.GetSpawnPosition(0); }
                catch { spawn = UnityEngine.Vector3.zero; }
                if (spawn == UnityEngine.Vector3.zero && voidBiome.spawnPoints != null && voidBiome.spawnPoints.Length > 0)
                {
                    UnityEngine.Transform tf = voidBiome.spawnPoints[0];
                    if (tf == null) return false;
                    spawn = tf.position;
                }

                float low = spawn.y;
                float high = portal.transform.position.y;
                // 高度必须真的一上一下, 否则说明取到了错误物件
                if (high - low < 1f) return false;

                _nadirSpawnY = low;
                _nadirExitY = high;
                _nadirBoundsValid = true;

                spawnY = low;
                exitY = high;
                return true;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取天底上下界失败: " + ex.Message);
                return false;
            }
        }

        // 本局终点篝火的 z 坐标
        // 全山与火山/雾沼没有终点篝火 (IsMiniRunEndingCampfire 恒 false), 返回 false
        public bool TryGetRouteExitCampfireZ(int route, out float z)
        {
            z = 0f;
            // 火山/雾沼没有终点篝火, 终点是顶峰
            if (IsSummitRoute(route)) return false;
            // 非顶峰路线的锚点链末点就是出口篝火, 直接复用缓存, 不再做全场景搜索
            ProgressAnchor[] anchors;
            if (!TryGetRouteAnchors(route, out anchors)) return false;
            if (anchors == null || anchors.Length < 2) return false;
            ProgressAnchor end = anchors[anchors.Length - 1];
            if (end.IsSummit) return false;
            z = end.Z;
            return true;
        }

        // 顶峰收尾的路线: 全山 (route 0) 与火山/雾沼
        //
        // 没有"点亮即完赛"的出口篝火, 必须爬到顶峰点信号棒才 EndGame;
        // 只有单群系 海岸/雨林/雪山/森蕈/方山 是点亮出口篝火即完赛
        private static bool IsSummitRoute(int route)
        {
            return route <= 0 || route >= 4;
        }

        private static int FindSummitPointIndex(ProgressPointEx[] pts, int last)
        {
            for (int i = last; i >= 0; i--)
            {
                if (string.Equals(BiomeSegmenter.NormalizeTitle(pts[i].Title), "PEAK", StringComparison.Ordinal))
                {
                    return i;
                }
            }
            return last;
        }

        private static int IndexOfPointIndex(List<ProgressAnchor> list, int pointIndex)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].PointIndex == pointIndex) return i;
            }
            return -1;
        }

        // 本局路线的进度点区间: 优先用真实群系归属
        public bool TryResolveRouteSpanFor(int route, out int startIndex, out int endIndex)
        {
            startIndex = 0;
            endIndex = -1;
            try
            {
                MountainProgressHandler handler = MountainProgressHandler.Instance;
                if (handler == null || handler.progressPoints == null) return false;
                ProgressPointEx[] pts = ProgressPointEx.From(handler.progressPoints);
                if (pts.Length < 2) return false;

                int rawLast = pts.Length - 1;
                int last = rawLast;
                while (last > 0 && pts[last].IsNadir) last--;
                if (last < 1) return false;

                // 全山: 0 .. last; 天阶 8 强制天底时为天底段保留独立末尾槽位
                if (route <= 0)
                {
                    startIndex = 0;
                    bool includeNadir = false;
                    try { includeNadir = Ascents.shouldRequireNadir; } catch { includeNadir = false; }
                    endIndex = includeNadir ? Math.Max(rawLast, last + 1) : last;
                    return true;
                }

                // 单群系: 起点 = 该路线首个点
                int biomeOrdinal = route - 1;
                int first = -1;
                int lastOfBiome = -1;
                for (int i = 0; i <= last; i++)
                {
                    if (pts[i].BiomeOrdinal != biomeOrdinal) continue;
                    if (first < 0) first = i;
                    lastOfBiome = i;
                }
                if (first < 0) return false;

                startIndex = first;

                // 终点分两类, 判据与 BuildRouteAnchors 一致:
                //   顶峰收尾路线 (火山/雾沼 route 4/5): 没有"点亮即完赛"的出口篝火,
                //   必须爬到 PEAK 点信号棒才 EndGame
                if (IsSummitRoute(route))
                {
                    endIndex = FindSummitPointIndex(pts, last);
                }
                else
                {
                    endIndex = lastOfBiome;
                }
                return endIndex >= startIndex;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 解析路线进度点区间失败: " + ex.Message);
                return false;
            }
        }

        // 查询"群系出现序号 ordinal 对应的进度点区间"。
        public bool TryGetBiomePointSpan(int biomeOrdinal, out int startIndex, out int count)
        {
            startIndex = 0;
            count = 0;
            try
            {
                MountainProgressHandler handler = MountainProgressHandler.Instance;
                if (handler == null || handler.progressPoints == null) return false;

                ProgressPointEx[] pts = ProgressPointEx.From(handler.progressPoints);
                if (pts.Length == 0) return false;

                // 尾部 NADIR 之类辅助点不参与区间计算
                int last = pts.Length - 1;
                while (last > 0 && pts[last].IsNadir) last--;
                if (last < 0) return false;

                for (int i = 0; i <= last; i++)
                {
                    if (pts[i].BiomeOrdinal != biomeOrdinal) continue;
                    if (count == 0) startIndex = i;
                    count++;
                }
                return count > 0;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 查询群系进度点区间失败: " + ex.Message);
                return false;
            }
        }
    }
}
