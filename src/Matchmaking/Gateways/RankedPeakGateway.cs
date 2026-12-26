using System;
using System.Collections.Generic;
using System.Reflection;
using RankedPeak.Live;
using RankedPeak.Models;
using RankedPeak.Services;
using RankedPeak.Timer;
using RankedPeak.Ui;
using UnityEngine;

namespace PeakCSR
{
    // RankedPeak 外部依赖的具体网关封装 (原 MatchController 里对 RaceService/RaceLiveConnection/RaceTimer
    // 的直接散调全部收口于此; 聊天框系统消息注入也迁移到这里, 业务层不再反向依赖补丁类)
    public sealed class RankedPeakGateway : IRankedPeakGateway
    {
        private const float OpponentHeartbeatStaleSeconds = MatchSession.OpponentHeartbeatStaleSeconds;

        private MethodInfo _onChatEntryMethod;

        // 地图几何查询 (进度点/篝火/锚点链/天底上下界/路线区间) 委托 MapRouteGeometry
        private readonly MapRouteGeometry _geometry;

        public RankedPeakGateway()
        {
            _geometry = new MapRouteGeometry(delegate { return CurrentRace; });
        }

        public bool ServiceAvailable
        {
            get { return RaceService.Instance != null; }
        }

        public bool IsHost
        {
            get
            {
                RaceService svc = RaceService.Instance;
                return svc != null && svc.IsHost;
            }
        }

        public bool InRace
        {
            get
            {
                RaceService svc = RaceService.Instance;
                return svc != null && svc.InRace;
            }
        }

        public bool RaceIsOver
        {
            get
            {
                RaceService svc = RaceService.Instance;
                return svc != null && svc.RaceIsOver;
            }
        }

        public RaceInfo CurrentRace
        {
            get
            {
                RaceService svc = RaceService.Instance;
                return svc != null ? svc.CurrentRace : null;
            }
        }

        public RaceInfo LastFinishedRace
        {
            get
            {
                RaceService svc = RaceService.Instance;
                return svc != null ? svc.LastFinishedRace : null;
            }
        }

        public long? MsUntilStart
        {
            get
            {
                RaceService svc = RaceService.Instance;
                return svc != null ? svc.MsUntilStart : null;
            }
        }

        // AutoEndMs 是服务端下发的"该局结束后多少毫秒自动收房",
        // PCSR 房间用 RoomMagicCodec 编码过赛制, 但原始毫秒值仍可从 CurrentRace 读到。
        public int AutoEndSecondsApprox
        {
            get
            {
                try
                {
                    RaceInfo race = CurrentRace;
                    if (race == null) return 30;
                    int ms = race.AutoEndMs;
                    if (ms <= 0) return 30;
                    // 编码过的魔数不是真实毫秒, 统一按默认 30 秒播报
                    if (RoomMagicCodec.IsCurrentCsrMagicMs(ms)) return 30;
                    int seconds = (int)System.Math.Round(ms / 1000.0);
                    if (seconds < 1) seconds = 1;
                    if (seconds > 120) seconds = 120;
                    return seconds;
                }
                catch
                {
                    return 30;
                }
            }
        }

        public RaceParticipant Self
        {
            get
            {
                RaceService svc = RaceService.Instance;
                return svc != null ? svc.Self : null;
            }
        }

        public string GameVersion
        {
            get
            {
                try { return MapCatalog.GameVersion ?? ""; } catch { return ""; }
            }
        }

        public string MapSetHash
        {
            get
            {
                try { return MapCatalog.MapSetHash ?? ""; } catch { return ""; }
            }
        }

        public string MySteamId
        {
            get
            {
                try { return SteamIdentity.GetSteamId64() ?? ""; } catch { return ""; }
            }
        }

        public string VanillaPlayerName
        {
            get
            {
                try { return PlayerNameSanitizer.Current("") ?? ""; } catch { return ""; }
            }
        }

        public bool LiveConnected
        {
            get { return PhotonConnectivityProbe.IsLiveConnected(); }
        }

        public bool LiveActive
        {
            get { return PhotonConnectivityProbe.IsLiveActive(); }
        }

        public TimerState TimerState
        {
            get
            {
                try { return RaceTimer.Instance != null ? RaceTimer.Instance.State : TimerState.Idle; }
                catch { return TimerState.Idle; }
            }
        }

        public long TimerElapsedMs
        {
            get
            {
                try { return RaceTimer.Instance != null ? RaceTimer.Instance.CurrentElapsedMs : 0L; }
                catch { return 0L; }
            }
        }

        // 取 RANKED 的 LastRunRecord, 但必须能证明它属于本局
        //
        // RaceTimer.OnRunStarted 不会清 LastRunRecord, 所以主菜单里它一直留着上一局的记录。
        // 校验方式: seed 与 levelIndex 必须与本次对局一致; seed 未知(-1)时退而只校验关卡。
        // 两者都拿不到可靠值就返回 null, 让调用方走原有逻辑, 宁可少一次校正也不能误判。
        private RunRecord GetAuthoritativeRun(int seed, int levelIndex)
        {
            try
            {
                RunRecord rec = RaceTimer.Instance != null ? RaceTimer.Instance.LastRunRecord : null;
                if (rec == null) return null;
                if (rec.TotalMs <= 0) return null;
                if (rec.Result != RunResult.Completed) return null;

                // 关卡必须一致 (RANKED 记录的是实际加载的场景槽位)
                if (levelIndex >= 0 && rec.LevelIndex >= 0 && rec.LevelIndex != levelIndex) return null;
                // seed 双方都有效时必须一致; 任一方为 -1/0 视为"不可比", 不因此否决
                if (seed > 0 && rec.Seed > 0 && rec.Seed != seed) return null;

                return rec;
            }
            catch { return null; }
        }

        // RANKED 权威总用时: 取自 RunRecord.TotalMs (_finalMs), 在 EndRun 时落定
        public long AuthoritativeRunMs(int seed, int levelIndex)
        {
            RunRecord rec = GetAuthoritativeRun(seed, levelIndex);
            return rec != null ? rec.TotalMs : 0L;
        }

        // RANKED 权威分段 (段名 + 累计用时)
        // 返回副本, 避免调用方拿到 RANKED 内部可变 List 的引用
        public List<RankedSplitRaw> AuthoritativeRunSplits(int seed, int levelIndex)
        {
            List<RankedSplitRaw> result = new List<RankedSplitRaw>();
            RunRecord rec = GetAuthoritativeRun(seed, levelIndex);
            if (rec == null || rec.Splits == null) return result;
            try
            {
                for (int i = 0; i < rec.Splits.Count; i++)
                {
                    SplitRecord s = rec.Splits[i];
                    if (s == null) continue;
                    RankedSplitRaw item = new RankedSplitRaw();
                    item.SegmentName = s.SegmentName ?? "";
                    item.ElapsedMs = s.ElapsedMs;
                    result.Add(item);
                }
            }
            catch { }
            return result;
        }

        // RANKED RunSentinel 反作弊摘要
        public MatchIntegritySummary AuthoritativeRunIntegrity(int seed, int levelIndex)
        {
            MatchIntegritySummary summary = new MatchIntegritySummary();

            // PCSR 封堵补丁的命中先落进摘要, 与 RANKED 是否有数据无关
            try
            {
                // IReadOnlyList 没有 CopyTo, 手工搬一次
                // 只搬硬证据: 软观察项上送会让云端误判成作弊
                IReadOnlyList<string> kinds = ExploitGuard.HardKinds;
                if (kinds != null && kinds.Count > 0)
                {
                    string[] arr = new string[kinds.Count];
                    for (int i = 0; i < kinds.Count; i++) arr[i] = kinds[i];
                    summary.ExploitKinds = arr;
                }
            }
            catch
            {
            }

            // 道具观测样本: 只收"外来程序集生成 + 不在基线"的组合
            // 另有旁观视角收到的一批: 那不是本机的生成链路, 但正是
            // "有人在对局里把东西刷进来"的直接痕迹, 单独带标记合进去
            try
            {
                List<string> merged = new List<string>();
                if (ItemSpawnAudit.HasEvidence)
                {
                    string[] samples = ItemSpawnAudit.GetSamples();
                    if (samples != null) merged.AddRange(samples);
                }
                if (ItemSpawnAudit.HasPeerAnomaly)
                {
                    string[] peers = ItemSpawnAudit.GetPeerSamples();
                    if (peers != null)
                    {
                        for (int i = 0; i < peers.Length; i++)
                        {
                            merged.Add("peer:" + peers[i]);
                        }
                    }
                }
                if (merged.Count > 0) summary.ForeignItemSamples = merged.ToArray();
            }
            catch
            {
            }

            try
            {
                RunRecord rec = GetAuthoritativeRun(seed, levelIndex);
                if (rec == null || rec.Integrity == null)
                {
                    // 没有任何硬证据也没有道具样本才返回 null
                    if (summary.ExploitKinds.Length == 0
                        && (summary.ForeignItemSamples == null || summary.ForeignItemSamples.Length == 0))
                    {
                        return null;
                    }
                    summary.Evaluate(null);
                    return summary;
                }

                // 物理下限与赛制有关: 冲刺局本来就比全山短得多,
                // 用全山的 5 分钟门槛会把合法冲刺全部标成可疑
                PcsrRuleFormat? format = null;
                try
                {
                    Func<PcsrRuleFormat> f = CoordinatorFormat;
                    if (f != null) format = f();
                }
                catch
                {
                }

                RankedPeak.Tracking.IntegrityReport r = rec.Integrity;
                summary.Present = true;
                summary.GameElapsedMs = r.gameElapsedMs;
                summary.RealElapsedMs = r.realElapsedMs;
                summary.ClockRatio = r.clockRatio;
                summary.SampleCount = r.sampleCount;
                summary.CensusHash = r.censusHash ?? "";
                summary.CensusCount = r.census == null ? 0 : r.census.Count;
                summary.MissingAnchors = r.missingAnchors == null ? 0 : r.missingAnchors.Count;
                summary.GuardedCommands = r.guardedCommands;
                summary.MinTimeScale = r.minTimeScale;
                summary.MaxTimeScale = r.maxTimeScale;
                summary.TimeScaleFrames = r.timeScaleFrames;
                summary.PausedFrames = r.pausedFrames;

                // tick 位图: 按 IntegrityFlags 逐位统计命中帧数
                List<ushort> ticks = RankedPeak.Tracking.IntegrityReport.DecodeTicks(r.ticks);
                if (ticks != null)
                {
                    summary.TotalTicks = ticks.Count;
                    for (int i = 0; i < ticks.Count; i++)
                    {
                        ushort t = ticks[i];
                        if (t == 0) continue;
                        // 只把具体的物理/时钟异常位计入可疑 tick:
                        // 0x01(NoObservation)、StatusFrozen、GroundedNoGround 等日常状态位不算,
                        // 否则会出现"可疑占比 100% 但所有异常项均为 0"的误报。
                        if ((t & SuspiciousTickMask) == 0) continue;
                        summary.FlaggedTicks++;
                        CountFlag(t, IntegrityFlag.Teleport, ref summary.TeleportTicks);
                        CountFlag(t, IntegrityFlag.Flight, ref summary.FlightTicks);
                        CountFlag(t, IntegrityFlag.KinematicNoCause, ref summary.KinematicTicks);
                        CountFlag(t, IntegrityFlag.SpeedImpossible, ref summary.SpeedImpossibleTicks);
                        CountFlag(t, IntegrityFlag.SpeedModNoCause, ref summary.SpeedModTicks);
                        CountFlag(t, IntegrityFlag.StaminaNoDrain, ref summary.StaminaNoDrainTicks);
                        CountFlag(t, IntegrityFlag.StaminaOverMax, ref summary.StaminaOverMaxTicks);
                        CountFlag(t, IntegrityFlag.StatusFrozen, ref summary.StatusFrozenTicks);
                        CountFlag(t, IntegrityFlag.TimeScale, ref summary.TimeScaleTicks);
                        CountFlag(t, IntegrityFlag.ClockMismatch, ref summary.ClockMismatchTicks);
                        CountFlag(t, IntegrityFlag.GroundedNoGround, ref summary.GroundedNoGroundTicks);
                    }
                }

                // 事件计数: 只关心几类强信号, 其余不细分
                List<string> consoleSamples = null;
                if (r.events != null)
                {
                    for (int i = 0; i < r.events.Count; i++)
                    {
                        RankedPeak.Tracking.IntegrityEvent e = r.events[i];
                        if (e == null || string.IsNullOrEmpty(e.type)) continue;
                        switch (e.type)
                        {
                            case "forceWin": summary.ForceWinEvents++; break;
                            case "warp": summary.WarpEvents++; break;
                            case "warpRpc": summary.WarpRpcEvents++; break;
                            case "itemSpawn": summary.ItemSpawnEvents++; break;
                            case "console":
                                summary.ConsoleEvents++;
                                if (!string.IsNullOrEmpty(e.detail) && (consoleSamples == null || consoleSamples.Count < 8))
                                {
                                    if (consoleSamples == null) consoleSamples = new List<string>();
                                    string d = e.detail.Length > 120 ? e.detail.Substring(0, 120) : e.detail;
                                    if (!consoleSamples.Contains(d)) consoleSamples.Add(d);
                                }
                                break;
                            case "revive": summary.ReviveEvents++; break;
                        }
                    }
                }
                if (consoleSamples != null && consoleSamples.Count > 0)
                {
                    summary.ConsoleSamples = consoleSamples.ToArray();
                }

                summary.Evaluate(format);
                return summary;
            }
            catch (Exception ex)
            {
                // 结构变化/反射失败都不该影响结算: 返回 null 表示"无数据"
                PcsrLog.LogWarning("[PeakCSR] 读取 RANKED 完整性报告失败 (不影响结算): " + ex.Message);
                return null;
            }
        }

        // RANKED IntegrityFlags 的位值 (与 RankedPeak.Tracking.IntegrityFlags 一一对应)
        // StaminaNoDrain | StaminaOverMax | SpeedModNoCause | SpeedImpossible | Teleport |
        // Flight | KinematicNoCause | TimeScale | ClockMismatch = 0x0EF6
        private const ushort SuspiciousTickMask = 0x0EF6;

        private enum IntegrityFlag
        {
            StaminaNoDrain = 0x02,
            StaminaOverMax = 0x04,
            StatusFrozen = 0x10,
            SpeedModNoCause = 0x20,
            SpeedImpossible = 0x40,
            Teleport = 0x80,
            Flight = 0x100,
            KinematicNoCause = 0x200,
            TimeScale = 0x400,
            ClockMismatch = 0x800,
            GroundedNoGround = 0x2000
        }

        private static void CountFlag(ushort tick, IntegrityFlag flag, ref int counter)
        {
            if ((tick & (ushort)flag) != 0) counter++;
        }

        public event Action<RaceInfo> RaceUpdated
        {
            add { RaceService.RaceUpdated += value; }
            remove { RaceService.RaceUpdated -= value; }
        }

        public event Action<ChatEntry> ChatEntryReceived
        {
            add { RaceLiveConnection.ChatEntryReceived += value; }
            remove { RaceLiveConnection.ChatEntryReceived -= value; }
        }

        public void FetchLobbies(Action<List<RaceLobbyEntry>, int> onDone, Action<string> onError)
        {
            using (RankedRelay.PushRoute(true))
            {
                RaceService.Instance.FetchLobbies(onDone, onError);
            }
        }

        // PCSR 自己发起的房间动作: 让补丁层能识别来源, 并强制路由到 VPS
        private static void RunInternal(Action action)
        {
            PcsrInternalAction.Begin();
            using (RankedRelay.PushRoute(true))
            {
                try { action(); }
                finally { PcsrInternalAction.End(); }
            }
        }

        // 建房专用: 顺带屏蔽 bannedIds 上报
        private static void RunInternalCreate(Action action)
        {
            PcsrInternalAction.Begin();
            RankedBanUploadShield.Begin();
            using (RankedRelay.PushRoute(true))
            {
                try { action(); }
                finally
                {
                    RankedBanUploadShield.End();
                    PcsrInternalAction.End();
                }
            }
        }

        public void CreateRace(int seed, int levelIndex, int ascent, int route, bool isPublic,
            Action<RaceInfo> onSuccess, Action<string> onError)
        {
            PcsrLateStateGate.Clear();
            RaceRules rules = new RaceRules();
            rules.ReviveDead = false;
            RunInternalCreate(delegate
            {
                // ghostsVisible 设为 true:
                // RANKED 服务端在该开关为 false 时直接丢弃下行流里的 Position/Pose/Anim,
                // 观战端拿不到位置就永远只能自由视角 (实测: 观战看不见人 + F 无法附着)
                // 参赛者侧的防透视由 SpectatorVisibilityPatch 的本地压制负责, 与房级开关互不影响
                RaceService.Instance.CreateRace(
                    seed, levelIndex, ascent, route, 2,
                    false, true, true, true,
                    RoomMagicCodec.GetMagicAutoEndMs(ResolveCoordinatorFormat(), ascent,
                        ResolveCoordinatorRated(), ResolveCoordinatorPlaystyle()),
                    rules, false, isPublic, onSuccess, onError);
            });
        }

        public void UpdateRaceConfig(int seed, int levelIndex, int ascent, int route, bool isPublic, Action<string> onError)
        {
            RaceRules rules = new RaceRules { ReviveDead = false };
            RunInternal(delegate
            {
                // 与 CreateRace 保持一致, 换图/改配置时同样不能把 ghostsVisible 关掉
                RaceService.Instance.UpdateRaceConfig(
                    seed, levelIndex, ascent, route, 2,
                    false, true, true, true,
                    RoomMagicCodec.GetMagicAutoEndMs(ResolveCoordinatorFormat(), ascent,
                        ResolveCoordinatorRated(), ResolveCoordinatorPlaystyle()),
                    rules, false, isPublic, onError);
            });
        }

        private bool ResolveCoordinatorRated()
        {
            Func<bool> f = CoordinatorRated;
            if (f != null)
            {
                try { return f(); } catch { }
            }
            return true;
        }

        private PcsrRuleFormat ResolveCoordinatorFormat()
        {
            Func<PcsrRuleFormat> f = CoordinatorFormat;
            if (f != null)
            {
                try { return f(); } catch { }
            }
            return PcsrRuleFormat.StandardAllPeak;
        }

        private PcsrPlaystyle ResolveCoordinatorPlaystyle()
        {
            Func<PcsrPlaystyle> f = CoordinatorPlaystyle;
            if (f != null)
            {
                try { return Playstyles.Clamp(f()); } catch { }
            }
            return PcsrPlaystyle.Standard;
        }

        // 当前会话赛制由协调器注入 (Gateway 编码房间魔数时取用)
        public Func<PcsrRuleFormat> CoordinatorFormat { get; set; }

        // 当前会话计分属性 (与赛制一起编入魔数, 让匹配池按 rated 隔离)
        public Func<bool> CoordinatorRated { get; set; }

        // 当前会话玩法维度 (与赛制/计分一起编入魔数)
        public Func<PcsrPlaystyle> CoordinatorPlaystyle { get; set; }

        public void JoinRace(string code, Action<RaceInfo> onSuccess, Action<string> onError)
        {
            PcsrLateStateGate.Clear();
            RunInternal(delegate { RaceService.Instance.JoinRace(code, onSuccess, onError); });
        }

        public void LeaveRace()
        {
            // 主动离房后短暂屏蔽迟到快照 (SetPublic 的 /config 响应等), 防止房间被 ApplyState 写回
            try { PcsrLateStateGate.SuppressAfterLeave(); } catch { }
            // 先断 PCSR 自己的实时连接
            try
            {
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn != null) conn.Disconnect("PCSR 离开房间");
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 断开实时连接失败 (可忽略): " + ex.Message);
            }

            RunInternal(delegate
            {
                try { RaceService.Instance.LeaveRace(); }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] LeaveRace 异常: " + ex.Message);
                }
            });
        }

        public void StartRace(Action<string> onError)
        {
            RunInternal(delegate { RaceService.Instance.StartRace(onError); });
        }

        public void SetPublic(bool isPublic, Action<string> onError)
        {
            RunInternal(delegate { RaceService.Instance.SetPublic(isPublic, onError); });
        }

        // 只有 PCSR 内部的反幽灵清理会走到这里 (玩家点按钮的路径已被补丁拒绝)
        public void RemoveParticipant(string steamId, string name, Action<string> onError)
        {
            RunInternal(delegate { RaceService.Instance.RemoveParticipant(steamId, name, false, onError); });
        }

        public void Forfeit()
        {
            RunInternal(delegate { RaceService.Instance.Forfeit(); });
        }

        // 返回 true 仅当包真的交给实时连接; socket 未就绪/发送异常一律 false
        //
        // 失败静默是握手卡死的最大排查障碍: 调用方只看到计数不增长,
        // 日志里却什么都没有。这里补一条限流 warning, 把两种失败原因分开
        private float _nextSendFailLogAt;
        private const float SendFailLogIntervalSeconds = 10f;

        public bool SendChat(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            try
            {
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn == null)
                {
                    LogSendFail("实时连接实例不存在");
                    return false;
                }
                if (!conn.IsConnected)
                {
                    LogSendFail("实时 socket 未连接 (IsConnected=false)");
                    return false;
                }
                conn.SendChat(text);
                return true;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 发送实时聊天失败: " + ex.Message);
                return false;
            }
        }

        // 发送失败限流: 握手每秒重发一次, 不加限制会刷屏
        private void LogSendFail(string reason)
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextSendFailLogAt) return;
            _nextSendFailLogAt = now + SendFailLogIntervalSeconds;
            PcsrLog.LogWarning("[PeakCSR] 实时包发送失败: " + reason
                + "。握手/心跳将无法送达对手, 请检查系统代理或 TUN 是否接管了 WebSocket。");
        }

        // 找不到聊天框时最多缓存这么多条, 避免长时间离线练习把内存撑大
        private const int MaxPendingChat = 32;
        private readonly List<string> _pendingChat = new List<string>();

        // 左下角聊天框注入高亮系统提示 (经反射调用 LiveChatOverlay.OnEntry)
        public void PushSystemChat(string richTextBody)
        {
            if (string.IsNullOrEmpty(richTextBody)) return;
            try
            {
                LiveChatOverlay overlay = UnityEngine.Object.FindAnyObjectByType<LiveChatOverlay>();
                if (overlay == null)
                {
                    // 练习局是离线单人 Level_* 场景, 聊天框根本不存在
                    // 先留痕并缓存, 等回到主菜单聊天框就绪时补推
                    PcsrLog.LogInfo("[PeakCSR] 聊天框尚未就绪, 系统消息已缓存待补推: " + richTextBody);
                    EnqueuePendingChat(richTextBody);
                    _nextFlushTryAt = Time.realtimeSinceStartup + FlushRetrySeconds;
                    return;
                }
                if (TryPushToOverlay(overlay, richTextBody))
                {
                    FlushPendingChat(overlay);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 推送聊天框系统消息失败: " + ex.Message);
            }
        }

        // 补推节流
        private const float FlushRetrySeconds = 2f;
        private float _nextFlushTryAt;
        private LiveChatOverlay _cachedOverlay;

        // 由外部低频驱动: 聊天框一旦可用就把积压的消息补上
        public void TickPendingSystemChat()
        {
            if (_pendingChat.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            if (now < _nextFlushTryAt) return;
            _nextFlushTryAt = now + FlushRetrySeconds;
            try
            {
                if (_cachedOverlay == null) _cachedOverlay = UnityEngine.Object.FindAnyObjectByType<LiveChatOverlay>();
                if (_cachedOverlay == null) return;
                FlushPendingChat(_cachedOverlay);
            }
            catch
            {
                _cachedOverlay = null;
            }
        }

        private void EnqueuePendingChat(string body)
        {
            if (_pendingChat.Count >= MaxPendingChat) _pendingChat.RemoveAt(0);
            _pendingChat.Add(body);
        }

        private void FlushPendingChat(LiveChatOverlay overlay)
        {
            if (_pendingChat.Count == 0) return;
            string[] pending = _pendingChat.ToArray();
            _pendingChat.Clear();
            for (int i = 0; i < pending.Length; i++)
            {
                if (!TryPushToOverlay(overlay, pending[i])) return;
            }
        }

        private bool TryPushToOverlay(LiveChatOverlay overlay, string body)
        {
            if (overlay == null || string.IsNullOrEmpty(body)) return false;
            if (_onChatEntryMethod == null)
            {
                _onChatEntryMethod = typeof(LiveChatOverlay).GetMethod("OnEntry",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            }
            if (_onChatEntryMethod == null) return false;
            ChatEntry sysEntry = new ChatEntry
            {
                Kind = ChatEntryKind.System,
                Body = body,
                ReceivedAt = Time.realtimeSinceStartup,
                Seen = false
            };
            _onChatEntryMethod.Invoke(overlay, new object[] { sysEntry });
            return true;
        }

        public string GetBiomeLabel(int levelIndex)
        {
            try { return MapCatalog.GetBiomeLabel(levelIndex) ?? ""; } catch { return ""; }
        }

        // ===== 地图几何 (委托 MapRouteGeometry) =====
        public ProgressPointInfo[] GetProgressPoints() { return _geometry.GetProgressPoints(); }
        public bool TryGetCampfireZ(int boundaryPointIndex, out float z) { return _geometry.TryGetCampfireZ(boundaryPointIndex, out z); }
        public bool TryGetCampfirePoint(int boundaryPointIndex, out SegmentPoint point) { return _geometry.TryGetCampfirePoint(boundaryPointIndex, out point); }
        public void InvalidateAnchorCache() { _geometry.InvalidateAnchorCache(); }
        public bool TryGetRouteAnchors(int route, out ProgressAnchor[] anchors) { return _geometry.TryGetRouteAnchors(route, out anchors); }
        public void InvalidateNadirBounds() { _geometry.InvalidateNadirBounds(); }
        public bool TryGetNadirBounds(out float spawnY, out float exitY) { return _geometry.TryGetNadirBounds(out spawnY, out exitY); }
        public bool TryGetRouteExitCampfireZ(int route, out float z) { return _geometry.TryGetRouteExitCampfireZ(route, out z); }
        public bool TryResolveRouteSpanFor(int route, out int startIndex, out int endIndex) { return _geometry.TryResolveRouteSpanFor(route, out startIndex, out endIndex); }
        public bool TryGetBiomePointSpan(int biomeOrdinal, out int startIndex, out int count) { return _geometry.TryGetBiomePointSpan(biomeOrdinal, out startIndex, out count); }

        public string GetSegmentBiomeName(int levelIndex, int segmentIndex)
        {
            try { return MapCatalog.SegmentBiomeName(levelIndex, segmentIndex) ?? ""; } catch { return ""; }
        }


        // 随机挑选一个非重复的真实地图槽位, 全部失败则回退当前槽位
        public int PickRandomAuthenticLevel(int excludeIndex)
        {
            int slots;
            try { slots = MapCatalog.SlotCount; } catch { slots = 0; }
            if (slots <= 0) slots = 14;

            System.Random rng = new System.Random(Guid.NewGuid().GetHashCode());
            for (int attempt = 0; attempt < 30; attempt++)
            {
                int candidate = rng.Next(0, slots);
                if (candidate == excludeIndex) continue;
                try
                {
                    if (MapCatalog.IsSlotAuthentic(candidate)) return candidate;
                }
                catch
                {
                    // 校验抛异常时这一格的真实性无法确认, 直接跳过继续采样
                }
            }
            try { return MapCatalog.CurrentLevelIndex; } catch { return excludeIndex < 0 ? 0 : excludeIndex; }
        }

        // 单群系冲刺的本局路线取值上限 (MiniRunBiomeCount + 1, 至少 2)
        public int SprintBiomeCount()
        {
            try { return Math.Max(2, RunConfigService.MiniRunBiomeCount + 1); }
            catch { return 5; }
        }

        public List<long> GetLiveSplits(string steamId)
        {
            List<long> result = new List<long>();
            try
            {
                System.Collections.Generic.IReadOnlyList<long> track = LiveSplitTrack.For(steamId);
                if (track != null)
                {
                    for (int i = 0; i < track.Count; i++) result.Add(track[i]);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取 RANKED 原始分段失败: " + ex.Message);
            }
            return result;
        }

        public void ClearLiveSplits()
        {
            try { LiveSplitTrack.Clear(); }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 清空 RANKED 原始分段失败: " + ex.Message);
            }
        }

        public bool IsOpponentHeartbeatFresh(string opponentSteamId)
        {
            return PhotonConnectivityProbe.IsOpponentHeartbeatFresh(opponentSteamId, OpponentHeartbeatStaleSeconds);
        }
    }
}
