using System;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RankedPeak.Localization;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;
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
            public float KeepSolidUntil;
            public string LastMeasuredKey = "";
            public float LastInputH = 26f;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LiveChatOverlay, CursorState> States
            = new System.Runtime.CompilerServices.ConditionalWeakTable<LiveChatOverlay, CursorState>();

        private static AccessTools.FieldRef<LiveChatOverlay, StringBuilder> _rComposing;
        private static AccessTools.FieldRef<LiveChatOverlay, bool> _rWriting;
        private static AccessTools.FieldRef<LiveChatOverlay, int> _rWritingSinceFrame;
        private static AccessTools.FieldRef<LiveChatOverlay, string> _rLastComposition;
        private static AccessTools.FieldRef<LiveChatOverlay, TextMeshProUGUI> _rInputLabel;
        private static AccessTools.FieldRef<LiveChatOverlay, TextMeshProUGUI> _rHintLabel;
        private static AccessTools.FieldRef<LiveChatOverlay, Image> _rInputFill;
        private static AccessTools.FieldRef<LiveChatOverlay, RectTransform> _rPanel;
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
            try { _rHintLabel = AccessTools.FieldRefAccess<LiveChatOverlay, TextMeshProUGUI>("_hintLabel"); } catch { }
            try { _rInputFill = AccessTools.FieldRefAccess<LiveChatOverlay, Image>("_inputFill"); } catch { }
            try { _rPanel = AccessTools.FieldRefAccess<LiveChatOverlay, RectTransform>("_panel"); } catch { }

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

                float now = Time.realtimeSinceStartup;
                bool compChanged = false;
                string comp = "";
                try { comp = Input.compositionString ?? ""; } catch { }
                string prevComp = _rLastComposition != null ? _rLastComposition(__instance) : "";
                compChanged = !string.Equals(comp, prevComp, StringComparison.Ordinal);
                if (_rLastComposition != null) _rLastComposition(__instance) = comp;

                // 方向键: 长按支持连发 (首次 0.35s 后每 0.06s 一次); IME 组合期间左右键让给候选选词不移动文本光标
                if (!compChanged && string.IsNullOrEmpty(comp))
                {
                    bool moved = false;
                    if (IsRepeatKeyDown(KeyCode.LeftArrow, ref cs.LeftRepeatAt, now))
                    {
                        cs.Index = Mathf.Max(0, cs.Index - CharLengthBefore(sb, cs.Index));
                        moved = true;
                    }
                    if (IsRepeatKeyDown(KeyCode.RightArrow, ref cs.RightRepeatAt, now))
                    {
                        cs.Index = Mathf.Min(sb.Length, cs.Index + CharLengthAt(sb, cs.Index));
                        moved = true;
                    }
                    if (moved) cs.KeepSolidUntil = now + 0.53f;
                }
                else
                {
                    cs.LeftRepeatAt = 0f;
                    cs.RightRepeatAt = 0f;
                }

                if (Input.GetKeyDown(KeyCode.Home)) { cs.Index = 0; cs.KeepSolidUntil = now + 0.53f; }
                if (Input.GetKeyDown(KeyCode.End)) { cs.Index = sb.Length; cs.KeepSolidUntil = now + 0.53f; }

                if (Input.GetKeyDown(KeyCode.Delete) && cs.Index < sb.Length)
                {
                    int charLen = CharLengthAt(sb, cs.Index);
                    sb.Remove(cs.Index, charLen);
                    cs.KeepSolidUntil = now + 0.53f;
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
                        sb.Insert(cs.Index, c);
                        cs.Index++;
                        cs.KeepSolidUntil = now + 0.53f;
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

        // 打字态完整接管 RenderInput: 原版每帧都会把末尾带 "|" 的文本写进 _inputLabel,
        // 若只事后改 label.text 又做 key 缓存跳过, 就会出现一帧末尾光标一帧目标光标的交替闪烁
        [HarmonyPatch(typeof(LiveChatOverlay), "RenderInput")]
        public static class LiveChatCursorRenderPatch
        {
            public static bool Prefix(LiveChatOverlay __instance, float now, float inner)
            {
                if (!ShouldTakeOver(__instance)) return true;
                ApplyCursorVisual(__instance, now, inner);
                return false;
            }

            private static bool ShouldTakeOver(LiveChatOverlay inst)
            {
                try
                {
                    if (inst == null || LiveChatOverlay.PreviewMode) return false;
                    EnsureReflection();
                    return _ready && _rWriting(inst);
                }
                catch { return false; }
            }

            // 供 HistoryPatch 在委托直调原版 RenderInput 后显式调用 (委托调用不走 Harmony)
            public static void ApplyCursorVisual(LiveChatOverlay __instance, float now, float inner)
            {
                try
                {
                    if (!ShouldTakeOver(__instance)) return;
                    StringBuilder sb = _rComposing(__instance);
                    TextMeshProUGUI label = _rInputLabel != null ? _rInputLabel(__instance) : null;
                    if (sb == null || label == null) return;

                    CursorState cs = States.GetOrCreateValue(__instance);
                    int idx = Mathf.Clamp(cs.Index < 0 ? sb.Length : cs.Index, 0, sb.Length);
                    // 输入期间若外部改短了文本导致光标未归位, 同步收敛索引
                    if (cs.Index >= 0) cs.Index = idx;

                    string comp = "";
                    try { comp = Input.compositionString ?? ""; } catch { }
                    bool blink = now >= cs.KeepSolidUntil && Mathf.Repeat(now, 1.06f) >= 0.53f;
                    string caret = blink ? " " : "|";
                    string before = "<noparse>" + sb.ToString(0, idx) + "</noparse>";
                    string after = "<noparse>" + sb.ToString(idx, sb.Length - idx) + "</noparse>";
                    string compPart = comp.Length > 0 ? ("<u><noparse>" + comp + "</noparse></u>") : "";
                    string desiredText = "> " + before + caret + compPart + after;

                    // 直接核对 label.text 真值, 任何外部覆盖都会被本帧纠正, 不会闪回末尾
                    if (!string.Equals(label.text, desiredText, StringComparison.Ordinal))
                    {
                        label.text = desiredText;
                    }

                    float textW = inner - 150f - 16f;
                    float inputH = cs.LastInputH;
                    string measureKey = inner + "|" + comp + "|" + sb.ToString();
                    if (!string.Equals(cs.LastMeasuredKey, measureKey, StringComparison.Ordinal))
                    {
                        cs.LastMeasuredKey = measureKey;
                        string plainCaret = "> " + before + compPart + after + "|";
                        float prefH = label.GetPreferredValues(plainCaret, textW, 0f).y;
                        inputH = Mathf.Max(26f, prefH + 8f);
                        cs.LastInputH = inputH;
                    }

                    float labelH = Mathf.Max(18f, inputH - 8f);
                    Image fill = _rInputFill != null ? _rInputFill(__instance) : null;
                    if (fill != null)
                    {
                        fill.gameObject.SetActive(true);
                        NativeUiFactory.Place(fill.rectTransform, 10f, 176f, inner, inputH);
                    }
                    label.gameObject.SetActive(true);
                    NativeUiFactory.Place(label.rectTransform, 18f, 180f, textW, labelH);

                    TextMeshProUGUI hint = _rHintLabel != null ? _rHintLabel(__instance) : null;
                    if (hint != null)
                    {
                        hint.gameObject.SetActive(true);
                        NativeUiFactory.Place(hint.rectTransform, 292f, 180f, 150f, 18f);
                        string hintText = Loc.T("chat.hint");
                        if (!string.Equals(hint.text, hintText, StringComparison.Ordinal)) hint.text = hintText;
                    }

                    RectTransform panel = _rPanel != null ? _rPanel(__instance) : null;
                    if (panel != null) panel.sizeDelta = new Vector2(460f, 176f + inputH + 10f);

                    PlaceImeAtFill(__instance, fill);
                }
                catch { }
            }

            private static void PlaceImeAtFill(LiveChatOverlay inst, Image fill)
            {
                if (fill == null) return;
                try
                {
                    Vector3[] corners = new Vector3[4];
                    fill.rectTransform.GetWorldCorners(corners);
                    Canvas canvas = inst.GetComponentInParent<Canvas>();
                    Vector2 screen = RectTransformUtility.WorldToScreenPoint(
                        canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null,
                        corners[0]);
                    Input.compositionCursorPos = new Vector2(screen.x, Screen.height - screen.y);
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
