using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RankedPeak.Live;
using RankedPeak.Localization;
using RankedPeak.Services;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace PeakCSR
{
    public enum LiveChatChannel
    {
        Global = 0,
        Room = 1
    }

    // 双频道聊天室核心控制:
    //   1) 让 RANKED 聊天框在 Title 主菜单也显示, 并一次性帮玩家把 ShowOutsideRace / Enabled 设为 true
    //   2) 维护两套独立消息缓冲 (全服 / 房间), 切换频道时替换渲染内容, 互不串台
    //   3) 提供顶部频道胶囊按钮与 Tab 键切换, 房间有未读消息时显示未读数
    //   4) 接管发言路由: 房间频道且已连接 -> RaceLiveConnection.SendChat; 否则走全服频道或本地回显
    public sealed class LiveChatChannelController : MonoBehaviour
    {
        private const string InitFlagFile = "chat_outside_race_initialized.done";
        private const float TabCooldownSeconds = 0.25f;
        private const int ChannelHistoryCap = 160;

        public static LiveChatChannel CurrentChannel { get; private set; } = LiveChatChannel.Global;

        private static LiveChatChannelController _instance;
        private LiveChatOverlay _overlay;
        private readonly List<ChatEntry> _roomEntries = new List<ChatEntry>();
        private string _roomHistoryCode = "";
        private int _roomUnread;
        private bool _swapping;
        private bool _initialViewSynced;
        private bool _onlineWelcomePushed;

        // 私有字段反射引用
        private static FieldInfo _fEntries;
        private static FieldInfo _fComposing;
        private static FieldInfo _fWriting;
        private static FieldInfo _fWritingSinceFrame;
        private static FieldInfo _fHiddenByUser;
        private static FieldInfo _fPanel;
        private static FieldInfo _fHintLabel;
        private static FieldInfo _fInputLabel;
        private static MethodInfo _mStartWriting;
        private static MethodInfo _mStopWriting;
        private static MethodInfo _mGateReason;
        private static bool _reflectReady;

        // 频道 UI
        private RectTransform _barRoot;
        private Image _barBg;
        private Button _btnGlobal;
        private Button _btnRoom;
        private Image _imgGlobal;
        private Image _imgRoom;
        private TextMeshProUGUI _txtGlobal;
        private TextMeshProUGUI _txtRoom;
        private float _lastTabTime;
        private float _nextRoomCodeCheck;
        private float _nextBarLabelTick;
        private string _lastGlobalLabel = "";
        private string _lastRoomLabel = "";
        private bool _lastBarGlobalActive;
        private bool _lastBarRoomActive;
        private bool _barLabelStateInit;
        private bool _wasGlobalConnected;
        private bool _globalDisconnectNotified;

        // 每帧路径严禁 AccessTools.TypeByName(全程序集扫描, 单次 6~8ms, 主菜单直接掉到 20FPS)
        private static PropertyInfo _pChatEnabled;
        private static PropertyInfo _pChatOutsideRace;
        private static PropertyInfo _pChatFocusKey;
        private static PropertyInfo _pConfigValue;

        public static void EnsureInitialized(GameObject host)
        {
            EnsureReflection();
            TryApplyOutsideRaceConfigOnce();
            if (_instance != null || host == null) return;
            host.AddComponent<LiveChatChannelController>();
        }

        private void Awake()
        {
            _instance = this;
            CsrLoc.OnLanguageChanged += OnLanguageChanged;
        }

        private void OnDestroy()
        {
            CsrLoc.OnLanguageChanged -= OnLanguageChanged;
            if (ReferenceEquals(_instance, this)) _instance = null;
        }

        private void OnLanguageChanged()
        {
            RefreshBarLabels();
        }

        private void Update()
        {
            try
            {
                if (_overlay == null)
                {
                    _overlay = UnityEngine.Object.FindAnyObjectByType<LiveChatOverlay>();
                }
                EnsureBar();
                HandleChannelHotkeys();
                TickRoomCodeSync();

                if (!_initialViewSynced && GetNativeEntries() != null)
                {
                    _initialViewSynced = true;
                    if (CurrentChannel == LiveChatChannel.Global)
                    {
                        SyncNativeEntriesFromList(GetGlobalListSnapshot());
                    }
                }

                // 全服 WebSocket 真正连上后再给欢迎提示; 已连上后掉线与重连恢复分别给系统提示与音效
                TickGlobalConnectionNotice(LobbyChatService.Instance);

                // 全服发言超时兜底: 超过 2.5s 未收到服务端回包, 提示玩家消息可能未送达
                float now = Time.realtimeSinceStartup;
                for (int i = _pendingEchoes.Count - 1; i >= 0; i--)
                {
                    if (now - _pendingEchoes[i].Value > 2.5f)
                    {
                        string lostText = _pendingEchoes[i].Key;
                        _pendingEchoes.RemoveAt(i);
                        LobbyChatService.PushLocalNoticeToChannel(
                            PcsrColors.Wrap("8A93A5", CsrLoc.T("chat.global.echo_timeout")), true);
                    }
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("chat.channel.update"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 双频道聊天控制器异常: " + ex.Message);
                }
            }
        }

        // ===== 一次性开启 RANKED 聊天开关 =====

        public static void TryApplyOutsideRaceConfigOnce()
        {
            try
            {
                string marker = PcsrDataPaths.Resolve(InitFlagFile);
                if (System.IO.File.Exists(marker)) return;

                BepInEx.Configuration.ConfigFile cfg = ResolveRankedConfigFile();
                if (cfg != null)
                {
                    var enabledEntry = cfg.Bind("Chat", "Enabled", true, "");
                    if (!enabledEntry.Value) enabledEntry.Value = true;

                    var outsideEntry = cfg.Bind("Chat", "ShowOutsideRace", false, "");
                    outsideEntry.Value = true;
                }

                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(marker));
                System.IO.File.WriteAllText(marker, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
                PcsrLog.LogInfo("[PeakCSR] 已初始化 RANKED 聊天室为常显 (Chat.Enabled=true, ShowOutsideRace=true)。");
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 初始化 RANKED 聊天常显失败: " + ex.Message);
            }
        }

        private static BepInEx.Configuration.ConfigFile ResolveRankedConfigFile()
        {
            try
            {
                // RankedPeak.Plugin 继承 BaseUnityPlugin, 可通过 BepInEx.Chainloader.PluginInfos 或直接属性拿到实例
                Type t = AccessTools.TypeByName("RankedPeak.Plugin");
                if (t != null)
                {
                    // 找静态 Instance (如果有)
                    FieldInfo fi = AccessTools.Field(t, "Instance");
                    object inst = fi != null ? fi.GetValue(null) : null;
                    if (inst == null)
                    {
                        // 从 Chainloader 拿 (最稳, 无需静态 Instance 字段)
                        foreach (var kv in BepInEx.Bootstrap.Chainloader.PluginInfos)
                        {
                            if (kv.Value != null && kv.Value.Instance != null && kv.Value.Instance.GetType() == t)
                            {
                                inst = kv.Value.Instance;
                                break;
                            }
                        }
                    }
                    if (inst != null)
                    {
                        PropertyInfo pi = t.GetProperty("Config", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (pi != null)
                        {
                            BepInEx.Configuration.ConfigFile cf = pi.GetValue(inst, null) as BepInEx.Configuration.ConfigFile;
                            if (cf != null) return cf;
                        }
                    }
                }

                // 兜底: 直接按同路径打开磁盘上的 cfg 文件 (BepInEx 会自动维护同路径句柄缓存)
                string dir = System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "com.rankedpeak.mod.cfg");
                if (System.IO.File.Exists(dir))
                {
                    return new BepInEx.Configuration.ConfigFile(dir, true);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 获取 RANKED ConfigFile 异常: " + ex.Message);
            }
            return null;
        }

        // ===== 区域与输入闸门 (供补丁调用) =====

        public static bool IsMainMenuSceneName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return string.Equals(name, "Title", StringComparison.Ordinal)
                || string.Equals(name, "MainMenu", StringComparison.Ordinal)
                || string.Equals(name, "Pretitle", StringComparison.Ordinal);
        }

        // ZoneAllows 补丁扩展: 原本放行 Level_* / Airport, 我们额外放行主菜单 Title/MainMenu/Pretitle
        public static bool ExtendedZoneAllows(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return false;
            if (sceneName.StartsWith("Level_", StringComparison.Ordinal)) return true;
            if (sceneName.IndexOf("Airport", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return IsMainMenuSceneName(sceneName);
        }

        // 判断当前游戏内 (非全屏弹窗 UI 输入框焦点时) 按 Y 是否允许唤起聊天
        public static bool CanStartWritingInCurrentState()
        {
            if (HandbookView.IsAnyOpen) return false;
            if (PcsrMenuWindow.Instance != null && PcsrMenuWindow.Instance.IsOpen) return false;
            if (ModalGuard.CapturingKey || ModalGuard.TextInputActive) return false;
            // 其他 RANKED 窗口开着时不抢 Y
            if (ModalGuard.AnyOpen) return false;
            // 任意 TMP_InputField 正在聚焦打字时 (如搜索框/开发者密码框/自定义房间名) 不抢 Y
            try
            {
                UnityEngine.EventSystems.EventSystem es = UnityEngine.EventSystems.EventSystem.current;
                GameObject sel = es != null ? es.currentSelectedGameObject : null;
                if (sel != null)
                {
                    TMP_InputField input = sel.GetComponent<TMP_InputField>();
                    if (input != null && input.isFocused) return false;
                }
            }
            catch { }
            return IsChatPanelAllowedNow();
        }

        public static bool IsChatPanelAllowedNow()
        {
            // 与 GateReason 核心逻辑一致, 但 ZoneAllows 换成 ExtendedZoneAllows; 反射句柄全部走缓存
            EnsureReflectionStaticFields();
            try
            {
                bool enabled = ReadCachedConfigBool(_pChatEnabled, true);
                if (!enabled) return false;
            }
            catch { }

            if (_fHiddenByUser != null && _instance != null && _instance._overlay != null)
            {
                try
                {
                    if ((bool)_fHiddenByUser.GetValue(_instance._overlay)) return false;
                }
                catch { }
            }

            string scene = SceneManager.GetActiveScene().name;
            return ExtendedZoneAllows(scene);
        }

        private static bool ReadCachedConfigBool(PropertyInfo entryProp, bool fallback)
        {
            if (entryProp == null || _pConfigValue == null) return fallback;
            object entryObj = entryProp.GetValue(null, null);
            if (entryObj == null) return fallback;
            object v = _pConfigValue.GetValue(entryObj, null);
            return v is bool ? (bool)v : fallback;
        }

        // 处理原版的 GateReason: 当 ModeAllows / ZoneAllows 因为我们的补丁放行时, GateReason 已返回 null
        // 这里提供给 Patch: 若原版 GateReason 因为 ZoneAllows 或 ModeAllows 返回非 null, 且满足我们放行条件则改为 null
        public static string AdjustGateReason(string original)
        {
            if (original == null) return null;
            if (!IsChatPanelAllowedNow()) return original;

            // 如果原版 ChatOutsideRace 被玩家关掉且不在竞速中, 但在主菜单我们希望聊天室依然可用 -> 由 ShowOutsideRace 已设 true 保证
            // 双保险: 只要不是 ChatEnabled=false / PreviewMode 之外的屏蔽原因, 在主菜单或 Level/Airport 放行
            return null;
        }

        // ===== 消息双轨记录与路由 =====

        private static FieldInfo _fHistoryRaceCode;

        public static void SyncNativeHistoryRaceCodeField(LiveChatOverlay instance, string code)
        {
            EnsureReflectionStaticFields();
            if (_fHistoryRaceCode != null && instance != null)
            {
                try { _fHistoryRaceCode.SetValue(instance, code); } catch { }
            }
        }

        private static void EnsureReflection()
        {
            EnsureReflectionStaticFields();
        }

        private List<ChatEntry> GetNativeEntries()
        {
            EnsureReflection();
            if (_overlay == null) _overlay = UnityEngine.Object.FindAnyObjectByType<LiveChatOverlay>();
            if (_overlay == null || _fEntries == null) return null;
            return _fEntries.GetValue(_overlay) as List<ChatEntry>;
        }

        // 当 RANKED 自己房间号变化导致清空 _entries 时, 同步清掉 _roomEntries
        public static void OnRaceHistoryDropped(LiveChatOverlay inst)
        {
            if (_instance == null) return;
            _instance.HandleRoomCodeChange();
        }

        private void TickRoomCodeSync()
        {
            if (Time.realtimeSinceStartup < _nextRoomCodeCheck) return;
            _nextRoomCodeCheck = Time.realtimeSinceStartup + 0.5f;
            HandleRoomCodeChange();
        }

        private string CurrentRoomCode()
        {
            try { return RaceService.Instance != null && RaceService.Instance.CurrentRace != null ? RaceService.Instance.CurrentRace.InviteCode ?? "" : ""; }
            catch { return ""; }
        }

        // 记录「本局玩家是否手动切回过全服」: 若手动切过, 本局不再自动拉回房间; 下一局重新自动跟随
        private bool _manualGlobalThisRace = false;

        private void HandleRoomCodeChange()
        {
            string code = CurrentRoomCode();
            bool codeChanged = !string.Equals(code, _roomHistoryCode, StringComparison.Ordinal);
            if (codeChanged)
            {
                _roomHistoryCode = code;
                _roomEntries.Clear();
                _roomUnread = 0;
                _manualGlobalThisRace = false;

                // 若根本没进房 (回到主菜单且 CurrentRace == null), 自动切回全服频道方便继续聊天
                bool inMatchScene = MatchTeardownService.IsInMatchScene();
                if (string.IsNullOrEmpty(code) && !inMatchScene)
                {
                    SwitchChannel(LiveChatChannel.Global, false);
                }
            }

            // 开局跟随: 有新房间号且已进入地图场景时, 若玩家还挂在全服频道, 自动切到房间频道
            // (放在 codeChanged 之外持续检测: 房间号先到、地图后加载完成时也能在场景切好后跟上)
            if (!string.IsNullOrEmpty(code) && CurrentChannel == LiveChatChannel.Global
                && !_manualGlobalThisRace && MatchTeardownService.IsInMatchScene())
            {
                SwitchChannel(LiveChatChannel.Room, false);
                // 自动切过去但还没有任何房间消息时, 给一条轻提示告知已切换到房间频道
                if (_roomEntries.Count == 0)
                {
                    PushDirectRoomInternal(new ChatEntry
                    {
                        Kind = ChatEntryKind.Local,
                        Body = PcsrColors.Wrap("8A93A5", CsrLoc.T("chat.room.auto_switched")),
                        ReceivedAt = Time.realtimeSinceStartup - 3600f
                    });
                }
            }

            if (codeChanged && CurrentChannel == LiveChatChannel.Room)
            {
                SyncNativeEntriesFromList(_roomEntries);
            }
            RefreshBarLabels();
        }

        // 外部 (反射调用 OnEntry 前) 的拦截处理:
        //   - 本地通过 gateway.PushSystemChat 注入的消息 -> 进入房间列表
        //   - 网络收到的真实玩家发言 -> 根据发言归属进入房间列表 (网关事件触发)
        //   - 若当前显示的是全服频道, 则不让这条消息污染原版 _entries, 只存进房间列表并累加未读角标
        public static void CaptureIncomingChat(ChatEntry entry)
        {
            if (_instance == null || entry == null) return;
            _instance.CaptureIncomingInternal(entry);
        }

        private void CaptureIncomingInternal(ChatEntry entry)
        {
            if (entry.Body != null && entry.Body.StartsWith(PcsrProtocol.PacketPrefix, StringComparison.Ordinal)) return;

            LiveChatPresentation.StampIfMissing(entry);
            _roomEntries.Add(entry);
            while (_roomEntries.Count > ChannelHistoryCap)
            {
                _roomEntries.RemoveAt(0);
            }

            if (CurrentChannel == LiveChatChannel.Global)
            {
                _roomUnread++;
                RefreshBarLabels();
            }
        }

        // 原版 OnEntry 补丁 Prefix 返回 false 时拦截原版写 _entries
        public static bool ShouldSuppressNativeOnEntry(ChatEntry entry)
        {
            if (_instance == null) return false;
            if (CurrentChannel != LiveChatChannel.Global || _instance._swapping) return false;

            // 带 [PCSR] 标记的本地关键对局提示 (5秒载图/投票邀请/结算等) 即使在全服频道也允许即时显示
            // 它们也会留在房间列表里供切回房间查看; 但普通玩家发言严格隔离不串台
            if (entry != null && entry.Kind != ChatEntryKind.Player
                && !string.IsNullOrEmpty(entry.Body) && entry.Body.IndexOf("[PCSR]", StringComparison.Ordinal) >= 0)
            {
                return false;
            }
            return true;
        }

        // 全服首次上下文播种完成: 用 SnapshotGlobalEntries (已含固定历史前缀+分隔线) 重排当前全服视图
        // 若当前不在全服频道, 切回全服时 SwitchChannel 也会从 SnapshotGlobalEntries 拿到同样的固定前缀
        public static void RebuildGlobalViewWithContext()
        {
            if (_instance == null) return;
            if (CurrentChannel != LiveChatChannel.Global) return;
            _instance.SyncNativeEntriesFromList(_instance.GetGlobalListSnapshot());
        }

        private List<ChatEntry> GetGlobalListSnapshot()
        {
            return LobbyChatService.Instance != null
                ? LobbyChatService.Instance.SnapshotGlobalEntries()
                : new List<ChatEntry>();
        }

        // 打开聊天打字态或视图异常为空时, 用频道主数据源重新同步原生 _entries
        public static void EnsureChannelViewSyncedFor(LiveChatOverlay inst)
        {
            if (_instance == null || inst == null) return;
            List<ChatEntry> native = _instance.GetNativeEntries();
            if (native == null) return;

            List<ChatEntry> source = CurrentChannel == LiveChatChannel.Global
                ? _instance.GetGlobalListSnapshot()
                : _instance._roomEntries;

            if (native.Count == 0 && source.Count > 0)
            {
                _instance.SyncNativeEntriesFromList(source);
                return;
            }

            // 若首屏明显未同步 (条数差很多或尾条不是同一份内容), 重排一次
            bool tailMismatch = source.Count > 0 && native.Count > 0
                && !string.Equals(native[native.Count - 1].Body, source[source.Count - 1].Body, StringComparison.Ordinal);
            if (tailMismatch || (source.Count - native.Count > 2) || (native.Count - source.Count > 2))
            {
                _instance.SyncNativeEntriesFromList(source);
            }
        }

        // 全服新消息到达 (来自 LobbyChatService 主线程)
        public static void NotifyGlobalMessagesAdded(List<ChatEntry> added)
        {
            if (_instance == null || added == null || added.Count == 0) return;
            _instance.NotifyGlobalAddedInternal(added);
        }

        private void NotifyGlobalAddedInternal(List<ChatEntry> added)
        {
            if (CurrentChannel != LiveChatChannel.Global)
            {
                // 不在全服频道时, 全服消息只存在 LobbyChatService._globalEntries, 不塞进当前房间视图
                RefreshBarLabels();
                return;
            }

            List<ChatEntry> native = GetNativeEntries();
            if (native == null) return;
            for (int i = 0; i < added.Count; i++)
            {
                ChatEntry e = added[i];
                if (e == null) continue;
                native.Add(e);
            }
            while (native.Count > ChannelHistoryCap) native.RemoveAt(0);
            RefreshBarLabels();
        }

        // 直接向房间频道注入一条系统消息 (不依赖网关延迟队列)
        public static void PushDirectToRoomChannel(ChatEntry entry)
        {
            if (entry == null) return;
            if (_instance != null)
            {
                _instance.PushDirectRoomInternal(entry);
                return;
            }
            // 实例未创建时兜底直接调原版 OnEntry
            LiveChatOverlay ov = UnityEngine.Object.FindAnyObjectByType<LiveChatOverlay>();
            if (ov != null)
            {
                MethodInfo m = AccessTools.Method(typeof(LiveChatOverlay), "OnEntry");
                if (m != null)
                {
                    m.Invoke(ov, new object[] { entry });
                }
            }
        }

        private void PushDirectRoomInternal(ChatEntry entry)
        {
            _roomEntries.Add(entry);
            while (_roomEntries.Count > ChannelHistoryCap)
            {
                _roomEntries.RemoveAt(0);
            }
            if (CurrentChannel == LiveChatChannel.Room)
            {
                // 原地追加, 不清空重建旧条目, 避免重置正在阅读的旧消息淡出计时
                List<ChatEntry> native = GetNativeEntries();
                if (native != null)
                {
                    native.Add(entry);
                    while (native.Count > 64) native.RemoveAt(0);
                }
            }
            else
            {
                _roomUnread++;
                RefreshBarLabels();
            }
        }

        // 兼容 LiveChatHistoryPatch: 房间频道开启打字态回滚时用原版 _entries (即当前频道的消息列表);
        // 全服频道打字态同样复用 LiveChatHistoryPatch 的展开与滚轮回滚, 体验完全一致!

        public void SwitchChannel(LiveChatChannel target, bool userInitiated = true)
        {
            // 房间频道实际可用性放宽: 有房间号即允许切入 (即使 RaceLiveConnection 还在握手),
            // 否则开局场景刚加载完但 WS 未握手完成时自动切换会被弹回全服
            if (target == LiveChatChannel.Room && !IsRoomChannelAvailable() && string.IsNullOrEmpty(CurrentRoomCode()))
            {
                target = LiveChatChannel.Global;
            }

            if (userInitiated)
            {
                if (target == LiveChatChannel.Global && !string.IsNullOrEmpty(CurrentRoomCode()))
                {
                    _manualGlobalThisRace = true;
                }
                else if (target == LiveChatChannel.Room)
                {
                    _manualGlobalThisRace = false;
                }
            }
            if (CurrentChannel == target)
            {
                if (target == LiveChatChannel.Room) _roomUnread = 0;
                RefreshBarLabels();
                return;
            }

            CurrentChannel = target;
            _swapping = true;
            try
            {
                if (target == LiveChatChannel.Global)
                {
                    List<ChatEntry> globalList = LobbyChatService.Instance != null
                        ? LobbyChatService.Instance.SnapshotGlobalEntries()
                        : new List<ChatEntry>();
                    SyncNativeEntriesFromList(globalList);
                }
                else
                {
                    _roomUnread = 0;
                    SyncNativeEntriesFromList(_roomEntries);
                }
            }
            finally
            {
                _swapping = false;
            }

            if (_overlay != null)
            {
                LiveChatHistorySupport.ClearArchiveFor(_overlay);
            }

            RefreshBarLabels();
            if (userInitiated) PcsrSfx.Play(PcsrSfxId.UiClick, 1f, 0.6f);
        }

        public static void CycleChannel()
        {
            if (_instance == null) return;
            LiveChatChannel next = CurrentChannel == LiveChatChannel.Global ? LiveChatChannel.Room : LiveChatChannel.Global;
            _instance.SwitchChannel(next, true);
        }

        public static bool IsRoomChannelAvailable()
        {
            RaceLiveConnection conn = RaceLiveConnection.Instance;
            if (conn != null && conn.IsConnected && conn.IsActive) return true;
            // 结算刚结束时连接可能仍在或保留快照, 只要 CurrentRace 存在且处于对局世界也可保留展示
            try
            {
                RaceInfo race = RaceService.Instance != null ? RaceService.Instance.CurrentRace : null;
                if (race != null && MatchTeardownService.IsInMatchScene()) return true;
            }
            catch { }
            return false;
        }

        private void SyncNativeEntriesFromList(List<ChatEntry> source)
        {
            List<ChatEntry> native = GetNativeEntries();
            if (native == null) return;
            native.Clear();
            if (source == null) return;

            // 打字态回滚补丁支持展开列表, 不再强砍到 64 (上限 180, 其中前缀历史上下文固定保留在顶部)
            int start = Math.Max(0, source.Count - 180);
            float now = Time.realtimeSinceStartup;
            for (int i = start; i < source.Count; i++)
            {
                ChatEntry e = source[i];
                if (e == null) continue;
                // 克隆一份共享文本属性; 原样保留 ReceivedAt 与 ContextOnly 标记:
                // 切频道只换视图, 绝不能把打字态里看过的旧历史改写成 now 而挂到常态淡出队列
                ChatEntry copy = new ChatEntry
                {
                    Kind = e.Kind,
                    SteamId = e.SteamId,
                    Name = e.Name,
                    Body = e.Body,
                    Mine = e.Mine,
                    Seen = true,
                    ReceivedAt = e.ReceivedAt,
                    LayoutText = e.LayoutText,
                    LayoutWidth = e.LayoutWidth,
                    LayoutHeight = e.LayoutHeight,
                    LayoutForWidth = e.LayoutForWidth
                };
                LiveChatPresentation.CopyMeta(e, copy);
                // 保持原已见状态: 若原条目未见过则也标记为已见但不重置长时间
                native.Add(copy);
            }
        }

        // ===== 频道栏 UI =====

        private void EnsureBar()
        {
            if (_overlay == null) return;
            EnsureReflection();
            if (_fPanel == null) return;

            RectTransform panel = _fPanel.GetValue(_overlay) as RectTransform;
            if (panel == null)
            {
                HideBar();
                return;
            }

            // 频道胶囊只在打开聊天输入框 (打字态) 且面板可见时显示; 平时挂机与面板一起收起
            bool writing = LiveChatOverlay.TypingActive;
            if (!writing || !panel.gameObject.activeSelf)
            {
                HideBar();
                return;
            }

            if (_barRoot != null && _barRoot.parent != panel.transform)
            {
                UnityEngine.Object.Destroy(_barRoot.gameObject);
                _barRoot = null;
            }

            if (_barRoot == null)
            {
                _barBg = PeakWindowStyle.CreateSurface(panel, "PcsrChannelBar", new Color(0.05f, 0.06f, 0.08f, 0.72f), 6);
                _barRoot = _barBg.rectTransform;
                _barBg.raycastTarget = false;

                _btnGlobal = PeakWindowStyle.CreatePill(_barRoot, "BtnGlobal", "", 4f, 3f, 108f, 24f, 14f);
                NativeUiFactory.Place(_btnGlobal.GetComponent<RectTransform>(), 4f, 3f, 108f, 24f);
                _imgGlobal = _btnGlobal.GetComponent<Image>();
                _txtGlobal = _btnGlobal.GetComponentInChildren<TextMeshProUGUI>(true);
                _btnGlobal.onClick.AddListener(new UnityAction(delegate { SwitchChannel(LiveChatChannel.Global); }));

                _btnRoom = PeakWindowStyle.CreatePill(_barRoot, "BtnRoom", "", 118f, 3f, 122f, 24f, 14f);
                NativeUiFactory.Place(_btnRoom.GetComponent<RectTransform>(), 118f, 3f, 122f, 24f);
                _imgRoom = _btnRoom.GetComponent<Image>();
                _txtRoom = _btnRoom.GetComponentInChildren<TextMeshProUGUI>(true);
                _btnRoom.onClick.AddListener(new UnityAction(delegate { SwitchChannel(LiveChatChannel.Room); }));

                PositionBarAbovePanel(panel);
                _barLabelStateInit = false;
            }

            if (!_barRoot.gameObject.activeSelf) _barRoot.gameObject.SetActive(true);

            // 连接与房间状态标签低频巡检 (0.5s), 不每帧重排文本
            if (Time.unscaledTime >= _nextBarLabelTick)
            {
                _nextBarLabelTick = Time.unscaledTime + 0.5f;
                RefreshBarLabels();
            }
        }

        private void HideBar()
        {
            if (_barRoot != null && _barRoot.gameObject.activeSelf)
            {
                _barRoot.gameObject.SetActive(false);
            }
        }

        private void PositionBarAbovePanel(RectTransform panel)
        {
            if (_barRoot == null) return;
            // _panel.pivot = (0,1), 因此 _panel 本地坐标 (0,0) 在左上角, 向下为负 y。
            // 子物体 _barRoot 锚定父左上角 (0,1)、自身 pivot=(0,0) (底边),
            // 设 anchoredPosition = (0, 2) 即紧贴面板顶边上方 2px, 不受面板高度展开影响。
            _barRoot.anchorMin = new Vector2(0f, 1f);
            _barRoot.anchorMax = new Vector2(0f, 1f);
            _barRoot.pivot = new Vector2(0f, 0f);
            _barRoot.anchoredPosition = new Vector2(0f, 2f);
            _barRoot.sizeDelta = new Vector2(246f, 30f);
        }

        private void RefreshBarLabels()
        {
            if (_btnGlobal == null || _btnRoom == null) return;

            bool globalActive = CurrentChannel == LiveChatChannel.Global;
            bool globalConnected = LobbyChatService.Instance != null && LobbyChatService.Instance.IsConnected;
            string globalText = CsrLoc.T("chat.channel.global");

            bool roomAvail = IsRoomChannelAvailable();
            string roomText = CsrLoc.T("chat.channel.room");
            if (roomAvail && _roomUnread > 0) roomText += "(" + Mathf.Min(99, _roomUnread) + ")";

            bool stateDirty = !_barLabelStateInit || _lastBarGlobalActive != globalActive;
            if (stateDirty)
            {
                _barLabelStateInit = true;
                _lastBarGlobalActive = globalActive;
                _lastBarRoomActive = !globalActive;
                Color activeCol = new Color(0.16f, 0.42f, 0.90f, 0.95f);
                Color idleCol = new Color(0.36f, 0.39f, 0.44f, 0.85f);
                if (_imgGlobal != null) _imgGlobal.color = globalActive ? activeCol : idleCol;
                if (_imgRoom != null) _imgRoom.color = !globalActive ? activeCol : idleCol;
            }

            if (globalText != _lastGlobalLabel)
            {
                _lastGlobalLabel = globalText;
                if (_txtGlobal != null) _txtGlobal.text = globalText;
            }
            if (roomText != _lastRoomLabel)
            {
                _lastRoomLabel = roomText;
                if (_txtRoom != null) _txtRoom.text = roomText;
            }

            // 全服未连上时仅微调未选中胶囊亮度提示, 不再往文字里塞省略号/中点符号
            if (_imgGlobal != null && !globalActive)
            {
                Color idleCol = globalConnected
                    ? new Color(0.36f, 0.39f, 0.44f, 0.85f)
                    : new Color(0.28f, 0.30f, 0.34f, 0.75f);
                _imgGlobal.color = idleCol;
            }
        }

        // ===== 快捷键与发言 =====

        private void HandleChannelHotkeys()
        {
            EnsureReflection();
            if (_fWriting == null || _overlay == null) return;

            bool writing = (bool)_fWriting.GetValue(_overlay);
            if (Time.realtimeSinceStartup - _lastTabTime < TabCooldownSeconds) return;

            if (writing && Input.GetKeyDown(KeyCode.Tab))
            {
                // 打字态按 Tab 切换频道; 吃掉了 Tab 不会串到系统其他快捷键 (PEAK 本体无 Tab 功能)
                _lastTabTime = Time.realtimeSinceStartup;
                CycleChannel();
            }
        }

        // 在原版 HandleFocusKey 之前接管主菜单下的 Y 键 (原版 GateReason 在主菜单可能因各种内部原因拦截)
        public static bool HandlePreFocusKey(LiveChatOverlay inst)
        {
            if (inst == null) return false;
            EnsureReflectionStaticFields();
            if (_mStartWriting == null || _fWriting == null || _mGateReason == null) return true;

            bool writing = (bool)_fWriting.GetValue(inst);
            if (writing) return true;

            try
            {
                KeyCode key = ResolveVanillaChatFocusKey();
                if (key == KeyCode.None || !Input.GetKeyDown(key)) return true;

                if (!CanStartWritingInCurrentState()) return true;

                // 原版 HandleFocusKey 只查 GateReason; 当频道切到房间且不在房间时, 自动切到全服频道
                if (CurrentChannel == LiveChatChannel.Room && !IsRoomChannelAvailable())
                {
                    if (_instance != null) _instance.SwitchChannel(LiveChatChannel.Global, false);
                }

                // 原版 GateReason 若返回非 null 但我们判定应该允许, 手动调用 StartWriting 并跳过原版
                string gate = _mGateReason.Invoke(inst, null) as string;
                if (gate != null)
                {
                    _mStartWriting.Invoke(inst, null);
                    return false; // 阻止原版 HandleFocusKey 再执行
                }
            }
            catch
            {
            }
            return true;
        }

        private static KeyCode ResolveVanillaChatFocusKey()
        {
            EnsureReflectionStaticFields();
            try
            {
                if (_pChatFocusKey != null && _pConfigValue != null)
                {
                    object entry = _pChatFocusKey.GetValue(null, null);
                    if (entry != null)
                    {
                        return (KeyCode)_pConfigValue.GetValue(entry, null);
                    }
                }
            }
            catch { }
            return KeyCode.Y;
        }

        private static void EnsureReflectionStaticFields()
        {
            if (_reflectReady) return;
            try
            {
                Type t = typeof(LiveChatOverlay);
                _fEntries = AccessTools.Field(t, "_entries");
                _fComposing = AccessTools.Field(t, "_composing");
                _fWriting = AccessTools.Field(t, "_writing");
                _fWritingSinceFrame = AccessTools.Field(t, "_writingSinceFrame");
                _fHiddenByUser = AccessTools.Field(t, "_hiddenByUser");
                _fPanel = AccessTools.Field(t, "_panel");
                _fHintLabel = AccessTools.Field(t, "_hintLabel");
                _fInputLabel = AccessTools.Field(t, "_inputLabel");
                _fHistoryRaceCode = AccessTools.Field(t, "_historyRaceCode");
                _mStartWriting = AccessTools.Method(t, "StartWriting");
                _mStopWriting = AccessTools.Method(t, "StopWriting");
                _mGateReason = AccessTools.Method(t, "GateReason");

                // RANKED 配置项缓存一次, 避免每帧 TypeByName + GetProperty 拖垮主菜单帧率
                Type pluginType = typeof(RankedPeak.Plugin);
                _pChatEnabled = AccessTools.Property(pluginType, "ChatEnabled");
                _pChatOutsideRace = AccessTools.Property(pluginType, "ChatOutsideRace");
                _pChatFocusKey = AccessTools.Property(pluginType, "ChatFocusKey");
                _pConfigValue = typeof(BepInEx.Configuration.ConfigEntry<KeyCode>).GetProperty("Value");

                _reflectReady = _fEntries != null && _fWriting != null && _mStartWriting != null && _mStopWriting != null;
            }
            catch
            {
                _reflectReady = false;
            }
        }

        // 检测是否有外部 TMP 输入框 (如开发者密码/搜索框/昵称框) 正在聚焦
        public static bool IsExternalInputFocused()
        {
            try
            {
                UnityEngine.EventSystems.EventSystem es = UnityEngine.EventSystems.EventSystem.current;
                GameObject sel = es != null ? es.currentSelectedGameObject : null;
                if (sel != null)
                {
                    TMP_InputField input = sel.GetComponent<TMP_InputField>();
                    if (input != null && input.isFocused) return true;
                    TMP_InputField parentInput = sel.GetComponentInParent<TMP_InputField>();
                    if (parentInput != null && parentInput.isFocused) return true;
                }
            }
            catch { }
            return false;
        }

        // PCSR 自有弹窗/窗口打开时, 聊天框不得消费键盘字符或提交
        public static bool IsPcsrModalBlockingChat()
        {
            return HandbookView.IsAnyOpen || PeakCsrPrompt.IsOpen || InboxView.IsAnyOpen
                || (PcsrMenuWindow.Instance != null && PcsrMenuWindow.Instance.IsOpen);
        }

        // 原版聊天输入不经过 TMP_InputField, 而是每帧直接读 Input.inputString
        // 若外部输入框聚焦或 PCSR 弹窗打开时聊天仍处于 _writing 状态, 会偷吃密码并按回车误发到全服
        // 这里在字符读取前拦截: 跳过 Input.inputString 消费, 并退出残留的聊天打字态
        public static bool HandleReadTypedCharactersPrefix(LiveChatOverlay inst)
        {
            if (!IsExternalInputFocused() && !IsPcsrModalBlockingChat()) return true;
            try
            {
                EnsureReflection();
                if (inst != null && _fWriting != null && (bool)_fWriting.GetValue(inst))
                {
                    if (_mStopWriting != null) _mStopWriting.Invoke(inst, null);
                }
            }
            catch { }
            return false;
        }

        // 拦截原版 Submit: 根据当前频道与连接状态决定发往哪里, 返回 false 跳过原版 Submit
        public static bool HandleSubmitPrefix(LiveChatOverlay inst)
        {
            EnsureReflectionStaticFields();
            if (_fComposing == null || _mStopWriting == null) return true;

            // 外部输入框聚焦或 PCSR 弹窗打开时的回车属于该 UI, 绝不发往聊天室
            if (IsExternalInputFocused() || IsPcsrModalBlockingChat())
            {
                try
                {
                    StringBuilder sbClear = _fComposing.GetValue(inst) as StringBuilder;
                    if (sbClear != null) sbClear.Length = 0;
                    if (_fWriting != null && inst != null && (bool)_fWriting.GetValue(inst))
                    {
                        _mStopWriting.Invoke(inst, null);
                    }
                }
                catch { }
                return false;
            }

            string text = "";
            try
            {
                StringBuilder sb = _fComposing.GetValue(inst) as StringBuilder;
                text = sb != null ? sb.ToString().Trim() : "";
            }
            catch { return true; }

            _mStopWriting.Invoke(inst, null);
            if (string.IsNullOrEmpty(text)) return false;
            if (text.Length > 200) text = text.Substring(0, 200);
            if (text.StartsWith(PcsrProtocol.PacketPrefix, StringComparison.Ordinal)) return false;

            bool sent = false;
            if (CurrentChannel == LiveChatChannel.Room)
            {
                RaceLiveConnection conn = RaceLiveConnection.Instance;
                if (conn != null && conn.IsConnected)
                {
                    conn.SendChat(text);
                    sent = true;
                }
                else
                {
                    // 房间未连接时, 若全服在线则发到全服并给一条轻提示, 或者直接本地回显?
                    // 更好的体验: 自动降级发到全服频道 (在房间列表里给一条灰色提示告知已改发全服)
                    LobbyChatService lcs = LobbyChatService.Instance;
                    if (lcs != null && lcs.IsConnected && lcs.SendChat(text))
                    {
                        LobbyChatService.PushLocalNoticeToChannel(
                            PcsrColors.Wrap("8A93A5", CsrLoc.T("chat.room.notconnected.fallback")), true);
                        sent = true;
                    }
                }
            }
            else
            {
                LobbyChatService lcs = LobbyChatService.Instance;
                if (lcs != null)
                {
                    if (lcs.SendChat(text))
                    {
                        // 乐观本地回显 (服务端也会广播回来; 为防重复, 服务端回声会匹配昵称+正文过滤短时间重复)
                        // 这里简单处理: 乐观立即显示一条本地行, 等服务端回包再显示正式玩家行会导致重影 ->
                        // 所以不发乐观行, 等服务器回包 (~50ms 局域网感), 如果 2 秒没回显再提示!
                        sent = true;
                        TrackPendingEcho(text);
                    }
                }
            }

            if (!sent)
            {
                // 单人断网 / 未连上全服时也能在本地聊天框发言 (本地回显)
                ChatEntry local = new ChatEntry
                {
                    Kind = ChatEntryKind.Player,
                    Name = LobbyHighlightService.ResolveMyDisplayName(),
                    Body = text,
                    Mine = true,
                    ReceivedAt = Time.realtimeSinceStartup,
                    Seen = false
                };
                LiveChatPresentation.Stamp(local, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0);
                DeliverLocalEcho(local);
            }

            return false; // 统一跳过原版 Submit (原版未连接时会再塞一条 notConnected 到 _entries 导致重复)
        }

        private static readonly List<KeyValuePair<string, float>> _pendingEchoes = new List<KeyValuePair<string, float>>();

        private static void TrackPendingEcho(string text)
        {
            float now = Time.realtimeSinceStartup;
            _pendingEchoes.RemoveAll(kv => now - kv.Value > 3f);
            _pendingEchoes.Add(new KeyValuePair<string, float>(text, now));
        }

        // 若服务端回包到达, 检查是否消除 pending 回声标记 (用于避免 2.5s 超时误报未送达)
        public static bool ConsumeIfEcho(string text)
        {
            float now = Time.realtimeSinceStartup;
            for (int i = _pendingEchoes.Count - 1; i >= 0; i--)
            {
                if (now - _pendingEchoes[i].Value > 3f)
                {
                    _pendingEchoes.RemoveAt(i);
                    continue;
                }
                if (string.Equals(_pendingEchoes[i].Key, text, StringComparison.Ordinal))
                {
                    _pendingEchoes.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }

        private static void DeliverLocalEcho(ChatEntry local)
        {
            // 在本地回显并附带一句温和的灰色提示 (如果是全服频道说明掉线, 本地发送仅自己可见)
            string note = CurrentChannel == LiveChatChannel.Global
                ? CsrLoc.T("chat.global.offline.local")
                : CsrLoc.T("chat.room.offline.local");

            if (CurrentChannel == LiveChatChannel.Global)
            {
                LobbyChatService lcs = LobbyChatService.Instance;
                if (lcs != null)
                {
                    lcs.PushLocalToGlobal(local);
                    LobbyChatService.PushLocalNoticeToChannel(PcsrColors.Wrap("8A93A5", note), true);
                    return;
                }
            }
            PushDirectToRoomChannel(local);
            PushDirectToRoomChannel(new ChatEntry
            {
                Kind = ChatEntryKind.Local,
                Body = PcsrColors.Wrap("8A93A5", note),
                ReceivedAt = Time.realtimeSinceStartup
            });
        }

        private static bool GlobalChatSfxEnabled()
        {
            Plugin p = Plugin.Instance;
            return p == null || p.EnableGlobalChatSfx == null || p.EnableGlobalChatSfx.Value;
        }

        private void TickGlobalConnectionNotice(LobbyChatService lcs)
        {
            Plugin plg = Plugin.Instance;
            bool chatEnabled = plg == null || plg.EnableGlobalChat == null || plg.EnableGlobalChat.Value;
            bool connected = chatEnabled && lcs != null && lcs.IsConnected;

            if (!chatEnabled)
            {
                // 玩家主动关闭全服聊天: 不当作异常断线, 也不发重连提示
                _wasGlobalConnected = false;
                _globalDisconnectNotified = false;
                return;
            }

            if (connected)
            {
                if (!_onlineWelcomePushed)
                {
                    _onlineWelcomePushed = true;
                    string keyLabel = KeyLabels.Describe(ResolveVanillaChatFocusKey());
                    PushSystemToGlobal(CsrLoc.T("chat.global.welcome", keyLabel), false);
                }
                else if (_globalDisconnectNotified)
                {
                    PushGlobalLinkNotice(CsrLoc.T("chat.global.reconnected"), "8FD6A0");
                    if (GlobalChatSfxEnabled())
                    {
                        PcsrSfx.Play(PcsrSfxId.ChatNotify, 0.9f, 1.15f);
                    }
                }
                _globalDisconnectNotified = false;
                _wasGlobalConnected = true;
                return;
            }

            if (_wasGlobalConnected)
            {
                _wasGlobalConnected = false;
                _globalDisconnectNotified = true;
                PushGlobalLinkNotice(CsrLoc.T("chat.global.disconnected"), "E6B86A");
                if (GlobalChatSfxEnabled())
                {
                    PcsrSfx.Play(PcsrSfxId.Disconnect, 0.5f, 0.85f);
                }
            }
        }

        private void PushGlobalLinkNotice(string text, string colorHex)
        {
            string rich = PcsrColors.Wrap(colorHex, text);
            LobbyChatService.PushLocalNoticeToChannel(rich, true);
            if (CurrentChannel == LiveChatChannel.Room)
            {
                LobbyChatService.PushLocalNoticeToChannel(rich, false);
            }
        }

        private void PushSystemToGlobal(string plainText, bool highlight)
        {
            LobbyChatService lcs = LobbyChatService.Instance;
            if (lcs != null)
            {
                lcs.PushLocalToGlobal(new ChatEntry
                {
                    Kind = ChatEntryKind.System,
                    Body = PcsrColors.Wrap("B8C4D6", plainText),
                    ReceivedAt = Time.realtimeSinceStartup,
                    Seen = false
                });
            }
        }
    }

    // ===== Harmony 补丁集 =====

    // 1. 放行 Title / MainMenu / Pretitle 场景的 ZoneAllows
    [HarmonyPatch(typeof(LiveChatOverlay), "ZoneAllows")]
    public static class LiveChatZoneAllowsPatch
    {
        public static void Postfix(ref bool __result)
        {
            if (__result) return;
            try
            {
                string scene = SceneManager.GetActiveScene().name;
                if (LiveChatChannelController.ExtendedZoneAllows(scene)) __result = true;
            }
            catch { }
        }
    }

    // 2. GateReason 修正: 在主菜单场景且未被手动隐藏/未关开关时, 清除 ZoneAllows 带来的拒绝原因
    [HarmonyPatch(typeof(LiveChatOverlay), "GateReason")]
    public static class LiveChatGateReasonPatch
    {
        public static void Postfix(LiveChatOverlay __instance, ref string __result)
        {
            if (__result == null) return;
            try
            {
                string scene = SceneManager.GetActiveScene().name;
                if (!LiveChatChannelController.IsMainMenuSceneName(scene)) return;

                if (!LiveChatChannelController.IsChatPanelAllowedNow()) return;
                __result = null;
            }
            catch { }
        }
    }

    // 3. OnEntry: 优先级 300 (低于协议过滤 400, 高于 History 归档 200), 双频道分流
    [HarmonyPatch(typeof(LiveChatOverlay), "OnEntry")]
    [HarmonyPriority(300)]
    public static class LiveChatDualChannelOnEntryPatch
    {
        public static bool Prefix(ChatEntry entry)
        {
            try
            {
                if (entry == null) return false;
                if (!string.IsNullOrEmpty(entry.Body)
                    && entry.Body.StartsWith(PcsrProtocol.PacketPrefix, StringComparison.Ordinal))
                {
                    return false;
                }

                LiveChatPresentation.StampIfMissing(entry);
                LiveChatChannelController.CaptureIncomingChat(entry);
                return !LiveChatChannelController.ShouldSuppressNativeOnEntry(entry);
            }
            catch
            {
                return true;
            }
        }
    }

    // 4. DropHistoryOnRaceChange: 原版清空 _entries 时, 仅在房间频道允许它清; 全服频道保持全服历史不丢!
    [HarmonyPatch(typeof(LiveChatOverlay), "DropHistoryOnRaceChange")]
    [HarmonyPriority(Priority.High)]
    public static class LiveChatDualChannelDropHistoryPatch
    {
        public static bool Prefix(LiveChatOverlay __instance)
        {
            try
            {
                LiveChatChannelController.OnRaceHistoryDropped(__instance);
                if (LiveChatChannelController.CurrentChannel == LiveChatChannel.Global)
                {
                    string code = null;
                    try
                    {
                        if (RaceService.Instance != null && RaceService.Instance.CurrentRace != null)
                            code = RaceService.Instance.CurrentRace.InviteCode;
                    }
                    catch { }
                    LiveChatChannelController.SyncNativeHistoryRaceCodeField(__instance, code);
                    return false;
                }
                return true;
            }
            catch
            {
                return true;
            }
        }
    }

    // 5. HandleFocusKey: 主菜单下处理 GateReason 差异
    [HarmonyPatch(typeof(LiveChatOverlay), "HandleFocusKey")]
    public static class LiveChatDualChannelFocusKeyPatch
    {
        public static bool Prefix(LiveChatOverlay __instance)
        {
            try
            {
                return LiveChatChannelController.HandlePreFocusKey(__instance);
            }
            catch { return true; }
        }
    }

    // 6 观战态双重保险: 打字态下拦截一切观战切人调用 (原版虽然检查了 HotkeysSuppressed, 这里兜底防脚本调用/本体幽灵切人)
    [HarmonyPatch(typeof(SpectatorService), "JumpToNext")]
    public static class SpectatorJumpToNextTypingGuardPatch
    {
        public static bool Prefix()
        {
            return !LiveChatOverlay.TypingActive;
        }
    }

    [HarmonyPatch(typeof(SpectatorService), "JumpToSlot")]
    public static class SpectatorJumpToSlotTypingGuardPatch
    {
        public static bool Prefix()
        {
            return !LiveChatOverlay.TypingActive;
        }
    }

    // 7. ReadTypedCharacters: 外部 TMP 输入框聚焦 / PCSR 弹窗打开时禁止聊天偷吃字符
    // 排在 LiveChatCursorReadPatch 之后: 光标补丁已处理时本守卫直接放行, 避免对同一打字帧做重复焦点遍历
    [HarmonyPatch(typeof(LiveChatOverlay), "ReadTypedCharacters")]
    [HarmonyPriority(100)]
    public static class LiveChatReadTypedCharsGuardPatch
    {
        private static Type _cursorPatchType;
        private static bool _cursorTypeSearched;

        public static bool Prefix(LiveChatOverlay __instance)
        {
            try
            {
                if (!_cursorTypeSearched)
                {
                    _cursorTypeSearched = true;
                    _cursorPatchType = typeof(LiveChatCursorReadPatch);
                }
                if (_cursorPatchType != null) return true;
                return LiveChatChannelController.HandleReadTypedCharactersPrefix(__instance);
            }
            catch { return true; }
        }
    }

    // 8. Submit: 按当前频道路由发言
    [HarmonyPatch(typeof(LiveChatOverlay), "Submit")]
    public static class LiveChatDualChannelSubmitPatch
    {
        public static bool Prefix(LiveChatOverlay __instance)
        {
            try
            {
                return LiveChatChannelController.HandleSubmitPrefix(__instance);
            }
            catch { return false; }
        }
    }
}
