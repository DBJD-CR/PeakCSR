using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using RankedPeak.Live;
using UnityEngine;

namespace PeakCSR
{
    // 录制期可变长字节块池: 世界事件帧直接写入共享块, 不再每条记录分配独立 byte[]
    internal sealed class PooledByteBlocks
    {
        private const int BlockSize = 64 * 1024;
        private readonly List<byte[]> _blocks = new List<byte[]>();
        private int _curIndex = -1;
        private int _curPos;

        public void Clear()
        {
            _blocks.Clear();
            _curIndex = -1;
            _curPos = 0;
        }

        public void Append(ReadOnlySpan<byte> src, out byte[] block, out int offset)
        {
            if (src.Length == 0)
            {
                block = null;
                offset = 0;
                return;
            }
            if (_curIndex < 0 || _curPos + src.Length > BlockSize)
            {
                _blocks.Add(new byte[BlockSize]);
                _curIndex = _blocks.Count - 1;
                _curPos = 0;
            }
            block = _blocks[_curIndex];
            offset = _curPos;
            src.CopyTo(block.AsSpan(offset, src.Length));
            _curPos += src.Length;
        }
    }

    // 崩溃恢复增量检查点:
    //   [8B magic PCCKPT01][int len][初始裸 body][int tailMagic]
    //   后续追加块: [int len][payload][int tailMagic], 尾标记损坏即视为半写块截断丢弃
    // 主线程只按增量游标拷贝新增字节, 后台单线程顺序写常驻 FileStream, 不做全量 Task.Run 重编码
    internal sealed class ReplayIncrementalCheckpoint
    {
        private static readonly byte[] FileMagic = { (byte)'P', (byte)'C', (byte)'C', (byte)'K', (byte)'P', (byte)'T', (byte)'0', (byte)'1' };
        private const int TailMagic = 0x4B524543;

        private sealed class Op
        {
            public byte[] Data;
            public string Path;
            public bool Open;
            public bool Close;
            public bool DeleteAfterClose;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        private readonly object _gate = new object();
        private readonly Queue<Op> _ops = new Queue<Op>();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private Thread _worker;
        private FileStream _stream;
        private string _activePath;
        private volatile bool _disposed = false;

        private string _matchKey;
        private int _frameCursor;
        private int _worldCursor;

        public bool IsActive => !string.IsNullOrEmpty(_activePath);

        public static string NewCheckpointPath(string matchKey)
        {
            string dir = ReplayRecorderDriver.CheckpointDir();
            return Path.Combine(dir, ReplayRecorderDriver.SafeFileName(matchKey) + ".ckpt");
        }

        public void StartNew(string matchKey, ReplayPackage initialPackage, string path)
        {
            Stop(false);
            EnsureWorker();
            _matchKey = matchKey;
            _frameCursor = 0;
            _worldCursor = 0;

            byte[] initialBody = initialPackage.SerializeBody();
            byte[] header = BuildRecord(FileMagic, 0, initialBody);
            _activePath = path;

            Op openOp;
            lock (_gate)
            {
                openOp = new Op { Open = true, Path = path, Data = header };
                _ops.Enqueue(openOp);
            }
            _wake.Set();
        }

        // 主线程调用: 仅提取自上次以来的新增帧字节与新增世界事件
        public void FlushDelta(ReplayRecorderDriver recorder, byte[] rawPool, int poolLength,
            List<int> frameOffsets, List<uint> frameMs, List<ReplayWorldEvent> worldEvents)
        {
            string path = _activePath;
            if (string.IsNullOrEmpty(path)) return;
            byte[] frameDelta = BuildFrameDelta(rawPool, poolLength, frameOffsets, ref _frameCursor);
            byte[] worldDelta = BuildWorldDelta(worldEvents, ref _worldCursor);
            if (frameDelta == null && worldDelta == null) return;

            byte[] payload = null;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(frameDelta != null ? (byte)1 : (byte)0);
                if (frameDelta != null) w.Write(frameDelta);
                w.Write(worldDelta != null ? (byte)1 : (byte)0);
                if (worldDelta != null) w.Write(worldDelta);
                w.Flush();
                payload = ms.ToArray();
            }

            Op op;
            lock (_gate)
            {
                if (!string.Equals(_activePath, path, StringComparison.Ordinal)) return;
                op = new Op { Path = path, Data = BuildRecord(null, 1, payload) };
                _ops.Enqueue(op);
            }
            _wake.Set();
        }

        // 非阻塞入队关闭指令, 返回完成信号供后台任务等待后再读最终文件, 主线程无需 Wait
        public ManualResetEventSlim StopAsync(bool deleteFile)
        {
            string path = _activePath;
            _activePath = null;
            _matchKey = null;
            if (string.IsNullOrEmpty(path)) return null;

            Op op;
            lock (_gate)
            {
                op = new Op { Close = true, DeleteAfterClose = deleteFile, Path = path };
                _ops.Enqueue(op);
            }
            _wake.Set();
            return op.Done;
        }

        public void Stop(bool deleteFile)
        {
            ManualResetEventSlim done = StopAsync(deleteFile);
            if (done != null) done.Wait(3000);
        }

        private void EnsureWorker()
        {
            if (_worker != null) return;
            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "PCSR-ReplayCheckpointIO" };
            _worker.Start();
        }

        private void WorkerLoop()
        {
            while (true)
            {
                Op op = null;
                lock (_gate)
                {
                    if (_ops.Count > 0) op = _ops.Dequeue();
                }
                if (op == null)
                {
                    if (_disposed) break;
                    _wake.WaitOne(200);
                    continue;
                }

                try
                {
                    if (op.Open)
                    {
                        CloseStream(false);
                        string dir = Path.GetDirectoryName(op.Path);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        _stream = new FileStream(op.Path, FileMode.Create, FileAccess.Write, FileShare.Read);
                        WriteToStream(op.Data);
                        _stream.Flush();
                    }
                    else if (op.Close)
                    {
                        CloseStream(op.DeleteAfterClose);
                    }
                    else if (op.Data != null && _stream != null)
                    {
                        WriteToStream(op.Data);
                        _stream.Flush();
                    }
                }
                catch (Exception ex)
                {
                    if (DiagOnce.First("replay.ckpt.io"))
                        PcsrLog.LogWarning("[PeakCSR] 增量 checkpoint 写盘异常: " + ex.Message);
                }
                finally
                {
                    op.Done.Set();
                }
            }
            CloseStream(false);
        }

        private void WriteToStream(byte[] data)
        {
            if (_stream != null && data != null) _stream.Write(data, 0, data.Length);
        }

        private void CloseStream(bool deleteFile)
        {
            string path = _stream != null ? _stream.Name : null;
            try { _stream?.Flush(); } catch { }
            try { _stream?.Dispose(); } catch { }
            _stream = null;
            if (deleteFile)
            {
                try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
            }
        }

        private static byte[] BuildRecord(byte[] prefix, byte typeTag, byte[] payload)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                if (prefix != null) w.Write(prefix);
                w.Write(payload.Length);
                if (typeTag != 0) w.Write(typeTag);
                w.Write(payload);
                w.Write(TailMagic);
                w.Flush();
                return ms.ToArray();
            }
        }

        private static byte[] BuildFrameDelta(byte[] rawPool, int poolLength, List<int> offsets, ref int cursor)
        {
            int total = offsets != null ? offsets.Count : 0;
            if (cursor >= total || rawPool == null) return null;
            int startIdx = cursor;
            int startOff = startIdx < offsets.Count ? offsets[startIdx] : poolLength;
            int endOff = Math.Min(poolLength, rawPool.Length);
            if (endOff < startOff) endOff = startOff;

            int poolLen = endOff - startOff;
            int count = total - startIdx;
            byte[] result;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(count);
                w.Write(poolLen);
                w.Write(rawPool, startOff, poolLen);
                for (int i = startIdx; i < total; i++) w.Write(offsets[i] - startOff);
                w.Flush();
                result = ms.ToArray();
            }
            cursor = total;
            return result;
        }

        private static byte[] BuildWorldDelta(List<ReplayWorldEvent> events, ref int cursor)
        {
            if (events == null || cursor >= events.Count) return null;
            int start = cursor;
            int count = events.Count - start;
            byte[] result;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(count);
                for (int i = start; i < events.Count; i++)
                {
                    ReplayWorldEvent ev = events[i];
                    w.Write(ev.Ms);
                    byte[] arr;
                    int off;
                    int len;
                    ev.GetBytes(out arr, out off, out len);
                    w.Write(len);
                    if (len > 0) w.Write(arr, off, len);
                }
                w.Flush();
                result = ms.ToArray();
            }
            cursor = events.Count;
            return result;
        }

        // 启动时恢复: 同时兼容旧版整包裸 body 与新版增量 checkpoint
        public static ReplayPackage ReadCheckpointFile(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (fs.Length < 16) return null;
                byte[] head = new byte[8];
                int hr = ReadExact(fs, head, 8);
                if (hr == 8 && MatchesMagic(head))
                {
                    fs.Seek(0, SeekOrigin.Begin);
                    return ReadIncremental(fs);
                }
                fs.Seek(0, SeekOrigin.Begin);
                byte[] all = new byte[fs.Length];
                ReadExact(fs, all, all.Length);
                return ReplayPackage.DeserializeFileBytes(all);
            }
        }

        private static bool MatchesMagic(byte[] head)
        {
            for (int i = 0; i < 8; i++) if (head[i] != FileMagic[i]) return false;
            return true;
        }

        private static ReplayPackage ReadIncremental(FileStream fs)
        {
            byte[] magic = new byte[8];
            if (ReadExact(fs, magic, 8) != 8) return null;
            int initLen = ReadInt32Safe(fs);
            if (initLen <= 0 || initLen > ReplayPackage.MaxDecompressedBodyBytes) return null;
            byte[] initBody = new byte[initLen];
            if (ReadExact(fs, initBody, initLen) != initLen) return null;
            if (!CheckTail(fs)) return null;

            ReplayPackage pkg = ReplayPackage.DeserializeBody(initBody);
            if (pkg.Tracks.Count == 0) return pkg;
            ReplayTrack track = pkg.Tracks[0];

            while (fs.Position < fs.Length)
            {
                long blockStart = fs.Position;
                int len;
                try { len = ReadInt32Safe(fs); } catch { break; }
                if (len <= 0 || len > 64 * 1024 * 1024 || fs.Length - fs.Position < len + 4L) break;
                byte[] payload = new byte[len];
                if (ReadExact(fs, payload, len) != len) break;
                if (!CheckTail(fs)) break;

                try
                {
                    ApplyDeltaBlock(track, payload);
                }
                catch
                {
                    fs.Seek(blockStart, SeekOrigin.Begin);
                    break;
                }
            }

            track.EnsureDecoded();
            List<LiveState> frames = track.DecodedFrames;
            long lastMs = frames != null && frames.Count > 0 ? frames[frames.Count - 1].TimeMs : track.TotalMs;
            track.TotalMs = lastMs;
            bool finished = frames != null && frames.Count > 0 && frames[frames.Count - 1].State == 4;
            track.EndReason = finished ? "summit" : "crash_recovered";
            if (pkg.Meta != null) pkg.Meta.DurationMs = Math.Max(pkg.Meta.DurationMs, lastMs);
            return pkg;
        }

        private static void ApplyDeltaBlock(ReplayTrack track, byte[] payload)
        {
            using (var ms = new MemoryStream(payload, false))
            using (var r = new BinaryReader(ms))
            {
                bool hasFrames = r.ReadByte() != 0;
                if (hasFrames)
                {
                    int count = r.ReadInt32();
                    int poolLen = r.ReadInt32();
                    if (count < 0 || count > 200000 || poolLen < 0 || poolLen > ReplayPackage.MaxDecompressedBodyBytes)
                        throw new InvalidDataException("bad frame delta");
                    byte[] pool = r.ReadBytes(poolLen);
                    if (pool.Length != poolLen) throw new EndOfStreamException();
                    int[] relOffsets = new int[count];
                    for (int i = 0; i < count; i++) relOffsets[i] = r.ReadInt32();
                    track.AppendRawFrameChunk(pool, relOffsets);
                }
                bool hasWorld = r.ReadByte() != 0;
                if (hasWorld)
                {
                    int count = r.ReadInt32();
                    if (count < 0 || count > 200000) throw new InvalidDataException("bad world delta");
                    for (int i = 0; i < count; i++)
                    {
                        uint evMs = r.ReadUInt32();
                        int blen = r.ReadInt32();
                        if (blen < 0 || blen > 65536) throw new InvalidDataException("bad world delta len");
                        byte[] b = r.ReadBytes(blen);
                        if (b.Length != blen) throw new EndOfStreamException();
                        if (track.WorldEvents.Count == 0 || track.WorldEvents[track.WorldEvents.Count - 1].Ms <= evMs)
                        {
                            track.WorldEvents.Add(new ReplayWorldEvent { Ms = evMs, Frame = b });
                            track.InvalidateFuelIndex();
                        }
                        else
                        {
                            track.InsertWorldEventSorted(evMs, b);
                        }
                    }
                }
            }
        }

        private static int ReadExact(Stream s, byte[] buf, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static int ReadInt32Safe(Stream s)
        {
            byte[] b = new byte[4];
            if (ReadExact(s, b, 4) != 4) throw new EndOfStreamException();
            return b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24);
        }

        private static bool CheckTail(Stream s)
        {
            byte[] b = new byte[4];
            if (ReadExact(s, b, 4) != 4) return false;
            int v = b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24);
            return v == TailMagic;
        }
    }
}
