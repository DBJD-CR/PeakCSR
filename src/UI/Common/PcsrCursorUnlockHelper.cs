using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PeakCSR
{
    // PCSR 非 MenuWindow 弹窗(战报/回放库等)的光标接管辅助:
    // 1) 记录正在显示的 PCSR 弹窗数量, 通知 GameCursorKeepAlivePatch 在 CursorHandler 之后保持光标自由
    // 2) 弹窗打开期间置 ModalGuard.Opened(), 防止 RANKED 观战/热键把 ESC 或鼠标吃掉
    internal static class PcsrCursorUnlockHelper
    {
        private static int _activeWindows;
        public static int ActiveWindows => _activeWindows;

        // 只有主菜单原生光标已经自由无需接管; 机场大厅(Airport)、关卡、回放与观战场景都需要主动解锁并保持
        public static bool NeedsInSceneCursorSupport()
        {
            try
            {
                if (ReplayPlaybackService.Active) return true;
                string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                if (string.IsNullOrEmpty(scene)) return true;
                return !LiveChatChannelController.IsMainMenuSceneName(scene);
            }
            catch { return true; }
        }

        private static PropertyInfo _windowCursorProp;
        public static void SetNativeWindowCursorFlag(bool value)
        {
            try
            {
                if (GUIManager.instance == null) return;
                if (_windowCursorProp == null)
                    _windowCursorProp = typeof(GUIManager).GetProperty("windowShowingCursor",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (_windowCursorProp != null) _windowCursorProp.SetValue(GUIManager.instance, value, null);
            }
            catch { }
        }

        public static void Acquire()
        {
            _activeWindows++;
            SetNativeWindowCursorFlag(true);
            Unlock();
        }

        public static void Release()
        {
            if (_activeWindows > 0) _activeWindows--;
            if (_activeWindows == 0) SetNativeWindowCursorFlag(false);
        }

        public static void Unlock()
        {
            SetNativeWindowCursorFlag(true);
            KeepUnlocked();
        }

        public static void KeepUnlocked()
        {
            try
            {
                if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
                if (!Cursor.visible) Cursor.visible = true;
            }
            catch { }
        }

        public static void RestoreAfterClose()
        {
            Release();
            try
            {
                if (_activeWindows > 0) return;
                if (HandbookView.IsAnyOpen || PeakCsrPrompt.IsOpen || InboxView.IsAnyOpen) return;
                if (PcsrMenuWindow.Instance != null && PcsrMenuWindow.Instance.IsOpen) return;
                if (GUIManager.InPauseMenu || MenuWindow.AllActiveWindows.Count > 0) return;
                if (ReplayPlaybackService.Active)
                {
                    // 回放播放中恢复由回放引擎自己决定的自由光标
                    KeepUnlocked();
                    return;
                }
                string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                if (LiveChatChannelController.IsMainMenuSceneName(scene)) return;
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
            catch { }
        }
    }

    // CursorHandler 每帧把非 windowShowingCursor 状态锁回鼠标, 这里在 Screen 级光标写入之后保持弹窗期间光标可见
    public sealed class PcsrCursorKeepAliveDriver : MonoBehaviour
    {
        private void LateUpdate()
        {
            if (PcsrCursorUnlockHelper.ActiveWindows <= 0) return;
            PcsrCursorUnlockHelper.KeepUnlocked();
        }

        private static PcsrCursorKeepAliveDriver _instance;

        public static void EnsureCreated()
        {
            if (_instance != null) return;
            GameObject go = new GameObject("PeakCSR_CursorKeepAliveDriver");
            UnityEngine.Object.DontDestroyOnLoad(go);
            _instance = go.AddComponent<PcsrCursorKeepAliveDriver>();
        }
    }
}
