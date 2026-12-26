using System.Collections.Generic;
using UnityEngine;

namespace PeakCSR
{
    // 云端版本更新提醒桥:
    //   - 监听 VersionCheckService 拉到的云端版本公告
    //   - 若云端有更新 (或最低版本已强制高于本机), 在玩家回到主菜单时往左下角聊天室推一条温和的系统提示
    //   - 绝不打断正在进行的对局; 同一个最新版本号一次游戏会话只提醒一次
    public sealed class VersionNoticeBridge : MonoBehaviour
    {
        private static readonly HashSet<string> _notifiedVersions = new HashSet<string>();
        private string _pendingLatest = "";
        private string _pendingMinSupported = "";
        private bool _pendingBlocked;
        private float _nextCheckAt;

        public static void Ensure(GameObject host)
        {
            if (host == null) return;
            host.AddComponent<VersionNoticeBridge>();
        }

        private void OnEnable()
        {
            VersionCheckService.OnVersionEvaluated += OnVersionEvaluated;
        }

        private void OnDisable()
        {
            VersionCheckService.OnVersionEvaluated -= OnVersionEvaluated;
        }

        private void OnVersionEvaluated(VersionCheckInfo info)
        {
            if (info == null) return;
            if (info.State != VersionCheckInfo.StateOutdated && info.State != VersionCheckInfo.StateBlocked) return;

            string ver = info.Latest ?? "";
            string key = (info.IsBlocked ? "block:" : "upd:") + ver + "|" + (info.MinSupported ?? "");
            if (_notifiedVersions.Contains(key)) return;

            _pendingLatest = ver;
            _pendingMinSupported = info.MinSupported ?? "";
            _pendingBlocked = info.IsBlocked;
            _nextCheckAt = Time.realtimeSinceStartup + 2f;
        }

        private void Update()
        {
            if (string.IsNullOrEmpty(_pendingLatest)) return;
            if (Time.realtimeSinceStartup < _nextCheckAt) return;
            _nextCheckAt = Time.realtimeSinceStartup + 1.5f;

            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            // 只在主菜单或机场场景提示, 绝不在对局地图内弹版本消息
            bool menuScene = LiveChatChannelController.IsMainMenuSceneName(scene)
                || (scene != null && scene.IndexOf("Airport", System.StringComparison.OrdinalIgnoreCase) >= 0);
            if (!menuScene) return;

            string key = (_pendingBlocked ? "block:" : "upd:") + _pendingLatest + "|" + _pendingMinSupported;
            if (!_notifiedVersions.Add(key))
            {
                _pendingLatest = "";
                return;
            }

            string body = _pendingBlocked
                ? CsrLoc.T("chat.version.blocked", Plugin.PluginVersion, _pendingMinSupported)
                : CsrLoc.T("chat.version.update", _pendingLatest);
            string rich = PcsrColors.Wrap("5CE68A", "【" + CsrLoc.T("broadcast.tag.update") + "】") + " " + PcsrColors.Wrap("E8F5E9", body);

            // 两个频道视图各投一次本地显示 (纯本地, 不发网络)
            LobbyChatService.PushLocalNoticeToAllChannels(rich);
            PcsrLog.LogInfo("[PeakCSR] 已推送模组新版本提醒: " + _pendingLatest);
            _pendingLatest = "";
        }
    }
}
