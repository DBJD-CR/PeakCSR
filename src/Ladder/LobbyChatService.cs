using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RankedPeak.Live;
using RankedPeak.Services;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 全服聊天室客户端:
    //   - 独立 WebSocket 连接 VPS live-server /api/chat/ws, 绝不触碰 RANKED 对局 RaceLiveConnection
    //   - 断线指数退避重连 + since 序号增量补历史
    //   - 后台线程只解析字符串并入队, 所有 Unity API 与 ChatEntry 列表变更均在主线程执行
    public sealed class LobbyChatService : MonoBehaviour
    {
        public static LobbyChatService Instance { get; private set; }

        private const string SharedSalt = "PEAKCSR_CLOUD_V1_2026";
        private const int MaxGlobalEntries = 200;
        private const float PingIntervalSeconds = 20f;
        private static readonly float[] BackoffSeconds = { 2f, 4f, 8f, 15f, 30f };

        private sealed class ParsedWireItem
        {
            public string Kind = "";
            public long Seq;
            public string Id = "";
            public string Name = "";
            public string Body = "";
            public long At;
            public int Elo;
            public JObject Ev;
        }

        private sealed class PendingAnnounce
        {
            public string Title;
            public string Message;
            public bool Sound;
            public float Duration;
        }

        private const int ContextHistoryCap = 60;

        private readonly List<ChatEntry> _globalEntries = new List<ChatEntry>();
        // 本次游戏固定的历史上下文前缀 (历史条目 + 分隔线), 仅首次连接时播种一次, 后续新消息全部排在分隔线下方
        private readonly List<ChatEntry> _sessionContextPrefix = new List<ChatEntry>();
        private bool _contextSeeded;
        private bool _contextHistoryPending;
        private List<ChatEntry> _pendingContextItems;
        private readonly ConcurrentQueue<ParsedWireItem> _wireInbox = new ConcurrentQueue<ParsedWireItem>();
        private readonly ConcurrentQueue<string> _outbox = new ConcurrentQueue<string>();
        private readonly ConcurrentQueue<PendingAnnounce> _announceInbox = new ConcurrentQueue<PendingAnnounce>();
        private readonly ConcurrentQueue<byte> _soundQueue = new ConcurrentQueue<byte>();
        private readonly List<string> _selfSeenKeys = new List<string>();

        public event Action OnMessagesChanged;
        // 参数: title, message, sound, duration
        public event Action<string, string, bool, float> OnServerAnnounce;

        private ClientWebSocket _socket;
        private CancellationTokenSource _cts;
        private volatile bool _connecting;
        private volatile bool _connectFinishedPending;
        private volatile bool _connectFinishedOk;
        private volatile bool _socketFaulted;
        private bool _isConnected;
        private int _attempt;
        private float _retryAt;
        private float _nextPingAt;
        private long _lastSeq;
        private int _onlineCount;
        private string _connectedBaseUrl = "";
        private string _lastConnectError = "";
        private float _lastConnectFailLogAt = -999f;
        private int _connectRoundRobin;

        public bool IsConnected
        {
            get { return _isConnected && _socket != null && _socket.State == WebSocketState.Open; }
        }

        public int OnlineCount { get { return _onlineCount; } }

        public static void EnsureInitialized(GameObject host)
        {
            if (Instance != null || host == null) return;
            host.AddComponent<LobbyChatService>();
        }

        private void Awake()
        {
            Instance = this;
        }

        private void Start()
        {
            _retryAt = Time.realtimeSinceStartup + 1f;
        }

        private void OnDestroy()
        {
            CloseSocket();
            if (ReferenceEquals(Instance, this)) Instance = null;
        }

        private void OnApplicationQuit()
        {
            CloseSocket();
        }

        private void Update()
        {
            DrainMainThreadQueues();

            Plugin p = Plugin.Instance;
            bool enabled = p == null || p.EnableGlobalChat == null || p.EnableGlobalChat.Value;

            if (!enabled)
            {
                if (_isConnected || _connecting || _socket != null)
                {
                    CloseSocket();
                }
                return;
            }

            if (_socketFaulted)
            {
                _socketFaulted = false;
                bool wasConnected = _isConnected;
                CloseSocket();
                if (wasConnected) ScheduleRetry();
            }

            if (IsConnected)
            {
                if (Time.realtimeSinceStartup >= _nextPingAt)
                {
                    _nextPingAt = Time.realtimeSinceStartup + PingIntervalSeconds;
                    long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    _outbox.Enqueue("{\"t\":\"ping\",\"c\":" + ts.ToString(CultureInfo.InvariantCulture) + "}");
                }
                KickSendLoop();
                return;
            }

            if (_connecting) return;
            if (Time.realtimeSinceStartup < _retryAt) return;

            string baseUrl = ResolveNextConnectBaseUrl();
            string steamId = SafeSteamId();
            if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(steamId))
            {
                _retryAt = Time.realtimeSinceStartup + 5f;
                return;
            }
            StartCoroutine(ConnectRoutine(baseUrl, steamId));
        }

        private bool _sendLoopRunning;
        private void KickSendLoop()
        {
            if (_sendLoopRunning) return;
            if (_outbox.IsEmpty) return;
            _sendLoopRunning = true;
            SendLoopAsync(_socket, _cts != null ? _cts.Token : CancellationToken.None);
        }

        private async void SendLoopAsync(ClientWebSocket sock, CancellationToken token)
        {
            try
            {
                string json;
                while (_outbox.TryDequeue(out json))
                {
                    if (sock == null || sock.State != WebSocketState.Open || token.IsCancellationRequested)
                    {
                        // 没发出去的消息如果还重要可以忽略, 聊天/心跳丢弃无妨
                        _socketFaulted = true;
                        return;
                    }
                    byte[] bytes = Encoding.UTF8.GetBytes(json);
                    await sock.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                }
            }
            catch
            {
                _socketFaulted = true;
            }
            finally
            {
                _sendLoopRunning = false;
            }
        }

        // ===== 连接与重连 =====

        private IEnumerator ConnectRoutine(string baseUrl, string steamId)
        {
            _connecting = true;
            _connectFinishedPending = false;
            _connectFinishedOk = false;
            _socketFaulted = false;
            _connectedBaseUrl = baseUrl.TrimEnd('/');

            string myName = "";
            try { myName = PlayerNameSanitizer.Current("") ?? ""; } catch { }

            long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string sig = CloudLadderClient.ComputeSha256Hex16("chat|" + steamId + "|" + ts + "|" + SharedSalt);

            string wsBase = _connectedBaseUrl;
            if (wsBase.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                wsBase = "wss://" + wsBase.Substring(8);
            else if (wsBase.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                wsBase = "ws://" + wsBase.Substring(7);

            string url = wsBase + "/api/chat/ws?steamId=" + UnityWebRequest.EscapeURL(steamId)
                + "&ts=" + ts.ToString(CultureInfo.InvariantCulture)
                + "&sig=" + sig
                + "&since=" + Interlocked.Read(ref _lastSeq).ToString(CultureInfo.InvariantCulture)
                + "&name=" + UnityWebRequest.EscapeURL(myName);

            CancellationTokenSource cts = new CancellationTokenSource();
            ClientWebSocket sock = new ClientWebSocket();
            // 与 RANKED 对局连接保持一致: 默认走系统代理 (不强制 Proxy=null 绕过玩家本地代理)。
            // 仅在连续超时后的偶数次重试回退直连, 兼容"代理正常但代理规则对聊天域名走错节点"的情况。
            if (_connectRoundRobin % 4 == 3)
            {
                try { sock.Options.Proxy = null; } catch { }
            }
            try { sock.Options.KeepAliveInterval = TimeSpan.FromSeconds(15); } catch { }

            _cts = cts;
            _socket = sock;
            CancellationToken token = cts.Token;

            Task.Run(async delegate
            {
                try
                {
                    await sock.ConnectAsync(new Uri(url), token).ConfigureAwait(false);
                    _connectFinishedOk = true;
                    _lastConnectError = "";
                }
                catch (Exception ex)
                {
                    _lastConnectError = ex.GetType().Name + ": " + ex.Message;
                    _connectFinishedOk = false;
                }
                finally
                {
                    _connectFinishedPending = true;
                }
            }, CancellationToken.None);

            float deadline = Time.realtimeSinceStartup + 8f;
            while (_connecting && _socket == sock && !_connectFinishedPending && Time.realtimeSinceStartup < deadline)
            {
                yield return null;
            }

            if (_socket != sock)
            {
                // 已被外部关闭/替换, 确保旧 sock 释放底层 TCP, 不残留 Connecting 半开连接
                SafeAbortSocket(sock);
                _connecting = false;
                yield break;
            }

            _connecting = false;
            if (!_connectFinishedPending || !_connectFinishedOk || sock.State != WebSocketState.Open)
            {
                if (Time.realtimeSinceStartup - _lastConnectFailLogAt >= 5f)
                {
                    _lastConnectFailLogAt = Time.realtimeSinceStartup;
                    string reason = string.IsNullOrEmpty(_lastConnectError) ? "ConnectAsync 超时(8s)未完成" : _lastConnectError;
                    PcsrLog.LogWarning("[PeakCSR] 全服聊天连接失败 (" + _connectedBaseUrl + "): " + reason + "，将自动重试。");
                }
                SafeAbortSocket(sock);
                CloseSocket();
                ScheduleRetry();
                yield break;
            }

            _isConnected = true;
            _attempt = 0;
            _nextPingAt = Time.realtimeSinceStartup + PingIntervalSeconds;

            Task.Run(delegate { _ = ReceiveLoopAsync(sock, token); }, CancellationToken.None);
            PcsrLog.LogInfo("[PeakCSR] 全服聊天室已连接。");
        }

        private async Task ReceiveLoopAsync(ClientWebSocket sock, CancellationToken token)
        {
            byte[] buffer = new byte[16384];
            try
            {
                while (!token.IsCancellationRequested && sock.State == WebSocketState.Open)
                {
                    List<byte[]> chunks = new List<byte[]>();
                    int total = 0;
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await sock.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                        if (res.MessageType == WebSocketMessageType.Close) break;
                        byte[] chunk = new byte[res.Count];
                        Buffer.BlockCopy(buffer, 0, chunk, 0, res.Count);
                        chunks.Add(chunk);
                        total += res.Count;
                        if (total > 512 * 1024) break;
                    }
                    while (!res.EndOfMessage);

                    if (res.MessageType == WebSocketMessageType.Close) break;
                    if (total <= 0) continue;

                    byte[] full = new byte[total];
                    int offset = 0;
                    for (int i = 0; i < chunks.Count; i++)
                    {
                        Buffer.BlockCopy(chunks[i], 0, full, offset, chunks[i].Length);
                        offset += chunks[i].Length;
                    }
                    if (res.MessageType == WebSocketMessageType.Text)
                    {
                        ParseIncoming(Encoding.UTF8.GetString(full));
                    }
                }
            }
            catch
            {
            }
            _socketFaulted = true;
        }

        // 纯后台解析, 不访问任何 UnityEngine API
        private void ParseIncoming(string json)
        {
            JObject obj;
            try { obj = JObject.Parse(json); }
            catch { return; }

            string t = Str(obj, "t");
            if (t == "ping")
            {
                _outbox.Enqueue("{\"t\":\"pong\"}");
                return;
            }
            if (t == "pong") return;

            if (t == "welcome")
            {
                int online = obj["online"] != null && obj["online"].Type == JTokenType.Integer ? obj["online"].Value<int>() : 0;
                _onlineCount = online;
                return;
            }

            if (t == "announce")
            {
                string title = Str(obj, "title");
                string msg = Str(obj, "message");
                bool sound = obj["sound"] == null || obj["sound"].Type != JTokenType.Boolean || obj["sound"].Value<bool>();
                float dur = obj["duration"] != null ? (float)obj["duration"].Value<double>() : 12f;
                _announceInbox.Enqueue(new PendingAnnounce
                {
                    Title = title,
                    Message = msg,
                    Sound = sound,
                    Duration = dur
                });
                return;
            }

            if (t == "history")
            {
                // 历史补发只推进序号游标并暂存最近几条上下文, 不在常态界面直接铺开:
                // 平时安静不扰民, 玩家打开聊天输入框时能看到近期上下文 + 分隔线
                List<ChatEntry> historyCtx = new List<ChatEntry>();
                long batchMaxSeq = 0L;
                JArray items = obj["items"] as JArray;
                if (items != null)
                {
                    for (int i = 0; i < items.Count; i++)
                    {
                        JObject item = items[i] as JObject;
                        if (item == null) continue;
                        long seq = item["seq"] != null && item["seq"].Type == JTokenType.Integer
                            ? item["seq"].Value<long>() : 0L;
                        if (seq > batchMaxSeq) batchMaxSeq = seq;
                        if (seq > 0)
                        {
                            long cur;
                            while (seq > (cur = Interlocked.Read(ref _lastSeq)))
                            {
                                if (Interlocked.CompareExchange(ref _lastSeq, seq, cur) == cur) break;
                            }
                        }

                        long atMs = item["at"] != null && item["at"].Type == JTokenType.Integer ? item["at"].Value<long>() : 0L;
                        int elo = item["elo"] != null && item["elo"].Type == JTokenType.Integer ? item["elo"].Value<int>() : 0;
                        if (atMs <= 0L) atMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                        // 上下文恢复玩家发言、全服高光播报与管理员公告 (限速提示等仅实时有效的噪音不进上下文)
                        string kind = Str(item, "kind");
                        string body = Str(item, "m");
                        if (kind == "player")
                        {
                            if (string.IsNullOrEmpty(body)) continue;
                            ChatEntry ce = new ChatEntry
                            {
                                Kind = ChatEntryKind.Player,
                                SteamId = Str(item, "id"),
                                Name = Str(item, "name"),
                                Body = body
                            };
                            LiveChatPresentation.Stamp(ce, atMs, elo);
                            historyCtx.Add(ce);
                        }
                        else if (kind == "highlight")
                        {
                            JObject ev = item["ev"] as JObject;
                            string line = LobbyHighlightService.FormatHighlightLine(ev);
                            if (!string.IsNullOrEmpty(line))
                            {
                                ChatEntry ce = new ChatEntry
                                {
                                    Kind = ChatEntryKind.System,
                                    Body = line
                                };
                                LiveChatPresentation.Stamp(ce, atMs, 0);
                                LiveChatPresentation.AttachHighlight(ce, ev);
                                historyCtx.Add(ce);
                            }
                        }
                        else if (kind == "notice")
                        {
                            if (string.IsNullOrEmpty(body)) continue;
                            string title = Str(item, "name");
                            ChatEntry ce = new ChatEntry
                            {
                                Kind = ChatEntryKind.System,
                                Body = LiveChatPresentation.FormatNoticeText(title, body)
                            };
                            LiveChatPresentation.Stamp(ce, atMs, 0);
                            LiveChatPresentation.AttachNotice(ce, title, body);
                            historyCtx.Add(ce);
                        }
                    }
                }

                lock (_contextLock)
                {
                    // 只在本次游戏尚未播种上下文时接受这一批 (通常是启动首次连接的服务端全量快照);
                    // 后续断线重连再收到的 history 批次只推进游标, 不再改动已固定的历史前缀与分隔线位置
                    if (!_contextSeeded && _pendingContextItems == null)
                    {
                        _pendingContextItems = historyCtx;
                        _contextHistoryPending = true;
                    }
                }
                return;
            }

            if (t == "msg")
            {
                ParseWireMessage(obj);
            }
        }

        private void ParseWireMessage(JObject obj)
        {
            if (obj == null) return;
            long atMs = obj["at"] != null && obj["at"].Type == JTokenType.Integer ? obj["at"].Value<long>() : 0L;
            int elo = obj["elo"] != null && obj["elo"].Type == JTokenType.Integer ? obj["elo"].Value<int>() : 0;
            ParsedWireItem item = new ParsedWireItem
            {
                Kind = Str(obj, "kind"),
                Seq = obj["seq"] != null && obj["seq"].Type == JTokenType.Integer ? obj["seq"].Value<long>() : 0L,
                Id = Str(obj, "id"),
                Name = Str(obj, "name"),
                Body = Str(obj, "m"),
                At = atMs > 0L ? atMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Elo = elo,
                Ev = obj["ev"] as JObject
            };
            if (item.Seq > 0)
            {
                long cur;
                while (item.Seq > (cur = Interlocked.Read(ref _lastSeq)))
                {
                    if (Interlocked.CompareExchange(ref _lastSeq, item.Seq, cur) == cur) break;
                }
            }
            _wireInbox.Enqueue(item);
        }

        private readonly object _contextLock = new object();

        private void DrainMainThreadQueues()
        {
            bool rebuildContext = false;
            lock (_contextLock)
            {
                if (_contextHistoryPending)
                {
                    _contextHistoryPending = false;
                    List<ChatEntry> incoming = _pendingContextItems ?? new List<ChatEntry>();
                    _pendingContextItems = null;

                    _sessionContextPrefix.Clear();
                    int start = Math.Max(0, incoming.Count - ContextHistoryCap);
                    // 显式标记为“仅打字态上下文”, 不再依赖负数 ReceivedAt (切频道克隆时会被重置成当前时间而误点亮)
                    float nowRt = Time.realtimeSinceStartup;
                    long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    float oldRt = Mathf.Max(0f, nowRt - 3600f);
                    for (int i = start; i < incoming.Count; i++)
                    {
                        _sessionContextPrefix.Add(incoming[i]);
                    }
                    for (int i = 0; i < _sessionContextPrefix.Count; i++)
                    {
                        ChatEntry ce = _sessionContextPrefix[i];
                        ce.Seen = true;
                        ce.ReceivedAt = oldRt;
                        LiveChatPresentation.MarkContextOnly(ce, true);
                    }
                    if (_sessionContextPrefix.Count > 0)
                    {
                        ChatEntry tipDivider = new ChatEntry
                        {
                            Kind = ChatEntryKind.Local,
                            Body = PcsrColors.Wrap("8A93A5", CsrLoc.T("chat.history.divider")),
                            Seen = true,
                            ReceivedAt = oldRt
                        };
                        LiveChatPresentation.MarkContextOnly(tipDivider, true);
                        // 归属到最后一条历史消息的同一天, 避免实时新消息进来时被当成“今天”而算错日期边界
                        long anchorMs = _sessionContextPrefix.Count > 0
                            ? LiveChatPresentation.ResolveUnixMs(_sessionContextPrefix[_sessionContextPrefix.Count - 1])
                            : nowUnix;
                        LiveChatPresentation.Stamp(tipDivider, anchorMs, 0);
                        _sessionContextPrefix.Add(tipDivider);
                    }
                    _contextSeeded = true;
                    rebuildContext = true;
                }
            }

            List<ChatEntry> added = null;
            bool playSound = false;
            bool playHighlightSfx = false;
            string myId = SafeSteamId();
            Plugin plg = Plugin.Instance;
            _globalChatSfxEnabled = plg == null || plg.EnableGlobalChatSfx == null || plg.EnableGlobalChatSfx.Value;

            ParsedWireItem w;
            while (_wireInbox.TryDequeue(out w))
            {
                if (w == null) continue;
                ChatEntry entry = null;

                if (w.Kind == "player")
                {
                    if (string.IsNullOrEmpty(w.Body)) continue;
                    bool mine = !string.IsNullOrEmpty(w.Id) && w.Id == myId;
                    entry = new ChatEntry
                    {
                        Kind = ChatEntryKind.Player,
                        SteamId = w.Id,
                        Name = w.Name,
                        Body = w.Body,
                        Mine = mine,
                        ReceivedAt = Time.realtimeSinceStartup,
                        Seen = false
                    };
                    LiveChatPresentation.Stamp(entry, w.At, w.Elo);
                    if (mine)
                    {
                        LiveChatChannelController.ConsumeIfEcho(w.Body);
                    }
                    // 大厅聊天提示音: 仅在当前停留在全服频道时播放, 避免在房间频道听到提示音却看不到消息
                    if (!mine && _globalChatSfxEnabled
                        && LiveChatChannelController.CurrentChannel == LiveChatChannel.Global)
                    {
                        playSound = true;
                    }
                }
                else if (w.Kind == "notice")
                {
                    if (string.IsNullOrEmpty(w.Body)) continue;
                    entry = new ChatEntry
                    {
                        Kind = ChatEntryKind.System,
                        Body = LiveChatPresentation.FormatNoticeText(w.Name, w.Body),
                        ReceivedAt = Time.realtimeSinceStartup,
                        Seen = false
                    };
                    LiveChatPresentation.Stamp(entry, w.At, 0);
                    LiveChatPresentation.AttachNotice(entry, w.Name, w.Body);
                }
                else if (w.Kind == "local")
                {
                    if (w.Body == "__RATE_LIMITED__")
                    {
                        entry = new ChatEntry
                        {
                            Kind = ChatEntryKind.Local,
                            Body = CsrLoc.T("chat.global.ratelimit"),
                            ReceivedAt = Time.realtimeSinceStartup,
                            Seen = false
                        };
                        LiveChatPresentation.Stamp(entry, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0);
                    }
                }
                else if (w.Kind == "highlight")
                {
                    bool showHighlight = plg == null || plg.EnableGlobalHighlightDisplay == null || plg.EnableGlobalHighlightDisplay.Value;
                    if (!showHighlight) continue;

                    string line = LobbyHighlightService.FormatHighlightLine(w.Ev);
                    if (!string.IsNullOrEmpty(line))
                    {
                        entry = new ChatEntry
                        {
                            Kind = ChatEntryKind.System,
                            Body = line,
                            ReceivedAt = Time.realtimeSinceStartup,
                            Seen = false
                        };
                        LiveChatPresentation.Stamp(entry, w.At, 0);
                        LiveChatPresentation.AttachHighlight(entry, w.Ev);
                        // 高光播报属于全服频道内容: 只在全服频道可见时播放提示音
                        if (_globalChatSfxEnabled
                            && LiveChatChannelController.CurrentChannel == LiveChatChannel.Global)
                        {
                            playHighlightSfx = true;
                        }
                    }
                }

                if (entry == null) continue;
                AddToGlobalList(entry);
                if (added == null) added = new List<ChatEntry>();
                added.Add(entry);
            }

            if (!_soundQueue.IsEmpty) { byte b; while (_soundQueue.TryDequeue(out b)) { } playSound = true; }

            PendingAnnounce ann;
            while (_announceInbox.TryDequeue(out ann))
            {
                if (ann == null || string.IsNullOrEmpty(ann.Message)) continue;
                Action<string, string, bool, float> cb = OnServerAnnounce;
                if (cb != null)
                {
                    cb(ann.Title, ann.Message, ann.Sound, ann.Duration);
                }
                else
                {
                    ShowServerAnnounceToast(ann.Title, ann.Message, ann.Sound, ann.Duration);
                }
            }

            if (playHighlightSfx)
            {
                PcsrSfx.Play(PcsrSfxId.VoteStart, 1f, 0.85f);
            }
            else if (playSound)
            {
                PcsrSfx.Play(PcsrSfxId.ChatNotify);
            }

            if (rebuildContext)
            {
                // 前缀 + 分隔线已固定在顶部, 下方依次接上实时/本地消息与系统欢迎提示
                LiveChatChannelController.RebuildGlobalViewWithContext();
            }

            if (rebuildContext)
            {
                // RebuildGlobalViewWithContext 已从 SnapshotGlobalEntries 全量重排 (含本帧 added), 不要重复追加
                if (added != null) RaiseMessagesChanged();
            }
            else if (added != null)
            {
                LiveChatChannelController.NotifyGlobalMessagesAdded(added);
                RaiseMessagesChanged();
            }
        }

        private void RebuildGlobalIfActive()
        {
            LiveChatChannelController.RebuildGlobalViewWithContext();
        }

        private void ShowServerAnnounceToast(string title, string message, bool sound, float duration)
        {
            string tag = CsrLoc.T("broadcast.tag.notice");
            string plain = message.Length > 90 ? message.Substring(0, 90) + "…" : message;
            BroadcastNoticeToast.Enqueue("srv:" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                tag, title, plain, EscapeTags(message), duration, sound, false);
            // 无服务端 notice 帧回调时的兜底本地入列 (正常由服务端广播的 notice 消息入列, 避免双份)
            if (OnServerAnnounce == null)
            {
                ChatEntry ce = new ChatEntry
                {
                    Kind = ChatEntryKind.System,
                    Body = LiveChatPresentation.FormatNoticeText(title, message),
                    ReceivedAt = Time.realtimeSinceStartup,
                    Seen = false
                };
                LiveChatPresentation.Stamp(ce, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0);
                LiveChatPresentation.AttachNotice(ce, title, message);
                PushLocalToGlobal(ce);
            }
        }

        private bool _globalChatSfxEnabled = true;

        private void AddToGlobalList(ChatEntry e)
        {
            _globalEntries.Add(e);
            while (_globalEntries.Count > MaxGlobalEntries)
            {
                _globalEntries.RemoveAt(0);
            }
        }

        public List<ChatEntry> SnapshotGlobalEntries()
        {
            const int maxCombined = 220;
            int liveTake = Math.Min(_globalEntries.Count, Math.Max(0, maxCombined - _sessionContextPrefix.Count));
            int liveStart = _globalEntries.Count - liveTake;
            List<ChatEntry> list = new List<ChatEntry>(_sessionContextPrefix.Count + liveTake);
            for (int i = 0; i < _sessionContextPrefix.Count; i++) list.Add(_sessionContextPrefix[i]);
            for (int i = liveStart; i < _globalEntries.Count; i++) list.Add(_globalEntries[i]);
            return list;
        }

        private void RaiseMessagesChanged()
        {
            Action h = OnMessagesChanged;
            if (h != null) h();
        }

        private void ScheduleRetry()
        {
            float delay = BackoffSeconds[Mathf.Min(_attempt, BackoffSeconds.Length - 1)];
            _attempt++;
            _retryAt = Time.realtimeSinceStartup + delay;
        }

        private void CloseSocket()
        {
            _isConnected = false;
            _connecting = false;
            _connectFinishedPending = false;
            CancellationTokenSource cts = _cts;
            ClientWebSocket sock = _socket;
            _cts = null;
            _socket = null;
            if (cts != null) { try { cts.Cancel(); } catch { } }
            if (sock != null)
            {
                if (sock.State == WebSocketState.Connecting)
                {
                    // Connecting 状态的 sock 不能走 CloseAsync (会抛 InvalidOperationException), 必须 Abort 强杀 TCP
                    SafeAbortSocket(sock);
                    try { if (cts != null) cts.Dispose(); } catch { }
                    return;
                }

                Task.Run(delegate
                {
                    try
                    {
                        if (sock.State == WebSocketState.Open)
                        {
                            Task closeTask = sock.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                            Task.WaitAny(new Task[] { closeTask }, 800);
                        }
                    }
                    catch { }
                    finally
                    {
                        SafeAbortSocket(sock);
                        try { if (cts != null) cts.Dispose(); } catch { }
                    }
                });
            }
        }

        private static void SafeAbortSocket(ClientWebSocket sock)
        {
            if (sock == null) return;
            try { sock.Abort(); } catch { }
            try { sock.Dispose(); } catch { }
        }

        // ===== 发言与本地系统消息注入 =====

        public bool SendChat(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            text = text.Trim();
            if (text.Length == 0) return false;
            if (text.Length > 200) text = text.Substring(0, 200);
            if (text.StartsWith(PcsrProtocol.PacketPrefix, StringComparison.Ordinal)) return false;
            if (!IsConnected) return false;

            JObject obj = new JObject { ["t"] = "chat", ["m"] = text };
            _outbox.Enqueue(obj.ToString(Newtonsoft.Json.Formatting.None));
            KickSendLoop();
            return true;
        }

        public void PushLocalToGlobal(ChatEntry entry)
        {
            if (entry == null) return;
            if (entry.ReceivedAt <= 0f) entry.ReceivedAt = Time.realtimeSinceStartup;
            AddToGlobalList(entry);
            LiveChatChannelController.NotifyGlobalMessagesAdded(new List<ChatEntry> { entry });
            RaiseMessagesChanged();
        }

        // 重要通告: 两个频道的视图都立即塞入, 玩家停在哪个频道都能第一时间看到
        public static void PushLocalNoticeToAllChannels(string richText)
        {
            PushLocalNoticeToChannel(richText, true);
            PushLocalNoticeToChannel(richText, false);
        }

        public static void PushLocalNoticeToChannel(string richText, bool toGlobal)
        {
            if (string.IsNullOrEmpty(richText)) return;
            ChatEntry entry = new ChatEntry
            {
                Kind = ChatEntryKind.System,
                Body = richText,
                ReceivedAt = Time.realtimeSinceStartup,
                Seen = false
            };
            LiveChatPresentation.Stamp(entry, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0);
            if (toGlobal)
            {
                if (Instance != null) Instance.PushLocalToGlobal(entry);
            }
            else
            {
                LiveChatChannelController.PushDirectToRoomChannel(entry);
            }
        }

        public static string ResolveLiveBaseUrl()
        {
            try
            {
                string primary = CloudEndpointResolver.Primary;
                if (!string.IsNullOrEmpty(primary) && !IsWorkersDev(primary)) return primary.TrimEnd('/');
            }
            catch { }
            string def = ModConfig.DefaultRelayUrl;
            if (!string.IsNullOrEmpty(def) && !IsWorkersDev(def)) return def.TrimEnd('/');
            return "";
        }

        public void ForceReconnectForRelaySwitch()
        {
            if (!IsConnected && !_connecting) return;
            CloseSocket();
            _retryAt = 0f;
            _attempt = 0;
        }

        private string ResolveNextConnectBaseUrl()
        {
            string primary = PcsrRelayFailover.ActiveChatBaseUrl(ResolveLiveBaseUrl());
            string def = ModConfig.DefaultRelayUrl;
            if (!string.IsNullOrEmpty(def) && IsWorkersDev(def)) def = "";
            string other = (primary != null && def != null
                && !string.Equals(primary.TrimEnd('/'), def.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                ? def.TrimEnd('/') : primary;

            _connectRoundRobin++;
            // 首次失败之后的重试在 primary / 备用非 workers 节点之间轮换 (启用中继故障切换后始终跟随所选线路)
            if (!PcsrRelayFailover.IsOnBackup && _connectRoundRobin > 1 && !string.IsNullOrEmpty(other) && _attempt % 2 == 0)
            {
                return other;
            }
            return primary;
        }

        private static bool IsWorkersDev(string url)
        {
            return !string.IsNullOrEmpty(url) && url.IndexOf(".workers.dev", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static string SafeSteamId()
        {
            try { return SteamIdentity.GetSteamId64() ?? ""; } catch { return ""; }
        }

        private static string Str(JToken t, string key)
        {
            if (t == null) return "";
            JToken v = t[key];
            return (v != null && v.Type != JTokenType.Null) ? v.ToString() : "";
        }

        public static string EscapeTags(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            return raw.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }
    }
}
