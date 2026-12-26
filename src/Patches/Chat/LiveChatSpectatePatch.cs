using System;
using System.Collections.Generic;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using RankedPeak.Live;
using RankedPeak.Ui;
using UnityEngine;

namespace PeakCSR
{
    // 观战者加入/离开播报:
    //   - 加入: {"t":"sys","k":"spectate","name":...} (原版不认识 spectate 会误显示"加入了", 这里改写为加入观战席)
    //   - 离开: {"t":"sys","k":"leave","role":"spectator","name":...}
    //     原版收到 k=leave 会显示"离开了竞速", PCSR 这里识别 role=spectator 改写为"离开了观战席"
    internal static class LiveChatSpectateSys
    {
        private static bool _active;
        private static string _name = "";
        private static string _key = "";

        // 服务端带 "sp":true 的观战聊天帧: ApplyText 与 OnEntry 同步先后执行, 用短时小队列按身份+正文精确配对
        private static readonly List<PendingSpectatorChat> _pendingChats = new List<PendingSpectatorChat>();

        private sealed class PendingSpectatorChat
        {
            public string SteamId;
            public string Body;
            public float ExpireAt;
        }

        public static void Capture(string text)
        {
            CaptureSpectatorChat(text);
            _active = false;
            if (string.IsNullOrEmpty(text)) return;
            if (text.IndexOf("\"sys\"", StringComparison.Ordinal) < 0) return;
            if (text.IndexOf("spectat", StringComparison.Ordinal) < 0) return;
            try
            {
                JObject root = JObject.Parse(text);
                string t = root["t"] != null ? root["t"].ToString() : "";
                if (t != "sys") return;
                string k = root["k"] != null ? root["k"].ToString() : "";
                string role = root["role"] != null ? root["role"].ToString() : "";
                if (k == "spectate")
                {
                    _name = root["name"] != null ? root["name"].ToString() : "";
                    _key = "chat.sys.spectate";
                    _active = true;
                }
                else if (k == "leave" && role == "spectator")
                {
                    _name = root["name"] != null ? root["name"].ToString() : "";
                    _key = "chat.sys.leave_spectate";
                    _active = true;
                }
            }
            catch
            {
            }
        }

        private static void CaptureSpectatorChat(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (text.IndexOf("\"chat\"", StringComparison.Ordinal) < 0) return;
            if (text.IndexOf("\"sp\"", StringComparison.Ordinal) < 0) return;
            try
            {
                JObject root = JObject.Parse(text);
                if ((root["t"] != null ? root["t"].ToString() : "") != "chat") return;
                JToken sp = root["sp"];
                bool isSpec = sp != null && ((sp.Type == JTokenType.Boolean && sp.Value<bool>()) || sp.ToString() == "true");
                if (!isSpec) return;

                float now = Time.realtimeSinceStartup;
                for (int i = _pendingChats.Count - 1; i >= 0; i--)
                {
                    if (now > _pendingChats[i].ExpireAt) _pendingChats.RemoveAt(i);
                }
                while (_pendingChats.Count >= 32) _pendingChats.RemoveAt(0);
                _pendingChats.Add(new PendingSpectatorChat
                {
                    SteamId = root["id"] != null ? root["id"].ToString() : "",
                    Body = root["m"] != null ? root["m"].ToString() : "",
                    ExpireAt = now + 5f
                });
            }
            catch
            {
            }
        }

        public static void Rewrite(ChatEntry entry)
        {
            if (entry == null) return;
            if (entry.Kind == ChatEntryKind.Player) TryConsumeSpectatorTag(entry);
            if (!_active) return;
            _active = false;
            if (entry.Kind != ChatEntryKind.System) return;
            entry.Body = CsrLoc.T(_key, string.IsNullOrEmpty(_name) ? "?" : _name);
        }

        private static void TryConsumeSpectatorTag(ChatEntry entry)
        {
            float now = Time.realtimeSinceStartup;
            string body = entry.Body ?? "";
            for (int i = _pendingChats.Count - 1; i >= 0; i--)
            {
                PendingSpectatorChat p = _pendingChats[i];
                if (now > p.ExpireAt)
                {
                    _pendingChats.RemoveAt(i);
                    continue;
                }
                bool idMatch = string.IsNullOrEmpty(p.SteamId)
                    || string.Equals(entry.SteamId, p.SteamId, StringComparison.Ordinal);
                if (idMatch && string.Equals(p.Body, body, StringComparison.Ordinal))
                {
                    _pendingChats.RemoveAt(i);
                    LiveChatPresentation.GetOrCreateMeta(entry).FromSpectator = true;
                    return;
                }
            }
        }
    }

    [HarmonyPatch(typeof(RaceLiveConnection), "ApplyText")]
    public static class LiveChatSpectateCapturePatch
    {
        public static void Prefix(string text)
        {
            try { LiveChatSpectateSys.Capture(text); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(LiveChatOverlay), "OnEntry")]
    [HarmonyPriority(Priority.High)]
    public static class LiveChatSpectateRewritePatch
    {
        public static void Prefix(ChatEntry entry)
        {
            try { LiveChatSpectateSys.Rewrite(entry); }
            catch { }
        }
    }
}
