using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 开赛冷知识播报
    //
    // 时机: 服务端 countdown 刚开始的那一刻 (MsUntilStart 由 null/0 变正数)
    //
    // 判据与 CountdownSfxDriver 同源 (RaceService.MsUntilStart + 会话键)
    //
    // 播报走 PushSystemChat, 是纯本地注入, 不会发给对手
    public sealed class TipScheduler : MonoBehaviour
    {
        // 本局是否已成功播过 (每局只播一条)
        private bool _fired;
        // 会话身份: 房间号 + 种子 + 地图, 任一变化即视为新一局
        private string _sessionCode = "";
        private int _sessionSeed = int.MinValue;
        private int _sessionLevel = int.MinValue;

        private void Update()
        {
            // 开关关掉时直接不动: 不置 _fired, 这样中途打开也能在当前局的倒计时窗口生效
            Plugin plugin = Plugin.Instance;
            if (plugin == null || plugin.EnableTips == null || !plugin.EnableTips.Value) return;

            RaceService svc = RaceService.Instance;
            if (svc == null) return;

            RaceInfo race = svc.CurrentRace;
            if (race == null) return;

            long? ms = svc.MsUntilStart;
            // StartAt 归零后服务端会把它清成 null: 本局倒计时已过, 没有播报窗口
            if (!ms.HasValue || ms.Value <= 0) return;

            // 观战者不播 (跑完转观战会看到第二遍)
            if (!PcsrLiveRaceGate.IsRacerView()) return;

            // 逐字段判同, 零字符串分配
            string code = race.InviteCode ?? "";
            bool sameSession = string.Equals(code, _sessionCode, System.StringComparison.Ordinal)
                && race.Seed == _sessionSeed
                && race.LevelIndex == _sessionLevel;

            if (sameSession)
            {
                // 同一局: 已播过就收工
                if (_fired) return;
            }
            else
            {
                // 换了一局, 重开闸门
                _sessionCode = code;
                _sessionSeed = race.Seed;
                _sessionLevel = race.LevelIndex;
                _fired = false;
            }

            // 只有真正投递成功才置位: Gateway 尚未就绪(练习局/早期)时不能永久吞掉本局
            // key 只在这里构造一次, 供选条用
            if (Broadcast(BuildSessionKey(race))) _fired = true;
        }

        private static string BuildSessionKey(RaceInfo race)
        {
            // Seed 走盲打时是 PCSR 侧的语义, service 下发的 race.Seed 仍是真实值,
            // 双方这三个字段一致, 因此能抽到同一条
            return (race.InviteCode ?? "") + "|" + race.Seed + "|" + race.LevelIndex;
        }

        private static bool Broadcast(string sessionKey)
        {
            string body;
            if (!VanillaTipCatalog.TryPick(sessionKey, out body)) return false;

            MatchCoordinator mc = MatchCoordinator.Instance;
            if (mc == null) return false;
            IRankedPeakGateway gw = mc.Gateway;
            if (gw == null) return false;

            try
            {
                gw.PushSystemChat(CsrLoc.T("chat.tips", body));
                return true;
            }
            catch (System.Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 冷知识播报失败: " + ex.Message);
                return false;
            }
        }
    }
}
