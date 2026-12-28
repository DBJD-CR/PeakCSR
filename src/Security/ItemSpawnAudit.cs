using System;
using System.Collections.Generic;
using HarmonyLib;
using Photon.Pun;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 对局内道具实例化观测 (第 4 层)
    //
    // 只做观测与标记, 绝不阻断任何生成流程
    //
    // 判定链: 实际实例化的道具名 vs 当前游戏版本的原版清单
    //   不在清单里 = 可疑, 但还要看来源:
    //     调用方是 Assembly-CSharp (游戏本体) -> 可能是远端同步/版本差异, 降级
    //     调用方是外来程序集且本机有违规模组 -> L1 标记
    public static class ItemSpawnAudit
    {
        // 每局最多收集这么多条样本, 防止异常局把战报撑爆
        private const int MaxSamples = 16;
        // 单条样本名字长度上限
        private const int MaxNameLength = 48;

        // 本局收集到的可疑样本
        private static readonly List<string> _samples = new List<string>();
        // 本局是否已经上报过"本机生成链路被外来程序集注入"
        private static bool _foreignInjected;

        // 旁观视角下收到的可疑道具 (来源是游戏本体, 多半是别人同步过来的)
        // 这不是本机的问题, 但正好是"被人刷东西"的直接痕迹, 单独记一份
        private static readonly List<string> _peerSamples = new List<string>();
        private static bool _peerAnomaly;

        // 局结束时重置 (由 MatchCoordinator.StartNewSession 调)
        public static void Reset()
        {
            _samples.Clear();
            _foreignInjected = false;
            _peerSamples.Clear();
            _peerAnomaly = false;
            VanillaItemBaseline.ResetReported();
        }

        // 局内是否观测到"别人同步到我这里"的可疑道具
        public static bool HasPeerAnomaly { get { return _peerAnomaly; } }

        public static string[] GetPeerSamples()
        {
            if (_peerSamples.Count == 0) return new string[0];
            return _peerSamples.ToArray();
        }

        // 记一条旁观视角样本 (去重后追加, 数量有上限)
        private static void RecordPeerSample(string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            _peerAnomaly = true;
            if (!VanillaItemBaseline.MarkReported(name)) return;
            if (_peerSamples.Count >= MaxSamples) return;
            if (name.Length > MaxNameLength) name = name.Substring(0, MaxNameLength);
            _peerSamples.Add(name);
            PcsrLog.LogWarning("[PeakCSR] 对局中收到基线外的同步道具: " + name
                + " (来源为游戏本体, 疑似被人刷进来)");
        }

        // 本局可疑样本副本 (上送战报时取)
        public static string[] GetSamples()
        {
            if (_samples.Count == 0) return new string[0];
            return _samples.ToArray();
        }

        // 本机生成链路是否被外来程序集介入过
        public static bool ForeignInjected { get { return _foreignInjected; } }

        public static bool HasEvidence
        {
            get { return _samples.Count > 0 && _foreignInjected; }
        }

        // 只有处于 PCSR 对局内(含旁观)才需要采集调用栈, 普通原版/练习外场景零开销跳过
        public static bool NeedsAudit
        {
            get
            {
                try
                {
                    if (PcsrLiveRaceGate.IsRacerView()) return true;
                    return IsInsidePcsrMatch();
                }
                catch { return false; }
            }
        }

        // 观测入口: 只在实际生成了道具时调用
        public static void Observe(string rawName, string foreignCaller)
        {
            if (string.IsNullOrEmpty(rawName)) return;

            // 选手视角: 走完整的本机判定
            // 旁观视角: 本机确实在一场 PCSR 对局里, 但当前不是选手
            //           (例如被人拉进房间、或赛后观战) 这时远端同步过来的
            //           可疑道具是我们唯一的线索, 也必须收下来
            bool racerView = PcsrLiveRaceGate.IsRacerView();
            bool peerView = !racerView && IsInsidePcsrMatch();
            if (!racerView && !peerView) return;

            string name = VanillaItemBaseline.Normalize(rawName);
            if (name.Length == 0) return;
            // 只关心道具 prefab, 场景装饰与 FakeItem 不算
            if (!LooksLikeItem(name)) return;

            string gameVersion = "";
            try { gameVersion = MapCatalog.GameVersion ?? ""; } catch { }

            List<string> unknown;
            VanillaItemBaseline.Verdict v = VanillaItemBaseline.Check(
                gameVersion, new string[] { name }, out unknown);

            // 基线不可用 (版本桶缺失/文件缺失): 只记录, 不产生任何判定
            if (v == VanillaItemBaseline.Verdict.Unavailable) return;
            if (v != VanillaItemBaseline.Verdict.Suspicious) return;

            bool foreign = !string.IsNullOrEmpty(foreignCaller);
            // 来源是游戏本体: 不是本机生成链路的问题
            if (!foreign)
            {
                // 旁观视角下这就是"别人把东西刷到我面前"的痕迹, 单独记一份
                if (peerView)
                {
                    RecordPeerSample(name);
                    return;
                }
                // 选手视角: 可能只是远端同步, 不能算本机问题, 降级为只记日志
                if (VanillaItemBaseline.MarkReported(name))
                {
                    PcsrLog.LogInfo("[PeakCSR] 未在基线中的道具 (来源为本体, 不判定): " + name);
                }
                return;
            }

            // 来源是外来程序集 + 名字不在基线: 这才是真正的 L1 证据
            _foreignInjected = true;
            if (VanillaItemBaseline.MarkReported(name) && _samples.Count < MaxSamples)
            {
                string entry = name;
                if (entry.Length > MaxNameLength) entry = entry.Substring(0, MaxNameLength);
                _samples.Add(entry);
                PcsrLog.LogWarning("[PeakCSR] 检测到外来程序集生成的原版清单外道具: "
                    + entry + " (调用方: " + foreignCaller + ")");
            }
        }

        // 本机是否正处在一场 PCSR 对局之中 (不区分是选手还是旁观)
        private static bool IsInsidePcsrMatch()
        {
            try { return MatchCoordinator.IsCurrentPeakCsrMatch(); }
            catch { return false; }
        }

        // 是否看起来是道具 prefab 而不是场景装饰
        // 道具 prefab 在 Photon 里的路径是 0_Items/*, 名字本身是裸 prefab 名
        private static bool LooksLikeItem(string name)
        {
            // 场景装饰/伪道具: FakeItem 系列没有 itemID, 不会进 ItemDatabase
            if (name.IndexOf("FakeItem", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return true;
        }
    }

    // 挂点 A: Spawner.SpawnItems 的返回值就是本次生成的 PhotonView 列表
    // 这是"箱子开奖"最精确的收集点
    [HarmonyPatch(typeof(Spawner), "SpawnItems")]
    public static class ItemSpawnAuditSpawnerPatch
    {
        // 只在房主端生成, 因此这里拿到的一定是"本机决定生成的"
        public static void Postfix(List<PhotonView> __result)
        {
            try
            {
                if (__result == null || __result.Count == 0) return;
                if (!ItemSpawnAudit.NeedsAudit) return;
                string caller = ItemSpawnAuditCaller.Resolve();
                for (int i = 0; i < __result.Count; i++)
                {
                    PhotonView pv = __result[i];
                    if (pv == null) continue;
                    // 取一次名字即可; itemID 反查留待需要时再做
                    ItemSpawnAudit.Observe(pv.gameObject != null ? pv.gameObject.name : "", caller);
                }
            }
            catch
            {
            }
        }
    }

    // 挂点 B: 单件生成器 (地面道具等), 返回值即本次生成结果
    [HarmonyPatch(typeof(SingleItemSpawner), "TrySpawnItems")]
    public static class ItemSpawnAuditSinglePatch
    {
        public static void Postfix(List<PhotonView> __result)
        {
            ItemSpawnAuditCollector.Consume(__result);
        }
    }

    // 挂点 C: Spawner.TrySpawnItems (带 spawnOnStart 概率判定的生成源)
    [HarmonyPatch(typeof(Spawner), "TrySpawnItems")]
    public static class ItemSpawnAuditSpawnerTryPatch
    {
        public static void Postfix(List<PhotonView> __result)
        {
            ItemSpawnAuditCollector.Consume(__result);
        }
    }

    // 挂点 A/B/C 共用的消费逻辑
    internal static class ItemSpawnAuditCollector
    {
        public static void Consume(List<PhotonView> views)
        {
            try
            {
                if (views == null || views.Count == 0) return;
                if (!ItemSpawnAudit.NeedsAudit) return;
                string caller = ItemSpawnAuditCaller.Resolve();
                for (int i = 0; i < views.Count; i++)
                {
                    PhotonView pv = views[i];
                    if (pv == null || pv.gameObject == null) continue;
                    ItemSpawnAudit.Observe(pv.gameObject.name, caller);
                }
            }
            catch
            {
            }
        }
    }

    // 调用方归属判定
    //
    // 复用 RANKED SentinelPatches.ForeignCaller 的思路: 遍历调用栈,
    // 找出第一个既不属于游戏本体也不属于 Unity/Photon/Harmony 的帧。
    // 找不到 = 调用来自游戏本体 (远端同步/正常生成)
    internal static class ItemSpawnAuditCaller
    {
        private static System.Reflection.Assembly _gameAssembly;
        private static System.Reflection.Assembly _selfAssembly;
        private static int _resolveFrame = int.MinValue;
        private static string _resolveCached;

        public static string Resolve()
        {
            try
            {
                // Spawner.SpawnItems 与 TrySpawnItems 等重载会嵌套命中同一批道具, 同帧共享一次调用栈解析
                int frame = Time.frameCount;
                if (frame == _resolveFrame) return _resolveCached;
                _resolveFrame = frame;
                _resolveCached = ResolveUncached();
                return _resolveCached;
            }
            catch
            {
                return null;
            }
        }

        private static string ResolveUncached()
        {
            try
            {
                if (_gameAssembly == null) _gameAssembly = typeof(Character).Assembly;
                if (_selfAssembly == null) _selfAssembly = typeof(ItemSpawnAuditCaller).Assembly;

                System.Diagnostics.StackTrace st = new System.Diagnostics.StackTrace(false);
                for (int i = 0; i < st.FrameCount; i++)
                {
                    System.Reflection.MethodBase mb = st.GetFrame(i)?.GetMethod();
                    Type t = mb?.DeclaringType;
                    if (mb == null || t == null) continue;

                    System.Reflection.Assembly asm = t.Assembly;
                    if (asm == _gameAssembly) return null;      // 本体: 不判定
                    if (asm == _selfAssembly) continue;         // 自身: 跳过
                    if (IsIgnored(t, asm)) continue;            // 框架层: 跳过

                    string methodName = mb.Name;
                    if (methodName == "MoveNext" && t.Name.StartsWith("<", StringComparison.Ordinal))
                    {
                        int end = t.Name.IndexOf('>');
                        methodName = end > 1 ? t.Name.Substring(1, end - 1) : t.Name;
                    }
                    string typeName = (t.DeclaringType ?? t).Name;
                    return typeName + "." + methodName + " [" + (asm.GetName().Name ?? "") + "]";
                }
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsIgnored(Type type, System.Reflection.Assembly asm)
        {
            string ns = type.Namespace ?? "";
            if (ns.StartsWith("HarmonyLib", StringComparison.Ordinal)) return true;
            if (ns.StartsWith("Photon", StringComparison.Ordinal)) return true;
            if (ns.StartsWith("ExitGames", StringComparison.Ordinal)) return true;

            string an = asm.GetName().Name ?? "";
            if (an.StartsWith("UnityEngine", StringComparison.Ordinal)) return true;
            if (an.StartsWith("Unity.", StringComparison.Ordinal)) return true;
            if (an.StartsWith("Photon", StringComparison.Ordinal)) return true;
            if (an.StartsWith("mscorlib", StringComparison.Ordinal)) return true;
            if (an.StartsWith("System", StringComparison.Ordinal)) return true;
            if (an.StartsWith("0Harmony", StringComparison.Ordinal)) return true;
            if (an.StartsWith("BepInEx", StringComparison.Ordinal)) return true;
            return false;
        }
    }
}
