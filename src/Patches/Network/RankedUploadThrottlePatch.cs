using System;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 自建中转秒回 200 时, RANKED 的待上传队列会在几秒内连续清空;
    // 每成功一条都会完整序列化并同步写盘 pending_uploads.json + 请求一次评分,
    // 积压(实测 244 条)时会每隔零点几秒卡一下主线程。
    // 这里只做节流: 进度不会丢(内存队列是权威, 晚 2.5s 落盘), 退出时强制补写。
    public static class RankedUploadThrottle
    {
        private const float SaveMinIntervalSeconds = 2.5f;
        private const float RatingCooldownSeconds = 10f;

        private static float _lastSaveAt = -999f;
        private static bool _saveDirty;
        private static bool _forceSave;
        private static float _lastRatingAt = -999f;
        private static bool _ratingPending;

        internal static bool AllowSave()
        {
            if (_forceSave)
            {
                _forceSave = false;
                return true;
            }
            float now = Time.realtimeSinceStartup;
            if (now - _lastSaveAt < SaveMinIntervalSeconds)
            {
                _saveDirty = true;
                return false;
            }
            _lastSaveAt = now;
            _saveDirty = false;
            return true;
        }

        // 冷却期内的刷新请求不丢弃, 记下待补; 冷却到点由 Tick 补一次
        internal static bool AllowRating()
        {
            float now = Time.realtimeSinceStartup;
            if (now - _lastRatingAt < RatingCooldownSeconds)
            {
                _ratingPending = true;
                return false;
            }
            _lastRatingAt = now;
            _ratingPending = false;
            return true;
        }

        private static float _nextTickAt = -1f;

        public static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextTickAt) return;
            _nextTickAt = now + 0.5f;
            if (_saveDirty && now - _lastSaveAt >= SaveMinIntervalSeconds)
            {
                RunUploadService svc = RunUploadService.Instance;
                if (svc != null)
                {
                    _saveDirty = false;
                    _lastSaveAt = now;
                    _forceSave = true;
                    try
                    {
                        MethodInfo m = typeof(RunUploadService).GetMethod("SaveQueue",
                            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        if (m != null) m.Invoke(svc, null);
                    }
                    catch
                    {
                        _forceSave = false;
                    }
                }
            }

            if (_ratingPending && now - _lastRatingAt >= RatingCooldownSeconds)
            {
                _ratingPending = false;
                try
                {
                    RatingService svc = RatingService.Instance;
                    if (svc != null)
                    {
                        // 先把冷却清掉, 让这次补刷能穿过 Prefix 的节流
                        _lastRatingAt = -999f;
                        svc.RefreshRating();
                    }
                }
                catch
                {
                }
            }
        }

        public static void FlushOnQuit()
        {
            if (!_saveDirty) return;
            RunUploadService svc = RunUploadService.Instance;
            if (svc == null) return;
            _saveDirty = false;
            _forceSave = true;
            try
            {
                MethodInfo m = typeof(RunUploadService).GetMethod("SaveQueue",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (m != null) m.Invoke(svc, null);
            }
            catch
            {
                _forceSave = false;
            }
        }
    }

    // 队列成功上传一条就会写一次完整 JSON; 积压清空时连续触发, 限流到 2.5s 一次
    [HarmonyPatch(typeof(RunUploadService), "SaveQueue")]
    public static class RankedUploadSaveQueueThrottlePatch
    {
        public static bool Prefix()
        {
            try { return RankedUploadThrottle.AllowSave(); }
            catch { return true; }
        }
    }

    // 每条上传成功都会触发 RatingService.RefreshRating(); 连续清空 244 条时会空刷几百次
    [HarmonyPatch(typeof(RatingService), "RefreshRating")]
    public static class RankedRatingRefreshThrottlePatch
    {
        public static bool Prefix()
        {
            try { return RankedUploadThrottle.AllowRating(); }
            catch { return true; }
        }
    }
}
