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
    // RANKED ModAllowlistService 默认硬编码直连 followme-peak.ddns.net, 国内常超时导致白名单永不到货
    // 这里接管拉取: 先读 PCSR 自建源 (/rp/ranked/mods/allowlist, 经 Caddy 直达 VPS Go 服务),
    // 失败或名单为空时回退 RANKED 官方接口; 两者都失败则保持未加载状态, 沿用原 fail-open 策略
    [HarmonyPatch(typeof(ModAllowlistService), "FetchAllowlist")]
    public static class ModAllowlistSourcePatch
    {
        private const string OfficialAllowlistUrl = "https://followme-peak.ddns.net/ranked/mods/allowlist";
        private const string RelayAllowlistPath = "/rp/ranked/mods/allowlist";
        private const int RelayTimeoutSeconds = 8;
        private const int OfficialTimeoutSeconds = 10;

        private static readonly FieldInfo FetchingFi =
            AccessTools.Field(typeof(ModAllowlistService), "_fetchInProgress");
        private static readonly FieldInfo LastSuccessFi =
            AccessTools.Field(typeof(ModAllowlistService), "_lastSuccessUtc");
        private static readonly FieldInfo AllowedFi =
            AccessTools.Field(typeof(ModAllowlistService), "Allowed");

        public static bool Prefix(ModAllowlistService __instance, ref IEnumerator __result)
        {
            __result = FetchRoutine(__instance);
            return false;
        }

        private static IEnumerator FetchRoutine(ModAllowlistService instance)
        {
            try
            {
                SetFetching(instance, true);

                string relayUrl = BuildRelayUrl();
                string source = "";
                List<string> guids = null;

                if (!string.IsNullOrEmpty(relayUrl))
                {
                    IEnumerator routine = FetchOne(relayUrl, RelayTimeoutSeconds, "自建源", delegate(List<string> g) { guids = g; });
                    while (routine.MoveNext()) yield return routine.Current;
                    if (guids != null) source = relayUrl;
                }

                if (guids == null)
                {
                    IEnumerator routine = FetchOne(OfficialAllowlistUrl, OfficialTimeoutSeconds, "官方回退源", delegate(List<string> g) { guids = g; });
                    while (routine.MoveNext()) yield return routine.Current;
                    if (guids != null) source = OfficialAllowlistUrl;
                }

                if (guids != null)
                {
                    ApplyGuids(guids);
                    if (LastSuccessFi != null) LastSuccessFi.SetValue(instance, DateTime.UtcNow);
                    PcsrLog.LogInfo("[PeakCSR] 模组白名单已加载: " + guids.Count + " 条, 来源=" + source);
                }
                else
                {
                    PcsrLog.LogWarning("[PeakCSR] 模组白名单自建源与官方回退源均拉取失败, 保持未加载状态。");
                }
            }
            finally
            {
                SetFetching(instance, false);
            }
        }

        private static string BuildRelayUrl()
        {
            try
            {
                string b = RankedRelay.Base;
                if (string.IsNullOrEmpty(b)) return "";
                return b.TrimEnd('/') + RelayAllowlistPath;
            }
            catch
            {
                return "";
            }
        }

        private static IEnumerator FetchOne(string url, int timeoutSeconds, string label, Action<List<string>> onOk)
        {
            UnityWebRequest req = null;
            List<string> parsed = null;
            string failReason = "";
            try
            {
                req = UnityWebRequest.Get(url);
                req.SetRequestHeader("X-API-Key", RankedRelay.ApiKey);
                req.timeout = timeoutSeconds;
            }
            catch (Exception ex)
            {
                failReason = "创建请求异常: " + ex.Message;
            }

            if (req != null)
            {
                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success || req.responseCode < 200 || req.responseCode >= 300)
                {
                    failReason = "HTTP " + req.responseCode + " " + req.error;
                }
                else
                {
                    string body = req.downloadHandler != null ? req.downloadHandler.text : "";
                    try
                    {
                        JObject root = JObject.Parse(body);
                        JArray arr = root != null ? root["mods"] as JArray : null;
                        if (arr != null)
                        {
                            List<string> list = new List<string>();
                            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                            for (int i = 0; i < arr.Count; i++)
                            {
                                JToken item = arr[i];
                                string guid = item is JObject obj ? obj.Value<string>("guid") : item != null ? item.ToString() : null;
                                if (!string.IsNullOrEmpty(guid) && seen.Add(guid)) list.Add(guid);
                            }
                            if (list.Count == 0)
                            {
                                failReason = "白名单为空";
                            }
                            else
                            {
                                parsed = list;
                            }
                        }
                        else
                        {
                            failReason = "响应缺少 mods 字段";
                        }
                    }
                    catch (Exception ex)
                    {
                        failReason = "解析失败: " + ex.Message;
                    }
                }

                req.Dispose();
            }

            if (parsed != null)
            {
                onOk(parsed);
            }
            else
            {
                PcsrLog.LogWarning("[PeakCSR] 模组白名单" + label + "不可用 (" + url + "): " + failReason);
            }
        }

        private static void ApplyGuids(List<string> guids)
        {
            if (AllowedFi == null) return;
            HashSet<string> allowed = AllowedFi.GetValue(null) as HashSet<string>;
            if (allowed == null)
            {
                allowed = new HashSet<string>(StringComparer.Ordinal);
                AllowedFi.SetValue(null, allowed);
            }
            lock (allowed)
            {
                allowed.Clear();
                for (int i = 0; i < guids.Count; i++)
                {
                    allowed.Add(guids[i]);
                }
            }
        }

        private static void SetFetching(ModAllowlistService instance, bool value)
        {
            if (instance != null && FetchingFi != null)
            {
                FetchingFi.SetValue(instance, value);
            }
        }
    }
}
