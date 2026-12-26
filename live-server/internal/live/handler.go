package live

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net/http"
	"time"
)

const sseWriteTimeout = 10 * time.Second

type ServerConfig struct {
	SharedSalt        string
	RequireSignature  bool
	MaxClockSkew      time.Duration
	TrustProxy        bool
	HeartbeatInterval time.Duration
	PushRatePerMin    int
	AllowedCORSOrigin string
	Logger            *slog.Logger
}

type Handler struct {
	hub          *Hub
	cfg          ServerConfig
	limiter      *RateLimiter
	curveLimiter *RateLimiter
	traffic      *TrafficGuard
	logger       *slog.Logger
}

func NewHandler(hub *Hub, cfg ServerConfig) *Handler {
	if cfg.SharedSalt == "" {
		cfg.SharedSalt = DefaultSharedSalt
	}
	if cfg.MaxClockSkew <= 0 {
		cfg.MaxClockSkew = 5 * time.Minute
	}
	if cfg.HeartbeatInterval <= 0 {
		cfg.HeartbeatInterval = 25 * time.Second
	}
	if cfg.PushRatePerMin <= 0 {
		// 单局 1 人 2s 上报一次 = 30 次/分；同宿舍多机共享 IP 留 180 次/分宽余量
		cfg.PushRatePerMin = 180
	}
	if cfg.AllowedCORSOrigin == "" {
		cfg.AllowedCORSOrigin = "*"
	}
	logger := cfg.Logger
	if logger == nil {
		logger = slog.Default()
	}
	return &Handler{
		hub:     hub,
		cfg:     cfg,
		limiter: NewRateLimiter(cfg.PushRatePerMin, time.Minute, 4096),
		// 曲线查询只在展开卡片或切回前台时拉取历史, 后续由 SSE 增量更新, 按 IP 给 120 次/分钟
		curveLimiter: NewRateLimiter(120, time.Minute, 4096),
		logger:       logger,
	}
}

func (h *Handler) RegisterRoutes(mux *http.ServeMux) {
	mux.HandleFunc("/api/live/push", h.handlePush)
	mux.HandleFunc("/api/live/stream", h.handleStream)
	mux.HandleFunc("/api/live/snapshot", h.handleSnapshot)
	mux.HandleFunc("/api/live/curve", h.handleCurve)
	mux.HandleFunc("/api/live/health", h.handleHealth)
}

func (h *Handler) writeCORS(w http.ResponseWriter) {
	w.Header().Set("Access-Control-Allow-Origin", h.cfg.AllowedCORSOrigin)
	w.Header().Set("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
	w.Header().Set("Access-Control-Allow-Headers", "Content-Type")
	w.Header().Set("Access-Control-Expose-Headers", "X-PCSR-Traffic-Level, Retry-After, X-PCSR-Traffic-Notice")
	if h.traffic != nil {
		w.Header().Set("X-PCSR-Traffic-Level", fmt.Sprint(h.traffic.Level()))
	}
	w.Header().Set("X-Content-Type-Options", "nosniff")
}

func (h *Handler) SetTrafficGuard(g *TrafficGuard) {
	h.traffic = g
}

func (h *Handler) writeJSON(w http.ResponseWriter, status int, body any) {
	h.writeCORS(w)
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(body)
}

func (h *Handler) handlePush(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		h.writeCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if r.Method != http.MethodPost {
		h.writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "method not allowed"})
		return
	}

	now := time.Now()
	ip := ExtractClientIP(r, h.cfg.TrustProxy)
	if !h.limiter.Allow("ip|"+ip, now) {
		h.writeJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "rate limited"})
		return
	}

	r.Body = http.MaxBytesReader(w, r.Body, MaxPushBodyBytes)
	defer r.Body.Close()

	var payload PushPayload
	dec := json.NewDecoder(r.Body)
	if err := dec.Decode(&payload); err != nil {
		h.writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid json"})
		return
	}
	// 防止尾随垃圾 JSON
	if err := dec.Decode(&struct{}{}); err != io.EOF {
		h.writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid json"})
		return
	}

	if err := ValidateAndSanitizePush(&payload); err != nil {
		h.writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": err.Error()})
		return
	}

	if h.cfg.RequireSignature && !VerifyPushSignature(&payload, h.cfg.SharedSalt, now, h.cfg.MaxClockSkew) {
		h.writeJSON(w, http.StatusForbidden, map[string]any{"ok": false, "error": "invalid signature"})
		return
	}

	// 仅在签名校验通过后再扣减 SteamID 配额，避免无效签名耗尽合法玩家额度
	if !h.limiter.Allow("sid|"+payload.SteamID, now) {
		h.writeJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "rate limited"})
		return
	}

	matchID, ok := h.hub.IngestPush(&payload)
	if !ok {
		h.writeJSON(w, http.StatusServiceUnavailable, map[string]any{"ok": false, "error": "live capacity reached"})
		return
	}

	h.writeJSON(w, http.StatusOK, map[string]any{
		"ok":        true,
		"matchId":   matchID,
		"serverNow": now.UnixMilli(),
	})
}

func (h *Handler) handleSnapshot(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		h.writeCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if r.Method != http.MethodGet {
		h.writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "method not allowed"})
		return
	}
	snap := h.hub.Snapshot()
	h.writeJSON(w, http.StatusOK, map[string]any{
		"ok":        true,
		"v":         snap.Version,
		"serverNow": snap.ServerNow,
		"matches":   snap.Matches,
	})
}

// handleCurve: GET /api/live/curve?id=m_xxxxxxxxxxxx
// 返回某场公开对局双方的攀爬曲线; 供网页展开卡片或恢复前台时补齐历史, 避免把整条曲线塞进每次 SSE upsert。
func (h *Handler) handleCurve(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		h.writeCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if r.Method != http.MethodGet {
		h.writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "method not allowed"})
		return
	}

	ip := ExtractClientIP(r, h.cfg.TrustProxy)
	if !h.curveLimiter.Allow("curve|"+ip, time.Now()) {
		h.writeJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "rate limited"})
		return
	}

	id := r.URL.Query().Get("id")
	if !IsValidMatchID(id) {
		h.writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid id"})
		return
	}
	view, ok := h.hub.CurveSnapshot(id)
	if !ok {
		h.writeJSON(w, http.StatusNotFound, map[string]any{"ok": false, "error": "match not found"})
		return
	}
	h.writeJSON(w, http.StatusOK, view)
}

func (h *Handler) handleHealth(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet {
		h.writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "method not allowed"})
		return
	}
	matches, clients, uptime := h.hub.Stats()
	body := map[string]any{
		"ok":        true,
		"matches":   matches,
		"clients":   clients,
		"uptimeSec": uptime,
	}
	if h.traffic != nil {
		body["traffic"] = h.traffic.Snapshot()
	}
	h.writeJSON(w, http.StatusOK, body)
}

func (h *Handler) handleStream(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		h.writeCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if r.Method != http.MethodGet {
		h.writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "method not allowed"})
		return
	}

	if _, ok := w.(http.Flusher); !ok {
		h.writeJSON(w, http.StatusInternalServerError, map[string]any{"ok": false, "error": "streaming unsupported"})
		return
	}
	rc := http.NewResponseController(w)

	ip := ExtractClientIP(r, h.cfg.TrustProxy)
	sub, initPayload, accepted := h.hub.Subscribe(ip)
	if !accepted {
		h.writeJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "too many live connections"})
		return
	}
	defer h.hub.Unsubscribe(sub)

	h.writeCORS(w)
	w.Header().Set("Content-Type", "text/event-stream; charset=utf-8")
	w.Header().Set("Cache-Control", "no-cache, no-transform")
	w.Header().Set("X-Accel-Buffering", "no")
	w.WriteHeader(http.StatusOK)

	writeAndFlush := func(writeFn func() error) bool {
		if err := rc.SetWriteDeadline(time.Now().Add(sseWriteTimeout)); err != nil && !errors.Is(err, http.ErrNotSupported) {
			return false
		}
		if err := writeFn(); err != nil {
			return false
		}
		if err := rc.Flush(); err != nil && !errors.Is(err, http.ErrNotSupported) {
			return false
		}
		// 写完清除本次 deadline，保持长连接在空闲心跳间隔内不被误断
		_ = rc.SetWriteDeadline(time.Time{})
		return true
	}

	// 告知客户端断线后建议 4 秒重连，避免网络抖动时高频重连风暴
	if !writeAndFlush(func() error {
		_, err := fmt.Fprintf(w, "retry: 4000\nevent: snapshot\ndata: %s\n\n", initPayload)
		return err
	}) {
		return
	}

	pingTicker := time.NewTicker(h.cfg.HeartbeatInterval)
	defer pingTicker.Stop()

	ctx := r.Context()
	for {
		select {
		case <-ctx.Done():
			return
		case <-sub.Done():
			return
		case msg := <-sub.Messages():
			if !writeAndFlush(func() error {
				_, err := fmt.Fprintf(w, "event: %s\ndata: %s\n\n", msg.event, msg.data)
				return err
			}) {
				return
			}
		case <-pingTicker.C:
			if !writeAndFlush(func() error {
				_, err := io.WriteString(w, ": ping\n\n")
				return err
			}) {
				return
			}
		}
	}
}
