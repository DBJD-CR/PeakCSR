using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace PeakCSR
{
    // 待补传战报队列: 持久化 + 指数退避重投 + 待核验轮询 + 云端不可达熔断
    public sealed class PendingReportQueue
    {
        // 待补传战报 (上报重试窗口内没结算成功的局)
        // 关键点: 上报失败绝不能只写个 Pending 状态就完事，
        // 这里先落本地队列, 之后由 Start / 结算后 / 打开面板三条路径驱动重投。
        // internal 而非 private: PendingReportStore 需要按字段做持久化映射
        internal sealed class PendingReport
        {
            public string InviteCode;
            public string OpponentSteamId;
            public string OpponentName;
            public int OpponentElo;
            public string WinnerSteamId;
            public int Seed;
            public int LevelIndex;
            public int Ascent;
            public PcsrRuleFormat Format;
            public PcsrPlaystyle Playstyle;
            public int Route;
            // 本局宝石类型 (0 黄 / 1 蓝 / 2 红 / 3 绿, -1 未知)
            public int SeedType = -1;
            public string BiomeCode = "";
            public string EndReason = "";
            public int[] SegmentWeights;
            public long DurationMs;
            public long MatchStartAtUnixMs;
            public long MatchElapsedMs;
            public float MyProgress;
            public float OppProgress;
            // 强制天底局: 双方是否进入过天底 (ELO 进度补偿维度)
            public bool SelfEnteredNadir;
            public bool OppEnteredNadir;
            public bool IsVoid;
            public string VoidReason;
            // 随战报保存的分段快照: 补传时一并重投, 避免走离线队列后丢失赛段
            public List<CloudSplitDto> MySplits;
            public List<CloudSplitDto> OppSplits;
            // 随战报保存的攀爬曲线: 补传时一并重投
            public long[][] MyCurve;
            public long[][] OppCurve;
            public List<ClimbCurveEvent> MyEvents;
            public List<ClimbCurveEvent> OppEvents;
            public AffStatsDto MyAffStats;
            public AffStatsDto OppAffStats;
            public int Attempts;
            public float NextAttemptAt;
            // 首次登记时刻: 判定 pending 是否已长期卡死
            // 用跨进程有意义的时间源
            public long FirstSeenUnixSec;
            // 云端已返回 pending (受理但未结算): 说明请求是通的, 只是还差对手/上游
            public bool CloudAccepted;
            // 待核验轮询已走过的步数
            public int VerifyPolls;
            // RANKED 完整性摘要 (仅内存保存, 不落盘: 重启后该局已无意义)
            public MatchIntegritySummary Integrity;
        }

        // 单局补传上限: 超过后放弃, 避免无限重投打爆 Worker 配额
        private const int MaxPendingAttempts = 200;
        // 补传基础间隔与退避上限 (秒)
        private const float PendingRetryBaseSeconds = 45f;
        private const float PendingRetryMaxSeconds = 900f;
        // 连续投递失败这么多次就明确告知玩家"云端不可达", 不再只在 UI 上显示"待结算"
        private const int CloudUnreachableWarnThreshold = 3;
        // 首投窗口结束后, 若云端已受理 (pending) 则进入待核验轮询的阶段间隔 (秒)
        private static readonly float[] VerifyPollSeconds = { 20f, 40f, 80f, 160f, 300f };

        private readonly LadderSyncService _owner;
        private readonly List<PendingReport> _pendingReports = new List<PendingReport>();
        private bool _pendingDrainRunning;
        private int _droppedReportCount;
        // 连续投递失败计数与"云端不可达"提示的一次性闸门
        private int _consecutiveReportFailures;
        private bool _cloudUnreachableAnnounced;

        public PendingReportQueue(LadderSyncService owner)
        {
            _owner = owner;
        }

        // wall clock 秒, 用于判断 pending 的真实年龄 (跨进程重启依然有效)
        private static long NowUnixSec()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        public int Count { get { return _pendingReports.Count; } }
        public int DroppedReportCount { get { return _droppedReportCount; } }
        // 是否存在任何待补传条目 (云端档案同步需要据此延后采纳权威分)
        public bool HasPending { get { return _pendingReports.Count > 0; } }
        public bool DrainRunning { get { return _pendingDrainRunning; } }

        // 待补传队列持久化
        public void LoadPendingReports()
        {
            List<PendingReportStore.Record> records = PendingReportStore.Load();
            if (records.Count == 0) return;

            int restored = 0;
            for (int i = 0; i < records.Count; i++)
            {
                PendingReportStore.Record r = records[i];
                // 同一场 (房间 + 种子) 只保留一条
                bool duplicated = false;
                for (int j = 0; j < _pendingReports.Count; j++)
                {
                    if (_pendingReports[j].InviteCode == r.InviteCode && _pendingReports[j].Seed == r.Seed)
                    {
                        duplicated = true;
                        break;
                    }
                }
                if (duplicated) continue;

                // realtimeSinceStartup 跨进程无意义: 用 -1 而不是 0
                _pendingReports.Add(new PendingReport
                {
                    InviteCode = r.InviteCode,
                    OpponentSteamId = r.OpponentSteamId,
                    OpponentName = r.OpponentName,
                    OpponentElo = r.OpponentElo,
                    WinnerSteamId = r.WinnerSteamId,
                    Seed = r.Seed,
                    LevelIndex = r.LevelIndex,
                    Ascent = r.Ascent,
                    Format = (PcsrRuleFormat)r.Format,
                    Playstyle = Playstyles.FromInt(r.Playstyle),
                    Route = r.Route,
                    SeedType = r.SeedType,
                    BiomeCode = r.BiomeCode ?? "",
                    EndReason = r.EndReason ?? "",
                    SegmentWeights = r.SegmentWeights,
                    DurationMs = r.DurationMs,
                    MatchStartAtUnixMs = r.MatchStartAtUnixMs,
                    MatchElapsedMs = r.MatchElapsedMs,
                    MyProgress = r.MyProgress,
                    OppProgress = r.OppProgress,
                    SelfEnteredNadir = r.SelfEnteredNadir,
                    OppEnteredNadir = r.OppEnteredNadir,
                    IsVoid = r.IsVoid,
                    VoidReason = r.VoidReason ?? "",
                    MySplits = r.MySplits,
                    OppSplits = r.OppSplits,
                    MyCurve = r.MyCurve,
                    OppCurve = r.OppCurve,
                    MyEvents = r.MyEvents,
                    OppEvents = r.OppEvents,
                    MyAffStats = r.MyAffStats,
                    OppAffStats = r.OppAffStats,
                    // 跨进程恢复的条目重置尝试计数
                    Attempts = 0,
                    // 沿用磁盘里的首次登记时间: 重启不应该把已经等了很久的局"洗白"
                    FirstSeenUnixSec = r.FirstSeenUnixSec > 0 ? r.FirstSeenUnixSec : NowUnixSec(),
                    NextAttemptAt = -1f
                });
                restored++;
            }
            if (restored > 0)
            {
                PcsrLog.LogInfo("[PeakCSR] 已从磁盘恢复 " + restored + " 条待补传战报。");
                _owner.SetCloudStatus(new LadderSyncService.CloudStatusView { Kind = LadderSyncService.CloudStatusKind.Pending });
            }
        }

        public void SavePendingReports()
        {
            List<PendingReportStore.Record> records = new List<PendingReportStore.Record>();
            for (int i = 0; i < _pendingReports.Count; i++)
            {
                PendingReport e = _pendingReports[i];
                records.Add(new PendingReportStore.Record
                {
                    FirstSeenUnixSec = e.FirstSeenUnixSec,
                    InviteCode = e.InviteCode,
                    OpponentSteamId = e.OpponentSteamId,
                    OpponentName = e.OpponentName,
                    OpponentElo = e.OpponentElo,
                    WinnerSteamId = e.WinnerSteamId,
                    Seed = e.Seed,
                    LevelIndex = e.LevelIndex,
                    Ascent = e.Ascent,
                    Format = (int)e.Format,
                    Playstyle = (int)e.Playstyle,
                    Route = e.Route,
                    SeedType = e.SeedType,
                    BiomeCode = e.BiomeCode ?? "",
                    EndReason = e.EndReason ?? "",
                    SegmentWeights = e.SegmentWeights,
                    DurationMs = e.DurationMs,
                    MatchStartAtUnixMs = e.MatchStartAtUnixMs,
                    MatchElapsedMs = e.MatchElapsedMs,
                    MyProgress = e.MyProgress,
                    OppProgress = e.OppProgress,
                    SelfEnteredNadir = e.SelfEnteredNadir,
                    OppEnteredNadir = e.OppEnteredNadir,
                    IsVoid = e.IsVoid,
                    VoidReason = e.VoidReason,
                    MySplits = e.MySplits,
                    OppSplits = e.OppSplits,
                    MyCurve = e.MyCurve,
                    OppCurve = e.OppCurve,
                    MyEvents = e.MyEvents,
                    OppEvents = e.OppEvents,
                    MyAffStats = e.MyAffStats,
                    OppAffStats = e.OppAffStats,
                    Attempts = e.Attempts
                });
            }
            PendingReportStore.Save(records);
        }

        // 战报在重试窗口内未结算时由 CloudLadderClient 回调登记
        // integrity 只在内存里保留
        public void EnqueuePendingReport(MatchReportRequest request)
        {
            if (request == null) return;
            if (string.IsNullOrEmpty(request.InviteCode) || string.IsNullOrEmpty(request.OpponentSteamId)) return;
            // 同一场 (房间+种子) 只留一条, 重复登记直接刷新时间戳
            for (int i = 0; i < _pendingReports.Count; i++)
            {
                PendingReport e = _pendingReports[i];
                if (e.InviteCode == request.InviteCode && e.Seed == request.Seed)
                {
                    e.NextAttemptAt = Time.realtimeSinceStartup + PendingRetryDelay(e.Attempts);
                    // 首次登记可能没赶上摘要或分段, 后续重试才拿到: 有值就补上
                    if (request.Integrity != null && request.Integrity.Present) e.Integrity = request.Integrity;
                    if (request.MySplits != null && (e.MySplits == null || request.MySplits.Count > e.MySplits.Count))
                    {
                        e.MySplits = request.MySplits;
                    }
                    if (request.OppSplits != null && (e.OppSplits == null || request.OppSplits.Count > e.OppSplits.Count))
                    {
                        e.OppSplits = request.OppSplits;
                    }
                    if (request.MyCurve != null && (e.MyCurve == null || request.MyCurve.Length > e.MyCurve.Length))
                    {
                        e.MyCurve = request.MyCurve;
                    }
                    if (request.OppCurve != null && (e.OppCurve == null || request.OppCurve.Length > e.OppCurve.Length))
                    {
                        e.OppCurve = request.OppCurve;
                    }
                    if (request.MyEvents != null && (e.MyEvents == null || request.MyEvents.Count > e.MyEvents.Count))
                    {
                        e.MyEvents = request.MyEvents;
                    }
                    if (request.OppEvents != null && (e.OppEvents == null || request.OppEvents.Count > e.OppEvents.Count))
                    {
                        e.OppEvents = request.OppEvents;
                    }
                    if (request.MyAffStats != null && e.MyAffStats == null) e.MyAffStats = request.MyAffStats;
                    if (request.OppAffStats != null && e.OppAffStats == null) e.OppAffStats = request.OppAffStats;
                    if (!string.IsNullOrEmpty(request.BiomeCode) && string.IsNullOrEmpty(e.BiomeCode)) e.BiomeCode = request.BiomeCode;
                    if (!string.IsNullOrEmpty(request.EndReason) && string.IsNullOrEmpty(e.EndReason)) e.EndReason = request.EndReason;
                    if (request.SegmentWeights != null && request.SegmentWeights.Length > 0 && (e.SegmentWeights == null || e.SegmentWeights.Length == 0))
                    {
                        e.SegmentWeights = request.SegmentWeights;
                    }
                    if (e.MatchStartAtUnixMs <= 0L && request.MatchStartAtUnixMs > 0L)
                    {
                        e.MatchStartAtUnixMs = request.MatchStartAtUnixMs;
                    }
                    if (e.MatchElapsedMs <= 0L && request.MatchElapsedMs > 0L)
                    {
                        e.MatchElapsedMs = request.MatchElapsedMs;
                    }
                    SavePendingReports();
                    return;
                }
            }
            _pendingReports.Add(new PendingReport
            {
                InviteCode = request.InviteCode,
                OpponentSteamId = request.OpponentSteamId,
                OpponentName = request.OpponentName,
                OpponentElo = request.OpponentElo,
                WinnerSteamId = request.WinnerSteamId,
                Seed = request.Seed,
                LevelIndex = request.LevelIndex,
                Ascent = request.Ascent,
                Format = request.Format,
                Playstyle = Playstyles.Clamp(request.Playstyle),
                Route = request.Route,
                SeedType = request.SeedType,
                BiomeCode = request.BiomeCode ?? "",
                EndReason = request.EndReason ?? "",
                SegmentWeights = request.SegmentWeights,
                DurationMs = request.DurationMs,
                MatchStartAtUnixMs = request.MatchStartAtUnixMs,
                MatchElapsedMs = request.MatchElapsedMs,
                MyProgress = request.MyProgress01,
                OppProgress = request.OppProgress01,
                SelfEnteredNadir = request.SelfEnteredNadir,
                OppEnteredNadir = request.OppEnteredNadir,
                IsVoid = request.IsVoid,
                VoidReason = request.VoidReason ?? "",
                MySplits = request.MySplits,
                OppSplits = request.OppSplits,
                MyCurve = request.MyCurve,
                OppCurve = request.OppCurve,
                MyEvents = request.MyEvents,
                OppEvents = request.OppEvents,
                MyAffStats = request.MyAffStats,
                OppAffStats = request.OppAffStats,
                Integrity = request.Integrity,
                Attempts = 0,
                FirstSeenUnixSec = NowUnixSec(),
                NextAttemptAt = Time.realtimeSinceStartup + PendingRetryDelay(0)
            });
            _owner.SetCloudStatus(new LadderSyncService.CloudStatusView { Kind = LadderSyncService.CloudStatusKind.Pending });
            PcsrLog.LogInfo("[PeakCSR] 战报已登记待补传队列 (共 " + _pendingReports.Count + " 条)。");
            SavePendingReports();
        }

        // 队列里最久的一条 pending 已经等待了多少秒; 空队列返回 0
        public float OldestPendingAgeSeconds()
        {
            long now = NowUnixSec();
            float oldest = 0f;
            for (int i = 0; i < _pendingReports.Count; i++)
            {
                PendingReport e = _pendingReports[i];
                // 首次登记时刻缺失 (老存档没有该列) 时按当前时间补记
                if (e.FirstSeenUnixSec <= 0) e.FirstSeenUnixSec = now;
                long age = now - e.FirstSeenUnixSec;
                if (age < 0) age = 0;
                if (age > oldest) oldest = age;
            }
            return oldest;
        }

        // 队列里是否还有"仍在密集撮合阶段"的条目
        public bool AllPendingPollsExhausted()
        {
            for (int i = 0; i < _pendingReports.Count; i++)
            {
                if (_pendingReports[i].VerifyPolls < VerifyPollSeconds.Length) return false;
            }
            return true;
        }

        // 每帧定时驱动: 有到期条目就发起一次重投
        public void TickDue()
        {
            if (_pendingReports.Count == 0 || _pendingDrainRunning) return;
            float now = Time.realtimeSinceStartup;
            for (int i = 0; i < _pendingReports.Count; i++)
            {
                if (now >= _pendingReports[i].NextAttemptAt) { Drain(); break; }
            }
        }

        // 把队列里到期的战报逐条重投 (只跑一个协程, 避免并发互踩)
        public void Drain()
        {
            if (!_owner.IsCloudConfigured()) return;
            if (_pendingDrainRunning) return;
            if (_pendingReports.Count == 0) return;
            _owner.StartCoroutine(DrainRoutine());
        }

        private IEnumerator DrainRoutine()
        {
            _pendingDrainRunning = true;
            // 本轮是否有过结算: 只在有成功时才刷榜单/历史
            bool anySettledThisRound = false;
            try
            {
                float now = Time.realtimeSinceStartup;
                // 拷贝一份快照, 回调里可能改动队列
                List<PendingReport> batch = new List<PendingReport>();
                for (int i = 0; i < _pendingReports.Count; i++)
                {
                    if (_pendingReports[i].NextAttemptAt <= now) batch.Add(_pendingReports[i]);
                }

                for (int i = 0; i < batch.Count; i++)
                {
                    PendingReport e = batch[i];
                    e.Attempts++;

                    CloudLadderClient.ReportResult delivered = null;
                    // useRetryLadder: false —— 队列只管单次请求, 重投节奏由 Attempts/NextAttemptAt 控制
                    yield return _owner.Client.ReportMatch(new MatchReportRequest
                    {
                        InviteCode = e.InviteCode,
                        OpponentSteamId = e.OpponentSteamId,
                        OpponentName = e.OpponentName,
                        OpponentElo = e.OpponentElo,
                        WinnerSteamId = e.WinnerSteamId,
                        Seed = e.Seed,
                        LevelIndex = e.LevelIndex,
                        Ascent = e.Ascent,
                        Format = e.Format,
                        Route = e.Route,
                        DurationMs = e.DurationMs,
                        MatchStartAtUnixMs = e.MatchStartAtUnixMs,
                        MatchElapsedMs = e.MatchElapsedMs,
                        MyProgress01 = e.MyProgress,
                        OppProgress01 = e.OppProgress,
                        IsVoid = e.IsVoid,
                        VoidReason = e.VoidReason,
                        Playstyle = e.Playstyle,
                        SeedType = e.SeedType,
                        BiomeCode = e.BiomeCode ?? "",
                        EndReason = e.EndReason ?? "",
                        SegmentWeights = e.SegmentWeights,
                        SelfEnteredNadir = e.SelfEnteredNadir,
                        OppEnteredNadir = e.OppEnteredNadir,
                        MySplits = e.MySplits,
                        OppSplits = e.OppSplits,
                        MyCurve = e.MyCurve,
                        OppCurve = e.OppCurve,
                        MyEvents = e.MyEvents,
                        OppEvents = e.OppEvents,
                        MyAffStats = e.MyAffStats,
                        OppAffStats = e.OppAffStats,
                        Integrity = e.Integrity
                    }, r => { delivered = r; }, false);

                    if (delivered != null && delivered.HasAuthoritativeElo)
                    {
                        _pendingReports.Remove(e);
                        SavePendingReports();
                        ClearReportFailureStreak();
                        // 与首投路径同一口径: 有权威档案快照就整份收敛,
                        // 只覆盖分数会在这里留下"ELO 跟云端、胜负跟本地"的分裂
                        if (!_owner.ApplySettledAuthoritative(delivered.Profile, delivered.AuthElo))
                        {
                            // 分数不可信: 队列条目已移除 (云端确实结算了), 但不污染本地档案
                            PcsrLog.LogWarning("[PeakCSR] 待补传战报补发结算但权威分不可信，保留本地档案。");
                            continue;
                        }
                        _owner.SetCloudStatus(new LadderSyncService.CloudStatusView
                        {
                            Kind = delivered.IsVoid ? LadderSyncService.CloudStatusKind.Voided : LadderSyncService.CloudStatusKind.Settled,
                            Elo = delivered.AuthElo,
                            Detail = delivered.VerifyMethod
                        });
                        PcsrLog.LogInfo("[PeakCSR] 待补传战报补发成功 (" + delivered.VerifyMethod + ") -> ELO " + delivered.AuthElo);
                        LadderSyncService.AnnounceCloudSettled(delivered.AuthElo, delivered.VerifyMethod, delivered.IsVoid);
                        // 刷新推迟到整轮结束
                        anySettledThisRound = true;
                        continue;
                    }

                    if (delivered == null || delivered.Failed)
                    {
                        NoteReportFailure();
                        // 投递彻底失败: 退回长间隔重试, 不能按"已受理"节奏高频轮询
                        e.CloudAccepted = false;
                    }
                    else
                    {
                        // 云端给了可解析响应 (哪怕是 pending): 链路是通的, 失败连击到此为止
                        ClearReportFailureStreak();
                        e.CloudAccepted = true;
                    }

                    if (!e.CloudAccepted)
                    {
                        // 网络层失败: 沿用指数退避, 且不计入"待核验轮询"额度
                        if (e.Attempts >= MaxPendingAttempts)
                        {
                            _pendingReports.Remove(e);
                            SavePendingReports();
                            _droppedReportCount++;
                            PcsrLog.LogWarning("[PeakCSR] 待补传战报重试 " + e.Attempts + " 次仍失败，已放弃 (房间 " + e.InviteCode
                                + ")。本局本地分已生效, 但云端未认账, 总放弃数: " + _droppedReportCount + "。");
                            continue;
                        }
                        e.NextAttemptAt = Time.realtimeSinceStartup + PendingRetryDelay(e.Attempts);
                        SavePendingReports();
                        continue;
                    }

                    // 云端已受理但还没结算: 用较密的节奏去撮合对手的上报
                    if (e.VerifyPolls >= VerifyPollSeconds.Length)
                    {
                        // 轮询额度用完: 降级到长间隔继续挂着, 直到玩家退出或达到总上限
                        if (e.Attempts >= MaxPendingAttempts)
                        {
                            _pendingReports.Remove(e);
                            SavePendingReports();
                            _droppedReportCount++;
                            PcsrLog.LogWarning("[PeakCSR] 待补传战报重试 " + e.Attempts + " 次仍失败，已放弃 (房间 " + e.InviteCode
                                + ")。本局本地分已生效, 但云端未认账, 总放弃数: " + _droppedReportCount + "。");
                            continue;
                        }
                        e.NextAttemptAt = Time.realtimeSinceStartup + PendingRetryDelay(e.Attempts);
                    }
                    else
                    {
                        float wait = VerifyPollSeconds[e.VerifyPolls];
                        e.VerifyPolls++;
                        e.NextAttemptAt = Time.realtimeSinceStartup + wait;
                        PcsrLog.LogInfo("[PeakCSR] 待核验轮询 " + e.VerifyPolls + "/" + VerifyPollSeconds.Length
                            + " (房间 " + e.InviteCode + ")，" + Mathf.CeilToInt(wait) + "s 后再试探撮合。");
                    }
                    SavePendingReports();
                }

                // 本轮有成功就顺手把整轮缓存刷一次, 失败时完全不刷新:
                // 榜单/历史在离线期间刷新只会白白消耗请求且注定失败
                if (anySettledThisRound)
                {
                    // 补传成功是"云端刚被打通"的最可靠信号, 顺手把积压的 PB 推上去
                    _owner.SyncPendingPbs();
                    _owner.RefreshLeaderboard();
                    _owner.RefreshHistory(true);
                }
            }
            finally
            {
                _pendingDrainRunning = false;
            }
        }

        // 指数退避
        private static float PendingRetryDelay(int attempt)
        {
            if (attempt <= 1) return PendingRetryBaseSeconds;
            float delay = PendingRetryBaseSeconds * (float)System.Math.Pow(2, attempt - 1);
            return delay > PendingRetryMaxSeconds ? PendingRetryMaxSeconds : delay;
        }

        // ===== 云端可达性熔断与提示 =====
        public void NoteReportFailure()
        {
            _consecutiveReportFailures++;
            if (_consecutiveReportFailures < CloudUnreachableWarnThreshold) return;
            if (_cloudUnreachableAnnounced) return;

            _cloudUnreachableAnnounced = true;
            _owner.SetCloudStatus(new LadderSyncService.CloudStatusView
            {
                Kind = LadderSyncService.CloudStatusKind.Error,
                Detail = "cloud_unreachable"
            });
            PcsrLog.LogWarning("[PeakCSR] 连续 " + _consecutiveReportFailures
                + " 次无法连接云端天梯，本局分数暂时只在本机生效，稍后会自动补传。");
            TryAnnounceCloudUnreachable();
        }

        public void ClearReportFailureStreak()
        {
            _consecutiveReportFailures = 0;
            _cloudUnreachableAnnounced = false;
        }

        private static void TryAnnounceCloudUnreachable()
        {
            try
            {
                MatchCoordinator coordinator = MatchCoordinator.Instance;
                if (coordinator == null) return;
                coordinator.Gateway.PushSystemChat(CsrLoc.T("cloud.unreachable"));
            }
            catch
            {
            }
        }
    }
}
