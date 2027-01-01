using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Peak.Afflictions;
using Photon.Pun;
using RankedPeak.Live;
using RankedPeak.Tracking;
using UnityEngine;
using UnityEngine.Rendering;

namespace PeakCSR
{
    // 观战端纯视觉世界渲染器:
    //  1) 接收 0x50 世界帧, 按 (ownerSlot, key) 隔离保存实体与位置插值缓冲
    //  2) 按配置「只看跟随选手」(默认) 或「全场显示按选手配色区分」过滤显隐
    //  3) 所有生成物剥离玩法脚本/Collider/Rigidbody/PhotonView, 保留网格材质、Animator、ParticleSystem、LineRenderer
    //  4) 原生设施 (行李箱开盖状态) 跟随当前观看选手
    //  5) 隐藏/清理本机跑完转观战前遗留在场景里的旧实体, 防止与同步过来的世界串台
    internal static class SpectatorWorldView
    {
        private sealed class RemoteItem
        {
            public uint Key;
            public ushort Id;
            public byte Kind;
            public GameObject Root;
            public Vector3 TargetPos;
            public Vector3 PrevPos;
            public Quaternion TargetRot;
            public Quaternion PrevRot;
            public Vector3 SmoothPos;
            public Quaternion SmoothRot;
            public float LastUpdateAt;
            public float CreatedAt;
            public int PrefabId;
            public Vector3 Scale = Vector3.one;
            public Vector3 RootScale = Vector3.one;
            public bool TrailOn;
            public bool AppliedTrailOn;

            // 特殊类型状态缓存
            public string PrefabName;
            public Vector3 PointA, PointB, PointMid;
            public float FireTime = 3f;
            public bool Lit;
            public float LitStartAt;
            public float Radius = 5f;
            public float Lifetime = 10f;
            public Transform[] Bones;
            public Vector3[] TargetBones;
            public Quaternion[] TargetBoneRots;
            public bool[] TargetBoneScaleOn;
            public Vector3[] CurrentBones;
            public Quaternion[] CurrentBoneRots;
            public Renderer SkinnedRenderer;
            public Material OwnedRopeMat;
            public Material SpoolMat;
            public Material RopeMat;
            public Material OwnedMat;
            public bool HasPosition;
            public Transform ScaleTarget;
            public Quaternion OriginRot = Quaternion.identity;
            public float MeshLength = 40f;
            public string PrefabOriginPath = "";
            public int LastDataHash;
            public int BuiltDataHash = -1;
            public bool FuseStarted;
            public bool FirePlayed;
            public long LuggageKey;
            public Vector3 AppliedPos;
            public Quaternion AppliedRot = Quaternion.identity;
            public Vector3 AppliedScale = Vector3.one;
            public float AppliedRopeCutoff = -1f;
            public float AppliedCannonAngle = float.NaN;
            public readonly List<Material> OwnedRuntimeMats = new List<Material>();
        }

        private sealed class SlotWorld
        {
            public byte Slot;
            public string SteamId = "";
            public readonly Dictionary<uint, RemoteItem> Items = new Dictionary<uint, RemoteItem>();
            public byte FxFlags;
            public float BlindRemain;
            public int AmuletBits;
            public float FxExpireAt;
            public float LastHeardAt;
        }

        private static readonly Dictionary<byte, SlotWorld> Worlds = new Dictionary<byte, SlotWorld>();
        private static Transform _holderRoot;
        private static bool _activeLastFrame;
        private static byte _lastFocusSlot = 255;
        private static bool _resyncRequested;

        // 原生设施跟随: key = 场景 Luggage PhotonView ViewID
        private static readonly HashSet<int> OpenLuggageIds = new HashSet<int>();
        private static readonly Dictionary<int, Luggage> KnownLuggage = new Dictionary<int, Luggage>();
        private static readonly Dictionary<int, bool> SavedLuggageState = new Dictionary<int, bool>();
        private static float _nextLuggageApply;

        // 本地残局隐藏扫描间隔
        private static float _nextLocalSweepAt;

        // 特效对象池与生命周期管理
        private sealed class TempEffect
        {
            public GameObject Root;
            public float ExpireAt;
            public bool OwnsMaterials = true;
        }
        private static readonly List<TempEffect> TempEffects = new List<TempEffect>();

        private static int BuildBudgetRemaining;
        private static float BuildBudgetWindow;

        // 回放模式适配: 回放引擎开启时无需真实房间与 WS 观战态, 时钟统一走回放时钟
        internal static bool ReplayModeActive;
        internal static bool IsSeekRebuild;
        internal static float ReplayElapsedSeconds;
        private static float NowSeconds { get { return ReplayModeActive ? ReplayElapsedSeconds : Time.unscaledTime; } }

        public static bool IsActive()
        {
            if (ReplayModeActive) return true;
            try
            {
                return SpectatorWorldTransport.IsWorldSyncEnabled()
                    && PcsrLiveRaceGate.IsPcsrRoom()
                    && PcsrLiveRaceGate.IsWatchingOthers();
            }
            catch { return false; }
        }

        public static void SetReplayFocus(byte ownerSlot, bool hasFocus)
        {
            _replayFocusSlot = hasFocus ? ownerSlot : (byte)255;
        }
        private static byte _replayFocusSlot = 255;

        // 回放直接灌帧入口: 绕开下行网络帧解析里的重复处理, 支持首帧立即构建可见实体
        public static void TickForReplay()
        {
            Tick(LiveGhostManager.Instance);
        }

        public static bool ShowAllPlacements
        {
            get
            {
                if (ShowAllPlacementsOverride.HasValue) return ShowAllPlacementsOverride.Value;
                Plugin p = Plugin.Instance;
                return p != null && p.SpectatorPlacementShowAll != null && p.SpectatorPlacementShowAll.Value;
            }
        }

        // 每帧维护按 (slot, kind) 分桶的轻量代表点缓存, 避免原生放置物桥逐个 visual 全表扫字典 (O(N*M) -> O(N*K))
        private static readonly Dictionary<ulong, List<Vector3>> _nearbyBuckets = new Dictionary<ulong, List<Vector3>>();
        private static int _nearbyBucketFrame = -1;

        private static void RebuildNearbyBuckets()
        {
            int frame = Time.frameCount;
            if (frame == _nearbyBucketFrame) return;
            _nearbyBucketFrame = frame;
            foreach (KeyValuePair<ulong, List<Vector3>> kv in _nearbyBuckets) kv.Value.Clear();

            foreach (KeyValuePair<byte, SlotWorld> kv in Worlds)
            {
                byte slot = kv.Key;
                foreach (KeyValuePair<uint, RemoteItem> entry in kv.Value.Items)
                {
                    RemoteItem ri = entry.Value;
                    if (ri.Root == null) continue;
                    byte kind = ri.Kind;
                    if (kind != SpectatorWorldProtocol.KindVine && kind != SpectatorWorldProtocol.KindBeanVine && kind != SpectatorWorldProtocol.KindRope)
                        continue;
                    ulong bkey = ((ulong)slot << 8) | kind;
                    if (!_nearbyBuckets.TryGetValue(bkey, out List<Vector3> list))
                    {
                        list = new List<Vector3>(8);
                        _nearbyBuckets[bkey] = list;
                    }
                    Vector3 p = kind == SpectatorWorldProtocol.KindRope && ri.TargetBones != null && ri.TargetBones.Length > 0
                        ? ri.TargetBones[0] : (kind == SpectatorWorldProtocol.KindBeanVine ? ri.TargetPos : ri.PointA);
                    list.Add(p);
                }
            }
        }

        public static bool HasBuiltNearbyRemote(byte slot, byte kind, Vector3 pointA, float radiusM)
        {
            RebuildNearbyBuckets();
            ulong bkey = ((ulong)slot << 8) | kind;
            if (!_nearbyBuckets.TryGetValue(bkey, out List<Vector3> list) || list == null) return false;
            float r2 = radiusM * radiusM;
            for (int i = 0; i < list.Count; i++)
                if ((list[i] - pointA).sqrMagnitude <= r2) return true;
            return false;
        }

        public static bool HasNearbyRemote(byte slot, byte kind, Vector3 pointA, float radiusM)
        {
            RebuildNearbyBuckets();
            ulong bkey = ((ulong)slot << 8) | kind;
            if (!_nearbyBuckets.TryGetValue(bkey, out List<Vector3> list) || list == null) return false;
            float r2 = radiusM * radiusM;
            for (int i = 0; i < list.Count; i++)
            {
                if ((list[i] - pointA).sqrMagnitude <= r2) return true;
            }
            return false;
        }

        private static void ApplyOwnedTint(GameObject go, int cook, byte slot, RemoteItem item)
        {
            Renderer[] rends = go.GetComponentsInChildren<Renderer>(true);
            bool applyCook = cook > 0;
            bool applySlot = ShowAllPlacements;
            if (!applyCook && !applySlot) return;
            Color slotTint = SlotTint(slot);
            for (int r = 0; r < rends.Length; r++)
            {
                Renderer rd = rends[r];
                if (rd == null) continue;
                Material[] shared = rd.sharedMaterials;
                Material[] owned = new Material[shared.Length];
                bool changed = false;
                for (int i = 0; i < shared.Length; i++)
                {
                    Material m = shared[i];
                    if (m == null) continue;
                    // 如果该材质已是本 RemoteItem 拥有的实例, 直接改; 否则克隆并登记以便销毁时回收
                    if (!item.OwnedRuntimeMats.Contains(m))
                    {
                        m = new Material(m);
                        item.OwnedRuntimeMats.Add(m);
                        owned[i] = m;
                        changed = true;
                    }
                    else
                    {
                        owned[i] = m;
                    }
                    if (applyCook)
                    {
                        Color tint = ItemCooking.GetCookColor(Mathf.Clamp(cook, 0, 12));
                        if (m.HasProperty("_Tint")) m.SetColor("_Tint", tint);
                        else if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", tint * m.GetColor("_BaseColor"));
                    }
                    else if (applySlot)
                    {
                        if (m.HasProperty("_BaseColor"))
                            m.SetColor("_BaseColor", Color.Lerp(m.GetColor("_BaseColor"), slotTint, 0.35f));
                        else if (m.HasProperty("_Color"))
                            m.SetColor("_Color", Color.Lerp(m.GetColor("_Color"), slotTint, 0.35f));
                    }
                }
                if (changed) rd.sharedMaterials = owned;
            }
        }

        private static void SetTransformIfChanged(RemoteItem item, Vector3 pos, Quaternion rot, Vector3 scale, bool force = false)
        {
            if (item.Root == null) return;
            Transform t = item.Root.transform;
            if (force || (t.position - pos).sqrMagnitude > 0.000001f || Quaternion.Angle(t.rotation, rot) > 0.05f)
            {
                t.SetPositionAndRotation(pos, rot);
                item.AppliedPos = pos;
                item.AppliedRot = rot;
            }
            if (force || (t.localScale - scale).sqrMagnitude > 0.000001f)
            {
                t.localScale = scale;
                item.AppliedScale = scale;
            }
        }

        public static byte GetFocusAmuletBits(byte focusSlot)
        {
            SlotWorld sw;
            return Worlds.TryGetValue(focusSlot, out sw) && sw != null ? (byte)(sw.AmuletBits & 0xFF) : (byte)0;
        }

        // 选手当前是否处于骸骨之书骷髅形态 (回放 ownerSlot=轨道索引, 实时观战 ownerSlot=选手槽位; 2s 保活刷新)
        public static bool IsPlayerSkeleton(byte slot)
        {
            if (slot == 255) return false;
            SlotWorld sw;
            return Worlds.TryGetValue(slot, out sw) && sw != null
                && (sw.FxFlags & SpectatorWorldProtocol.FxFlagSkeleton) != 0;
        }

        public static void TryGetFocusFx(byte focusSlot, out byte fxFlags, out float blindRemain, out float age)
        {
            fxFlags = 0; blindRemain = 0f; age = 999f;
            if (focusSlot == 255) return;
            SlotWorld sw;
            if (Worlds.TryGetValue(focusSlot, out sw) && sw != null)
            {
                age = NowSeconds - (sw.FxExpireAt - 4f);
                fxFlags = sw.FxFlags;
                blindRemain = sw.BlindRemain;
            }
        }

        public static bool IsPointInAntiSphere(byte focusSlot, Vector3 p)
        {
            float now = NowSeconds;
            SlotWorld sw;
            if (!Worlds.TryGetValue(focusSlot, out sw) || sw == null) return false;
            foreach (KeyValuePair<uint, RemoteItem> e in sw.Items)
            {
                RemoteItem it = e.Value;
                if (it.Kind != SpectatorWorldProtocol.KindAntiSphere) continue;
                if (!ReplayModeActive && now - it.LastUpdateAt > 12f) continue;
                if ((p - it.SmoothPos).sqrMagnitude <= it.Radius * it.Radius) return true;
            }
            return false;
        }

        // ---------- 接收解析 (主线程执行, 只更新数据, 不在解析时 Instantiate 防卡顿) ----------

        public static void OnWorldFrame(byte[] frame)
        {
            if (frame == null || frame.Length < 2) return;
            byte msgType = frame[1];
            if (!ReplayModeActive && msgType == SpectatorWorldProtocol.MsgResync)
            {
                SpectatorWorldSender.RequestFullResync();
                return;
            }
            if (frame.Length < 3) return;
            byte ownerSlot = frame[2];

            if (!IsActive())
            {
                return;
            }

            if (msgType == SpectatorWorldProtocol.MsgClear)
            {
                SlotWorld sw;
                if (Worlds.TryGetValue(ownerSlot, out sw))
                {
                    ClearSlotVisuals(sw);
                    Worlds.Remove(ownerSlot);
                }
                return;
            }

            SlotWorld slotWorld = EnsureSlot(ownerSlot);
            slotWorld.LastHeardAt = NowSeconds;

            if (msgType == SpectatorWorldProtocol.MsgRemove)
            {
                if (frame.Length < 5) return;
                int count = frame[3] | (frame[4] << 8);
                int pos = 5;
                for (int i = 0; i < count && pos + 3 <= frame.Length; i++)
                {
                    uint key = (uint)(frame[pos] | (frame[pos + 1] << 8) | (frame[pos + 2] << 16));
                    pos += 3;
                    RemoveRemoteItem(slotWorld, key);
                }
            }
            else if (msgType == SpectatorWorldProtocol.MsgUpsert)
            {
                if (frame.Length < 5) return;
                int count = frame[3] | (frame[4] << 8);
                int pos = 5;
                for (int i = 0; i < count && pos + 2 <= frame.Length; i++)
                {
                    int len = frame[pos] | (frame[pos + 1] << 8);
                    pos += 2;
                    if (len < 3 || pos + len > frame.Length) break;
                    SpectatorWorldProtocol.RecordView rec;
                    if (SpectatorWorldProtocol.TryParseRecord(frame, pos, len, out rec))
                        ApplyRecord(frame, slotWorld, rec);
                    pos += len;
                }
            }
            else if (msgType == SpectatorWorldProtocol.MsgEvent)
            {
                HandleEvent(ownerSlot, frame, 3, frame.Length - 3);
            }
        }

        private static SlotWorld EnsureSlot(byte slot)
        {
            SlotWorld sw;
            if (!Worlds.TryGetValue(slot, out sw))
            {
                sw = new SlotWorld { Slot = slot };
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn != null && conn.PeerSteamIds != null && conn.PeerSteamIds.TryGetValue(slot, out string sid))
                    sw.SteamId = sid ?? "";
                Worlds[slot] = sw;
            }
            return sw;
        }

        private static void ApplyRecord(byte[] frame, SlotWorld sw, SpectatorWorldProtocol.RecordView rec)
        {
            int o = rec.Offset;
            if (rec.Kind == SpectatorWorldProtocol.KindPlayerFx)
            {
                if (rec.Length >= 6)
                {
                    sw.FxFlags = frame[o];
                    sw.BlindRemain = BitConverter.ToSingle(frame, o + 1);
                    sw.AmuletBits = frame[o + 5];
                    sw.FxExpireAt = NowSeconds + 4f;
                }
                return;
            }

            if (rec.Kind == SpectatorWorldProtocol.KindLuggage)
            {
                if (rec.Length >= 12)
                {
                    long lkey = SpectatorWorldProtocol.LuggageKeyOf(
                        BitConverter.ToSingle(frame, o),
                        BitConverter.ToSingle(frame, o + 4),
                        BitConverter.ToSingle(frame, o + 8));
                    RemoteItem li;
                    if (!sw.Items.TryGetValue(rec.Key, out li) || li == null)
                    {
                        li = new RemoteItem { Key = rec.Key, Id = rec.Id, Kind = rec.Kind, LastUpdateAt = NowSeconds, CreatedAt = NowSeconds };
                        sw.Items[rec.Key] = li;
                    }
                    li.LuggageKey = lkey;
                    li.LastUpdateAt = NowSeconds;
                }
                return;
            }

            if (rec.Kind == SpectatorWorldProtocol.KindCampfire)
            {
                if (rec.Length >= 12)
                {
                    long ckey = SpectatorWorldProtocol.LuggageKeyOf(
                        BitConverter.ToSingle(frame, o),
                        BitConverter.ToSingle(frame, o + 4),
                        BitConverter.ToSingle(frame, o + 8));
                    RemoteItem ci;
                    if (!sw.Items.TryGetValue(rec.Key, out ci) || ci == null)
                    {
                        ci = new RemoteItem { Key = rec.Key, Id = rec.Id, Kind = rec.Kind, LastUpdateAt = NowSeconds, CreatedAt = NowSeconds };
                        sw.Items[rec.Key] = ci;
                    }
                    ci.LuggageKey = ckey;
                    ci.LastUpdateAt = NowSeconds;
                }
                return;
            }

            RemoteItem item;
            bool isNew = !sw.Items.TryGetValue(rec.Key, out item) || item == null;
            if (isNew)
            {
                item = new RemoteItem { Key = rec.Key, Id = rec.Id, Kind = rec.Kind, LastUpdateAt = NowSeconds, CreatedAt = NowSeconds };
                sw.Items[rec.Key] = item;
            }
            try
            {
                ParsePayload(item, frame, o, rec.Length);
            }
            catch { }
        }

        private static ushort U16(byte[] b, int p) => (ushort)(b[p] | (b[p + 1] << 8));
        private static float F32(byte[] b, int p) => BitConverter.ToSingle(b, p);

        private static Vector3 Vec3Span(byte[] b, int end, ref int p)
        {
            if (p + 12 > end) throw new EndOfStreamException();
            Vector3 v = new Vector3(F32(b, p), F32(b, p + 4), F32(b, p + 8));
            p += 12;
            if (float.IsNaN(v.x) || float.IsNaN(v.y) || float.IsNaN(v.z) ||
                Mathf.Abs(v.x) > 200000f || Mathf.Abs(v.y) > 200000f || Mathf.Abs(v.z) > 200000f)
                return Vector3.zero;
            return v;
        }

        private static Quaternion QuatSpan(byte[] b, int end, ref int p)
        {
            if (p + 4 > end) throw new EndOfStreamException();
            float x = unchecked((sbyte)b[p]) / 127f;
            float y = unchecked((sbyte)b[p + 1]) / 127f;
            float z = unchecked((sbyte)b[p + 2]) / 127f;
            float w = unchecked((sbyte)b[p + 3]) / 127f;
            p += 4;
            Quaternion q = new Quaternion(x, y, z, w);
            float m = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            return m < 0.0001f ? Quaternion.identity : Quaternion.Normalize(q);
        }

        // 零分配按偏移解析: 不再为每条记录 new MemoryStream / BinaryReader / bool[] / 字符串临时字节数组
        private static void ParsePayload(RemoteItem item, byte[] data, int offset, int length)
        {
            int p = offset, end = offset + length;
            if (p >= end) return;
            switch (item.Kind)
            {
                case SpectatorWorldProtocol.KindItem:
                    {
                        if (p + 2 > end) break;
                        ushort prefabItemId = U16(data, p); p += 2;
                        Vector3 pos = Vec3Span(data, end, ref p);
                        Quaternion rot = QuatSpan(data, end, ref p);
                        if (p + 3 > end) break;
                        byte cook = data[p++];
                        byte flags = data[p++];
                        float scalePct = data[p++];
                        string prefabName = SpectatorWorldProtocol.ReadStringFromSpan(data, offset, length, ref p);
                        SetTarget(item, pos, rot);
                        item.PrefabId = prefabItemId;
                        item.PrefabName = prefabName;
                        item.TrailOn = (flags & 1) != 0;
                        float sc = Mathf.Clamp(scalePct / 100f, 0.1f, 3f);
                        item.Scale = new Vector3(sc, sc, sc);
                        item.LastDataHash = (int)prefabItemId | (cook << 16);
                        break;
                    }
                case SpectatorWorldProtocol.KindRope:
                    {
                        string prefab = SpectatorWorldProtocol.ReadStringFromSpan(data, offset, length, ref p);
                        if (p + 1 + 12 + 4 + 4 + 1 > end) break;
                        byte state = data[p++];
                        Vector3 startPt = Vec3Span(data, end, ref p);
                        Quaternion startRot = QuatSpan(data, end, ref p);
                        float cutoff = F32(data, p); p += 4;
                        int boneCount = data[p++];
                        item.PrefabName = prefab;
                        item.PrefabId = state;
                        item.PointA = startPt;
                        item.Scale = new Vector3(cutoff, 0f, 0f);
                        Vector3[] targets = item.TargetBones != null && item.TargetBones.Length == boneCount
                            ? item.TargetBones : new Vector3[boneCount];
                        Quaternion[] rots = item.TargetBoneRots != null && item.TargetBoneRots.Length == boneCount
                            ? item.TargetBoneRots : new Quaternion[boneCount];
                        bool[] scales = item.TargetBoneScaleOn != null && item.TargetBoneScaleOn.Length == boneCount
                            ? item.TargetBoneScaleOn : new bool[boneCount];
                        for (int i = 0; i < boneCount; i++)
                        {
                            targets[i] = Vec3Span(data, end, ref p);
                            rots[i] = QuatSpan(data, end, ref p);
                            scales[i] = p < end ? data[p++] != 0 : true;
                        }
                        item.TargetBones = targets;
                        item.TargetBoneRots = rots;
                        item.TargetBoneScaleOn = scales;
                        SetTarget(item, targets.Length > 0 ? targets[0] : startPt, startRot);
                        break;
                    }
                case SpectatorWorldProtocol.KindVine:
                    {
                        string prefab = SpectatorWorldProtocol.ReadStringFromSpan(data, offset, length, ref p);
                        Vector3 from = Vec3Span(data, end, ref p);
                        Vector3 to = Vec3Span(data, end, ref p);
                        Vector3 mid = Vec3Span(data, end, ref p);
                        float meshLen = p + 4 <= end ? F32(data, p) : 40f;
                        item.PrefabName = prefab;
                        item.PointA = from;
                        item.PointB = to;
                        item.PointMid = mid;
                        item.MeshLength = Mathf.Clamp(meshLen, 1f, 500f);
                        item.LastDataHash = from.GetHashCode() ^ to.GetHashCode() ^ (int)Mathf.Round(mid.y * 100f);
                        SetTarget(item, from, Quaternion.identity);
                        break;
                    }
                case SpectatorWorldProtocol.KindBeanVine:
                    {
                        string prefab = SpectatorWorldProtocol.ReadStringFromSpan(data, offset, length, ref p);
                        Vector3 pos = Vec3Span(data, end, ref p);
                        Quaternion rot = QuatSpan(data, end, ref p);
                        Vector3 scale = Vec3Span(data, end, ref p);
                        Quaternion vRot = p + 4 <= end ? QuatSpan(data, end, ref p) : Quaternion.identity;
                        string originPath = p + 1 <= end ? SpectatorWorldProtocol.ReadStringFromSpan(data, offset, length, ref p) : "";
                        item.PrefabName = prefab;
                        item.Scale = scale;
                        item.OriginRot = vRot;
                        item.PrefabOriginPath = originPath;
                        SetTarget(item, pos, rot);
                        break;
                    }
                case SpectatorWorldProtocol.KindCannon:
                    {
                        Vector3 pos = Vec3Span(data, end, ref p);
                        Quaternion rot = QuatSpan(data, end, ref p);
                        if (p + 6 > end) break;
                        float angleOff = F32(data, p); p += 4;
                        bool lit = data[p++] != 0;
                        float fireTime = F32(data, p); p += 4;
                        item.FireTime = Mathf.Clamp(fireTime, 0.5f, 15f);
                        item.LastDataHash = Mathf.RoundToInt(angleOff * 10f);
                        item.Scale = new Vector3(angleOff, 0f, 0f);
                        bool justLit = lit && !item.Lit;
                        item.Lit = lit;
                        SetTarget(item, pos, rot);
                        if (justLit) StartCannonFuse(item);
                        if (!lit && item.FuseStarted)
                        {
                            item.FuseStarted = false;
                            item.FirePlayed = false;
                            item.LitStartAt = 0f;
                        }
                        break;
                    }
                case SpectatorWorldProtocol.KindAntiSphere:
                    {
                        Vector3 pos = Vec3Span(data, end, ref p);
                        Quaternion rot = QuatSpan(data, end, ref p);
                        if (p + 8 > end) break;
                        float radius = F32(data, p); p += 4;
                        float life = F32(data, p); p += 4;
                        item.Radius = Mathf.Clamp(radius, 0.5f, 200f);
                        item.Lifetime = Mathf.Clamp(life, 0.5f, 120f);
                        SetTarget(item, pos, rot);
                        break;
                    }
                case SpectatorWorldProtocol.KindProp:
                    {
                        if (p + 1 > end) break;
                        byte propKind = data[p++];
                        string prefab = SpectatorWorldProtocol.ReadStringFromSpan(data, offset, length, ref p);
                        Vector3 pos = Vec3Span(data, end, ref p);
                        Quaternion rot = QuatSpan(data, end, ref p);
                        item.PrefabId = propKind;
                        item.PrefabName = prefab;
                        SetTarget(item, pos, rot);
                        break;
                    }
                case SpectatorWorldProtocol.KindHook:
                    {
                        Vector3 from = Vec3Span(data, end, ref p);
                        Vector3 to = Vec3Span(data, end, ref p);
                        item.PointA = from;
                        item.PointB = to;
                        item.PointMid = (from + to) * 0.5f;
                        SetTarget(item, (from + to) * 0.5f, Quaternion.identity);
                        break;
                    }
                case SpectatorWorldProtocol.KindBalloon:
                    {
                        Vector3 pos = Vec3Span(data, end, ref p);
                        Quaternion rot = QuatSpan(data, end, ref p);
                        int colorIdx = p < end ? data[p] : 0;
                        item.PrefabId = colorIdx;
                        SetTarget(item, pos, rot);
                        break;
                    }
            }
        }

        private static void SetTarget(RemoteItem item, Vector3 pos, Quaternion rot)
        {
            if (item.PrevPos == Vector3.zero && !item.HasPosition)
            {
                item.PrevPos = pos;
                item.TargetPos = pos;
                item.SmoothPos = pos;
                item.PrevRot = rot;
                item.TargetRot = rot;
                item.SmoothRot = rot;
                item.HasPosition = true;
            }
            else
            {
                item.PrevPos = item.SmoothPos;
                item.PrevRot = item.SmoothRot;
                item.TargetPos = pos;
                item.TargetRot = rot;
            }
            item.LastUpdateAt = NowSeconds;
        }

        // ---------- 每帧更新与纯视觉建模 ----------

        public static void Tick(LiveGhostManager mgr)
        {
            bool active = IsActive();
            if (!active)
            {
                if (_activeLastFrame) ClearAll();
                _activeLastFrame = false;
                return;
            }

            _activeLastFrame = true;
            EnsureHolder();

            byte focusSlot = ResolveFocusSlot(out _);
            bool isolationChanged = (focusSlot != _lastFocusSlot) || _lastShowAll != ShowAllPlacements;
            _lastFocusSlot = focusSlot;
            _lastShowAll = ShowAllPlacements;

            float now = NowSeconds;
            // 回放模式下过期清理交给时间轴 Seek 重算, 不按实时断流超时清除
            if (!ReplayModeActive)
            {
                // 安全网: 超过 45 秒完全没收到某选手任何数据则清理其模型, 防陈旧残留
                List<byte> deadSlots = null;
                foreach (KeyValuePair<byte, SlotWorld> kv in Worlds)
                {
                    if (now - kv.Value.LastHeardAt > 45f)
                    {
                        ClearSlotVisuals(kv.Value);
                        if (deadSlots == null) deadSlots = new List<byte>();
                        deadSlots.Add(kv.Key);
                    }
                }
                if (deadSlots != null) for (int i = 0; i < deadSlots.Count; i++) Worlds.Remove(deadSlots[i]);

                // 进入观战或长时间收不到任何世界数据时请求补发, 不每 4 秒无意义刷全量 (平时有实时流与心跳)
                if (!_resyncRequested || (Worlds.Count == 0 && now - _lastResyncAt > 5f))
                {
                    _resyncRequested = true;
                    _lastResyncAt = now;
                    SpectatorWorldTransport.SendToServer(SpectatorWorldProtocol.BuildSimpleFrame(SpectatorWorldProtocol.MsgResync));
                }
            }

            if (!ReplayModeActive)
            {
                ShowAllPlacementsOverride = null;
            }

            if (isolationChanged)
            {
                ApplyPlacementVisibility();
            }

            BuildBudgetWindow += Time.unscaledDeltaTime;
            if (BuildBudgetWindow >= 0.1f) { BuildBudgetWindow = 0f; BuildBudgetRemaining = 4; }

            float dt = ReplayModeActive
                ? (ReplayPlaybackService.Instance != null ? ReplayPlaybackService.Instance.WorldSimDeltaSeconds : Time.unscaledDeltaTime)
                : Time.deltaTime;
            if (dt <= 0f) dt = 0.0001f;
            int maxBuilds = BuildBudgetRemaining;
            foreach (KeyValuePair<byte, SlotWorld> kv in Worlds)
            {
                SlotWorld sw = kv.Value;
                bool visibleSlot = ShowAllPlacements || focusSlot == 255 || sw.Slot == focusSlot;
                // 分段拆集: 移除超过 30 秒未刷新的非 Luggage 条目 (回放由 Remove 事件驱动, 不走超时)
                List<uint> stale = null;
                foreach (KeyValuePair<uint, RemoteItem> entry in sw.Items)
                {
                    RemoteItem item = entry.Value;
                    if (!ReplayModeActive && item.Kind != SpectatorWorldProtocol.KindLuggage && now - item.LastUpdateAt > 40f)
                    {
                        if (stale == null) stale = new List<uint>();
                        stale.Add(entry.Key);
                        DestroyRemote(item);
                    }
                }
                if (stale != null) for (int i = 0; i < stale.Count; i++) sw.Items.Remove(stale[i]);

                foreach (KeyValuePair<uint, RemoteItem> entry in sw.Items)
                {
                    RemoteItem item = entry.Value;
                    if (item.Kind == SpectatorWorldProtocol.KindLuggage) continue;
                    if (item.Kind == SpectatorWorldProtocol.KindCampfire) continue;
                    if (item.Root == null)
                    {
                        if (!visibleSlot || maxBuilds <= 0) continue;
                        // 构建失败也扣除 0.1s 节流额度 (maxBuilds), 且失败模型带冷却防每帧重试
                        if (item.BuiltDataHash == int.MinValue && now - item.LitStartAt < 5f) continue;
                        maxBuilds--;
                        BuildRemoteObject(item, sw.Slot);
                        if (item.Root == null)
                        {
                            item.BuiltDataHash = int.MinValue;
                            item.LitStartAt = now;
                            continue;
                        }
                    }
                    bool show = visibleSlot && ShouldRenderItem(item);
                    if (item.Root.activeSelf != show) item.Root.SetActive(show);
                    if (!show) continue;
                    DriveRemoteVisual(item, dt, now, sw.Slot);
                }
            }
            BuildBudgetRemaining = maxBuilds;

            // 原生设施开盖状态按当前焦点同步 (切人/箱子开关变化立即刷新)
            if (now >= _nextLuggageApply)
            {
                _nextLuggageApply = now + 0.4f;
                ApplyNativeLuggage(focusSlot);
                ApplyNativeCampfires(focusSlot);
            }

            // 本地残局隐藏 (跑完转观战者自己世界遗留的道具/箱子); 回放离线地图不做残局清扫防止误删回放重建物
            if (!ReplayModeActive && now >= _nextLocalSweepAt)
            {
                _nextLocalSweepAt = now + 0.5f;
                HideOwnResidualItems();
            }

            for (int i = TempEffects.Count - 1; i >= 0; i--)
            {
                if (now >= TempEffects[i].ExpireAt)
                {
                    GameObject fxRoot = TempEffects[i].Root;
                    if (fxRoot != null)
                    {
                        if (TempEffects[i].OwnsMaterials && fxRoot.name == "PCSR_CloneBeam")
                        {
                            Renderer r = fxRoot.GetComponent<Renderer>();
                            Material owned = r != null ? r.sharedMaterial : null;
                            DestroyGo(fxRoot);
                            if (owned != null && owned != _beamMatOk && owned != _beamMatFail)
                                UnityEngine.Object.Destroy(owned);
                        }
                        else
                        {
                            DestroyGo(fxRoot);
                        }
                    }
                    TempEffects.RemoveAt(i);
                }
            }

            // 选手无敌/护符/反重力屏幕特效跟随
            SpectatorVisualFx.Tick(now, dt);
        }

        private static bool _lastShowAll;
        private static float _lastResyncAt;
        internal static bool? ShowAllPlacementsOverride;

        public static byte ResolveFocusSlot(out bool found)
        {
            if (ReplayModeActive)
            {
                found = _replayFocusSlot != 255;
                return _replayFocusSlot;
            }
            found = false;
            try
            {
                SpectatorService spec = SpectatorService.Instance;
                string sid = spec != null ? spec.FollowSteamId : null;
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (!string.IsNullOrEmpty(sid) && conn != null && conn.PeerSteamIds != null)
                {
                    foreach (KeyValuePair<byte, string> kv in conn.PeerSteamIds)
                    {
                        if (kv.Value == sid) { found = true; return kv.Key; }
                    }
                }
                if (conn != null && conn.Peers != null && conn.Peers.Count > 0)
                {
                    foreach (byte b in conn.Peers.Keys) { found = true; return b; }
                }
            }
            catch { }
            return 255;
        }

        private static Camera _frameCamera;
        private static int _frameCameraTick = -1;
        private static Vector3 _frameCameraPos;

        private static Camera FrameCamera()
        {
            int f = Time.frameCount;
            if (_frameCameraTick != f)
            {
                _frameCameraTick = f;
                _frameCamera = Camera.main;
                if (_frameCamera != null) _frameCameraPos = _frameCamera.transform.position;
            }
            return _frameCamera;
        }

        private static bool ShouldRenderItem(RemoteItem item)
        {
            Camera cam = FrameCamera();
            if (cam != null && item.Kind == SpectatorWorldProtocol.KindItem)
            {
                Vector3 p = item.Root != null ? item.Root.transform.position : item.SmoothPos;
                if ((p - _frameCameraPos).sqrMagnitude > 300f * 300f) return false;
            }
            return true;
        }

        private static void ApplyPlacementVisibility()
        {
            byte focusSlot = _lastFocusSlot;
            foreach (KeyValuePair<byte, SlotWorld> kv in Worlds)
            {
                bool show = ShowAllPlacements || focusSlot == 255 || kv.Key == focusSlot;
                foreach (KeyValuePair<uint, RemoteItem> entry in kv.Value.Items)
                {
                    RemoteItem item = entry.Value;
                    bool itemShow = show && ShouldRenderItem(item);
                    if (item.Root != null && item.Root.activeSelf != itemShow) item.Root.SetActive(itemShow);
                }
            }
        }

        // ---------- 纯视觉模型构建 ----------

        private static void BuildRemoteObject(RemoteItem item, byte slot)
        {
            switch (item.Kind)
            {
                case SpectatorWorldProtocol.KindItem:
                    {
                        GameObject srcPrefab = null;
                        Item itemPrefab = null;
                        try { itemPrefab = GhostItemTrack.ResolvePrefab((ushort)item.PrefabId); } catch { }
                        if (itemPrefab != null) srcPrefab = itemPrefab.gameObject;
                        if (srcPrefab == null && !string.IsNullOrEmpty(item.PrefabName)) srcPrefab = LoadPlacedPrefab(item.PrefabName);
                        GameObject go = srcPrefab != null ? BuildCleanVisual(srcPrefab, "PCSR_World_Item_" + item.PrefabId, true, false) : null;
                        if (go == null) return;
                        HideReferenceGripHands(go);
                        item.BuiltDataHash = item.LastDataHash;
                        item.Root = go;
                        SetTransformIfChanged(item, item.SmoothPos, item.SmoothRot, item.Scale, true);
                        ApplyOwnedTint(go, item.LastDataHash > 0 ? (item.LastDataHash >> 16) & 0xFF : 0, slot, item);
                        ApplyTrailParticles(go, item.TrailOn);
                        item.AppliedTrailOn = item.TrailOn;
                        break;
                    }
                case SpectatorWorldProtocol.KindRope:
                    {
                        GameObject prefab = GetSpoolRopePrefab(item.PrefabName);
                        if (prefab == null || prefab.GetComponentInChildren<RopeBoneVisualizer>(true) == null) prefab = LoadPlacedPrefab(item.PrefabName);
                        if (prefab == null || prefab.GetComponentInChildren<RopeBoneVisualizer>(true) == null) prefab = LoadFirstRopePrefab();
                        if (prefab == null) return;

                        // 剥离脚本前缓存 prefab 的 RopeBoneVisualizer 材质与骨骼根路径
                        string boneRootRelPath = FindBoneRootRelPath(prefab);
                        Material[] srcRopeMats = FindPrefabRopeMaterials(prefab);
                        GameObject go = BuildCleanVisual(prefab, "PCSR_World_Rope_" + item.Id, false, false, false);
                        if (go == null) return;
                        SkinnedMeshRenderer smr = go.GetComponentInChildren<SkinnedMeshRenderer>(true);
                        if (smr == null) { DestroyGo(go); return; }
                        Transform boneRoot = !string.IsNullOrEmpty(boneRootRelPath) ? go.transform.Find(boneRootRelPath) : null;
                        if (boneRoot == null) boneRoot = FindBestBoneRoot(go.transform, item.TargetBones != null ? item.TargetBones.Length : 0);
                        List<Transform> sortedBones = new List<Transform>(boneRoot.GetComponentsInChildren<Transform>(true));
                        sortedBones.Remove(boneRoot);
                        sortedBones.Sort(CompareBoneNames);
                        item.Bones = sortedBones.ToArray();
                        smr.updateWhenOffscreen = true;
                        // 只启用主绳索 SkinnedMeshRenderer, 隐藏附带预览网格 (与 RANKED 原生 BuildRope 一致)
                        foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
                        {
                            if (r != null) r.enabled = (r == smr);
                        }
                        item.SkinnedRenderer = smr;
                        Material srcMat = (srcRopeMats != null && item.PrefabId == 1 && srcRopeMats[0] != null)
                            ? srcRopeMats[0] : (srcRopeMats != null && srcRopeMats[1] != null ? srcRopeMats[1] : smr.sharedMaterial);
                        item.SpoolMat = srcRopeMats[0] != null ? new Material(srcRopeMats[0]) : null;
                        item.RopeMat = srcRopeMats[1] != null ? new Material(srcRopeMats[1]) : (item.SpoolMat != null ? new Material(item.SpoolMat) : null);
                        if (item.SpoolMat == null || item.RopeMat == null)
                        {
                            if (srcMat != null)
                            {
                                if (item.SpoolMat == null) item.SpoolMat = new Material(srcMat);
                                if (item.RopeMat == null) item.RopeMat = new Material(srcMat);
                            }
                        }
                        Material initialMat = item.PrefabId == 1 ? item.SpoolMat : item.RopeMat;
                        if (initialMat != null) smr.sharedMaterial = initialMat;
                        item.Root = go;
                        SetTransformIfChanged(item, Vector3.zero, Quaternion.identity, Vector3.one, true);
                        if (item.TargetBones != null)
                        {
                            item.CurrentBones = new Vector3[item.TargetBones.Length];
                            if (item.TargetBoneRots == null || item.TargetBoneRots.Length != item.TargetBones.Length)
                                item.TargetBoneRots = new Quaternion[item.TargetBones.Length];
                            item.CurrentBoneRots = new Quaternion[item.TargetBones.Length];
                            for (int i = 0; i < item.TargetBones.Length; i++)
                            {
                                item.CurrentBones[i] = item.TargetBones[i];
                                item.CurrentBoneRots[i] = item.TargetBoneRots[i];
                                if (i < item.Bones.Length && item.Bones[i] != null)
                                {
                                    item.Bones[i].position = item.TargetBones[i];
                                    item.Bones[i].rotation = item.TargetBoneRots[i];
                                    item.Bones[i].localScale = (item.TargetBoneScaleOn == null || item.TargetBoneScaleOn[i]) ? Vector3.one : Vector3.zero;
                                }
                            }
                        }
                        ApplyOwnedTint(go, 0, slot, item);
                        break;
                    }
                case SpectatorWorldProtocol.KindVine:
                    {
                        GameObject prefab = LoadPlacedPrefab(item.PrefabName);
                        if (prefab == null) return;
                        GameObject go = BuildCleanVisual(prefab, "PCSR_World_Vine_" + item.Id, false, false, false);
                        if (go == null) return;
                        item.OwnedMat = ConfigureVineVisual(go, item.PointA, item.PointB, item.PointMid, item.MeshLength);
                        item.Root = go;
                        SetTransformIfChanged(item, item.PointA, Quaternion.identity, Vector3.one, true);
                        ApplyOwnedTint(go, 0, slot, item);
                        break;
                    }
                case SpectatorWorldProtocol.KindBeanVine:
                    {
                        GameObject prefab = LoadPlacedPrefab(item.PrefabName);
                        if (prefab == null) return;
                        GameObject go = BuildCleanVisual(prefab, "PCSR_World_BeanVine_" + item.Id, false, false, true);
                        if (go == null) return;
                        item.Root = go;
                        item.RootScale = go.transform.localScale.sqrMagnitude > 0.000001f ? go.transform.localScale : Vector3.one;
                        SetTransformIfChanged(item, item.SmoothPos, item.SmoothRot, item.RootScale, true);
                        Transform origin = null;
                        if (!string.IsNullOrEmpty(item.PrefabOriginPath))
                            origin = go.transform.Find(item.PrefabOriginPath);
                        if (origin == null) origin = FindChildByName(go.transform, "vineorigin");
                        if (origin != null)
                        {
                            item.ScaleTarget = origin;
                            item.ScaleTarget.localScale = item.Scale;
                            item.ScaleTarget.localRotation = item.OriginRot;
                        }
                        ApplyOwnedTint(go, 0, slot, item);
                        break;
                    }
                case SpectatorWorldProtocol.KindCannon:
                    {
                        GameObject template = FindCannonTemplateCached();
                        GameObject go = template != null ? BuildCleanVisual(template, "PCSR_World_Cannon_" + item.Id, false, true, true) : null;
                        if (go == null) return;
                        item.Root = go;
                        item.RootScale = template.transform.localScale.sqrMagnitude > 0.000001f ? template.transform.localScale : Vector3.one;
                        SetTransformIfChanged(item, item.SmoothPos, item.SmoothRot, item.RootScale, true);
                        ApplyCannonAngle(item, true);
                        ApplyOwnedTint(go, 0, slot, item);
                        if (item.Lit) StartCannonFuse(item);
                        break;
                    }
                case SpectatorWorldProtocol.KindAntiSphere:
                    {
                        GameObject go = BuildAntiSphereVisual(item.Radius);
                        if (go == null) return;
                        item.Root = go;
                        item.RootScale = Vector3.one;
                        SetTransformIfChanged(item, item.SmoothPos, item.SmoothRot, Vector3.one * AntiSphereScale(item.Radius), true);
                        break;
                    }
                case SpectatorWorldProtocol.KindProp:
                    {
                        GameObject prefab = LoadPlacedPrefab(item.PrefabName);
                        if (prefab == null) return;
                        GameObject go = BuildCleanVisual(prefab, "PCSR_World_Prop_" + item.Id, false, false, false);
                        if (go == null) return;
                        Transform ghostPart = FindDeepChild(go.transform, "ghostPart");
                        if (ghostPart != null) ghostPart.gameObject.SetActive(false);
                        Transform previewPart = FindDeepChild(go.transform, "Preview");
                        if (previewPart != null) previewPart.gameObject.SetActive(false);
                        HideReferenceGripHands(go);
                        item.Root = go;
                        Vector3 sc = prefab.transform.localScale.sqrMagnitude > 0.000001f ? prefab.transform.localScale : Vector3.one;
                        item.RootScale = sc;
                        SetTransformIfChanged(item, item.TargetPos, item.TargetRot, sc, true);
                        break;
                    }
                case SpectatorWorldProtocol.KindHook:
                    {
                        GameObject go = BuildHookChainVisual(item.PointA, item.PointB);
                        if (go == null) return;
                        item.Root = go;
                        SetTransformIfChanged(item, Vector3.zero, Quaternion.identity, Vector3.one, true);
                        break;
                    }
                case SpectatorWorldProtocol.KindBalloon:
                    {
                        GameObject go = BuildBalloonVisual(item.PrefabId);
                        if (go == null) return;
                        item.Root = go;
                        item.RootScale = Vector3.one;
                        SetTransformIfChanged(item, item.SmoothPos, item.SmoothRot, Vector3.one, true);
                        break;
                    }
            }
        }

        // 屏蔽道具 prefab 内 Hand_R / Hand_L 下的参考手模 (原版 HandVisual.Awake 负责隐藏, 模板非激活克隆不会跑 Awake)
        private static void HideReferenceGripHands(GameObject go)
        {
            if (go == null) return;
            string[] gripNames = { "Hand_R", "Hand_L" };
            for (int g = 0; g < gripNames.Length; g++)
            {
                Transform[] all = go.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < all.Length; i++)
                {
                    Transform t = all[i];
                    if (t == null || t.name != gripNames[g]) continue;
                    for (int c = 0; c < t.childCount; c++)
                    {
                        Transform ch = t.GetChild(c);
                        if (ch != null) ch.gameObject.SetActive(false);
                    }
                }
            }
        }

        private static int CompareBoneNames(Transform a, Transform b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return 1;
            if (b == null) return -1;
            string na = a.name, nb = b.name;
            int ia = 0, ib = 0;
            while (ia < na.Length && ib < nb.Length)
            {
                char ca = na[ia], cb = nb[ib];
                if (char.IsDigit(ca) && char.IsDigit(cb))
                {
                    int sa = ia, sb = ib;
                    while (ia < na.Length && char.IsDigit(na[ia])) ia++;
                    while (ib < nb.Length && char.IsDigit(nb[ib])) ib++;
                    long va = long.Parse(na.Substring(sa, ia - sa));
                    long vb = long.Parse(nb.Substring(sb, ib - sb));
                    if (va != vb) return va < vb ? -1 : 1;
                    if ((ia - sa) != (ib - sb)) return (ia - sa).CompareTo(ib - sb);
                }
                else
                {
                    if (ca != cb) return ca.CompareTo(cb);
                    ia++; ib++;
                }
            }
            return (na.Length - ia).CompareTo(nb.Length - ib);
        }

        private static GameObject _cannonTemplateCache;
        private static float _nextCannonTemplateSearchAt;

        private static GameObject FindCannonTemplateCached()
        {
            if (_cannonTemplateCache != null) return _cannonTemplateCache;
            float now = NowSeconds;
            if (now < _nextCannonTemplateSearchAt) return null;
            _nextCannonTemplateSearchAt = now + 3f;
            try
            {
                foreach (string path in new[] { "ScoutCannon_Placed", "scoutcannon_placed", "ScoutCannon", "0_Items/ScoutCannon" })
                {
                    GameObject res = Resources.Load<GameObject>(path);
                    if (res != null && res.GetComponentInChildren<Transform>(true) != null
                        && res.GetComponentInChildren<Transform>(true).Find("Cannon") != null)
                    {
                        _cannonTemplateCache = res; return _cannonTemplateCache;
                    }
                }
                ScoutCannon[] all = UnityEngine.Object.FindObjectsByType<ScoutCannon>(FindObjectsSortMode.None);
                if (all != null && all.Length > 0)
                {
                    _cannonTemplateCache = all[0].gameObject;
                    return _cannonTemplateCache;
                }
            }
            catch { }
            return _cannonTemplateCache;
        }

        private static Material[] FindPrefabRopeMaterials(GameObject prefab)
        {
            Material[] res = new Material[2];
            try
            {
                RopeBoneVisualizer vis = prefab.GetComponentInChildren<RopeBoneVisualizer>(true);
                if (vis != null)
                {
                    res[0] = vis.ghostMaterial;
                    res[1] = vis.ropeMaterial;
                }
            }
            catch { }
            return res;
        }

        private static GameObject _antiSphereTemplateCache;
        private static float _nextAntiSphereTemplateAt;

        // 优先用原版反重力场 prefab 网格与 ShaderGraph 特效材质, 保持外观一致; 找不到再退回半透明球
        private static GameObject BuildAntiSphereVisual(float radius)
        {
            try
            {
                GameObject prefab = _antiSphereTemplateCache;
                if (prefab == null && Time.unscaledTime >= _nextAntiSphereTemplateAt)
                {
                    _nextAntiSphereTemplateAt = Time.unscaledTime + 3f;
                    foreach (string path in new[] { "AntiSphere", "AntiSphere_Projectile", "antisphere", "antisphere_projectile", "0_Items/AntiSphere" })
                    {
                        GameObject cand = Resources.Load<GameObject>(path);
                        if (cand != null && cand.GetComponentInChildren<Renderer>(true) != null) { prefab = cand; break; }
                    }
                    if (prefab == null)
                    {
                        // 从反重力炮道具字段里拿 prefab 兜底 (力场 prefab 常作为字段挂在 Action/Item 上而不在 Resources 根目录)
                        var items = Item.ALL_ITEMS;
                        if (items != null)
                        {
                            for (int i = 0; i < items.Count; i++)
                            {
                                Item it = items[i];
                                if (it == null || it.name.IndexOf("AntiZooka", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                foreach (FieldInfo fi in it.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                                {
                                    if (fi.FieldType != typeof(GameObject)) continue;
                                    string fn = fi.Name.ToLowerInvariant();
                                    if (!fn.Contains("sphere") && !fn.Contains("grav") && !fn.Contains("proj") && !fn.Contains("spawn") && !fn.Contains("prefab")) continue;
                                    GameObject cand = fi.GetValue(it) as GameObject;
                                    if (cand != null && cand.GetComponentInChildren<Renderer>(true) != null) { prefab = cand; break; }
                                }
                                if (prefab != null) break;
                            }
                        }
                    }
                    if (prefab == null)
                    {
                        Type antiT = typeof(Character).Assembly.GetType("Peak.AntiSphere");
                        if (antiT != null)
                        {
                            UnityEngine.Object[] found = UnityEngine.Object.FindObjectsByType(antiT, FindObjectsSortMode.None);
                            for (int i = 0; i < found.Length; i++)
                            {
                                MonoBehaviour mb = found[i] as MonoBehaviour;
                                if (mb != null && mb.GetComponentInChildren<Renderer>(true) != null) { prefab = mb.gameObject; break; }
                            }
                        }
                    }
                    if (prefab != null) _antiSphereTemplateCache = prefab;
                }
                if (prefab != null && prefab.GetComponentInChildren<Renderer>(true) != null)
                {
                    EnsureAntiSphereMeshSpan(prefab);
                    GameObject go = BuildCleanVisual(prefab, "PCSR_AntiSphereVisual", true, false, true);
                    if (go != null)
                    {
                        foreach (Renderer rend in go.GetComponentsInChildren<Renderer>(true))
                        {
                            if (rend != null && !(rend is ParticleSystemRenderer)) { rend.enabled = true; rend.shadowCastingMode = ShadowCastingMode.Off; }
                        }
                        foreach (ParticleSystem ps in go.GetComponentsInChildren<ParticleSystem>(true))
                            if (ps != null) ps.Play(true);
                        return go;
                    }
                }
                GameObject fallback = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                fallback.name = "PCSR_AntiSphereVisual";
                UnityEngine.Object.DestroyImmediate(fallback.GetComponent<Collider>());
                Renderer r = fallback.GetComponent<Renderer>();
                Shader sh = Shader.Find("Sprites/Default") ?? Shader.Find("Universal Render Pipeline/Unlit");
                if (sh != null)
                {
                    Material m = new Material(sh);
                    Color c = new Color(0.55f, 0.88f, 1f, 0.18f);
                    if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
                    m.color = c;
                    r.sharedMaterial = m;
                }
                r.shadowCastingMode = ShadowCastingMode.Off;
                r.receiveShadows = false;
                return fallback;
            }
            catch { return null; }
        }

        private static GameObject BuildHookChainVisual(Vector3 from, Vector3 to)
        {
            GameObject go = new GameObject("PCSR_HookChain");
            if (_holderRoot != null) go.transform.SetParent(_holderRoot, true);
            LineRenderer lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.positionCount = 8;
            lr.startWidth = 0.09f;
            lr.endWidth = 0.09f;
            Material mat = GetHookChainMaterial();
            if (mat != null) lr.sharedMaterial = mat;
            UpdateHookLinePositions(lr, from, to);
            return go;
        }

        private static Material _hookChainMat;

        private static Material GetHookChainMaterial()
        {
            if (_hookChainMat != null) return _hookChainMat;
            Shader sh = Shader.Find("Sprites/Default") ?? Shader.Find("Universal Render Pipeline/Unlit");
            if (sh == null) return null;
            _hookChainMat = new Material(sh) { color = new Color(0.85f, 0.88f, 0.92f, 1f) };
            return _hookChainMat;
        }

        private static void UpdateHookLinePositions(LineRenderer lr, Vector3 from, Vector3 to)
        {
            if (lr == null) return;
            Vector3 dir = (to - from);
            float dist = dir.magnitude;
            Vector3 side = dist > 0.01f ? Vector3.Cross(dir.normalized, Vector3.up) : Vector3.right;
            if (side.sqrMagnitude < 0.001f) side = Vector3.right;
            side.Normalize();
            int n = lr.positionCount;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)(n - 1);
                float sag = Mathf.Sin(t * Mathf.PI) * Mathf.Clamp(dist * 0.06f, 0.05f, 0.8f);
                Vector3 p = Vector3.Lerp(from, to, t) + Vector3.down * sag + side * (Mathf.Sin(t * 20f) * 0.02f);
                lr.SetPosition(i, p);
            }
        }

        private static GameObject _balloonPrefabCache;
        private static Material[] _balloonMatsCache;
        private static float _nextBalloonPrefabAt;

        private static GameObject BuildBalloonVisual(int colorIdx)
        {
            try
            {
                if (_balloonPrefabCache == null && Time.unscaledTime >= _nextBalloonPrefabAt)
                {
                    _nextBalloonPrefabAt = Time.unscaledTime + 5f;
                    GameObject cand = Resources.Load<GameObject>("TiedBalloon");
                    if (cand == null) cand = Resources.Load<GameObject>("tiedballoon");
                    if (cand == null)
                    {
                        TiedBalloon tb = UnityEngine.Object.FindAnyObjectByType<TiedBalloon>();
                        if (tb != null) cand = tb.gameObject;
                    }
                    if (cand != null) _balloonPrefabCache = cand;
                }
                if (_balloonMatsCache == null)
                {
                    Character local = Character.localCharacter;
                    if (local != null && local.refs != null && local.refs.balloons != null)
                        _balloonMatsCache = local.refs.balloons.balloonColors;
                }
                GameObject go;
                if (_balloonPrefabCache != null)
                {
                    go = BuildCleanVisual(_balloonPrefabCache, "PCSR_World_Balloon", true, false, false);
                    if (go != null)
                    {
                        Transform startT = FindDeepChild(go.transform, "start") ?? FindDeepChild(go.transform, "Anchor") ?? FindDeepChild(go.transform, "anchor");
                        LineRenderer lr = go.GetComponentInChildren<LineRenderer>(true);
                        if (lr != null) lr.enabled = true;
                    }
                }
                else
                {
                    go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    go.name = "PCSR_World_Balloon";
                    UnityEngine.Object.DestroyImmediate(go.GetComponent<Collider>());
                    go.transform.localScale = new Vector3(0.7f, 0.85f, 0.7f);
                    if (_holderRoot != null) go.transform.SetParent(_holderRoot, true);
                }
                if (go != null && _balloonMatsCache != null && _balloonMatsCache.Length > 0)
                {
                    Material m = _balloonMatsCache[Mathf.Abs(colorIdx) % _balloonMatsCache.Length];
                    if (m != null)
                        foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
                            if (r is MeshRenderer) r.sharedMaterial = m;
                }
                return go;
            }
            catch { return null; }
        }

        private static Transform FindChildByName(Transform root, string needle)
        {
            if (root == null) return null;
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
                if (all[i] != root && all[i].name.ToLowerInvariant().Contains(needle)) return all[i];
            return null;
        }

        private static Material ConfigureVineVisual(GameObject go, Vector3 from, Vector3 to, Vector3 mid, float meshLength)
        {
            // 与本体 JungleVine.ForceBuildVine 对齐: Mesh 三轴均匀缩放, _Hang 写独立材质实例
            float dist = Vector3.Distance(from, to);
            float hang = mid.y - Mathf.Lerp(from.y, to.y, 0.5f);
            Transform meshT = go.transform.Find("Mesh");
            Material owned = null;
            float num = Mathf.Max(0.01f, dist) / Mathf.Max(1f, meshLength);
            if (meshT != null)
            {
                Vector3 dir = (to - from);
                if (dir.sqrMagnitude > 0.001f)
                    meshT.rotation = Quaternion.LookRotation(dir.normalized);
                meshT.localScale = Vector3.one * num;
            }
            Renderer mr = meshT != null ? meshT.GetComponent<Renderer>() : null;
            if (mr == null || mr is ParticleSystemRenderer || mr is SkinnedMeshRenderer) mr = null;
            // 网格可能在子物体 (如 ChainShootable 的 Mesh/Jungle_HangingVine)
            if (mr == null || (mr is ParticleSystemRenderer)) mr = FindVineMeshRenderer(go, meshT);
            if (mr != null && mr.sharedMaterial != null)
            {
                Material m = new Material(mr.sharedMaterial);
                if (m.HasProperty("_Hang")) m.SetFloat("_Hang", hang);
                if (num < 0.5f && m.HasProperty("_LengthScale")) m.SetFloat("_LengthScale", num * 2f);
                mr.sharedMaterial = m;
                owned = m;
            }
            // 锁链 (ChainShootable) 有 start/end 锚夹子物体: 对齐 SpawnedVine.SpawnVine 的摆放逻辑
            Transform anchorT = FindDeepChild(go.transform, "Chain Anchor");
            Transform chomperT = FindDeepChild(go.transform, "Chomper");
            Transform previewT = anchorT != null ? FindDirectChild(anchorT, "Preview") : null;
            if (previewT != null) previewT.gameObject.SetActive(false);
            if (anchorT != null)
            {
                anchorT.position = from;
                Vector3 look = to - from; look.y = 0f;
                if (look.sqrMagnitude > 0.01f) anchorT.rotation = Quaternion.LookRotation(look.normalized);
            }
            if (chomperT != null)
            {
                chomperT.position = to;
                Vector3 dirEnd = to - from;
                if (dirEnd.sqrMagnitude > 0.01f) chomperT.rotation = Quaternion.LookRotation(dirEnd.normalized);
            }
            return owned;
        }

        private static Transform FindDirectChild(Transform parent, string name)
        {
            for (int i = 0; i < parent.childCount; i++)
                if (parent.GetChild(i).name == name) return parent.GetChild(i);
            return null;
        }

        private static Renderer FindVineMeshRenderer(GameObject root, Transform preferredMesh)
        {
            if (preferredMesh != null)
            {
                Renderer r0 = preferredMesh.GetComponentInChildren<MeshRenderer>(true);
                if (r0 != null) return r0;
                if (preferredMesh.childCount > 0) r0 = preferredMesh.GetComponentInChildren<Renderer>(true);
                if (r0 != null && !(r0 is ParticleSystemRenderer) && !(r0 is SkinnedMeshRenderer)) return r0;
            }
            Renderer[] all = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] is MeshRenderer && all[i].sharedMaterial != null && all[i].sharedMaterial.HasProperty("_Hang")) return all[i];
            }
            for (int i = 0; i < all.Length; i++)
                if (all[i] is MeshRenderer) return all[i];
            return null;
        }

        private static void ApplyCookColor(GameObject go, int cook)
        {
            if (cook <= 0 || go == null) return;
            Color tint = ItemCooking.GetCookColor(Mathf.Clamp(cook, 0, 12));
            Renderer[] rends = go.GetComponentsInChildren<Renderer>(true);
            foreach (Renderer r in rends)
            {
                if (r == null) continue;
                Material[] mats = r.materials;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null) continue;
                    if (mats[i].HasProperty("_Tint")) mats[i].SetColor("_Tint", tint);
                    else if (mats[i].HasProperty("_BaseColor")) mats[i].SetColor("_BaseColor", tint * mats[i].GetColor("_BaseColor"));
                }
            }
        }

        private static void ApplyTrailParticles(GameObject go, bool on)
        {
            ParticleSystem[] ps = go.GetComponentsInChildren<ParticleSystem>(true);
            foreach (ParticleSystem p in ps)
            {
                if (p == null) continue;
                if (on)
                {
                    if (!p.gameObject.activeSelf) p.gameObject.SetActive(true);
                    if (!p.isPlaying) p.Play(true);
                }
                else if (p.isPlaying)
                {
                    p.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                }
            }
        }

        private static void ApplyPlacementColorIfShowAll(GameObject go, byte slot)
        {
            if (!ShowAllPlacements || go == null) return;
            // 全场模式给小型物品/机关材质轻微混色以区分所属槽位 (绳索/藤蔓保留辨识度只混入 25%)
            Color tint = SlotTint(slot);
            Renderer[] rends = go.GetComponentsInChildren<Renderer>(true);
            foreach (Renderer r in rends)
            {
                if (r == null) continue;
                Material[] mats = r.materials;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null) continue;
                    if (mats[i].HasProperty("_BaseColor"))
                    {
                        Color c = mats[i].GetColor("_BaseColor");
                        mats[i].SetColor("_BaseColor", Color.Lerp(c, tint, 0.35f));
                    }
                    else if (mats[i].HasProperty("_Color"))
                        mats[i].SetColor("_Color", Color.Lerp(mats[i].GetColor("_Color"), tint, 0.35f));
                }
            }
        }

        private static Color SlotTint(byte slot)
        {
            Color[] palette = { new Color(1f, 0.42f, 0.42f), new Color(0.42f, 0.8f, 1f), new Color(1f, 0.86f, 0.3f), new Color(0.55f, 1f, 0.55f) };
            return palette[slot % palette.Length];
        }

        // ---------- 驱动每帧插值与动画 ----------

        private static void DriveRemoteVisual(RemoteItem item, float dt, float now, byte slot)
        {
            float gap = now - item.LastUpdateAt;
            if (gap < 1.5f)
            {
                float t = 1f - Mathf.Exp(-dt * 16f);
                item.SmoothPos = Vector3.Lerp(item.SmoothPos, item.TargetPos, t);
                item.SmoothRot = Quaternion.Slerp(item.SmoothRot, item.TargetRot, t);
            }
            else
            {
                item.SmoothPos = item.TargetPos;
                item.SmoothRot = item.TargetRot;
            }

            switch (item.Kind)
            {
                case SpectatorWorldProtocol.KindItem:
                    {
                        Vector3 nextScale = Vector3.Lerp(item.Root.transform.localScale, item.Scale, 1f - Mathf.Exp(-dt * 10f));
                        SetTransformIfChanged(item, item.SmoothPos, item.SmoothRot, nextScale);
                        if (item.LastDataHash != item.BuiltDataHash)
                        {
                            item.BuiltDataHash = item.LastDataHash;
                            ApplyOwnedTint(item.Root, (item.LastDataHash >> 16) & 0xFF, slot, item);
                        }
                        if (item.AppliedTrailOn != item.TrailOn)
                        {
                            item.AppliedTrailOn = item.TrailOn;
                            ApplyTrailParticles(item.Root, item.TrailOn);
                        }
                        break;
                    }
                case SpectatorWorldProtocol.KindRope:
                    {
                        DriveRope(item, dt);
                        break;
                    }
                case SpectatorWorldProtocol.KindBeanVine:
                    {
                        if (item.ScaleTarget != null)
                        {
                            float k = 1f - Mathf.Exp(-dt * 8f);
                            Vector3 curS = item.ScaleTarget.localScale;
                            Vector3 wantS = Vector3.Lerp(curS, item.Scale, k);
                            if ((wantS - curS).sqrMagnitude > 0.0000001f)
                                item.ScaleTarget.localScale = wantS;
                            Quaternion curR = item.ScaleTarget.localRotation;
                            Quaternion nextR = Quaternion.Slerp(curR, item.OriginRot, k);
                            if (Quaternion.Angle(curR, nextR) > 0.01f)
                                item.ScaleTarget.localRotation = nextR;
                        }
                        SetTransformIfChanged(item, item.SmoothPos, item.SmoothRot, item.RootScale);
                        break;
                    }
                case SpectatorWorldProtocol.KindCannon:
                    {
                        SetTransformIfChanged(item, item.SmoothPos, item.SmoothRot, item.RootScale);
                        if (!item.Lit) ApplyCannonAngle(item, false);
                        if (item.Lit && item.LitStartAt > 0f && now - item.LitStartAt >= item.FireTime && !item.FirePlayed)
                        {
                            item.FirePlayed = true;
                            PlayCannonFireVisual(item);
                        }
                        if (item.Lit && item.LitStartAt > 0f && now - item.LitStartAt >= item.FireTime + 2f)
                        {
                            item.Lit = false;
                            item.FuseStarted = false;
                        }
                        break;
                    }
                case SpectatorWorldProtocol.KindAntiSphere:
                    {
                        SetTransformIfChanged(item, item.SmoothPos, item.SmoothRot, Vector3.one * AntiSphereScale(item.Radius));
                        break;
                    }
                case SpectatorWorldProtocol.KindHook:
                    {
                        if (item.Root != null)
                        {
                            LineRenderer lr = item.Root.GetComponent<LineRenderer>();
                            UpdateHookLinePositions(lr, item.PointA, item.PointB);
                        }
                        break;
                    }
                case SpectatorWorldProtocol.KindBalloon:
                    {
                        SetTransformIfChanged(item, item.SmoothPos, item.SmoothRot, Vector3.one);
                        break;
                    }
            }
        }

        private static float _antiSphereMeshSpan = 1f;
        private static bool _antiScaleProbed;

        // 原版 prefab 碰撞半径 vs 网格世界直径校准: 使力场外径与同步碰撞半径一致
        private static void EnsureAntiSphereMeshSpan(GameObject prefab)
        {
            if (_antiScaleProbed && _antiSphereTemplateCache == prefab) return;
            _antiScaleProbed = true;
            _antiSphereMeshSpan = 1f;
            if (prefab == null) return;
            // 力场 prefab 网格常在子物体上, 取包围盒世界尺寸与根物体 localScale 的商作为基准跨度
            Vector3 rootScale = prefab.transform.localScale;
            if (rootScale.x <= 0.0001f) rootScale = Vector3.one;
            Renderer best = null;
            foreach (Renderer r in prefab.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (r == null) continue;
                best = r;
                break;
            }
            if (best != null)
            {
                // 纯数学估算网格跨度 (不实例化 prefab, 避免触发原版 Awake/物理副作用):
                // 子网格 localBounds 乘以它相对根节点的累积 localScale 得到 prefab 空间尺寸
                Vector3 accumulated = Vector3.one;
                Transform cur = best.transform;
                while (cur != null && cur != prefab.transform)
                {
                    accumulated = new Vector3(
                        accumulated.x * cur.localScale.x,
                        accumulated.y * cur.localScale.y,
                        accumulated.z * cur.localScale.z);
                    cur = cur.parent;
                }
                Vector3 size = best.localBounds.size;
                float span = Mathf.Max(size.x * accumulated.x, size.z * accumulated.z);
                if (span > 0.05f) _antiSphereMeshSpan = span;
            }
        }

        private static float AntiSphereScale(float syncedRadius)
        {
            EnsureAntiSphereMeshSpan(_antiSphereTemplateCache);
            return Mathf.Clamp((2f * Mathf.Max(0.2f, syncedRadius)) / _antiSphereMeshSpan, 0.05f, 400f);
        }

        private static void DriveRope(RemoteItem item, float dt)
        {
            if (item.Bones == null || item.TargetBones == null || item.Bones.Length == 0) return;
            if (item.CurrentBones == null || item.CurrentBones.Length != item.TargetBones.Length)
            {
                item.CurrentBones = new Vector3[item.TargetBones.Length];
                item.CurrentBoneRots = new Quaternion[item.TargetBones.Length];
                for (int i = 0; i < item.CurrentBones.Length; i++) item.CurrentBones[i] = item.Bones[i] != null ? item.Bones[i].position : item.TargetBones[i];
            }
            float t = 1f - Mathf.Exp(-dt * 18f);
            int n = Mathf.Min(item.Bones.Length, item.TargetBones.Length);
            for (int i = 0; i < n; i++)
            {
                Transform bone = item.Bones[i];
                if (bone == null) continue;
                Vector3 target = item.TargetBones[i];
                Quaternion tRot = item.TargetBoneRots != null && i < item.TargetBoneRots.Length ? item.TargetBoneRots[i] : bone.rotation;
                Vector3 curP = Vector3.Lerp(item.CurrentBones[i], target, t);
                Quaternion curR = Quaternion.Slerp(item.CurrentBoneRots[i], tRot, t);
                item.CurrentBones[i] = curP;
                item.CurrentBoneRots[i] = curR;
                // 已收敛到目标且距离相机远 (>60m) 时跳过骨骼写入, 避免静止绳索每帧重算蒙皮矩阵
                if ((curP - bone.position).sqrMagnitude < 0.00000025f && Quaternion.Angle(curR, bone.rotation) < 0.05f)
                {
                    // 位置未变时只检查缩放
                }
                else
                {
                    bone.SetPositionAndRotation(curP, curR);
                }
                bool scaleOn = item.TargetBoneScaleOn == null || i >= item.TargetBoneScaleOn.Length || item.TargetBoneScaleOn[i];
                Vector3 wantS = scaleOn ? Vector3.one : Vector3.zero;
                if (bone.localScale != wantS) bone.localScale = wantS;
            }
            if (item.SkinnedRenderer != null)
            {
                Material wantMat = item.PrefabId == 1 && item.SpoolMat != null ? item.SpoolMat : item.RopeMat;
                if (wantMat != null && item.SkinnedRenderer.sharedMaterial != wantMat)
                {
                    item.SkinnedRenderer.sharedMaterial = wantMat;
                    item.AppliedRopeCutoff = -1f;
                }
                if (item.SkinnedRenderer.sharedMaterial != null)
                {
                    float cutoff = item.Scale.x;
                    if (cutoff < 0f || cutoff > 1f) cutoff = 1f;
                    if (Mathf.Abs(cutoff - item.AppliedRopeCutoff) > 0.002f && item.SkinnedRenderer.sharedMaterial.HasProperty("_RopeCutoff"))
                    {
                        item.SkinnedRenderer.sharedMaterial.SetFloat("_RopeCutoff", cutoff);
                        item.AppliedRopeCutoff = cutoff;
                    }
                }
            }
        }

        private static void ApplyCannonAngle(RemoteItem item, bool force)
        {
            if (item.Root == null) return;
            if (!force && !float.IsNaN(item.AppliedCannonAngle) && Mathf.Abs(item.AppliedCannonAngle - item.Scale.x) < 0.05f) return;
            item.AppliedCannonAngle = item.Scale.x;
            Transform child = item.Root.transform.Find("Cannon");
            if (child == null) child = item.Root.transform.childCount > 0 ? item.Root.transform.GetChild(0) : null;
            if (child != null)
            {
                Vector3 e = child.localEulerAngles;
                child.localEulerAngles = new Vector3(-45f + item.Scale.x, e.y, e.z);
            }
        }

        private static void StartCannonFuse(RemoteItem item)
        {
            if (item.Root == null || item.FuseStarted) return;
            item.FuseStarted = true;
            item.LitStartAt = NowSeconds;
            item.FirePlayed = false;
            Animator anim = item.Root.GetComponentInChildren<Animator>(true);
            if (anim != null) { try { anim.Play("Light"); } catch { } }
            PlayCannonFuseParticles(item.Root);
        }

        private static void PlayCannonFuseParticles(GameObject go)
        {
            if (go == null) return;
            ParticleSystem[] ps = go.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < ps.Length; i++) ps[i]?.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            // 按名字定位引信冒烟 (原版字段 litParticle 所在对象名含 Lit / Fuse)
            bool played = false;
            for (int i = 0; i < ps.Length; i++)
            {
                if (ps[i] == null) continue;
                string n = ps[i].gameObject.name.ToLowerInvariant();
                if (n.Contains("lit") || n.Contains("fuse") || n.Contains("smoke"))
                {
                    ps[i].Play(true);
                    played = true;
                }
            }
            if (!played && ps.Length > 0) ps[ps.Length - 1]?.Play(true);
        }

        private static void PlayCannonFireVisual(RemoteItem item)
        {
            if (item.Root == null) return;
            Animator anim = item.Root.GetComponentInChildren<Animator>(true);
            if (anim != null) { try { anim.Play("Fire"); } catch { } }
            ParticleSystem[] ps = item.Root.GetComponentsInChildren<ParticleSystem>(true);
            bool playedFire = false;
            for (int i = 0; i < ps.Length; i++)
            {
                if (ps[i] == null) continue;
                string n = ps[i].gameObject.name.ToLowerInvariant();
                if (n.Contains("fire") || n.Contains("explosion") || n.Contains("sparks"))
                {
                    if (!n.Contains("lit")) { ps[i].Play(true); playedFire = true; }
                }
            }
            if (!playedFire)
            {
                for (int i = 0; i < ps.Length; i++)
                    if (ps[i] != null && !ps[i].gameObject.name.ToLowerInvariant().Contains("lit")) ps[i].Play(true);
            }
        }

        // ---------- 事件处理 ----------

        private static void HandleEvent(byte ownerSlot, byte[] frame, int offset, int length)
        {
            if (length < 1) return;
            byte evt = frame[offset];
            try
            {
                using (MemoryStream ms = new MemoryStream(frame, offset + 1, length - 1, false))
                using (BinaryReader r = new BinaryReader(ms))
                {
                    if (evt == SpectatorWorldProtocol.EvtCloneShot)
                    {
                        Vector3 from = SpectatorWorldProtocol.ReadVec3(r);
                        Vector3 to = SpectatorWorldProtocol.ReadVec3(r);
                        bool ok = r.ReadByte() != 0;
                        byte focus = ResolveFocusSlot(out bool hasFocus);
                        // 默认隔离模式只显示当前跟随选手的复制枪光束; 全场模式全部显示
                        if (ShowAllPlacements || !hasFocus || ownerSlot == focus)
                            SpawnCloneShotEffect(from, to, ok);
                    }
                    else if (evt == SpectatorWorldProtocol.EvtCannonLight)
                    {
                        ushort id = r.ReadUInt16();
                        float fireTime = r.ReadSingle();
                        SpectatorWorldProtocol.ReadVec3(r);
                        SlotWorld sw;
                        if (!Worlds.TryGetValue(ownerSlot, out sw) || sw == null) return;
                        RemoteItem item;
                        if (sw.Items.TryGetValue(SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindCannon, id), out item))
                        {
                            bool alreadyBurning = item.Lit && item.FuseStarted && NowSeconds - item.LitStartAt < item.FireTime;
                            item.Lit = true;
                            item.FireTime = Mathf.Clamp(fireTime, 0.5f, 15f);
                            if (!alreadyBurning)
                            {
                                item.FuseStarted = false;
                                if (item.Root != null) StartCannonFuse(item);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static GameObject _cloneParticleOk, _cloneParticleFail;
        private static float _nextCloneTemplateSearchAt;

        private static void SpawnCloneShotEffect(Vector3 from, Vector3 to, bool ok)
        {
            if (_cloneParticleOk == null || _cloneParticleFail == null)
            {
                float now = NowSeconds;
                if (now >= _nextCloneTemplateSearchAt)
                {
                    _nextCloneTemplateSearchAt = now + 5f;
                    try
                    {
                        // 只扫 Item 组件挂载的道具, 不再 FindObjectsByType<MonoBehaviour> 扫全场数万个脚本
                        var items = Item.ALL_ITEMS;
                        if (items != null)
                        {
                            for (int i = 0; i < items.Count; i++)
                            {
                                Item it = items[i];
                                if (it == null) continue;
                                Component comp = null;
                                var comps = it.GetComponents<MonoBehaviour>();
                                for (int c = 0; c < comps.Length; c++)
                                    if (comps[c] != null && comps[c].GetType().FullName == "Peak.Action_CloneSelectedItem") { comp = comps[c]; break; }
                                if (comp == null) continue;
                                Type ct = comp.GetType();
                                FieldInfo pOk = ct.GetField("particle");
                                FieldInfo pFail = ct.GetField("particleFail");
                                if (pOk != null && _cloneParticleOk == null) _cloneParticleOk = pOk.GetValue(comp) as GameObject;
                                if (pFail != null && _cloneParticleFail == null) _cloneParticleFail = pFail.GetValue(comp) as GameObject;
                                if (_cloneParticleOk != null && _cloneParticleFail != null) break;
                            }
                        }
                    }
                    catch { }
                }
            }

            // 终点粒子 (保留 ParticleSystem 的纯视觉克隆, 1.5s 后销毁)
            GameObject src = ok ? _cloneParticleOk : _cloneParticleFail;
            if (src == null) src = _cloneParticleOk;
            if (src != null)
            {
                GameObject fx = UnityEngine.Object.Instantiate(src, to, Quaternion.identity);
                CleanVisualComponents(fx, keepParticles: true, keepLineRenderer: true, keepLights: false, keepAnimator: false);
                foreach (ParticleSystem ps in fx.GetComponentsInChildren<ParticleSystem>(true))
                    if (ps != null) ps.Play(true);
                DestroyGoIn(fx, 1.5f);
            }

            GameObject lineGo = new GameObject("PCSR_CloneBeam");
            lineGo.transform.SetParent(_holderRoot, true);
            LineRenderer lr = lineGo.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.positionCount = 2;
            Vector3[] pts = { from, to };
            lr.SetPositions(pts);
            lr.startWidth = 0.12f;
            lr.endWidth = 0.12f;
            Material beamMat = GetBeamMaterial(ok);
            if (beamMat != null)
            {
                lr.sharedMaterial = beamMat;
                Color c = ok ? new Color(0.85f, 0.95f, 1f, 1f) : new Color(1f, 0.35f, 0.35f, 1f);
                lr.startColor = c;
                lr.endColor = c;
            }
            TempEffects.Add(new TempEffect { Root = lineGo, ExpireAt = NowSeconds + 0.6f, OwnsMaterials = false });
        }

        private static Material _beamMatOk, _beamMatFail;
        private static Material GetBeamMaterial(bool ok)
        {
            Material cached = ok ? _beamMatOk : _beamMatFail;
            if (cached != null) return cached;
            Shader sh = Shader.Find("Sprites/Default") ?? Shader.Find("Universal Render Pipeline/Unlit");
            if (sh == null) return null;
            Material m = new Material(sh);
            Color c = ok ? new Color(0.85f, 0.95f, 1f, 1f) : new Color(1f, 0.35f, 0.35f, 1f);
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
            m.color = c;
            if (ok) _beamMatOk = m; else _beamMatFail = m;
            return m;
        }

        private static void DestroyGoIn(GameObject go, float seconds)
        {
            if (go == null) return;
            TempEffects.Add(new TempEffect { Root = go, ExpireAt = NowSeconds + seconds });
        }

        // ---------- 纯视觉克隆清理工具 (保留材质、Animator、ParticleSystem、LineRenderer) ----------

        // 纯视觉模板缓存: 每种 prefab 只剥离一次玩法组件并保留干净的视觉结构, 后续克隆模板不再跑 DestroyImmediate 剥离流程
        private static readonly Dictionary<string, GameObject> CleanTemplateCache = new Dictionary<string, GameObject>(StringComparer.Ordinal);
        private static Transform _templateHolder;

        private static string TemplateKey(GameObject prefab, bool keepParticles, bool keepAnimator)
        {
            return prefab.GetInstanceID() + "|" + (keepParticles ? 1 : 0) + "|" + (keepAnimator ? 1 : 0);
        }

        private static GameObject GetOrBuildCleanTemplate(GameObject prefab, bool keepParticles, bool keepAnimator)
        {
            string key = TemplateKey(prefab, keepParticles, keepAnimator);
            if (CleanTemplateCache.TryGetValue(key, out GameObject cached) && cached != null) return cached;

            if (_templateHolder == null)
            {
                GameObject holderGo = new GameObject("PCSR_SpectatorWorldTemplateHolder");
                UnityEngine.Object.DontDestroyOnLoad(holderGo);
                holderGo.SetActive(false);
                _templateHolder = holderGo.transform;
            }

            // 克隆到非激活模板根下, 让原生物件 Awake 从头到尾都不执行
            GameObject temp = UnityEngine.Object.Instantiate(prefab, Vector3.zero, Quaternion.identity, _templateHolder);
            temp.name = prefab.name + "_PCSRVisualTemplate";
            temp.SetActive(false);
            CleanVisualComponents(temp, keepParticles, keepLineRenderer: true, keepLights: false, keepAnimator: keepAnimator);

            CleanTemplateCache[key] = temp;
            return temp;
        }

        public static GameObject BuildCleanVisual(GameObject prefab, string name, bool enableAllRenderers = true, bool keepAnimator = false, bool keepParticles = false)
        {
            if (prefab == null) return null;
            GameObject template = GetOrBuildCleanTemplate(prefab, keepParticles, keepAnimator);
            if (template == null) return null;

            GameObject clone = UnityEngine.Object.Instantiate(template, Vector3.zero, Quaternion.identity);
            clone.name = name;
            if (enableAllRenderers)
            {
                Renderer[] rs = clone.GetComponentsInChildren<Renderer>(true);
                foreach (Renderer r in rs)
                {
                    if (r == null) continue;
                    if (r is ParticleSystemRenderer || r.gameObject.name.IndexOf("Shadow", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    r.enabled = true;
                    r.forceRenderingOff = false;
                    r.shadowCastingMode = ShadowCastingMode.Off;
                    r.receiveShadows = true;
                }
            }
            if (_holderRoot != null) clone.transform.SetParent(_holderRoot, true);
            return clone;
        }

        private static void CleanVisualComponents(GameObject go, bool keepParticles, bool keepLineRenderer, bool keepLights, bool keepAnimator)
        {
            if (go == null) return;
            // 1. 剥离所有 MonoBehaviour (包括 Item, PhotonView, ParticleOptimizer, Luggage 等玩法逻辑)
            MonoBehaviour[] scripts = go.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = scripts.Length - 1; i >= 0; i--)
            {
                MonoBehaviour mb = scripts[i];
                if (mb == null) continue;
                UnityEngine.Object.DestroyImmediate(mb);
            }
            if (keepAnimator)
            {
                Animator[] anims = go.GetComponentsInChildren<Animator>(true);
                foreach (Animator a in anims) if (a != null) a.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            }

            // 2. 剥离物理/脚本/音效, 始终保留 ParticleSystem 组件本体 (否则拖尾等后续无法开启且 ParticleSystemRenderer 报错)
            Component[] all = go.GetComponentsInChildren<Component>(true);
            for (int i = all.Length - 1; i >= 0; i--)
            {
                Component c = all[i];
                if (c == null) continue;
                Type t = c.GetType();
                if (t == typeof(Transform)) continue;
                if (c is Renderer) continue;
                if (t == typeof(MeshFilter)) continue;
                if (t == typeof(ParticleSystem)) continue;
                if (t == typeof(LODGroup)) continue;
                if (keepLineRenderer && c is LineRenderer) continue;
                if (keepAnimator && c is Animator) continue;
                UnityEngine.Object.DestroyImmediate(c);
            }

            // 关闭 Canvas 以免物品价格/提示 UI 残留在空中 (仅删 Canvas 组件与 Canvas 上的 Graphic 脚本已在上步剥离)
            Canvas[] canvases = go.GetComponentsInChildren<Canvas>(true);
            foreach (Canvas cv in canvases) if (cv != null) UnityEngine.Object.DestroyImmediate(cv.gameObject);

            // 无论是否保留 ParticleSystem 组件, 都先统一关闭自启并清空残留粒子, 避免模型激活瞬间乱喷 (需要播的由调用方显式 Play)
            ParticleSystem[] allPs = go.GetComponentsInChildren<ParticleSystem>(true);
            foreach (ParticleSystem p in allPs)
            {
                if (p == null) continue;
                try
                {
                    var main = p.main;
                    main.playOnAwake = false;
                }
                catch { }
                p.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                p.Clear(true);
            }
        }

        private static string FindBoneRootRelPath(GameObject prefab)
        {
            try
            {
                RopeBoneVisualizer vis = prefab.GetComponentInChildren<RopeBoneVisualizer>(true);
                if (vis == null || vis.boneRoot == null) return null;
                Transform rootT = prefab.transform;
                Transform cur = vis.boneRoot.transform;
                var parts = new List<string>();
                while (cur != null && cur != rootT) { parts.Add(cur.name); cur = cur.parent; }
                if (cur == null) return null; // boneRoot 不在根层级下 (非常规), 回退模糊匹配
                parts.Reverse();
                return string.Join("/", parts.ToArray());
            }
            catch { return null; }
        }

        private static GameObject _firstRopePrefabCache;

        private static GameObject LoadFirstRopePrefab()
        {
            if (_firstRopePrefabCache != null) return _firstRopePrefabCache;
            GameObject fromSpool = GetSpoolRopePrefab(null);
            if (fromSpool != null) { _firstRopePrefabCache = fromSpool; return fromSpool; }
            try
            {
                Rope[] all = UnityEngine.Object.FindObjectsByType<Rope>(FindObjectsSortMode.None);
                for (int i = 0; i < all.Length; i++)
                    if (all[i] != null && all[i].gameObject.name.StartsWith("Rope", StringComparison.Ordinal)) { _firstRopePrefabCache = all[i].gameObject; return _firstRopePrefabCache; }
            }
            catch { }
            return null;
        }

        // 在未剥离组件的 prefab 上先找到含目标骨骼数量的骨骼根名字, 再到克隆体上按同名路径定位
        private static Transform FindBestBoneRoot(Transform root, int expectedCount)
        {
            if (root == null) return null;
            // 骨骼 Transform 已随克隆保留 (只删组件不删 Transform), 直接找子物体数接近 expectedCount 的容器
            Transform best = null;
            int bestScore = int.MaxValue;
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == root) continue;
                int cnt = t.childCount;
                if (expectedCount > 0)
                {
                    int score = Mathf.Abs(cnt - expectedCount);
                    if (score < bestScore) { bestScore = score; best = t; }
                }
                if (t.name.IndexOf("bone", StringComparison.OrdinalIgnoreCase) >= 0 && bestScore > 0)
                {
                    best = t;
                }
            }
            return best != null ? best : root;
        }

        private static readonly Dictionary<string, GameObject> PlacedPrefabCache = new Dictionary<string, GameObject>(StringComparer.Ordinal);

        private static Transform FindDeepChild(Transform root, string namePart)
        {
            if (root == null) return null;
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
                if (all[i] != root && all[i].name.IndexOf(namePart, StringComparison.OrdinalIgnoreCase) >= 0)
                    return all[i];
            return null;
        }

        private static readonly Dictionary<string, GameObject> RopePrefabByName = new Dictionary<string, GameObject>(StringComparer.Ordinal);
        private static bool _ropeMapBuilt;
        private static GameObject _ropePrefabFromSpoolCache;
        private static float _nextRopeSpoolSearchAt;

        private static void EnsureRopePrefabMap(bool force = false)
        {
            if (_ropeMapBuilt && !force) return;
            try
            {
                RopeSpool[] spools = Resources.FindObjectsOfTypeAll<RopeSpool>();
                for (int i = 0; i < spools.Length; i++)
                {
                    RopeSpool spool = spools[i];
                    if (spool == null || spool.ropePrefab == null) continue;
                    GameObject rp = spool.ropePrefab;
                    if (!RopePrefabByName.ContainsKey(rp.name)) RopePrefabByName[rp.name] = rp;
                    if (_ropePrefabFromSpoolCache == null) _ropePrefabFromSpoolCache = rp;
                }
                if (_ropePrefabFromSpoolCache != null) _ropeMapBuilt = true;
            }
            catch { }
        }

        private static GameObject GetSpoolRopePrefab(string prefabName)
        {
            EnsureRopePrefabMap();
            GameObject found;
            if (prefabName != null && RopePrefabByName.TryGetValue(prefabName, out found) && found != null) return found;
            if (_ropePrefabFromSpoolCache != null && Time.unscaledTime < _nextRopeSpoolSearchAt) return _ropePrefabFromSpoolCache;
            _nextRopeSpoolSearchAt = Time.unscaledTime + 5f;
            EnsureRopePrefabMap(true);
            return _ropePrefabFromSpoolCache;
        }

        private static GameObject LoadPlacedPrefab(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName)) return null;
            GameObject cached;
            if (PlacedPrefabCache.TryGetValue(prefabName, out cached) && cached != null) return cached;
            float retryAt;
            if (PlacedPrefabRetryAt.TryGetValue(prefabName, out retryAt) && Time.unscaledTime < retryAt) return null;
            PlacedPrefabRetryAt[prefabName] = Time.unscaledTime + 2f;

            GameObject val = Resources.Load<GameObject>(prefabName);
            if (val == null) val = Resources.Load<GameObject>("0_Items/" + prefabName);
            if (val == null) val = Resources.Load<GameObject>(prefabName.ToLowerInvariant());
            // 注意: 非绳索 prefab 绝不兜底成普通绳轴 ropePrefab (否则锁链等找不到时会错误渲染成一坨绳轴)
            if (val == null && prefabName.StartsWith("Rope", StringComparison.OrdinalIgnoreCase))
                val = GetSpoolRopePrefab(prefabName);
            if (val == null)
            {
                try
                {
                    for (int id = 0; id < 600; id++)
                    {
                        Item it = GhostItemTrack.ResolvePrefab((ushort)id);
                        if (it == null) continue;
                        if (string.Equals(it.name, prefabName, StringComparison.Ordinal)) { val = it.gameObject; break; }
                        ClimbingSpikeComponent spike = it.GetComponent<ClimbingSpikeComponent>();
                        if (spike != null && spike.hammeredVersionPrefab != null && spike.hammeredVersionPrefab.name == prefabName)
                        {
                            val = spike.hammeredVersionPrefab; break;
                        }
                    }
                    if (val == null)
                    {
                        ClimbingSpikeComponent[] spikes = Resources.FindObjectsOfTypeAll<ClimbingSpikeComponent>();
                        for (int i = 0; i < spikes.Length; i++)
                        {
                            GameObject hp = spikes[i] != null ? spikes[i].hammeredVersionPrefab : null;
                            if (hp != null && string.Equals(hp.name, prefabName, StringComparison.Ordinal)) { val = hp; break; }
                        }
                    }
                }
                catch { }
            }
            if (val != null)
            {
                PlacedPrefabCache[prefabName] = val;
                PlacedPrefabRetryAt.Remove(prefabName);
            }
            return val;
        }

        private static readonly Dictionary<string, float> PlacedPrefabRetryAt = new Dictionary<string, float>();

        private static void EnsureHolder()
        {
            if (_holderRoot == null)
            {
                GameObject go = new GameObject("PeakCSR_SpectatorWorldVisuals");
                UnityEngine.Object.DontDestroyOnLoad(go);
                _holderRoot = go.transform;
            }
        }

        // ---------- 原生设施跟随与残局隐藏 ----------

        private static readonly HashSet<long> _luggageScratch = new HashSet<long>();

        internal static void ResetLuggageVisualsForSeek()
        {
            SpectatorNativeLuggageVisual.Reset();
            _nextLuggageApply = 0f;
        }

        private static void ApplyNativeLuggage(byte focusSlot)
        {
            HashSet<long> allowed = _luggageScratch;
            allowed.Clear();
            foreach (KeyValuePair<byte, SlotWorld> kv in Worlds)
            {
                if (focusSlot != 255 && kv.Key != focusSlot) continue;
                foreach (KeyValuePair<uint, RemoteItem> e in kv.Value.Items)
                    if (e.Value.Kind == SpectatorWorldProtocol.KindLuggage && e.Value.LuggageKey != 0) allowed.Add(e.Value.LuggageKey);
            }
            SpectatorNativeLuggageVisual.Apply(allowed);
        }

        // ---------- 原生篝火纯视觉点燃 (只驱动火焰粒子与开关对象, 不触发伤害/状态/网络 RPC) ----------

        private sealed class CampfireVisEntry
        {
            public Campfire Fire;
            public readonly List<ParticleSystem> LitParticles = new List<ParticleSystem>();
            public GameObject EnableObj;
            public bool EnableOrigActive;
            public GameObject DisableObj;
            public bool DisableOrigActive;
            public bool WasOrigLit;
            public bool DrivenLit;
        }

        private static Campfire[] _cachedCampfires;
        private static float _nextCampfireCacheAt;
        private static readonly Dictionary<long, CampfireVisEntry> _campfireVis = new Dictionary<long, CampfireVisEntry>();
        private static readonly HashSet<long> _campfireScratch = new HashSet<long>();
        private static readonly List<long> _campfireRemoveScratch = new List<long>();

        private static void ApplyNativeCampfires(byte focusSlot)
        {
            float now = NowSeconds;
            if (_cachedCampfires == null || Time.unscaledTime >= _nextCampfireCacheAt)
            {
                _cachedCampfires = UnityEngine.Object.FindObjectsByType<Campfire>(FindObjectsSortMode.None);
                _nextCampfireCacheAt = Time.unscaledTime + 15f;
            }
            Campfire[] all = _cachedCampfires;
            if (all == null) return;

            _campfireScratch.Clear();
            foreach (KeyValuePair<byte, SlotWorld> kv in Worlds)
            {
                if (!ShowAllPlacements && focusSlot != 255 && kv.Key != focusSlot) continue;
                foreach (KeyValuePair<uint, RemoteItem> e in kv.Value.Items)
                    if (e.Value.Kind == SpectatorWorldProtocol.KindCampfire && e.Value.LuggageKey != 0)
                        _campfireScratch.Add(e.Value.LuggageKey);
            }

            _campfireRemoveScratch.Clear();
            foreach (KeyValuePair<long, CampfireVisEntry> kv in _campfireVis)
            {
                if (kv.Value.Fire == null || !_campfireScratch.Contains(kv.Key))
                {
                    RestoreCampfireVisual(kv.Value);
                    _campfireRemoveScratch.Add(kv.Key);
                }
            }
            for (int i = 0; i < _campfireRemoveScratch.Count; i++) _campfireVis.Remove(_campfireRemoveScratch[i]);

            for (int i = 0; i < all.Length; i++)
            {
                Campfire cf = all[i];
                if (cf == null) continue;
                Vector3 p = cf.transform.position;
                long lkey = SpectatorWorldProtocol.LuggageKeyOf(p.x, p.y, p.z);
                if (!_campfireScratch.Contains(lkey)) continue;
                CampfireVisEntry entry;
                if (!_campfireVis.TryGetValue(lkey, out entry) || entry == null || entry.Fire != cf)
                {
                    entry = new CampfireVisEntry
                    {
                        Fire = cf,
                        EnableObj = cf.enableWhenLit,
                        EnableOrigActive = cf.enableWhenLit != null && cf.enableWhenLit.activeSelf,
                        DisableObj = cf.disableWhenLit,
                        DisableOrigActive = cf.disableWhenLit != null && cf.disableWhenLit.activeSelf,
                        WasOrigLit = cf.Lit
                    };
                    if (cf.fireParticles != null) entry.LitParticles.Add(cf.fireParticles);
                    ParticleSystem[] allPs = cf.GetComponentsInChildren<ParticleSystem>(true);
                    for (int k = 0; k < allPs.Length; k++)
                    {
                        if (allPs[k] == cf.fireParticles || allPs[k] == cf.smokeParticlesOff) continue;
                        string nm = allPs[k].gameObject.name.ToLowerInvariant();
                        if (nm.Contains("fire") || nm.Contains("flame") || nm.Contains("lit"))
                            entry.LitParticles.Add(allPs[k]);
                    }
                    _campfireVis[lkey] = entry;
                }
                DriveCampfireLit(entry);
            }
        }

        private static void DriveCampfireLit(CampfireVisEntry e)
        {
            try
            {
                Campfire cf = e.Fire;
                if (cf == null) return;
                e.DrivenLit = true;
                if (e.EnableObj != null && !e.EnableObj.activeSelf) e.EnableObj.SetActive(true);
                if (e.DisableObj != null && e.DisableObj.activeSelf) e.DisableObj.SetActive(false);
                for (int i = 0; i < e.LitParticles.Count; i++)
                {
                    ParticleSystem ps = e.LitParticles[i];
                    if (ps == null) continue;
                    if (!ps.gameObject.activeSelf) ps.gameObject.SetActive(true);
                    if (!ps.isPlaying) ps.Play(true);
                }
            }
            catch { }
        }

        private static void RestoreCampfireVisual(CampfireVisEntry e)
        {
            if (e == null || e.Fire == null) return;
            try
            {
                Campfire cf = e.Fire;
                if (!cf.Lit)
                {
                    if (e.EnableObj != null) e.EnableObj.SetActive(e.EnableOrigActive);
                    if (e.DisableObj != null) e.DisableObj.SetActive(e.DisableOrigActive);
                    if (cf.fireParticles != null) cf.fireParticles.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                }
            }
            catch { }
        }

        private static void HideOwnResidualItems()
        {
            // 只隐藏「本机玩家曾拿在手上 / 亲手投出」且当前处于 Ground 的物品:
            // - 同种子地图初始物资即使与远端选手的苹果位置完全重合, 也从没被本机拿在手上, 绝不会被误藏而忽隐忽现;
            // - 换槽位直接丢出 (DropItemFromSlotRPC 不写 lastThrownCharacter) 的物品因曾被本机持有也能被精准捕获。
            HashSet<Item> keepVisible = _residualKeepScratch;
            keepVisible.Clear();
            Character localChar = Character.localCharacter;

            var list = Item.ALL_ITEMS;
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    Item it = list[i];
                    if (it == null) continue;
                    try
                    {
                        if (localChar != null && it.holderCharacter == localChar)
                            LocallyHandledItems.Add(it);
                    }
                    catch { }

                    if (it.itemState != ItemState.Ground) continue;
                    Character thrower = GetItemLastThrower(it);
                    bool shouldHide = LocallyHandledItems.Contains(it) || (thrower != null && localChar != null && thrower == localChar);
                    if (shouldHide) SpectatorResidualGuard.HideResidual(it);
                    else keepVisible.Add(it);
                }
            }
            SpectatorResidualGuard.RestoreExcept(keepVisible);
        }

        private static readonly HashSet<Item> LocallyHandledItems = new HashSet<Item>();

        private static readonly HashSet<Item> _residualKeepScratch = new HashSet<Item>();
        private static FieldInfo _lastThrownCharFi;

        private static Character GetItemLastThrower(Item it)
        {
            try
            {
                if (_lastThrownCharFi == null)
                    _lastThrownCharFi = typeof(Item).GetField("lastThrownCharacter", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                return _lastThrownCharFi != null ? _lastThrownCharFi.GetValue(it) as Character : null;
            }
            catch { return null; }
        }

        public static void ClearAll()
        {
            foreach (KeyValuePair<byte, SlotWorld> kv in Worlds) ClearSlotVisuals(kv.Value);
            Worlds.Clear();
            CleanTemplateCache.Clear();
            _nearbyBuckets.Clear();
            OpenLuggageIds.Clear();
            LocallyHandledItems.Clear();
            SpectatorResidualGuard.RestoreAll();
            SpectatorNativeLuggageVisual.Reset();
            foreach (KeyValuePair<long, CampfireVisEntry> kv in _campfireVis) RestoreCampfireVisual(kv.Value);
            _campfireVis.Clear();
            for (int i = 0; i < TempEffects.Count; i++) DestroyGo(TempEffects[i].Root);
            TempEffects.Clear();
            _activeLastFrame = false;
            _lastFocusSlot = 255;
            _resyncRequested = false;
            if (_holderRoot != null) UnityEngine.Object.Destroy(_holderRoot.gameObject);
            _holderRoot = null;
            SpectatorVisualFx.Reset();
        }

        private static void ClearSlotVisuals(SlotWorld sw)
        {
            if (sw == null) return;
            foreach (KeyValuePair<uint, RemoteItem> e in sw.Items) DestroyRemote(e.Value);
            sw.Items.Clear();
        }

        private static void RemoveRemoteItem(SlotWorld sw, uint key)
        {
            RemoteItem item;
            if (sw.Items.TryGetValue(key, out item))
            {
                if (item.Kind == SpectatorWorldProtocol.KindLuggage) OpenLuggageIds.Remove(item.Id);
                DestroyRemote(item);
                sw.Items.Remove(key);
            }
        }

        private static void DestroyRemote(RemoteItem item)
        {
            if (item == null) return;
            Material sm = item.SpoolMat, rm = item.RopeMat;
            item.SpoolMat = null;
            item.RopeMat = null;
            item.OwnedRopeMat = null;
            if (sm != null) UnityEngine.Object.Destroy(sm);
            if (rm != null && rm != sm) UnityEngine.Object.Destroy(rm);
            if (item.OwnedMat != null) { UnityEngine.Object.Destroy(item.OwnedMat); item.OwnedMat = null; }
            // 回收 ApplyCookColor / ApplyPlacementColorIfShowAll 克隆出来的材质实例, 防长跑/长观战显存与内存累积
            for (int i = 0; i < item.OwnedRuntimeMats.Count; i++)
            {
                Material m = item.OwnedRuntimeMats[i];
                if (m != null) UnityEngine.Object.Destroy(m);
            }
            item.OwnedRuntimeMats.Clear();
            DestroyGo(item.Root);
            item.Root = null;
        }

        private static void DestroyGo(GameObject go)
        {
            if (go != null) UnityEngine.Object.Destroy(go);
        }
    }
}
