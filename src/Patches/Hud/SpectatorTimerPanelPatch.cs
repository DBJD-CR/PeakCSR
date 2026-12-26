using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using PeakCSR.Practice;
using RankedPeak.Live;
using RankedPeak.Localization;
using RankedPeak.Replay;
using RankedPeak.Seeds;
using RankedPeak.Services;
using RankedPeak.Timer;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Zorro.Core;

namespace PeakCSR
{
    // 观战分段真实记录器:
    // 1) 只记录真实观测到的篝火/协议分段, 绝不用加入时刻回填历史段
    // 2) 以段终点绝对进度点索引 (boundaryIndex / LastPointIdx) 为主键, 避免同名群系 key 互相覆盖
    // 3) 迟到进观战时向在跑选手请求 SPLIT_Q, 选手用 SPLIT_DUMP 回传已完成分段快照补全早期段
    internal static class SpectatorSplitLedger
    {
        private sealed class PlayerTrack
        {
            public int LastPointReached = -2;
            public string RoomCode = "";
            // key: 段终点绝对进度点索引 (或 NADIR 特殊边界), value: 该段完成时的累计毫秒
            public readonly Dictionary<int, long> ByBoundary = new Dictionary<int, long>();
            public long NadirEnterMs;
            public long PeakMs;
            public bool InNadir;
        }

        public sealed class WatchSegment
        {
            public string Key;
            public int FirstPointIdx;
            public int LastPointIdx;
            public bool IsNadir;
            public bool IsFinal;
            public bool IsPointEnd;
        }

        private static readonly Dictionary<string, PlayerTrack> Tracks = new Dictionary<string, PlayerTrack>(StringComparer.Ordinal);
        private static MapRouteGeometry _geo;
        private static List<WatchSegment> _segCache;
        private static int _segCacheScene = -1;
        private static int _segCacheRoute = int.MinValue;
        private static int _segCacheLevel = int.MinValue;
        private static bool _segCacheNadir;
        private static float _nextPollAt;
        private static bool _hooked;

        private static float _nextQueryAt = -1f;
        private static float _queryWindowStart = -1f;
        private static int _queryCountInWindow;
        private static float _nextDumpReplyAt;

        public static void EnsureHooked()
        {
            if (_hooked) return;
            RankedPeak.Live.RaceLiveConnection.ChatEntryReceived += OnChatEntry;
            _hooked = true;
        }

        public static void Unhook()
        {
            if (!_hooked) return;
            RankedPeak.Live.RaceLiveConnection.ChatEntryReceived -= OnChatEntry;
            _hooked = false;
        }

        public static void Reset()
        {
            Tracks.Clear();
            _segCache = null;
            _segCacheScene = -1;
            _nextQueryAt = -1f;
            _queryWindowStart = -1f;
            _queryCountInWindow = 0;
        }

        private static PlayerTrack TrackFor(string steamId, string roomCode)
        {
            PlayerTrack tr;
            if (!Tracks.TryGetValue(steamId, out tr) || tr == null)
            {
                tr = new PlayerTrack();
                Tracks[steamId] = tr;
            }
            if (!string.Equals(tr.RoomCode, roomCode, StringComparison.Ordinal))
            {
                tr.RoomCode = roomCode ?? "";
                tr.ByBoundary.Clear();
                tr.LastPointReached = -2;
                tr.NadirEnterMs = 0L;
                tr.PeakMs = 0L;
                tr.InNadir = false;
            }
            return tr;
        }

        private static bool IsNadirRace(RaceInfo race)
        {
            if (race == null || race.Route > 0) return false;
            bool nadir = race.Ascent >= SprintRoutePool.NadirRequiredAscent;
            try { if (Ascents.shouldRequireNadir) nadir = true; } catch { }
            return nadir;
        }

        private static void OnChatEntry(RankedPeak.Live.ChatEntry entry)
        {
            try
            {
                if (entry == null || string.IsNullOrEmpty(entry.Body)) return;
                if (!entry.Body.StartsWith(PcsrProtocol.PacketPrefix, StringComparison.Ordinal)) return;
                RaceInfo race = RaceService.Instance != null ? RaceService.Instance.CurrentRace : null;
                if (race == null || string.IsNullOrEmpty(entry.SteamId)) return;
                if (!RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs)) return;
                string code = race.InviteCode ?? "";

                // 选手侧: 收到观战端分段补全请求时, 回传本机已完成的非终段篝火分段
                if (entry.Body.StartsWith(PcsrProtocol.PacketPrefix + "SPLIT_Q", StringComparison.Ordinal))
                {
                    if (!entry.Mine && !PcsrLiveRaceGate.IsWatchingOthers()) ReplySplitDump();
                    return;
                }

                if (!PcsrProtocol.TryDecode(entry.Body, out PcsrPacket p)) return;
                PlayerTrack tr = TrackFor(entry.SteamId, code);

                if (p.Kind == PcsrPacketKind.Split && p.HasSplit)
                {
                    string key = PcsrProtocol.SanitizeSegmentKey(p.SplitKey);
                    if (!string.Equals(key, "NADIR", StringComparison.Ordinal))
                    {
                        PutBoundary(tr, p.SplitIndex, p.SplitMs);
                    }
                }
                else if (p.Kind == PcsrPacketKind.SplitDump && p.SplitDumpPayload != null)
                {
                    string[] items = p.SplitDumpPayload.Split(',');
                    for (int i = 0; i < items.Length; i++)
                    {
                        string s = items[i];
                        if (string.IsNullOrEmpty(s)) continue;
                        int colon = s.IndexOf(':');
                        if (colon <= 0) continue;
                        if (int.TryParse(s.Substring(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
                            && long.TryParse(s.Substring(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ms))
                        {
                            if (idx >= 0 && ms > 0) PutBoundary(tr, idx, ms);
                        }
                    }
                }
                else if (p.Kind == PcsrPacketKind.NadirEnter && p.HasNadirMs)
                {
                    tr.InNadir = true;
                    if (tr.NadirEnterMs <= 0) tr.NadirEnterMs = p.NadirMs;
                    List<WatchSegment> segs = GetWatchSegments(race);
                    for (int i = 0; i < segs.Count; i++)
                    {
                        if (!segs[i].IsNadir && segs[i].IsFinal)
                        {
                            PutBoundary(tr, segs[i].LastPointIdx, p.NadirMs);
                        }
                    }
                }
                else if (p.Kind == PcsrPacketKind.Peak && p.HasPeakMs)
                {
                    tr.PeakMs = p.PeakMs;
                    if (p.EnteredNadir) tr.InNadir = true;
                }
            }
            catch { }
        }

        private static void PutBoundary(PlayerTrack tr, int boundaryIdx, long ms)
        {
            if (tr == null || boundaryIdx < 0 || ms <= 0) return;
            long existing;
            // 首次精确边沿优先; 同源补发允许覆盖
            if (!tr.ByBoundary.TryGetValue(boundaryIdx, out existing) || existing <= 0 || ms < existing)
            {
                tr.ByBoundary[boundaryIdx] = ms;
            }
            else
            {
                tr.ByBoundary[boundaryIdx] = ms;
            }
        }

        private static void ReplySplitDump()
        {
            if (Time.unscaledTime < _nextDumpReplyAt) return;
            _nextDumpReplyAt = Time.unscaledTime + 2f;

            RaceLiveConnection conn = RaceLiveConnection.Instance;
            if (conn == null || !conn.IsConnected) return;

            string steamId = PcsrLiveRaceGate.SelfSteamId;
            if (string.IsNullOrEmpty(steamId)) return;

            List<SplitEntry> entries = CollectLocalEntries(steamId);
            if (entries == null || entries.Count == 0) return;

            List<WatchSegment> segs = GetWatchSegments(PcsrLiveRaceGate.CurrentRace);
            string body = BuildCompactEntries(entries, segs);
            if (string.IsNullOrEmpty(body)) return;
            conn.SendChat(PcsrProtocol.EncodeSplitDump(body));

            long nadirMs = 0;
            MatchCoordinator mc = MatchCoordinator.Instance;
            MatchSession session = mc != null ? mc.CurrentSession : null;
            if (session != null && session.NadirEntryMs > 0) nadirMs = session.NadirEntryMs;
            if (nadirMs > 0) conn.SendChat(PcsrProtocol.EncodeNadirEnter(nadirMs));
        }

        private static string BuildCompactEntries(List<SplitEntry> entries, List<WatchSegment> segs)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder(160);
            for (int i = 0; i < entries.Count; i++)
            {
                SplitEntry e = entries[i];
                if (e.ElapsedMs <= 0 || e.AbsoluteIndex < 0 || e.Estimated) continue;
                if (string.Equals(e.Key, "NADIR", StringComparison.Ordinal)) continue;
                bool isFinalNonNadir = false;
                for (int j = 0; j < segs.Count; j++)
                {
                    if (segs[j].LastPointIdx == e.AbsoluteIndex && segs[j].IsFinal && !segs[j].IsNadir)
                    {
                        isFinalNonNadir = true;
                        break;
                    }
                }
                if (isFinalNonNadir) continue;
                if (sb.Length > 0) sb.Append(',');
                sb.Append(e.AbsoluteIndex.ToString(CultureInfo.InvariantCulture))
                  .Append(':').Append(e.ElapsedMs.ToString(CultureInfo.InvariantCulture));
                if (sb.Length > 170) break;
            }
            return sb.ToString();
        }

        private static List<SplitEntry> CollectLocalEntries(string steamId)
        {
            MatchCoordinator mc = MatchCoordinator.Instance;
            MatchSession session = mc != null ? mc.CurrentSession : null;
            if (session != null && session.Splits != null)
            {
                List<SplitEntry> list = session.Splits.Export(steamId);
                if (list != null && list.Count > 0) return list;
            }

            List<SplitEntry> fallback = new List<SplitEntry>();
            RaceTimer rt = RaceTimer.Instance;
            if (rt != null && (rt.State == TimerState.Running || rt.State == TimerState.Finished) && rt.Splits != null)
            {
                MountainProgressHandler h = MountainProgressHandler.Instance;
                for (int i = 0; i < rt.Splits.Count && i < 16; i++)
                {
                    var rec = rt.Splits[i];
                    if (rec.ElapsedMs <= 0) continue;
                    int idx = i;
                    if (h != null && h.progressPoints != null && i < h.progressPoints.Length) idx = i;
                    fallback.Add(new SplitEntry { Key = rec.SegmentName, ElapsedMs = rec.ElapsedMs, AbsoluteIndex = idx, Estimated = false });
                }
            }
            return fallback;
        }

        private static void TickSplitQuery(RaceInfo race)
        {
            if (!PcsrLiveRaceGate.IsWatchingOthers()) return;
            if (Time.unscaledTime < _nextQueryAt) return;
            if (_queryWindowStart < 0f || Time.unscaledTime - _queryWindowStart > 30f)
            {
                _queryWindowStart = Time.unscaledTime;
                _queryCountInWindow = 0;
            }
            if (_queryCountInWindow >= 5) { _nextQueryAt = Time.unscaledTime + 30f; return; }

            _nextQueryAt = Time.unscaledTime + 5f;
            _queryCountInWindow++;
            try { RaceLiveConnection.Instance?.SendChat(PcsrProtocol.EncodeSplitQuery()); } catch { }
        }

        // 主线程低频轮询: 合并 Live 流进度点位置、本机会话台账与服务端完赛状态
        public static void Tick()
        {
            EnsureHooked();
            if (Time.unscaledTime < _nextPollAt) return;
            _nextPollAt = Time.unscaledTime + 0.2f;

            RaceService rs = RaceService.Instance;
            if (rs == null) return;
            RaceInfo race = rs.CurrentRace;
            if (race == null || race.Participants == null) return;
            if (!string.Equals(race.Status, "running", StringComparison.Ordinal)
                && !string.Equals(race.Status, "countdown", StringComparison.Ordinal)) return;

            string code = race.InviteCode ?? "";
            bool nadirRace = IsNadirRace(race);
            List<WatchSegment> segs = GetWatchSegments(race);

            for (int i = 0; i < race.Participants.Count; i++)
            {
                RaceParticipant p = race.Participants[i];
                if (p == null || p.IsSpectator || p.Removed || string.IsNullOrEmpty(p.SteamId)) continue;
                PlayerTrack tr = TrackFor(p.SteamId, code);

                if (p.State == "finished" && p.TotalMs.HasValue && p.TotalMs.Value > 0)
                {
                    if (tr.PeakMs <= 0) tr.PeakMs = p.TotalMs.Value;
                    if (nadirRace) tr.InNadir = true;
                }

                // 本机相关会话 (自己在跑 / 跑完留下观战) 直接读取本地精确分段台账
                MergeLocalSessionSplits(p, tr, segs);

                long liveMs = p.LiveTimeMs.GetValueOrDefault();
                if (liveMs <= 0) continue;
                int pointIdx = Mathf.Max(0, p.Flags >> 4);
                ObserveProgressPoint(tr, pointIdx, p.Progress, liveMs, segs);
            }

            TickSplitQuery(race);
        }

        private static void MergeLocalSessionSplits(RaceParticipant p, PlayerTrack tr, List<WatchSegment> segs)
        {
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                MatchSession session = mc != null ? mc.CurrentSession : null;
                if (session != null && session.Splits != null && !string.IsNullOrEmpty(p.SteamId))
                {
                    bool relevant = string.Equals(session.OpponentSteamId, p.SteamId, StringComparison.Ordinal)
                        || PcsrLiveRaceGate.IsSelf(p);
                    if (relevant)
                    {
                        List<SplitEntry> list = session.Splits.Export(p.SteamId);
                        for (int i = 0; i < list.Count; i++)
                        {
                            SplitEntry e = list[i];
                            if (e.ElapsedMs <= 0 || e.AbsoluteIndex < 0 || e.Estimated) continue;
                            if (string.Equals(e.Key, "NADIR", StringComparison.Ordinal)) continue;
                            if (!tr.ByBoundary.ContainsKey(e.AbsoluteIndex)) tr.ByBoundary[e.AbsoluteIndex] = e.ElapsedMs;
                        }
                    }
                    if (PcsrLiveRaceGate.IsSelf(p) && session.NadirEntryMs > 0 && tr.NadirEnterMs <= 0)
                    {
                        tr.NadirEnterMs = session.NadirEntryMs;
                        tr.InNadir = true;
                    }
                }

                if (PcsrLiveRaceGate.IsSelf(p) && session != null && session.SelfPeakMs > 0 && tr.PeakMs <= 0)
                {
                    tr.PeakMs = session.SelfPeakMs;
                }
            }
            catch { }
        }

        // Flags >> 4 是 maxProgressPointReached (已进入的进度点索引), 到达 N 代表完成第 N-1 段
        private static void ObserveProgressPoint(PlayerTrack tr, int pointIdx, float progress01, long timeMs, List<WatchSegment> segs)
        {
            if (tr == null || timeMs <= 0) return;
            // 首次观测只记基线绝不写时刻: 中途进观战时绝不用加入时刻回填已走过的段
            if (tr.LastPointReached < -1)
            {
                tr.LastPointReached = pointIdx;
                return;
            }
            int prev = tr.LastPointReached;
            if (pointIdx <= prev) { tr.LastPointReached = Math.Max(prev, pointIdx); return; }

            // 只记录单步前进 (真实顺序点篝火边沿); 一次跨多段一律不补时刻
            if (pointIdx == prev + 1 && pointIdx >= 1)
            {
                int completedIdx = pointIdx - 1;
                if (!tr.ByBoundary.ContainsKey(completedIdx))
                {
                    tr.ByBoundary[completedIdx] = timeMs;
                }
            }
            tr.LastPointReached = pointIdx;
        }

        public static long? GetNadirEntryMs(string steamId)
        {
            PlayerTrack tr;
            if (steamId != null && Tracks.TryGetValue(steamId, out tr) && tr.NadirEnterMs > 0) return tr.NadirEnterMs;
            return null;
        }

        public static bool IsInNadir(string steamId)
        {
            PlayerTrack tr;
            return steamId != null && Tracks.TryGetValue(steamId, out tr) && tr.InNadir;
        }

        public static long? GetPeakMs(string steamId)
        {
            PlayerTrack tr;
            if (steamId != null && Tracks.TryGetValue(steamId, out tr) && tr.PeakMs > 0) return tr.PeakMs;
            return null;
        }

        public static long? GetBoundaryMs(string steamId, int boundaryIdx)
        {
            PlayerTrack tr;
            if (string.IsNullOrEmpty(steamId) || boundaryIdx < 0 || !Tracks.TryGetValue(steamId, out tr)) return null;
            long ms;
            return tr.ByBoundary.TryGetValue(boundaryIdx, out ms) && ms > 0 ? (long?)ms : null;
        }

        public static bool HasLiveClock(RaceParticipant p)
        {
            if (p == null) return false;
            RaceService rs = RaceService.Instance;
            if (PcsrLiveRaceGate.IsSelf(p) && rs != null && !rs.IsSpectator)
            {
                RaceTimer rt = RaceTimer.Instance;
                if (rt != null && (rt.State == TimerState.Running || rt.State == TimerState.Finished)) return true;
            }
            return p.LiveTimeMs.HasValue && p.LiveTimeMs.Value > 0;
        }

        public static long ClockMsOf(RaceParticipant p)
        {
            if (p == null) return 0;
            if (p.State == "finished" && p.TotalMs.HasValue && p.TotalMs.Value > 0) return p.TotalMs.Value;
            RaceService rs = RaceService.Instance;
            if (PcsrLiveRaceGate.IsSelf(p) && rs != null && !rs.IsSpectator)
            {
                RaceTimer rt = RaceTimer.Instance;
                if (rt != null) return rt.CurrentElapsedMs;
            }
            return p.LiveTimeMs.GetValueOrDefault();
        }

        // 构建与选手本机 BuildRouteSegments 完全一致的段序列
        public static List<WatchSegment> GetWatchSegments(RaceInfo race)
        {
            int scene = SceneManager.GetActiveScene().handle;
            int route = race != null ? race.Route : 0;
            int level = race != null ? race.LevelIndex : -1;
            bool nadirRace = IsNadirRace(race);
            if (_segCache != null && _segCacheScene == scene && _segCacheRoute == route
                && _segCacheLevel == level && _segCacheNadir == nadirRace)
            {
                return _segCache;
            }

            List<WatchSegment> result = new List<WatchSegment>();
            try
            {
                if (_geo == null) _geo = new MapRouteGeometry(delegate { return RaceService.Instance != null ? RaceService.Instance.CurrentRace : null; });
                ProgressPointInfo[] pts = _geo.GetProgressPoints();
                if (pts != null && pts.Length >= 2)
                {
                    int start = 0, end = -1;
                    if (!_geo.TryResolveRouteSpanFor(route, out start, out end))
                    {
                        start = 0;
                        end = pts.Length - 1;
                    }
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
                    List<BiomeSegment> built = BiomeSegmenter.Build(input, start, end, null, nadirRace);
                    for (int i = 0; i < built.Count; i++)
                    {
                        BiomeSegment b = built[i];
                        result.Add(new WatchSegment
                        {
                            Key = b.Key,
                            FirstPointIdx = b.FirstPointIdx,
                            LastPointIdx = b.LastPointIdx,
                            IsNadir = string.Equals(b.Key, "NADIR", StringComparison.Ordinal),
                            IsFinal = b.IsFinal,
                            IsPointEnd = !string.Equals(b.Key, "NADIR", StringComparison.Ordinal)
                        });
                    }
                }
            }
            catch { }

            if (result.Count == 0)
            {
                string[] fallback = RouteSegmentKeys(race).ToArray();
                for (int i = 0; i < fallback.Length; i++)
                {
                    bool isN = string.Equals(fallback[i], "NADIR", StringComparison.Ordinal);
                    result.Add(new WatchSegment { Key = fallback[i], FirstPointIdx = i, LastPointIdx = i, IsNadir = isN, IsFinal = i == fallback.Length - 1, IsPointEnd = !isN });
                }
            }

            _segCache = result;
            _segCacheScene = scene;
            _segCacheRoute = route;
            _segCacheLevel = level;
            _segCacheNadir = nadirRace;
            return result;
        }

        private static List<string> RouteSegmentKeys(RaceInfo race)
        {
            List<string> keys = new List<string>();
            MountainProgressHandler h = MountainProgressHandler.Instance;
            if (h != null && h.progressPoints != null)
            {
                string prev = "";
                for (int i = 0; i < h.progressPoints.Length; i++)
                {
                    var p = h.progressPoints[i];
                    if (p == null) continue;
                    string k = SplitCapturePatch.ResolveCaptureKey(p.title);
                    if (string.IsNullOrEmpty(k) || string.Equals(k, "PEAK", StringComparison.Ordinal)) continue;
                    if (string.Equals(k, prev, StringComparison.Ordinal)) continue;
                    keys.Add(k);
                    prev = k;
                }
            }
            if (keys.Count == 0) keys.Add("SHORE");
            bool nadirRace = IsNadirRace(race);
            if (nadirRace && !keys.Contains("NADIR")) keys.Add("NADIR");
            return keys;
        }

        // 某段累计用时 (非 NADIR 段取边界记录, 终段非天底取完赛用时)
        public static long? ResolveSegmentCum(string sid, WatchSegment seg, RaceParticipant runner)
        {
            if (seg.IsNadir)
            {
                long? pk = GetPeakMs(sid);
                if (pk.HasValue && pk.Value > 0) return pk;
                if (runner != null && runner.State == "finished" && runner.TotalMs.HasValue && runner.TotalMs.Value > 0)
                    return runner.TotalMs.Value;
                if (IsInNadir(sid) || (runner != null && runner.Progress >= 0.995f))
                    return ClockMsOf(runner);
                return null;
            }

            long? t = GetBoundaryMs(sid, seg.LastPointIdx);
            if (t.HasValue) return t;
            if (seg.IsFinal)
            {
                long? pk = GetPeakMs(sid);
                if (pk.HasValue) return pk;
                if (runner != null && runner.State == "finished" && runner.TotalMs.HasValue && runner.TotalMs.Value > 0)
                    return runner.TotalMs.Value;
            }
            return null;
        }

        public static bool IsSegmentEntered(string sid, WatchSegment seg, RaceParticipant runner)
        {
            if (ResolveSegmentCum(sid, seg, runner).HasValue) return true;
            if (seg.IsNadir) return IsInNadir(sid);
            if (runner == null) return false;
            // 选手进度点已经越过该段末点 (即使历史时刻缺失, 也说明此段已走过)
            int pointReached = Mathf.Max(0, runner.Flags >> 4);
            return pointReached > seg.LastPointIdx;
        }

        // 全场最干净分段累计最佳 (供 RANKED 同款分段对比; 绝不用被污染的 LiveSplitTrack)
        public static long? BestCumFor(int boundaryIdx, bool isNadir, string sid, RaceParticipant runner)
        {
            long best = long.MaxValue;
            foreach (KeyValuePair<string, PlayerTrack> kv in Tracks)
            {
                if (isNadir)
                {
                    if (kv.Value.PeakMs > 0 && kv.Value.PeakMs < best) best = kv.Value.PeakMs;
                }
                else if (kv.Value.ByBoundary.TryGetValue(boundaryIdx, out long ms) && ms > 0 && ms < best)
                {
                    best = ms;
                }
            }
            if (isNadir)
            {
                long? selfPk = GetPeakMs(sid);
                if (selfPk.HasValue && selfPk.Value < best) best = selfPk.Value;
            }
            return best < long.MaxValue ? (long?)best : null;
        }
    }

    public sealed class SpectatorSplitLedgerDriver : MonoBehaviour
    {
        private const float SpectateFinishGraceSeconds = 30f;
        private float _staleWatchSince = -1f;
        private float _nextWatchCheckAt;
        private bool _autoLeaving;

        private void OnDestroy()
        {
            SpectatorSplitLedger.Unhook();
        }

        private void Update()
        {
            try { SpectatorSplitLedger.Tick(); } catch { }

            if (Time.unscaledTime < _nextWatchCheckAt) return;
            _nextWatchCheckAt = Time.unscaledTime + 2f;
            TickStaleSpectatorCleanup();
        }

        private void TickStaleSpectatorCleanup()
        {
            try
            {
                if (_autoLeaving || !PcsrLiveRaceGate.IsWatchingOthers())
                {
                    _staleWatchSince = -1f;
                    return;
                }
                if (MatchTeardownService.AutoReturnRequested)
                {
                    _staleWatchSince = -1f;
                    return;
                }

                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                bool stale = race == null || string.Equals(race.Status, "finished", StringComparison.Ordinal)
                    || !PcsrLiveRaceGate.IsEffectivelyWatchingLiveRace();

                if (!stale)
                {
                    _staleWatchSince = -1f;
                    return;
                }

                float now = Time.realtimeSinceStartup;
                if (_staleWatchSince < 0f)
                {
                    _staleWatchSince = now;
                    PcsrLog.LogInfo("[PeakCSR] 观战对局已结束 (status=" + (race != null ? race.Status : "null")
                        + "), 将在 " + SpectateFinishGraceSeconds.ToString(CultureInfo.InvariantCulture)
                        + " 秒宽限期后自动退房回主菜单。");
                    return;
                }

                if (now - _staleWatchSince < SpectateFinishGraceSeconds) return;

                _autoLeaving = true;
                _staleWatchSince = -1f;
                PcsrLog.LogInfo("[PeakCSR] 观战结算宽限期结束，自动退出残留观战并返回主菜单。");

                try { RaceService.Instance?.LeaveRace(); } catch { }
                MatchTeardownService.Initialize();
                MatchTeardownService.ReturnToMainMenu(false);
            }
            catch (Exception ex)
            {
                _autoLeaving = false;
                if (DiagOnce.First("spectator.stale.watchdog"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战收尾看门狗异常: " + DiagOnce.Describe(ex, "spectator.stale.watchdog"));
                }
            }
        }
    }

    internal static class SpectatorTimerHelper
    {
        private static PropertyInfo _clockToggleProp;
        private static bool _clockPropSearched;
        private static int _lastCleanFrame = -1;
        private static bool _clockShowOwn;

        public static void Forget()
        {
            _lastCleanFrame = -1;
            _clockShowOwn = false;
        }

        public static void CleanLocalTimerIfPureSpectator(bool force)
        {
            RaceService rs = RaceService.Instance;
            if (rs == null || !rs.IsSpectator) return;
            if (!force && _lastCleanFrame == Time.frameCount) return;
            _lastCleanFrame = Time.frameCount;

            RaceTimer rt = RaceTimer.Instance;
            if (rt == null) return;
            if (rt.State != TimerState.Armed && rt.State != TimerState.Idle)
            {
                try { rt.Arm(); } catch { }
            }
        }

        public static void ResetLedgerAndTimer()
        {
            SpectatorSplitLedger.Reset();
            Forget();
        }

        public static bool ShouldOverride(NativeTimerPanel panel)
        {
            if (panel == null || NativeTimerPanel.PreviewMode) return false;
            if (ReplayService.Active) return false;
            RaceService rs = RaceService.Instance;
            if (rs == null) return false;
            if (!rs.IsSpectator && !PcsrLiveRaceGate.IsWatchingOthers()) return false;
            return PcsrLiveRaceGate.IsPcsrRoom();
        }

        public static RaceParticipant ResolveTarget(SpectatorService spec, RaceInfo race)
        {
            if (race == null || race.Runners == null) return null;
            string followId = spec != null && spec.Active ? spec.FollowSteamId : null;
            var runners = new List<RaceParticipant>(race.Runners);
            if (!string.IsNullOrEmpty(followId))
            {
                for (int i = 0; i < runners.Count; i++)
                {
                    RaceParticipant r = runners[i];
                    if (r != null && r.SteamId == followId) return r;
                }
            }

            RaceParticipant best = null;
            for (int i = 0; i < runners.Count; i++)
            {
                RaceParticipant r = runners[i];
                if (r == null || r.IsSpectator || r.Removed || PcsrLiveRaceGate.IsSelf(r)) continue;
                if (r.State == "dnf" || r.State == "disconnected") continue;
                if (best == null) { best = r; continue; }
                bool rActive = r.State != "finished";
                bool bActive = best.State != "finished";
                if (rActive && !bActive) { best = r; continue; }
                if (rActive == bActive && r.Progress > best.Progress) best = r;
            }
            return best;
        }

        public static KeyCode ClockKey()
        {
            try
            {
                if (!_clockPropSearched)
                {
                    _clockPropSearched = true;
                    _clockToggleProp = AccessTools.Property(typeof(RankedPeak.Plugin), "ClockToggleKey");
                }
                if (_clockToggleProp != null && _clockToggleProp.GetValue(null, null) is ConfigEntry<KeyCode> ce)
                {
                    return ce.Value;
                }
            }
            catch { }
            return KeyCode.C;
        }

        public static bool ShouldShowOwn(RaceParticipant target, bool hasLiveTarget)
        {
            RaceTimer rt = RaceTimer.Instance;
            if (rt == null || target == null || !hasLiveTarget)
            {
                _clockShowOwn = false;
                return false;
            }

            bool hasOwnRun = rt.State == TimerState.Running
                || (rt.State == TimerState.Finished && rt.LastRunRecord != null);
            if (!hasOwnRun)
            {
                _clockShowOwn = false;
                return false;
            }

            KeyCode key = ClockKey();
            if ((int)key != 0 && !ModalGuard.HotkeysSuppressed && Input.GetKeyDown(key))
            {
                _clockShowOwn = !_clockShowOwn;
            }
            return _clockShowOwn;
        }

        public static string FormatTime(long ms)
        {
            bool neg = ms < 0;
            TimeSpan ts = TimeSpan.FromMilliseconds(neg ? -ms : ms);
            string sign = neg ? "-" : "";
            return $"{sign}{(int)ts.TotalMinutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}";
        }

        public static string FormatDelta(long deltaMs)
        {
            return ((double)deltaMs / 1000.0).ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture);
        }

        public static List<string> RouteSegmentKeys(RaceInfo race)
        {
            List<SpectatorSplitLedger.WatchSegment> segs = SpectatorSplitLedger.GetWatchSegments(race);
            List<string> keys = new List<string>(segs.Count);
            for (int i = 0; i < segs.Count; i++) keys.Add(segs[i].Key);
            return keys;
        }

        public static string LabelForKey(string key)
        {
            bool zh = CsrLoc.Current == CsrLanguage.ZhCn;
            if (string.Equals(key, "NADIR", StringComparison.OrdinalIgnoreCase)) return PcsrBiomes.Label(10, zh);
            int idx = PcsrBiomes.IndexOfEnglish(key);
            if (idx >= 0) return PcsrBiomes.Label(idx, zh);
            string loc = BiomeSegmenter.LocalizeKey(key);
            return string.IsNullOrEmpty(loc) ? (key ?? "") : loc;
        }

        public static string AliasName(RaceParticipant target)
        {
            if (target == null) return "-";
            try
            {
                string raw = target.PlayerName ?? "-";
                string masked = HudAlias.MaskText(raw, RaceService.Instance != null ? RaceService.Instance.CurrentRace : null);
                return string.IsNullOrEmpty(masked) ? raw : masked;
            }
            catch
            {
                return target.PlayerName ?? "-";
            }
        }

        public static PcsrPlaystyle ResolvePlaystyle(RaceInfo race)
        {
            try
            {
                if (race != null && RoomMagicCodec.IsCurrentCsrMagicMs(race.AutoEndMs))
                {
                    RoomMagicCodec.ParseMagicAutoEndMs(race.AutoEndMs, out _, out _, out _, out PcsrPlaystyle ps);
                    return Playstyles.Clamp(ps);
                }
            }
            catch { }
            try
            {
                if (PracticeRunFlag.IsActive) return Playstyles.Clamp(PracticeRunFlag.Playstyle);
                MatchCoordinator mc = MatchCoordinator.Instance;
                MatchSession s = mc != null ? mc.CurrentSession : null;
                if (s != null) return Playstyles.Clamp(s.Playstyle);
                if (mc != null) return Playstyles.Clamp(mc.PreferredPlaystyle);
            }
            catch { }
            return PcsrPlaystyle.Standard;
        }
    }

    [HarmonyPatch(typeof(SpectatorService), "BeginAsSpectator")]
    public static class SpectatorBeginTimerCleanPatch
    {
        public static void Prefix()
        {
            if (PcsrLiveRaceGate.IsPcsrRoom())
            {
                SpectatorTimerHelper.CleanLocalTimerIfPureSpectator(true);
            }
        }
    }

    [HarmonyPatch(typeof(RaceService), "StopRace")]
    public static class RaceStopSplitLedgerResetPatch
    {
        public static void Postfix()
        {
            SpectatorTimerHelper.ResetLedgerAndTimer();
        }
    }

    [HarmonyPatch(typeof(LiveSplitTrack), "Observe")]
    public static class LiveSplitTrackSpectatorGuardPatch
    {
        public static bool Prefix()
        {
            RaceService rs = RaceService.Instance;
            return !(rs != null && rs.IsSpectator && PcsrLiveRaceGate.IsPcsrRoom());
        }
    }

    [HarmonyPatch(typeof(NativeTimerPanel), "RefreshContent")]
    [HarmonyPriority(450)]
    public static class SpectatorTimerContentPatch
    {
        private const float PanelWidth = 456f;
        private const float ContentW = 432f;
        private const float RowH = 25f;
        private const int MaxExtraRows = 16;
        private const float ColSegW = 104f;
        private const float ColNetX = 110f, ColNetW = 82f;
        private const float ColSegDeltaX = 196f, ColSegDeltaW = 68f;
        private const float ColCumX = 268f, ColCumW = 82f;
        private const float ColCumDeltaX = 354f, ColCumDeltaW = 68f;

        private static AccessTools.FieldRef<NativeTimerPanel, RaceTimer> _timer;
        private static AccessTools.FieldRef<NativeTimerPanel, TextMeshProUGUI> _titleLabel;
        private static AccessTools.FieldRef<NativeTimerPanel, TextMeshProUGUI> _metaLabel;
        private static AccessTools.FieldRef<NativeTimerPanel, TextMeshProUGUI> _timeLabel;
        private static AccessTools.FieldRef<NativeTimerPanel, TextMeshProUGUI> _comparisonLabel;
        private static AccessTools.FieldRef<NativeTimerPanel, TextMeshProUGUI> _sobLabel;
        private static AccessTools.FieldRef<NativeTimerPanel, TextMeshProUGUI> _statusLabel;
        private static AccessTools.FieldRef<NativeTimerPanel, RectTransform> _panel;

        private static FieldInfo _fSplitRows;
        private static bool _ready;

        private sealed class RowRefs
        {
            public GameObject RootGo;
            public RectTransform Root;
            public TextMeshProUGUI Name;
            public TextMeshProUGUI Net;
            public TextMeshProUGUI Cmp;
            public TextMeshProUGUI Cum;
            public TextMeshProUGUI CumDelta;
        }

        private sealed class PanelCache
        {
            public readonly List<RowRefs> Rows = new List<RowRefs>();
            public GameObject HeaderGo;
            public TextMeshProUGUI Header;
            public readonly List<TextMeshProUGUI> HeaderCols = new List<TextMeshProUGUI>();
        }

        private static readonly Dictionary<int, PanelCache> Caches = new Dictionary<int, PanelCache>();

        private static void EnsureRefs()
        {
            if (_ready) return;
            _timer = AccessTools.FieldRefAccess<NativeTimerPanel, RaceTimer>("_timer");
            _titleLabel = AccessTools.FieldRefAccess<NativeTimerPanel, TextMeshProUGUI>("_titleLabel");
            _metaLabel = AccessTools.FieldRefAccess<NativeTimerPanel, TextMeshProUGUI>("_metaLabel");
            _timeLabel = AccessTools.FieldRefAccess<NativeTimerPanel, TextMeshProUGUI>("_timeLabel");
            _comparisonLabel = AccessTools.FieldRefAccess<NativeTimerPanel, TextMeshProUGUI>("_comparisonLabel");
            _sobLabel = AccessTools.FieldRefAccess<NativeTimerPanel, TextMeshProUGUI>("_sobLabel");
            _statusLabel = AccessTools.FieldRefAccess<NativeTimerPanel, TextMeshProUGUI>("_statusLabel");
            _panel = AccessTools.FieldRefAccess<NativeTimerPanel, RectTransform>("_panel");
            _fSplitRows = AccessTools.Field(typeof(NativeTimerPanel), "_splitRows");
            _ready = true;
        }

        private static PanelCache GetCache(NativeTimerPanel inst, RectTransform panel, TextMeshProUGUI templateLabel)
        {
            int id = inst.GetInstanceID();
            PanelCache cache;
            if (!Caches.TryGetValue(id, out cache) || cache == null || (cache.Rows.Count > 0 && cache.Rows[0].Root == null))
            {
                Caches.Remove(id);
                cache = BuildCache(inst, panel, templateLabel);
                Caches[id] = cache;
            }
            return cache;
        }

        private static PanelCache BuildCache(NativeTimerPanel inst, RectTransform panel, TextMeshProUGUI templateLabel)
        {
            PanelCache cache = new PanelCache();

            // 原版自带 8 行: 复用并重命名语义 (Root, Name, Net, Cmp, Cum)
            List<object> rawList = new List<object>();
            if (_fSplitRows != null && _fSplitRows.GetValue(inst) is System.Collections.IList raw)
            {
                for (int i = 0; i < raw.Count; i++) if (raw[i] != null) rawList.Add(raw[i]);
            }
            for (int i = 0; i < rawList.Count; i++)
            {
                object o = rawList[i];
                Type t = o.GetType();
                RectTransform root = t.GetField("Root")?.GetValue(o) as RectTransform;
                TextMeshProUGUI name = t.GetField("Name")?.GetValue(o) as TextMeshProUGUI;
                TextMeshProUGUI net = t.GetField("Delta")?.GetValue(o) as TextMeshProUGUI;
                TextMeshProUGUI cum = t.GetField("Time")?.GetValue(o) as TextMeshProUGUI;
                if (root == null) continue;
                cache.Rows.Add(new RowRefs
                {
                    RootGo = root.gameObject,
                    Root = root,
                    Name = name,
                    Net = net,
                    Cmp = CreateCol(root, "SegDeltaCol_" + i, templateLabel, TextAlignmentOptions.MidlineRight),
                    Cum = cum,
                    CumDelta = CreateCol(root, "CumDeltaCol_" + i, templateLabel, TextAlignmentOptions.MidlineRight)
                });
            }

            // 额外扩到 16 行, 保证海岸到天底全路线无裁切
            while (cache.Rows.Count < MaxExtraRows)
            {
                int idx = cache.Rows.Count;
                Image bg = PeakWindowStyle.CreateSurface(panel, "PCSR_SplitExtra" + idx, Color.clear, 6);
                RectTransform root = bg.rectTransform;
                NativeUiFactory.Place(root, 8f, 0f, ContentW + 8f, RowH);
                TextMeshProUGUI name = CreateCol(root, "Name", templateLabel, TextAlignmentOptions.MidlineLeft);
                TextMeshProUGUI net = CreateCol(root, "Net", templateLabel, TextAlignmentOptions.MidlineRight);
                TextMeshProUGUI cmp = CreateCol(root, "Cmp", templateLabel, TextAlignmentOptions.MidlineRight);
                TextMeshProUGUI cum = CreateCol(root, "Cum", templateLabel, TextAlignmentOptions.MidlineRight);
                TextMeshProUGUI cumDelta = CreateCol(root, "CumDelta", templateLabel, TextAlignmentOptions.MidlineRight);
                root.gameObject.SetActive(false);
                cache.Rows.Add(new RowRefs { RootGo = root.gameObject, Root = root, Name = name, Net = net, Cmp = cmp, Cum = cum, CumDelta = cumDelta });
            }

            GameObject hdrGo = new GameObject("PCSR_SplitHeader", typeof(RectTransform));
            hdrGo.transform.SetParent(panel, false);
            cache.HeaderGo = hdrGo;
            cache.Header = CreateCol((RectTransform)hdrGo.transform, "SegCol", templateLabel, TextAlignmentOptions.MidlineLeft);
            cache.HeaderCols.Add(CreateCol((RectTransform)hdrGo.transform, "NetCol", templateLabel, TextAlignmentOptions.MidlineRight));
            cache.HeaderCols.Add(CreateCol((RectTransform)hdrGo.transform, "SegDeltaCol", templateLabel, TextAlignmentOptions.MidlineRight));
            cache.HeaderCols.Add(CreateCol((RectTransform)hdrGo.transform, "CumCol", templateLabel, TextAlignmentOptions.MidlineRight));
            cache.HeaderCols.Add(CreateCol((RectTransform)hdrGo.transform, "CumDeltaCol", templateLabel, TextAlignmentOptions.MidlineRight));

            return cache;
        }

        private static TextMeshProUGUI CreateCol(Transform parent, string name, TextMeshProUGUI template, TextAlignmentOptions align)
        {
            TextMeshProUGUI txt = NativeUiFactory.CreateLabel(parent, name, "", 12.5f, new Color(0.62f, 0.66f, 0.72f), false, align, false);
            txt.textWrappingMode = TextWrappingModes.NoWrap;
            txt.overflowMode = TextOverflowModes.Overflow;
            if (template != null && template.font != null) txt.font = template.font;
            return txt;
        }

        public static void Postfix(NativeTimerPanel __instance)
        {
            try
            {
                if (!SpectatorTimerHelper.ShouldOverride(__instance)) return;
                EnsureRefs();

                RaceService rs = RaceService.Instance;
                RaceInfo race = rs != null ? rs.CurrentRace : null;
                RaceTimer timer = _timer(__instance);
                if (timer == null) return;

                if (rs != null && rs.IsSpectator)
                {
                    SpectatorTimerHelper.CleanLocalTimerIfPureSpectator(false);
                }

                TextMeshProUGUI title = _titleLabel(__instance);
                TextMeshProUGUI meta = _metaLabel(__instance);
                TextMeshProUGUI timeLabel = _timeLabel(__instance);
                TextMeshProUGUI comparison = _comparisonLabel(__instance);
                TextMeshProUGUI sob = _sobLabel(__instance);
                TextMeshProUGUI status = _statusLabel(__instance);

                Color accent = new Color(0.45f, 0.72f, 1f);
                Color muted = new Color(0.62f, 0.66f, 0.72f);
                Color textPrimary = new Color(0.94f, 0.95f, 0.97f);
                Color gold = new Color(1f, 0.82f, 0.25f);
                Color ahead = new Color(0.35f, 0.85f, 0.45f);
                Color behind = new Color(0.94f, 0.42f, 0.38f);

                PanelCache cache = GetCache(__instance, _panel(__instance), title != null ? title : meta);

                if (title != null)
                {
                    title.textWrappingMode = TextWrappingModes.NoWrap;
                    title.fontSize = 17f;
                    title.text = "PEAK RANKED  <color=#" + ColorUtility.ToHtmlStringRGB(muted) + ">" + (race != null ? race.InviteCode : "") + "</color>\n<color=#" + ColorUtility.ToHtmlStringRGB(accent) + ">PeakCSR</color> <size=85%>" + Plugin.PluginVersion + "</size>";
                    NativeUiFactory.Place((RectTransform)title.transform, 12f, 12f, ContentW, 46f);
                }

                RaceParticipant target = SpectatorTimerHelper.ResolveTarget(SpectatorService.Instance, race);
                bool hasLiveTarget = SpectatorSplitLedger.HasLiveClock(target);
                bool showOwn = SpectatorTimerHelper.ShouldShowOwn(target, hasLiveTarget);

                int seedVal = ResolveSeed(race);
                int ascentVal = race != null ? race.Ascent : timer.CurrentAscentLevel;
                int levelIdx = race != null ? race.LevelIndex : timer.CurrentLevelIndex;
                int routeIdx = race != null ? race.Route : timer.CurrentRouteIndex;
                PcsrPlaystyle playstyle = SpectatorTimerHelper.ResolvePlaystyle(race);

                string seedText = seedVal >= 0 ? seedVal.ToString(CultureInfo.InvariantCulture) : "-";
                string mapLabel = RouteSignatureLabel(race, levelIdx, routeIdx);
                string psTag = playstyle == PcsrPlaystyle.PureBody
                    ? (" · <color=#FFCC40>" + CsrLoc.T("playstyle.purebody") + "</color>")
                    : (" · <color=#9AA4B2>" + CsrLoc.T("profile.pb.mode.standard") + "</color>");
                string line1 = Loc.T("hud.meta.seed", seedText) + " · " + MatchNaming.GetAscentShortName(ascentVal) + " · " + mapLabel + psTag;

                string line2;
                if (target == null)
                {
                    line2 = "<color=#" + ColorUtility.ToHtmlStringRGB(muted) + ">" + Loc.T("hud.watching", "-") + "</color>";
                }
                else if (showOwn)
                {
                    string tip = Loc.T("hud.clock.switchLive", SafeKeyText(), SpectatorTimerHelper.AliasName(target));
                    line2 = "<color=#" + ColorUtility.ToHtmlStringRGB(gold) + ">" + Loc.T("hud.clock.own") + "</color>   <color=#" + ColorUtility.ToHtmlStringRGB(muted) + ">" + tip + "</color>";
                }
                else
                {
                    line2 = "<color=#" + ColorUtility.ToHtmlStringRGB(accent) + ">" + Loc.T("hud.watching", SpectatorTimerHelper.AliasName(target)) + "</color>";
                    if (timer.State == TimerState.Running)
                    {
                        line2 += "   <color=#" + ColorUtility.ToHtmlStringRGB(muted) + ">" + Loc.T("hud.clock.switchOwn", SafeKeyText()) + "</color>";
                    }
                }
                if (meta != null)
                {
                    meta.fontSize = 13f;
                    meta.textWrappingMode = TextWrappingModes.NoWrap;
                    meta.text = line1 + "\n" + line2;
                    NativeUiFactory.Place((RectTransform)meta.transform, 12f, 62f, ContentW, 44f);
                }

                float y = 110f;
                if (cache.HeaderGo != null)
                {
                    cache.HeaderGo.SetActive(true);
                    NativeUiFactory.Place((RectTransform)cache.HeaderGo.transform, 14f, y, ContentW, 20f);
                    PlaceCol(cache.Header, 4f, ColSegW);
                    PlaceCol(cache.HeaderCols[0], ColNetX, ColNetW);
                    PlaceCol(cache.HeaderCols[1], ColSegDeltaX, ColSegDeltaW);
                    PlaceCol(cache.HeaderCols[2], ColCumX, ColCumW);
                    PlaceCol(cache.HeaderCols[4], ColCumDeltaX, ColCumDeltaW);
                    if (cache.Header != null) { cache.Header.fontSize = 11.5f; cache.Header.color = muted; cache.Header.text = CsrLoc.T("spectator.timer.col_seg"); }
                    string[] hdrTexts =
                    {
                        CsrLoc.T("spectator.timer.col_net"),
                        CsrLoc.T("spectator.timer.col_seg_delta"),
                        CsrLoc.T("spectator.timer.col_cum"),
                        CsrLoc.T("spectator.timer.col_cum_delta")
                    };
                    for (int i = 0; i < hdrTexts.Length && i < cache.HeaderCols.Count; i++)
                    {
                        TextMeshProUGUI hc = cache.HeaderCols[i];
                        if (hc == null) continue;
                        hc.fontSize = 11.5f;
                        hc.color = muted;
                        hc.text = hdrTexts[i];
                    }
                    y += 21f;
                }

                if (showOwn)
                {
                    y = DrawOwnSplits(cache.Rows, timer, y, accent, muted, textPrimary);
                    if (timeLabel != null)
                    {
                        timeLabel.text = "<mspace=0.58em>" + SpectatorTimerHelper.FormatTime(timer.CurrentElapsedMs);
                        timeLabel.color = textPrimary;
                    }
                }
                else
                {
                    y = DrawWatchedSplits(cache.Rows, target, y, accent, muted, textPrimary, gold, ahead, behind);
                    if (timeLabel != null)
                    {
                        long ms = SpectatorSplitLedger.ClockMsOf(target);
                        timeLabel.text = "<size=36%><color=#" + ColorUtility.ToHtmlStringRGB(accent) + ">" + Loc.T("hud.clock.live") + "</color></size> <mspace=0.58em>"
                            + (hasLiveTarget && ms > 0 ? SpectatorTimerHelper.FormatTime(ms) : "--:--.---");
                        timeLabel.color = accent;
                    }
                }

                if (timeLabel != null)
                {
                    timeLabel.fontSize = 40f;
                    NativeUiFactory.Place((RectTransform)timeLabel.transform, 12f, y, ContentW, 56f);
                    y += 56f;
                }

                if (showOwn) DrawOwnFooter(timer, y, comparison, sob, status);
                else DrawWatchedFooter(race, target, y, comparison, sob, status);
                y += 40f;

                RectTransform panel = _panel(__instance);
                if (panel != null) panel.sizeDelta = new Vector2(PanelWidth, y + 14f);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("timer.spectator.content"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战计时卡补丁异常: " + DiagOnce.Describe(ex, "timer.spectator.content"));
                }
            }
        }

        private static void PlaceCol(TextMeshProUGUI t, float x, float w)
        {
            if (t != null) NativeUiFactory.Place((RectTransform)t.transform, x, 0f, w, RowH);
        }

        private static void HideRows(List<RowRefs> rows)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i] != null && rows[i].RootGo != null) rows[i].RootGo.SetActive(false);
            }
        }

        private static RaceParticipant ResolveOpponent(RaceInfo race, RaceParticipant target)
        {
            if (race == null || race.Runners == null) return null;
            RaceParticipant best = null;
            foreach (RaceParticipant r in race.Runners)
            {
                if (r == null || r.IsSpectator || r.Removed || string.IsNullOrEmpty(r.SteamId)) continue;
                if (target != null && r.SteamId == target.SteamId) continue;
                if (best == null || r.Progress > best.Progress) best = r;
            }
            return best;
        }

        private static void BuildDeltaCell(TextMeshProUGUI label, float x, float w, bool hasVal, long deltaMs,
            Color ahead, Color behind, Color muted)
        {
            if (label == null) return;
            PlaceCol(label, x, w);
            label.fontSize = 12.5f;
            if (!hasVal)
            {
                label.text = "--";
                label.color = muted;
                return;
            }
            label.text = "<mspace=0.58em>" + SpectatorTimerHelper.FormatDelta(deltaMs);
            label.color = deltaMs < 0 ? ahead : (deltaMs > 0 ? behind : muted);
        }

        private static float DrawWatchedSplits(List<RowRefs> rows, RaceParticipant runner, float y,
            Color accent, Color muted, Color textPrimary, Color gold, Color ahead, Color behind)
        {
            HideRows(rows);
            RaceInfo race = RaceService.Instance != null ? RaceService.Instance.CurrentRace : null;
            List<SpectatorSplitLedger.WatchSegment> segs = SpectatorSplitLedger.GetWatchSegments(race);
            int count = segs.Count;
            string sid = runner != null ? runner.SteamId : null;
            RaceParticipant opponent = ResolveOpponent(race, runner);
            string oppSid = opponent != null ? opponent.SteamId : null;

            long[] cum = new long[count];
            bool[] entered = new bool[count];
            long[] oppCum = new long[count];
            for (int i = 0; i < count; i++)
            {
                long? oc = SpectatorSplitLedger.ResolveSegmentCum(oppSid, segs[i], opponent);
                if (oc.HasValue && oc.Value > 0) oppCum[i] = oc.Value;
            }
            int lastShown = -1;
            for (int i = 0; i < count; i++)
            {
                long? c = SpectatorSplitLedger.ResolveSegmentCum(sid, segs[i], runner);
                if (c.HasValue && c.Value > 0)
                {
                    cum[i] = c.Value;
                    entered[i] = true;
                    lastShown = i;
                }
                else if (SpectatorSplitLedger.IsSegmentEntered(sid, segs[i], runner))
                {
                    // 已走过但缺精确时刻: 若后续段已完成则保留占位行, 绝不回填当前时刻
                    entered[i] = true;
                }
            }

            // 末尾展示行取"最后一个已知累计段"与"选手当前正在爬的段"的较大者: 从开局起海岸段名就可见
            int lastCumIdx = -1;
            for (int i = 0; i < count; i++) if (cum[i] > 0) lastCumIdx = i;
            if (lastShown < lastCumIdx) lastShown = lastCumIdx;

            int currentSegIdx = 0;
            if (runner != null)
            {
                int pointReached = Mathf.Max(0, runner.Flags >> 4);
                for (int i = 0; i < count; i++)
                {
                    if (segs[i].IsNadir)
                    {
                        if (SpectatorSplitLedger.IsInNadir(sid)) currentSegIdx = i;
                        continue;
                    }
                    if (pointReached >= segs[i].FirstPointIdx && pointReached <= segs[i].LastPointIdx) { currentSegIdx = i; break; }
                    if (pointReached > segs[i].LastPointIdx) currentSegIdx = Math.Min(i + 1, count - 1);
                }
                // 终点非天底段不依赖 Flags 越界跳到 NADIR 占位
                if (currentSegIdx >= count) currentSegIdx = count - 1;
            }
            if (currentSegIdx > lastShown) lastShown = currentSegIdx;
            if (lastShown < 0 || count == 0) return y;
            int drawCount = Math.Min(lastShown + 1, rows.Count);

            for (int i = 0; i < drawCount; i++)
            {
                RowRefs r = rows[i];
                if (r == null || r.RootGo == null) continue;
                r.RootGo.SetActive(true);
                NativeUiFactory.Place(r.Root, 8f, y, ContentW + 8f, RowH);
                y += RowH;

                SpectatorSplitLedger.WatchSegment seg = segs[i];
                bool isNadir = seg.IsNadir;
                long tMs = cum[i];

                if (r.Name != null)
                {
                    PlaceCol(r.Name, 4f, ColSegW);
                    r.Name.fontSize = 13f;
                    r.Name.text = SpectatorTimerHelper.LabelForKey(seg.Key);
                    r.Name.color = isNadir ? accent : textPrimary;
                }

                // 单段净用时: 第 1 段起点即开赛; 其余必须紧邻前段累计已知, 否则一律 -- (绝不拿累计顶替)
                bool hasNet = false;
                long netMs = 0;
                if (tMs > 0)
                {
                    if (i == 0) { hasNet = true; netMs = tMs; }
                    else if (cum[i - 1] > 0 && tMs >= cum[i - 1]) { hasNet = true; netMs = tMs - cum[i - 1]; }
                }

                // NADIR 正在爬且入口时刻已知: 展示实时净段用时, 累计列仍显示截至目前的实时用时
                if (isNadir && (tMs <= 0 || (SpectatorSplitLedger.GetPeakMs(sid) == null)))
                {
                    long? entryMs = SpectatorSplitLedger.GetNadirEntryMs(sid);
                    long clock = SpectatorSplitLedger.ClockMsOf(runner);
                    if (entryMs.HasValue && clock >= entryMs.Value)
                    {
                        hasNet = true;
                        netMs = clock - entryMs.Value;
                        tMs = clock;
                    }
                }

                // 对手单段净用时 (与自身同口径计算, 供单段差值对比)
                bool oppHasNet = false;
                long oppNetMs = 0;
                long oCum = oppCum[i];
                if (oCum > 0)
                {
                    if (i == 0) { oppHasNet = true; oppNetMs = oCum; }
                    else if (oppCum[i - 1] > 0 && oCum >= oppCum[i - 1]) { oppHasNet = true; oppNetMs = oCum - oppCum[i - 1]; }
                }
                if (isNadir && opponent != null && (oCum <= 0 || SpectatorSplitLedger.GetPeakMs(oppSid) == null))
                {
                    long? oppEntry = SpectatorSplitLedger.GetNadirEntryMs(oppSid);
                    long oppClock = SpectatorSplitLedger.ClockMsOf(opponent);
                    if (oppEntry.HasValue && oppClock >= oppEntry.Value)
                    {
                        oppHasNet = true;
                        oppNetMs = oppClock - oppEntry.Value;
                        oCum = oppClock;
                    }
                }

                if (r.Net != null)
                {
                    PlaceCol(r.Net, ColNetX, ColNetW);
                    r.Net.fontSize = 12.5f;
                    r.Net.text = hasNet ? "<mspace=0.58em>" + SpectatorTimerHelper.FormatTime(netMs) : "--";
                    r.Net.color = hasNet ? textPrimary : muted;
                }

                BuildDeltaCell(r.Cmp, ColSegDeltaX, ColSegDeltaW, hasNet && oppHasNet, netMs - oppNetMs, ahead, behind, muted);

                if (r.Cum != null)
                {
                    PlaceCol(r.Cum, ColCumX, ColCumW);
                    r.Cum.fontSize = 12.5f;
                    bool isLiveNadir = isNadir && SpectatorSplitLedger.GetPeakMs(sid) == null && entered[i];
                    r.Cum.text = tMs > 0 ? "<mspace=0.58em>" + SpectatorTimerHelper.FormatTime(tMs) : "--";
                    r.Cum.color = tMs <= 0 ? muted : (isLiveNadir ? accent : textPrimary);
                }

                BuildDeltaCell(r.CumDelta, ColCumDeltaX, ColCumDeltaW, tMs > 0 && oCum > 0, tMs - oCum, ahead, behind, muted);
            }
            return y + 6f;
        }

        private static void DrawWatchedFooter(RaceInfo race, RaceParticipant runner, float y,
            TextMeshProUGUI comparison, TextMeshProUGUI sob, TextMeshProUGUI status)
        {
            if (comparison != null)
            {
                comparison.gameObject.SetActive(true);
                int total = 0;
                int ahead = 0;
                if (race != null && race.Runners != null && runner != null)
                {
                    foreach (RaceParticipant r in race.Runners)
                    {
                        if (r == null || r.IsSpectator || r.Removed) continue;
                        total++;
                        if (r.SteamId != runner.SteamId && r.Progress > runner.Progress) ahead++;
                    }
                }
                comparison.text = Loc.T("hud.watching.place") + "<pos=62%>" + $"{(total > 0 ? ahead + 1 : 1)} / {Math.Max(total, 1)}";
                NativeUiFactory.Place((RectTransform)comparison.transform, 12f, y, ContentW, 20f);
            }
            if (sob != null)
            {
                sob.gameObject.SetActive(true);
                sob.text = Loc.T("hud.watching.progress") + "<pos=62%>" + RaceProgressPercentFormat.Format(runner != null ? runner.Progress : 0f);
                NativeUiFactory.Place((RectTransform)sob.transform, 12f, y + 20f, ContentW, 20f);
            }
            if (status != null) status.gameObject.SetActive(false);
        }

        private static float DrawOwnSplits(List<RowRefs> rows, RaceTimer timer, float y,
            Color accent, Color muted, Color textPrimary)
        {
            HideRows(rows);
            var list = timer.Splits;
            bool running = timer.State == TimerState.Running;
            int num = list.Count + (running ? 1 : 0);
            int draw = Math.Min(num, rows.Count);
            for (int i = 0; i < draw; i++)
            {
                RowRefs r = rows[i];
                if (r == null || r.RootGo == null) continue;
                r.RootGo.SetActive(true);
                NativeUiFactory.Place(r.Root, 8f, y, ContentW + 8f, RowH);
                y += RowH;
                PlaceCol(r.Name, 4f, ColSegW);
                PlaceCol(r.Net, ColNetX, ColNetW);
                PlaceCol(r.Cmp, ColSegDeltaX, ColSegDeltaW);
                PlaceCol(r.Cum, ColCumX, ColCumW);
                if (r.CumDelta != null)
                {
                    PlaceCol(r.CumDelta, ColCumDeltaX, ColCumDeltaW);
                    r.CumDelta.text = "";
                }

                if (running && i == list.Count)
                {
                    if (r.Name != null) { r.Name.fontSize = 13.5f; r.Name.text = "…"; r.Name.color = accent; }
                    if (r.Net != null) r.Net.text = "";
                    if (r.Cmp != null) r.Cmp.text = "";
                    if (r.Cum != null) r.Cum.text = "";
                    continue;
                }

                long prev = i > 0 ? list[i - 1].ElapsedMs : 0;
                if (r.Name != null) { r.Name.fontSize = 13.5f; r.Name.text = list[i].SegmentName; r.Name.color = textPrimary; }
                if (r.Net != null) { r.Net.fontSize = 12.5f; r.Net.text = "<mspace=0.58em>" + SpectatorTimerHelper.FormatTime(list[i].ElapsedMs - prev); r.Net.color = textPrimary; }
                if (r.Cmp != null) { r.Cmp.fontSize = 12.5f; r.Cmp.text = "--"; r.Cmp.color = muted; }
                if (r.Cum != null) { r.Cum.fontSize = 13.5f; r.Cum.text = "<mspace=0.58em>" + SpectatorTimerHelper.FormatTime(list[i].ElapsedMs); r.Cum.color = textPrimary; }
            }
            return y + 4f;
        }

        private static void DrawOwnFooter(RaceTimer timer, float y,
            TextMeshProUGUI comparison, TextMeshProUGUI sob, TextMeshProUGUI status)
        {
            if (comparison != null)
            {
                comparison.gameObject.SetActive(true);
                comparison.text = Loc.T("hud.compare") + "<pos=62%>-";
                NativeUiFactory.Place((RectTransform)comparison.transform, 12f, y, ContentW, 20f);
            }
            if (sob != null)
            {
                sob.gameObject.SetActive(true);
                sob.text = Loc.T("hud.sob") + "<pos=62%>-";
                NativeUiFactory.Place((RectTransform)sob.transform, 12f, y + 20f, ContentW, 20f);
            }
            if (status != null) status.gameObject.SetActive(false);
        }

        private static string SafeKeyText()
        {
            try { return KeyLabels.Describe(SpectatorTimerHelper.ClockKey()); } catch { return "C"; }
        }

        private static int ResolveSeed(RaceInfo race)
        {
            if (race != null && race.Seed > 0) return race.Seed;
            if (SeedService.Instance != null && SeedService.Instance.TryGetSeed(out int s)) return s;
            return -1;
        }

        public static string RouteSignatureLabel(RaceInfo race, int levelIdx, int routeIdx)
        {
            try
            {
                if (routeIdx <= 0)
                {
                    List<string> keys = SpectatorTimerHelper.RouteSegmentKeys(race);
                    List<string> mainKeys = new List<string>();
                    for (int i = 0; i < keys.Count; i++)
                    {
                        if (!string.Equals(keys[i], "NADIR", StringComparison.Ordinal)) mainKeys.Add(keys[i]);
                    }
                    string sig = PcsrBiomes.SignatureFromKeys(mainKeys);
                    if (sig.Length == 4) return PcsrBiomes.ColorizeSignature(sig);
                }
            }
            catch { }
            try
            {
                if (routeIdx > 0)
                {
                    string r = RunConfigService.GetRouteName(routeIdx, levelIdx);
                    if (!string.IsNullOrEmpty(r)) return r;
                }
                if (levelIdx >= 0)
                {
                    string b = MapCatalog.GetBiomeLabel(levelIdx);
                    if (!string.IsNullOrEmpty(b)) return b;
                    string sc = MapCatalog.GetSceneName(levelIdx);
                    if (!string.IsNullOrEmpty(sc)) return sc;
                }
                string scene = SceneManager.GetActiveScene().name;
                return string.IsNullOrEmpty(scene) ? "-" : scene;
            }
            catch
            {
                return "-";
            }
        }

        public static void AppendPlaystyleForRacer(NativeTimerPanel inst)
        {
            try
            {
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                if (SpectatorTimerHelper.ShouldOverride(inst)) return;

                EnsureRefs();
                TextMeshProUGUI meta = _metaLabel(inst);
                if (meta == null || string.IsNullOrEmpty(meta.text)) return;

                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                int ascent = race != null ? race.Ascent : RaceTimer.Instance != null ? RaceTimer.Instance.CurrentAscentLevel : 0;
                string cleanAscent = MatchNaming.GetAscentShortName(ascent);
                string text = meta.text
                    .Replace(Loc.T("hud.meta.ascent", RunConfigService.GetAscentShortName(ascent)), cleanAscent)
                    .Replace(Loc.T("hud.meta.ascent", ascent), cleanAscent);

                PcsrPlaystyle ps = SpectatorTimerHelper.ResolvePlaystyle(race);
                string tag = ps == PcsrPlaystyle.PureBody
                    ? (" · <color=#FFCC40>" + CsrLoc.T("playstyle.purebody") + "</color>")
                    : (" · <color=#9AA4B2>" + CsrLoc.T("profile.pb.mode.standard") + "</color>");

                int nl = text.IndexOf('\n');
                text = nl >= 0 ? text.Substring(0, nl) + tag + text.Substring(nl) : text + tag;
                if (!string.Equals(meta.text, text, StringComparison.Ordinal)) meta.text = text;
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(NativeTimerPanel), "RefreshContent")]
    [HarmonyPriority(200)]
    public static class TimerPanelPlaystyleTagPatch
    {
        public static void Postfix(NativeTimerPanel __instance)
        {
            try { SpectatorTimerContentPatch.AppendPlaystyleForRacer(__instance); } catch { }
        }
    }
}
