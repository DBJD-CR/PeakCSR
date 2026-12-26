using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RankedPeak.Ui;
using TMPro;
using UnityEngine;

namespace PeakCSR
{
    // 让 RANKED 原生聊天打字框 (StringBuilder _composing) 支持光标位置编辑:
    // 左右方向键(可长按)、Home/End、Backspace/Delete 在光标处生效, 中文组合态显示在光标处
    [HarmonyPatch(typeof(LiveChatOverlay), "ReadTypedCharacters")]
    public static class LiveChatCursorReadPatch
    {
        private sealed class CursorState
        {
            public int Index = -1;
            public float LeftRepeatAt;
            public float RightRepeatAt;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiveChatOverlay, CursorState> States
            = new System.Runtime.CompilerServices.ConditionalWeakTable<LiveChatOverlay, CursorState>();

        private static FieldInfo _fComposing;
        private static FieldInfo _fWriting;
        private static FieldInfo _fWritingSinceFrame;
        private static FieldInfo _fCancelRequested;
        private static FieldInfo _fSwallowPauseUntil;
        private static FieldInfo _fLastComposition;
        private static FieldInfo _fInputLabel;
        private static FieldInfo _fInputFill;
        private static MethodInfo _mSubmit;
        private static MethodInfo _mStopWriting;
        private static bool _ready;

        private static void EnsureReflection()
        {
            if (_ready) return;
            Type t = typeof(LiveChatOverlay);
            const BindingFlags bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Static;
            _fComposing = t.GetField("_composing", bf);
            _fWriting = t.GetField("_writing", bf);
            _fWritingSinceFrame = t.GetField("_writingSinceFrame", bf);
            _fCancelRequested = t.GetField("_cancelRequested", bf | BindingFlags.Static);
            _fSwallowPauseUntil = t.GetField("_swallowPauseUntilFrame", bf | BindingFlags.Static);
            _fLastComposition = t.GetField("_lastComposition", bf);
            _fInputLabel = t.GetField("_inputLabel", bf);
            _fInputFill = t.GetField("_inputFill", bf);
            _mSubmit = t.GetMethod("Submit", bf);
            _mStopWriting = t.GetMethod("StopWriting", bf);
            _ready = _fComposing != null && _fWriting != null && _mSubmit != null && _mStopWriting != null;
        }

        public static void ResetCursor(LiveChatOverlay inst)
        {
            if (inst == null) return;
            CursorState cs;
            if (States.TryGetValue(inst, out cs)) cs.Index = -1;
        }

        public static bool Prefix(LiveChatOverlay __instance)
        {
            try
            {
                if (__instance == null || LiveChatOverlay.PreviewMode) return true;
                EnsureReflection();
                if (!_ready) return true;
                if (!(bool)_fWriting.GetValue(__instance)) return true;

                // 外部 TMP 输入框聚焦或 PCSR 弹窗打开时走原有守卫退出打字态
                if (!LiveChatChannelController.HandleReadTypedCharactersPrefix(__instance))
                    return false;

                int sinceFrame = (int)_fWritingSinceFrame.GetValue(__instance);
                CursorState cs = States.GetOrCreateValue(__instance);

                StringBuilder sb = (StringBuilder)_fComposing.GetValue(__instance);
                if (sb == null) return false;

                if (_fCancelRequested != null && (bool)_fCancelRequested.GetValue(null))
                {
                    StopInternal(__instance);
                    return false;
                }

                if (Time.frameCount == sinceFrame) return false;

                if (Input.GetKeyDown(KeyCode.Escape))
                {
                    if (_fSwallowPauseUntil != null) _fSwallowPauseUntil.SetValue(null, Time.frameCount + 2);
                    StopInternal(__instance);
                    return false;
                }

                if (cs.Index < 0 || cs.Index > sb.Length) cs.Index = sb.Length;

                bool compChanged = false;
                string comp = "";
                try { comp = Input.compositionString ?? ""; } catch { }
                string prevComp = _fLastComposition != null ? (string)_fLastComposition.GetValue(__instance) : "";
                compChanged = !string.Equals(comp, prevComp, StringComparison.Ordinal);
                if (_fLastComposition != null) _fLastComposition.SetValue(__instance, comp);

                // 方向键: 长按支持连发 (首次 0.35s 后每 0.06s 一次)
                float now = Time.realtimeSinceStartup;
                if (IsRepeatKeyDown(KeyCode.LeftArrow, ref cs.LeftRepeatAt, now))
                {
                    cs.Index = Mathf.Max(0, cs.Index - 1);
                }
                if (IsRepeatKeyDown(KeyCode.RightArrow, ref cs.RightRepeatAt, now))
                {
                    cs.Index = Mathf.Min(sb.Length, cs.Index + 1);
                }

                if (Input.GetKeyDown(KeyCode.Home)) cs.Index = 0;
                if (Input.GetKeyDown(KeyCode.End)) cs.Index = sb.Length;

                if (Input.GetKeyDown(KeyCode.Delete) && cs.Index < sb.Length)
                {
                    int charLen = CharLengthAt(sb, cs.Index);
                    sb.Remove(cs.Index, charLen);
                }

                string typed = Input.inputString ?? "";
                if (typed.Length > 0 && cs.Index == sb.Length)
                {
                    // 快捷路径: 光标本来就在末尾时与原版一致追加
                    for (int i = 0; i < typed.Length; i++)
                    {
                        char c = typed[i];
                        if (c == '\n' || c == '\r')
                        {
                            SubmitInternal(__instance);
                            return false;
                        }
                        if (c == '\b')
                        {
                            if (cs.Index > 0)
                            {
                                int cl = CharLengthBefore(sb, cs.Index);
                                sb.Remove(cs.Index - cl, cl);
                                cs.Index -= cl;
                            }
                        }
                        else if (c >= ' ' && c != '\u007f' && sb.Length < 200)
                        {
                            sb.Insert(cs.Index, c);
                            cs.Index++;
                        }
                    }
                    return false;
                }

                for (int i = 0; i < typed.Length; i++)
                {
                    char c = typed[i];
                    if (c == '\n' || c == '\r')
                    {
                        SubmitInternal(__instance);
                        return false;
                    }
                    if (c == '\b')
                    {
                        if (cs.Index > 0 && sb.Length > 0)
                        {
                            int cl = CharLengthBefore(sb, cs.Index);
                            sb.Remove(cs.Index - cl, cl);
                            cs.Index -= cl;
                        }
                    }
                    else if (c >= ' ' && c != '\u007f' && sb.Length < 200)
                    {
                        if (!compChanged || !string.IsNullOrEmpty(comp))
                        {
                            // IME 组合中忽略未上屏的零散字符, 由 Unity 上屏后再插入
                            sb.Insert(cs.Index, c);
                            cs.Index++;
                        }
                        else
                        {
                            sb.Insert(cs.Index, c);
                            cs.Index++;
                        }
                    }
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static bool IsRepeatKeyDown(KeyCode key, ref float nextAt, float now)
        {
            if (Input.GetKeyDown(key))
            {
                nextAt = now + 0.35f;
                return true;
            }
            if (Input.GetKey(key) && now >= nextAt)
            {
                nextAt = now + 0.06f;
                return true;
            }
            return false;
        }

        private static int CharLengthBefore(StringBuilder sb, int idx)
        {
            if (idx >= 2 && char.IsLowSurrogate(sb[idx - 1]) && char.IsHighSurrogate(sb[idx - 2])) return 2;
            return 1;
        }

        private static int CharLengthAt(StringBuilder sb, int idx)
        {
            if (idx + 1 < sb.Length && char.IsHighSurrogate(sb[idx]) && char.IsLowSurrogate(sb[idx + 1])) return 2;
            return 1;
        }

        private static void StopInternal(LiveChatOverlay inst)
        {
            if (_mStopWriting != null) _mStopWriting.Invoke(inst, null);
            ResetCursor(inst);
        }

        private static void SubmitInternal(LiveChatOverlay inst)
        {
            if (_mSubmit != null) _mSubmit.Invoke(inst, null);
            ResetCursor(inst);
        }

        // RenderInput 原版把光标永远画在末尾, 这里在渲染后把光标文本移到 Index 位置
        [HarmonyPatch(typeof(LiveChatOverlay), "RenderInput")]
        public static class LiveChatCursorRenderPatch
        {
            public static void Postfix(LiveChatOverlay __instance, float now, float inner)
            {
                try
                {
                    if (__instance == null || LiveChatOverlay.PreviewMode) return;
                    EnsureReflection();
                    if (!_ready) return;
                    if (!(bool)_fWriting.GetValue(__instance)) return;
                    StringBuilder sb = (StringBuilder)_fComposing.GetValue(__instance);
                    if (sb == null) return;

                    CursorState cs = States.GetOrCreateValue(__instance);
                    int idx = cs.Index < 0 || cs.Index > sb.Length ? sb.Length : cs.Index;
                    if (idx == sb.Length) return; // 光标在末尾时原版已经画好了, 不动以免触发布局抖动

                    TextMeshProUGUI label = _fInputLabel != null ? (TextMeshProUGUI)_fInputLabel.GetValue(__instance) : null;
                    if (label == null) return;

                    string comp = "";
                    try { comp = Input.compositionString ?? ""; } catch { }
                    string compPart = comp.Length > 0 ? ("<u><noparse>" + comp + "</noparse></u>") : "";
                    string caret = Mathf.Repeat(now, 1.06f) < 0.53f ? "|" : " ";
                    string before = "<noparse>" + sb.ToString(0, idx) + "</noparse>";
                    string after = "<noparse>" + sb.ToString(idx, sb.Length - idx) + "</noparse>";

                    label.text = "> " + before + caret + compPart + after;

                    // 若光标附近文本变多导致高度增加, 同步撑高背景框
                    float textW = inner - 150f - 16f;
                    float prefH = label.GetPreferredValues("> " + before + compPart + after + "|", textW, 0f).y;
                    if (prefH + 8f > label.rectTransform.rect.height)
                    {
                        UnityEngine.UI.Image fill = _fInputFill != null ? (UnityEngine.UI.Image)_fInputFill.GetValue(__instance) : null;
                        if (fill != null)
                        {
                            RectTransform frt = fill.rectTransform;
                            frt.sizeDelta = new Vector2(frt.sizeDelta.x, Mathf.Max(frt.sizeDelta.y, prefH + 8f));
                        }
                        label.rectTransform.sizeDelta = new Vector2(label.rectTransform.sizeDelta.x, Mathf.Max(label.rectTransform.sizeDelta.y, prefH));
                    }
                }
                catch { }
            }
        }

        [HarmonyPatch(typeof(LiveChatOverlay), "StopWriting")]
        public static class LiveChatCursorStopPatch
        {
            public static void Postfix(LiveChatOverlay __instance)
            {
                ResetCursor(__instance);
            }
        }
    }
}
