# PeakCSR 云端全服天梯（Cloudflare Worker + D1）保姆级部署教程 🐾

无需购买任何服务器、无需域名、无需绑定信用卡，只需 **3 分钟** 即可在 Cloudflare 免费开通全服天梯后端！

---

## 第一步：创建 D1 免费数据库（1 分钟）

1. 打开并登录 [Cloudflare 控制台](https://dash.cloudflare.com/)（没有账号用邮箱免费注册即可）。
2. 在左侧菜单栏点击 **存储和数据库 (Workers & Pages / Storage & Databases)** -> **D1 SQL 数据库 (D1 SQL Database)**。
3. 点击右上角蓝色按钮 **创建数据库 (Create Database)**：
   - 数据库名称填：`peakcsr-db`
   - 点击 **创建 (Create)**。
4. 进入刚创建的 `peakcsr-db` 页面，点击顶部标签栏的 **控制台 (Console)**：
   - 打开咱们仓库里的 [`cloudflare/schema.sql`](schema.sql) 文件，全选复制里面的 SQL 语句，粘贴到输入框里，点击 **执行 (Execute)**。看到表创建成功即可！

---

## 第二步：部署 Worker 代码（1 分钟）

> Worker 已模块化 (`cloudflare/src/` 下按 handlers / domain / db / lib 分层)，
> 评分参数直接 import 仓库根目录的 [`shared/rating-rules.json`](../shared/rating-rules.json)
> 单一事实源，因此推荐用 wrangler 命令行部署（在线编辑器无法粘贴多文件模块）。

**方式 A：wrangler 命令行（推荐）**：

> `wrangler.toml` 被 `.gitignore` 忽略（里面含个人的 D1 `database_id`），
> 所以全新 clone 的仓库里没有它。部署前先在 `cloudflare/` 下建一个：

```toml
# cloudflare/wrangler.toml
name = "peakcsr-ladder"
main = "src/index.js"
compatibility_date = "2025-01-01"

[[d1_databases]]
binding = "DB"
database_name = "peakcsr-db"
database_id = "把第一步建库拿到的 ID 填这里"


# 可选: Workers 原生限流绑定 (未配置时自动回落到 isolate 内存桶)
# [[ratelimits]]
# name = "REPORT_LIMITER"
# namespace_id = "1001"
# simple = { limit = 20, period = 60 }
# [[ratelimits]]
# name = "PROFILE_LIMITER"
# namespace_id = "1002"
# simple = { limit = 15, period = 60 }
# [[ratelimits]]
# name = "PBS_LIMITER"
# namespace_id = "1003"
# simple = { limit = 30, period = 60 }
# [[ratelimits]]
# name = "ADMIN_LIMITER"
# namespace_id = "1004"
# simple = { limit = 5, period = 60 }
```

```powershell
cd cloudflare
npm install            # 首次需要
npx wrangler deploy src/index.js   # 显式入口, 不依赖 wrangler.toml 也能部署
```

**方式 B：在线编辑器单文件拼接**

1. 在左侧菜单栏点击 **计算 (Workers & Pages)** -> **概览 (Overview)**。
2. 点击右上角 **创建 (Create)** -> 选择 **创建 Worker (Create Worker)**：
   - 名称填：`peakcsr-ladder`
   - 点击右下角 **部署 (Deploy)**。
3. 部署成功后，点击右上角的 **编辑代码 (Edit code)** 进入在线编辑器：
   - 把编辑器里自带的默认代码**全部删光**；
   - 按顺序把 `src/index.js` 引用的各模块内容与 `src/index.js` 合并成一个文件粘贴进去
     （把 `import` 段替换为各文件的常量与函数定义，把 `import rules from ... rating-rules.json`
     替换为 `const rules = { ... }` 字面量，内容从 [`shared/rating-rules.json`](../shared/rating-rules.json) 复制）；
   - 点击右上角的 **部署 (Deploy)** 保存代码！

---

## 第三步：把数据库绑定给 Worker（30 秒）

1. 点击左上角返回 `peakcsr-ladder` Worker 的详情页，点击顶部标签栏的 **设置 (Settings)** -> **绑定 (Bindings)**。
2. 点击 **添加 (Add)** -> 选择 **D1 数据库 (D1 database)**：
   - **变量名称 (Variable name)** 必须填：`DB` （全大写！）
   - **D1 数据库 (D1 database)** 下拉选择刚才建好的：`peakcsr-db`
   - 点击 **部署 (Deploy)** 保存！

---

## 第三步补充：配置机密变量

仓库是公开的，**所有密钥都必须用 Worker 的加密变量注入，绝不能写进代码**。

在 Worker 详情页进入 **设置 (Settings)** -> **变量和机密 (Variables and Secrets)**，点击 **添加 (Add)**：

| 名称 | 用途 | 不配置的后果 |
| --- | --- | --- |
| `PCSR_RANKED_API_KEY` | （可选，普通变量/机密均可）Worker 向 VPS `/internal/races/{code}` 回查房态时的 `X-API-Key`；默认与客户端公开 key 一致，只有你在 VPS 自定义了 `PCSR_RANKED_API_KEY` 环境变量时才需要覆盖 | 使用默认公开 key 回查 VPS |
| `ADMIN_TOKEN` | （机密）后台后门 `/api/admin`，人工处理恶意拔线 / 误判纠正 | `/api/admin` 全部返回 403，后门关闭 |

> 旧的 `UPSTREAM_API_KEY`（回查原版 RANKED `followme-peak.ddns.net`）已不再使用：结算交叉验证已改为回查我们自己的 VPS Go 房态快照（含完赛 `totalMs` 比对、投降/阵亡 `finishReason`、离房 `removed` 墓碑与 30 分钟归档），原版 RANKED 炸服不再影响 PCSR 结算核验。

添加完点击 **部署 (Deploy)**。

> `ADMIN_TOKEN` 自己随便生成一串长随机字符串即可（例如 `openssl rand -hex 24` 的结果），
> 之后调用后台接口时放在请求头 `X-Admin-Token` 里。

---

## 第三步补充 2：数据表与自动迁移

### 自动初始化与旧库升级（默认行为）

Worker 已内置冷启动自动迁移（[`src/db/migrate.js`](src/db/migrate.js)），每次通过 `wrangler deploy` 部署新版后，在首次访问数据库接口或 Cron 触发时会自动完成：

- **全新空库**：自动创建全套最新业务表、索引与迁移版本记录表 `_schema_migrations`。
- **已有旧库**：按当前表结构实况幂等补齐缺失表、缺失列、复合主键重建（如 `player_pbs` 升级 `playstyle` 主键）与索引，无需手工在 D1 Console 粘贴 SQL。
- **常驻零开销**：每个 Worker isolate 仅在冷启动时检查一次，通过后后续请求不额外查询 D1。

> 仍可手工打开 [`schema.sql`](schema.sql) 在 D1 控制台提前建表（全为 `CREATE TABLE IF NOT EXISTS` / `CREATE INDEX IF NOT EXISTS`，**不会动已有数据**）。

### ⚠️ 破坏性重置（仅测试期用）

下面的语句会**永久删除**全部玩家档案、对局历史与审计记录，重建表结构也不会把它们恢复。

```sql
DROP TABLE IF EXISTS _schema_migrations;
DROP TABLE IF EXISTS settled_matches;
DROP TABLE IF EXISTS match_reports;
DROP TABLE IF EXISTS match_splits;
DROP TABLE IF EXISTS match_integrity;
DROP TABLE IF EXISTS player_pbs;
DROP TABLE IF EXISTS presence;
DROP TABLE IF EXISTS presence_snapshots;
DROP TABLE IF EXISTS players;
DROP TABLE IF EXISTS admin_audit;
```

删完之后再访问任意接口（或手工执行一次 [`schema.sql`](schema.sql)）即可重建空表。
**已有真实玩家的库不要执行这一节**，只想清战绩请改用 `/api/admin` 的 `reset` 动作。

---

## 第四步：把 Worker 地址填进配置文件（30 秒）

1. 在 `peakcsr-ladder` 页面顶部，复制你的专属免费地址（长得像 `https://peakcsr-ladder.你的名字.workers.dev`）。
2. 打开 `C:\Users\ASUS\AppData\Roaming\Thunderstore Mod Manager\DataFolder\PEAK\profiles\RANKED\BepInEx\config\com.peakcsr.ranked1v1.cfg`（或者直接在 [`src/Plugin.cs`](../src/Plugin.cs) 的默认值里填入），将 `CloudApiUrl` 设置为该地址即可！

---

## 第五步：核对接口是否正常（自检）

部署后直接用浏览器打开下面几个地址，都应该返回 JSON 而不是错误页：

- `https://你的地址/api/leaderboard?limit=5` → `{"ok":true,...}`
- `https://你的地址/api/profile?steamId=你的SteamID64` → `{"ok":true,...}`
- `https://你的地址/api/stats` → `{"ok":true,"totalPlayers":...}`
- `https://你的地址/api/matches/recent?limit=5` → `{"ok":true,"matches":[...]}`
- `https://你的地址/api/search?q=ab` → `{"ok":true,"entries":[...]}`
- `https://你的地址/api/version` → `{"ok":true,"latest":"0.6.0",...}`
- `https://你的地址/api/endpoints` → `{"ok":true,"primary":"...","relays":[...]}`（客户端接入点下发）

### 网站门面可用的公开只读端点

全部 `GET`、无需鉴权、响应自带 `Access-Control-Allow-Origin: *`，
前端可直接在浏览器里 fetch，不需要中间代理。

| 端点 | 参数 | 说明 |
| --- | --- | --- |
| `/api/leaderboard` | `limit`(1~100, 默认20)、`offset`(默认0) | 天梯榜，响应含 `total` 供分页；每行带结构化 `tier` |
| `/api/profile` | `steamId` | 玩家档案，含 `rank` 与 `tier` |
| `/api/history` | `steamId`、`limit`(1~500, 默认100) | 个人战绩 |
| `/api/pbs` | `steamId` | 个人最佳成绩 |
| `/api/matches/recent` | `limit`(档位 5/20/40/100, 默认20) | 全服公开战报流（已过滤作废局） |
| `/api/stats` | 无 | 全服概览：玩家数 / 总局数 / 近24h对局 / 平均ELO |
| `/api/search` | `q`(2~32 字符) | 按昵称或 Steam 名模糊搜索玩家 |
| `/api/presence/summary` | 无 | 透明代理到 VPS Go 的实时在线聚合 |
| `/api/presence/trend` | `hours`(1~72, 默认24) | 透明代理到 VPS Go 的 5 分钟粒度在线人数趋势（本地 JSON 持久化） |
| `/api/version` | 无 | 模组版本公告：`latest` / `minSupported` / `protocolVersion` |
| `/api/endpoints` | 无 | 模组接入点下发：`relays` / `primary` / `fallback`，客户端靠它换通道而无需发新版 |

`tier` 字段为结构化对象 `{ key, subdivision, tierFloor, tierCeil, progress01 }`，
文案由前端自行本地化（段位阈值源在 [`../shared/rating-rules.json`](../shared/rating-rules.json) 的 `tiers`）。

> `/api/stats` 的响应带 `Cache-Control: public, max-age=60`，
> 但 Worker 响应默认**不**进 Cloudflare 边缘缓存，该头只对浏览器与下游 CDN 生效。
> 若要用边缘缓存挡 D1 额度，需另行配置 Cache Rules 或 `caches.default`。

后台后门自检（PowerShell）：

```powershell
$body = @{ action = "reset"; note = "self check" } | ConvertTo-Json
Invoke-RestMethod -Uri "https://你的地址/api/admin" -Method Post `
  -ContentType "application/json" `
  -Headers @{ "X-Admin-Token" = "你设置的ADMIN_TOKEN" } `
  -Body $body
```

后台可用动作：

| action | 参数 | 说明 |
| --- | --- | --- |
| `recent` | `limit`（可选，默认 20） | 列出最近结算的对局，用来找要作废的 `matchKey` |
| `void` | `matchKey`，或 `inviteCode` + `seed` | 作废某场对局，回滚双方 ELO 与胜负场次 |
| `void-batch` | `steamIds`（两人时只回滚彼此交手）、`matchKeys`（可选）、`sinceMs`/`untilMs`（可选）、`dryRun`（默认 `true`，传 `false` 执行） | 批量作废并按时间从新到旧回滚 |
| `send-message` | `steamId`、`title`、`body`（可选 `type`、`markdown`、`expiresInDays`） | 给指定玩家的游戏内收件箱投递定向系统邮件（只通知，不封禁） |
| `list-messages` | `steamId`（可选） | 查看已投递的定向邮件 |
| `set-elo` | `steamId`、`elo` | 直接改某人的 ELO（会同时更新 Peak） |
| `list-pbs` | `steamId` | 列出某人的全部 PB，定位要修的 `category`/`subKey` |
| `delete-pb` | `steamId`、`category`、`subKey`（可选） | 删除某人的 PB（不传 `subKey` 则删该类别全部） |
| `set-pb` | `steamId`、`category`、`subKey`、`timeMs` 等 | 直接覆盖某条 PB，绕过"更快才覆盖"守卫，用于修复脏值卡死 |
| `reset` | 无 | 清空所有对局与战绩，保留玩家档案 |
| `wipe` | 无 | 连玩家档案一起清空 |

所有后台操作都会写入 `admin_audit` 表留痕。

### 用脚本操作（推荐，不用手写 JSON）

仓库里带了 [`tools/pcsr-admin.ps1`](../tools/pcsr-admin.ps1)，先把 token 放进环境变量（只在本窗口生效，不会写进任何文件）：

```powershell
$env:PCSR_ADMIN_TOKEN = "你设置的ADMIN_TOKEN"
```

然后在**仓库根目录**执行：

```powershell
# 1) 看最近 20 场结算，找到要处理的那一行
.\tools\pcsr-admin.ps1 -Action recent

# 2) 作废某一场（推荐：直接用 recent 列出来的 matchKey）
.\tools\pcsr-admin.ps1 -Action void -MatchKey "SPY4NQ|761912949" -Note "对手拔线，人工回滚"

# 2b) 也可以给房间号 + 种子，脚本自己拼 matchKey
.\tools\pcsr-admin.ps1 -Action void -InviteCode SPY4NQ -Seed 761912949

# 3) 手动修正某人分数
.\tools\pcsr-admin.ps1 -Action set-elo -SteamId 76561198000000000 -Elo 1443 -Note "误扣分回补"

# 4) 测试期清库（保留玩家档案，清零战绩与对局）
.\tools\pcsr-admin.ps1 -Action reset

# 5) 彻底清空（连玩家档案一起删，需要手动输入 WIPE 确认）
.\tools\pcsr-admin.ps1 -Action wipe
```

> **典型场景：某玩家被网络问题误扣分**
>
> 1. `-Action recent` 找到那一局的 `matchKey`
> 2. `-Action void -MatchKey "..."` → 双方 ELO 与胜负场次一起回滚，对局标记为 `is_void`
> 3. 玩家下次进游戏，客户端会从云端拉回正确的权威分数
>
> **典型场景：确认某人恶意拔线**
> 直接 `-Action void` 把该局作废（双方都不扣分），然后按社区规则线下处理，
> 后续可再加人工封禁表，不需要改评分算法误伤所有掉线玩家。

---

## 附：查看日志

游戏进程本身没有控制台窗口，日志只写进 `BepInEx/LogOutput.log`。
**发布包不包含任何内置日志窗口**（Thunderstore 不接受遗留调试工具），查看日志请用以下方式：

- Thunderstore Mod Manager / r2modman 的 **Log Output** 面板（推荐，实时刷新）
- 编辑器直接打开 `BepInEx/LogOutput.log`
- 需要终端跟随时（本地开发构建可用 `.\build.ps1 -Dev`，会额外编入实时日志窗口）：

```powershell
Get-Content "BepInEx\LogOutput.log" -Wait -Tail 200
```
