using RankedPeak.Live;
using UnityEngine;

namespace PeakCSR
{
    // 对局内玩家聊天通知音
    //
    // 过滤条件:
    //   Kind == Player  -> 只要真人说的话, 系统提示与本地回显都不响
    //   !Mine           -> 自己发的不要响 (自己刚敲完 Alt 声会很吵)
    //   Body 非 PCSR 包 -> 协议包不该触发聊天提示音
    public sealed class PlayerChatNotify : MonoBehaviour
    {
        private bool _hooked;

        private void OnEnable()
        {
            Hook();
        }

        private void Start()
        {
            // OnEnable 里订阅时 RANKED 可能还没初始化, 这里补一次
            Hook();
        }

        private void OnDisable()
        {
            Unhook();
        }

        private void Hook()
        {
            if (_hooked) return;
            try
            {
                RaceLiveConnection.ChatEntryReceived += OnEntry;
                _hooked = true;
            }
            catch (System.Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 聊天通知音订阅失败: " + ex.Message);
            }
        }

        private void Unhook()
        {
            if (!_hooked) return;
            try
            {
                RaceLiveConnection.ChatEntryReceived -= OnEntry;
            }
            catch
            {
            }
            _hooked = false;
        }

        private static void OnEntry(ChatEntry entry)
        {
            if (entry == null) return;
            if (entry.Mine) return;
            if (entry.Kind != ChatEntryKind.Player) return;
            if (string.IsNullOrEmpty(entry.Body)) return;
            // 协议包本来就会被 ChatProtocolFilterPatch 吞掉, 这里再挡一层,
            // 避免将来过滤补丁失效时聊天音跟着刷屏
            if (entry.Body.StartsWith(PcsrProtocol.PacketPrefix, System.StringComparison.Ordinal)) return;

            // 房间玩家发言只在房间频道可见时才响, 防止在全服频道听到提示音却看不到消息
            if (LiveChatChannelController.CurrentChannel != LiveChatChannel.Room) return;

            PcsrSfx.Play(PcsrSfxId.ChatNotify);
        }
    }
}
