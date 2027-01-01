using System;
using HarmonyLib;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 修正 RANKED 原生 RaceProgress 的进度跳变与结算失真
    //
    // 几何口径: 主山段用 LineProgressAxis (路线起终点 + 加权剩余代价), 单群系冲刺用 ProgressProjection 锚点链
    //          主山在直线轴取点失败时回退锚点链兜底
    // 本补丁负责三件事:
    //   1) 用几何值替换 RANKED 的离散索引算法
    //   2) 补回 RANKED 自己的"零点归一化", 但带健全性护栏
    //   3) 削抖跟随真实回落 + 只有确认登顶才给 1.0
    [HarmonyPatch(typeof(RaceProgress), "Current")]
    public static class ProgressMonotonicPatch
    {
        // 开赛首帧的几何值, 作为零点基准
        private static float _geoBaseline;
        private static bool _hasGeoBaseline;
        // 首帧几何异常偏高时放弃基线归零: 宁可显示偏高的真实值, 也不要把整段地图抹平
        private static bool _skipBaselineNormalization;

        // 几何采样连续失效的帧数, 用于诊断"为什么某段时间进度不更新"
        private static int _fallbackFrames;
        private static float _lastFallbackLogAt;
        private const int FallbackWarnFrames = 120;

        // 直线轴缓存 (anchors 引用与路线号不变则轴不变)
        private static ProgressAnchor[] _lineAxisSource;
        private static int _lineAxisRoute = int.MinValue;
        private static LineProgressAxis _lineAxis;

        private static bool TryGetLineAxis(int route, ProgressAnchor[] anchors, out LineProgressAxis axis)
        {
            if (route < 0)
            {
                axis = new LineProgressAxis();
                return false;
            }
            // 失败不缓存: 出口篝火可能在场景初始化稍后才出现, 允许后续帧重试直到就绪
            if (_lineAxisSource == null || !ReferenceEquals(anchors, _lineAxisSource) || _lineAxisRoute != route)
            {
                LineProgressAxis built;
                bool ok = LineProgressRoute.TryBuildAxis(anchors, route, out built);
                if (ok)
                {
                    _lineAxisSource = anchors;
                    _lineAxisRoute = route;
                    _lineAxis = built;
                }
                else
                {
                    axis = new LineProgressAxis();
                    return false;
                }
            }
            axis = _lineAxis;
            return axis.Valid;
        }

        public static void ResetGeometryBaseline()
        {
            _geoBaseline = 0f;
            _hasGeoBaseline = false;
            _skipBaselineNormalization = false;
            _fallbackFrames = 0;
            _lineAxisSource = null;
            _lineAxisRoute = int.MinValue;
            _lineAxis = new LineProgressAxis();
            _lineLogged = false;
            ResetNadirPhase();
        }

        // 锚点链预计算缓存
        private static ProgressAnchor[] _preparedSource;
        private static ProgressProjection.PreparedChain _prepared;

        private static ProgressSample ComputeByPrepared(ProgressAnchor[] anchors, UnityEngine.Vector3 center)
        {
            if (!ReferenceEquals(anchors, _preparedSource) || _prepared == null)
            {
                ProgressProjection.PreparedChain built;
                if (!ProgressProjection.TryPrepare(anchors, out built))
                {
                    // 构建失败同样记住来源, 避免每帧重试
                    _preparedSource = anchors;
                    _prepared = null;
                    return ProgressProjection.ComputeByAnchors(anchors, center.x, center.y, center.z);
                }
                _preparedSource = anchors;
                _prepared = built;
            }
            return ProgressProjection.ComputeByPrepared(_prepared, center.x, center.y, center.z);
        }

        public static void ResetPreparedChain()
        {
            _preparedSource = null;
            _prepared = null;
        }

        private static int _correctedFrame = int.MinValue;
        private static float _correctedValue;

        public static void Postfix(ref float __result)
        {
            try
            {
                // 静态闸门: 只在 PCSR 对局内生效, 不污染普通 RANKED 与单人速通
                if (!MatchCoordinator.IsCurrentPeakCsrMatch()) return;
                if (__result < 0f) return;

                int frame = UnityEngine.Time.frameCount;
                if (frame == _correctedFrame)
                {
                    __result = _correctedValue;
                    return;
                }

                bool finished = HasSelfClimbedToPeak();
                float geometric = ComputeGeometricProgress();
                float value = geometric >= 0f ? geometric : __result;
                TrackFallback(geometric < 0f);

                __result = ProgressMonotonicState.Correct(value, finished);
                _correctedValue = __result;
                _correctedFrame = frame;
            }
            catch (Exception ex)
            {
                // 进度每帧求值, 确定性异常必须一次性输出
                if (DiagOnce.First("progress.correct"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 进度修正补丁异常: " + DiagOnce.Describe(ex, "progress.correct"));
                }
            }
        }

        private static int _finishedFrame = int.MinValue;
        private static bool _finishedCached;

        // 几何链路长时间取不到值时会静默回退到 RANKED 原始值
        private static void TrackFallback(bool failed)
        {
            if (!failed)
            {
                if (_fallbackFrames >= FallbackWarnFrames)
                {
                    PcsrLog.LogInfo("[PeakCSR] 进度几何采样已恢复。");
                }
                _fallbackFrames = 0;
                return;
            }

            _fallbackFrames++;
            if (_fallbackFrames < FallbackWarnFrames) return;
            if (UnityEngine.Time.realtimeSinceStartup - _lastFallbackLogAt < 10f) return;
            _lastFallbackLogAt = UnityEngine.Time.realtimeSinceStartup;

            PcsrLog.LogWarning("[PeakCSR] 进度几何采样连续失效 " + _fallbackFrames
                + " 帧，已回退到 RANKED 原始进度（锚点链或角色坐标不可用）。");
        }

        // 唯一允许把进度强制成 1.0 的条件: 服务端确认"我自己"已经完赛。
        // 不能用 race.Status == finished / Session.State == Finished:
        // 掉线作废、对手先登顶、AutoEndMs 超时收尾都会满足那两个条件,
        // 那些场景下我的进度点可能一个都没点, 却会被显示成 100%。
        private static bool HasSelfClimbedToPeak()
        {
            int frame = UnityEngine.Time.frameCount;
            if (frame == _finishedFrame) return _finishedCached;

            bool result;
            try
            {
                RaceService svc = RaceService.Instance;
                if (svc == null)
                {
                    result = false;
                }
                else
                {
                    RaceParticipant self = svc.Self;
                    result = self != null && self.State == "finished";
                }
            }
            catch
            {
                result = false;
            }

            _finishedFrame = frame;
            _finishedCached = result;
            return result;
        }

        // 按沿路线加权弧长算连续进度; 任何前提不满足都返回 -1 让调用方回退到 raw
        private static float ComputeGeometricProgress()
        {
            try
            {
                Character local = Character.localCharacter;
                if (local == null) return -1f;

                MatchCoordinator coordinator = MatchCoordinator.Instance;
                MatchSession session = coordinator != null ? coordinator.CurrentSession : null;
                IRankedPeakGateway gateway = coordinator != null ? coordinator.Gateway : null;
                if (gateway == null) return -1f;

                int route = session != null ? session.Route : 0;

                // 锚点链由 Gateway 按路线构建: 入口篝火 + 沿途进度点 + 终点锚点。
                // 终点锚点的选择本身就是路线语义 (火山/雾沼到顶峰, 其余到出口篝火)
                ProgressAnchor[] anchors;
                if (!gateway.TryGetRouteAnchors(route, out anchors)) return -1f;
                if (anchors == null || anchors.Length < 2) return -1f;

                // 阵亡后进度必须停止采样
                // 直接用游戏自己的死亡标志 (Character.data.dead)
                if (IsLocalDead(local)) return -1f;

                UnityEngine.Vector3 center = local.Center;

                // 天底标志只读一次
                bool inNadir = ReadInNadir();

                // 天底阶段: 主山锚点链与天底不共享坐标, 必须整体接管进度
                float nadir;
                if (TryComputeNadirProgress(gateway, center, inNadir, out nadir))
                {
                    LogNadirProbe(center, nadir, true, inNadir);
                    return nadir;
                }

                LogNadirProbe(center, -1f, false, inNadir);

                // 主山使用起终点直线代价轴: 消除跨群系/篝火锚点跳变
                // 直线轴在入口篝火处天然接近 0, 不再叠 geoBaseline 二次拉伸, 与段边界快照同尺
                // 单群系冲刺 (route > 0) 走下方原有锚点链算法, 贴合单段爬升地形
                if (route <= 0)
                {
                    LineProgressAxis lineAxis;
                    if (TryGetLineAxis(route, anchors, out lineAxis))
                    {
                        float lineNorm = lineAxis.Compute(center.x, center.y, center.z);
                        lineNorm = ClampUntilFinish(lineNorm, anchors, center);
                        LogLineProgress(lineAxis, center, lineNorm);
                        return lineNorm;
                    }
                }

                // 单群系冲刺与主山直线轴取点失败的兜底: 锚点链算法
                ProgressSample sample = ComputeByPrepared(anchors, center);
                if (!sample.Valid) return -1f;

                LogAnchorChain(route, anchors);

                float norm = NormalizeByBaseline(sample.Progress);
                // 终点钳制直接复用已拿到的锚点
                norm = ClampUntilFinish(norm, anchors, center);
                LogSegmentChange(sample, center, norm);
                return norm;
            }
            catch
            {
                return -1f;
            }
        }

        // 天底标志的统一读取口 (带异常兜底, 供调用链复用)
        private static bool ReadInNadir()
        {
            try { return MapHandler.Instance != null && MapHandler.Instance.inNadir; }
            catch { return false; }
        }

        // ===== 天底阶段 (天阶 8 等强制登天底的局) =====
        private const float NadirEntryProgress = 0.83f;
        private const float NadirTopProgress = 1.0f;

        // 是否已经进入过天底阶段 (进入后即使 inNadir 抖动也不退回主山口径)
        private static bool _nadirEntered;
        private static bool _nadirRollbackArmed;

        // 供结算侧读取: 本局是否进入过天底 (ELO 进度补偿维度)
        public static bool SelfEnteredNadir { get { return _nadirEntered; } }

        public static void ResetNadirPhase()
        {
            _nadirEntered = false;
            _nadirRollbackArmed = false;
        }

        // 天底阶段进度: 只做 Y 轴爬升比
        // inNadir 由调用方传入
        private static bool TryComputeNadirProgress(
            IRankedPeakGateway gateway, UnityEngine.Vector3 center, bool inNadir, out float progress)
        {
            progress = 0f;

            // 没进天底且从未进过: 交给主山口径, 天阶 < 8 的局永远走这条
            if (!inNadir && !_nadirEntered) return false;

            if (inNadir)
            {
                _nadirEntered = true;
                // 同步给会话: 结算侧的 ELO 进度补偿需要这个维度; 同时兜底补记天底入口主山末段分段
                try
                {
                    MatchCoordinator mc = MatchCoordinator.Instance;
                    MatchSession session = mc != null ? mc.CurrentSession : null;
                    if (session != null)
                    {
                        session.SelfEnteredNadir = true;
                        long entryMs = RankedPeak.Timer.RaceTimer.Instance != null
                            ? RankedPeak.Timer.RaceTimer.Instance.CurrentElapsedMs
                            : gateway.TimerElapsedMs;
                        session.RecordNadirEntrySplit(entryMs);
                    }
                }
                catch { }
                // 首次进入时放行一次回落
                if (!_nadirRollbackArmed)
                {
                    _nadirRollbackArmed = true;
                    ProgressMonotonicState.AllowOneRollback();
                }
            }

            float low;
            float high;
            if (!gateway.TryGetNadirBounds(out low, out high))
            {
                // 边界取不到 (天底物件还没激活) 时停在入口值, 不让进度掉回 0
                progress = NadirEntryProgress;
                return true;
            }

            float span = high - low;
            if (span < 1f)
            {
                progress = NadirEntryProgress;
                return true;
            }

            float t = (center.y - low) / span;
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;

            progress = NadirEntryProgress + (NadirTopProgress - NadirEntryProgress) * t;
            if (progress < NadirEntryProgress) progress = NadirEntryProgress;
            if (progress > 0.999f) progress = 0.999f;
            return true;
        }

        // 本机是否已阵亡
        //
        // 用 Character.data.dead 而不是坐标判定: 死亡标志由游戏本体在 RPCA_Die
        // 广播时置位, 是确定性事实; 而坐标在传送后仍会漂移, 不适合当判据。
        private static bool IsLocalDead(Character local)
        {
            try
            {
                if (local == null || local.data == null) return false;
                return local.data.dead;
            }
            catch
            {
                return false;
            }
        }

        // 未点亮篝火前不给 100%
        //
        // 几何上走到终点区域后进度就会到 1.0, 但此时玩家还没点亮篝火/还没登顶完赛,
        // 中间存在一段"显示 100% 却没结束"的窗口。这里把上限压到 0.999 (99.9%),
        // 真正的 100% 只由 HasSelfClimbedToPeak 触发。
        //
        // 只钳"已达终点"的情形, 不影响正常爬升途中的任何数值。
        private const float PreFinishCap = 0.999f;

        // 终点钳制直接复用调用方已经拿到的锚点链
        private static float ClampUntilFinish(float norm, ProgressAnchor[] anchors, UnityEngine.Vector3 center)
        {
            if (norm < PreFinishCap) return norm;
            try
            {
                if (anchors == null || anchors.Length == 0) return norm;

                // 锚点链末点就是本局的终点: 单群系是出口篝火, 顶峰路线是顶点点位
                // 两者都以末点 Z 作为"贴近终点"的判据
                ProgressAnchor end = anchors[anchors.Length - 1];
                bool nearFinish = center.z >= end.Z - 6f;

                return nearFinish ? PreFinishCap : norm;
            }
            catch
            {
                return norm;
            }
        }

        // 开赛首帧的几何值就是"起点进度", 之后线性搬到 0
        // 与 RANKED 原生 Current() 的 _baseline 语义一致:
        //   num2 = 1 - _baseline; (num - _baseline) / num2
        private const float BaselineSanityLimit = 0.10f;

        private static float NormalizeByBaseline(float geo)
        {
            if (!_hasGeoBaseline)
            {
                _geoBaseline = geo;
                _hasGeoBaseline = true;

                if (geo > BaselineSanityLimit)
                {
                    _skipBaselineNormalization = true;
                    PcsrLog.LogWarning("[PeakCSR] 进度零点异常: 开赛首帧几何=" + geo.ToString("F4")
                        + " 高于健全阈值 " + BaselineSanityLimit.ToString("F2")
                        + ", 已放弃基线归零, 直接使用几何进度。");
                    return geo;
                }

                PcsrLog.LogInfo("[PeakCSR] 进度零点已归零 (出生点偏移不再计入进度)。");
                return 0f;
            }

            if (_skipBaselineNormalization) return geo;

            float span = 1f - _geoBaseline;
            if (span <= 0.001f) return geo;

            float norm = (geo - _geoBaseline) / span;
            if (norm < 0f) norm = 0f;
            if (norm > 1f) norm = 1f;
            return norm;
        }

        // 天底诊断
        private static bool _probeInit;
        private static bool _lastProbeInNadir;

        // inNadir 由调用方传入: 探针只负责"状态变了才打日志", 不再重复读外部属性
        private static void LogNadirProbe(UnityEngine.Vector3 center, float progress, bool nadirActive, bool inNadir)
        {
            try
            {
                // 只在进/出天底那一刻打, 其余帧直接返回
                if (_probeInit && inNadir == _lastProbeInNadir) return;
                _probeInit = true;
                _lastProbeInNadir = inNadir;

                string bounds = "?";
                try
                {
                    MatchCoordinator mc = MatchCoordinator.Instance;
                    IRankedPeakGateway gw = mc != null ? mc.Gateway : null;
                    float low;
                    float high;
                    if (gw != null && gw.TryGetNadirBounds(out low, out high))
                    {
                        bounds = low.ToString("F0") + ".." + high.ToString("F0")
                            + " span=" + (high - low).ToString("F0");
                    }
                }
                catch { }

                PcsrLog.LogInfo("[PeakCSR] 天底探针: inNadir=" + (inNadir ? "是" : "否")
                    + " 接管=" + (nadirActive ? "是" : "否")
                    + " 进度=" + (progress >= 0f ? (progress * 100f).ToString("F1") + "%" : "-")
                    + " 坐标Y=" + center.y.ToString("F1")
                    + " 边界Y=[" + bounds + "]");
            }
            catch { }
        }

        // 锚点链每张图只打一次, 输出真实计算口径供校准
        //
        // 去重必须放在构造字符串之前: 本函数每帧被调用,
        // 原先先拼完整条链再比较, 每帧都白分配一个 StringBuilder 与若干字符串
        //
        // 判同用数组引用: 锚点链由 Gateway 缓存持有, 换图时整条重建 (新数组),
        // 内容从不原地修改。所以引用相同 <=> 链完全相同, 比按字段比对更精确也更快
        private static int _lastChainRoute = int.MinValue;
        private static ProgressAnchor[] _lastChainAnchors;

        private static void LogAnchorChain(int route, ProgressAnchor[] anchors)
        {
            try
            {
                if (route == _lastChainRoute && ReferenceEquals(anchors, _lastChainAnchors)) return;
                _lastChainRoute = route;
                _lastChainAnchors = anchors;

                // 确认要打日志之后才构造字符串
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                for (int i = 0; i < anchors.Length; i++)
                {
                    if (i > 0) sb.Append(' ');
                    sb.Append('(').Append(anchors[i].Z.ToString("F0")).Append(')');
                }
                bool summit = false;
                for (int i = 0; i < anchors.Length; i++)
                {
                    if (anchors[i].IsSummit) { summit = true; break; }
                }

                // route 能反查群系, 日志里不再记录
                PcsrLog.LogInfo("[PeakCSR] 进度锚点链: 到顶峰=" + (summit ? "是" : "否")
                    + " 锚点数=" + anchors.Length
                    + " 总长(3D)=" + ProgressProjection.RawLength(anchors).ToString("F0")
                    + " z链=[" + sb + "]");

                // 真实计算口径: 主轴 / 清洗掉的点 / 每段 dy dz 与加权占比
                PcsrLog.LogInfo("[PeakCSR] 进度主轴链: " + ProgressProjection.ChainSummary(anchors));
            }
            catch
            {
            }
        }

        private static bool _lineLogged;

        private static void LogLineProgress(LineProgressAxis axis, UnityEngine.Vector3 center, float norm)
        {
            if (_lineLogged) return;
            _lineLogged = true;
            try
            {
                PcsrLog.LogInfo("[PeakCSR] 直线进度轴已启用: S=(" + axis.Sx.ToString("F0") + "," + axis.Sy.ToString("F0") + "," + axis.Sz.ToString("F0")
                    + ") T=(" + axis.Tx.ToString("F0") + "," + axis.Ty.ToString("F0") + "," + axis.Tz.ToString("F0")
                    + ") 总代价=" + axis.Total.ToString("F0") + " 首采样=" + (norm * 100f).ToString("F2") + "%"
                    + " 当前坐标=(" + center.x.ToString("F0") + "," + center.y.ToString("F0") + "," + center.z.ToString("F0") + ")");
            }
            catch { }
        }

        // 段落切换时才打一行, 用于验证"玩家是否真的随着前进在换段"
        private static int _lastLoggedSegment = int.MinValue;
        private static void LogSegmentChange(ProgressSample sample, UnityEngine.Vector3 center, float norm)
        {
            try
            {
                if (sample.SegmentIndex == _lastLoggedSegment) return;
                _lastLoggedSegment = sample.SegmentIndex;
                PcsrLog.LogInfo("[PeakCSR] 进度进入第 " + sample.SegmentIndex + " 段"
                    + " 段内=" + (sample.SegmentT * 100f).ToString("F0") + "%"
                    + " 累计=" + sample.Travelled.ToString("F0") + "/" + sample.Total.ToString("F0")
                    + " 换算=" + (norm * 100f).ToString("F1") + "%"
                    + " 坐标=(" + center.x.ToString("F0") + "," + center.y.ToString("F0") + "," + center.z.ToString("F0") + ")");
            }
            catch
            {
            }
        }
    }

    // 修掉 RANKED 把自己的进度显示成 "??"
    //
    // RANKED 的 OwnDisplayHidden() 是给 Nadir/Gloom 区域做"进度不可信"遮挡用的,
    // 判定方式是 maxProgressPointReached 指向的进度点标题等于 "GLOOM":
    //     return string.Equals(array[maxProgressPointReached]?.title, "GLOOM", ...);
    // 但雾沼/城塞路线 (Route=4, 标题序列 3=GLOOM, 4=THE CITADEL) 的起点恰好是索引 3,
    // JumpToSegment(3) 直接把 maxProgressPointReached 设成 3,
    // 于是整局自己的进度都被遮挡成 "?? %"; 对手看自己的数据不走这条分支, 所以互相看都正常。
    // PCSR 的进度是几何算出来的, 本来就可信, 对局内一律不允许隐藏。
    [HarmonyPatch(typeof(RaceProgress), "OwnDisplayHidden")]
    public static class OwnProgressVisibilityPatch
    {
        public static void Postfix(ref bool __result)
        {
            try
            {
                if (!MatchCoordinator.IsCurrentPeakCsrMatch()) return;
                __result = false;
            }
            catch
            {
            }
        }
    }

    // MountainProgressHandler.ProgressPoint 是公有嵌套类型, 这里做一个轻量投影避免反射开销
    internal struct ProgressPointEx
    {
        public bool HasPosition;
        // 平路段与垂直段都要参与归一化, 只留 Z 会让平路几乎没有权重
        public float X;
        public float Y;
        public float Z;
        public bool IsNadir;
        // 群系在本次山体里的出现序号 (0 起, 相邻同名群系视为同一群系)
        public int BiomeOrdinal;
        // 段名真值
        public string Title;
        // 群系枚举原始整数值, 用于反查该点属于本次地图的第几个 Segment
        public int BiomeRaw;

        public static ProgressPointEx[] From(Array points)
        {
            if (points == null) return new ProgressPointEx[0];
            int len = points.Length;
            ProgressPointEx[] arr = new ProgressPointEx[len];

            // 用群系枚举值的"出现顺序"编号: RANKED 已按地图实际群系顺序重排 progressPoints,
            // 所以相同 biome 必然连续出现, 序号可以直接按变化累加。
            int ordinal = -1;
            object lastBiome = null;
            for (int i = 0; i < len; i++)
            {
                object p = points.GetValue(i);
                ProgressPointEx item = new ProgressPointEx();
                if (p != null)
                {
                    MountainProgressHandler.ProgressPoint pt = p as MountainProgressHandler.ProgressPoint;
                    if (pt != null)
                    {
                        item.Title = pt.title ?? "";
                        item.BiomeRaw = (int)pt.biome;
                        item.IsNadir = string.Equals(pt.title, "NADIR", StringComparison.OrdinalIgnoreCase);
                        if (!Equals(pt.biome, lastBiome))
                        {
                            ordinal++;
                            lastBiome = pt.biome;
                        }
                        item.BiomeOrdinal = ordinal < 0 ? 0 : ordinal;
                        if (pt.transform != null)
                        {
                            item.HasPosition = true;
                            item.X = pt.transform.position.x;
                            item.Y = pt.transform.position.y;
                            item.Z = pt.transform.position.z;
                        }
                    }
                    else
                    {
                        item.BiomeOrdinal = ordinal < 0 ? 0 : ordinal;
                    }
                }
                else
                {
                    item.BiomeOrdinal = ordinal < 0 ? 0 : ordinal;
                }
                arr[i] = item;
            }
            return arr;
        }
    }

    // RANKED 在开赛瞬间 (ReleaseWhenStartReached) 会调用 RaceProgress.Reset(),
    // 而我们的单调缓存在 StartNewSession 时才重置, 两者临界点不一致。
    // 这里把两个重置对齐, 避免"开赛前采样"被当成"开赛后基准"。
    [HarmonyPatch(typeof(RaceProgress), "Reset")]
    public static class ProgressResetSyncPatch
    {
        public static void Prefix()
        {
            try
            {
                if (!MatchCoordinator.IsCurrentPeakCsrMatch()) return;
                ProgressMonotonicState.Reset();
                // 几何零点必须与单调缓存同步重置: 否则上一局的零点会带进新的一局
                ProgressMonotonicPatch.ResetGeometryBaseline();
                ProgressMonotonicPatch.ResetPreparedChain();
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("progress.reset"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 进度基准同步异常: " + DiagOnce.Describe(ex, "progress.reset"));
                }
            }
        }
    }
}
