using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using Newtonsoft.Json;
using RankedPeak.Live;
using RankedPeak.Tracking;
using UnityEngine;

namespace PeakCSR
{
    // .pcrep 录像文件格式 v1:
    //   外层未压缩头: 5 字节 magic "PCREP" + 1 字节格式版本 (当前 1)
    //   其余部分为 GZipStream 压缩的二进制体:
    //     string metaJson (UTF8, BinaryWriter 7-bit 长度前缀)
    //     byte trackCount (1 或 2)
    //     每条 track:
    //       string steamId, string playerName, string lookData, string endReason
    //       long totalMs, long matchStartAtUnixMs
    //       int splitCount, 每个 split: string key + long cumMs
    //       int frameCount, 连续存储 LiveFrame 差分字节流 (每条记录为 [varuint dtMs][LiveFrame 差分字节])
    //       int worldEventCount, 每个事件: [varuint deltaMs][int32 byteLen][bytes] (完整 0x50 下行格式帧, 首字节 0x50)
    //   单轨文件和双轨合并文件结构完全一致: 每份 .pcrep 就是一个 track 列表, 服务端按 (matchKey, steamId) 存半轨,
    //   客户端下载 zip 包或本地合并时把两条 track 放进同一个 ReplayPackage。
    public sealed class ReplayPackage
    {
        public const string Magic = "PCREP";
        public const byte Version = 1;
        public const int MaxPackageBytes = 32 * 1024 * 1024;
        internal const int MaxDecompressedBodyBytes = 128 * 1024 * 1024;

        public ReplayMeta Meta = new ReplayMeta();
        public readonly List<ReplayTrack> Tracks = new List<ReplayTrack>();

        public byte[] SerializeToFileBytes()
        {
            byte[] body = SerializeBody();
            using (MemoryStream ms = new MemoryStream())
            {
                WriteAscii(ms, Magic);
                ms.WriteByte(Version);
                using (GZipStream gz = new GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
                {
                    gz.Write(body, 0, body.Length);
                }
                return ms.ToArray();
            }
        }

        // 序列化为未压缩 body (供崩溃 checkpoint 快速写盘/读盘使用)
        public byte[] SerializeBody()
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8))
            {
                string metaJson = JsonConvert.SerializeObject(Meta ?? new ReplayMeta());
                w.Write(metaJson);
                w.Write((byte)Math.Min(2, Tracks.Count));
                for (int i = 0; i < Tracks.Count && i < 2; i++)
                {
                    Tracks[i].WriteTo(w);
                }
                return ms.ToArray();
            }
        }

        public static ReplayPackage DeserializeFileBytes(byte[] fileBytes)
        {
            if (fileBytes == null || fileBytes.Length < 7 || fileBytes.Length > MaxPackageBytes)
                throw new InvalidDataException("invalid .pcrep file size");

            // 兼容裸 body (无 magic 头): 直接按 GZip 或裸 body 解析
            bool hasHeader = string.CompareOrdinal(Encoding.ASCII.GetString(fileBytes, 0, 5), Magic) == 0;
            int offset = hasHeader ? 6 : 0;
            byte version = hasHeader ? fileBytes[5] : Version;
            if (version != Version)
                throw new InvalidDataException("unsupported .pcrep version: " + version);

            using (MemoryStream ms = new MemoryStream(fileBytes, offset, fileBytes.Length - offset, false))
            {
                // 先嗅探 GZip magic (1F 8B), 支持读裸 body
                byte[] head = new byte[2];
                int read = ms.Read(head, 0, 2);
                ms.Position = 0;
                Stream input = ms;
                GZipStream gz = null;
                if (read == 2 && head[0] == 0x1F && head[1] == 0x8B)
                {
                    gz = new GZipStream(ms, CompressionMode.Decompress);
                    input = gz;
                }
                try
                {
                    using (MemoryStream limited = new MemoryStream())
                    {
                        byte[] buf = new byte[64 * 1024];
                        int total = 0, n;
                        while ((n = input.Read(buf, 0, buf.Length)) > 0)
                        {
                            total += n;
                            if (total > MaxDecompressedBodyBytes)
                                throw new InvalidDataException("decompressed replay body too large");
                            limited.Write(buf, 0, n);
                        }
                        limited.Position = 0;
                        using (BinaryReader r = new BinaryReader(limited, Encoding.UTF8))
                        {
                            return ReadBody(r);
                        }
                    }
                }
                finally
                {
                    if (gz != null) gz.Dispose();
                }
            }
        }

        internal static ReplayPackage DeserializeBody(byte[] body)
        {
            using (var ms = new MemoryStream(body, false))
            using (var r = new BinaryReader(ms, Encoding.UTF8))
                return ReadBody(r);
        }

        internal static ReplayPackage ReadBody(BinaryReader r)
        {
            string metaJson = r.ReadString();
            if (metaJson.Length > 256 * 1024) throw new InvalidDataException("meta too large");
            ReplayMeta meta = JsonConvert.DeserializeObject<ReplayMeta>(metaJson) ?? new ReplayMeta();
            ReplayPackage pkg = new ReplayPackage { Meta = meta };
            int trackCount = r.ReadByte();
            if (trackCount > 2) throw new InvalidDataException("trackCount out of range");
            for (int i = 0; i < trackCount; i++)
            {
                ReplayTrack t = ReplayTrack.ReadFrom(r);
                if (!string.IsNullOrEmpty(t.SteamId))
                {
                    bool dup = false;
                    for (int j = 0; j < pkg.Tracks.Count; j++)
                        if (string.Equals(pkg.Tracks[j].SteamId, t.SteamId, StringComparison.Ordinal)) { dup = true; break; }
                    if (!dup) pkg.Tracks.Add(t);
                }
            }
            return pkg;
        }

        // 将多个单轨或双轨包合并成一个包 (同 steamId 的轨道优先保留有效帧更多的版本)
        public static ReplayPackage Merge(IEnumerable<ReplayPackage> parts)
        {
            ReplayPackage result = new ReplayPackage();
            if (parts == null) return result;
            foreach (ReplayPackage p in parts)
            {
                if (p == null) continue;
                if (p.Meta != null && (!string.IsNullOrEmpty(p.Meta.InviteCode) || !string.IsNullOrEmpty(p.Meta.MatchKey)))
                {
                    result.Meta = MergeMeta(result.Meta, p.Meta);
                }
                for (int i = 0; i < p.Tracks.Count; i++)
                {
                    ReplayTrack incoming = p.Tracks[i];
                    if (incoming == null || string.IsNullOrEmpty(incoming.SteamId)) continue;
                    int existingIdx = -1;
                    for (int j = 0; j < result.Tracks.Count; j++)
                    {
                        if (string.Equals(result.Tracks[j].SteamId, incoming.SteamId, StringComparison.Ordinal))
                        {
                            existingIdx = j;
                            break;
                        }
                    }
                    if (existingIdx < 0)
                    {
                        result.Tracks.Add(incoming.CloneShallowFrames());
                    }
                    else
                    {
                        ReplayTrack cur = result.Tracks[existingIdx];
                        // 有效帧按首末时间跨度与帧数综合比较: 短碎片不得覆盖完整轨迹
                        long incomingSpan = TrackSpanMs(incoming);
                        long curSpan = TrackSpanMs(cur);
                        if (incomingSpan > curSpan + 1000L
                            || (Math.Abs(incomingSpan - curSpan) <= 1000L && incoming.FrameCount > cur.FrameCount))
                        {
                            // 替换为更长轨道时, 若任一方已确认登顶完赛则保留该标志 (取更长的 Summit 用时或新包用时)
                            bool eitherSummit = cur.Summited || incoming.Summited;
                            long summitTotal = cur.Summited && cur.TotalMs > 0 ? cur.TotalMs : incoming.TotalMs;
                            result.Tracks[existingIdx] = incoming.CloneShallowFrames();
                            result.Tracks[existingIdx].Summited = eitherSummit;
                            if (eitherSummit && summitTotal > 0) result.Tracks[existingIdx].TotalMs = summitTotal;
                        }
                        else if (incoming.Summited && !cur.Summited)
                        {
                            cur.Summited = true;
                            if (incoming.TotalMs > 0) cur.TotalMs = incoming.TotalMs;
                        }
                    }
                }
            }
            if (!string.IsNullOrEmpty(result.Meta.InviteCode) && result.Meta.Seed > 0)
                result.Meta.MatchKey = result.Meta.InviteCode.Trim().ToUpperInvariant() + "|" + result.Meta.Seed;
            return result;
        }

        private static long TrackSpanMs(ReplayTrack t)
        {
            if (t == null || t.FrameCount <= 0) return 0;
            t.EnsureDecoded();
            List<LiveState> f = t.DecodedFrames;
            if (f == null || f.Count == 0) return 0;
            return Math.Max(0L, (long)f[f.Count - 1].TimeMs - f[0].TimeMs);
        }

        private static ReplayMeta MergeMeta(ReplayMeta a, ReplayMeta b)
        {
            ReplayMeta m = a.Clone();
            if (string.IsNullOrEmpty(m.InviteCode)) m.InviteCode = b.InviteCode;
            if (m.Seed == 0) m.Seed = b.Seed;
            if (m.LevelIndex == 0) m.LevelIndex = b.LevelIndex;
            if (m.MatchStartAtUnixMs <= 0) m.MatchStartAtUnixMs = b.MatchStartAtUnixMs;
            if (m.DurationMs <= 0) m.DurationMs = b.DurationMs;
            else if (b.DurationMs > m.DurationMs) m.DurationMs = b.DurationMs;
            if (string.IsNullOrEmpty(m.MapSetHash)) m.MapSetHash = b.MapSetHash;
            if (string.IsNullOrEmpty(m.GameVersion)) m.GameVersion = b.GameVersion;
            if (string.IsNullOrEmpty(m.CustomRulesJson)) m.CustomRulesJson = b.CustomRulesJson;
            if (m.AutoEndMs == 0) m.AutoEndMs = b.AutoEndMs;
            if (string.IsNullOrEmpty(m.Player1SteamId) && !string.IsNullOrEmpty(b.Player1SteamId))
            {
                m.Player1SteamId = b.Player1SteamId;
                m.Player1Name = b.Player1Name;
            }
            if (string.IsNullOrEmpty(m.Player2SteamId) && !string.IsNullOrEmpty(b.Player2SteamId))
            {
                m.Player2SteamId = b.Player2SteamId;
                m.Player2Name = b.Player2Name;
            }
            if (string.IsNullOrEmpty(m.WinnerSteamId)) m.WinnerSteamId = b.WinnerSteamId ?? "";
            if (!m.IsVoid && b.IsVoid) m.IsVoid = true;
            if (m.IsVoid) m.WinnerSteamId = "";
            if (m.Route == 0) m.Route = b.Route;
            if (string.IsNullOrEmpty(m.BiomeCode)) m.BiomeCode = b.BiomeCode;
            if (string.IsNullOrEmpty(m.EndReason)) m.EndReason = b.EndReason;
            if (m.IsVoid) m.EndReason = "void";
            if (string.IsNullOrEmpty(m.MatchKey) && !string.IsNullOrEmpty(m.InviteCode))
                m.MatchKey = m.InviteCode.Trim().ToUpperInvariant() + "|" + m.Seed;
            return m;
        }

        private static void WriteAscii(Stream s, string ascii)
        {
            byte[] b = Encoding.ASCII.GetBytes(ascii);
            s.Write(b, 0, b.Length);
        }
    }

    public sealed class ReplayMeta
    {
        [JsonProperty("mk")] public string MatchKey = "";
        [JsonProperty("code")] public string InviteCode = "";
        [JsonProperty("seed")] public int Seed;
        [JsonProperty("lv")] public int LevelIndex;
        [JsonProperty("asc")] public int Ascent;
        [JsonProperty("rt")] public int Route;
        [JsonProperty("fmt")] public int Format;
        [JsonProperty("ps")] public int Playstyle;
        [JsonProperty("rated")] public bool Rated = true;
        [JsonProperty("isPcsr")] public bool IsPcsr = true;
        [JsonProperty("startAt")] public long MatchStartAtUnixMs;
        [JsonProperty("dur")] public long DurationMs;
        [JsonProperty("createdAt")] public long CreatedAtUnixMs;
        [JsonProperty("ver")] public string GameVersion = "";
        [JsonProperty("msh")] public string MapSetHash = "";
        [JsonProperty("mod")] public string PcsrVersion = "";
        [JsonProperty("mp")] public int MaxPlayers = 2;
        [JsonProperty("autoEnd")] public int AutoEndMs;
        [JsonProperty("rules")] public string CustomRulesJson = "";
        [JsonProperty("p1")] public string Player1SteamId = "";
        [JsonProperty("p1n")] public string Player1Name = "";
        [JsonProperty("p2")] public string Player2SteamId = "";
        [JsonProperty("p2n")] public string Player2Name = "";
        // 权威赛果: winnerId 为空且 void=false 表示结算尚未写入(旧回放或未完赛); 供回放库左侧色条标色
        [JsonProperty("winnerId")] public string WinnerSteamId = "";
        [JsonProperty("void")] public bool IsVoid;
        // 对局结束原因 (summit/loser_died/loser_forfeit/loser_left/loser_dc/void), 供列表标题展示
        [JsonProperty("er")] public string EndReason = "";
        // 本局路线群系签名 (如 "STVG"), 供列表标题展示群系
        [JsonProperty("bio")] public string BiomeCode = "";

        public ReplayMeta Clone()
        {
            return (ReplayMeta)MemberwiseClone();
        }
    }

    public sealed class ReplaySplit
    {
        public string Key = "";
        public long CumMs;
    }

    public sealed class ReplayWorldEvent
    {
        public uint Ms;
        public byte[] Frame; // 带 ownerSlot 的下行格式: [0x50][type][ownerSlot][payload...]

        // 录制期池化存储: 不单独分配 Frame 字节数组, 序列化与播放时通过 GetBytes 取切片
        [NonSerialized] public byte[] SharedBlock;
        [NonSerialized] public int Offset;
        [NonSerialized] public int Length = -1;

        public void GetBytes(out byte[] buffer, out int offset, out int length)
        {
            if (Frame != null)
            {
                buffer = Frame;
                offset = 0;
                length = Frame.Length;
            }
            else if (SharedBlock != null)
            {
                buffer = SharedBlock;
                offset = Offset;
                length = Length >= 0 ? Length : 0;
            }
            else
            {
                buffer = Array.Empty<byte>();
                offset = 0;
                length = 0;
            }
        }
    }

    public sealed class ReplayTrack
    {
        public string SteamId = "";
        public string PlayerName = "";
        public string LookData = "";
        // EndReason: "summit" 表示真登顶完赛; 其余 ("dnf"/"quit"/"left_room"/"destroy" 等) 或兼容旧包的标志位均不代表登顶
        public string EndReason = "";
        // 显式完赛标志: 独立于 TotalMs (DNF 时 TotalMs 是最后帧时间而非登顶用时), 存于 EndReason 前缀保持 v1 二进制布局兼容
        public bool Summited
        {
            get { return string.Equals(EndReason, "summit", StringComparison.OrdinalIgnoreCase); }
            set { EndReason = value ? "summit" : "dnf"; }
        }
        public long TotalMs;
        public long MatchStartAtUnixMs;
        public List<ReplaySplit> Splits = new List<ReplaySplit>();
        public List<ReplayWorldEvent> WorldEvents = new List<ReplayWorldEvent>();

        // 原始 LiveFrame 差分字节池 (单条帧之间不连续存储偏移, 用 Offsets 索引)
        private byte[] _rawPool = new byte[0];
        private int[] _frameOffsets = new int[0]; // 每条帧在 _rawPool 的起始偏移
        private uint[] _frameMs = new uint[0];

        // 播放端按 60fps 高频采样: 缓存二分游标与姿态解码结果, 避免每帧 GC 和重复四元数解码
        private readonly int[] _sampleHintSlots = { -1, -1, -1, -1 };

        [JsonIgnore]
        public List<LiveState> DecodedFrames { get; private set; }

        public int FrameCount { get { return _frameOffsets.Length; } }

        public void SetRecordedFrames(List<LiveState> states, List<byte[]> encodedRecords)
        {
            int total = 0;
            for (int i = 0; i < encodedRecords.Count; i++) total += encodedRecords[i].Length;
            _rawPool = new byte[total];
            _frameOffsets = new int[encodedRecords.Count];
            _frameMs = new uint[encodedRecords.Count];
            int pos = 0;
            for (int i = 0; i < encodedRecords.Count; i++)
            {
                _frameOffsets[i] = pos;
                _frameMs[i] = states[i].TimeMs;
                byte[] rec = encodedRecords[i];
                Buffer.BlockCopy(rec, 0, _rawPool, pos, rec.Length);
                pos += rec.Length;
            }
            DecodedFrames = states;
        }

        // 直接接管录制器已精确长度的池拷贝, 不再二次 BlockCopy 整段字节池
        public void SetRecordedPoolSnapshot(byte[] poolCopy, int[] frameOffsets, uint[] frameMs, List<LiveState> states)
        {
            _rawPool = poolCopy ?? new byte[0];
            _frameOffsets = frameOffsets ?? new int[0];
            _frameMs = frameMs ?? new uint[_frameOffsets.Length];
            DecodedFrames = states;
        }

        // 不触发 EnsureDecoded 全量解码, 只解析末条记录拿时间戳, 供上传队列/库合并比较轨道长度
        public bool TryGetLastFrameTime(out long lastTimeMs, out int frameCount)
        {
            lastTimeMs = 0;
            frameCount = _frameOffsets.Length;
            if (frameCount == 0 || _rawPool == null) return false;
            if (_frameMs != null && _frameMs.Length == frameCount && _frameMs[frameCount - 1] > 0)
            {
                lastTimeMs = _frameMs[frameCount - 1];
                return true;
            }
            int off = _frameOffsets[frameCount - 1];
            if (off < 0 || off >= _rawPool.Length - 2) return false;
            int prefixLen = VarUIntPrefixLen(_rawPool, off);
            if (off + prefixLen >= _rawPool.Length) return false;
            LiveState tmp = new LiveState();
            try
            {
                LiveFrame.Read(_rawPool, off + prefixLen, tmp);
                lastTimeMs = tmp.TimeMs;
                if (lastTimeMs <= 0) lastTimeMs = _frameMs != null && frameCount <= _frameMs.Length ? _frameMs[frameCount - 1] : 0;
                return lastTimeMs > 0;
            }
            catch { return false; }
        }

        public void AppendRawFrameChunk(byte[] chunkPool, int[] chunkOffsets)
        {
            if (chunkOffsets == null || chunkOffsets.Length == 0) return;
            int oldLen = _rawPool != null ? _rawPool.Length : 0;
            int addLen = chunkPool != null ? chunkPool.Length : 0;
            Array.Resize(ref _rawPool, oldLen + addLen);
            if (addLen > 0) Buffer.BlockCopy(chunkPool, 0, _rawPool, oldLen, addLen);

            int oldCount = _frameOffsets != null ? _frameOffsets.Length : 0;
            int[] mergedOffsets = new int[oldCount + chunkOffsets.Length];
            if (oldCount > 0) Array.Copy(_frameOffsets, mergedOffsets, oldCount);
            for (int i = 0; i < chunkOffsets.Length; i++) mergedOffsets[oldCount + i] = oldLen + chunkOffsets[i];
            _frameOffsets = mergedOffsets;
            _frameMs = new uint[_frameOffsets.Length];
            DecodedFrames = null;
        }

        public void InsertWorldEventSorted(uint ms, byte[] frame)
        {
            int lo = 0, hi = WorldEvents.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (WorldEvents[mid].Ms <= ms) lo = mid + 1;
                else hi = mid;
            }
            WorldEvents.Insert(lo, new ReplayWorldEvent { Ms = ms, Frame = frame });
            _fuelEvents = null;
        }

        [NonSerialized] private List<ReplayWorldEvent> _fuelEvents;

        public List<ReplayWorldEvent> GetFuelEvents()
        {
            if (_fuelEvents != null) return _fuelEvents;
            _fuelEvents = new List<ReplayWorldEvent>();
            for (int i = 0; i < WorldEvents.Count; i++)
            {
                byte[] arr;
                int off, len;
                WorldEvents[i].GetBytes(out arr, out off, out len);
                if (len >= 1 && arr[off] == ReplayRecorderDriver.ReplayFuelMagic) _fuelEvents.Add(WorldEvents[i]);
            }
            _fuelEvents.Sort((a, b) => a.Ms.CompareTo(b.Ms));
            return _fuelEvents;
        }

        public void InvalidateFuelIndex()
        {
            _fuelEvents = null;
        }

        public void SetWorldEvents(List<ReplayWorldEvent> events)
        {
            WorldEvents = events ?? new List<ReplayWorldEvent>();
            InvalidateFuelIndex();
        }

        public ReplayTrack CloneShallowFrames()
        {
            var evs = new List<ReplayWorldEvent>(WorldEvents != null ? WorldEvents.Count : 0);
            if (WorldEvents != null)
            {
                for (int i = 0; i < WorldEvents.Count; i++)
                {
                    ReplayWorldEvent e = WorldEvents[i];
                    // 克隆成独立字节数组, 防止后续录制器继续写入共享块影响已合并轨道
                    byte[] src, dst = null;
                    int off, len;
                    e.GetBytes(out src, out off, out len);
                    if (len > 0)
                    {
                        dst = new byte[len];
                        Buffer.BlockCopy(src, off, dst, 0, len);
                    }
                    evs.Add(new ReplayWorldEvent { Ms = e.Ms, Frame = dst ?? new byte[0] });
                }
            }
            ReplayTrack c = new ReplayTrack
            {
                SteamId = SteamId,
                PlayerName = PlayerName,
                LookData = LookData,
                EndReason = Summited ? "summit" : EndReason,
                TotalMs = TotalMs,
                MatchStartAtUnixMs = MatchStartAtUnixMs,
                Splits = new List<ReplaySplit>(Splits ?? new List<ReplaySplit>()),
                WorldEvents = evs
            };
            if (_rawPool != null)
            {
                c._rawPool = (byte[])_rawPool.Clone();
                c._frameOffsets = (int[])_frameOffsets.Clone();
                c._frameMs = (uint[])_frameMs.Clone();
            }
            return c;
        }

        public void EnsureDecoded()
        {
            if (DecodedFrames != null && DecodedFrames.Count == _frameOffsets.Length) return;
            List<LiveState> list = new List<LiveState>(_frameOffsets.Length);
            LiveState cur = new LiveState();
            uint prevMs = 0, accumMs = 0;
            for (int i = 0; i < _frameOffsets.Length; i++)
            {
                int off = _frameOffsets[i];
                if (off < 0 || off >= _rawPool.Length - 2)
                    throw new InvalidDataException("frame offset out of raw pool bounds");
                int prefixLen = VarUIntPrefixLen(_rawPool, off);
                if (off + prefixLen + 2 > _rawPool.Length)
                    throw new InvalidDataException("frame record truncated after varint prefix");
                // 每条记录的 dt 前缀用于在 mask 不含 TimeMs (TimeMs 与上一帧相同) 时也能恢复单调递增时间轴
                uint dt = ReadVarUIntAt(_rawPool, off, prefixLen);
                accumMs += dt;
                if (i == 0 && accumMs == 0) accumMs = _frameMs.Length == _frameOffsets.Length ? _frameMs[i] : 0;

                LiveFrame.Read(_rawPool, off + prefixLen, cur);
                if (cur.TimeMs == 0 && i > 0 && accumMs > prevMs) cur.TimeMs = accumMs;
                else if (i > 0 && cur.TimeMs < prevMs) cur.TimeMs = prevMs;
                prevMs = cur.TimeMs;

                // LiveFrame.Read 仅在本条记录带 0x2000 Pose 位时更新 cur.Pose 并置 PoseUpdated;
                // 非骨骼记录沿用 cur.Pose 上一帧骨骼值, 但 PoseUpdated=false 供播放端区分真实骨骼关键帧
                LiveState copy = cur.Copy();
                copy.TimeMs = cur.TimeMs;
                copy.PoseUpdated = cur.PoseUpdated;
                copy.PositionUpdated = cur.PositionUpdated;
                list.Add(copy);
            }
            DecodedFrames = list;
            for (int s = 0; s < _sampleHintSlots.Length; s++) _sampleHintSlots[s] = -1;
            RebuildPoseKeyframes();
        }

        [JsonIgnore]
        public List<int> PoseKeyframeIndices { get; private set; }

        private void RebuildPoseKeyframes()
        {
            var list = new List<int>();
            if (DecodedFrames != null)
            {
                for (int i = 0; i < DecodedFrames.Count; i++)
                {
                    LiveState f = DecodedFrames[i];
                    if (f != null && f.PoseUpdated && f.Pose != null && f.Pose.Length >= 74 && !GhostPose.IsEmpty(f.Pose))
                        list.Add(i);
                }
            }
            PoseKeyframeIndices = list;
        }

        private static uint ReadVarUIntAt(byte[] buf, int offset, int maxLen)
        {
            uint result = 0;
            int shift = 0;
            int end = Math.Min(buf.Length, offset + maxLen);
            for (int p = offset; p < end && shift < 35; p++, shift += 7)
            {
                byte b = buf[p];
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
            }
            return result;
        }

        private static int VarUIntPrefixLen(byte[] buf, int offset)
        {
            int p = offset;
            while (p < buf.Length && (buf[p] & 0x80) != 0) p++;
            return Math.Max(1, p - offset + 1);
        }

        // 直接写入调用方复用的缓冲对象, 供每帧 HUD/幽灵驱动零分配调用
        public bool TrySampleInto(long playbackMs, LiveState dst)
        {
            EnsureDecoded();
            if (dst == null || DecodedFrames == null || DecodedFrames.Count == 0) return false;
            int count = DecodedFrames.Count;
            int idx = FindLowerBound(playbackMs, count, RuntimeHelpers.GetHashCode(dst) & 3);
            LiveState a = DecodedFrames[idx];
            LiveState b = DecodedFrames[Math.Min(count - 1, idx + 1)];
            float span = b.TimeMs - a.TimeMs;
            float t = span > 0f ? Mathf.Clamp01(((float)playbackMs - a.TimeMs) / span) : 0f;
            FillInterpolated(a, b, t, dst, idx);
            return true;
        }

        public LiveState SampleStateAt(long playbackMs)
        {
            EnsureDecoded();
            if (DecodedFrames == null || DecodedFrames.Count == 0) return null;
            LiveState dst = new LiveState();
            TrySampleInto(playbackMs, dst);
            return dst;
        }


        private int FindLowerBound(long playbackMs, int count, int slot = 0)
        {
            LiveState first = DecodedFrames[0];
            if (playbackMs <= first.TimeMs) { _sampleHintSlots[slot] = 0; return 0; }
            int last = count - 1;
            if (playbackMs >= DecodedFrames[last].TimeMs) { _sampleHintSlots[slot] = Math.Max(0, last - 1); return last; }

            // 不同调用方 (角色A/角色B/HUD) 使用各自槽位, 互不干扰局部线性游标
            int hint = _sampleHintSlots[slot];
            if (hint >= 0 && hint < last)
            {
                int h = hint;
                if (DecodedFrames[h].TimeMs <= playbackMs && (h + 1 >= count || DecodedFrames[h + 1].TimeMs > playbackMs))
                    return h;
                if (h > 0 && DecodedFrames[h].TimeMs > playbackMs)
                {
                    while (h > 0 && DecodedFrames[h].TimeMs > playbackMs) h--;
                    _sampleHintSlots[slot] = h;
                    return h;
                }
            }

            int lo = 0, hi = last;
            while (lo < hi - 1)
            {
                int mid = (lo + hi) >> 1;
                if (DecodedFrames[mid].TimeMs <= playbackMs) lo = mid;
                else hi = mid;
            }
            _sampleHintSlots[slot] = lo;
            return lo;
        }

        private static void FillInterpolated(LiveState a, LiveState b, float t, LiveState s, int lowerIdx)
        {
            bool left = t < 0.5f;
            s.TimeMs = (uint)Mathf.RoundToInt(Mathf.Lerp(a.TimeMs, b.TimeMs, t));
            Vector3 pos = Vector3.Lerp(a.Position, b.Position, t);
            if (s.Position == Vector3.zero && t > 0f) pos = Vector3.Lerp(a.Position, b.Position, 0f);
            s.Position = pos;
            s.PositionUpdated = a.PositionUpdated || b.PositionUpdated;
            s.Progress = (ushort)Mathf.RoundToInt(Mathf.Lerp(a.Progress, b.Progress, t));
            s.LookYaw = (ushort)(Mathf.RoundToInt(Mathf.Repeat(Mathf.LerpAngle(a.LookYawDegrees, b.LookYawDegrees, t), 360f) / 360f * 65535f) % 65535);
            s.LookPitch = (short)Mathf.RoundToInt(Mathf.Lerp(a.LookPitch, b.LookPitch, t));
            s.HoldX = (sbyte)Mathf.RoundToInt(Mathf.Lerp(a.HoldX, b.HoldX, t));
            s.HoldY = (sbyte)Mathf.RoundToInt(Mathf.Lerp(a.HoldY, b.HoldY, t));
            s.HoldZ = (sbyte)Mathf.RoundToInt(Mathf.Lerp(a.HoldZ, b.HoldZ, t));
            s.LookKnown = a.LookKnown || b.LookKnown;
            s.Stamina = (byte)Mathf.RoundToInt(Mathf.Lerp(a.Stamina, b.Stamina, t));
            s.ExtraStamina = (byte)Mathf.RoundToInt(Mathf.Lerp(a.ExtraStamina, b.ExtraStamina, t));
            s.Item = left ? a.Item : b.Item;
            s.State = left ? a.State : b.State;
            s.Rank = left ? a.Rank : b.Rank;
            s.Flags = left ? a.Flags : b.Flags;
            s.BackpackType = left ? a.BackpackType : b.BackpackType;
            s.BackpackSlots = left ? a.BackpackSlots : b.BackpackSlots;
            for (int i = 0; i < s.Belt.Length && i < a.Belt.Length; i++) s.Belt[i] = left ? a.Belt[i] : b.Belt[i];
            for (int i = 0; i < s.Pack.Length && i < a.Pack.Length; i++) s.Pack[i] = left ? a.Pack[i] : b.Pack[i];
            for (int i = 0; i < s.Status.Length && i < a.Status.Length; i++)
                s.Status[i] = (byte)Mathf.RoundToInt(Mathf.Lerp(a.Status[i], b.Status[i], t));
            for (int i = 0; i < s.Anim.Length && i < a.Anim.Length; i++)
                s.Anim[i] = (byte)Mathf.RoundToInt(Mathf.Lerp(a.Anim[i], b.Anim[i], t));

            byte[] pa = a.Pose, pb = b.Pose;
            byte[] src = pa != null && pa.Length >= 74 && !GhostPose.IsEmpty(pa) ? pa : (pb != null && pb.Length >= 74 ? pb : null);
            if (s.Pose == null || s.Pose.Length < 74) s.Pose = new byte[74];
            if (src != null)
            {
                Buffer.BlockCopy(src, 0, s.Pose, 0, 74);
                s.PoseUpdated = true;
            }
            else
            {
                s.PoseUpdated = false;
            }
        }

        // 与 GhostAnimParams.DecodeSample 完全一致的 14 浮点解码: 6 个连续值插值, 8 个布尔开关离散切换
        internal static void LerpAnimInto(byte[] animA, byte[] animB, float t, float[] dst)
        {
            if (dst == null || dst.Length < 14) return;
            if (animA == null || animA.Length < 11) return;
            byte[] srcB = (animB != null && animB.Length >= 11) ? animB : animA;
            dst[0] = Mathf.Lerp((sbyte)animA[0] / 127f, (sbyte)srcB[0] / 127f, t);
            dst[1] = Mathf.Lerp((sbyte)animA[1] / 127f, (sbyte)srcB[1] / 127f, t);
            short x2a = (short)(animA[2] | (animA[3] << 8)), x2b = (short)(srcB[2] | (srcB[3] << 8));
            short x4a = (short)(animA[4] | (animA[5] << 8)), x4b = (short)(srcB[4] | (srcB[5] << 8));
            short x6a = (short)(animA[6] | (animA[7] << 8)), x6b = (short)(srcB[6] | (srcB[7] << 8));
            short x8a = (short)(animA[8] | (animA[9] << 8)), x8b = (short)(srcB[8] | (srcB[9] << 8));
            dst[2] = Mathf.Lerp(x2a / 256f, x2b / 256f, t);
            dst[3] = Mathf.Lerp(x4a / 256f, x4b / 256f, t);
            dst[4] = Mathf.Lerp(x6a / 64f, x6b / 64f, t);
            dst[5] = Mathf.Lerp(x8a / 64f, x8b / 64f, t);
            byte bits = t < 0.5f ? animA[10] : srcB[10];
            for (int i = 0; i < 8; i++) dst[6 + i] = (bits & (1 << i)) != 0 ? 1f : 0f;
        }

        internal void WriteTo(BinaryWriter w)
        {
            w.Write(SteamId ?? "");
            w.Write(PlayerName ?? "");
            w.Write(LookData ?? "");
            w.Write(EndReason ?? "");
            w.Write(TotalMs);
            w.Write(MatchStartAtUnixMs);

            int sc = Splits != null ? Splits.Count : 0;
            w.Write(sc);
            for (int i = 0; i < sc; i++)
            {
                w.Write(Splits[i].Key ?? "");
                w.Write(Splits[i].CumMs);
            }

            // 原始字节池按帧写出: 直接从 _rawPool 拷贝整段字节, 不需要逐条重新编码
            int fc = _frameOffsets.Length;
            w.Write(fc);
            if (fc > 0)
            {
                w.Write(_rawPool.Length);
                w.Write(_rawPool, 0, _rawPool.Length);
                for (int i = 0; i < fc; i++) w.Write(_frameOffsets[i]);
            }

            int wc = WorldEvents != null ? WorldEvents.Count : 0;
            w.Write(wc);
            uint prevMs = 0;
            for (int i = 0; i < wc; i++)
            {
                ReplayWorldEvent ev = WorldEvents[i];
                uint dt = ev.Ms >= prevMs ? ev.Ms - prevMs : 0;
                WriteVarUInt(w, dt);
                prevMs = ev.Ms;
                byte[] arr;
                int off, len;
                ev.GetBytes(out arr, out off, out len);
                w.Write(len);
                if (len > 0) w.Write(arr, off, len);
            }
        }

        internal static ReplayTrack ReadFrom(BinaryReader r)
        {
            ReplayTrack t = new ReplayTrack
            {
                SteamId = r.ReadString(),
                PlayerName = r.ReadString(),
                LookData = r.ReadString(),
                EndReason = r.ReadString(),
                TotalMs = r.ReadInt64(),
                MatchStartAtUnixMs = r.ReadInt64()
            };
            if (t.SteamId.Length > 32 || t.PlayerName.Length > 256 || t.LookData.Length > 65536)
                throw new InvalidDataException("track field too large");

            int sc = r.ReadInt32();
            if (sc < 0 || sc > 200) throw new InvalidDataException("split count invalid");
            for (int i = 0; i < sc; i++)
            {
                t.Splits.Add(new ReplaySplit { Key = r.ReadString(), CumMs = r.ReadInt64() });
            }

            int fc = r.ReadInt32();
            if (fc < 0 || fc > 200000) throw new InvalidDataException("frame count invalid");
            if (fc > 0)
            {
                int poolLen = r.ReadInt32();
                if (poolLen < 0 || poolLen > ReplayPackage.MaxDecompressedBodyBytes)
                    throw new InvalidDataException("pool length invalid");
                byte[] pool = r.ReadBytes(poolLen);
                if (pool.Length != poolLen) throw new EndOfStreamException();
                t._rawPool = pool;
                t._frameOffsets = new int[fc];
                int prevOff = -1;
                for (int i = 0; i < fc; i++)
                {
                    int off = r.ReadInt32();
                    if (off < 0 || off >= poolLen || off < prevOff)
                        throw new InvalidDataException("frame offset invalid");
                    prevOff = off;
                    t._frameOffsets[i] = off;
                }
            }

            int wc = r.ReadInt32();
            if (wc < 0 || wc > 100000) throw new InvalidDataException("world count invalid");
            uint curMs = 0;
            for (int i = 0; i < wc; i++)
            {
                curMs += ReadVarUInt(r);
                int len = r.ReadInt32();
                if (len < 0 || len > 65536) throw new InvalidDataException("world event size invalid");
                byte[] b = r.ReadBytes(len);
                if (b.Length != len) throw new EndOfStreamException();
                t.WorldEvents.Add(new ReplayWorldEvent { Ms = curMs, Frame = b });
            }
            return t;
        }

        internal static void WriteVarUInt(BinaryWriter w, uint value)
        {
            while (value >= 0x80)
            {
                w.Write((byte)(value | 0x80));
                value >>= 7;
            }
            w.Write((byte)value);
        }

        internal static uint ReadVarUInt(BinaryReader r)
        {
            uint result = 0;
            int shift = 0;
            while (shift < 35)
            {
                byte b = r.ReadByte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
            }
            throw new InvalidDataException("varint too long");
        }
    }

    internal static class ByteUtilExt
    {
        public static string ToHexLower(this byte[] hash)
        {
            StringBuilder sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
