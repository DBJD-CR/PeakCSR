<!-- markdownlint-disable MD028 -->
<!-- markdownlint-disable MD033 -->
<!-- markdownlint-disable MD041 -->

![PeakCSR](https://socialify.git.ci/DBJD-CR/PeakCSR/image?custom_description=%F0%9F%94%A5+%E4%B8%BA+PEAK+%E6%89%93%E9%80%A0%E7%9A%84+MCSR+%E9%A3%8E%E6%A0%BC%E7%9A%84+1v1+%E7%AB%9E%E9%80%9F%E6%8E%92%E4%BD%8D%E5%A4%A9%E6%A2%AF%E6%89%A9%E5%B1%95%E6%A8%A1%E7%BB%84&custom_language=C%23&description=1&font=Inter&forks=1&issues=1&language=1&name=1&owner=1&pattern=Formal+Invitation&pulls=1&stargazers=1&theme=Auto)

<div align="center">

简体中文 | [English](README_EN.md)

</div>

<p align="center">
  <img src="https://img.shields.io/badge/BepInEx-5.4.75301-orange?style=flat-square" alt="BepInEx 5.4.75301">
  <img src="https://img.shields.io/badge/PEAK__RANKED-1.6.0-ff69b4?style=flat-square" alt="PEAK_RANKED 1.6.0">
  <img src="https://img.shields.io/github/v/release/DBJD-CR/PeakCSR?label=Release&color=brightgreen" alt="Latest Release">
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-Standard%202.1-512BD4?style=flat-square" alt=".NET Standard 2.1">
  <img src="https://img.shields.io/badge/License-AGPL--3.0-blue?style=flat-square" alt="License AGPL-3.0">
  <img src="https://img.shields.io/badge/QQ群-2158085874-12B7F3.svg" alt="QQ群">
</p>

<p align="center">
  <a href="https://pcsr.dbjd.cafenya.top"><img src="https://img.shields.io/badge/门户网站-PeakCSR%20天梯-296BE6?style=for-the-badge" alt="PeakCSR 门户网站"></a>
  <a href="https://afdian.com/a/pancakeslabs"><img src="https://img.shields.io/badge/Afdian!-%234ea94b.svg?style=for-the-badge&logo=coffee&logoColor=white" alt="Afdian"></a>
</p>

> [!TIP]
> **🧋 如果 PeakCSR 给你带来了更好的游戏竞速体验，欢迎到 [爱发电](https://afdian.com/a/pancakeslabs) 请作者喝一杯奶茶。**
> 本模组完全免费、无任何付费解锁，赞助纯属自愿，不会影响任何游戏内容与更新节奏。也可以直接访问 [PeakCSR 门户网站](https://pcsr.dbjd.cafenya.top) 查看实时天梯。

[![Moe Counter](https://count.getloli.com/get/@DBJD-CR9?theme=moebooru)](https://github.com/DBJD-CR/PeakCSR)
<img width="256" height="256" align="right" alt="logo" src="https://github.com/user-attachments/assets/f4df664b-37f0-4f9b-b87c-535342a74d1a" />

---

# 🏔️ PeakCSR (PEAK Competitive Speedrun Ranked)

一个为《PEAK》打造的 MCSR 风格的实时同种子 1v1 同步竞速排位天梯扩展模组。

## 🧭 快速导航

- [🎯 为什么选择 PCSR？](#-为什么选择-pcsr)
- [✨ 核心功能特性](#-核心功能特性)
- [⚔️ 赛制、段位与零和 ELO 评分体系](#️-赛制段位与零和-elo-评分体系)
- [🏋️ 边练边排：离线练习与无缝交棒](#️-边练边排离线练习与无缝交棒)
- [📊 PB 台账与 BPT 推算](#-pb-台账与-bpt-推算)
- [🛡️ 公平竞赛设计调整](#️-公平竞赛设计调整)
- [☁️ 云端全服天梯与多重结算验证](#️-云端全服天梯与多重结算验证)
- [💬 全服聊天室、通告与高光播报](#-全服聊天室通告与高光播报)
- [🎮 界面导航与快捷键操作说明](#-界面导航与快捷键操作说明)
- [💡 模组使用建议与网络说明](#-模组使用建议与网络说明)
- [⚙️ 配置文件与模组设置](#️-配置文件与模组设置)
- [📦 安装与本地构建指南](#-安装与本地构建指南)
- [📄 开源协议、第三方资源与致谢](#-开源协议第三方资源与致谢)

---

## 🎯 为什么选择 PCSR？

对比 **MCSR（Minecraft Speedrunning Ranked）**，原版 `PEAK RANKED (v1.6.0)` 虽然构建了优秀的底层联机与计时设施，却唯独缺失了速通竞技最核心的灵魂——**实时同步 1v1 排位天梯**：

- **原版排位（1v1 Ghost Duel）只是异步打幽灵录像**：玩家匹配的只是别人留下的历史幽灵录像，毫无实时同屏博弈的紧张刺激感；甚至采用**非零和 ELO** 机制（对手离线睡觉时，幽灵录像被打败并不会掉分），缺乏真正的天梯对抗含金量。
- **原版实时赛（Live Race）只是不计分的娱乐自定义房**：虽然做好了同种子实时同屏、对手幽灵同步与基础防作弊，却被定位为最多 32 人的娱乐房，既没有自动排位队列，也没有零和 ELO 结算与段位晋升。

`PeakCSR (PCSR)` 站在原版 `Live Race` 坚实的基础设施之上，将实时同屏竞速与严密的零和排位天梯深度融合，补齐了《PEAK》速通社区最渴望的竞技拼图！

### 🆚 PCSR vs 原版 PEAK RANKED 全维度对比

| 对比维度 | `PEAK RANKED` | `PeakCSR` |
| --- | --- | --- |
| **排位对战形态** | 异步 `1v1 Ghost Duel` | **实时同种子 1v1 同步竞速** |
| **天梯计分机制** | 非零和 ELO（被挑战的幽灵落败不扣分） | **零和 ELO + 攀爬进度补偿 + 获胜保底 + 防刷分衰减** |
| **匹配与建房体验** | 仅支持手动浏览/创建娱乐大厅 | **一键排位队列 + 房间魔数隔离 + 双房自动收敛合并** |
| **排队等待期体验** | 只能在大厅干等对手加入 | **边练边排：离线单人跑图练习 + 后台自动匹配进房** |
| **生死与博弈规则** | 默认允许复活或仅普通竞速计时 | **禁止复活，阵亡/主动退图即判负定** |
| **局内换图机制** | 无赛中双人协商重随机制 | **30 秒双人投票换图 + 作废回主菜单自动重开** |
| **防窥屏与盲打保护** | 仅在大厅期遮蔽地图，开赛后明文显示种子与群系 | **结算前全程盲打遮蔽** |
| **同场竞技隐私** | 默认渲染最多 4 个对手幽灵，HUD 显示对手道具与额外体力 | **参赛视角强制隐藏对手 3D 幽灵与物品栏** |
| **攀爬进度精度** | 点篝火时会有 4% 的异常跳动，单群系正常登顶进度为 81.4% | **自研几何算法，沿路线按加权弧长算连续进度** |
| **个人最佳记录** | 仅基础本地记录 | **全山/天阶/冲刺/单赛段全维度 PB 台账 + 互斥层级 BPT（最佳可能时间）推算，跨版本稳定保存** |
| **聊天与社区互动** | 仅对局内文字聊天，主菜单「一直显示」开关形同虚设 | **主菜单常显 + 「全服 / 房间」双频道切换 + 全服大厅聊天室 + 赛后高光播报** |
| **官方通知与停服通告** | 无内置公告系统 | **云端收件箱（Markdown 富文本渲染）+ 横幅/音效/聊天室/收件箱四件套广播** |
| **物理漏洞封堵** | 基础 `RunSentinel` 监测 | **精准封堵 `童子军大炮 + 背包`、`锁链发射器 / 反重绳索 + 弹跳蘑菇`、`消耗品用完瞬间丢弃复制` 恶性漏洞** |
| **断线容错与补报** | 默认网络连接配置 | **自动进行 Photon 传输层加固，预防网络掉线。离线战报落盘自动重投** |

## ✨ 核心功能特性

### 🔍 智能 1v1 匹配与房间魔数契约

- **专属魔数隔离**：将玩法维度 + 赛制 + 天阶难度（`-1` ~ `8`）+ 计分/非计分属性编码进房间 `AutoEndMs` 魔数（新基址 `150000`），使 PCSR 排位房与原版娱乐房天然隔离、各玩法拥有各自的独立匹配池，并在原版大厅浏览器中自动打上醒目的 `[PCSR 1v1]` 专属标签。
- **双房自动收敛**：当两名同赛制玩家几乎同时建房等待时，匹配器会在房间满最小房龄后自动探测并放弃后建的空房，丝滑迁移合并至对方房间，解决“两人同时排队却各等各的”死锁痛点。
- **实时协议握手（SYN / ACK / PING）**：进入房间后通过实时通道自动交换双方 SteamID、云端权威 ELO、计分标志、协议版本与模组 SemVer 版本；对局全程维持周期性 `PING` 心跳探测，识别残局“幽灵房”与“半开连接”。
- **实时队列情报面板**：每 8 秒独立心跳刷新全服在线人数，直观展示 `全山标准 / 高难天阶 / 单群系冲刺` 三大赛制的排队中人数、激战中人数与可视化比例条。

### ⚡ 对局生命周期与赛中交互

- **Sudden Death 一命通关**：排位局强制关闭复活。任何一方在赛中阵亡、点击投降或在未登顶前按 `ESC` 主动退回主菜单（触发 `LEAVE` 协议），立即判定对手获胜。
- **登顶毫秒级仲裁**：以双方 `stats.won` 登顶信号与 `PEAK` 协议包用时为准，设立 `1.5s` 对称回执窗口；若双方完赛时间差在 **`16ms`（一帧采样分辨力）以内**，自动裁定为极罕见的“同时登顶平局”并按作废局（不扣分）处理。
- **30 秒双人投票换图**：开赛满 60 秒后，任一玩家均可发起 30 秒换图投票（平局投票、投降与 ESC 退出同样在 60 秒后解锁）。对方点击同意后，本局按作废结算（双方不计分），双方在 **3 秒后返回主菜单**，并沿用当前赛制自动重新匹配（优先撞回原对手，若撞到他人则自动退房重排，最多 3 次）。
- **赛后独立战报窗口**：胜负落定瞬间对称弹出，配备 **ELO 数字滚动动画**与**赛前/赛后双进度条补间动画**，同屏展示基础分、进度补偿、保底修正、全赛段单段用时/累计用时及红绿差值对比，支持一键 `返回主菜单` 或 `再来一局`。

## ⚔️ 赛制、段位与零和 ELO 评分体系

客户端与云端 Worker 共享同一份单一事实源，确保本地预估与云端权威结算分毫不差。

### 🏁 三大核心赛制、玩法维度与难度倍率

| 赛制名称 | 枚举标识 | 规则说明 | 模式基础系数 |
| --- | --- | --- | --- |
| **全山标准局** | `StandardAllPeak` | 从海岸一路攀登至顶峰的完整山体标准竞速 | `1.00x`（`菜鸟新人` 为 `0.75x`） |
| **高难天阶局** | `HardcoreAscent4` | 在高天阶难度下挑战全山登顶，随天阶等级提升享受更高 ELO 倍率 | 按天阶享 `1.06x` ~ `1.75x` |
| **单群系冲刺** | `BiomeSprint` | 随机抽取单个群系赛段进行短途爆发冲刺，节奏极快 | 按路线倍率 × 天阶倍率 |

#### 🥋 玩法维度：纯体术（`PureBody`）

与赛制、天阶正交且**互斥单选**的玩法开关，对已有赛制/难度全部适用：

- **限制规则**：禁止开启任何行李箱与复活雕像，只能依靠场景自然刷新出来的物品（如踏板菇、魔豆）与个人操作登顶。
- **宝石护符**：可拾取、不可激活能力，但仍可放入雕像换取信物以走天底。
- **独立隔离**：纯体术与标准玩法使用独立的房间魔数与匹配池，不会互相匹配；PB 台账完全独立统计。
- **ELO 倍率**：在基础分权重上额外乘以 `1.20x`（保底与进度补偿不受影响）。
- **练习生效**：勾选纯体术后开启练习模式，限制规则同样生效，方便单人测试。

#### 📈 天阶难度倍率与获胜保底一览

- **天阶难度倍率表**：
  - `菜鸟新人`：`0.75x`
  - `标准顶峰`：`1.00x`
  - `天阶 1`：`1.06x`
  - `天阶 2`：`1.12x`
  - `天阶 3`：`1.18x`
  - `天阶 4`：`1.20x`
  - `天阶 5`：`1.35x`
  - `天阶 6`：`1.50x`
  - `天阶 7`：`1.60x`
  - `天阶 8`：`1.75x`
  - **单群系冲刺天阶映射**：赛制为单群系冲刺时，`天阶 4` 映射到 `天阶 3`（`1.18x`），`天阶 8` 映射到 `天阶 7`（`1.60x`）；其他赛制不受影响。
- **获胜绝对保底分**：
  - 全山 / 高难天阶：`8 × 天阶倍率`（四舍五入，如`顶峰`难度保底 `+8`，`天阶8`难度保底 `+14`；`1650+` 高分段保底上限封顶 `+12`）。
  - 单群系冲刺：`2 × 天阶倍率`（向下取整，如`顶峰`难度保底 `+2`，`天阶8`难度保底 `+3`）。
- **单群系路线倍率**：按路线计算——路线 1（海岸）`0.16x`、路线 2（雨林/森蕈）`0.20x`、路线 3（雪山/方山）`0.26x`、路线 4（火山/雾沼）`0.40x`，再乘以天阶倍率。
- **失败绝对保底扣分**：
  - 全山 / 高难天阶：失败至少 `-6` 分；单群系冲刺：基础 `-1` 分。不随天阶倍率缩放。
  - 分差超过 `650` 时，`-6` 缩为 `-3`，但最低保留 1 分，以保留弱者挑战强者的宽容度。

### 🎖️ 六大段位与罗马数字三级细分

段位阈值与配色采用 MCSR 风格：低段灰/白/金，高段绿宝石/钻石/下界合金紫。每个大段位内部按分数自动划分三个小段，**`I`→ `II` → `III`**，分数越高罗马数字越大；最高段位不再细分。

| 段位名称 | 英文标识 | 分数门槛 | 小段划分 | 代表配色（深色 / 浅色底） |
| --- | --- | --- | --- | --- |
| **夏尔巴** | `SHERPA` | `2000+` ELO | 不细分 | `#9A30C7` 下界合金紫 / `#6A1B8F` 深邃紫 |
| **登山家** | `ALPINIST` | `1500 ~ 1999` ELO | `I 1500+` / `II 1650+` / `III 1800+` | `#55FFFF` 钻石青 / `#007A7A` 深海青 |
| **攀岩者** | `CLIMBER` | `1200 ~ 1499` ELO | `I 1200+` / `II 1300+` / `III 1400+` | `#55FF55` 绿宝石绿 / `#1E7E1E` 翠绿 |
| **徒步者** | `HIKER` | `900 ~ 1199` ELO | `I 900+` / `II 1000+` / `III 1100+` | `#FFAA00` 金黄 / `#A86A00` 暗金 |
| **侦察兵** | `SCOUT` | `600 ~ 899` ELO | `I 600+` / `II 700+` / `III 800+` | `#FFFFFF` 纯白 / `#555555` 钢灰 |
| **初学者** | `TENDERFOOT` | `0 ~ 599` ELO | `I 0+` / `II 400+` / `III 500+` | `#AAAAAA` 浅灰 / `#5A5A5A` 深灰 |

### 🧮 K 值、原版种子分折算、进度补偿与防刷分

- **原版 RANKED 历史分软折算**：首次进入 PCSR 且尚无战绩时，自动读取原版 `PEAK RANKED` 分数并按公式 `1000 + (原版ELO - 1000) × 0.5` 软折算初始种子分（钳制在 `850 ~ 1500` 之间）。
- **三档动态 K 值**：前 `10` 局定级赛 `K = 50`；常规对局 `K = 40`；`1650+` 高分段 `K = 32`（比例分母 `650.0`，总分钳制 `100 ~ 5000`）。
- **攀爬完成度与高度差补偿**：
  - **胜方大胜奖励**：若登顶时领先对手，按领先幅度线性给予额外奖励；进度差达到 `25%` 即满，满额为全山 `+6` 分、单群系 `+2` 分（定级赛与常规赛同额，且不随天阶倍率缩放）。
  - **败方惜败减免**：败方爬升超过 `30%` 后按完成度减免扣分（定级赛最高补回 `+12` 分，常规赛 `+6` 分），并结合双方进度差进一步修正（进度接近惜败少扣，定级期最高修正上限 `±14` 分，常规期 `±7` 分；补偿再高也不高于失败保底扣分）。
- **防刷分策略**：
  - **同对手频次限制**：以**本局开赛时刻**为窗口右端向前滑动 `20 分钟`（交手记录按结算时间入账，窗口判定在开赛时锁定，保证开赛提示与最终结算一致）：窗口内已有 `2` 次交手（本局第 3 局）时权重降至 **`0.5x`**；已有 `3` 次及以上交手（本局第 4 局起）权重直接降为 **`0.0x`（不结算 ELO）**。
  - **悬殊分差衰减**：双方 ELO 分差超过 `650` 分时，结算权重自动折半为 **`0.5x`**。

## 🏋️ 边练边排：离线练习与无缝交棒

无需再忍受枯燥的大厅干等！将赛制面板切换为 `非计分 (练习模式)` 后，即可一键开启**离线练习 + 后台自动排位**！

1. **零污染离线单人跑图**：将 Photon 切入离线模式并拉起对应赛制地图，屏幕上方显示专属练习 HUD，实时展示匹配状态与后台排队时长。
2. **三道隔离护栏**：练习局照常计算分段但**不写入本地排位 PB、不污染历史战绩、不向云端误报成绩**。
3. **3 秒倒计时自动交棒**：后台持续轮询全服大厅；一旦发现匹配的公开排位房，立刻触发 **3 秒倒计时提示** → 自动返回主菜单 → 重连 Photon 在线网络 → 在交棒前最后一刻二次校验房间有效性 → 无缝交棒走标准握手开赛流程！若目标房间中途失效，还会自动回退并重开练习局，全程无需手动干预。

## 📊 PB 台账与 BPT 推算

### 🏅 个人最佳（PB）与最佳可能时间（BPT）

在`个人档案 → 最佳时间`页签中，模组自动维护本地与云端双向同步的 PB 记录，每次破纪录时不仅在赛后弹出顶部金色横幅与庆祝音效，还支持：

- **四大维度 PB 追踪**：全山标准 PB、天阶 7 / 天阶 8 专属 PB、10 大可采集群系的 `单群系冲刺 PB` 与 `全山中途赛段净用时 PB`，均精确到毫秒并记录达成日期。
- **玩法维度独立台账**：`最佳时间` 页新增 `标准 / 纯体术` 互斥玩法切换按钮，两套玩法分别记录全山、天阶、冲刺、赛段 PB 与 BPT；破纪录横幅会标明所属玩法。
- **平均用时统计**：可用 `最佳 / 平均` 按钮切换视图。平均完赛时间只统计**胜局登顶完赛**的成绩，赛段平均完成时间只要有有效到达数据就计入，不要求胜负或完赛。平均值由本地台账的 `完赛次数 + 累计用时` 现算。全服速通榜的平均视图（含群系榜首概览）需至少 **10 次**有效样本才可上榜。
- **全山互斥路线 BPT 自动推算**：自动组合你的历史最快赛段 PB，算出理论极限全山时间（并直接指出当前最优路线或缺失哪一层群系数据）：
  - **第 1 层（必经）**：海岸 (`SHORE`)
  - **第 2 层（二选一）**：雨林 (`TROPICS`) **或** 森蕈 (`ROOTS`)
  - **第 3 层（二选一）**：雪山 (`ALPINE`) **或** 方山 (`MESA`)
  - **第 4 层（连续双段二选一）**：火山 (`CALDERA`) → 熔炉 (`THE KILN`) **或** 雾沼 (`GLOOM`) → 城塞 (`THE CITADEL`)

(注：顶峰 `PEAK` 耗时并入终段；天底 `NADIR` 独立统计赛段 PB，不计入常规全山 BPT)

## 🛡️ 公平竞赛设计调整

为了保证玩家的对局公平，PCSR 相比原版 RANKED 在对局中进行了以下调整：

- **全链路盲打遮罩**：在比赛正式分出胜负前，自动将左上角计时卡、Race 面板头部、机场登机牌、大厅浏览器以及赛中随时可按 `F11` 呼出的 `CustomRunModal` 中的**地图编号、群系名称、路线名称与地图种子**全部替换为隐藏占位符，连实时日志输出也同步打码，彻底杜绝“看种子查表背板”或“挑图进房”。
- **参赛视角防透视**：
  - 参赛者跑图期间，不渲染对手 3D 幽灵小人，防止跟跑抄作业，同时隐藏 HUD 上对手的**物品栏图标**。
  - **观战者豁免**：观战者可完整观看场上选手的实时 3D 动作与全部状态（如果发现对手存在利用此设计来获取对局优势的行为，请携带证据向我们举报）。
- **反作弊设计**：PCSR 针对三类恶性漏洞实施了拦截与留证（不影响任何正常玩法，详见 [`PCSR 反作弊文档`](docs/PCSR_ANTI_CHEAT.md:1)）。
- **行为惩罚与收件箱**：开局 120 秒内因投降/主动退出/掉线判负结束比赛，或短时间内反复发起换图/平局投票，会被计入行为检测：未标记账号 2 小时窗口内第 2 次警告、第 3 次标记并施加 30 分钟匹配冷却；已标记账号每轮第 1 次警告、第 2 次冷却，冷却阶梯为 6 小时/24 小时/3 天/7 天/14 天，并在收件箱保留记录与未读红点提示。
- **掉线判负处理**：掉线方进度落后超过 20% 时按判负结算（胜方正常加分、败方正常扣分），其余情况仍按作废处理；落后 ≥ 5% 的掉线、落后 > 10% 且对手进度 ≥ 90% 的掉线会被上报云端后台统计并支持封禁与匹配冷却。

## ☁️ 云端全服天梯与多重结算验证

PCSR 后端基于 **Cloudflare Workers + D1 SQLite** 构建。

- **SHA-256 签名防篡改**：所有上报请求均对 `房间号 | 双方SteamID | 胜者 | 种子 | 天阶 | 赛制 | 玩法 | 双方种子分 | 作废标志 | 共享盐` 计算 `SHA-256` 前 16 位十六进制签名，杜绝伪造请求。
- **递进式结算验证通道**：
  1. **通道 A（双端签名共识）**：双方均上报同一局且胜者、种子、赛制完全一致，立即权威结算并合并双方分段数据。
  2. **通道 B（PCSR 服务器交叉验证）**：云端向 PCSR 自己的 VPS 房间服务器拉取权威赛事快照，按服务端事实裁决胜负；即便客户端谎报，也以 VPS 记录为准。结算时客户端也会把自身完赛用时或认输结果同步写入 VPS 房间。
  3. **通道 C（败方自认判负）**：败方阵亡或按 `ESC` 主动退图时本地立即自报失败，无需等对手确认即可秒级入账。
  4. **通道 D（收敛窗口与防伪造作废）**：自报胜利若在 60 秒收敛窗口内仍未获得 VPS 权威核验或双端共识，一律落库作废（双方不加分也不扣分），管理员仍可在后台审计或回滚。
- **网络与流量归属**：PCSR 排位房运行在自己的 VPS 上；RANKED 自带的榜单、积分查询、成绩上传以及玩家手动创建的普通 `Live Race` 娱乐房均直连 `RANKED` 官方服务器（RANKED 自身服务若宕机，只影响这些原版功能本身，不影响 PCSR 排位结算）。
- 赛中网络波动时先冻结胜负判定并进入 **`30s` 断线观察窗**；窗口内恢复连接且收到对手心跳即可无缝续局，超时未恢复则安全判为**作废局（双方不扣分）**并自动回收房间。
- **离线待补传队列**：若结算瞬间连不上 Cloudflare，战报与新 PB 会自动持久化保存在本地磁盘，并在后续每帧后台指数退避重投（还会针对 SSL/TLS 握手失败自动重建连接重试），直到云端权威分成功入账！

## 💬 全服聊天室、通告与高光播报

### 💬 双频道聊天室（主菜单也能聊！）

PCSR 在保留 `PEAK RANKED` 原版左下角聊天框外观的基础上进行了深度增强：

- **修复原版「一直显示」开关**：原版 `PEAK RANKED` 设置里的「何时显示 → 一直显示」只放行了模式判断，却仍被场景判断限制在 `Level_*` 与 `Airport` 场景，主菜单依然看不到聊天框。PCSR 首次启动时会自动帮玩家把 `何时显示` 的 `一直显示` 设为 `true`，并放行主菜单场景（仅执行一次初始化，之后尊重玩家手动调整）。
- **全服 / 房间双频道**：
  - 聊天框正上方新增 **`全服` / `房间`** 胶囊切换栏，打字态按 **`Tab`** 也可快速切换，两个频道拥有完全独立的消息缓冲与历史回滚，互不串台。
  - **全服频道**：连接 PCSR 官方 VPS 实时聊天服务（独立 WebSocket，与 RANKED 对局连接完全隔离），无论玩家在主菜单挂机还是正在其他对局中，都能实时聊天吹水；断线自动指数退避重连并增量补发漏掉的聊天。
  - **房间频道**：只在处于房间时可用，消息通过当前对局的连接发送，仅同房选手与观战者可见。在主菜单匹配等待、已连上房间 WebSocket 时，即可与同房对手提前交流。
  - **本地保底发言**：未连接任何房间或全服频道暂时离线时，仍可在聊天框正常打字回车并本地回显。
  - **观战友好**：打字展开聊天框时按 `Tab` 切频道不会触发观战切人，非打字态观战 `Tab` 跳人完全保持原样。
- **历史消息回滚增强**：打字态展开聊天时，消息历史容量从原版 64 条扩展到最多 **200 条**，视口向上平滑展开，支持鼠标滚轮、`PageUp`/`PageDown` 等翻页。

### 📢 官方通知、收件箱与高推送权限广播

模组内置了对接 **PluginCenter** 通知平台的收件箱：

- **普通通知（`NOTICE` / `BUGFIX`）**：静静写入收件箱并点亮标题栏红点（实时刷新）。支持 Markdown 正文渲染（标题、粗斜体、删除线、代码块、表格、列表、引用与超链接），点击列表条目弹出排版精美的详情弹窗。

### 🎉 全服高光播报与版本提醒

在**全服聊天频道**中，大家还能实时看到社区里发生的精彩瞬间（以系统彩色文本展示，各玩家客户端按自己的界面语言渲染中英文）：

- **极限绝杀**：公开计分局中双方均登顶完赛，且完赛用时差 **≤ 2.5 秒**（大于 16ms 平局阈值）。
- **PB 突破与全服 Top1（细分玩法与赛制）**：
  - 个人 PB 播报：**全山标准**（含**纯体术全山**）、**天阶 7**、**天阶 8** 的个人纪录刷新（附带提升幅度）。
  - 全服 Top1 变动播报：**全山标准、纯体术全山、天阶 7、天阶 8 以及全部赛段 PB**（按标准/纯体术玩法独立统计，仅当全服榜首成绩被刷新、榜首易主时播报）。
- **段位晋升**：仅播报成功晋升至 **登山家（`1500+`）** 与 **夏尔巴（`2000+`）** 的高光时刻。
- **云端版本更新提醒**：当检测到云端发布了更新版本时，会在玩家回到主菜单或机场时于本地聊天框给出温和的更新提示，绝不在对局中打断比赛。
- 玩家可在 `PCSR 手册 → 模组设置 → 全服聊天室` 自由开关全服聊天、提示音、高光显示，或单独关闭 `向全服分享我的高光`。

## 🎮 界面导航与快捷键操作说明

PCSR 采用与原版 `PEAK RANKED` 完全一致的原生视觉语言（蓝白标题栏、羊皮纸分区 Box、圆角 Pill 按钮），并在主菜单右侧路牌柱原生注入了一块 **`PCSR 1v1` 木牌**（实时显示当前段位图标、段位配色与 ELO 分数，排队时动态切换为匹配计时器）。

| 交互操作 / 快捷键 | 功能说明 |
| --- | --- |
| **点击主菜单右侧 `PCSR 1v1` 木牌** | 打开 PCSR 排位中心主窗口 |
| **`F10`**（可在「PCSR 手册 → 模组设置」中修改） | 随时打开 / 关闭 PCSR 排位中心主窗口 |
| **`Esc`** | 关闭当前打开的 PCSR 排位窗口、全服天梯榜、战报详情、个人资料卡或 PCSR 手册 |
| **标题栏 `中文 / EN` 按钮** | 运行时原地热切换简体中文 / 英文界面 |
| **标题栏 `收件箱` 按钮** | 查看云端官方公告 / 更新通告 / 行为警告与冷却通知 |
| **左下角聊天框 `Y` 键（原版聊天键）** | 展开聊天输入框；打字时按 **`Tab`** 或点击上方胶囊按钮切换 `全服` / `房间` 频道，`Esc` 退出输入 |
| **聊天框顶部 `全服 / 房间` 胶囊** | 切换当前浏览与发言的聊天频道 |
| **观战态 `Tab` / `F` / 鼠标滚轮** | `Tab` 切换跟随选手；`F` 切换附着跟随 / 自由飞行（自由飞行时 `WASD` 移动、`Shift` 加速）；附着时滚动滚轮推拉视距（滚到 `0` 为近景/可选第一人称档，第一人称跟随开启时屏蔽鼠标转向） |
| **标题栏 `我的档案`** | 打开三页签玩家资料卡：支持修改专属昵称、最爱/最讨厌群系和玩家国籍 |
| **标题栏 `PCSR 手册`** | 打开四页签手册：快速开始 / 赛制与规则 / 模组设置 / 关于 PCSR，底部常驻显示云端状态与模组版本 |

### 🖼️ 界面预览

<img src="https://github.com/user-attachments/assets/f3031dfc-8d2b-46d6-b011-5849ef1ed325" width="100%" alt="排位中心" />

<img src="https://github.com/user-attachments/assets/b7bb48af-6fa6-4cb4-839f-9852750ae48f" width="100%" alt="天梯榜" />

<img src="https://github.com/user-attachments/assets/16b2e4ef-d853-4a37-b779-cb97742ffc3a" width="100%" alt="个人档案" />

<img src="https://github.com/user-attachments/assets/d223b866-7c10-482f-80f9-004f85edb576" width="100%" alt="结算页面" />

## 💡 模组使用建议与网络说明

> [!TIP]
> **🌐 开箱即用：默认走模组官方优先中转，国内无需自备代理。**

1. **双通道自动切换**：
   - 模组默认接入**官方优先中转**（`pcsr.dbjd.cafenya.top`），国内玩家安装后即可直连全服天梯、ELO 权威结算、历史战绩、个人档案与 PB 同步。
   - 中转不可达时，模组会自动切换到 **Cloudflare 官方直连**，无需手动操作；也可以在 `PCSR 手册 → 模组设置 → 接入点` 手动指定。
   - 若两条通道都异常，模组会触发离线保护，把各项功能**优雅降级为本地模式**（如显示“本地预估分”、战报转入本地待补传队列），恢复网络后自动补传。
2. **保持联机通道稳定，切勿在赛中切换网络**：
   - PCSR 排位对局的实时同步与握手心跳走 PCSR 自有 VPS 房间通道（经 `RANKED Live` 客户端协议接入），**切勿在匹配倒计时、载图或跑图中途切换网络环境（如开关 WiFi、切换代理节点、断开加速器）**，否则会导致连接中断甚至对局作废。
3. **遇到“待云端核验 / 待补传”请勿删档**：
   - 如果赛后战报提示正在等待云端核验或网络投递失败，说明战报已安全写入本地队列。只需保持网络通畅，后台会在打开面板或下次启动时自动重投并修正为权威分，**请勿手动删除配置目录下的 `.json` 数据文件**。
4. **及时更新模组版本**：
   - 排位队列默认启用严格版本一致性门控与云端最低版本检查。当发布新版本或平衡性更新时，旧版本将被拦截在队列之外，请及时通过管理器更新。
5. **保持纯净的竞技模组环境**：
   - 排位对局期间请勿安装任何修改角色移速、体力消耗、物理重力或提供透视/传送功能的第三方非白名单模组，以免触发完整性校验导致成绩作废或账号禁赛。
   - 开局 60 秒内无法换图、平局、投降或 ESC 退出；频繁开局秒投/秒退会触发行为警告与匹配冷却，严重者会被封禁。
   - 请不要在开启了非白名单模组的情况下启动 PCSR，你将无法进入排位对局。

## ⚙️ 配置文件与模组设置

选项已内置到游戏内的 **`PCSR 手册 → 模组设置`** 页签，无需手动编辑文件。配置文件于首次启动后自动生成于 `BepInEx/config/com.peakcsr.ranked1v1.cfg`。

### 手册内可调项

| 手册分组 | 配置节 | 配置键名 | 默认值 | 说明 |
| --- | --- | --- | --- | --- |
| 常规 | `[General]` | `ToggleMenuKey` | `F10` | 开关 PeakCSR 1v1 排位中心面板的快捷键 |
| 常规 | `[General]` | `PreferChineseUi` | `true` | 启动时默认使用的界面语言（游戏内可随时点按钮热切中英） |
| 常规 | `[Privacy]` | `StreamerMode` | `false` | 主播模式：HUD 中对手 ID 替换为随机化名，仅改本地显示 |
| 常规 | `[Audio]` | `EnableSfx` | `true` | 启用 PCSR 模组内音效 |
| 常规 | `[Audio]` | `SfxVolume` | `0.8` | PCSR 音效全局音量系数（`0.0 ~ 1.0`），与游戏原生音效滑条相乘 |
| 观战设置 | `[Spectator]` | `DefaultAttachDistance` | `0` | 默认附着视距：进入观战、`Tab` 切人、`F` 切回附着时的初始视距，范围 `0 ~ 80`，`0` 为第一人称视角 |
| 观战设置 | `[Spectator]` | `FirstPersonLookAtZeroDistance` | `true` | 零视距时使用第一人称朝向：观战视距滚到 `0` 时，相机朝向实时平滑跟随被观战选手的视角朝向并屏蔽鼠标转向，拉远恢复鼠标自由视角 |
| 观战设置 | `[Spectator]` | `FirstPersonItemOpacity` | `1` | 第一视角手持道具透明度：被跟随选手手中道具的不透明度，使用道具原始材质绘制 |
| 观战设置 | `[Spectator]` | `SyncNativeHud` | `true` | 同步原生 HUD：附着跟随选手时，游戏原生体力条、额外体力条、异常状态与底部道具/背包栏同步显示该选手的实时状态 |
| 观战设置 | `[Spectator]` | `HudStaminaSfx` | `true` | 观战 HUD 低体力音效：同步原生 HUD 时，被跟随选手体力耗尽会在本机播放低体力提示音 |
| 观战设置 | `[Spectator]` | `WorldSyncEnabled` | `true` | 同步场景物品与改造：观战时显示选手丢出/放置的道具与已开行李箱等 |
| 观战设置 | `[Spectator]` | `PlacementShowAll` | `false` | 同时显示全部选手的放置物：开启后全场显示并按选手轻微混色区分 |
| 观战设置 | `[Spectator]` | `NumbHudMask` | `true` | 同步麻木状态屏蔽：被跟随选手处于麻木时隐藏原生体力条并显示蘑菇幻觉层 |
| 观战设置 | `[Spectator]` | `BlindWhiteout` | `false` | 同步致盲白光效果：被跟随选手被致盲时在第一人称附着视角显示白光遮罩（自动受游戏光敏保护减弱） |
| 观战设置 | `[Spectator]` | `NoUi` | `false` | 无 UI 模式：观战与回放时隐藏左下原生状态条与右下道具栏/背包（回放隐藏控制条后的小字提示也一并隐藏） |
| 观战设置 | `[Spectator]` | `NoUiHideTop` | `true` | 无 UI 时同时隐藏计时卡与状态同步：无 UI 开启时连左上计时卡和右上状态同步面板一起隐藏 |
| 回放设置 | `[Replay]` | `DefogEnabled` | `true` | 回放去雾：开启时持续清除浓雾与远山幻影；关闭时保留原生雾效，并同步跟随选手所在群系与开营火后的去雾状态 |
| 全服聊天室 | `[ChatRoom]` | `EnableGlobalChat` | `true` | 连接全服公共聊天室，在主菜单或对局中均可与全服玩家实时聊天 |
| 全服聊天室 | `[ChatRoom]` | `EnableGlobalChatSfx` | `true` | 大厅他人发言和高光播报播放提示音 |
| 全服聊天室 | `[ChatRoom]` | `EnableGlobalHighlightDisplay` | `true` | 在全服频道显示高光播报 |
| 全服聊天室 | `[ChatRoom]` | `EnableShareHighlights` | `true` | 允许将我打出的高光结果广播到全服 |

## 📦 安装与本地构建指南

### 📥 玩家安装步骤

1. 确保已安装 **Thunderstore Mod Manager** 或 **r2modman**，选择游戏《PEAK》。
2. 安装前置依赖：
   - `BepInEx-BepInExPack_PEAK-5.4.75301`
   - `PeakCode-PEAK_RANKED-1.6.0`（PeakCSR 强依赖其底层 Live Race 联机服务与原生 UI 组件）
3. 安装 `DBJD-CR-PeakCSR`（或将发布的 `.zip` 包通过管理器的 **Import local mod** 导入）。
4. 启动游戏，点击主菜单右侧的 **`PCSR 1v1`** 木牌或按 **`F10`** 即可开启排位之旅！

### 🛠️ 开发者本地构建

本项目使用现代 `.NET SDK`（目标框架 `netstandard2.1`）构建，版本号由 `manifest.json` 作为唯一事实源并在编译前通过 `tools/gen-version.ps1` 自动生成 `src/Boot/PluginVersion.g.cs`

```powershell
# 1. 可选：在仓库根目录新建 local.props 覆盖游戏 Managed 目录与 Thunderstore Profile 路径
#    或直接设置环境变量 $env:PEAK_MANAGED_DIR 与 $env:PEAK_PROFILE_DIR

# 2. 执行一键编译、logo生成、音效部署、Thunderstore 打包与 mods.yml 同步脚本
.\build.ps1

# 3. 本地排障用开发构建：额外定义 PCSR_DEV 宏，编入实时日志窗口（跟随 LogOutput.log）
#    该模式不会生成 Thunderstore zip，仅供自己调试
.\build.ps1 -Dev
```

构建完成后，产物将自动部署至你的 Thunderstore Profile `BepInEx/plugins/DBJD-CR-PeakCSR/` 目录，并在 `bin/` 下生成标准发布包。

### 🌐 实时后端（live-server）编译与管理员工具

```bash
# 1. 运行服务端单元测试（含全服聊天签名、限流、高光核验、管理员鉴权测试）
cd live-server
go test ./...

# 2. 交叉编译 Linux amd64 单二进制部署到 VPS
CGO_ENABLED=0 GOOS=linux GOARCH=amd64 go build -ldflags="-s -w" -o pcsr-live ./cmd/pcsr-live
```

VPS 部署注意事项（完整说明见 [`live-server/README_DEPLOY.md`](live-server/README_DEPLOY.md)）：

- 在 systemd 服务中配置 `PCSR_ADMIN_TOKEN`（与 Cloudflare Worker 的管理员 Token 一致），用于鉴权管理员喊话接口。
- 在 Caddy 配置中，务必将 `handle /api/chat/*` 反向代理到 `127.0.0.1:8788`，并放在通用 `/api/*`（转给 Cloudflare Workers）规则之前，否则 WebSocket 请求会被错误转发到 Cloudflare。

管理员在本地 PowerShell 一键向全服喊话（1 秒直达聊天框 + 横幅 + 音效）：

```powershell
$env:PCSR_ADMIN_TOKEN = '<你的 ADMIN_TOKEN>'
.\tools\pcsr-admin.ps1 -Action broadcast -Title "停服维护" -Message "服务器将于 5 分钟后重启更新，请提前结束对局！"
# 如需静默广播（不响 vote start 音效），追加 -NoSound
```

### ✅ 提交前检查

仓库根目录的 `check.ps1` 会依次校验 C# 空白与缩进、C# 代码风格、`manifest.json` 与 `PluginVersion.g.cs` 的版本一致性，以及云端 JS 的格式与语法，与 CI 使用的是同一个脚本：

```powershell
.\check.ps1          # 只检查，退出码 0 表示通过
.\check.ps1 -Fix     # 自动修复格式问题
```

它内部会设置 `PcsrSkipGameRefs=true`，因此即使本机没装 PEAK 也能正常运行。可用 `-SkipWorker` 跳过云端检查、`-SkipVersion` 跳过版本校验。

## 🤝 贡献

欢迎提交 [Issue](https://github.com/DBJD-CR/PeakCSR/issues) 和 [Pull Request](https://github.com/DBJD-CR/PeakCSR/pulls) 来改进这个插件！

- 对于新功能的添加，请先通过 Issue 等方式讨论。
- 对于 PR (拉取请求)，请确保你已阅读并同意遵守本项目的 [贡献指南](https://github.com/DBJD-CR/PeakCSR/blob/main/CONTRIBUTING.md)。

## 📞 联系我们

如果你对这个模组有任何疑问、建议或 bug 反馈，欢迎加入我的 QQ 交流群。

- **QQ 群**: 2158085874
- **群二维码**:
  
  <img width="281" alt="QQ Group QR Code" src="https://github.com/user-attachments/assets/b318fcd4-7309-460e-bde0-2b2e21b38fa8" />

---

## 📄 开源协议、第三方资源与致谢

- **开源协议**：本项目基于 `GNU Affero General Public License v3.0 (AGPL-3.0)`协议开源。
- 本模组是免费的，请勿重新打包或出售。请勿将本模组或其任何素材用于任何商业用途。
- **第三方资源声明**：
  - 天梯榜与个人资料卡中内置的国旗位图资源来自 [Twemoji](https://github.com/twitter/twemoji)（图形部分遵循 CC-BY 4.0 协议）。完整署名与说明请参见 [第三方资源声明文档](https://github.com/DBJD-CR/PeakCSR/blob/main/docs/THIRD_PARTY_NOTICES.md)。
  - `assets/sfx/` 目录下的音频文件**不适用**上述开源协议。这些音频取自《Minecraft（Java 版）》，版权归 `Mojang Synergies AB / Microsoft` 所有，仅供本模组运行时内部使用，请勿提取或用于其他任何用途。
  - 网站展示字体 [Darumadrop One](https://github.com/ManiackersDesign/darumadrop) © 2020 The Darumadrop Project Authors，由 Maniackers Design 设计，采用 SIL Open Font License 1.1 授权，许可原文见 [OFL.txt](https://github.com/DBJD-CR/PeakCSR/blob/main/website/assets/fonts/OFL.txt)。
  - 门户网站实时观战与战报展示所用的道具雪碧图及状态图标取自《PEAK》游戏本体美术资源；`shared/vanilla-items.json` 原版道具 prefab 名单提取自游戏运行时道具库；`assets/tips/vanilla-tips.txt` 冷知识词条为基于《PEAK》机制源码整理与人工润色的文本。以上游戏相关数据与文本版权归原权利人（Landfall）所有，仅供本免费非商业模组与网站使用，**不适用**上述开源协议。
  - 运行依赖致谢：[BepInEx](https://github.com/BepInEx/BepInEx)（LGPL-2.1）、[Harmony / HarmonyX](https://github.com/pardeike/Harmony)（MIT）、Newtonsoft.Json（MIT，随游戏运行时提供）。
- **特别致谢**：
  - 感谢 [@芜狐huly](https://github.com/wuhuly) 为模组反馈并测试出了大量 Bug。
  - 感谢 **ThomasAusHH** 开发的 `PEAK RANKED` 模组，为社区提供了极其出色的底层 Live Race 联机同步与原生 UI 基础设施。
  - 感谢 **MCSR (Minecraft Speedrunning Ranked)** 社区为 PeakCSR 带来的设计灵感。

## 📊 仓库状态

![Alt](https://repobeats.axiom.co/api/embed/26e2fcfd01a2217dd9e94cf834fac4febe1cff87.svg "Repobeats analytics image")

## ⭐️ 星星

<a href="https://www.star-history.com/?repos=dbjd-cr%2Fpeakcsr&type=date&legend=top-left">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=dbjd-cr/peakcsr&type=date&theme=dark&legend=top-left" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=dbjd-cr/peakcsr&type=date&legend=top-left" />
   <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=dbjd-cr/peakcsr&type=date&legend=top-left" />
 </picture>
</a>

---

PeakCSR 是一个独立的附加模组，与 ThomasAusHH（《PEAK RANKED》作者）及 Landfall 均无隶属或背书关系。底层 Live Race（实时竞速）基础设施的全部功劳归 ThomasAusHH 所有。

本模组中所有倒计时、对局事件及界面音效均取自《Minecraft（Java 版）》，版权归 Mojang Synergies AB / Microsoft 所有。
这些音效在本免费、非商业的同人作品中使用，其权利仍归原权利人所有。本模组仅将其原样打包用于模组内播放，不主张任何所有权。
如您是权利人且对此有疑问，请提交 Issue 或直接联系我，我会尽快处理。

PeakCSR is an independent add-on mod and is not affiliated with or endorsed by ThomasAusHH (author of PEAK RANKED) or Landfall. All credit for the underlying Live Race infrastructure belongs to ThomasAusHH.

All countdown, match event, and UI sounds in this mod are sourced from Minecraft (Java Edition), © Mojang Synergies AB / Microsoft.
They are used in this free, non-commercial fan work and remain the property of their respective rights holders.
This mod only redistributes them as-is for in-mod playback; no ownership is claimed.
If you are a rights holder and have concerns, please open an issue or contact me directly and I will address it promptly.
