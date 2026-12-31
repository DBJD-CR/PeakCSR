using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace PeakCSR
{
    // PCSR 观战世界同步协议: 与 Go live-server/internal/live/ranked_world_sync.go 严格对应
    // 不修改 RANKED 原生 14 字段 LiveFrame, 原版客户端收到 0x50 帧直接忽略
    internal static class SpectatorWorldProtocol
    {
        public const byte Magic = 0x50;
        public const byte MsgUpsert = 0x01;
        public const byte MsgRemove = 0x02;
        public const byte MsgClear = 0x03;
        public const byte MsgEvent = 0x04;
        public const byte MsgResync = 0x05;

        public const byte KindItem = 0x01;        // A 类: 地面/飞行中的物理道具 (含踏板菇、曲迁菇、掉落装备)
        public const byte KindRope = 0x02;        // B 类: 全状态绳索 (线轴中/已锚定/自由垂落)
        public const byte KindVine = 0x03;        // B 类: 玩家射出的锁链/藤蔓 (非场景原生)
        public const byte KindBeanVine = 0x04;    // B 类: 魔豆藤 (生长中的魔法藤蔓)
        public const byte KindCannon = 0x05;      // C 类: 玩家摆出的童子军大炮
        public const byte KindAntiSphere = 0x06;  // C 类: 反重力炮打出的反重力球
        public const byte KindLuggage = 0x07;     // 原生设施: 该选手世界里已开启的行李箱 (id = 场景 PhotonView ViewID)
        public const byte KindPlayerFx = 0x08;    // 选手级状态: 麻木/致盲/骷髅形态/护符光环 (id 固定 0)
        public const byte FxFlagNumb = 0x01;
        public const byte FxFlagBlind = 0x02;
        public const byte FxFlagSkeleton = 0x04;  // 骸骨之书骷髅形态: flags bit2
        public const byte KindProp = 0x09;        // 静态放置设施: 绳锚 (RopeAnchor) / 锤入岩钉等纯外观 prefab
        public const byte KindHook = 0x0A;        // 救援钩爪 (RescueHook) 拉拽中的钩爪链 (startPos + endPos)
        public const byte KindBalloon = 0x0B;     // 选手身上绑的气球 (TiedBalloon 位置 + 颜色索引)
        public const byte KindCampfire = 0x0C;    // 场景中已点燃的篝火 (位置匹配本地地图篝火做纯视觉点燃)

        // Event 子类型
        public const byte EvtCloneShot = 0x01;    // 复制枪光束与成功/失败粒子
        public const byte EvtCannonLight = 0x02;  // 大炮引信点燃 (精确对齐引信动画/粒子/音效)

        public const int MaxBatchRecords = 96;
        public const int MaxWireBytes = 12000;

        // Go 端 3 字节键: byte0=kind, byte1=idLo, byte2=idHi -> 客户端键用 uint32 原样表达 (key = kind | id<<8)
        public static uint KeyOfId(byte kind, ushort id) => (uint)(kind | (id << 8));

        // 行李箱位置量化键 (0.5m 网格精度), 跨机器匹配同一地图原生箱子
        public static long LuggageKeyOf(float x, float y, float z)
        {
            long qx = (long)Math.Round(x * 2.0);
            long qy = (long)Math.Round(y * 2.0);
            long qz = (long)Math.Round(z * 2.0);
            return ((qx & 0xFFFFF) << 40) ^ ((qy & 0xFFFFF) << 20) ^ (qz & 0xFFFFF);
        }

        public struct RecordView
        {
            public uint Key;      // (id << 8) | kind
            public ushort Id;     // 本地 id
            public byte Kind;
            public int Offset;    // 负载在帧内的起始偏移
            public int Length;    // 负载字节长度
        }

        public static void WriteVec3(BinaryWriter w, UnityEngine.Vector3 v)
        {
            w.Write(v.x); w.Write(v.y); w.Write(v.z);
        }

        public static UnityEngine.Vector3 ReadVec3(BinaryReader r)
        {
            float x = r.ReadSingle(), y = r.ReadSingle(), z = r.ReadSingle();
            if (float.IsNaN(x) || float.IsNaN(y) || float.IsNaN(z) ||
                MathfAbs(x) > 200000f || MathfAbs(y) > 200000f || MathfAbs(z) > 200000f)
                return UnityEngine.Vector3.zero;
            return new UnityEngine.Vector3(x, y, z);
        }

        private static float MathfAbs(float v) => v < 0 ? -v : v;

        public static void WriteQuatCompact(BinaryWriter w, UnityEngine.Quaternion q)
        {
            if (q.w < 0f) { q = new UnityEngine.Quaternion(-q.x, -q.y, -q.z, -q.w); }
            w.Write(ToSByte(q.x)); w.Write(ToSByte(q.y)); w.Write(ToSByte(q.z)); w.Write(ToSByte(q.w));
        }

        private static byte ToSByte(float v)
        {
            int n = (int)Math.Round(v * 127f);
            if (n < -127) n = -127;
            if (n > 127) n = 127;
            return unchecked((byte)(sbyte)n);
        }

        public static UnityEngine.Quaternion ReadQuatCompact(BinaryReader r)
        {
            float x = unchecked((sbyte)r.ReadByte()) / 127f;
            float y = unchecked((sbyte)r.ReadByte()) / 127f;
            float z = unchecked((sbyte)r.ReadByte()) / 127f;
            float w = unchecked((sbyte)r.ReadByte()) / 127f;
            UnityEngine.Quaternion q = new UnityEngine.Quaternion(x, y, z, w);
            float m = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (m < 0.0001f) return UnityEngine.Quaternion.identity;
            return UnityEngine.Quaternion.Normalize(q);
        }

        private static readonly Dictionary<string, byte[]> Utf8Cache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private static readonly byte[] EmptyBytes = new byte[0];

        public static void WriteString(BinaryWriter w, string s)
        {
            byte[] bytes;
            if (string.IsNullOrEmpty(s))
            {
                bytes = EmptyBytes;
            }
            else if (!Utf8Cache.TryGetValue(s, out bytes))
            {
                byte[] encoded = Encoding.UTF8.GetBytes(s);
                bytes = encoded.Length > 48 ? SlicePrefix(encoded, 48) : encoded;
                if (Utf8Cache.Count >= 1024) Utf8Cache.Clear();
                Utf8Cache[s] = bytes;
            }
            int len = bytes.Length > 48 ? 48 : bytes.Length;
            w.Write((byte)len);
            if (len > 0) w.Write(bytes, 0, len);
        }

        private static byte[] SlicePrefix(byte[] src, int len)
        {
            byte[] dst = new byte[len];
            Array.Copy(src, dst, len);
            return dst;
        }

        public static string ReadString(BinaryReader r)
        {
            int len = r.ReadByte();
            if (len == 0) return "";
            return Encoding.UTF8.GetString(r.ReadBytes(len), 0, len);
        }

        // 零中间字节数组读取: 直接从原始帧按偏移解码 UTF8
        public static string ReadStringFromSpan(byte[] buf, int offset, int len, ref int pos)
        {
            if (pos >= offset + len) throw new EndOfStreamException();
            int slen = buf[pos++];
            if (slen == 0) return "";
            if (slen > 48 || pos + slen > offset + len) throw new EndOfStreamException();
            string s = Encoding.UTF8.GetString(buf, pos, slen);
            pos += slen;
            return s;
        }

        public static void WriteStringToSpan(byte[] dst, ref int pos, string s)
        {
            byte[] bytes;
            if (string.IsNullOrEmpty(s)) bytes = EmptyBytes;
            else if (!Utf8Cache.TryGetValue(s, out bytes))
            {
                byte[] encoded = Encoding.UTF8.GetBytes(s);
                bytes = encoded.Length > 48 ? SlicePrefix(encoded, 48) : encoded;
                if (Utf8Cache.Count >= 1024) Utf8Cache.Clear();
                Utf8Cache[s] = bytes;
            }
            int n = bytes.Length > 48 ? 48 : bytes.Length;
            dst[pos++] = (byte)n;
            if (n > 0) { Array.Copy(bytes, 0, dst, pos, n); pos += n; }
        }

        public static string CultureInv(float v) => v.ToString(CultureInfo.InvariantCulture);

        public static byte[] BuildUpsertFrame(List<byte[]> records, int start, int count)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write(Magic);
                w.Write(MsgUpsert);
                w.Write((ushort)count);
                for (int i = 0; i < count; i++)
                {
                    byte[] r = records[start + i];
                    w.Write((ushort)r.Length);
                    w.Write(r, 0, r.Length);
                }
                return ms.ToArray();
            }
        }

        public static byte[] BuildRemoveFrame(List<uint> keys, int start, int count)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write(Magic);
                w.Write(MsgRemove);
                w.Write((ushort)count);
                for (int i = 0; i < count; i++)
                {
                    uint k = keys[start + i];
                    w.Write((byte)(k & 0xFF));
                    w.Write((byte)((k >> 8) & 0xFF));
                    w.Write((byte)((k >> 16) & 0xFF));
                }
                return ms.ToArray();
            }
        }

        public static byte[] BuildSimpleFrame(byte type)
        {
            return new byte[] { Magic, type };
        }

        public static byte[] BuildEventFrame(byte evtType, Action<BinaryWriter> writePayload)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write(Magic);
                w.Write(MsgEvent);
                w.Write(evtType);
                writePayload(w);
                return ms.ToArray();
            }
        }

        public static bool TryParseRecord(byte[] raw, int offset, int length, out RecordView rec)
        {
            rec = default;
            if (length < 3 || raw == null || offset + length > raw.Length) return false;
            byte kind = raw[offset];
            ushort id = (ushort)(raw[offset + 1] | (raw[offset + 2] << 8));
            rec = new RecordView
            {
                Kind = kind,
                Id = id,
                Key = KeyOfId(kind, id),
                Offset = offset + 3,
                Length = length - 3
            };
            return true;
        }
    }
}
