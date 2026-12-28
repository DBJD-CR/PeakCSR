using System;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Ui;
using UnityEngine;

namespace PeakCSR
{
    // 观战态聊天打字时的 ESC / 热键捕获:
    // RANKED 的 SpectatorService.Update 在非 ModalGuard.AnyOpen 时会直接把 ESC 解释成打开排名卡 (CustomRunModal.OpenRace),
    // 而聊天框的 _swallowPauseUntilFrame 只保护本体的暂停菜单, 管不到 RANKED 观战榜。
    internal static class ChatInputEscapeCapture
    {
        private const int GuardFrames = 6;

        private static int _guardUntilFrame = -1;
        private static bool _wasTyping;
        public static bool InternalOpenAllowed;

        public static void SuppressNextEscape()
        {
            _guardUntilFrame = Time.frameCount + GuardFrames;
        }

        public static bool IsActive
        {
            get
            {
                bool typing = LiveChatOverlay.TypingActive;
                if (typing) _guardUntilFrame = Time.frameCount + GuardFrames;
                if (_wasTyping && !typing) _guardUntilFrame = Time.frameCount + GuardFrames;
                _wasTyping = typing;
                return typing || Time.frameCount <= _guardUntilFrame;
            }
        }

        public static void ClearPauseFlag()
        {
            try
            {
                Character c = Character.localCharacter;
                if (c != null && c.input != null) c.input.pauseWasPressed = false;
            }
            catch { }
        }
    }

    // 打字态保持 SpectatorService.Update 继续驱动相机附着, 只清理 pause 标志;
    // Tab / F / OpenRace 穿透与鼠标转向分别在下方按键补丁和跟随补丁里单独拦截
    [HarmonyPatch(typeof(SpectatorService), "Update")]
    [HarmonyPriority(Priority.First)]
    public static class SpectatorChatTypingCapturePatch
    {
        public static void Prefix()
        {
            try
            {
                if (ChatInputEscapeCapture.IsActive) ChatInputEscapeCapture.ClearPauseFlag();
            }
            catch { }
        }
    }

    // 打字态或保护窗内禁止 F 切换附着穿透 (Tab 切人守卫见 LiveChatChannelController)
    [HarmonyPatch(typeof(SpectatorService), "ToggleAttach")]
    public static class SpectatorToggleAttachTypingGuardPatch
    {
        public static bool Prefix()
        {
            return !ChatInputEscapeCapture.IsActive;
        }
    }

    // 兜底: 保护窗内即使被其它调用栈触发 OpenRace (仅放行模组自身显式调用), 也不弹出排名卡
    [HarmonyPatch(typeof(CustomRunModal), "OpenRace")]
    public static class CustomRunOpenRaceChatGuardPatch
    {
        public static bool Prefix()
        {
            try
            {
                if (ChatInputEscapeCapture.InternalOpenAllowed) return true;
                if (ChatInputEscapeCapture.IsActive) return false;
                return true;
            }
            catch { return true; }
        }
    }

    // 本体暂停菜单兜底: 保护窗内吞掉 pauseWasPressed, 防止 ESC 同时唤起原生暂停菜单
    [HarmonyPatch(typeof(GUIManager), "UpdatePaused")]
    public static class PauseMenuChatEscapeGuardPatch
    {
        public static bool Prefix()
        {
            try
            {
                if (!ChatInputEscapeCapture.IsActive) return true;
                ChatInputEscapeCapture.ClearPauseFlag();
                return false;
            }
            catch { return true; }
        }
    }
}
