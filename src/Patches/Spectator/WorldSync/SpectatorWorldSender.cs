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
    // 选手端世界采样上报: 仅在 PCSR 房、非观战态、房内有观战者时工作
    // 低频静态物心跳 + 运动物 10Hz + 变更删除帧 + 30s 服务端 TTL 兜底, 严格限制单包体积与生成开销
    internal static class SpectatorWorldSender
    {
        private const float TrackRadius = 130f;
        private const float ActiveInterval = 0.1f;       // 运动物 10Hz
        private const float StaleCheckInterval = 0.5f;   // 场景清单扫描间隔
        private const float StaticRefreshSeconds = 8f;   // 静止实体每 8s 刷一次 (服务端 TTL 30s, 绰绰有余)
        private const float FxRefreshSeconds = 0.5f;     // 选手级状态刷新
        private const float LuggageScanSeconds = 5f;

        private sealed class Entry
        {
            public byte Kind;
            public Vector3 LastPos;
            public Quaternion LastRot;
            public float LastSentAt = -999f;
        }

        private sealed class PendingUpsert
        {
            public uint Key;
            public byte Kind;
            public Vector3 Pos;
            public Quaternion Rot;
            public byte[] Bytes;
        }

        private static readonly Dictionary<uint, Entry> SentEntries = new Dictionary<uint, Entry>();
        private static readonly HashSet<uint> SeenKeys = new HashSet<uint>();
        private static readonly List<uint> RemoveBuffer = new List<uint>();
        private static readonly List<PendingUpsert> BatchBuffer = new List<PendingUpsert>();
        private static readonly List<uint> SentBatchKeys = new List<uint>();
        private static readonly Dictionary<uint, Entry> StaticKeep = new Dictionary<uint, Entry>();

        private static Luggage[] CachedLuggage;
        private static float _nextLuggageScan;
        private static float _nextScanAt;
        private static float _nextFxAt;
        private static float _nextHeartbeatAllAt;
        private static bool _wasSending;
        private static bool _forceFullNext;
        private static string _lastFxPayload = "";

        // 回放本地录制旁路: 开启时即使房内没有观战者也执行世界采集, 但产出的 0x50 帧只回调给 ReplayWorldCaptureHook 而不发网络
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
                        // 停发即清服务端本槽位桶 (含手动关开关、跑完转观战、对局结束), 按 c.slot 只清自己
                        if (!localCapture && conn != null && conn.IsConnected)
                            SpectatorWorldTransport.SendToServer(SpectatorWorldProtocol.BuildSimpleFrame(SpectatorWorldProtocol.MsgClear));
                    }
                    return;
                }

                float now = Time.unscaledTime;
                int trafficLevel = VpsTrafficGuard.Level;
                // 低功耗/保护档位 (level>=2) 选手端主动停发网络世界流 (本地录像旁路不受网络档位影响)
                if (!localCapture && (trafficLevel >= 2 || now < _nextScanAt)) return;
                if (localCapture && now < _nextScanAt) return;
                float interval = localCapture ? ActiveInterval : (trafficLevel >= 1 ? 0.35f : ActiveInterval);
                _nextScanAt = now + interval;
                _wasSending = true;

                SeenKeys.Clear();
                StaticKeep.Clear();

                bool fullSweep = _forceFullNext || now >= _nextHeartbeatAllAt;
                if (_forceFullNext) _forceFullNext = false;
                if (now >= _nextHeartbeatAllAt) _nextHeartbeatAllAt = now + 8f;

                Vector3 origin = local.Center;

                ScanItems(origin, now, fullSweep);
                ScanRopes(origin, now, fullSweep);
                ScanVines(origin, now, fullSweep);
                ScanBeanVines(origin, now, fullSweep);
                ScanCannons(origin, now, fullSweep);
                ScanAntiSpheres(origin, now, fullSweep);
                ScanLuggage(now, fullSweep);

                // 消失实体移除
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
            BatchBuffer.Clear();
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
            // 清空差量缓存使本轮全部实体以 isNew 重发, 同时触发服务端桶回放之外的最新全量
            SentEntries.Clear();
            _forceFullNext = true;
            _nextHeartbeatAllAt = 0f;
            _nextScanAt = 0f;
            _nextFxAt = 0f;
            _nextRopesRefreshAt = 0f;
            _nextArraysRefreshAt = 0f;
        }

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
                bool dirty = isNew || movedSq > minDist * minDist || angle > 4f || it.itemID == 0;
                if (!dirty && now - (prev != null ? prev.LastSentAt : 0f) < (fullSweep ? 8f : StaticRefreshSeconds)) continue;

                ushort itemId = it.itemID;
                int cook = ReadCook(it.data);
                byte flags = 0;
                // bit0: 投掷拖尾激活 (曲迁菇高速飞行)
                if (moving && HasActiveTrail(it)) flags |= 1;
                // bit1: 是否来自背包可展开物 (预留)

                using (MemoryStream ms = new MemoryStream(64))
                using (BinaryWriter w = new BinaryWriter(ms))
                {
                    w.Write((byte)SpectatorWorldProtocol.KindItem);
                    w.Write((ushort)id);
                    w.Write(itemId);
                    SpectatorWorldProtocol.WriteVec3(w, pos);
                    SpectatorWorldProtocol.WriteQuatCompact(w, rot);
                    w.Write((byte)cook);
                    w.Write(flags);
                    w.Write((byte)Mathf.Clamp(Mathf.RoundToInt(t.localScale.x * 100f), 1, 250));
                    SpectatorWorldProtocol.WriteString(w, PrefabBase(t.name));
                    QueueUpsert(key, id, ms.ToArray(), pos, rot, now);
                }
            }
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
                ParticleSystem[] ps = it.GetComponentsInChildren<ParticleSystem>(false);
                for (int i = 0; i < ps.Length; i++)
                    if (ps[i] != null && ps[i].isPlaying) return true;
            }
            catch { }
            return false;
        }

        private static Rope[] CachedRopes;
        private static float _nextRopesRefreshAt;

        private static void ScanRopes(Vector3 origin, float now, bool fullSweep)
        {
            if (now >= _nextRopesRefreshAt || CachedRopes == null)
            {
                _nextRopesRefreshAt = now + 1.5f;
                CachedRopes = UnityEngine.Object.FindObjectsByType<Rope>(FindObjectsSortMode.None);
            }
            Rope[] ropes = CachedRopes ?? new Rope[0];
            for (int i = 0; i < ropes.Length; i++)
            {
                Rope r = ropes[i];
                if (r == null || r.photonView == null) continue;
                // 必须是本机创建的绳索实体 (选手自己拉出的绳)
                if (!r.photonView.IsMine) continue;
                int id = r.photonView.ViewID;
                if (id <= 0 || id > 65535) continue;

                RopeBoneVisualizer vis = r.GetComponentInChildren<RopeBoneVisualizer>(true);
                if (vis == null || vis.boneRoot == null) continue;
                List<Transform> bones = vis.bones;
                if (bones == null || bones.Count == 0) continue;
                Vector3 anchor = bones[0].position;
                if ((anchor - origin).sqrMagnitude > TrackRadius * TrackRadius) continue;

                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindRope, (ushort)id);
                SeenKeys.Add(key);

                int state = (int)r.attachmenState; // 0 unattached, 1 inSpool, 2 anchored
                // 提取 boneRoot 下所有骨骼 (排除 boneRoot 自身, 与 RANKED RopeBones 及 RopeBoneVisualizer.bones 原始顺序一致)
                Transform[] allT = vis.boneRoot.transform.GetComponentsInChildren<Transform>(true);
                int boneCount = Mathf.Max(0, allT.Length - 1);
                // 单骨骼 17B, 96 根时整条约 1.7KB, 严格低于服务端 2048B 上限
                if (boneCount > 96) boneCount = 96;
                if (boneCount <= 0) continue;

                Vector3[] positions = new Vector3[boneCount];
                Quaternion[] rotations = new Quaternion[boneCount];
                bool[] scaleOn = new bool[boneCount];
                float cutoff = 1f;
                Renderer mr = r.GetComponentInChildren<SkinnedMeshRenderer>(true);
                if (mr != null && mr.sharedMaterial != null && mr.sharedMaterial.HasProperty("_RopeCutoff"))
                    cutoff = mr.sharedMaterial.GetFloat("_RopeCutoff");

                for (int b = 0; b < boneCount; b++)
                {
                    positions[b] = allT[b + 1].position;
                    rotations[b] = allT[b + 1].rotation;
                    scaleOn[b] = allT[b + 1].localScale.x > 0.5f;
                }
                Vector3 first = positions[0];
                Entry prev;
                bool isNew = !SentEntries.TryGetValue(key, out prev) || prev == null;
                float movedSq = isNew ? 999f : (prev.LastPos - first).sqrMagnitude;
                // 线轴中的绳和攀爬中的绳持续发送, 静止锚定绳 8s 心跳一次
                bool activeState = state == 1 || movedSq > 0.0025f || isNew;
                if (!activeState && now - (prev != null ? prev.LastSentAt : 0f) < (fullSweep ? 8f : StaticRefreshSeconds)) continue;

                Vector3 startPt = vis.StartTransform != null ? vis.StartTransform.position : anchor;
                using (MemoryStream ms = new MemoryStream(boneCount * 24 + 64))
                using (BinaryWriter w = new BinaryWriter(ms))
                {
                    w.Write((byte)SpectatorWorldProtocol.KindRope);
                    w.Write((ushort)id);
                    SpectatorWorldProtocol.WriteString(w, PrefabBase(r.gameObject.name));
                    w.Write((byte)state);
                    SpectatorWorldProtocol.WriteVec3(w, startPt);
                    SpectatorWorldProtocol.WriteQuatCompact(w, r.transform.rotation);
                    w.Write(cutoff);
                    w.Write((byte)boneCount);
                    for (int b = 0; b < boneCount; b++)
                    {
                        SpectatorWorldProtocol.WriteVec3(w, positions[b]);
                        SpectatorWorldProtocol.WriteQuatCompact(w, rotations[b]);
                        w.Write(scaleOn[b] ? (byte)1 : (byte)0);
                    }
                    QueueUpsert(key, id, ms.ToArray(), first, rotations[0], now);
                }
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
            // 只上报非场景原生藤蔓 (玩家锁链炮打出的): 场景藤蔓会有 startTreePlatform 或属于地图初始分段,
            // 而玩家锁链炮通过 ForceBuildVine_RPC 创建, RANKED _own 中带有 "v"+viewId 记录
            HashSet<uint> ownVineViewIds = GetOwnPlacedVineIds();
            if (ownVineViewIds.Count == 0) return;
            JungleVine[] vines = UnityEngine.Object.FindObjectsByType<JungleVine>(FindObjectsSortMode.None);
            for (int i = 0; i < vines.Length; i++)
            {
                JungleVine v = vines[i];
                if (v == null || v.photonView == null || !v.photonView.IsMine) continue;
                if (!ownVineViewIds.Contains((uint)v.photonView.ViewID)) continue;
                int id = v.photonView.ViewID;
                if (id <= 0 || id > 65535) continue;
                if ((v.transform.position - origin).sqrMagnitude > TrackRadius * TrackRadius) continue;

                Transform meshT = v.transform.Find("Mesh");
                Vector3 from = v.transform.position;
                Vector3 to = from + (meshT != null ? meshT.forward : v.transform.forward) * (meshT != null ? meshT.localScale.z * v.meshLength : 30f);
                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindVine, (ushort)id);
                SeenKeys.Add(key);
                Entry prevVine;
                if (!fullSweep && SentEntries.TryGetValue(key, out prevVine) && prevVine != null
                    && (prevVine.LastPos - to).sqrMagnitude < 0.04f && now - prevVine.LastSentAt < StaticRefreshSeconds) continue;
                float hang = 0f;
                Renderer mr = v.GetComponentInChildren<Renderer>();
                if (mr != null)
                {
                    try
                    {
                        Material m = mr.material;
                        if (m != null && m.HasProperty("_Hang")) hang = m.GetFloat("_Hang");
                    }
                    catch { }
                }
                Vector3 mid = Vector3.Lerp(from, to, 0.5f);
                mid.y += hang;
                float meshLen = v.meshLength > 0.1f ? v.meshLength : 40f;

                using (MemoryStream ms = new MemoryStream(128))
                using (BinaryWriter w = new BinaryWriter(ms))
                {
                    w.Write((byte)SpectatorWorldProtocol.KindVine);
                    w.Write((ushort)id);
                    SpectatorWorldProtocol.WriteString(w, PrefabBase(v.gameObject.name));
                    SpectatorWorldProtocol.WriteVec3(w, from);
                    SpectatorWorldProtocol.WriteVec3(w, to);
                    SpectatorWorldProtocol.WriteVec3(w, mid);
                    w.Write(meshLen);
                    QueueUpsert(key, id, ms.ToArray(), to, Quaternion.identity, now);
                }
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
            _ownVineCache = new HashSet<uint>();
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

        private static MagicBeanVine[] CachedBeans;
        private static ScoutCannon[] CachedCannons;
        private static UnityEngine.Object[] CachedAntiSpheres;
        private static float _nextArraysRefreshAt;

        private static void RefreshArrays(float now)
        {
            if (now < _nextArraysRefreshAt) return;
            _nextArraysRefreshAt = now + 1.5f;
            CachedBeans = UnityEngine.Object.FindObjectsByType<MagicBeanVine>(FindObjectsSortMode.None);
            CachedCannons = UnityEngine.Object.FindObjectsByType<ScoutCannon>(FindObjectsSortMode.None);
            if (_antiSphereType == null) _antiSphereType = typeof(Character).Assembly.GetType("Peak.AntiSphere");
            CachedAntiSpheres = _antiSphereType != null ? UnityEngine.Object.FindObjectsByType(_antiSphereType, FindObjectsSortMode.None) : new UnityEngine.Object[0];
        }

        private static void ScanBeanVines(Vector3 origin, float now, bool fullSweep)
        {
            RefreshArrays(now);
            MagicBeanVine[] beans = CachedBeans ?? new MagicBeanVine[0];
            for (int i = 0; i < beans.Length; i++)
            {
                MagicBeanVine b = beans[i];
                if (b == null || b.vineOriginTransform == null) continue;
                // MagicBean 通过 InstantiateRoomObject 创建豆藤 (IsRoomView=true), 单人房内 pv.IsMine 即本房主 (与 RANKED ScanOwnBeanVines 口径一致)
                // 不能过滤 IsRoomView, 否则玩家种出的豆藤会被 100% 漏掉
                PhotonView pv = b.GetComponent<PhotonView>();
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

                string originRelPath = GetRelativePath(b.transform, b.vineOriginTransform);
                using (MemoryStream ms = new MemoryStream(64))
                using (BinaryWriter w = new BinaryWriter(ms))
                {
                    w.Write((byte)SpectatorWorldProtocol.KindBeanVine);
                    w.Write((ushort)id);
                    SpectatorWorldProtocol.WriteString(w, PrefabBase(b.gameObject.name));
                    SpectatorWorldProtocol.WriteVec3(w, pos);
                    SpectatorWorldProtocol.WriteQuatCompact(w, b.transform.rotation);
                    SpectatorWorldProtocol.WriteVec3(w, scale);
                    SpectatorWorldProtocol.WriteQuatCompact(w, vRot);
                    SpectatorWorldProtocol.WriteString(w, originRelPath);
                    QueueUpsert(key, id, ms.ToArray(), pos, vRot, now);
                }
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
            RefreshArrays(now);
            ScoutCannon[] cannons = CachedCannons ?? new ScoutCannon[0];
            for (int i = 0; i < cannons.Length; i++)
            {
                ScoutCannon c = cannons[i];
                if (c == null) continue;
                PhotonView pv = c.GetComponent<PhotonView>();
                if (pv == null || !pv.IsMine) continue;
                int id = pv.ViewID;
                if (id <= 0 || id > 65535) continue;
                Vector3 pos = c.transform.position;
                if ((pos - origin).sqrMagnitude > TrackRadius * TrackRadius) continue;

                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindCannon, (ushort)id);
                SeenKeys.Add(key);
                Entry prev;
                bool isNew = !SentEntries.TryGetValue(key, out prev) || prev == null;
                if (!isNew && !c.lit && (prev.LastPos - pos).sqrMagnitude < 0.01f && Quaternion.Angle(prev.LastRot, c.transform.rotation) < 2f
                    && now - prev.LastSentAt < StaticRefreshSeconds) continue;

                // 炮管仰角子物体 (-45 + angleOffset)
                float angleOff = 0f;
                Transform cannonChild = c.transform.Find("Cannon");
                if (cannonChild != null)
                    angleOff = NormalizeAngle(cannonChild.localEulerAngles.x) + 45f;

                using (MemoryStream ms = new MemoryStream(64))
                using (BinaryWriter w = new BinaryWriter(ms))
                {
                    w.Write((byte)SpectatorWorldProtocol.KindCannon);
                    w.Write((ushort)id);
                    SpectatorWorldProtocol.WriteVec3(w, pos);
                    SpectatorWorldProtocol.WriteQuatCompact(w, c.transform.rotation);
                    w.Write(angleOffsetClamp(angleOff));
                    w.Write(c.lit ? (byte)1 : (byte)0);
                    w.Write(c.fireTime);
                    QueueUpsert(key, id, ms.ToArray(), pos, c.transform.rotation, now);
                }
            }
        }

        private static float angleOffsetClamp(float v) => Mathf.Clamp(v, -90f, 90f);

        private static float NormalizeAngle(float a)
        {
            a = Mathf.Repeat(a, 360f);
            return a > 180f ? a - 360f : a;
        }

        private static Type _antiSphereType;

        private static void ScanAntiSpheres(Vector3 origin, float now, bool fullSweep)
        {
            RefreshArrays(now);
            UnityEngine.Object[] spheres = CachedAntiSpheres ?? new UnityEngine.Object[0];
            for (int s = 0; s < spheres.Length; s++)
            {
                MonoBehaviour mb = spheres[s] as MonoBehaviour;
                if (mb == null) continue;
                Type t = _antiSphereType;
                PhotonView pv = mb.GetComponent<PhotonView>();
                int id = pv != null && pv.ViewID > 0 ? pv.ViewID : (Mathf.Abs(mb.gameObject.GetInstanceID()) & 0x7FFF);
                if (id == 0 || id > 65535) continue;
                Vector3 pos = mb.transform.position;
                if ((pos - origin).sqrMagnitude > TrackRadius * TrackRadius) continue;

                uint key = SpectatorWorldProtocol.KeyOfId(SpectatorWorldProtocol.KindAntiSphere, (ushort)id);
                SeenKeys.Add(key);
                Entry prev;
                bool isNew = !SentEntries.TryGetValue(key, out prev) || prev == null;
                if (!isNew && (prev.LastPos - pos).sqrMagnitude < 0.04f && now - prev.LastSentAt < StaticRefreshSeconds) continue;

                SphereCollider col = mb.GetComponent<SphereCollider>();
                float radius = col != null ? col.radius * mb.transform.lossyScale.x : 5f;
                FieldInfo lifeFi = t.GetField("lifetime");
                float life = lifeFi != null ? Convert.ToSingle(lifeFi.GetValue(mb)) : 10f;

                using (MemoryStream ms = new MemoryStream(64))
                using (BinaryWriter w = new BinaryWriter(ms))
                {
                    w.Write((byte)SpectatorWorldProtocol.KindAntiSphere);
                    w.Write((ushort)id);
                    SpectatorWorldProtocol.WriteVec3(w, pos);
                    SpectatorWorldProtocol.WriteQuatCompact(w, mb.transform.rotation);
                    w.Write(radius);
                    w.Write(life);
                    QueueUpsert(key, id, ms.ToArray(), pos, mb.transform.rotation, now);
                }
            }
        }

        private static readonly Dictionary<uint, long> LuggageKeyToId = new Dictionary<uint, long>();

        private static void ScanLuggage(float now, bool fullSweep)
        {
            if (now >= _nextLuggageScan || CachedLuggage == null)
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
                // 用位置哈希 16 位做初始 id, 冲突时线性探测避让, 同一箱子终身固定 id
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
                using (MemoryStream ms = new MemoryStream(24))
                using (BinaryWriter w = new BinaryWriter(ms))
                {
                    w.Write((byte)SpectatorWorldProtocol.KindLuggage);
                    w.Write(id);
                    SpectatorWorldProtocol.WriteVec3(w, lp);
                    QueueUpsert(key, id, ms.ToArray(), lp, Quaternion.identity, now);
                }
            }
        }

        private static void QueueUpsert(uint key, int id, byte[] record, Vector3 pos, Quaternion rot, float now)
        {
            BatchBuffer.Add(new PendingUpsert { Key = key, Kind = record[0], Pos = pos, Rot = rot, Bytes = record });
            if (BatchBuffer.Count >= SpectatorWorldProtocol.MaxBatchRecords) FlushUpserts();
        }

        private static void FlushUpserts()
        {
            while (BatchBuffer.Count > 0)
            {
                int bytes = 4;
                int take = 0;
                for (int i = 0; i < BatchBuffer.Count && take < SpectatorWorldProtocol.MaxBatchRecords; i++)
                {
                    int sz = BatchBuffer[i].Bytes.Length + 2;
                    if (take > 0 && bytes + sz > 11264) break; // 服务端世界包 12KB 安全线内分片
                    bytes += sz;
                    take++;
                }
                if (take <= 0) take = 1;

                SentBatchKeys.Clear();
                var recs = new List<byte[]>(take);
                for (int i = 0; i < take; i++)
                {
                    recs.Add(BatchBuffer[i].Bytes);
                    SentBatchKeys.Add(BatchBuffer[i].Key);
                }
                byte[] frame = SpectatorWorldProtocol.BuildUpsertFrame(recs, 0, recs.Count);
                bool ok = LocalReplayCaptureEnabled ? true : SpectatorWorldTransport.SendToServer(frame);
                if (LocalReplayCaptureEnabled) EmitLocalReplayFrame(frame);
                float now = Time.unscaledTime;
                if (ok)
                {
                    for (int i = 0; i < take; i++)
                    {
                        PendingUpsert p = BatchBuffer[i];
                        SentEntries[p.Key] = new Entry { Kind = p.Kind, LastPos = p.Pos, LastRot = p.Rot, LastSentAt = now };
                    }
                }
                // 发送失败时不更新 LastSentAt, 下一扫描周期自然重试
                BatchBuffer.RemoveRange(0, take);
            }
        }

        private static void FlushRemoves()
        {
            if (RemoveBuffer.Count == 0) return;
            int pos = 0;
            while (pos < RemoveBuffer.Count)
            {
                int n = Mathf.Min(128, RemoveBuffer.Count - pos);
                byte[] rm = SpectatorWorldProtocol.BuildRemoveFrame(RemoveBuffer, pos, n);
                if (!LocalReplayCaptureEnabled) SpectatorWorldTransport.SendToServer(rm);
                if (LocalReplayCaptureEnabled) EmitLocalReplayFrame(rm);
                pos += n;
            }
            RemoveBuffer.Clear();
        }

        private static void SendPlayerFx(Character local, bool force)
        {
            float blindRemain = ReadBlindRemaining();
            bool numb = HasAfflictionType(local, "Numb");
            int amuletBits = ReadAmuletGlowBits(local);
            byte flags = (byte)((numb ? 1 : 0) | (blindRemain > 0.05f ? 2 : 0));
            string sig = flags + "|" + (int)(blindRemain * 4f) + "|" + amuletBits;
            if (!force && string.Equals(sig, _lastFxPayload, StringComparison.Ordinal)) return;
            _lastFxPayload = sig;

            byte[] rec;
            using (MemoryStream ms = new MemoryStream(16))
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write((byte)SpectatorWorldProtocol.KindPlayerFx);
                w.Write((ushort)0);
                w.Write(flags);
                w.Write(blindRemain);
                w.Write((byte)amuletBits);
                rec = ms.ToArray();
            }
            var list = new List<byte[]>(1) { rec };
            byte[] fxFrame = SpectatorWorldProtocol.BuildUpsertFrame(list, 0, 1);
            if (!LocalReplayCaptureEnabled) SpectatorWorldTransport.SendToServer(fxFrame);
            if (LocalReplayCaptureEnabled) EmitLocalReplayFrame(fxFrame);
        }

        private static void EmitLocalReplayFrame(byte[] upFrame)
        {
            // 转成带 ownerSlot 占位的下行帧格式交给录制器, 回放时按 track 下标覆写 ownerSlot
            if (upFrame == null || upFrame.Length < 2) return;
            byte[] down = new byte[upFrame.Length + 1];
            down[0] = upFrame[0];
            down[1] = upFrame[1];
            down[2] = 0;
            Buffer.BlockCopy(upFrame, 2, down, 3, upFrame.Length - 2);
            ReplayRecorderDriver.ReceiveLocalWorldCapture(down);
        }

        private static bool HasAfflictionType(Character c, string typeName)
        {
            try
            {
                if (c == null || c.refs == null || c.refs.afflictions == null) return false;
                AfflictionTypeEnum found = AfflictionTypeEnum.FromName(typeName);
                if (!found.Valid) return false;
                return c.refs.afflictions.HasAfflictionType(found.Type, out _);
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

        private static int ReadAmuletGlowBits(Character local)
        {
            // bit7 = 当前手持护符激活
            int mask = 0;
            try
            {
                if (local.data.currentItem != null && IsAmuletActive(local.data.currentItem)) mask |= 1 << 7;
            }
            catch { }
            return mask;
        }

        private static bool IsAmuletActive(Item item)
        {
            try
            {
                MonoBehaviour[] comps = item.GetComponents<MonoBehaviour>();
                for (int i = 0; i < comps.Length; i++)
                {
                    if (comps[i] != null && comps[i].GetType().FullName == "Peak.AmuletBase")
                    {
                        FieldInfo fi = comps[i].GetType().GetField("amuletLoop");
                        GameObject loop = fi != null ? fi.GetValue(comps[i]) as GameObject : null;
                        if (loop != null && loop.activeSelf) return true;
                    }
                }
            }
            catch { }
            return false;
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

        // ---------- 一次性事件钩子 ----------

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
                if (!LocalReplayCaptureEnabled) SpectatorWorldTransport.SendToServer(evFrame);
                if (LocalReplayCaptureEnabled) EmitLocalReplayFrame(evFrame);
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
                if (!LocalReplayCaptureEnabled) SpectatorWorldTransport.SendToServer(evFrame);
                if (LocalReplayCaptureEnabled) EmitLocalReplayFrame(evFrame);
            }
            catch { }
        }

        [HarmonyPatch(typeof(Peak.Action_CloneSelectedItem), "RPCA_Shoot")]
        public static class CloneShotEventHook
        {
            // RPCA_Shoot 是 RpcTarget.All, 只有角色本机 IsMine 时才转发一次给观战者, 避免任何副本重复广播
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
    }
}
