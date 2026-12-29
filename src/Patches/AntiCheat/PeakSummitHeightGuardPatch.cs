using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace PeakCSR
{
    // 登顶判定的高度闸门 (L1) + 合法登顶锁存 (L2 依据)
    //
    // 这里补一条: 判定那一刻的 Y 不得低于峰顶点 Y - tol
    //
    // 锁存按玩家分开
    public static class SummitHeightGuard
    {
        // 峰顶高度容差 (米)
        public const float HeightTolerance = 250f;

        // 玩家键 -> 是否已在合法高度通过登顶判定
        private static readonly Dictionary<int, bool> _summited = new Dictionary<int, bool>();

        // 峰顶基准 Y 缓存
        private static float _peakY;
        private static bool _peakYValid;

        // L1 闸门本局是否真的执行过
        private static bool _gateAlive;

        public static bool GateAlive { get { return _gateAlive; } }

        public static void MarkGateAlive()
        {
            _gateAlive = true;
        }

        public static void Reset()
        {
            _summited.Clear();
            _probePassLogged = false;
            _probeFailLogged = false;
            _peakY = 0f;
            _peakYValid = false;
            _gateAlive = false;
        }

        // 玩家键: 优先 photonView.ViewID, 取不到时退回实例 ID
        private static int KeyOf(Character c)
        {
            try
            {
                if (c.photonView != null) return c.photonView.ViewID;
            }
            catch
            {
            }
            return c.GetInstanceID();
        }

        public static bool HasAnySummitLatch()
        {
            return _summited.Count > 0;
        }

        public static bool IsSummited(Character c)
        {
            if (c == null) return false;
            bool v;
            return _summited.TryGetValue(KeyOf(c), out v) && v;
        }

        public static void MarkSummited(Character c, string reason)
        {
            if (c == null) return;
            int key = KeyOf(c);
            if (_summited.ContainsKey(key)) return;
            _summited[key] = true;
            PcsrLog.LogInfo("[PeakCSR] 合法登顶已锁存 (" + reason + ")。");
        }

        // 反查 position 属于哪个玩家
        public static Character FindOwner(Vector3 position)
        {
            try
            {
                List<Character> all = Character.AllCharacters;
                if (all == null) return null;
                Character best = null;
                float bestSq = 4f;
                for (int i = 0; i < all.Count; i++)
                {
                    Character ch = all[i];
                    if (ch == null || ch.data == null) continue;
                    float sq = (ch.Center - position).sqrMagnitude;
                    if (sq < bestSq)
                    {
                        bestSq = sq;
                        best = ch;
                    }
                }
                return best;
            }
            catch
            {
                return null;
            }
        }

        // 本局是否"爬顶峰完赛"
        //
        // 判定优先级:
        //   1) 锚点链末点 IsSummit (最精确, 跟随真实路线语义)
        //   2) 取不到时退回硬规则 route <= 0 || route >= 4
        public static bool IsSummitFinishRoute()
        {
            try
            {
                int route = 0;
                if (RunSettings.isMiniRun)
                {
                    route = (int)RunSettings.GetValue(RunSettings.SETTINGTYPE.MiniRunBiome) + 1;
                }

                // 硬规则兜底值, 任何一步取不到都用它
                bool fallback = route <= 0 || route >= 4;

                MatchCoordinator mc = MatchCoordinator.Instance;
                IRankedPeakGateway gw = mc != null ? mc.Gateway : null;
                if (gw == null) return fallback;

                ProgressAnchor[] anchors;
                if (!gw.TryGetRouteAnchors(route, out anchors)) return fallback;
                if (anchors == null || anchors.Length == 0) return fallback;
                return anchors[anchors.Length - 1].IsSummit;
            }
            catch
            {
                return false;
            }
        }

        // 高度闸门是否适用
        public static bool HeightGateApplies()
        {
            try
            {
                if (IsInNadir()) return false;
                return IsSummitFinishRoute();
            }
            catch
            {
                return true;
            }
        }

        public static bool IsInNadir()
        {
            try
            {
                MapHandler mh = MapHandler.Instance;
                return mh != null && mh.inNadir;
            }
            catch
            {
                return false;
            }
        }

        // 读取峰顶基准 Y; 取不到返回 false, 调用方必须放弃否决
        public static bool TryGetPeakY(out float peakY)
        {
            peakY = _peakY;
            if (_peakYValid) return true;

            try
            {
                MountainProgressHandler handler = MountainProgressHandler.Instance;
                if (handler == null || handler.progressPoints == null) return false;
                if (handler.progressPoints.Length == 0) return false;

                // 优先按段名真值找 PEAK 点
                float found = float.MinValue;
                for (int i = 0; i < handler.progressPoints.Length; i++)
                {
                    MountainProgressHandler.ProgressPoint p = handler.progressPoints[i];
                    if (p == null || p.transform == null) continue;
                    if (!string.Equals(BiomeSegmenter.NormalizeTitle(p.title), "PEAK", StringComparison.Ordinal)) continue;
                    found = p.transform.position.y;
                    break;
                }

                // 退路: 用本体 IsAtPeak 自己的参照点
                if (found == float.MinValue)
                {
                    MountainProgressHandler.ProgressPoint last =
                        handler.progressPoints[handler.progressPoints.Length - 1];
                    if (last == null || last.transform == null) return false;
                    found = last.transform.position.y;
                }

                if (found == float.MinValue) return false;

                _peakY = found;
                _peakYValid = true;
                peakY = found;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool PassesHeight(Vector3 position, out float peakY)
        {
            peakY = 0f;
            if (!TryGetPeakY(out peakY)) return true;
            return position.y >= peakY - HeightTolerance;
        }

        // 探针: 通过 / 拒绝各打一次
        private static bool _probePassLogged;
        private static bool _probeFailLogged;

        public static void ProbeOnce(Vector3 position, float peakY, bool pass)
        {
            if (pass ? _probePassLogged : _probeFailLogged) return;
            if (pass) _probePassLogged = true;
            else _probeFailLogged = true;

            PcsrLog.LogInfo("[PeakCSR] 登顶探针(" + (pass ? "通过" : "拒绝") + "): 坐标Y="
                + position.y.ToString("F1")
                + " 峰顶点Y=" + peakY.ToString("F1")
                + " 差=" + (position.y - peakY).ToString("F1")
                + " 闸门=" + (peakY - HeightTolerance).ToString("F1"));
        }
    }

    // L1: 拦截 IsAtPeak 本体结论
    [HarmonyPatch(typeof(MountainProgressHandler), "IsAtPeak", new Type[] { typeof(Vector3) })]
    public static class IsAtPeakHeightGatePatch
    {
        public static void Postfix(Vector3 position, ref bool __result)
        {
            try
            {
                // 静态闸门: 只在 PCSR 赛制下生效
                if (!MatchCoordinator.IsCurrentCsrRun()) return;

                // 挂点存活证明: 供 L2 判断能否作废
                SummitHeightGuard.MarkGateAlive();

                // 尚未有任何玩家合法登顶锁存时, 原版判定为 false 即可直接返回, 省去每帧遍历全角色找 owner
                if (!SummitHeightGuard.HasAnySummitLatch() && !__result) return;

                // 反查 owner, 用于按玩家锁存
                Character owner = SummitHeightGuard.FindOwner(position);

                // 该玩家已合法登顶: 之后一律放行, 不再看高度
                if (owner != null && SummitHeightGuard.IsSummited(owner))
                {
                    __result = true;
                    return;
                }

                // 本体判据不成立时没有争议
                if (!__result) return;

                // 天底 / 非顶峰收尾路线不适用高度闸门
                if (!SummitHeightGuard.HeightGateApplies()) return;

                float peakY;
                bool pass = SummitHeightGuard.PassesHeight(position, out peakY);
                SummitHeightGuard.ProbeOnce(position, peakY, pass);
                if (pass)
                {
                    // 高度达标即锁存该玩家, 此后掉下山也仍然算赢
                    if (owner != null) SummitHeightGuard.MarkSummited(owner, "is_at_peak_height_ok");
                    return;
                }

                // 高度非法: 驳回本体结论并留硬证据
                __result = false;
                ExploitGuard.ReportHard("peak_below_summit_height", position,
                    "z 已越过峰顶线但高度不足, 峰顶Y=" + peakY.ToString("F0")
                    + " 当前Y=" + position.y.ToString("F0"));
            }
            catch
            {
            }
        }
    }

    // L2: 在合法高度上通过登顶判定的那一刻锁存
    [HarmonyPatch(typeof(Character), "CheckWinCondition", new Type[] { typeof(Character) })]
    public static class SummitLatchPatch
    {
        public static bool Prefix(Character c, ref bool __result)
        {
            try
            {
                if (!MatchCoordinator.IsCurrentCsrRun()) return true;
                if (c == null || c.data == null) return true;
                if (!c.IsLocal) return true;

                // 已合法登顶: 交回原方法
                if (SummitHeightGuard.IsSummited(c)) return true;

                // 只有迷你跑才走这条绕过 IsAtPeak 的分支
                if (!RunSettings.isMiniRun) return true;
                // 天底走独立 Y 区间
                if (SummitHeightGuard.IsInNadir()) return true;
                // 点亮出口篝火完赛的单群系路线与登顶高度无关
                if (!SummitHeightGuard.IsSummitFinishRoute()) return true;
                // 已阵亡时原方法本就返回 false
                if (c.data.dead) return true;

                float peakY;
                if (!SummitHeightGuard.TryGetPeakY(out peakY))
                {
                    // 基准取不到时不否决玩家
                    SummitHeightGuard.MarkSummited(c, "minirun_no_peak_reference");
                    return true;
                }

                bool pass = c.Center.y >= peakY - SummitHeightGuard.HeightTolerance;
                SummitHeightGuard.ProbeOnce(c.Center, peakY, pass);

                if (pass)
                {
                    SummitHeightGuard.MarkSummited(c, "minirun_summit_height_ok");
                    return true;
                }

                // 高度不足: 驳回, 倒计时无法推进
                __result = false;
                ExploitGuard.ReportHard("peak_below_summit_height", c.Center,
                    "迷你跑顶峰路线: 高度不足, 峰顶Y=" + peakY.ToString("F0")
                    + " 当前Y=" + c.Center.y.ToString("F0"));
                return false;
            }
            catch
            {
                return true;
            }
        }

        public static void Postfix(Character c, ref bool __result)
        {
            try
            {
                if (!__result) return;
                if (!MatchCoordinator.IsCurrentCsrRun()) return;
                if (c == null || c.data == null) return;
                if (!c.IsLocal) return;
                if (SummitHeightGuard.IsSummited(c)) return;

                // 与登顶无关的完赛方式 (点亮出口篝火 / 天底) 不锁存
                if (!SummitHeightGuard.HeightGateApplies()) return;

                float peakY;
                if (!SummitHeightGuard.TryGetPeakY(out peakY))
                {
                    SummitHeightGuard.MarkSummited(c, "no_peak_reference");
                    return;
                }

                if (c.Center.y >= peakY - SummitHeightGuard.HeightTolerance)
                {
                    SummitHeightGuard.MarkSummited(c, "height_ok");
                }
                // 高度不足的情形已由 IsAtPeak 闸门在内部驳回
            }
            catch
            {
            }
        }
    }

    // L2: 胜方确认那一刻的兜底作废
    //
    // 唯一判据是 L1 在判定瞬间留下的锁存结果:
    //   走登顶完赛路线, 却从未在合法高度通过过判定 -> 高度非法
    // 作废动作不在这里执行: 留一条硬证据即可
    [HarmonyPatch(typeof(CharacterStats), "Win")]
    public static class SummitWinHeightFallbackPatch
    {
        // character 是 CharacterStats 的私有字段
        private static AccessTools.FieldRef<CharacterStats, Character> _character;
        private static bool _fieldFailed;

        public static void Postfix(CharacterStats __instance)
        {
            try
            {
                if (!MatchCoordinator.IsCurrentCsrRun()) return;

                // L1 没跑起来就一律不判, 否则挂点失效时会全量误杀
                if (!SummitHeightGuard.GateAlive) return;

                if (__instance == null) return;
                Character c = ResolveCharacter(__instance);
                if (c == null || !c.IsLocal) return;

                // 已合法锁存, 正常
                if (SummitHeightGuard.IsSummited(c)) return;

                // 与登顶无关的完赛方式不适用
                if (!SummitHeightGuard.HeightGateApplies()) return;

                // 走登顶完赛却从未锁存: 说明判定走了高度闸门之外的路径
                ExploitGuard.ReportHard("peak_summit_height_unlatch", c.Center,
                    "登顶完赛但从未在合法高度通过判定, 已作废本局");
            }
            catch
            {
            }
        }

        private static Character ResolveCharacter(CharacterStats instance)
        {
            if (_fieldFailed) return null;
            try
            {
                if (_character == null)
                {
                    _character = AccessTools.FieldRefAccess<CharacterStats, Character>("character");
                }
                return _character != null ? _character(instance) : null;
            }
            catch (Exception ex)
            {
                // 字段名随版本变化时整体停用, 反射失败不能反过来怀疑玩家
                _fieldFailed = true;
                PcsrLog.LogWarning("[PeakCSR] 登顶兜底补丁取不到角色字段, 已停用: " + ex.Message);
                return null;
            }
        }
    }

    // 换图时清空锁存与探针状态, 只在"真正发生初始化"时清
    [HarmonyPatch(typeof(MountainProgressHandler), "InitProgressPoints")]
    public static class SummitHeightGuardResetPatch
    {
        private static AccessTools.FieldRef<MountainProgressHandler, bool> _initialized;
        private static bool _fieldFailed;

        public static void Prefix(MountainProgressHandler __instance, out bool __state)
        {
            __state = true;   // 默认按"已初始化"处理, 即不清状态
            if (_fieldFailed) return;
            try
            {
                if (_initialized == null)
                {
                    _initialized = AccessTools.FieldRefAccess<MountainProgressHandler, bool>("_isInitialized");
                }
                if (_initialized != null) __state = _initialized(__instance);
            }
            catch (Exception ex)
            {
                _fieldFailed = true;
                PcsrLog.LogWarning("[PeakCSR] 登顶闸门重置钩子取不到初始化字段, 已停用: " + ex.Message);
            }
        }

        public static void Postfix(bool __state)
        {
            // 调用前已初始化 => 本次是被 _isInitialized 提前挡回的, 不清
            if (__state) return;
            SummitHeightGuard.Reset();
        }
    }
}
