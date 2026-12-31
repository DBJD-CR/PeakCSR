# PeakCSR 模组下载网关（pcsr-download）部署说明

轻量级 Go 静态分发保护网关，监听 `127.0.0.1:8789`，由 Caddy 将 `/dl/*` 反向代理过来。

## 保护策略

- 文件名白名单：模组静态下载 `/dl/<文件名>` 只接受 `DBJD-CR-PeakCSR-X.Y.Z.zip`，拒绝目录穿越与任意文件读取；回放文件走独立的 `/dl/replays/*` 接口（见下节）。
- 防盗链：拦截 `Referer` 非白名单域名的外链请求（允许空 Referer，兼容浏览器直链/下载工具）。
- IP 频率限制：默认 15 次/分钟、突发 6 次，超出返回 `429` + `Retry-After: 60`。
- 并发限制：单 IP 最多 2 个并发下载，全局最多 32 个并发，超出返回 `429`。
- 带宽限速：单连接 4 MB/s，全局总带宽 24 MB/s（保护同机 `pcsr-live` SSE 与对局流量）。
- 账期流量预算：默认 **50 GB/账期**（独立计数镜像实际发出的字节数，**模组 zip 安装包下载与回放包下载共用同一账本**，持久化到 `/var/lib/pcsr-download/state.json`，与整机流量账期一致按**北京时间每月 17 号 00:00** 自动清零）。超额后模组 zip `/dl/*.zip` 自动 `302` 跳转到对应 GitHub Release 附件；回放包下载因 GitHub 无托管文件而返回 `429` 暂停下载，不消耗 VPS 下载流量。
- **四层流量分区联动**：自动读取 `pcsr-live` 写出的 `/var/lib/pcsr-live/traffic-guard-shared.json`（可用环境变量 `PCSR_TRAFFIC_SHARED_FILE` 覆盖路径）：
  - 整机流量 ≥75% (`eco`)：下载全局限速减半（本进程级独立令牌桶，不干扰其他连接）；
  - 整机流量 ≥85% (`lowpower`)：下载全局限速压至 20%；
  - 整机流量 ≥95% (`protected`)：直接提前按「预算耗尽」处理，所有下载 `302` 跳 GitHub；
  - 若该共享文件超过 120 秒未刷新（例如 `pcsr-live` 停机维护），下载网关自动忽略整机水位，退回自身 50 GB 独立预算策略。
- 未托管在镜像上的历史版本（如 `0.6.30`）：访问 `/dl/...` 也会自动 `302` 跳转 GitHub 备用链接。
- 支持 HTTP `Range` 断点续传（由 `http.ServeContent` 原生处理），同时纳入限速与流量预算统计。

## 目录约定

- 安装包目录：`/var/www/pcsr-releases/`（属主 `dbjd:dbjd`，权限 `0755`）
  - 刻意放在 `/var/www/pcsr/` 之外，防止 `website/deploy.sh` 的 `rsync --delete` 误删安装包。
- 状态目录：`/var/lib/pcsr-download/`（属主 `www-data:www-data`）
- 回放目录：`/var/lib/pcsr-download/replays/`（自动建在状态目录下，落在 `ReadWritePaths` 允许范围内）
- systemd 服务：`/etc/systemd/system/pcsr-download.service`

## 对局回放托管接口（与模组安装包共用 50GB 月度流量预算）

所有接口均挂在 `/dl/replays/*` 下，因此 **Caddy 无需新增任何配置**（已有 `handle /dl/*` 反代到 `127.0.0.1:8789`），下载字节直接计入本进程现有的 50GB 账期预算与四层流量水位限速（≥75% 减半、≥85% 20%、≥95% 阻断）：

| 接口 | 方法 | 说明 |
| --- | --- | --- |
| `/dl/replays/upload` | POST (raw bytes) | 客户端赛后上传半轨 `.pcrep`。Query: `matchKey`(房号\|种子)、`steamId`(17位)、`sha256`、`sig`。单轨上限 16MB，严格校验 `matchKey` 与包内房号/种子一致，并校验包内 `isPcsr`/`autoEnd` 为本版本 PCSR 魔数、`mp` 人数上限为 2（拒绝非 1v1 魔数房回放）；签名 = `SHA256(steamId\|matchKey\|sha256\|PEAKCSR_CLOUD_V1_2026)` 前 16 hex；同 matchKey 的两名选手自动配成双人局 |
| `/dl/replays/status` | GET | 查询某 `matchKey` 是否已收录、轨道数与体积，网站详情页「下载回放」按钮用 |
| `/dl/replays/list` | GET | 全服公开回放列表，支持 `steamId`、`steamIds`（逗号分隔的候选 SteamID，与 `q` 取并集，供 PCSR 昵称解析后搜索）、`q`（Steam 名模糊搜索）、`limit` 参数 |
| `/dl/replays/download` | GET | 下载指定 `matchKey` 回放：单人时返回 `.pcrep`，双人到齐时返回 zip 包（内嵌两份轨道 + manifest.json），限速/并发/月度预算全生效 |
| `/dl/replays/keep` | POST | 管理员收藏保护（Header `X-Admin-Token` 需与 `PCSR_ADMIN_TOKEN` 一致；`?matchKey=...&keep=true`），收藏局不会被自动过期清理 |

容量保护参数（已在 `pcsr-download.service` 配好默认值）：

| 环境变量 | 默认值 | 说明 |
| --- | --- | --- |
| `PCSR_REPLAY_DIR` | `/var/lib/pcsr-download/replays` | 回放落盘目录 |
| `PCSR_REPLAY_MAX_GB` | `6` | 回放库磁盘硬上限（约可存 4,000~6,000 场；超出按 LRU 先删非收藏局） |
| `PCSR_REPLAY_KEEP_DAYS` | `60` | 非收藏回放默认保留天数（60 天约 3,600 场 × 1MB ≈ 3.6GB） |
| `PCSR_ADMIN_TOKEN` | 空 | 用于 `/dl/replays/keep` 的收藏管理令牌（可选） |

客户端上传失败会自动落盘到 `BepInEx/config/PeakCSR/<steamId>/replay_upload_queue/` 并在后台重试 7 天；玩家强退崩溃时的临时 checkpoint 也会在下次启动时恢复成完整度有限的本地回放。

## Caddy 片段（pcsr.dbjd.cafenya.top 内）

```caddy
encode zstd gzip

handle /dl/* {
    reverse_proxy 127.0.0.1:8789 {
        header_up -CF-Connecting-IP
        header_up -X-Real-IP
        header_up X-Forwarded-For {remote_host}
        transport http {
            read_timeout 0
            write_timeout 0
        }
    }
}

@immutableAssets path /assets/fonts/* /assets/items/* /assets/status/* /assets/flags/*
header @immutableAssets Cache-Control "public, max-age=86400"
@indexHtml path / /index.html
header @indexHtml Cache-Control "no-cache"
@releasesJson path /assets/releases.json
header @releasesJson Cache-Control "no-cache"
```

## 首次部署命令

```powershell
$env:CGO_ENABLED = "0"
cd download-server
go test ./...
$env:GOOS = "linux"; $env:GOARCH = "amd64"
go build -trimpath -ldflags="-s -w" -o ../bin/pcsr-download-linux-amd64 .
```

上传二进制与 `pcsr-download.service` 到服务器 `/tmp/` 后执行 sudo 安装、启动服务、校验 `caddy validate` 后 reload Caddy。

## 日常发布新版本

使用仓库根目录脚本（会自动更新 `website/assets/releases.json` 的体积与 SHA256）：

```powershell
# 仅同步到 VPS 镜像（然后重新部署 website/）
.\tools\publish-release.ps1 -SkipBuild -SyncMirror -SshKey "$env:USERPROFILE\.ssh\id_ed25519_pc"

# 同步 VPS 镜像 + 上传 GitHub Release 备用下载
.\tools\publish-release.ps1 -SkipBuild -SyncMirror -UploadGitHub -SshKey "$env:USERPROFILE\.ssh\id_ed25519_pc"
```

## 更新日志整理

等 0.7 系列稳定后，编辑 `website/assets/releases.json`：

- 删除 `pending` 字段（或置为 `null`）即可移除「日志整理中」占位卡。
- 在每个版本的 `entries` 数组中按类型填写条目，支持以下 8 种 `type`：

| type | 标签名 | 颜色 |
| --- | --- | --- |
| `feature` | 新功能 | 绿 `#2fbf6a` |
| `change` | 调整 | 金 `#f2b705` |
| `improve` | 优化 | 青 `#22c1b5` |
| `fix` | 修复 | 蓝 `#5b80f0` |
| `ui` | 界面 | 粉 `#ec6aa8` |
| `compat` | 适配 | 紫 `#b26cff` |
| `security` | 安全 | 珊瑚红 `#ff6b5c` |
| `other` | 杂项 | 灰蓝 `#9aa4b8` |

可选字段：`title`（条目前加粗小标题）、`text`（正文）。
