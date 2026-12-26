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
    // 观战态原生 HUD 投影 (实验性):
    // 投影激活期间完全接管原生状态条/道具栏刷新 (拦截原生 UpdateItems / StaminaBar.Update / ChangeBar),
    // 杜绝本地躯壳每帧覆写与 DOTween 缩放打架造成的抽搐; 退出投影时干净恢复本地角色状态
    internal static class SpectatorNativeHud
    {
        private const int PetrifyStatusIndex = 13;
        private const byte FlagInvincible = 2;
        private const byte FlagNoHunger = 4;

        private static readonly Dictionary<InventoryItemUI, Vector2> BaseSizes = new Dictionary<InventoryItemUI, Vector2>();
        private static FieldInfo _extraBarSequencingField;
        private static bool _extraFieldSearched;

        private static bool _projectionActive;
        private static bool _wasLowStamina;
        private static bool _internalSfxCall;

        public static bool SyncEnabled
        {
            get
            {
                Plugin plugin = Plugin.Instance;
                return plugin != null && plugin.SpectatorSyncNativeHud != null && plugin.SpectatorSyncNativeHud.Value;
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
                    float nextW = targetW <= 0f ? 0f : (Mathf.Abs(curW - targetW) < 0.5f ? targetW : Mathf.Lerp(curW, targetW, lerpT));
                    aff.width = nextW;
                }
            }

            ApplyExtraBar(bar, extra, petrify, fullW, lerpT);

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

        private static void ApplyExtraBar(StaminaBar bar, float extra, float petrify, float fullW, float lerpT)
        {
            if (bar.extraBar == null) return;
            KillExtraTweens(bar);
            SetSequencingFalse(bar);

            if (bar.extraBarStamina == null || bar.extraBarOutline == null) return;
            bool needExtra = extra > 0.001f || petrify > 0.01f;
            GameObject go = bar.extraBar.gameObject;

            if (!needExtra)
            {
                if (go.activeSelf) go.SetActive(false);
                return;
            }

            if (!go.activeSelf) go.SetActive(true);

            float desiredExtraW = Mathf.Max(0f, extra * fullW);
            float innerW = bar.extraBarStamina.sizeDelta.x;
            float targetH = 45f;
            float nextH = Mathf.Lerp(bar.extraBar.sizeDelta.y, targetH, lerpT);
            Vector2 outerSize = new Vector2(Mathf.Max(targetH, innerW), nextH);
            if (Mathf.Abs(nextH - targetH) < 0.5f) outerSize = new Vector2(Mathf.Max(targetH, innerW), targetH);
            bar.extraBar.sizeDelta = outerSize;

            float nextW = Mathf.Abs(innerW - desiredExtraW) < 0.5f ? desiredExtraW : Mathf.Lerp(innerW, desiredExtraW, lerpT);
            bar.extraBarStamina.sizeDelta = new Vector2(Mathf.Max(6f, nextW), bar.extraBarStamina.sizeDelta.y);
            bool innerActive = desiredExtraW > 6.1f;
            if (bar.extraBarStamina.gameObject.activeSelf != innerActive) bar.extraBarStamina.gameObject.SetActive(innerActive);
            if (bar.extraStaminaIcon != null)
            {
                if (bar.extraStaminaIcon.gameObject.activeSelf != innerActive) bar.extraStaminaIcon.gameObject.SetActive(innerActive);
            }

            float outlineTarget = Mathf.Max(20f, (petrify > 0.01f && extra <= 0.01f ? fullW : desiredExtraW) + 12f);
            float outlineW = Mathf.Abs(bar.extraBarOutline.sizeDelta.x - outlineTarget) < 0.5f
                ? outlineTarget : Mathf.Lerp(bar.extraBarOutline.sizeDelta.x, outlineTarget, lerpT);
            bar.extraBarOutline.sizeDelta = new Vector2(outlineW, bar.extraBarOutline.sizeDelta.y);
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
                if (!_extraFieldSearched)
                {
                    _extraFieldSearched = true;
                    _extraBarSequencingField = typeof(StaminaBar).GetField("sequencingExtraBar", BindingFlags.Instance | BindingFlags.NonPublic);
                }
                if (_extraBarSequencingField != null) _extraBarSequencingField.SetValue(bar, false);
            }
            catch { }
        }

        public static void ApplyInventory(GUIManager gui, LiveState s, string steamId)
        {
            if (gui == null || s == null || gui.items == null) return;

            int selectedSlot = ResolveSelectedBeltIndex(s);
            int fuelSel;
            SpectatorFuelSync.SlotFuel[] fuels;
            SpectatorFuelSync.SlotFuel handFuel;
            bool hasFuel = SpectatorFuelSync.TryGetBySteamId(steamId, out fuelSel, out fuels, out handFuel);
            if (hasFuel) selectedSlot = fuelSel;

            for (int i = 0; i < gui.items.Length; i++)
            {
                InventoryItemUI ui = gui.items[i];
                if (ui == null) continue;
                ushort id = s.Belt != null && i < s.Belt.Length ? s.Belt[i] : (ushort)0xFFFF;
                int pct = -1;
                if (hasFuel && fuels != null && i < fuels.Length && fuels[i] != null && fuels[i].Id == id)
                {
                    pct = fuels[i].Percent;
                }
                ApplySlotVisual(ui, id, selectedSlot == i, false, 0, pct, null);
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
                // 背包槽背屏上同时会亮 icon 与数字: 不用 id 变化缓存, 每帧强制刷新
                ApplySlotVisual(gui.backpack, id, bpSelected, true, s.BackpackSlots, -1, bpPrefab);
            }

            if (gui.temporaryItem != null && gui.temporaryItem.gameObject.activeSelf)
            {
                gui.temporaryItem.gameObject.SetActive(false);
                gui.temporaryItem.Clear();
            }
        }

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
            bool isBackpack, int backpackCount, int fuelPct, Item resolvedPrefab)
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
                if (ui.icon.color != Color.white) ui.icon.color = Color.white;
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
                    string txt = backpackCount.ToString();
                    if (ui.backpackFilledSlotsAmountText.text != txt) ui.backpackFilledSlotsAmountText.text = txt;
                }
            }

            if (ui.fuelBar != null)
            {
                bool showFuel = !isBackpack && hasItem && fuelPct >= 0;
                if (ui.fuelBar.activeSelf != showFuel) ui.fuelBar.SetActive(showFuel);
                if (showFuel && ui.fuelBarFill != null)
                    ui.fuelBarFill.fillAmount = Mathf.Clamp01(fuelPct / 100f);
            }

            bool wantFill = selected && hasItem;
            if (ui.fill != null)
            {
                if (ui.fill.enabled != wantFill) ui.fill.enabled = wantFill;
                if (wantFill)
                {
                    DOTween.Kill(ui.fill.transform, false);
                    if (ui.fill.transform.localScale != Vector3.one) ui.fill.transform.localScale = Vector3.one;
                }
            }

            if (ui.nameText != null)
            {
                string wantName = hasItem && prefab != null ? prefab.GetItemName(null) : "";
                if (ui.nameText.text != wantName) ui.nameText.text = wantName;
                if (ui.nameText.enabled != wantFill) ui.nameText.enabled = wantFill;
            }

            if (ui.rectTransform != null)
            {
                DOTween.Kill(ui.rectTransform, false);
                Vector2 targetSize = selected && hasItem ? baseSize * 1.15f : baseSize;
                if ((ui.rectTransform.sizeDelta - targetSize).sqrMagnitude > 0.04f)
                    ui.rectTransform.sizeDelta = targetSize;
            }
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
                StaminaBar bar = gui.bar;
                if (bar != null)
                {
                    KillExtraTweens(bar);
                    SetSequencingFalse(bar);
                    if (bar.extraBar != null) bar.extraBar.gameObject.SetActive(false);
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
                    RestoreNativeHud(gui != null ? gui : GUIManager.instance);
                }
                return;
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
