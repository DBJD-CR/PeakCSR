using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 进图后服务端倒计时 3 / 2 / 1 / GO 的音效与聊天室播报
    //
    // 判据与 RANKED 自带的 RaceCountdownOverlay 完全同源
    public sealed class CountdownSfxDriver : MonoBehaviour
    {
        // 最后一次播了倒计时数字的时刻; GO 判定用它做活性窗口
        private float _lastTickAt = -1f;
        // 本局 GO 是否已经响过
        private bool _goFired;
        // 本局身份: 房间号 + 种子 + 地图, 任一变化即视为新一局
        // 拆成三个字段而不是一个拼接字符串
        private string _sessionCode = "";
        private int _sessionSeed = int.MinValue;
        private int _sessionLevel = int.MinValue;
        // 上一帧的秒数, 只在整数秒跳变时触发
        private int _lastSec = int.MinValue;

        private void Update()
        {
            RaceService svc = RaceService.Instance;
            if (svc == null)
            {
                ResetState();
                return;
            }

            // 观战者不播 (跑完转观战会听到第二遍)
            if (!PcsrLiveRaceGate.IsRacerView())
            {
                ResetState();
                return;
            }

            RaceInfo race = svc.CurrentRace;
            if (race == null)
            {
                ResetState();
                return;
            }

            // 换图 / 重开都会带走新种子, 这里据此把上一局的哨兵清干净
            // 逐字段比较, 不做任何字符串拼接
            string code = race.InviteCode ?? "";
            if (!string.Equals(code, _sessionCode, System.StringComparison.Ordinal)
                || race.Seed != _sessionSeed
                || race.LevelIndex != _sessionLevel)
            {
                _sessionCode = code;
                _sessionSeed = race.Seed;
                _sessionLevel = race.LevelIndex;
                _lastSec = int.MinValue;
                _lastTickAt = -1f;
                _goFired = false;
            }

            long? ms = svc.MsUntilStart;
            if (!ms.HasValue)
            {
                // StartAt 归零后服务端会把它清成 null, 这里把本局的
                // "最后一秒时刻"与 GO 哨兵一起清掉
                _lastSec = int.MinValue;
                _lastTickAt = -1f;
                _goFired = false;
                return;
            }

            float now = Time.realtimeSinceStartup;

            if (ms.Value > 0)
            {
                int sec = Mathf.CeilToInt(ms.Value / 1000f);
                if (sec != _lastSec)
                {
                    _lastSec = sec;
                    if (sec >= 1 && sec <= 3)
                    {
                        _lastTickAt = now;
                        PcsrSfx.Play(PcsrSfxId.CountTick);
                        PushCountdownChat(sec);
                    }
                }
                return;
            }

            // 归零: 走 GO 音 (pitch 2.0 做"叮~"的收尾)
            if (_goFired) return;
            // 只在刚播完数字的活性窗口内认作"本次倒计时的终点",
            // 否则可能是玩家中途加入/观战残留, 不该突然响一声
            if (_lastTickAt < 0f || now - _lastTickAt > 4f) return;

            _goFired = true;
            PcsrSfx.Play(PcsrSfxId.CountGo, 2f);
        }

        private static void PushCountdownChat(int sec)
        {
            MatchCoordinator mc = MatchCoordinator.Instance;
            if (mc == null) return;
            IRankedPeakGateway gw = mc.Gateway;
            if (gw == null) return;
            try
            {
                gw.PushSystemChat(CsrLoc.T("chat.match.countdown", sec));
            }
            catch (System.Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 倒计时播报失败: " + ex.Message);
            }
        }

        private void ResetState()
        {
            _sessionCode = "";
            _sessionSeed = int.MinValue;
            _sessionLevel = int.MinValue;
            _lastSec = int.MinValue;
            _lastTickAt = -1f;
            _goFired = false;
        }
    }
}
