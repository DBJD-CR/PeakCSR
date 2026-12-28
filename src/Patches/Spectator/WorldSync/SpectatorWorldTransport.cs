using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using RankedPeak.Live;

namespace PeakCSR
{
    // PCSR 观战世界同步传输层:
    //  - 发送: 复用 RANKED RaceLiveConnection 的私有 SendBinary(byte[]) (内部带 _sendLock, 线程安全且有序)
    //  - 接收: Harmony 拦截 RaceLiveConnection.ApplyBundle(byte[]) 前缀, 只处理 Magic=0x50 的世界帧
    //  - 节奏: 选手只在有观战者且处于奔跑状态时采集, 且接入 VpsTrafficGuard 降级
    internal static class SpectatorWorldTransport
    {
        private static MethodInfo _sendBinaryMethod;
        private static FieldInfo _socketField;
        private static bool _lookedUp;

        public static void EnsureSenderReady(out int selfSlot)
        {
            selfSlot = -1;
            try
            {
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn == null || !conn.IsConnected) return;
                selfSlot = conn.MySlot;
            }
            catch { }
        }

        public static bool SendToServer(byte[] frame)
        {
            try
            {
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn == null || !conn.IsConnected || frame == null || frame.Length == 0) return false;
                if (!_lookedUp)
                {
                    _lookedUp = true;
                    _sendBinaryMethod = typeof(RaceLiveConnection).GetMethod("SendBinary",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    _socketField = typeof(RaceLiveConnection).GetField("_socket",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                }
                if (_sendBinaryMethod == null) return false;

                // 观战/残局退房后不向服务器发送自己的世界变更
                _sendBinaryMethod.Invoke(conn, new object[] { frame });
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryGetSocketState(out int mySlot)
        {
            mySlot = -1;
            try
            {
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn == null || !conn.IsConnected || _socketField == null)
                {
                    if (!_lookedUp) SendToServer(null);
                    return false;
                }
                object sock = _socketField.GetValue(conn);
                var ws = sock as System.Net.WebSockets.ClientWebSocket;
                if (ws == null || ws.State != System.Net.WebSockets.WebSocketState.Open) return false;
                mySlot = conn.MySlot;
                return mySlot >= 0;
            }
            catch { return false; }
        }

        public static bool IsWorldSyncEnabled()
        {
            Plugin p = Plugin.Instance;
            return p != null && (p.SpectatorWorldSyncEnabled == null || p.SpectatorWorldSyncEnabled.Value);
        }
    }

    // 拦截 RANKED 的私有 ApplyBundle(byte[]) 入口, 仅消费 0x50 世界帧, 其余原样交给原版
    [HarmonyPatch(typeof(RaceLiveConnection), "ApplyBundle", new Type[] { typeof(byte[]) })]
    public static class SpectatorWorldFrameReceivePatch
    {
        public static bool Prefix(byte[] frame)
        {
            try
            {
                if (frame == null || frame.Length < 2 || frame[0] != SpectatorWorldProtocol.Magic) return true;
                if (ReplayPlaybackService.Active) return false; // 回放期间不处理外部 WS 发来的世界帧
                SpectatorWorldView.OnWorldFrame(frame);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("world.sync.recv"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 观战世界帧解析异常: " + DiagOnce.Describe(ex, "world.sync.recv"));
                }
            }
            return false;
        }
    }
}
