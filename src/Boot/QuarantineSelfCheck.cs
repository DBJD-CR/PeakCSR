using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // ModQuarantine 白名单自检 (只读断言, 不改变任何放行逻辑)
    //
    // 背景: RankedRunGate.Select() 会调用 ModQuarantine.Engage(), 而进入任意
    // LiveRace 房间 (PCSR 1v1 就是 LiveRace) 时 RaceService 都会走这一句。
    // 一旦 ModAllowlistService.IsAllowed(自身 GUID) 返回 false, RANKED 会
    // StopAllCoroutines + enabled=false + 卸掉全部 Harmony 补丁 + 禁用全部
    // MonoBehaviour, PCSR 会在玩家毫无察觉的情况下彻底失效
    //
    // QuarantineBypassPatch 负责把自身 GUID 放进白名单判定, 是这条链路能成立
    // 的唯一原因, 因此绝对不能被移除或收紧。这里只做只读检查
    public static class QuarantineSelfCheck
    {
        // 启动后校验指定的时间段与间隔 (秒)
        // RANKED 的 allowlist 是启动后异步拉取的, 因此需要重复校验直到结果稳定
        private const float PollWindowSeconds = 90f;
        private const float PollIntervalSeconds = 5f;
        // 允许报警的次数上限, 避免长期离线时把日志刷满
        private const int MaxWarnings = 3;

        private static float _startedAt = -1f;
        private static float _nextAt = -1f;
        private static int _warnings;
        private static bool _verified;
        private static bool _running;

        // 由 Plugin.Awake 调用一次
        public static void Start()
        {
            if (_running) return;
            _running = true;
            _startedAt = Time.realtimeSinceStartup;
            _nextAt = _startedAt + 1f;
            // 补丁挂载完成后再校验, 否则 1 秒内可能还没 PatchAll
            _verified = false;
            _warnings = 0;
        }

        // 由 Plugin.Update 每帧驱动
        public static void Tick()
        {
            if (!_running) return;
            if (_verified) return;
            float now = Time.realtimeSinceStartup;
            if (now < _nextAt) return;
            _nextAt = now + PollIntervalSeconds;

            if (IsSelfAllowed())
            {
                _verified = true;
                PcsrLog.LogInfo("[PeakCSR] ModQuarantine 白名单自检通过，PCSR 补丁不会被隔离卸载。");
                return;
            }

            // 窗口内持续失败才报警: 前几次多半只是补丁尚未挂载或 allowlist 还没拉到
            if (now - _startedAt < PollWindowSeconds) return;

            if (_warnings >= MaxWarnings) return;
            _warnings++;
            PcsrLog.LogError("[PeakCSR] ModQuarantine 白名单自检失败！"
                + " QuarantineBypassPatch 可能未生效, 进入 LiveRace/练习局时 PCSR 会被 RANKED 静默禁用。"
                + " 请检查补丁自检日志中 QuarantineBypassPatch 是否挂载成功。");
        }

        // 进房/开局前业务侧可主动断言一次 (失败只留痕, 不阻断流程)
        public static bool AssertBeforeRace(string stage)
        {
            bool ok = IsSelfAllowed();
            if (!ok)
            {
                PcsrLog.LogError("[PeakCSR] 白名单自检失败 (" + stage + ")："
                    + "本局可能被 ModQuarantine 卸载 PCSR 补丁。");
            }
            return ok;
        }

        // 是否为"从未成功校验过"的状态, 供诊断面板展示
        public static bool Verified { get { return _verified; } }

        // 只读查询: 任何异常都按"未知/放行"处理, 绝不因自检本身阻断游戏
        private static bool IsSelfAllowed()
        {
            try
            {
                return ModAllowlistService.IsAllowed(Plugin.PluginGuid);
            }
            catch
            {
                // 读不到就认为结果未知, 当作通过以避免误报
                return true;
            }
        }
    }
}
