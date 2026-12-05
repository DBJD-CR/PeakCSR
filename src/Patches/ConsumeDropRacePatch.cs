using System;
using HarmonyLib;
using UnityEngine;
using Zorro.Core;

namespace PeakCSR
{
    // 方案 A: 消耗品"用完瞬间扔出去"的竞态
    //
    // 原版 DoDropping 的唯一守卫是 progress > 0f, 而 FinishCastPrimary 在读条完成的
    // 同一帧把 castProgress 清零, 守卫当场失效。紧接着 ConsumeDelayed 要 yield 一帧
    // 才广播 Consume, 中间这段空档玩家按丢弃就能把完整复制品扔出来:
    // 效果吃了 (饱食度/糖 buff 生效), 槽位那份没被清掉, 反而变成地上一个实体
    //
    // 单人窗口一帧, 客机因为 DropItemRpc 要走一个网络往返, 人手完全来得
    //
    // 关键: 原版自己在 DoSwitching 里已经写了 lastFinishedCast + 0.1f 这条时间窗,
    // 只是在 DoDropping 里漏了。这里把漏掉的那份补上, 不是新增规则。
    [HarmonyPatch(typeof(CharacterItems), "DoDropping")]
    public static class ConsumeDropRacePatch
    {
        // 复用原版切换路径的 0.1 秒口径, 不自造数值
        private const float FinishGuardSeconds = 0.1f;

        private static AccessTools.FieldRef<CharacterItems, Character> _character;
        private static bool _fieldFailed;

        public static bool Prefix(CharacterItems __instance)
        {
            try
            {
                Character character = ResolveCharacter(__instance);
                if (character == null || character.data == null) return true;

                // 只有本人操作才有这四个输入标志, 远端镜像全是 false
                if (!character.IsLocal) return true;

                Item item = character.data.currentItem;
                if (item == null) return true;

                CharacterInput input = character.input;
                if (input == null) return true;

                // 原版真正执行丢弃是在松手那一帧 (pressedDrop && dropWasReleased),
                // 按下那一帧只记录状态。所以拦截必须挂在松手帧, 挂在按下帧永远打不中
                if (!input.dropWasReleased) return true;

                // 其余条件与 DoDropping 本体保持一字不差, 避免误判
                if (character.refs == null || character.refs.items == null) return true;
                if (!character.refs.items.currentSelectedSlot.IsSome) return true;
                if (item.UIData == null || !item.UIData.canDrop) return true;
                if (item.progress > 0f) return true; // 读条中, 本体自己会拦

                // 以下两条就是漏掉的那份守卫
                bool consuming = item.consuming;
                bool justFinished = item.lastFinishedCast > 0f
                    && item.lastFinishedCast + FinishGuardSeconds > Time.time;
                if (!consuming && !justFinished) return true;

                // 不在 PCSR 对局里不动任何东西
                if (!MatchCoordinator.IsCurrentCsrRun()) return true;

                ExploitGuard.ReportHard("drop_during_consume", item.transform.position,
                    consuming ? "消耗结算中丢弃" : "使用完成瞬间丢弃");
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static Character ResolveCharacter(CharacterItems instance)
        {
            if (_fieldFailed) return null;
            try
            {
                if (_character == null)
                {
                    _character = AccessTools.FieldRefAccess<CharacterItems, Character>("character");
                }
                return _character != null ? _character(instance) : null;
            }
            catch (Exception ex)
            {
                // 字段改名时整体停用: 反射失败绝不能把正常丢弃一起禁掉
                _fieldFailed = true;
                PcsrLog.LogWarning("[PeakCSR] 丢弃竞态补丁取不到角色字段, 已停用: " + ex.Message);
                return null;
            }
        }
    }
}
