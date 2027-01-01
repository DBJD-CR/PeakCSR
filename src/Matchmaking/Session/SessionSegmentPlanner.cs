using System;
using System.Collections.Generic;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 单局赛段规划: 路线区间登记 / 赛段模型构建 / 段边界快照 / 天底入口分段
    // 原本内嵌在 MatchSession 里, 抽离后只依赖会话的公开状态与网关
    public sealed class SessionSegmentPlanner
    {
        // 用 Seed + LevelIndex 共同标识地图身份
        private int _routeSpanSeed = -1;
        private int _routeSpanLevel = -999;

        // 赛中固化的赛段进度边界快照
        private SegmentProgressPlan _segmentPlan;
        // 构建失败后的下次重试时刻 (-1 表示不处于退避中)
        private float _segmentPlanRetryAt = -1f;
        private int _segmentPlanRetries;
        private const int MaxSegmentPlanRetries = 6;
        private const float SegmentPlanRetrySeconds = 5f;

        private List<BiomeSegment> _cachedSegments;
        private int _cachedSegKeyRoute = int.MinValue;
        private int _cachedSegKeyStart = int.MinValue;
        private int _cachedSegKeyEnd = int.MinValue;
        private int _cachedSegKeySeed = int.MinValue;
        private int _cachedSegKeyLevel = int.MinValue;

        // 天底入口分段(主山最后一段)只记一次
        private bool _nadirEntrySplitRecorded;
        // 本机交付信物进入天底的精确累计毫秒 (-1 表示未进入)
        public long NadirEntryMs { get; private set; } = -1L;

        private readonly MatchSession _session;
        private readonly IRankedPeakGateway _gw;

        public SessionSegmentPlanner(MatchSession session, IRankedPeakGateway gw)
        {
            _session = session;
            _gw = gw;
        }

        private static float Now() { return Time.realtimeSinceStartup; }

        // 当前本局的段边界快照; 未登记时返回 Invalid, 调用方必须放弃计算止步比例
        public SegmentProgressPlan CurrentSegmentPlan
        {
            get { return _segmentPlan != null ? _segmentPlan : SegmentProgressPlan.Invalid; }
        }

        // 换图重开一局时的运行态重置 (单局对象复用但地图换了, 进度基准必须重新起算)
        public void ResetForNewRace()
        {
            // 换局后段边界必须重新登记, 旧快照属于上一张图
            _segmentPlan = null;
            _segmentPlanRetries = 0;
            _segmentPlanRetryAt = -1f;
            _nadirEntrySplitRecorded = false;
            NadirEntryMs = -1L;
            InvalidateSegmentCache();
        }

        private void InvalidateSegmentCache()
        {
            _cachedSegments = null;
            _cachedSegKeyRoute = int.MinValue;
            _cachedSegKeyStart = int.MinValue;
            _cachedSegKeyEnd = int.MinValue;
            _cachedSegKeySeed = int.MinValue;
            _cachedSegKeyLevel = int.MinValue;
        }

        // 每帧安全: 未构建成功且不在退避期时才真正尝试
        public void TickSegmentPlan()
        {
            if (_segmentPlan != null) return;
            if (_segmentPlanRetries >= MaxSegmentPlanRetries) return;
            if (_segmentPlanRetryAt > 0f && Now() < _segmentPlanRetryAt) return;
            RebuildSegmentPlan();
        }

        // 重建段边界快照 (锚点链与本局路线一致时才可能成功)
        public void RebuildSegmentPlan()
        {
            _segmentPlan = null;
            try
            {
                // 已登记就不必再解析一次区间 (每帧都会走到这里)
                bool sameMap = _session.Splits.RouteStartIndex >= 0
                    && _routeSpanSeed == _session.Seed && _routeSpanLevel == _session.LevelIndex;
                if (!sameMap) EnsureRouteSpanRegistered();

                // 仍未登记成功: 计入退避, 否则每帧都会重跑一次区间解析
                if (_session.Splits.RouteStartIndex < 0)
                {
                    ScheduleSegmentPlanRetry("赛段区间尚未登记");
                    return;
                }

                List<BiomeSegment> segs = BuildRouteSegments();
                if (segs == null || segs.Count == 0) return;

                if (_gw == null) return;

                ProgressAnchor[] anchors;
                int route = _session.Splits.RouteEndIndex >= 0 ? _session.Route : 0;
                if (!_gw.TryGetRouteAnchors(route, out anchors)) return;
                if (anchors == null || anchors.Length < 2) return;

                SegmentProgressPlan plan;
                // 主山主进度用直线代价轴, 段边界快照同样用 BuildLinear 保持同尺;
                // 单群系冲刺 (route > 0) 主进度走锚点链, 段边界同步回退 Build 保持同一把尺
                LineProgressAxis lineAxis;
                if (route <= 0 && LineProgressRoute.TryBuildAxis(anchors, route, out lineAxis))
                {
                    plan = SegmentProgressPlan.BuildLinear(segs, lineAxis);
                }
                else
                {
                    plan = SegmentProgressPlan.Build(segs, anchors);
                }
                if (!plan.Valid)
                {
                    ScheduleSegmentPlanRetry("锚点进度不足");
                    return;
                }
                _segmentPlan = plan;
                _segmentPlanRetryAt = -1f;
            }
            catch (Exception ex)
            {
                ScheduleSegmentPlanRetry(ex.Message);
            }
        }

        // 失败后延后重试: 只在第一次与最后一次各打一条, 避免刷屏
        private void ScheduleSegmentPlanRetry(string why)
        {
            _segmentPlanRetries++;
            _segmentPlanRetryAt = Now() + SegmentPlanRetrySeconds;
            if (_segmentPlanRetries == 1 || _segmentPlanRetries >= MaxSegmentPlanRetries)
            {
                PcsrLog.LogWarning("[PeakCSR] 段边界快照构建失败 (" + why + ")，第 "
                    + _segmentPlanRetries + "/" + MaxSegmentPlanRetries + " 次; "
                    + (_segmentPlanRetries >= MaxSegmentPlanRetries
                        ? "本局战报不再显示止步比例。"
                        : "稍后重试。"));
            }
        }

        // 把本局路线的进度点区间登记进 SplitTracker (每张地图只需一次)
        //
        // 迁移期不登记, 等真正进图(场景切换完成)再登记
        public void EnsureRouteSpanRegistered()
        {
            bool sameMap = _session.Splits.RouteStartIndex >= 0
                && _routeSpanSeed == _session.Seed && _routeSpanLevel == _session.LevelIndex;
            if (sameMap) return;
            if (_session.SwitchingRerollRoom || _session.RerollMigrating) return;
            // 地图身份刚变过: 场景里的进度点很可能还是上一张图的, 等加载完再登记
            if (_session.MapIdentityChangedAt > 0f && Now() - _session.MapIdentityChangedAt < MatchSession.MapReloadSettleSeconds) return;
            if (_gw == null) return;
            int start;
            int end;
            if (!_gw.TryResolveRouteSpanFor(_session.Route, out start, out end)) return;
            _session.Splits.SetRoute(start, end);
            _routeSpanSeed = _session.Seed;
            _routeSpanLevel = _session.LevelIndex;
            // 只留进度点区间: Route/群系名属于盲打期必须隐藏的信息
            PcsrLog.LogInfo("[PeakCSR] 本局赛段区间: 进度点 " + start + ".." + end);

            // 终段边界必须在区间确定后立刻登记
            RegisterFinalBoundary();
            LogRouteSpanDiagnostics(_gw, start, end);

            // 段边界快照在这里固化
            RebuildSegmentPlan();
            if (CurrentSegmentPlan.Valid)
            {
                SegmentProgressPlan plan = CurrentSegmentPlan;
                PcsrLog.LogInfo("[PeakCSR] 段边界快照已固化: " + plan.Count + " 段, 末段边界="
                    + plan.Bound[plan.Count].ToString("F3"));
            }
        }

        // 天底入口: 主山最后一段(城塞/熔炉)在进入天底那一刻完成
        // 与 RANKED 在 JumpToSegmentLogic(Segment.Void) 补 Kiln split 同源
        public void RecordNadirEntrySplit(long elapsedMs)
        {
            if (_nadirEntrySplitRecorded) return;
            if (elapsedMs <= 0) return;
            try
            {
                EnsureRouteSpanRegistered();
                List<BiomeSegment> segs = BuildRouteSegmentsCore();
                if (segs == null || segs.Count < 2) return;
                BiomeSegment pre = segs[segs.Count - 2];
                if (!string.Equals(segs[segs.Count - 1].Key, "NADIR", StringComparison.Ordinal)) return;
                if (string.IsNullOrEmpty(pre.Key)) return;

                string steamId = _gw.MySteamId;
                if (string.IsNullOrEmpty(steamId)) return;
                _nadirEntrySplitRecorded = true;
                NadirEntryMs = elapsedMs;
                _session.Splits.ObserveNadirTransition(steamId, pre.Key, pre.LastPointIdx, elapsedMs);
                // 天底计时起点 = 交付信物激活天底(VoidBiome.Activate)的时刻, 不是经过 PEAK 进度点的时刻
                // 城塞/熔炉段在此时完成, 天底段从此刻起算直到 Portal 完赛
                _session.SelfEnteredNadir = true;
                _session.AnnounceLocalSplit(pre.LastPointIdx, elapsedMs, pre.Key);
                _session.AnnounceSelfNadirEntry(elapsedMs);
                PcsrLog.LogInfo("[PeakCSR] 天底入口赛段记录: " + pre.Key + " @ " + elapsedMs + "ms");
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 天底入口赛段记录失败: " + ex.Message);
            }
        }

        // 从段模型反推终段边界与前一段边界, 交给 SplitTracker
        private void RegisterFinalBoundary()
        {
            try
            {
                List<BiomeSegment> segs = BuildRouteSegments();
                if (segs == null || segs.Count == 0) return;
                BiomeSegment last = segs[segs.Count - 1];
                int preBoundary = segs.Count >= 2 ? segs[segs.Count - 2].LastPointIdx : -1;
                _session.Splits.SetFinalBoundary(last.LastPointIdx, preBoundary, last.Key);
                // 只打索引: 段名就是群系名, 结算前不能出现在任何地方
                PcsrLog.LogInfo("[PeakCSR] 终段边界: idx=" + last.LastPointIdx
                    + " 前段边界=" + preBoundary);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 终段边界登记失败: " + ex.Message);
            }
        }

        // 分段域自检: 只打"结构是否自洽"的结论, 不输出任何地图/群系身份
        // 用途: 确认段序号与进度点索引是否对得上
        // 只读诊断, 不参与任何判定
        private void LogRouteSpanDiagnostics(IRankedPeakGateway gw, int spanStart, int spanEnd)
        {
            try
            {
                ProgressPointInfo[] pts = gw.GetProgressPoints();
                if (pts == null || pts.Length == 0)
                {
                    PcsrLog.LogWarning("[PeakCSR] 分段自检: 进度点为空 (地图可能尚未加载)");
                    return;
                }

                int segNum = -1;
                try { segNum = (int)MapHandler.CurrentSegmentNumber; }
                catch { }

                int segCount = -1;
                try { segCount = BuildRouteSegments().Count; }
                catch { }

                PcsrLog.LogInfo("[PeakCSR] 分段自检: 点数=" + pts.Length
                    + " 段号=" + segNum
                    + " 段数=" + segCount
                    + " span=[" + spanStart + ".." + spanEnd + "]");
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 分段自检失败: " + ex.Message);
            }
        }

        // 新地图的进度点表已加载: 之前缓存的区间属于上一张图, 作废
        public void InvalidateRouteSpan()
        {
            _routeSpanSeed = -1;
            _routeSpanLevel = -999;
            // 段边界快照同样属于上一张图, 必须一起丢掉
            _segmentPlan = null;
            InvalidateSegmentCache();
            _session.Splits.SetRoute(-1, -1);
        }

        // 构建本局路线的赛段模型 (段名与端点全部取自真实进度点/篝火, 带维度缓存)
        public List<BiomeSegment> BuildRouteSegments()
        {
            EnsureRouteSpanRegistered();
            int route = _session.Splits.RouteEndIndex >= 0 ? _session.Route : 0;
            int start = _session.Splits.RouteStartIndex;
            int end = _session.Splits.RouteEndIndex;
            if (_cachedSegments != null
                && _cachedSegKeyRoute == route
                && _cachedSegKeyStart == start
                && _cachedSegKeyEnd == end
                && _cachedSegKeySeed == _session.Seed
                && _cachedSegKeyLevel == _session.LevelIndex)
            {
                return _cachedSegments;
            }

            List<BiomeSegment> built = BuildRouteSegmentsCore();
            if (built != null && built.Count > 0)
            {
                _cachedSegments = built;
                _cachedSegKeyRoute = route;
                _cachedSegKeyStart = start;
                _cachedSegKeyEnd = end;
                _cachedSegKeySeed = _session.Seed;
                _cachedSegKeyLevel = _session.LevelIndex;
            }
            return built;
        }

        // 只构建, 不触发区间登记
        private List<BiomeSegment> BuildRouteSegmentsCore()
        {
            if (_gw == null) return new List<BiomeSegment>();

            ProgressPointInfo[] pts = _gw.GetProgressPoints();
            if (pts == null || pts.Length < 2) return new List<BiomeSegment>();

            BiomeSegmenter.PointInput[] input = new BiomeSegmenter.PointInput[pts.Length];
            for (int i = 0; i < pts.Length; i++)
            {
                input[i].Title = pts[i].Title;
                input[i].HasPosition = pts[i].HasPosition;
                input[i].X = pts[i].X;
                input[i].Y = pts[i].Y;
                input[i].Z = pts[i].Z;
                input[i].IsNadir = pts[i].IsNadir;
            }

            // 出口篝火查询: 取不到时返回 null, 由段模型回退到"下一进度点"
            Func<int, SegmentPoint?> fireAt = delegate (int boundaryIdx)
            {
                SegmentPoint fire;
                if (!_gw.TryGetCampfirePoint(boundaryIdx, out fire)) return null;
                return (SegmentPoint?)fire;
            };

            bool forceNadir = _session.IsNadirRequiredMatch;

            // 直接取本局锚点链, 段终点 = 路线终点锚点。
            ProgressAnchor[] anchors;
            if (_gw.TryGetRouteAnchors(_session.Splits.RouteEndIndex >= 0 ? _session.Route : 0, out anchors)
                && anchors != null && anchors.Length >= 2)
            {
                ProgressAnchor end = anchors[anchors.Length - 1];
                return BiomeSegmenter.Build(
                    input,
                    _session.Splits.RouteStartIndex,
                    _session.Splits.RouteEndIndex,
                    delegate (int boundaryIdx)
                    {
                        if (boundaryIdx > _session.Splits.RouteEndIndex)
                        {
                            // 天底局主山末段边界不在主山轴终点上, 交给段模型端点投影回退
                            if (forceNadir) return null;
                            return (SegmentPoint?)new SegmentPoint
                            {
                                X = end.X,
                                Y = end.Y,
                                Z = end.Z
                            };
                        }
                        return fireAt(boundaryIdx);
                    },
                    forceNadir);
            }

            return BiomeSegmenter.Build(input, _session.Splits.RouteStartIndex, _session.Splits.RouteEndIndex, fireAt, forceNadir);
        }
    }
}
