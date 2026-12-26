using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 房间归属协调器:
    // 1) 原版窗口加入/观战陌生房号: 先探测 VPS 是否为 PCSR 魔数房, 决定走 VPS 还是官方
    // 2) 非 PCSR 匹配态的 FetchLobbies: 并发拉官方普通房 + VPS PCSR 房合并列表
    public sealed class RankedRoomRouteHost : MonoBehaviour
    {
        public static RankedRoomRouteHost Instance { get; private set; }

        private void Awake()
        {
            Instance = this;
            DontDestroyOnLoad(gameObject);
        }
    }

    public static class RankedRoomRouteCoordinator
    {
        // 协调器重放原方法时递增, 供补丁 Prefix 判断直接放行 (此时 PushRoute 已就位)
        [ThreadStatic]
        private static int _replaying;

        public static bool IsReplaying { get { return _replaying > 0; } }

        public static void EnsureHost()
        {
            if (RankedRoomRouteHost.Instance != null) return;
            GameObject go = new GameObject("PeakCSR_RoomRouteHost");
            go.AddComponent<RankedRoomRouteHost>();
        }

        public static bool ShouldInterceptJoinSpectate()
        {
            return !IsReplaying && RankedRelay.Enabled && RankedRoomRouteHost.Instance != null
                && !PcsrInternalAction.IsActive && !PcsrMatchGuard.IsSessionActive;
        }

        public static void ProbeAndJoin(string code, Action<RaceInfo> onOk, Action<string> onErr)
        {
            EnsureHost();
            RankedRoomRouteHost.Instance.StartCoroutine(ProbeRoutine(code, false, onOk, onErr));
        }

        public static void ProbeAndSpectate(string code, Action<RaceInfo> onOk, Action<string> onErr)
        {
            EnsureHost();
            RankedRoomRouteHost.Instance.StartCoroutine(ProbeRoutine(code, true, onOk, onErr));
        }

        private static IEnumerator ProbeRoutine(string rawCode, bool spectate, Action<RaceInfo> onOk, Action<string> onErr)
        {
            string code = (rawCode ?? "").Trim().ToUpperInvariant();
            if (code.Length == 0)
            {
                onErr?.Invoke("empty invite code");
                yield break;
            }

            bool toVps = RankedRelay.IsKnownPcsrRoom(code);
            bool checkedVps = toVps || RankedRelay.IsKnownOfficialRoom(code);

            if (!checkedVps && RankedRelay.Base.Length > 0)
            {
                string probeUrl = RankedRelay.ToVps(RankedRelay.SourceBase + "/ranked/races/" + code);
                using (UnityWebRequest req = UnityWebRequest.Get(probeUrl))
                {
                    req.SetRequestHeader("X-API-Key", RankedRelay.ApiKey);
                    req.timeout = 4;
                    yield return req.SendWebRequest();
                    if (req.result == UnityWebRequest.Result.Success)
                    {
                        bool isMagic = false;
                        try
                        {
                            JToken race = JObject.Parse(req.downloadHandler.text)["race"];
                            int autoEnd = race != null && race["autoEndMs"] != null ? race["autoEndMs"].Value<int>() : 0;
                            isMagic = RoomMagicCodec.IsCurrentCsrMagicMs(autoEnd);
                        }
                        catch { }
                        if (isMagic)
                        {
                            RankedRelay.MarkPcsrRoom(code);
                            toVps = true;
                        }
                    }
                    if (!toVps) RankedRelay.MarkOfficialRoom(code);
                }
            }

            ReplayJoinOrSpectate(code, toVps, spectate, onOk, onErr);
        }

        public static void ReplayJoinOrSpectate(string code, bool toVps, bool spectate,
            Action<RaceInfo> onOk, Action<string> onErr)
        {
            _replaying++;
            try
            {
                using (RankedRelay.PushRoute(toVps))
                {
                    if (spectate) RaceService.Instance.SpectateRace(code, onOk, onErr);
                    else RaceService.Instance.JoinRace(code, onOk, onErr);
                }
            }
            finally { _replaying--; }
        }

        // 双源并发拉取大厅列表: 官方普通 RANKED 房 + VPS PCSR 魔数房合并
        public static void FetchMergedLobbies(Action<List<RaceLobbyEntry>, int> onDone, Action<string> onError)
        {
            EnsureHost();
            RankedRoomRouteHost.Instance.StartCoroutine(FetchMergedRoutine(onDone, onError));
        }

        private static IEnumerator FetchMergedRoutine(Action<List<RaceLobbyEntry>, int> onDone, Action<string> onError)
        {
            MethodInfo parseLobbies = typeof(RaceService).GetMethod("ParseLobbies",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (parseLobbies == null)
            {
                onError?.Invoke("ParseLobbies unavailable");
                yield break;
            }

            string steam = RankedRelaySelfSteamId();
            string hash = RankedRelayMapSetHash();
            string officialUrl = RankedRelay.AppendGameVersionQuery(
                RankedRelay.SourceBase + "/ranked/races/lobbies?steamId=" + UnityWebRequest.EscapeURL(steam)
                + "&mapSetHash=" + UnityWebRequest.EscapeURL(hash));
            string vpsUrl = RankedRelay.Base.Length > 0
                ? RankedRelay.AppendGameVersionQuery(RankedRelay.ToVps(
                    RankedRelay.SourceBase + "/ranked/races/lobbies?steamId=" + UnityWebRequest.EscapeURL(steam)
                    + "&mapSetHash=" + UnityWebRequest.EscapeURL(hash)))
                : null;

            UnityWebRequest officialReq = UnityWebRequest.Get(officialUrl);
            officialReq.SetRequestHeader("X-API-Key", RankedRelay.ApiKey);
            officialReq.timeout = 8;

            UnityWebRequest vpsReq = null;
            if (vpsUrl != null)
            {
                vpsReq = UnityWebRequest.Get(vpsUrl);
                vpsReq.SetRequestHeader("X-API-Key", RankedRelay.ApiKey);
                vpsReq.timeout = 5;
            }

            try
            {
                officialReq.SendWebRequest();
                if (vpsReq != null) vpsReq.SendWebRequest();

                while (!officialReq.isDone || (vpsReq != null && !vpsReq.isDone))
                {
                    yield return null;
                }

                List<RaceLobbyEntry> merged = new List<RaceLobbyEntry>();
                Dictionary<string, List<LobbyBrowserRowRenderPatch.LobbyParticipantName>> participantsMap =
                    new Dictionary<string, List<LobbyBrowserRowRenderPatch.LobbyParticipantName>>(StringComparer.OrdinalIgnoreCase);
                bool officialOk = false;
                bool vpsOk = false;

                if (officialReq.result == UnityWebRequest.Result.Success)
                {
                    object[] args = new object[] { officialReq.downloadHandler.text, 0 };
                    var offList = parseLobbies.Invoke(null, args) as List<RaceLobbyEntry>;
                    officialOk = offList != null;
                    if (offList != null)
                    {
                        foreach (RaceLobbyEntry e in offList)
                        {
                            if (e == null || RoomMagicCodec.IsCurrentCsrMagicMs(e.AutoEndMs)) continue;
                            merged.Add(e);
                            RankedRelay.MarkOfficialRoom(e.InviteCode);
                        }
                        ExtractParticipantsInto(officialReq.downloadHandler.text, participantsMap);
                    }
                }

                if (vpsReq != null && vpsReq.result == UnityWebRequest.Result.Success)
                {
                    string text = vpsReq.downloadHandler.text;
                    object[] args = new object[] { text, 0 };
                    var vpsList = parseLobbies.Invoke(null, args) as List<RaceLobbyEntry>;
                    vpsOk = vpsList != null;
                    if (vpsList != null)
                    {
                        foreach (RaceLobbyEntry e in vpsList)
                        {
                            if (e == null || !RoomMagicCodec.IsCurrentCsrMagicMs(e.AutoEndMs)) continue;
                            bool dup = false;
                            for (int i = 0; i < merged.Count; i++)
                            {
                                if (string.Equals(merged[i].InviteCode, e.InviteCode, StringComparison.OrdinalIgnoreCase))
                                {
                                    dup = true;
                                    break;
                                }
                            }
                            if (!dup) merged.Add(e);
                            RankedRelay.MarkPcsrRoom(e.InviteCode);
                        }
                        ExtractParticipantsInto(text, participantsMap);
                    }
                }

                LobbyBrowserRowRenderPatch.MergeParticipants(participantsMap);

                if (!officialOk && !vpsOk)
                {
                    onError?.Invoke("lobbies unavailable");
                    yield break;
                }
                onDone?.Invoke(merged, merged.Count);
            }
            finally
            {
                officialReq.Dispose();
                if (vpsReq != null) vpsReq.Dispose();
            }
        }

        private static void ExtractParticipantsInto(string json,
            Dictionary<string, List<LobbyBrowserRowRenderPatch.LobbyParticipantName>> map)
        {
            try
            {
                JArray lobbies = JObject.Parse(json)["lobbies"] as JArray;
                if (lobbies == null) return;
                for (int i = 0; i < lobbies.Count; i++)
                {
                    JToken item = lobbies[i];
                    string code = item != null && item["inviteCode"] != null ? item["inviteCode"].ToString() : "";
                    if (string.IsNullOrEmpty(code)) continue;
                    JArray arr = item["participants"] as JArray;
                    if (arr == null) continue;
                    List<LobbyBrowserRowRenderPatch.LobbyParticipantName> list =
                        new List<LobbyBrowserRowRenderPatch.LobbyParticipantName>();
                    for (int j = 0; j < arr.Count; j++)
                    {
                        string sid = arr[j] != null && arr[j]["steamId"] != null ? arr[j]["steamId"].ToString() : "";
                        string name = arr[j] != null && arr[j]["name"] != null ? arr[j]["name"].ToString() : "";
                        list.Add(new LobbyBrowserRowRenderPatch.LobbyParticipantName(sid, name));
                    }
                    map[code] = list;
                }
            }
            catch { }
        }

        private static string RankedRelaySelfSteamId()
        {
            try { return PcsrLiveRaceGate.SelfSteamId ?? ""; } catch { return ""; }
        }

        private static string RankedRelayMapSetHash()
        {
            try { return MapCatalog.MapSetHash ?? ""; } catch { return ""; }
        }
    }

    [HarmonyPatch(typeof(RaceService), "JoinRace")]
    public static class RankedJoinRoutePatch
    {
        public static bool Prefix(string inviteCode, Action<RaceInfo> __1, Action<string> __2)
        {
            try
            {
                if (!RankedRoomRouteCoordinator.ShouldInterceptJoinSpectate()) return true;
                string code = (inviteCode ?? "").Trim().ToUpperInvariant();
                if (RankedRelay.IsKnownPcsrRoom(code) || RankedRelay.IsKnownOfficialRoom(code)) return true;
                RankedRoomRouteCoordinator.ProbeAndJoin(inviteCode, __1, __2);
                return false;
            }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(RaceService), "SpectateRace")]
    public static class RankedSpectateRoutePatch
    {
        public static bool Prefix(string inviteCode, Action<RaceInfo> __1, Action<string> __2)
        {
            try
            {
                if (!RankedRoomRouteCoordinator.ShouldInterceptJoinSpectate()) return true;
                string code = (inviteCode ?? "").Trim().ToUpperInvariant();
                if (RankedRelay.IsKnownPcsrRoom(code) || RankedRelay.IsKnownOfficialRoom(code)) return true;
                RankedRoomRouteCoordinator.ProbeAndSpectate(inviteCode, __1, __2);
                return false;
            }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(RaceService), "FetchLobbies")]
    public static class RankedFetchLobbiesMergePatch
    {
        public static bool Prefix(Action<List<RaceLobbyEntry>, int> __0, Action<string> __1)
        {
            try
            {
                // Gateway FetchLobbies 用 PushRoute(true) 标记 -> 只拉 VPS; 其余 (原版大厅/观战页) 走合并
                if (RankedRelay.IsVpsLobbyScope || PcsrInternalAction.IsActive || PcsrMatchGuard.IsSessionActive) return true;
                if (!RankedRelay.Enabled || RankedRelay.Base.Length == 0) return true;
                RankedRoomRouteCoordinator.FetchMergedLobbies(__0, __1);
                return false;
            }
            catch { return true; }
        }
    }
}
