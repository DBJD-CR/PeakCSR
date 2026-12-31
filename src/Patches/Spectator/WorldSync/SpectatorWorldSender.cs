using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Photon.Pun;
using RankedPeak.Live;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 选手端世界采样上报: 仅在 PCSR 房、非观战态、房内有观战者(或本地回放录制旁路)时工作
    // 场景组件缓存 + 先判脏后序列化 + 复用批次/Entry/MemoryStream 缓冲, 避免周期性全场景扫描与 GC 尖刺
    internal static class SpectatorWorldSender
    {
        private const float TrackRadius = 200f;
        private const float ActiveInterval = 0.1f;
        private const float StaticRefreshSeconds = 8f;
        private const float FxRefreshSeconds = 0.5f;
        private const float LuggageScanSeconds = 5f;
        private const float TrackCacheSeconds = 1.5f;

        private sealed class Entry
        {
            public byte Kind;
            public Vector3 LastPos;
            public Quaternion LastRot;
            public float LastSentAt = -999f;
            public Vector3 LastTipPos;
            public float LastCutoff = -1f;
            public float LastRadius = -1f;
            public int LastAux;
        }

        private sealed class PendingUpsert
        {
            public uint Key;
            public byte Kind;
            public Vector3 Pos;
            public Quaternion Rot;
            public byte[] Bytes;
            public Vector3 TipPos;
            public float Cutoff;
            public int Aux;
        }

        private sealed class RopeTrack
        {
            public Rope Rope;
            public RopeBoneVisualizer Vis;
            public Transform[] AllTransforms;
            public Renderer MeshRenderer;
            public string PrefabName;
            public Vector3[] Positions = new Vector3[96];
            public Quaternion[] Rotations = new Quaternion[96];
            public int BoneCount;
        }

        private sealed class VineTrack
        {
            public JungleVine Vine;
            public Transform MeshT;
            public Material InstanceMat;
            public string PrefabName;
            public float LastHang;
        }

        private sealed class BeanTrack
        {
            public MagicBeanVine Bean;
            public PhotonView Pv;
            public string PrefabName;
            public string OriginRelPath;
        }

        private sealed class CannonTrack
        {
            public ScoutCannon Cannon;
            public PhotonView Pv;
            public Transform CannonChild;
        }

        private sealed class SphereTrack
        {
            public MonoBehaviour Comp;
            public PhotonView Pv;
            public SphereCollider Col;
        }

        private static readonly Dictionary<uint, Entry> SentEntries = new Dictionary<uint, Entry>();
        private static readonly HashSet<uint> SeenKeys = new HashSet<uint>();
        private static readonly List<uint> RemoveBuffer = new List<uint>();
        private static readonly List<PendingUpsert> BatchPool = new List<PendingUpsert>();
        private static int BatchCount;
        private static readonly List<uint> SentBatchKeys = new List<uint>();
        private static readonly List<byte[]> RecListScratch = new List<byte[]>(16);

        private static readonly MemoryStream _ms = new MemoryStream(256);
        private static readonly BinaryWriter _bw = new BinaryWriter(_ms);

        private static Luggage[] CachedLuggage;
        private static float _nextLuggageScan;
        private static float _nextScanAt;
        private static float _nextFxAt;
        private static float _nextHeartbeatAllAt;
        private static bool _wasSending;
        private static bool _forceFullNext;
        private static string _lastFxPayload = "";

        internal static bool LocalReplayCaptureEnabled;

        public static void TickSender()
        {
            try
            {
                if (ReplayPlaybackService.Active)
                {
                    LocalReplayCaptureEnabled = false;
                    if (_wasSending)
                    {
                        _wasSending = false;
                        ResetSenderState();
                    }
                    return;
                }

                bool localCapture = LocalReplayCaptureEnabled;
                bool active = CanSendWorld(out Character local, out RaceLiveConnection conn, localCapture);
                if (!active)
                {
                    if (_wasSending)
                    {
                        _wasSending = false;
                        ResetSenderState();
                        if (!localCapture && conn != null && conn.IsConnected)
                            SpectatorWorldTransport.SendToServer(SpectatorWorldProtocol.BuildSimpleFrame(SpectatorWorldProtocol.MsgClear));
                    }
                    return;
                }

                float now = Time.unscaledTime;
                int trafficLevel = VpsTrafficGuard.Level;
                // 本地录制保持固定 10Hz 采样保证回放流畅; 网络上行节流在 FlushUpserts 单独按档位跳发, 不拖累本地采样
                if (!localCapture && (trafficLevel >= 2 || now < _nextScanAt)) return;
                if (localCapture && now < _nextScanAt) return;
                float interval = localCapture ? ActiveInterval : (trafficLevel >= 1 ? 0.35f : ActiveInterval);
                _nextScanAt = now + interval;
                _wasSending = true;

                SeenKeys.Clear();

                bool fullSweep = _forceFullNext || now >= _nextHeartbeatAllAt;
                if (_forceFullNext) _forceFullNext = false;
                if (now >= _nextHeartbeatAllAt) _nextHeartbeatAllAt = now + 8f;

                Vector3 origin = local.Center;
                RefreshTrackCaches(now);

                ScanItems(origin, now, fullSweep);
                ScanRopes(origin, now, fullSweep);
                ScanVines(origin, now, fullSweep);
                ScanBeanVines(origin, now, fullSweep);
                ScanCannons(origin, now, fullSweep);
                ScanAntiSpheres(origin, now, fullSweep);
                ScanPlacedAnchors(origin, now, fullSweep);
                ScanPitons(origin, now, fullSweep);
                ScanCampfires(now, fullSweep);
                ScanLuggage(now, fullSweep);
                if (local != null)
                {
                    ScanBalloons(local, now, fullSweep);
                    ScanRescueHookChain(local, now);
                }

                RemoveBuffer.Clear();
                foreach (KeyValuePair<uint, Entry> kv in SentEntries)
                {
                    if (!SeenKeys.Contains(kv.Key)) RemoveBuffer.Add(kv.Key);
                }
                for (int i = 0; i < RemoveBuffer.Count; i++) SentEntries.Remove(RemoveBuffer[i]);
                FlushRemoves();
                FlushUpserts();

                if (now >= _nextFxAt)
                {
                    _nextFxAt = now + FxRefreshSeconds;
                    SendPlayerFx(local, fullSweep);
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("world.sender.tick"))
                    PcsrLog.LogWarning("[PeakCSR] 世界同步采样异常: " + DiagOnce.Describe(ex, "world.sender.tick"));
            }
        }

        private static bool CanSendWorld(out Character local, out RaceLiveConnection conn, bool forLocalReplay = false)
        {
            local = null;
            conn = RaceLiveConnection.Instance;
            if (!forLocalReplay && !SpectatorWorldTransport.IsWorldSyncEnabled()) return false;
            if (!forLocalReplay && (!PcsrLiveRaceGate.IsPcsrRoom() || !PcsrLiveRaceGate.HasActiveSpectators)) return false;
            if (PcsrLiveRaceGate.IsWatchingOthers() || RaceService.Instance != null && RaceService.Instance.IsSpectator) return false;
            local = Character.localCharacter;
            if (local == null || local.data == null || local.data.dead) return false;
            RaceInfo race = RaceService.Instance != null ? RaceService.Instance.CurrentRace : null;
            if (race == null) return false;
            return race.Status == "running" || race.Status == "countdown";
        }

        private static void ResetSenderState()
        {
            SentEntries.Clear();
            BatchCount = 0;
            SentBatchKeys.Clear();
            LuggageKeyToId.Clear();
            _forceFullNext = true;
            _lastFxPayload = null;
        }

        internal static void ResetSenderStateForReplayRecording()
        {
            ResetSenderState();
            _nextScanAt = 0f;
            _nextHeartbeatAllAt = 0f;
        }

        public static void RequestFullResync()
        {
            if (!CanSendWorld(out _, out _, false)) return;
            SentEntries.Clear();
            _forceFullNext = true;
            _nextHeartbeatAllAt = 0f;
            _nextScanAt = 0f;
            _nextFxAt = 0f;
            _nextTrackCacheAt = 0f;
            _nextRopesRefreshAt = 0f;
        }

        private static bool _writingRecord;
        private static readonly MemoryStream _ms2 = new MemoryStream(256);
        private static readonly BinaryWriter _bw2 = new BinaryWriter(_ms2);

        // 通过泛型参数传值替代闭包捕获, 配合静态 lambda 消除每次采样 new 委托/闭包对象的 GC 分配
        private static byte[] WriteRecord<T>(T args, Action<BinaryWriter, T> fill)
        {
            MemoryStream ms = _writingRecord ? _ms2 : _ms;
            BinaryWriter bw = _writingRecord ? _bw2 : _bw;
            bool prev = _writingRecord;
            _writingRecord = true;
            try
            {
                ms.SetLength(0);
                ms.Position = 0;
                fill(bw, args);
                bw.Flush();
                return ms.ToArray();
            }
            finally
            {
                _writingRecord = prev;
            }
        }

        private readonly struct ItemRecArgs
        {
            public readonly ushort ViewId;
            public readonly ushort ItemId;
            public readonly Vector3 Pos;
            public readonly Quaternion Rot;
            public readonly byte Cook;
            public readonly byte Flags;
            public readonly byte ScalePct;
            public readonly string Prefab;

            public ItemRecArgs(ushort viewId, ushort itemId, Vector3 pos, Quaternion rot, byte cook, byte flags, byte scalePct, string prefab)
            { ViewId = viewId; ItemId = itemId; Pos = pos; Rot = rot; Cook = cook; Flags = flags; ScalePct = scalePct; Prefab = prefab; }
        }

        private static readonly Action<BinaryWriter, ItemRecArgs> WriteItemRec = static (w, a) =>
        {
            w.Write((byte)SpectatorWorldProtocol.KindItem);
            w.Write(a.ViewId);
            w.Write(a.ItemId);
            SpectatorWorldProtocol.WriteVec3(w, a.Pos);
            SpectatorWorldProtocol.WriteQuatCompact(w, a.Rot);
            w.Write(a.Cook);
            w.Write(a.Flags);
            w.Write(a.ScalePct);
            SpectatorWorldProtocol.WriteString(w, a.Prefab);
        };

        private static readonly Dictionary<Item, ParticleSystem[]> TrailPsCache = new Dictionary<Item, ParticleSystem[]>();

        private static void ScanItems(Vector3 origin, float now, bool fullSweep)
        {
            var items = Item.ALL_ITEMS;
            if (items == null) return;
            int count = items.Count;
            for (int i = 0; i < count; i++)
            {
                Item it = items[i];
                if (it == null || it.photonView == null || it.itemState != ItemState.Ground) continue;
                Transform t = it.transform;
                Vector3 pos = t.position;
                if ((pos - origin).sqrMagnitude > TrackRadius * TrackRadius) continue;
                int id = it.photonView.ViewID;
                if (id <= 0 || id > 65535) continue;
                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindItem, (ushort)id);
                SeenKeys.Add(key);

                Quaternion rot = t.rotation;
                bool moving = false;
                try { moving = it.rig != null && !it.rig.isKinematic && !it.rig.IsSleeping(); } catch { }

                Entry prev;
                bool isNew = !SentEntries.TryGetValue(key, out prev) || prev == null;
                float movedSq = isNew ? 999f : (prev.LastPos - pos).sqrMagnitude;
                float minDist = moving ? 0.06f : 0.12f;
                float angle = isNew ? 999f : Quaternion.Angle(prev.LastRot, rot);
                if (!isNew && movedSq <= minDist * minDist && angle <= 4f && it.itemID != 0
                    && now - prev.LastSentAt < (fullSweep ? 8f : StaticRefreshSeconds)) continue;

                ushort itemId = it.itemID;
                int cook = ReadCook(it.data);
                byte flags = 0;
                if (moving && HasActiveTrail(it)) flags |= 1;

                string prefab = PrefabBaseCached(it.gameObject.name);
                byte scalePct = (byte)Mathf.Clamp(Mathf.RoundToInt(t.localScale.x * 100f), 1, 250);
                byte[] rec = WriteRecord(new ItemRecArgs((ushort)id, itemId, pos, rot, (byte)cook, flags, scalePct, prefab), WriteItemRec);
                QueueUpsert(key, (byte)SpectatorWorldProtocol.KindItem, rec, pos, rot, now);
            }
        }

        private static readonly Dictionary<string, string> PrefabNameCache = new Dictionary<string, string>();
        private static string PrefabBaseCached(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            string cached;
            if (PrefabNameCache.TryGetValue(name, out cached)) return cached;
            string result = PrefabBase(name);
            if (PrefabNameCache.Count < 2048) PrefabNameCache[name] = result;
            return result;
        }

        private static int ReadCook(ItemInstanceData data)
        {
            if (data == null) return 0;
            IntItemData val;
            if (data.TryGetDataEntry<IntItemData>(DataEntryKey.CookedAmount, out val) && val != null)
                return Mathf.Clamp(val.Value, 0, 12);
            return 0;
        }

        private static bool HasActiveTrail(Item it)
        {
            try
            {
                ParticleSystem[] ps;
                if (!TrailPsCache.TryGetValue(it, out ps) || ps == null)
                {
                    ps = it.GetComponentsInChildren<ParticleSystem>(false);
                    TrailPsCache[it] = ps;
                }
                for (int i = 0; i < ps.Length; i++)
                    if (ps[i] != null && ps[i].isPlaying) return true;
            }
            catch { }
            return false;
        }

        private static Rope[] CachedRopes;
        private static float _nextRopesRefreshAt;
        private static readonly List<RopeTrack> RopeTracks = new List<RopeTrack>();

        private static int _staggerCursor;

        // 轮转错峰缓存刷新: 每次只扫一类组件 (0.25s 一类, 1.75s 轮完一圈), 避免同一帧连续多次全场 FindObjectsByType
        private static void RefreshTrackCaches(float now)
        {
            if (now < _nextTrackCacheAt) return;
            _nextTrackCacheAt = now + 0.25f;

            if (TrailPsCache.Count > 256)
            {
                var dead = new List<Item>();
                foreach (KeyValuePair<Item, ParticleSystem[]> kv in TrailPsCache)
                    if (kv.Key == null) dead.Add(kv.Key);
                for (int i = 0; i < dead.Count; i++) TrailPsCache.Remove(dead[i]);
            }

            switch (_staggerCursor)
            {
                case 0:
                    CachedVines = UnityEngine.Object.FindObjectsByType<JungleVine>(FindObjectsSortMode.None);
                    VineTracks.Clear();
                    for (int i = 0; i < CachedVines.Length; i++)
                    {
                        JungleVine v = CachedVines[i];
                        if (v == null) continue;
                        VineTracks.Add(new VineTrack
                        {
                            Vine = v,
                            MeshT = v.transform.Find("Mesh"),
                            PrefabName = PrefabBaseCached(v.gameObject.name)
                        });
                    }
                    break;
                case 1:
                    CachedBeans = UnityEngine.Object.FindObjectsByType<MagicBeanVine>(FindObjectsSortMode.None);
                    BeanTracks.Clear();
                    for (int i = 0; i < CachedBeans.Length; i++)
                    {
                        MagicBeanVine b = CachedBeans[i];
                        if (b == null || b.vineOriginTransform == null) continue;
                        BeanTracks.Add(new BeanTrack
                        {
                            Bean = b,
                            Pv = b.GetComponent<PhotonView>(),
                            PrefabName = PrefabBaseCached(b.gameObject.name),
                            OriginRelPath = GetRelativePath(b.transform, b.vineOriginTransform)
                        });
                    }
                    break;
                case 2:
                    CachedCannons = UnityEngine.Object.FindObjectsByType<ScoutCannon>(FindObjectsSortMode.None);
                    CannonTracks.Clear();
                    for (int i = 0; i < CachedCannons.Length; i++)
                    {
                        ScoutCannon c = CachedCannons[i];
                        if (c == null) continue;
                        CannonTracks.Add(new CannonTrack
                        {
                            Cannon = c,
                            Pv = c.GetComponent<PhotonView>(),
                            CannonChild = c.transform.Find("Cannon")
                        });
                    }
                    break;
                case 3:
                    if (_antiSphereType == null) _antiSphereType = typeof(Character).Assembly.GetType("Peak.AntiSphere");
                    CachedAntiSpheres = _antiSphereType != null ? UnityEngine.Object.FindObjectsByType(_antiSphereType, FindObjectsSortMode.None) : new UnityEngine.Object[0];
                    SphereTracks.Clear();
                    for (int i = 0; i < CachedAntiSpheres.Length; i++)
                    {
                        MonoBehaviour mb = CachedAntiSpheres[i] as MonoBehaviour;
                        if (mb == null) continue;
                        SphereTracks.Add(new SphereTrack
                        {
                            Comp = mb,
                            Pv = mb.GetComponent<PhotonView>(),
                            Col = mb.GetComponent<SphereCollider>()
                        });
                    }
                    break;
                case 4:
                    RefreshRopeTracks();
                    break;
                case 5:
                    CachedAnchors = UnityEngine.Object.FindObjectsByType<RopeAnchor>(FindObjectsSortMode.None);
                    _nextAnchorScanAt = now + 2f;
                    AnchorPrefabNames.Clear();
                    break;
                case 6:
                    CachedLuggage = UnityEngine.Object.FindObjectsByType<Luggage>(FindObjectsSortMode.None);
                    _nextLuggageScan = now + 5f;
                    break;
            }
            _staggerCursor = (_staggerCursor + 1) % 7;
        }

        private static void RefreshRopeTracks()
        {
            CachedRopes = UnityEngine.Object.FindObjectsByType<Rope>(FindObjectsSortMode.None);
            RopeTracks.Clear();
            for (int i = 0; i < CachedRopes.Length; i++)
            {
                Rope r = CachedRopes[i];
                if (r == null || r.photonView == null) continue;
                if (!r.photonView.IsMine) continue;
                RopeBoneVisualizer vis = r.GetComponentInChildren<RopeBoneVisualizer>(true);
                if (vis == null || vis.boneRoot == null) continue;
                // 按骨骼名自然排序 (Bone, Bone.001, Bone.002...) 保证发送端与接收端克隆体的索引严格一致
                List<Transform> sorted = new List<Transform>(vis.boneRoot.transform.GetComponentsInChildren<Transform>(true));
                sorted.Remove(vis.boneRoot.transform);
                sorted.Sort(CompareBoneName);
                Transform[] allT = new Transform[sorted.Count + 1];
                allT[0] = vis.boneRoot.transform;
                for (int s = 0; s < sorted.Count; s++) allT[s + 1] = sorted[s];
                if (allT.Length <= 1) continue;
                string prefabName = PrefabBaseCached(r.gameObject.name);
                if (r.gameObject.name.StartsWith("Rope", StringComparison.Ordinal) == false && vis.transform != null)
                    prefabName = PrefabBaseCached(vis.gameObject.name);
                RopeTracks.Add(new RopeTrack
                {
                    Rope = r,
                    Vis = vis,
                    AllTransforms = allT,
                    MeshRenderer = r.GetComponentInChildren<SkinnedMeshRenderer>(true),
                    PrefabName = prefabName,
                    BoneCount = Mathf.Min(96, allT.Length - 1)
                });
            }
        }

        private static float _nextTrackCacheAt;
        private static JungleVine[] CachedVines;
        private static readonly List<VineTrack> VineTracks = new List<VineTrack>();
        private static MagicBeanVine[] CachedBeans;
        private static ScoutCannon[] CachedCannons;
        private static UnityEngine.Object[] CachedAntiSpheres;
        private static readonly List<BeanTrack> BeanTracks = new List<BeanTrack>();
        private static readonly List<CannonTrack> CannonTracks = new List<CannonTrack>();
        private static readonly List<SphereTrack> SphereTracks = new List<SphereTrack>();

        private static void ScanRopes(Vector3 origin, float now, bool fullSweep)
        {
            if (CachedRopes == null || RopeTracks.Count == 0)
            {
                if (now >= _nextRopesRefreshAt)
                {
                    _nextRopesRefreshAt = now + 1.5f;
                    RefreshRopeTracks();
                }
            }

            for (int i = 0; i < RopeTracks.Count; i++)
            {
                RopeTrack rt = RopeTracks[i];
                Rope r = rt.Rope;
                if (r == null || r.photonView == null || !r.photonView.IsMine) continue;
                int id = r.photonView.ViewID;
                if (id <= 0 || id > 65535) continue;
                Transform[] allT = rt.AllTransforms;
                if (allT[1] == null) continue;
                Vector3 firstPos = allT[1].position;
                Vector3 lastPos = allT[rt.BoneCount].position;

                int state = (int)r.attachmenState;
                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindRope, (ushort)id);
                uint cutoffKey = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindRope, (ushort)(id ^ 0x8000));

                float cutoff = 1f;
                Renderer mr = rt.MeshRenderer;
                if (mr != null && mr.sharedMaterial != null && mr.sharedMaterial.HasProperty("_RopeCutoff"))
                    cutoff = mr.sharedMaterial.GetFloat("_RopeCutoff");

                // 距离参照取首尾骨骼离选手最近的一端, 避免垂下几十米后锚点超 130m 把下端绳段漏掉
                float dA = (firstPos - origin).sqrMagnitude;
                float dB = (lastPos - origin).sqrMagnitude;
                if (Mathf.Min(dA, dB) > TrackRadius * TrackRadius) continue;
                SeenKeys.Add(key);

                Entry prev;
                bool isNew = !SentEntries.TryGetValue(key, out prev) || prev == null;
                float tipMovedSq = isNew ? 999f : (prev.LastTipPos - lastPos).sqrMagnitude;
                bool cutoffMoving = isNew || Mathf.Abs(cutoff - (prev != null ? prev.LastCutoff : -1f)) > 0.01f;
                bool activeState = state == 1 || tipMovedSq > 0.0004f || cutoffMoving || isNew;
                if (!activeState && now - (prev != null ? prev.LastSentAt : 0f) < (fullSweep ? 8f : StaticRefreshSeconds)) continue;

                int boneCount = rt.BoneCount;
                for (int b = 0; b < boneCount; b++)
                {
                    Transform bt = allT[b + 1];
                    rt.Positions[b] = bt != null ? bt.position : firstPos;
                    rt.Rotations[b] = bt != null ? bt.rotation : Quaternion.identity;
                }
                Vector3 first = rt.Positions[0];
                Vector3 startPt = rt.Vis.StartTransform != null ? rt.Vis.StartTransform.position : first;
                Quaternion ropeRot = r.transform.rotation;
                byte[] rec = WriteRopeRecord((ushort)id, rt.PrefabName, (byte)state, startPt, ropeRot, cutoff, boneCount, allT, rt.Positions, rt.Rotations);
                QueueUpsert(key, (byte)SpectatorWorldProtocol.KindRope, rec, first, rt.Rotations[0], now, lastPos, cutoff);
            }
        }

        private static int CompareBoneName(Transform a, Transform b)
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
                    int rawLenA = ia - sa, rawLenB = ib - sb;
                    while (sa < ia - 1 && na[sa] == '0') sa++;
                    while (sb < ib - 1 && nb[sb] == '0') sb++;
                    int lenA = ia - sa, lenB = ib - sb;
                    if (lenA != lenB) return lenA.CompareTo(lenB);
                    for (int k = 0; k < lenA; k++)
                    {
                        char dA = na[sa + k], dB = nb[sb + k];
                        if (dA != dB) return dA.CompareTo(dB);
                    }
                    if (rawLenA != rawLenB) return rawLenA.CompareTo(rawLenB);
                }
                else
                {
                    if (ca != cb) return ca.CompareTo(cb);
                    ia++; ib++;
                }
            }
            return (na.Length - ia).CompareTo(nb.Length - ib);
        }

        private static byte[] WriteRopeRecord(ushort id, string prefabName, byte state, Vector3 startPt, Quaternion ropeRot,
            float cutoff, int boneCount, Transform[] allT, Vector3[] positions, Quaternion[] rotations)
        {
            MemoryStream ms = _writingRecord ? _ms2 : _ms;
            BinaryWriter bw = _writingRecord ? _bw2 : _bw;
            bool prev = _writingRecord;
            _writingRecord = true;
            try
            {
                ms.SetLength(0);
                ms.Position = 0;
                bw.Write((byte)SpectatorWorldProtocol.KindRope);
                bw.Write(id);
                SpectatorWorldProtocol.WriteString(bw, prefabName);
                bw.Write(state);
                SpectatorWorldProtocol.WriteVec3(bw, startPt);
                SpectatorWorldProtocol.WriteQuatCompact(bw, ropeRot);
                bw.Write(cutoff);
                bw.Write((byte)boneCount);
                for (int b = 0; b < boneCount; b++)
                {
                    bool scaleOn = allT[b + 1] != null && allT[b + 1].localScale.x > 0.5f;
                    SpectatorWorldProtocol.WriteVec3(bw, positions[b]);
                    SpectatorWorldProtocol.WriteQuatCompact(bw, rotations[b]);
                    bw.Write(scaleOn ? (byte)1 : (byte)0);
                }
                bw.Flush();
                return ms.ToArray();
            }
            finally
            {
                _writingRecord = prev;
            }
        }

        private readonly struct SimplePropArgs
        {
            public readonly byte Kind;
            public readonly ushort Id;
            public readonly byte SubKind;
            public readonly string Prefab;
            public readonly Vector3 Pos;
            public readonly Quaternion Rot;

            public SimplePropArgs(byte kind, ushort id, byte subKind, string prefab, Vector3 pos, Quaternion rot)
            { Kind = kind; Id = id; SubKind = subKind; Prefab = prefab; Pos = pos; Rot = rot; }
        }

        private static readonly Action<BinaryWriter, SimplePropArgs> WriteKindOnlyPos = static (w, a) =>
        {
            w.Write(a.Kind);
            w.Write(a.Id);
            SpectatorWorldProtocol.WriteVec3(w, a.Pos);
        };

        private static readonly Action<BinaryWriter, SimplePropArgs> WriteKindIdPosRot = static (w, a) =>
        {
            w.Write(a.Kind);
            w.Write(a.Id);
            SpectatorWorldProtocol.WriteVec3(w, a.Pos);
            SpectatorWorldProtocol.WriteQuatCompact(w, a.Rot);
        };

        private static readonly Action<BinaryWriter, SimplePropArgs> WritePropWithSubKind = static (w, a) =>
        {
            w.Write(a.Kind);
            w.Write(a.Id);
            w.Write(a.SubKind);
            SpectatorWorldProtocol.WriteString(w, a.Prefab);
            SpectatorWorldProtocol.WriteVec3(w, a.Pos);
            SpectatorWorldProtocol.WriteQuatCompact(w, a.Rot);
        };

        private readonly struct VineRecArgs
        {
            public readonly ushort Id;
            public readonly string Prefab;
            public readonly Vector3 From, To, Mid;
            public readonly float Len;
            public VineRecArgs(ushort id, string prefab, Vector3 from, Vector3 to, Vector3 mid, float len)
            { Id = id; Prefab = prefab; From = from; To = to; Mid = mid; Len = len; }
        }

        private static readonly Action<BinaryWriter, VineRecArgs> WriteVineRec = static (w, a) =>
        {
            w.Write((byte)SpectatorWorldProtocol.KindVine);
            w.Write(a.Id);
            SpectatorWorldProtocol.WriteString(w, a.Prefab);
            SpectatorWorldProtocol.WriteVec3(w, a.From);
            SpectatorWorldProtocol.WriteVec3(w, a.To);
            SpectatorWorldProtocol.WriteVec3(w, a.Mid);
            w.Write(a.Len);
        };

        private readonly struct BeanVineRecArgs
        {
            public readonly ushort Id;
            public readonly string Prefab, OriginRelPath;
            public readonly Vector3 Pos, Scale;
            public readonly Quaternion Rot, VRot;
            public BeanVineRecArgs(ushort id, string prefab, Vector3 pos, Quaternion rot, Vector3 scale, Quaternion vRot, string originRelPath)
            { Id = id; Prefab = prefab; Pos = pos; Rot = rot; Scale = scale; VRot = vRot; OriginRelPath = originRelPath; }
        }

        private static readonly Action<BinaryWriter, BeanVineRecArgs> WriteBeanVineRec = static (w, a) =>
        {
            w.Write((byte)SpectatorWorldProtocol.KindBeanVine);
            w.Write(a.Id);
            SpectatorWorldProtocol.WriteString(w, a.Prefab);
            SpectatorWorldProtocol.WriteVec3(w, a.Pos);
            SpectatorWorldProtocol.WriteQuatCompact(w, a.Rot);
            SpectatorWorldProtocol.WriteVec3(w, a.Scale);
            SpectatorWorldProtocol.WriteQuatCompact(w, a.VRot);
            SpectatorWorldProtocol.WriteString(w, a.OriginRelPath);
        };

        private readonly struct CannonRecArgs
        {
            public readonly ushort Id;
            public readonly Vector3 Pos;
            public readonly Quaternion Rot;
            public readonly float Angle, FireTime;
            public readonly byte Lit;
            public CannonRecArgs(ushort id, Vector3 pos, Quaternion rot, float angle, byte lit, float fireTime)
            { Id = id; Pos = pos; Rot = rot; Angle = angle; Lit = lit; FireTime = fireTime; }
        }

        private static readonly Action<BinaryWriter, CannonRecArgs> WriteCannonRec = static (w, a) =>
        {
            w.Write((byte)SpectatorWorldProtocol.KindCannon);
            w.Write(a.Id);
            SpectatorWorldProtocol.WriteVec3(w, a.Pos);
            SpectatorWorldProtocol.WriteQuatCompact(w, a.Rot);
            w.Write(a.Angle);
            w.Write(a.Lit);
            w.Write(a.FireTime);
        };

        private readonly struct SphereRecArgs
        {
            public readonly ushort Id;
            public readonly Vector3 Pos;
            public readonly Quaternion Rot;
            public readonly float Radius, Life;
            public SphereRecArgs(ushort id, Vector3 pos, Quaternion rot, float radius, float life)
            { Id = id; Pos = pos; Rot = rot; Radius = radius; Life = life; }
        }

        private static readonly Action<BinaryWriter, SphereRecArgs> WriteSphereRec = static (w, a) =>
        {
            w.Write((byte)SpectatorWorldProtocol.KindAntiSphere);
            w.Write(a.Id);
            SpectatorWorldProtocol.WriteVec3(w, a.Pos);
            SpectatorWorldProtocol.WriteQuatCompact(w, a.Rot);
            w.Write(a.Radius);
            w.Write(a.Life);
        };

        private readonly struct BalloonRecArgs
        {
            public readonly ushort Id;
            public readonly Vector3 Pos;
            public readonly Quaternion Rot;
            public readonly byte Color;
            public BalloonRecArgs(ushort id, Vector3 pos, Quaternion rot, byte color)
            { Id = id; Pos = pos; Rot = rot; Color = color; }
        }

        private static readonly Action<BinaryWriter, BalloonRecArgs> WriteBalloonRec = static (w, a) =>
        {
            w.Write((byte)SpectatorWorldProtocol.KindBalloon);
            w.Write(a.Id);
            SpectatorWorldProtocol.WriteVec3(w, a.Pos);
            SpectatorWorldProtocol.WriteQuatCompact(w, a.Rot);
            w.Write(a.Color);
        };

        private readonly struct HookRecArgs
        {
            public readonly ushort Id;
            public readonly Vector3 From, To;
            public HookRecArgs(ushort id, Vector3 from, Vector3 to) { Id = id; From = from; To = to; }
        }

        private static readonly Action<BinaryWriter, HookRecArgs> WriteHookRec = static (w, a) =>
        {
            w.Write((byte)SpectatorWorldProtocol.KindHook);
            w.Write(a.Id);
            SpectatorWorldProtocol.WriteVec3(w, a.From);
            SpectatorWorldProtocol.WriteVec3(w, a.To);
        };

        // 同步普通绳锚 (非场景原生, 本机放置的 RopeAnchor), 回放里补全挂绳锚点外观
        private static RopeAnchor[] CachedAnchors;
        private static float _nextAnchorScanAt;
        private static readonly Dictionary<RopeAnchor, string> AnchorPrefabNames = new Dictionary<RopeAnchor, string>();

        private static void ScanPlacedAnchors(Vector3 origin, float now, bool fullSweep)
        {
            if (CachedAnchors == null)
            {
                _nextAnchorScanAt = now + 2f;
                CachedAnchors = UnityEngine.Object.FindObjectsByType<RopeAnchor>(FindObjectsSortMode.None);
                AnchorPrefabNames.Clear();
            }
            for (int i = 0; i < CachedAnchors.Length; i++)
            {
                RopeAnchor a = CachedAnchors[i];
                if (a == null || a.photonView == null) continue;
                // 仅本机创建 (含绳索炮锚与手动打结锚), 跳过地图原生无 PhotonView 或远端玩家锚
                PhotonView pv = a.photonView;
                if (!pv.IsMine && pv.CreatorActorNr != PhotonNetwork.LocalPlayer.ActorNumber) continue;
                int vid = pv.ViewID;
                if (vid <= 0 || vid > 65535) continue;
                Transform anchorT = a.anchorPoint != null ? a.anchorPoint : a.transform;
                Vector3 pos = anchorT.position;
                if ((pos - origin).sqrMagnitude > TrackRadius * TrackRadius) continue;
                if (a.Ghost) continue;

                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindProp, (ushort)vid);
                SeenKeys.Add(key);
                Quaternion rot = anchorT.rotation;
                Entry prev;
                bool isNew = !SentEntries.TryGetValue(key, out prev) || prev == null;
                if (!isNew && (prev.LastPos - pos).sqrMagnitude < 0.0004f && Quaternion.Angle(prev.LastRot, rot) < 2f
                    && now - prev.LastSentAt < StaticRefreshSeconds) continue;

                string prefabName;
                if (!AnchorPrefabNames.TryGetValue(a, out prefabName))
                {
                    prefabName = PrefabBaseCached(a.gameObject.name);
                    AnchorPrefabNames[a] = prefabName;
                }
                Vector3 worldPos = a.transform.position;
                Quaternion worldRot = a.transform.rotation;
                byte[] rec = WriteRecord(new SimplePropArgs((byte)SpectatorWorldProtocol.KindProp, (ushort)vid, 0, prefabName, worldPos, worldRot), WritePropWithSubKind);
                QueueUpsert(key, (byte)SpectatorWorldProtocol.KindProp, rec, worldPos, worldRot, now);
            }
        }

        private static string PrefabBase(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            int idx = name.IndexOf("(Clone)", StringComparison.Ordinal);
            return (idx >= 0 ? name.Substring(0, idx) : name).Trim();
        }

        private static void ScanVines(Vector3 origin, float now, bool fullSweep)
        {
            HashSet<uint> ownVineViewIds = GetOwnPlacedVineIds();
            if (CachedVines == null) return;
            for (int i = 0; i < VineTracks.Count; i++)
            {
                VineTrack vt = VineTracks[i];
                JungleVine v = vt.Vine;
                if (v == null || v.photonView == null || !v.photonView.IsMine) continue;
                // 锁链枪射出的锁链 prefab 带 SpawnedVine 组件, 直接识别; 无该组件时再查 RANKED _own 字典兜底
                bool isChain = v.GetComponent<SpawnedVine>() != null
                    || v.gameObject.name.IndexOf("Chain", StringComparison.OrdinalIgnoreCase) >= 0
                    || (ownVineViewIds != null && ownVineViewIds.Contains((uint)v.photonView.ViewID));
                if (!isChain) continue;
                int id = v.photonView.ViewID;
                if (id <= 0 || id > 65535) continue;
                if ((v.transform.position - origin).sqrMagnitude > TrackRadius * TrackRadius) continue;

                Transform meshT = vt.MeshT;
                Vector3 from = v.transform.position;
                Vector3 to = from + (meshT != null ? meshT.forward : v.transform.forward) * (meshT != null ? meshT.localScale.z * v.meshLength : 30f);
                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindVine, (ushort)id);
                SeenKeys.Add(key);
                Entry prevVine;
                if (!fullSweep && SentEntries.TryGetValue(key, out prevVine) && prevVine != null
                    && (prevVine.LastPos - to).sqrMagnitude < 0.04f && now - prevVine.LastSentAt < StaticRefreshSeconds) continue;

                float hang = vt.LastHang;
                try
                {
                    if (vt.InstanceMat == null)
                    {
                        Renderer mr = v.GetComponentInChildren<Renderer>();
                        if (mr != null) vt.InstanceMat = mr.material;
                    }
                    if (vt.InstanceMat != null && vt.InstanceMat.HasProperty("_Hang"))
                        hang = vt.InstanceMat.GetFloat("_Hang");
                }
                catch { }
                vt.LastHang = hang;

                Vector3 mid = Vector3.Lerp(from, to, 0.5f);
                mid.y += hang;
                float meshLen = v.meshLength > 0.1f ? v.meshLength : 40f;
                string prefabName = vt.PrefabName;

                byte[] rec = WriteRecord(new VineRecArgs((ushort)id, prefabName, from, to, mid, meshLen), WriteVineRec);
                QueueUpsert(key, (byte)SpectatorWorldProtocol.KindVine, rec, to, Quaternion.identity, now);
            }
        }

        private static HashSet<uint> _ownVineCache;
        private static float _ownVineCacheAt;
        private static FieldInfo _ownPlacementsField;

        private static HashSet<uint> GetOwnPlacedVineIds()
        {
            float now = Time.unscaledTime;
            if (_ownVineCache != null && now - _ownVineCacheAt < 2f) return _ownVineCache;
            _ownVineCacheAt = now;
            if (_ownVineCache == null) _ownVineCache = new HashSet<uint>();
            else _ownVineCache.Clear();
            try
            {
                GhostPlacements inst = GhostPlacements.Instance;
                if (inst == null) return _ownVineCache;
                if (_ownPlacementsField == null)
                    _ownPlacementsField = typeof(GhostPlacements).GetField("_own", BindingFlags.Instance | BindingFlags.NonPublic);
                if (_ownPlacementsField == null) return _ownVineCache;
                IDictionary dict = _ownPlacementsField.GetValue(inst) as IDictionary;
                if (dict == null) return _ownVineCache;
                foreach (DictionaryEntry de in dict)
                {
                    string k = de.Key as string;
                    if (string.IsNullOrEmpty(k) || k.Length < 2 || k[0] != 'v') continue;
                    int vid;
                    if (int.TryParse(k.Substring(1), out vid) && vid > 0 && vid <= 65535)
                        _ownVineCache.Add((uint)vid);
                }
            }
            catch { }
            return _ownVineCache;
        }

        private static void ScanBeanVines(Vector3 origin, float now, bool fullSweep)
        {
            for (int i = 0; i < BeanTracks.Count; i++)
            {
                BeanTrack bt = BeanTracks[i];
                MagicBeanVine b = bt.Bean;
                if (b == null || b.vineOriginTransform == null) continue;
                PhotonView pv = bt.Pv;
                if (pv == null || !pv.IsMine) continue;
                int id = pv.ViewID;
                if (id <= 0 || id > 65535) continue;
                Vector3 pos = b.transform.position;
                if ((pos - origin).sqrMagnitude > TrackRadius * TrackRadius) continue;

                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindBeanVine, (ushort)id);
                SeenKeys.Add(key);
                Vector3 scale = b.vineOriginTransform.localScale;
                Quaternion vRot = b.vineOriginTransform.localRotation;
                Entry prev;
                bool isNew = !SentEntries.TryGetValue(key, out prev) || prev == null;
                if (!isNew && (prev.LastPos - scale).sqrMagnitude < 0.0001f && Quaternion.Angle(prev.LastRot, vRot) < 2f
                    && now - prev.LastSentAt < StaticRefreshSeconds) continue;

                string prefabName = bt.PrefabName;
                string originRelPath = bt.OriginRelPath;
                Quaternion worldRot = b.transform.rotation;
                byte[] rec = WriteRecord(new BeanVineRecArgs((ushort)id, prefabName, pos, worldRot, scale, vRot, originRelPath), WriteBeanVineRec);
                QueueUpsert(key, (byte)SpectatorWorldProtocol.KindBeanVine, rec, pos, vRot, now);
            }
        }

        private static string GetRelativePath(Transform root, Transform target)
        {
            if (root == null || target == null) return "";
            var parts = new List<string>();
            Transform cur = target;
            while (cur != null && cur != root)
            {
                parts.Add(cur.name);
                cur = cur.parent;
            }
            if (cur == null) return "";
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        private static void ScanCannons(Vector3 origin, float now, bool fullSweep)
        {
            for (int i = 0; i < CannonTracks.Count; i++)
            {
                CannonTrack ct = CannonTracks[i];
                ScoutCannon c = ct.Cannon;
                if (c == null) continue;
                PhotonView pv = ct.Pv;
                if (pv == null || !pv.IsMine) continue;
                int id = pv.ViewID;
                if (id <= 0 || id > 65535) continue;
                Vector3 pos = c.transform.position;
                if ((pos - origin).sqrMagnitude > TrackRadius * TrackRadius) continue;

                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindCannon, (ushort)id);
                SeenKeys.Add(key);
                Quaternion worldRot = c.transform.rotation;
                Entry prev;
                bool isNew = !SentEntries.TryGetValue(key, out prev) || prev == null;
                if (!isNew && !c.lit && (prev.LastPos - pos).sqrMagnitude < 0.01f && Quaternion.Angle(prev.LastRot, worldRot) < 2f
                    && now - prev.LastSentAt < StaticRefreshSeconds) continue;

                float angleOff = 0f;
                if (ct.CannonChild != null)
                    angleOff = NormalizeAngle(ct.CannonChild.localEulerAngles.x) + 45f;

                byte[] rec = WriteRecord(new CannonRecArgs((ushort)id, pos, worldRot, angleOffsetClamp(angleOff), c.lit ? (byte)1 : (byte)0, c.fireTime), WriteCannonRec);
                QueueUpsert(key, (byte)SpectatorWorldProtocol.KindCannon, rec, pos, worldRot, now);
            }
        }

        private static float angleOffsetClamp(float v) => Mathf.Clamp(v, -90f, 90f);

        private static float NormalizeAngle(float a)
        {
            a = Mathf.Repeat(a, 360f);
            return a > 180f ? a - 360f : a;
        }

        private static Type _antiSphereType;
        private static FieldInfo _antiLifeFi;

        private static void ScanAntiSpheres(Vector3 origin, float now, bool fullSweep)
        {
            if (_antiLifeFi == null && _antiSphereType != null)
                _antiLifeFi = _antiSphereType.GetField("lifetime");
            for (int i = 0; i < SphereTracks.Count; i++)
            {
                SphereTrack st = SphereTracks[i];
                MonoBehaviour mb = st.Comp;
                if (mb == null) continue;
                PhotonView pv = st.Pv;
                int id = pv != null && pv.ViewID > 0 ? pv.ViewID : (Mathf.Abs(mb.gameObject.GetInstanceID()) & 0x7FFF);
                if (id == 0 || id > 65535) continue;
                Vector3 pos = mb.transform.position;
                if ((pos - origin).sqrMagnitude > TrackRadius * TrackRadius) continue;

                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindAntiSphere, (ushort)id);
                SeenKeys.Add(key);
                Quaternion worldRot = mb.transform.rotation;
                Entry prev;
                bool isNew = !SentEntries.TryGetValue(key, out prev) || prev == null;
                SphereCollider col = st.Col != null ? st.Col : mb.GetComponentInChildren<SphereCollider>();
                float radius = col != null ? col.radius * mb.transform.lossyScale.x : 5f;
                float life = _antiLifeFi != null ? Convert.ToSingle(_antiLifeFi.GetValue(mb)) : 10f;
                // 半径在长大 (GrowOverTime) 时也必须重发, 否则力场会一直是初采样的小球
                bool radiusGrowing = isNew || Mathf.Abs(radius - prev.LastRadius) > 0.12f;
                if (!radiusGrowing && (prev.LastPos - pos).sqrMagnitude < 0.04f && now - prev.LastSentAt < StaticRefreshSeconds) continue;

                byte[] rec = WriteRecord(new SphereRecArgs((ushort)id, pos, worldRot, radius, life), WriteSphereRec);
                QueueUpsert(key, (byte)SpectatorWorldProtocol.KindAntiSphere, rec, pos, worldRot, now, null, radius);
            }
        }

        // 锤入岩钉: hammered prefab 只有 ClimbHandle 没有 Item, 不属于 KindItem 也不属于 RopeAnchor, 独立用 KindProp 补录
        private sealed class PitonTrack
        {
            public ClimbHandle Handle;
            public PhotonView Pv;
            public string PrefabName;
        }

        private static readonly List<PitonTrack> CachedPitonTracks = new List<PitonTrack>();
        private static bool _pitonTracksInitialized;
        private static float _nextPitonScanAt;
        private static readonly List<ClimbHandle> PitonScanScratch = new List<ClimbHandle>(4096);

        private static void RefreshPitonTracks()
        {
            CachedPitonTracks.Clear();
            ClimbHandle[] all = UnityEngine.Object.FindObjectsByType<ClimbHandle>(FindObjectsSortMode.None);
            if (all != null)
            {
                for (int i = 0; i < all.Length; i++)
                {
                    ClimbHandle ch = all[i];
                    if (ch == null) continue;
                    string goName = ch.gameObject.name;
                    if (goName.IndexOf("Spike", StringComparison.OrdinalIgnoreCase) < 0
                        && goName.IndexOf("Piton", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    PhotonView pv = ch.GetComponent<PhotonView>();
                    if (pv == null) continue;
                    CachedPitonTracks.Add(new PitonTrack
                    {
                        Handle = ch,
                        Pv = pv,
                        PrefabName = PrefabBaseCached(goName)
                    });
                }
            }
            _pitonTracksInitialized = true;
        }

        private static void ScanPitons(Vector3 origin, float now, bool fullSweep)
        {
            if (!_pitonTracksInitialized || now >= _nextPitonScanAt)
            {
                _nextPitonScanAt = now + 3f;
                RefreshPitonTracks();
            }
            int localActorNr = PhotonNetwork.LocalPlayer != null ? PhotonNetwork.LocalPlayer.ActorNumber : -1;
            for (int i = 0; i < CachedPitonTracks.Count; i++)
            {
                PitonTrack pt = CachedPitonTracks[i];
                ClimbHandle ch = pt.Handle;
                PhotonView pv = pt.Pv;
                if (ch == null || pv == null) continue;
                if (!pv.IsMine && pv.CreatorActorNr != localActorNr) continue;
                int vid = pv.ViewID;
                if (vid <= 0 || vid > 65535) continue;
                string prefabName = pt.PrefabName;
                Vector3 worldPos = ch.transform.position;
                if ((worldPos - origin).sqrMagnitude > TrackRadius * TrackRadius) continue;
                Quaternion worldRot = ch.transform.rotation;
                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindProp, (ushort)vid);
                SeenKeys.Add(key);
                Entry prev;
                if (!fullSweep && SentEntries.TryGetValue(key, out prev) && prev != null && now - prev.LastSentAt < StaticRefreshSeconds) continue;
                byte[] rec = WriteRecord(new SimplePropArgs((byte)SpectatorWorldProtocol.KindProp, (ushort)vid, 2, prefabName, worldPos, worldRot), WritePropWithSubKind);
                QueueUpsert(key, (byte)SpectatorWorldProtocol.KindProp, rec, worldPos, worldRot, now);
            }
        }

        // 已点燃篝火: 跨机器通过位置网格键 (lkey) 匹配同一篝火, 接收端在本地场景篝火上做纯视觉点燃
        private static readonly Dictionary<long, byte> CampfireKeyToId = new Dictionary<long, byte>();

        private static FieldInfo _allCampfiresFi;

        private static void ScanCampfires(float now, bool fullSweep)
        {
            // 篝火是地图静态物件, 本体自维护 ALL_CAMPFIRES 列表; 直接遍历该表避免 10Hz 全场景 FindObjectsByType
            List<Campfire> liveList = null;
            Campfire[] fallbackArr = null;
            try
            {
                if (_allCampfiresFi == null)
                    _allCampfiresFi = typeof(Campfire).GetField("ALL_CAMPFIRES", BindingFlags.Static | BindingFlags.NonPublic);
                if (_allCampfiresFi != null) liveList = _allCampfiresFi.GetValue(null) as List<Campfire>;
            }
            catch { }

            if (liveList != null)
            {
                for (int i = 0; i < liveList.Count; i++)
                    ScanSingleCampfire(liveList[i], now, fullSweep);
                return;
            }

            if (_cachedCampfireArray == null || now >= _nextCampfireArrayScanAt)
            {
                _cachedCampfireArray = UnityEngine.Object.FindObjectsByType<Campfire>(FindObjectsSortMode.None);
                _nextCampfireArrayScanAt = now + 5f;
            }
            fallbackArr = _cachedCampfireArray;
            if (fallbackArr == null) return;
            for (int i = 0; i < fallbackArr.Length; i++)
                ScanSingleCampfire(fallbackArr[i], now, fullSweep);
        }

        private static Campfire[] _cachedCampfireArray;
        private static float _nextCampfireArrayScanAt;

        private static void ScanSingleCampfire(Campfire cf, float now, bool fullSweep)
        {
            if (cf == null || !cf.Lit) return;
            Vector3 p = cf.transform.position;
            long lkey = SpectatorWorldProtocol.LuggageKeyOf(p.x, p.y, p.z);
            int idInt = (int)((lkey ^ (lkey >> 16)) & 0x7FFF);
            if (idInt == 0) idInt = 1;
            while (CampfireKeyToId.TryGetValue(lkey, out byte usedId) && usedId != idInt) idInt = (idInt % 32767) + 1;
            CampfireKeyToId[lkey] = (byte)idInt;
            uint id16 = (uint)((lkey ^ (lkey >> 16)) & 0xFFFF);
            if (id16 == 0) id16 = 1;
            uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindCampfire, (ushort)id16);
            SeenKeys.Add(key);
            Entry prev;
            if (!fullSweep && SentEntries.TryGetValue(key, out prev) && prev != null && now - prev.LastSentAt < 25f) return;
            byte[] rec = WriteRecord(new SimplePropArgs((byte)SpectatorWorldProtocol.KindCampfire, (ushort)id16, 0, null, p, Quaternion.identity), WriteKindOnlyPos);
            QueueUpsert(key, (byte)SpectatorWorldProtocol.KindCampfire, rec, p, Quaternion.identity, now);
        }

        // 选手身上的气球 (TiedBalloon): 用 ViewID 作为 key, 记录位置与颜色索引, 跟随选手 3s 心跳
        private static readonly List<TiedBalloon> BalloonScratch = new List<TiedBalloon>();

        private static FieldInfo _tiedBalloonsFi;
        private static System.Collections.IList _tiedBalloonsCache;

        private static void ScanBalloons(Character local, float now, bool fullSweep)
        {
            CharacterBalloons cb = local.refs != null ? local.refs.balloons : null;
            if (cb == null) return;
            if (_tiedBalloonsFi == null) _tiedBalloonsFi = typeof(CharacterBalloons).GetField("tiedBalloons", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            System.Collections.IList list = _tiedBalloonsFi?.GetValue(cb) as System.Collections.IList;
            _tiedBalloonsCache = list;
            if (list == null || list.Count == 0) return;
            BalloonScratch.Clear();
            for (int i = 0; i < list.Count; i++)
                if (list[i] is TiedBalloon tbItem && tbItem != null) BalloonScratch.Add(tbItem);
            for (int i = 0; i < BalloonScratch.Count; i++)
            {
                TiedBalloon tb = BalloonScratch[i];
                PhotonView pv = tb.photonView;
                if (pv == null || pv.ViewID <= 0 || pv.ViewID > 65535) continue;
                int id = pv.ViewID;
                Vector3 pos = (tb.balloonRenderer != null ? tb.balloonRenderer.transform.position : tb.transform.position);
                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindBalloon, (ushort)id);
                SeenKeys.Add(key);
                Entry prev;
                if (!fullSweep && SentEntries.TryGetValue(key, out prev) && prev != null
                    && prev.LastAux == tb.colorIndex && (prev.LastPos - pos).sqrMagnitude < 0.01f
                    && now - prev.LastSentAt < StaticRefreshSeconds) continue;
                byte[] rec = WriteRecord(new BalloonRecArgs((ushort)id, pos, tb.transform.rotation, (byte)Mathf.Clamp(tb.colorIndex, 0, 255)), WriteBalloonRec);
                QueueUpsertWithAux(key, (byte)SpectatorWorldProtocol.KindBalloon, rec, pos, tb.transform.rotation, now, tb.colorIndex);
            }
        }

        // 救援钩爪链: 在钩爪处于拉拽状态时, 周期采样枪口与爪端位置作为临时实体同步 (松手即发 Remove)
        private static void ScanRescueHookChain(Character local, float now)
        {
            RescueHook rh = FindActiveRescueHook();
            if (rh == null) return;
            FieldInfo pullFi = GetPrivateField(typeof(RescueHook), "isPulling");
            bool pulling = pullFi != null && (bool)pullFi.GetValue(rh);
            PhotonView hpv = rh.GetComponent<PhotonView>();
            uint id = hpv != null && hpv.ViewID > 0 ? (uint)(hpv.ViewID % 55000) + 1000u : 999u;
            uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindHook, (ushort)id);
            if (!pulling) return; // 松手后本轮 SeenKeys 不再加入, 由主循环统一发 Remove
            if (now < _nextHookSampleAt)
            {
                // 未到下次采样时间也需保留 key 防止主清理误删
                Entry held;
                if (SentEntries.TryGetValue(key, out held) && held != null) SeenKeys.Add(key);
                return;
            }
            _nextHookSampleAt = now + 0.08f;
            SeenKeys.Add(key);
            Vector3 from = rh.dragPoint != null ? rh.dragPoint.position : rh.transform.position;
            Vector3 to = rh.clawButt != null ? rh.clawButt.position : rh.transform.position;
            byte[] rec = WriteRecord(new HookRecArgs((ushort)id, from, to), WriteHookRec);
            QueueUpsert(key, (byte)SpectatorWorldProtocol.KindHook, rec, from, Quaternion.identity, now);
        }

        private static RescueHook _cachedHookComp;
        private static float _nextHookCompAt;
        private static float _nextHookSampleAt;

        private static RescueHook FindActiveRescueHook()
        {
            float now = Time.unscaledTime;
            if (_cachedHookComp != null && now < _nextHookCompAt) return _cachedHookComp;
            if (now < _nextHookCompAt) return null;
            _nextHookCompAt = now + 1.5f;
            Item cur = Character.localCharacter != null && Character.localCharacter.data != null ? Character.localCharacter.data.currentItem : null;
            _cachedHookComp = cur != null ? cur.GetComponent<RescueHook>() : null;
            return _cachedHookComp;
        }

        private static readonly Dictionary<System.Type, Dictionary<string, FieldInfo>> PrivateFieldCache = new Dictionary<System.Type, Dictionary<string, FieldInfo>>();

        private static FieldInfo GetPrivateField(System.Type t, string name)
        {
            if (!PrivateFieldCache.TryGetValue(t, out var map))
            {
                map = new Dictionary<string, FieldInfo>();
                PrivateFieldCache[t] = map;
            }
            if (map.TryGetValue(name, out var fi)) return fi;
            fi = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            map[name] = fi;
            return fi;
        }

        private static void QueueUpsertWithAux(uint key, byte kind, byte[] rec, Vector3 pos, Quaternion rot, float now, int aux)
        {
            QueueUpsert(key, kind, rec, pos, rot, now);
            for (int i = BatchCount - 1; i >= 0; i--)
            {
                if (BatchPool[i].Key == key && BatchPool[i].Bytes == rec)
                {
                    BatchPool[i].Aux = aux;
                    break;
                }
            }
        }

        private static readonly Dictionary<uint, long> LuggageKeyToId = new Dictionary<uint, long>();

        private static void ScanLuggage(float now, bool fullSweep)
        {
            if (CachedLuggage == null)
            {
                _nextLuggageScan = now + LuggageScanSeconds;
                CachedLuggage = UnityEngine.Object.FindObjectsByType<Luggage>(FindObjectsSortMode.None);
            }
            for (int i = 0; i < CachedLuggage.Length; i++)
            {
                Luggage lug = CachedLuggage[i];
                if (lug == null || !lug.IsOpen) continue;
                Vector3 lp = lug.transform.position;
                long lkey = SpectatorWorldProtocol.LuggageKeyOf(lp.x, lp.y, lp.z);
                int idInt = (int)((lkey ^ (lkey >> 16)) & 0xFFFF);
                if (idInt == 0) idInt = 1;
                while (LuggageKeyToId.TryGetValue((uint)idInt, out long usedKey) && usedKey != lkey)
                {
                    idInt = (idInt + 1) & 0xFFFF;
                    if (idInt == 0) idInt = 1;
                }
                LuggageKeyToId[(uint)idInt] = lkey;
                ushort id = (ushort)idInt;
                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindLuggage, id);
                SeenKeys.Add(key);
                Entry prev;
                if (SentEntries.TryGetValue(key, out prev) && !fullSweep && now - prev.LastSentAt < 25f)
                {
                    continue;
                }
                byte[] rec = WriteRecord(new SimplePropArgs((byte)SpectatorWorldProtocol.KindLuggage, id, 0, null, lp, Quaternion.identity), WriteKindOnlyPos);
                QueueUpsert(key, (byte)SpectatorWorldProtocol.KindLuggage, rec, lp, Quaternion.identity, now);
            }
        }

        private static void QueueUpsert(uint key, byte kind, byte[] record, Vector3 pos, Quaternion rot, float now,
            Vector3? lastTip = null, float cutoff = 1f)
        {
            PendingUpsert p;
            if (BatchCount < BatchPool.Count) p = BatchPool[BatchCount];
            else
            {
                p = new PendingUpsert();
                BatchPool.Add(p);
            }
            BatchCount++;
            p.Key = key; p.Kind = kind; p.Pos = pos; p.Rot = rot; p.Bytes = record;
            p.TipPos = lastTip ?? pos;
            p.Cutoff = cutoff;
            p.Aux = 0;
            if (BatchCount >= SpectatorWorldProtocol.MaxBatchRecords) FlushUpserts();
        }

        private static readonly MemoryStream _localMs = new MemoryStream(16384);
        private static readonly BinaryWriter _localWriter = new BinaryWriter(_localMs);

        // 本地录制直写录制器的池化字节块, 不经网络字节数组复制, 不创建 ReplayWorldEvent.Frame 数组
        private static void EmitLocalToRecorder(byte msgType, byte[] singleRecordOrNull, List<byte[]> batchRecords, int take, List<uint> removeKeys, int removeCount)
        {
            _localMs.SetLength(0);
            _localMs.Position = 0;
            _localWriter.Write(SpectatorWorldProtocol.Magic);
            _localWriter.Write(msgType);
            if (msgType == SpectatorWorldProtocol.MsgUpsert)
            {
                _localWriter.Write((ushort)take);
                for (int i = 0; i < take; i++)
                {
                    byte[] r = batchRecords != null ? batchRecords[i] : singleRecordOrNull;
                    _localWriter.Write((ushort)r.Length);
                    _localWriter.Write(r, 0, r.Length);
                }
            }
            else if (msgType == SpectatorWorldProtocol.MsgRemove)
            {
                _localWriter.Write((ushort)removeCount);
                for (int i = 0; i < removeCount; i++)
                {
                    uint k = removeKeys[i];
                    _localWriter.Write((byte)(k & 0xFF));
                    _localWriter.Write((byte)((k >> 8) & 0xFF));
                    _localWriter.Write((byte)((k >> 16) & 0xFF));
                }
            }
            else if (msgType == SpectatorWorldProtocol.MsgEvent && singleRecordOrNull != null)
            {
                _localWriter.Write(singleRecordOrNull);
            }
            _localWriter.Flush();
            ReplayRecorderDriver.ReceiveLocalWorldCaptureSpan(_localMs.GetBuffer(), 0, (int)_localMs.Length);
        }

        private static void FlushUpserts()
        {
            while (BatchCount > 0)
            {
                int bytes = 4;
                int take = 0;
                for (int i = 0; i < BatchCount && take < SpectatorWorldProtocol.MaxBatchRecords; i++)
                {
                    int sz = BatchPool[i].Bytes.Length + 2;
                    if (take > 0 && bytes + sz > 11264) break;
                    bytes += sz;
                    take++;
                }
                if (take <= 0) take = 1;

                byte[] frame = null;
                bool ok = true;
                // 本地回放录制与实时观战上报并行: 录制开着时绝不能吞掉发往观战者的世界帧;
                // 但网络侧仍受 VPS 流量降级节流约束 (本地录制照常写, 网络批包按降级间隔累积发送)
                bool networkSend = ShouldBroadcastToLiveSpectators();
                if (networkSend && LocalReplayCaptureEnabled)
                {
                    float netNow = Time.unscaledTime;
                    float netGap = trafficLevelCached >= 2 ? 0.6f : (trafficLevelCached == 1 ? 0.35f : 0f);
                    if (netNow - _lastLiveNetworkUpsertAt < netGap) networkSend = false;
                    else _lastLiveNetworkUpsertAt = netNow;
                }
                if (LocalReplayCaptureEnabled)
                {
                    RecListScratch.Clear();
                    for (int i = 0; i < take; i++) RecListScratch.Add(BatchPool[i].Bytes);
                    EmitLocalToRecorder(SpectatorWorldProtocol.MsgUpsert, null, RecListScratch, take, null, 0);
                    RecListScratch.Clear();
                }
                if (networkSend)
                {
                    SentBatchKeys.Clear();
                    RecListScratch.Clear();
                    for (int i = 0; i < take; i++)
                    {
                        RecListScratch.Add(BatchPool[i].Bytes);
                        SentBatchKeys.Add(BatchPool[i].Key);
                    }
                    frame = SpectatorWorldProtocol.BuildUpsertFrame(RecListScratch, 0, take);
                    ok = SpectatorWorldTransport.SendToServer(frame);
                }
                if (!LocalReplayCaptureEnabled && !networkSend) ok = false;
                float now = Time.unscaledTime;
                if (ok)
                {
                    for (int i = 0; i < take; i++)
                    {
                        PendingUpsert p = BatchPool[i];
                        Entry entry;
                        if (!SentEntries.TryGetValue(p.Key, out entry) || entry == null)
                        {
                            entry = new Entry();
                            SentEntries[p.Key] = entry;
                        }
                        entry.Kind = p.Kind;
                        entry.LastPos = p.Pos;
                        entry.LastRot = p.Rot;
                        entry.LastSentAt = now;
                        entry.LastTipPos = p.TipPos;
                        entry.LastCutoff = p.Cutoff;
                        entry.LastRadius = p.Kind == SpectatorWorldProtocol.KindAntiSphere ? p.Cutoff : entry.LastRadius;
                        entry.LastAux = p.Aux;
                    }
                }
                // 未发送的批次左移, 保留供下次重试
                int rem = BatchCount - take;
                for (int i = 0; i < rem; i++) BatchPool[i] = BatchPool[i + take];
                BatchCount = rem;
            }
            RecListScratch.Clear();
        }

        private static void FlushRemoves()
        {
            if (RemoveBuffer.Count == 0) return;
            bool networkSend = ShouldBroadcastToLiveSpectators();
            if (LocalReplayCaptureEnabled)
            {
                for (int pos = 0; pos < RemoveBuffer.Count; pos += 128)
                {
                    int n = Mathf.Min(128, RemoveBuffer.Count - pos);
                    EmitLocalRemoveSlice(pos, n);
                }
            }
            if (networkSend)
            {
                for (int pos = 0; pos < RemoveBuffer.Count; pos += 128)
                {
                    int n = Mathf.Min(128, RemoveBuffer.Count - pos);
                    SpectatorWorldTransport.SendToServer(SpectatorWorldProtocol.BuildRemoveFrame(RemoveBuffer, pos, n));
                }
            }
            RemoveBuffer.Clear();
        }

        // 同时开启本地录制与房间内有观战者时, 世界变更需双写 (本地回放文件 + WS 上行)
        private static bool ShouldBroadcastToLiveSpectators()
        {
            try
            {
                if (!SpectatorWorldTransport.IsWorldSyncEnabled()) return false;
                if (!PcsrLiveRaceGate.IsPcsrRoom() || PcsrLiveRaceGate.IsWatchingOthers()) return false;
                trafficLevelCached = VpsTrafficGuard.Level;
                return PcsrLiveRaceGate.HasActiveSpectators;
            }
            catch { return false; }
        }

        private static float _lastLiveNetworkUpsertAt = -99f;
        private static int trafficLevelCached;

        private static void EmitLocalRemoveSlice(int start, int count)
        {
            _localMs.SetLength(0);
            _localMs.Position = 0;
            _localWriter.Write(SpectatorWorldProtocol.Magic);
            _localWriter.Write(SpectatorWorldProtocol.MsgRemove);
            _localWriter.Write((ushort)count);
            for (int i = 0; i < count; i++)
            {
                uint k = RemoveBuffer[start + i];
                _localWriter.Write((byte)(k & 0xFF));
                _localWriter.Write((byte)((k >> 8) & 0xFF));
                _localWriter.Write((byte)((k >> 16) & 0xFF));
            }
            _localWriter.Flush();
            ReplayRecorderDriver.ReceiveLocalWorldCaptureSpan(_localMs.GetBuffer(), 0, (int)_localMs.Length);
        }

        private readonly struct PlayerFxArgs
        {
            public readonly byte Flags, AmuletBits;
            public readonly float BlindRemain;
            public PlayerFxArgs(byte flags, float blindRemain, byte amuletBits)
            { Flags = flags; BlindRemain = blindRemain; AmuletBits = amuletBits; }
        }

        private static readonly Action<BinaryWriter, PlayerFxArgs> WritePlayerFxRec = static (w, a) =>
        {
            w.Write((byte)SpectatorWorldProtocol.KindPlayerFx);
            w.Write((ushort)0);
            w.Write(a.Flags);
            w.Write(a.BlindRemain);
            w.Write(a.AmuletBits);
        };

        private static readonly AfflictionTypeEnum NumbAffliction = AfflictionTypeEnum.FromName("Numb");
        private static float _lastFxSentAt = -999f;

        private static void SendPlayerFx(Character local, bool force)
        {
            float now = Time.unscaledTime;
            float blindRemain = ReadBlindRemaining();
            bool numb = HasAfflictionType(local, NumbAffliction);
            bool skeleton = local != null && local.data != null && local.data.isSkeleton;
            int amuletBits = ReadAmuletGlowBits(local);
            byte flags = (byte)((numb ? SpectatorWorldProtocol.FxFlagNumb : 0)
                | (blindRemain > 0.05f ? SpectatorWorldProtocol.FxFlagBlind : 0)
                | (skeleton ? SpectatorWorldProtocol.FxFlagSkeleton : 0));
            string sig = flags + "|" + (int)(blindRemain * 4f) + "|" + amuletBits;
            // 2s 保活重发: 接收端 TTL 为 4s, 避免状态不变时断档导致麻木/护符效果每 4 秒闪灭
            if (!force && now - _lastFxSentAt < 2f && string.Equals(sig, _lastFxPayload, StringComparison.Ordinal)) return;
            _lastFxPayload = sig;
            _lastFxSentAt = now;

            byte[] rec = WriteRecord(new PlayerFxArgs(flags, blindRemain, (byte)amuletBits), WritePlayerFxRec);
            if (LocalReplayCaptureEnabled)
                EmitLocalToRecorder(SpectatorWorldProtocol.MsgUpsert, rec, null, 1, null, 0);
            if (!LocalReplayCaptureEnabled || ShouldBroadcastToLiveSpectators())
            {
                RecListScratch.Clear();
                RecListScratch.Add(rec);
                byte[] fxFrame = SpectatorWorldProtocol.BuildUpsertFrame(RecListScratch, 0, 1);
                RecListScratch.Clear();
                SpectatorWorldTransport.SendToServer(fxFrame);
            }
        }

        private static void EmitLocalReplayFrame(byte[] upFrame)
        {
            if (upFrame == null || upFrame.Length < 2) return;
            byte[] down = new byte[upFrame.Length + 1];
            down[0] = upFrame[0];
            down[1] = upFrame[1];
            down[2] = 0;
            Buffer.BlockCopy(upFrame, 2, down, 3, upFrame.Length - 2);
            ReplayRecorderDriver.ReceiveLocalWorldCapture(down);
        }

        private static bool HasAfflictionType(Character c, AfflictionTypeEnum affliction)
        {
            try
            {
                if (c == null || c.refs == null || c.refs.afflictions == null) return false;
                if (!affliction.Valid) return false;
                return c.refs.afflictions.HasAfflictionType(affliction.Type, out _);
            }
            catch { return false; }
        }

        private struct AfflictionTypeEnum
        {
            public Peak.Afflictions.Affliction.AfflictionType Type;
            public bool Valid;
            public static AfflictionTypeEnum FromName(string name)
            {
                try
                {
                    Peak.Afflictions.Affliction.AfflictionType t = (Peak.Afflictions.Affliction.AfflictionType)Enum.Parse(typeof(Peak.Afflictions.Affliction.AfflictionType), name, false);
                    return new AfflictionTypeEnum { Type = t, Valid = true };
                }
                catch { return new AfflictionTypeEnum { Valid = false }; }
            }
        }

        private static FieldInfo _blindActiveFi;
        private static Type _illegalEffectType;
        private static MonoBehaviour[] _cachedBlindEffects;
        private static float _nextBlindScanAt;

        private static float ReadBlindRemaining()
        {
            try
            {
                if (_illegalEffectType == null)
                {
                    _illegalEffectType = typeof(Character).Assembly.GetType("IllegalScreenEffect");
                    if (_illegalEffectType != null)
                        _blindActiveFi = _illegalEffectType.GetField("activeForSeconds", BindingFlags.Instance | BindingFlags.NonPublic);
                }
                if (_illegalEffectType == null || _blindActiveFi == null) return 0f;
                float now = Time.unscaledTime;
                if (_cachedBlindEffects == null || now >= _nextBlindScanAt)
                {
                    _nextBlindScanAt = now + 5f;
                    UnityEngine.Object[] raw = UnityEngine.Object.FindObjectsByType(_illegalEffectType, FindObjectsSortMode.None);
                    var list = new List<MonoBehaviour>(raw.Length);
                    for (int i = 0; i < raw.Length; i++) if (raw[i] is MonoBehaviour mb) list.Add(mb);
                    _cachedBlindEffects = list.ToArray();
                }
                float best = 0f;
                for (int i = 0; i < _cachedBlindEffects.Length; i++)
                {
                    MonoBehaviour comp = _cachedBlindEffects[i];
                    if (comp == null || !comp.isActiveAndEnabled) continue;
                    float v = Convert.ToSingle(_blindActiveFi.GetValue(comp));
                    if (v > best) best = v;
                }
                return best;
            }
            catch { return 0f; }
        }

        private static Item _lastAmuletItem;
        private static Peak.AmuletBase _lastAmuletComp;

        private static int ReadAmuletGlowBits(Character local)
        {
            int mask = 0;
            try
            {
                Item cur = local.data.currentItem;
                if (cur != null)
                {
                    if (!ReferenceEquals(_lastAmuletItem, cur))
                    {
                        _lastAmuletItem = cur;
                        _lastAmuletComp = cur.GetComponent<Peak.AmuletBase>();
                    }
                    if (_lastAmuletComp != null && _lastAmuletComp.amuletLoop != null && _lastAmuletComp.amuletLoop.activeSelf)
                        mask |= 1 << 7;
                }
                else
                {
                    _lastAmuletItem = null;
                    _lastAmuletComp = null;
                }
            }
            catch { }
            return mask;
        }

        public static void OnSenderRoomExit()
        {
            try
            {
                if (!LocalReplayCaptureEnabled)
                    SpectatorWorldTransport.SendToServer(SpectatorWorldProtocol.BuildSimpleFrame(SpectatorWorldProtocol.MsgClear));
            }
            catch { }
            ResetSenderState();
            CachedLuggage = null;
        }

        internal static void EmitCloneShot(Vector3 endPoint, bool success)
        {
            try
            {
                if (!CanSendWorld(out _, out _, LocalReplayCaptureEnabled)) return;
                Vector3 from = Character.localCharacter.data.currentItem != null
                    ? Character.localCharacter.data.currentItem.transform.position : Character.localCharacter.Center;
                byte[] evFrame = SpectatorWorldProtocol.BuildEventFrame(
                    SpectatorWorldProtocol.EvtCloneShot, w =>
                    {
                        SpectatorWorldProtocol.WriteVec3(w, from);
                        SpectatorWorldProtocol.WriteVec3(w, endPoint);
                        w.Write(success ? (byte)1 : (byte)0);
                    });
                if (LocalReplayCaptureEnabled)
                    ReplayRecorderDriver.ReceiveLocalWorldCaptureSpan(evFrame, 0, evFrame.Length);
                if (!LocalReplayCaptureEnabled || ShouldBroadcastToLiveSpectators())
                    SpectatorWorldTransport.SendToServer(evFrame);
            }
            catch { }
        }

        internal static void EmitCannonLight(int viewId, float fireTime, Vector3 pos)
        {
            try
            {
                if (!CanSendWorld(out _, out _, LocalReplayCaptureEnabled)) return;
                byte[] evFrame = SpectatorWorldProtocol.BuildEventFrame(
                    SpectatorWorldProtocol.EvtCannonLight, w =>
                    {
                        w.Write((ushort)Mathf.Clamp(viewId, 0, 65535));
                        w.Write(fireTime);
                        SpectatorWorldProtocol.WriteVec3(w, pos);
                    });
                if (LocalReplayCaptureEnabled)
                    ReplayRecorderDriver.ReceiveLocalWorldCaptureSpan(evFrame, 0, evFrame.Length);
                if (!LocalReplayCaptureEnabled || ShouldBroadcastToLiveSpectators())
                    SpectatorWorldTransport.SendToServer(evFrame);
            }
            catch { }
        }

        [HarmonyPatch(typeof(Peak.Action_CloneSelectedItem), "RPCA_Shoot")]
        public static class CloneShotEventHook
        {
            public static void Prefix(Peak.Action_CloneSelectedItem __instance, Vector3 endPoint, bool success)
            {
                try
                {
                    if (__instance == null) return;
                    Item item = __instance.GetComponent<Item>();
                    if (item != null && item.photonView != null && item.photonView.IsMine)
                        EmitCloneShot(endPoint, success);
                }
                catch { }
            }
        }

        [HarmonyPatch(typeof(ScoutCannon), "RPCA_Light")]
        public static class CannonLightEventHook
        {
            public static void Prefix(ScoutCannon __instance)
            {
                try
                {
                    if (__instance == null || __instance.lit) return;
                    PhotonView pv = __instance.GetComponent<PhotonView>();
                    if (pv != null && pv.IsMine)
                        EmitCannonLight(pv.ViewID, __instance.fireTime, __instance.transform.position);
                }
                catch { }
            }
        }

        [HarmonyPatch(typeof(CharacterItems), "HammerClimbingSpike", new Type[] { typeof(RaycastHit) })]
        public static class PitonHammerEventHook
        {
            public static void Postfix(CharacterItems __instance)
            {
                try
                {
                    if (__instance == null) return;
                    Character owner = __instance.GetComponent<Character>();
                    if (owner == null || !owner.IsLocal) return;
                    if (!LocalReplayCaptureEnabled && !CanSendWorld(out _, out _, false)) return;
                    _nextScanAt = 0f;
                    _nextPitonScanAt = 0f;
                }
                catch { }
            }
        }
    }
}
