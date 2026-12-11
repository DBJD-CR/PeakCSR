using System;
using System.Collections;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 云端接入点解析: 让"换中转节点"不需要发新版模组
    //
    // 优先级 (高 -> 低):
    //   1. 玩家手动改过 cfg 的 CloudApiUrl  -> 永远尊重, 不覆盖
    //   2. 远程 cloud-endpoints.json 的 primary
    //   3. 本地缓存的上次成功结果 (离线可用)
    //   4. 模组内置默认值
    //
    // 设计原则: 这层只负责"把地址读出来", 任何网络/解析/IO 异常都静默降级
    public static class CloudEndpointResolver
    {
        // ===== 配置下发地址 =====
        //
        //   1. 直接问当前接入点的 /api/endpoints —— 通道本来就是通的, 零额外依赖
        //   2. 兜底再试 GitHub Raw (给有梯子的用户; 挂了也无所谓)
        //
        // 这样即使将来换了节点, 只要旧节点还在服务, 就能把新地址推给玩家。
        private const string EndpointsPath = "/api/endpoints";
        private const string LegacyRawUrl =
            "https://raw.githubusercontent.com/DBJD-CR/PeakCSR/main/shared/cloud-endpoints.json";

        // 远程拉取的超时与缓存窗口
        private const int FetchTimeoutSeconds = 20;
        // 成功拉到后的内存缓存有效期: 一次游戏会话内不必反复拉
        private const float ResolvedTtlSeconds = 600f;

        private static string _cachedPrimary;
        private static string _cachedFallback;
        // 远程可选下发: 有序通道列表 (新客户端用, 旧客户端只看 primary/fallback)
        private static readonly System.Collections.Generic.List<string> _cachedRelays =
            new System.Collections.Generic.List<string>();
        private static float _cachedAt = -999f;
        private static bool _fetchInFlight;

        // 本地磁盘缓存: 让玩家在完全离线时也能用上次成功的地址
        private const string CacheFileName = "cloud-endpoints.cache.json";

        private static string CachePathForRead
        {
            get
            {
                try { return PcsrDataPaths.Resolve(CacheFileName); }
                catch { return null; }
            }
        }

        private static string CachePathForWrite
        {
            get
            {
                try { return PcsrDataPaths.PrepareSave(CacheFileName); }
                catch { return null; }
            }
        }

        // 读取远程配置的地址 (可能为空 = 尚未持有)
        public static string Primary
        {
            get
            {
                RefreshIfStale();
                // 远程没下发时回落到内置的官方优先中转
                return string.IsNullOrEmpty(_cachedPrimary) ? ModConfig.DefaultRelayUrl : _cachedPrimary;
            }
        }

        public static string Fallback
        {
            get
            {
                RefreshIfStale();
                return string.IsNullOrEmpty(_cachedFallback) ? ModConfig.LegacyWorkersDevUrl : _cachedFallback;
            }
        }

        // 自动模式的完整有序通道链 (去重后返回):
        //   远程 relays 数组 (若下发) -> primary -> fallback
        // 旧客户端只认 primary/fallback, 因此这里始终把两者补在末尾
        public static System.Collections.Generic.List<string> AutoChannels()
        {
            RefreshIfStale();
            System.Collections.Generic.List<string> list = new System.Collections.Generic.List<string>();
            AddUnique(list, _cachedRelays);
            AddUnique(list, Primary);
            AddUnique(list, Fallback);
            // 官方优先中转永远排在第一位
            AddUnique(list, ModConfig.DefaultRelayUrl);
            return list;
        }

        private static void AddUnique(System.Collections.Generic.List<string> list, System.Collections.Generic.IEnumerable<string> items)
        {
            if (items == null) return;
            foreach (string item in items)
            {
                string s = SanitizeUrl(item);
                if (string.IsNullOrEmpty(s)) continue;
                bool exists = false;
                for (int i = 0; i < list.Count; i++)
                {
                    if (string.Equals(list[i], s, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
                }
                if (!exists) list.Add(s);
            }
        }

        private static void AddUnique(System.Collections.Generic.List<string> list, string item)
        {
            if (string.IsNullOrEmpty(item)) return;
            AddUnique(list, new string[] { item });
        }

        // 首次调用时同步加载磁盘缓存(保证同步可用), 同时后台起协程拉远程
        public static void Bootstrap()
        {
            try
            {
                LoadDiskCache();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取云端接入点缓存失败: " + ex.Message);
            }
        }

        // 由外部每帧或低频调用; 内部自己控频
        public static void RefreshIfStale()
        {
            if (_fetchInFlight) return;
            if (Time.realtimeSinceStartup - _cachedAt < ResolvedTtlSeconds) return;
            _cachedAt = Time.realtimeSinceStartup;   // 先占位, 避免失败时被反复触发
            try
            {
                CloudEndpointFetchHost.Ensure();
                _fetchInFlight = true;
                CloudEndpointFetchHost.Instance.StartCoroutine(FetchRoutine());
            }
            catch (Exception ex)
            {
                _fetchInFlight = false;
                PcsrLog.LogWarning("[PeakCSR] 启动云端接入点拉取失败: " + ex.Message);
            }
        }

        // 注意: yield return 不能出现在 try-catch 里 (C# 编译器限制),
        // 所以发送请求这步只能裸写, 失败由 request.result 判断而不是异常。
        private static IEnumerator FetchRoutine()
        {
            // ===== 第一优先: 问当前接入点自己 =====
            string baseUrl = "";
            try
            {
                if (Plugin.Instance != null && Plugin.Instance.CloudApiUrl != null)
                {
                    baseUrl = (Plugin.Instance.CloudApiUrl.Value ?? "").Trim().TrimEnd('/');
                }
            }
            catch
            {
            }
            // cfg 被置空时, 用内置默认值作为"当前接入点"
            if (string.IsNullOrEmpty(baseUrl))
            {
                baseUrl = ModConfig.DefaultCloudApiUrl.TrimEnd('/');
            }

            bool got = false;

            if (!string.IsNullOrEmpty(baseUrl))
            {
                UnityWebRequest req = UnityWebRequest.Get(baseUrl + EndpointsPath);
                req.timeout = FetchTimeoutSeconds;
                req.SetRequestHeader("X-Pcsr-Client", "unity/" + Plugin.PluginVersion);
                yield return req.SendWebRequest();

                got = TryApply(req, "服务端下发");
                req.Dispose();
            }

            // ===== 第二优先: GitHub Raw (仅给有代理的用户兜底) =====
            if (!got)
            {
                UnityWebRequest raw = UnityWebRequest.Get(LegacyRawUrl);
                raw.timeout = FetchTimeoutSeconds;
                yield return raw.SendWebRequest();
                TryApply(raw, "GitHub Raw");
                raw.Dispose();
            }

            _fetchInFlight = false;
        }

        // 尝试解析一个响应; 返回是否成功应用
        private static bool TryApply(UnityWebRequest req, string source)
        {
            if (req == null) return false;
            if (req.result != UnityWebRequest.Result.Success || req.downloadHandler == null)
            {
                // 拉不到不是错误: 继续用缓存或内置默认值
                PcsrLog.LogInfo("[PeakCSR] 云端接入点(" + source + ")拉取失败: " + req.error);
                return false;
            }
            try
            {
                ApplyRemoteJson(req.downloadHandler.text, true);
                return true;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 解析云端接入点(" + source + ")失败: " + ex.Message);
                return false;
            }
        }

        // 解析并应用远程 JSON; persist=true 时同时写磁盘缓存
        private static void ApplyRemoteJson(string json, bool persist)
        {
            if (string.IsNullOrEmpty(json)) return;
            JObject root;
            try
            {
                root = JObject.Parse(json);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 云端接入点 JSON 格式错误: " + ex.Message);
                return;
            }

            string primary = SanitizeUrl(Str(root, "primary"));
            string fallback = SanitizeUrl(Str(root, "fallback"));

            bool changed = false;
            if (!string.IsNullOrEmpty(primary) && !string.Equals(primary, _cachedPrimary, StringComparison.OrdinalIgnoreCase))
            {
                _cachedPrimary = primary;
                changed = true;
            }
            if (!string.IsNullOrEmpty(fallback) && !string.Equals(fallback, _cachedFallback, StringComparison.OrdinalIgnoreCase))
            {
                _cachedFallback = fallback;
                changed = true;
            }

            // 可选 relays 数组: 只做覆盖不追加, 缺省时不影响 primary/fallback 的旧逻辑
            JArray relays = root["relays"] as JArray;
            if (relays != null)
            {
                System.Collections.Generic.List<string> parsed = new System.Collections.Generic.List<string>();
                for (int i = 0; i < relays.Count; i++)
                {
                    string s = SanitizeUrl(relays[i] != null ? relays[i].ToString() : "");
                    if (!string.IsNullOrEmpty(s)) parsed.Add(s);
                }
                if (!SequenceEqual(_cachedRelays, parsed))
                {
                    _cachedRelays.Clear();
                    _cachedRelays.AddRange(parsed);
                    changed = true;
                }
            }

            if (changed)
            {
                PcsrLog.LogInfo("[PeakCSR] 云端接入点已更新: primary=" + _cachedPrimary + " fallback=" + _cachedFallback);
            }
            if (persist) SaveDiskCache();
        }

        // 只接受 http/https 且能构成合法主机的地址
        private static string SanitizeUrl(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.Trim();
            if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return "";
            }
            // 去掉误填的 /api 后缀, 与 CloudLadderClient 的归一逻辑保持一致
            int apiIdx = s.IndexOf("/api/", StringComparison.OrdinalIgnoreCase);
            if (apiIdx > 0) s = s.Substring(0, apiIdx);
            s = s.TrimEnd('/');
            // 至少要有个点或本地地址, 防止填成 "https://" 这种残废值
            string hostPart = s.Substring(s.IndexOf("://") + 3);
            if (hostPart.Length == 0) return "";
            return s;
        }

        private static bool SequenceEqual(System.Collections.Generic.List<string> a, System.Collections.Generic.List<string> b)
        {
            if (a == null || b == null) return a == b;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        private static string Str(JToken t, string key)
        {
            if (t == null) return "";
            JToken v = t[key];
            if (v == null || v.Type == JTokenType.Null) return "";
            try { return v.ToString(); } catch { return ""; }
        }

        private static void LoadDiskCache()
        {
            string path = CachePathForRead;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                ApplyRemoteJson(json, false);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 云端接入点缓存损坏已忽略: " + ex.Message);
            }
        }

        private static void SaveDiskCache()
        {
            string path = CachePathForWrite;
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                JArray relays = new JArray();
                for (int i = 0; i < _cachedRelays.Count; i++) relays.Add(_cachedRelays[i]);
                JObject o = new JObject
                {
                    ["primary"] = _cachedPrimary ?? "",
                    ["fallback"] = _cachedFallback ?? "",
                    ["relays"] = relays,
                    ["savedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                File.WriteAllText(path, o.ToString(), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                PcsrLog.LogInfo("[PeakCSR] 写入接入点缓存失败(不影响运行): " + ex.Message);
            }
        }
    }

    // 单纯用来跑协程的宿主 (静态类不能 yield)
    public sealed class CloudEndpointFetchHost : MonoBehaviour
    {
        public static CloudEndpointFetchHost Instance { get; private set; }

        public static void Ensure()
        {
            if (Instance != null) return;
            GameObject go = new GameObject("PeakCSR_EndpointFetch");
            DontDestroyOnLoad(go);
            Instance = go.AddComponent<CloudEndpointFetchHost>();
        }

        private void Awake()
        {
            Instance = this;
        }
    }
}
