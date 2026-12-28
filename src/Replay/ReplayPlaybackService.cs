using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using RankedPeak.Live;
using RankedPeak.Models;
using RankedPeak.Replay;
using RankedPeak.Seeds;
using RankedPeak.Services;
using RankedPeak.Timer;
using RankedPeak.Tracking;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PeakCSR
{
    // PCSR 双人回放引擎: 离线还原种子/地图/天阶/规则, 用两条 ReplayTrack 驱动两个独立 GhostModel
    public sealed class ReplayPlaybackService : MonoBehaviour
    {
        private static ReplayPlaybackService _instance;
        public static ReplayPlaybackService Instance => _instance;
        public static bool Active { get { return _instance != null && _instance._running; } }
        public static bool Preparing { get { return _instance != null && _instance._preparing; } }
        public static bool Busy { get { return Active || Preparing; } }
        public static string LastLaunchError { get; private set; } = "";

        private bool _preparing;
        private bool _running;
        private int _sessionToken;

        private ReplayPackage _pkg;
        public ReplayPackage Package => _pkg;
        public ReplayMeta Meta => _pkg != null ? _pkg.Meta : null;
        public IReadOnlyList<ReplayTrack> Tracks => _pkg != null ? (IReadOnlyList<ReplayTrack>)_pkg.Tracks : EmptyTracks;
        private static readonly IReadOnlyList<ReplayTrack> EmptyTracks = new List<ReplayTrack>();

        private double _elapsedMs;
        public long ElapsedMs => (long)_elapsedMs;
        public float ElapsedSeconds => (float)(_elapsedMs / 1000.0);

        private long _lengthMs = 60000;
        public long LengthMs => _lengthMs;

        private bool _paused;
        public bool Paused => _paused;
        private static readonly float[] Speeds = { 0.25f, 0.5f, 1f, 2f, 4f };
        private int _speedIndex = 2;
        public float PlaybackRate => _paused ? 0f : Speeds[_speedIndex];
        public string SpeedLabel => Speeds[_speedIndex].ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "x";
        public float CurrentSpeedValue => Speeds[_speedIndex];

        private int _focusIndex;
        public int FocusIndex => _focusIndex;
        public bool Attached => _attached;
        private bool _attached = true;
        private bool _showAllWorld;

        private MainCameraMovement _camMovement;
        private bool _camWasEnabled;
        private Transform _rig;
        private float _camPitch, _camYaw;
        private float _followDistance;

        // 第一人称平滑朝向状态 (与 SpectatorFollowZoom 手感一致)
        private bool _fpAnchorReady;
        private int _fpAnchorSlot = -1;
        private float _fpYaw, _fpPitch;

        private SpectatorSegments _segments;
        private SpectatorHazards _hazards;
        private readonly List<int> _segmentPriority = new List<int>();

        private sealed class GhostActor
        {
            public ReplayTrack Track;
            public int SlotIndex;
            public GhostModel Model;
            public GhostPoseRig PoseRig;
            public bool IsBodyHidden;
            public bool BodyVisDirty = true;
            public GameObject HeldItemObj;
            public Item HeldPrefab;
            public ushort ShownItemId = ushort.MaxValue;
            public Vector3 ModelOffset;
            public readonly LiveState SampleBuf = new LiveState();
            public readonly float[] AnimBuf = new float[14];
            public readonly PoseLerpCache PoseCache = new PoseLerpCache();
            public GhostPoseFrame CurrentPose;
            public float CurrentYawDeg, CurrentPitchDeg;
            public float LastAnimAppliedMs = -1f;
        }

        // 骨骼关键帧解码缓存: 每个关键帧只 Decode 一次, 每帧在四元数上直接 Slerp 到复用缓冲, 零 GC
        private sealed class PoseLerpCache
        {
            public int IdxA = -1, IdxB = -1;
            public GhostPoseFrame Fa, Fb;
            public readonly GhostPoseFrame Out = new GhostPoseFrame { Rotations = new Quaternion[32] };

            public GhostPoseFrame Sample(ReplayTrack track, long playbackMs)
            {
                track.EnsureDecoded();
                List<LiveState> frames = track.DecodedFrames;
                if (frames == null || frames.Count == 0) return null;
                int lo = LowerIndex(track, playbackMs, frames.Count);
                int hi = Math.Min(frames.Count - 1, lo + 1);
                if (IdxA != lo || Fa == null) { Fa = GhostPose.Decode(frames[lo].Pose); IdxA = lo; }
                if (IdxB != hi || Fb == null) { Fb = GhostPose.Decode(frames[hi].Pose); IdxB = hi; }
                GhostPoseFrame a = Fa ?? Fb;
                GhostPoseFrame b = Fb ?? Fa;
                if (a == null) return null;
                float span = frames[hi].TimeMs - frames[lo].TimeMs;
                float t = span > 0f ? Mathf.Clamp01(((float)playbackMs - frames[lo].TimeMs) / span) : 0f;
                Out.HipOffset = Vector3.Lerp(a.HipOffset, b.HipOffset, t);
                int n = a.Rotations != null ? Math.Min(Out.Rotations.Length, Math.Min(a.Rotations.Length, b != null && b.Rotations != null ? b.Rotations.Length : a.Rotations.Length)) : 0;
                for (int i = 0; i < n; i++)
                    Out.Rotations[i] = b.Rotations != null ? Quaternion.Slerp(a.Rotations[i], b.Rotations[i], t) : a.Rotations[i];
                // 容量 32 覆盖 GhostPose.Parts.Length (17 根骨骼部件), GhostPose.Apply 仅遍历 rig.Bones.Length
                return Out;
            }

            private static int LowerIndex(ReplayTrack track, long ms, int count)
            {
                if (ms <= track.DecodedFrames[0].TimeMs) return 0;
                if (ms >= track.DecodedFrames[count - 1].TimeMs) return Math.Max(0, count - 2);
                int lo = 0, hi = count - 1;
                while (lo < hi - 1)
                {
                    int mid = (lo + hi) >> 1;
                    if (track.DecodedFrames[mid].TimeMs <= ms) lo = mid; else hi = mid;
                }
                return lo;
            }
        }

        private readonly List<GhostActor> _actors = new List<GhostActor>();

        private struct ScheduledWorld
        {
            public uint Ms;
            public byte[] Frame;
        }

        private readonly List<ScheduledWorld> _worldSchedule = new List<ScheduledWorld>();
        private int _worldCursor;
        private uint _lastWorldCursorMs;
        private float _worldSimClockSec; // 世界平滑插值用的回放时钟 (随倍速推进, 暂停不走)

        // 世界快照 Seek 重建复用字典, 避免每次拖动进度条大量分配
        private readonly Dictionary<ulong, byte[]> _snapshotScratch = new Dictionary<ulong, byte[]>();
        private readonly List<ulong> _deleteScratch = new List<ulong>();

        public static void StartReplay(ReplayPackage pkg)
        {
            LastLaunchError = "";
            if (pkg == null || pkg.Tracks.Count == 0)
            {
                LastLaunchError = "回放包为空或不含有效轨道";
                PcsrLog.LogWarning("[PeakCSR] " + LastLaunchError);
                return;
            }
            EnsureHost();
            if (_instance._preparing || _instance._running)
                _instance.StopAndExit(false);
            try { _instance.StartCoroutine(_instance.PrepareAndLaunch(pkg)); }
            catch (Exception ex)
            {
                LastLaunchError = ex.Message;
                _instance._preparing = false;
                PcsrLog.LogWarning("[PeakCSR] 启动回放协程失败: " + ex.Message);
            }
        }

        public static void StartFromLocalFile(string path)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                ReplayPackage pkg = null;
                try { pkg = ReplayPackage.DeserializeFileBytes(bytes); } catch { }
                if (pkg == null) pkg = ReplayServerClient.ParseDownloadedBytes(bytes);
                if (ReplayLocalLibrary.ImportFromFile(path) == null && pkg == null) return;
                StartReplay(pkg);
            }
            catch (Exception ex)
            {
                LastLaunchError = "从文件启动回放失败: " + ex.Message;
                PcsrLog.LogWarning("[PeakCSR] " + LastLaunchError);
            }
        }

        public static void StopCurrentAndLeave()
        {
            if (_instance != null) _instance.StopAndExit(true);
        }

        private static void EnsureHost()
        {
            if (_instance != null) return;
            GameObject go = new GameObject("PeakCSR_ReplayPlaybackService");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<ReplayPlaybackService>();
        }

        private IEnumerator PrepareAndLaunch(ReplayPackage pkg)
        {
            _preparing = true;
            int token = ++_sessionToken;
            _pkg = ReplayPackage.Merge(new[] { pkg });
            if (_pkg.Tracks.Count == 0)
            {
                LastLaunchError = "合并后无有效回放轨道";
                _preparing = false;
                yield break;
            }

            ReplayUploadQueue.DrainNow();

            // 若仍在排位房/实时观战/对局场景中, 先退回主菜单并等待 Title 场景与主菜单实例就绪
            bool needLeaveMc = false, needLeaveRs = false, needLeaveSpec = false;
            bool inLevelScene = SceneManager.GetActiveScene().name.StartsWith("Level_", StringComparison.Ordinal);
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                needLeaveMc = mc != null && mc.IsInGamePhase;
                needLeaveRs = RaceService.Instance != null && RaceService.Instance.InRace;
                SpectatorService spec = SpectatorService.Instance;
                needLeaveSpec = spec != null && spec.Active;
            }
            catch { }

            if (needLeaveMc || inLevelScene)
            {
                try
                {
                    MatchTeardownService.Initialize();
                    MatchTeardownService.ReturnToMainMenu(false);
                }
                catch { }
                float menuDeadline = Time.realtimeSinceStartup + 40f;
                while (Time.realtimeSinceStartup < menuDeadline)
                {
                    if (token != _sessionToken) yield break;
                    if (SceneManager.GetActiveScene().name == "Title") break;
                    yield return new WaitForSecondsRealtime(0.3f);
                }
                yield return new WaitForSecondsRealtime(1.0f);
            }
            else
            {
                if (needLeaveRs) { try { RaceService.Instance.LeaveRace(); } catch { } }
                if (needLeaveSpec) { try { SpectatorService.Instance.LeaveToMainMenu("PCSR replay start"); } catch { } }
                if (needLeaveRs) yield return new WaitForSecondsRealtime(1.0f);
                // 断掉 RANKED 实时房 WS, 防止旧房间状态帧覆盖 synthetic CurrentRace
                try { RaceLiveConnection.Instance?.Disconnect("PCSR replay"); } catch { }
            }

            if (token != _sessionToken) yield break;

            ReplayMeta meta = _pkg.Meta;
            // 地图集哈希不一致时禁止强开槽位, 避免跨版本地图错位导致幽灵悬空
            bool mapSetMismatch = !string.IsNullOrEmpty(meta.MapSetHash)
                && !string.IsNullOrEmpty(MapCatalog.MapSetHash)
                && !string.Equals(meta.MapSetHash, MapCatalog.MapSetHash, StringComparison.OrdinalIgnoreCase);
            if (mapSetMismatch || (meta.LevelIndex > 0 && !MapCatalog.IsSlotAuthentic(meta.LevelIndex)))
            {
                LastLaunchError = "该回放地图集与当前游戏版本不一致 (跨版本地图槽位已变化)，为保证轨迹对齐已停止加载。";
                PcsrLog.LogWarning("[PeakCSR] " + LastLaunchError);
                _preparing = false;
                yield break;
            }

            long durFromTracks = 0;
            for (int i = 0; i < _pkg.Tracks.Count; i++)
            {
                if (_pkg.Tracks[i].FrameCount > 0)
                {
                    _pkg.Tracks[i].EnsureDecoded();
                    List<LiveState> frames = _pkg.Tracks[i].DecodedFrames;
                    if (frames != null && frames.Count > 0 && frames[frames.Count - 1].TimeMs > durFromTracks)
                        durFromTracks = frames[frames.Count - 1].TimeMs;
                }
            }
            _lengthMs = Math.Max(5000L, meta.DurationMs > 0 ? Math.Max(meta.DurationMs, durFromTracks) : durFromTracks);
            _elapsedMs = 0;
            _paused = false;
            _speedIndex = 2;
            _focusIndex = 0;
            _attached = true;
            _followDistance = SpectatorFollowZoom.DefaultOffset;
            SpectatorFollowZoom.Offset = _followDistance;
            _showAllWorld = false;

            RunConfigService.ResetToRankedDefaults();
            if (meta.Seed > 0) SeedService.Instance?.SetOverrideSeed(meta.Seed);
            else SeedService.Instance?.ClearOverrideSeed();

            RunConfigService.ApplyCustomRun(meta.Ascent, meta.Route);
            RaceProgress.SetRoute(meta.Route);
            if (!string.IsNullOrEmpty(meta.CustomRulesJson))
            {
                try
                {
                    RaceRules rules = RaceRules.FromJson(JObject.Parse(meta.CustomRulesJson));
                    if (rules != null) RunConfigService.ApplyRaceRules(rules);
                }
                catch { }
            }

            RankedGameLauncher.ForceLevelIndex(meta.LevelIndex);
            if (!RankedRunGate.SelectForReplay(meta.LevelIndex))
            {
                LastLaunchError = "地图槽位校验拒绝回放: " + RankedRunGate.LastRefusal;
                PcsrLog.LogWarning("[PeakCSR] " + LastLaunchError);
                RankedGameLauncher.ClearForcedLevel();
                _preparing = false;
                yield break;
            }

            // 主菜单实例缺失时提前失败, 不进入 150s 空等
            bool hasMainPage = false;
            foreach (MainMenuMainPage page in Resources.FindObjectsOfTypeAll<MainMenuMainPage>())
            {
                if (page != null && page.gameObject.scene.IsValid()) { hasMainPage = true; break; }
            }
            if (!hasMainPage)
            {
                LastLaunchError = "未找到主菜单场景实例，无法启动离线回放地图";
                PcsrLog.LogWarning("[PeakCSR] " + LastLaunchError);
                RankedRunGate.Disarm();
                RankedGameLauncher.ClearForcedLevel();
                _preparing = false;
                yield break;
            }

            RankedGameLauncher.LaunchDirectToIsland();

            float deadline = Time.realtimeSinceStartup + 120f;
            bool ready = false;
            while (Time.realtimeSinceStartup < deadline)
            {
                if (token != _sessionToken) yield break;
                Scene sc = SceneManager.GetActiveScene();
                if (sc.name.StartsWith("Level_", StringComparison.Ordinal) && Character.localCharacter != null)
                {
                    if (!Character.localCharacter.data.dead && Character.localCharacter.data.passedOutOnTheBeach <= 0f)
                    {
                        yield return new WaitForSecondsRealtime(1.2f);
                        ready = true;
                        break;
                    }
                }
                yield return new WaitForSecondsRealtime(0.4f);
            }

            if (!ready || token != _sessionToken || !SceneManager.GetActiveScene().name.StartsWith("Level_", StringComparison.Ordinal))
            {
                PcsrLog.LogWarning("[PeakCSR] 回放加载地图超时或已取消。");
                LastLaunchError = "回放地图加载超时";
                StopAndExit(true);
                yield break;
            }

            BeginPlayback();
            _preparing = false;
        }

        private void BeginPlayback()
        {
            try { GhostPlaybackService.Instance?.ClearExternalGhost(); } catch { }
            try { RaceInputLock.Lock(); } catch { }
            try { RaceLiveConnection.Instance?.Disconnect("PCSR replay playback"); } catch { }

            _camMovement = FindAnyObjectByType<MainCameraMovement>();
            if (_camMovement != null)
            {
                _rig = _camMovement.transform;
                _camWasEnabled = _camMovement.enabled;
                _camMovement.enabled = false;
                Vector3 e = _rig.eulerAngles;
                _camPitch = e.x > 180f ? e.x - 360f : e.x;
                _camYaw = e.y;
            }

            ParkLocalCharacter();

            _hazards = new SpectatorHazards();
            _segments = new SpectatorSegments();
            try { _hazards.Suppress(); } catch { }

            BuildActors();

            _worldSchedule.Clear();
            for (int ti = 0; ti < _pkg.Tracks.Count; ti++)
            {
                ReplayTrack t = _pkg.Tracks[ti];
                for (int i = 0; i < t.WorldEvents.Count; i++)
                {
                    byte[] f = RewriteOwnerSlot(t.WorldEvents[i].Frame, ti);
                    if (f != null) _worldSchedule.Add(new ScheduledWorld { Ms = t.WorldEvents[i].Ms, Frame = f });
                }
            }
            _worldSchedule.Sort((a, b) => a.Ms.CompareTo(b.Ms));
            _worldCursor = 0;
            _lastWorldCursorMs = 0;

            SpectatorWorldView.ReplayModeActive = true;
            SpectatorWorldView.ReplayElapsedSeconds = 0f;
            SpectatorWorldView.ClearAll();
            SpectatorWorldView.ReplayModeActive = true;
            SpectatorWorldView.ShowAllPlacementsOverride = _showAllWorld;
            SpectatorWorldView.SetReplayFocus(0, true);

            BuildSyntheticRaceInfo();
            _running = true;
            SpectatorSplitLedger.Reset();
            ReplayTimerBridge.EnsureHook(_pkg);
            ReplayHudOverlay.EnsureInstance().ShowBar();
            RefreshSyntheticRace();

            AdvanceWorldTo(0, true);
            PcsrLog.LogInfo("[PeakCSR] 回放开始播放: " + _pkg.Meta.InviteCode + " 种子=" + _pkg.Meta.Seed + " 轨道数=" + _pkg.Tracks.Count + " 时长=" + _lengthMs + "ms");
        }

        private static byte[] RewriteOwnerSlot(byte[] frame, int slotIndex)
        {
            if (frame == null || frame.Length < 3 || frame[0] != SpectatorWorldProtocol.Magic) return null;
            byte[] copy = new byte[frame.Length];
            Buffer.BlockCopy(frame, 0, copy, 0, frame.Length);
            copy[0] = SpectatorWorldProtocol.Magic;
            copy[2] = (byte)slotIndex;
            return copy;
        }

        private void BuildActors()
        {
            DestroyActors();
            for (int i = 0; i < _pkg.Tracks.Count && i < 2; i++)
            {
                ReplayTrack t = _pkg.Tracks[i];
                GhostAppearance look = null;
                try { if (!string.IsNullOrEmpty(t.LookData)) look = GhostAppearance.Decode(t.LookData); } catch { }

                Color tint = i == 0 ? new Color(0.35f, 0.85f, 1f, 1f) : new Color(1f, 0.72f, 0.3f, 1f);
                GhostModel model = GhostModelFactory.Create("PCSR_ReplayGhost_" + i, tint, look, t.LookData);
                if (model == null) continue;
                GhostActor actor = new GhostActor
                {
                    Track = t,
                    SlotIndex = i,
                    Model = model,
                    ModelOffset = model.ModelOffset
                };
                actor.PoseRig = GhostPoseRig.From(model.Root.transform);
                if (model.Animator != null)
                    model.Animator.updateMode = AnimatorUpdateMode.UnscaledTime;
                _actors.Add(actor);
            }
        }

        private void Update()
        {
            if (!_running) return;

            if (Input.GetKeyDown(KeyCode.Escape) && !ModalGuard.AnyOpen && !LiveChatOverlay.TypingActive)
            {
                StopAndExit(true);
                return;
            }

            HandleKeys();

            if (!_paused)
            {
                _elapsedMs = Math.Min(_lengthMs, _elapsedMs + Time.unscaledDeltaTime * 1000.0 * Speeds[_speedIndex]);
                if (_elapsedMs >= _lengthMs) _paused = true;
            }

            UpdateActors();
            AdvanceWorldTo((uint)Math.Max(0L, ElapsedMs), false);
            UpdateSegments();
            RefreshSyntheticRace();
            KeepLocalCharacterParked();
            ClosePauseMenuIfOpen();
        }

        private void LateUpdate()
        {
            if (!_running) return;
            DriveCamera();
            ApplyPosesLate();
            SpectatorWorldView.ReplayElapsedSeconds = ElapsedSeconds;
            SpectatorWorldView.ShowAllPlacementsOverride = _showAllWorld;
            SpectatorWorldView.SetReplayFocus(_attached ? (byte)Mathf.Clamp(_focusIndex, 0, 1) : (byte)255, _attached);
        }

        private RaceInfo _syntheticRace;
        private readonly List<RaceParticipant> _syntheticRunners = new List<RaceParticipant>();
        private PropertyInfo _raceCurrentRaceProp;
        private RaceInfo _previousRaceBeforeSynthetic;

        private void BuildSyntheticRaceInfo()
        {
            _syntheticRace = new RaceInfo
            {
                InviteCode = string.IsNullOrEmpty(_pkg.Meta.InviteCode) ? "REPLAY" : _pkg.Meta.InviteCode,
                Seed = _pkg.Meta.Seed,
                LevelIndex = _pkg.Meta.LevelIndex,
                Ascent = _pkg.Meta.Ascent,
                Route = _pkg.Meta.Route,
                MaxPlayers = Math.Max(2, _pkg.Tracks.Count),
                Status = "running",
                // 回放不挂 PCSR 房间魔数, 配合 IsPcsrRoom() 回放短路, 防止匹配/迷雾/烟花等房间补丁误判
                AutoEndMs = 0,
                StartAt = null,
                EndAt = null
            };
            _syntheticRunners.Clear();
            for (int i = 0; i < _pkg.Tracks.Count && i < 2; i++)
            {
                ReplayTrack t = _pkg.Tracks[i];
                _syntheticRunners.Add(new RaceParticipant
                {
                    SteamId = t.SteamId,
                    PlayerName = string.IsNullOrEmpty(t.PlayerName) ? ("Player " + (i + 1)) : t.PlayerName,
                    Role = "player",
                    State = "running",
                    Rank = 1,
                    Status = new float[Math.Max(15, GhostStateTrack.StatusCount)],
                    Belt = new int[3],
                    Pack = new int[4]
                });
            }
            _syntheticRace.Participants.Clear();
            foreach (RaceParticipant r in _syntheticRunners) _syntheticRace.Participants.Add(r);

            try
            {
                RaceService rs = RaceService.Instance;
                if (rs != null)
                {
                    if (_raceCurrentRaceProp == null)
                        _raceCurrentRaceProp = AccessTools.Property(typeof(RaceService), "CurrentRace");
                    if (_raceCurrentRaceProp != null && _raceCurrentRaceProp.CanWrite)
                    {
                        _previousRaceBeforeSynthetic = rs.CurrentRace;
                        _raceCurrentRaceProp.SetValue(rs, _syntheticRace, null);
                    }
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 注入回放 RaceInfo 失败: " + ex.Message);
            }
        }

        private void RestoreSyntheticRaceSlot()
        {
            if (_raceCurrentRaceProp == null || !_raceCurrentRaceProp.CanWrite) return;
            try
            {
                RaceService rs = RaceService.Instance;
                if (rs == null) return;
                // 仅当 CurrentRace 仍是我们注入的合成对象时才清掉, 不覆盖玩家期间新加入的房间
                if (ReferenceEquals(rs.CurrentRace, _syntheticRace))
                    _raceCurrentRaceProp.SetValue(rs, null, null);
            }
            catch { }
            _previousRaceBeforeSynthetic = null;
        }

        private void RefreshSyntheticRace()
        {
            if (_syntheticRace == null) return;
            bool anyRunning = false;
            int statusCount = Math.Min(GhostStateTrack.StatusCount, 15);
            for (int i = 0; i < _syntheticRunners.Count && i < _pkg.Tracks.Count; i++)
            {
                ReplayTrack t = _pkg.Tracks[i];
                RaceParticipant p = _syntheticRunners[i];
                if (!t.TrySampleInto(ElapsedMs, _sampleScratch)) continue;
                p.Progress = _sampleScratch.ProgressFraction;
                p.LiveTimeMs = (long)_sampleScratch.TimeMs;
                p.Stamina = _sampleScratch.Stamina / 255f;
                p.ExtraStamina = _sampleScratch.ExtraStamina / 255f;
                p.Health = 1f; // RaceHudOverlay.RefreshBars 要求 Health.HasValue 才绘制状态条
                p.Rank = _sampleScratch.Rank > 0 ? (int?)_sampleScratch.Rank : 1;
                p.Flags = _sampleScratch.Flags;
                p.HandItem = _sampleScratch.Item;
                for (int b = 0; b < 3; b++) p.Belt[b] = _sampleScratch.Belt[b];
                p.BackpackType = _sampleScratch.BackpackType;
                p.BackpackSlots = _sampleScratch.BackpackSlots;
                for (int pk = 0; pk < 4; pk++) p.Pack[pk] = _sampleScratch.Pack[pk];
                for (int k = 0; k < p.Status.Length; k++)
                    p.Status[k] = k < statusCount ? Mathf.Clamp01(_sampleScratch.Status[k] / 255f) : 0f;

                // 只认显式完赛标志 t.Summited 且回放时间到达完赛时刻 (或采样帧状态本身已是 finished 但非 DNF 末段) 才判为 finished;
                // DNF/早退轨道到 TotalMs 后显示 dnf, 绝不拿 TotalMs 猜登顶
                long finishMs = t.TotalMs > 0 ? t.TotalMs : (long)_sampleScratch.TimeMs;
                bool reachedFinishTime = ElapsedMs >= finishMs || t.FrameCount == 0;
                if (t.Summited && (reachedFinishTime || _sampleScratch.State == 4))
                {
                    p.State = "finished";
                    p.TotalMs = finishMs;
                }
                else
                {
                    string st = LiveFrame.StateName(_sampleScratch.State);
                    // 非完赛轨道末帧定格后不再保持 "running" 误导 (否则两人都不再 active 时 race.Status 仍显示 running)
                    bool trackExhausted = !t.Summited && t.FrameCount > 0 && ElapsedMs >= finishMs;
                    if (trackExhausted && st == "running") p.State = "dnf";
                    else p.State = st;
                    p.TotalMs = null;
                }

                if (p.State == "running" || p.State == "countdown" || p.State == "loading") anyRunning = true;
            }
            _syntheticRace.Status = anyRunning ? "running" : "finished";
            _syntheticRace.StartAt = null;
            _syntheticRace.EndAt = null;
        }
        private readonly LiveState _sampleScratch = new LiveState();

        // 供右上角状态展示/外部读取两名选手展示快照 (非热路径)
        public List<HudRacer> GetHudRacers()
        {
            List<HudRacer> list = new List<HudRacer>();
            if (_pkg == null) return list;
            for (int i = 0; i < _pkg.Tracks.Count && i < 2; i++)
            {
                ReplayTrack t = _pkg.Tracks[i];
                LiveState s = t.SampleStateAt(ElapsedMs);
                bool finished = t.Summited && (s == null || ElapsedMs >= (t.TotalMs > 0 ? t.TotalMs : (long)s.TimeMs) || s.State == 4);
                list.Add(new HudRacer
                {
                    SteamId = t.SteamId,
                    Name = string.IsNullOrEmpty(t.PlayerName) ? (i == 0 ? "Player 1" : "Player 2") : t.PlayerName,
                    State = finished ? "finished" : (s != null ? LiveFrame.StateName(s.State) : "running"),
                    Progress = s != null ? s.ProgressFraction : 0f,
                    Live = s,
                    Finished = finished,
                    TotalMs = t.TotalMs,
                    Splits = t.Splits
                });
            }
            return list;
        }

        public sealed class HudRacer
        {
            public string SteamId = "";
            public string Name = "";
            public string State = "running";
            public float Progress;
            public LiveState Live;
            public bool Finished;
            public long TotalMs;
            public List<ReplaySplit> Splits;
        }

        private void HandleKeys()
        {
            if (ModalGuard.AnyOpen || LiveChatOverlay.TypingActive) return;

            if (Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.P)) TogglePause();
            if (Input.GetKeyDown(KeyCode.Tab)) SwitchFocus();
            if (Input.GetKeyDown(KeyCode.F)) ToggleAttach();
            if (Input.GetKeyDown(KeyCode.LeftArrow)) SeekRelative(-5000);
            if (Input.GetKeyDown(KeyCode.RightArrow)) SeekRelative(5000);
            if (Input.GetKeyDown(KeyCode.Period) || Input.GetKeyDown(KeyCode.Equals)) CycleSpeed(1);
            if (Input.GetKeyDown(KeyCode.Comma) || Input.GetKeyDown(KeyCode.Minus)) CycleSpeed(-1);

            // 与观战一致: Input.GetAxis("Mouse ScrollWheel") * Step (15m), 滚轮单位交给 Unity 原生缩放步长
            if (_attached && !IsPointerOverBar())
            {
                float scroll = Input.GetAxis("Mouse ScrollWheel");
                if (Mathf.Abs(scroll) > 0.001f)
                {
                    SpectatorFollowZoom.Offset = _followDistance;
                    SpectatorFollowZoom.Scroll(scroll);
                    _followDistance = SpectatorFollowZoom.Offset;
                }
            }

            bool rightHeld = Input.GetMouseButton(1);
            // 第一人称自动跟视角时屏蔽自由环视 (按住右键环视除外); 非第一人称按住右键环视
            bool fpLocked = _attached && _followDistance < 0.05f && SpectatorFollowZoom.FirstPersonLookEnabled && !rightHeld;
            if (!fpLocked)
            {
                float mx = Input.GetAxisRaw("Mouse X");
                float my = Input.GetAxisRaw("Mouse Y");
                _camYaw += mx * 2.2f;
                _camPitch = Mathf.Clamp(_camPitch - my * 2.2f, -89f, 89f);
            }

            // 鼠标自由光标: 与观战一致 (附着在零视距且 FP 视角开启且未按右键时锁视角, 其余可自由点底部控制条)
            if (_attached && !fpLocked && !_attachedMouseLook)
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            else
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }

            if (!_attached)
            {
                float yawRot = Input.GetKey(KeyCode.Q) ? -90f * Time.unscaledDeltaTime : (Input.GetKey(KeyCode.E) ? 90f * Time.unscaledDeltaTime : 0f);
                _camYaw += yawRot;
            }
        }

        private bool _attachedMouseLook { get { return _attached && (Input.GetMouseButton(1) || (_followDistance >= 0.05f && Input.GetMouseButton(2))); } }

        private static bool IsPointerOverBar()
        {
            RectTransform bar = ReplayHudOverlay.BarRect;
            return bar != null && bar.gameObject.activeInHierarchy
                && RectTransformUtility.RectangleContainsScreenPoint(bar, Input.mousePosition, null);
        }

        public void TogglePause()
        {
            if (_paused && _elapsedMs >= _lengthMs) SeekTo(0);
            _paused = !_paused;
        }

        public void SeekTo(long ms)
        {
            long clamped = Math.Max(0L, Math.Min(_lengthMs, ms));
            _elapsedMs = clamped;
            _fpAnchorReady = false;
            AdvanceWorldTo((uint)clamped, true);
        }

        public void SeekRelative(long deltaMs) => SeekTo(ElapsedMs + deltaMs);

        public void CycleSpeed(int dir) => _speedIndex = Mathf.Clamp(_speedIndex + dir, 0, Speeds.Length - 1);

        public void SetSpeedIndex(int idx) => _speedIndex = Mathf.Clamp(idx, 0, Speeds.Length - 1);

        public void SwitchFocus()
        {
            if (_actors.Count <= 1) return;
            _focusIndex = (_focusIndex + 1) % _actors.Count;
            _followDistance = SpectatorFollowZoom.DefaultOffset;
            SpectatorFollowZoom.Offset = _followDistance;
            _attached = true;
            _fpAnchorReady = false;
            RefreshAllBodyVisibility();
        }

        public void ToggleAttach()
        {
            _attached = !_attached;
            _fpAnchorReady = false;
            if (_attached)
            {
                _followDistance = SpectatorFollowZoom.DefaultOffset;
                SpectatorFollowZoom.Offset = _followDistance;
            }
            RefreshAllBodyVisibility();
        }

        public void SetFollowDistance(float d)
        {
            _followDistance = Mathf.Clamp(d, SpectatorFollowZoom.MinOffset, SpectatorFollowZoom.MaxOffset);
            RefreshAllBodyVisibility();
        }

        public void ToggleShowAllWorld() => _showAllWorld = !_showAllWorld;
        public bool ShowAllWorld => _showAllWorld;

        public float WorldSimDeltaSeconds
        {
            get { return _paused ? 0f : Time.deltaTime * Speeds[_speedIndex]; }
        }

        internal void SetWorldSimClockForSeek(float seconds)
        {
            _worldSimClockSec = seconds;
            SpectatorWorldView.ReplayElapsedSeconds = seconds;
        }

        private void UpdateActors()
        {
            for (int i = 0; i < _actors.Count; i++)
            {
                GhostActor a = _actors[i];
                if (a.Model == null) continue;
                if (!a.Track.TrySampleInto(ElapsedMs, a.SampleBuf)) continue;
                LiveState s = a.SampleBuf;

                a.CurrentYawDeg = s.LookKnown ? s.LookYawDegrees : a.CurrentYawDeg;
                a.CurrentPitchDeg = s.LookPitchDegrees;
                a.CurrentPose = a.PoseCache.Sample(a.Track, ElapsedMs);

                Transform root = a.Model.Root.transform;
                root.position = s.Position + a.ModelOffset;
                root.rotation = Quaternion.Euler(0f, a.CurrentYawDeg, 0f);

                if (a.Model.Animator != null)
                {
                    float spd = PlaybackRate;
                    if (!Mathf.Approximately(a.Model.Animator.speed, spd)) a.Model.Animator.speed = spd;
                    if (Mathf.Abs(s.TimeMs - a.LastAnimAppliedMs) >= 50f || a.LastAnimAppliedMs < 0f)
                    {
                        a.LastAnimAppliedMs = s.TimeMs;
                        DecodeAnimInto(s.Anim, a.AnimBuf);
                        GhostAnimParams.ApplyTo(a.Model.Animator, a.AnimBuf);
                    }
                }

                UpdateHeldItem(a, s);
                UpdateBodyVisibilityFor(a, i == _focusIndex && _attached);
            }
        }

        private static void DecodeAnimInto(byte[] src, float[] dst)
        {
            if (src == null || src.Length < 11 || dst == null || dst.Length < 14) return;
            dst[0] = (sbyte)src[0] / 127f;
            dst[1] = (sbyte)src[1] / 127f;
            dst[2] = (short)(src[2] | (src[3] << 8)) / 256f;
            dst[3] = (short)(src[4] | (src[5] << 8)) / 256f;
            dst[4] = (short)(src[6] | (src[7] << 8)) / 64f;
            dst[5] = (short)(src[8] | (src[9] << 8)) / 64f;
            byte bits = src[10];
            for (int i = 0; i < 8; i++) dst[6 + i] = (bits & (1 << i)) != 0 ? 1f : 0f;
        }

        private void ApplyPosesLate()
        {
            for (int i = 0; i < _actors.Count; i++)
            {
                GhostActor a = _actors[i];
                LiveState s = a.SampleBuf;
                if (a.Model == null) continue;
                if (a.PoseRig != null && a.CurrentPose != null)
                {
                    try { GhostPose.Apply(a.PoseRig, a.CurrentPose, s.Position); } catch { }
                }

                if (a.HeldItemObj != null && a.HeldPrefab != null && a.Model.Arms != null)
                {
                    Vector3 holdOff = s.HoldKnown ? s.HoldOffset : Vector3.zero;
                    GhostItemHold.Apply(a.Model.Arms, a.HeldItemObj.transform, a.HeldPrefab,
                        a.CurrentYawDeg, s.LookPitchDegrees, GhostItemHold.LookScale(),
                        s.HoldKnown ? (Vector3?)holdOff : null);
                }
            }
        }

        private void UpdateHeldItem(GhostActor a, LiveState s)
        {
            if (s.Item == a.ShownItemId) return;
            a.ShownItemId = s.Item;
            a.HeldPrefab = null;
            if (a.HeldItemObj != null) { Destroy(a.HeldItemObj); a.HeldItemObj = null; }
            if (s.Item != ushort.MaxValue)
            {
                Item prefab = GhostItemTrack.ResolvePrefab(s.Item);
                if (prefab != null && a.Model != null)
                {
                    GameObject go = GhostItemTrack.CreateVisual(prefab, a.Model.RealLook ? null : a.Model.Material);
                    if (go != null)
                    {
                        a.HeldItemObj = go;
                        a.HeldPrefab = prefab;
                        go.transform.SetParent(a.Model.Root.transform, false);
                        go.transform.localScale = Vector3.one;
                    }
                }
            }
            a.BodyVisDirty = true; // 重建骨骼渲染器缓存以排除手持道具子树
        }

        private static readonly int VertexGhostId = Shader.PropertyToID("_VertexGhost");
        private static readonly List<Renderer> ScratchRenderers = new List<Renderer>();

        private void RefreshAllBodyVisibility()
        {
            for (int i = 0; i < _actors.Count; i++) UpdateBodyVisibilityFor(_actors[i], i == _focusIndex && _attached, true);
        }

        private void RestoreAllActorVisibility()
        {
            for (int i = 0; i < _actors.Count; i++)
            {
                GhostActor a = _actors[i];
                if (a.Model != null) SetGhostBodyOnly(a, false);
            }
        }

        private void UpdateBodyVisibilityFor(GhostActor a, bool isFocus, bool force = false)
        {
            if (a == null || a.Model == null) return;
            // 与观战一致: 视距 < 1.4m 隐藏头身/帽饰保留手脚与手持物
            bool nearFirstPerson = isFocus && _followDistance < 1.4f;
            if (!force && !a.BodyVisDirty && a.IsBodyHidden == nearFirstPerson) return;
            SetGhostBodyOnly(a, nearFirstPerson);
            a.IsBodyHidden = nearFirstPerson;
            a.BodyVisDirty = false;
        }

        private static void SetGhostBodyOnly(GhostActor actor, bool bodyOnly)
        {
            GhostModel model = actor.Model;
            if (model == null || model.Root == null) return;

            // 只处理模型自身网格渲染器, 跳过手持道具 GameObject 子树 (防止把第一人称手持物也关掉)
            ScratchRenderers.Clear();
            model.Root.GetComponentsInChildren(false, ScratchRenderers);
            for (int i = 0; i < ScratchRenderers.Count; i++)
            {
                Renderer r = ScratchRenderers[i];
                if (r == null) continue;
                if (actor.HeldItemObj != null && r.transform.IsChildOf(actor.HeldItemObj.transform)) continue;

                Material[] mats = r.sharedMaterials;
                bool supportsVertexGhost = false;
                for (int m = 0; m < mats.Length; m++)
                    if (mats[m] != null && mats[m].HasProperty(VertexGhostId)) { supportsVertexGhost = true; break; }

                if (bodyOnly && supportsVertexGhost)
                {
                    r.enabled = true;
                    r.forceRenderingOff = false;
                    MaterialPropertyBlock mpb = new MaterialPropertyBlock();
                    mpb.SetFloat(VertexGhostId, 1f);
                    r.SetPropertyBlock(mpb);
                }
                else
                {
                    r.SetPropertyBlock(null);
                    r.enabled = !bodyOnly;
                    r.forceRenderingOff = false;
                }
            }
            ScratchRenderers.Clear();
        }

        private void AdvanceWorldTo(uint targetMs, bool seekRebuild)
        {
            if (_worldSchedule.Count == 0) return;

            if (targetMs < _lastWorldCursorMs || seekRebuild)
            {
                SetWorldSimClockForSeek(targetMs / 1000f);
                SpectatorWorldView.ReplayModeActive = true;
                ClearWorldDataOnly();
                ApplyWorldSnapshotUpTo(targetMs);
                _lastWorldCursorMs = targetMs;
                _worldCursor = 0;
                while (_worldCursor < _worldSchedule.Count && _worldSchedule[_worldCursor].Ms <= targetMs) _worldCursor++;
                return;
            }

            while (_worldCursor < _worldSchedule.Count && _worldSchedule[_worldCursor].Ms <= targetMs)
            {
                SpectatorWorldView.OnWorldFrame(_worldSchedule[_worldCursor].Frame);
                _worldCursor++;
            }
            _lastWorldCursorMs = targetMs;
        }

        private static void ClearWorldDataOnly()
        {
            SpectatorWorldView.OnWorldFrame(new byte[] { SpectatorWorldProtocol.Magic, SpectatorWorldProtocol.MsgClear, 0 });
            SpectatorWorldView.OnWorldFrame(new byte[] { SpectatorWorldProtocol.Magic, SpectatorWorldProtocol.MsgClear, 1 });
        }

        private void ApplyWorldSnapshotUpTo(uint targetMs)
        {
            _snapshotScratch.Clear();
            for (int i = 0; i < _worldSchedule.Count; i++)
            {
                ScheduledWorld w = _worldSchedule[i];
                if (w.Ms > targetMs) break;
                byte[] f = w.Frame;
                if (f == null || f.Length < 3) continue;
                byte type = f[1];
                byte slot = f[2];

                if (type == SpectatorWorldProtocol.MsgClear)
                {
                    _deleteScratch.Clear();
                    foreach (ulong k in _snapshotScratch.Keys)
                        if ((byte)(k >> 56) == slot) _deleteScratch.Add(k);
                    for (int d = 0; d < _deleteScratch.Count; d++) _snapshotScratch.Remove(_deleteScratch[d]);
                    _deleteScratch.Clear();
                }
                else if (type == SpectatorWorldProtocol.MsgRemove && f.Length >= 5)
                {
                    int count = f[3] | (f[4] << 8);
                    int pos = 5;
                    for (int r = 0; r < count && pos + 3 <= f.Length; r++, pos += 3)
                    {
                        uint key = (uint)(f[pos] | (f[pos + 1] << 8) | (f[pos + 2] << 16));
                        _snapshotScratch.Remove(((ulong)slot << 56) | key);
                    }
                }
                else if (type == SpectatorWorldProtocol.MsgUpsert && f.Length >= 5)
                {
                    int count = f[3] | (f[4] << 8);
                    int pos = 5;
                    for (int r = 0; r < count && pos + 2 <= f.Length; r++)
                    {
                        int len = f[pos] | (f[pos + 1] << 8);
                        pos += 2;
                        if (len < 3 || pos + len > f.Length) break;
                        uint key = SpectatorWorldProtocol.KeyOfId(f[pos], (ushort)(f[pos + 1] | (f[pos + 2] << 8)));
                        byte[] oneRec = new byte[len + 7];
                        oneRec[0] = SpectatorWorldProtocol.Magic;
                        oneRec[1] = SpectatorWorldProtocol.MsgUpsert;
                        oneRec[2] = slot;
                        oneRec[3] = 1; oneRec[4] = 0;
                        oneRec[5] = (byte)(len & 0xFF); oneRec[6] = (byte)((len >> 8) & 0xFF);
                        Buffer.BlockCopy(f, pos, oneRec, 7, len);
                        _snapshotScratch[((ulong)slot << 56) | key] = oneRec;
                        pos += len;
                    }
                }
            }

            foreach (KeyValuePair<ulong, byte[]> kv in _snapshotScratch)
                SpectatorWorldView.OnWorldFrame(kv.Value);
        }

        private void UpdateSegments()
        {
            if (_segments == null) return;
            try
            {
                _segmentPriority.Clear();
                for (int i = 0; i < _actors.Count; i++)
                    if (_actors[i].SampleBuf != null) _segmentPriority.Add(_actors[i].SampleBuf.Flags >> 4);
                _segments.Update(_segmentPriority, _hazards);
                _hazards.Suppress();
            }
            catch { }
        }

        private void DriveCamera()
        {
            if (_rig == null) return;

            GhostActor focus = (_focusIndex >= 0 && _focusIndex < _actors.Count) ? _actors[_focusIndex] : null;
            if (_attached && focus != null)
            {
                Vector3 basePos = GetHeadOrEyePosition(focus);
                bool isZeroDistance = _followDistance < 0.05f;
                bool fpFollow = isZeroDistance && SpectatorFollowZoom.FirstPersonLookEnabled && !Input.GetMouseButton(1);

                if (fpFollow)
                {
                    float targetYaw = focus.CurrentYawDeg;
                    float targetPitch = Mathf.Clamp(-focus.CurrentPitchDeg, -89f, 89f);
                    if (!_fpAnchorReady || _fpAnchorSlot != _focusIndex)
                    {
                        _fpYaw = targetYaw;
                        _fpPitch = targetPitch;
                        _fpAnchorSlot = _focusIndex;
                        _fpAnchorReady = true;
                    }
                    float dt = Mathf.Max(0.001f, Time.unscaledDeltaTime);
                    float k = 1f - Mathf.Exp(-dt * 22f);
                    _fpYaw = Mathf.LerpAngle(_fpYaw, targetYaw, k);
                    _fpPitch = Mathf.Lerp(_fpPitch, targetPitch, k);
                    _camYaw = _fpYaw;
                    _camPitch = _fpPitch;
                }

                Quaternion rot = Quaternion.Euler(_camPitch, _camYaw, 0f);
                _rig.rotation = rot;
                _rig.position = basePos + rot * new Vector3(0f, 0f, -_followDistance);
                return;
            }

            _fpAnchorReady = false;
            _rig.rotation = Quaternion.Euler(_camPitch, _camYaw, 0f);
            Vector3 dir = Vector3.zero;
            if (Input.GetKey(KeyCode.W)) dir += _rig.forward;
            if (Input.GetKey(KeyCode.S)) dir -= _rig.forward;
            if (Input.GetKey(KeyCode.D)) dir += _rig.right;
            if (Input.GetKey(KeyCode.A)) dir -= _rig.right;
            if (Input.GetKey(KeyCode.Space)) dir += Vector3.up;
            if (Input.GetKey(KeyCode.LeftControl)) dir -= Vector3.up;
            float speed = Input.GetKey(KeyCode.LeftShift) ? 90f : 25f;
            _rig.position += dir.normalized * (speed * Time.unscaledDeltaTime);
        }

        private Vector3 GetHeadOrEyePosition(GhostActor a)
        {
            try
            {
                if (a.Model != null && a.Model.Arms != null && a.Model.Arms.Head != null)
                    return a.Model.Arms.Head.position + Vector3.up * 0.05f;
            }
            catch { }
            return a.SampleBuf.Position + Vector3.up * 1.6f;
        }

        private readonly List<Renderer> _parkedRenderers = new List<Renderer>();
        private float _nextParkClearAt;

        private void ParkLocalCharacter()
        {
            Character c = Character.localCharacter;
            if (c == null) return;
            try
            {
                c.refs.ragdoll.ToggleKinematic(true);
                _parkedRenderers.Clear();
                foreach (Renderer r in c.GetComponentsInChildren<Renderer>(true))
                {
                    if (!r.forceRenderingOff) { r.forceRenderingOff = true; _parkedRenderers.Add(r); }
                }
            }
            catch { }
        }

        private void KeepLocalCharacterParked()
        {
            if (Time.unscaledTime < _nextParkClearAt) return;
            _nextParkClearAt = Time.unscaledTime + 1f;
            Character c = Character.localCharacter;
            if (c == null) return;
            try { c.refs.afflictions.ClearAllStatus(false, false); } catch { }
        }

        private static FieldInfo _pauseMenuField;

        private void ClosePauseMenuIfOpen()
        {
            try
            {
                GUIManager gui = GUIManager.instance;
                if (gui == null) return;
                if (_pauseMenuField == null) _pauseMenuField = AccessTools.Field(typeof(GUIManager), "pauseMenu");
                GameObject pm = _pauseMenuField != null ? _pauseMenuField.GetValue(gui) as GameObject : null;
                if (pm != null && pm.activeSelf) pm.SetActive(false);
            }
            catch { }
        }

        public void StopAndExit(bool leaveToMenu)
        {
            bool wasActiveOrPreparing = _running || _preparing;
            _running = false;
            _preparing = false;
            _sessionToken++;
            StopAllCoroutines();

            // 先清掉 synthetic RaceInfo 再触发任何退房/回菜单逻辑, 绝不向真实原房号 POST /leave
            RestoreSyntheticRaceSlot();
            RestoreAllActorVisibility();

            try { SpectatorWorldView.ReplayModeActive = false; SpectatorWorldView.ShowAllPlacementsOverride = null; SpectatorWorldView.ClearAll(); } catch { }
            try { _segments?.Restore(); _hazards?.Restore(); } catch { }
            _segments = null; _hazards = null;

            if (_camMovement != null)
            {
                _camMovement.enabled = _camWasEnabled;
                _camMovement = null;
                _rig = null;
            }

            try
            {
                foreach (Renderer r in _parkedRenderers) if (r != null) r.forceRenderingOff = false;
            }
            catch { }
            _parkedRenderers.Clear();

            DestroyActors();

            try
            {
                RaceInputLock.ForceUnlock("PCSR replay end");
                RankedRunGate.Disarm();
                RankedGameLauncher.ClearForcedLevel();
                RunConfigService.ResetToRankedDefaults();
                SeedService.Instance?.ClearOverrideSeed();
                SpectatorFollowZoom.Reset();
                SpectatorSplitLedger.Reset();
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            catch { }

            ReplayHudOverlay.ClearInstance();
            _pkg = null;
            _syntheticRace = null;
            _syntheticRunners.Clear();

            if (leaveToMenu && wasActiveOrPreparing)
            {
                try
                {
                    // 先离开离线 Photon 房间再回主菜单, 避免离线房残留导致后续无法正常匹配
                    MatchTeardownService.Initialize();
                    MatchTeardownService.ReturnToMainMenu(false);
                }
                catch { try { Player.LeaveCurrentGame(); } catch { } }
            }
        }

        private void DestroyActors()
        {
            foreach (GhostActor a in _actors)
            {
                if (a.HeldItemObj != null) { Destroy(a.HeldItemObj); a.HeldItemObj = null; }
                if (a.Model != null) GhostModelFactory.Destroy(a.Model);
            }
            _actors.Clear();
        }

        private void OnDestroy()
        {
            if (_running || _preparing) StopAndExit(false);
        }
    }
}
