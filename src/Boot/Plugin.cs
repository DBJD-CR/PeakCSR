using System;
using BepInEx;
using BepInEx.Logging;
using PeakCSR.Practice;
using UnityEngine;

namespace PeakCSR
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInDependency("com.rankedpeak.mod", BepInDependency.DependencyFlags.HardDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.peakcsr.ranked1v1";
        public const string PluginName = "PeakCSR";
        // 版本号由构建脚本从 manifest.json 自动生成 (PluginVersion.g.cs), 不再手工双处同步
        public const string PluginVersion = PluginVersionConstant.Version;

        internal static ManualLogSource Log;
        internal static Plugin Instance;

        public BepInEx.Configuration.ConfigEntry<KeyCode> ToggleMenuKey;
        public BepInEx.Configuration.ConfigEntry<bool> PreferChineseUi;
        public BepInEx.Configuration.ConfigEntry<string> CloudApiUrl;
        public BepInEx.Configuration.ConfigEntry<bool> VerboseHttpLog;
        // 云端接入点策略, 手册设置页可实时切换
        public BepInEx.Configuration.ConfigEntry<int> CloudEndpointMode;

        // 音效总开关与音量系数 (PcsrSfx 每次播放都读, 支持运行时热改)
        public BepInEx.Configuration.ConfigEntry<bool> EnableSfx;
        public BepInEx.Configuration.ConfigEntry<float> SfxVolume;
        // PB 突破 toast 开关
        public BepInEx.Configuration.ConfigEntry<bool> EnablePbToast;
        // 开赛冷知识播报开关
        public BepInEx.Configuration.ConfigEntry<bool> EnableTips;
        // 主播模式: HUD 里对手 ID 换别名, 只动本地显示
        public BepInEx.Configuration.ConfigEntry<bool> StreamerMode;
        // 全服聊天室与播报
        public BepInEx.Configuration.ConfigEntry<bool> EnableGlobalChat;
        public BepInEx.Configuration.ConfigEntry<bool> EnableGlobalChatSfx;
        public BepInEx.Configuration.ConfigEntry<bool> EnableGlobalHighlightDisplay;
        public BepInEx.Configuration.ConfigEntry<bool> EnableShareHighlights;
        // 观战体验设置
        public BepInEx.Configuration.ConfigEntry<float> SpectatorDefaultAttachDistance;
        public BepInEx.Configuration.ConfigEntry<bool> SpectatorFirstPersonLook;
        public BepInEx.Configuration.ConfigEntry<float> SpectatorFirstPersonItemOpacity;
        public BepInEx.Configuration.ConfigEntry<bool> SpectatorSyncNativeHud;
        public BepInEx.Configuration.ConfigEntry<bool> SpectatorHudStaminaSfx;
        public BepInEx.Configuration.ConfigEntry<bool> SpectatorWorldSyncEnabled;
        public BepInEx.Configuration.ConfigEntry<bool> SpectatorPlacementShowAll;
        public BepInEx.Configuration.ConfigEntry<bool> SpectatorNumbHudMask;
        public BepInEx.Configuration.ConfigEntry<bool> SpectatorBlindWhiteout;
        public BepInEx.Configuration.ConfigEntry<bool> SpectatorNoUi;
        public BepInEx.Configuration.ConfigEntry<bool> SpectatorNoUiHideTop;
        public BepInEx.Configuration.ConfigEntry<bool> ReplayDefogEnabled;

#if PCSR_DEV
        // 日志窗口: 启动游戏时自动拉一个独立终端实时 tail BepInEx/LogOutput.log
        // 仅开发构建存在, 发布包内不含该功能
        public BepInEx.Configuration.ConfigEntry<bool> LogWindowAutoOpen;
        public BepInEx.Configuration.ConfigEntry<bool> LogWindowFilterPeakCsr;
        public BepInEx.Configuration.ConfigEntry<KeyCode> LogWindowHotkey;
#endif

        private HarmonyLib.Harmony _harmony;
        private ModConfig _config;
        private MatchCoordinator _coordinator;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            _config = new ModConfig(Config);
            ToggleMenuKey = _config.ToggleMenuKey;
            PreferChineseUi = _config.PreferChineseUi;
            CloudApiUrl = _config.CloudApiUrl;
            VerboseHttpLog = _config.VerboseHttpLog;
            CloudEndpointMode = _config.CloudEndpointMode;
            EnableSfx = _config.EnableSfx;
            SfxVolume = _config.SfxVolume;
            EnablePbToast = _config.EnablePbToast;
            EnableTips = _config.EnableTips;
            StreamerMode = _config.StreamerMode;
            EnableGlobalChat = _config.EnableGlobalChat;
            EnableGlobalChatSfx = _config.EnableGlobalChatSfx;
            EnableGlobalHighlightDisplay = _config.EnableGlobalHighlightDisplay;
            EnableShareHighlights = _config.EnableShareHighlights;
            SpectatorDefaultAttachDistance = _config.SpectatorDefaultAttachDistance;
            SpectatorFirstPersonLook = _config.SpectatorFirstPersonLook;
            SpectatorFirstPersonItemOpacity = _config.SpectatorFirstPersonItemOpacity;
            SpectatorSyncNativeHud = _config.SpectatorSyncNativeHud;
            SpectatorHudStaminaSfx = _config.SpectatorHudStaminaSfx;
            SpectatorWorldSyncEnabled = _config.SpectatorWorldSyncEnabled;
            SpectatorPlacementShowAll = _config.SpectatorPlacementShowAll;
            SpectatorNumbHudMask = _config.SpectatorNumbHudMask;
            SpectatorBlindWhiteout = _config.SpectatorBlindWhiteout;
            SpectatorNoUi = _config.SpectatorNoUi;
            SpectatorNoUiHideTop = _config.SpectatorNoUiHideTop;
            ReplayDefogEnabled = _config.ReplayDefogEnabled;
#if PCSR_DEV
            LogWindowAutoOpen = _config.LogWindowAutoOpen;
            LogWindowFilterPeakCsr = _config.LogWindowFilterPeakCsr;
            LogWindowHotkey = _config.LogWindowHotkey;
#endif

            CsrLoc.Initialize(PreferChineseUi.Value);
            PcsrLog.Initialize(Logger);
            TierCatalog.SetLocalizer(CsrLoc.T);
            CustomRuleGuard.SetLocalizer(CsrLoc.T);
            // Core 层零 Boot 依赖: 进度修正的警告输出经此注入
            ProgressMonotonicState.WarnSink = message => PcsrLog.LogWarning(message);
            MatchNaming.Bind(
                ascent => CsrLoc.T(ascent <= -1 ? "ascent.name.tenderfoot" : (ascent == 0 ? "ascent.name.peak" : "ascent.name.numbered"), ascent),
                ascent => CsrLoc.T(ascent <= -1 ? "ascent.short.tenderfoot" : (ascent == 0 ? "ascent.short.peak" : "ascent.short.numbered"), ascent),
                (format, ascent) =>
                {
                    string diff = MatchNaming.GetAscentDisplayName(ascent);
                    switch (format)
                    {
                        case PcsrRuleFormat.HardcoreAscent4:
                            return CsrLoc.T("format.hardcore.full", diff);
                        case PcsrRuleFormat.BiomeSprint:
                            return CsrLoc.T("format.sprint.full", diff);
                        default:
                            return CsrLoc.T("format.standard.full", diff);
                    }
                });

            // 云端接入点
            CloudEndpointResolver.Bootstrap();

            // PB 台账与本地战报归档: 都只依赖本地文件, 尽早初始化,
            // 这样第一局结算前台账已经就绪 (采集发生在结算时)
            PersonalBestService.Initialize();
            LocalReportArchive.Initialize();
            // 历史缺口一次性修补: 返回本次刷新的条数, 供稍后决定是否补传云端
            int rescanRefreshed = RunOneTimePbRescan();

            // 本地档案: Newtonsoft + 签名 + 旧版平铺存档自动迁移 (护栏 3)
            LocalProfileStore store = new LocalProfileStore();
            PlayerRecord record = new PlayerRecord();
            store.Load(record, ModConfig.DefaultInitialElo);
            PlayerProfileBridge profile = new PlayerProfileBridge(record, store);
            HookVanillaRatingSeed(profile);
            // 原版积分恢复直连官方后, 启动早期 Steam 未就绪导致的首次拉取失败在这里延迟补刷一次
            StartCoroutine(RefreshVanillaRatingForSeedRoutine(profile));

            // 对局编排: 双轨 Tick 管道由本组件驱动
            _coordinator = new MatchCoordinator(new RankedPeakGateway(), profile);

            GameObject go = new GameObject("PeakCSR_Runtime");
            DontDestroyOnLoad(go);

            // 天梯同步服务 (MonoBehaviour, 负责云端协程)
            CloudLadderClient cloudClient = new CloudLadderClient(null);
            LadderSyncService ladder = go.AddComponent<LadderSyncService>();
            ladder.Initialize(cloudClient, profile);
            // 结算上报通道: 协调器必须持有天梯服务引用, 否则战报永远不会提交
            _coordinator.Ladder = ladder;

            // 在线状态上报: 面板数据源
            CloudPresenceService presence = go.AddComponent<CloudPresenceService>();
            presence.Initialize(cloudClient);
            _coordinator.Presence = presence;

            // 赛中实时赛况旁路推送: 直连 VPS Go SSE 服务, 零 Worker/D1 消耗
            LiveMatchFeedService liveFeed = go.AddComponent<LiveMatchFeedService>();
            liveFeed.Initialize(profile);

            // 重扫出来的 PB 必须尽早推上云端
            if (rescanRefreshed > 0) ladder.SyncPendingPbs();

            // 收尾服务: 回主菜单的唯一实现, 战报按钮与 30s 关房都走它
            MatchTeardownService.Initialize();

            // 练习模式: 离线单人爬图 + 后台匹配探针, 命中后交棒给排位协调器
            PracticeCoordinator practice = go.AddComponent<PracticeCoordinator>();
            practice.Initialize(_coordinator.Gateway, _coordinator);
            // 游戏内练习 HUD: 显示爬图用时 + 已匹配用时
            PracticeHud.Ensure();

            // 音效门面: 挂在独立宿主上, 开机协程预热全部音频文件
            PcsrSfx.Initialize(EnableSfx, SfxVolume);
            // 进图后服务端倒计时 3/2/1/GO 的音效与聊天室播报
            go.AddComponent<CountdownSfxDriver>();
            // 开赛倒计时期间预测本局宝石分布并播报, 同时写入会话供上报
            go.AddComponent<SeedTypeDriver>();
            // 开赛倒数之前, 在屏幕中央说明文字下方横排展示四群系宝石图标
            go.AddComponent<GemCountdownOverlay>();
            // 开赛倒计时第一刻播一条游戏本体冷知识 (词库可在 config 里手改)
            // 词库只在这里做一次内存加载: 它会往 config 目录释放可编辑副本
            VanillaTipCatalog.EnsureLoaded();
            go.AddComponent<TipScheduler>();
            // 对局内玩家聊天通知音 (独立监听, 不与协议派发混在一起)
            go.AddComponent<PlayerChatNotify>();
            // PB 突破 toast HUD (宿主常驻, 有突破才显形)
            PbBreakToast.Ensure();
            // 行为惩罚状态与提示条 / 通知中心
            go.AddComponent<BehaviorPenaltyService>();
            BehaviorPenaltyToast.Ensure();
            go.AddComponent<NotificationCenter>();

            // 高优横幅通告 / 全服聊天室 / 双频道聊天控制 / 赛后高光与版本提醒
            BroadcastNoticeToast.Ensure();
            LobbyChatService chatSvc = go.AddComponent<LobbyChatService>();
            go.AddComponent<LiveChatChannelController>();
            LobbyHighlightService highlightSvc = go.AddComponent<LobbyHighlightService>();
            VersionNoticeBridge.Ensure(go);
            // 观战分段真实边沿记录器 (避免中途进观战把旧篝火全部填成加入时刻)
            go.AddComponent<SpectatorSplitLedgerDriver>();
            go.AddComponent<SpectatorWorldDriver>();
            // 双人回放本机录制器 (10Hz 轨迹 + 30s checkpoint + 完赛/退出自动封装上传队列)
            go.AddComponent<ReplayRecorderDriver>();
            // 房间归属路由宿主: Join/Spectate 未知房号探测 + 原版大厅双源合并协程宿主
            go.AddComponent<RankedRoomRouteHost>();
            // 实时中继健康度与备用直连中转自动切换驱动
            PcsrRelayFailoverDriver.Ensure(go);
            LiveChatChannelController.TryApplyOutsideRaceConfigOnce();
            chatSvc.OnServerAnnounce += delegate (string title, string msg, bool sound, float dur)
            {
                string tag = CsrLoc.T("broadcast.tag.notice");
                string plain = msg.Length > 90 ? msg.Substring(0, 90) + "…" : msg;
                BroadcastNoticeToast.Enqueue("srv:" + System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    tag, title, plain, EscapeRichChat(msg), dur, sound, false);
            };

            // UI 宿主 (旧 IMGUI PeakCsrHud 已删除, F10 热键统一在本组件 Update 处理)
            go.AddComponent<PcsrMenuWindow>();
            go.AddComponent<PostMatchReportView>();
            go.AddComponent<ProfileCardView>();
            // PCSR 手册: 快速开始 / 赛制与规则 / 模组设置 / 关于
            go.AddComponent<HandbookView>();

            // 逐个补丁挂载 + 自检报告 (单个失败不影响整体, RANKED 更新后个别补丁目标可能改名)
            _harmony = new HarmonyLib.Harmony(PluginGuid);
            PatchRegistry.PatchAll(_harmony);

            // 模组白名单: 立即以内置名单就绪, 后台在线同步自建源/官方
            ModAllowlistStore.EnsureInitialized();

            // ModQuarantine 白名单自检
            QuarantineSelfCheck.Start();

            // 原版道具基线: 优先读 DLL 同目录的磁盘文件, 缺失时回退到内嵌副本。
            try
            {
                string pluginDir = "";
                try
                {
                    string asmPath = typeof(Plugin).Assembly.Location;
                    if (!string.IsNullOrEmpty(asmPath))
                    {
                        pluginDir = System.IO.Path.GetDirectoryName(asmPath) ?? "";
                    }
                }
                catch
                {
                }
                if (string.IsNullOrEmpty(pluginDir))
                {
                    pluginDir = System.IO.Path.Combine(Paths.PluginPath, "DBJD-CR-PeakCSR");
                }
                VanillaItemBaseline.EnsureLoaded(pluginDir);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 原版道具基线路径解析失败: " + ex.Message);
            }

            PcsrLog.LogInfo(PluginName + " v" + PluginVersion + " 加载成功！按 " + ToggleMenuKey.Value + " 键或点击主菜单右侧【PCSR 1v1】木牌即可打开排位中心喵~");
#if PCSR_DEV
            PcsrLog.LogInfo("[PeakCSR] 按 Ctrl+" + LogWindowHotkey.Value + " 可开关实时日志窗口；日志文件: " + LogTailWindow.LogFilePath);

            if (LogWindowAutoOpen.Value)
            {
                LogTailWindow.OpenDefault();
            }
#endif
        }

        private void Update()
        {
            // 对局编排双轨管道: 全局服务 (队列心跳/延迟退房) 永远驱动, 活动会话按需驱动
            if (_coordinator != null)
            {
                _coordinator.TickGlobalServices();
                _coordinator.TickActiveSession();
            }

            // RANKED 待上传队列落盘/评分刷新节流: 防止本地中转秒回时连续写盘卡主线程
            RankedUploadThrottle.Tick();

            // Photon 加固参数晚于 Photon 自身初始化, 这里做一次幂等补挂
            PhotonResilience.ApplyTransportTuning();
            // 加载遮罩卡死监控: Photon 掉线会让原版载图协程永久挂起
            PhotonResilience.TickLoadingScreenWatchdog();

            // F10 开关排位中心 (迁移自旧 PeakCsrHud 的热键; 现在是真正的开/关切换)
            // 手册正在捕获新键位时必须让路
            if (!HandbookView.IsCapturingKey
                && ToggleMenuKey != null && Input.GetKeyDown(ToggleMenuKey.Value))
            {
                PcsrMenuWindow.ToggleWindow();
            }

#if PCSR_DEV
            // 日志文件可能比插件晚生成, 这里驱动重试
            LogTailWindow.Tick();
#endif

            // 白名单放行自检 (只读, 通过后自我停摆)
            QuarantineSelfCheck.Tick();
            // 模组白名单到货观测 (只读, 不下判定)
            ModGateService.Tick();
            // 进场资源快照: 每局只采样一次
            ItemDatabaseSnapshotDriver.Tick();
            // 房间归属巡检: 对局中若子房里出现第三人, 立刻作废
            PhotonRoomOwnershipGate.Tick();
            // 观战态巡检: 参赛视角下残留的观战态强制清理
            SpectatorStateGuard.Tick();
            // 观战 HUD 道具燃料采样上报
            SpectatorFuelSync.TickSender();
            // 回放半轨上传队列常驻补传驱动 (不依赖打开回放窗口或录制器状态)
            ReplayUploadQueue.Tick();

#if PCSR_DEV
            // Ctrl + 主键 组合触发, 避免与游戏内普通按键冲突
            bool ctrlHeld = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (!HandbookView.IsCapturingKey
                && ctrlHeld && LogWindowHotkey != null && Input.GetKeyDown(LogWindowHotkey.Value))
            {
                if (LogTailWindow.IsRunning)
                {
                    LogTailWindow.Close();
                    PcsrLog.LogInfo("[PeakCSR] 已关闭实时日志窗口。");
                }
                else
                {
                    LogTailWindow.OpenDefault();
                }
            }
#endif
        }

        // 历史 PB 重扫只做一次, 用标记文件守住
        private static int RunOneTimePbRescan()
        {
            // v5: 单群系冲刺路线 4 双群系拆分修复 (两段分别记冲刺 PB 与平均原料)
            // 换新标记强制再重扫一次, 用本地战报归档把历史数据一次性修正
            const string flagFile = "pb_rescan_v5.done";
            try
            {
                string flagPath = PcsrDataPaths.Resolve(flagFile);
                if (System.IO.File.Exists(flagPath)) return 0;

                PersonalBestService pb = PersonalBestService.Instance;
                if (pb == null) return 0;
                int refreshed = pb.RescanArchive();
                PcsrLog.LogInfo("[PeakCSR] 历史 PB 重扫: 刷新 " + refreshed + " 条。");

                string savePath = PcsrDataPaths.PrepareSave(flagFile);
                System.IO.File.WriteAllText(savePath,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
                return refreshed;
            }
            catch (System.Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 历史 PB 重扫失败 (不影响启动): " + ex.Message);
                return 0;
            }
        }

        // 原版种子分软折算 (原 EloCalculator.HookVanillaRatingSeed 迁移)
        private bool _vanillaHooked;

        private void HookVanillaRatingSeed(PlayerProfileBridge profile)
        {
            if (!_vanillaHooked)
            {
                _vanillaHooked = true;
                RankedPeak.Services.RatingService.RatingUpdated += rating => OnVanillaRatingUpdated(profile, rating);
            }
            try
            {
                if (RankedPeak.Services.RatingService.Instance != null
                    && RankedPeak.Services.RatingService.Instance.CurrentRating != null)
                {
                    OnVanillaRatingUpdated(profile, RankedPeak.Services.RatingService.Instance.CurrentRating);
                }
            }
            catch (System.Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 原版种子分读取失败: " + ex.Message);
            }
        }

        private System.Collections.IEnumerator RefreshVanillaRatingForSeedRoutine(PlayerProfileBridge profile)
        {
            for (int i = 0; i < 4; i++)
            {
                yield return new UnityEngine.WaitForSecondsRealtime(i == 0 ? 6f : 15f);
                if (profile == null || profile.Record == null || profile.Record.SeededFromVanilla) yield break;
                if (profile.Record.Wins > 0 || profile.Record.Losses > 0 || profile.Record.Draws > 0) yield break;
                try
                {
                    RankedPeak.Services.RatingService svc = RankedPeak.Services.RatingService.Instance;
                    if (svc != null && !svc.IsLoading && !svc.IsLoaded) svc.RefreshRating();
                }
                catch { }
            }
        }

        private void OnVanillaRatingUpdated(PlayerProfileBridge profile, RankedPeak.Models.PlayerRating rating)
        {
            PlayerRecord rec = profile.Record;
            if (rec.SeededFromVanilla) return;
            if (rec.Wins > 0 || rec.Losses > 0 || rec.Draws > 0) return;
            if (rating == null || !rating.Ranked || rating.Elo <= 0) return;
            if (string.Equals(rating.Tier, "UNRANKED", System.StringComparison.OrdinalIgnoreCase)) return;

            int softSeed = EloEngine.ComputeSoftResetSeedElo(rating.Elo);
            rec.SeedElo = softSeed;
            rec.Elo = softSeed;
            rec.PeakElo = softSeed;
            rec.SeededFromVanilla = true;
            profile.Save();
            PcsrLog.LogInfo("[PeakCSR] 已根据原版 RANKED 历史分数 (" + rating.Elo + " ELO) 软折算初始化 PCSR 种子分: " + softSeed + " ELO");
            EventBus.PublishRatingChanged();
        }

        private static string EscapeRichChat(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            return raw.Replace("<", "‹").Replace(">", "›");
        }

        private void Start()
        {
            // 启动时恢复上次异常退出遗留的回放 checkpoint
            try { ReplayLocalLibrary.RecoverStaleCheckpoints(); } catch { }

            // 进入主菜单后闲时分帧预热各窗口 UI 树、字形图集与贴图/Shader, 消除首次打开卡顿
            UiPrewarmService.StartIfNeeded();
        }

        private void OnDestroy()
        {
#if PCSR_DEV
            LogTailWindow.Close();
#endif
            // 退出前补一次节流期间未落盘的 RANKED 待上传队列
            try { RankedUploadThrottle.FlushOnQuit(); } catch { }
            // 国旗 Sprite/Texture2D 是静态缓存, 不随 UI 树销毁, 这里显式释放
            FlagSprites.Clear();
            // 手册内二维码图片同理
            QrSprites.Clear();
            // 倒计时宝石图标 Sprite 同理
            GemSprites.Clear();
            if (_coordinator != null)
            {
                _coordinator.Dispose();
            }
            if (_harmony != null)
            {
                _harmony.UnpatchSelf();
            }
        }
    }
}
