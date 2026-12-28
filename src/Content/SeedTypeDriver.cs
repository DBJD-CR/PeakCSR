using PeakCSR.Practice;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PeakCSR
{
    // 开赛倒数/开赛后等到雕像实际生成完成, 读取真实宝石分布播报到聊天框, 同时写入会话供战报与云端上报
    // 练习模式 (离线单人局) 也走同一套预测, 结果同时暴露给练习 HUD
    public sealed class SeedTypeDriver : MonoBehaviour
    {
        private const float WaitTimeout = 60f;

        private string _sessionKey = "";
        private bool _announced;
        private bool _waitLogged;
        private bool _gaveUp;
        private float _sessionStart;
        private float _nextTry;

        private bool _practiceRun;
        private string _practiceKey = "";
        private bool _practiceAnnounced;
        private bool _practiceWaitLogged;
        private bool _practiceGaveUp;
        private float _practiceStart;
        private float _practiceNextTry;

        // 供练习 HUD 读取的最近一次预测结果
        public static bool HasPracticeSummary { get; private set; }
        public static string PracticeSummary { get; private set; } = "";
        public static string PracticeGemName { get; private set; } = "";

        // 供倒计时覆盖层读取的最近一次排位预测宝石类型 (-1 = 尚未预测)
        public static int LastSeedType { get; private set; } = SeedTypePredictor.Unknown;

        // 观战态本地静默预测兜底结果 (-1 = 尚未预测出)
        public static int SpectatorLocalSeedType { get; private set; } = SeedTypePredictor.Unknown;

        private void Update()
        {
            bool practiceHandled = TryPractice();
            if (practiceHandled) return;
            UpdateRace();
        }

        private bool TryPractice()
        {
            if (!PracticeRunFlag.IsActive)
            {
                ResetPractice();
                return false;
            }
            PracticeCoordinator pc = PracticeCoordinator.Instance;
            if (pc == null || pc.Phase != PracticePhase.Running)
            {
                ResetPractice();
                return false;
            }
            string sceneName = "";
            try { sceneName = SceneManager.GetActiveScene().name ?? ""; } catch { }
            if (!sceneName.StartsWith("Level_", System.StringComparison.Ordinal))
            {
                ResetPractice();
                return false;
            }

            // 每次进入 Running 视为新一局, 场景或赛制更换也重新预测
            string key = sceneName + "|" + pc.Ruleset.DisplayName;
            if (!_practiceRun || !string.Equals(key, _practiceKey, System.StringComparison.Ordinal))
            {
                _practiceRun = true;
                _practiceKey = key;
                _practiceAnnounced = false;
                _practiceWaitLogged = false;
                _practiceGaveUp = false;
                _practiceStart = Time.unscaledTime;
                _practiceNextTry = 0f;
                HasPracticeSummary = false;
                PracticeSummary = "";
                PracticeGemName = "";
            }
            if (_practiceAnnounced || _practiceGaveUp) return true;

            float now = Time.unscaledTime;
            if (now < _practiceNextTry) return true;
            _practiceNextTry = now + 0.5f;

            int seedType;
            string summary;
            string diag;
            if (!SeedTypePredictor.TryPredict(out seedType, out summary, out diag))
            {
                if (!_practiceWaitLogged)
                {
                    _practiceWaitLogged = true;
                    PcsrLog.LogInfo("[PeakCSR] 练习宝石预测等待雕像生成: " + diag);
                }
                if (now - _practiceStart > WaitTimeout)
                {
                    _practiceGaveUp = true;
                    PcsrLog.LogWarning("[PeakCSR] 练习宝石预测等待超时, 放弃播报: " + diag);
                }
                return true;
            }

            _practiceAnnounced = true;
            try
            {
                string gemName = SeedTypePredictor.Name(seedType);
                PracticeSummary = summary;
                PracticeGemName = gemName;
                HasPracticeSummary = true;
                PcsrLog.LogInfo("[PeakCSR] 练习宝石分布预测: " + summary + " | " + diag);

                MatchCoordinator mc = MatchCoordinator.Instance;
                IRankedPeakGateway gw = mc != null ? mc.Gateway : null;
                if (gw != null)
                {
                    gw.PushSystemChat(CsrLoc.T("chat.seedtype", summary, gemName));
                }
            }
            catch (System.Exception ex)
            {
                if (DiagOnce.First("seedtype.practice.announce"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 练习宝石分布播报异常: " + DiagOnce.Describe(ex, "seedtype.practice.announce"));
                }
            }
            return true;
        }

        private void UpdateRace()
        {
            RaceService svc = RaceService.Instance;
            if (svc == null) { ResetState(); return; }
            RaceInfo race = svc.CurrentRace;
            if (race == null) { ResetState(); return; }

            long? ms = svc.MsUntilStart;
            // 雕像生成在关卡加载阶段异步完成, 倒计时结束可能仍未生成, 开赛后继续等
            bool window = (ms.HasValue && ms.Value > 0)
                || race.Status == "countdown"
                || race.Status == "running";
            if (!window) return;

            bool racerView = PcsrLiveRaceGate.IsRacerView();
            if (!racerView && !PcsrLiveRaceGate.IsWatchingOthers()) { ResetState(); return; }

            string key = (race.InviteCode ?? "") + "|" + race.Seed + "|" + race.LevelIndex + (racerView ? "|r" : "|s");
            if (!string.Equals(key, _sessionKey, System.StringComparison.Ordinal))
            {
                _sessionKey = key;
                _announced = false;
                _waitLogged = false;
                _gaveUp = false;
                _sessionStart = Time.unscaledTime;
                _nextTry = 0f;
                LastSeedType = SeedTypePredictor.Unknown;
                SpectatorLocalSeedType = SeedTypePredictor.Unknown;
            }
            if (_announced || _gaveUp) return;

            float now = Time.unscaledTime;
            if (now < _nextTry) return;
            _nextTry = now + ((ms.HasValue && ms.Value > 0) ? 0.25f : 0.5f);

            int seedType;
            string summary;
            string diag;
            if (!SeedTypePredictor.TryPredict(out seedType, out summary, out diag))
            {
                if (!_waitLogged)
                {
                    _waitLogged = true;
                    PcsrLog.LogInfo("[PeakCSR] 宝石预测等待雕像生成: " + diag);
                }
                if (now - _sessionStart > WaitTimeout)
                {
                    _gaveUp = true;
                    PcsrLog.LogWarning("[PeakCSR] 宝石预测等待超时, 放弃播报: " + diag);
                }
                return;
            }

            _announced = true;
            if (!racerView)
            {
                // 观战端只把本地预测结果作为协议同步的兜底, 不刷聊天框、不写选手会话
                SpectatorLocalSeedType = seedType;
                PcsrLog.LogInfo("[PeakCSR] 观战端本地兜底宝石预测: " + seedType);
                return;
            }

            LastSeedType = seedType;
            try
            {
                PcsrLog.LogInfo("[PeakCSR] 宝石分布预测: " + summary + " | " + diag);
                MatchCoordinator mc = MatchCoordinator.Instance;
                if (mc != null && mc.CurrentSession != null) mc.CurrentSession.SeedType = seedType;
                IRankedPeakGateway gw = mc != null ? mc.Gateway : null;
                if (gw != null)
                {
                    gw.PushSystemChat(CsrLoc.T("chat.seedtype", summary, SeedTypePredictor.Name(seedType)));
                    gw.SendChat(PcsrProtocol.EncodeSeedType(seedType));
                }
            }
            catch (System.Exception ex)
            {
                if (DiagOnce.First("seedtype.announce"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 宝石分布播报异常: " + DiagOnce.Describe(ex, "seedtype.announce"));
                }
            }
        }

        // 选手侧回复观战端宝石查询; 优先用已预测的会话值, 否则读本地最近一次预测
        public static bool TryGetRacerSeedType(out int seedType)
        {
            seedType = SeedTypePredictor.Unknown;
            try
            {
                MatchCoordinator mc = MatchCoordinator.Instance;
                MatchSession session = mc != null ? mc.CurrentSession : null;
                if (session != null && session.SeedType >= 0)
                {
                    seedType = session.SeedType;
                    return true;
                }
                if (LastSeedType >= 0)
                {
                    seedType = LastSeedType;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private void ResetState()
        {
            _sessionKey = "";
            _announced = false;
            _waitLogged = false;
            _gaveUp = false;
            _sessionStart = 0f;
            _nextTry = 0f;
            LastSeedType = SeedTypePredictor.Unknown;
            SpectatorLocalSeedType = SeedTypePredictor.Unknown;
        }

        private void ResetPractice()
        {
            if (!_practiceRun && !HasPracticeSummary) return;
            _practiceRun = false;
            _practiceKey = "";
            _practiceAnnounced = false;
            _practiceWaitLogged = false;
            _practiceGaveUp = false;
            _practiceStart = 0f;
            _practiceNextTry = 0f;
            HasPracticeSummary = false;
            PracticeSummary = "";
            PracticeGemName = "";
        }
    }
}
