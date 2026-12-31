using System;
using BepInEx.Configuration;
using UnityEngine;

namespace PeakCSR
{
    // 强类型配置项封装 (原 Plugin 内直接 Bind 的字段集中管理)
    public sealed class ModConfig
    {
        // 新建本地档案的初始分: 新版首次建档会走原版 RANKED 软折算,
        // 这个值只在完全没有原版成绩时兜底, 因此固定为常量, 不开放配置
        public const int DefaultInitialElo = 1000;

        // ===== 云端地址 =====
        // 官方优先中转: 国内可直连, 同时承载模组门面网站。
        // 不可达时客户端自动切换到 Cloudflare 官方直连, 不会卡死对局。
        public const string DefaultRelayUrl = "https://pcsr.dbjd.cafenya.top";

        // 旧版自建樱花隧道: 已不再是默认通道, 仅保留为手册里的高级手动选项
        public const string LegacySelfHostUrl = "https://api.u3676236.nyat.app:41339";

        // ===== RANKED 后端改道 =====
        public const string DefaultRankedRelayUrl = DefaultRelayUrl;

        // 模组内置默认值 (官方优先中转)
        public const string DefaultCloudApiUrl = DefaultRelayUrl;

        // Cloudflare 官方域名: 国内直连被 DNS 污染, 仅作自动链末级兜底或手动直连
        public const string LegacyWorkersDevUrl = "https://peakcsr-ladder.3405689090.workers.dev";

        // 迁移标记: 保证只覆盖一次, 避免玩家手动改回旧地址后被反复刷掉
        private const string CloudUrlMigratedKey = "CloudApiUrlMigratedToRelay";

        // 排查开关复位标记: 旧版本调中转时留下的 VerboseHttpLog=true 会一直刷日志
        private const string VerboseLogResetKey = "VerboseHttpLogResetToQuiet";

        // 观战出厂默认值切到零视距+第一人称朝向的一次性迁移标记
        private const string SpectatorDefaultsMigratedKey = "SpectatorDefaultsMigratedToZeroDistanceV1";

        public readonly ConfigEntry<KeyCode> ToggleMenuKey;
        public readonly ConfigEntry<bool> PreferChineseUi;
        public readonly ConfigEntry<string> CloudApiUrl;
        // 排查期打开: 每次云端 GET/POST 都打一行耗时与字节数
        public readonly ConfigEntry<bool> VerboseHttpLog;


        // ===== 云端接入点策略 =====
        // 0 = 自动 (官方优先中转 -> Cloudflare 直连, 默认)
        // 1 = 直连 Cloudflare Workers (需自备代理, 国内裸连必超时)
        // 2 = 旧版自建樱花隧道 (高级, 手动)
        // 运行时读取, 改完立即生效, 不需要重启游戏或模组
        public const int EndpointAuto = 0;
        public const int EndpointDirectCf = 1;
        public const int EndpointLegacySelfHost = 2;
        // 兼容旧引用: 原 EndpointRelay 即现在的自动模式
        public const int EndpointRelay = EndpointAuto;
        public readonly ConfigEntry<int> CloudEndpointMode;

#if PCSR_DEV
        // 日志窗口: 启动游戏时自动拉一个独立终端实时 tail BepInEx/LogOutput.log
        // 仅开发构建存在, 发布包不含此功能 (Thunderstore 不接受遗留调试工具)
        public readonly ConfigEntry<bool> LogWindowAutoOpen;
        public readonly ConfigEntry<bool> LogWindowFilterPeakCsr;
        public readonly ConfigEntry<KeyCode> LogWindowHotkey;
#endif

        // ===== 音效 =====
        // 总开关: 关掉后 PcsrSfx.Play 一律直接返回, 连加载都省了
        public readonly ConfigEntry<bool> EnableSfx;
        // 0~1 的全局音量系数, 与游戏自身的音效滑条相乘
        public readonly ConfigEntry<float> SfxVolume;
        // PB 突破 toast (关掉只影响 HUD 显示, 音效仍受 EnableSfx 控制)
        public readonly ConfigEntry<bool> EnablePbToast;

        // ===== 开赛冷知识 =====
        // 开赛倒计时开始时在聊天框播一条游戏本体冷知识
        public readonly ConfigEntry<bool> EnableTips;

        // ===== 主播模式 =====
        // 只改本地 HUD 显示: 对手 ID 一律换成随机化名, 数据本体与战报上报完全不动
        public readonly ConfigEntry<bool> StreamerMode;

        // ===== 全服聊天室与高优播报 =====
        public readonly ConfigEntry<bool> EnableGlobalChat;
        public readonly ConfigEntry<bool> EnableGlobalChatSfx;
        public readonly ConfigEntry<bool> EnableGlobalHighlightDisplay;
        public readonly ConfigEntry<bool> EnableShareHighlights;

        // ===== 观战体验 =====
        // 进入观战/切人/切回附着时的默认视距 (默认 0 第一人称, 可设 0~80)
        public readonly ConfigEntry<float> SpectatorDefaultAttachDistance;
        // 视距滚到 0 时是否采用被观战选手的视角朝向 (默认开启, 实时生效)
        public readonly ConfigEntry<bool> SpectatorFirstPersonLook;
        // 观战被跟随选手手持道具的不透明度 (五档 0.2/0.4/0.6/0.8/1.0, 默认 1.0 不透明)
        public readonly ConfigEntry<float> SpectatorFirstPersonItemOpacity;
        // 观战态原生 HUD (状态条/额外体力/道具栏) 是否同步被观战选手 (默认开启)
        public readonly ConfigEntry<bool> SpectatorSyncNativeHud;
        // 同步原生 HUD 时是否播放被观战选手的低体力提示音 (默认开启)
        public readonly ConfigEntry<bool> SpectatorHudStaminaSfx;
        // 世界实体与场景道具同步 (地面散落物/绳索/锁链/大炮/反重力球/复制光束/箱子开盖)
        public readonly ConfigEntry<bool> SpectatorWorldSyncEnabled;
        // 玩家放置物显示范围: false=只看当前跟随选手 (默认), true=全场显示并分色区分
        public readonly ConfigEntry<bool> SpectatorPlacementShowAll;
        // 麻木状态下隐藏体力条并显示幻觉蘑菇层
        public readonly ConfigEntry<bool> SpectatorNumbHudMask;
        // 致盲白光效果投影 (默认关闭, 避免部分玩家不适; 自动受光敏模式减弱)
        public readonly ConfigEntry<bool> SpectatorBlindWhiteout;
        // 观战/回放无 UI 模式: 隐藏左下状态条与右下道具背包; 子开关控制是否连计时卡与状态同步一起隐藏
        public readonly ConfigEntry<bool> SpectatorNoUi;
        public readonly ConfigEntry<bool> SpectatorNoUiHideTop;
        // 回放去雾与假山隐藏 (消除远景雾/山影周期闪烁, 默认开启)
        public readonly ConfigEntry<bool> ReplayDefogEnabled;

        public ModConfig(ConfigFile file)
        {
            ToggleMenuKey = file.Bind("General", "ToggleMenuKey", KeyCode.F10, "开关 PeakCSR 1v1 排位面板快捷键");
            PreferChineseUi = file.Bind("General", "PreferChineseUi", true, "默认使用简体中文界面文案 (i18n)");
            // 自建部署/开发调试直接改文件; 界面不提供入口, 避免成绩被导向无法验证的后端
            CloudApiUrl = file.Bind("Cloud", "CloudApiUrl", DefaultCloudApiUrl,
                "全服天梯 API 地址。留空或保持默认即自动跟随官方远程配置; 只有自建后端才需要手动填写");

            VerboseHttpLog = file.Bind("Cloud", "VerboseHttpLog", false,
                "true = 每次云端请求都打印耗时/状态码/字节数 (排查中转问题时才开, 平时保持 false 免得刷屏)");

            CloudEndpointMode = file.Bind("Cloud", "EndpointMode", EndpointAuto,
                new ConfigDescription(
                    "云端接入点: 0=自动(官方优先中转 -> Cloudflare 直连) 1=直连 Cloudflare(需自备代理) 2=旧版自建隧道(高级)",
                    new AcceptableValueRange<int>(EndpointAuto, EndpointLegacySelfHost)));

            // ===== 旧配置归一 =====
            // 老玩家的 cfg 里还写着旧版默认的 workers.dev。
            // 这里把"出厂值"统一抹成空字符串, 让 CloudLadderClient 走远程配置分支;
            // 玩家自己填过的地址一律原样保留, 不动
            try
            {
                ConfigEntry<bool> migrated = file.Bind("Cloud", CloudUrlMigratedKey, false,
                    "内部迁移标记, 请勿手动修改");
                if (!migrated.Value)
                {
                    string current = (CloudApiUrl.Value ?? "").Trim().TrimEnd('/');
                    bool isStock = string.IsNullOrEmpty(current)
                        || string.Equals(current, LegacyWorkersDevUrl, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(current, LegacySelfHostUrl, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(current, DefaultCloudApiUrl, StringComparison.OrdinalIgnoreCase);
                    if (isStock)
                    {
                        CloudApiUrl.Value = "";
                        PcsrLog.LogInfo("[PeakCSR] 云端地址已交由远程配置管理 (cfg 置空)");
                    }
                    migrated.Value = true;
                }
            }
            catch (Exception ex)
            {
                // 迁移失败绝不能影响启动: 保持原有地址继续跑
                PcsrLog.LogWarning("[PeakCSR] 云端地址迁移失败: " + ex.Message);
            }

            // 一次性复位: 排查期打开的详细请求日志不再对老玩家生效
            // 这里只抹"还停在 true"的状态, 玩家之后主动再开不会被反复覆盖
            try
            {
                ConfigEntry<bool> reset = file.Bind("Cloud", VerboseLogResetKey, false,
                    "内部迁移标记, 请勿手动修改");
                if (!reset.Value && VerboseHttpLog.Value)
                {
                    VerboseHttpLog.Value = false;
                    PcsrLog.LogInfo("[PeakCSR] 详细请求日志已复位为关闭 (不再刷屏)");
                }
                reset.Value = true;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 详细请求日志复位失败: " + ex.Message);
            }

#if PCSR_DEV
            LogWindowAutoOpen = file.Bind("Logging", "AutoOpenLogWindow", true, "启动游戏时自动打开一个实时日志终端窗口 (tail BepInEx/LogOutput.log)");
            LogWindowFilterPeakCsr = file.Bind("Logging", "LogWindowFilterPeakCsr", true, "日志窗口只显示含 [PeakCSR] 的行, 关掉则显示完整日志");
            // 组合键需在代码里判定 Ctrl 修饰, 这里只存主键
            LogWindowHotkey = file.Bind("Logging", "LogWindowHotkey", KeyCode.F9, "手动开关实时日志窗口的快捷键 (需同时按住 Ctrl, 即 Ctrl + 该键)");
#endif

            EnableSfx = file.Bind("Audio", "EnableSfx", true, "true = 启用 PCSR 音效 (倒计时/胜负/投票/断线/PB/UI 点击等)");
            SfxVolume = file.Bind("Audio", "SfxVolume", 0.8f,
                new ConfigDescription("PCSR 音效音量系数 (0~1), 与游戏自身的音效音量滑条相乘",
                    new AcceptableValueRange<float>(0f, 1f)));
            EnablePbToast = file.Bind("Audio", "EnablePbToast", true,
                "true = 完赛突破 PB 时在屏幕上方弹出 toast 提示 (产品语义上始终开启, 非排障请勿关闭)");

            EnableTips = file.Bind("Tips", "EnableTips", true,
                "true = 开赛倒计时开始时在聊天框播一条游戏本体冷知识 (产品语义上始终开启, 非排障请勿关闭)");

            StreamerMode = file.Bind("Privacy", "StreamerMode", false,
                "true = 主播模式: 游戏内 HUD 里对手的 ID 一律替换成随机化名 (童子军#XXXX), 只影响本地显示, 不影响战绩与上报");

            EnableGlobalChat = file.Bind("ChatRoom", "EnableGlobalChat", true,
                "true = 启用全服大厅聊天室 (主菜单与对局中均可通过左下角聊天框顶部频道按钮或 Tab 键切换)");
            EnableGlobalChatSfx = file.Bind("ChatRoom", "EnableGlobalChatSfx", true,
                "true = 启用大厅聊天提示音 (他人发言、高光播报提示音)");
            EnableGlobalHighlightDisplay = file.Bind("ChatRoom", "EnableGlobalHighlightDisplay", true,
                "true = 在全服聊天频道显示全服高光播报");
            EnableShareHighlights = file.Bind("ChatRoom", "EnableShareHighlights", true,
                "true = 允许将我打出的高光对局结果上报到全服播报");

            SpectatorDefaultAttachDistance = file.Bind("Spectator", "DefaultAttachDistance", 0f,
                new ConfigDescription(
                    "进入观战/切换选手/切回附着时的默认视距 (0 = 第一人称视角, 9 = 标准跟随距离, 可设 0~80)",
                    new AcceptableValueRange<float>(0f, 80f)));
            SpectatorFirstPersonLook = file.Bind("Spectator", "FirstPersonLookAtZeroDistance", true,
                "true = 观战视距滚到 0 (第一人称档位) 时相机朝向实时跟随被观战选手的视角朝向; false = 仍由鼠标自由控制朝向");
            SpectatorFirstPersonItemOpacity = file.Bind("Spectator", "FirstPersonItemOpacity", 1f,
                new ConfigDescription(
                    "观战时被跟随选手手持道具的不透明度 (0.2 / 0.4 / 0.6 / 0.8 / 1.0, 默认 1 完全不透明)",
                    new AcceptableValueRange<float>(0.2f, 1f)));
            SpectatorSyncNativeHud = file.Bind("Spectator", "SyncNativeHud", true,
                "true = 观战时游戏原生体力条/额外体力条/状态图标/道具栏同步显示当前跟随选手的实时状态");
            try
            {
                ConfigEntry<bool> specMigrated = file.Bind("Spectator", SpectatorDefaultsMigratedKey, false,
                    "内部迁移标记, 请勿手动修改");
                if (!specMigrated.Value)
                {
                    if (Mathf.Abs(SpectatorDefaultAttachDistance.Value - 9f) < 0.01f)
                        SpectatorDefaultAttachDistance.Value = 0f;
                    if (!SpectatorFirstPersonLook.Value)
                        SpectatorFirstPersonLook.Value = true;
                    if (!SpectatorSyncNativeHud.Value)
                        SpectatorSyncNativeHud.Value = true;
                    specMigrated.Value = true;
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 观战默认参数迁移失败: " + ex.Message);
            }
            SpectatorHudStaminaSfx = file.Bind("Spectator", "HudStaminaSfx", true,
                "true = 同步原生 HUD 时播放被观战选手的低体力提示音");
            SpectatorWorldSyncEnabled = file.Bind("Spectator", "WorldSyncEnabled", true,
                "true = 观战时同步显示选手放置/投掷的物品与场景改造");
            SpectatorPlacementShowAll = file.Bind("Spectator", "PlacementShowAll", false,
                "false = 世界里只显示当前跟随选手的放置物与已开箱子; true = 同时显示两名选手的放置物并轻微分色区分");
            SpectatorNumbHudMask = file.Bind("Spectator", "NumbHudMask", true,
                "true = 被跟随选手处于麻木状态时, 投影隐藏左下体力条并显示幻觉蘑菇特效");
            SpectatorBlindWhiteout = file.Bind("Spectator", "BlindWhiteout", false,
                "true = 被跟随选手被致盲时, 第一人称观战视角显示白光致盲效果 (默认关闭, 自动受光敏保护减弱)");
            SpectatorNoUi = file.Bind("Spectator", "NoUi", false,
                "true = 观战/回放时隐藏左下原生状态条与右下原生道具栏/背包 (无 UI 模式)");
            SpectatorNoUiHideTop = file.Bind("Spectator", "NoUiHideTop", true,
                "无 UI 模式开启时, true = 同时隐藏左上计时卡与右上状态同步面板");
            ReplayDefogEnabled = file.Bind("Replay", "DefogEnabled", true,
                "true = 回放期间持续清除遮挡视线的浓雾与远山幻影; false = 保留地图原生雾效");
        }
    }
}
