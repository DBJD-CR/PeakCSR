# PeakCSR 实时对局 SSE + 在线状态 + RANKED 兼容匹配服务（Go · VPS 本机部署）

`pcsr-live` 是运行在 VPS 本机的超轻量 Go 单二进制内存聚合服务，同时承接：

1. **游戏客户端赛中实时状态推送 + 网页端 0 延迟 SSE 直播流**（`/api/live/*`）；
2. **仅 PCSR 魔数房承接的匹配/房间/实时 WebSocket 服务**（`/ranked/races*`，经 Caddy `/rp/*` 对外暴露），外加供 Cloudflare 结算核验回查的 `/internal/races/{code}`；
3. **全服大厅聊天室 + 赛后高光播报 + 管理员秒级喊话**（`/api/chat/*`，WebSocket + HTTP）；
4. **全服实时在线状态 presence**（`/api/presence*`：纯内存四态互斥聚合 `lobby` 在大厅 / `queued` 匹配中 / `active` 激战中 / `spectating` 观战中，零 D1 写入；5 分钟趋势桶内存聚合 + 本地 JSON 落盘）。

- **VPS 只承接 PCSR 房间与模组白名单**：客户端 `RankedRelayPatch` 只把带 PCSR 魔数（`autoEndMs` 150000~150179 且结构自洽）的房间 HTTP/WS 改道到 `/rp/*`；原版 RANKED 普通 Live Race 房、榜单、积分、成绩上传一律由客户端直连 RANKED 官方，不再消耗 VPS 流量。本服务端二次强制校验：非魔数或结构洞位魔数的建房一律拒绝（`pcsr_room_only`）。`/ranked/mods/allowlist`（经 `/rp/ranked/mods/allowlist` 访问）由 VPS 直接下发内置白名单（24 条官方对齐 GUID），PCSR 客户端的 `ModAllowlistSourcePatch` 优先拉取自该路径，失败或超时再回退 RANKED 官方接口；其余非 PCSR 房间辅助接口不在 VPS 提供。`HandleLive` 与状态快照提供权威房间状态，供结算交叉核验使用。
- **赛中遥测与 SSE 绕过 Workers**：赛中进度、体力条、物品栏、分段打卡与 SSE 直播流全在 VPS 内存聚合并扇出；仅当玩家档案未命中或 8 分钟缓存过期时，异步向上游 `PCSR_PROFILE_API_BASE` 请求一次 `/api/profile`（同一 `steamId` 过期后回流会再次触发刷新）。
- **不暴露房间邀请码**：客户端上报的 `roomCode` 在服务端立刻转为单向 SHA-256 匿名 ID（`m_xxxxxxxxxxxx`），绝不泄露给前端。
- **严守盲打红线**：协议不含 `seed`、`levelIndex` 或未到达的后续群系路线。
- **实时帧带宽裁剪**：非观战者收不到 `Position/Anim/Look/Pose` 字段，单场直播带宽约降 60~80%，不影响进度/体力/状态/物品/分段等 PCSR 判定数据。

---

## 1. 编译单二进制（零外部依赖）

```bash
cd live-server
CGO_ENABLED=0 GOOS=linux GOARCH=amd64 go build -ldflags="-s -w" -o pcsr-live ./cmd/pcsr-live
```

把生成的 `pcsr-live` 上传到 VPS（例如 `/usr/local/bin/pcsr-live` 并 `chmod +x`）。

---

## 2. systemd 托管（开机自启 + 自动拉起）

新建 `/etc/systemd/system/pcsr-live.service`：

```ini
[Unit]
Description=PeakCSR Live Match SSE Server
After=network.target

[Service]
Type=simple
User=www-data
StateDirectory=pcsr-live
ExecStart=/usr/local/bin/pcsr-live
Restart=always
RestartSec=2
Environment=PCSR_LIVE_ADDR=127.0.0.1:8788
Environment=PCSR_PROFILE_API_BASE=https://peakcsr-ladder.3405689090.workers.dev
Environment=PCSR_TRUST_PROXY=true
Environment=PCSR_MAX_CONNS=400
Environment=PCSR_MAX_CONNS_PER_IP=5
Environment=PCSR_ADMIN_TOKEN=<与 Cloudflare ADMIN_TOKEN 保持一致，供管理员全服喊话使用>
Environment=PCSR_CHAT_MAX_CONNS=2000
Environment=PCSR_CHAT_MAX_CONNS_PER_IP=8
# 四层流量分区保护：每月 17 号 (UTC+8) 重置，默认预算 300 GB 双向网卡流量
Environment=PCSR_TRAFFIC_MONTHLY_GB=300
Environment=PCSR_TRAFFIC_RESET_DAY=17
Environment=PCSR_TRAFFIC_TZ_OFFSET_HOURS=8
Environment=PCSR_TRAFFIC_ECO_RATIO=0.75
Environment=PCSR_TRAFFIC_LOWPOWER_RATIO=0.85
Environment=PCSR_TRAFFIC_PROTECT_RATIO=0.95
# 留空自动从 /proc/net/route 找默认出口网卡；如商家统计的是 eth0 可显式指定
Environment=PCSR_TRAFFIC_IFACE=

[Install]
WantedBy=multi-user.target
```

启用并检查状态：

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now pcsr-live
curl -s http://127.0.0.1:8788/api/live/health
```

---

## 3. Caddy 配置增量（无需换 Nginx）

在现有 `pcsr.dbjd.cafenya.top` 站点块中，**放在通用 `/api/*` 反代 Cloudflare Worker 之前**：

> 访问日志说明：VPS 已开启站点级访问日志 `/var/log/caddy/access.log`（JSON 格式，50MiB 滚动，保留 30 天，由 `caddy:caddy` 读写），记录真实客户端 IP，便于事后追溯请求来源。新建站点时确保 `/var/log/caddy` 属主为 `caddy:caddy`（否则 reload 会因权限不足失败）。

```caddyfile
log {
    output file /var/log/caddy/access.log {
        roll_size 50MiB
        roll_keep 5
        roll_keep_for 720h
    }
    format json
}

# 全服实时在线状态 presence：直接走本机 Go 内存服务（必须放在通用 /api/* 反代 Cloudflare 之前！）
# 不覆盖 X-Forwarded-For，让 Caddy 自动在客户端/Worker 传来的链尾追加真实对端 IP
handle /api/presence* {
    reverse_proxy 127.0.0.1:8788
}

# 【已有】全服大厅聊天室 WebSocket 与高光/喊话接口（必须放在通用 /api/* 反代 Cloudflare 之前！）
handle /api/chat/* {
    reverse_proxy 127.0.0.1:8788 {
        flush_interval -1
        header_up -CF-Connecting-IP
        header_up -X-Real-IP
        header_up X-Forwarded-For {remote_host}
        transport http {
            read_timeout 0
            write_timeout 0
            compression off
        }
    }
}

# SSE 长连接：关闭输出缓冲，不套 gzip/zstd，收到即推；剥离客户端伪造头并由 Caddy 写入真实 IP
handle /api/live/stream {
    reverse_proxy 127.0.0.1:8788 {
        flush_interval -1
        header_up -CF-Connecting-IP
        header_up -X-Real-IP
        header_up X-Forwarded-For {remote_host}
    }
}

# 客户端赛中上报、快照、曲线、健康检查与流量水位状态：直走本机 Go 内存服务
handle /api/live/* {
    reverse_proxy 127.0.0.1:8788 {
        header_up -CF-Connecting-IP
        header_up -X-Real-IP
        header_up X-Forwarded-For {remote_host}
    }
}

handle /api/traffic/* {
    reverse_proxy 127.0.0.1:8788
}

# PCSR 房间匹配 + 实时 WebSocket（仅 PCSR 魔数房的客户端请求会映射到 /rp/*）
# 不剥离前缀：Go 服务同时接受 /rp/ranked/... 与 /ranked/...（/rp/internal/races/{code} 供 Worker 核验）
# WebSocket 需要长连接与不缓冲，关闭上游压缩并放宽超时
handle /rp/* {
    reverse_proxy 127.0.0.1:8788 {
        flush_interval -1
        header_up -CF-Connecting-IP
        header_up -X-Real-IP
        header_up X-Forwarded-For {remote_host}
        transport http {
            read_timeout 0
            write_timeout 0
            compression off
        }
    }
}
```

重载 Caddy：

```bash
sudo systemctl reload caddy
```

---

## 4. 环境变量一览

| 变量名 | 默认值 | 说明 |
| --- | --- | --- |
| `PCSR_LIVE_ADDR` | `127.0.0.1:8788` | 仅监听本机回环，由 Caddy 反代对外 |
| `PCSR_PROFILE_API_BASE` | `https://peakcsr-ladder.3405689090.workers.dev` | 异步拉取玩家档案缓存的上游地址 |
| `PCSR_SHARED_SALT` | `PEAKCSR_CLOUD_V1_2026` | 需与客户端 `CloudLadderClient.SharedCloudSalt` 一致 |
| `PCSR_MATCH_ID_SALT` | 同 `PCSR_SHARED_SALT` | 用于混淆匿名对局 ID |
| `PCSR_REQUIRE_SIGNATURE` | `true` | 是否强制校验上报签名 |
| `PCSR_TRUST_PROXY` | `true` | 信任本机 Caddy 的 `X-Forwarded-For` |
| `PCSR_MAX_CONNS` | `400` | 全局最大并发 SSE 连接数 |
| `PCSR_MAX_CONNS_PER_IP` | `5` | 单 IP 最大并发 SSE 连接数 |
| `PCSR_RANKED_REQUIRE_KEY` | `true` | 是否校验 RANKED 客户端自带的 `X-API-Key` |
| `PCSR_PRESENCE_STATE_FILE` | `/var/lib/pcsr-live/presence-trend.json` | 5 分钟在线趋势桶落盘路径（配合 systemd `StateDirectory=pcsr-live` 自动授权给 `www-data`） |
| `PCSR_CHAT_HISTORY_FILE` | `/var/lib/pcsr-live/chat-history.json` | 全服聊天历史、最大序号 `seq` 与段位晋升永久已播记录（`tier_announced`）落盘路径（15 秒脏数据自动落盘 + 停机 `Close()` 强制落盘，重启自动恢复最近 120 条 7 天内的记录；登山家/夏尔巴晋升每玩家终身只播一次） |
| `PCSR_TRAFFIC_MONTHLY_GB` | `300` | VPS 月度双向流量套餐总量（GB） |
| `PCSR_TRAFFIC_RESET_DAY` | `17` | 每月账期重置日（默认 17 号） |
| `PCSR_TRAFFIC_TZ_OFFSET_HOURS` | `8` | 重置时刻所属时区（默认 UTC+8 北京时间 00:00） |
| `PCSR_TRAFFIC_ECO_RATIO` / `PCSR_TRAFFIC_LOWPOWER_RATIO` / `PCSR_TRAFFIC_PROTECT_RATIO` | `0.75` / `0.85` / `0.95` | 进入节能 / 低功耗 / 深度保护的流量占比阈值（带回差防抖动） |
| `PCSR_TRAFFIC_IFACE` | 空（自动探测默认路由出口网卡） | 参与计量的 Linux 网卡名（直接读 `/sys/class/net/<iface>/statistics` 的 `rx_bytes + tx_bytes`） |
| `PCSR_TRAFFIC_STATE_FILE` | `/var/lib/pcsr-live/traffic-guard.json` | 当前账期网卡基线持久化路径；同目录会写出 `traffic-guard-shared.json` 供 `pcsr-download` 共享读取水位 |

### 四层流量分区与自动降级规则

| 分区 | 包含接口/流量 | 触发保护行为 |
| --- | --- | --- |
| **P0 核心对局（永不降级）** | 房间建房/进出/状态/对局 WebSocket（`/rp/ranked/races*`）、Worker 核验回查（`/rp/internal/races*`）、战报结算（`/api/report`） | **任何流量档位下都不限流、不断连**，确保能匹配、能打完、能结算 |
| **P1 基础体验（轻度收敛）** | 在线状态 `/api/presence*`、全服聊天 `/api/chat/*`、榜单/战绩 API | 不受限流阻断，保持内存聚合；客户端轮询降频降低中转次数 |
| **P2 赛中遥测与大厅轮询（服务端下发档位自动放宽）** | `/api/live/push` 与 `/ranked/races/lobbies` 响应头携带 `X-PCSR-Traffic-Level: 0/1/2/3` | 客户端读取该响应头：正常档按原 1.5s 心跳（重要事件 0.6s 快推）与 2.5s 大厅轮询；进入 `eco` 后大厅轮询放宽至 4s、纯心跳放宽至 3s；`lowpower` 后放宽至 6.25s 与 6s（死亡/登顶/结算不受降频影响） |
| **P3 网页 SSE 与下载（最先降级）** | `/api/live/stream`、`/api/live/curve`、`/dl/*.zip` | **≥75% (`eco`)**：SSE 合并推送窗口从 250ms 拉到 750ms、不重复推静态权重数组，SSE 并发上限减半（最高 200），下载全局限速减半；**≥85% (`lowpower`)**：SSE 合并窗口拉到 2s、SSE 并发上限降到 80，下载限速压到 20%；**≥95% (`protected`)**：暂停网页 SSE 主动推送（返回 429 + `Retry-After: 300`），网页前端自动切换为每 30 秒拉一次 `/api/live/snapshot` 快照兜底，下载网关提前 302 跳转 GitHub；到下一个 17 号账期自动恢复全部全速 |

查看当前流量水位与档位：

```bash
curl -s http://127.0.0.1:8788/api/traffic/status
```
