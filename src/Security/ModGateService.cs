using System;
using System.Collections.Generic;
using System.Reflection;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 模组集校验的运行时门面
    //
    // 纯判定逻辑在 ModSetGuard (Core 层, 无 Unity 依赖), 这里只负责:
    //   1) 采集进程内已加载的插件
    //   2) 判定白名单三态 (曾经拉到过 / 从未拉到)
    //   3) 缓存结论, 供排队前门闩与握手共用
    public static class ModGateService
    {
        // 白名单是否曾经成功拉到过内容
        // ModAllowlistService 是异步拉的, 启动后一段时间内 Allowed 可能为空
        private static bool _allowlistEverLoaded;
        // 最近一次观察到的白名单条目数, 仅用于诊断
        private static int _allowlistLastCount;
        // 上一次触发重算时的白名单版本与条目数: 变了就说明名单刷新过
        private static int _lastEvaluatedAllowlistCount = -1;
        private static int _lastEvaluatedAllowlistVersion = -1;

        private static bool _collected;
        private static List<ModEntry> _loadedMods = new List<ModEntry>();
        // 无 BepInPlugin 声明的外来程序集名 (诊断用: 它们没有 GUID, 无法参与白名单判定)
        private static readonly List<string> _guidlessAssemblies = new List<string>();

        // 本机违规集缓存: 只在第一次判定时算, 之后复用
        // 理由: 插件集在运行时几乎不会变化, 反复重扫是纯浪费
        private static bool _evaluated;
        private static List<ModViolation> _violations = new List<ModViolation>();
        // 判定是否"有权下结论"
        private static bool _decidable;

        // 白名单快照的复查间隔
        private const float SnapshotPollSeconds = 1f;
        private static float _nextSnapshotPoll = -1f;

        // 让 Plugin.Update 驱动一次: 观察 PCSR 自持白名单是否到货或版本变化
        public static void Tick()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextSnapshotPoll) return;
                _nextSnapshotPoll = now + SnapshotPollSeconds;

                ModAllowlistStore.EnsureInitialized();
                int count = ModAllowlistStore.Count;
                int version = ModAllowlistStore.Version;
                _allowlistLastCount = count;
                if (count > 0) _allowlistEverLoaded = true;

                if (version != _lastEvaluatedAllowlistVersion || count != _lastEvaluatedAllowlistCount)
                {
                    _lastEvaluatedAllowlistVersion = version;
                    _lastEvaluatedAllowlistCount = count;
                    Invalidate();
                }
            }
            catch
            {
            }
        }

        // 采集已加载插件。幂等, 只在第一次真正扫描
        private static void EnsureCollected()
        {
            if (_collected) return;
            _collected = true;

            try
            {
                List<ModEntry> mods = ModInventory.GetMods();
                if (mods != null) _loadedMods = mods;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取已加载模组清单失败 (模组校验将不产生判定): " + ex.Message);
                _loadedMods = new List<ModEntry>();
            }

            CollectGuidlessAssemblies();
        }

        // 补扫"没有 BepInPlugin 声明"的程序集
        //
        // 它们没有 GUID, 无法进白名单比对, 因此绝不参与判定, 只作为诊断线索。
        // 典型来源: 纯 Harmony 补丁包、被模组塞进 plugins 的依赖 dll
        private static void CollectGuidlessAssemblies()
        {
            try
            {
                string pluginPath = "";
                try { pluginPath = BepInEx.Paths.PluginPath ?? ""; } catch { }
                if (string.IsNullOrEmpty(pluginPath)) return;

                Assembly self = typeof(ModGateService).Assembly;
                Assembly[] all = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < all.Length; i++)
                {
                    Assembly a = all[i];
                    if (a == null || a == self || a.IsDynamic) continue;
                    string loc;
                    try { loc = a.Location ?? ""; } catch { continue; }
                    if (loc.Length == 0) continue;
                    if (loc.IndexOf(pluginPath, StringComparison.OrdinalIgnoreCase) < 0) continue;

                    string name = a.GetName().Name ?? "";
                    if (name.Length == 0) continue;
                    // 已经在 PluginInfos 里的(有 GUID)不重复记录
                    bool known = false;
                    for (int j = 0; j < _loadedMods.Count; j++)
                    {
                        if (_loadedMods[j] != null
                            && string.Equals(_loadedMods[j].guid, name, StringComparison.Ordinal)) { known = true; break; }
                    }
                    if (!known) _guidlessAssemblies.Add(name);
                }

                if (_guidlessAssemblies.Count > 0)
                {
                    PcsrLog.LogInfo("[PeakCSR] 检测到 " + _guidlessAssemblies.Count
                        + " 个无 BepInPlugin 声明的外来程序集 (不参与白名单判定): "
                        + string.Join(", ", _guidlessAssemblies.ToArray()));
                }
            }
            catch
            {
            }
        }

        // 本机违规集。返回 true 表示"可以下结论"
        // 结果会缓存: 排队前判定、握手发包含多个调用方共用同一份
        public static bool TryGetLocalViolations(out List<ModViolation> violations)
        {
            if (!_evaluated)
            {
                EnsureCollected();
                Tick();

                ModAllowlistState state = _allowlistEverLoaded
                    ? ModAllowlistState.Loaded
                    : ModAllowlistState.NeverLoaded;

                List<ModViolation> tmp;
                _decidable = ModSetGuard.TryEvaluate(
                    _loadedMods, ModAllowlistStore.IsAllowed, state,
                    Plugin.PluginGuid, out tmp);
                _violations = tmp ?? new List<ModViolation>();
                _evaluated = true;

                if (!_decidable)
                {
                    PcsrLog.LogInfo("[PeakCSR] 模组校验: 白名单尚未到货, 本局不作判定"
                        + " (已加载 " + _loadedMods.Count + " 个插件)。");
                }
                else if (_violations.Count > 0)
                {
                    PcsrLog.LogWarning("[PeakCSR] 模组校验: 发现 " + _violations.Count
                        + " 个不在白名单的模组: " + ModSetGuard.Describe(_violations, 8));
                }
                else
                {
                    PcsrLog.LogInfo("[PeakCSR] 模组校验: 全部 " + _loadedMods.Count + " 个插件均在白名单内。");
                }
            }

            violations = _violations;
            return _decidable;
        }

        // 白名单变化后强制重算 (例如云端 30 分钟刷新拿到了新名单)
        public static void Invalidate()
        {
            _evaluated = false;
            _violations = new List<ModViolation>();
        }

        // 握手用: 本机违规集紧凑编码 (空串表示合规)
        public static string EncodeLocalViolations()
        {
            List<ModViolation> v;
            if (!TryGetLocalViolations(out v)) return "";   // 无法判定时不上报, 避免误判对手
            return ModSetGuard.EncodeViolations(v, 8);
        }

        // 本机是否有确定存在的违规 (排队前门闩用它)
        public static bool HasConfirmedViolations(out List<ModViolation> violations)
        {
            bool decidable = TryGetLocalViolations(out violations);
            return decidable && ModSetGuard.HasViolation(violations);
        }

        public static bool Decidable { get { return _decidable; } }
        public static int LoadedModCount { get { return _loadedMods.Count; } }
        public static int AllowlistCount { get { return _allowlistLastCount; } }
        public static bool AllowlistEverLoaded { get { return _allowlistEverLoaded; } }
    }
}
