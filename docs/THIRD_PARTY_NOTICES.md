# 第三方资源声明

本项目包含以下第三方资源，其版权归原作者所有，此处按要求列明来源与许可。

## Twemoji（国旗图形）

- 来源：[Twemoji](https://github.com/twitter/twemoji)
- 用途：`assets/flags` 目录下的国旗位图，由 Twemoji `assets/72x72` 目录里的旗帜文件按 ISO 3166-1 alpha-2 重命名而来，编译时作为 EmbeddedResource 打进 `PeakCSR.dll`
- 版权：Copyright 2020 Twitter, Inc and other contributors
- 许可：图形部分采用 [CC-BY 4.0](https://creativecommons.org/licenses/by/4.0/)

本项目对原始素材的改动仅限于：重命名文件、按需删除不合适的条目、在运行时缩放显示。未修改图形内容本身。

## 取舍说明

为符合主权表述口径，以下条目未纳入资源包，并未随 mod 分发：

- 港澳台（`tw` / `hk` / `mo`）：统一归一为中国（`CN`）
- 非主权实体或地位未定地区（`un` / `eu` / `xk` / `aq`）
- 海外领地与特殊地理代码（`cp` / `dg` / `ea` / `ic` / `ta` / `ac` / `sh`）

## 音频素材声明

### PCSR 音效映射总表

#### 对局流程

| PCSR 挂点 | PCSR 音效 ID | PCSR 文件 | 原版音效 ID | 原版文件路径 |
| --- | --- | --- | --- | --- |
| 匹配成功 / 5 秒载图倒计时 | `MatchReady` | match_ready.ogg | `block.end_portal.spawn` | `sounds/block/end_portal/endportal.ogg` |
| 倒计时 3 | `CountTick` | note_pling.ogg | `block.note_block.pling` | `sounds/note/pling.ogg` |
| 倒计时 2 | `CountTick` | note_pling.ogg | `block.note_block.pling` | `sounds/note/pling.ogg` |
| 倒计时 1 | `CountTick` | note_pling.ogg | `block.note_block.pling` | `sounds/note/pling.ogg` |
| 倒计时 GO | `CountGo` | note_pling.ogg | `block.note_block.pling` | `sounds/note/pling.ogg` |
| 获胜 | `MatchWin` | match_win.ogg | `ui.toast.challenge_complete` | `sounds/ui/toast/challenge_complete.ogg` |
| 落败 | `MatchLose` | match_lose.ogg | `entity.warden.death` | `sounds/mob/warden/death_1~2.ogg` |
| 断线作废 | `Disconnect` | disconnect.ogg | `entity.enderman.teleport` | `sounds/mob/endermen/portal.ogg` |
| 对局内玩家聊天 / 全服大厅他人发言 | `ChatNotify` | chat_notify.ogg | `entity.bee.exit` | `sounds/block/beehive/exit.ogg` |

#### 进阶事件与公告播报

| PCSR 挂点 | PCSR 音效 ID | PCSR 文件 | 原版音效 ID | 原版文件路径 |
| --- | --- | --- | --- | --- |
| PB 突破 | `PbBreak` | pb_break.ogg | `entity.player.levelup` | `sounds/random/levelup.ogg` |
| 投票发起 / 通过 | `VoteStart` / `VotePass` | note_pling.ogg | `block.note_block.pling` | `sounds/note/pling.ogg` |
| 投票拒绝 | `VoteReject` | vote_reject.ogg | `entity.villager.no` | `sounds/mob/villager/no1~3.ogg` |
| 投票超时 | `VoteTimeout` | vote_timeout.ogg | `entity.villager.no` | `sounds/mob/villager/no1~3.ogg` |
| 行为警告 / 冷却提示条 | `VoteStart`（复用） | note_pling.ogg | `block.note_block.pling` | `sounds/note/pling.ogg` |
| 全服高优通告横幅 | `VoteStart`（复用） | note_pling.ogg | `block.note_block.pling` | `sounds/note/pling.ogg` |
| 管理后台秒级喊话横幅 | `VoteStart`（复用） | note_pling.ogg | `block.note_block.pling` | `sounds/note/pling.ogg` |
| 全服高光播报 | `VoteStart`（复用） | note_pling.ogg | `block.note_block.pling` | `sounds/note/pling.ogg` |

#### 界面

| PCSR 挂点 | PCSR 音效 ID | PCSR 文件 | 原版音效 ID | 原版文件路径 |
| --- | --- | --- | --- | --- |
| UI 按钮点击 | `UiClick` | ui_click.ogg | `ui.button.click` | `sounds/random/click.ogg` |
| UI 打开 | `UiOpen` | ui_open.ogg | `ui.toast.in` | `sounds/ui/toast/in.ogg` |
| UI 关闭 | `UiClose` | ui_close.ogg | `ui.toast.out` | `sounds/ui/toast/out.ogg` |

本模组中所有倒计时、对局事件及界面音效均取自《Minecraft（Java 版）》，版权归 Mojang Synergies AB / Microsoft 所有。
这些音效在本免费、非商业的同人作品中使用，其权利仍归原权利人所有。本模组仅将其原样打包用于模组内播放，不主张任何所有权。
如您是权利人且对此有疑问，请提交 Issue 或直接联系我，我会尽快处理。

## Darumadrop One（网站展示字体）

- 来源：[Darumadrop One](https://github.com/ManiackersDesign/darumadrop)
- 用途：`website/assets/fonts/DarumadropOne-Regular.woff`，用于模组官方网站门面的标题与横幅展示。
- 版权：Copyright 2020 The Darumadrop Project Authors，由 Maniackers Design 设计。
- 许可：采用 [SIL Open Font License 1.1](https://openfontlicense.org/open-font-license-official-text/)，许可原文见 `website/assets/fonts/OFL.txt`
- 说明：字体文件原样引入，未做字形修改。字体许可允许随软件免费分发，但不允许单独售卖字体本身。

## PEAK 原版美术资源（网站道具与状态图标）

- 来源：《PEAK》游戏客户端本体资源（`PEAK_Data/resources.assets` 中的 `ItemDatabase` 与 `Localized_Text`）
- 用途：
  - `website/assets/items/sprite.webp` 与 `website/assets/items/atlas.json`：读取游戏 `Item.UIData.icon` 的 512×512 贴图，缩放为 48×48 拼成的 WebP 雪碧图（192 个道具，16 列 × 12 行）；`atlas.json` 记录各道具的 itemID / prefab 名、官方简体中文名与图集切片位置。由 `website/src/core/items.js` 加载，用于门户网站实时观战页面的道具槽与额外手持槽。
  - `website/assets/status/` 下的 17 张 PNG：游戏本体异常状态与体力/死亡图标（`Injury`、`Hunger`、`Cold`、`Poison`、`Crab`、`Curse`、`Drowsy`、`Weight`、`Hot`、`Thorns`、`Spores`、`Web`、`Arrow`、`Petrify`、`FlyTrap`、`Stamina`、`Dead`）。由 `website/src/core/status-stats.js` 加载，用于实时观战、战报详情与攀登曲线的状态条及累计异常统计卡片。
- 版权：美术素材版权归原权利人（Landfall）所有。
- 说明：以上图标仅在本免费、非商业的同人作品（PeakCSR 门户网站）中用于展示对局遥测数据，图形未做内容修改（仅缩放与拼图），未主张任何所有权，不适用本项目的 AGPL-3.0 开源协议。如您是权利人且对此有疑问，请提交 Issue 或直接联系我，我会尽快处理。

## PEAK 原版数据与机制文本整理

- 来源：《PEAK》游戏客户端运行时的道具数据库（`ItemDatabase` prefab 名单）与游戏机制源码数值整理
- 用途：
  - `shared/vanilla-items.json`（同时内嵌为 `PeakCSR.vanilla-items.json` 随包分发）：按游戏版本分桶存放原版道具 prefab 名称字符串集合，用于排位赛中核对本机道具基线、识别非原版物品异常。仅包含英文标识符名称字符串，不含模型、贴图、音频或代码资产。
  - `assets/tips/vanilla-tips.txt`（内嵌为 `PeakCSR.vanilla-tips.txt`，并在首次运行时释放到 `BepInEx/config/PeakCSR/vanilla-tips.txt` 供玩家编辑）：由 AI 阅读《PEAK》游戏机制代码整理、再经人工润色的中文机制冷知识文本，用于开赛倒计时阶段在本地聊天框播报游戏小技巧。文本为整理转述，非游戏内官方文本逐字复制。
- 版权：游戏底层机制、数值设计与道具命名相关权利归《PEAK》原权利人（Landfall）所有。
- 说明：以上数据与整理文本仅在本免费、非商业的同人作品中用于反作弊基线校验与玩家引导，不适用本项目的 AGPL-3.0 开源协议。

## 开源框架与运行时组件（非打包资产，属依赖致谢）

以下组件不由本仓库重新分发其源码副本，而是通过 NuGet / BepInEx / 游戏运行时引用或由前置依赖提供，在此致谢并列明其许可：

| 组件 | 来源 | 用途 | 许可 |
| --- | --- | --- | --- |
| BepInEx 5 | [BepInex](https://github.com/BepInEx/BepInEx) | 模组加载框架与配置系统 (`BepInEx.dll`) | LGPL-2.1 |
| HarmonyLib (HarmonyX) | [BepInex/Harmony](https://github.com/BepInEx/HarmonyX) / [pardeike/Harmony](https://github.com/pardeike/Harmony) | 运行时方法补丁 (`0Harmony.dll`) | MIT |
| Newtonsoft.Json | [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json) | JSON 解析与序列化（使用游戏运行时自带程序集） | MIT |
| PEAK RANKED | Thunderstore: `PeakCode-PEAK_RANKED`（作者 ThomasAusHH） | 硬依赖前置：Live Race 房间/实时连接、计时、原生 UI 组件 | 版权归原作者所有，以原模组页面条款为准 |

本模组是独立于 `PEAK RANKED` 与 Landfall 的同人扩展，与 ThomasAusHH 及 Landfall 均无隶属或背书关系。
