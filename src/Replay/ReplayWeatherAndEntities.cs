using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Peak;
using Photon.Pun;
using RankedPeak.Seeds;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PeakCSR
{
    // 回放天气视觉驱动:
    // - 风区相位/方向/StormProgress 由本地确定性相位表按回放时钟计算 (纯本地 C# 字段写入, 不发 RPC)
    // - 风暴视觉判定焦点改为当前回放焦点位置, 本地躯壳不吃风区状态/伤害/物理吹力
    internal sealed class ReplayWeatherVisualDriver
    {
        private static AccessTools.FieldRef<WindChillZone, Vector3> _rWindDir;
        private static AccessTools.FieldRef<WindChillZone, float> _rWindHasActive;
        private static AccessTools.FieldRef<WindChillZone, float> _rWindUntilSwitch;
        private static AccessTools.FieldRef<WindChillZone, float> _rWindTimeUntilNext;

        private static AccessTools.FieldRef<StormVisual, WindChillZone> _rStormZone;
        private static AccessTools.FieldRef<StormVisual, float> _rStormWindIntensity;
        private static AccessTools.FieldRef<StormVisual, float> _rStormWindFactor;
        private static AccessTools.FieldRef<StormVisual, FogConfig> _rStormFogConfig;
        private static AccessTools.FieldRef<WindHeightEffect, WindChillZone> _rWheZone;
        private static FieldInfo _rankedInitialWaitFi;

        private static float _nextZoneSweep;
        private static float _lastAlignedElapsed = -1f;

        private sealed class ZonePhase
        {
            public float Start, End;
            public bool Active;
            public Vector3 Direction;
        }

        private sealed class ZonePlan
        {
            public int Seed;
            public System.Random Random;
            public readonly List<ZonePhase> Phases = new List<ZonePhase>();
        }

        private static readonly Dictionary<WindChillZone, ZonePlan> _zonePlans = new Dictionary<WindChillZone, ZonePlan>();
        private static readonly Dictionary<WindChillZone, float> _fallbackInitialWait = new Dictionary<WindChillZone, float>();

        public static void Reset()
        {
            _nextZoneSweep = 0f;
            _nextAudioLinkAt = 0f;
            _lastAlignedElapsed = -1f;
            _zonePlans.Clear();
            _fallbackInitialWait.Clear();
            ClearAllStormFactors();
        }

        // 仅在 LateUpdate (相机就位后) 调一次; 时间未推进且未 Seek 时跳过重复 UpdateCycle
        public static void Tick(ReplayPlaybackService svc)
        {
            if (svc == null || !ReplayPlaybackService.Active) return;
            if (!svc.TryGetWeatherFocusPosition(out Vector3 focus)) return;

            if (Time.unscaledTime >= _nextZoneSweep)
            {
                _nextZoneSweep = Time.unscaledTime + 2f;
                try
                {
                    WindChillZone[] zones = UnityEngine.Object.FindObjectsByType<WindChillZone>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                    for (int i = 0; i < zones.Length; i++)
                    {
                        WindChillZone z = zones[i];
                        if (z == null || !z.enabled) continue;
                        if (!z.gameObject.activeSelf) z.gameObject.SetActive(true);
                    }
                }
                catch { }
            }

            float elapsed = svc.ElapsedSeconds;
            if (svc.IsStormSnapActive || Mathf.Abs(elapsed - _lastAlignedElapsed) > 0.0001f || _lastAlignedElapsed < 0f)
            {
                AlignDayNight(elapsed);
                _lastAlignedElapsed = elapsed;
            }
        }

        public static void HandleWindZoneUpdated(WindChillZone zone)
        {
            if (!ReplayPlaybackService.Active || zone == null) return;
            EnsureWindFields();
            zone.localCharacterInsideBounds = false;
            if (ReplayPlaybackService.Instance != null && ReplayPlaybackService.Instance.TryGetWeatherFocusPosition(out Vector3 focusPos))
                zone.observedCharacterInsideBounds = zone.windZoneBounds.Contains(focusPos);

            if (EnsureWindFields())
            {
                if (zone.windActive)
                {
                    float total = _rWindTimeUntilNext(zone);
                    float remain = _rWindUntilSwitch(zone);
                    if (total > 0f) _rWindHasActive(zone) = Mathf.Clamp(total - remain, 0f, total);
                }
                else
                {
                    _rWindHasActive(zone) = 0f;
                }
            }
        }

        // 回放专用确定性风区相位驱动: 与 RANKED WeatherSync 同构的随机序列 + InitialWait 起始等待,
        // 每帧无条件写 currentWindDirection / windActive / untilSwitch / timeUntilNextWind (纯本地字段, 不发 RPC),
        // 解决原版 DriveZone 只在 windActive 翻转时才写风向导致跨风期往回 Seek 风向不更新的问题
        public static bool DriveZoneLocal(WindChillZone zone)
        {
            ReplayPlaybackService svc = ReplayPlaybackService.Instance;
            if (!ReplayPlaybackService.Active || svc == null || svc.Meta == null || zone == null) return false;
            if (!EnsureWindFields()) return false;
            int seed = svc.Meta.Seed > 0 ? svc.Meta.Seed : 1;
            float seconds = Mathf.Max(0f, svc.ElapsedSeconds);

            ZonePlan plan = GetOrCreatePlan(zone, seed);
            ExtendPlan(zone, plan, seconds);
            if (plan.Phases.Count == 0) return true;

            ZonePhase phase = FindPhaseAt(plan, seconds);

            float remain = Mathf.Max(0.01f, phase.End - seconds);
            zone.windActive = phase.Active;
            _rWindDir(zone) = phase.Direction;
            _rWindUntilSwitch(zone) = remain;
            _rWindTimeUntilNext(zone) = Mathf.Max(0.01f, phase.End - phase.Start);
            return true;
        }

        private static ZonePhase FindPhaseAt(ZonePlan plan, float seconds)
        {
            List<ZonePhase> list = plan.Phases;
            int n = list.Count;
            if (n == 0) return null;
            if (seconds >= list[n - 1].End) return list[n - 1];
            // 二分查找第一个 End > seconds 的相位 (End 严格递增)
            int lo = 0, hi = n - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (list[mid].End > seconds) hi = mid;
                else lo = mid + 1;
            }
            return list[lo];
        }

        private static ZonePlan GetOrCreatePlan(WindChillZone zone, int seed)
        {
            if (_zonePlans.TryGetValue(zone, out ZonePlan existing) && existing != null && existing.Seed == seed)
                return existing;

            string key = WeatherSync.ZoneKey(zone);
            var plan = new ZonePlan
            {
                Seed = seed,
                Random = new System.Random(WeatherSync.Hash(seed, "wind|" + key))
            };

            // 与 RANKED DriveZone 一致: InitialWait 作为 [0, initialWait) 的初始 off 相位
            float initialWait = ReadInitialWait(zone);
            if (initialWait > 0f)
                plan.Phases.Add(new ZonePhase { Start = 0f, End = initialWait, Active = false });

            _zonePlans[zone] = plan;
            return plan;
        }

        private static float ReadInitialWait(WindChillZone zone)
        {
            try
            {
                if (_rankedInitialWaitFi == null)
                    _rankedInitialWaitFi = typeof(WeatherSync).GetField("InitialWait", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (_rankedInitialWaitFi != null && _rankedInitialWaitFi.GetValue(null) is Dictionary<WindChillZone, float> dict
                    && dict.TryGetValue(zone, out float w))
                    return w;
                if (!EnsureWindFields()) return 0f;
                if (_fallbackInitialWait.TryGetValue(zone, out float cached)) return cached;
                float nowUntil = _rWindUntilSwitch(zone);
                _fallbackInitialWait[zone] = nowUntil;
                return nowUntil;
            }
            catch { return 0f; }
        }

        private static void ExtendPlan(WindChillZone zone, ZonePlan plan, float t)
        {
            int guard = 0;
            while ((plan.Phases.Count == 0 || plan.Phases[plan.Phases.Count - 1].End <= t) && guard++ < 10000)
            {
                ZonePhase last = plan.Phases.Count > 0 ? plan.Phases[plan.Phases.Count - 1] : null;
                bool active = last == null || !last.Active;
                Vector2 range = active ? zone.windTimeRangeOn : zone.windTimeRangeOff;
                float dur = Mathf.Max(1f, Mathf.Lerp(range.x, range.y, (float)plan.Random.NextDouble()));
                Vector3 dir = Vector3.Lerp(
                    Vector3.right * ((plan.Random.NextDouble() > 0.5) ? 1f : -1f),
                    Vector3.forward, 0.2f).normalized;
                float start = last != null ? last.End : 0f;
                plan.Phases.Add(new ZonePhase { Start = start, End = start + dur, Active = active, Direction = dir });
            }
        }

        public static void HandleWindHeightEffect(WindHeightEffect whe)
        {
            if (!ReplayPlaybackService.Active || whe == null) return;
            try
            {
                if (_rWheZone == null) _rWheZone = AccessTools.FieldRefAccess<WindHeightEffect, WindChillZone>("zone");
                WindChillZone zone = _rWheZone != null ? _rWheZone(whe) : null;
                if (zone == null) zone = whe.GetComponent<WindChillZone>();
                if (zone != null && ReplayPlaybackService.Instance != null
                    && ReplayPlaybackService.Instance.TryGetWeatherFocusPosition(out Vector3 focus))
                    zone.lightVolumeSampleThreshold_lower = Mathf.Lerp(whe.from, whe.to, Mathf.InverseLerp(whe.fromHeight, whe.toHeight, focus.y));
            }
            catch { }
        }

        private static void AlignDayNight(float elapsedSeconds)
        {
            try
            {
                DayNightManager dn = DayNightManager.instance;
                if (dn == null || dn.dayLengthInMinutes <= 0f) return;
                float rate = 24f / (dn.dayLengthInMinutes * 60f);
                float target = Mathf.Repeat(Mathf.Repeat(dn.startingTimeOfDay + elapsedSeconds * rate, 24f), 24f);
                dn.timeOfDay = target;
                dn.UpdateCycle();
            }
            catch { }
        }

        public static bool HandleStormVisualLateUpdate(StormVisual sv)
        {
            if (!ReplayPlaybackService.Active) return true;
            if (sv == null || sv.gameObject == null) return false;
            if (!EnsureStormFields()) return false;

            try
            {
                WindChillZone zone = _rStormZone(sv);
                if (zone == null)
                {
                    zone = sv.GetComponentInParent<WindChillZone>();
                    if (zone == null) return false;
                    _rStormZone(sv) = zone;
                }

                ReplayPlaybackService svc = ReplayPlaybackService.Instance;
                if (svc == null || !svc.TryGetWeatherFocusPosition(out Vector3 focus)) return false;

                bool inside = zone.windZoneBounds.Contains(focus);
                zone.observedCharacterInsideBounds = inside;
                zone.localCharacterInsideBounds = false;
                sv.observedPlayerInWindZone = inside && zone.windActive;

                bool useCurve = sv.useWindChillZoneIntensity;
                float dt = svc.WorldSimDeltaSeconds;
                bool snap = svc.IsStormSnapActive;

                float windIntensity = _rStormWindIntensity(sv);
                float windFactor = _rStormWindFactor(sv);

                float targetFactor;
                if (useCurve)
                {
                    if (inside && zone.windActive)
                    {
                        windIntensity = Mathf.Clamp01(zone.windIntensity * sv.windchillZoneMult);
                        targetFactor = windIntensity;
                    }
                    else
                    {
                        windIntensity = snap ? 0f : Mathf.Lerp(windIntensity, 0f, Mathf.Clamp01(dt * 0.5f));
                        targetFactor = 0f;
                    }
                }
                else
                {
                    float hasActive = EnsureWindFields() ? _rWindHasActive(zone) : 0f;
                    targetFactor = (inside && zone.windActive) ? Mathf.Clamp01(hasActive * 0.2f) : 0f;
                }

                if (snap) windFactor = targetFactor;
                else if (dt > 0f) windFactor = Mathf.Lerp(windFactor, targetFactor, Mathf.Clamp01(dt * (useCurve ? 0.5f : 1f)));

                _rStormWindIntensity(sv) = windIntensity;
                _rStormWindFactor(sv) = windFactor;

                if (sv.part != null)
                {
                    bool wantPlay = inside && zone.windActive && (!useCurve || zone.windIntensity > 0.1f);
                    for (int i = 0; i < sv.part.Length; i++)
                    {
                        ParticleSystem p = sv.part[i];
                        if (p == null) continue;
                        if (wantPlay)
                        {
                            if (!p.isPlaying) p.Play();
                        }
                        else if (p.isPlaying && !p.isPaused)
                        {
                            p.Stop();
                        }
                    }
                }

                Shader.SetGlobalFloat("GlobalWind", windIntensity);

                DayNightManager dn = DayNightManager.instance;
                if (sv.stormType == StormVisual.StormType.Rain || sv.stormType == StormVisual.StormType.Wind)
                {
                    if (dn != null) dn.rainstormWindFactor = windFactor;
                }
                else if (sv.stormType == StormVisual.StormType.Snow)
                {
                    if (dn != null) dn.snowstormWindFactor = windFactor;
                }

                Vector3 wdir = GetWindDir(zone);
                if (sv.stormType == StormVisual.StormType.Wind && sv.particleForceField != null)
                {
                    sv.particleForceField.directionX = wdir.x * windIntensity * sv.windParticleMult;
                    sv.particleForceField.directionZ = wdir.z * windIntensity * sv.windParticleMult;
                }

                if (inside)
                {
                    Transform st = sv.transform;
                    if (wdir != Vector3.zero) st.SetPositionAndRotation(focus, Quaternion.LookRotation(wdir));
                    else st.position = focus;

                    FogConfig fc = _rStormFogConfig(sv);
                    if (fc == null)
                    {
                        fc = sv.GetComponentInParent<FogConfig>();
                        if (fc != null) _rStormFogConfig(sv) = fc;
                    }
                    if (fc != null && zone.windActive) fc.SetFog();

                    if (sv.quadRend != null)
                    {
                        sv.quadRend.enabled = zone.windActive && windFactor > 0.001f;
                        if (windFactor > 0.001f)
                        {
                            if (_quadMatMap.TryGetValue(sv, out Material owned) && owned != null)
                                owned.SetFloat("_Alpha", windFactor);
                            else if (sv.quadRend.sharedMaterial != null)
                            {
                                owned = sv.quadRend.material;
                                _quadMatMap[sv] = owned;
                                owned.SetFloat("_Alpha", windFactor);
                            }
                        }
                    }
                }
                else if (sv.quadRend != null)
                {
                    sv.quadRend.enabled = false;
                }

                EnsureStormAudioLinks(sv);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("replay.storm.visual"))
                    PcsrLog.LogWarning("[PeakCSR] 回放风暴视觉更新异常: " + DiagOnce.Describe(ex, "replay.storm.visual"));
            }
            return false;
        }

        private static readonly Dictionary<StormVisual, Material> _quadMatMap = new Dictionary<StormVisual, Material>();
        private static float _nextAudioLinkAt;

        private static void EnsureStormAudioLinks(StormVisual sv)
        {
            try
            {
                if (Time.unscaledTime < _nextAudioLinkAt) return;
                Character local = Character.localCharacter;
                if (local == null || local.refs == null || local.refs.animations == null || local.refs.animations.stormAudio == null) return;
                StormAudio sa = local.refs.animations.stormAudio;
                _nextAudioLinkAt = Time.unscaledTime + 1f;
                if (sv.stormType == StormVisual.StormType.Rain) sa.rainVisual = sv;
                else if (sv.stormType == StormVisual.StormType.Snow) sa.stormVisual = sv;
                else sa.windVisual = sv;
            }
            catch { }
        }

        private static Vector3 GetWindDir(WindChillZone zone)
        {
            return EnsureWindFields() ? _rWindDir(zone) : Vector3.zero;
        }

        private static bool _windFieldsTried;

        private static bool EnsureWindFields()
        {
            if (_windFieldsTried) return _rWindDir != null;
            _windFieldsTried = true;
            try
            {
                _rWindDir = AccessTools.FieldRefAccess<WindChillZone, Vector3>("currentWindDirection");
                _rWindHasActive = AccessTools.FieldRefAccess<WindChillZone, float>("hasBeenActiveFor");
                _rWindUntilSwitch = AccessTools.FieldRefAccess<WindChillZone, float>("untilSwitch");
                _rWindTimeUntilNext = AccessTools.FieldRefAccess<WindChillZone, float>("timeUntilNextWind");
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("replay.wind.refs")) PcsrLog.LogWarning("[PeakCSR] 风区 FieldRef 绑定失败: " + ex.Message);
            }
            return _rWindDir != null;
        }

        private static bool _stormFieldsTried;

        private static bool EnsureStormFields()
        {
            if (_stormFieldsTried) return _rStormZone != null;
            _stormFieldsTried = true;
            try
            {
                _rStormZone = AccessTools.FieldRefAccess<StormVisual, WindChillZone>("zone");
                _rStormWindIntensity = AccessTools.FieldRefAccess<StormVisual, float>("windIntensity");
                _rStormWindFactor = AccessTools.FieldRefAccess<StormVisual, float>("windFactor");
                _rStormFogConfig = AccessTools.FieldRefAccess<StormVisual, FogConfig>("fogConfig");
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("replay.storm.refs")) PcsrLog.LogWarning("[PeakCSR] 风暴视觉 FieldRef 绑定失败: " + ex.Message);
            }
            return _rStormZone != null && _rStormWindIntensity != null && _rStormWindFactor != null;
        }

        private static void ClearAllStormFactors()
        {
            try
            {
                Shader.SetGlobalFloat("GlobalWind", 0f);
                Shader.SetGlobalFloat("_WeatherBlend", 0f);
                if (DayNightManager.instance != null)
                {
                    DayNightManager.instance.rainstormWindFactor = 0f;
                    DayNightManager.instance.snowstormWindFactor = 0f;
                }
            }
            catch { }
            foreach (KeyValuePair<StormVisual, Material> kv in _quadMatMap)
                if (kv.Value != null) UnityEngine.Object.Destroy(kv.Value);
            _quadMatMap.Clear();
        }
    }

    // 回放危险物实体驱动 (龙卷 / 大幽灵 / 森蕈僵尸)
    internal sealed class ReplayHazardEntityDriver
    {
        private sealed class HazardTrackHistory
        {
            public uint Ms;
            public ReplayHazardProtocol.Snapshot Snap;
        }

        // 预先解析好的 Animator 参数 hash (0 = 该控制器无此参数), 播放期零字符串比较零数组分配
        private sealed class CachedAnimator
        {
            public Animator Anim;
            public int InputX, InputY, Sprint, IsGrounded, Crouch, VelY, VelZ;
            public int Ready, Exploded, Burning, FadeOut, Sad, Die;
            public byte SprintType; // 1=float, 2=bool
        }

        private sealed class Puppet
        {
            public byte Kind;
            public long LastApplyMs = -1;
            public ushort PrefabVariant;
            public GameObject Root;
            public Transform Torso;
            public Transform BodyTransform;
            public CachedAnimator[] Animators;
            public ParticleSystem[] Particles;
            public Renderer[] BodyRenderers;
            public ParticleSystem GbFlame, GbFlameDie;
            public GameObject ExplosionPrefab;
            public Vector3 BaseScale = Vector3.one;
            public Vector3 ZombieLocalOffset;
            public bool OffsetComputed;
            public bool WasVisible = true;
            public bool WasExploding;
            public byte LastState;
            public float LastAppliedAnimSpeed = -1f;
            public float LastInputY = -1f, LastSprintF = -1f, LastVelZ = -1f;
            public bool LastSprintB, LastGroundedB, LastCrouchB, LastReadyB, LastExplodedB, LastBurningB, LastFadeB, LastDieB;
            public bool HasAnimFlags;
        }

        private sealed class CleanVisualInfo
        {
            public GameObject Root;
            public Transform Torso;
            public Transform Body;
            public Transform[] MushroomVisuals;
            public ParticleSystem GbFlame, GbFlameDie, GbAura;
            public GameObject ExplosionPrefab;
        }

        private sealed class NativeZombieBackup
        {
            public GameObject Go;
            public Vector3 OffsetApplied;
            public bool MbEnabled;
            public bool CharEnabled;
            public MonoBehaviour Ragdoll;
            public bool RagdollEnabled;
            public Rigidbody[] Rigs;
            public bool[] RigKinematic;
            public Renderer[] Renderers;
            public bool[] RendererForceOff;
        }

        private sealed class TempVisualFx
        {
            public GameObject Root;
            public long ExpireAtMs;
            public ParticleSystem[] Particles;
        }

        private readonly List<HazardTrackHistory>[] _histByTrack = { new List<HazardTrackHistory>(), new List<HazardTrackHistory>() };
        private readonly Dictionary<int, Puppet> _puppets = new Dictionary<int, Puppet>();
        private readonly HashSet<int> _seenKeys = new HashSet<int>();
        private readonly List<ReplayHazardProtocol.Sample> _mergedSamples = new List<ReplayHazardProtocol.Sample>(64);
        private readonly List<byte> _mergedSources = new List<byte>(64);
        private readonly Dictionary<uint, ReplayHazardProtocol.Sample> _trackById0 = new Dictionary<uint, ReplayHazardProtocol.Sample>();
        private readonly Dictionary<uint, ReplayHazardProtocol.Sample> _trackById1 = new Dictionary<uint, ReplayHazardProtocol.Sample>();
        private readonly List<int> _removeScratch = new List<int>();

        // Puppet 对象池 (按 kind*10 + prefabVariant 分类), 避免频繁 Seek / 320m 边界抖动时反复 Instantiate/Destroy
        private readonly Dictionary<int, Stack<Puppet>> _puppetPool = new Dictionary<int, Stack<Puppet>>();
        private readonly List<TempVisualFx> _tempFx = new List<TempVisualFx>();

        private GameObject _holder;
        private GameObject _staging;
        private GameObject _tornadoPrefab, _ghostBallPrefab, _zombieNpcPrefab, _zombiePlayerPrefab;
        private bool _prefabsResolved;
        private bool _cleanedNative;
        private bool _sceneHooked;
        private float _nextNativeZombieSweepAt;

        private ZombieManager _backedUpZm;
        private bool _zmWasEnabled;
        private readonly List<MushroomZombieSpawner> _zmSpawnersBackup = new List<MushroomZombieSpawner>();
        private readonly List<NativeZombieBackup> _nativeZombiesBackup = new List<NativeZombieBackup>();
        private readonly List<KeyValuePair<Renderer, bool>> _hiddenNativeRenderers = new List<KeyValuePair<Renderer, bool>>();

        public void BuildSchedule(IReadOnlyList<ReplayTrack> tracks)
        {
            ClearAll();
            for (int ti = 0; ti < 2; ti++) _histByTrack[ti].Clear();
            if (tracks != null)
            {
                for (int ti = 0; ti < tracks.Count && ti < 2; ti++)
                {
                    ReplayTrack t = tracks[ti];
                    if (t == null || t.WorldEvents == null) continue;
                    for (int i = 0; i < t.WorldEvents.Count; i++)
                    {
                        ReplayWorldEvent ev = t.WorldEvents[i];
                        if (ev == null) continue;
                        byte[] fArr;
                        int fOff, fLen;
                        ev.GetBytes(out fArr, out fOff, out fLen);
                        if (fArr == null || fLen < 4 || fArr[fOff] != ReplayHazardProtocol.Magic) continue;
                        byte[] standalone = null;
                        if (fOff != 0 || fLen != fArr.Length)
                        {
                            standalone = new byte[fLen];
                            Buffer.BlockCopy(fArr, fOff, standalone, 0, fLen);
                        }
                        else standalone = fArr;
                        if (ReplayHazardProtocol.TryDecode(standalone, out ReplayHazardProtocol.Snapshot snap))
                            _histByTrack[ti].Add(new HazardTrackHistory { Ms = ev.Ms, Snap = snap });
                    }
                    _histByTrack[ti].Sort((a, b) => a.Ms.CompareTo(b.Ms));
                }
            }
            EnsureHolder();
            if (!_sceneHooked)
            {
                SceneManager.sceneLoaded += OnSceneLoaded;
                _sceneHooked = true;
            }
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // Additive 叠加加载不会销毁当前场景与 ZombieManager, 绝不丢弃 spawners 备份
            if (mode != LoadSceneMode.Single) return;
            // Single 切场景回调触发时旧场景对象尚在, 先按备份恢复原生状态再清引用
            RestoreNativeSceneState();
            _cleanedNative = false;
            ClearPuppetsAndTempFx();
        }

        public void RebuildAt(long playbackMs, int focusIndex, float playbackRate)
        {
            if (!ReplayPlaybackService.Active) return;
            EnsureHolder();
            if (_holder == null) return;

            if (!_cleanedNative) CleanupNativeSceneHazards();

            _mergedSamples.Clear();
            _mergedSources.Clear();
            SampleTrackAt(_histByTrack[Mathf.Clamp(focusIndex, 0, 1)], playbackMs, _trackById0);
            SampleTrackAt(_histByTrack[focusIndex == 0 ? 1 : 0], playbackMs, _trackById1);

            // 真实 ViewID (id < 0x8000): 同一房间跨机器全局唯一, 主轨有则无条件由主轨覆盖, 副轨独有补入 (绝不产生重影双胞胎)
            // 伪随机 id (id >= 0x8000): 跨机器不保证同一物体, 主轨缺失而副轨有数据时可复用基础 key 平滑换手, 同帧撞车则用独立 key
            foreach (KeyValuePair<uint, ReplayHazardProtocol.Sample> kv in _trackById0)
            {
                _mergedSamples.Add(kv.Value);
                _mergedSources.Add(0);
            }
            foreach (KeyValuePair<uint, ReplayHazardProtocol.Sample> kv in _trackById1)
            {
                ReplayHazardProtocol.Sample s = kv.Value;
                bool mainHasSameId = _trackById0.ContainsKey(kv.Key);
                if (s.Id < 0x8000)
                {
                    if (!mainHasSameId) { _mergedSamples.Add(s); _mergedSources.Add(0); }
                }
                else
                {
                    _mergedSamples.Add(s);
                    _mergedSources.Add(mainHasSameId ? (byte)1 : (byte)0);
                }
            }

            Vector3 focusPos = Vector3.zero;
            bool hasFocus = ReplayPlaybackService.Instance != null && ReplayPlaybackService.Instance.TryGetWeatherFocusPosition(out focusPos);
            float cullSq = 380f * 380f;
            ReplayPlaybackService svc = ReplayPlaybackService.Instance;

            _seenKeys.Clear();
            for (int i = 0; i < _mergedSamples.Count; i++)
            {
                ReplayHazardProtocol.Sample s = _mergedSamples[i];
                if (hasFocus && (s.Pos - focusPos).sqrMagnitude > cullSq) continue;
                byte source = s.Id < 0x8000 ? (byte)0 : _mergedSources[i];
                int key = ((source & 1) << 24) | (s.Kind << 16) | s.Id;
                _seenKeys.Add(key);

                if (!_puppets.TryGetValue(key, out Puppet p) || p == null || p.Root == null)
                {
                    p = RentPuppet(s);
                    if (p == null) continue;
                    _puppets[key] = p;
                }
                ApplySample(p, s, svc != null ? svc.CurrentSpeedValue : 1f, svc != null && svc.Paused, playbackMs);
            }

            _removeScratch.Clear();
            foreach (KeyValuePair<int, Puppet> kv in _puppets)
                if (!_seenKeys.Contains(kv.Key)) _removeScratch.Add(kv.Key);
            for (int i = 0; i < _removeScratch.Count; i++)
            {
                ReturnPuppetToPool(_puppets[_removeScratch[i]]);
                _puppets.Remove(_removeScratch[i]);
            }
            _removeScratch.Clear();

            UpdateTempFx();
        }

        private static void SampleTrackAt(List<HazardTrackHistory> list, long ms, Dictionary<uint, ReplayHazardProtocol.Sample> output)
        {
            output.Clear();
            if (list == null || list.Count == 0) return;
            int lo = 0, hi = list.Count - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (list[mid].Ms <= ms) { found = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (found < 0) return;

            HazardTrackHistory a = list[found];
            HazardTrackHistory b = found + 1 < list.Count ? list[found + 1] : null;
            uint span = b != null ? b.Ms - a.Ms : 0u;
            float t = (b != null && span > 0 && span <= 5000u) ? Mathf.Clamp01((ms - a.Ms) / (float)span) : 0f;

            for (int i = 0; i < a.Snap.Items.Count; i++)
            {
                ReplayHazardProtocol.Sample sa = a.Snap.Items[i];
                uint idKey = ((uint)sa.Kind << 16) | sa.Id;
                ReplayHazardProtocol.Sample result = sa;
                if (t > 0f && b != null)
                {
                    for (int j = 0; j < b.Snap.Items.Count; j++)
                    {
                        ReplayHazardProtocol.Sample sb = b.Snap.Items[j];
                        if (sb.Kind != sa.Kind || sb.Id != sa.Id) continue;
                        if ((sb.Pos - sa.Pos).sqrMagnitude < 900f)
                            result.Pos = Vector3.Lerp(sa.Pos, sb.Pos, t);
                        result.Yaw = Mathf.LerpAngle(sa.Yaw, sb.Yaw, t);
                        result.Scale = Mathf.Lerp(sa.Scale, sb.Scale, t);
                        break;
                    }
                }
                output[idKey] = result;
            }
        }

        private void ApplySample(Puppet p, ReplayHazardProtocol.Sample s, float rate, bool paused, long playbackMs)
        {
            long deltaMs = p.LastApplyMs < 0 ? 0L : (playbackMs - p.LastApplyMs);
            // Seek 大幅跳转时不补播跨过去的瞬时爆炸
            bool smallStep = deltaMs >= -50L && deltaMs <= 1000L;
            p.LastApplyMs = playbackMs;
            float animSpeed = paused ? 0f : Mathf.Max(0f, rate);

            Transform root = p.Root.transform;
            if (p.Kind == ReplayHazardProtocol.KindZombie && p.Torso != null)
            {
                Quaternion rot = Quaternion.Euler(0f, s.Yaw, 0f);
                Vector3 sc = p.BaseScale * s.Scale;
                if (!p.OffsetComputed)
                {
                    Vector3 prevScale = root.localScale;
                    root.localScale = Vector3.one;
                    root.SetPositionAndRotation(Vector3.zero, rot);
                    p.ZombieLocalOffset = Quaternion.Inverse(rot) * (p.Torso.position - root.position);
                    root.localScale = prevScale;
                    p.OffsetComputed = true;
                }
                if ((root.localScale - sc).sqrMagnitude > 0.0001f) root.localScale = sc;
                root.SetPositionAndRotation(s.Pos - rot * Vector3.Scale(p.ZombieLocalOffset, sc), rot);
            }
            else if (p.Kind == ReplayHazardProtocol.KindGhostBall)
            {
                root.SetPositionAndRotation(s.Pos, Quaternion.Euler(0f, s.Yaw, 0f));
                Vector3 sc = p.BaseScale * s.Scale;
                if ((root.localScale - sc).sqrMagnitude > 0.0001f) root.localScale = sc;
            }
            else
            {
                root.SetPositionAndRotation(s.Pos, Quaternion.identity);
                Vector3 sc = p.BaseScale * s.Scale;
                if ((root.localScale - sc).sqrMagnitude > 0.0001f) root.localScale = sc;
            }

            bool animSpeedChanged = Mathf.Abs(p.LastAppliedAnimSpeed - animSpeed) > 0.001f;
            if (animSpeedChanged) p.LastAppliedAnimSpeed = animSpeed;

            if (p.Kind == ReplayHazardProtocol.KindGhostBall)
            {
                bool ready = (s.State & 1) != 0;
                bool exploding = (s.State & 2) != 0;
                bool burning = (s.State & 4) != 0;
                bool fade = (s.State & 8) != 0;
                bool flagsDirty = !p.HasAnimFlags || p.LastReadyB != ready || p.LastExplodedB != exploding || p.LastBurningB != burning || p.LastFadeB != fade;
                for (int i = 0; i < p.Animators.Length; i++)
                {
                    CachedAnimator ca = p.Animators[i];
                    if (ca == null || ca.Anim == null) continue;
                    if (animSpeedChanged) ca.Anim.speed = animSpeed;
                    if (flagsDirty)
                    {
                        if (ca.Ready != 0) ca.Anim.SetBool(ca.Ready, ready);
                        if (ca.Exploded != 0) ca.Anim.SetBool(ca.Exploded, exploding);
                        if (ca.Burning != 0) ca.Anim.SetBool(ca.Burning, burning);
                        if (ca.FadeOut != 0) ca.Anim.SetBool(ca.FadeOut, fade);
                        if (ca.Sad != 0) ca.Anim.SetBool(ca.Sad, false);
                    }
                }
                p.LastReadyB = ready; p.LastExplodedB = exploding; p.LastBurningB = burning; p.LastFadeB = fade;
                p.HasAnimFlags = true;
                if (p.GbFlame != null)
                {
                    if (burning && !p.GbFlame.isPlaying) p.GbFlame.Play(true);
                    else if (!burning && p.GbFlame.isPlaying && !p.GbFlame.isPaused) p.GbFlame.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                }
                if (exploding && !p.WasExploding && p.ExplosionPrefab != null && !paused && smallStep)
                    SpawnExplosionVisual(p.ExplosionPrefab, s.Pos);
                p.WasExploding = exploding;
            }
            else if (p.Kind == ReplayHazardProtocol.KindZombie)
            {
                bool sprint = (s.Flags & 1) != 0;
                bool bodyVisible = (s.Flags & 4) != 0;
                bool dead = s.State == 6;
                float inputY = (s.State == 3 || s.State == 4) && !dead ? (sprint ? 1f : 0.65f) : 0f;
                float sprintF = (sprint || s.State == 4) ? 1f : 0f;
                bool groundedB = s.State != 4;
                bool crouchB = (s.State == 0 || s.State == 1) && !dead;
                bool sprintB = sprint || s.State == 4;
                bool valsDirty = !p.HasAnimFlags || Mathf.Abs(p.LastInputY - inputY) > 0.01f || p.LastSprintB != sprintB
                    || p.LastGroundedB != groundedB || p.LastCrouchB != crouchB || Mathf.Abs(p.LastSprintF - sprintF) > 0.01f;

                for (int i = 0; i < p.Animators.Length; i++)
                {
                    CachedAnimator ca = p.Animators[i];
                    if (ca == null || ca.Anim == null) continue;
                    float effSpeed = (s.State == 0 || dead) ? 0f : animSpeed;
                    if (animSpeedChanged || Mathf.Abs(ca.Anim.speed - effSpeed) > 0.001f) ca.Anim.speed = effSpeed;
                    if (valsDirty)
                    {
                        if (ca.InputX != 0) ca.Anim.SetFloat(ca.InputX, 0f);
                        if (ca.InputY != 0) ca.Anim.SetFloat(ca.InputY, inputY);
                        if (ca.Sprint != 0)
                        {
                            if (ca.SprintType == 2) ca.Anim.SetBool(ca.Sprint, sprintB);
                            else ca.Anim.SetFloat(ca.Sprint, sprintF);
                        }
                        if (ca.IsGrounded != 0) ca.Anim.SetBool(ca.IsGrounded, groundedB);
                        if (ca.Crouch != 0) ca.Anim.SetBool(ca.Crouch, crouchB);
                        if (ca.VelY != 0) ca.Anim.SetFloat(ca.VelY, 0f);
                        if (ca.VelZ != 0) ca.Anim.SetFloat(ca.VelZ, inputY * 4f);
                    }
                }
                p.LastInputY = inputY; p.LastSprintB = sprintB; p.LastGroundedB = groundedB; p.LastCrouchB = crouchB; p.LastSprintF = sprintF;
                p.HasAnimFlags = true;

                if (p.WasVisible != bodyVisible || p.LastState != s.State)
                {
                    p.WasVisible = bodyVisible;
                    for (int i = 0; i < p.BodyRenderers.Length; i++)
                    {
                        Renderer r = p.BodyRenderers[i];
                        if (r != null && !(r is ParticleSystemRenderer)) r.enabled = bodyVisible;
                    }
                }
            }
            else if (p.Kind == ReplayHazardProtocol.KindTornado)
            {
                bool showParticles = s.Scale > 0.04f && (s.State & 1) == 0;
                for (int i = 0; i < p.Particles.Length; i++)
                {
                    ParticleSystem ps = p.Particles[i];
                    if (ps == null) continue;
                    if (showParticles && !ps.isPlaying) ps.Play();
                    else if (!showParticles && ps.isPlaying && !ps.isPaused) ps.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                }
                bool dieB = (s.State & 1) != 0;
                if (animSpeedChanged || !p.HasAnimFlags || p.LastDieB != dieB)
                {
                    for (int i = 0; i < p.Animators.Length; i++)
                    {
                        CachedAnimator ca = p.Animators[i];
                        if (ca == null || ca.Anim == null) continue;
                        if (animSpeedChanged) ca.Anim.speed = animSpeed;
                        if (ca.Die != 0) ca.Anim.SetBool(ca.Die, dieB);
                    }
                    p.LastDieB = dieB;
                    p.HasAnimFlags = true;
                }
            }
            else if (animSpeedChanged)
            {
                for (int i = 0; i < p.Animators.Length; i++)
                {
                    CachedAnimator ca = p.Animators[i];
                    if (ca != null && ca.Anim != null) ca.Anim.speed = animSpeed;
                }
            }
            p.LastState = s.State;
        }

        private static CachedAnimator[] CacheAnimators(Animator[] anims)
        {
            var list = new List<CachedAnimator>(anims.Length);
            for (int i = 0; i < anims.Length; i++)
            {
                Animator a = anims[i];
                if (a == null) continue;
                var ca = new CachedAnimator { Anim = a };
                AnimatorControllerParameter[] ps = a.parameters;
                for (int j = 0; j < ps.Length; j++)
                {
                    AnimatorControllerParameter p = ps[j];
                    if (p.type != AnimatorControllerParameterType.Float && p.type != AnimatorControllerParameterType.Bool) continue;
                    int id = p.nameHash;
                    switch (p.name)
                    {
                        case "Input X": ca.InputX = id; break;
                        case "Input Y": ca.InputY = id; break;
                        case "Sprint":
                            ca.Sprint = id;
                            ca.SprintType = p.type == AnimatorControllerParameterType.Bool ? (byte)2 : (byte)1;
                            break;
                        case "Is Grounded": ca.IsGrounded = id; break;
                        case "Crouch": ca.Crouch = id; break;
                        case "Velocity Y": ca.VelY = id; break;
                        case "Velocity Z": ca.VelZ = id; break;
                        case "ReadyToExplode": ca.Ready = id; break;
                        case "Exploded": ca.Exploded = id; break;
                        case "Burning": ca.Burning = id; break;
                        case "FadeOut": ca.FadeOut = id; break;
                        case "Sad": ca.Sad = id; break;
                        case "Die": ca.Die = id; break;
                    }
                }
                a.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                list.Add(ca);
            }
            return list.ToArray();
        }

        private Puppet RentPuppet(ReplayHazardProtocol.Sample s)
        {
            ResolvePrefabs();
            ushort variant = 0;
            GameObject prefab = null;
            switch (s.Kind)
            {
                case ReplayHazardProtocol.KindTornado:
                    prefab = _tornadoPrefab;
                    break;
                case ReplayHazardProtocol.KindGhostBall:
                    prefab = _ghostBallPrefab;
                    break;
                case ReplayHazardProtocol.KindZombie:
                    if ((s.Flags & 2) != 0 && _zombiePlayerPrefab != null)
                    {
                        prefab = _zombiePlayerPrefab;
                        variant = 1;
                    }
                    else prefab = _zombieNpcPrefab;
                    break;
            }
            if (prefab == null) return null;

            int poolKey = s.Kind * 10 + variant;
            Puppet p = null;
            while (_puppetPool.TryGetValue(poolKey, out Stack<Puppet> stack) && stack.Count > 0)
            {
                p = stack.Pop();
                if (p != null && p.Root != null) break;
                p = null;
            }

            if (p == null)
            {
                CleanVisualInfo info = InstantiateInactiveClean(prefab);
                if (info == null || info.Root == null) return null;
                GameObject clone = info.Root;
                clone.name = "PCSR_ReplayHazard_" + s.Kind + "_" + variant;

                p = new Puppet
                {
                    Kind = s.Kind,
                    PrefabVariant = variant,
                    Root = clone,
                    Torso = info.Torso != null ? info.Torso : clone.transform,
                    BodyTransform = info.Body,
                    BaseScale = clone.transform.localScale.sqrMagnitude > 1e-6f ? clone.transform.localScale : Vector3.one,
                    Particles = clone.GetComponentsInChildren<ParticleSystem>(true),
                    Animators = CacheAnimators(clone.GetComponentsInChildren<Animator>(true)),
                    GbFlame = info.GbFlame,
                    GbFlameDie = info.GbFlameDie,
                    ExplosionPrefab = info.ExplosionPrefab
                };
                var renderers = new List<Renderer>();
                foreach (Renderer r in clone.GetComponentsInChildren<Renderer>(true))
                {
                    if (r == null) continue;
                    r.forceRenderingOff = false;
                    if (!(r is ParticleSystemRenderer)) renderers.Add(r);
                }
                p.BodyRenderers = renderers.ToArray();

                if (s.Kind == ReplayHazardProtocol.KindZombie)
                {
                    if (info.MushroomVisuals != null)
                    {
                        foreach (Transform mt in info.MushroomVisuals)
                            if (mt != null) { mt.localScale = Vector3.one; mt.gameObject.SetActive(true); }
                    }
                    if (p.Animators.Length > 0 && p.Animators[0].Anim != null)
                    {
                        try { p.Animators[0].Anim.Update(0f); } catch { }
                    }
                    p.OffsetComputed = false;
                }
            }

            p.OffsetComputed = false;
            p.WasVisible = true;
            p.WasExploding = false;
            p.LastState = 255;
            p.LastApplyMs = -1;
            p.LastAppliedAnimSpeed = -1f;
            p.HasAnimFlags = false;
            ReplayParticleRateSync.ApplyToNewParticles(p.Particles, ReplayPlaybackService.Instance != null ? ReplayPlaybackService.Instance.CurrentSpeedValue : 1f, ReplayPlaybackService.Instance != null && ReplayPlaybackService.Instance.Paused);
            if (_holder != null && p.Root.transform.parent != _holder.transform)
                p.Root.transform.SetParent(_holder.transform, true);
            p.Root.transform.localScale = p.BaseScale;
            p.Root.SetActive(true);
            for (int i = 0; i < p.BodyRenderers.Length; i++)
                if (p.BodyRenderers[i] != null) p.BodyRenderers[i].enabled = true;
            // 只播放默认循环的非爆发粒子; 大幽灵的火焰/消散粒子交给状态控制
            for (int i = 0; i < p.Particles.Length; i++)
            {
                ParticleSystem ps = p.Particles[i];
                if (ps == null || ReferenceEquals(ps, p.GbFlame) || ReferenceEquals(ps, p.GbFlameDie)) continue;
                if (ps.main.loop) { try { ps.Play(true); } catch { } }
            }
            return p;
        }

        private void ReturnPuppetToPool(Puppet p)
        {
            if (p == null || p.Root == null) return;
            p.Root.SetActive(false);
            if (_holder != null) p.Root.transform.SetParent(_holder.transform, false);
            int poolKey = p.Kind * 10 + p.PrefabVariant;
            if (!_puppetPool.TryGetValue(poolKey, out Stack<Puppet> stack))
            {
                stack = new Stack<Puppet>();
                _puppetPool[poolKey] = stack;
            }
            if (stack.Count < 32) stack.Push(p);
            else UnityEngine.Object.Destroy(p.Root);
        }

        private void SpawnExplosionVisual(GameObject explosionPrefab, Vector3 pos)
        {
            if (explosionPrefab == null || _holder == null) return;
            CleanVisualInfo info = InstantiateInactiveClean(explosionPrefab);
            if (info == null || info.Root == null) return;
            info.Root.name = "PCSR_ReplayGhostExplosion";
            info.Root.transform.SetParent(_holder.transform, true);
            info.Root.transform.position = pos;
            info.Root.SetActive(true);
            var fxPs = info.Root.GetComponentsInChildren<ParticleSystem>(true);
            foreach (ParticleSystem ps in fxPs)
                if (ps != null) { try { ps.Play(true); } catch { } }
            long nowMs = ReplayPlaybackService.Instance != null ? ReplayPlaybackService.Instance.ElapsedMs : 0L;
            _tempFx.Add(new TempVisualFx { Root = info.Root, ExpireAtMs = nowMs + 4000L, Particles = fxPs });
            ReplayPlaybackService svc = ReplayPlaybackService.Instance;
            if (svc != null) ReplayParticleRateSync.ApplyToNewParticles(fxPs, svc.CurrentSpeedValue, svc.Paused);
        }

        private void UpdateTempFx()
        {
            long nowMs = ReplayPlaybackService.Instance != null ? ReplayPlaybackService.Instance.ElapsedMs : 0L;
            for (int i = _tempFx.Count - 1; i >= 0; i--)
            {
                if (nowMs >= _tempFx[i].ExpireAtMs || _tempFx[i].Root == null)
                {
                    if (_tempFx[i].Root != null) UnityEngine.Object.Destroy(_tempFx[i].Root);
                    _tempFx.RemoveAt(i);
                }
            }
        }

        public void CollectActiveParticles(List<ParticleSystem> output)
        {
            if (output == null) return;
            foreach (KeyValuePair<int, Puppet> kv in _puppets)
            {
                Puppet p = kv.Value;
                if (p == null || p.Root == null || !p.Root.activeSelf) continue;
                for (int i = 0; i < p.Particles.Length; i++)
                    if (p.Particles[i] != null) output.Add(p.Particles[i]);
            }
            for (int i = 0; i < _tempFx.Count; i++)
            {
                TempVisualFx fx = _tempFx[i];
                if (fx == null || fx.Root == null || fx.Particles == null) continue;
                for (int j = 0; j < fx.Particles.Length; j++)
                    if (fx.Particles[j] != null) output.Add(fx.Particles[j]);
            }
        }

        // 不修改源 prefab 的激活态: 通过常驻 inactive staging 父物体让 Instantiate 出来的对象天然处于未激活层级, Awake 零执行
        private CleanVisualInfo InstantiateInactiveClean(GameObject prefab)
        {
            EnsureHolder();
            Transform parent = _staging != null ? _staging.transform : null;
            GameObject go = parent != null
                ? UnityEngine.Object.Instantiate(prefab, Vector3.zero, Quaternion.identity, parent)
                : UnityEngine.Object.Instantiate(prefab, Vector3.zero, Quaternion.identity);
            if (go == null) return null;
            go.SetActive(false);

            var info = new CleanVisualInfo { Root = go };
            try
            {
                Bodypart[] bps = go.GetComponentsInChildren<Bodypart>(true);
                for (int i = 0; i < bps.Length; i++)
                    if (bps[i] != null && bps[i].partType == BodypartType.Torso) { info.Torso = bps[i].transform; break; }

                GhostBall gb = go.GetComponent<GhostBall>();
                if (gb != null)
                {
                    info.Body = gb.body;
                    info.GbAura = gb.aura;
                    info.GbFlame = gb.flame;
                    info.GbFlameDie = gb.flameDie;
                    if (gb.explosionPrefab != null) info.ExplosionPrefab = gb.explosionPrefab;
                }
                if (info.ExplosionPrefab == null && _ghostBallPrefab != null)
                {
                    GhostBall gbP = _ghostBallPrefab.GetComponent<GhostBall>();
                    if (gbP != null) info.ExplosionPrefab = gbP.explosionPrefab;
                }

                MushroomZombie mz = go.GetComponent<MushroomZombie>();
                if (mz != null)
                {
                    info.Body = mz.transform;
                    if (mz.mushroomVisuals != null && mz.mushroomVisuals.Count > 0)
                    {
                        var mts = new List<Transform>(mz.mushroomVisuals.Count);
                        foreach (GameObject mgo in mz.mushroomVisuals)
                            if (mgo != null) mts.Add(mgo.transform);
                        info.MushroomVisuals = mts.ToArray();
                    }
                }

                MonoBehaviour[] scripts = go.GetComponentsInChildren<MonoBehaviour>(true);
                for (int i = scripts.Length - 1; i >= 0; i--)
                    if (scripts[i] != null) UnityEngine.Object.DestroyImmediate(scripts[i]);

                Component[] all = go.GetComponentsInChildren<Component>(true);
                for (int i = all.Length - 1; i >= 0; i--)
                {
                    Component c = all[i];
                    if (c == null) continue;
                    if (c is Transform || c is Renderer || c is MeshFilter || c is ParticleSystem || c is Animator || c is LODGroup || c is LineRenderer || c is ReplayAnimationEventSink) continue;
                    UnityEngine.Object.DestroyImmediate(c);
                }

                if (go.GetComponent<ReplayAnimationEventSink>() == null)
                    go.AddComponent<ReplayAnimationEventSink>();

                ParticleSystem[] ps = go.GetComponentsInChildren<ParticleSystem>(true);
                foreach (ParticleSystem p in ps)
                {
                    if (p == null) continue;
                    try
                    {
                        var main = p.main;
                        main.playOnAwake = false;
                        p.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                        p.Clear(true);
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("replay.hazard.clean"))
                    PcsrLog.LogWarning("[PeakCSR] 危险物视觉克隆清理异常: " + DiagOnce.Describe(ex, "replay.hazard.clean"));
            }
            if (info.Body == null) info.Body = go.transform;
            return info;
        }

        private void ResolvePrefabs()
        {
            if (_prefabsResolved) return;
            _prefabsResolved = true;
            _tornadoPrefab = FindPrefabAsset("Tornado", typeof(Tornado));

            if (GhostBallSpawner.Instance != null && GhostBallSpawner.Instance.ghostBallPrefab != null)
                _ghostBallPrefab = GhostBallSpawner.Instance.ghostBallPrefab.gameObject;
            if (_ghostBallPrefab == null) _ghostBallPrefab = FindPrefabAsset("GhostBall", typeof(GhostBall));

            // NPC 僵尸优先用 spawner 的干净 prefab 引用, 避免拿到场景中被隐藏的原生实例
            MushroomZombieSpawner[] sp = UnityEngine.Object.FindObjectsByType<MushroomZombieSpawner>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < sp.Length; i++)
            {
                if (sp[i] != null && sp[i].mushroomZombiePrefab != null && !sp[i].mushroomZombiePrefab.gameObject.scene.IsValid())
                {
                    _zombieNpcPrefab = sp[i].mushroomZombiePrefab.gameObject;
                    break;
                }
            }
            for (int i = 0; i < sp.Length && _zombieNpcPrefab == null; i++)
                if (sp[i] != null && sp[i].mushroomZombiePrefab != null) { _zombieNpcPrefab = sp[i].mushroomZombiePrefab.gameObject; break; }

            if (_zombieNpcPrefab == null) _zombieNpcPrefab = FindPrefabAsset("MushroomZombie", typeof(MushroomZombie));
            _zombiePlayerPrefab = FindPrefabAsset("MushroomZombie_Player", (Type)null);
            if (_zombiePlayerPrefab == null) _zombiePlayerPrefab = _zombieNpcPrefab;
        }

        private static GameObject FindPrefabAsset(string resourceName, Type componentType)
        {
            try
            {
                string[] paths = { resourceName, "0_Prefabs/" + resourceName, "Prefabs/" + resourceName };
                foreach (string path in paths)
                {
                    GameObject res = Resources.Load<GameObject>(path);
                    if (res != null) return res;
                }
            }
            catch { }

            // Photon DefaultPool.ResourceCache 在 PUN2 中是属性而非字段, 两种成员都要查
            try
            {
                object pool = PhotonNetwork.PrefabPool;
                if (pool != null)
                {
                    object cacheObj = null;
                    PropertyInfo pi = pool.GetType().GetProperty("ResourceCache", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (pi != null) cacheObj = pi.GetValue(pool);
                    if (cacheObj == null)
                    {
                        FieldInfo fi = pool.GetType().GetField("ResourceCache", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (fi != null) cacheObj = fi.GetValue(pool);
                    }
                    if (cacheObj is System.Collections.IDictionary dict)
                    {
                        if (dict.Contains(resourceName) && dict[resourceName] is GameObject go && go != null) return go;
                        foreach (System.Collections.DictionaryEntry de in dict)
                        {
                            if (de.Value is GameObject pgo && pgo != null && string.Equals(pgo.name, resourceName, StringComparison.Ordinal))
                                return pgo;
                        }
                    }
                }
            }
            catch { }

            if (componentType != null)
            {
                try
                {
                    UnityEngine.Object[] objs = UnityEngine.Object.FindObjectsByType(componentType, FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                    for (int i = 0; i < objs.Length; i++)
                    {
                        var mb = objs[i] as MonoBehaviour;
                        if (mb != null && mb.transform.position.y > -9000f) return mb.gameObject;
                    }
                }
                catch { }
            }
            return null;
        }

        private void EnsureHolder()
        {
            if (_holder != null) return;
            _holder = new GameObject("PCSR_ReplayHazards");
            UnityEngine.Object.DontDestroyOnLoad(_holder);

            if (_staging == null)
            {
                _staging = new GameObject("PCSR_ReplayHazardStaging");
                _staging.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(_staging);
            }
        }

        private void CleanupNativeSceneHazards()
        {
            _cleanedNative = true;
            try
            {
                ZombieManager zm = ZombieManager.Instance;
                // 仅当尚未备份过这个有效的 ZombieManager 时才备份, 防止覆盖原始 spawners 列表
                if (zm != null && _backedUpZm != zm)
                {
                    _backedUpZm = zm;
                    _zmWasEnabled = zm.enabled;
                    _zmSpawnersBackup.Clear();
                    _zmSpawnersBackup.AddRange(zm.spawners);
                }
                if (zm != null)
                {
                    zm.enabled = false;
                    zm.spawners.Clear();
                }
            }
            catch { }
            HideNativeZombies();
            SweepNativeTornadoAndGhostBallRenderers();
        }

        public void PeriodicCleanup(float nowUnscaled)
        {
            if (nowUnscaled >= _nextNativeZombieSweepAt)
            {
                _nextNativeZombieSweepAt = nowUnscaled + 1.5f;
                HideNativeZombies();
                SweepNativeTornadoAndGhostBallRenderers();
            }
            UpdateTempFx();
        }

        private void HideNativeZombies()
        {
            try
            {
                MushroomZombie[] native = UnityEngine.Object.FindObjectsByType<MushroomZombie>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                for (int i = 0; i < native.Length; i++)
                {
                    MushroomZombie z = native[i];
                    if (z == null) continue;
                    if (z.transform.root == _holder || z.gameObject.name.StartsWith("PCSR_ReplayHazard", StringComparison.Ordinal)) continue;

                    NativeZombieBackup backup = null;
                    for (int b = 0; b < _nativeZombiesBackup.Count; b++)
                        if (ReferenceEquals(_nativeZombiesBackup[b].Go, z.gameObject)) { backup = _nativeZombiesBackup[b]; break; }

                    if (backup == null)
                    {
                        Character ch0 = z.GetComponent<Character>();
                        Renderer[] rends = z.GetComponentsInChildren<Renderer>(true);
                        var forceOff = new bool[rends.Length];
                        for (int r = 0; r < rends.Length; r++) forceOff[r] = rends[r] != null && rends[r].forceRenderingOff;

                        MonoBehaviour rag = null;
                        if (ch0 != null)
                        {
                            foreach (MonoBehaviour mb in ch0.GetComponents<MonoBehaviour>())
                                if (mb != null && mb.GetType().Name == "CharacterRagdoll") { rag = mb; break; }
                        }
                        Rigidbody[] rigs = z.GetComponentsInChildren<Rigidbody>(true);
                        var kin = new bool[rigs.Length];
                        for (int r = 0; r < rigs.Length; r++) kin[r] = rigs[r] != null && rigs[r].isKinematic;

                        backup = new NativeZombieBackup
                        {
                            Go = z.gameObject,
                            OffsetApplied = Vector3.zero,
                            MbEnabled = z.enabled,
                            CharEnabled = ch0 != null && ch0.enabled,
                            Ragdoll = rag,
                            RagdollEnabled = rag != null && rag.enabled,
                            Rigs = rigs,
                            RigKinematic = kin,
                            Renderers = rends,
                            RendererForceOff = forceOff
                        };
                        _nativeZombiesBackup.Add(backup);
                    }

                    if (backup.OffsetApplied.sqrMagnitude > 1f) continue;

                    foreach (Renderer r in backup.Renderers)
                        if (r != null) r.forceRenderingOff = true;
                    z.enabled = false;
                    Character ch = z.GetComponent<Character>();
                    if (ch != null) ch.enabled = false;
                    if (backup.Ragdoll != null) backup.Ragdoll.enabled = false;

                    Vector3 shift = new Vector3(0f, -10000f, 0f);
                    for (int r = 0; r < backup.Rigs.Length; r++)
                    {
                        Rigidbody rig = backup.Rigs[r];
                        if (rig == null) continue;
                        rig.isKinematic = true;
                        rig.position += shift;
                    }
                    z.transform.position += shift;
                    backup.OffsetApplied = shift;
                }
            }
            catch { }
        }

        private void SweepNativeTornadoAndGhostBallRenderers()
        {
            try
            {
                Tornado[] ts = UnityEngine.Object.FindObjectsByType<Tornado>(FindObjectsSortMode.None);
                for (int i = 0; i < ts.Length; i++) HideNativeRenderersOf(ts[i] != null ? ts[i].gameObject : null);
                GhostBall[] gbs = UnityEngine.Object.FindObjectsByType<GhostBall>(FindObjectsSortMode.None);
                for (int i = 0; i < gbs.Length; i++) HideNativeRenderersOf(gbs[i] != null ? gbs[i].gameObject : null);
            }
            catch { }
        }

        private void HideNativeRenderersOf(GameObject go)
        {
            if (go == null || go.transform.root == _holder) return;
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null || r.forceRenderingOff) continue;
                _hiddenNativeRenderers.Add(new KeyValuePair<Renderer, bool>(r, r.forceRenderingOff));
                r.forceRenderingOff = true;
            }
        }

        private void RestoreNativeSceneState()
        {
            try
            {
                if (_backedUpZm != null)
                {
                    _backedUpZm.spawners.Clear();
                    _backedUpZm.spawners.AddRange(_zmSpawnersBackup);
                    _backedUpZm.enabled = _zmWasEnabled;
                }
            }
            catch { }
            _backedUpZm = null;
            _zmSpawnersBackup.Clear();

            for (int i = 0; i < _nativeZombiesBackup.Count; i++)
            {
                NativeZombieBackup b = _nativeZombiesBackup[i];
                if (b.Go == null || b.OffsetApplied.sqrMagnitude < 1f) continue;
                try
                {
                    Vector3 back = -b.OffsetApplied;
                    b.Go.transform.position += back;
                    for (int r = 0; r < b.Rigs.Length; r++)
                    {
                        Rigidbody rig = b.Rigs[r];
                        if (rig == null) continue;
                        rig.position += back;
                        rig.isKinematic = b.RigKinematic[r];
                    }
                    var z = b.Go.GetComponent<MushroomZombie>();
                    if (z != null) z.enabled = b.MbEnabled;
                    var ch = b.Go.GetComponent<Character>();
                    if (ch != null) ch.enabled = b.CharEnabled;
                    if (b.Ragdoll != null) b.Ragdoll.enabled = b.RagdollEnabled;
                    for (int r = 0; r < b.Renderers.Length; r++)
                        if (b.Renderers[r] != null) b.Renderers[r].forceRenderingOff = b.RendererForceOff[r];
                }
                catch { }
            }
            _nativeZombiesBackup.Clear();

            for (int i = 0; i < _hiddenNativeRenderers.Count; i++)
                if (_hiddenNativeRenderers[i].Key != null) _hiddenNativeRenderers[i].Key.forceRenderingOff = _hiddenNativeRenderers[i].Value;
            _hiddenNativeRenderers.Clear();
        }

        private void ClearPuppetsAndTempFx()
        {
            foreach (KeyValuePair<int, Puppet> kv in _puppets)
                if (kv.Value != null && kv.Value.Root != null) UnityEngine.Object.Destroy(kv.Value.Root);
            _puppets.Clear();
            foreach (KeyValuePair<int, Stack<Puppet>> poolKv in _puppetPool)
                foreach (Puppet p in poolKv.Value)
                    if (p != null && p.Root != null) UnityEngine.Object.Destroy(p.Root);
            _puppetPool.Clear();
            for (int i = 0; i < _tempFx.Count; i++)
                if (_tempFx[i].Root != null) UnityEngine.Object.Destroy(_tempFx[i].Root);
            _tempFx.Clear();
            _mergedSamples.Clear();
        }

        public void ClearAll()
        {
            if (_sceneHooked)
            {
                SceneManager.sceneLoaded -= OnSceneLoaded;
                _sceneHooked = false;
            }
            ClearPuppetsAndTempFx();
            if (_holder != null)
            {
                UnityEngine.Object.Destroy(_holder);
                _holder = null;
            }
            if (_staging != null)
            {
                UnityEngine.Object.Destroy(_staging);
                _staging = null;
            }
            RestoreNativeSceneState();
            _cleanedNative = false;
            _prefabsResolved = false;
        }
    }

    // 吸收剥离玩法脚本后动画片段遗留的事件调用, 避免 Unity 反复打印缺失方法警告
    public sealed class ReplayAnimationEventSink : MonoBehaviour
    {
        public void PlayAura() { }
        public void StopAura() { }
        public void Explode() { }
    }

    // ---- 回放天气/危险物 Harmony 补丁 (非回放期间一律原样放行) ----

    [HarmonyPatch(typeof(WeatherSync), "DriveZone")]
    [HarmonyPriority(Priority.First)]
    public static class PcsrReplayDriveZonePatch
    {
        public static bool Prefix(WindChillZone zone, ref bool __result)
        {
            if (!ReplayPlaybackService.Active) return true;
            __result = ReplayWeatherVisualDriver.DriveZoneLocal(zone);
            return false;
        }
    }

    [HarmonyPatch(typeof(WeatherSync), "DriveSpawner")]
    public static class PcsrReplayTornadoSpawnerBlockPatch
    {
        public static bool Prefix(ref bool __result)
        {
            if (!ReplayPlaybackService.Active) return true;
            __result = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(WeatherSync), "DriveTargets")]
    public static class PcsrReplayTornadoTargetsBlockPatch
    {
        public static bool Prefix(ref bool __result)
        {
            if (!ReplayPlaybackService.Active) return true;
            __result = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(WindChillZone), "Update")]
    public static class PcsrReplayWindZoneUpdatePatch
    {
        public static void Postfix(WindChillZone __instance)
        {
            if (ReplayPlaybackService.Active) ReplayWeatherVisualDriver.HandleWindZoneUpdated(__instance);
        }
    }

    [HarmonyPatch(typeof(WindHeightEffect), "Update")]
    public static class PcsrReplayWindHeightEffectPatch
    {
        public static void Postfix(WindHeightEffect __instance)
        {
            if (ReplayPlaybackService.Active) ReplayWeatherVisualDriver.HandleWindHeightEffect(__instance);
        }
    }

    [HarmonyPatch(typeof(WindChillZone), "FixedUpdate")]
    public static class PcsrReplayWindZoneFixedPatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }

    [HarmonyPatch(typeof(WindChillZone), "ApplyStatus")]
    public static class PcsrReplayWindZoneApplyStatusPatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }

    [HarmonyPatch(typeof(StormVisual), "LateUpdate")]
    [HarmonyPriority(Priority.First)]
    public static class PcsrReplayStormVisualPatch
    {
        public static bool Prefix(StormVisual __instance) => ReplayWeatherVisualDriver.HandleStormVisualLateUpdate(__instance);
    }

    [HarmonyPatch(typeof(ParticleCuller), "Scan")]
    public static class PcsrReplayParticleCullerPatch
    {
        public static bool Prefix(ParticleCuller __instance)
        {
            if (!ReplayPlaybackService.Active) return true;
            try
            {
                if (__instance == null || __instance.systems == null) return true;
                Vector3 focus = Camera.main != null ? Camera.main.transform.position : Vector3.zero;
                if (ReplayPlaybackService.Instance != null && ReplayPlaybackService.Instance.TryGetWeatherFocusPosition(out Vector3 f)) focus = f;
                bool near = Vector3.Distance(focus, __instance.transform.position) < __instance.cullDistance;
                for (int i = 0; i < __instance.systems.Length; i++)
                {
                    ParticleSystem ps = __instance.systems[i];
                    if (ps == null) continue;
                    if (near && !ps.isPlaying) ps.Play();
                    else if (!near && ps.isPlaying && !ps.isPaused) ps.Stop();
                }
                return false;
            }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(GhostBallSpawner), "Update")]
    public static class PcsrReplayGhostBallSpawnerBlockPatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }

    [HarmonyPatch(typeof(ZombieManager), "Update")]
    public static class PcsrReplayZombieManagerBlockPatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }

    [HarmonyPatch(typeof(Tornado), "Update")]
    public static class PcsrReplayTornadoNativeUpdatePatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }

    [HarmonyPatch(typeof(Tornado), "FixedUpdate")]
    public static class PcsrReplayTornadoNativeFixedPatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }

    [HarmonyPatch(typeof(GhostBall), "Update")]
    public static class PcsrReplayGhostBallNativeUpdatePatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }

    [HarmonyPatch(typeof(GhostBall), "FixedUpdate")]
    public static class PcsrReplayGhostBallNativeFixedPatch
    {
        public static bool Prefix() => !ReplayPlaybackService.Active;
    }
}
