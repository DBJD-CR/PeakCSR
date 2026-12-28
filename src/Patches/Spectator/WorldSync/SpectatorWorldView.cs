using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Photon.Pun;
using Peak.Afflictions;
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
            public bool TrailOn;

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
        }
        private static readonly List<TempEffect> TempEffects = new List<TempEffect>();

        private static int BuildBudgetRemaining;
        private static float BuildBudgetWindow;

        // 回放模式适配: 回放引擎开启时无需真实房间与 WS 观战态, 时钟统一走回放时钟
        internal static bool ReplayModeActive;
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

        public static bool HasNearbyRemote(byte slot, byte kind, Vector3 pointA, float radiusM)
        {
            SlotWorld sw;
            if (!Worlds.TryGetValue(slot, out sw) || sw == null) return false;
            float r2 = radiusM * radiusM;
            foreach (KeyValuePair<uint, RemoteItem> kv in sw.Items)
            {
                RemoteItem ri = kv.Value;
                if (ri.Kind != kind) continue;
                Vector3 p = ri.Kind == SpectatorWorldProtocol.KindRope && ri.TargetBones != null && ri.TargetBones.Length > 0
                    ? ri.TargetBones[0] : ri.PointA;
                if (ri.Kind == SpectatorWorldProtocol.KindItem || ri.Kind == SpectatorWorldProtocol.KindBeanVine) p = ri.TargetPos;
                if ((p - pointA).sqrMagnitude <= r2) return true;
            }
            return false;
        }

        public static byte GetFocusAmuletBits(byte focusSlot)
        {
            SlotWorld sw;
            return Worlds.TryGetValue(focusSlot, out sw) && sw != null ? (byte)(sw.AmuletBits & 0xFF) : (byte)0;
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
                if (now - it.LastUpdateAt > 12f) continue;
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

        private static void ParsePayload(RemoteItem item, byte[] data, int offset, int length)
        {
            using (MemoryStream ms = new MemoryStream(data, offset, length, false))
            using (BinaryReader r = new BinaryReader(ms))
            {
                // data 去掉了 3 字节键头, 直接从原第 4 字节开始解析
                switch (item.Kind)
                {
                    case SpectatorWorldProtocol.KindItem:
                    {
                        ushort prefabItemId = r.ReadUInt16();
                        Vector3 pos = SpectatorWorldProtocol.ReadVec3(r);
                        Quaternion rot = SpectatorWorldProtocol.ReadQuatCompact(r);
                        byte cook = r.ReadByte();
                        byte flags = r.ReadByte();
                        float scalePct = r.ReadByte();
                        string prefabName = SpectatorWorldProtocol.ReadString(r);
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
                        string prefab = SpectatorWorldProtocol.ReadString(r);
                        byte state = r.ReadByte();
                        Vector3 startPt = SpectatorWorldProtocol.ReadVec3(r);
                        Quaternion startRot = SpectatorWorldProtocol.ReadQuatCompact(r);
                        float cutoff = r.ReadSingle();
                        int boneCount = r.ReadByte();
                        item.PrefabName = prefab;
                        item.PrefabId = state;
                        item.PointA = startPt;
                        item.Scale = new Vector3(cutoff, 0f, 0f);
                        Vector3[] targets = item.TargetBones != null && item.TargetBones.Length == boneCount
                            ? item.TargetBones : new Vector3[boneCount];
                        Quaternion[] rots = item.TargetBoneRots != null && item.TargetBoneRots.Length == boneCount
                            ? item.TargetBoneRots : new Quaternion[boneCount];
                        bool[] scales = new bool[boneCount];
                        for (int i = 0; i < boneCount; i++)
                        {
                            targets[i] = SpectatorWorldProtocol.ReadVec3(r);
                            rots[i] = SpectatorWorldProtocol.ReadQuatCompact(r);
                            scales[i] = ms.Position < ms.Length ? r.ReadByte() != 0 : true;
                        }
                        item.TargetBones = targets;
                        item.TargetBoneRots = rots;
                        item.TargetBoneScaleOn = scales;
                        SetTarget(item, targets.Length > 0 ? targets[0] : startPt, startRot);
                        break;
                    }
                    case SpectatorWorldProtocol.KindVine:
                    {
                        string prefab = SpectatorWorldProtocol.ReadString(r);
                        Vector3 from = SpectatorWorldProtocol.ReadVec3(r);
                        Vector3 to = SpectatorWorldProtocol.ReadVec3(r);
                        Vector3 mid = SpectatorWorldProtocol.ReadVec3(r);
                        float meshLen = ms.Position + 4 <= ms.Length ? r.ReadSingle() : 40f;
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
                        string prefab = SpectatorWorldProtocol.ReadString(r);
                        Vector3 pos = SpectatorWorldProtocol.ReadVec3(r);
                        Quaternion rot = SpectatorWorldProtocol.ReadQuatCompact(r);
                        Vector3 scale = SpectatorWorldProtocol.ReadVec3(r);
                        Quaternion vRot = ms.Position + 4 <= ms.Length ? SpectatorWorldProtocol.ReadQuatCompact(r) : Quaternion.identity;
                        string originPath = ms.Position + 1 <= ms.Length ? SpectatorWorldProtocol.ReadString(r) : "";
                        item.PrefabName = prefab;
                        item.Scale = scale;
                        item.OriginRot = vRot;
                        item.PrefabOriginPath = originPath;
                        SetTarget(item, pos, rot);
                        break;
                    }
                    case SpectatorWorldProtocol.KindCannon:
                    {
                        Vector3 pos = SpectatorWorldProtocol.ReadVec3(r);
                        Quaternion rot = SpectatorWorldProtocol.ReadQuatCompact(r);
                        float angleOff = r.ReadSingle();
                        bool lit = r.ReadByte() != 0;
                        float fireTime = r.ReadSingle();
                        item.FireTime = Mathf.Clamp(fireTime, 0.5f, 15f);
                        item.LastDataHash = Mathf.RoundToInt(angleOff * 10f);
                        item.Scale = new Vector3(angleOff, 0f, 0f);
                        bool justLit = lit && !item.Lit;
                        item.Lit = lit;
                        SetTarget(item, pos, rot);
                        if (justLit) StartCannonFuse(item);
                        if (!lit && item.FuseStarted)
                        {
                            // 对端引信结束 (被打断或重新处于未点燃态)
                            item.FuseStarted = false;
                            item.FirePlayed = false;
                            item.LitStartAt = 0f;
                        }
                        break;
                    }
                    case SpectatorWorldProtocol.KindAntiSphere:
                    {
                        Vector3 pos = SpectatorWorldProtocol.ReadVec3(r);
                        Quaternion rot = SpectatorWorldProtocol.ReadQuatCompact(r);
                        float radius = r.ReadSingle();
                        float life = r.ReadSingle();
                        item.Radius = Mathf.Clamp(radius, 0.5f, 200f);
                        item.Lifetime = Mathf.Clamp(life, 0.5f, 120f);
                        SetTarget(item, pos, rot);
                        break;
                    }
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
            }

            // 本地残局隐藏 (跑完转观战者自己世界遗留的道具/箱子); 回放离线地图不做残局清扫防止误删回放重建物
            if (!ReplayModeActive && now >= _nextLocalSweepAt)
            {
                _nextLocalSweepAt = now + 0.5f;
                HideOwnResidualItems();
            }

            // 临时特效清理 (仅销毁 PCSR 自己创建的根, 材质同步释放)
            for (int i = TempEffects.Count - 1; i >= 0; i--)
            {
                if (now >= TempEffects[i].ExpireAt)
                {
                    GameObject fxRoot = TempEffects[i].Root;
                    if (fxRoot != null)
                    {
                        Renderer[] rs = fxRoot.GetComponentsInChildren<Renderer>(true);
                        for (int r = 0; r < rs.Length; r++)
                        {
                            if (rs[r] != null && rs[r].sharedMaterial != null && fxRoot.name == "PCSR_CloneBeam")
                            {
                                Material owned = rs[r].sharedMaterial;
                                DestroyGo(fxRoot);
                                UnityEngine.Object.Destroy(owned);
                                fxRoot = null;
                                break;
                            }
                        }
                    }
                    if (fxRoot != null) DestroyGo(fxRoot);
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

        private static bool ShouldRenderItem(RemoteItem item)
        {
            // 曲迁菇等飞行道具在距离过远 (>250m) 时不建不画, 节约 GPU
            Camera cam = Camera.main;
            if (cam != null && item.Kind == SpectatorWorldProtocol.KindItem)
            {
                Vector3 p = item.Root != null ? item.Root.transform.position : item.SmoothPos;
                if ((p - cam.transform.position).sqrMagnitude > 300f * 300f) return false;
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
                    item.BuiltDataHash = item.LastDataHash;
                    if (item.LastDataHash > 0) ApplyCookColor(go, (item.LastDataHash >> 16) & 0xFF);
                    if (item.TrailOn) ApplyTrailParticles(go, true);
                    item.Root = go;
                    item.Root.transform.SetPositionAndRotation(item.SmoothPos, item.SmoothRot);
                    item.Root.transform.localScale = item.Scale;
                    ApplyPlacementColorIfShowAll(go, slot);
                    break;
                }
                case SpectatorWorldProtocol.KindRope:
                {
                    GameObject prefab = LoadPlacedPrefab(item.PrefabName);
                    if (prefab == null) prefab = LoadFirstRopePrefab();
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
                    Transform[] allT = boneRoot.GetComponentsInChildren<Transform>(true);
                    item.Bones = new Transform[Mathf.Max(0, allT.Length - 1)];
                    for (int i = 0; i < item.Bones.Length; i++) item.Bones[i] = allT[i + 1];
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
                    item.Root.transform.position = Vector3.zero;
                    item.Root.transform.rotation = Quaternion.identity;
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
                    ApplyPlacementColorIfShowAll(go, slot);
                    break;
                }
                case SpectatorWorldProtocol.KindVine:
                {
                    GameObject prefab = LoadPlacedPrefab(item.PrefabName);
                    if (prefab == null) return;
                    GameObject go = BuildCleanVisual(prefab, "PCSR_World_Vine_" + item.Id, false, false, true);
                    if (go == null) return;
                    item.OwnedMat = ConfigureVineVisual(go, item.PointA, item.PointB, item.PointMid, item.MeshLength);
                    item.Root = go;
                    item.Root.transform.SetPositionAndRotation(item.PointA, Quaternion.identity);
                    ApplyPlacementColorIfShowAll(go, slot);
                    break;
                }
                case SpectatorWorldProtocol.KindBeanVine:
                {
                    GameObject prefab = LoadPlacedPrefab(item.PrefabName);
                    if (prefab == null) return;
                    GameObject go = BuildCleanVisual(prefab, "PCSR_World_BeanVine_" + item.Id, false, false, true);
                    if (go == null) return;
                    item.Root = go;
                    item.Root.transform.SetPositionAndRotation(item.SmoothPos, item.SmoothRot);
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
                    ApplyPlacementColorIfShowAll(go, slot);
                    break;
                }
                case SpectatorWorldProtocol.KindCannon:
                {
                    GameObject template = FindCannonTemplateCached();
                    GameObject go = template != null ? BuildCleanVisual(template, "PCSR_World_Cannon_" + item.Id, false, true) : null;
                    if (go == null) return;
                    item.Root = go;
                    item.Root.transform.SetPositionAndRotation(item.SmoothPos, item.SmoothRot);
                    ApplyCannonAngle(item);
                    ApplyPlacementColorIfShowAll(go, slot);
                    if (item.Lit) StartCannonFuse(item);
                    break;
                }
                case SpectatorWorldProtocol.KindAntiSphere:
                {
                    // 克隆地图里现有 AntiSphere 外观? 若无现成场景模板则构建半透明蓝白球体+光环粒子
                    GameObject go = BuildAntiSphereVisual(item.Radius);
                    if (go == null) return;
                    item.Root = go;
                    item.Root.transform.SetPositionAndRotation(item.SmoothPos, item.SmoothRot);
                    item.Root.transform.localScale = Vector3.one * (item.Radius * 2f);
                    ApplyPlacementColorIfShowAll(go, slot);
                    break;
                }
            }
        }

        private static GameObject _cannonTemplateCache;
        private static float _nextCannonTemplateSearchAt;

        private static GameObject FindCannonTemplateCached()
        {
            if (_cannonTemplateCache != null) return _cannonTemplateCache;
            float now = NowSeconds;
            if (now < _nextCannonTemplateSearchAt) return null;
            _nextCannonTemplateSearchAt = now + 2f;
            try
            {
                ScoutCannon[] all = UnityEngine.Object.FindObjectsByType<ScoutCannon>(FindObjectsSortMode.None);
                if (all != null && all.Length > 0)
                {
                    _cannonTemplateCache = all[0].gameObject;
                    return _cannonTemplateCache;
                }
                foreach (string path in new[] { "ScoutCannon", "0_Items/ScoutCannon", "Prefabs/ScoutCannon" })
                {
                    GameObject res = Resources.Load<GameObject>(path);
                    if (res != null) { _cannonTemplateCache = res; break; }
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

        private static GameObject BuildAntiSphereVisual(float radius)
        {
            try
            {
                GameObject go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                go.name = "PCSR_AntiSphereVisual";
                UnityEngine.Object.DestroyImmediate(go.GetComponent<Collider>());
                Renderer r = go.GetComponent<Renderer>();
                Shader sh = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard") ?? Shader.Find("Sprites/Default");
                if (sh != null)
                {
                    Material m = new Material(sh);
                    Color c = new Color(0.55f, 0.88f, 1f, 0.2f);
                    if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
                    m.color = c;
                    if (m.HasProperty("_Surface")) { m.SetFloat("_Surface", 1f); m.SetFloat("_Blend", 0f); }
                    m.SetOverrideTag("RenderType", "Transparent");
                    m.SetInt("_SrcBlend", 5); m.SetInt("_DstBlend", 10); m.SetInt("_ZWrite", 0);
                    m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                    m.renderQueue = 3000;
                    r.sharedMaterial = m;
                }
                r.shadowCastingMode = ShadowCastingMode.Off;
                r.receiveShadows = false;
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
            Renderer mr = meshT != null ? meshT.GetComponent<Renderer>() : go.GetComponentInChildren<Renderer>(true);
            if (mr != null && mr.sharedMaterial != null)
            {
                Material m = new Material(mr.sharedMaterial);
                if (m.HasProperty("_Hang")) m.SetFloat("_Hang", hang);
                if (num < 0.5f && m.HasProperty("_LengthScale")) m.SetFloat("_LengthScale", num * 2f);
                mr.sharedMaterial = m;
                owned = m;
            }
            return owned;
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
            // 平滑插值到目标位置 (最大间隔超过 2s 视为传送直接跳变)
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
                    item.Root.transform.SetPositionAndRotation(item.SmoothPos, item.SmoothRot);
                    Vector3 targetS = item.Scale;
                    item.Root.transform.localScale = Vector3.Lerp(item.Root.transform.localScale, targetS, 1f - Mathf.Exp(-dt * 10f));
                    if (item.LastDataHash != item.BuiltDataHash)
                    {
                        item.BuiltDataHash = item.LastDataHash;
                        ApplyCookColor(item.Root, (item.LastDataHash >> 16) & 0xFF);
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
                        item.ScaleTarget.localScale = Vector3.Lerp(item.ScaleTarget.localScale, item.Scale, k);
                        item.ScaleTarget.localRotation = Quaternion.Slerp(item.ScaleTarget.localRotation, item.OriginRot, k);
                    }
                    item.Root.transform.SetPositionAndRotation(item.SmoothPos, item.SmoothRot);
                    break;
                }
                case SpectatorWorldProtocol.KindCannon:
                {
                    item.Root.transform.SetPositionAndRotation(item.SmoothPos, item.SmoothRot);
                    ApplyCannonAngle(item);
                    // 本地引信进度到期后自动播开炮动画与粒子 (和选手端 fireTime 对齐)
                    if (item.Lit && item.LitStartAt > 0f && now - item.LitStartAt >= item.FireTime && !item.FirePlayed)
                    {
                        item.FirePlayed = true;
                        PlayCannonFireVisual(item);
                    }
                    if (item.Lit && item.LitStartAt > 0f && now - item.LitStartAt >= item.FireTime + 2f)
                        item.Lit = false;
                    break;
                }
                case SpectatorWorldProtocol.KindAntiSphere:
                {
                    item.Root.transform.SetPositionAndRotation(item.SmoothPos, item.SmoothRot);
                    item.Root.transform.localScale = Vector3.one * (item.Radius * 2f);
                    break;
                }
            }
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
                item.CurrentBones[i] = Vector3.Lerp(item.CurrentBones[i], target, t);
                item.CurrentBoneRots[i] = Quaternion.Slerp(item.CurrentBoneRots[i], tRot, t);
                bone.position = item.CurrentBones[i];
                bone.rotation = item.CurrentBoneRots[i];
                bool scaleOn = item.TargetBoneScaleOn == null || i >= item.TargetBoneScaleOn.Length || item.TargetBoneScaleOn[i];
                Vector3 wantS = scaleOn ? Vector3.one : Vector3.zero;
                if (bone.localScale != wantS) bone.localScale = wantS;
            }
            if (item.SkinnedRenderer != null)
            {
                Material wantMat = item.PrefabId == 1 && item.SpoolMat != null ? item.SpoolMat : item.RopeMat;
                if (wantMat != null && item.SkinnedRenderer.sharedMaterial != wantMat)
                    item.SkinnedRenderer.sharedMaterial = wantMat;
                if (item.SkinnedRenderer.sharedMaterial != null)
                {
                    float cutoff = item.Scale.x;
                    if (cutoff < 0f || cutoff > 1f) cutoff = 1f;
                    if (item.SkinnedRenderer.sharedMaterial.HasProperty("_RopeCutoff"))
                        item.SkinnedRenderer.sharedMaterial.SetFloat("_RopeCutoff", cutoff);
                }
            }
        }

        private static void ApplyCannonAngle(RemoteItem item)
        {
            if (item.Root == null) return;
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
            // 点燃冒烟粒子优先播放名字或位置靠近引信的粒子; 保险起见播放所有非开火爆发粒子在 StartCannon 阶段
            ParticleSystem[] ps = go.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < ps.Length; i++)
            {
                if (ps[i] == null) continue;
                // 保留持续型引信冒烟, 大爆炸类在 Fire 阶段再播
                ps[i].Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            }
            if (ps.Length > 0 && ps[0] != null) ps[0].Play(true);
        }

        private static void PlayCannonFireVisual(RemoteItem item)
        {
            if (item.Root == null) return;
            Animator anim = item.Root.GetComponentInChildren<Animator>(true);
            if (anim != null) { try { anim.Play("Fire"); } catch { } }
            ParticleSystem[] ps = item.Root.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < ps.Length; i++)
            {
                if (ps[i] == null) continue;
                if (i > 0 || ps[i].main.duration < 3f) ps[i].Play(true);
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
                        foreach (MonoBehaviour mb in UnityEngine.Object.FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
                        {
                            if (mb != null && mb.GetType().FullName == "Peak.Action_CloneSelectedItem")
                            {
                                FieldInfo pOk = mb.GetType().GetField("particle");
                                FieldInfo pFail = mb.GetType().GetField("particleFail");
                                if (pOk != null && _cloneParticleOk == null) _cloneParticleOk = pOk.GetValue(mb) as GameObject;
                                if (pFail != null && _cloneParticleFail == null) _cloneParticleFail = pFail.GetValue(mb) as GameObject;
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

            // 绘制 0.5s 渐隐连线光束 (使用独立 LineRenderer, 无需 prefab)
            GameObject lineGo = new GameObject("PCSR_CloneBeam");
            lineGo.transform.SetParent(_holderRoot, true);
            LineRenderer lr = lineGo.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.positionCount = 2;
            lr.SetPositions(new[] { from, to });
            lr.startWidth = 0.12f;
            lr.endWidth = 0.12f;
            Shader sh = Shader.Find("Sprites/Default") ?? Shader.Find("Universal Render Pipeline/Unlit");
            if (sh != null)
            {
                Material m = new Material(sh);
                Color c = ok ? new Color(0.85f, 0.95f, 1f, 1f) : new Color(1f, 0.35f, 0.35f, 1f);
                if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
                m.color = c;
                lr.material = m;
                lr.startColor = c;
                lr.endColor = c;
            }
            TempEffects.Add(new TempEffect { Root = lineGo, ExpireAt = NowSeconds + 0.6f });
        }

        private static void DestroyGoIn(GameObject go, float seconds)
        {
            if (go == null) return;
            TempEffects.Add(new TempEffect { Root = go, ExpireAt = NowSeconds + seconds });
        }

        // ---------- 纯视觉克隆清理工具 (保留材质、Animator、ParticleSystem、LineRenderer) ----------

        public static GameObject BuildCleanVisual(GameObject prefab, string name, bool enableAllRenderers = true, bool keepAnimator = false, bool keepParticles = false)
        {
            if (prefab == null) return null;
            GameObject root = new GameObject("PCSR_VisualHolder");
            root.SetActive(false);
            GameObject clone = UnityEngine.Object.Instantiate(prefab, Vector3.zero, Quaternion.identity, root.transform);
            clone.name = name;
            clone.transform.localPosition = Vector3.zero;
            CleanVisualComponents(clone, keepParticles, keepLineRenderer: true, keepLights: false, keepAnimator: keepAnimator);
            if (enableAllRenderers)
            {
                Renderer[] rs = clone.GetComponentsInChildren<Renderer>(true);
                foreach (Renderer r in rs)
                {
                    if (r == null) continue;
                    // 阴影贴图/轮廓专用对象与粒子渲染器不强制开启 (粒子由 ParticleSystem 自身控制显隐)
                    if (r is ParticleSystemRenderer || r.gameObject.name.IndexOf("Shadow", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    r.enabled = true;
                    r.forceRenderingOff = false;
                    r.shadowCastingMode = ShadowCastingMode.Off;
                    r.receiveShadows = true;
                }
            }
            root.SetActive(true);
            clone.transform.SetParent(_holderRoot != null ? _holderRoot : null, true);
            UnityEngine.Object.Destroy(root);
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

        private static GameObject LoadPlacedPrefab(string prefabName)
        {
            if (string.IsNullOrEmpty(prefabName)) return null;
            GameObject cached;
            if (PlacedPrefabCache.TryGetValue(prefabName, out cached)) return cached;
            GameObject val = Resources.Load<GameObject>(prefabName);
            if (val == null) val = Resources.Load<GameObject>("0_Items/" + prefabName);
            if (val == null)
            {
                try
                {
                    for (int id = 0; id < 600; id++)
                    {
                        Item it = GhostItemTrack.ResolvePrefab((ushort)id);
                        if (it != null && it.name == prefabName) { val = it.gameObject; break; }
                    }
                }
                catch { }
            }
            PlacedPrefabCache[prefabName] = val;
            return val;
        }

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
            OpenLuggageIds.Clear();
            LocallyHandledItems.Clear();
            SpectatorResidualGuard.RestoreAll();
            SpectatorNativeLuggageVisual.Reset();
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
            DestroyGo(item.Root);
            item.Root = null;
        }

        private static void DestroyGo(GameObject go)
        {
            if (go != null) UnityEngine.Object.Destroy(go);
        }
    }
}
