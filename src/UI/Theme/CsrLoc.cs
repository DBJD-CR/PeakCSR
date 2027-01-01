using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using RankedPeak.Localization;

namespace PeakCSR
{
    public enum CsrLanguage
    {
        ZhCn = 0,
        EnUs = 1
    }

    // PeakCSR 多语言国际化模块, 富文本颜色统一由 PcsrColors 语义常量构造
    public static class CsrLoc
    {
        private static CsrLanguage _current = CsrLanguage.ZhCn;
        private static bool _followVanilla = false;

        private static string C(string hex) { return PcsrColors.Wrap(hex, "{0}"); }
        // 占位符版数字包装: 与 WrapNum 同语义, 只上色不加粗
        private static string CB(string hex) { return PcsrColors.WrapNum(hex, "{0}"); }

        private static readonly Dictionary<string, string> ZhStrings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // ==================== 01. 通用基础、枚举常量与共享短标签 ====================
            // 品牌名、通用词、错误与时长单位、段位、天阶难度、赛制、玩法维度与宝石类型
            { "app.brand", "PeakCSR" },
            { "common.anonymous", "匿名玩家" },
            { "common.copy", "复制" },
            { "error.timeout", "请求超时" },
            { "error.join_failed", "加入房间失败" },
            { "error.connection_lost", "连接中断" },
            { "duration.minutes", "{0} 分钟" },
            { "duration.hours", "{0} 小时" },
            { "duration.days", "{0} 天" },
            // 六段位全称与短名
            { "tier.sherpa", "夏尔巴" },
            { "tier.alpinist", "登山家" },
            { "tier.climber", "攀岩者" },
            { "tier.hiker", "徒步者" },
            { "tier.scout", "侦察兵" },
            { "tier.tenderfoot", "初学者" },
            { "tier.short.sherpa", "夏尔巴" },
            { "tier.short.alpinist", "登山家" },
            { "tier.short.climber", "攀岩者" },
            { "tier.short.hiker", "徒步者" },
            { "tier.short.scout", "侦察兵" },
            { "tier.short.tenderfoot", "初学者" },
            // 天阶难度全称与短名
            { "ascent.name.tenderfoot", "菜鸟新人" },
            { "ascent.name.peak", "标准顶峰" },
            { "ascent.name.numbered", "天阶 {0}" },
            { "ascent.short.tenderfoot", "菜鸟新人" },
            { "ascent.short.peak", "顶峰" },
            { "ascent.short.numbered", "天阶{0}" },
            // 赛制全称（带难度参数）与列表短名（大厅行固定宽度不换行）
            { "format.standard.full", "全山标准局 ({0})" },
            { "format.hardcore.full", "高难天阶局 ({0})" },
            { "format.sprint.full", "单群系冲刺局 ({0})" },
            { "format.short.standard", "全山标准" },
            { "format.short.hardcore", "高难天阶" },
            { "format.short.sprint", "单群系" },
            // 玩法维度（标准 / 纯体术）
            { "playstyle.standard", "标准玩法" },
            { "playstyle.purebody", "纯体术" },
            { "playstyle.short.purebody", "纯体术" },
            { "playstyle.full.purebody", "纯体术 · {0}" },
            // 宝石与种子类型
            { "seedtype.yellow", "黄宝石" },
            { "seedtype.blue", "蓝宝石" },
            { "seedtype.red", "红宝石" },
            { "seedtype.green", "绿宝石" },
            { "seedtype.unknown", "未知" },
            { "seedtype.summary.item", "群系{0} {1}" },

            // ==================== 02. 主菜单路牌与排位中心主窗口框架 ====================
            // 路牌、主窗口标题栏按钮、面板卡片标题、赛制标签、房间信息栏与云端同步提示
            { "sign.queuing", PcsrColors.Wrap(PcsrColors.Orange, "PCSR 1v1") + "  <size=80%>• 匹配中 ({0})</size>" },
            { "sign.idle", PcsrColors.Wrap("{0}", "PCSR 1v1") + "  <size=82%>• {1} ELO</size>" },
            // 主窗口标题与标题栏功能入口按钮
            { "win.subtitle", "PCSR 1v1 实时排位中心" },
            { "win.btn.profile", "我的档案" },
            { "win.btn.help", "PCSR 手册" },
            { "win.btn.replays", "回放库" },
            { "win.btn.inbox", "收件箱" },
            // 通用确认弹窗按钮
            { "win.btn.ok", "知道了" },
            { "win.btn.confirm", "确认" },
            { "win.btn.cancel", "取消" },
            // 主面板五个卡片标题
            { "win.box.ruleset", "赛制与房间" },
            { "win.box.match", "对局状态与实时队列" },
            { "win.box.board", "全服实时天梯" },
            { "win.box.queue", "实时匹配情况" },
            { "win.box.history", "我的历史战绩" },
            // 赛制与房间设置项标签、难度倍率与环境标签
            { "win.lbl.format", "赛制选择" },
            { "win.lbl.ascent", "天阶难度" },
            { "win.lbl.invite", "好友房间码" },
            { "win.lbl.mult2", "ELO 倍率 {0}x" },
            { "win.lbl.env", "环境: 版本 {0} · 地图集 {1}" },
            // 好友私密房邀请与计分开关（面板邀请框）
            { "hud.invite.join", "加入房间" },
            { "hud.invite.host", "创建私密房" },
            { "hud.invite.rated", "计分赛" },
            { "hud.invite.unrated", "练习模式(不计分)" },
            // 房间信息栏（含盲打遮蔽期专用：地图与种子整项不显示）
            { "win.room.none", "当前未在房间中   |   我的段位: " + PcsrColors.WrapNum("{0}", "{1}") + " ({2} ELO · 胜率 {3}%)" },
            { "win.room.info", "房间: {0}   |   地图: #{1} ({2})   |   难度: {3}   |   种子: {4}" },
            { "win.room.blind", "房间: {0}   |   难度: {1}" },
            // 云端天梯同步与战报核验提示
            { "cloud.unconfigured", "未配置云端天梯 URL（仅本地签名存档生效）" },
            { "cloud.loading", "正在同步全服天梯数据..." },
            { "cloud.updated", "已同步全服天梯 ({0} 名选手)" },
            { "cloud.pending", "战报已签名上报，等待对手战报或原版后端交叉核验..." },
            { "cloud.pending_queue", "[{0} 局待云端核验]" },
            { "cloud.unreachable", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 云端天梯暂时不可达：本局分数已在本机生效，稍后会自动补传。") },
            { "cloud.settled", "云端权威校验通过 ({1})！最新 ELO: {0}" },
            { "cloud.voided", "本局已作废，云端分数未变动: {0}" },
            { "cloud.voided_reason", "本局已作废，云端分数未变动: {0} ({1})" },
            { "cloud.error", "云端连接提示: {0}" },

            // ==================== 03. 匹配、建房、握手校验与开赛流程状态 ====================
            // 按“搜房/建房 → 过滤非排位房 → 合并房间 → 赛制/版本/模组/规则校验 → 开赛握手 → 载图离房”生命周期排列
            // 初始就绪与通用报错
            { "status.ready", "准备就绪（选择赛制并开始匹配，或使用房间码约战）" },
            { "status.not_ready", "RaceService 尚未就绪，请先进入主菜单。" },
            { "status.error", "匹配出错: {0}" },
            // 大厅浏览列表行标签（PCSR 房）
            { "browse.pcsr.rated", "计分" },
            { "browse.pcsr.unrated", "不计分" },
            { "browse.pcsr.noghost", "无幽灵" },
            { "browse.pcsr.custom", "自定义规则" },
            { "browse.pcsr.voice", "语音" },
            // 搜房、邀请码加入与建房等待
            { "status.searching", "正在搜索 [{0}] 1v1 排位房间... (已匹配 {1})" },
            { "status.found_joining", "已找到 PCSR 1v1 房间 [{0}]，正在加入..." },
            { "status.joining_code", "正在通过邀请码加入房间 [{0}]..." },
            { "status.code_empty", "请先输入有效的房间邀请码！" },
            { "status.creating", "正在创建 PCSR 1v1 房间..." },
            { "status.creating_private", "正在创建好友私密 1v1 房间 (不计分)..." },
            { "status.waiting_opp", "房间 [{0}] 等待对手加入 (1/2) · 已匹配 {1}" },
            // 非 PCSR 房、幽灵房清理与房间锁定
            { "status.kick_vanilla", "已移出长时间未能完成 PCSR 握手的玩家 [{0}]，继续等待排位对手..." },
            { "status.host_not_pcsr", "该房间的房主未安装 PCSR（或房间不是排位房），已自动退出。请重新匹配。" },
            { "status.non_pcsr_room_skipped", "该房间不是 PeakCSR 排位房，已自动退出。请使用 PCSR 面板匹配。" },
            { "status.ghost_room_skipped", "该房间已经开始对局（可能是掉线残留），已自动退出，请重新匹配。" },
            { "status.room_config_locked", "PCSR 对局房间的配置已锁定，无法修改自动开始/自动结束与地图设置。" },
            { "status.kick_disabled", "PCSR 排位房内已关闭【移除玩家 / 拉黑】功能。请改用退出房间来结束本局。" },
            // 双端各自建房合并与重搜
            { "status.converging", "检测到空房重复创建，正在合并到房间 [{0}]..." },
            { "chat.converge", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 检测到双方各自建房，正在自动合并到同一个房间 [{0}]...") },
            { "status.converge_failed_requeue", "合并房间失败 ({0})，已回到匹配队列重新搜房。" },
            // 第三方闯入、赛制与玩法不一致
            { "chat.intruder_ignored", "[PCSR] 检测到有第三方试图加入本局，已忽略其握手。" },
            { "status.ruleset_mismatch", "赛制不一致，已退出房间 (房主: {0} / 本地: {1})。" },
            { "chat.playstyle.mismatch", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 双方玩法设置不一致，本局按不计分处理。") },
            { "status.playstyle_mismatch", "玩法不一致，已退出房间。" },
            // 版本、协议、模组白名单与游戏环境拦截
            { "status.version_plugin_block", "无法开赛：双方模组版本不一致 (对手: {0} / 本机: {1})。请升级到同一版本后重新匹配。" },
            { "status.version_protocol_block", "无法开赛：双方通信协议不一致 (对手: {0} / 本机: {1})。这是模组内部格式差异，旧版本客户端需升级。" },
            { "status.version_outdated_block", "无法联机：本模组版本过旧，请更新到 {0} 或更高版本。" },
            { "status.version_unknown_block", "无法开赛：对手未上报模组版本，无法确认版本一致。请双方都升级到 {0} 后重新匹配。" },
            { "status.version_below_min_block", "无法开赛：本机模组版本 {1} 低于云端最低要求 {0}，请更新后重新匹配。" },
            { "status.mod_block", "无法开始匹配：检测到不在白名单的模组 {0}。请关闭这些模组后重试，或改用私密房/练习模式（不计分）。" },
            { "status.mod_opponent_block", "无法开赛：对手端存在未授权模组 {0}。本局不能计入排位，请要求对手关闭模组后重新匹配。" },
            { "status.env_mismatch", "发现对手房间但游戏内容不一致，无法加入。本机 版本 {0} · 地图集 {1}，请与对方核对游戏版本及地图类模组。" },
            // 计分设置不一致与自定义规则降级不计分
            { "chat.rated.mismatch", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 双方计分设置不一致，本局按不计分处理。") },
            { "chat.custom_rules.unrated", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 本局房间带有自定义规则 ({0})，已强制改为不计分。对局仍正常进行，胜负照常显示，双方 ELO 均不变动。") },
            { "chat.custom_rules.opp_dirty", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 对手报告本局房间带有自定义规则，已强制改为不计分。对局仍正常进行，双方 ELO 均不变动。") },
            { "status.custom_rules_unrated", "房间带自定义规则，本局不计分 (胜负照常显示)" },
            { "custom_rules.desc.custom", "自定义规则 x{0}" },
            { "custom_rules.desc.revive", "复活已开启" },
            { "custom_rules.opp_reported", "对手报告规则非原版" },
            // 发起匹配前的场景/状态/网络阻断
            { "status.blocked_foreign_race", "检测到本机仍停留在原版实时竞速的房间里，已退出并返回主菜单，请重新匹配。" },
            { "status.blocked_spectating", "你正在观战别人的对局，观战状态下不能参赛。请先退出观战再匹配。" },
            { "status.blocked_in_match", "你已有一局正在进行中，不能重复发起匹配。" },
            { "status.blocked_foreign_scene", "你还在原版模式的地图里，无法开始 PCSR 匹配。请先退出当前对局回到主菜单，再重新点匹配。" },
            { "status.blocked_practicing", "正在练习模式中，请先结束练习并恢复在线连接后再开始匹配。" },
            { "status.restoring_online", "正在恢复在线连接，请稍候片刻再开始匹配。" },
            { "status.blocked_offline", "当前处于离线模式（Photon 未连接），请返回主菜单重新连接网络后再匹配。" },
            { "status.start_blocked_outside_pcsr", "无法开始：PCSR 匹配正在进行中，请先结束或取消当前匹配。" },
            // 开赛条件校验、握手确认与倒计时
            { "status.start_needs_session", "无法开赛：本机没有进行中的 PCSR 会话。请从 PCSR 面板重新匹配，而不是直接开始房间。" },
            { "status.start_needs_opponent", "无法开赛：房间里目前只有 1 人，请等待对手加入后再开始。" },
            { "status.verified_starting", "对手已通过校验 ({0} ELO)！正在发起同步开赛..." },
            { "status.matched_starting", "已匹配对手 {0} ({1} ELO)！即将开始..." },
            { "status.start_countdown", "双方已就绪！{0} 秒后开始载入地图...  vs {1}" },
            { "status.countdown", "同步倒计时开赛: {0} 秒" },
            { "status.waiting_host_start", "双方已就绪，等待房主发起地图载入..." },
            { "chat.start_countdown", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 双方已就绪，{0} 秒后开始载入地图！") },
            { "chat.match.countdown", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 比赛即将开始：{0}...") },
            // 开赛网络重试与失败
            { "status.network_retrying", "开赛请求遇到网络抖动，{0} 秒后自动重试..." },
            { "status.start_retrying", "开赛未生效，正在重新握手并重试 (第 {0}/{1} 次)..." },
            { "status.start_failed", "多次开赛均未生效 (网络或房间异常)，已退出房间，请重新匹配。" },
            // 房间关闭、地图加载与离开房间
            { "status.closed", "房间已关闭。" },
            { "status.loading_island", "正在加载海岛地图，等待双方选手苏醒就绪..." },
            { "status.loading_stuck", "加载超过 {0} 秒仍未进入地图，正在自动重试加入房间..." },
            { "status.leaving", "正在离开当前房间，请稍候..." },

            // ==================== 04. 赛中对局 HUD、投票互动、胜负结算与断线作废 ====================
            // 面板对局状态、游戏内 HUD、再来一局、投降/换图/平局投票、赛中播报、胜负结果与重连观察窗
            // 主面板对局实时状态与游戏内 HUD 文本
            { "win.opponent.placeholder", "等待中..." },
            { "hud.format.standard", "全山标准" },
            { "hud.format.hardcore", "高难天阶" },
            { "hud.format.sprint", "单群系冲刺" },
            { "hud.status", "当前状态: {0}" },
            { "hud.opponent", "对手: {0} ({1} ELO · {3}) {2}" },
            { "hud.verified.ok", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR 已校验]") },
            { "hud.verified.wait", PcsrColors.Wrap(PcsrColors.Warning, "[握手中...]") },
            { "hud.progress", "攀爬进度: 我方 {0}%  vs  对手 {1}%  (" + PcsrColors.Wrap("{2}", "{3}{4}%") + ")   |   我方胜率: {5}%" },
            { "hud.vitals", "对手状态: 体力 {0}%  |  耐力 {1}%  {2}" },
            { "hud.state.down", PcsrColors.Wrap(PcsrColors.DownRed, "[已晕倒/濒死]") },
            { "hud.state.climbing", "[攀爬中]" },
            // 盲打遮蔽与主播模式化名
            { "hud.map.hidden", "已隐藏地图" },
            { "hud.mask.seed", "已隐藏 (盲打)" },
            { "hud.mask.route", "已隐藏路线" },
            { "hud.alias.opponent", "童子军" },
            // 主操作按钮（开始/观战/取消/再来一局）
            { "hud.btn.queue", "开始匹配 PCSR 1v1 排位" },
            { "hud.btn.spectate_live", "观战其他对局" },
            { "hud.btn.cancel_queue", "取消匹配 / 离开房间" },
            { "hud.btn.queue_next", "继续匹配下一局" },
            { "hud.btn.void_requeue", "重新匹配下一局" },
            // 投降与主动退出（按钮、确认弹窗、聊天播报）
            { "hud.btn.forfeit", "投降认输 (-ELO)" },
            { "hud.btn.forfeit_unlock", "投降将在 {0}s 后解锁" },
            { "hud.btn.forfeit_locked", "开赛 60 秒后可投降" },
            { "win.prompt.forfeit", "确认投降？本局将判负并扣除 ELO。" },
            { "chat.forfeit.too_early", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 开局 60 秒内不能投降，还需等待 {0} 秒。") },
            { "chat.forfeit.opp", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 对手 [{0}] 已主动投降认输，你获得了本局胜利！") },
            { "chat.forfeit.self", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] 你已主动投降认输。") },
            { "chat.leave.too_early", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 开局 60 秒内不能退出对局，还需等待 {0} 秒。") },
            { "chat.leave.self", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] 你已主动退出对局，本局判负。") },
            { "chat.leave.opp", PcsrColors.Wrap(PcsrColors.Positive, "[PCSR] 对手 {0} 主动退出对局，本局判你获胜。") },
            // 换图投票（按钮 → 状态栏 → 聊天通知）
            { "hud.btn.reroll", "发起投票换图 (30s)" },
            { "hud.btn.reroll_waiting", "等待对手同意换图 ({0}s)..." },
            { "hud.btn.reroll_unlock", "换图将在 {0}s 后解锁" },
            { "hud.btn.reroll_locked", "双方进图后可换图" },
            { "hud.btn.reroll_accept", "✓ 同意换图" },
            { "hud.btn.reroll_decline", "✕ 拒绝换图" },
            { "status.reroll_sent", "已向对手发起换图投票，等待对方回应 (30秒超时)..." },
            { "status.reroll_declined", "对手拒绝了换图投票，比赛继续进行！" },
            { "status.reroll_timeout", "换图投票已超时 (30秒)，比赛继续进行！" },
            { "status.reroll_passed", "双方同意换图！本局作废，3 秒后回主菜单重新开局..." },
            { "status.reroll_locked_flow", "投票/重开流程进行中，暂时不能更改赛制、取消匹配或投降。" },
            { "status.reroll_mismatch_requeue", "这次匹配到的不是原对手，已退回队列重新搜索..." },
            { "status.void_reroll_rematch", "双方约定换图重开，本局作废不计分，正在回主菜单重新匹配" },
            { "chat.reroll.req_recv", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 对手 [{0}] 请求重新随机换图，30 秒内按 F10 打开面板可同意或拒绝！") },
            { "chat.reroll.req_sent", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 已发起换图投票，等待对手在 30 秒内回应...") },
            { "chat.reroll.accepted", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 双方同意换图！本局作废不计分，3 秒后回主菜单并沿用当前赛制重新匹配。") },
            { "chat.reroll.declined", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] 换图投票被拒绝，继续当前比赛！") },
            { "chat.reroll.timeout", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 换图投票超时（30秒），继续当前比赛！") },
            { "chat.reroll.mismatch_requeue", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 换图重开时匹配到的不是原对手，已退出该房间并重新搜索。") },
            { "chat.reroll.too_early", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 开局 60 秒内不能换图，还需等待 {0} 秒。") },
            { "chat.reroll.not_running", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 只有双方进入地图后才能发起换图投票。") },
            // 平局投票（按钮 → 状态栏 → 聊天通知）
            { "hud.btn.draw", "发起平局投票 (30s)" },
            { "hud.btn.draw_waiting", "等待对手同意平局 ({0}s)..." },
            { "hud.btn.draw_unlock", "平局将在 {0}s 后解锁" },
            { "hud.btn.draw_locked", "双方进图后可投票" },
            { "hud.btn.draw_accept", "✓ 同意平局" },
            { "hud.btn.draw_decline", "✕ 拒绝平局" },
            { "status.draw_sent", "已向对手发起平局投票，等待对方回应 (30秒超时)..." },
            { "status.draw_declined", "对手拒绝了平局投票，比赛继续进行！" },
            { "status.draw_timeout", "平局投票已超时 (30秒)，比赛继续进行！" },
            { "status.draw_passed", "双方同意平局！本局作废，3 秒后回主菜单..." },
            { "status.void_draw", "双方约定平局，本局作废不计分" },
            { "chat.draw.req_recv", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 对手 [{0}] 请求平局，30 秒内按 F10 打开面板可同意或拒绝！") },
            { "chat.draw.req_sent", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 已发起平局投票，等待对手在 30 秒内回应...") },
            { "chat.draw.accepted", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 双方同意平局！本局作废不计分，3 秒后回主菜单。") },
            { "chat.draw.declined", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] 平局投票被拒绝，继续当前比赛！") },
            { "chat.draw.timeout", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 平局投票超时（30秒），继续当前比赛！") },
            { "chat.draw.too_early", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 开局 60 秒内不能发起平局投票，还需等待 {0} 秒。") },
            { "chat.draw.not_running", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 只有双方进入地图后才能发起平局投票。") },
            // 对局进行、开赛宝石分布与冷知识播报
            { "status.running", "PCSR 1v1 激战中 vs {0} ({1} ELO)" },
            { "chat.match.start", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 比赛开始！GLHF！") },
            { "chat.seedtype", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 本局宝石分布：{0}（{1}开）") },
            { "chat.tips", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Tips:") + " {0}" },
            // 登顶、阵亡、超时、对手离开与掉线判负胜负状态
            { "status.win.peak", "胜利！你率先登顶完赛，用时 {0}s！" },
            { "status.win.opp_dnf", "胜利！对手 [{0}] 阵亡或投降认输 (DNF)！" },
            { "status.win.opp_forfeit", "胜利！对手 [{0}] 已主动投降认输！" },
            { "status.win.opp_died", "对手 [{0}] 已阵亡，本局判胜" },
            { "status.win.opp_left", "对手 [{0}] 已结束本局并离开，本局判胜" },
            { "status.win.opp_dc_judged", "胜利！对手 [{0}] 掉线且进度落后超过 20%，本局判胜！" },
            { "status.loss.peak", "落败！对手 [{0}] 率先登顶完赛（用时 {1}s）。" },
            { "status.loss.dnf", "落败！你在攀登途中阵亡 / 超时未完赛 (DNF)。" },
            { "status.loss.forfeit", "落败！你主动投降认输。" },
            { "status.loss.quit", "落败！你退出了对局。" },
            { "status.loss.dc_judged", "落败！你掉线且进度落后超过 20%，本局判负。" },
            { "status.opp_finished_wait", "对手已登顶完赛！房间将在 30 秒后自动关闭，本局即将结算..." },
            { "chat.match.self_peak", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 你已登顶完赛！用时 {0}，正在等待对手结束后结算...") },
            { "chat.match.opp_peak", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] 对手 [{0}] 已登顶完赛（用时 {1}），本局判负。") },
            { "chat.match.self_dnf", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] 你已阵亡，本局判负 (DNF)。") },
            { "chat.match.opp_dnf", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 对手 [{0}] 已阵亡，本局判胜！") },
            { "chat.match.opp_forfeit", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 对手 [{0}] 已主动投降认输，本局判胜！") },
            { "chat.match.opp_left", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 对手 [{0}] 已主动退出对局，本局判胜！") },
            { "chat.match.self_timeout", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] 未能在时限内完赛，本局判负 (DNF)。") },
            { "chat.match.opp_dc", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] 对手 [{0}] 已掉线，本局作废，双方均不计分。") },
            { "chat.match.room_closing", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 本局已结束，房间将在 {0} 秒后自动关闭。") },
            // 断线重连观察窗与对局作废判定
            { "status.reconnecting", "连接波动，正在重连并核对对局状态... ({0}s) 本局尚未结算。" },
            { "status.reconnecting.ws_only", "实时通道重连中（HTTP 仍正常），正在核对对局状态... ({0}s) 本局尚未结算。" },
            { "status.reconnecting.opp", "对手实时信号波动，正在核对对手在线状态... ({0}s) 本局尚未结算。" },
            { "chat.void.observing_local", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 检测到本机对局连接中断，进入 {0}s 观察窗自动重连，本局暂未作废。") },
            { "chat.void.observing_local_ws_only", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 实时同步通道波动，正在自动重连（HTTP 通道仍正常）。观察窗 {0}s 内持续尝试恢复，本局暂未作废。") },
            { "chat.void.observing_opp", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 对手实时心跳停滞，正在观察对手是否重连（{0}s），本局暂未结算。") },
            { "chat.void.observing_generic", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 对局状态同步异常（{0}），进入 {1}s 观察窗核对，本局暂未作废。") },
            { "chat.void.expired_disconnect", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] 观察窗 {0}s 内连接仍未恢复（{1}），本局作废，双方均不计分。") },
            { "chat.void.recovered", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 连接已恢复，观察窗已撤销，本局不作废、继续进行！") },
            { "chat.void.recovered_ws_http", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 已确认双方网络仍在线（HTTP 活跃），观察窗撤销，本局继续！") },
            { "status.void_disconnect", "无法确认对局结果（{0}），本局已作废：双方均不扣分、不计胜负。" },
            { "status.void_opp_dc", "对手 [{0}] 连接中断，无法确认结果，本局已作废：双方均不计分。" },
            { "status.void_map_mismatch", "双方加载的地图不一致，本局无法比较成绩，双方均不计分。" },
            { "status.void_ghost_start", "对手从未真正连入对局（幽灵开赛），本局已作废，请重新匹配。" },
            { "status.room_hijacked_void", "检测到对局房间被第三方占用，本局已作废。" },
            { "status.void_left_map", "已离开对局地图，本局无法继续，双方均不计分" },
            { "status.void_no_score", "本局作废，不计分" },
            { "status.void_peak_tie", "双方几乎同时登顶，无法分辨先后，本局作废不计分" },
            { "hud.void.notice", "本局已作废：双方均不加减分、不计胜负。" },
            { "chat.void.ghost_start", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] 对手从未真正进入对局，本局作废，双方均不计分。") },
            { "chat.race_retired_by_server", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] 服务端提前收尾了本场竞速（双方可能都显示为未完赛）。请继续正常完赛即可，本机成绩与实时连接已保留，胜负照常按协议判定。") },

            // ==================== 05. 练习模式（边练边排） ====================
            // 练习按钮、离线单人 HUD、后台匹配与接续排位状态、错误与聊天播报
            { "practice.btn.start", "开始练习" },
            { "practice.btn.stop", "结束练习" },
            { "practice.hud.title", "练习模式" },
            { "practice.hud.note", "离线单人 · 不计分" },
            { "practice.hud.ruleset", "{0}" },
            { "practice.hud.clock_caption", "已匹配时长" },
            { "practice.ingame.clock", "练习 {0} · 已匹配 {1}" },
            { "practice.hud.phase.preparing", "正在启动离线练习局…" },
            { "practice.hud.phase.running", "后台寻找对手中…" },
            { "practice.hud.phase.match_found", "已找到对手，即将返回主菜单" },
            { "practice.hud.phase.switching", "正在返回主菜单并重连…" },
            { "practice.hud.matched_found", "已找到对手" },
            { "practice.hud.found_host", "对手 {0} · 即将返回主菜单" },
            { "practice.hud.gems", "本局宝石：{0}" },
            { "practice.hud.gems_waiting", "本局宝石：等待生成…" },
            // 练习状态栏（启动 → 运行 → 找到对手接续排位 → 异常恢复）
            { "practice.status.preparing", "正在启动离线练习局 [{0}]..." },
            { "practice.status.running", "练习中 [{0}] · 后台寻找对手" },
            { "practice.status.match_found_countdown", "匹配到 [{0}]！{1} 秒后返回主菜单接续排位..." },
            { "practice.status.switching", "正在返回主菜单并恢复在线连接..." },
            { "practice.status.validating", "正在确认对手房间是否仍可加入..." },
            { "practice.status.finished", "练习局已结束（本局不计分）" },
            { "practice.status.launch_rejected", "练习启动被拒绝（可能已有其它对局在进行）" },
            { "practice.status.launch_failed", "练习启动失败: {0}" },
            { "practice.status.switch_timeout", "接续排位超时，已回到待机" },
            { "practice.status.reconnect_failed", "恢复在线连接失败: {0}" },
            { "practice.status.handoff_failed", "接续排位失败: {0}" },
            { "practice.status.handoff_join_failed", "匹配已失效: {0}" },
            { "practice.status.handoff_timeout", "接续排位超时，正在回到练习模式" },
            { "practice.status.handoff_retrying", "对手房间已失效，正在重新开始练习模式 (第 {0} 次)" },
            { "practice.status.candidate_stale", "对手房间已在匹配过程中结束，正在重新寻找..." },
            // 练习启动、重连与场景加载错误
            { "practice.err.no_invite_code", "缺少房间号" },
            { "practice.err.ranked_unavailable", "排位链路不可用" },
            { "practice.err.launcher_unavailable", "练习启动器不可用" },
            { "practice.err.race_service_unavailable", "RaceService 尚未就绪" },
            { "practice.err.not_in_menu", "尚未回到主菜单" },
            { "practice.err.reconnect_exception", "重连请求异常: {0}" },
            { "practice.err.reconnect_rejected", "重连请求被拒绝" },
            { "practice.err.reconnect_timeout", "重连超时" },
            { "practice.err.network_failed", "网络连接失败" },
            { "practice.err.no_coroutine_host", "缺少协程宿主" },
            { "practice.err.load_screen_unavailable", "LoadingScreenHandler 不可用" },
            { "practice.err.load_airport_failed", "加载机场失败: {0}" },
            { "practice.err.airport_timeout", "等待机场场景超时" },
            { "practice.err.map_ready_timeout", "等待练习地图就绪超时" },
            { "practice.err.scene_name_unresolved", "无法解析地图场景名" },
            { "practice.err.direct_load_failed", "直连载图失败: {0}" },
            // 练习模式聊天播报
            { "practice.chat.started", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 练习模式已开始（{0}），后台正在寻找对手...") },
            { "practice.chat.match_found", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 匹配成功！{0} 秒后返回主菜单接续排位...") },
            { "practice.chat.handoff_retry", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 接续排位失败（{0}），已重新开始练习模式。") },
            { "practice.chat.error", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] 练习模式: {0}") },

            // ==================== 06. 防刷分、行为处罚、账号信誉与收件箱 ====================
            // 防刷权重说明、漏洞作废提示、行为警告与冷却 Toast、封禁冷却状态、资料卡信誉栏、系统收件箱与处罚公示
            // 防刷分结算标签与聊天室提示
            { "antiboost.unrated", "好友练习模式 (不计 ELO)" },
            { "antiboost.self", "检测到自建小号对局 (本次不计 ELO)" },
            { "antiboost.gap", "双方分差过大 (>650)，ELO 结算权重降低" },
            { "antiboost.limit", "防刷分触发：20分钟内与同一对手已交手 3 局，本局为第 4 局 (0 ELO)" },
            { "antiboost.half", "20 分钟内与同一对手已交手 2 局：本局 ELO 权重减半" },
            { "antiboost.fast_ring", "防刷分：与同一对手高频低进度互刷，本局不计 ELO" },
            { "chat.antiboost.limit", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] 防刷分触发：20 分钟内与同一对手已交手 3 局，本局不结算 ELO。") },
            { "chat.antiboost.half", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 20 分钟内已与本对手交手 2 局：本局 ELO 结算权重减半。") },
            { "chat.antiboost.fast_ring", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] 防刷分：短时间高频低进度互刷，本局不结算 ELO。") },
            { "chat.antiboost.gap", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 双方分差过大（>650）：本局 ELO 结算权重降低。") },
            // 漏洞利用相关的对局作废/判负通知
            { "chat.void.exploit_win", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] 对手 {0} 触发漏洞利用（{1}）并获胜，本局作废不计分。") },
            { "chat.void.exploit_loss", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] 本机存在漏洞利用记录（{0}），本局判负不作废，将正常结算并上报云端留档。") },
            // 行为警告与匹配冷却提示条（Toast）及触发原因
            { "behavior.toast.title.warn", "行为警告" },
            { "behavior.toast.title.cooldown", "匹配冷却" },
            { "behavior.toast.value.warn_next", "再次触发将冷却 {0}" },
            { "behavior.toast.value.cooldown", "本次冷却时长 {0}" },
            { "behavior.reason.early_forfeit", "2 小时内多次在开局早期投降" },
            { "behavior.reason.early_left", "2 小时内多次在开局早期退出对局" },
            { "behavior.reason.early_disconnect", "2 小时内多次在开局早期掉线" },
            { "behavior.reason.early_vote_reroll", "频繁发起开局早期换图投票" },
            { "behavior.reason.early_vote_draw", "频繁发起开局早期平局投票" },
            { "behavior.reason.malicious_pull", "对手接近登顶时劣势恶意拔线" },
            { "behavior.reason.early_fast_loss", "多次在开局早期低进度速败（疑似互刷）" },
            { "behavior.reason.generic", "影响游戏体验的行为" },
            // 封禁与行为冷却状态栏提示
            { "status.banned", "你已被禁止参与 PCSR 排位：{0}" },
            { "profile.acct.permanent", "永久封禁" },
            { "profile.acct.until", "解封时间 {0}" },
            { "status.behavior_cooldown", "你正处于行为匹配冷却中，剩余 {0}。" },
            // 玩家资料卡中的账号信誉栏
            { "profile.acct.title", "账号状态" },
            { "profile.acct.good", "信誉良好" },
            { "profile.acct.cooldown", "违规行为冷却" },
            { "profile.acct.banned", "PCSR 封禁" },
            { "profile.acct.marked", "行为观察标记" },
            { "status.banned_permanent", "永久封禁" },
            { "status.banned_until", "解封时间 {0}" },
            { "profile.acct.cooluntil", "冷却剩余 {0}（至 {1}）" },
            { "profile.acct.reason", "原因：{0}" },
            { "profile.acct.noReason", "影响排位公平竞技的行为处罚" },
            { "profile.acct.warns", "累计警告 {0} 次 · 冷却阶段 {1} 阶" },
            { "profile.acct.exploit", "漏洞封堵 {0} 局 · 疑似异常 {1} 局 · 强胜信号 {2} 次" },
            { "profile.acct.lastExploit", "最近异常：{0}（{1}）" },
            // 系统收件箱与行为处罚站内信
            { "inbox.title", "系统收件箱" },
            { "inbox.mark_all", "全部已读" },
            { "inbox.empty", "暂时没有新消息" },
            { "inbox.behavior.cool.title", "匹配冷却已生效" },
            { "inbox.behavior.cool.body", "因影响游戏体验的行为，你的账号已被施加匹配冷却 {0}。冷却结束后可重新匹配。" },
            { "inbox.behavior.warn.title", "行为警告" },
            { "inbox.behavior.warn.body", "检测到影响游戏体验的行为，本次予以警告。再次出现将施加匹配冷却 {0}。" },
            // 全服公平竞技处罚公示播报
            { "hl.penalty.cooldown", "[PCSR] {0} 因{1}被施加匹配冷却 {2}，请文明竞赛！" },
            { "hl.penalty.ban.perm", "[PCSR] {0} 因违反排位规则被处以【永久封禁】，禁止参与 PCSR 排位！" },
            { "hl.penalty.ban.temp", "[PCSR] {0} 因违反排位规则被处以封禁（{1} 解封）！" },
            { "hl.penalty.exploit", "[PCSR] {0} 在排位中利用漏洞（{1}）并获胜，本局成绩作废，已记入违规台账！" },

            // ==================== 07. 赛后结算战报与历史战报回看 ====================
            // 结算聊天回执、赛后弹窗 ELO 与分段对比、历史战报窗口的完赛/作废/计分/完整性说明
            // 聊天室云端结算回执
            { "chat.match.settled", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] 云端结算完成：当前 {0} ELO ({1})") },
            { "chat.match.void_settled", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] 云端结算完成：本局作废，ELO 保持 {0} 不变 ({1})") },
            // 赛后结算弹窗标题、副标题与玩法
            { "post.title.win", "PCSR 1v1 排位胜利！" },
            { "post.title.loss", "PCSR 1v1 排位落败" },
            { "post.title.void", "PCSR 1v1 对局作废" },
            { "post.subtitle", "房间 {0}  ·  {1}  ·  地图 #{2} ({3})  ·  种子 {4}" },
            { "post.playstyle", "玩法: {0}" },
            // 赛后 ELO 积分结算区块
            { "post.box.elo", "ELO 积分结算与段位进度" },
            { "post.elo.detail2", "赛前 {0}  ->  当前 {1}   |   基础变动: {2}   |   进度补偿: {3}   |   保底修正: {4}   |   我方进度: {5}% vs 对手: {6}%" },
            { "post.elo.pending", "本地预估 {0} {1}，等待云端核验中" },
            { "post.elo.auth_suffix", "| 云端核验总分 {0}" },
            { "post.elo.void_detail", "赛前 {0} -> 当前 {0} | 本局作废: 双方均不加减分, 不计胜负 | 我方进度: {1}% vs 对手: {2}%" },
            { "post.tier.changed", "   <size=70%>" + PcsrColors.Wrap(PcsrColors.Positive, "(段位变动)") + "</size>" },
            // 赛后赛段用时对比区块
            { "post.box.splits", "赛段用时对比" },
            { "win.pbb.kind.segment", "赛段" },
            { "post.splits.col_my_seg", "我方单段" },
            { "post.splits.col_opp_seg", "对方单段" },
            { "spectator.timer.col_seg_delta", "单段差" },
            { "post.splits.col_my_cum", "我方累计" },
            { "post.splits.col_opp_cum", "对方累计" },
            { "post.splits.col_cum_delta", "累计差值" },
            { "post.splits.missing", "未记录" },
            { "post.splits.unreached", "未到达" },
            { "post.splits.stopped", "止步 {0}%" },
            { "post.splits.empty", "本局无分段营火打卡记录（或提前结束）" },
            // 赛后弹窗底部按钮
            { "post.btn.close", "关闭战报" },
            { "post.btn.rematch", "再来一局 (继续匹配)" },
            { "post.btn.menu", "返回主菜单" },
            // 历史战报回看窗口头部与数据来源
            { "report.window.title", "历史战报回看" },
            { "report.opponent", "对手 {0}" },
            { "report.used_time", "用时 {0}" },
            { "report.progress", "进度 {0}% vs {1}%" },
            { "report.settled_at", "结算于 {0}" },
            { "report.detail.total_only", "总分 {0} → {1}   |   该局算分明细未存档, 仅云端总分可用" },
            { "report.detail.estimated", "(明细为本地预估)" },
            { "report.source.local", "数据来源: 本机战报归档（完整分段）" },
            { "report.source.cloud", "数据来源: 云端战报分段" },
            { "report.source.history", "数据来源: 云端历史记录（该局分段未存档）" },
            { "report.splits.missing", "该局分段未存档（本地与云端都没有记录），下方仅显示结算信息。" },
            // 完赛原因与宝石标记
            { "report.end.void", "本局作废" },
            { "report.end.unknown", "未记录完赛原因" },
            { "report.end.summit_self", "登顶完赛 (我方率先登顶)" },
            { "report.end.summit_opp", "对手率先登顶完赛" },
            { "report.end.died_win", "对手阵亡判负，我方获胜" },
            { "report.end.died_loss", "我方阵亡判负 (禁复活)" },
            { "report.end.forfeit_win", "对手主动投降，我方获胜" },
            { "report.end.forfeit_loss", "我方主动投降判负" },
            { "report.end.timeout_win", "对手超时未完赛，我方获胜" },
            { "report.end.timeout_loss", "未能在时限内完赛，判负" },
            { "report.end.left_win", "对手主动退出对局，我方获胜" },
            { "report.end.left_loss", "我方主动退出对局判负" },
            { "report.end.dc_loss", "我方掉线且落后超门槛，按判负结算" },
            { "report.end.dc_win", "对手掉线且落后超门槛，按判胜结算" },
            { "report.gem.start_suffix", "开" },
            { "report.gem.unknown", "宝石未识别" },
            // 作废原因说明
            { "report.void.unknown", "未记录具体作废原因" },
            { "report.void.integrity_prefix", "完整性校验拦截：" },
            { "report.void.opp_exploit_prefix", "对手触发漏洞：" },
            { "report.void.exploit_prefix", "本机漏洞记录作废：" },
            { "report.void.opponent_reported", "对手申报本局作废，按规则双方不计分" },
            { "report.void.opp_disconnect", "对手连接中断，无法确认结果" },
            { "report.void.disconnect", "连接中断且双方无法确认结果" },
            { "report.void.loading_timeout", "地图加载超时，未能进入对局场景" },
            { "report.void.photon_disconnect", "Photon 连接断开，本局无法续接" },
            { "report.void.ruleset_mismatch", "双方上报的赛制/难度/玩法参数不一致" },
            { "report.void.custom_rules", "房间带非原版自定义规则，不计分" },
            { "report.void.not_pcsr", "非 PCSR 计分排位房间" },
            { "report.void.boost_fast_ring", "防刷分拦截：高频互刷且低进度速败，本局作废" },
            { "report.void.boost_volume_cap", "防刷分拦截：与同一对手交手超量，本局作废" },
            { "report.void.unverified_win", "自报胜利未通过服务器核验或双端共识，超过窗口期作废" },
            { "report.void.vps_time_tie", "服务器核验双方完赛用时并列，按平局作废" },
            { "report.void.opp_prefix", "对手作废（" },
            // 计分与防刷说明
            { "report.scoring.unrated_room", "非计分房（私人/练习房，不计 ELO）" },
            { "report.scoring.weight", "计分权重 {0}x" },
            { "report.scoring.placement", "定级赛对局" },
            { "report.scoring.mult", "赛制倍率 {0}x" },
            { "report.scoring.opp_elo", "对手赛前分 {0}" },
            // 完整性与云端核验记录
            { "report.integrity.self_flags", "我方异常标记：" },
            { "report.integrity.opp_flags", "对手异常标记：" },
            { "report.integrity.suspicious_only", "有可疑记录（未列具体标签）" },
            { "report.integrity.foreign_items", "外来道具样本：" },
            { "report.integrity.console_samples", "控制台指令样本：" },
            { "report.integrity.soft_flags", "软观察记录（不作作废依据）：" },
            { "report.integrity.clean", "未检测到完整性异常" },
            { "report.verify.local_pending", "本地已结算，等待云端核验" },
            { "report.verify.flagged_suffix", "（附完整性异常标记）" },
            { "report.elo.drift_short", "本地预估 {0} -> {1}" },
            // 战报结论汇总框与行标签
            { "report.box.context", "对局结论、防刷与完整性记录" },
            { "report.line.end_reason", "完赛原因: {0}" },
            { "report.line.void_reason", "作废原因: {0}" },
            { "report.line.scoring", "计分与防刷: {0}" },
            { "report.line.verify", "云端核验: {0}" },
            { "report.line.integrity", "异常记录: {0}" },

            // ==================== 08. 玩家档案（资料卡、PB、偏好与昵称） ====================
            // 档案窗口概览、最佳时间/PB/BPT 页、群系偏好、国籍与 PCSR 昵称设置（账号信誉栏见 06 区）
            // 档案窗口标题、概览数据与空态提示
            { "profile.window.title", "玩家档案" },
            { "profile.title", "{0} 的资料卡" },
            { "profile.meta", "全服排名 {0}   |   " + PcsrColors.WrapNum("{1}", "{2}") + "   |   当前分数 " + PcsrColors.WrapNum(PcsrColors.AccentBlue, "{3}") + " ELO   |   历史最高分 " + PcsrColors.WrapNum("{4}", "{5}") + " ELO" },
            { "profile.body", "总战绩: " + PcsrColors.WrapNum(PcsrColors.Positive, "{0}胜") + " " + PcsrColors.WrapNum(PcsrColors.Danger, "{1}负") + "   胜率 {2}%   当前连胜 " + PcsrColors.WrapNum("{3}", "{4}") + "   最长连胜 " + PcsrColors.WrapNum(PcsrColors.Positive, "{5}") + "   累计 {6} 局" },
            { "profile.modes", PcsrColors.WrapBold(PcsrColors.ModeStd, "全山标准") + "  {0} 局  " + PcsrColors.Wrap(PcsrColors.Muted, "({1}W-{2}L · {3}%)") + "\n" + PcsrColors.WrapBold(PcsrColors.ModeAsc, "高难天阶") + "  {4} 局  " + PcsrColors.Wrap(PcsrColors.Muted, "({5}W-{6}L · {7}%)") + "\n" + PcsrColors.WrapBold(PcsrColors.ModeSpr, "单群系冲刺") + "  {8} 局  " + PcsrColors.Wrap(PcsrColors.Muted, "({9}W-{10}L · {11}%)") },
            { "profile.no_data", "暂无数据" },
            { "profile.no_steam", "未获取到 SteamID，无法打开云端档案。" },
            { "profile.steam_only", "还没有云端档案，先打一局排位吧。" },
            { "profile.tab.overview", "概览" },
            { "profile.tab.bests", "最佳时间" },
            { "profile.tab.prefs", "偏好设置" },
            // PB 与 BPT 最佳时间
            { "handbook.set.dev.pb.allpeak", "全山标准 PB" },
            { "profile.pb.purebody_prefix", "纯体术 · {0}" },
            { "profile.pb.bpt", "最佳可能时间" },
            { "profile.pb.ascent7", "天阶 7 PB" },
            { "profile.pb.ascent8", "天阶 8 PB" },
            { "profile.pb.unset", PcsrColors.Wrap(PcsrColors.Muted, "未达成") },
            { "profile.pb.table_header", "群系" },
            { "handbook.set.dev.pb.sprint", "冲刺 PB" },
            { "handbook.set.dev.pb.segment", "赛段 PB" },
            { "profile.pb.col_segment_avg", "平均赛段时间" },
            { "profile.pb.col_at", "达成时间" },
            { "profile.pb.at_unset", "--" },
            { "profile.pb.at", "达成于 {0}" },
            { "profile.pb.mode.best", "最佳" },
            { "profile.pb.mode.avg", "平均" },
            { "profile.pb.mode.standard", "标准" },
            { "profile.pb.mode.purebody", "纯体术" },
            { "profile.pb.source", "数据来自云同步" },
            { "profile.pb.source.loading", "正在从云端拉取..." },
            { "profile.pb.source.failed", "PB 拉取失败（不影响战绩）" },
            { "profile.pb.source.empty", "云端暂无该玩家的 PB 记录" },
            { "profile.avg.time", "平均完赛时间" },
            { "profile.avg.allpeak", "全山标准平均时间" },
            { "profile.avg.ascent7", "天阶 7 平均时间" },
            { "profile.avg.ascent8", "天阶 8 平均时间" },
            { "profile.avg.samples", "完赛次数 {0}" },
            { "profile.avg.runs", "完成次数 {0}" },
            { "profile.avg.runs_col", "完赛次数" },
            { "profile.bpt.route", "最优路线: {0}" },
            { "profile.bpt.missing", "缺 {0}" },
            // 群系偏好设置
            { "profile.favorite", "最爱群系: {0}   最讨厌群系: {1}\n最常玩难度: {2}   最常玩模式: {3}" },
            { "profile.biome.label", "最爱群系（可自选）" },
            { "profile.disliked.label", "最讨厌群系（可自选）" },
            { "profile.disliked.conflict", "最讨厌群系不能与最爱群系相同，已保留原选择。" },
            { "profile.pref.saved", "偏好已保存并同步到云端天梯。" },
            // 国籍设置
            { "profile.country.label", "国籍" },
            { "profile.country.unset", "未设置" },
            { "profile.country.saved", "国籍已保存" },
            // PCSR 昵称设置与修改限制提示
            { "profile.nick.label", "PCSR 昵称" },
            { "profile.nick.hint", "2~16 个字符，可用中英文/数字/空格/_ - .·，留空则显示 Steam 昵称；每 31 天可改一次。" },
            { "profile.nick.save", "保存昵称" },
            { "profile.nick.saved", "昵称已更新并同步到云端天梯。" },
            { "profile.nick.failed", "昵称保存失败: {0}" },
            { "profile.nick.offline", "当前离线或未连接云端，无法修改昵称。" },
            { "profile.nick.err.unknown", "未知错误" },
            { "profile.nick.err.cooldown_days", "昵称 {0} 天后再改" },
            { "profile.nick.err.cooldown_hours", "昵称 {0} 小时后再改" },
            { "profile.nick.err.taken", "该昵称已被占用" },
            { "profile.nick.err.invalid", "昵称格式无效" },

            // ==================== 09. 天梯榜、速通榜、队列统计与战绩记录列表 ====================
            // 完整天梯榜、全服速通榜、实时匹配队列统计、主面板历史战绩列表与全服对局记录
            // 天梯榜（含榜单刷新按钮）
            { "hud.btn.refresh_board", "刷新榜单" },
            { "win.board.window.title", "全服实时天梯榜" },
            { "win.board.open_full", "查看完整天梯榜" },
            { "win.board.open_pb", "查看完整速通榜" },
            { "win.board.my_rank", "我的排名 {0}" },
            { "win.board.elo_unit", "ELO" },
            { "win.board.my_winrate", "胜率 {0}%" },
            { "win.board.col.rank", "名次" },
            { "win.board.col.player", "选手" },
            { "win.board.col.tier", "段位" },
            { "win.board.col.elo", "ELO" },
            { "win.board.col.record", "总战绩" },
            { "win.board.col.modes", "全山标准 / 高难天阶 / 单群系冲刺" },
            { "win.board.record", "{0}W / {1}L" },
            { "win.board.modes", "全山 {0}-{1}   天阶 {2}-{3}   冲刺 {4}-{5}" },
            { "win.board.empty", "暂无云端天梯数据（点击刷新重试）" },
            { "win.board.you_tag", PcsrColors.Wrap("1B8449", " [我]") },
            // 全服速通榜（PB 榜）
            { "win.pbb.title", "全服速通榜" },
            { "win.queue.mode.std", "全山标准" },
            { "win.pbb.kind.ascent7", "天阶 7" },
            { "win.pbb.kind.ascent8", "天阶 8" },
            { "win.pbb.kind.bpt", "BPT" },
            { "win.pbb.kind.sprint", "冲刺" },
            { "spectator.timer.col_seg", "赛段" },
            { "win.pbb.playstyle.standard", "标准" },
            { "win.gm.filter.pure", "纯体术" },
            { "win.pbb.view.best", "最佳" },
            { "win.pbb.view.avg", "平均" },
            { "win.pbb.col.rank", "名次" },
            { "win.pbb.col.player", "玩家" },
            { "win.pbb.col.time_best", "最佳成绩" },
            { "win.pbb.col.time_avg", "平均成绩" },
            { "win.pbb.col.time_bpt", "BPT 用时" },
            { "win.pbb.col.route", "最优群系组合" },
            { "win.pbb.col.achieved", "达成时间" },
            { "win.pbb.col.finishes", "完赛次数" },
            { "win.pbb.rule_label", "组合规则：" },
            { "win.pbb.rule_or", " 或 " },
            { "win.pbb.route_pending", "组合数据同步中（刷新或稍后重试）" },
            { "win.pbb.loading", "正在同步速通榜..." },
            { "win.pbb.updated", "已同步速通榜 ({0} 名选手)   最近刷新 {1}" },
            { "win.pbb.error", "速通榜加载失败：{0}" },
            { "win.pbb.empty", "暂无该榜单数据（点击刷新重试）" },
            { "win.pbb.empty_avg", "平均榜需至少 10 次有效样本才可上榜" },
            { "win.pbb.avg_min_samples", "   ·   平均榜需样本 ≥10 次" },
            { "win.pbb.no_record", "暂无记录" },
            // 实时匹配队列统计
            { "win.queue.refreshed", "最近刷新 {0}" },
            { "win.queue.no_data", "尚未获取到云端队列数据" },
            { "win.queue.empty", "当前没有玩家在玩 PCSR" },
            { "win.queue.local_only", "云端不可达 · 仅显示本机状态" },
            { "win.queue.detail.row", "{0}   共 {1} 人 · 匹配中 {2} · 激战中 {3}" },
            { "win.queue.total", "正在玩 PCSR {0} 人" },
            { "win.queue.total_split", "在大厅 {0}   ·   匹配中 {1}   ·   激战中 {2}   ·   观战中 {3}" },
            { "win.queue.mine_queuing", "我正在排队: {0}   已匹配 {1}" },
            { "win.queue.mine_idle", "当前赛制: {0}   （未在排队）" },
            { "win.gm.filter.standard", "全山标准" },
            { "win.queue.mode.asc", "高难天阶" },
            { "win.queue.mode.spr", "单群系冲刺" },
            { "win.queue.cell", "共 {0} 人 · 匹配中 {1} · 激战中 {2}" },
            { "win.queue.view.detail", "天阶明细" },
            { "win.queue.view.summary", "汇总" },
            { "win.queue.detail.empty_all", "当前没有玩家在排队" },
            // 我的历史战绩列表与 ELO 走势图
            { "hud.btn.refresh_history", "刷新战绩" },
            { "win.history.loading", "正在获取历史战绩..." },
            { "win.history.loading_more", "正在加载更早战绩..." },
            { "win.history.count_more", "共 {0} 局 · 下滑加载更早战绩 · 点击查看战报" },
            { "win.history.count_scroll", "共 {0} 局 · 可滚动 · 点击查看战报" },
            { "win.history.count_filtered", "筛选 {0} / 共 {1} 局 · 点击查看战报" },
            { "win.history.filter.empty", "当前筛选条件下没有对局" },
            { "win.history.empty", "还没有云端历史战绩记录" },
            { "win.history.win", "胜" },
            { "win.history.loss", "负" },
            { "win.history.void", "作废" },
            { "win.history.view_global", "查看全服对局" },
            { "win.history.col.verdict", "胜负" },
            { "win.history.col.mode", "玩法 · 难度 · 群系" },
            { "win.history.col.opponent", "对手" },
            { "win.history.col.delta", "分差" },
            { "win.history.col.elo", "ELO" },
            { "win.history.col.time", "时间" },
            { "win.history.elo_chart", "ELO 走势" },
            { "win.history.chart_range", "最高 {0} · 最低 {1} · 波动 {2}{3} 分" },
            { "win.history.chart_empty", "局数不足，打完两局就能看到走势" },
            // 全服对局记录与卡片完赛原因短标签
            { "win.gm.title", "全服对局记录" },
            { "win.gm.loading", "正在获取全服对局..." },
            { "win.gm.error", "全服对局加载失败：{0}" },
            { "win.gm.updated", "最近 {0} 场已归档   刷新 {1} · 点击卡片查看档案" },
            { "win.gm.empty", "暂无全服对局记录（点击刷新重试）" },
            { "win.gm.refresh", "刷新" },
            { "win.gm.filter.all", "全部" },
            { "win.pbb.kind.allpeak", "全山标准" },
            { "win.gm.filter.hardcore", "高难天阶" },
            { "win.gm.filter.sprint", "单群系冲刺" },
            { "win.gm.kpi.pure", "纯体术" },
            { "win.gm.kpi.fastest", "最快冲线" },
            { "win.gm.kpi.avg", "平均完赛用时" },
            { "win.gm.kpi.hardcore", "高难天阶" },
            { "win.pbb.playstyle.purebody", "纯体术" },
            { "win.gm.kpi.notime", "暂无计时" },
            { "win.gm.kpi.avg_samples", "{0} 场完赛 · 不含单群系冲刺" },
            { "win.gm.kpi.pct", "占比 {0}%" },
            { "gm.end.summit", "登顶完赛" },
            { "gm.end.died", "对手阵亡" },
            { "gm.end.forfeit", "对手投降" },
            { "gm.end.timeout", "对手超时" },
            { "gm.end.left", "对手离开" },
            { "gm.end.void", "本局作废" },
            { "gm.end.none", "未记录原因" },

            // ==================== 10. 聊天室与全服高光播报 ====================
            // 全服/房间双频道标签、连接状态与本地回显、历史回滚栏、版本通知聊天、全服高光与 PB 突破 Toast
            { "chat.channel.global", "全服" },
            { "chat.channel.room", "房间" },
            // 全服频道连接与发言限流/超时
            { "chat.global.welcome", "已接入全服大厅聊天室 · 按 {0} 发言，打字时按 Tab 或点击上方标签切换 全服/房间 频道" },
            { "chat.global.ratelimit", "发言太频繁啦，喝口水休息一两秒再发吧~" },
            { "chat.global.echo_timeout", "刚才那句话发送超时啦，服务器暂时没收到，请稍后再发一次~" },
            { "chat.global.offline.local", "(当前未连上全服聊天室，本条消息仅自己本地可见，正在自动重连…)" },
            { "chat.global.disconnected", "全服聊天室连接已断开，正在自动重连…" },
            { "chat.global.reconnected", "全服聊天室已重新连接，发言将正常发送到全服" },
            // 房间频道状态与自动切换
            { "chat.room.offline.local", "(当前未连上房间频道，本条消息仅自己本地可见)" },
            { "chat.room.notconnected.fallback", "房间实时连接已断开，刚才的话已自动改发到【全服】频道。" },
            { "chat.room.auto_switched", "已进入比赛，聊天已自动切换到「房间」频道（按 Tab 可切回全服）" },
            // 日期/历史分割线与前滚回滚状态栏
            { "chat.date.divider", "-- {0}年{1}月{2}日 --" },
            { "chat.history.divider", "── 以上为历史消息 ──" },
            { "chat.history.all", "聊天记录 ({0} 条)" },
            { "chat.history.hint", "滚轮 / PgUp 回看历史 ({0} 条)" },
            { "chat.history.viewing", "历史记录 {0}-{1} / {2} · End 回到底部" },
            { "chat.history.unread", "历史 {0}-{1} / {2} · 下方 {3} 条新消息 (End 回底)" },
            // 模组版本更新与强制更新聊天通知
            { "chat.version.update", "模组新版本 v{0} 已发布！当前版本还能继续玩，稍后方便时记得去更新哦~" },
            { "chat.version.blocked", "你的模组版本 ({0}) 低于云端要求的最低版本 ({1})，请尽快更新后再进行排位匹配。" },
            // 全服高光播报（绝杀、PB、Top1、晋升与连胜；处罚公示见 06 区）
            { "hl.close", "[PCSR] {0} 以 {2} 完赛，仅领先 {1} {3} 惊险夺冠！" },
            { "hl.pb", "[PCSR] {0} 刷新了个人 {1} 纪录：{2}" },
            { "hl.pb.gain", "(快了 {0})" },
            { "hl.top1", "[PCSR] {0} 登顶 {1} 全服榜首，跑出 {2}！！" },
            { "hl.tier", "[PCSR] {0} 成功晋升【{1}】！！" },
            { "hl.streak.3", "[PCSR] {0} 拿下 {1} 连胜，小试牛刀，手感正热！" },
            { "hl.streak.5", "[PCSR] {0} 豪取 {1} 连胜，势如破竹，状态拉满！" },
            { "hl.streak.10", "[PCSR] {0} 达成 {1} 连胜，无人能挡！快派人来终结TA！" },
            { "hl.streak.high", "[PCSR] {0} 已狂揽 {1} 连胜，统治力拉满，谁与争锋！" },
            { "hl.streak.legend", "[PCSR] {0} 缔造 {1} 连胜神话，群山都在为之欢呼！！" },
            { "hl.streak.end", "[PCSR] {0} 终结了 {1} 的 {2} 连胜！" },
            // PB 突破横幅 Toast
            { "toast.pb.title", "新纪录！" },
            { "toast.pb.ascent", "天阶 {0}" },
            { "toast.pb.sprint", "冲刺 · {0}" },
            { "toast.pb.segment", "赛段 · {0}" },

            // ==================== 11. 高优横幅通告 ====================
            // 顶部停服维护/重要更新横幅标签与预览文案（预览入口按钮见 15 开发者区）
            { "broadcast.tag.update", "重要更新" },
            { "broadcast.tag.notice", "官方通告" },
            { "broadcast.tag.test", "测试播报" },
            { "broadcast.detail", "查看详情" },
            { "broadcast.preview.title", "PCSR 停服维护 / 模组更新通告预览" },
            { "broadcast.preview.body", "这是一条高推送权限的横幅示例。全服 UPDATE 通知将以此样式展示，并同时播放 vote start 提示音、写入收件箱与聊天室。" },

            // ==================== 12. 观战运行时文本 ====================
            // 观战计时器表头、同步原生 HUD 的烹饪后缀与观战席进出通知（观战设置项文案集中在 14 手册设置区）
            { "post.splits.col_seg", "赛段" },
            { "spectator.timer.col_net", "单段" },
            { "spectator.timer.col_cum", "累计" },
            { "post.splits.col_seg_delta", "单段差值" },
            { "spectator.timer.col_cum_delta", "累计差" },
            { "cook.suffix.1", "{0}烧熟了" },
            { "cook.suffix.2", "{0}烧透了" },
            { "cook.suffix.3", "{0}烧糊了" },
            { "cook.suffix.4", "{0}烧焦了" },
            { "chat.sys.spectate", "[PCSR] {0} 加入了观战席。" },
            { "chat.sys.leave_spectate", "[PCSR] {0} 离开了观战席。" },
            { "chat.tag.spectator", "[观战]" },

            // ==================== 13. 3D 回放控制条与回放库 ====================
            // 战报回放跳转入口、回放 HUD、回放库窗口列表/导入导出/收藏下载状态与回放错误提示
            { "report.watch_replay", "观看 3D 回放" },
            // 回放播放控制条
            { "replay.hud.title", "PCSR 回放 · {0} vs {1}   <color=#9EA8B8>{2} · 种子 {3}</color>" },
            { "replay.hud.hint", "Space 暂停 · Tab 切人 · F 附着/自由飞 · 鼠标自由环视(右键复位) · 按住 Alt 点按钮/进度条 · W/S 飞行 · Q/E 升降 · 滚轮视距 · H 隐藏 · Esc 退出" },
            { "replay.hud.play", "播放" },
            { "replay.hud.pause", "暂停" },
            { "replay.hud.focus_init", "切人 Tab" },
            { "replay.hud.focus_follow", "跟随: {0}" },
            { "replay.hud.attach_on", "附着中 F" },
            { "replay.hud.attach_off", "自由飞 F" },
            { "replay.hud.world_all", "放置物: 双方" },
            { "replay.hud.world_focus", "放置物: 跟随者" },
            { "replay.hud.hide", "隐藏 H" },
            { "replay.hud.hidden_hint", "PCSR 回放控制条已隐藏 · 按 H 重新显示" },
            { "replay.hud.exit", "退出回放" },
            { "replay.hud.focus_view", "当前视角: {0}{1}" },
            { "replay.hud.view_duration", " (时长 {0})" },
            { "replay.hud.free_look_suffix", " · 自由飞行视角" },
            { "replay.hud.summit_tag", " <color=#FFD166>[登顶]</color>" },
            // 回放库窗口、标签页与顶部工具按钮
            { "replay.lib.window_title", "PCSR 对局回放库" },
            { "replay.lib.window_subtitle", "双人幽灵 · 第一人称回放" },
            { "replay.lib.tab_server_full", "全服公开回放" },
            { "replay.lib.tab_server", "全服" },
            { "replay.lib.tab_local", "本地回放" },
            { "replay.lib.tab_local_count", "我的本地回放 ({0})" },
            { "replay.lib.refresh", "刷新列表" },
            { "replay.lib.help", "使用说明" },
            { "replay.lib.search", "搜索" },
            { "replay.lib.get_play", "下载并观看" },
            { "replay.lib.upload_btn", "补传我的录像" },
            { "replay.lib.upload_btn_count", "补传录像 ({0})" },
            // 导入导出卡片、列表表头与输入框占位
            { "replay.lib.box_server", "在线搜索与编号下载" },
            { "replay.lib.box_import", "本地导入与导出分享" },
            { "replay.lib.import_file", "导入文件" },
            { "replay.lib.import_batch", "批量导入 import 目录" },
            { "replay.lib.open_import", "打开导入目录" },
            { "replay.lib.open_export", "打开导出目录" },
            { "replay.lib.import_tip", "支持导入好友发来的 .pcrep 单轨或双轨包（导入后自动加入收藏保护）" },
            { "replay.lib.col_main", "对局双方 / 视角与用时信息" },
            { "replay.lib.col_actions", "操作" },
            { "replay.lib.ph_search", "输入房号 (如 T8ZJ8X) / 昵称 / SteamID 搜索…" },
            { "replay.lib.room_tag", "<color=#3B82F6>[房间 {0}]</color>   " },
            { "replay.lib.search_room_hint", "已按房号 {0} 搜索全服回放" },
            { "replay.lib.search_local_hint", "本地回放已按「{0}」筛选（{1} 场）" },
            { "replay.lib.empty_local_filter", "本地没有符合该房号/编号筛选的回放" },
            { "replay.lib.ph_local_filter", "本地筛选：房号 / 房号|种子 / 玩家昵称…" },
            { "replay.lib.ph_matchkey", "粘贴回放编号：房号|种子 (例 ABC123|12345)" },
            { "replay.lib.ph_filepath", "粘贴 .pcrep 文件完整路径 (例如 D:\\Replays\\abc.pcrep)…" },
            // 在线列表与本地库加载/空态/汇总
            { "replay.lib.loading_server", "正在从服务器获取全服回放列表..." },
            { "replay.lib.load_fail", "获取全服回放列表失败：{0}" },
            { "replay.lib.loaded_empty", "全服回放列表加载完成，暂无符合条件的公开回放" },
            { "replay.lib.loaded_count", "已加载 {0} 场全服公开回放" },
            { "replay.lib.empty_server", "没有找到符合条件的全服回放" },
            { "replay.lib.empty_local", "本地还没有回放" },
            { "replay.lib.empty_server_sub", "可以按玩家名/SteamID 搜索，或在下方粘贴回放编号直接下载\n打完对局后，上传完成的回放会自动收录到这里" },
            { "replay.lib.empty_local_sub", "打完排位赛会自动录制保存在这里\n也可以在上方「导入与导出分享」卡片中导入好友发来的 .pcrep 文件" },
            { "replay.lib.summary_server", "共 {0} 场公开回放" },
            { "replay.lib.summary_local", "本地 {0} 场  ·  待上传 {1} 条" },
            // 回放条目副信息与操作按钮
            { "replay.lib.sub_full_2p", "双人完整回放" },
            { "replay.lib.sub_pov_only", "仅 {0} 人视角" },
            { "replay.lib.solo_pov_title", "{0}（单人视角）" },
            { "replay.lib.sub_remote", "{0}  ·  种子 {1}  ·  {2}  ·  用时 {3}  ·  {4}" },
            { "replay.lib.downloads", "下载 {0} 次" },
            { "replay.lib.sub_local", "{0}  ·  种子 {1}  ·  {2} 人视角{3}  ·  {4}  ·  {5}" },
            { "replay.lib.sub_own_tag", "  ·  本机录制" },
            { "replay.lib.btn_watch", "观看" },
            { "replay.lib.btn_play_local", "直接观看" },
            { "replay.lib.btn_update_watch", "补齐观看" },
            { "replay.lib.btn_cached", "已下载" },
            { "replay.lib.btn_get_2nd", "补双轨" },
            { "replay.lib.btn_download_only", "仅下载" },
            { "replay.lib.btn_favorite", "收藏" },
            { "replay.lib.btn_favorited", "已收藏" },
            { "replay.lib.btn_export", "导出" },
            { "replay.lib.btn_delete", "删除" },
            // 收藏、导出、删除、下载与导入反馈
            { "replay.lib.fav_added", "已加入收藏，不会被自动清理" },
            { "replay.lib.fav_removed", "已取消收藏" },
            { "replay.lib.exported", "已导出回放包：{0}" },
            { "replay.lib.confirm_delete", "确定要从本地删除这场回放吗？\n{0} ({1})" },
            { "replay.lib.deleted", "已删除本地回放 {0}" },
            { "replay.lib.corrupted", "本地回放文件读取失败或已损坏，请尝试删除后重新下载。" },
            { "replay.lib.launch_fail_title", "无法开始回放" },
            { "replay.lib.empty_key", "回放编号为空" },
            { "replay.lib.downloading", "正在下载回放 {0} ..." },
            { "replay.lib.download_fail", "下载失败：{0}" },
            { "replay.lib.pkg_unreadable", "下载后的回放包读取失败" },
            { "replay.lib.saved_local", "已下载到本地回放库：{0}" },
            { "replay.lib.invalid_key", "请输入有效的「房号|种子」编号（可在网站战报详情页点击「复制回放编号」获取）。" },
            { "replay.lib.file_not_found", "找不到该文件：{0}" },
            { "replay.lib.imported_ok", "导入成功并已加入收藏保护：{0}" },
            { "replay.lib.import_fail", "导入失败：{0}" },
            { "replay.lib.import_batch_ok", "成功导入 {0} 个回放文件！" },
            { "replay.lib.import_empty", "import 目录里还没有 .pcrep 文件，已为你打开该目录。" },
            { "replay.lib.upload_pump", "已触发补传队列，当前待上传 {0} 条半轨。" },
            // 回放库使用说明
            { "replay.lib.help_title", "回放库使用说明" },
            { "replay.lib.help_msg", "【观看操作】\nSpace 暂停/继续   ·   Tab 切换跟随的选手   ·   F 附着视角 / 自由飞行切换   ·   H 隐藏/显示控制条\n滚轮推拉 0~80m 视距（0 视距即第一人称）   ·   鼠标自由转动视角   ·   右键单击复位到选手朝向   ·   ←/→ 快退快进 5 秒   ·   Esc 退出回放\n自由飞行：W/S 沿视线方向移动（抬头按 W 即上升）   ·   Q/E 或 Ctrl 升降\n\n【怎么拿到双人完整回放】\n每场排位由两名玩家各自录制并上传半轨，服务器会自动按「房号|种子」配对。若只显示 1 人视角，说明另一人尚未上传，稍后再下载补齐即可。本地只存了半轨时点击「补齐观看」或「补双轨」即可合并第二人视角。\n\n【回放文件分享】\n「导出」会在本地库 export 目录生成 .pcrep 文件，直接发给好友，好友在上方输入路径导入或丢进 import 目录批量导入即可离线观看。" },
            // 回放启动、地图集校验与退出确认错误
            { "replay.err.empty_pkg", "回放包为空或不含有效轨道" },
            { "replay.err.file_launch", "从文件启动回放失败: {0}" },
            { "replay.err.merged_empty", "合并后无有效回放轨道" },
            { "replay.err.mapset_mismatch", "该回放地图集与当前游戏版本不一致 (跨版本地图槽位已变化)，为保证轨迹对齐已停止加载。" },
            { "replay.err.slot_refused", "地图槽位校验拒绝回放: {0}" },
            { "replay.err.no_main_menu", "未找到主菜单场景实例，无法启动离线回放地图" },
            { "replay.err.map_timeout", "回放地图加载超时" },
            { "replay.err.confirm_exit", "确定要退出当前回放吗？" },
            { "replay.err.download_http", "下载失败 (HTTP {0}): {1}" },
            { "replay.err.http_status", "下载失败: HTTP {0}" },
            { "replay.err.not_found", "服务器暂未收录该回放（可能尚未上传或已过保留期）" },
            { "replay.er.summit", "登顶完赛" },
            { "replay.er.died", "选手死亡" },
            { "replay.er.forfeit", "选手投降" },
            { "replay.er.left", "选手退出" },
            { "replay.er.dc", "掉线判负" },
            { "replay.er.timeout", "超时结束" },
            { "replay.er.void", "本局作废" },
            { "replay.er.unknown", "非登顶结束" },
            { "replay.err.pkg_parse", "回放包解析失败: {0}" },
            { "replay.err.list_parse", "列表解析失败: {0}" },

            // ==================== 14. PCSR 手册（Handbook） ====================
            // 窗口框架 → Tab1 快速开始 → Tab2 赛制与规则 → Tab3 模组设置（handbook.set.* 非开发者项全部集中于此） → Tab4 关于 PCSR
            // 窗口标题、页签与底部云端/版本状态栏
            { "handbook.window.title", "PCSR 手册" },
            { "handbook.tab.quick", "快速开始" },
            { "handbook.tab.rules", "赛制与规则" },
            { "handbook.tab.settings", "模组设置" },
            { "handbook.tab.about", "关于 PCSR" },
            { "handbook.footer.cloud.online", "云端已连接" },
            { "handbook.footer.cloud.unconfigured", "云端未配置" },
            { "handbook.footer.cloud.outdated", "有新版本可用" },
            { "handbook.footer.cloud.blocked", "需要更新模组" },
            { "handbook.footer.cloud.unknown", "云端状态未知" },
            { "handbook.footer.version", "PeakCSR v{0}" },
            { "handbook.footer.env", "游戏 {0} · 地图集 {1}" },
            { "handbook.footer.env.unknown", "游戏 -- · 地图集 --" },
            // ---- Tab 1 快速开始 ----
            { "handbook.quick.step1", "1. 打开排位中心\n点击主菜单右侧路牌柱顶部的「PCSR 1v1」木牌，或随时按下快捷键 F10 即可打开/收起排位中心。" },
            { "handbook.quick.step2", "2. 挑选赛制与开始匹配\n在左上角「赛制与房间」中选择模式（全山标准 / 高难天阶 / 单群系冲刺）与天阶难度，可按需勾选玩法，确认开启「● 计分赛」后，点击右上角「开始匹配 PCSR 1v1 排位」即可自动搜房或建房。" },
            { "handbook.quick.step3", "3. 边练边排，告别干等\n等待对手太无聊？将计分开关切换为「○ 练习模式(不计分)」，点击旁边的开始练习即可进入离线单人跑图！在你练习期间，后台会自动帮你盯紧排位大厅——一旦发现匹配对手，屏幕将倒计时 3 秒并自动带你切回线上完成握手开赛，并恢复计分赛设定。" },
            { "handbook.quick.step4", "4. 好友切磋与赛中换图\n• 好友约战：可点击「创建私密房」生成专属房间码发给好友，或输入房间码点击「加入房间」（私密房默认不计分，放心切磋）。\n• 投票换图：在跑图途中按 F10 打开面板点击「发起投票换图」，对方在 30 秒内同意后，本局作废不计分，3 秒后双方回到主菜单并沿用当前赛制重新匹配（优先撞回原对手）。投票与重开期间不能改赛制、取消匹配或投降。" },
            { "handbook.quick.step5", "5. 个人档案与常用热键\n• 点击标题栏「我的档案」可设置 PCSR 专属昵称、国籍旗帜、最爱/最讨厌群系，并查看全赛段 PB 与全山理论极限时间（BPT）。\n• 常用热键：F10 开关排位面板 ｜ Esc 关闭当前弹窗 ｜ Y 打开/收起聊天输入框（打字时按 Tab 切换频道）。" },
            { "handbook.quick.step6", "6. 聊天室、收件箱与全服播报\n• 左下角聊天消息在主菜单也会常显：按 Y 打开输入框后顶部会出现「全服 / 房间」胶囊按钮。全服频道能和所有在线玩家聊天，房间频道只限同房选手交流。\n• 标题栏「收件箱」会收到官方公告与更新通知，支持 Markdown 图文排版查看。" },
            // ---- Tab 2 赛制与规则 ----
            { "handbook.rules.modes.title", "一、三大核心赛制、玩法维度与难度倍率" },
            { "handbook.rules.modes.body", "• 全山标准：从海岸一路攀登至顶峰的完整速通对抗。支持菜鸟新人与标准顶峰难度。\n• 高难天阶：在天阶 1 到天阶 8 的严苛词条下挑战全山登顶！难度越高 ELO 结算倍率越高，获胜保底分同步提升。\n• 单群系冲刺：随机抽取单个群系赛段进行短途爆发冲刺，节奏极快，结算倍率按路线计算：路线 1（海岸）0.16x、路线 2（雨林/森蕈）0.20x、路线 3（雪山/方山）0.26x、路线 4（火山/雾沼）0.40x。\n  小提示：天阶 8 的冲刺局不会抽到火山/熔炉/雾沼/城塞，因为该路线没有出口篝火、而顶峰在天阶 8 必须走天底；天阶 4~7 若抽到该路线，顶峰会保底生成一支信号棒供收尾完赛。\n• 玩法维度 · 纯体术：禁止开启任何行李箱与雕像，只能依靠场景自然刷新出来的物品（如踏板菇、魔豆）与个人操作登顶；宝石护符只可拾取、不可激活能力，但允许放入雕像换取信物。纯体术与标准玩法独立匹配、独立统计 PB，ELO 基础分倍率 ×1.20。" },
            { "handbook.rules.mult.col1", "难度" },
            { "handbook.rules.mult.col2", "ELO 倍率" },
            { "handbook.rules.mult.sprint_r1", "单群系冲刺 · 路线 1（海岸）" },
            { "handbook.rules.mult.sprint_r2", "单群系冲刺 · 路线 2（雨林/森蕈）" },
            { "handbook.rules.mult.sprint_r3", "单群系冲刺 · 路线 3（雪山/方山）" },
            { "handbook.rules.mult.sprint_r4", "单群系冲刺 · 路线 4（火山/雾沼）" },
            { "handbook.rules.mult.sprint_remap", "单群系冲刺天阶映射：天阶 4 按天阶 3 倍率（1.18x）结算，天阶 8 按天阶 7 倍率（1.60x）结算，其他赛制不受影响。" },
            { "handbook.rules.fair.title", "二、核心对局法则（盲打 + 一命胜负）" },
            { "handbook.rules.fair.body", "• 盲打与隐私保护：结算前全程隐藏地图编号、群系名称与种子；跑图期间隐藏对手的 3D 幽灵模型与物品栏，杜绝背板与跟跑。\n• 一命通关：排位全程禁止复活！对手阵亡、点击投降或按 Esc 主动退回主菜单，你将立即获胜；若双方登顶时间差在 16ms（一帧采样分辨力）以内，则判为同时登顶平局，本局作废不扣分。\n• 60 秒开局保护：换图投票、平局投票、投降与 ESC 退出统一在开赛满 60 秒后解锁，防止开局秒投/秒退。\n• 断线处理：赛中遇网络波动掉线会开启 30 秒重连观察窗；若掉线方进度落后超过 20%，按判负结算（胜方正常加分、败方正常扣分），其余情况仍按作废处理。" },
            { "handbook.rules.elo.title", "三、零和 ELO、进度补偿与段位体系" },
            { "handbook.rules.elo.body", "• 原版分数继承：首次游玩 PCSR 时，会根据你原版 PEAK RANKED 的历史 ELO 自动软折算初始种子分（但限制在 850 ~ 1500 分），前 10 局为定级赛，分数波动会更大。\n• 攀爬进度补偿：不止看输赢！胜方登顶时领先对手越远加分越多，进度差达 25% 即满（全山 +6 分、单群系 +2 分）；败方只要爬升超过 30% 即可按完成度与高度差享受惜败减免！" },
            { "handbook.rules.tiers.caption", "六大段位（含三级小段细分）：" },
            { "handbook.rules.tiers.col1", "段位" },
            { "handbook.rules.tiers.col2", "分数门槛" },
            { "handbook.rules.tiers.col3", "小段细分" },
            { "handbook.rules.tiers.range", "{0} - {1}" },
            { "handbook.rules.tiers.top", "{0}+" },
            { "handbook.rules.tiers.nodiv", "不细分" },
            { "handbook.rules.tiers.div", "I {0}+ / II {1}+ / III {2}+" },
            { "handbook.rules.record.title", "四、全维度 PB 台账与赛后分段对比" },
            { "handbook.rules.record.body", "• 全维度 PB 记录：自动追踪全山标准、天阶 7 / 天阶 8 PB、单群系冲刺，以及全山途中每一段的净用时；标准玩法与纯体术各有一套独立台账，可在档案卡按玩法切换查看，支持最佳与平均切换展示，全部精确到毫秒并记录达成日期。破纪录时还有横幅提醒。全服速通榜平均视图需至少 10 次有效样本才可上榜。\n• 最佳时间推算：把你的历史最佳赛段 PB 按山体分层组合，算出理论上的全山极限时间（BPT）和当前最优路线。\n• 赛后分段对比：胜负落定后立刻弹出战报，逐赛段并列双方单段用时、累计用时与差值。配合进度条动画与 ELO 数字滚动，一眼看清这局是怎么赢、又输在了哪里。" },
            { "handbook.rules.anti.title", "五、公平竞赛与防刷分机制" },
            { "handbook.rules.anti.body", "• 防刷分保护：20 分钟内（按本局开赛时刻往前统计已结算对局）与同一对手交手第 3 局积分权重减半，第 4 局起不结算 ELO；双方分差超过 650 分时权重同样减半。\n• 恶性漏洞封堵：排位局已针对破坏速通平衡的恶性物理漏洞实施了拦截，触发漏洞并获胜将作废本局并记入云端处罚台账；触发漏洞但未获胜仅记录证据上报，本局按正常胜负计分。\n• 行为惩罚：开局 120 秒内因投降/主动退出/掉线判负结束比赛，或短时间内反复发起换图/平局投票，会被计入行为检测。未标记账号在 2 小时窗口内第 2 次警告、第 3 次标记并施加 30 分钟匹配冷却；已标记账号每轮第 1 次警告、第 2 次冷却，冷却阶梯为 6 小时/24 小时/3 天/7 天/14 天。相关提示可在收件箱查看。" },
            { "handbook.rules.social.title", "六、全服聊天室、官方通告与高光播报" },
            { "handbook.rules.social.body", "• 双频道聊天室：按 Y 打字时按 Tab 或点上方胶囊切换「全服 / 房间」。全服频道连接 PCSR 公共聊天服务，断网时也可本地打字回显；打字态聊天记录支持向上滚动翻看最多 200 条。\n• 官方通告：云端重要通知可在收件箱查看；紧急维护与更新通知还会弹出顶部横幅并播放提示音。\n• 全服高光播报：在「全服」频道可看到社区玩家的极限绝杀（完赛差距 ≤ 2.5 秒）、全山标准/纯体术全山/天阶 7/天阶 8 的个人 PB 突破、上述项目及全部赛段的全服 Top1 刷新、晋升登山家或夏尔巴的喜讯，以及公平竞技公示。\n• 隐私与自由开关：高光只在公开计分局结算完成后触发，绝不包含种子或地图序号。可在「模组设置 → 全服聊天室」随时开关聊天、提示音、高光显示或关闭分享你的高光（处罚公示仍可在全服广播）。" },
            // ---- Tab 3 模组设置：常规 / 云端接入点 / 高级诊断 ----
            { "handbook.set.sec.regular", "常规" },
            { "handbook.set.sec.cloud", "云端接入点" },
            { "handbook.set.sec.advanced", "高级 · 诊断" },
            { "handbook.set.sec.advanced.hint", "以下选项仅用于排查问题，正常游玩建议保持默认。" },
            { "handbook.set.lang.title", "界面语言" },
            { "handbook.set.lang.desc", "启动游戏时默认使用的界面语言。游戏内也可随时在这里切换，选择后立即生效。" },
            { "handbook.set.lang.on", "简体中文" },
            { "handbook.set.lang.off", "English" },
            { "handbook.set.menukey.title", "排位中心快捷键" },
            { "handbook.set.menukey.desc", "按下此键开关 PCSR 排位中心，默认为 F10。" },
            { "handbook.set.sfx.title", "启用 PCSR 音效" },
            { "handbook.set.sfx.desc", "倒计时、胜负、投票、PB 突破、通告横幅与按钮点击音效的总开关。" },
            { "handbook.set.vol.title", "音效音量" },
            { "handbook.set.vol.desc", "PCSR 音效的音量系数，与游戏本体音效滑条相乘。" },
            { "handbook.set.streamer.title", "主播模式" },
            { "handbook.set.streamer.desc", "游戏内 HUD 里对手的 ID 一律替换成随机化名。只影响本地显示，不改战绩与上报。" },
            { "handbook.set.toggle.on", "开启" },
            { "handbook.set.toggle.off", "关闭" },
            { "handbook.set.key.capture", "请按键…" },
            // 云端接入点
            { "handbook.set.endpoint.title", "接入点" },
            { "handbook.set.endpoint.desc", "决定模组网络请求走哪个后端。改完立即生效，不用重启游戏或模组。" },
            { "handbook.set.endpoint.auto", "自动（推荐）" },
            { "handbook.set.endpoint.direct", "直连 Cloudflare" },
            { "handbook.set.endpoint.legacy", "旧版自建隧道" },
            { "handbook.set.endpoint.note", "仅影响 PCSR 天梯云端（排行榜、档案、结算上报），不影响房间连接。自动（推荐）= 优先官方优先中转（国内可直连），不可达时切 Cloudflare 官方直连。直连 Cloudflare = 需自备代理。旧版自建隧道 = 早期备用节点，已不保证可用。" },
            // 高级诊断日志窗口（整组保留条件编译）
#if PCSR_DEV
            { "handbook.set.logopen.title", "启动时打开实时日志窗口" },
            { "handbook.set.logopen.desc", "启动游戏时额外拉起一个跟随 BepInEx 日志的终端窗口。" },
            { "handbook.set.logfilter.title", "日志窗口仅显示 PCSR 日志" },
            { "handbook.set.logfilter.desc", "只保留含 [PeakCSR] 的行，便于快速定位问题。" },
            { "handbook.set.logkey.title", "日志窗口快捷键" },
            { "handbook.set.logkey.desc", "需同时按住 Ctrl，即 Ctrl + 该键。默认为 F9。" },
#endif
            // ---- Tab 3 模组设置：全服聊天室 ----
            { "handbook.set.sec.chatroom", "全服聊天室" },
            { "handbook.set.chatroom.hint", "主菜单聊天消息已自动开启常显。按 Y 打开聊天输入框后，可按 Tab 或点击聊天框上方的「全服 / 房间」胶囊切换频道；房间频道仅在处于房间时可用。" },
            { "handbook.set.gchat.title", "全服大厅聊天室" },
            { "handbook.set.gchat.desc", "连接全服公共聊天频道，可与主菜单或其他对局中的 PCSR 玩家实时聊天。" },
            { "handbook.set.gsfx.title", "大厅聊天提示音" },
            { "handbook.set.gsfx.desc", "开启后：大厅他人发言和全服高光播报会播放提示音。仍受上方音效总开关约束。" },
            { "handbook.set.ghl.title", "显示全服高光播报" },
            { "handbook.set.ghl.desc", "在全服频道显示极限绝杀、PB、全服 Top1、段位晋升，以及公平竞技公示。" },
            { "handbook.set.sharehl.title", "向全服分享我的高光" },
            { "handbook.set.sharehl.desc", "允许将我打出的上述高光结果广播到全服。关闭后仅观看别人的播报。" },
            // ---- Tab 3 模组设置：观战与回放 ----
            { "handbook.set.sec.spectator", "观战设置" },
            { "handbook.set.spectator.hint", "观战状态下滚动鼠标滚轮可推拉视距；Tab 切换选手，F 切换附着/自由飞行。以下选项均在运行时实时读取、修改后立即生效。" },
            { "handbook.set.spec.world.title", "同步场景物品与改造" },
            { "handbook.set.spec.world.desc", "在观战世界中原样还原选手放置/投掷的物品。关闭后仅保留基础人物与手持显示。" },
            { "handbook.set.spec.showall.title", "同时显示全部选手的放置物" },
            { "handbook.set.spec.showall.desc", "关闭时世界内只显示当前跟随选手放置的物品和已开的箱子；开启后同时显示两名选手的放置物并轻微混色区分（箱子开盖始终跟随当前选手）。" },
            { "handbook.set.spec.numb.title", "同步麻木状态屏蔽" },
            { "handbook.set.spec.numb.desc", "被跟随选手处于麻木状态时，隐藏左下原生体力条并显示蘑菇幻觉效果；退出观战或关闭开关会立即恢复体力条。" },
            { "handbook.set.spec.blind.title", "同步致盲白光效果" },
            { "handbook.set.spec.blind.desc", "被跟随选手被致盲时，在附着第一人称视角显示白光致盲遮罩（默认关闭；开启后仍会自动受游戏光敏保护设置减弱）。" },
            { "handbook.set.spec.dist.title", "默认附着视距" },
            { "handbook.set.spec.dist.desc", "进入观战、Tab 切换选手或按 F 切回附着时的默认视距：0 为第一视角（默认），9 为常规跟随距离。" },
            { "handbook.set.spec.fp.title", "零视距时使用第一人称朝向" },
            { "handbook.set.spec.fp.desc", "开启后：观战视距滚到 0 时，相机朝向自动同步被观战选手的实时视角朝向，并屏蔽鼠标转向；拉远视距后恢复鼠标自由朝向。默认开启。" },
            { "handbook.set.spec.itemop.title", "第一视角手持道具透明度" },
            { "handbook.set.spec.itemop.desc", "观战被跟随选手时，其手中道具的不透明度，使用道具原始材质绘制。" },
            { "handbook.set.spec.hud.title", "同步原生 HUD" },
            { "handbook.set.spec.hud.desc", "开启后：观战时游戏原生体力条、额外体力条、异常状态图标与底部道具栏/背包栏实时同步当前跟随的选手。仅同步到附着跟随状态，自由飞行时不干扰。" },
            { "handbook.set.spec.hudsfx.title", "观战 HUD 低体力音效" },
            { "handbook.set.spec.hudsfx.desc", "同步原生 HUD 时，若被观战选手体力耗尽触发低体力提示音，本机也跟着播放，增强代入感。关闭后观战 HUD 静音。" },
            { "handbook.set.spec.noui.title", "无 UI 模式（纯净画面）" },
            { "handbook.set.spec.noui.desc", "默认关闭。开启后，在实时观战与回放期间隐藏左下角游戏原生状态条和右下角道具栏/背包，适合录制或纯净欣赏攀爬画面。" },
            { "handbook.set.spec.nouitop.title", "无 UI 时同时隐藏计时卡与状态同步" },
            { "handbook.set.spec.nouitop.desc", "默认开启。仅在「无 UI 模式」开启时生效：同时屏蔽左上角计时卡和右上角状态同步面板；关闭此项可只隐藏原生状态条与道具栏，保留计时与状态信息。" },
            { "handbook.set.replay.defog.title", "回放去雾" },
            { "handbook.set.replay.defog.desc", "默认开启。回放期间持续清除遮挡远景的浓雾与远山幻影；关闭后保留地图原生雾效，并同步跟随选手所在群系与开营火后的去雾状态。" },
            // ---- Tab 4 关于 PCSR ----
            { "handbook.about.why.title", "为什么诞生了 PeakCSR？" },
            { "handbook.about.why.body", "原版 PEAK RANKED 为《PEAK》带来了极佳的计时与联机框架，但它的排位模式（Ghost Duel）只是异步挑战历史幽灵录像，而真正支持同屏对抗的实时赛（Live Race）却是不计分的娱乐房。\n受 MCSR（Minecraft Speedrunning Ranked）启发，PeakCSR 将同种子实时 1v1 同步竞速 + 一命通关博弈 + 零和 ELO 全服天梯深度结合，只为还原最纯粹、最心跳加速的速通竞技体验！" },
            { "handbook.about.data.title", "数据安全与游玩建议" },
            { "handbook.about.data.body", "• 离线容错不丢分：所有赛后战报与个人最佳纪录均具备本地归档与待补传队列。即使结算瞬间遇到网络波动，恢复连接后也会在后台自动补传同步。\n• 结算多重核验：结算结合双端签名共识、败方自证与 PCSR 自有服务器房态交叉验证；胜负未通过服务器核验或双端共识的争议局将作废（双方不扣分），不会仅凭单方自报判胜。\n• 网络环境建议：天梯云端默认走官方优先中转，国内无需自备代理；PCSR 排位房走自有房间服务器，原版 RANKED 榜单/普通娱乐房直连官方，两者互不挤占。" },
            { "handbook.about.credit.title", "制作、依赖与致谢" },
            { "handbook.about.credit.body", "• 模组开发：DBJD-CR\n• 特别致谢：感谢 @芜狐huly 为模组反馈并测试出了大量 Bug，没有这些反馈就没有现在的稳定性。\n• 感谢 @ThomasAusHH 开发的 PEAK RANKED 提供极其出色的底层 Live Race 联机同步与原生 UI 基础设施；感谢 MCSR（Minecraft Speedrunning Ranked）社区带来的赛制灵感。\n• 运行依赖：BepInEx 5.4.75301（LGPL-2.1）｜ Harmony / HarmonyX（MIT）｜ Newtonsoft.Json（MIT）｜ PEAK RANKED 1.6.0（Live Race 联机服务与原生 UI 组件）。\n• 第三方素材：国旗图标来自 Twemoji（CC-BY 4.0）；音效取自《Minecraft（Java 版）》（© Mojang/Microsoft）；网站字体 Darumadrop One（SIL OFL 1.1）；网站道具与状态图标、原版道具 prefab 名单与机制冷知识文本整理自《PEAK》游戏本体（© Landfall）。以上第三方素材均不随本项目的 AGPL-3.0 开源协议授权。\n• 开源协议：GNU AGPL-3.0。本模组完全免费，请勿重新打包或出售，也请勿将本模组或其素材用于任何商业用途。" },
            { "handbook.about.portal.title", "社区、门户与反馈" },
            { "handbook.about.portal.body", "问题、建议与 Bug 反馈都欢迎，GitHub 提 Issue 或加 QQ 群都可以；反作弊细则见仓库 docs/PCSR_ANTI_CHEAT.md。\n以下链接点击后可直接用系统浏览器打开；若无法唤起浏览器，请点旁边的复制再手动粘贴。" },
            { "handbook.about.portal.site", "打开 PeakCSR 天梯网站门户" },
            { "handbook.about.portal.github", "打开 GitHub 仓库" },
            { "handbook.about.portal.afdian", "打开爱发电主页" },
            { "handbook.about.portal.qq", "复制 QQ 群号" },
            { "handbook.about.portal.qq_hint", "QQ 交流群：2158085874" },
            { "handbook.about.portal.qq_qr", "扫描下方二维码可直接加入 PCSR 交流群：" },
            { "handbook.about.sponsor.title", "赞助支持" },
            { "handbook.about.sponsor.body", "PeakCSR 是完全免费的开源项目，不做任何付费解锁，也不会因为停止赞助而减少功能。\n如果这个模组给你带来了更好的游戏竞速体验，欢迎通过下方渠道请作者喝杯奶茶——捐款纯属自愿，不影响任何游戏内容。" },
            { "handbook.about.sponsor.afdian", "爱发电（推荐，可留言）" },
            { "handbook.about.sponsor.wechat", "微信支付收款码（扫码即可，金额随意）" },
            { "handbook.about.sponsor.missing", "（二维码资源缺失）" },
            { "handbook.about.notice.title", "免责声明" },
            { "handbook.about.notice.affiliation", "PeakCSR 是一个独立的附加模组，与 ThomasAusHH（《PEAK RANKED》作者）及 Landfall 均无隶属或背书关系。底层 Live Race（实时竞速）基础设施的全部功劳归 ThomasAusHH 所有。" },
            { "handbook.about.notice.sfx", "本模组中所有倒计时、对局事件及界面音效均取自《Minecraft（Java 版）》，版权归 Mojang Synergies AB / Microsoft 所有。\n这些音效在本免费、非商业的同人作品中使用，其权利仍归原权利人所有。本模组仅将其原样打包用于模组内播放，不主张任何所有权。\n如您是权利人且对此有疑问，请提交 Issue 或直接联系我，我会尽快处理。" },
            { "handbook.about.notice.credits", "查看完整第三方资源声明文档" },

            // ==================== 15. 开发者面板与调试预览 ====================
            // 开发者解锁区、PB 条/行为条/高优通告预览入口（对应预览内容见 06/07/10/11 业务区）
            { "handbook.set.sec.dev", "开发者设置" },
            { "handbook.set.dev.hint", "输入开发者密码可解锁调试区域。" },
            { "handbook.set.dev.pass", "开发者密码" },
            { "handbook.set.dev.pass.desc", "解锁后本次会话内保持有效，重开游戏需重新输入。" },
            { "handbook.set.dev.submit", "解锁" },
            { "handbook.set.dev.ok", "已解锁开发者功能" },
            { "handbook.set.dev.bad", "密码不正确" },
            // PB 条预览（只读，不写台账）
            { "handbook.set.dev.preview", "PB 条预览（只读，不写台账）" },
            { "profile.pb.allpeak", "全山标准 PB" },
            { "handbook.set.dev.pb.ascent", "天阶 PB" },
            { "profile.pb.col_sprint", "冲刺 PB" },
            { "profile.pb.col_segment", "赛段 PB" },
            { "handbook.set.dev.pb.purebody_allpeak", "纯体术全山 PB" },
            { "handbook.set.dev.pb.purebody_ascent", "纯体术天阶 PB" },
            { "handbook.set.dev.pb.purebody_segment", "纯体术赛段 PB" },
            // 行为条预览
            { "handbook.set.dev.behavior.group", "行为条与全服通告预览" },
            { "handbook.set.dev.behavior.warn", "行为条：警告" },
            { "handbook.set.dev.behavior.cool", "行为条：冷却" },
            { "handbook.set.dev.behavior.marked_warn", "行为条：标记后警告(6小时)" },
            { "handbook.set.dev.behavior.marked_cool", "行为条：标记后冷却(24小时)" },
            { "handbook.set.dev.behavior.malicious", "行为条：恶意拔线(3天)" },
            // 高优通告横幅预览按钮
            { "handbook.set.dev.broadcast", "高优通告横幅预览" }
        };

        private static readonly Dictionary<string, string> EnStrings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // ==================== 01. 通用基础、枚举常量与共享短标签 ====================
            // 品牌名、通用词、错误与时长单位、段位、天阶难度、赛制、玩法维度与宝石类型
            { "app.brand", "PeakCSR" },
            { "common.anonymous", "Anonymous" },
            { "common.copy", "Copy" },
            { "error.timeout", "Request timed out" },
            { "error.join_failed", "Failed to join room" },
            { "error.connection_lost", "Connection lost" },
            { "duration.minutes", "{0} min" },
            { "duration.hours", "{0} h" },
            { "duration.days", "{0} d" },
            // 六段位全称与短名
            { "tier.sherpa", "SHERPA" },
            { "tier.alpinist", "ALPINIST" },
            { "tier.climber", "CLIMBER" },
            { "tier.hiker", "HIKER" },
            { "tier.scout", "SCOUT" },
            { "tier.tenderfoot", "TENDERFOOT" },
            { "tier.short.sherpa", "SHERPA" },
            { "tier.short.alpinist", "ALPINIST" },
            { "tier.short.climber", "CLIMBER" },
            { "tier.short.hiker", "HIKER" },
            { "tier.short.scout", "SCOUT" },
            { "tier.short.tenderfoot", "TENDERFOOT" },
            // 天阶难度全称与短名
            { "ascent.name.tenderfoot", "Tenderfoot" },
            { "ascent.name.peak", "Standard Peak" },
            { "ascent.name.numbered", "Ascent {0}" },
            { "ascent.short.tenderfoot", "Tenderfoot" },
            { "ascent.short.peak", "Peak" },
            { "ascent.short.numbered", "Ascent {0}" },
            // 赛制全称（带难度参数）与列表短名（大厅行固定宽度不换行）
            { "format.standard.full", "Standard Full Peak ({0})" },
            { "format.hardcore.full", "Hardcore Peak ({0})" },
            { "format.sprint.full", "Biome Sprint ({0})" },
            { "format.short.standard", "Full Peak" },
            { "format.short.hardcore", "Hardcore" },
            { "format.short.sprint", "Sprint" },
            // 玩法维度（标准 / 纯体术）
            { "playstyle.standard", "Standard" },
            { "playstyle.purebody", "Pure Body" },
            { "playstyle.short.purebody", "Pure Body" },
            { "playstyle.full.purebody", "Pure Body · {0}" },
            // 宝石与种子类型
            { "seedtype.yellow", "Yellow" },
            { "seedtype.blue", "Blue" },
            { "seedtype.red", "Red" },
            { "seedtype.green", "Green" },
            { "seedtype.unknown", "Unknown" },
            { "seedtype.summary.item", "Biome {0} {1}" },

            // ==================== 02. 主菜单路牌与排位中心主窗口框架 ====================
            // 路牌、主窗口标题栏按钮、面板卡片标题、赛制标签、房间信息栏与云端同步提示
            { "sign.queuing", PcsrColors.Wrap(PcsrColors.Orange, "PCSR 1v1") + "  <size=80%>• QUEUING ({0})</size>" },
            { "sign.idle", PcsrColors.Wrap("{0}", "PCSR 1v1") + "  <size=82%>• {1} ELO</size>" },
            // 主窗口标题与标题栏功能入口按钮
            { "win.subtitle", "PCSR 1v1 Live Ranked Hub" },
            { "win.btn.profile", "My Profile" },
            { "win.btn.help", "PCSR Handbook" },
            { "win.btn.replays", "Replays" },
            { "win.btn.inbox", "Inbox" },
            // 通用确认弹窗按钮
            { "win.btn.ok", "Got it" },
            { "win.btn.confirm", "Confirm" },
            { "win.btn.cancel", "Cancel" },
            // 主面板五个卡片标题
            { "win.box.ruleset", "Ruleset & Room" },
            { "win.box.match", "Match State & Live Queue" },
            { "win.box.board", "Global Live Ladder" },
            { "win.box.queue", "Live Matchmaking" },
            { "win.box.history", "My Match History" },
            // 赛制与房间设置项标签、难度倍率与环境标签
            { "win.lbl.format", "Ruleset" },
            { "win.lbl.ascent", "Difficulty" },
            { "win.lbl.invite", "Friend Invite Code" },
            { "win.lbl.mult2", "ELO Mult {0}x" },
            { "win.lbl.env", "Env: ver {0} · mapset {1}" },
            // 好友私密房邀请与计分开关（面板邀请框）
            { "hud.invite.join", "Join Code" },
            { "hud.invite.host", "Create Private" },
            { "hud.invite.rated", "Rated" },
            { "hud.invite.unrated", "Unrated" },
            // 房间信息栏（含盲打遮蔽期专用：地图与种子整项不显示）
            { "win.room.none", "Not in a room   |   My Rank: " + PcsrColors.WrapNum("{0}", "{1}") + " ({2} ELO · WR {3}%)" },
            { "win.room.info", "Room: {0}   |   Map: #{1} ({2})   |   Diff: {3}   |   Seed: {4}" },
            { "win.room.blind", "Room: {0}   |   Diff: {1}" },
            // 云端天梯同步与战报核验提示
            { "cloud.unconfigured", "Cloud API URL not set (Using local signed ELO)" },
            { "cloud.loading", "Syncing global leaderboard..." },
            { "cloud.updated", "Global leaderboard synced ({0} players)" },
            { "cloud.pending", "Signed report sent, awaiting consensus / upstream verify..." },
            { "cloud.pending_queue", "[{0} match(es) awaiting cloud verify]" },
            { "cloud.unreachable", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Cloud ladder unreachable: this match's ELO is local-only and will be auto-resubmitted later.") },
            { "cloud.settled", "Cloud verified ({1})! New ELO: {0}" },
            { "cloud.voided", "Match voided. Cloud ELO unchanged: {0}" },
            { "cloud.voided_reason", "Match voided. Cloud ELO unchanged: {0} ({1})" },
            { "cloud.error", "Cloud notice: {0}" },

            // ==================== 03. 匹配、建房、握手校验与开赛流程状态 ====================
            // 按“搜房/建房 → 过滤非排位房 → 合并房间 → 赛制/版本/模组/规则校验 → 开赛握手 → 载图离房”生命周期排列
            // 初始就绪与通用报错
            { "status.ready", "Ready - pick a ruleset and queue up" },
            { "status.not_ready", "RaceService not ready, enter Main Menu first." },
            { "status.error", "Matchmaking error: {0}" },
            // 大厅浏览列表行标签（PCSR 房）
            { "browse.pcsr.rated", "RATED" },
            { "browse.pcsr.unrated", "UNRATED" },
            { "browse.pcsr.noghost", "No ghost" },
            { "browse.pcsr.custom", "Custom rules" },
            { "browse.pcsr.voice", "Voice" },
            // 搜房、邀请码加入与建房等待
            { "status.searching", "Searching [{0}] 1v1 lobbies... (Elapsed {1})" },
            { "status.found_joining", "Found PCSR 1v1 lobby [{0}], joining..." },
            { "status.joining_code", "Joining room [{0}] via invite code..." },
            { "status.code_empty", "Please enter a valid room invite code!" },
            { "status.creating", "Creating PCSR 1v1 room..." },
            { "status.creating_private", "Creating private 1v1 room (unrated)..." },
            { "status.waiting_opp", "Room [{0}] waiting for opponent (1/2) · {1}" },
            // 非 PCSR 房、幽灵房清理与房间锁定
            { "status.kick_vanilla", "Removed non-PeakCSR player [{0}]. Waiting for ranked opponent..." },
            { "status.host_not_pcsr", "The room host is not running PeakCSR (or this is not a ranked room). Left the room automatically; please queue again." },
            { "status.non_pcsr_room_skipped", "This is not a PeakCSR ranked room. Left the room automatically; please queue from the PeakCSR panel." },
            { "status.ghost_room_skipped", "That room is already in progress (likely a disconnected leftover). Left it automatically - please queue again." },
            { "status.room_config_locked", "This PeakCSR room is locked: auto-start/auto-end and map settings cannot be changed." },
            { "status.kick_disabled", "Removing players / banning is disabled inside PeakCSR ranked rooms. Leave the room to end the match." },
            // 双端各自建房合并与重搜
            { "status.converging", "Duplicate empty rooms detected, merging into [{0}]..." },
            { "chat.converge", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Both sides created a room, auto-merging into [{0}]...") },
            { "status.converge_failed_requeue", "Failed to converge rooms ({0}), returned to the matchmaking queue." },
            // 第三方闯入、赛制与玩法不一致
            { "chat.intruder_ignored", "[PCSR] A third party tried to join this match. Handshake ignored." },
            { "status.ruleset_mismatch", "Ruleset mismatch, left the room (host: {0} / local: {1})." },
            { "chat.playstyle.mismatch", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Playstyle settings mismatch - this match will not affect ELO.") },
            { "status.playstyle_mismatch", "Playstyle mismatch, left the room." },
            // 版本、协议、模组白名单与游戏环境拦截
            { "status.version_plugin_block", "Cannot start: mod versions differ (opponent: {0} / local: {1}). Update to the same version and requeue." },
            { "status.version_protocol_block", "Cannot start: wire protocol differs (opponent: {0} / local: {1}). The old client must be updated." },
            { "status.version_outdated_block", "Cannot connect: this mod is outdated. Please update to {0} or newer." },
            { "status.version_unknown_block", "Cannot start: opponent did not report a mod version, compatibility unconfirmed. Both sides must update to {0} and requeue." },
            { "status.version_below_min_block", "Cannot start: your mod version {1} is below the cloud minimum {0}. Please update and requeue." },
            { "status.mod_block", "Cannot queue: unallowed mods detected ({0}). Disable them and retry, or use a private room / practice mode (unrated)." },
            { "status.mod_opponent_block", "Cannot start: the opponent has unallowed mods ({0}). This match cannot be ranked; ask them to disable them and requeue." },
            { "status.env_mismatch", "Opponent lobby found but game content differs. Local ver {0} · mapset {1}." },
            // 计分设置不一致与自定义规则降级不计分
            { "chat.rated.mismatch", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Rated settings mismatch - this match will not affect ELO.") },
            { "chat.custom_rules.unrated", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] This room carries custom rules ({0}) - the match has been forced to unrated. It still plays out normally with a normal result, but neither side's ELO will change.") },
            { "chat.custom_rules.opp_dirty", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Opponent reports this room carries custom rules - the match has been forced to unrated. It still plays out normally, but neither side's ELO will change.") },
            { "status.custom_rules_unrated", "Room has custom rules - this match is unrated (result still shown)" },
            { "custom_rules.desc.custom", "Custom rules x{0}" },
            { "custom_rules.desc.revive", "Revive enabled" },
            { "custom_rules.opp_reported", "Opponent reported non-vanilla rules" },
            // 发起匹配前的场景/状态/网络阻断
            { "status.blocked_foreign_race", "You were still inside a vanilla live-race room. Left it and returned to the main menu - please queue again." },
            { "status.blocked_spectating", "You are spectating another match, so you cannot compete. Leave spectating first, then queue again." },
            { "status.blocked_in_match", "You already have a match in progress - cannot start another one." },
            { "status.blocked_foreign_scene", "You are still inside a vanilla map, so PeakCSR matchmaking cannot start. Leave the current run and return to the main menu, then queue again." },
            { "status.blocked_practicing", "Practice mode is active. Stop practice and restore the online connection before queueing." },
            { "status.restoring_online", "Restoring the online connection, please wait a moment before queueing." },
            { "status.blocked_offline", "Photon is in offline mode (not connected). Return to the main menu and reconnect before queueing." },
            { "status.start_blocked_outside_pcsr", "Cannot start: a PeakCSR match is in progress. Finish or cancel it first." },
            // 开赛条件校验、握手确认与倒计时
            { "status.start_needs_session", "Cannot start: no active PeakCSR session. Please queue from the PeakCSR panel instead of starting the room directly." },
            { "status.start_needs_opponent", "Cannot start: only 1 player in the room. Wait for an opponent to join." },
            { "status.verified_starting", "Opponent verified ({0} ELO)! Launching synchronized 1v1..." },
            { "status.matched_starting", "Matched vs {0} ({1} ELO)! Starting..." },
            { "status.start_countdown", "Both ready! Loading the map in {0}s...  vs {1}" },
            { "status.countdown", "Synchronized countdown: {0}s" },
            { "status.waiting_host_start", "Both ready, waiting for host to load the map..." },
            { "chat.start_countdown", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Both players ready. Loading the map in {0}s!") },
            { "chat.match.countdown", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Race starting in {0}...") },
            // 开赛网络重试与失败
            { "status.network_retrying", "Race start hit a network hiccup, auto-retrying in {0}s..." },
            { "status.start_retrying", "Race start did not take effect, re-handshaking and retrying ({0}/{1})..." },
            { "status.start_failed", "Race start failed repeatedly (network or room issue). Left the room - please queue again." },
            // 房间关闭、地图加载与离开房间
            { "status.closed", "Match closed." },
            { "status.loading_island", "Loading island & waiting for both runners to wake up..." },
            { "status.loading_stuck", "Still not in the map after {0}s, auto-retrying room join..." },
            { "status.leaving", "Leaving current room, please wait..." },

            // ==================== 04. 赛中对局 HUD、投票互动、胜负结算与断线作废 ====================
            // 面板对局状态、游戏内 HUD、再来一局、投降/换图/平局投票、赛中播报、胜负结果与重连观察窗
            // 主面板对局实时状态与游戏内 HUD 文本
            { "win.opponent.placeholder", "Waiting..." },
            { "hud.format.standard", "Full Peak" },
            { "hud.format.hardcore", "Hardcore Ascent" },
            { "hud.format.sprint", "Biome Sprint" },
            { "hud.status", "Status: {0}" },
            { "hud.opponent", "Opponent: {0} ({1} ELO · {3}) {2}" },
            { "hud.verified.ok", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR Verified]") },
            { "hud.verified.wait", PcsrColors.Wrap(PcsrColors.Warning, "[Handshaking...]") },
            { "hud.progress", "Climb Progress: You {0}%  vs  Rival {1}%  (" + PcsrColors.Wrap("{2}", "{3}{4}%") + ")   |   Win Rate: {5}%" },
            { "hud.vitals", "Rival Vitals: Health {0}%  |  Stamina {1}%  {2}" },
            { "hud.state.down", PcsrColors.Wrap(PcsrColors.DownRed, "[PASSED OUT]") },
            { "hud.state.climbing", "[Climbing]" },
            // 盲打遮蔽与主播模式化名
            { "hud.map.hidden", "Hidden Map" },
            { "hud.mask.seed", "HIDDEN (Blind)" },
            { "hud.mask.route", "Hidden Route" },
            { "hud.alias.opponent", "Scout" },
            // 主操作按钮（开始/观战/取消/再来一局）
            { "hud.btn.queue", "Queue PCSR 1v1 Live Ranked" },
            { "hud.btn.spectate_live", "Watch Other Races" },
            { "hud.btn.cancel_queue", "Cancel Queue / Leave Room" },
            { "hud.btn.queue_next", "Queue Next 1v1" },
            { "hud.btn.void_requeue", "Queue Next 1v1" },
            // 投降与主动退出（按钮、确认弹窗、聊天播报）
            { "hud.btn.forfeit", "Forfeit (-ELO)" },
            { "hud.btn.forfeit_unlock", "Forfeit unlocks in {0}s" },
            { "hud.btn.forfeit_locked", "Forfeit after 60s" },
            { "win.prompt.forfeit", "Forfeit this match? You will lose ELO." },
            { "chat.forfeit.too_early", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Forfeit is locked for the first 60s. {0}s remaining.") },
            { "chat.forfeit.opp", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Opponent [{0}] forfeited the match! Victory!") },
            { "chat.forfeit.self", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] You forfeited the match.") },
            { "chat.leave.too_early", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Leaving is locked for the first 60s. {0}s remaining.") },
            { "chat.leave.self", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] You left the match voluntarily. This match is a loss.") },
            { "chat.leave.opp", PcsrColors.Wrap(PcsrColors.Positive, "[PCSR] Opponent {0} left the match voluntarily - you win.") },
            // 换图投票（按钮 → 状态栏 → 聊天通知）
            { "hud.btn.reroll", "Vote Reroll Map (30s)" },
            { "hud.btn.reroll_waiting", "Waiting Opponent Vote ({0}s)..." },
            { "hud.btn.reroll_unlock", "Reroll unlocks in {0}s" },
            { "hud.btn.reroll_locked", "Reroll after race starts" },
            { "hud.btn.reroll_accept", "✓ Agree Reroll" },
            { "hud.btn.reroll_decline", "✕ Decline" },
            { "status.reroll_sent", "Map reroll vote sent! Waiting for opponent (30s)..." },
            { "status.reroll_declined", "Opponent declined map reroll. Keep climbing!" },
            { "status.reroll_timeout", "Map reroll vote timed out (30s). Keep climbing!" },
            { "status.reroll_passed", "Vote passed! This match is voided and restarts from the main menu in 3s..." },
            { "status.reroll_locked_flow", "Vote/rematch in progress. Changing ruleset, cancelling or forfeiting is temporarily disabled." },
            { "status.reroll_mismatch_requeue", "Matched someone else during reroll. Left that room and searching again..." },
            { "status.void_reroll_rematch", "Both players agreed on a map reroll; this match is voided and a rematch starts from the main menu" },
            { "chat.reroll.req_recv", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Opponent [{0}] requested a map reroll. Press F10 within 30s to accept/decline!") },
            { "chat.reroll.req_sent", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Map reroll vote sent. Waiting 30s for opponent...") },
            { "chat.reroll.accepted", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Map reroll agreed! Match voided (unrated), returning to the main menu in 3s to rematch with the same ruleset.") },
            { "chat.reroll.declined", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] Map reroll declined. Keep climbing!") },
            { "chat.reroll.timeout", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Map reroll vote timed out (30s). Keep climbing!") },
            { "chat.reroll.mismatch_requeue", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Reroll rematch found a different opponent. Left that room and searching again.") },
            { "chat.reroll.too_early", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Reroll is locked for the first 60s. {0}s remaining.") },
            { "chat.reroll.not_running", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Reroll is only available once both players are in the map.") },
            // 平局投票（按钮 → 状态栏 → 聊天通知）
            { "hud.btn.draw", "Vote Draw (30s)" },
            { "hud.btn.draw_waiting", "Waiting Opponent Draw ({0}s)..." },
            { "hud.btn.draw_unlock", "Draw unlocks in {0}s" },
            { "hud.btn.draw_locked", "Draw after race starts" },
            { "hud.btn.draw_accept", "✓ Agree Draw" },
            { "hud.btn.draw_decline", "✕ Decline Draw" },
            { "status.draw_sent", "Draw vote sent! Waiting for opponent (30s)..." },
            { "status.draw_declined", "Opponent declined the draw vote. Keep climbing!" },
            { "status.draw_timeout", "Draw vote timed out (30s). Keep climbing!" },
            { "status.draw_passed", "Both players agreed to a draw! This match is voided, returning to the main menu in 3s..." },
            { "status.void_draw", "Both players agreed to a draw; this match is voided (no ELO)" },
            { "chat.draw.req_recv", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Opponent [{0}] requested a draw. Press F10 within 30s to accept/decline!") },
            { "chat.draw.req_sent", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Draw vote sent. Waiting 30s for opponent...") },
            { "chat.draw.accepted", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Both players agreed to a draw! Match voided (unrated), returning to the main menu in 3s.") },
            { "chat.draw.declined", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] Draw vote declined. Keep climbing!") },
            { "chat.draw.timeout", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Draw vote timed out (30s). Keep climbing!") },
            { "chat.draw.too_early", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Draw vote is locked for the first 60s. {0}s remaining.") },
            { "chat.draw.not_running", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Draw vote is only available once both players are in the map.") },
            // 对局进行、开赛宝石分布与冷知识播报
            { "status.running", "LIVE 1v1 RUNNING vs {0} ({1} ELO)" },
            { "chat.match.start", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Race started! GLHF!") },
            { "chat.seedtype", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Gem distribution: {0} ({1} start)") },
            { "chat.tips", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Tip:") + " {0}" },
            // 登顶、阵亡、超时、对手离开与掉线判负胜负状态
            { "status.win.peak", "VICTORY! You reached the peak first in {0}s!" },
            { "status.win.opp_dnf", "VICTORY! Opponent [{0}] died / forfeited (DNF)!" },
            { "status.win.opp_forfeit", "VICTORY! Opponent [{0}] forfeited!" },
            { "status.win.opp_died", "Opponent [{0}] died - you win this match" },
            { "status.win.opp_left", "Opponent [{0}] finished and left - you win this match" },
            { "status.win.opp_dc_judged", "VICTORY! Opponent [{0}] disconnected while trailing by over 20%!" },
            { "status.loss.peak", "DEFEAT! {0} reached the peak first ({1}s)." },
            { "status.loss.dnf", "DEFEAT! You died / timed out (DNF)." },
            { "status.loss.forfeit", "DEFEAT! You forfeited the match." },
            { "status.loss.quit", "DEFEAT! You left the match." },
            { "status.loss.dc_judged", "DEFEAT! You disconnected while trailing by over 20%. This match is a loss." },
            { "status.opp_finished_wait", "Opponent finished! Room auto-ends in ~30s, settling..." },
            { "chat.match.self_peak", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] You reached the peak in {0}! Waiting for the opponent to finish...") },
            { "chat.match.opp_peak", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] Opponent [{0}] reached the peak in {1}. You lost this match.") },
            { "chat.match.self_dnf", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] You died. This match is a loss (DNF).") },
            { "chat.match.opp_dnf", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Opponent [{0}] died. You win!") },
            { "chat.match.opp_forfeit", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Opponent [{0}] forfeited the match. You win!") },
            { "chat.match.opp_left", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Opponent [{0}] left the match. You win!") },
            { "chat.match.self_timeout", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] You did not finish in time. This match is a loss (DNF).") },
            { "chat.match.opp_dc", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] Opponent [{0}] disconnected. This match is VOID - no ELO change.") },
            { "chat.match.room_closing", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Match over. The room will close in {0}s.") },
            // 断线重连观察窗与对局作废判定
            { "status.reconnecting", "Connection unstable, reconnecting & verifying match state... ({0}s) Not settled yet." },
            { "status.reconnecting.ws_only", "Live socket reconnecting (HTTP healthy), verifying match state... ({0}s) Not settled yet." },
            { "status.reconnecting.opp", "Opponent live signal unstable, checking opponent status... ({0}s) Not settled yet." },
            { "chat.void.observing_local", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Local match connection interrupted. Observing for {0}s with auto-reconnect - NOT voided yet.") },
            { "chat.void.observing_local_ws_only", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Live socket fluctuating while HTTP stays healthy. Reconnecting within {0}s observation window - NOT voided yet.") },
            { "chat.void.observing_opp", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Opponent live heartbeat stalled, observing for {0}s to see if they reconnect. Match NOT voided yet.") },
            { "chat.void.observing_generic", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Match state sync issue ({0}). Observing for {1}s - NOT voided yet.") },
            { "chat.void.expired_disconnect", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] Connection did not recover within {0}s ({1}). Match VOID - no ELO change for either side.") },
            { "chat.void.recovered", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Connection recovered, observation cancelled. Match continues!") },
            { "chat.void.recovered_ws_http", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Confirmed both sides are still online via HTTP. Observation cancelled, match continues!") },
            { "status.void_disconnect", "Match result unverifiable ({0}). This match is VOID: no ELO change, no W/L." },
            { "status.void_opp_dc", "Opponent [{0}] disconnected. Result unverifiable - this match is VOID for both sides." },
            { "status.void_map_mismatch", "The two clients loaded different maps, so times cannot be compared. This match is VOID for both sides." },
            { "status.void_ghost_start", "Opponent never actually joined the race (ghost start). Match voided - please queue again." },
            { "status.room_hijacked_void", "The match room was taken over by a third party. This match has been voided." },
            { "status.void_left_map", "You already left the match map - the race cannot continue, no ELO change for either side" },
            { "status.void_no_score", "This match is void - no rating change" },
            { "status.void_peak_tie", "Both players peaked almost simultaneously; result cannot be determined, match voided" },
            { "hud.void.notice", "This match is VOID: no ELO change, no W/L for either side." },
            { "chat.void.ghost_start", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] Opponent never actually entered the race. Match VOID - no ELO change.") },
            { "chat.race_retired_by_server", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] The server ended this race early (players may show as unfinished). Just keep running and finish normally - your local run and live connection are preserved, and the result is still decided by the PCSR protocol.") },

            // ==================== 05. 练习模式（边练边排） ====================
            // 练习按钮、离线单人 HUD、后台匹配与接续排位状态、错误与聊天播报
            { "practice.btn.start", "Start Practice" },
            { "practice.btn.stop", "Stop Practice" },
            { "practice.hud.title", "PRACTICE MODE" },
            { "practice.hud.note", "offline solo · not rated" },
            { "practice.hud.ruleset", "{0}" },
            { "practice.hud.clock_caption", "matched for" },
            { "practice.ingame.clock", "Practice {0} - matched {1}" },
            { "practice.hud.phase.preparing", "Starting offline practice run…" },
            { "practice.hud.phase.running", "Searching for opponents…" },
            { "practice.hud.phase.match_found", "Opponent found - returning to menu" },
            { "practice.hud.phase.switching", "Returning to menu & reconnecting…" },
            { "practice.hud.matched_found", "opponent found" },
            { "practice.hud.found_host", "Opponent {0} - returning to menu" },
            { "practice.hud.gems", "Gems: {0}" },
            { "practice.hud.gems_waiting", "Gems: waiting for spawn…" },
            // 练习状态栏（启动 → 运行 → 找到对手接续排位 → 异常恢复）
            { "practice.status.preparing", "Starting offline practice run [{0}]..." },
            { "practice.status.running", "Practicing [{0}] - watching for opponents" },
            { "practice.status.match_found_countdown", "Opponent [{0}] found! Returning to main menu in {1}s..." },
            { "practice.status.switching", "Returning to main menu and restoring online connection..." },
            { "practice.status.validating", "Checking whether the opponent room is still joinable..." },
            { "practice.status.finished", "Practice run finished (not rated)" },
            { "practice.status.launch_rejected", "Practice launch refused (another match may be active)" },
            { "practice.status.launch_failed", "Practice launch failed: {0}" },
            { "practice.status.switch_timeout", "Handoff timed out, back to idle" },
            { "practice.status.reconnect_failed", "Failed to restore online connection: {0}" },
            { "practice.status.handoff_failed", "Handoff to ranked failed: {0}" },
            { "practice.status.handoff_join_failed", "Match no longer available: {0}" },
            { "practice.status.handoff_timeout", "Handoff timed out, returning to practice mode" },
            { "practice.status.handoff_retrying", "Opponent room expired - restarting practice mode (attempt {0})" },
            { "practice.status.candidate_stale", "Opponent room ended during matching, searching again..." },
            // 练习启动、重连与场景加载错误
            { "practice.err.no_invite_code", "Missing room code" },
            { "practice.err.ranked_unavailable", "Ranked pipeline unavailable" },
            { "practice.err.launcher_unavailable", "Practice launcher unavailable" },
            { "practice.err.race_service_unavailable", "RaceService not ready yet" },
            { "practice.err.not_in_menu", "Not back in the main menu yet" },
            { "practice.err.reconnect_exception", "Reconnect request failed: {0}" },
            { "practice.err.reconnect_rejected", "Reconnect request rejected" },
            { "practice.err.reconnect_timeout", "Reconnect timed out" },
            { "practice.err.network_failed", "Network connection failed" },
            { "practice.err.no_coroutine_host", "No coroutine host available" },
            { "practice.err.load_screen_unavailable", "LoadingScreenHandler unavailable" },
            { "practice.err.load_airport_failed", "Failed to load the airport: {0}" },
            { "practice.err.airport_timeout", "Timed out waiting for the airport scene" },
            { "practice.err.map_ready_timeout", "Timed out waiting for the practice map to be ready" },
            { "practice.err.scene_name_unresolved", "Could not resolve the map scene name" },
            { "practice.err.direct_load_failed", "Direct scene load failed: {0}" },
            // 练习模式聊天播报
            { "practice.chat.started", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Practice mode started ({0}), watching for opponents...") },
            { "practice.chat.match_found", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Match found! Returning to main menu in {0}s...") },
            { "practice.chat.handoff_retry", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Ranked handoff failed ({0}) - practice mode restarted.") },
            { "practice.chat.error", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] Practice mode: {0}") },

            // ==================== 06. 防刷分、行为处罚、账号信誉与收件箱 ====================
            // 防刷权重说明、漏洞作废提示、行为警告与冷却 Toast、封禁冷却状态、资料卡信誉栏、系统收件箱与处罚公示
            // 防刷分结算标签与聊天室提示
            { "antiboost.unrated", "Unrated Private Match (0 ELO)" },
            { "antiboost.self", "Self-match detected (0 ELO change)" },
            { "antiboost.gap", "Extreme ELO gap (>650), rating weight reduced" },
            { "antiboost.limit", "Anti-boost triggered: 3 prior matches vs same opponent in 20m (this is #4, 0 ELO)" },
            { "antiboost.half", "Repeated opponent (3rd match in 20m): 50% ELO weight" },
            { "antiboost.fast_ring", "Anti-boost: frequent low-progress boosting with the same opponent (0 ELO)" },
            { "chat.antiboost.limit", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] Anti-boost triggered: 3 prior matches vs the same opponent within 20 minutes. No ELO is settled for this match.") },
            { "chat.antiboost.half", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] 2 prior matches vs this opponent within 20 minutes: this match's ELO weight is halved.") },
            { "chat.antiboost.fast_ring", PcsrColors.Wrap(PcsrColors.DangerBright, "[PCSR] Anti-boost: frequent low-progress boosting in a short window. No ELO is settled for this match.") },
            { "chat.antiboost.gap", PcsrColors.Wrap(PcsrColors.Warning, "[PCSR] Large ELO gap (>650): this match's ELO weight is reduced.") },
            // 漏洞利用相关的对局作废/判负通知
            { "chat.void.exploit_win", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] Opponent {0} triggered an exploit ({1}) and won; this match is VOID.") },
            { "chat.void.exploit_loss", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] Exploit record detected on this client ({0}); loss still settles normally and is reported.") },
            // 行为警告与匹配冷却提示条（Toast）及触发原因
            { "behavior.toast.title.warn", "BEHAVIOR WARNING" },
            { "behavior.toast.title.cooldown", "MATCH COOLDOWN" },
            { "behavior.toast.value.warn_next", "Next: {0} cooldown" },
            { "behavior.toast.value.cooldown", "Cooldown: {0}" },
            { "behavior.reason.early_forfeit", "Repeated early forfeits within 2 hours" },
            { "behavior.reason.early_left", "Repeated early quits within 2 hours" },
            { "behavior.reason.early_disconnect", "Repeated early DC losses within 2 hours" },
            { "behavior.reason.early_vote_reroll", "Frequent early reroll votes" },
            { "behavior.reason.early_vote_draw", "Frequent early draw votes" },
            { "behavior.reason.malicious_pull", "Pulling plug near opponent's summit" },
            { "behavior.reason.early_fast_loss", "Repeated instant low-progress deaths (suspected boosting)" },
            { "behavior.reason.generic", "Disruptive behavior" },
            // 封禁与行为冷却状态栏提示
            { "status.banned", "You are banned from PCSR ranked: {0}" },
            { "profile.acct.permanent", "Permanent ban" },
            { "profile.acct.until", "Unbans at {0}" },
            { "status.behavior_cooldown", "You are in a behavior match cooldown, {0} remaining." },
            // 玩家资料卡中的账号信誉栏
            { "profile.acct.title", "Account Standing" },
            { "profile.acct.good", "Good standing" },
            { "profile.acct.cooldown", "Behavior cooldown" },
            { "profile.acct.banned", "PCSR ban" },
            { "profile.acct.marked", "Behavior watchlist" },
            { "status.banned_permanent", "Permanent ban" },
            { "status.banned_until", "until {0}" },
            { "profile.acct.cooluntil", "Cooldown {0} left (until {1})" },
            { "profile.acct.reason", "Reason: {0}" },
            { "profile.acct.noReason", "Conduct penalty affecting ranked integrity" },
            { "profile.acct.warns", "Warnings {0} · cooldown stage {1}" },
            { "profile.acct.exploit", "Exploit blocks {0} · Anomalies {1} · Force-win signals {2}" },
            { "profile.acct.lastExploit", "Latest anomaly: {0} ({1})" },
            // 系统收件箱与行为处罚站内信
            { "inbox.title", "System Inbox" },
            { "inbox.mark_all", "Mark all read" },
            { "inbox.empty", "No new messages" },
            { "inbox.behavior.cool.title", "Match cooldown active" },
            { "inbox.behavior.cool.body", "Due to disruptive behavior, a match cooldown of {0} has been applied. You can queue again after it expires." },
            { "inbox.behavior.warn.title", "Behavior warning" },
            { "inbox.behavior.warn.body", "Disruptive behavior detected. This is a warning. Another occurrence will apply a match cooldown of {0}." },
            // 全服公平竞技处罚公示播报
            { "hl.penalty.cooldown", "[PCSR] {0} received a {2} match cooldown for {1}. Please play fair!" },
            { "hl.penalty.ban.perm", "[PCSR] {0} has been permanently banned from PCSR ranked!" },
            { "hl.penalty.ban.temp", "[PCSR] {0} has been banned from ranked until {1}!" },
            { "hl.penalty.exploit", "[PCSR] {0} exploited a bug ({1}) and won; the match has been voided and recorded!" },

            // ==================== 07. 赛后结算战报与历史战报回看 ====================
            // 结算聊天回执、赛后弹窗 ELO 与分段对比、历史战报窗口的完赛/作废/计分/完整性说明
            // 聊天室云端结算回执
            { "chat.match.settled", PcsrColors.Wrap(PcsrColors.PositiveBright, "[PCSR] Cloud settlement done: {0} ELO ({1})") },
            { "chat.match.void_settled", PcsrColors.Wrap(PcsrColors.VoidAmber, "[PCSR] Cloud settlement done: match voided, ELO unchanged at {0} ({1})") },
            // 赛后结算弹窗标题、副标题与玩法
            { "post.title.win", "PCSR 1v1 VICTORY!" },
            { "post.title.loss", "PCSR 1v1 DEFEAT" },
            { "post.title.void", "PCSR 1v1 MATCH VOID" },
            { "post.subtitle", "Room {0}  ·  {1}  ·  Map #{2} ({3})  ·  Seed {4}" },
            { "post.playstyle", "Playstyle: {0}" },
            // 赛后 ELO 积分结算区块
            { "post.box.elo", "ELO Rating Settlement & Tier Progress" },
            { "post.elo.detail2", "Before {0}  ->  After {1}   |   Base: {2}   |   Bonus: {3}   |   Win Floor: {4}   |   Progress: {5}% vs {6}%" },
            { "post.elo.pending", "Local estimate {0} {1}, pending cloud verification" },
            { "post.elo.auth_suffix", "| Cloud verified total {0}" },
            { "post.elo.void_detail", "Before {0} -> Now {0} | MATCH VOID: no ELO change, no W/L | My progress: {1}% vs Opponent: {2}%" },
            { "post.tier.changed", "   <size=70%>" + PcsrColors.Wrap(PcsrColors.Positive, "(tier changed)") + "</size>" },
            // 赛后赛段用时对比区块
            { "post.box.splits", "Splits Comparison" },
            { "win.pbb.kind.segment", "Segment" },
            { "post.splits.col_my_seg", "YOUR SEG" },
            { "post.splits.col_opp_seg", "RIVAL SEG" },
            { "spectator.timer.col_seg_delta", "SEG Δ" },
            { "post.splits.col_my_cum", "YOUR CUM" },
            { "post.splits.col_opp_cum", "RIVAL CUM" },
            { "post.splits.col_cum_delta", "CUM Δ" },
            { "post.splits.missing", "not recorded" },
            { "post.splits.unreached", "unreached" },
            { "post.splits.stopped", "Stopped at {0}%" },
            { "post.splits.empty", "No campfire split records in this match" },
            // 赛后弹窗底部按钮
            { "post.btn.close", "Close Report" },
            { "post.btn.rematch", "Queue Next 1v1" },
            { "post.btn.menu", "Return to Menu" },
            // 历史战报回看窗口头部与数据来源
            { "report.window.title", "Match Report Replay" },
            { "report.opponent", "vs {0}" },
            { "report.used_time", "Time {0}" },
            { "report.progress", "Progress {0}% vs {1}%" },
            { "report.settled_at", "Settled {0}" },
            { "report.detail.total_only", "Total {0} -> {1}   |   ELO breakdown was not archived; cloud total only" },
            { "report.detail.estimated", "(breakdown is local estimate)" },
            { "report.source.local", "Source: local report archive (full splits)" },
            { "report.source.cloud", "Source: cloud match splits" },
            { "report.source.history", "Source: cloud history (no splits archived for this match)" },
            { "report.splits.missing", "No splits archived for this match (neither local nor cloud); settlement info only." },
            // 完赛原因与宝石标记
            { "report.end.void", "Match voided" },
            { "report.end.unknown", "End reason not recorded" },
            { "report.end.summit_self", "Summit finish (you reached the peak first)" },
            { "report.end.summit_opp", "Opponent reached the summit first" },
            { "report.end.died_win", "Opponent died (no revives), you win" },
            { "report.end.died_loss", "You died (no revives), loss" },
            { "report.end.forfeit_win", "Opponent forfeited, you win" },
            { "report.end.forfeit_loss", "You forfeited, loss" },
            { "report.end.timeout_win", "Opponent timed out, you win" },
            { "report.end.timeout_loss", "Timed out, loss" },
            { "report.end.left_win", "Opponent left the match, you win" },
            { "report.end.left_loss", "You left the match, loss" },
            { "report.end.dc_loss", "You disconnected while trailing beyond threshold, judged loss" },
            { "report.end.dc_win", "Opponent disconnected while trailing beyond threshold, judged win" },
            { "report.gem.start_suffix", " Start" },
            { "report.gem.unknown", "Gem unknown" },
            // 作废原因说明
            { "report.void.unknown", "No specific void reason recorded" },
            { "report.void.integrity_prefix", "Integrity check blocked: " },
            { "report.void.opp_exploit_prefix", "Opponent exploit: " },
            { "report.void.exploit_prefix", "Local exploit record void: " },
            { "report.void.opponent_reported", "Opponent reported void; no rating change" },
            { "report.void.opp_disconnect", "Opponent disconnected; result unverifiable" },
            { "report.void.disconnect", "Connection lost; result unverifiable by both sides" },
            { "report.void.loading_timeout", "Map loading timed out" },
            { "report.void.photon_disconnect", "Photon connection lost; match cannot continue" },
            { "report.void.ruleset_mismatch", "Reported ruleset/difficulty/playstyle mismatch" },
            { "report.void.custom_rules", "Non-vanilla custom rules; unrated" },
            { "report.void.not_pcsr", "Not a rated PCSR room" },
            { "report.void.boost_fast_ring", "Anti-boost blocked: fast-loss boosting ring, match voided" },
            { "report.void.boost_volume_cap", "Anti-boost blocked: excessive rematches, match voided" },
            { "report.void.unverified_win", "Self-claimed win failed server verification / consensus, voided after timeout" },
            { "report.void.vps_time_tie", "Server verified tied finish times, voided as draw" },
            { "report.void.opp_prefix", "Opponent void: " },
            // 计分与防刷说明
            { "report.scoring.unrated_room", "Unrated room (private/practice, 0 ELO)" },
            { "report.scoring.weight", "Rating weight {0}x" },
            { "report.scoring.placement", "Placement match" },
            { "report.scoring.mult", "Mode multiplier {0}x" },
            { "report.scoring.opp_elo", "Opponent pre-match ELO {0}" },
            // 完整性与云端核验记录
            { "report.integrity.self_flags", "My flags: " },
            { "report.integrity.opp_flags", "Opponent flags: " },
            { "report.integrity.suspicious_only", "Suspicious record (no specific tag)" },
            { "report.integrity.foreign_items", "Foreign item samples: " },
            { "report.integrity.console_samples", "Console samples: " },
            { "report.integrity.soft_flags", "Soft observations (non-voiding): " },
            { "report.integrity.clean", "No integrity anomalies detected" },
            { "report.verify.local_pending", "Settled locally, awaiting cloud verification" },
            { "report.verify.flagged_suffix", " (with integrity flags)" },
            { "report.elo.drift_short", "local estimate {0} -> {1}" },
            // 战报结论汇总框与行标签
            { "report.box.context", "Outcome, Anti-Boost & Integrity" },
            { "report.line.end_reason", "Finish reason: {0}" },
            { "report.line.void_reason", "Void reason: {0}" },
            { "report.line.scoring", "Rating & anti-boost: {0}" },
            { "report.line.verify", "Cloud verify: {0}" },
            { "report.line.integrity", "Integrity: {0}" },

            // ==================== 08. 玩家档案（资料卡、PB、偏好与昵称） ====================
            // 档案窗口概览、最佳时间/PB/BPT 页、群系偏好、国籍与 PCSR 昵称设置（账号信誉栏见 06 区）
            // 档案窗口标题、概览数据与空态提示
            { "profile.window.title", "Player Profile" },
            { "profile.title", "{0}'s Profile" },
            { "profile.meta", "Global rank {0}   |   " + PcsrColors.WrapNum("{1}", "{2}") + "   |   Current " + PcsrColors.WrapNum(PcsrColors.AccentBlue, "{3}") + " ELO   |   Best " + PcsrColors.WrapNum("{4}", "{5}") + " ELO" },
            { "profile.body", "Record: " + PcsrColors.WrapNum(PcsrColors.Positive, "{0}W") + " " + PcsrColors.WrapNum(PcsrColors.Danger, "{1}L") + "   WR {2}%   Streak " + PcsrColors.WrapNum("{3}", "{4}") + "   Best streak " + PcsrColors.WrapNum(PcsrColors.Positive, "{5}") + "   Games {6}" },
            { "profile.modes", PcsrColors.WrapBold(PcsrColors.ModeStd, "Full Peak") + "  {0} games  " + PcsrColors.Wrap(PcsrColors.Muted, "({1}W-{2}L · {3}%)") + "\n" + PcsrColors.WrapBold(PcsrColors.ModeAsc, "Hardcore") + "  {4} games  " + PcsrColors.Wrap(PcsrColors.Muted, "({5}W-{6}L · {7}%)") + "\n" + PcsrColors.WrapBold(PcsrColors.ModeSpr, "Biome Sprint") + "  {8} games  " + PcsrColors.Wrap(PcsrColors.Muted, "({9}W-{10}L · {11}%)") },
            { "profile.no_data", "No data yet" },
            { "profile.no_steam", "SteamID unavailable, cannot open cloud profile." },
            { "profile.steam_only", "No cloud profile yet. Play one ranked match first." },
            { "profile.tab.overview", "Overview" },
            { "profile.tab.bests", "Best Times" },
            { "profile.tab.prefs", "Preferences" },
            // PB 与 BPT 最佳时间
            { "handbook.set.dev.pb.allpeak", "Full-peak PB" },
            { "profile.pb.purebody_prefix", "Pure Body · {0}" },
            { "profile.pb.bpt", "Best Possible Time" },
            { "profile.pb.ascent7", "Ascent 7 PB" },
            { "profile.pb.ascent8", "Ascent 8 PB" },
            { "profile.pb.unset", PcsrColors.Wrap(PcsrColors.Muted, "not set") },
            { "profile.pb.table_header", "BIOME" },
            { "handbook.set.dev.pb.sprint", "Sprint PB" },
            { "handbook.set.dev.pb.segment", "Segment PB" },
            { "profile.pb.col_segment_avg", "AVG SEGMENT" },
            { "profile.pb.col_at", "SET AT" },
            { "profile.pb.at_unset", "--" },
            { "profile.pb.at", "set {0}" },
            { "profile.pb.mode.best", "BEST" },
            { "profile.pb.mode.avg", "AVG" },
            { "profile.pb.mode.standard", "STD" },
            { "profile.pb.mode.purebody", "PURE" },
            { "profile.pb.source", "synced from cloud" },
            { "profile.pb.source.loading", "loading from cloud..." },
            { "profile.pb.source.failed", "PB fetch failed (record unaffected)" },
            { "profile.pb.source.empty", "no PB record in cloud yet" },
            { "profile.avg.time", "AVG TIME" },
            { "profile.avg.allpeak", "Full-Peak Avg" },
            { "profile.avg.ascent7", "Ascent 7 Avg" },
            { "profile.avg.ascent8", "Ascent 8 Avg" },
            { "profile.avg.samples", "{0} finishes" },
            { "profile.avg.runs", "{0} runs" },
            { "profile.avg.runs_col", "FINISHES" },
            { "profile.bpt.route", "Best route: {0}" },
            { "profile.bpt.missing", "missing {0}" },
            // 群系偏好设置
            { "profile.favorite", "Fav biome: {0}   Least fav: {1}\nFav difficulty: {2}   Fav mode: {3}" },
            { "profile.biome.label", "Favorite Biome" },
            { "profile.disliked.label", "Least Favorite Biome" },
            { "profile.disliked.conflict", "Least favorite cannot equal favorite; previous choice kept." },
            { "profile.pref.saved", "Preferences saved and synced to the ladder." },
            // 国籍设置
            { "profile.country.label", "Country" },
            { "profile.country.unset", "Not set" },
            { "profile.country.saved", "Country saved" },
            // PCSR 昵称设置与修改限制提示
            { "profile.nick.label", "PCSR Nickname" },
            { "profile.nick.hint", "2-16 chars: letters, digits, spaces, _ - . ·. Leave empty to use your Steam name. Editable once per 31 days." },
            { "profile.nick.save", "Save Nickname" },
            { "profile.nick.saved", "Nickname updated and synced to the ladder." },
            { "profile.nick.failed", "Failed to save nickname: {0}" },
            { "profile.nick.offline", "Offline or cloud not reachable, nickname unchanged." },
            { "profile.nick.err.unknown", "unknown error" },
            { "profile.nick.err.cooldown_days", "Cooldown, retry in {0} days" },
            { "profile.nick.err.cooldown_hours", "Cooldown, retry in {0} hours" },
            { "profile.nick.err.taken", "Nickname already taken" },
            { "profile.nick.err.invalid", "Invalid nickname format" },

            // ==================== 09. 天梯榜、速通榜、队列统计与战绩记录列表 ====================
            // 完整天梯榜、全服速通榜、实时匹配队列统计、主面板历史战绩列表与全服对局记录
            // 天梯榜（含榜单刷新按钮）
            { "hud.btn.refresh_board", "Refresh" },
            { "win.board.window.title", "Global Live Ladder" },
            { "win.board.open_full", "View Full Ladder" },
            { "win.board.open_pb", "View Speedrun Board" },
            { "win.board.my_rank", "My rank {0}" },
            { "win.board.elo_unit", "ELO" },
            { "win.board.my_winrate", "WR {0}%" },
            { "win.board.col.rank", "RANK" },
            { "win.board.col.player", "PLAYER" },
            { "win.board.col.tier", "TIER" },
            { "win.board.col.elo", "ELO" },
            { "win.board.col.record", "W/L" },
            { "win.board.col.modes", "PEAK / ASC / SPR" },
            { "win.board.record", "{0}W / {1}L" },
            { "win.board.modes", "Peak {0}-{1}   Asc {2}-{3}   Spr {4}-{5}" },
            { "win.board.empty", "No cloud ladder data yet (press refresh)" },
            { "win.board.you_tag", PcsrColors.Wrap("1B8449", " [YOU]") },
            // 全服速通榜（PB 榜）
            { "win.pbb.title", "Global Speedrun Board" },
            { "win.queue.mode.std", "Full Peak" },
            { "win.pbb.kind.ascent7", "Ascent 7" },
            { "win.pbb.kind.ascent8", "Ascent 8" },
            { "win.pbb.kind.bpt", "BPT" },
            { "win.pbb.kind.sprint", "Sprint" },
            { "spectator.timer.col_seg", "SEG" },
            { "win.pbb.playstyle.standard", "Standard" },
            { "win.gm.filter.pure", "Pure Body" },
            { "win.pbb.view.best", "Best" },
            { "win.pbb.view.avg", "Avg" },
            { "win.pbb.col.rank", "RANK" },
            { "win.pbb.col.player", "PLAYER" },
            { "win.pbb.col.time_best", "BEST TIME" },
            { "win.pbb.col.time_avg", "AVG TIME" },
            { "win.pbb.col.time_bpt", "BPT TIME" },
            { "win.pbb.col.route", "BEST ROUTE" },
            { "win.pbb.col.achieved", "ACHIEVED" },
            { "win.pbb.col.finishes", "FINISHES" },
            { "win.pbb.rule_label", "Route rule: " },
            { "win.pbb.rule_or", " or " },
            { "win.pbb.route_pending", "Route data syncing (refresh or retry later)" },
            { "win.pbb.loading", "Syncing speedrun board..." },
            { "win.pbb.updated", "Speedrun board synced ({0} players)   refreshed {1}" },
            { "win.pbb.error", "Speedrun board load failed: {0}" },
            { "win.pbb.empty", "No speedrun board data yet (press refresh)" },
            { "win.pbb.empty_avg", "Average board requires at least 10 valid samples" },
            { "win.pbb.avg_min_samples", "   ·   Avg board requires ≥10 samples" },
            { "win.pbb.no_record", "No record" },
            // 实时匹配队列统计
            { "win.queue.refreshed", "Refreshed {0}" },
            { "win.queue.no_data", "Cloud queue data not received yet" },
            { "win.queue.empty", "No one is playing PCSR right now" },
            { "win.queue.local_only", "Cloud unreachable · showing local state only" },
            { "win.queue.detail.row", "{0}   {1}p · {2} queued · {3} racing" },
            { "win.queue.total", "{0} playing PCSR" },
            { "win.queue.total_split", "Lobby {0}   ·   Queued {1}   ·   Racing {2}   ·   Watching {3}" },
            { "win.queue.mine_queuing", "Queuing: {0}   elapsed {1}" },
            { "win.queue.mine_idle", "Current mode: {0}   (not queuing)" },
            { "win.gm.filter.standard", "Full Peak" },
            { "win.queue.mode.asc", "Hardcore" },
            { "win.queue.mode.spr", "Biome Sprint" },
            { "win.queue.cell", "{0}p · {1} queued · {2} racing" },
            { "win.queue.view.detail", "By Ascent" },
            { "win.queue.view.summary", "Summary" },
            { "win.queue.detail.empty_all", "No one is queuing right now" },
            // 我的历史战绩列表与 ELO 走势图
            { "hud.btn.refresh_history", "Refresh History" },
            { "win.history.loading", "Loading match history..." },
            { "win.history.loading_more", "Loading earlier matches..." },
            { "win.history.count_more", "{0} loaded · scroll down for older · click for report" },
            { "win.history.count_scroll", "{0} matches total · scrollable · click for report" },
            { "win.history.count_filtered", "{0} of {1} matches · click for report" },
            { "win.history.filter.empty", "No matches under the current filter" },
            { "win.history.empty", "No cloud match history yet" },
            { "win.history.win", "WIN" },
            { "win.history.loss", "LOSS" },
            { "win.history.void", "VOID" },
            { "win.history.view_global", "Global Matches" },
            { "win.history.col.verdict", "RESULT" },
            { "win.history.col.mode", "MODE · DIFF · BIOME" },
            { "win.history.col.opponent", "OPPONENT" },
            { "win.history.col.delta", "DELTA" },
            { "win.history.col.elo", "ELO" },
            { "win.history.col.time", "TIME" },
            { "win.history.elo_chart", "ELO Trend" },
            { "win.history.chart_range", "High {0} · Low {1} · Swing {2}{3}" },
            { "win.history.chart_empty", "Play two matches to see your ELO trend" },
            // 全服对局记录与卡片完赛原因短标签
            { "win.gm.title", "Global Match Records" },
            { "win.gm.loading", "Loading global matches..." },
            { "win.gm.error", "Global match load failed: {0}" },
            { "win.gm.updated", "{0} recent matches archived   refreshed {1} · click a card for profile" },
            { "win.gm.empty", "No global match records yet (press refresh)" },
            { "win.gm.refresh", "Refresh" },
            { "win.gm.filter.all", "All" },
            { "win.pbb.kind.allpeak", "Full Peak" },
            { "win.gm.filter.hardcore", "Hardcore" },
            { "win.gm.filter.sprint", "Biome Sprint" },
            { "win.gm.kpi.pure", "Pure Body" },
            { "win.gm.kpi.fastest", "Fastest Finish" },
            { "win.gm.kpi.avg", "Avg Finish Time" },
            { "win.gm.kpi.hardcore", "Hardcore" },
            { "win.pbb.playstyle.purebody", "Pure Body" },
            { "win.gm.kpi.notime", "No timed match" },
            { "win.gm.kpi.avg_samples", "{0} finishes (excl. sprint)" },
            { "win.gm.kpi.pct", "{0}% of matches" },
            { "gm.end.summit", "Summit" },
            { "gm.end.died", "Opponent died" },
            { "gm.end.forfeit", "Opponent forfeit" },
            { "gm.end.timeout", "Opponent timeout" },
            { "gm.end.left", "Opponent left" },
            { "gm.end.void", "Void" },
            { "gm.end.none", "No reason" },

            // ==================== 10. 聊天室与全服高光播报 ====================
            // 全服/房间双频道标签、连接状态与本地回显、历史回滚栏、版本通知聊天、全服高光与 PB 突破 Toast
            { "chat.channel.global", "Global" },
            { "chat.channel.room", "Room" },
            // 全服频道连接与发言限流/超时
            { "chat.global.welcome", "Connected to Global Chat · Press {0} to talk, Tab or top buttons to switch Global / Room" },
            { "chat.global.ratelimit", "Sending too fast! Take a breather for a second or two~" },
            { "chat.global.echo_timeout", "Your last message timed out and may not have been delivered. Please try again~" },
            { "chat.global.offline.local", "(Not connected to Global Chat. This message is only visible to you locally; reconnecting...)" },
            { "chat.global.disconnected", "Global Chat disconnected. Reconnecting automatically..." },
            { "chat.global.reconnected", "Global Chat reconnected. Your messages will be sent to everyone again." },
            // 房间频道状态与自动切换
            { "chat.room.offline.local", "(Room chat is offline. This message is only visible to you locally)" },
            { "chat.room.notconnected.fallback", "Room live link disconnected; your last message was sent to Global instead." },
            { "chat.room.auto_switched", "Match started · Chat switched to Room channel (Tab for Global)" },
            // 日期/历史分割线与前滚回滚状态栏
            { "chat.date.divider", "-- {0}-{1}-{2} --" },
            { "chat.history.divider", "── Earlier history above ──" },
            { "chat.history.all", "Chat history ({0})" },
            { "chat.history.hint", "Scroll / PgUp for history ({0})" },
            { "chat.history.viewing", "History {0}-{1} / {2} · End: latest" },
            { "chat.history.unread", "History {0}-{1} / {2} · {3} new below (End)" },
            // 模组版本更新与强制更新聊天通知
            { "chat.version.update", "New PeakCSR version v{0} is out! You can keep playing on this version and update when convenient~" },
            { "chat.version.blocked", "Your mod version ({0}) is below the required minimum ({1}). Please update before queueing." },
            // 全服高光播报（绝杀、PB、Top1、晋升与连胜；处罚公示见 06 区）
            { "hl.close", "[PCSR] {0} finished in {2}, beating {1} by just {3}!" },
            { "hl.pb", "[PCSR] {0} set a new personal {1} best: {2}" },
            { "hl.pb.gain", "(-{0})" },
            { "hl.top1", "[PCSR] {0} takes #1 on {1} with {2}!" },
            { "hl.tier", "[PCSR] {0} has been promoted to {1}!" },
            { "hl.streak.3", "[PCSR] {0} grabs a {1}-win streak! Just warming up!" },
            { "hl.streak.5", "[PCSR] {0} charges to a {1}-win streak! Built up steam!" },
            { "hl.streak.10", "[PCSR] {0} hits a {1}-win streak! Unstoppable - send help!" },
            { "hl.streak.high", "[PCSR] {0} is dominating with {1} straight wins! Who dares challenge?" },
            { "hl.streak.legend", "[PCSR] {0} forges a legendary {1}-win streak! The peaks are cheering!" },
            { "hl.streak.end", "[PCSR] {0} ended {1}'s {2}-win streak!" },
            // PB 突破横幅 Toast
            { "toast.pb.title", "NEW PB!" },
            { "toast.pb.ascent", "Ascent {0}" },
            { "toast.pb.sprint", "Sprint · {0}" },
            { "toast.pb.segment", "Seg · {0}" },

            // ==================== 11. 高优横幅通告 ====================
            // 顶部停服维护/重要更新横幅标签与预览文案（预览入口按钮见 15 开发者区）
            { "broadcast.tag.update", "UPDATE" },
            { "broadcast.tag.notice", "NOTICE" },
            { "broadcast.tag.test", "TEST CAST" },
            { "broadcast.detail", "Details" },
            { "broadcast.preview.title", "Maintenance / Mod Update Announcement Preview" },
            { "broadcast.preview.body", "This is a sample high-priority banner. Server-wide UPDATE notices appear here with vote-start chime, inbox delivery and chat broadcast." },

            // ==================== 12. 观战运行时文本 ====================
            // 观战计时器表头、同步原生 HUD 的烹饪后缀与观战席进出通知（观战设置项文案集中在 14 手册设置区）
            { "post.splits.col_seg", "SEGMENT" },
            { "spectator.timer.col_net", "SPLIT" },
            { "spectator.timer.col_cum", "TOTAL" },
            { "post.splits.col_seg_delta", "SEG Δ" },
            { "spectator.timer.col_cum_delta", "TOT Δ" },
            { "cook.suffix.1", "Well-cooked {0}" },
            { "cook.suffix.2", "Thoroughly cooked {0}" },
            { "cook.suffix.3", "Burnt {0}" },
            { "cook.suffix.4", "Charred {0}" },
            { "chat.sys.spectate", "[PCSR] {0} joined the spectator bench." },
            { "chat.sys.leave_spectate", "[PCSR] {0} left the spectator bench." },
            { "chat.tag.spectator", "[Spec]" },

            // ==================== 13. 3D 回放控制条与回放库 ====================
            // 战报回放跳转入口、回放 HUD、回放库窗口列表/导入导出/收藏下载状态与回放错误提示
            { "report.watch_replay", "Watch 3D Replay" },
            // 回放播放控制条
            { "replay.hud.title", "PCSR Replay · {0} vs {1}   <color=#9EA8B8>{2} · Seed {3}</color>" },
            { "replay.hud.hint", "Space Pause · Tab Switch racer · F Attach/Free cam · Mouse Look (RMB reset) · Hold Alt for UI · W/S Fly · Q/E Up/Down · Scroll Zoom · H Hide · Esc Exit" },
            { "replay.hud.play", "Play" },
            { "replay.hud.pause", "Pause" },
            { "replay.hud.focus_init", "Switch Tab" },
            { "replay.hud.focus_follow", "Follow: {0}" },
            { "replay.hud.attach_on", "Attached F" },
            { "replay.hud.attach_off", "Free Cam F" },
            { "replay.hud.world_all", "Props: Both" },
            { "replay.hud.world_focus", "Props: Followed" },
            { "replay.hud.hide", "Hide H" },
            { "replay.hud.hidden_hint", "PCSR replay bar hidden · Press H to show" },
            { "replay.hud.exit", "Exit Replay" },
            { "replay.hud.focus_view", "View: {0}{1}" },
            { "replay.hud.view_duration", " (time {0})" },
            { "replay.hud.free_look_suffix", " · Free cam" },
            { "replay.hud.summit_tag", " <color=#FFD166>[Summit]</color>" },
            // 回放库窗口、标签页与顶部工具按钮
            { "replay.lib.window_title", "PCSR Replay Library" },
            { "replay.lib.window_subtitle", "Dual Ghost Replay" },
            { "replay.lib.tab_server_full", "Server Replays" },
            { "replay.lib.tab_server", "Server" },
            { "replay.lib.tab_local", "Local" },
            { "replay.lib.tab_local_count", "My Local ({0})" },
            { "replay.lib.refresh", "Refresh" },
            { "replay.lib.help", "Help" },
            { "replay.lib.search", "Search" },
            { "replay.lib.get_play", "Get & Play" },
            { "replay.lib.upload_btn", "Retry Uploads" },
            { "replay.lib.upload_btn_count", "Retry Queue ({0})" },
            // 导入导出卡片、列表表头与输入框占位
            { "replay.lib.box_server", "Browse & Download by ID" },
            { "replay.lib.box_import", "Import & Share Local Files" },
            { "replay.lib.import_file", "Import" },
            { "replay.lib.import_batch", "Batch Import Folder" },
            { "replay.lib.open_import", "Import Folder" },
            { "replay.lib.open_export", "Export Folder" },
            { "replay.lib.import_tip", "Import .pcrep tracks from friends (auto-favorited to protect from LRU cleanup)" },
            { "replay.lib.col_main", "Players / Track & Time Info" },
            { "replay.lib.col_actions", "Actions" },
            { "replay.lib.ph_search", "Room (e.g. T8ZJ8X) / player / SteamID..." },
            { "replay.lib.room_tag", "<color=#3B82F6>[Room {0}]</color>   " },
            { "replay.lib.search_room_hint", "Searched public replays by room {0}" },
            { "replay.lib.search_local_hint", "Filtered local replays by '{0}' ({1} found)" },
            { "replay.lib.empty_local_filter", "No local replays match this room / match ID filter" },
            { "replay.lib.ph_local_filter", "Filter local: room / ROOM|SEED / player name..." },
            { "replay.lib.ph_matchkey", "Match key: ROOM|SEED (e.g. ABC123|12345)" },
            { "replay.lib.ph_filepath", "Full path to a .pcrep file..." },
            // 在线列表与本地库加载/空态/汇总
            { "replay.lib.loading_server", "Loading server replay list..." },
            { "replay.lib.load_fail", "Failed to load server list: {0}" },
            { "replay.lib.loaded_empty", "Server replay list loaded: no public replays found" },
            { "replay.lib.loaded_count", "Loaded {0} public replays" },
            { "replay.lib.empty_server", "No server replays found" },
            { "replay.lib.empty_local", "No local replays yet" },
            { "replay.lib.empty_server_sub", "Search by player name or SteamID, or paste a match key below.\nFinished matches are recorded and listed here once uploaded." },
            { "replay.lib.empty_local_sub", "Finished matches are recorded automatically.\nYou can also import a friend's .pcrep file in \"Import & Share Local Files\" above." },
            { "replay.lib.summary_server", "{0} public replays" },
            { "replay.lib.summary_local", "Local {0}  ·  Pending {1}" },
            // 回放条目副信息与操作按钮
            { "replay.lib.sub_full_2p", "Full 2P" },
            { "replay.lib.sub_pov_only", "{0} POV only" },
            { "replay.lib.solo_pov_title", "{0} (Solo POV)" },
            { "replay.lib.sub_remote", "{0}  ·  Seed {1}  ·  {2}  ·  Time {3}  ·  {4}" },
            { "replay.lib.downloads", "{0} downloads" },
            { "replay.lib.sub_local", "{0}  ·  Seed {1}  ·  {2} POV{3}  ·  {4}  ·  {5}" },
            { "replay.lib.sub_own_tag", "  ·  Own" },
            { "replay.lib.btn_watch", "Watch" },
            { "replay.lib.btn_play_local", "Play Local" },
            { "replay.lib.btn_update_watch", "Update" },
            { "replay.lib.btn_cached", "Cached" },
            { "replay.lib.btn_get_2nd", "Get 2nd" },
            { "replay.lib.btn_download_only", "Download" },
            { "replay.lib.btn_favorite", "Save" },
            { "replay.lib.btn_favorited", "Saved" },
            { "replay.lib.btn_export", "Export" },
            { "replay.lib.btn_delete", "Delete" },
            // 收藏、导出、删除、下载与导入反馈
            { "replay.lib.fav_added", "Favorited against auto-cleanup" },
            { "replay.lib.fav_removed", "Removed from favorites" },
            { "replay.lib.exported", "Exported: {0}" },
            { "replay.lib.confirm_delete", "Delete this local replay?\n{0} ({1})" },
            { "replay.lib.deleted", "Deleted local replay {0}" },
            { "replay.lib.corrupted", "Local replay file is missing or corrupted." },
            { "replay.lib.launch_fail_title", "Cannot Play Replay" },
            { "replay.lib.empty_key", "Empty match key" },
            { "replay.lib.downloading", "Downloading replay {0} ..." },
            { "replay.lib.download_fail", "Download failed: {0}" },
            { "replay.lib.pkg_unreadable", "Downloaded package unreadable" },
            { "replay.lib.saved_local", "Saved to local library: {0}" },
            { "replay.lib.invalid_key", "Enter a valid ROOM|SEED match key (copy it from the match detail page on the website)." },
            { "replay.lib.file_not_found", "File not found: {0}" },
            { "replay.lib.imported_ok", "Imported & favorited: {0}" },
            { "replay.lib.import_fail", "Import failed: {0}" },
            { "replay.lib.import_batch_ok", "Imported {0} replay files!" },
            { "replay.lib.import_empty", "No .pcrep files in import folder yet — opening it now." },
            { "replay.lib.upload_pump", "Upload pump triggered. Pending items: {0} half-track(s)." },
            // 回放库使用说明
            { "replay.lib.help_title", "Replay Library Guide" },
            { "replay.lib.help_msg", "[Controls]\nSpace Pause · Tab Switch racer · F Attach/Free cam · H Toggle bar\nScroll 0-80m zoom (0 = 1st person) · Mouse Look · Right-click Reset view · Left/Right Arrows ±5s · Esc Exit\nFree fly: W/S move along view direction · Q/E or Ctrl up/down\n\n[Two-player Tracks]\nEach racer uploads their own half-track, paired by ROOM|SEED. If only 1 POV is listed, the other player hasn't uploaded yet. Use 'Get 2nd' or 'Update' later to merge the second view.\n\n[Sharing .pcrep]\nExport saves a .pcrep file in your export folder. Share it with friends — they can paste the path or drop it into the import folder." },
            // 回放启动、地图集校验与退出确认错误
            { "replay.err.empty_pkg", "Replay package is empty or has no valid tracks" },
            { "replay.err.file_launch", "Failed to start replay from file: {0}" },
            { "replay.err.merged_empty", "No valid replay tracks after merging" },
            { "replay.err.mapset_mismatch", "Replay mapset differs from the current game version (map slots changed across versions). Loading stopped to keep trajectories aligned." },
            { "replay.err.slot_refused", "Map slot validation rejected replay: {0}" },
            { "replay.err.no_main_menu", "Main menu scene instance not found; cannot launch offline replay map" },
            { "replay.err.map_timeout", "Timed out loading the replay map" },
            { "replay.err.confirm_exit", "Exit the current replay?" },
            { "replay.err.download_http", "Download failed (HTTP {0}): {1}" },
            { "replay.err.http_status", "Download failed: HTTP {0}" },
            { "replay.err.not_found", "Replay not hosted on server yet (may not be uploaded or past retention)" },
            { "replay.er.summit", "Summit finish" },
            { "replay.er.died", "Player death" },
            { "replay.er.forfeit", "Forfeit" },
            { "replay.er.left", "Player left" },
            { "replay.er.dc", "Disconnect loss" },
            { "replay.er.timeout", "Timeout" },
            { "replay.er.void", "Void" },
            { "replay.er.unknown", "Unfinished" },
            { "replay.err.pkg_parse", "Failed to parse replay package: {0}" },
            { "replay.err.list_parse", "Failed to parse replay list: {0}" },

            // ==================== 14. PCSR 手册（Handbook） ====================
            // 窗口框架 → Tab1 快速开始 → Tab2 赛制与规则 → Tab3 模组设置（handbook.set.* 非开发者项全部集中于此） → Tab4 关于 PCSR
            // 窗口标题、页签与底部云端/版本状态栏
            { "handbook.window.title", "PCSR Handbook" },
            { "handbook.tab.quick", "Getting Started" },
            { "handbook.tab.rules", "Rules & Modes" },
            { "handbook.tab.settings", "Settings" },
            { "handbook.tab.about", "About PCSR" },
            { "handbook.footer.cloud.online", "Cloud connected" },
            { "handbook.footer.cloud.unconfigured", "Cloud not configured" },
            { "handbook.footer.cloud.outdated", "Update available" },
            { "handbook.footer.cloud.blocked", "Update required" },
            { "handbook.footer.cloud.unknown", "Cloud status unknown" },
            { "handbook.footer.version", "PeakCSR v{0}" },
            { "handbook.footer.env", "Game {0} · Mapset {1}" },
            { "handbook.footer.env.unknown", "Game -- · Mapset --" },
            // ---- Tab 1 快速开始 ----
            { "handbook.quick.step1", "1. Open the Ranked Hub\nClick the \"PCSR 1v1\" sign at the top of the signpost on the right side of the main menu, or press F10 anytime to open / close the Ranked Hub." },
            { "handbook.quick.step2", "2. Pick a ruleset and start matching\nIn the \"Ruleset & Room\" box at the top left, choose a mode (Full Peak / Hardcore Ascent / Biome Sprint) and ascent level, optionally pick a playstyle, confirm \"● Rated\" is on, then click \"Queue PCSR 1v1 Live Ranked\" at the top right to search for or create a room automatically." },
            { "handbook.quick.step3", "3. Practice while queuing - no more waiting idle\nBored of waiting for an opponent? Flip the rated switch to \"○ Practice (unrated)\" and click Start Practice to drop into an offline solo run! In the background we keep watching the ranked lobby - once an opponent is found, a 3-second countdown appears and you are taken back online to complete the handshake and start the ranked match, with your rated setting restored." },
            { "handbook.quick.step4", "4. Friend duels and in-match map reroll\n• Friend duel: click \"Create Private\" to generate a room code and share it, or type a code and click \"Join\". Private rooms are unrated by default - duel freely.\n• Map reroll: while running, press F10 and click \"Vote Reroll Map\". If your opponent agrees within 30 seconds, the match is voided (no ELO) and after 3 seconds both players return to the main menu and auto re-queue with the same ruleset, preferring the original opponent. Ruleset switching, cancelling and forfeiting are locked during this flow." },
            { "handbook.quick.step5", "5. Profile and hotkeys\n• Click \"My Profile\" in the title bar to set your PCSR nickname, country flag, favorite / least favorite biome, and view per-segment PBs plus your theoretical full-peak best time (BPT).\n• Hotkeys: F10 toggle the ranked window | Esc close the current popup | Y open/close chat input (Tab switches channel while typing)." },
            { "handbook.quick.step6", "6. Chat, Inbox and Global Broadcasts\n• The bottom-left chat messages stay visible on the main menu too. Press Y to open the input and use the pills above it to switch between Global / Room: Global talks to everyone online, while Room is only for players in your current room.\n• The Inbox button in the title bar receives official notices and update announcements, with clean Markdown formatting." },
            // ---- Tab 2 赛制与规则 ----
            { "handbook.rules.modes.title", "1. Three core modes, playstyles and ELO multipliers" },
            { "handbook.rules.modes.body", "• Full Peak: a complete summit speedrun from the shore to the top. Supports Tenderfoot and Standard Peak difficulty.\n• Hardcore Ascent: take on the full peak under the punishing modifiers of Ascent 1 through 8! The higher the difficulty, the higher the ELO multiplier and the win floor.\n• Biome Sprint: a single random biome segment for a short, explosive dash. Settlement multiplier is chosen by route: route 1 (Shore) 0.16x, route 2 (Tropics/Roots) 0.20x, route 3 (Alpine/Mesa) 0.26x, route 4 (Caldera/Gloom) 0.40x.\n  Note: Ascent 8 sprints never roll Caldera / Kiln / Gloom / Citadel, because that route has no exit campfire while the peak is locked behind the Nadir at Ascent 8. On Ascent 4-7 that route always spawns one flare at the peak so the run can still be finished.\n• Playstyle · Pure Body: no luggage or statues may be opened; you climb using only natural world spawns (e.g. bounce shrooms, magic beans) and pure skill. Gems and amulets can be picked up but their abilities cannot be activated, while inserting amulets into statues to trade for the Scout's Honor is still allowed. Pure Body has its own matchmaking pool and PB ledger, and an ELO base-score multiplier of 1.20x." },
            { "handbook.rules.mult.col1", "Difficulty" },
            { "handbook.rules.mult.col2", "ELO Mult" },
            { "handbook.rules.mult.sprint_r1", "Biome Sprint · Route 1 (Shore)" },
            { "handbook.rules.mult.sprint_r2", "Biome Sprint · Route 2 (Tropics/Roots)" },
            { "handbook.rules.mult.sprint_r3", "Biome Sprint · Route 3 (Alpine/Mesa)" },
            { "handbook.rules.mult.sprint_r4", "Biome Sprint · Route 4 (Caldera/Gloom)" },
            { "handbook.rules.mult.sprint_remap", "Biome Sprint ascent mapping: Ascent 4 uses the Ascent 3 multiplier (1.18x), Ascent 8 uses the Ascent 7 multiplier (1.60x); other formats are unaffected." },
            { "handbook.rules.fair.title", "2. Core match rules (blind run + sudden death)" },
            { "handbook.rules.fair.body", "• Blind run and privacy: until the result is settled, map number, biome name and seed are fully hidden; during the run the opponent's 3D ghost model and hotbar are hidden, so no memorising the seed and no following the route.\n• Sudden death: no revives in ranked at all! If your opponent dies, clicks forfeit, or presses Esc to return to the main menu, you win immediately. If both peak within 16ms (one frame of sampling resolution) of each other, it counts as a simultaneous peak tie and the match is voided with no rating change.\n• 60s opening protection: reroll votes, draw votes, forfeit and Esc quit all unlock 60 seconds after the match starts, to stop instant forfeits and quits.\n• Disconnect handling: if the connection drops mid-match, a 30-second reconnect window opens; if the disconnected side trails by more than 20%, the match is settled as a loss (winner gains ELO normally, loser loses normally), otherwise it is still voided." },
            { "handbook.rules.elo.title", "3. Zero-sum ELO, progress compensation and tiers" },
            { "handbook.rules.elo.body", "• Vanilla score inheritance: on your first PCSR match, your PEAK RANKED historical ELO is soft-converted into a starting seed score (clamped to 850 - 1500). Your first 10 matches are placements, where rating swings are larger.\n• Progress compensation: it is not only about winning or losing! The further ahead the winner peaks, the larger the bonus, maxing out at a 25% progress gap (+6 on full-peak, +2 on biome sprint); if the loser climbed past 30% they get a near-miss discount based on completion and height difference!" },
            { "handbook.rules.tiers.caption", "Six tiers (with three subdivisions each):" },
            { "handbook.rules.tiers.col1", "Tier" },
            { "handbook.rules.tiers.col2", "Threshold" },
            { "handbook.rules.tiers.col3", "Subdivisions" },
            { "handbook.rules.tiers.range", "{0} - {1}" },
            { "handbook.rules.tiers.top", "{0}+" },
            { "handbook.rules.tiers.nodiv", "no subdivisions" },
            { "handbook.rules.tiers.div", "I {0}+ / II {1}+ / III {2}+" },
            { "handbook.rules.record.title", "4. Full PB tracking and post-match split comparison" },
            { "handbook.rules.record.body", "• Full PB tracking: best times for standard full-peak, Ascent 7 / Ascent 8 PB, single-biome sprints, and every segment along the climb; Standard and Pure Body keep separate ledgers, switchable by playstyle on the profile card, with best/average toggle, all timed to the millisecond and stamped with the date achieved. Breaking one also pops a banner. The global average leaderboard requires at least 10 valid samples.\n• Best-time projection: your fastest segment PBs are stacked layer by layer to work out the theoretical full-peak limit (BPT) and the current best route.\n• Post-match split comparison: a report appears the instant the result is settled, listing each segment's time for both players side by side along with cumulative times and deltas. With progress-bar animation and a rolling ELO counter, you can see at a glance how the match was won and where it slipped away." },
            { "handbook.rules.anti.title", "5. Fair play and anti-boosting" },
            { "handbook.rules.anti.body", "• Anti-boosting: counting settled matches back from this match's start time, the 3rd match against the same opponent within 20 minutes has half rating weight, and from the 4th match on no ELO is settled at all; when the rating gap exceeds 650 the weight is also halved.\n• Malicious exploit blocking: two physics exploits that break speedrun balance are blocked in ranked. Triggering an exploit or tampering with the client voids the match and is recorded in the cloud penalty ledger.\n• Behavior penalties: ending a match via forfeit/quit/disconnect-loss within the first 120 seconds, or repeatedly initiating reroll/draw votes early, is tracked by behavior detection. Unmarked accounts get a warning on the 2nd strike within a 2-hour window and are marked with a 30-minute match cooldown on the 3rd; marked accounts get a warning on the 1st strike and a cooldown on the 2nd, escalating through 6h / 24h / 3d / 7d / 14d. Relevant notices can be viewed in the Inbox." },
            { "handbook.rules.social.title", "6. Global Chat, Official Notices & Highlights" },
            { "handbook.rules.social.body", "• Dual-channel chat: press Y to type, then press Tab or click the pills above to switch Global / Room. Global connects to PCSR's public chat service (with local echo fallback offline); up to 200 chat lines can be scrolled back while typing.\n• Official notices: cloud notices appear in the Inbox, and urgent maintenance or update notices also pop a top-screen banner with a chime.\n• Global highlights: in the Global channel you can see community highlights—photo finishes (≤ 2.5s gap), personal PBs on Full-Peak / Pure Body Full-Peak / Ascent 7 / Ascent 8, new World Top 1 records on those and all segment PBs, and promotions to Alpinist or Sherpa.\n• Privacy & controls: highlights only trigger after public rated matches settle and never contain seeds or map indices. Toggle chat, sounds, highlights or sharing your own highlights anytime in Mod Settings → Global Chat." },
            // ---- Tab 3 模组设置：常规 / 云端接入点 / 高级诊断 ----
            { "handbook.set.sec.regular", "General" },
            { "handbook.set.sec.cloud", "Cloud endpoint" },
            { "handbook.set.sec.advanced", "Advanced · Diagnostics" },
            { "handbook.set.sec.advanced.hint", "The options below are for troubleshooting only. Keep the defaults for normal play." },
            { "handbook.set.lang.title", "UI language" },
            { "handbook.set.lang.desc", "Default UI language at game launch. You can also switch languages right here anytime in-game; it takes effect immediately." },
            { "handbook.set.lang.on", "简体中文" },
            { "handbook.set.lang.off", "English" },
            { "handbook.set.menukey.title", "Ranked hub hotkey" },
            { "handbook.set.menukey.desc", "Press this key to toggle the PCSR Ranked Hub. Default is F10." },
            { "handbook.set.sfx.title", "Enable PCSR sound effects" },
            { "handbook.set.sfx.desc", "Master switch for countdown, win/loss, vote, PB break, banner and button click sounds." },
            { "handbook.set.vol.title", "SFX volume" },
            { "handbook.set.vol.desc", "Volume multiplier for PCSR sounds, applied on top of the game's own SFX slider." },
            { "handbook.set.streamer.title", "Streamer mode" },
            { "handbook.set.streamer.desc", "Replace opponents' IDs in the in-game HUD with a randomized alias. Local display only; ratings and uploads are untouched." },
            { "handbook.set.toggle.on", "On" },
            { "handbook.set.toggle.off", "Off" },
            { "handbook.set.key.capture", "Press a key..." },
            // 云端接入点
            { "handbook.set.endpoint.title", "Endpoint" },
            { "handbook.set.endpoint.desc", "Which backend the mod talks to. Takes effect immediately, no restart needed." },
            { "handbook.set.endpoint.auto", "Auto (recommended)" },
            { "handbook.set.endpoint.direct", "Direct Cloudflare" },
            { "handbook.set.endpoint.legacy", "Legacy self-hosted tunnel" },
            { "handbook.set.endpoint.note", "Only affects PCSR ladder cloud services (leaderboards, profiles, match report uploads); room connections are unaffected. Auto (recommended) = prefers the official priority relay (directly reachable in mainland China) and switches to Cloudflare official direct when unreachable. Direct Cloudflare = requires your own proxy. Legacy self-hosted tunnel = early backup node, no longer guaranteed to work." },
            // 高级诊断日志窗口（整组保留条件编译）
#if PCSR_DEV
            { "handbook.set.logopen.title", "Open live log window on startup" },
            { "handbook.set.logopen.desc", "Launch an extra terminal window tailing the BepInEx log when the game starts." },
            { "handbook.set.logfilter.title", "Live log shows PCSR lines only" },
            { "handbook.set.logfilter.desc", "Keep only lines containing [PeakCSR] to locate issues fast." },
            { "handbook.set.logkey.title", "Log window hotkey" },
            { "handbook.set.logkey.desc", "Hold Ctrl together with this key, i.e. Ctrl + key. Default is F9." },
#endif
            // ---- Tab 3 模组设置：全服聊天室 ----
            { "handbook.set.sec.chatroom", "Global Chat" },
            { "handbook.set.chatroom.hint", "Chat messages stay visible on the Title screen. Press Y to open the input, then press Tab or click the Global / Room pills above the chat box to switch channels. Room channel requires an active room." },
            { "handbook.set.gchat.title", "Global Lobby Chat" },
            { "handbook.set.gchat.desc", "Connect to the public global chat channel to talk with other PCSR players." },
            { "handbook.set.gsfx.title", "Global Chat Sounds" },
            { "handbook.set.gsfx.desc", "When enabled: chat chime for player messages and highlight broadcasts. Still respects the master SFX toggle." },
            { "handbook.set.ghl.title", "Show Global Highlights" },
            { "handbook.set.ghl.desc", "Show photo finishes, PBs, World Top 1 records, promotions, and fair-play notices in Global Chat." },
            { "handbook.set.sharehl.title", "Share My Highlights" },
            { "handbook.set.sharehl.desc", "Allow broadcasting my highlights to Global Chat. Turn off to spectate others' highlights only." },
            // ---- Tab 3 模组设置：观战与回放 ----
            { "handbook.set.sec.spectator", "Spectator Settings" },
            { "handbook.set.spectator.hint", "Scroll the mouse wheel while spectating to zoom; Tab cycles players and F toggles attach/free flight. All options below apply immediately at runtime." },
            { "handbook.set.spec.world.title", "Sync World Items & Structures" },
            { "handbook.set.spec.world.desc", "Mirrors items dropped or placed by racers in spectator view (loose items, bounce shrooms, ropes, chains, beanstalks, scout cannons, anti-gravity spheres, opened luggage and clone-gun beams). Disable to show only racers and held items." },
            { "handbook.set.spec.showall.title", "Show All Racers' Placements" },
            { "handbook.set.spec.showall.desc", "Off: only the followed racer's placed items and opened luggage appear, keeping scenes clean. On: placements from both racers are shown together with slight tinting (luggage open state still follows the current racer)." },
            { "handbook.set.spec.numb.title", "Sync Numb HUD Mask" },
            { "handbook.set.spec.numb.desc", "When the followed racer is Numb, hides the native stamina bar and shows the mushroom hallucination overlay. Exiting spectate or toggling this off restores the bar immediately." },
            { "handbook.set.spec.blind.title", "Sync Blind Whiteout" },
            { "handbook.set.spec.blind.desc", "Shows the blind whiteout overlay while attached in first-person when the followed racer is blinded (off by default; still reduced by the game's Photosensitive setting)." },
            { "handbook.set.spec.dist.title", "Default Attach Distance" },
            { "handbook.set.spec.dist.desc", "Initial camera distance when entering spectator mode, switching racers with Tab, or re-attaching with F: 0 attaches directly in first person (default), 9 is the standard follow distance." },
            { "handbook.set.spec.fp.title", "Zero-Zoom First-Person Look" },
            { "handbook.set.spec.fp.desc", "When enabled: at minimum zoom distance (0), the camera adopts the followed racer's live look direction and mouse look is suppressed. Zooming out restores free mouse look. On by default." },
            { "handbook.set.spec.itemop.title", "First-Person Held Item Opacity" },
            { "handbook.set.spec.itemop.desc", "Opacity of the followed racer's held item while spectating. Rendered with original item materials; 100% (fully opaque) by default." },
            { "handbook.set.spec.hud.title", "Sync Native HUD" },
            { "handbook.set.spec.hud.desc", "Mirrors the followed racer's stamina, extra stamina, afflictions, hotbar and backpack onto the game's native HUD while attached. Free-flight camera is not affected." },
            { "handbook.set.spec.hudsfx.title", "Spectator Low-Stamina Sound" },
            { "handbook.set.spec.hudsfx.desc", "While native HUD sync is active, play the low-stamina alert sound when the spectated racer runs out of stamina for extra immersion." },
            { "handbook.set.spec.noui.title", "No UI (Clean View)" },
            { "handbook.set.spec.noui.desc", "Off by default. Hides the bottom-left native stamina/affliction bar and bottom-right hotbar/backpack during live spectating and replays for clean recording or pure viewing." },
            { "handbook.set.spec.nouitop.title", "No UI Also Hides Timer & Status Sync" },
            { "handbook.set.spec.nouitop.desc", "On by default, active only when No UI mode is enabled: also hides the top-left timer card and top-right status sync panel. Turn off to keep timer/status while hiding native stamina and inventory bars." },
            { "handbook.set.replay.defog.title", "Replay Defog" },
            { "handbook.set.replay.defog.desc", "On by default. Clears distance fog and the fake far mountain during replays. Turn off to keep native map fog, synced to the followed racer's biome and campfire reveal state." },
            // ---- Tab 4 关于 PCSR ----
            { "handbook.about.why.title", "Why was PeakCSR made?" },
            { "handbook.about.why.body", "PEAK RANKED gave PEAK an excellent timing and networking framework, but its ranked mode (Ghost Duel) is only an asynchronous race against recorded ghosts, while the real head-to-head Live Race is an unrated casual lobby.\nInspired by MCSR (Minecraft Speedrunning Ranked), PeakCSR fuses same-seed live 1v1 racing, sudden-death mind games and a zero-sum ELO global ladder into one experience - to restore the purest, most heart-pounding speedrun competition!" },
            { "handbook.about.data.title", "Data safety and play tips" },
            { "handbook.about.data.body", "• Offline-safe, no lost rating: every match report and personal best has a local archive and a pending-upload queue. Even if the network hiccups at settlement, it is re-submitted in the background once the connection recovers.\n• Multi-layer settlement verification: results combine dual-client consensus, self-reported losses, and authoritative room snapshots on PCSR's own server. Disputed wins lacking server verification or consensus are voided (no rating change) rather than credited from a single claim.\n• Network advice: the ladder cloud uses the official priority relay by default (no proxy needed in mainland China); PCSR ranked rooms use our own room server, while vanilla RANKED leaderboards and casual lobbies connect directly to RANKED official servers, so they never compete for bandwidth." },
            { "handbook.about.credit.title", "Credits, Dependencies & Thanks" },
            { "handbook.about.credit.body", "• Mod author: DBJD-CR\n• Special thanks: @芜狐huly for reporting and testing a large number of bugs, without which the mod would not be this stable.\n• Thanks to @ThomasAusHH's PEAK RANKED for the outstanding Live Race networking and native UI foundation, and to the MCSR (Minecraft Speedrunning Ranked) community for the ruleset inspiration.\n• Runtime dependencies: BepInEx 5.4.75301 (LGPL-2.1) | Harmony / HarmonyX (MIT) | Newtonsoft.Json (MIT) | PEAK RANKED 1.6.0 (Live Race networking and native UI components).\n• Third-party assets: country flags from Twemoji (CC-BY 4.0); sound effects from Minecraft Java Edition (© Mojang/Microsoft); website font Darumadrop One (SIL OFL 1.1); website item/status icons, vanilla item prefab names and mechanic tips derived from PEAK game data (© Landfall). These third-party assets are not covered by this project's AGPL-3.0 license.\n• License: GNU AGPL-3.0. This mod is completely free - do not repack or resell it, and do not use the mod or its assets commercially." },
            { "handbook.about.portal.title", "Community, Portal & Feedback" },
            { "handbook.about.portal.body", "Questions, suggestions and bug reports are all welcome - open an issue on GitHub or join the QQ group. Anti-cheat details live in the repo at docs/PCSR_ANTI_CHEAT.md.\nClick any link below to open it in your system browser; if the browser does not open, hit Copy and paste it manually." },
            { "handbook.about.portal.site", "Open the PeakCSR Ladder portal" },
            { "handbook.about.portal.github", "Open the GitHub repository" },
            { "handbook.about.portal.afdian", "Open the Afdian page" },
            { "handbook.about.portal.qq", "Copy QQ group ID" },
            { "handbook.about.portal.qq_hint", "QQ group: 2158085874" },
            { "handbook.about.portal.qq_qr", "Scan the QR code below to join the PCSR community group:" },
            { "handbook.about.sponsor.title", "Support the project" },
            { "handbook.about.sponsor.body", "PeakCSR is a completely free open-source project with no paid unlocks, and nothing is gated behind donations.\nIf this mod made your ranked climbs more fun, you are welcome to buy the author a coffee through the channels below - donations are entirely voluntary and never affect gameplay." },
            { "handbook.about.sponsor.afdian", "Afdian (recommended, leave a note)" },
            { "handbook.about.sponsor.wechat", "WeChat Pay QR code (scan to pay any amount)" },
            { "handbook.about.sponsor.missing", "(QR code resource missing)" },
            { "handbook.about.notice.title", "Disclaimer" },
            { "handbook.about.notice.affiliation", "PeakCSR is an independent add-on mod and is not affiliated with or endorsed by ThomasAusHH (author of PEAK RANKED) or Landfall. All credit for the underlying Live Race infrastructure belongs to ThomasAusHH." },
            { "handbook.about.notice.sfx", "All countdown, match event, and UI sounds in this mod are sourced from Minecraft (Java Edition), © Mojang Synergies AB / Microsoft.\nThey are used in this free, non-commercial fan work and remain the property of their respective rights holders.\nThis mod only redistributes them as-is for in-mod playback; no ownership is claimed.\nIf you are a rights holder and have concerns, please open an issue or contact me directly and I will address it promptly." },
            { "handbook.about.notice.credits", "View full Third-Party Notices document" },

            // ==================== 15. 开发者面板与调试预览 ====================
            // 开发者解锁区、PB 条/行为条/高优通告预览入口（对应预览内容见 06/07/10/11 业务区）
            { "handbook.set.sec.dev", "Developer" },
            { "handbook.set.dev.hint", "Enter the developer password to unlock the debug area." },
            { "handbook.set.dev.pass", "Developer password" },
            { "handbook.set.dev.pass.desc", "Stays unlocked for this session; you will need to re-enter it after restarting the game." },
            { "handbook.set.dev.submit", "Unlock" },
            { "handbook.set.dev.ok", "Developer tools unlocked" },
            { "handbook.set.dev.bad", "Incorrect password" },
            // PB 条预览（只读，不写台账）
            { "handbook.set.dev.preview", "PB toast preview (read-only, does not touch the ledger)" },
            { "profile.pb.allpeak", "Standard Full-Peak PB" },
            { "handbook.set.dev.pb.ascent", "Ascent PB" },
            { "profile.pb.col_sprint", "SPRINT PB" },
            { "profile.pb.col_segment", "SEGMENT PB" },
            { "handbook.set.dev.pb.purebody_allpeak", "Pure Body Full-peak PB" },
            { "handbook.set.dev.pb.purebody_ascent", "Pure Body Ascent PB" },
            { "handbook.set.dev.pb.purebody_segment", "Pure Body Segment PB" },
            // 行为条预览
            { "handbook.set.dev.behavior.group", "Behavior bar & broadcast previews" },
            { "handbook.set.dev.behavior.warn", "Behavior bar: warning" },
            { "handbook.set.dev.behavior.cool", "Behavior bar: cooldown" },
            { "handbook.set.dev.behavior.marked_warn", "Behavior bar: marked warn (6h)" },
            { "handbook.set.dev.behavior.marked_cool", "Behavior bar: marked cooldown (24h)" },
            { "handbook.set.dev.behavior.malicious", "Behavior bar: malicious pull (3d)" },
            // 高优通告横幅预览按钮
            { "handbook.set.dev.broadcast", "Broadcast banner preview" }
        };

        public static CsrLanguage Current
        {
            get { return _current; }
            set
            {
                if (_current != value)
                {
                    _current = value;
                    Action h = OnLanguageChanged;
                    if (h != null) h();
                }
            }
        }

        public static event Action OnLanguageChanged;

        public static void Initialize(bool preferChinese = true)
        {
            _current = preferChinese ? CsrLanguage.ZhCn : CsrLanguage.EnUs;
            try
            {
                Loc.LanguageChanged += OnVanillaLanguageChanged;
            }
            catch
            {
            }
        }

        public static void ToggleLanguage()
        {
            _followVanilla = false;
            Current = (_current == CsrLanguage.ZhCn) ? CsrLanguage.EnUs : CsrLanguage.ZhCn;
        }

        public static void FollowVanillaLanguage()
        {
            _followVanilla = true;
            OnVanillaLanguageChanged();
        }

        private static void OnVanillaLanguageChanged()
        {
            if (!_followVanilla) return;
            try
            {
                ModLanguage lang = Loc.Current;
                if (lang == ModLanguage.ChineseSimplified || lang == ModLanguage.ChineseTraditional)
                {
                    Current = CsrLanguage.ZhCn;
                }
                else
                {
                    Current = CsrLanguage.EnUs;
                }
            }
            catch
            {
            }
        }

        private sealed class StoredTemplate
        {
            public string Key;
            public string Pattern;
            public int ArgCount;
        }

        private static Dictionary<string, string> _valueToKey;
        private static List<StoredTemplate> _storedTemplates;
        private static readonly Dictionary<string, string> _localizeCache = new Dictionary<string, string>(StringComparer.Ordinal);
        private static CsrLanguage _cacheLang = CsrLanguage.ZhCn;

        private static void EnsureReverseIndex()
        {
            if (_valueToKey != null) return;
            _valueToKey = new Dictionary<string, string>(StringComparer.Ordinal);
            _storedTemplates = new List<StoredTemplate>();
            foreach (KeyValuePair<string, string> kv in ZhStrings) RegisterReverse(kv.Key, kv.Value);
            foreach (KeyValuePair<string, string> kv in EnStrings) RegisterReverse(kv.Key, kv.Value);
            // 占位段越多的模板越具体, 排前面优先匹配, 避免被宽泛模板抢先吞掉长句
            _storedTemplates.Sort(delegate (StoredTemplate a, StoredTemplate b)
            {
                int cmp = b.ArgCount.CompareTo(a.ArgCount);
                return cmp != 0 ? cmp : b.Pattern.Length.CompareTo(a.Pattern.Length);
            });
        }

        private static void RegisterReverse(string key, string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            _valueToKey[value] = key;
            int firstBrace = value.IndexOf('{');
            if (firstBrace < 0) return;

            int maxArg = -1;
            MatchCollection ms = Regex.Matches(value, @"\{(\d+)\}");
            foreach (Match m in ms)
            {
                int idx = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (idx > maxArg) maxArg = idx;
            }

            System.Text.StringBuilder sb = new System.Text.StringBuilder(value.Length + 16);
            sb.Append('^');
            int pos = 0;
            bool[] used = new bool[maxArg + 1];
            foreach (Match m in ms)
            {
                sb.Append(Regex.Escape(value.Substring(pos, m.Index - pos)));
                int argIdx = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (!used[argIdx])
                {
                    sb.Append("([\\s\\S]*)");
                    used[argIdx] = true;
                }
                else
                {
                    // 同一参数多次出现时用反向引用保持一致
                    sb.Append("\\").Append(argIdx + 1);
                }
                pos = m.Index + m.Length;
            }
            sb.Append(Regex.Escape(value.Substring(pos))).Append('$');

            try
            {
                _storedTemplates.Add(new StoredTemplate { Key = key, Pattern = sb.ToString(), ArgCount = maxArg + 1 });
            }
            catch { }
        }

        // 把已存进字段/归档的旧译文按当前语言重新翻译; 非词条原文则原样返回
        public static string LocalizeStored(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return stored;
            if (_cacheLang != _current)
            {
                _localizeCache.Clear();
                _cacheLang = _current;
            }
            string cached;
            if (_localizeCache.TryGetValue(stored, out cached)) return cached;
            string result = TranslateStoredCore(stored);
            if (_localizeCache.Count > 4096) _localizeCache.Clear();
            _localizeCache[stored] = result;
            return result;
        }

        private static string TranslateStoredCore(string stored)
        {
            EnsureReverseIndex();
            string key;
            if (_valueToKey.TryGetValue(stored, out key)) return T(key);
            for (int i = 0; i < _storedTemplates.Count; i++)
            {
                StoredTemplate t = _storedTemplates[i];
                Match m = Regex.Match(stored, t.Pattern, RegexOptions.Singleline | RegexOptions.CultureInvariant);
                if (!m.Success || m.Groups.Count - 1 < t.ArgCount) continue;
                object[] args = new object[t.ArgCount];
                for (int g = 1; g <= t.ArgCount; g++) args[g - 1] = m.Groups[g].Value;
                string translated = T(t.Key, args);
                if (translated != stored) return translated;
            }
            return stored;
        }

        public static string T(string key)
        {
            if (string.IsNullOrEmpty(key)) return string.Empty;
            Dictionary<string, string> primary = (_current == CsrLanguage.ZhCn) ? ZhStrings : EnStrings;
            string val;
            if (primary.TryGetValue(key, out val)) return val;
            if (ZhStrings.TryGetValue(key, out val)) return val;
            if (EnStrings.TryGetValue(key, out val)) return val;
            return key;
        }

        public static string T(string key, params object[] args)
        {
            string raw = T(key);
            if (args == null || args.Length == 0) return raw;
            try
            {
                return string.Format(raw, args);
            }
            catch
            {
                return raw;
            }
        }
    }
}
