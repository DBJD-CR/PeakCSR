package main

import (
	"context"
	"encoding/json"
	"errors"
	"log/slog"
	"net/http"
	"os"
	"os/signal"
	"strconv"
	"strings"
	"syscall"
	"time"

	"github.com/DBJD-CR/PeakCSR/live-server/internal/live"
)

func main() {
	logger := slog.New(slog.NewTextHandler(os.Stdout, &slog.HandlerOptions{
		Level: slog.LevelInfo,
	}))
	slog.SetDefault(logger)

	addr := envString("PCSR_LIVE_ADDR", "127.0.0.1:8788")
	profileAPI := envString("PCSR_PROFILE_API_BASE", "https://peakcsr-ladder.3405689090.workers.dev")
	sharedSalt := envString("PCSR_SHARED_SALT", live.DefaultSharedSalt)
	matchSalt := envString("PCSR_MATCH_ID_SALT", sharedSalt)
	requireSig := envBool("PCSR_REQUIRE_SIGNATURE", true)
	trustProxy := envBool("PCSR_TRUST_PROXY", true)
	maxConns := envInt("PCSR_MAX_CONNS", 400)
	maxPerIP := envInt("PCSR_MAX_CONNS_PER_IP", 5)

	hubCfg := live.DefaultHubConfig()
	hubCfg.MatchIDSalt = matchSalt
	hubCfg.MaxConns = maxConns
	hubCfg.MaxConnsPerIP = maxPerIP

	hub := live.NewHub(hubCfg, nil)
	profiles := live.NewProfileCache(profileAPI, 8*time.Minute, hub.OnProfileUpdated)
	hub.SetProfileCache(profiles)

	// PCSR 房间匹配/实时服务: 只承接带 PCSR 魔数的房间与 WS 通道, 原版普通 RANKED 服务直连官方
	rankedHub := live.NewRankedHub()
	// 大厅列表用档案缓存里的 PCSR 昵称做展示名 (没有档案时回退 Steam 名)
	rankedHub.SetProfileCache(profiles)
	rankedHandler := live.NewRankedHandler(rankedHub, live.RankedConfig{
		TrustProxy: trustProxy,
		RequireKey: envBool("PCSR_RANKED_REQUIRE_KEY", true),
		Logger:     logger,
	})

	mux := http.NewServeMux()
	handler := live.NewHandler(hub, live.ServerConfig{
		SharedSalt:        sharedSalt,
		RequireSignature:  requireSig,
		TrustProxy:        trustProxy,
		MaxClockSkew:      5 * time.Minute,
		HeartbeatInterval: 25 * time.Second,
		PushRatePerMin:    180,
		AllowedCORSOrigin: envString("PCSR_CORS_ORIGIN", "*"),
		Logger:            logger,
	})
	handler.RegisterRoutes(mux)
	rankedHandler.RegisterRoutes(mux)

	// 全服大厅聊天室 / 赛后高光广播 / 管理员喊话
	chatHub := live.NewLobbyChatHub(live.LobbyChatConfig{
		Salt:          envString("PCSR_SHARED_SALT", live.DefaultSharedSalt),
		AdminToken:    envString("PCSR_ADMIN_TOKEN", ""),
		RequireSig:    requireSig,
		TrustProxy:    trustProxy,
		MaxConns:      envInt("PCSR_CHAT_MAX_CONNS", 2000),
		MaxConnsPerIP: envInt("PCSR_CHAT_MAX_CONNS_PER_IP", 8),
		ProfileAPI:    envString("PCSR_PB_API_BASE", profileAPI),
		HistoryFile:   envString("PCSR_CHAT_HISTORY_FILE", "/var/lib/pcsr-live/chat-history.json"),
		Logger:        logger,
	})
	chatHub.SetProfileCache(profiles)
	chatHub.RegisterRoutes(mux)

	// 全服在线状态 presence: 纯内存聚合, 四态互斥 (大厅 / 匹配 / 激战 / 观战), 不再消耗 D1 额度
	presenceHub := live.NewPresenceHub(live.PresenceConfig{
		TrustProxy:    trustProxy,
		StateFilePath: envString("PCSR_PRESENCE_STATE_FILE", "/var/lib/pcsr-live/presence-trend.json"),
		Logger:        logger,
	})
	presenceHub.RegisterRoutes(mux)

	// 四层流量分区守护: 每月 17 号 (UTC+8) 重置账期, 默认预算 300 GB 双向网卡字节
	trafficGuard := live.NewTrafficGuard(live.TrafficGuardConfig{
		MonthlyBudgetBytes: int64(envInt("PCSR_TRAFFIC_MONTHLY_GB", 300)) * 1000 * 1000 * 1000,
		EcoRatio:           envFloat("PCSR_TRAFFIC_ECO_RATIO", 0.75),
		LowPowerRatio:      envFloat("PCSR_TRAFFIC_LOWPOWER_RATIO", 0.85),
		ProtectRatio:       envFloat("PCSR_TRAFFIC_PROTECT_RATIO", 0.95),
		ResetDayOfMonth:    envInt("PCSR_TRAFFIC_RESET_DAY", 17),
		TZOffsetHours:      envInt("PCSR_TRAFFIC_TZ_OFFSET_HOURS", 8),
		NetIface:           envString("PCSR_TRAFFIC_IFACE", ""),
		StateFilePath:      envString("PCSR_TRAFFIC_STATE_FILE", "/var/lib/pcsr-live/traffic-guard.json"),
		Logger:             logger,
	})
	hub.SetTrafficGuard(trafficGuard)
	handler.SetTrafficGuard(trafficGuard)
	rankedHub.SetTrafficGuard(trafficGuard)
	trafficStatus := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json; charset=utf-8")
		w.Header().Set("Access-Control-Allow-Origin", "*")
		w.Header().Set("Cache-Control", "no-store")
		_ = json.NewEncoder(w).Encode(map[string]any{"ok": true, "traffic": trafficGuard.Snapshot()})
	})
	mux.Handle("GET /api/traffic/status", trafficStatus)

	// 兼容 Caddy 未剥离前缀的场景: /rp/ranked/... 直接落到 /ranked/...
	// 不用 http.StripPrefix: 它会包装 ResponseWriter 导致 WebSocket Hijack 失败
	root := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		r2 := r
		if strings.HasPrefix(r.URL.Path, "/rp/") {
			r2 = r.Clone(r.Context())
			r2.URL.Path = strings.TrimPrefix(r.URL.Path, "/rp")
		}
		trafficGuard.TrafficMiddleware(mux).ServeHTTP(w, r2)
	})

	srv := &http.Server{
		Addr:              addr,
		Handler:           root,
		ReadHeaderTimeout: 5 * time.Second,
		ReadTimeout:       10 * time.Second,
		// SSE/WebSocket 是长连接，不能设全局 WriteTimeout 否则会被强制断开
		WriteTimeout: 0,
		IdleTimeout:  120 * time.Second,
	}

	ctx, stop := signal.NotifyContext(context.Background(), syscall.SIGINT, syscall.SIGTERM)
	defer stop()

	serveErrCh := make(chan error, 1)
	go func() {
		logger.Info("PeakCSR 实时对局与 RANKED 兼容服务启动",
			"addr", addr,
			"profile_api", profileAPI,
			"require_sig", requireSig,
			"max_conns", maxConns,
			"max_per_ip", maxPerIP,
		)
		if err := srv.ListenAndServe(); err != nil && !errors.Is(err, http.ErrServerClosed) {
			logger.Error("HTTP 服务异常退出", "error", err)
			serveErrCh <- err
			stop()
		}
	}()

	<-ctx.Done()
	logger.Info("收到退出信号，正在优雅关闭实时服务...")

	// 运维红线：重启 pcsr-live 会清空内存中的 RANKED 房间、SSE 观战连接和聊天长连接
	// （聊天历史已落盘会自动恢复，SSE/聊天会自动重连；进行中的对局会作废）
	// 任何会话/AI 重启前必须 curl http://127.0.0.1:8788/api/live/health：
	//   - 若 matches > 0：绝对不要重启，先问用户确认；
	//   - 若 matches == 0 但 clients > 0 或 /api/chat/stats 的 online > 0：说明当前只有网页观战/聊天连接、
	//     没有进行中对局，向用户说明后征得确认（或用户已明确说“确认重启/全量部署含重启”时执行）
	//     确认前可先完成网站同步和二进制 install
	// 严禁为排障抓栈擅自发送 SIGQUIT 或杀进程重启

	// 先断开所有 SSE/WS 长连接，避免 srv.Shutdown 被拖住
	trafficGuard.Close()
	hub.Close()
	rankedHub.Close()
	chatHub.Close()
	presenceHub.Close()

	shutdownCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	if err := srv.Shutdown(shutdownCtx); err != nil {
		logger.Warn("HTTP 服务优雅关闭超时", "error", err)
	}

	select {
	case err := <-serveErrCh:
		logger.Error("实时对局服务因监听失败非正常退出", "error", err)
		os.Exit(1)
	default:
		logger.Info("实时对局服务已安全退出")
	}
}

func envString(key, fallback string) string {
	if v := strings.TrimSpace(os.Getenv(key)); v != "" {
		return v
	}
	return fallback
}

func envInt(key string, fallback int) int {
	if v := strings.TrimSpace(os.Getenv(key)); v != "" {
		if n, err := strconv.Atoi(v); err == nil && n > 0 {
			return n
		}
	}
	return fallback
}

func envBool(key string, fallback bool) bool {
	v := strings.ToLower(strings.TrimSpace(os.Getenv(key)))
	switch v {
	case "1", "true", "yes", "on":
		return true
	case "0", "false", "no", "off":
		return false
	default:
		return fallback
	}
}

func envFloat(key string, fallback float64) float64 {
	if v := strings.TrimSpace(os.Getenv(key)); v != "" {
		if f, err := strconv.ParseFloat(v, 64); err == nil && f > 0 {
			return f
		}
	}
	return fallback
}
