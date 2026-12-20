package main

import (
	"context"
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

	// RANKED 兼容匹配/实时服务: 接管原 followme-peak 后端的房间与 WS 通道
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

	// 兼容 Caddy 未剥离前缀的场景: /rp/ranked/... 直接落到 /ranked/...
	// 不用 http.StripPrefix: 它会包装 ResponseWriter 导致 WebSocket Hijack 失败
	root := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if strings.HasPrefix(r.URL.Path, "/rp/") {
			r2 := r.Clone(r.Context())
			r2.URL.Path = strings.TrimPrefix(r.URL.Path, "/rp")
			mux.ServeHTTP(w, r2)
			return
		}
		mux.ServeHTTP(w, r)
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

	// 先断开所有 SSE/WS 长连接，避免 srv.Shutdown 被拖住
	hub.Close()
	rankedHub.Close()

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
