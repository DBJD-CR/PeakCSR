using System;
using System.Collections.Generic;
using System.Reflection;
using DG.Tweening;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Tracking;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCSR
{
    // 观战态原生 HUD 投影:
    // 投影激活期间完全接管原生状态条/道具栏刷新 (拦截原生 UpdateItems / StaminaBar.Update / ChangeBar),
    // 杜绝本地躯壳每帧覆写与 DOTween 缩放打架造成的抽搐; 退出投影时干净恢复本地角色状态
    internal static class SpectatorNativeHud
    {
        private const int PetrifyStatusIndex = 13;
        private const byte FlagInfiniteStamina = 1;
        private const byte FlagInvincible = 2;
        private const byte FlagNoHunger = 4;

        private static readonly Dictionary<InventoryItemUI, Vector2> BaseSizes = new Dictionary<InventoryItemUI, Vector2>();
        private static AccessTools.FieldRef<StaminaBar, bool> _extraBarSequencingRef;
        private static AccessTools.FieldRef<StaminaBar, float> _cachedExtraStamRef;
        private static bool _extraFieldSearched;

        // 槽位字符串与补间缓存: 避免每帧对无补间对象做全量 tween 扫描与重复 ToString
        private static readonly Dictionary<InventoryItemUI, string> _lastSlotName = new Dictionary<InventoryItemUI, string>();
        private static readonly Dictionary<InventoryItemUI, ushort> _lastSlotItemId = new Dictionary<InventoryItemUI, ushort>();
        private static readonly Dictionary<InventoryItemUI, int> _lastSlotCook = new Dictionary<InventoryItemUI, int>();
        private static readonly Dictionary<InventoryItemUI, int> _lastBackpackCounts = new Dictionary<InventoryItemUI, int>();
        private static readonly HashSet<InventoryItemUI> _fillTweensKilled = new HashSet<InventoryItemUI>();
        private static readonly HashSet<InventoryItemUI> _rectTweensKilled = new HashSet<InventoryItemUI>();
        private static bool _barTweensKilled;

        private static bool _projectionActive;
        private static string _activeSteamId;
        private static float _extraInnerSmooth = -1f;
        private static float _extraOutlineSmooth = -1f;
        private static bool _wasLowStamina;
        private static bool _internalSfxCall;
        private static float _rainbowAlpha;
        private static bool _rainbowManaged;
        private static bool _sugarRushManaged;

        public static bool SyncEnabled
        {
            get
            {
                Plugin plugin = Plugin.Instance;
                return plugin == null || plugin.SpectatorSyncNativeHud == null || plugin.SpectatorSyncNativeHud.Value;
            }
        }

        private static bool SfxEnabled
        {
            get
            {
                Plugin plugin = Plugin.Instance;
                return plugin != null && plugin.SpectatorHudStaminaSfx != null && plugin.SpectatorHudStaminaSfx.Value;
            }
        }

        public static bool TryGetFollowedState(out LiveState state, out string steamId)
        {
            state = null;
            steamId = null;
            if (!SyncEnabled) return false;
            try
            {
                if (ReplayPlaybackService.Active)
                {
                    ReplayPlaybackService rp = ReplayPlaybackService.Instance;
                    if (rp == null || !rp.Attached) return false;
                    var tracks = rp.Tracks;
                    if (tracks == null || tracks.Count == 0) return false;
                    int idx = Mathf.Clamp(rp.FocusIndex, 0, tracks.Count - 1);
                    steamId = tracks[idx].SteamId;
                    if (_replayHudState == null) _replayHudState = new LiveState();
                    if (!tracks[idx].TrySampleInto(rp.ElapsedMs, _replayHudState)) return false;
                    state = _replayHudState;
                    return true;
                }
                if (!PcsrLiveRaceGate.IsWatchingOthers()) return false;
                SpectatorService spec = SpectatorService.Instance;
                if (spec == null || !spec.Active || !spec.Attached) return false;
                steamId = spec.FollowSteamId;
                if (string.IsNullOrEmpty(steamId)) return false;

                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn == null || conn.Peers == null || conn.PeerSteamIds == null) return false;

                foreach (KeyValuePair<byte, string> pair in conn.PeerSteamIds)
                {
                    if (!string.Equals(pair.Value, steamId, StringComparison.Ordinal)) continue;
                    LiveState found;
                    if (conn.Peers.TryGetValue(pair.Key, out found) && found != null)
                    {
                        state = found;
                        return true;
                    }
                    return false;
                }
            }
            catch { }
            return false;
        }

        public static bool IsProjectionActive()
        {
            LiveState dummy;
            string steamId;
            return TryGetFollowedState(out dummy, out steamId);
        }

        private static float ReadStatus(LiveState s, int idx)
        {
            if (s.Status == null || idx < 0 || idx >= s.Status.Length || s.Status.Length <= idx) return 0f;
            return Mathf.Clamp01(s.Status[idx] / 255f);
        }

        // 与本体 CharacterAfflictions.statusSum 同口径: 15 项 currentStatuses 求和 (Petrify 由独立通道驱动, 不含在 statusSum 内)
        private static float ComputeStatusSum(LiveState s)
        {
            float sum = 0f;
            if (s.Status == null) return 0f;
            for (int i = 0; i < s.Status.Length && i < 15; i++)
            {
                if (i == PetrifyStatusIndex) continue;
                sum += ReadStatus(s, i);
            }
            return sum;
        }

        public static void ApplyStaminaBar(StaminaBar bar, LiveState s)
        {
            if (bar == null || s == null || bar.fullBar == null) return;

            float fullW = Mathf.Max(1f, bar.fullBar.sizeDelta.x);
            float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            float lerpT = Mathf.Clamp01(dt * 12f);

            float stamina = Mathf.Clamp01(s.Stamina / 255f);
            float extra = Mathf.Clamp01(s.ExtraStamina / 255f);
            float petrify = ReadStatus(s, PetrifyStatusIndex);
            float statusSum = ComputeStatusSum(s);

            if (bar.staminaBar != null)
            {
                float desired = Mathf.Max(0f, stamina * fullW + bar.staminaBarOffset);
                float cur = bar.staminaBar.sizeDelta.x;
                float next = Mathf.Abs(cur - desired) < 0.5f ? desired : Mathf.Lerp(cur, desired, lerpT);
                bar.staminaBar.sizeDelta = new Vector2(next, bar.staminaBar.sizeDelta.y);
                bool active = next > bar.minStaminaBarWidth;
                if (bar.staminaBar.gameObject.activeSelf != active) bar.staminaBar.gameObject.SetActive(active);
            }

            if (bar.maxStaminaBar != null)
            {
                float maxSize = Mathf.Max(0f, Mathf.Max(1f - statusSum, 0f) * fullW + bar.staminaBarOffset);
                float cur = bar.maxStaminaBar.sizeDelta.x;
                float next = Mathf.Abs(cur - maxSize) < 0.5f ? maxSize : Mathf.Lerp(cur, maxSize, lerpT);
                bar.maxStaminaBar.sizeDelta = new Vector2(next, bar.maxStaminaBar.sizeDelta.y);
                bool active = next > bar.minStaminaBarWidth;
                if (bar.maxStaminaBar.gameObject.activeSelf != active) bar.maxStaminaBar.gameObject.SetActive(active);
            }

            if (bar.staminaBarOutline != null)
            {
                bar.staminaBarOutline.sizeDelta = new Vector2(14f + Mathf.Max(1f, statusSum) * fullW, bar.staminaBarOutline.sizeDelta.y);
            }
            if (bar.staminaBarOutlineOverflowBar != null)
            {
                bool overflow = statusSum > 1.005f;
                if (bar.staminaBarOutlineOverflowBar.gameObject.activeSelf != overflow)
                    bar.staminaBarOutlineOverflowBar.gameObject.SetActive(overflow);
            }

            bool petrifyActive = false;
            if (bar.afflictions != null)
            {
                for (int i = 0; i < bar.afflictions.Length; i++)
                {
                    BarAffliction aff = bar.afflictions[i];
                    if (aff == null) continue;
                    float val = aff.isPetrify ? petrify : ReadStatus(s, (int)aff.afflictionType);
                    bool active = val > 0.01f;
                    if (aff.gameObject.activeSelf != active) aff.gameObject.SetActive(active);
                    float targetW = active ? Mathf.Max(bar.minAfflictionWidth, val * fullW) : 0f;
                    aff.size = targetW;
                    float curW = aff.width;
                    float nextW = !active ? 0f
                        : (Mathf.Abs(curW - targetW) < 0.5f || curW <= 0.01f ? targetW : Mathf.Lerp(curW, targetW, lerpT));
                    aff.width = nextW;
                    if (active && (aff.isPetrify || (int)aff.afflictionType == PetrifyStatusIndex)) petrifyActive = true;
                }
            }
            if (bar.petrifyAffliction != null && petrify > 0.01f)
            {
                bar.petrifyAffliction.gameObject.SetActive(true);
                petrifyActive = true;
            }

            ApplyExtraBar(bar, extra, petrify, petrifyActive, fullW, lerpT);
            _barTweensKilled = true;

            if (bar.extraBar != null && bar.extraBar.sizeDelta != _lastExtraBarSize)
            {
                _lastExtraBarSize = bar.extraBar.sizeDelta;
            }

            bool infiniteStam = (s.Flags & FlagInfiniteStamina) != 0;
            ApplyInfiniteStaminaFx(bar, infiniteStam);

            if (bar.shield != null)
            {
                bool want = (s.Flags & FlagInvincible) != 0;
                if (bar.shield.activeSelf != want) bar.shield.SetActive(want);
            }
            if (bar.campfire != null)
            {
                bool want = (s.Flags & FlagNoHunger) != 0;
                if (bar.campfire.activeSelf != want) bar.campfire.SetActive(want);
            }

            bool low = stamina <= 0.005f;
            if (low && !_wasLowStamina && SfxEnabled)
            {
                try
                {
                    _internalSfxCall = true;
                    bar.OutOfStaminaPulse();
                }
                catch { }
                finally { _internalSfxCall = false; }
            }
            _wasLowStamina = low;

            if (bar.backing != null && !low)
            {
                bar.backing.color = Color.Lerp(bar.backing.color, bar.defaultBackingColor, Mathf.Clamp01(dt * 6f));
            }
        }

        private static Vector2 _lastExtraBarSize;

        // 与本体 StartSugarRush / AddRainbow 一致: 彩虹条覆盖层 + sugarRush 屏幕后处理
        private static void ApplyInfiniteStaminaFx(StaminaBar bar, bool infiniteStam)
        {
            float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            bool photo = false;
            try { photo = GUIManager.instance != null && GUIManager.instance.photosensitivity; } catch { }

            if (!_rainbowManaged && bar.rainbowStamina != null)
            {
                _rainbowManaged = true;
                try { DOTween.Kill(bar.rainbowStamina, false); } catch { }
                _rainbowAlpha = bar.rainbowStamina.enabled ? bar.rainbowStamina.color.a : 0f;
            }

            float targetAlpha = infiniteStam ? 1f : 0f;
            _rainbowAlpha = Mathf.Abs(_rainbowAlpha - targetAlpha) < 0.01f ? targetAlpha : Mathf.MoveTowards(_rainbowAlpha, targetAlpha, dt * 2.5f);
            if (bar.rainbowStamina != null)
            {
                if (bar.rainbowStamina.enabled != (_rainbowAlpha > 0.005f))
                    bar.rainbowStamina.enabled = _rainbowAlpha > 0.005f;
                Color c = photo ? new Color(0.5f, 0.5f, 0.5f, _rainbowAlpha) : new Color(1f, 1f, 1f, _rainbowAlpha);
                bar.rainbowStamina.color = c;
            }

            if (infiniteStam || _sugarRushManaged)
            {
                try
                {
                    object vol = ReadSugarRushVolume();
                    if (vol != null)
                    {
                        if (!_sugarRushManaged)
                        {
                            _sugarRushManaged = true;
                            DOTween.Kill(vol, false);
                        }
                        float targetW = infiniteStam ? (photo ? 0.25f : 1f) : 0f;
                        float curW = ReadVolumeWeight(vol);
                        float nextW = Mathf.MoveTowards(curW, targetW, dt * 2f);
                        WriteVolumeWeight(vol, nextW);
                        if (!infiniteStam && nextW <= 0.001f) _sugarRushManaged = false;
                    }
                }
                catch { }
            }
        }

        private static System.Reflection.FieldInfo _sugarRushVolFi;
        private static System.Reflection.PropertyInfo _volumeWeightPi;
        private static bool _sugarRushMemberSearched;

        private static object ReadSugarRushVolume()
        {
            if (!_sugarRushMemberSearched)
            {
                _sugarRushMemberSearched = true;
                try
                {
                    _sugarRushVolFi = AccessTools.Field(typeof(GUIManager), "sugarRushVolume");
                    Type vt = _sugarRushVolFi != null ? _sugarRushVolFi.FieldType : null;
                    _volumeWeightPi = vt != null ? vt.GetProperty("weight") : null;
                }
                catch { }
            }
            GUIManager gui = GUIManager.instance;
            return (gui != null && _sugarRushVolFi != null) ? _sugarRushVolFi.GetValue(gui) : null;
        }

        private static float ReadVolumeWeight(object vol)
        {
            if (vol == null || _volumeWeightPi == null) return 0f;
            object v = _volumeWeightPi.GetValue(vol, null);
            return v is float ? (float)v : 0f;
        }

        private static void WriteVolumeWeight(object vol, float value)
        {
            if (vol != null && _volumeWeightPi != null) _volumeWeightPi.SetValue(vol, value, null);
        }

        private static void ClearInfiniteStaminaFx(StaminaBar bar)
        {
            _rainbowManaged = false;
            _rainbowAlpha = 0f;
            if (bar != null && bar.rainbowStamina != null)
            {
                try { DOTween.Kill(bar.rainbowStamina, false); } catch { }
                bar.rainbowStamina.color = new Color(1f, 1f, 1f, 0f);
                bar.rainbowStamina.enabled = false;
            }
            if (_sugarRushManaged)
            {
                _sugarRushManaged = false;
                try
                {
                    object vol = ReadSugarRushVolume();
                    if (vol != null)
                    {
                        DOTween.Kill(vol, false);
                        WriteVolumeWeight(vol, 0f);
                    }
                }
                catch { }
            }
        }

        private static void ApplyExtraBar(StaminaBar bar, float extra, float petrify, bool petrifyActive, float fullW, float lerpT)
        {
            if (bar.extraBar == null) return;
            if (!_barTweensKilled)
            {
                _barTweensKilled = true;
                KillExtraTweens(bar);
            }
            SetSequencingFalse(bar);

            if (bar.extraBarStamina == null || bar.extraBarOutline == null) return;
            bool hasExtra = extra > 0.001f;
            bool hasPetrify = petrify > 0.01f;
            bool needExtra = hasExtra || hasPetrify;
            GameObject go = bar.extraBar.gameObject;

            if (!needExtra)
            {
                if (go.activeSelf) go.SetActive(false);
                _extraInnerSmooth = -1f;
                _extraOutlineSmooth = -1f;
                return;
            }

            if (!go.activeSelf)
            {
                go.SetActive(true);
                _extraInnerSmooth = -1f;
                _extraOutlineSmooth = -1f;
            }

            // 对齐本体 StaminaBar.Update: extraBar 底板宽度固定 45f;
            // 只要石化条激活, extraBarOutline 白框就按满管宽 fullW + 12 包住并排右侧的石化段
            float desiredExtraW = Mathf.Max(0f, extra * fullW);
            if (_extraInnerSmooth < 0f) _extraInnerSmooth = desiredExtraW;
            _extraInnerSmooth = Mathf.Abs(_extraInnerSmooth - desiredExtraW) < 0.5f
                ? desiredExtraW : Mathf.Lerp(_extraInnerSmooth, desiredExtraW, lerpT);
            float nextW = _extraInnerSmooth;

            bar.extraBarStamina.sizeDelta = new Vector2(Mathf.Max(6f, nextW), bar.extraBarStamina.sizeDelta.y);
            bool innerActive = bar.extraBarStamina.sizeDelta.x > 6.1f;
            if (bar.extraBarStamina.gameObject.activeSelf != innerActive) bar.extraBarStamina.gameObject.SetActive(innerActive);
            if (bar.extraStaminaIcon != null)
            {
                if (bar.extraStaminaIcon.gameObject.activeSelf != innerActive) bar.extraStaminaIcon.gameObject.SetActive(innerActive);
            }

            float outlineTarget = petrifyActive ? Mathf.Max(20f, fullW + 12f) : Mathf.Max(20f, desiredExtraW + 12f);
            if (_extraOutlineSmooth < 0f) _extraOutlineSmooth = outlineTarget;
            // 石化激活拉宽外框时立即跟上, 避免石化段露在框外; 无石化时按本体逻辑平滑收窄
            _extraOutlineSmooth = petrifyActive || outlineTarget >= _extraOutlineSmooth
                ? outlineTarget
                : (Mathf.Abs(_extraOutlineSmooth - outlineTarget) < 0.5f ? outlineTarget : Mathf.Lerp(_extraOutlineSmooth, outlineTarget, lerpT));
            float outlineW = Mathf.Max(20f, _extraOutlineSmooth);
            bar.extraBarOutline.sizeDelta = new Vector2(outlineW, bar.extraBarOutline.sizeDelta.y);

            float targetH = 45f;
            float curH = bar.extraBar.sizeDelta.y;
            float nextH = Mathf.Abs(curH - targetH) < 0.5f ? targetH : Mathf.Lerp(curH, targetH, lerpT);
            bar.extraBar.sizeDelta = new Vector2(targetH, nextH);
            SetCachedExtraStam(bar, nextW);
        }

        private static void SetCachedExtraStam(StaminaBar bar, float value)
        {
            try
            {
                EnsureExtraFields();
                if (_cachedExtraStamRef != null) _cachedExtraStamRef(bar) = value;
            }
            catch { }
        }

        private static void KillExtraTweens(StaminaBar bar)
        {
            try
            {
                if (bar.extraBar != null) DOTween.Kill(bar.extraBar, false);
                if (bar.extraBarStamina != null) DOTween.Kill(bar.extraBarStamina, false);
            }
            catch { }
        }

        private static void SetSequencingFalse(StaminaBar bar)
        {
            try
            {
                EnsureExtraFields();
                if (_extraBarSequencingRef != null && _extraBarSequencingRef(bar)) _extraBarSequencingRef(bar) = false;
            }
            catch { }
        }

        private static void EnsureExtraFields()
        {
            if (_extraFieldSearched) return;
            _extraFieldSearched = true;
            try { _extraBarSequencingRef = AccessTools.FieldRefAccess<StaminaBar, bool>("sequencingExtraBar"); } catch { }
            try { _cachedExtraStamRef = AccessTools.FieldRefAccess<StaminaBar, float>("cachedExtraStam"); } catch { }
        }

        public static void ApplyInventory(GUIManager gui, LiveState s, string steamId)
        {
            if (gui == null || s == null || gui.items == null) return;

            int selectedSlot = ResolveSelectedBeltIndex(s);
            int fuelSel;
            SpectatorFuelSync.SlotFuel[] fuels;
            SpectatorFuelSync.SlotFuel handFuel, packFuel;
            bool hasFuel;
            int[] rpPct = null, rpCook = null;
            ushort[] rpIds = null;
            if (ReplayPlaybackService.Active)
            {
                hasFuel = false;
                IReadOnlyList<ReplayTrack> tracks = ReplayPlaybackService.Instance.Tracks;
                int idx = tracks.Count > 0 ? Mathf.Clamp(ReplayPlaybackService.Instance.FocusIndex, 0, tracks.Count - 1) : 0;
                ReplayTrack curTrack = tracks.Count > 0 ? tracks[idx] : null;
                if (ReplayRecorderDriver.TryGetFuelAt(curTrack, ReplayPlaybackService.Instance.ElapsedMs, out fuelSel, out rpPct, out rpCook, out rpIds))
                {
                    hasFuel = true;
                    selectedSlot = fuelSel;
                }
            }
            else
            {
                hasFuel = SpectatorFuelSync.TryGetBySteamId(steamId, out fuelSel, out fuels, out handFuel, out packFuel);
                if (hasFuel) selectedSlot = fuelSel;
            }
            fuels = null; handFuel = null; packFuel = null;

            for (int i = 0; i < gui.items.Length; i++)
            {
                InventoryItemUI ui = gui.items[i];
                if (ui == null) continue;
                ushort id = s.Belt != null && i < s.Belt.Length ? s.Belt[i] : (ushort)0xFFFF;
                int pct = -1, cook = 0;
                if (hasFuel && rpPct != null)
                {
                    if (i < rpIds.Length && rpIds[i] == id) { pct = rpPct[i]; cook = rpCook[i]; }
                }
                else if (hasFuel && fuels != null && i < fuels.Length && fuels[i] != null && fuels[i].Id == id)
                {
                    pct = fuels[i].Percent;
                    cook = fuels[i].Cooked;
                }
                ApplySlotVisual(ui, id, selectedSlot == i, false, 0, pct, null, cook);
            }

            if (gui.backpack != null)
            {
                Item bpPrefab = null;
                if (s.BackpackType != 0)
                {
                    try { bpPrefab = GhostItemTrack.ResolveBackpackPrefab(s.BackpackType); } catch { }
                }
                bool bpSelected = selectedSlot == 3;
                ushort id = bpPrefab != null ? bpPrefab.itemID : (ushort)0xFFFF;
                int bpCook = 0;
                if (hasFuel && rpCook != null) { if (4 < rpIds.Length && rpIds[4] == id) bpCook = rpCook[4]; }
                else if (hasFuel && packFuel != null && packFuel.Id == id) bpCook = packFuel.Cooked;
                // 背包槽背屏上同时会亮 icon 与数字: 不用 id 变化缓存, 每帧强制刷新
                ApplySlotVisual(gui.backpack, id, bpSelected, true, s.BackpackSlots, -1, bpPrefab, bpCook);
            }

            if (gui.temporaryItem != null && gui.temporaryItem.gameObject.activeSelf)
            {
                gui.temporaryItem.gameObject.SetActive(false);
                gui.temporaryItem.Clear();
            }
        }

        private static LiveState _replayHudState;


        private static int ResolveSelectedBeltIndex(LiveState s)
        {
            if (s.Item == 0xFFFF || s.Belt == null) return -1;
            for (int i = 0; i < s.Belt.Length; i++)
            {
                if (s.Belt[i] == s.Item) return i;
            }
            return -1;
        }

        private static void ApplySlotVisual(InventoryItemUI ui, ushort itemId, bool selected,
            bool isBackpack, int backpackCount, int fuelPct, Item resolvedPrefab, int cookCount)
        {
            Vector2 baseSize;
            if (!BaseSizes.TryGetValue(ui, out baseSize) || baseSize.sqrMagnitude < 1f)
            {
                // 防止在选中放大态首次采样到放大的尺寸
                Vector2 cur = ui.rectTransform != null ? ui.rectTransform.sizeDelta : new Vector2(90f, 90f);
                baseSize = selected && cur.sqrMagnitude > 1f ? cur / 1.15f : cur;
                BaseSizes[ui] = baseSize;
            }

            bool hasItem = itemId != 0xFFFF;
            Item prefab = hasItem ? (resolvedPrefab != null ? resolvedPrefab : GhostItemTrack.ResolvePrefab(itemId)) : null;

            // 每帧幂等写入: 覆盖本体 UpdateItems / 选中回调造成的任何中途改动
            if (ui.icon != null)
            {
                Texture tex = null;
                if (hasItem && prefab != null && prefab.UIData != null)
                {
                    tex = prefab.UIData.GetIcon();
                    if (tex == null) tex = prefab.UIData.icon;
                }
                if (tex != null && ui.icon.texture != tex) ui.icon.texture = tex;
                Color iconColor = (!isBackpack && hasItem && cookCount > 0) ? ItemCooking.GetCookColor(cookCount) : Color.white;
                if (ui.icon.color != iconColor) ui.icon.color = iconColor;
                bool wantIcon = hasItem && tex != null;
                if (ui.icon.enabled != wantIcon) ui.icon.enabled = wantIcon;
            }

            if (ui.backpackFilledSlotsObject != null)
            {
                bool wantCount = isBackpack && hasItem && backpackCount > 0;
                if (ui.backpackFilledSlotsObject.activeSelf != wantCount)
                    ui.backpackFilledSlotsObject.SetActive(wantCount);
                if (wantCount && ui.backpackFilledSlotsAmountText != null)
                {
                    int prevCount;
                    _lastBackpackCounts.TryGetValue(ui, out prevCount);
                    if (prevCount != backpackCount || ui.backpackFilledSlotsAmountText.text == null
                        || ui.backpackFilledSlotsAmountText.text.Length == 0)
                    {
                        ui.backpackFilledSlotsAmountText.text = backpackCount.ToString();
                        _lastBackpackCounts[ui] = backpackCount;
                    }
                }
            }

            if (ui.fuelBar != null)
            {
                bool showFuel = !isBackpack && hasItem && fuelPct >= 0;
                if (ui.fuelBar.activeSelf != showFuel) ui.fuelBar.SetActive(showFuel);
                if (showFuel && ui.fuelBarFill != null)
                {
                    float fill = Mathf.Clamp01(fuelPct / 100f);
                    if (!Mathf.Approximately(ui.fuelBarFill.fillAmount, fill)) ui.fuelBarFill.fillAmount = fill;
                }
            }

            bool wantFill = selected && hasItem;
            if (ui.fill != null)
            {
                if (ui.fill.enabled != wantFill) ui.fill.enabled = wantFill;
                if (wantFill)
                {
                    if (_fillTweensKilled.Add(ui)) DOTween.Kill(ui.fill.transform, false);
                    if (ui.fill.transform.localScale != Vector3.one) ui.fill.transform.localScale = Vector3.one;
                }
                else _fillTweensKilled.Remove(ui);
            }

            if (ui.nameText != null)
            {
                // 名称受 itemId 与烹饪次数共同决定, 任一变化才重算本地化文本
                string prevName = null;
                ushort prevId;
                int prevCook;
                bool hit = _lastSlotItemId.TryGetValue(ui, out prevId) && prevId == itemId
                    && _lastSlotCook.TryGetValue(ui, out prevCook) && prevCook == cookCount
                    && _lastSlotName.TryGetValue(ui, out prevName);
                string wantName = !hasItem || prefab == null ? "" : (hit ? prevName : BuildItemDisplayName(prefab, cookCount));
                if (ui.nameText.text != wantName) ui.nameText.text = wantName;
                if (ui.nameText.enabled != wantFill) ui.nameText.enabled = wantFill;
                _lastSlotItemId[ui] = itemId;
                _lastSlotCook[ui] = cookCount;
                _lastSlotName[ui] = wantName;
            }

            if (ui.rectTransform != null)
            {
                if (_rectTweensKilled.Add(ui)) DOTween.Kill(ui.rectTransform, false);
                Vector2 targetSize = selected && hasItem ? baseSize * 1.15f : baseSize;
                if ((ui.rectTransform.sizeDelta - targetSize).sqrMagnitude > 0.04f)
                    ui.rectTransform.sizeDelta = targetSize;
            }
        }

        private static string BuildItemDisplayName(Item prefab, int cookCount)
        {
            if (prefab == null) return "";
            string raw = prefab.GetName();
            if (cookCount <= 0) return raw;
            string key = cookCount == 1 ? "cook.suffix.1"
                : (cookCount == 2 ? "cook.suffix.2"
                : (cookCount == 3 ? "cook.suffix.3" : "cook.suffix.4"));
            return CsrLoc.T(key, raw);
        }

        // 退出投影时把道具栏与状态条干净还原给本地 observedCharacter, 避免本地 SetItem 早退分支留下假图标/选中框
        public static void RestoreNativeHud(GUIManager gui)
        {
            if (gui == null) return;
            try
            {
                if (gui.items != null)
                {
                    for (int i = 0; i < gui.items.Length; i++)
                    {
                        RestoreSlot(gui.items[i], false, i);
                    }
                }
                if (gui.backpack != null) RestoreSlot(gui.backpack, true, 3);

                if (gui.temporaryItem != null)
                {
                    try
                    {
                        Character obs = Character.observedCharacter;
                        ItemSlot tmp = obs != null && obs.player != null ? obs.player.GetItemSlot(250) : null;
                        if (tmp != null && !tmp.IsEmpty())
                        {
                            gui.temporaryItem.gameObject.SetActive(true);
                            gui.temporaryItem.SetItem(tmp);
                        }
                        else
                        {
                            gui.temporaryItem.gameObject.SetActive(false);
                            gui.temporaryItem.Clear();
                        }
                    }
                    catch { gui.temporaryItem.gameObject.SetActive(false); }
                }
            }
            catch { }

            try
            {
                _barTweensKilled = false;
                _fillTweensKilled.Clear();
                _rectTweensKilled.Clear();
                _lastBackpackCounts.Clear();
                _lastSlotName.Clear();
                _lastSlotItemId.Clear();
                _lastSlotCook.Clear();
                StaminaBar bar = gui.bar;
                ClearInfiniteStaminaFx(bar);
                if (bar != null)
                {
                    KillExtraTweens(bar);
                    SetSequencingFalse(bar);
                    if (bar.extraBar != null) bar.extraBar.gameObject.SetActive(false);
                    if (bar.extraBarOutline != null)
                        bar.extraBarOutline.sizeDelta = new Vector2(20f, bar.extraBarOutline.sizeDelta.y);
                    if (bar.extraBarStamina != null)
                        bar.extraBarStamina.sizeDelta = new Vector2(0f, bar.extraBarStamina.sizeDelta.y);
                    SetCachedExtraStam(bar, 0f);
                    _extraInnerSmooth = -1f;
                    _extraOutlineSmooth = -1f;
                    _wasLowStamina = false;
                    bar.ChangeBar();
                }
            }
            catch { }
        }

        private static void RestoreSlot(InventoryItemUI ui, bool isBackpack, int index)
        {
            if (ui == null) return;
            Vector2 baseSize;
            if (BaseSizes.TryGetValue(ui, out baseSize) && baseSize.sqrMagnitude > 1f)
            {
                if (ui.rectTransform != null) ui.rectTransform.sizeDelta = baseSize;
            }
            if (ui.rectTransform != null) DOTween.Kill(ui.rectTransform, false);
            if (ui.fill != null) DOTween.Kill(ui.fill.transform, false);
            ui.Clear();
            if (isBackpack && ui.backpackFilledSlotsObject != null) ui.backpackFilledSlotsObject.SetActive(false);

            try
            {
                Character obs = Character.observedCharacter;
                if (obs != null && obs.player != null)
                {
                    if (isBackpack) ui.SetItem(obs.player.backpackSlot);
                    else if (obs.player.itemSlots != null && index < obs.player.itemSlots.Length) ui.SetItem(obs.player.itemSlots[index]);
                }
            }
            catch { }

            try { ui.SetSelected(); } catch { }
            ui.SetPowerActive(null);
        }

        public static void Tick(GUIManager gui)
        {
            LiveState state;
            string steamId;
            if (!TryGetFollowedState(out state, out steamId))
            {
                if (_projectionActive)
                {
                    _projectionActive = false;
                    _activeSteamId = null;
                    RestoreNativeHud(gui != null ? gui : GUIManager.instance);
                }
                return;
            }
            if (_activeSteamId != steamId)
            {
                // 切人首帧重置额外体力平滑锚点与补间标记, 直接按新选手当前数值绘制
                _activeSteamId = steamId;
                _extraInnerSmooth = -1f;
                _extraOutlineSmooth = -1f;
                _wasLowStamina = false;
                _barTweensKilled = false;
            }
            _projectionActive = true;
            if (gui == null) return;
            ApplyInventory(gui, state, steamId);
            if (gui.bar != null) ApplyStaminaBar(gui.bar, state);
        }

        public static bool IsInternalSfxCall => _internalSfxCall;
    }
    [HarmonyPatch(typeof(GUIManager), "LateUpdate")]
    public static class SpectatorNativeHudApplyPatch
    {

        public static void Postfix(GUIManager __instance)
        {
            try
            {
                SpectatorNativeHud.Tick(__instance);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("spectator.hud.apply"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战原生 HUD 同步异常: " + DiagOnce.Describe(ex, "spectator.hud.apply"));
                }
            }
        }
    }

    // 投影激活时接管状态条自更新, 消除 StaminaBar.Update 与投影 Lerp 互相拉扯
    [HarmonyPatch(typeof(StaminaBar), "Update")]
    public static class SpectatorStaminaBarUpdatePatch
    {
        public static bool Prefix(StaminaBar __instance)
        {
            return !SpectatorNativeHud.IsProjectionActive();
        }
    }

    [HarmonyPatch(typeof(StaminaBar), "ChangeBar")]
    public static class SpectatorStaminaBarChangeBarPatch
    {
        public static bool Prefix(StaminaBar __instance)
        {
            return !SpectatorNativeHud.IsProjectionActive();
        }
    }

    // 投影激活时跳过 GUIManager.UpdateItems (本地 SetItem 会把观战背包/道具图标关掉, 并在 ChangeBar 写本地异常)
    [HarmonyPatch(typeof(GUIManager), "UpdateItems")]
    public static class SpectatorUpdateItemsPatch
    {
        public static bool Prefix(GUIManager __instance)
        {
            if (!SpectatorNativeHud.IsProjectionActive()) return true;
            // 仍需保留物品使用提示的隐藏
            if (__instance != null && __instance.temporaryItem != null && __instance.temporaryItem.gameObject.activeSelf)
            {
                __instance.temporaryItem.gameObject.SetActive(false);
                __instance.temporaryItem.Clear();
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(StaminaBar), "OutOfStaminaPulse")]
    public static class SpectatorLocalStaminaSfxSuppressPatch
    {
        public static bool Prefix()
        {
            if (SpectatorNativeHud.IsInternalSfxCall) return true;
            return !SpectatorNativeHud.IsProjectionActive();
        }
    }
}
