# PeakCSR 实时对局 SSE + RANKED 兼容匹配服务（Go · VPS 本机部署）

`pcsr-live` 是运行在 VPS 本机的超轻量 Go 单二进制内存聚合服务，同时承接：

1. **游戏客户端赛中实时状态推送 + 网页端 0 延迟 SSE 直播流**（`/api/live/*`）；
2. **RANKED 兼容的匹配/房间/实时 WebSocket 服务**（`/ranked/*`，经 Caddy `/rp/*` 对外暴露）。

- **彻底摆脱 RANKED 上游依赖**：客户端的 [`RankedRelayPatch`](../src/Patches/Network/RankedRelayPatch.cs) 把 `followme-peak.ddns.net` 的 HTTPS/WSS 改道到 `/rp/*`，本服务直接提供房间状态机、`/ranked/races/{code}/live` WS 与 `LiveFrame` 扇出；即使原 RANKED 后端 502 也不影响匹配与开赛。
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
ExecStart=/usr/local/bin/pcsr-live
Restart=always
RestartSec=2
Environment=PCSR_LIVE_ADDR=127.0.0.1:8788
Environment=PCSR_PROFILE_API_BASE=https://peakcsr-ladder.3405689090.workers.dev
Environment=PCSR_TRUST_PROXY=true
Environment=PCSR_MAX_CONNS=400
Environment=PCSR_MAX_CONNS_PER_IP=5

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

```caddyfile
# SSE 长连接：关闭输出缓冲，不套 gzip/zstd，收到即推；剥离客户端伪造头并由 Caddy 写入真实 IP
handle /api/live/stream {
    reverse_proxy 127.0.0.1:8788 {
        flush_interval -1
        header_up -CF-Connecting-IP
        header_up -X-Real-IP
        header_up X-Forwarded-For {remote_host}
    }
}

# 客户端赛中上报、快照、曲线与健康检查：直走本机 Go 内存服务
handle /api/live/* {
    reverse_proxy 127.0.0.1:8788 {
        header_up -CF-Connecting-IP
        header_up -X-Real-IP
        header_up X-Forwarded-For {remote_host}
    }
}

# RANKED 兼容匹配 + 实时 WebSocket（客户端 RankedRelayPatch 映射到 /rp/*）
# 不剥离前缀：Go 服务同时接受 /rp/ranked/... 与 /ranked/...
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
