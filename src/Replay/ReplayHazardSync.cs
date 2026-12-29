using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Peak;
using UnityEngine;

namespace PeakCSR
{
    // 回放危险物快照协议 (0x52): 直接存进现有 ReplayTrack.WorldEvents 的变长字节块里
    // 不改 .pcrep 版本号, 旧回放没有 0x52 自然忽略, 0x52 也不会进入 0x50 世界帧队列
    //
    // 帧格式 (全量快照, 单帧覆盖当时全部可见危险物):
    //   [0x52][version:1=1][count:uint16 LE]
    //   每条记录固定 25 字节:
    //     [kind:byte (1=龙卷 2=大幽灵 3=森蕈僵尸)][id:uint16][posX:float][posY:float][posZ:float]
    //     [yaw:float][scale:float][state:byte][flags:byte]
    //   state / flags 含义:
    //     龙卷: state bit0 = dying; scale = localScale.x
    //     大幽灵: state bit0 = readyToExplode, bit1 = exploding, bit2 = burning, bit3 = 快速消散中; scale = localScale.x
    //     僵尸: state = MushroomZombie.State (0..6); flags bit0 = sprinting, bit1 = 非 NPC (玩家尸变), bit2 = 身体可见
    internal static class ReplayHazardProtocol
    {
        public const byte Magic = 0x52;
        public const byte Version = 1;

        public const byte KindTornado = 1;
        public const byte KindGhostBall = 2;
        public const byte KindZombie = 3;

        public const int RecordBytes = 25;
        public const float MaxTrackDistance = 320f;

        public struct Sample
        {
            public byte Kind;
            public ushort Id;
            public Vector3 Pos;       // 龙卷/大幽灵: 根位置; 僵尸: Torso (Center) 位置
            public float Yaw;         // 水平朝向角 (度)
            public float Scale;       // 整体缩放系数 (默认 1)
            public byte State;
            public byte Flags;
        }

        public sealed class Snapshot
        {
            public List<Sample> Items = new List<Sample>();
        }

        private static readonly MemoryStream _encodeMs = new MemoryStream(1024);
        private static readonly BinaryWriter _encodeWriter = new BinaryWriter(_encodeMs);

        public static byte[] Encode(List<Sample> items)
        {
            _encodeMs.SetLength(0);
            _encodeMs.Position = 0;
            _encodeWriter.Write(Magic);
            _encodeWriter.Write(Version);
            int count = items != null ? Math.Min(2000, items.Count) : 0;
            _encodeWriter.Write((ushort)count);
            for (int i = 0; i < count; i++)
            {
                Sample s = items[i];
                _encodeWriter.Write(s.Kind);
                _encodeWriter.Write(s.Id);
                _encodeWriter.Write(s.Pos.x); _encodeWriter.Write(s.Pos.y); _encodeWriter.Write(s.Pos.z);
                _encodeWriter.Write(s.Yaw);
                _encodeWriter.Write(s.Scale);
                _encodeWriter.Write(s.State);
                _encodeWriter.Write(s.Flags);
            }
            _encodeWriter.Flush();
            return _encodeMs.ToArray();
        }

        public static bool TryDecode(byte[] frame, out Snapshot snapshot)
        {
            snapshot = null;
            if (frame == null || frame.Length < 4 || frame[0] != Magic || frame[1] != Version) return false;
            int count = frame[2] | (frame[3] << 8);
            if (count > 2000 || 4 + count * RecordBytes > frame.Length) return false;
            var snap = new Snapshot { Items = new List<Sample>(count) };
            int p = 4;
            for (int i = 0; i < count; i++, p += RecordBytes)
            {
                byte kind = frame[p];
                if (kind < KindTornado || kind > KindZombie) continue;
                ushort id = (ushort)(frame[p + 1] | (frame[p + 2] << 8));
                float x = BitConverter.ToSingle(frame, p + 3);
                float y = BitConverter.ToSingle(frame, p + 7);
                float z = BitConverter.ToSingle(frame, p + 11);
                float yaw = BitConverter.ToSingle(frame, p + 15);
                float scale = BitConverter.ToSingle(frame, p + 19);
                if (float.IsNaN(x) || float.IsNaN(y) || float.IsNaN(z) || float.IsInfinity(x) || float.IsInfinity(y) || float.IsInfinity(z)) continue;
                if (Mathf.Abs(x) > 50000f || Mathf.Abs(y) > 50000f || Mathf.Abs(z) > 50000f) continue;
                snap.Items.Add(new Sample
                {
                    Kind = kind,
                    Id = id,
                    Pos = new Vector3(x, y, z),
                    Yaw = float.IsNaN(yaw) || float.IsInfinity(yaw) ? 0f : yaw,
                    Scale = (float.IsNaN(scale) || float.IsInfinity(scale) || scale <= 0.001f || scale > 20f) ? 1f : scale,
                    State = frame[p + 23],
                    Flags = frame[p + 24]
                });
            }
            snapshot = snap;
            return true;
        }

        private static bool[] _usedScratch = new bool[64];

        public static bool SamePayload(List<Sample> a, List<Sample> b)
        {
            int ac = a != null ? a.Count : 0;
            int bc = b != null ? b.Count : 0;
            if (ac != bc) return false;
            if (ac == 0) return true;
            if (_usedScratch.Length < bc) _usedScratch = new bool[Math.Max(bc, _usedScratch.Length * 2)];
            Array.Clear(_usedScratch, 0, bc);
            for (int i = 0; i < ac; i++)
            {
                bool found = false;
                for (int j = 0; j < bc; j++)
                {
                    if (_usedScratch[j] || a[i].Kind != b[j].Kind || a[i].Id != b[j].Id) continue;
                    if ((a[i].Pos - b[j].Pos).sqrMagnitude > 0.04f) return false;
                    if (Mathf.Abs(Mathf.DeltaAngle(a[i].Yaw, b[j].Yaw)) > 3f) return false;
                    if (Mathf.Abs(a[i].Scale - b[j].Scale) > 0.02f) return false;
                    if (a[i].State != b[j].State || a[i].Flags != b[j].Flags) return false;
                    _usedScratch[j] = true;
                    found = true;
                    break;
                }
                if (!found) return false;
            }
            return true;
        }
    }

    // 录制端危险物快照采样: 5Hz 采集本地周围 320m 内的龙卷/大幽灵/森蕈僵尸, 有变化立即写, 静止时每 2s 心跳一次
    internal static class ReplayHazardSampler
    {
        private const float SampleIntervalSeconds = 0.2f;
        private const float IdleHeartbeatSeconds = 2f;

        private static FieldInfo _tornadoDyingFi;
        private static FieldInfo _mzCharFi;
        private static FieldInfo _gbReadyFi, _gbExplodingFi, _gbBurningFi, _gbDespawnTickFi, _gbLifetimeFi;

        private static Tornado[] _tornadoCache;
        private static float _nextTornadoScan;
        private static MushroomZombie[] _zombieCache;
        private static float _nextZombieScan;
        private static GhostBall[] _ghostCache;
        private static float _nextGhostScan;

        private static List<ReplayHazardProtocol.Sample> _lastWritten;
        private static readonly List<ReplayHazardProtocol.Sample> _curItems = new List<ReplayHazardProtocol.Sample>(32);
        private static float _lastWriteRealtime = -999f;
        private static bool _hasWrittenAny;

        public static void Reset()
        {
            _lastWritten = null;
            _lastWriteRealtime = -999f;
            _hasWrittenAny = false;
            _tornadoCache = null;
            _nextTornadoScan = 0f;
            _zombieCache = null;
            _nextZombieScan = 0f;
            _ghostCache = null;
            _nextGhostScan = 0f;
        }

        // elapsedMs 直接传入时间戳, 避免每次采样分配闭包委托
        public static void Tick(float nowRealtime, uint elapsedMs, Action<byte[]> enqueue)
        {
            try
            {
                if (enqueue == null) return;
                Character local = Character.localCharacter;
                if (local == null || local.data == null) return;

                _curItems.Clear();
                Vector3 origin = local.Center;
                float maxDistSq = ReplayHazardProtocol.MaxTrackDistance * ReplayHazardProtocol.MaxTrackDistance;

                CollectTornados(_curItems, origin, maxDistSq, nowRealtime);
                CollectGhostBalls(_curItems, origin, maxDistSq, nowRealtime);
                CollectZombies(_curItems, origin, maxDistSq, nowRealtime);

                bool changed = !_hasWrittenAny || !ReplayHazardProtocol.SamePayload(_lastWritten, _curItems);
                // 空场只写一次用于清场; 非空且内容不变时按 2s 心跳
                bool heartbeat = _curItems.Count > 0 && (nowRealtime - _lastWriteRealtime) >= IdleHeartbeatSeconds;
                if (!changed && !heartbeat) return;
                if (!changed && _curItems.Count == 0) return;
                if (changed && _curItems.Count == 0 && _hasWrittenAny && _lastWritten != null && _lastWritten.Count == 0) return;

                _lastWritten = new List<ReplayHazardProtocol.Sample>(_curItems);
                _lastWriteRealtime = nowRealtime;
                _hasWrittenAny = true;
                enqueue(ReplayHazardProtocol.Encode(_curItems));
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("replay.hazard.sample"))
                    PcsrLog.LogWarning("[PeakCSR] 危险物快照采样异常: " + DiagOnce.Describe(ex, "replay.hazard.sample"));
            }
        }

        private static void CollectTornados(List<ReplayHazardProtocol.Sample> items, Vector3 origin, float maxDistSq, float now)
        {
            if (_tornadoCache == null || now >= _nextTornadoScan)
            {
                _nextTornadoScan = now + 1.5f;
                try { _tornadoCache = UnityEngine.Object.FindObjectsByType<Tornado>(FindObjectsSortMode.None); }
                catch { _tornadoCache = new Tornado[0]; }
            }
            if (_tornadoDyingFi == null)
                _tornadoDyingFi = typeof(Tornado).GetField("dying", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            for (int i = 0; i < _tornadoCache.Length; i++)
            {
                Tornado t = _tornadoCache[i];
                if (t == null || !t.gameObject.activeInHierarchy) continue;
                Vector3 p = t.transform.position;
                if ((p - origin).sqrMagnitude > maxDistSq) continue;
                bool dying = ReadBool(_tornadoDyingFi, t, false);
                items.Add(new ReplayHazardProtocol.Sample
                {
                    Kind = ReplayHazardProtocol.KindTornado,
                    Id = StableId(t.gameObject, t.GetComponent<Photon.Pun.PhotonView>()),
                    Pos = p,
                    Yaw = t.transform.eulerAngles.y,
                    Scale = Mathf.Max(0.01f, t.transform.localScale.x),
                    State = dying ? (byte)1 : (byte)0,
                    Flags = 0
                });
            }
        }

        private static void CollectGhostBalls(List<ReplayHazardProtocol.Sample> items, Vector3 origin, float maxDistSq, float now)
        {
            // 大幽灵一场基本只有一只且 Spawner 有现成引用, 平时直接 O(1) 读取, 低频缓存兜底场景额外实例
            GhostBall current = GhostBallSpawner.Instance != null ? GhostBallSpawner.Instance.currentGhostBall : null;
            if (now >= _nextGhostScan || _ghostCache == null)
            {
                _nextGhostScan = now + 2f;
                try { _ghostCache = UnityEngine.Object.FindObjectsByType<GhostBall>(FindObjectsSortMode.None); }
                catch { _ghostCache = new GhostBall[0]; }
            }
            if ((current == null || (current.transform.position - origin).sqrMagnitude > maxDistSq)
                && (_ghostCache == null || _ghostCache.Length == 0)) return;

            if (_gbReadyFi == null) _gbReadyFi = AccessToolsField(typeof(GhostBall), "_readyToExplode");
            if (_gbExplodingFi == null) _gbExplodingFi = AccessToolsField(typeof(GhostBall), "exploding");
            if (_gbBurningFi == null) _gbBurningFi = AccessToolsField(typeof(GhostBall), "burning");
            if (_gbDespawnTickFi == null) _gbDespawnTickFi = AccessToolsField(typeof(GhostBall), "tickUntilDespawn");
            if (_gbLifetimeFi == null) _gbLifetimeFi = AccessToolsField(typeof(GhostBall), "lifetime");

            AddGhostBall(current, items, origin, maxDistSq);
            if (_ghostCache == null) return;
            for (int i = 0; i < _ghostCache.Length; i++)
            {
                GhostBall gb = _ghostCache[i];
                if (gb == null || ReferenceEquals(gb, current)) continue;
                AddGhostBall(gb, items, origin, maxDistSq);
            }
        }

        private static void AddGhostBall(GhostBall gb, List<ReplayHazardProtocol.Sample> items, Vector3 origin, float maxDistSq)
        {
            if (gb == null || !gb.gameObject.activeInHierarchy) return;
            Vector3 p = gb.transform.position;
            if ((p - origin).sqrMagnitude > maxDistSq) return;
            byte st = 0;
            if (ReadBool(_gbReadyFi, gb, false)) st |= 1;
            if (ReadBool(_gbExplodingFi, gb, false)) st |= 2;
            if (ReadBool(_gbBurningFi, gb, false)) st |= 4;
            float despawn = ReadFloat(_gbDespawnTickFi, gb, 0f);
            float life = ReadFloat(_gbLifetimeFi, gb, 1f);
            if (life > 1f && despawn + 1.5f >= life) st |= 8;

            float yaw = gb.body != null ? gb.body.eulerAngles.y : gb.transform.eulerAngles.y;
            items.Add(new ReplayHazardProtocol.Sample
            {
                Kind = ReplayHazardProtocol.KindGhostBall,
                Id = StableId(gb.gameObject, gb.photonView),
                Pos = p,
                Yaw = yaw,
                Scale = Mathf.Max(0.05f, gb.transform.localScale.x),
                State = st,
                Flags = 0
            });
        }

        private static void CollectZombies(List<ReplayHazardProtocol.Sample> items, Vector3 origin, float maxDistSq, float now)
        {
            // 僵尸数组低频缓存 (1s), 避免 5Hz 全场景 FindObjectsByType 扫描
            if (_zombieCache == null || now >= _nextZombieScan)
            {
                _nextZombieScan = now + 1f;
                try { _zombieCache = UnityEngine.Object.FindObjectsByType<MushroomZombie>(FindObjectsSortMode.None); }
                catch { _zombieCache = new MushroomZombie[0]; }
            }
            if (_zombieCache == null) return;
            if (_mzCharFi == null) _mzCharFi = AccessToolsField(typeof(MushroomZombie), "character");

            for (int i = 0; i < _zombieCache.Length; i++)
            {
                MushroomZombie z = _zombieCache[i];
                if (z == null || !z.gameObject.activeInHierarchy) continue;
                Character ch = _mzCharFi != null ? _mzCharFi.GetValue(z) as Character : null;
                if (ch == null) ch = z.GetComponent<Character>();
                Vector3 center = ch != null ? ch.Center : z.transform.position + Vector3.up;
                if ((center - origin).sqrMagnitude > maxDistSq) continue;

                float yaw = ch != null && ch.data != null ? ch.data.lookValues.x : z.transform.eulerAngles.y;
                byte flags = 0;
                if (ch != null && ch.data != null && ch.data.isSprinting) flags |= 1;
                if (!z.isNPCZombie) flags |= 2;
                if (z.visible) flags |= 4;

                items.Add(new ReplayHazardProtocol.Sample
                {
                    Kind = ReplayHazardProtocol.KindZombie,
                    Id = StableId(z.gameObject, z.photonView),
                    Pos = center,
                    Yaw = yaw,
                    Scale = 1f,
                    State = (byte)z.currentState,
                    Flags = flags
                });
            }
        }

        // id < 0x8000: 真实 PhotonView ViewID (同一房间跨机器全局唯一, 回放端跨轨按同 id 合并)
        // id >= 0x8000: 本地伪随机 InstanceID 或大 ViewID 折叠值 (跨机器不保证同一物体, 回放端按轨道来源位隔离)
        private static ushort StableId(GameObject go, Photon.Pun.PhotonView pv)
        {
            int vid = pv != null ? pv.ViewID : 0;
            if (vid > 0 && vid <= 0x7FFF) return (ushort)vid;
            return (ushort)(((go.GetInstanceID() & 0x7FFF) | 0x8000));
        }

        private static FieldInfo AccessToolsField(Type t, string name)
        {
            return t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        }

        private static bool ReadBool(FieldInfo fi, object obj, bool fallback)
        {
            try { return fi != null && (bool)fi.GetValue(obj); } catch { return fallback; }
        }

        private static float ReadFloat(FieldInfo fi, object obj, float fallback)
        {
            try { return fi != null ? (float)fi.GetValue(obj) : fallback; } catch { return fallback; }
        }
    }
}
