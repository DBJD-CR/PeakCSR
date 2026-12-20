using HarmonyLib;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 取消匹配时 LeaveMatch 会先发 SetPublic(false) (POST /config, 默认 applyResponse),
    // 紧接着 LeaveRace 清空 CurrentRace。自建后端响应快, /config 的迟到响应会靠
    // RaceService.ApplyState 把已退掉的房间重新写回 CurrentRace 并重启轮询,
    // 表现为取消后右上角仍显示在房间里。这里在主动离房后短暂屏蔽 ApplyState。
    public static class PcsrLateStateGate
    {
        private const float SuppressSeconds = 5f;
        private static float _suppressUntil = -1f;

        public static void SuppressAfterLeave()
        {
            _suppressUntil = Time.realtimeSinceStartup + SuppressSeconds;
        }

        public static void Clear()
        {
            _suppressUntil = -1f;
        }

        public static bool IsSuppressed
        {
            get { return Time.realtimeSinceStartup < _suppressUntil; }
        }
    }

    [HarmonyPatch(typeof(RaceService), "ApplyState")]
    public static class PcsrLateStateGatePatch
    {
        public static bool Prefix()
        {
            try { return !PcsrLateStateGate.IsSuppressed; }
            catch { return true; }
        }
    }

    // 原生观战入口: 玩家刚退出 PCSR 房后立刻点大厅的「观战」, 5 秒屏蔽窗不能把观战响应吞掉
    [HarmonyPatch(typeof(RaceService), "SpectateRace")]
    public static class PcsrSpectateStateGateClearPatch
    {
        public static void Prefix()
        {
            try { PcsrLateStateGate.Clear(); } catch { }
        }
    }
}
