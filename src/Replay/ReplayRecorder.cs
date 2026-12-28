using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using RankedPeak.Live;
using RankedPeak.Services;
using RankedPeak.Timer;
using RankedPeak.Tracking;
using UnityEngine;

namespace PeakCSR
{
    // 客户端本机录制器: 在 PCSR 对局 Running 期间以 10Hz 采样本机 LiveState (骨骼 5Hz 差分)
    // 时间轴统一使用本机 RaceTimer 开赛累计毫秒 (未起跑阶段对齐到 0), 保证分段/燃料/世界事件同一时钟
    // checkpoint 裸 body 序列化放后台线程写盘; 封口压缩与写盘也放后台线程, 不卡主线程
    public sealed class ReplayRecorderDriver : MonoBehaviour
    {
        private const float SampleIntervalSeconds = 0.1f;
        private const float PoseSampleIntervalSeconds = 0.2f;
        private const float CheckpointIntervalSeconds = 30f;

        private bool _recording;
        private string _roomCode = "";
        private int _seed;
        private int _autoEndMs;
        private long _matchStartAtUnixMs;
        private float _startedAtRealtime;

        private LiveState _lastSentState;
        private bool _hasPoseSampled;
        private float _lastPoseAt;
        private float _nextSampleAt;
        private float _nextCheckpointAt;
        private float _nextFuelRecordAt;
        private float _finishedObservedAt = -1f;
        private string _ownSteamId = "";

        private readonly List<LiveState> _states = new List<LiveState>();
        private readonly List<byte[]> _records = new List<byte[]>();
        private List<ReplayWorldEvent> _worldEvents = new List<ReplayWorldEvent>();
        private ReplayMeta _meta;
        private static ReplayRecorderDriver _activeInstance;
        private static readonly object CaptureLock = new object();
        private readonly List<ReplayWorldEvent> _pendingCapturedWorld = new List<ReplayWorldEvent>();

        public bool IsRecording { get { return _recording; } }

        private static long ServerNowUnixMs()
        {
            try
            {
                FieldInfo fi = typeof(RaceService).GetField("_serverClockOffsetMs", BindingFlags.Instance | BindingFlags.NonPublic);
                RaceService rs = RaceService.Instance;
                long offset = (fi != null && rs != null) ? (long)fi.GetValue(rs) : 0L;
                return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + offset;
            }
            catch { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
        }

        public static void ReceiveLocalWorldCapture(byte[] downFrame)
        {
            ReplayRecorderDriver inst = _activeInstance;
            if (inst == null || downFrame == null || downFrame.Length < 2) return;
            long ms = inst.CurrentElapsedMs(RaceTimer.Instance);
            lock (CaptureLock)
            {
                if (!inst._recording) return;
                // 单条 0x50 事件上限与播放端限制对齐; 队列过大时丢弃最旧的非燃料帧防止内存膨胀
                if (inst._pendingCapturedWorld.Count > 20000) inst._pendingCapturedWorld.RemoveAt(0);
                inst._pendingCapturedWorld.Add(new ReplayWorldEvent { Ms = (uint)Math.Max(0L, ms), Frame = downFrame });
            }
        }

        private void OnEnable()
        {
            _activeInstance = this;
            // 必须在主线程提前创建主线程回调 Dispatcher, 严禁后台 Task 里首次惰性 new GameObject
            UnityMainThreadDispatcher.EnsureCreatedOnMainThread();
        }

        private void Update()
        {
            // 兜底泵: 即使极端情况下 Dispatcher 被销毁, 也由常驻主线程组件排空回调队列, 绝不丢封口任务
            UnityMainThreadDispatcher.PumpOnMainThread();

            try
            {
                if (ReplayPlaybackService.Busy)
                {
                    if (_recording) StopAndSeal(true, "replay_screen");
                    SpectatorWorldSender.LocalReplayCaptureEnabled = false;
                    return;
                }

                if (_recording) TickRecording();
                else TryStartRecording();
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("replay.rec.tick"))
                    PcsrLog.LogWarning("[PeakCSR] 回放录制器异常: " + DiagOnce.Describe(ex, "replay.rec.tick"));
            }
        }

        private void TryStartRecording()
        {
            if (!ReplayConfigFlags.RecordingEnabled) return;
            RaceService rs = RaceService.Instance;
            RaceInfo race = rs != null ? rs.CurrentRace : null;
            if (rs == null || race == null || rs.IsSpectator || race.IsSpectatorPlaceholder()) return;
            if (PcsrLiveRaceGate.IsWatchingOthers()) return;
            if (race.AutoEndMs <= 0 || !RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs)) return;
            if (race.Status != "running" && race.Status != "countdown") return;

            RaceTimer rt = RaceTimer.Instance;
            if (rt == null) return;
            bool timerRunning = rt.State == TimerState.Running || rt.State == TimerState.Finished;
            if (!timerRunning)
            {
                // 倒计时归零且 race 已 running 但计时器尚在 WaitingForInput 时, 仅当房已开赛 (MsUntilStart<=0) 才提前起录
                if (race.Status != "running" || (rs.MsUntilStart.HasValue && rs.MsUntilStart.Value > 0)) return;
                if (rt.State != TimerState.WaitingForInput && rt.State != TimerState.Armed) return;
            }

            StartNewRecording(race, rt);
        }

        private void StartNewRecording(RaceInfo race, RaceTimer rt)
        {
            // 上一局若因异常仍在录制, 先无损封口 (而不是直接丢数据)
            StopAndSeal(_states.Count >= 2, "new_room_reset");

            _roomCode = (race.InviteCode ?? "").Trim().ToUpperInvariant();
            _seed = race.Seed > 0 ? race.Seed : (rt != null && rt.CurrentSeed > 0 ? rt.CurrentSeed : -1);
            _autoEndMs = race.AutoEndMs;
            RoomMagicCodec.ParseMagicAutoEndMs(_autoEndMs, out PcsrRuleFormat fmt, out int asc, out bool rated, out PcsrPlaystyle ps);

            _meta = new ReplayMeta
            {
                MatchKey = _roomCode + "|" + _seed,
                InviteCode = _roomCode,
                Seed = _seed,
                LevelIndex = race.LevelIndex,
                Ascent = race.Ascent > 0 ? race.Ascent : rt.CurrentAscentLevel,
                Route = race.Route > 0 ? race.Route : rt.CurrentRouteIndex,
                Format = (int)fmt,
                Playstyle = (int)ps,
                Rated = rated,
                IsPcsr = true,
                MatchStartAtUnixMs = race.StartAt.GetValueOrDefault() > 0
                    ? race.StartAt.Value
                    : (ServerNowUnixMs() - CurrentElapsedMs(rt)),
                GameVersion = MapCatalog.GameVersion ?? "",
                MapSetHash = MapCatalog.MapSetHash ?? "",
                PcsrVersion = Plugin.PluginVersion,
                AutoEndMs = _autoEndMs,
                CreatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                CustomRulesJson = race.HasCustomRules && race.CustomRules != null ? race.CustomRules.ToJson().ToString(Formatting.None) : ""
            };

            string myId = PcsrLiveRaceGate.SelfSteamId;
            if (string.IsNullOrEmpty(myId)) myId = SteamIdentity.GetSteamId64() ?? "";
            string myName = PlayerNameSanitizer.Current();
            _meta.Player1SteamId = myId ?? "";
            _meta.Player1Name = myName ?? "";
            _ownSteamId = _meta.Player1SteamId;

            RaceParticipant opp = FindOpponent(race, myId);
            if (opp != null)
            {
                _meta.Player2SteamId = opp.SteamId ?? "";
                _meta.Player2Name = opp.PlayerName ?? "";
            }

            _states.Clear();
            _records.Clear();
            lock (CaptureLock)
            {
                _worldEvents = new List<ReplayWorldEvent>();
                _pendingCapturedWorld.Clear();
            }
            _lastSentState = null;
            _hasPoseSampled = false;
            _finishedObservedAt = -1f;
            _nextFuelRecordAt = 0f;
            _startedAtRealtime = Time.realtimeSinceStartup;

            // 录制器先启动旁路, 世界帧时间戳以开跑 0ms 基准对齐 (起跑前最多约 1~2s 会贴到 0ms, 回放加载首帧不丢场景初始世界)
            SpectatorWorldSender.LocalReplayCaptureEnabled = true;
            SpectatorWorldSender.ResetSenderStateForReplayRecording();

            _matchStartAtUnixMs = _meta.MatchStartAtUnixMs;
            _nextSampleAt = 0f;
            _nextCheckpointAt = Time.realtimeSinceStartup + CheckpointIntervalSeconds;
            _recording = true;

            PcsrLog.LogInfo("[PeakCSR] 开始录制本局回放轨迹: " + _meta.MatchKey);
        }

        private static RaceParticipant FindOpponent(RaceInfo race, string myId)
        {
            if (race.Participants == null) return null;
            for (int i = 0; i < race.Participants.Count; i++)
            {
                RaceParticipant p = race.Participants[i];
                if (p == null || p.IsSpectator || p.Removed || string.IsNullOrEmpty(p.SteamId)) continue;
                if (!string.Equals(p.SteamId, myId, StringComparison.Ordinal)) return p;
            }
            return null;
        }

        private void TickRecording()
        {
            RaceService rs = RaceService.Instance;
            RaceInfo race = rs != null ? rs.CurrentRace : null;
            RaceTimer rt = RaceTimer.Instance;

            bool stillInMatch = race != null
                && string.Equals(race.InviteCode ?? "", _roomCode, StringComparison.OrdinalIgnoreCase)
                && rs != null && !rs.IsSpectator
                && (race.Status == "running" || race.Status == "countdown");

            // 本方死亡/登顶后本地计时器均变 Finished: 完赛登顶多录 2s 收尾; DNF (State=="dnf" 或 EndReason 非 summit) 也封口,
            // 但不再用计时器 Finished 时长当登顶时长, 轨道总长由最后一帧时间决定
            bool runEnded = rt != null && rt.State == TimerState.Finished && _states.Count > 0;
            bool raceSettledForUs = race != null && (race.Status == "finished" || race.Status == "lobby");

            if (!stillInMatch)
            {
                StopAndSeal(true, "left_room");
                return;
            }
            if (runEnded || raceSettledForUs)
            {
                if (_finishedObservedAt < 0f) _finishedObservedAt = Time.realtimeSinceStartup;
                if (Time.realtimeSinceStartup - _finishedObservedAt > 2f)
                {
                    StopAndSeal(true, runEnded ? "local_run_finished" : "race_settled");
                    return;
                }
            }

            if (Time.unscaledTime >= _nextSampleAt)
            {
                _nextSampleAt = Time.unscaledTime + SampleIntervalSeconds;
                SampleLiveFrame(rt, race);
            }
            if (Time.unscaledTime >= _nextFuelRecordAt)
            {
                _nextFuelRecordAt = Time.unscaledTime + 0.5f;
                RecordLocalFuelSnapshot();
            }
            DrainCapturedWorldEvents();

            if (Time.realtimeSinceStartup >= _nextCheckpointAt)
            {
                _nextCheckpointAt = Time.realtimeSinceStartup + CheckpointIntervalSeconds;
                WriteCheckpointAsync();
            }
        }

        internal const byte ReplayFuelMagic = 0x51;

        private static readonly int[] CachedPct = new int[5];
        private static readonly int[] CachedCook = new int[5];
        private static readonly ushort[] CachedIds = new ushort[5];

        // 回放端按时间查询最近一次燃料快照: 用二分或尾向游标避免每帧 O(N) 线性扫 (25 分钟约 3000 条燃料事件)
        public static bool TryGetFuelAt(ReplayTrack track, long playbackMs, out int selectedSlot,
            out int[] pctArr, out int[] cookArr, out ushort[] idArr)
        {
            selectedSlot = -1;
            pctArr = null; cookArr = null; idArr = null;
            if (track == null || track.WorldEvents == null || track.WorldEvents.Count == 0) return false;
            uint target = (uint)Math.Max(0L, playbackMs);
            var evs = track.WorldEvents;
            int lo = 0, hi = evs.Count - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (evs[mid].Ms <= target) { found = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            for (int i = found; i >= 0 && found - i < 64; i--)
            {
                byte[] f = evs[i].Frame;
                if (f == null || f.Length < 22 || f[0] != ReplayFuelMagic) continue;
                selectedSlot = (sbyte)f[1];
                for (int k = 0; k < 5; k++)
                {
                    int pos = 2 + k * 4;
                    CachedIds[k] = (ushort)(f[pos] | (f[pos + 1] << 8));
                    CachedPct[k] = (sbyte)f[pos + 2];
                    CachedCook[k] = f[pos + 3];
                }
                pctArr = CachedPct; cookArr = CachedCook; idArr = CachedIds;
                return true;
            }
            return false;
        }

        private void RecordLocalFuelSnapshot()
        {
            try
            {
                Character local = Character.localCharacter;
                if (local == null || local.data == null) return;
                int sel = -1;
                try
                {
                    var s = local.refs.items.currentSelectedSlot;
                    if (s.IsSome) sel = s.Value;
                }
                catch { }

                using (MemoryStream ms = new MemoryStream(24))
                using (BinaryWriter w = new BinaryWriter(ms))
                {
                    w.Write(ReplayFuelMagic);
                    w.Write((byte)Mathf.Clamp(sel, -1, 255));
                    for (int i = 0; i < 3; i++)
                    {
                        ItemSlot slot = local.player != null && local.player.itemSlots != null && i < local.player.itemSlots.Length ? local.player.itemSlots[i] : null;
                        ushort id; int pct, cook;
                        ReadSlotFuelForReplay(slot, out id, out pct, out cook);
                        w.Write(id); w.Write((sbyte)Mathf.Clamp(pct, -1, 100)); w.Write((byte)Mathf.Clamp(cook, 0, 12));
                    }
                    Item cur = local.data.currentItem;
                    ushort curId = cur != null ? cur.itemID : (ushort)0xFFFF;
                    int curPct = -1, curCook = 0;
                    if (cur != null) ReadInstFuel(cur.data, out curPct, out curCook);
                    w.Write(curId); w.Write((sbyte)Mathf.Clamp(curPct, -1, 100)); w.Write((byte)Mathf.Clamp(curCook, 0, 12));

                    ItemSlot bp = local.player != null ? local.player.backpackSlot : null;
                    ushort bpId; int bpPct, bpCook;
                    ReadSlotFuelForReplay(bp, out bpId, out bpPct, out bpCook);
                    w.Write(bpId); w.Write((sbyte)Mathf.Clamp(bpPct, -1, 100)); w.Write((byte)Mathf.Clamp(bpCook, 0, 12));
                    w.Flush();

                    byte[] frame = ms.ToArray();
                    uint msElapsed = (uint)CurrentElapsedMs(RaceTimer.Instance);
                    lock (CaptureLock)
                    {
                        _pendingCapturedWorld.Add(new ReplayWorldEvent { Ms = msElapsed, Frame = frame });
                    }
                }
            }
            catch { }
        }

        private void DrainCapturedWorldEvents()
        {
            List<ReplayWorldEvent> drained = null;
            lock (CaptureLock)
            {
                if (_pendingCapturedWorld.Count > 0)
                {
                    drained = new List<ReplayWorldEvent>(_pendingCapturedWorld);
                    _pendingCapturedWorld.Clear();
                }
            }
            if (drained == null) return;
            // 两路都按时间递增: 线性归并维持 WorldEvents 有序, 供 TryGetFuelAt 二分与回放时间轴直接使用
            int n = _worldEvents.Count, m = drained.Count;
            List<ReplayWorldEvent> merged = new List<ReplayWorldEvent>(n + m);
            int ia = 0, ib = 0;
            while (ia < n && ib < m)
            {
                if (_worldEvents[ia].Ms <= drained[ib].Ms) merged.Add(_worldEvents[ia++]);
                else merged.Add(drained[ib++]);
            }
            while (ia < n) merged.Add(_worldEvents[ia++]);
            while (ib < m) merged.Add(drained[ib++]);
            _worldEvents = merged;
        }

        private static void ReadSlotFuelForReplay(ItemSlot slot, out ushort id, out int pct, out int cook)
        {
            id = 0xFFFF; pct = -1; cook = 0;
            if (slot == null || slot.prefab == null) return;
            id = slot.prefab.itemID;
            ReadInstFuel(slot.data != null ? slot.data : slot.prefab.data, out pct, out cook);
        }

        private static void ReadInstFuel(ItemInstanceData data, out int pct, out int cook)
        {
            pct = -1; cook = 0;
            if (data == null || data.data == null) return;
            DataEntryValue raw;
            if (data.data.TryGetValue(DataEntryKey.UseRemainingPercentage, out raw) && raw is FloatItemData f)
                pct = Mathf.Clamp(Mathf.RoundToInt(f.Value * 100f), 0, 100);
            IntItemData cv;
            if (data.TryGetDataEntry<IntItemData>(DataEntryKey.CookedAmount, out cv) && cv != null)
                cook = Mathf.Clamp(cv.Value, 0, 12);
        }

        // 统一回放时钟: 计时器 Running/Finished 用计时器累计毫秒; 起跑前统一钳到 0 (避免墙钟起点与 Splits 不一致)
        private long CurrentElapsedMs(RaceTimer rt)
        {
            if (rt != null && (rt.State == TimerState.Running || rt.State == TimerState.Finished))
                return Math.Max(0L, rt.CurrentElapsedMs);
            return 0L;
        }

        private void SampleLiveFrame(RaceTimer rt, RaceInfo race)
        {
            uint elapsed = (uint)CurrentElapsedMs(rt);
            bool withPose = !_hasPoseSampled || (Time.unscaledTime - _lastPoseAt) >= PoseSampleIntervalSeconds;
            LiveState s = LiveFrame.SampleLocal(elapsed, ReadProgress(), true, ReadParticipantState(race), ReadParticipantRank(race));

            if (!withPose && _lastSentState != null && s.Pose != null && _lastSentState.Pose != null)
            {
                Buffer.BlockCopy(_lastSentState.Pose, 0, s.Pose, 0, 74);
            }
            else if (withPose)
            {
                _lastPoseAt = Time.unscaledTime;
            }
            _hasPoseSampled = true;

            int mask = LiveFrame.DiffMask(_lastSentState, s);
            // 首帧或无变化但跨秒时也落一条纯 Time 帧, 保证解码后的时间戳严格随时间递增
            if (mask == 0 && (_states.Count == 0 || elapsed - _states[_states.Count - 1].TimeMs >= 1000u)) mask |= 1;
            if (mask == 0) return;

            int recLen = LiveFrame.Write(_encodeScratch, 1, mask, s);

            uint prevMs = _states.Count == 0 ? 0u : _states[_states.Count - 1].TimeMs;
            uint dt = _states.Count == 0 ? elapsed : (s.TimeMs >= prevMs ? s.TimeMs - prevMs : 0u);
            // 手写 varuint dt (1~3 字节), 全程 0 次 MemoryStream/前缀数组分配
            int p = 0;
            while (dt >= 0x80 && p < 4)
            {
                _varintScratch[p++] = (byte)(dt | 0x80);
                dt >>= 7;
            }
            _varintScratch[p++] = (byte)dt;

            int bodyLen = recLen - 1;
            byte[] outRec = new byte[p + bodyLen];
            Buffer.BlockCopy(_varintScratch, 0, outRec, 0, p);
            Buffer.BlockCopy(_encodeScratch, 1, outRec, p, bodyLen);

            LiveState snap = s.Copy();
            snap.PoseUpdated = s.Pose != null && !GhostPose.IsEmpty(s.Pose);
            _states.Add(snap);
            _records.Add(outRec);
            _lastSentState = s;
        }
        private readonly byte[] _encodeScratch = new byte[164];
        private readonly byte[] _varintScratch = new byte[5];

        private static float ReadProgress()
        {
            float p = RaceProgress.Current();
            return p >= 0f ? p : 0f;
        }

        private static string ReadParticipantState(RaceInfo race)
        {
            RaceParticipant me = FindSelf(race);
            if (me != null && !string.IsNullOrEmpty(me.State)) return me.State;
            RaceTimer rt = RaceTimer.Instance;
            if (rt != null && rt.State == TimerState.Finished) return "finished";
            return "running";
        }

        private static int ReadParticipantRank(RaceInfo race)
        {
            RaceParticipant me = FindSelf(race);
            return me != null && me.Rank.HasValue ? me.Rank.Value : 1;
        }

        private static RaceParticipant FindSelf(RaceInfo race)
        {
            if (race == null || race.Participants == null) return null;
            string myId = PcsrLiveRaceGate.SelfSteamId;
            for (int i = 0; i < race.Participants.Count; i++)
            {
                RaceParticipant p = race.Participants[i];
                if (p != null && !p.IsSpectator && string.Equals(p.SteamId, myId, StringComparison.Ordinal)) return p;
            }
            return null;
        }

        private void WriteCheckpointAsync()
        {
            if (_meta == null || _states.Count < 2) return;
            // 主线程构造不可变快照包, 序列化与文件 IO 交给后台线程
            ReplayPackage snapshot;
            try
            {
                DrainCapturedWorldEvents();
                snapshot = BuildPackage("recording");
            }
            catch { return; }

            string dir = CheckpointDir();
            string safeKey = SafeFileName(_meta.MatchKey);
            Task.Run(() =>
            {
                try
                {
                    byte[] body = snapshot.SerializeBody();
                    Directory.CreateDirectory(dir);
                    string tmp = Path.Combine(dir, safeKey + ".ckpt.tmp");
                    File.WriteAllBytes(tmp, body);
                    string dst = Path.Combine(dir, safeKey + ".ckpt");
                    if (File.Exists(dst)) File.Replace(tmp, dst, null);
                    else File.Move(tmp, dst);
                }
                catch (Exception ex)
                {
                    if (DiagOnce.First("replay.rec.ckpt"))
                        PcsrLog.LogWarning("[PeakCSR] 回放 checkpoint 后台写盘失败: " + ex.Message);
                }
            });
        }

        internal static string CheckpointDir()
        {
            string root = PcsrDataPaths.PlayerDataDir(PcsrLiveRaceGate.SelfSteamId) ?? PcsrDataPaths.DataDir;
            return Path.Combine(root, "replays", "checkpoints");
        }

        internal static string SafeFileName(string raw)
        {
            StringBuilder sb = new StringBuilder();
            string s = raw ?? "unknown";
            for (int i = 0; i < s.Length && i < 80; i++)
            {
                char c = s[i];
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            return sb.ToString();
        }

        private ReplayPackage BuildPackage(string endReason)
        {
            DrainCapturedWorldEvents();
            ReplayMeta metaSnap = _meta.Clone();
            string myId = metaSnap.Player1SteamId;
            string myName = metaSnap.Player1Name;
            string look = null;
            try { look = GhostAppearance.CaptureLocal()?.Encode(); } catch { }
            bool summited = false;

            List<ReplaySplit> splits = new List<ReplaySplit>();
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                MatchSession session = mc != null ? mc.CurrentSession : null;
                string sid = myId;
                if (session != null && session.Splits != null && !string.IsNullOrEmpty(sid))
                {
                    List<SplitEntry> entries = session.Splits.Export(sid);
                    for (int i = 0; i < entries.Count; i++)
                    {
                        if (entries[i].ElapsedMs > 0)
                            splits.Add(new ReplaySplit { Key = entries[i].Key, CumMs = entries[i].ElapsedMs });
                    }
                    if (session.NadirEntryMs > 0)
                    {
                        bool hasNadir = false;
                        for (int i = 0; i < splits.Count; i++) if (string.Equals(splits[i].Key, "NADIR", StringComparison.OrdinalIgnoreCase)) hasNadir = true;
                        if (!hasNadir) splits.Add(new ReplaySplit { Key = "NADIR", CumMs = session.NadirEntryMs });
                    }
                    if (session.SelfPeakMs > 0) summited = true;
                }
                if (splits.Count == 0)
                {
                    RaceTimer rt = RaceTimer.Instance;
                    if (rt != null && rt.Splits != null)
                    {
                        for (int i = 0; i < rt.Splits.Count; i++)
                        {
                            string key = SplitCapturePatch.ResolveCaptureKey(rt.Splits[i].SegmentName);
                            splits.Add(new ReplaySplit { Key = string.IsNullOrEmpty(key) ? rt.Splits[i].SegmentName : key, CumMs = rt.Splits[i].ElapsedMs });
                        }
                    }
                }
            }
            catch { }

            List<LiveState> statesSnap = new List<LiveState>(_states);
            List<byte[]> recordsSnap = new List<byte[]>(_records);
            List<ReplayWorldEvent> worldSnap = new List<ReplayWorldEvent>(_worldEvents);

            // 封顶 DurationMs 到最后一帧时间, 防止 DNF 死亡时长或误结算值虚增轨道总长
            long lastFrameMs = statesSnap.Count > 0 ? statesSnap[statesSnap.Count - 1].TimeMs : 0;
            if (metaSnap.DurationMs <= 0 || metaSnap.DurationMs > lastFrameMs + 3000)
                metaSnap.DurationMs = lastFrameMs;

            // 真完赛判定: 会话 SelfPeakMs > 0, 或最后一帧服务端状态已是 finished(4); DNF/早退一律不标 summit
            if (!summited && statesSnap.Count > 0 && statesSnap[statesSnap.Count - 1].State == 4) summited = true;
            if (!summited && RaceService.Instance != null && RaceService.Instance.CurrentRace != null)
            {
                RaceParticipant me = FindSelf(RaceService.Instance.CurrentRace);
                if (me != null && string.Equals(me.State, "finished", StringComparison.OrdinalIgnoreCase)) summited = true;
            }
            if (summited && metaSnap.DurationMs > lastFrameMs + 3000) metaSnap.DurationMs = lastFrameMs;
            long effectiveEndMs = metaSnap.DurationMs > 0 ? metaSnap.DurationMs : lastFrameMs;

            ReplayTrack track = new ReplayTrack
            {
                SteamId = myId,
                PlayerName = myName,
                LookData = look ?? "",
                EndReason = summited ? "summit" : (string.IsNullOrEmpty(endReason) ? "dnf" : endReason),
                TotalMs = effectiveEndMs,
                MatchStartAtUnixMs = metaSnap.MatchStartAtUnixMs,
                Splits = splits,
                WorldEvents = worldSnap
            };
            track.SetRecordedFrames(statesSnap, recordsSnap);

            ReplayPackage pkg = new ReplayPackage { Meta = metaSnap };
            pkg.Tracks.Add(track);
            return pkg;
        }

        private void StopAndSeal(bool save, string reason)
        {
            if (!_recording) return;
            _recording = false;
            SpectatorWorldSender.LocalReplayCaptureEnabled = false;

            ReplayPackage pkg = null;
            string ckptDir = CheckpointDir();
            string matchKeyForCkpt = _meta != null ? _meta.MatchKey : "";

            try
            {
                DrainCapturedWorldEvents();
                if (save && _states.Count >= 2 && _meta != null)
                {
                    pkg = BuildPackage(reason);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 回放封口构建失败: " + ex.Message);
            }
            finally
            {
                _states.Clear();
                _records.Clear();
                _worldEvents.Clear();
                lock (CaptureLock) { _pendingCapturedWorld.Clear(); }
                _finishedObservedAt = -1f;
            }

            if (pkg == null) return;

            // 后台线程做 GZip 压缩、本地库合并落盘与上传队列落盘, 避免 25 分钟轨迹在主线程压缩造成数秒卡死
            long trackEndMs = pkg.Meta != null ? pkg.Meta.DurationMs : 0;
            string sid = pkg.Meta != null ? pkg.Meta.Player1SteamId : "";
            string mk = pkg.Meta != null ? pkg.Meta.MatchKey : "";
            Task.Run(() =>
            {
                try
                {
                    byte[] fileBytes = pkg.SerializeToFileBytes();
                    // 本地库落盘涉及共享静态索引, 通过主线程排队执行避免并发改 Entries
                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        try { ReplayLocalLibrary.SaveOwnTrackToLibrary(pkg); }
                        catch (Exception ex) { PcsrLog.LogWarning("[PeakCSR] 保存本机回放到本地库失败: " + ex.Message); }
                        ReplayUploadQueue.EnqueueWithMeta(mk, sid, fileBytes, trackEndMs);
                        string ckpt = Path.Combine(ckptDir, SafeFileName(matchKeyForCkpt) + ".ckpt");
                        try { if (File.Exists(ckpt)) File.Delete(ckpt); } catch { }
                        PcsrLog.LogInfo("[PeakCSR] 本局回放已封装 (" + (fileBytes.Length / 1024) + " KB)，已保存并入上传队列。");
                    });
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 回放封口压缩失败: " + ex.Message);
                }
            });
        }

        private void OnApplicationQuit()
        {
            // 退出游戏时后台线程可能来不及跑完, 这里同步走一次轻量封口 (无后台任务可依赖)
            if (!_recording || _states.Count < 2 || _meta == null) { _recording = false; return; }
            _recording = false;
            SpectatorWorldSender.LocalReplayCaptureEnabled = false;
            try
            {
                DrainCapturedWorldEvents();
                WriteEmergencyQuitBody();
            }
            catch { }
        }

        private void WriteEmergencyQuitBody()
        {
            // 退出时只写未压缩 body 到 checkpoint, 下次启动由 RecoverStaleCheckpoints 恢复, 零 GZip 耗时
            ReplayPackage pkg = BuildPackage("quit");
            byte[] body = pkg.SerializeBody();
            string dir = CheckpointDir();
            Directory.CreateDirectory(dir);
            string dst = Path.Combine(dir, SafeFileName(_meta.MatchKey) + ".ckpt");
            File.WriteAllBytes(dst, body);
        }

        private void OnDestroy()
        {
            SpectatorWorldSender.LocalReplayCaptureEnabled = false;
            StopAndSeal(true, "destroy");
        }

    }

    // 极轻量的主线程回调队列: 供后台压缩完成后回主线程安全改本地库索引/上传队列
    public sealed class UnityMainThreadDispatcher : MonoBehaviour
    {
        private static readonly Queue<Action> Queue = new Queue<Action>();
        private static UnityMainThreadDispatcher _instance;

        // 只能在主线程调用 (Plugin.Awake / ReplayRecorderDriver.OnEnable): 预先创建常驻 Dispatcher
        public static void EnsureCreatedOnMainThread()
        {
            if (_instance != null) return;
            try
            {
                GameObject go = new GameObject("PeakCSR_UnityMainThreadDispatcher");
                UnityEngine.Object.DontDestroyOnLoad(go);
                _instance = go.AddComponent<UnityMainThreadDispatcher>();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 创建主线程回调 Dispatcher 失败: " + ex.Message);
            }
        }

        // 线程安全入队: 绝不在这里 new GameObject / AddComponent (后台线程调用会抛 UnityException)
        public static void Enqueue(Action a)
        {
            if (a == null) return;
            lock (Queue) { Queue.Enqueue(a); }
        }

        // 双保险主线程排空入口 (由常驻 ReplayRecorderDriver.Update 与自身 Update 调用, 幂等安全)
        public static void PumpOnMainThread()
        {
            while (true)
            {
                Action a = null;
                lock (Queue) { if (Queue.Count > 0) a = Queue.Dequeue(); }
                if (a == null) break;
                try { a(); }
                catch (Exception ex) { PcsrLog.LogWarning("[PeakCSR] 主线程回放回调执行失败: " + ex.Message); }
            }
        }

        private void Update()
        {
            PumpOnMainThread();
        }
    }

    internal static class RaceInfoReplayExt
    {
        public static bool IsSpectatorPlaceholder(this RaceInfo race)
        {
            return race == null || string.IsNullOrEmpty(race.InviteCode);
        }
    }
}
