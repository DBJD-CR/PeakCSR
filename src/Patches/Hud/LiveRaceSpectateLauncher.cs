using System;
using System.Reflection;
using RankedPeak.Services;
using RankedPeak.Ui;

namespace PeakCSR
{
    // 排位中心「观战其他对局」: 一步打开 RANKED 实时竞速窗口并直达「加入 / 观战」页
    // CustomRunModal.OpenRace() 默认落在 RoleSelect, 这里反射改视图到 JoinEntry 并刷新
    public static class LiveRaceSpectateLauncher
    {
        private static FieldInfo _viewField;
        private static MethodInfo _refreshDisplay;
        private static FieldInfo _raceInstanceField;

        public static bool Open()
        {
            try
            {
                ChatInputEscapeCapture.InternalOpenAllowed = true;
                try { CustomRunModal.OpenRace(); }
                finally { ChatInputEscapeCapture.InternalOpenAllowed = false; }
                // 已在房间里时原版会显示当前房间面板, 不强改视图
                if (RaceService.Instance != null && RaceService.Instance.CurrentRace != null) return true;
                if (!Resolve()) return false;
                object modal = _raceInstanceField != null ? _raceInstanceField.GetValue(null) : null;
                if (modal == null) return false;
                object joinEntry;
                try { joinEntry = Enum.Parse(_viewField.FieldType, "JoinEntry", true); }
                catch { joinEntry = Enum.ToObject(_viewField.FieldType, 2); }
                _viewField.SetValue(modal, joinEntry);
                if (_refreshDisplay != null) _refreshDisplay.Invoke(modal, null);
                // 若刷新前已在 JoinEntry(_browserVisible 已是 true) 不触发自动清旧, 这里兜底再清一次并立即重拉
                LobbyBrowserStaleness.ResetBrowserLoading((CustomRunModal)modal);
                return true;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 打开实时竞速观战页失败: " + ex.Message);
                return false;
            }
        }

        private static bool Resolve()
        {
            if (_viewField != null && _refreshDisplay != null && _raceInstanceField != null) return true;
            try
            {
                Type t = typeof(CustomRunModal);
                if (_viewField == null) _viewField = t.GetField("_view", BindingFlags.Instance | BindingFlags.NonPublic);
                if (_refreshDisplay == null) _refreshDisplay = t.GetMethod("RefreshDisplay", BindingFlags.Instance | BindingFlags.NonPublic);
                if (_raceInstanceField == null) _raceInstanceField = t.GetField("_raceInstance", BindingFlags.Static | BindingFlags.NonPublic);
            }
            catch
            {
            }
            return _viewField != null && _refreshDisplay != null && _raceInstanceField != null;
        }
    }
}
