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

    // 打字态或刚 ESC 关闭聊天后的保护窗内, 冻结 RANKED 观战控制循环 (ESC 不再打开排名卡, Tab/F 不穿透, 鼠标不转视角)
    [HarmonyPatch(typeof(SpectatorService), "Update")]
    [HarmonyPriority(Priority.First)]
    public static class SpectatorChatTypingCapturePatch
    {
        public static bool Prefix()
        {
            try
            {
                if (!ChatInputEscapeCapture.IsActive) return true;
                ChatInputEscapeCapture.ClearPauseFlag();
                return false;
            }
            catch
            {
                return true;
            }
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
