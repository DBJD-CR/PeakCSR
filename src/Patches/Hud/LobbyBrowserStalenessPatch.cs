using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RankedPeak.Localization;
using RankedPeak.Services;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;

namespace PeakCSR
{
    // 观战/加入列表旧房间码体验优化:
    //   - 原版 RaceLobbyBrowser 在重新拉取期间仍保留并展示上一次 _entries 旧行, 且点击行内观战直接取旧 InviteCode;
    //     同一对选手解散重开后新房码变了, 玩家点旧行会收到 race_not_found, 得再点一次等轮询刷新才拿到新房码
    //   - 这里在进入 JoinEntry 列表时立即清空旧行并显示加载态, 遇到 race_not_found 时立即触发重拉, 不再等 5s 轮询
    public static class LobbyBrowserStaleness
    {
        private static FieldInfo _browserField;
        private static FieldInfo _browserVisibleField;
        private static FieldInfo _nextFetchField;
        private static FieldInfo _loadedField;
        private static FieldInfo _errorField;
        private static FieldInfo _entriesField;
        private static MethodInfo _browserRenderMethod;
        private static bool _resolved;

        private static float _nextAutoResetAt;

        public static void ResetBrowserLoading(CustomRunModal modal, bool force = true)
        {
            if (modal == null || !Resolve()) return;
            if (!force)
            {
                float now = UnityEngine.Time.unscaledTime;
                if (now < _nextAutoResetAt) return;
                _nextAutoResetAt = now + 2.5f;
            }
            object browser = _browserField.GetValue(modal);
            if (browser == null) return;

            // 置回未加载态并立即 Render: 隐藏全部旧行(row.Entry 清空), 显示 browse.loading 与隐藏旧计数
            var entries = _entriesField.GetValue(browser) as List<RaceLobbyEntry>;
            if (entries != null) entries.Clear();
            _loadedField.SetValue(browser, false);
            _errorField.SetValue(browser, null);
            _browserRenderMethod.Invoke(browser, null);

            if (_nextFetchField != null) _nextFetchField.SetValue(modal, 0f);
        }

        public static bool IsModalBrowserVisible(CustomRunModal modal)
        {
            if (modal == null || !Resolve() || _browserVisibleField == null) return false;
            return (bool)_browserVisibleField.GetValue(modal);
        }

        public static bool IsRaceNotFound(string err)
        {
            if (string.IsNullOrEmpty(err)) return false;
            try
            {
                if (err.IndexOf("race_not_found", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                string localized = Loc.T("run.err.race_not_found");
                if (!string.IsNullOrEmpty(localized)
                    && err.IndexOf(localized, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                return err.IndexOf("no race with this code", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch
            {
                return err.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        private static bool Resolve()
        {
            if (_resolved) return _browserField != null;
            _resolved = true;
            try
            {
                Type t = typeof(CustomRunModal);
                _browserField = t.GetField("_browser", BindingFlags.Instance | BindingFlags.NonPublic);
                _browserVisibleField = t.GetField("_browserVisible", BindingFlags.Instance | BindingFlags.NonPublic);
                _nextFetchField = t.GetField("_nextLobbyFetch", BindingFlags.Instance | BindingFlags.NonPublic);

                Type bt = typeof(RaceLobbyBrowser);
                _loadedField = bt.GetField("_loaded", BindingFlags.Instance | BindingFlags.NonPublic);
                _errorField = bt.GetField("_error", BindingFlags.Instance | BindingFlags.NonPublic);
                _entriesField = bt.GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic);
                _browserRenderMethod = bt.GetMethod("Render", BindingFlags.Instance | BindingFlags.NonPublic);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 大厅列表防陈旧初始化失败: " + ex.Message);
            }
            return _browserField != null && _browserVisibleField != null
                && _loadedField != null && _errorField != null
                && _entriesField != null && _browserRenderMethod != null;
        }
    }

    // 切入 JoinEntry 列表视图(含 PCSR「观战其他对局」一键打开)时立即清掉旧快照, 首屏只展示本次实时拉取结果
    [HarmonyPatch(typeof(CustomRunModal), "RefreshDisplay")]
    public static class LobbyBrowserFreshOnEnterPatch
    {
        private static FieldInfo _visibleField;

        public static void Prefix(CustomRunModal __instance, out bool __state)
        {
            __state = false;
            try
            {
                if (__instance == null) return;
                if (_visibleField == null)
                    _visibleField = typeof(CustomRunModal).GetField("_browserVisible", BindingFlags.Instance | BindingFlags.NonPublic);
                if (_visibleField != null) __state = (bool)_visibleField.GetValue(__instance);
            }
            catch { }
        }

        public static void Postfix(CustomRunModal __instance, bool __state)
        {
            try
            {
                if (__instance == null || __state) return;
                if (RaceService.Instance != null && RaceService.Instance.CurrentRace != null) return;
                if (!LobbyBrowserStaleness.IsModalBrowserVisible(__instance)) return;
                // RefreshDisplay 内部在 false->true 时已把 _nextLobbyFetch 归零, 这里清空旧行后下一帧即发起拉取
                LobbyBrowserStaleness.ResetBrowserLoading(__instance, true);
            }
            catch { }
        }
    }

    // 优先级须高于 RankedSpectateRoutePatch(默认400): 先包装 onError, 路由拦截重放时才能把包装版回调传下去
    [HarmonyPatch(typeof(RaceService), "SpectateRace")]
    [HarmonyPriority(Priority.High)]
    public static class SpectateStaleRoomAutoRefreshPatch
    {
        public static void Prefix(ref Action<string> onError)
        {
            try
            {
                Action<string> original = onError;
                onError = delegate (string err)
                {
                    try { original?.Invoke(err); } catch { }
                    LobbyBrowserStalenessRetry.ScheduleIfRoomMissing(err);
                };
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(RaceService), "JoinRace")]
    [HarmonyPriority(Priority.High)]
    public static class JoinStaleRoomAutoRefreshPatch
    {
        public static void Prefix(ref Action<string> onError)
        {
            try
            {
                Action<string> original = onError;
                onError = delegate (string err)
                {
                    try { original?.Invoke(err); } catch { }
                    LobbyBrowserStalenessRetry.ScheduleIfRoomMissing(err);
                };
            }
            catch { }
        }
    }

    public static class LobbyBrowserStalenessRetry
    {
        private static FieldInfo _raceInstanceField;

        public static void ScheduleIfRoomMissing(string err)
        {
            try
            {
                if (!LobbyBrowserStaleness.IsRaceNotFound(err)) return;
                if (_raceInstanceField == null)
                    _raceInstanceField = typeof(CustomRunModal).GetField("_raceInstance", BindingFlags.Static | BindingFlags.NonPublic);
                CustomRunModal modal = _raceInstanceField != null ? _raceInstanceField.GetValue(null) as CustomRunModal : null;
                if (modal == null || !modal.isOpen) return;
                if (RaceService.Instance != null && RaceService.Instance.CurrentRace != null) return;
                if (!LobbyBrowserStaleness.IsModalBrowserVisible(modal)) return;

                // 立即清掉失效行并归零拉取计时, 下一帧重新拉最新大厅列表(含重开后的新房码); 带 2.5s 冷却防连点风暴
                LobbyBrowserStaleness.ResetBrowserLoading(modal, false);
            }
            catch { }
        }
    }
}
