using System;
using System.Collections.Generic;
using UnityEngine;

namespace PeakCSR
{
    // 回放粒子倍速/暂停同步:
    // - 倍速通过 main.simulationSpeed 实现, 让 Unity 自己按正确速度推进 (不再用 Simulate 叠加造成 1+rate 双重推进)
    // - 暂停时对 StormVisual 与危险物粒子持续兜底 Pause, 防止 LateUpdate 或新建克隆体把粒子重新播放
    internal static class ReplayParticleRateSync
    {
        private static float _nextScanAt;
        private static ParticleSystem[] _stormPs = new ParticleSystem[0];
        private static ParticleSystem[] _hazardPs = new ParticleSystem[0];
        private static float _lastAppliedHazardRate = 1f;
        // 只恢复由本模块主动暂停的粒子, 防止把已停止/一次性爆发的粒子重新 Play 出来
        private static readonly HashSet<ParticleSystem> _pausedByUs = new HashSet<ParticleSystem>();

        public static void Reset()
        {
            _nextScanAt = 0f;
            _stormPs = new ParticleSystem[0];
            _hazardPs = new ParticleSystem[0];
            _lastAppliedHazardRate = 1f;
            _pausedByUs.Clear();
        }

        public static void ForceResync(long targetMs)
        {
            _pausedByUs.Clear();
            RefreshCache();
            ReplayPlaybackService svc = ReplayPlaybackService.Instance;
            if (svc != null) Apply(svc.CurrentSpeedValue, svc.Paused);
        }

        public static void Apply(float playbackRate, bool paused)
        {
            try
            {
                if (Time.unscaledTime >= _nextScanAt)
                {
                    _nextScanAt = Time.unscaledTime + 0.5f;
                    RefreshCache();
                }
                ApplyCurrentState(playbackRate, paused);
            }
            catch { }
        }

        private static void PauseTracked(ParticleSystem ps)
        {
            if (ps.isPlaying && !ps.isPaused)
            {
                _pausedByUs.Add(ps);
                ps.Pause();
            }
        }

        private static void ResumeTracked(ParticleSystem ps)
        {
            if (ps != null && _pausedByUs.Contains(ps))
            {
                _pausedByUs.Remove(ps);
                if (ps.isPaused && ps.gameObject.activeInHierarchy) ps.Play();
            }
        }

        private static void ApplyCurrentState(float playbackRate, bool paused)
        {
            for (int i = 0; i < _stormPs.Length; i++)
            {
                ParticleSystem ps = _stormPs[i];
                if (ps == null) continue;
                if (paused) PauseTracked(ps);
                else
                {
                    // StormVisual 在风停时会 Stop() (解除 paused), 只有仍处于 paused 且由我们暂停的粒子才恢复
                    ResumeTracked(ps);
                }
            }

            float speed = Mathf.Clamp(playbackRate, 0.01f, 4f);
            bool rateChanged = Mathf.Abs(speed - _lastAppliedHazardRate) > 0.001f;
            if (rateChanged) _lastAppliedHazardRate = speed;

            for (int i = 0; i < _hazardPs.Length; i++)
            {
                ParticleSystem ps = _hazardPs[i];
                if (ps == null) continue;
                if (rateChanged)
                {
                    var main = ps.main;
                    main.simulationSpeed = speed;
                }
                if (paused) PauseTracked(ps);
                else ResumeTracked(ps);
            }

            if (!paused && _pausedByUs.Count > 0)
            {
                // 清理缓存失效或未在本轮覆盖的条目, 防止 HashSet 无限增长
                _cleanupScratch.Clear();
                foreach (ParticleSystem ps in _pausedByUs)
                    if (ps == null || ps.isPaused == false) _cleanupScratch.Add(ps);
                for (int i = 0; i < _cleanupScratch.Count; i++) _pausedByUs.Remove(_cleanupScratch[i]);
                _cleanupScratch.Clear();
            }
        }

        private static readonly List<ParticleSystem> _cleanupScratch = new List<ParticleSystem>();

        // 新建/复用克隆体时立即同步其粒子的倍率与暂停状态, 不必等 0.5s 缓存刷新
        public static void ApplyToNewParticles(ParticleSystem[] particles, float playbackRate, bool paused)
        {
            if (particles == null) return;
            float speed = Mathf.Clamp(playbackRate, 0.01f, 4f);
            for (int i = 0; i < particles.Length; i++)
            {
                ParticleSystem ps = particles[i];
                if (ps == null) continue;
                try
                {
                    var main = ps.main;
                    main.simulationSpeed = speed;
                    if (paused) PauseTracked(ps);
                }
                catch { }
            }
        }

        private static void RefreshCache()
        {
            try
            {
                var stormList = new List<ParticleSystem>(16);
                StormVisual[] storms = UnityEngine.Object.FindObjectsByType<StormVisual>(FindObjectsSortMode.None);
                for (int i = 0; i < storms.Length; i++)
                {
                    if (storms[i] == null || storms[i].part == null) continue;
                    for (int j = 0; j < storms[i].part.Length; j++)
                        if (storms[i].part[j] != null && !stormList.Contains(storms[i].part[j])) stormList.Add(storms[i].part[j]);
                }

                var hazardList = new List<ParticleSystem>(64);
                ReplayHazardEntityDriver driver = ReplayPlaybackService.Instance != null ? ReplayPlaybackService.Instance.HazardDriver : null;
                if (driver != null)
                {
                    driver.CollectActiveParticles(hazardList);
                }
                _stormPs = stormList.ToArray();
                _hazardPs = hazardList.ToArray();
                // 新收集到的粒子必须立即对齐一次 simulationSpeed
                for (int i = 0; i < _hazardPs.Length; i++)
                {
                    if (_hazardPs[i] != null)
                    {
                        var main = _hazardPs[i].main;
                        main.simulationSpeed = Mathf.Max(0f, _lastAppliedHazardRate < 0f ? 1f : _lastAppliedHazardRate);
                    }
                }
            }
            catch { }
        }
    }
}
