using System;
using System.Collections.Generic;
using System.Globalization;
using RankedPeak.Live;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 道具燃料/使用进度同步:
    // RANKED 二进制 LiveFrame 只有 14 个固定位字段, 直接改掩码会让未装 PCSR 的客户端解析错位;
    // 因此改走 PCSR 自定义协议包 (__PCSR1V1|FUEL|...), 经房间 chat 通道由服务端转发给观战端,
    // 不会出现在聊天框, 也不改动 LiveFrame 协议版本。
    internal static class SpectatorFuelSync
    {
        private const float MinSendIntervalSeconds = 0.45f;
        private const float HeartbeatSeconds = 2.5f;
        private const float EntryExpireSeconds = 4f;

        public sealed class SlotFuel
        {
            public ushort Id;
            public int Percent = -1; // -1 = 该物品无 UseRemainingPercentage 进度条
            public int Cooked;       // DataEntryKey.CookedAmount (0..12)
        }

        private sealed class PeerSnapshot
        {
            public int SelectedSlot = -1; // 0..2 腰带, 3 背包, 250 临时槽, -1 空手未选槽
            public readonly SlotFuel[] Belt = new SlotFuel[3];
            public SlotFuel Hand = new SlotFuel();
            public SlotFuel Pack = new SlotFuel();
            public float LastReceivedRealtime;
        }

        private static readonly Dictionary<string, PeerSnapshot> PeerStates =
            new Dictionary<string, PeerSnapshot>(StringComparer.Ordinal);

        private static bool _hooked;
        private static float _nextSendAt;
        private static string _lastSentPayload;

        public static void TickSender()
        {
            try
            {
                EnsureHooked();
                if (Time.unscaledTime < _nextSendAt) return;
                _nextSendAt = Time.unscaledTime + MinSendIntervalSeconds;

                if (PcsrLiveRaceGate.IsWatchingOthers()) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;

                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn == null || !conn.IsConnected) return;

                Character local = Character.localCharacter;
                if (local == null || local.player == null || local.data == null) return;

                string payload;
                int sel;
                BuildLocalPayload(local, out payload, out sel);
                bool changed = !string.Equals(payload, _lastSentPayload, StringComparison.Ordinal);
                if (!changed && Time.unscaledTime < _lastSentAt + HeartbeatSeconds) return;

                string packet = PcsrProtocol.EncodeFuel(payload);
                // SendChat 内部走 WebSocket 文本帧, 服务端 sanitize 上限为 200 字符
                conn.SendChat(packet);
                _lastSentPayload = payload;
                _lastSentAt = Time.unscaledTime;
            }
            catch { }
        }

        private static float _lastSentAt;

        private static void BuildLocalPayload(Character local, out string payload, out int selectedSlot)
        {
            selectedSlot = -1;
            try
            {
                var sel = local.refs != null && local.refs.items != null ? local.refs.items.currentSelectedSlot : default;
                if (sel.IsSome) selectedSlot = sel.Value;
            }
            catch { selectedSlot = -1; }

            string[] parts = new string[4];
            int[] cooks = new int[5];
            for (int i = 0; i < 3; i++)
            {
                ushort id = 0xFFFF;
                int pct = -1, cook = 0;
                try
                {
                    ItemSlot slot = local.player.itemSlots != null && i < local.player.itemSlots.Length ? local.player.itemSlots[i] : null;
                    ReadSlotFuel(slot, out id, out pct, out cook);
                }
                catch { }
                parts[i] = id.ToString(CultureInfo.InvariantCulture) + ":" + pct.ToString(CultureInfo.InvariantCulture);
                cooks[i] = cook;
            }

            ushort handId = 0xFFFF;
            int handPct = -1, handCook = 0;
            try
            {
                Item current = local.data.currentItem;
                if (current != null)
                {
                    handId = current.itemID;
                    ReadInstancePercent(current.data, out handPct);
                    handCook = ReadInstanceCooked(current.data);
                }
            }
            catch { }
            parts[3] = handId.ToString(CultureInfo.InvariantCulture) + ":" + handPct.ToString(CultureInfo.InvariantCulture);
            cooks[3] = handCook;

            ushort packId = 0xFFFF;
            int packPct = -1, packCook = 0;
            try
            {
                if (local.player.backpackSlot != null)
                    ReadSlotFuel(local.player.backpackSlot, out packId, out packPct, out packCook);
            }
            catch { }
            cooks[4] = packCook;

            // 烹饪次数放在第 3 段: 旧客户端只读前两段并忽略多余段, 保证新旧混用时燃料条解析不受影响
            string cookCsv = string.Join(",", new string[]
            {
                cooks[0].ToString(CultureInfo.InvariantCulture),
                cooks[1].ToString(CultureInfo.InvariantCulture),
                cooks[2].ToString(CultureInfo.InvariantCulture),
                cooks[3].ToString(CultureInfo.InvariantCulture),
                cooks[4].ToString(CultureInfo.InvariantCulture)
            });
            payload = selectedSlot.ToString(CultureInfo.InvariantCulture) + "|" + string.Join(",", parts) + "|" + cookCsv;
        }

        private static void ReadSlotFuel(ItemSlot slot, out ushort id, out int pct, out int cook)
        {
            id = 0xFFFF;
            pct = -1;
            cook = 0;
            if (slot == null || slot.prefab == null) return;
            id = slot.prefab.itemID;
            ItemInstanceData data = slot.data != null ? slot.data : slot.prefab.data;
            ReadInstancePercent(data, out pct);
            cook = ReadInstanceCooked(data);
        }

        private static int ReadInstanceCooked(ItemInstanceData data)
        {
            if (data == null) return 0;
            IntItemData val;
            if (data.TryGetDataEntry<IntItemData>(DataEntryKey.CookedAmount, out val) && val != null)
                return Mathf.Clamp(val.Value, 0, 12);
            return 0;
        }

        private static void ReadInstancePercent(ItemInstanceData data, out int pct)
        {
            pct = -1;
            if (data == null || data.data == null) return;
            DataEntryValue raw;
            if (data.data.TryGetValue(DataEntryKey.UseRemainingPercentage, out raw))
            {
                FloatItemData f = raw as FloatItemData;
                if (f != null) pct = Mathf.Clamp(Mathf.RoundToInt(f.Value * 100f), 0, 100);
            }
        }

        private static void EnsureHooked()
        {
            if (_hooked) return;
            RaceLiveConnection.ChatEntryReceived += OnChatEntry;
            _hooked = true;
        }

        private static void OnChatEntry(ChatEntry entry)
        {
            try
            {
                if (entry == null || string.IsNullOrEmpty(entry.SteamId) || string.IsNullOrEmpty(entry.Body)) return;
                const string fullPrefix = "__PCSR1V1|FUEL|";
                if (!entry.Body.StartsWith(fullPrefix, StringComparison.Ordinal)) return;
                string body = entry.Body.Substring(fullPrefix.Length);
                string[] top = body.Split('|');
                if (top.Length < 2) return;

                int sel;
                if (!int.TryParse(top[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out sel)) return;

                string[] items = top[1].Split(',');
                if (items.Length < 4) return;

                PeerSnapshot snap = new PeerSnapshot { SelectedSlot = sel, LastReceivedRealtime = Time.unscaledTime };
                for (int i = 0; i < 3; i++) snap.Belt[i] = ParseSlotFuel(items[i]);
                snap.Hand = ParseSlotFuel(items[3]);

                // 第 3 段依次为 腰带0/1/2、手持、背包 的烹饪次数
                if (top.Length >= 3)
                {
                    string[] cookParts = top[2].Split(',');
                    if (cookParts.Length >= 5)
                    {
                        ApplyCookValue(snap.Belt[0], cookParts[0]);
                        ApplyCookValue(snap.Belt[1], cookParts[1]);
                        ApplyCookValue(snap.Belt[2], cookParts[2]);
                        ApplyCookValue(snap.Hand, cookParts[3]);
                        ApplyCookValue(snap.Pack, cookParts[4]);
                    }
                }
                PeerStates[entry.SteamId] = snap;
            }
            catch { }
        }

        private static SlotFuel ParseSlotFuel(string text)
        {
            SlotFuel f = new SlotFuel();
            if (string.IsNullOrEmpty(text)) return f;
            int colon = text.IndexOf(':');
            if (colon < 0) return f;
            int id;
            if (int.TryParse(text.Substring(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out id) && id >= 0 && id <= 65535)
            {
                f.Id = (ushort)id;
            }
            int pct;
            if (int.TryParse(text.Substring(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out pct))
            {
                f.Percent = Mathf.Clamp(pct, -1, 100);
            }
            return f;
        }

        private static void ApplyCookValue(SlotFuel target, string text)
        {
            if (target == null || string.IsNullOrEmpty(text)) return;
            int cook;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out cook))
                target.Cooked = Mathf.Clamp(cook, 0, 12);
        }

        public static bool TryGetBySteamId(string steamId, out int selectedSlot, out SlotFuel[] belt, out SlotFuel hand, out SlotFuel pack)
        {
            selectedSlot = -1;
            belt = null;
            hand = null;
            pack = null;
            if (string.IsNullOrEmpty(steamId)) return false;

            PeerSnapshot snap;
            if (!PeerStates.TryGetValue(steamId, out snap) || snap == null) return false;
            if (Time.unscaledTime - snap.LastReceivedRealtime > EntryExpireSeconds) return false;

            selectedSlot = snap.SelectedSlot;
            belt = snap.Belt;
            hand = snap.Hand;
            pack = snap.Pack;
            return true;
        }

        public static void ClearAll()
        {
            PeerStates.Clear();
            _lastSentPayload = null;
        }
    }
}
