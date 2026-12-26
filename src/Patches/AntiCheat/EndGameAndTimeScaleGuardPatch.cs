using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using PeakCSR.Practice;
using UnityEngine;

namespace PeakCSR
{
    // 完赛 RPC 与游戏时间流速护栏:
    // 1) 拦截非合法终点的 RPCEndGame (单群系站着直接结算 / 半山腰伪造完赛广播)
    // 2) 排位 PCSR 局中锁定 Time.timeScale 与 GameUtils.GetTimeScale() 一致, 防手动改 timeScale
    public static class EndGameTimeScaleGuard
    {
        // 点火时刻缓存: 篝火对象实例 ID -> 本机收到 Light_Rpc 的墙钟秒
        private static readonly Dictionary<int, float> _campfireLitAt =
            new Dictionary<int, float>();

        // 篝火终点点燃的 RPC 宽限窗口: 覆盖 Photon 广播到达与网络抖动
        private const float ExitCampfireGraceSeconds = 30f;

        public static void NoteCampfireLit(Campfire fire)
        {
            if (fire == null) return;
            try
            {
                _campfireLitAt[fire.GetInstanceID()] = Time.realtimeSinceStartup;
            }
            catch { }
        }

        private static bool IsMiniRunEndCampfire(Campfire fire)
        {
            try
            {
                if (!RunSettings.isMiniRun || fire == null) return false;
                int biome = RunSettings.GetValue(RunSettings.SETTINGTYPE.MiniRunBiome);
                return biome switch
                {
                    0 => fire.advanceToSegment == Segment.Tropics,
                    1 => fire.advanceToSegment == Segment.Alpine,
                    2 => fire.advanceToSegment == Segment.Caldera,
                    _ => false
                };
            }
            catch { return false; }
        }

        // 判断 RPCEndGame 在本机是否有合法触发源; 返回 false 表示应吞掉
        public static bool ValidateRpcEndGame(out string rejectReason)
        {
            rejectReason = "";
            try
            {
                // 非 PCSR 排位房完全不干预 (原版单人对局/练习房照常)
                if (!MatchCoordinator.IsCurrentPeakCsrMatch()) return true;
                if (PracticeRunFlag.IsActive) return true;

                bool miniRun = RunSettings.isMiniRun;
                bool inNadir = false;
                try { inNadir = MapHandler.Instance != null && MapHandler.Instance.inNadir; } catch { }
                if (inNadir) return true; // 天底门户传送完赛合法

                // 所有角色均已阵亡 (本体 CheckEndGame 全员死亡收尾)
                try
                {
                    List<Character> all = Character.AllCharacters;
                    if (all != null && all.Count > 0)
                    {
                        bool anyAlive = false;
                        for (int i = 0; i < all.Count; i++)
                        {
                            if (all[i] != null && all[i].data != null && !all[i].data.dead)
                            {
                                anyAlive = true;
                                break;
                            }
                        }
                        if (!anyAlive) return true;
                    }
                }
                catch { }

                float now = Time.realtimeSinceStartup;

                // 1) 近 30 秒内点过本路线的终点篝火 (单群系出口篝火合法完赛路径)
                if (_campfireLitAt.Count > 0)
                {
                    List<int> expired = null;
                    foreach (KeyValuePair<int, float> kv in _campfireLitAt)
                    {
                        if (now - kv.Value > ExitCampfireGraceSeconds)
                        {
                            if (expired == null) expired = new List<int>();
                            expired.Add(kv.Key);
                            continue;
                        }
                    }
                    if (expired != null) for (int i = 0; i < expired.Count; i++) _campfireLitAt.Remove(expired[i]);

                    Campfire[] fires = UnityEngine.Object.FindObjectsByType<Campfire>(FindObjectsSortMode.None);
                    if (fires != null)
                    {
                        for (int i = 0; i < fires.Length; i++)
                        {
                            Campfire f = fires[i];
                            if (f == null || !_campfireLitAt.ContainsKey(f.GetInstanceID())) continue;
                            // 迷你跑必须是该群系真正的出口篝火; 非迷你跑必须是推进段落的正常篝火且在峰顶附近
                            if (miniRun)
                            {
                                if (IsMiniRunEndCampfire(f)) return true;
                            }
                        }
                    }
                }

                // 2) 峰顶/直升机索降/合法高度 (单群系登顶路线 route>=4 与全山直升机完赛共用这条)
                try
                {
                    Character local = Character.localCharacter;
                    if (local != null && local.data != null && !local.data.dead)
                    {
                        // 已合法锁存登顶: 与 IsAtPeak 补丁同口径, 之后掉下山或撤离过场都不再追认
                        if (SummitHeightGuard.IsSummited(local)) return true;
                        if (local.data.isRopeClimbing && local.data.heldRope != null && local.data.heldRope.isHelicopterRope)
                        {
                            return true;
                        }
                        if (!miniRun)
                        {
                            float peakY;
                            if (SummitHeightGuard.PassesHeight(local.Center, out peakY)) return true;
                        }
                        else
                        {
                            // 单群系顶峰收尾路线 (熔炉/城塞等无出口篝火的路线):
                            // 必须真的在合法峰顶高度才能放行 RPCEndGame
                            float peakY;
                            if (SummitHeightGuard.TryGetPeakY(out peakY)
                                && local.Center.y >= peakY - SummitHeightGuard.HeightTolerance)
                            {
                                return true;
                            }
                            // 兜底: 非迷你跑的出口篝火路线若峰顶基准缺失, 不凭猜测拦合法完赛
                            if (!SummitHeightGuard.IsSummitFinishRoute()) return true;
                        }
                    }
                }
                catch { return true; } // 读取异常时宁可放行, 不误伤真实玩家

                rejectReason = miniRun
                    ? "mini_run_without_exit_campfire_or_summit"
                    : "full_run_below_summit_height";
                return false;
            }
            catch
            {
                return true;
            }
        }

        public static void EnforceTimeScale()
        {
            try
            {
                if (!MatchCoordinator.IsCurrentPeakCsrMatch()) return;
                if (PracticeRunFlag.IsActive) return;
                // 联机局正常 timeScale 恒为 GameUtils.GetTimeScale() (1 或原版设置 2);
                // 只纠偏非 0 的篡改流速, 若游戏自身处于暂停 (0) 不强行抢写
                float current = Time.timeScale;
                if (current <= 0.001f) return;
                float expected = 1f;
                try { expected = GameUtils.GetTimeScale(); } catch { expected = 1f; }
                if (expected <= 0.01f) expected = 1f;
                if (Mathf.Abs(current - expected) > 0.01f)
                {
                    Time.timeScale = expected;
                }
            }
            catch { }
        }
    }

    // 拦截本体私有 RPC 方法 Character.RPCEndGame (指定类型+参数精确挂接, 不依赖 IL 名称推断)
    [HarmonyPatch(typeof(Character), "RPCEndGame")]
    public static class RpcEndGameGuardPatch
    {
        public static bool Prepare()
        {
            MethodInfo m = AccessTools.Method(typeof(Character), "RPCEndGame", Type.EmptyTypes);
            return m != null;
        }

        public static bool Prefix()
        {
            string reason;
            if (EndGameTimeScaleGuard.ValidateRpcEndGame(out reason)) return true;
            ExploitGuard.ReportHard("illegal_end_game_rpc", Character.localCharacter != null ? Character.localCharacter.Center : Vector3.zero,
                "非终点触发 RPCEndGame 已拦截: " + reason);
            PcsrLog.LogWarning("[PeakCSR] 已拦截非法完赛 RPC (" + reason + ")，本局按异常证据处理。");
            return false;
        }
    }

    // 篝火点燃时记录合法终点窗口 (与篝火所在的 RunSegment 同步在 SplitCapturePatch 之前后置记录)
    [HarmonyPatch(typeof(Campfire), "Light_Rpc")]
    public static class CampfireEndWindowGuardPatch
    {
        public static void Postfix(Campfire __instance)
        {
            try { EndGameTimeScaleGuard.NoteCampfireLit(__instance); } catch { }
        }
    }

    // GameUtils.Update 通常每帧把 Time.timeScale 设回 GetTimeScale(), 这里在 LateUpdate 级兜底,
    // 用 PlayerLoop 不依赖 MonoBehaviour 的新增脚本: 挂 RunManager.Update Postfix (游戏中每帧必跑)
    [HarmonyPatch(typeof(RunManager), "Update")]
    public static class TimeScaleLockGuardPatch
    {
        public static void Postfix()
        {
            EndGameTimeScaleGuard.EnforceTimeScale();
        }
    }
}
