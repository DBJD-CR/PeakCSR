using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCSR
{
    // RANKED 左下角聊天室历史回滚增强
    //
    // 原版 LiveChatOverlay._entries 只保留 64 条且 Render() 永远从最新一条倒序铺满 160px 即止,
    // 旧消息被新消息顶出视口后无法再查看
    //
    // 本补丁不改动非打字态的淡出与预览行为, 仅在打开聊天框 (打字态) 时提供:
    //   1. 历史归档扩容: 截留原版 64 条上限淘汰出的旧消息, 总历史上限扩展至 200 条 (切房自动清空)
    //   2. 向上平滑展开视口: 保持底边与输入框位置不动, 历史区向上多展开至最多 300px
    //   3. 滚轮与键盘回滚: 鼠标滚轮 (按住 Shift 加速)、PageUp/PageDown、↑/↓、Home/End (自动避让中文 IME 候选态)
    //   4. 阅读位置锚定: 向上回看时新消息到达不顶走当前视野, 顶栏提示未读条数, 滚动条实时指示位置
    internal static class LiveChatHistorySupport
    {
        private const int VanillaHistoryCap = 64;
        private const int ArchiveCap = 136; // 136 + 64 = 200 条历史

        private const float PanelWidth = 460f;
        private const float PanelPadding = 10f;
        private const float VanillaHistoryHeight = 160f;
        private const float VanillaInnerWidth = 440f;
        private const float WritingInnerWidth = 428f;
        private const float ExpandHeight = 140f;
        private const float TopScreenMargin = 12f;

        private const float HeaderTopGap = 6f;
        private const float HeaderHeight = 20f;
        private const float HeaderBottomGap = 4f;
        private const float HeaderMinTop = HeaderTopGap + HeaderHeight + HeaderBottomGap;

        private const float ScrollbarX = 444f;
        private const float ScrollbarWidth = 5f;
        private const float MinThumbHeight = 22f;

        private const int MaxVisibleRows = 16;
        private const float KeyRepeatDelay = 0.35f;
        private const float KeyRepeatInterval = 0.07f;

        private static readonly Color BgWritingColor = new Color(0.05f, 0.06f, 0.08f, 0.92f);
        private static readonly Color TextBodyColor = new Color(0.96f, 0.97f, 0.98f, 1f);
        private static readonly Color RowChipColor = new Color(0f, 0f, 0f, 0.55f);

        private static readonly Color HeaderIdleColor = new Color(0.72f, 0.76f, 0.82f, 0.88f);
        private static readonly Color HeaderViewingColor = new Color(1f, 0.85f, 0.42f, 0.98f);
        private static readonly Color HeaderUnreadColor = new Color(0.42f, 0.92f, 0.56f, 1f);
        private static readonly Color HeaderDividerColor = new Color(1f, 1f, 1f, 0.12f);

        private static readonly Color TrackColor = new Color(1f, 1f, 1f, 0.10f);
        private static readonly Color ThumbIdleColor = new Color(0.76f, 0.82f, 0.89f, 0.50f);
        private static readonly Color ThumbActiveColor = new Color(1f, 0.85f, 0.42f, 0.85f);

        private delegate string MeasureFn(LiveChatOverlay inst, ChatEntry entry, float width);
        private delegate void RenderInputFn(LiveChatOverlay inst, float now, float inner);
        private delegate void PlaceImeFn(LiveChatOverlay inst, RectTransform anchor);
        private delegate void SetRowVisibleFn(LiveChatOverlay inst, int index, bool visible);

        private static readonly ConditionalWeakTable<LiveChatOverlay, OverlayState> States
            = new ConditionalWeakTable<LiveChatOverlay, OverlayState>();

        private static bool _bindAttempted;
        private static bool _bindReady;

        private static AccessTools.FieldRef<LiveChatOverlay, List<ChatEntry>> _entriesRef;
        private static AccessTools.FieldRef<LiveChatOverlay, StringBuilder> _composingRef;
        private static AccessTools.FieldRef<LiveChatOverlay, RectTransform> _panelRef;
        private static AccessTools.FieldRef<LiveChatOverlay, Image> _backgroundRef;
        private static AccessTools.FieldRef<LiveChatOverlay, Image> _inputFillRef;
        private static AccessTools.FieldRef<LiveChatOverlay, List<TextMeshProUGUI>> _rowsRef;
        private static AccessTools.FieldRef<LiveChatOverlay, List<Image>> _rowChipsRef;
        private static AccessTools.FieldRef<LiveChatOverlay, TextMeshProUGUI> _inputLabelRef;
        private static AccessTools.FieldRef<LiveChatOverlay, TextMeshProUGUI> _hintLabelRef;
        private static AccessTools.FieldRef<LiveChatOverlay, bool> _writingRef;
        private static AccessTools.FieldRef<LiveChatOverlay, string> _historyRaceCodeRef;
        private static AccessTools.FieldRef<LiveChatOverlay, string> _lastCompositionRef;

        private static MeasureFn _measureFn;
        private static RenderInputFn _renderInputFn;
        private static PlaceImeFn _placeImeFn;
        private static SetRowVisibleFn _setRowVisibleFn;

        private sealed class OverlayState
        {
            public readonly List<ChatEntry> Archive = new List<ChatEntry>();
            public readonly List<ChatEntry> Display = new List<ChatEntry>();
            public readonly List<ChatEntry> DividerPool = new List<ChatEntry>();
            public string LastRaceCode;
            public ChatEntry LastTailEntry;

            public int ScrollOffset;
            public int UnreadBelow;
            public int LastVisibleCount = 6;
            public bool WasWriting;
            public float NextIdleRenderAt;
            public bool LastPanelActive;

            public KeyCode RepeatKey = KeyCode.None;
            public float RepeatNextAt;

            public RectTransform AttachedPanel;
            public TextMeshProUGUI HeaderLabel;
            public Image HeaderDivider;
            public Image ScrollTrack;
            public Image ScrollThumb;

            public void ResetScroll()
            {
                ScrollOffset = 0;
                UnreadBelow = 0;
                RepeatKey = KeyCode.None;
                RepeatNextAt = 0f;
            }

            public void ClearAll()
            {
                Archive.Clear();
                LastTailEntry = null;
                ResetScroll();
            }
        }

        private static bool EnsureBindings()
        {
            if (_bindAttempted) return _bindReady;
            _bindAttempted = true;
            try
            {
                Type t = typeof(LiveChatOverlay);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

                _entriesRef = AccessTools.FieldRefAccess<LiveChatOverlay, List<ChatEntry>>("_entries");
                _composingRef = AccessTools.FieldRefAccess<LiveChatOverlay, StringBuilder>("_composing");
                _panelRef = AccessTools.FieldRefAccess<LiveChatOverlay, RectTransform>("_panel");
                _backgroundRef = AccessTools.FieldRefAccess<LiveChatOverlay, Image>("_background");
                _inputFillRef = AccessTools.FieldRefAccess<LiveChatOverlay, Image>("_inputFill");
                _rowsRef = AccessTools.FieldRefAccess<LiveChatOverlay, List<TextMeshProUGUI>>("_rows");
                _rowChipsRef = AccessTools.FieldRefAccess<LiveChatOverlay, List<Image>>("_rowChips");
                _inputLabelRef = AccessTools.FieldRefAccess<LiveChatOverlay, TextMeshProUGUI>("_inputLabel");
                _hintLabelRef = AccessTools.FieldRefAccess<LiveChatOverlay, TextMeshProUGUI>("_hintLabel");
                _writingRef = AccessTools.FieldRefAccess<LiveChatOverlay, bool>("_writing");
                _historyRaceCodeRef = AccessTools.FieldRefAccess<LiveChatOverlay, string>("_historyRaceCode");
                _lastCompositionRef = AccessTools.FieldRefAccess<LiveChatOverlay, string>("_lastComposition");

                MethodInfo mMeasure = t.GetMethod("Measure", flags);
                MethodInfo mRenderInput = t.GetMethod("RenderInput", flags);
                MethodInfo mPlaceIme = t.GetMethod("PlaceImeWindow", flags);
                MethodInfo mSetRowVisible = t.GetMethod("SetRowVisible", flags);

                if (mMeasure != null) _measureFn = (MeasureFn)Delegate.CreateDelegate(typeof(MeasureFn), null, mMeasure);
                if (mRenderInput != null) _renderInputFn = (RenderInputFn)Delegate.CreateDelegate(typeof(RenderInputFn), null, mRenderInput);
                if (mPlaceIme != null) _placeImeFn = (PlaceImeFn)Delegate.CreateDelegate(typeof(PlaceImeFn), null, mPlaceIme);
                if (mSetRowVisible != null) _setRowVisibleFn = (SetRowVisibleFn)Delegate.CreateDelegate(typeof(SetRowVisibleFn), null, mSetRowVisible);

                _bindReady = _entriesRef != null
                    && _panelRef != null
                    && _backgroundRef != null
                    && _inputFillRef != null
                    && _rowsRef != null
                    && _rowChipsRef != null
                    && _inputLabelRef != null
                    && _hintLabelRef != null
                    && _writingRef != null
                    && _historyRaceCodeRef != null
                    && _measureFn != null
                    && _renderInputFn != null
                    && _placeImeFn != null
                    && _setRowVisibleFn != null;

                if (!_bindReady && DiagOnce.First("chat.history.bind"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 聊天室历史回滚绑定未完整就绪, 已降级为 RANKED 原版渲染。");
                }
            }
            catch (Exception ex)
            {
                _bindReady = false;
                if (DiagOnce.First("chat.history.bind.ex"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 聊天室历史回滚绑定异常: " + DiagOnce.Describe(ex, "chat.history.bind.ex"));
                }
            }
            return _bindReady;
        }

        private static OverlayState GetState(LiveChatOverlay inst)
        {
            OverlayState state;
            if (!States.TryGetValue(inst, out state))
            {
                state = new OverlayState();
                States.Add(inst, state);
            }
            return state;
        }

        // 在原版 OnEntry 向 _entries 追加并按 64 条裁剪之前, 将即将淘汰的旧条目转存进 Archive
        public static void BeforeOnEntry(LiveChatOverlay inst, ChatEntry entry)
        {
            if (inst == null || entry == null) return;
            if (!string.IsNullOrEmpty(entry.Body)
                && entry.Body.StartsWith(PcsrProtocol.PacketPrefix, StringComparison.Ordinal))
            {
                return;
            }
            if (!EnsureBindings()) return;

            OverlayState state = GetState(inst);
            List<ChatEntry> entries = _entriesRef(inst);
            if (entries == null) return;

            if (entries.Count >= VanillaHistoryCap)
            {
                int evictCount = entries.Count + 1 - VanillaHistoryCap;
                for (int i = 0; i < evictCount; i++)
                {
                    ChatEntry evicted = entries[i];
                    if (evicted != null) state.Archive.Add(evicted);
                }
                if (state.Archive.Count > ArchiveCap)
                {
                    state.Archive.RemoveRange(0, state.Archive.Count - ArchiveCap);
                }
            }

            state.LastTailEntry = entry;
        }

        // 每次 DropHistoryOnRaceChange 结束后同步房间号变化
        public static void AfterDropHistory(LiveChatOverlay inst)
        {
            if (inst == null || !EnsureBindings()) return;

            OverlayState state = GetState(inst);
            string code = _historyRaceCodeRef(inst);
            List<ChatEntry> entries = _entriesRef(inst);

            bool raceChanged = !string.Equals(code, state.LastRaceCode, StringComparison.Ordinal);
            bool entriesCleared = entries != null && entries.Count == 0 && state.Archive.Count > 0;
            if (raceChanged || entriesCleared)
            {
                state.LastRaceCode = code;
                state.ClearAll();
            }
        }

        // 频道切换时由双频道控制器调用: 清空旧频道的向上回滚归档, 防止跨频道串历史
        public static void ClearArchiveFor(LiveChatOverlay inst)
        {
            if (inst == null || !EnsureBindings()) return;
            OverlayState state;
            if (!States.TryGetValue(inst, out state)) return;
            state.ClearAll();
            List<ChatEntry> entries = _entriesRef(inst);
            if (entries != null && entries.Count > 0)
            {
                state.LastTailEntry = entries[entries.Count - 1];
            }
            state.LastRaceCode = _historyRaceCodeRef != null ? _historyRaceCodeRef(inst) : null;
        }

        public static void AfterStopWriting(LiveChatOverlay inst)
        {
            if (inst == null || !EnsureBindings()) return;
            OverlayState state = GetState(inst);
            state.WasWriting = false;
            state.ResetScroll();
        }

        // 返回 true 表示交给原版 Render; 返回 false 表示本补丁已完成渲染
        // 常态渲染前把未读条目直接标记已见 (绝不刷新 ReceivedAt):
        // 原版 Render 会把 Seen=false 的 ReceivedAt 改成当前帧, 导致 ESC 退出打字态后
        // 打字框里回显过的旧历史消息被当作刚收到的新消息再亮一遍再淡出。
        public static void PreMarkIdleSeen(LiveChatOverlay inst)
        {
            if (inst == null || !EnsureBindings()) return;
            if (_writingRef(inst) || LiveChatOverlay.PreviewMode) return;
            List<ChatEntry> entries = _entriesRef(inst);
            if (entries == null) return;
            for (int i = 0; i < entries.Count; i++)
            {
                ChatEntry e = entries[i];
                if (e != null && !e.Seen) e.Seen = true;
            }
        }

        private static float ComputeFadeAlpha(ChatEntry e, float now, float fadeSeconds)
        {
            if (e.Seen == false)
            {
                e.Seen = true;
            }
            float elapsed = now - e.ReceivedAt;
            return elapsed <= fadeSeconds ? 1f : Mathf.Clamp01(1f - (elapsed - fadeSeconds) / 1.4f);
        }

        private static bool IsVirtualDivider(ChatEntry e)
        {
            return e != null && LiveChatPresentation.GetOrCreateMeta(e).IsDivider;
        }

        private static PropertyInfo _chatFadeProp;
        private static bool _chatFadePropSearched;

        private static float ReadChatFadeSeconds()
        {
            if (!_chatFadePropSearched)
            {
                _chatFadePropSearched = true;
                try { _chatFadeProp = AccessTools.Property(typeof(RankedPeak.Plugin), "ChatFadeSeconds"); }
                catch { _chatFadeProp = null; }
            }
            try
            {
                if (_chatFadeProp != null)
                {
                    object entry = _chatFadeProp.GetValue(null, null);
                    if (entry != null)
                    {
                        PropertyInfo vp = entry.GetType().GetProperty("Value");
                        if (vp != null) return (float)vp.GetValue(entry, null);
                    }
                }
            }
            catch { }
            return 12f;
        }

        public static bool TryRender(LiveChatOverlay inst)
        {
            if (inst == null || !EnsureBindings()) return true;

            OverlayState state = GetState(inst);
            bool writing = _writingRef(inst) && !LiveChatOverlay.PreviewMode;
            RectTransform panel = _panelRef(inst);
            Image background = _backgroundRef(inst);
            List<ChatEntry> entries = _entriesRef(inst);
            List<TextMeshProUGUI> rows = _rowsRef(inst);
            List<Image> rowChips = _rowChipsRef(inst);
            if (panel == null || background == null || entries == null || rows == null || rowChips == null)
            {
                return true;
            }

            if (!writing && !LiveChatOverlay.PreviewMode)
            {
                // 非打字态: 20Hz 节流, 按虚拟日期线序列绘制淡出行 (日期线透明度跟随其下方消息, 绝不单独残留)
                float idleNow = Time.unscaledTime;
                if (state.LastPanelActive && idleNow < state.NextIdleRenderAt)
                {
                    if (state.WasWriting)
                    {
                        RestoreRowOverflow(rows);
                        SetChromeActive(state, false);
                        state.WasWriting = false;
                        state.ResetScroll();
                    }
                    return false;
                }
                state.LastPanelActive = true;
                state.NextIdleRenderAt = idleNow + 0.05f;

                if (state.WasWriting)
                {
                    RestoreRowOverflow(rows);
                    state.NextIdleRenderAt = 0f;
                }
                state.WasWriting = false;
                state.ResetScroll();
                SetChromeActive(state, false);

                if (LiveChatOverlay.PreviewMode) return true;

                LiveChatPresentation.BuildDisplayList(null, entries, state.Display, state.DividerPool);
                List<ChatEntry> disp = state.Display;
                background.color = Color.clear;

                float nowIdle = Time.realtimeSinceStartup;
                float fadeSec = Mathf.Max(1f, ReadChatFadeSeconds());
                float inner = 440f;
                // 最新一条比输入区上沿 (176) 再上移约 8px, 避开体力条/额外体力条下沿
                float bottom = 162f;
                int idleSlot = 0;

                // 从最新往最旧遍历: 日期线必须紧跟在可见消息下方一起出现, 否则跳过
                int lastMsgAlphaVisibleIdx = -1;
                float lastMsgAlpha = 0f;
                for (int idx = disp.Count - 1; idx >= 0 && idleSlot < rows.Count; idx--)
                {
                    ChatEntry e = disp[idx];
                    if (e == null) continue;
                    // 打字态专属的历史上下文绝不进入常态淡出队列
                    if (LiveChatPresentation.IsContextOnly(e)) continue;

                    if (IsVirtualDivider(e))
                    {
                        if (lastMsgAlphaVisibleIdx != idx + 1 || lastMsgAlpha <= 0.01f) continue;
                    }

                    float alpha = ComputeFadeAlpha(e, nowIdle, fadeSec);
                    if (alpha <= 0.01f) continue;

                    string text = _measureFn(inst, e, inner);
                    float h = Mathf.Max(20f, e.LayoutHeight);
                    if (bottom - h < PanelPadding) break;
                    bottom -= h;

                    TextMeshProUGUI row = rows[idleSlot];
                    NativeUiFactory.Place((RectTransform)row.transform, PanelPadding, bottom, inner, h);
                    row.text = text;
                    row.alpha = alpha;
                    if (!row.gameObject.activeSelf) row.gameObject.SetActive(true);

                    Image chip = rowChips[idleSlot];
                    if (chip != null)
                    {
                        NativeUiFactory.Place(chip.rectTransform, 4f, bottom, e.LayoutWidth + 12f, h);
                        chip.color = new Color(RowChipColor.r, RowChipColor.g, RowChipColor.b, RowChipColor.a * alpha);
                        if (!chip.gameObject.activeSelf) chip.gameObject.SetActive(true);
                    }

                    if (!IsVirtualDivider(e))
                    {
                        lastMsgAlphaVisibleIdx = idx;
                        lastMsgAlpha = alpha;
                    }
                    idleSlot++;
                }

                for (int k = idleSlot; k < rows.Count; k++)
                {
                    _setRowVisibleFn(inst, k, false);
                }
                _renderInputFn(inst, nowIdle, VanillaInnerWidth);
                LiveChatCursorReadPatch.LiveChatCursorRenderPatch.ApplyCursorVisual(inst, nowIdle, VanillaInnerWidth);
                return false;
            }

            state.LastPanelActive = true;

            if (!state.WasWriting)
            {
                state.WasWriting = true;
                state.ResetScroll();
                // 每次打开打字态先校准当前频道视图, 防止此前断线/切房导致 _entries 只剩空壳或漏同步
                LiveChatChannelController.EnsureChannelViewSyncedFor(inst);
                entries = _entriesRef(inst);
                if (entries == null) return false;
            }

            SyncHistoryDelta(inst, state, entries);

            Vector2 basePos = panel.anchoredPosition;
            float chatTopY = -basePos.y;
            float extra = Mathf.Min(ExpandHeight, Mathf.Max(0f, chatTopY - TopScreenMargin));
            if (extra > 0.01f)
            {
                panel.anchoredPosition = new Vector2(basePos.x, basePos.y + extra);
            }

            EnsureRowPoolCapacity(inst, panel, rows, rowChips);
            EnsureChrome(state, panel);

            LiveChatPresentation.BuildDisplayList(state.Archive, entries, state.Display, state.DividerPool);
            List<ChatEntry> list = state.Display;
            int totalCount = list.Count;
            float minTop = HeaderMinTop;
            float historyBottom = PanelPadding + VanillaHistoryHeight + extra;
            float availHeight = Mathf.Max(20f, historyBottom - minTop);
            int maxSlots = rows.Count;

            int maxScroll = ComputeMaxScrollOffset(inst, list, availHeight, maxSlots);

            HandleScrollInput(inst, state, maxScroll);
            state.ScrollOffset = Mathf.Clamp(state.ScrollOffset, 0, maxScroll);
            if (state.ScrollOffset <= 0)
            {
                state.UnreadBelow = 0;
            }
            else if (state.UnreadBelow > state.ScrollOffset)
            {
                state.UnreadBelow = state.ScrollOffset;
            }

            background.color = BgWritingColor;

            float now = Time.realtimeSinceStartup;
            float cursorY = historyBottom;
            int slot = 0;
            int endIndex = totalCount - 1 - state.ScrollOffset;
            int firstVisibleIndex = endIndex;

            for (int idx = endIndex; idx >= 0 && slot < maxSlots; idx--)
            {
                ChatEntry entry = list[idx];
                if (entry == null) continue;

                string text = _measureFn(inst, entry, WritingInnerWidth);
                if (string.IsNullOrWhiteSpace(text)) continue;

                if (!entry.Seen)
                {
                    entry.Seen = true;
                }

                float h = Mathf.Max(20f, entry.LayoutHeight);
                if (h > availHeight * 2f) h = Mathf.Max(20f, availHeight);
                if (slot > 0 && cursorY - h < minTop) break;

                float topY = Mathf.Max(minTop, cursorY - h);
                float drawH = Mathf.Max(20f, cursorY - topY);
                cursorY = topY;

                TextMeshProUGUI row = rows[slot];
                NativeUiFactory.Place((RectTransform)row.transform, PanelPadding, cursorY, WritingInnerWidth, drawH);
                // 统一 Overflow: 高度不足时 Truncate 会让 TMP 整行不渲染, 造成"计数有N条但画面空白"
                row.overflowMode = TextOverflowModes.Overflow;
                row.text = text;
                row.alpha = 1f;
                if (!row.gameObject.activeSelf) row.gameObject.SetActive(true);

                Image chip = rowChips[slot];
                if (chip != null && chip.gameObject.activeSelf) chip.gameObject.SetActive(false);

                firstVisibleIndex = idx;
                slot++;
            }

            for (int k = slot; k < rows.Count; k++)
            {
                _setRowVisibleFn(inst, k, false);
            }

            state.LastVisibleCount = Mathf.Max(1, slot);

            // 顶栏未读/位置统计只计真实消息条数, 不把虚拟日期线算进消息序号
            int realTotal = state.Archive.Count + entries.Count;
            int realFirst = 0;
            for (int i = 0; i <= firstVisibleIndex && i < list.Count; i++)
            {
                if (!IsVirtualDivider(list[i])) realFirst++;
            }
            if (realFirst <= 0 && realTotal > 0) realFirst = 1;
            UpdateChrome(state, realTotal, Mathf.Clamp(realFirst, 1, Math.Max(1, realTotal)), realTotal, slot, maxScroll, minTop, historyBottom);

            _renderInputFn(inst, now, VanillaInnerWidth);
            LiveChatCursorReadPatch.LiveChatCursorRenderPatch.ApplyCursorVisual(inst, now, VanillaInnerWidth);
            if (extra > 0.01f)
            {
                ShiftInputDown(inst, panel, extra);
            }

            return false;
        }

        private static void SyncHistoryDelta(LiveChatOverlay inst, OverlayState state, List<ChatEntry> entries)
        {
            string code = _historyRaceCodeRef(inst);
            if (!string.Equals(code, state.LastRaceCode, StringComparison.Ordinal))
            {
                state.LastRaceCode = code;
                state.ClearAll();
            }

            if (entries.Count == 0)
            {
                if (state.Archive.Count > 0) state.ClearAll();
                return;
            }

            ChatEntry tail = entries[entries.Count - 1];
            if (object.ReferenceEquals(tail, state.LastTailEntry)) return;

            if (state.LastTailEntry != null && state.ScrollOffset > 0)
            {
                int added = 0;
                int total = state.Archive.Count + entries.Count;
                for (int idx = total - 1; idx >= 0; idx--)
                {
                    ChatEntry cur = idx < state.Archive.Count ? state.Archive[idx] : entries[idx - state.Archive.Count];
                    if (object.ReferenceEquals(cur, state.LastTailEntry)) break;
                    added++;
                }
                if (added > 0 && added < total)
                {
                    state.ScrollOffset += added;
                    state.UnreadBelow += added;
                }
            }

            state.LastTailEntry = tail;
        }

        // 计算允许的最大向上滚动条数: 滚到最顶时最老一条紧贴视口顶部, 不留大块空白
        private static int ComputeMaxScrollOffset(
            LiveChatOverlay inst, List<ChatEntry> display,
            float availHeight, int maxSlots)
        {
            int totalCount = display.Count;
            if (totalCount <= 1) return 0;

            float used = 0f;
            int minEndIndex = 0;
            int count = 0;
            for (int i = 0; i < totalCount && count < maxSlots; i++)
            {
                ChatEntry entry = display[i];
                if (entry == null) continue;
                _measureFn(inst, entry, WritingInnerWidth);
                float h = Mathf.Max(20f, entry.LayoutHeight);
                if (count > 0 && used + h > availHeight) break;
                used += h;
                minEndIndex = i;
                count++;
            }

            int maxScroll = (totalCount - 1) - minEndIndex;
            return maxScroll > 0 ? maxScroll : 0;
        }

        private static void HandleScrollInput(LiveChatOverlay inst, OverlayState state, int maxScroll)
        {
            if (maxScroll <= 0)
            {
                state.RepeatKey = KeyCode.None;
                return;
            }
            if (ModalGuard.AnyOpen) return;

            int delta = 0;

            // 1. 鼠标滚轮: 向上推 (y > 0) 回看更早历史, 向下拉 (y < 0) 朝底部移动
            float wheel = Input.mouseScrollDelta.y;
            if (Mathf.Abs(wheel) > 0.01f)
            {
                bool fast = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                float mult = fast ? 5f : 2f;
                int step = Mathf.RoundToInt(wheel * mult);
                if (step == 0) step = wheel > 0f ? 1 : -1;
                delta += step;
            }

            // 2. 键盘翻页: 中文 IME 选词组合期间避让方向键/翻页键, 只保留滚轮
            if (!IsImeComposing(inst))
            {
                int pageStep = Mathf.Max(1, state.LastVisibleCount - 1);

                if (ConsumeRepeatableKey(state, KeyCode.PageUp)) delta += pageStep;
                else if (ConsumeRepeatableKey(state, KeyCode.PageDown)) delta -= pageStep;
                else if (ConsumeRepeatableKey(state, KeyCode.UpArrow)) delta += 1;
                else if (ConsumeRepeatableKey(state, KeyCode.DownArrow)) delta -= 1;

                if (Input.GetKeyDown(KeyCode.End) && state.ScrollOffset > 0)
                {
                    state.ScrollOffset = 0;
                    state.UnreadBelow = 0;
                    return;
                }

                // 仅在输入框为空时响应 Home 跳至最顶, 防止打字误触
                if (Input.GetKeyDown(KeyCode.Home) && IsInputEmpty(inst))
                {
                    state.ScrollOffset = maxScroll;
                    return;
                }
            }
            else
            {
                state.RepeatKey = KeyCode.None;
            }

            if (delta != 0)
            {
                state.ScrollOffset = Mathf.Clamp(state.ScrollOffset + delta, 0, maxScroll);
                if (state.ScrollOffset <= 0) state.UnreadBelow = 0;
            }
        }

        private static bool ConsumeRepeatableKey(OverlayState state, KeyCode key)
        {
            float now = Time.realtimeSinceStartup;
            if (Input.GetKeyDown(key))
            {
                state.RepeatKey = key;
                state.RepeatNextAt = now + KeyRepeatDelay;
                return true;
            }
            if (state.RepeatKey == key)
            {
                if (Input.GetKey(key))
                {
                    if (now >= state.RepeatNextAt)
                    {
                        state.RepeatNextAt = now + KeyRepeatInterval;
                        return true;
                    }
                }
                else
                {
                    state.RepeatKey = KeyCode.None;
                }
            }
            return false;
        }

        private static bool IsImeComposing(LiveChatOverlay inst)
        {
            try
            {
                string comp = Input.compositionString;
                if (!string.IsNullOrEmpty(comp)) return true;
            }
            catch
            {
            }
            if (_lastCompositionRef != null)
            {
                string last = _lastCompositionRef(inst);
                if (!string.IsNullOrEmpty(last)) return true;
            }
            return false;
        }

        private static bool IsInputEmpty(LiveChatOverlay inst)
        {
            if (_composingRef == null) return false;
            StringBuilder sb = _composingRef(inst);
            return sb == null || sb.Length == 0;
        }

        // 暴露给 LiveChatCursorPatch: 判断当前输入内容是否为空 (用于避让 Home 键)
        internal static bool IsComposingEmpty(LiveChatOverlay inst) { return IsInputEmpty(inst); }

        // 原版 BuildPanel 只建了 8 个槽位, 展开视口后按需补齐到 MaxVisibleRows
        private static void EnsureRowPoolCapacity(
            LiveChatOverlay inst, RectTransform panel,
            List<TextMeshProUGUI> rows, List<Image> rowChips)
        {
            if (rows.Count >= MaxVisibleRows) return;

            Image inputFill = _inputFillRef(inst);
            int insertIndex = inputFill != null ? inputFill.transform.GetSiblingIndex() : panel.childCount;

            while (rows.Count < MaxVisibleRows)
            {
                int i = rows.Count;

                Image chip = PeakWindowStyle.CreateSurface(panel, "Row" + i + "_Chip", RowChipColor, 5);
                NativeUiFactory.Place((RectTransform)chip.transform, 4f, PanelPadding, VanillaInnerWidth, 20f);
                chip.gameObject.SetActive(false);
                if (insertIndex >= 0 && insertIndex < panel.childCount)
                {
                    chip.transform.SetSiblingIndex(insertIndex++);
                }
                rowChips.Add(chip);

                TextMeshProUGUI row = PeakWindowStyle.CreateText(
                    panel, "Row" + i, string.Empty, 15f, TextBodyColor,
                    TextAlignmentOptions.TopLeft, false, 0f);
                row.textWrappingMode = TextWrappingModes.Normal;
                row.overflowMode = TextOverflowModes.Overflow;
                row.raycastTarget = false;
                NativeUiFactory.Place((RectTransform)row.transform, PanelPadding, PanelPadding, WritingInnerWidth, 20f);
                row.gameObject.SetActive(false);
                if (insertIndex >= 0 && insertIndex < panel.childCount)
                {
                    row.transform.SetSiblingIndex(insertIndex++);
                }
                rows.Add(row);
            }
        }

        private static void EnsureChrome(OverlayState state, RectTransform panel)
        {
            if (state.AttachedPanel == panel
                && state.HeaderLabel != null
                && state.HeaderDivider != null
                && state.ScrollTrack != null
                && state.ScrollThumb != null)
            {
                return;
            }

            state.AttachedPanel = panel;

            TextMeshProUGUI header = PeakWindowStyle.CreateText(
                panel, "PcsrHistoryHeader", string.Empty, 12f, HeaderIdleColor,
                TextAlignmentOptions.Left, false, 0f);
            header.textWrappingMode = TextWrappingModes.NoWrap;
            header.overflowMode = TextOverflowModes.Ellipsis;
            header.raycastTarget = false;
            NativeUiFactory.Place((RectTransform)header.transform, PanelPadding, HeaderTopGap, PanelWidth - PanelPadding * 2f, HeaderHeight);
            header.gameObject.SetActive(false);
            state.HeaderLabel = header;

            Image divider = PeakWindowStyle.CreateSurface(panel, "PcsrHistoryDivider", HeaderDividerColor, 1);
            NativeUiFactory.Place(divider.rectTransform, PanelPadding, HeaderTopGap + HeaderHeight + 1f, PanelWidth - PanelPadding * 2f, 1f);
            divider.gameObject.SetActive(false);
            state.HeaderDivider = divider;

            Image track = PeakWindowStyle.CreateSurface(panel, "PcsrHistoryTrack", TrackColor, 2);
            track.gameObject.SetActive(false);
            state.ScrollTrack = track;

            Image thumb = PeakWindowStyle.CreateSurface(panel, "PcsrHistoryThumb", ThumbIdleColor, 2);
            thumb.gameObject.SetActive(false);
            state.ScrollThumb = thumb;
        }

        private static void RestoreRowOverflow(List<TextMeshProUGUI> rows)
        {
            if (rows == null) return;
            for (int i = 0; i < rows.Count; i++)
            {
                TextMeshProUGUI row = rows[i];
                if (row != null && row.overflowMode != TextOverflowModes.Overflow)
                {
                    row.overflowMode = TextOverflowModes.Overflow;
                }
            }
        }

        private static void SetChromeActive(OverlayState state, bool active)
        {
            if (state.HeaderLabel != null && state.HeaderLabel.gameObject.activeSelf != active)
            {
                state.HeaderLabel.gameObject.SetActive(active);
            }
            if (state.HeaderDivider != null && state.HeaderDivider.gameObject.activeSelf != active)
            {
                state.HeaderDivider.gameObject.SetActive(active);
            }
            if (state.ScrollTrack != null && state.ScrollTrack.gameObject.activeSelf != active)
            {
                state.ScrollTrack.gameObject.SetActive(active);
            }
            if (state.ScrollThumb != null && state.ScrollThumb.gameObject.activeSelf != active)
            {
                state.ScrollThumb.gameObject.SetActive(active);
            }
        }

        private static void UpdateChrome(
            OverlayState state, int totalCount, int firstVisibleIndex, int endIndex,
            int visibleCount, int maxScroll, float minTop, float historyBottom)
        {
            if (state.HeaderLabel != null)
            {
                string label;
                Color color;

                if (state.ScrollOffset > 0 && state.UnreadBelow > 0)
                {
                    label = CsrLoc.T("chat.history.unread", firstVisibleIndex + 1, endIndex + 1, totalCount, state.UnreadBelow);
                    color = HeaderUnreadColor;
                }
                else if (state.ScrollOffset > 0)
                {
                    label = CsrLoc.T("chat.history.viewing", firstVisibleIndex + 1, endIndex + 1, totalCount);
                    color = HeaderViewingColor;
                }
                else if (maxScroll > 0)
                {
                    label = CsrLoc.T("chat.history.hint", totalCount);
                    color = HeaderIdleColor;
                }
                else
                {
                    label = CsrLoc.T("chat.history.all", totalCount);
                    color = HeaderIdleColor;
                }

                state.HeaderLabel.text = label;
                state.HeaderLabel.color = color;
                if (!state.HeaderLabel.gameObject.activeSelf) state.HeaderLabel.gameObject.SetActive(true);
            }

            if (state.HeaderDivider != null && !state.HeaderDivider.gameObject.activeSelf)
            {
                state.HeaderDivider.gameObject.SetActive(true);
            }

            bool showScrollbar = maxScroll > 0 && totalCount > 0;
            if (state.ScrollTrack != null)
            {
                if (state.ScrollTrack.gameObject.activeSelf != showScrollbar)
                {
                    state.ScrollTrack.gameObject.SetActive(showScrollbar);
                }
            }
            if (state.ScrollThumb != null)
            {
                if (state.ScrollThumb.gameObject.activeSelf != showScrollbar)
                {
                    state.ScrollThumb.gameObject.SetActive(showScrollbar);
                }
            }

            if (!showScrollbar || state.ScrollTrack == null || state.ScrollThumb == null) return;

            float trackH = Mathf.Max(20f, historyBottom - minTop);
            NativeUiFactory.Place(state.ScrollTrack.rectTransform, ScrollbarX, minTop, ScrollbarWidth, trackH);

            float ratio = Mathf.Clamp01((float)Mathf.Max(1, visibleCount) / (float)totalCount);
            float thumbH = Mathf.Clamp(trackH * ratio, MinThumbHeight, trackH);
            float progress = 1f - Mathf.Clamp01((float)state.ScrollOffset / (float)maxScroll);
            float thumbY = minTop + (trackH - thumbH) * progress;

            NativeUiFactory.Place(state.ScrollThumb.rectTransform, ScrollbarX, thumbY, ScrollbarWidth, thumbH);
            state.ScrollThumb.color = state.ScrollOffset > 0 ? ThumbActiveColor : ThumbIdleColor;
        }

        private static void ShiftInputDown(LiveChatOverlay inst, RectTransform panel, float extra)
        {
            Image inputFill = _inputFillRef(inst);
            TextMeshProUGUI inputLabel = _inputLabelRef(inst);
            TextMeshProUGUI hintLabel = _hintLabelRef(inst);

            if (inputFill != null)
            {
                RectTransform rt = (RectTransform)inputFill.transform;
                rt.anchoredPosition = new Vector2(rt.anchoredPosition.x, rt.anchoredPosition.y - extra);
            }
            if (inputLabel != null)
            {
                RectTransform rt = (RectTransform)inputLabel.transform;
                rt.anchoredPosition = new Vector2(rt.anchoredPosition.x, rt.anchoredPosition.y - extra);
            }
            if (hintLabel != null)
            {
                RectTransform rt = (RectTransform)hintLabel.transform;
                rt.anchoredPosition = new Vector2(rt.anchoredPosition.x, rt.anchoredPosition.y - extra);
            }

            Vector2 size = panel.sizeDelta;
            panel.sizeDelta = new Vector2(size.x, size.y + extra);

            // 输入框已下移, 同步刷新中文 IME 候选窗坐标
            if (inputFill != null)
            {
                _placeImeFn(inst, (RectTransform)inputFill.transform);
            }
        }
    }

    // 拦截 OnEntry 归档超出 64 条上限的历史消息, 优先级低于 ChatProtocolFilterPatch
    [HarmonyPatch(typeof(LiveChatOverlay), "OnEntry")]
    [HarmonyPriority(Priority.Low)]
    public static class LiveChatHistoryOnEntryPatch
    {
        public static void Prefix(LiveChatOverlay __instance, ChatEntry entry)
        {
            try
            {
                LiveChatHistorySupport.BeforeOnEntry(__instance, entry);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("chat.history.entry"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 聊天历史归档异常: " + DiagOnce.Describe(ex, "chat.history.entry"));
                }
            }
        }
    }

    // 切房间时同步清空归档与滚动状态
    [HarmonyPatch(typeof(LiveChatOverlay), "DropHistoryOnRaceChange")]
    public static class LiveChatHistoryDropPatch
    {
        public static void Postfix(LiveChatOverlay __instance)
        {
            try
            {
                LiveChatHistorySupport.AfterDropHistory(__instance);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("chat.history.drop"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 聊天历史重置异常: " + DiagOnce.Describe(ex, "chat.history.drop"));
                }
            }
        }
    }

    // 退出输入态时回到底部并清空未读状态
    [HarmonyPatch(typeof(LiveChatOverlay), "StopWriting")]
    public static class LiveChatHistoryStopWritingPatch
    {
        public static void Postfix(LiveChatOverlay __instance)
        {
            try
            {
                LiveChatHistorySupport.AfterStopWriting(__instance);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("chat.history.stop"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 聊天滚动状态收尾异常: " + DiagOnce.Describe(ex, "chat.history.stop"));
                }
            }
        }
    }

    // 打字态接管 LiveChatOverlay.Render, 提供可回滚的扩展历史视图
    [HarmonyPatch(typeof(LiveChatOverlay), "Render")]
    public static class LiveChatHistoryRenderPatch
    {
        public static bool Prefix(LiveChatOverlay __instance)
        {
            try
            {
                LiveChatHistorySupport.PreMarkIdleSeen(__instance);
                return LiveChatHistorySupport.TryRender(__instance);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("chat.history.render"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 聊天历史回滚渲染异常, 已回退原版: " + DiagOnce.Describe(ex, "chat.history.render"));
                }
                return true;
            }
        }
    }
}
