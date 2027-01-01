using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Newtonsoft.Json;
using RankedPeak.Live;
using RankedPeak.Services;
using RankedPeak.Timer;
using RankedPeak.Tracking;
using UnityEngine;

namespace PeakCSR
{
    // 客户端本机录制器: 在 PCSR 对局 Running 期间以 10Hz 采样本机 LiveState (骨骼同为 10Hz 关键帧, 播放端四元数 Slerp)
    // 时间轴统一使用本机 RaceTimer 开赛累计毫秒 (未起跑阶段对齐到 0), 保证分段/燃料/世界事件同一时钟
    // checkpoint 序列化写盘与封口压缩/本地库合并/上传入队均在后台线程, 主线程只做增量指针整理
    public sealed class ReplayRecorderDriver : MonoBehaviour
    {
        private const float SampleIntervalSeconds = 0.1f;
        private const float PoseSampleIntervalSeconds = 0.1f;
        private const float CheckpointIntervalSeconds = 1.5f;

        private bool _recording;
        private string _roomCode = "";
        private string _lastSealedMatchKey = "";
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
        private float _nextHazardSampleAt;
        private float _finishedObservedAt = -1f;
        private string _ownSteamId = "";
        private string _cachedLookData;

        // 录制期只累计帧数与原始字节池, 不再为每帧额外 Copy 整套 LiveState 对象图 (避免 10Hz GC 垃圾累积)
        private int _recordedFrameCount;
        private byte _lastRecordedState = 0xFF;
        private byte[] _rawPool = new byte[64 * 1024];
        private int _poolLength;
        private readonly List<int> _frameOffsets = new List<int>();
        private readonly List<uint> _frameMs = new List<uint>();
        private List<ReplayWorldEvent> _worldEvents = new List<ReplayWorldEvent>();
        private ReplayMeta _meta;
        private static ReplayRecorderDriver _activeInstance;
        private static readonly object CaptureLock = new object();
        private readonly List<ReplayWorldEvent> _pendingCapturedWorld = new List<ReplayWorldEvent>();
        private readonly PooledByteBlocks _worldBlockPool = new PooledByteBlocks();
        private ReplayIncrementalCheckpoint _checkpointWriter;
        private string _activeCheckpointPath;
        private LiveState _sampleState;
        private float[] _animScratch;
        private static AccessTools.FieldRef<MainCamera, Camera> _mainCamRef;
        private static AccessTools.FieldRef<CharacterData, bool> _isInvincibleRef;
        private static AccessTools.FieldRef<CharacterData, bool> _isInvincibleMilkRef;

        public bool IsRecording { get { return _recording; } }

        [ThreadStatic]
        private static bool _inLocalReplaySample = false;
        internal static bool InLocalReplaySample => _inLocalReplaySample;

        private static FieldInfo _serverClockOffsetFi;
        private static long ServerNowUnixMs()
        {
            try
            {
                if (_serverClockOffsetFi == null)
                    _serverClockOffsetFi = typeof(RaceService).GetField("_serverClockOffsetMs", BindingFlags.Instance | BindingFlags.NonPublic);
                RaceService rs = RaceService.Instance;
                long offset = (_serverClockOffsetFi != null && rs != null) ? (long)_serverClockOffsetFi.GetValue(rs) : 0L;
                return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + offset;
            }
            catch { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
        }

        private readonly PooledByteBlocks _captureBlockPool = new PooledByteBlocks();

        public static void ReceiveLocalWorldCapture(byte[] downFrame)
        {
            if (downFrame == null) return;
            ReceiveLocalWorldCaptureSpan(downFrame, 0, downFrame.Length);
        }

        // 本地录制帧直写共享池块: 加 ownerSlot 字节改成下行格式时仅做一次池内写入, 不产生新 byte[]
        internal static void ReceiveLocalWorldCaptureSpan(byte[] src, int offset, int length)
        {
            ReplayRecorderDriver inst = _activeInstance;
            if (inst == null || src == null || length < 2) return;
            long ms = inst.CurrentElapsedMs(RaceTimer.Instance);
            uint msClamped = (uint)Math.Max(0L, ms);
            lock (CaptureLock)
            {
                if (!inst._recording) return;
                // 只有 0x50 世界帧使用下行 [magic][type][ownerSlot] 布局; 0x51 燃料 / 0x52 危险物帧保持原始协议布局
                bool needOwnerSlot = src[offset] == SpectatorWorldProtocol.Magic;
                int totalLen = needOwnerSlot ? length + 1 : length;
                byte[] block;
                int off;
                if (totalLen <= 12288)
                {
                    byte[] tmp = _spanWriteScratch ?? (_spanWriteScratch = new byte[12288]);
                    if (needOwnerSlot)
                    {
                        tmp[0] = src[offset];
                        tmp[1] = src[offset + 1];
                        tmp[2] = 0;
                        Buffer.BlockCopy(src, offset + 2, tmp, 3, length - 2);
                    }
                    else
                    {
                        Buffer.BlockCopy(src, offset, tmp, 0, length);
                    }
                    inst._captureBlockPool.Append(tmp.AsSpan(0, totalLen), out block, out off);
                }
                else
                {
                    byte[] tmp = new byte[totalLen];
                    if (needOwnerSlot)
                    {
                        tmp[0] = src[offset]; tmp[1] = src[offset + 1]; tmp[2] = 0;
                        Buffer.BlockCopy(src, offset + 2, tmp, 3, length - 2);
                    }
                    else
                    {
                        Buffer.BlockCopy(src, offset, tmp, 0, length);
                    }
                    inst._captureBlockPool.Append(tmp, out block, out off);
                }
                if (inst._pendingCapturedWorld.Count > 20000)
                    inst._pendingCapturedWorld.RemoveAt(0);
                inst._pendingCapturedWorld.Add(new ReplayWorldEvent { Ms = msClamped, SharedBlock = block, Offset = off, Length = totalLen });
            }
        }

        [ThreadStatic] private static byte[] _spanWriteScratch;

        internal static void EnqueueLocalReplayEvent(byte[] frame)
        {
            ReceiveLocalWorldCaptureSpan(frame, 0, frame != null ? frame.Length : 0);
        }

        private static Camera ResolveMainCamera()
        {
            if (_mainCamRef == null)
            {
                try { _mainCamRef = AccessTools.FieldRefAccess<MainCamera, Camera>("cam"); } catch { }
            }
            MainCamera mc = MainCamera.instance;
            if (mc != null && _mainCamRef != null)
            {
                Camera c = _mainCamRef(mc);
                if (c != null) return c;
            }
            return Camera.main;
        }

        private void OnEnable()
        {
            _activeInstance = this;
            UnityMainThreadDispatcher.EnsureCreatedOnMainThread();
        }

        private void Update()
        {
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

        // PCSR 1v1 回放资格: 本版本魔数 + MaxPlayers==2 + 活跃选手恰好 2 人 + 与当前房匹配的有效排位会话
        // 防止带魔数的多人房/非会话房被当成 1v1 录进全服回放库
        internal static bool IsEligible1v1Match(RaceInfo race, bool forStart, out string reason)
        {
            reason = "";
            if (race == null) { reason = "no_race"; return false; }
            if (race.AutoEndMs <= 0 || !RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs))
            { reason = "not_pcsr_magic"; return false; }
            if (race.MaxPlayers != 2) { reason = "max_players_not_2"; return false; }

            int activeRunners = PcsrLiveRaceGate.CountActiveRunners(race);
            if (forStart && activeRunners != 2) { reason = "active_runners_not_2"; return false; }
            if (activeRunners > 2) { reason = "active_runners_gt_2"; return false; }

            MatchCoordinator mc = MatchCoordinator.Instance;
            MatchSession session = mc != null ? mc.CurrentSession : null;
            string code = (race.InviteCode ?? "").Trim();
            if (session == null || session.State == CsMatchState.Idle || code.Length == 0
                || !string.Equals((session.InviteCode ?? "").Trim(), code, StringComparison.OrdinalIgnoreCase))
            {
                reason = "no_matching_session";
                return false;
            }
            return true;
        }

        private void TryStartRecording()
        {
            if (!ReplayConfigFlags.RecordingEnabled) return;
            RaceService rs = RaceService.Instance;
            RaceInfo race = rs != null ? rs.CurrentRace : null;
            if (rs == null || race == null || rs.IsSpectator || race.IsSpectatorPlaceholder()) return;
            if (PcsrLiveRaceGate.IsWatchingOthers()) return;
            if (!IsEligible1v1Match(race, true, out _)) return;
            if (race.Status != "running" && race.Status != "countdown") return;

            RaceTimer rt = RaceTimer.Instance;
            if (rt == null) return;
            if (rt.State == TimerState.Finished) return;
            bool timerRunning = rt.State == TimerState.Running;
            if (!timerRunning)
            {
                if (race.Status != "running" || (rs.MsUntilStart.HasValue && rs.MsUntilStart.Value > 0)) return;
                if (rt.State != TimerState.WaitingForInput && rt.State != TimerState.Armed) return;
            }

            int candidateSeed = race.Seed > 0 ? race.Seed : rt.CurrentSeed;
            string candidateKey = (race.InviteCode ?? "").Trim().ToUpperInvariant() + "|" + candidateSeed;
            if (candidateKey.Length > 1 && string.Equals(candidateKey, _lastSealedMatchKey, StringComparison.OrdinalIgnoreCase))
                return;

            StartNewRecording(race, rt);
        }

        private void StartNewRecording(RaceInfo race, RaceTimer rt)
        {
            StopAndSeal(_recordedFrameCount >= 2, "new_room_reset");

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
                MaxPlayers = race.MaxPlayers,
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

            _recordedFrameCount = 0;
            _lastRecordedState = 0xFF;
            _poolLength = 0;
            _frameOffsets.Clear();
            _frameMs.Clear();
            _worldBlockPool.Clear();
            _captureBlockPool.Clear();
            lock (CaptureLock)
            {
                _worldEvents = new List<ReplayWorldEvent>();
                _pendingCapturedWorld.Clear();
            }
            _checkpointWriter = new ReplayIncrementalCheckpoint();
            _activeCheckpointPath = ReplayIncrementalCheckpoint.NewCheckpointPath(_meta.MatchKey);
            _sampleState = new LiveState();
            _animScratch = new float[14];
            _lastSentState = null;
            _hasPoseSampled = false;
            _cachedLookData = null;
            _finishedObservedAt = -1f;
            _nextFuelRecordAt = 0f;
            _nextHazardSampleAt = 0f;
            ReplayHazardSampler.Reset();
            _startedAtRealtime = Time.realtimeSinceStartup;

            SpectatorWorldSender.LocalReplayCaptureEnabled = true;
            SpectatorWorldSender.ResetSenderStateForReplayRecording();

            _matchStartAtUnixMs = _meta.MatchStartAtUnixMs;
            _nextSampleAt = 0f;
            _nextCheckpointAt = Time.realtimeSinceStartup + CheckpointIntervalSeconds;
            _recording = true;

            try
            {
                CaptureLookCached();
                ReplayPackage initPkg = BuildPackage("recording", false, false);
                _checkpointWriter.StartNew(_meta.MatchKey, initPkg, _activeCheckpointPath);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("replay.ckpt.start"))
                    PcsrLog.LogWarning("[PeakCSR] 启动增量 checkpoint 失败: " + ex.Message);
            }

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

            // 录制途中只有真正变成多人污染/非本版本魔数才丢弃 (与服务端/上传队列拒收口径一致)
            // 退房、断线、拆会话导致 race 或 session 先消失时不能丢弃: 走下方 left_room 正常封存并进上传队列,
            // 否则非登顶/阵亡/对手退出的半轨会被本地直接删档且不出现在待补传里
            if (race != null)
            {
                string invalidReason = null;
                if (race.AutoEndMs <= 0 || !RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs))
                    invalidReason = "not_pcsr_magic";
                else if (race.MaxPlayers != 0 && race.MaxPlayers != 2)
                    invalidReason = "max_players_not_2";
                else if (PcsrLiveRaceGate.CountActiveRunners(race) > 2)
                    invalidReason = "active_runners_gt_2";

                if (invalidReason != null)
                {
                    PcsrLog.LogWarning("[PeakCSR] 本局不再满足 PCSR 1v1 条件 (" + invalidReason + ")，丢弃回放轨迹且不上传: " + _meta.MatchKey);
                    StopAndSeal(false, "non_1v1_discarded");
                    return;
                }
            }

            bool runEnded = rt != null && rt.State == TimerState.Finished && _recordedFrameCount > 0;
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
            if (Time.unscaledTime >= _nextHazardSampleAt)
            {
                _nextHazardSampleAt = Time.unscaledTime + 0.2f;
                ReplayHazardSampler.Tick(Time.realtimeSinceStartup,
                    (uint)Math.Max(0L, CurrentElapsedMs(rt)),
                    EnqueueLocalReplayEvent);
            }
            DrainCapturedWorldEvents();

            if (Time.realtimeSinceStartup >= _nextCheckpointAt)
            {
                _nextCheckpointAt = Time.realtimeSinceStartup + CheckpointIntervalSeconds;
                FlushCheckpointIncremental();
            }
        }

        internal const byte ReplayFuelMagic = 0x51;

        private static readonly int[] CachedPct = new int[5];
        private static readonly int[] CachedCook = new int[5];
        private static readonly ushort[] CachedIds = new ushort[5];

        public static bool TryGetFuelAt(ReplayTrack track, long playbackMs, out int selectedSlot,
            out int[] pctArr, out int[] cookArr, out ushort[] idArr)
        {
            selectedSlot = -1;
            pctArr = null; cookArr = null; idArr = null;
            if (track == null || track.WorldEvents == null || track.WorldEvents.Count == 0) return false;
            uint target = (uint)Math.Max(0L, playbackMs);
            List<ReplayWorldEvent> evs = track.GetFuelEvents();
            int lo = 0, hi = evs.Count - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (evs[mid].Ms <= target) { found = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (found >= 0)
            {
                byte[] f;
                int fOff, fLen;
                evs[found].GetBytes(out f, out fOff, out fLen);
                if (fLen >= 22 && f[fOff] == ReplayFuelMagic)
                {
                    fOff++;
                    selectedSlot = (sbyte)f[fOff++];
                    for (int k = 0; k < 5; k++)
                    {
                        CachedIds[k] = (ushort)(f[fOff] | (f[fOff + 1] << 8));
                        CachedPct[k] = (sbyte)f[fOff + 2];
                        CachedCook[k] = f[fOff + 3];
                        fOff += 4;
                    }
                    pctArr = CachedPct; cookArr = CachedCook; idArr = CachedIds;
                    return true;
                }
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

                byte[] frame = new byte[22];
                frame[0] = ReplayFuelMagic;
                frame[1] = (byte)Mathf.Clamp(sel, -1, 255);
                int pos = 2;
                for (int i = 0; i < 3; i++)
                {
                    ItemSlot slot = local.player != null && local.player.itemSlots != null && i < local.player.itemSlots.Length ? local.player.itemSlots[i] : null;
                    ushort id; int pct, cook;
                    ReadSlotFuelForReplay(slot, out id, out pct, out cook);
                    WriteFuelEntry(frame, ref pos, id, pct, cook);
                }
                Item cur = local.data.currentItem;
                ushort curId = cur != null ? cur.itemID : (ushort)0xFFFF;
                int curPct = -1, curCook = 0;
                if (cur != null) ReadInstFuel(cur.data, out curPct, out curCook);
                WriteFuelEntry(frame, ref pos, curId, curPct, curCook);

                ItemSlot bp = local.player != null ? local.player.backpackSlot : null;
                ushort bpId; int bpPct, bpCook;
                ReadSlotFuelForReplay(bp, out bpId, out bpPct, out bpCook);
                WriteFuelEntry(frame, ref pos, bpId, bpPct, bpCook);

                uint msElapsed = (uint)CurrentElapsedMs(RaceTimer.Instance);
                byte[] blk;
                int off;
                _worldBlockPool.Append(frame, out blk, out off);
                lock (CaptureLock)
                {
                    _pendingCapturedWorld.Add(new ReplayWorldEvent { Ms = msElapsed, SharedBlock = blk, Offset = off, Length = frame.Length });
                }
            }
            catch { }
        }

        private static void WriteFuelEntry(byte[] buf, ref int pos, ushort id, int pct, int cook)
        {
            buf[pos] = (byte)id;
            buf[pos + 1] = (byte)(id >> 8);
            buf[pos + 2] = unchecked((byte)(sbyte)Mathf.Clamp(pct, -1, 100));
            buf[pos + 3] = (byte)Mathf.Clamp(cook, 0, 12);
            pos += 4;
        }

        // 增量追加: 新事件时间戳基本 >= 末尾, 直接追加并做局部插入排序, 绝不全表复制重建
        private void DrainCapturedWorldEvents()
        {
            List<ReplayWorldEvent> pending = _pendingCapturedWorld;
            int addedCount;
            lock (CaptureLock)
            {
                if (pending.Count == 0) return;
                addedCount = pending.Count;
                for (int i = 0; i < pending.Count; i++) _worldEvents.Add(pending[i]);
                pending.Clear();
            }

            // _worldEvents 前段已有序, 新追加的尾部局部插入排序维护整体 Ms 非递减 (供写盘 dt 与回放时间轴使用)
            int start = _worldEvents.Count - addedCount;
            for (int i = start; i < _worldEvents.Count; i++)
            {
                ReplayWorldEvent cur = _worldEvents[i];
                uint curMs = cur.Ms;
                int j = i - 1;
                while (j >= 0 && _worldEvents[j].Ms > curMs)
                {
                    _worldEvents[j + 1] = _worldEvents[j];
                    j--;
                }
                _worldEvents[j + 1] = cur;
            }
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

        private long CurrentElapsedMs(RaceTimer rt)
        {
            if (rt != null && (rt.State == TimerState.Running || rt.State == TimerState.Finished))
                return Math.Max(0L, rt.CurrentElapsedMs);
            return 0L;
        }

        private readonly byte[] _encodeScratch = new byte[164];
        private readonly byte[] _varintScratch = new byte[5];

        private static readonly CharacterAfflictions.STATUSTYPE[] StatusTypes = (CharacterAfflictions.STATUSTYPE[])Enum.GetValues(typeof(CharacterAfflictions.STATUSTYPE));
        private static readonly int[] AnimFloatHashes = { Animator.StringToHash("Input X"), Animator.StringToHash("Input Y"), Animator.StringToHash("Velocity Y"), Animator.StringToHash("Velocity Z"), Animator.StringToHash("Look X"), Animator.StringToHash("Look Y") };
        private static readonly int[] AnimBoolHashes = { Animator.StringToHash("Is Grounded"), Animator.StringToHash("Sprint"), Animator.StringToHash("Crouch"), Animator.StringToHash("Climb Surface"), Animator.StringToHash("Climb Rope"), Animator.StringToHash("Hang"), Animator.StringToHash("Is Sliding"), Animator.StringToHash("InWater") };

        // 与 LiveFrame.SampleLocal(withGhostFields=true) 逐字段等价, 复用 LiveState 与临时缓冲实现零堆分配
        private LiveState SampleLiveInto(uint elapsed, RaceInfo race, bool withPose)
        {
            LiveState s = _sampleState;
            if (s == null)
            {
                s = _sampleState = new LiveState();
                s.Belt = new ushort[3] { 0xFFFF, 0xFFFF, 0xFFFF };
                s.Pack = new ushort[4] { 0xFFFF, 0xFFFF, 0xFFFF, 0xFFFF };
            }
            s.TimeMs = elapsed;
            s.Progress = (ushort)Mathf.Clamp(Mathf.RoundToInt(ReadProgress() * 65535f), 0, 65535);
            s.State = LiveFrame.StateCode(ReadParticipantState(race));
            s.Rank = (byte)Mathf.Clamp(ReadParticipantRank(race), 0, 255);

            try
            {
                Character c = Character.localCharacter;
                if (c != null)
                {
                    s.Stamina = ToBarByte(c.data != null ? c.data.currentStamina : 0f);
                    s.ExtraStamina = ToBarByte(c.data != null ? c.data.extraStamina : 0f);
                    CharacterAfflictions aff = c.refs != null ? c.refs.afflictions : null;
                    int sc = GhostStateTrack.StatusCount;
                    for (int i = 0; i < 15; i++)
                    {
                        float st = (aff != null && i < sc) ? aff.GetCurrentStatus((CharacterAfflictions.STATUSTYPE)i) : 0f;
                        s.Status[i] = ToBarByte(st);
                    }
                    // 石化独立存于 CharacterData.petrifyAmount (0..100), currentStatuses[13] 恒为 0
                    if (c.data != null)
                        s.Status[13] = (byte)Mathf.Clamp(Mathf.RoundToInt((float)c.data.petrifyAmount * 2.55f), 0, 255);
                    byte flags = 0;
                    if (c.infiniteStam) flags |= 1;
                    if (c.data != null && (_isInvincibleRef != null ? _isInvincibleRef(c.data) : ReadInvincible(c.data))) flags |= 2;
                    if (aff != null && !aff.canGetHungry) flags |= 4;
                    if (ReviveController.KnockedOut) flags |= 8;
                    MountainProgressHandler mph = MountainProgressHandler.Instance;
                    if (mph != null) flags |= (byte)(Mathf.Clamp(mph.maxProgressPointReached, 0, 15) << 4);
                    s.Flags = flags;
                    s.Item = c.data != null && c.data.currentItem != null ? c.data.currentItem.itemID : (ushort)0xFFFF;

                    Player pl = c.player;
                    for (int i = 0; i < 3; i++)
                        s.Belt[i] = (pl != null && pl.itemSlots != null && i < pl.itemSlots.Length) ? SlotItemId(pl.itemSlots[i]) : (ushort)0xFFFF;
                    BackpackSlot bp = pl != null ? pl.backpackSlot : null;
                    s.BackpackType = bp != null ? (byte)(int)bp.backpackType : (byte)0;
                    s.Pack[0] = s.Pack[1] = s.Pack[2] = s.Pack[3] = 0xFFFF;
                    if (bp != null && (int)bp.backpackType != 0)
                    {
                        s.Pack[0] = SlotItemId(bp);
                        s.BackpackSlots = ReadBackpackSlotCount(c, (int)bp.backpackType);
                        BackpackData bd;
                        if (bp.data != null && bp.data.TryGetDataEntry<BackpackData>(DataEntryKey.BackpackData, out bd) && bd != null && bd.itemSlots != null)
                        {
                            for (int i = 0; i < 4 && i < bd.itemSlots.Length; i++) s.Pack[i] = SlotItemId(bd.itemSlots[i]);
                        }
                    }
                    else
                    {
                        s.BackpackSlots = 0;
                    }

                    Camera main = ResolveMainCamera();
                    Vector3 camPos = main != null ? main.transform.position : Vector3.zero;
                    s.Position = main != null ? camPos + Vector3.down * 0.8f : Vector3.zero;
                    Vector2 look = c.data != null ? c.data.lookValues : Vector2.zero;
                    s.LookYaw = (ushort)(Mathf.Repeat(look.x, 360f) / 360f * 65536f % 65536f);
                    s.LookPitch = (short)Mathf.Clamp(Mathf.RoundToInt(look.y * 100f), -9000, 9000);

                    if (withPose && main != null)
                    {
                        SamplePoseIntoZeroAlloc(s.Position, s.Pose);
                        s.PoseUpdated = s.Pose != null && !GhostPose.IsEmpty(s.Pose);
                    }
                    else
                    {
                        if (_lastSentState != null && _lastSentState.Pose != null) Buffer.BlockCopy(_lastSentState.Pose, 0, s.Pose, 0, 74);
                        s.PoseUpdated = _lastSentState != null && _lastSentState.PoseUpdated;
                    }

                    Vector3? hold = GhostItemHold.MeasureLocalHold();
                    if (hold.HasValue)
                    {
                        s.HoldX = ToCm(hold.Value.x);
                        s.HoldY = ToCm(hold.Value.y);
                        s.HoldZ = ToCm(hold.Value.z);
                    }

                    Animator anim = c.refs != null ? c.refs.animator : null;
                    if (anim != null)
                    {
                        if (_animScratch == null) _animScratch = new float[14];
                        for (int i = 0; i < 6; i++) _animScratch[i] = anim.GetFloat(AnimFloatHashes[i]);
                        for (int i = 0; i < 8; i++) _animScratch[6 + i] = anim.GetBool(AnimBoolHashes[i]) ? 1f : 0f;
                        GhostAnimParams.EncodeSampleInto(_animScratch, s.Anim, 0);
                    }
                }
            }
            catch { }
            return s;
        }

        private static bool ReadInvincible(CharacterData d)
        {
            if (_isInvincibleRef == null)
            {
                try { _isInvincibleRef = AccessTools.FieldRefAccess<CharacterData, bool>("isInvincible"); } catch { }
                try { _isInvincibleMilkRef = AccessTools.FieldRefAccess<CharacterData, bool>("isInvincibleMilk"); } catch { }
            }
            return (_isInvincibleRef != null && _isInvincibleRef(d));
        }

        private static ushort SlotItemId(ItemSlot slot)
        {
            return slot != null && slot.prefab != null ? slot.prefab.itemID : (ushort)0xFFFF;
        }

        private static byte ToBarByte(float v)
        {
            return (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);
        }

        private static byte ReadBackpackSlotCount(Character c, int type)
        {
            if (type == 4) return 0;
            try
            {
                BackpackOnBackVisuals vis = c.refs != null && c.refs.backpackHandler != null ? c.refs.backpackHandler.activeBackpackVisuals : null;
                if (vis != null && vis.slotCount > 0) return (byte)Mathf.Min(vis.slotCount, 4);
            }
            catch { }
            return 4;
        }

        // 与 GhostPose.SampleLocal 压缩格式逐字节一致, 但不做 17 个 float[4] 分配
        private static bool SamplePoseIntoZeroAlloc(Vector3 reference, byte[] target)
        {
            Character c = Character.localCharacter;
            if (c == null || c.refs == null || c.refs.ragdoll == null || target == null || target.Length < 74) return false;
            Dictionary<BodypartType, Bodypart> partDict = c.refs.ragdoll.partDict;
            Bodypart hip;
            if (partDict == null || !partDict.TryGetValue(BodypartType.Hip, out hip) || hip == null) return false;

            Transform t = hip.transform;
            Quaternion rot = t.rotation;
            Vector3 delta = t.position - reference;
            WriteShortLE(target, 0, (short)Mathf.Clamp(Mathf.RoundToInt(delta.x * 1000f), -32767, 32767));
            WriteShortLE(target, 2, (short)Mathf.Clamp(Mathf.RoundToInt(delta.y * 1000f), -32767, 32767));
            WriteShortLE(target, 4, (short)Mathf.Clamp(Mathf.RoundToInt(delta.z * 1000f), -32767, 32767));
            WriteQuatPacked(target, 6, rot);
            Quaternion inv = Quaternion.Inverse(rot);
            for (int i = 1; i < GhostPose.Parts.Length; i++)
            {
                Bodypart bp;
                Quaternion q = partDict.TryGetValue(GhostPose.Parts[i], out bp) && bp != null ? inv * bp.transform.rotation : Quaternion.identity;
                WriteQuatPacked(target, 6 + 4 * i, q);
            }
            return true;
        }

        private static void WriteShortLE(byte[] dst, int off, short v)
        {
            dst[off] = (byte)(v & 0xFF);
            dst[off + 1] = (byte)((v >> 8) & 0xFF);
        }

        private static void WriteQuatPacked(byte[] target, int offset, Quaternion q)
        {
            q = Quaternion.Normalize(q);
            float a0 = q.x, a1 = q.y, a2 = q.z, a3 = q.w;
            int maxIdx = 0;
            if (Mathf.Abs(a1) > Mathf.Abs(a0)) maxIdx = 1;
            if (Mathf.Abs(a2) > Mathf.Abs(maxIdx == 0 ? a0 : a1)) maxIdx = 2;
            if (Mathf.Abs(a3) > Mathf.Abs(maxIdx == 0 ? a0 : (maxIdx == 1 ? a1 : a2))) maxIdx = 3;
            float sign = (maxIdx == 0 ? a0 : (maxIdx == 1 ? a1 : (maxIdx == 2 ? a2 : a3))) < 0f ? -1f : 1f;
            uint packed = (uint)(maxIdx << 30);
            int shift = 20;
            for (int j = 0; j < 4; j++)
            {
                if (j != maxIdx)
                {
                    float comp = j == 0 ? a0 : (j == 1 ? a1 : (j == 2 ? a2 : a3));
                    uint n = (uint)Mathf.RoundToInt((Mathf.Clamp(comp * sign / 0.70710677f, -1f, 1f) + 1f) * 0.5f * 1023f);
                    packed |= n << shift;
                    shift -= 10;
                }
            }
            target[offset] = (byte)(packed & 0xFF);
            target[offset + 1] = (byte)((packed >> 8) & 0xFF);
            target[offset + 2] = (byte)((packed >> 16) & 0xFF);
            target[offset + 3] = (byte)((packed >> 24) & 0xFF);
        }

        private void SampleLiveFrame(RaceTimer rt, RaceInfo race)
        {
            uint elapsed = (uint)CurrentElapsedMs(rt);
            // 骨骼关键帧保持 10Hz (与 PoseSampleIntervalSeconds=0.1f 一致), 若后续调大间隔则非骨骼帧走轻量分支
            bool withPose = !_hasPoseSampled || (Time.unscaledTime - _lastPoseAt) >= PoseSampleIntervalSeconds - 0.01f;
            LiveState s = SampleLiveInto(elapsed, race, withPose);
            if (withPose) _lastPoseAt = Time.unscaledTime;
            _hasPoseSampled = true;

            // DiffMask 不读取 PoseUpdated, 非骨骼帧强制清掉 Pose 差分位
            int mask = LiveFrame.DiffMask(_lastSentState, s);
            if (!withPose) mask &= ~0x2000;
            if (mask == 0 && (_recordedFrameCount == 0 || elapsed - LastRecordedFrameMs >= 1000u)) mask |= 1;
            if (mask == 0) return;

            int recLen = LiveFrame.Write(_encodeScratch, 1, mask, s);

            uint prevMs = _recordedFrameCount == 0 ? 0u : LastRecordedFrameMs;
            uint dt = _recordedFrameCount == 0 ? elapsed : (s.TimeMs >= prevMs ? s.TimeMs - prevMs : 0u);
            int p = 0;
            while (dt >= 0x80 && p < 4)
            {
                _varintScratch[p++] = (byte)(dt | 0x80);
                dt >>= 7;
            }
            _varintScratch[p++] = (byte)dt;

            int bodyLen = recLen - 1;
            int totalRec = p + bodyLen;
            if (_poolLength + totalRec > _rawPool.Length)
            {
                int newSize = Math.Max(_rawPool.Length * 2, _poolLength + totalRec + 16384);
                Array.Resize(ref _rawPool, newSize);
            }
            int offset = _poolLength;
            Buffer.BlockCopy(_varintScratch, 0, _rawPool, offset, p);
            Buffer.BlockCopy(_encodeScratch, 1, _rawPool, offset + p, bodyLen);
            _poolLength += totalRec;
            _frameOffsets.Add(offset);
            _frameMs.Add(elapsed);

            _recordedFrameCount++;
            _lastRecordedState = s.State;
            LastRecordedFrameMs = elapsed;
            if (_lastSentState == null) _lastSentState = new LiveState();
            CopyLiveState(s, _lastSentState);
        }

        private static void CopyLiveState(LiveState src, LiveState dst)
        {
            dst.TimeMs = src.TimeMs; dst.Progress = src.Progress; dst.Position = src.Position;
            Buffer.BlockCopy(src.Anim, 0, dst.Anim, 0, 11);
            dst.Stamina = src.Stamina; dst.ExtraStamina = src.ExtraStamina;
            Buffer.BlockCopy(src.Status, 0, dst.Status, 0, 15);
            dst.Flags = src.Flags; dst.Item = src.Item; dst.BackpackType = src.BackpackType; dst.BackpackSlots = src.BackpackSlots;
            Array.Copy(src.Belt, dst.Belt, 3); Array.Copy(src.Pack, dst.Pack, 4);
            dst.State = src.State; dst.Rank = src.Rank; dst.LookYaw = src.LookYaw; dst.LookPitch = src.LookPitch;
            dst.HoldX = src.HoldX; dst.HoldY = src.HoldY; dst.HoldZ = src.HoldZ;
            if (dst.Pose.Length < 74) dst.Pose = new byte[74];
            Buffer.BlockCopy(src.Pose, 0, dst.Pose, 0, 74);
            dst.PoseUpdated = src.PoseUpdated;
        }

        private static sbyte ToCm(float m)
        {
            int n = Mathf.Clamp(Mathf.RoundToInt(m * 100f), -127, 127);
            return (sbyte)(n == 0 ? 1 : n);
        }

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

        private string CaptureLookCached()
        {
            if (string.IsNullOrEmpty(_cachedLookData))
            {
                try { _cachedLookData = GhostAppearance.CaptureLocal()?.Encode(); } catch { }
            }
            return _cachedLookData ?? "";
        }

        private void FlushCheckpointIncremental()
        {
            if (!_recording || _checkpointWriter == null || _recordedFrameCount < 2) return;
            DrainCapturedWorldEvents();
            _checkpointWriter.FlushDelta(this, _rawPool, _poolLength, _frameOffsets, _frameMs, _worldEvents);
        }

        private uint LastRecordedFrameMs { get; set; }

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

        // 主线程只构造轻量快照: 一次精确长度的池拷贝 + 引用列表拷贝, 不在主线程压缩/编码
        private ReplayPackage BuildPackage(string endReason, bool refreshLook = true, bool copyWorldEvents = true)
        {
            DrainCapturedWorldEvents();
            ReplayMeta metaSnap = _meta.Clone();
            ApplySettledOutcomeToMeta(metaSnap);
            string myId = metaSnap.Player1SteamId;
            string myName = metaSnap.Player1Name;
            string look = refreshLook ? CaptureLookCached() : (_cachedLookData ?? "");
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

            byte[] poolSnap = new byte[_poolLength];
            if (_poolLength > 0) Buffer.BlockCopy(_rawPool, 0, poolSnap, 0, _poolLength);
            int[] offsetsSnap = _frameOffsets.ToArray();
            uint[] frameMsSnap = _frameMs.ToArray();
            List<ReplayWorldEvent> worldSnap = new List<ReplayWorldEvent>(copyWorldEvents ? _worldEvents.Count : 0);
            if (copyWorldEvents) worldSnap.AddRange(_worldEvents);

            long lastFrameMs = frameMsSnap.Length > 0 ? frameMsSnap[frameMsSnap.Length - 1] : 0;
            if (metaSnap.DurationMs <= 0 || metaSnap.DurationMs > lastFrameMs + 3000)
                metaSnap.DurationMs = lastFrameMs;

            if (!summited && _recordedFrameCount > 0 && _lastRecordedState == LiveFrame.StateCode("finished")) summited = true;
            if (!summited && RaceService.Instance != null && RaceService.Instance.CurrentRace != null)
            {
                RaceParticipant me = FindSelf(RaceService.Instance.CurrentRace);
                if (me != null && string.Equals(me.State, "finished", StringComparison.OrdinalIgnoreCase)) summited = true;
            }
            FillReplayRouteAndEndReason(metaSnap, endReason, summited);
            if (summited && metaSnap.DurationMs > lastFrameMs + 3000) metaSnap.DurationMs = lastFrameMs;
            long effectiveEndMs = metaSnap.DurationMs > 0 ? metaSnap.DurationMs : lastFrameMs;

            ReplayTrack track = new ReplayTrack
            {
                SteamId = myId,
                PlayerName = myName,
                LookData = look,
                EndReason = summited ? "summit" : (string.IsNullOrEmpty(endReason) ? "dnf" : endReason),
                TotalMs = effectiveEndMs,
                MatchStartAtUnixMs = metaSnap.MatchStartAtUnixMs,
                Splits = splits,
                WorldEvents = worldSnap
            };
            track.SetRecordedPoolSnapshot(poolSnap, offsetsSnap, frameMsSnap, null);

            ReplayPackage pkg = new ReplayPackage { Meta = metaSnap };
            pkg.Tracks.Add(track);
            return pkg;
        }

        private static void FillReplayRouteAndEndReason(ReplayMeta metaSnap, string sealReason, bool summited)
        {
            if (metaSnap == null) return;
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                MatchSession session = mc != null ? mc.CurrentSession : null;
                bool sameSession = session != null
                    && string.Equals(session.InviteCode ?? "", metaSnap.InviteCode ?? "", StringComparison.OrdinalIgnoreCase)
                    && (session.Seed == metaSnap.Seed || session.Seed == 0);

                if (string.IsNullOrEmpty(metaSnap.BiomeCode) && sameSession && session.Splits != null)
                {
                    try
                    {
                        List<BiomeSegment> segs = session.BuildRouteSegments();
                        string sig = PcsrBiomes.SignatureFromSegments(segs);
                        if (!string.IsNullOrEmpty(sig)) metaSnap.BiomeCode = sig;
                    }
                    catch { }
                }
                if (string.IsNullOrEmpty(metaSnap.BiomeCode))
                    metaSnap.BiomeCode = MapCatalogHelper.RawBiomeSignature(metaSnap.LevelIndex) ?? "";

                if (metaSnap.IsVoid)
                {
                    metaSnap.EndReason = "void";
                    return;
                }
                if (!string.IsNullOrEmpty(metaSnap.EndReason)) return;

                string er = sameSession ? (session.SettledEndReason ?? "") : "";
                if (!string.IsNullOrEmpty(er))
                {
                    metaSnap.EndReason = er;
                    return;
                }

                if (summited || string.Equals(sealReason, "local_run_finished", StringComparison.OrdinalIgnoreCase))
                    metaSnap.EndReason = "summit";
            }
            catch { }
        }

        private void ApplySettledOutcomeToMeta(ReplayMeta metaSnap)
        {
            if (metaSnap == null) return;
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                MatchSession session = mc != null ? mc.CurrentSession : null;
                if (session != null && string.Equals(session.InviteCode ?? "", metaSnap.InviteCode ?? "", StringComparison.OrdinalIgnoreCase)
                    && (session.State == CsMatchState.Finished || session.MatchVoided))
                {
                    if (session.MatchVoided || session.SettledEndReason == "void")
                    {
                        metaSnap.IsVoid = true;
                        metaSnap.WinnerSteamId = "";
                        return;
                    }
                    if (!string.IsNullOrEmpty(session.SettledWinnerSteamId))
                    {
                        metaSnap.IsVoid = false;
                        metaSnap.WinnerSteamId = session.SettledWinnerSteamId;
                        return;
                    }
                }

                // 归档里已有本局最终战报时优先用归档 (覆盖重赛同房号旧结论的边界情况以 session 为准, 上面已先取 session)
                if (LocalReportArchive.Instance != null && LocalReportArchive.Instance.EnsureLoaded())
                {
                    CsrReportLookup lookup = LocalReportArchive.Instance.TryFind(metaSnap.InviteCode, metaSnap.Seed);
                    if (lookup.Found && lookup.Data != null)
                    {
                        if (string.IsNullOrEmpty(metaSnap.BiomeCode) && !string.IsNullOrEmpty(lookup.Data.BiomeLabel))
                            metaSnap.BiomeCode = lookup.Data.BiomeLabel;
                        if (lookup.Data.IsVoid)
                        {
                            metaSnap.IsVoid = true;
                            metaSnap.WinnerSteamId = "";
                            if (string.IsNullOrEmpty(metaSnap.EndReason)) metaSnap.EndReason = "void";
                        }
                        else if (lookup.Data.IWon)
                        {
                            metaSnap.IsVoid = false;
                            metaSnap.WinnerSteamId = metaSnap.Player1SteamId;
                        }
                        else if (session != null && !string.IsNullOrEmpty(session.OpponentSteamId))
                        {
                            metaSnap.IsVoid = false;
                            metaSnap.WinnerSteamId = session.OpponentSteamId;
                        }
                        else if (lookup.Data != null)
                        {
                            string oppId = ResolveOpponentIdFromHistory(metaSnap.InviteCode, metaSnap.Seed);
                            if (!string.IsNullOrEmpty(oppId))
                            {
                                metaSnap.IsVoid = false;
                                metaSnap.WinnerSteamId = oppId;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static string ResolveOpponentIdFromHistory(string inviteCode, int seed)
        {
            try
            {
                LadderSyncService svc = LadderSyncService.Instance;
                IReadOnlyList<CsrHistoryEntry> hist = svc != null ? svc.History : null;
                if (hist != null)
                {
                    for (int i = 0; i < hist.Count; i++)
                        if (hist[i] != null && string.Equals(hist[i].InviteCode, inviteCode, StringComparison.OrdinalIgnoreCase)
                            && (hist[i].Seed == seed || hist[i].Seed == 0))
                            return hist[i].OpponentSteamId ?? "";
                }
            }
            catch { }
            return "";
        }

        private void StopAndSeal(bool save, string reason)
        {
            if (!_recording) return;
            _recording = false;
            SpectatorWorldSender.LocalReplayCaptureEnabled = false;
            ReplayIncrementalCheckpoint closePending = _checkpointWriter;
            System.Threading.ManualResetEventSlim closeDone = closePending != null ? closePending.StopAsync(!save) : null;
            _checkpointWriter = null;
            _activeCheckpointPath = null;
            ReplayHazardSampler.Reset();
            if (_meta != null && !string.IsNullOrEmpty(_meta.MatchKey))
                _lastSealedMatchKey = _meta.MatchKey;

            ReplayPackage pkg = null;
            string ckptDir = CheckpointDir();
            string matchKeyForCkpt = _meta != null ? _meta.MatchKey : "";
            string existingLibPath = null;

            try
            {
                DrainCapturedWorldEvents();
                if (save && _recordedFrameCount >= 2 && _meta != null)
                {
                    CaptureLookCached();
                    pkg = BuildPackage(reason, false);
                    // 在主线程查索引拿到旧文件路径, 后台合并时无需访问 Entries
                    ReplayLocalLibrary.Entry existing = ReplayLocalLibrary.Find(_meta.MatchKey);
                    if (existing != null) existingLibPath = existing.FullPath;
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 回放封口构建失败: " + ex.Message);
            }
            finally
            {
                _recordedFrameCount = 0;
                _lastRecordedState = 0xFF;
                _poolLength = 0;
                _frameOffsets.Clear();
                _frameMs.Clear();
                _worldEvents.Clear();
                lock (CaptureLock) { _pendingCapturedWorld.Clear(); }
                _finishedObservedAt = -1f;
            }

            if (pkg == null) return;

            // 压缩/本地库合并/文件写入/上传队列落盘全部放后台; 主线程回调只做内存索引与索引 JSON 更新
            long trackEndMs = pkg.Meta != null ? pkg.Meta.DurationMs : 0;
            string sid = pkg.Meta != null ? pkg.Meta.Player1SteamId : "";
            string mk = pkg.Meta != null ? pkg.Meta.MatchKey : "";
            int frameCount = pkg.Tracks.Count > 0 ? pkg.Tracks[0].FrameCount : 0;
            string prevPath = existingLibPath;

            Task.Run(() =>
            {
                try
                {
                    // 后台线程先等关闭指令执行完毕(此前所有增量已按 FIFO 落盘), 再合并/封装与清理临时文件
                    closeDone?.Wait(3000);
                    byte[] fileBytes = pkg.SerializeToFileBytes();
                    ReplayLocalLibrary.PreparedLibrarySave prepared =
                        ReplayLocalLibrary.PrepareOwnTrackOnBackground(pkg, fileBytes, prevPath);
                    ReplayUploadQueue.EnqueueWithMeta(mk, sid, fileBytes, trackEndMs, frameCount);
                    string ckpt = Path.Combine(ckptDir, SafeFileName(matchKeyForCkpt) + ".ckpt");
                    try { if (File.Exists(ckpt)) File.Delete(ckpt); } catch { }

                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        try
                        {
                            ReplayLocalLibrary.CommitPreparedOwnTrackOnMainThread(prepared);
                            PcsrLog.LogInfo("[PeakCSR] 本局回放已封装 (" + (fileBytes.Length / 1024) + " KB)，已保存并入上传队列。");
                        }
                        catch (Exception ex)
                        {
                            PcsrLog.LogWarning("[PeakCSR] 提交本地回放索引失败: " + ex.Message);
                        }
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
            if (!_recording || _recordedFrameCount < 2 || _meta == null)
            {
                _recording = false;
                if (_checkpointWriter != null) { _checkpointWriter.Stop(true); _checkpointWriter = null; }
                return;
            }
            _recording = false;
            SpectatorWorldSender.LocalReplayCaptureEnabled = false;
            try
            {
                // 已持久化的增量流直接留给启动时 RecoverStaleCheckpoints 恢复, 不再主线程全量序列化写盘
                FlushCheckpointIncremental();
                if (_checkpointWriter != null) { _checkpointWriter.Stop(false); _checkpointWriter = null; }
            }
            catch { }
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

        public static void Enqueue(Action a)
        {
            if (a == null) return;
            lock (Queue) { Queue.Enqueue(a); }
        }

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
