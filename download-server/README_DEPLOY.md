# PeakCSR 模组下载网关（pcsr-download）部署说明

轻量级 Go 静态分发保护网关，监听 `127.0.0.1:8789`，由 Caddy 将 `/dl/*` 反向代理过来。

## 保护策略

- 文件名白名单：只接受 `DBJD-CR-PeakCSR-X.Y.Z.zip`，拒绝目录穿越与任意文件读取。
- 防盗链：拦截 `Referer` 非白名单域名的外链请求（允许空 Referer，兼容浏览器直链/下载工具）。
- IP 频率限制：默认 15 次/分钟、突发 6 次，超出返回 `429` + `Retry-After: 60`。
- 并发限制：单 IP 最多 2 个并发下载，全局最多 32 个并发，超出返回 `429`。
- 带宽限速：单连接 4 MB/s，全局总带宽 24 MB/s（保护同机 `pcsr-live` SSE 与对局流量）。
- 账期流量预算：默认 **50 GB/账期**（独立计数镜像实际发出的字节数，持久化到 `/var/lib/pcsr-download/state.json`，与整机流量账期一致按**北京时间每月 17 号 00:00** 自动清零）。超额后所有 `/dl/*.zip` 自动 `302` 跳转到对应 GitHub Release 附件，零 VPS 下载流量。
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
- systemd 服务：`/etc/systemd/system/pcsr-download.service`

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
