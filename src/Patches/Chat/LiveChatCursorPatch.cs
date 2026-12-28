using System;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RankedPeak.Ui;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCSR
{
    // 让 RANKED 原生聊天打字框 (StringBuilder _composing) 支持光标位置编辑:
    // 左右方向键(可长按)、Home/End、Backspace/Delete 在光标处生效, 中文组合态显示在光标处
    [HarmonyPatch(typeof(LiveChatOverlay), "ReadTypedCharacters")]
    [HarmonyPriority(500)]
    public static class LiveChatCursorReadPatch
    {
        private sealed class CursorState
        {
            public int Index = -1;
            public float LeftRepeatAt;
            public float RightRepeatAt;
            public string LastCaretPrefix;
            public string LastMeasuredKey = "";
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiveChatOverlay, CursorState> States
            = new System.Runtime.CompilerServices.ConditionalWeakTable<LiveChatOverlay, CursorState>();

        private static AccessTools.FieldRef<LiveChatOverlay, StringBuilder> _rComposing;
        private static AccessTools.FieldRef<LiveChatOverlay, bool> _rWriting;
        private static AccessTools.FieldRef<LiveChatOverlay, int> _rWritingSinceFrame;
        private static AccessTools.FieldRef<LiveChatOverlay, string> _rLastComposition;
        private static AccessTools.FieldRef<LiveChatOverlay, TextMeshProUGUI> _rInputLabel;
        private static AccessTools.FieldRef<LiveChatOverlay, Image> _rInputFill;
        private static FieldInfo _fCancelRequested;
        private static FieldInfo _fSwallowPauseUntil;
        private static MethodInfo _mSubmit;
        private static MethodInfo _mStopWriting;
        private static bool _ready;

        private static void EnsureReflection()
        {
            if (_ready) return;
            Type t = typeof(LiveChatOverlay);
            try { _rComposing = AccessTools.FieldRefAccess<LiveChatOverlay, StringBuilder>("_composing"); } catch { }
            try { _rWriting = AccessTools.FieldRefAccess<LiveChatOverlay, bool>("_writing"); } catch { }
            try { _rWritingSinceFrame = AccessTools.FieldRefAccess<LiveChatOverlay, int>("_writingSinceFrame"); } catch { }
            try { _rLastComposition = AccessTools.FieldRefAccess<LiveChatOverlay, string>("_lastComposition"); } catch { }
            try { _rInputLabel = AccessTools.FieldRefAccess<LiveChatOverlay, TextMeshProUGUI>("_inputLabel"); } catch { }
            try { _rInputFill = AccessTools.FieldRefAccess<LiveChatOverlay, Image>("_inputFill"); } catch { }

            const BindingFlags bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Static;
            _fCancelRequested = t.GetField("_cancelRequested", bf);
            _fSwallowPauseUntil = t.GetField("_swallowPauseUntilFrame", bf | BindingFlags.Static);
            _mSubmit = t.GetMethod("Submit", bf);
            _mStopWriting = t.GetMethod("StopWriting", bf);
            _ready = _rComposing != null && _rWriting != null && _mSubmit != null && _mStopWriting != null;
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
                if (!_rWriting(__instance)) return true;

                // 外部 TMP 输入框聚焦或 PCSR 弹窗打开时走原有守卫退出打字态
                if (!LiveChatChannelController.HandleReadTypedCharactersPrefix(__instance))
                    return false;

                int sinceFrame = _rWritingSinceFrame(__instance);
                CursorState cs = States.GetOrCreateValue(__instance);

                StringBuilder sb = _rComposing(__instance);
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
                string prevComp = _rLastComposition != null ? _rLastComposition(__instance) : "";
                compChanged = !string.Equals(comp, prevComp, StringComparison.Ordinal);
                if (_rLastComposition != null) _rLastComposition(__instance) = comp;

                // 方向键: 长按支持连发 (首次 0.35s 后每 0.06s 一次); IME 组合期间左右键让给候选选词不移动文本光标
                float now = Time.realtimeSinceStartup;
                if (!compChanged && string.IsNullOrEmpty(comp))
                {
                    if (IsRepeatKeyDown(KeyCode.LeftArrow, ref cs.LeftRepeatAt, now))
                    {
                        cs.Index = Mathf.Max(0, cs.Index - 1);
                    }
                    if (IsRepeatKeyDown(KeyCode.RightArrow, ref cs.RightRepeatAt, now))
                    {
                        cs.Index = Mathf.Min(sb.Length, cs.Index + 1);
                    }
                }
                else
                {
                    cs.LeftRepeatAt = 0f;
                    cs.RightRepeatAt = 0f;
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
                            sb.Append(c);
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
                ApplyCursorVisual(__instance, now, inner);
            }

            // 供 HistoryPatch 在委托直调原版 RenderInput 后显式调用 (委托调用不走 Harmony Postfix)
            public static void ApplyCursorVisual(LiveChatOverlay __instance, float now, float inner)
            {
                try
                {
                    if (__instance == null || LiveChatOverlay.PreviewMode) return;
                    EnsureReflection();
                    if (!_ready) return;
                    if (!_rWriting(__instance)) return;
                    StringBuilder sb = _rComposing(__instance);
                    if (sb == null) return;

                    CursorState cs = States.GetOrCreateValue(__instance);
                    int idx = cs.Index < 0 || cs.Index > sb.Length ? sb.Length : cs.Index;
                    if (idx == sb.Length) return;

                    TextMeshProUGUI label = _rInputLabel != null ? _rInputLabel(__instance) : null;
                    if (label == null) return;

                    string comp = "";
                    try { comp = Input.compositionString ?? ""; } catch { }
                    bool blink = Mathf.Repeat(now, 1.06f) < 0.53f;
                    string key = idx + "|" + blink + "|" + comp + "|" + sb.ToString();
                    if (!string.Equals(cs.LastCaretPrefix, key, StringComparison.Ordinal))
                    {
                        cs.LastCaretPrefix = key;
                        string compPart = comp.Length > 0 ? ("<u><noparse>" + comp + "</noparse></u>") : "";
                        string caret = blink ? "|" : " ";
                        string before = "<noparse>" + sb.ToString(0, idx) + "</noparse>";
                        string after = "<noparse>" + sb.ToString(idx, sb.Length - idx) + "</noparse>";
                        label.text = "> " + before + caret + compPart + after;
                    }

                    string contentKey = idx + "|" + comp + "|" + sb.ToString();
                    if (cs.LastMeasuredKey != contentKey)
                    {
                        cs.LastMeasuredKey = contentKey;
                        float textW = inner - 150f - 16f;
                        string plainPrefix = "<noparse>" + sb.ToString(0, idx) + "</noparse>";
                        string plainAfter = "<noparse>" + sb.ToString(idx, sb.Length - idx) + "</noparse>";
                        string compPart = comp.Length > 0 ? ("<u><noparse>" + comp + "</noparse></u>") : "";
                        float prefH = label.GetPreferredValues("> " + plainPrefix + compPart + plainAfter + "|", textW, 0f).y;
                        Image fill = _rInputFill != null ? _rInputFill(__instance) : null;
                        if (prefH + 8f > label.rectTransform.rect.height)
                        {
                            if (fill != null)
                            {
                                RectTransform frt = fill.rectTransform;
                                if (frt.sizeDelta.y < prefH + 8f)
                                    frt.sizeDelta = new Vector2(frt.sizeDelta.x, prefH + 8f);
                            }
                            if (label.rectTransform.sizeDelta.y < prefH)
                                label.rectTransform.sizeDelta = new Vector2(label.rectTransform.sizeDelta.x, prefH);
                        }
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
