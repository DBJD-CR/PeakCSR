using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // PCSR 自持的模组白名单仓库
    // 不依赖拦截 RANKED 的 FetchAllowlist 协程:
    //   1) 启动即以内置名单就绪, 门禁立即可判
    //   2) 独立协程拉取 PCSR 自建源 (/rp/ranked/mods/allowlist), 失败回退官方; 成功原子替换并落盘缓存
    //   3) 同步写入 RANKED 静态 Allowed 集合, 使 RANKED ModQuarantine 与 PCSR 门禁口径一致
    public static class ModAllowlistStore
    {
        private const string OfficialAllowlistUrl = "https://followme-peak.ddns.net/ranked/mods/allowlist";
        private const string RelayAllowlistPath = "/rp/ranked/mods/allowlist";
        private const int RelayTimeoutSeconds = 8;
        private const int OfficialTimeoutSeconds = 10;
        private const float RefreshIntervalSeconds = 30f * 60f;
        private const float RetryIntervalSeconds = 60f;

        // 与 VPS rankedAllowedMods 保持一致的内置兜底名单
        private static readonly string[] BuiltInGuids =
        {
            "BadgeRemover",
            "com.atomic.details",
            "com.borealityy.peaktextchat",
            "com.chouja.DisableClientSideTimeout",
            "com.CTNOriginals.peak.FrontDesk",
            "com.github.Kirshoo.ModVerifier",
            "com.github.PEAKModding.PEAKLib.Core",
            "com.github.PEAKModding.PEAKLib.ModConfig",
            "com.github.PEAKModding.PEAKLib.UI",
            "com.github.PEAKModding.SoftDependencyFix",
            "com.pharmacomaniac.settingsextenderforked",
            "com.reis.peakoptimizer",
            "com.smckeen.morepeak",
            "com.snosz.photoncustompropsutils",
            "com.snosz.terrainrandomiser",
            "com.turtledsr.peakseedpicker",
            "com.turtledsr.peaktimer",
            "kirigiri.peak.nekogirloffline",
            "kirigiri.peak.peakversionbypass",
            "LeftOut.Peak.StableThirdPersonCamera",
            "my.pahsiv.MyBananaDontHurtMe",
            "net.catcraze777.plugins.splitsstats",
            "PEAKUnbound",
            "tony4twentys.quickrestart",
        };

        private static readonly object Gate = new object();
        private static HashSet<string> _allowed = new HashSet<string>(StringComparer.Ordinal);
        private static string _sourceLabel = "内置";
        private static int _version = 1;

        private static bool _initialized;
        private static float _nextRefreshAt = -1f;
        private static float _lastRefreshInterval = RefreshIntervalSeconds;

        private static readonly FieldInfo RankedAllowedFi =
            AccessTools.Field(typeof(ModAllowlistService), "Allowed");
        private static readonly FieldInfo RankedLastSuccessFi =
            AccessTools.Field(typeof(ModAllowlistService), "_lastSuccessUtc");

        public static int Version { get { lock (Gate) return _version; } }
        public static int Count { get { lock (Gate) return _allowed.Count; } }
        public static string SourceLabel { get { lock (Gate) return _sourceLabel; } }

        public static void EnsureInitialized()
        {
            if (_initialized) return;
            _initialized = true;

            ApplyGuids(BuiltInGuids, "内置", false);

            try
            {
                string path = PcsrDataPaths.Resolve("mod-allowlist.json");
                if (File.Exists(path))
                {
                    List<string> cached = ParseGuids(File.ReadAllText(path));
                    if (cached != null && cached.Count > 0)
                    {
                        ApplyGuids(cached, "本地缓存", false);
                    }
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取白名单本地缓存失败 (使用内置名单): " + ex.Message);
            }

            try
            {
                MonoBehaviour host = Plugin.Instance != null ? (MonoBehaviour)Plugin.Instance : null;
                if (host != null)
                {
                    StoreDriver driver = host.gameObject.AddComponent<StoreDriver>();
                    driver.StartCoroutine(FetchAndApplyLoop());
                }
                else
                {
                    PcsrLog.LogWarning("[PeakCSR] 白名单在线同步未启动: 插件宿主未就绪, 暂用内置/缓存名单。");
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 白名单在线同步驱动启动失败 (使用内置/缓存名单): " + ex.Message);
            }

            PcsrLog.LogInfo("[PeakCSR] 模组白名单已就绪: " + Count + " 条 (初始来源=" + SourceLabel + ")。");
        }

        public static bool IsAllowed(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return false;
            EnsureInitialized();
            lock (Gate)
            {
                return _allowed.Contains(guid);
            }
        }

        public static void Tick()
        {
            EnsureInitialized();
        }

        private static IEnumerator FetchAndApplyLoop()
        {
            yield return new WaitForSecondsRealtime(1f);

            while (true)
            {
                bool ok = false;
                string sourceUrl = null;
                List<string> fetched = null;

                string relayUrl = BuildRelayUrl();
                if (!string.IsNullOrEmpty(relayUrl))
                {
                    IEnumerator r = FetchOne(relayUrl, RelayTimeoutSeconds, "自建源", delegate (List<string> g) { fetched = g; });
                    while (r.MoveNext()) yield return r.Current;
                    if (fetched != null)
                    {
                        ok = true;
                        sourceUrl = relayUrl;
                    }
                }

                if (!ok)
                {
                    IEnumerator r = FetchOne(OfficialAllowlistUrl, OfficialTimeoutSeconds, "官方回退源", delegate (List<string> g) { fetched = g; });
                    while (r.MoveNext()) yield return r.Current;
                    if (fetched != null)
                    {
                        ok = true;
                        sourceUrl = OfficialAllowlistUrl;
                    }
                }

                if (ok && fetched != null)
                {
                    string label = "在线(" + ShortHost(sourceUrl) + ")";
                    bool changed = ApplyGuids(fetched, label, false);
                    SaveCache(fetched);
                    _lastRefreshInterval = RefreshIntervalSeconds;
                    if (changed)
                    {
                        PcsrLog.LogInfo("[PeakCSR] 模组白名单已从在线源更新: " + fetched.Count + " 条, 来源=" + sourceUrl);
                    }
                    else
                    {
                        PcsrLog.LogInfo("[PeakCSR] 模组白名单在线复核一致 (" + fetched.Count + " 条), 来源=" + sourceUrl);
                    }
                }
                else
                {
                    _lastRefreshInterval = RetryIntervalSeconds;
                    PcsrLog.LogWarning("[PeakCSR] 白名单在线拉取未成功 (自建源与官方均不可用), 继续使用" + SourceLabel + "名单 (共 " + Count + " 条)。");
                }

                _nextRefreshAt = Time.realtimeSinceStartup + _lastRefreshInterval;

                while (_nextRefreshAt > 0f && Time.realtimeSinceStartup < _nextRefreshAt)
                {
                    yield return new WaitForSecondsRealtime(2f);
                }
            }
        }

        private static IEnumerator FetchOne(string url, int timeoutSeconds, string label, Action<List<string>> onOk)
        {
            UnityWebRequest req = null;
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
            }

            List<string> parsed = null;
            if (req != null)
            {
                try
                {
                    if (req.result != UnityWebRequest.Result.Success || req.responseCode < 200 || req.responseCode >= 300)
                    {
                        failReason = "HTTP " + req.responseCode.ToString(CultureInfo.InvariantCulture) + " " + req.error;
                    }
                    else
                    {
                        string body = req.downloadHandler != null ? req.downloadHandler.text : "";
                        parsed = ParseGuids(body);
                        if (parsed == null || parsed.Count == 0)
                        {
                            failReason = "响应解析为空或缺少 mods 字段";
                            parsed = null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    failReason = "读取响应异常: " + ex.Message;
                    parsed = null;
                }

                try { req.Dispose(); } catch { }
            }

            if (parsed != null)
            {
                onOk(parsed);
            }
            else
            {
                PcsrLog.LogWarning("[PeakCSR] 白名单" + label + "拉取失败: " + failReason);
            }
        }

        private static List<string> ParseGuids(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                JObject root = JObject.Parse(json);
                JArray arr = root != null ? root["mods"] as JArray : null;
                if (arr == null) return null;

                List<string> list = new List<string>();
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < arr.Count; i++)
                {
                    JToken item = arr[i];
                    string guid = item is JObject obj ? obj.Value<string>("guid") : (item != null ? item.ToString() : null);
                    if (!string.IsNullOrEmpty(guid) && guid.Length <= 128 && seen.Add(guid)) list.Add(guid);
                }
                return list;
            }
            catch
            {
                return null;
            }
        }

        private static void SaveCache(List<string> guids)
        {
            try
            {
                string path = PcsrDataPaths.PrepareSave("mod-allowlist.json");
                if (string.IsNullOrEmpty(path)) return;
                JObject root = new JObject
                {
                    ["savedAtUtc"] = DateTime.UtcNow.ToString("o"),
                    ["mods"] = new JArray(guids.ConvertAll(g => new JObject { ["guid"] = g }).ToArray())
                };
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, root.ToString(Formatting.None));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 保存白名单缓存失败 (不影响内存判定): " + ex.Message);
            }
        }

        private static bool ApplyGuids(IEnumerable<string> guids, string label, bool bumpVersionAlways)
        {
            bool changed;
            lock (Gate)
            {
                HashSet<string> next = new HashSet<string>(guids, StringComparer.Ordinal);
                if (next.Count == 0) next = new HashSet<string>(BuiltInGuids, StringComparer.Ordinal);

                changed = !_allowed.SetEquals(next);
                _allowed = next;
                _sourceLabel = label;
                if (changed || bumpVersionAlways) _version++;
            }

            SyncToRankedAllowlist();
            return changed;
        }

        // 把同一份名单同步给 RANKED 原生 ModAllowlistService, 使 ModQuarantine 隔离口径一致
        private static void SyncToRankedAllowlist()
        {
            try
            {
                if (RankedAllowedFi != null)
                {
                    HashSet<string> rankedSet = RankedAllowedFi.GetValue(null) as HashSet<string>;
                    if (rankedSet == null)
                    {
                        rankedSet = new HashSet<string>(StringComparer.Ordinal);
                        RankedAllowedFi.SetValue(null, rankedSet);
                    }
                    lock (Gate)
                    {
                        lock (rankedSet)
                        {
                            rankedSet.Clear();
                            foreach (string g in _allowed) rankedSet.Add(g);
                            if (!string.IsNullOrEmpty(Plugin.PluginGuid)) rankedSet.Add(Plugin.PluginGuid);
                        }
                    }
                }

                if (RankedLastSuccessFi != null)
                {
                    RankedLastSuccessFi.SetValue(null, DateTime.UtcNow);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 同步名单到 RANKED 原生服务异常 (不影响 PCSR 判定): " + ex.Message);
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

        private static string ShortHost(string url)
        {
            try { return new Uri(url).Host; } catch { return url; }
        }

        private sealed class StoreDriver : MonoBehaviour
        {
        }
    }
}
