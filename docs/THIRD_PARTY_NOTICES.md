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
| 对局聊天 | `ChatNotify` | chat_notify.ogg | `entity.bee.exit` | `sounds/block/beehive/exit.ogg` |

#### 进阶事件

| PCSR 挂点 | PCSR 音效 ID | PCSR 文件 | 原版音效 ID | 原版文件路径 |
| --- | --- | --- | --- | --- |
| PB 突破 | `PbBreak` | pb_break.ogg | `entity.player.levelup` | `sounds/random/levelup.ogg` |
| 投票发起 / 通过 | `VoteStart` / `VotePass` | note_pling.ogg | `block.note_block.pling` | `sounds/note/pling.ogg` |
| 投票拒绝 | `VoteReject` | vote_reject.ogg | `entity.villager.no` | `sounds/mob/villager/no1~3.ogg` |
| 投票超时 | `VoteTimeout` | vote_timeout.ogg | `entity.villager.no` | `sounds/mob/villager/no1~3.ogg` |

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
