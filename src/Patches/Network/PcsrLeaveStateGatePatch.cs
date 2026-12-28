using System;
using System.Collections.Generic;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 按房号追踪的迟到快照守卫:
    // 1) 主动 LeaveRace 离开过的房号进入 retired 名单, 其迟到 WS/HTTP 快照一律丢弃, 直到显式重新 Join/Spectate 该房;
    // 2) 换房/加入窗口内只接受目标房 (_expectedCode) 的快照, 其余房号 (含旧房自我移除通知) 一律丢弃, 避免误弹被踢框;
    // 3) 已身处某房 (CurrentRace 非空) 且不在切换到目标房的窗口内时, 丢弃其它房号的快照 (根治原版跨房 ApplyState 劫持).
    public static class PcsrLateStateGate
    {
        private const float ExpectWindowSeconds = 12f;
        private const int MaxRetiredCodes = 64;

        private static readonly HashSet<string> RetiredCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> RetiredOrder = new List<string>();

        private static string _expectedCode = "";
        private static float _expectUntil = -1f;
        private static float _creatingUntil = -1f;

        private static string Normalize(string code)
        {
            return string.IsNullOrEmpty(code) ? "" : code.Trim().ToUpperInvariant();
        }

        private static void MarkRetired(string code)
        {
            code = Normalize(code);
            if (code.Length == 0 || RetiredCodes.Add(code) == false) return;
            RetiredOrder.Add(code);
            while (RetiredOrder.Count > MaxRetiredCodes)
            {
                string oldest = RetiredOrder[0];
                RetiredOrder.RemoveAt(0);
                RetiredCodes.Remove(oldest);
            }
        }

        public static void SuppressAfterLeave()
        {
            try
            {
                RaceInfo cur = PcsrLiveRaceGate.CurrentRace;
                if (cur != null) MarkRetired(cur.InviteCode);
            }
            catch
            {
            }
        }

        public static void MarkLeftRoom(string code)
        {
            MarkRetired(code);
        }

        public static void ExpectJoin(string code)
        {
            code = Normalize(code);
            if (code.Length == 0) return;
            RetiredCodes.Remove(code);
            _expectedCode = code;
            _expectUntil = Time.realtimeSinceStartup + ExpectWindowSeconds;
            _creatingUntil = -1f;
        }

        public static void ExpectCreate()
        {
            _expectedCode = "";
            _expectUntil = -1f;
            _creatingUntil = Time.realtimeSinceStartup + ExpectWindowSeconds;
        }

        // 保留给外部兼容调用: 只清在途期望, 不清 retired (避免旧房迟到包复活)
        public static void Clear()
        {
            _expectedCode = "";
            _expectUntil = -1f;
            _creatingUntil = -1f;
        }

        // 同一份快照在 ApplyState Prefix / RankedRelay Prefix / ParseState Postfix 会被重复读取;
        // 单次处理周期内缓存解析好的 JObject (仅在同引用字符串再次进来时命中)
        private static string _lastParsedJson;
        private static JObject _lastParsedRoot;

        internal static JObject ParseCached(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            if (ReferenceEquals(_lastParsedJson, json) && _lastParsedRoot != null)
                return _lastParsedRoot;
            JObject root = JObject.Parse(json);
            _lastParsedJson = json;
            _lastParsedRoot = root;
            return root;
        }

        private static bool TryExtractCode(string json, out string code, out bool selfRemovedOrMissing)
        {
            code = "";
            selfRemovedOrMissing = false;
            if (string.IsNullOrEmpty(json)) return false;
            try
            {
                JObject root = ParseCached(json);
                if (root == null) return false;
                JToken raceTok = root["race"];
                if (raceTok == null || raceTok.Type != JTokenType.Object) return false;
                code = Normalize(raceTok["inviteCode"]?.ToString());
                if (code.Length == 0) return false;

                string me = PcsrLiveRaceGate.SelfSteamId;
                if (!string.IsNullOrEmpty(me) && root["participants"] is JArray arr)
                {
                    bool foundSelf = false;
                    for (int i = 0; i < arr.Count; i++)
                    {
                        JToken item = arr[i];
                        if (item == null || item.Type != JTokenType.Object) continue;
                        if (!string.Equals(item["steamId"]?.ToString(), me, StringComparison.Ordinal)) continue;
                        foundSelf = true;
                        JToken rem = item["removed"];
                        if (rem != null && rem.Type == JTokenType.Boolean && rem.Value<bool>()) selfRemovedOrMissing = true;
                        break;
                    }
                    if (!foundSelf) selfRemovedOrMissing = true;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool ShouldBlockApply(RaceService svc, string json)
        {
            if (!TryExtractCode(json, out string code, out bool selfRemoved)) return false;
            float now = Time.realtimeSinceStartup;
            bool hasExpect = now < _expectUntil && _expectedCode.Length > 0;
            bool isTarget = hasExpect && string.Equals(code, _expectedCode, StringComparison.OrdinalIgnoreCase);
            bool isCreating = now < _creatingUntil;
            string curCode = "";
            try
            {
                curCode = Normalize(svc != null && svc.CurrentRace != null ? svc.CurrentRace.InviteCode : "");
            }
            catch
            {
            }

            // 1) 已主动退掉的房: 除非正在显式重进该房, 否则任何迟到快照一律拒绝
            if (RetiredCodes.Contains(code) && !isTarget) return true;

            // 2) 在途加入/切换目标房窗口:
            if (hasExpect)
            {
                if (isTarget)
                {
                    RetiredCodes.Remove(code);
                    return false;
                }
                // 当前房自身的正常轮询/广播继续放行 (比如尝试加入满员房失败后还要留在原房);
                // 但拦截旧房携带 removed=true 的移除通知 (换房引起的服务端跨房清理), 防止误弹"被房主移出"
                if (curCode.Length > 0
                    && string.Equals(curCode, code, StringComparison.OrdinalIgnoreCase)
                    && !selfRemoved)
                {
                    return false;
                }
                return true;
            }

            // 3) 建房窗口内尚未拿到新房号: 仅放行当前仍所在的房
            if (isCreating)
            {
                if (curCode.Length > 0 && !string.Equals(curCode, code, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }

            // 4) 无在途切换: 已身在某个房间时, 拒绝任何其它房号的快照覆盖 CurrentRace
            if (curCode.Length > 0 && !string.Equals(curCode, code, StringComparison.OrdinalIgnoreCase))
            {
                PcsrLog.LogWarning("[PeakCSR] 拦截跨房迟到快照覆盖 CurrentRace: 当前房=" + curCode + ", 快照房=" + code);
                return true;
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(RaceService), "ApplyState")]
    public static class PcsrLateStateGatePatch
    {
        public static bool Prefix(RaceService __instance, string json)
        {
            try
            {
                return !PcsrLateStateGate.ShouldBlockApply(__instance, json);
            }
            catch
            {
                return true;
            }
        }
    }

    // VPS 快照下发了 finishReason (completed/died/aborted/timeout), 但 RANKED 原版 ParseState 不解析。
    // 这里按 RaceParticipant 实例附加保存, 供结算侧区分主动投降(aborted)与收房超时(timeout)。
    internal static class PcsrParticipantFinishInfo
    {
        private sealed class Box { public string Value = ""; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RaceParticipant, Box> Map
            = new System.Runtime.CompilerServices.ConditionalWeakTable<RaceParticipant, Box>();

        public static void Set(RaceParticipant p, string reason)
        {
            if (p == null) return;
            Box box;
            if (!Map.TryGetValue(p, out box))
            {
                box = new Box();
                Map.Add(p, box);
            }
            box.Value = reason ?? "";
        }

        public static string GetFinishReason(RaceParticipant p)
        {
            if (p == null) return "";
            Box box;
            return Map.TryGetValue(p, out box) ? box.Value : "";
        }
    }

    [HarmonyPatch(typeof(RaceService), "ParseState")]
    public static class PcsrParseFinishReasonPatch
    {
        public static void Postfix(RaceInfo __result, string json)
        {
            try
            {
                if (__result == null || __result.Participants == null || string.IsNullOrEmpty(json)) return;
                JObject root = PcsrLateStateGate.ParseCached(json);
                if (root == null) return;
                JArray arr = root["participants"] as JArray;
                if (arr == null) return;
                for (int i = 0; i < arr.Count; i++)
                {
                    JObject item = arr[i] as JObject;
                    if (item == null) continue;
                    string sid = item["steamId"] != null ? item["steamId"].ToString() : "";
                    string reason = item["finishReason"] != null ? item["finishReason"].ToString() : "";
                    for (int j = 0; j < __result.Participants.Count; j++)
                    {
                        RaceParticipant rp = __result.Participants[j];
                        if (rp != null && string.Equals(rp.SteamId, sid, StringComparison.Ordinal))
                        {
                            PcsrParticipantFinishInfo.Set(rp, reason);
                            break;
                        }
                    }
                }
            }
            catch { }
        }
    }

    // 兼容尚未部署墓碑过滤的服务端: 在解析结果中剔除已离开 (removed) 的成员,
    // 避免原版 RaceHudOverlay / RunnerCount / F6 面板把离房墓碑当成活人显示
    [HarmonyPatch(typeof(RaceService), "ParseState")]
    public static class PcsrFilterRemovedParticipantsPatch
    {
        public static void Postfix(ref RaceInfo __result)
        {
            try
            {
                if (__result == null || __result.Participants == null) return;
                for (int i = __result.Participants.Count - 1; i >= 0; i--)
                {
                    RaceParticipant p = __result.Participants[i];
                    if (p == null || p.Removed) __result.Participants.RemoveAt(i);
                }
            }
            catch
            {
            }
        }
    }

    // 服务端在单人开赛拒绝时下发 code=need_opponent, 原版本地化表无此键, 在这里翻译成 PCSR 文案
    [HarmonyPatch(typeof(RaceService), "ExtractErrorMessage")]
    public static class PcsrExtractErrorMessagePatch
    {
        public static bool Prefix(string __0, ref string __result)
        {
            try
            {
                if (!string.IsNullOrEmpty(__0) && __0.IndexOf("need_opponent", StringComparison.Ordinal) >= 0)
                {
                    __result = CsrLoc.T("status.start_needs_opponent");
                    return false;
                }
            }
            catch
            {
            }
            return true;
        }
    }

    // 原版内部与 PCSR Gateway 都会调用这三个入口, 在这里统一登记在途目标房 / 废弃房号
    [HarmonyPatch(typeof(RaceService), "JoinRace")]
    public static class PcsrJoinRaceExpectPatch
    {
        public static void Prefix(string inviteCode)
        {
            try { PcsrLateStateGate.ExpectJoin(inviteCode); } catch { }
        }
    }

    [HarmonyPatch(typeof(RaceService), "SpectateRace")]
    public static class PcsrSpectateStateGateClearPatch
    {
        public static void Prefix(string inviteCode)
        {
            try { PcsrLateStateGate.ExpectJoin(inviteCode); } catch { }
        }
    }

    [HarmonyPatch(typeof(RaceService), "CreateRace")]
    public static class PcsrCreateRaceExpectPatch
    {
        public static void Prefix()
        {
            try { PcsrLateStateGate.ExpectCreate(); } catch { }
        }
    }

    [HarmonyPatch(typeof(RaceService), "LeaveRace")]
    public static class PcsrLeaveRaceMarkPatch
    {
        public static void Prefix(RaceService __instance)
        {
            try
            {
                RaceInfo cur = __instance != null ? __instance.CurrentRace : null;
                if (cur != null) PcsrLateStateGate.MarkLeftRoom(cur.InviteCode);
            }
            catch
            {
            }
        }
    }
}
