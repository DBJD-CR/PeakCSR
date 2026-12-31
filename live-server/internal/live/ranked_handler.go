package live

import (
	"encoding/json"
	"errors"
	"io"
	"log/slog"
	"net/http"
	"strings"
	"time"
)

const (
	// 与 RankedPeak.RunUploadService.ApiKey 保持一致
	rankedAPIKey       = "FMP_2024_PEAK_CLIMB_AUTH_v1_7B8C9D2E"
	maxRankedBodyBytes = 64 * 1024
	rankedAllowedCORS  = "*"
)

// RankedConfig 配置 RANKED 兼容服务。
type RankedConfig struct {
	TrustProxy bool
	APIKey     string
	RequireKey bool
	Logger     *slog.Logger
}

// RankedHandler 提供 /ranked/* 兼容接口与 /ranked/races/{code}/live 实时通道。
type RankedHandler struct {
	hub     *RankedHub
	cfg     RankedConfig
	limiter *RateLimiter
	logger  *slog.Logger
}

func NewRankedHandler(hub *RankedHub, cfg RankedConfig) *RankedHandler {
	if cfg.APIKey == "" {
		cfg.APIKey = rankedAPIKey
	}
	logger := cfg.Logger
	if logger == nil {
		logger = slog.Default()
	}
	return &RankedHandler{
		hub:     hub,
		cfg:     cfg,
		limiter: NewRateLimiter(1200, time.Minute, 4096),
		logger:  logger,
	}
}

// RegisterRoutes 注册 PCSR 房间接口与模组白名单。
// 榜单 / 积分 / 成绩上传等其余 RANKED 自有服务仍由客户端直连官方。
func (h *RankedHandler) RegisterRoutes(mux *http.ServeMux) {
	mux.HandleFunc("/ranked/races/lobbies", h.handleLobbies)
	mux.HandleFunc("/ranked/races", h.handleCreate)
	mux.HandleFunc("/ranked/races/", h.handleRace)
	mux.HandleFunc("/ranked/mods/allowlist", h.handleAllowlist)
	// Cloudflare 结算核验回查: 返回含离房墓碑的权威快照 (在途房或 30 分钟内的归档)
	mux.HandleFunc("/internal/races/", h.handleVerifySnapshot)
}

// rankedAllowedMods 与 RANKED 官方「允许的模组」清单对齐
// 字段对应客户端 ModAllowlistService.AllowlistEntry: 只有 guid, 大小写敏感
var rankedAllowedMods = []string{
	"BadgeRemover",
	"com.atomic.details",
	"com.borealityy.peaktextchat",
	"com.chouja.DisableClientSideTimeout",
	"com.CTNOriginals.peak.FrontDesk",
	"com.github.Kirshoo.ModVerifier",
	"com.github.PEAKModding.PEAKLib.Core",
	"com.github.PEAKModding.PEAKLib.ModConfig",
	"com.github.PEAKModding.PEAKLib.UI",
	"com.github.PEAKModding.SoftDependencyFix",
	"com.pharmacomaniac.settingsextenderforked",
	"com.reis.peakoptimizer",
	"com.smckeen.morepeak",
	"com.snosz.photoncustompropsutils",
	"com.snosz.terrainrandomiser",
	"com.turtledsr.peakseedpicker",
	"com.turtledsr.peaktimer",
	"kirigiri.peak.nekogirloffline",
	"kirigiri.peak.peakversionbypass",
	"LeftOut.Peak.StableThirdPersonCamera",
	"my.pahsiv.MyBananaDontHurtMe",
	"net.catcraze777.plugins.splitsstats",
	"PEAKUnbound",
	"tony4twentys.quickrestart",
}

func (h *RankedHandler) handleAllowlist(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if r.Method != http.MethodGet {
		h.writeRankedError(w, http.StatusMethodNotAllowed, "method not allowed")
		return
	}
	if !h.requireKey(w, r) || !h.allowRate(w, r) {
		return
	}
	mods := make([]map[string]string, 0, len(rankedAllowedMods))
	for _, guid := range rankedAllowedMods {
		mods = append(mods, map[string]string{"guid": guid})
	}
	writeRankedJSON(w, http.StatusOK, map[string]any{"mods": mods})
}

func rankedWriteCORS(w http.ResponseWriter) {
	w.Header().Set("Access-Control-Allow-Origin", rankedAllowedCORS)
	w.Header().Set("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
	w.Header().Set("Access-Control-Allow-Headers", "Content-Type, X-API-Key")
	w.Header().Set("X-Content-Type-Options", "nosniff")
}

func writeRankedJSON(w http.ResponseWriter, status int, body any) {
	rankedWriteCORS(w)
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(body)
}

func writeRankedRaw(w http.ResponseWriter, status int, raw []byte) {
	rankedWriteCORS(w)
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(status)
	_, _ = w.Write(raw)
}

func (h *RankedHandler) writeRankedError(w http.ResponseWriter, status int, msg string) {
	writeRankedJSON(w, status, map[string]any{"ok": false, "error": msg})
}

func (h *RankedHandler) requireKey(w http.ResponseWriter, r *http.Request) bool {
	if !h.cfg.RequireKey {
		return true
	}
	key := strings.TrimSpace(r.Header.Get("X-API-Key"))
	if key == "" {
		key = strings.TrimSpace(r.URL.Query().Get("key"))
	}
	if key == h.cfg.APIKey {
		return true
	}
	h.writeRankedError(w, http.StatusUnauthorized, "invalid api key")
	return false
}

func (h *RankedHandler) allowRate(w http.ResponseWriter, r *http.Request) bool {
	ip := ExtractClientIP(r, h.cfg.TrustProxy)
	if h.limiter.Allow("ranked|"+ip, time.Now()) {
		return true
	}
	h.writeRankedError(w, http.StatusTooManyRequests, "rate limited")
	return false
}

func readRankedBody(r *http.Request, limit int64) ([]byte, error) {
	defer r.Body.Close()
	return io.ReadAll(io.LimitReader(r.Body, limit))
}

func decodeRankedRequest(r *http.Request, req *rankedRequest) error {
	body, err := readRankedBody(r, maxRankedBodyBytes)
	if err != nil {
		return err
	}
	if len(strings.TrimSpace(string(body))) == 0 {
		return nil
	}
	return json.Unmarshal(body, req)
}

func (h *RankedHandler) handleLobbies(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if r.Method != http.MethodGet {
		h.writeRankedError(w, http.StatusMethodNotAllowed, "method not allowed")
		return
	}
	if !h.requireKey(w, r) {
		return
	}
	mapSetHash := strings.TrimSpace(r.URL.Query().Get("mapSetHash"))
	gameVersion := strings.TrimSpace(r.URL.Query().Get("gameVersion"))
	writeRankedRaw(w, http.StatusOK, h.hub.LobbiesJSON(mapSetHash, gameVersion, time.Now()))
}

func (h *RankedHandler) handleCreate(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if r.Method != http.MethodPost {
		h.writeRankedError(w, http.StatusMethodNotAllowed, "method not allowed")
		return
	}
	if !h.requireKey(w, r) || !h.allowRate(w, r) {
		return
	}
	var req rankedRequest
	if err := decodeRankedRequest(r, &req); err != nil {
		h.writeRankedError(w, http.StatusBadRequest, "invalid json")
		return
	}
	_, snap, err := h.hub.CreateRoom(&req, time.Now())
	if err != nil {
		h.writeSnapError(w, nil, err)
		return
	}
	writeRankedRaw(w, http.StatusOK, snap)
}

func (h *RankedHandler) handleRace(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if !h.requireKey(w, r) {
		return
	}
	rest := strings.TrimPrefix(r.URL.Path, "/ranked/races/")
	rest = strings.Trim(rest, "/")
	if rest == "" {
		h.writeRankedError(w, http.StatusNotFound, "race not found")
		return
	}
	parts := strings.Split(rest, "/")
	code := strings.ToUpper(strings.TrimSpace(parts[0]))
	if !roomCodePattern.MatchString(code) {
		h.writeRankedError(w, http.StatusBadRequest, "invalid race code")
		return
	}

	// GET /ranked/races/{code} - 状态轮询
	if len(parts) == 1 {
		if r.Method != http.MethodGet {
			h.writeRankedError(w, http.StatusMethodNotAllowed, "method not allowed")
			return
		}
		snap, ok := h.hub.SnapshotJSON(code, strings.TrimSpace(r.URL.Query().Get("steamId")), time.Now())
		if !ok {
			h.writeRankedError(w, http.StatusNotFound, "race not found")
			return
		}
		writeRankedRaw(w, http.StatusOK, snap)
		return
	}

	if len(parts) != 2 {
		h.writeRankedError(w, http.StatusNotFound, "not found")
		return
	}
	action := strings.ToLower(parts[1])
	now := time.Now()

	switch action {
	case "live":
		h.handleLive(w, r, code)
		return
	case "leave":
		if r.Method != http.MethodPost {
			h.writeRankedError(w, http.StatusMethodNotAllowed, "method not allowed")
			return
		}
		var req rankedRequest
		_ = decodeRankedRequest(r, &req)
		h.hub.Leave(code, req.SteamID, now)
		writeRankedJSON(w, http.StatusOK, map[string]any{"ok": true})
		return
	}

	if r.Method != http.MethodPost {
		h.writeRankedError(w, http.StatusMethodNotAllowed, "method not allowed")
		return
	}
	if !h.allowRate(w, r) {
		return
	}

	switch action {
	case "join":
		var req rankedRequest
		if err := decodeRankedRequest(r, &req); err != nil {
			h.writeRankedError(w, http.StatusBadRequest, "invalid json")
			return
		}
		snap, err := h.hub.Join(code, &req, now)
		h.writeSnapError(w, snap, err)
	case "spectate":
		var req rankedRequest
		if err := decodeRankedRequest(r, &req); err != nil {
			h.writeRankedError(w, http.StatusBadRequest, "invalid json")
			return
		}
		snap, err := h.hub.Spectate(code, &req, now)
		h.writeSnapError(w, snap, err)
	case "start":
		var req rankedRequest
		if err := decodeRankedRequest(r, &req); err != nil {
			h.writeRankedError(w, http.StatusBadRequest, "invalid json")
			return
		}
		snap, err := h.hub.Start(code, req.SteamID, now)
		h.writeSnapError(w, snap, err)
	case "race-ready":
		var req rankedRequest
		if err := decodeRankedRequest(r, &req); err != nil {
			h.writeRankedError(w, http.StatusBadRequest, "invalid json")
			return
		}
		snap, err := h.hub.RaceReady(code, req.SteamID, now)
		h.writeSnapError(w, snap, err)
	case "finish":
		var req rankedRequest
		if err := decodeRankedRequest(r, &req); err != nil {
			h.writeRankedError(w, http.StatusBadRequest, "invalid json")
			return
		}
		snap, err := h.hub.Finish(code, &req, now)
		h.writeSnapError(w, snap, err)
	case "death":
		var req rankedRequest
		if err := decodeRankedRequest(r, &req); err != nil {
			h.writeRankedError(w, http.StatusBadRequest, "invalid json")
			return
		}
		snap, err := h.hub.Death(code, req.SteamID, now)
		h.writeSnapError(w, snap, err)
	case "progress":
		var req rankedRequest
		if err := decodeRankedRequest(r, &req); err != nil {
			h.writeRankedError(w, http.StatusBadRequest, "invalid json")
			return
		}
		snap, err := h.hub.Progress(code, &req, now)
		h.writeSnapError(w, snap, err)
	case "config":
		body, err := readRankedBody(r, maxRankedBodyBytes)
		if err != nil {
			h.writeRankedError(w, http.StatusBadRequest, "invalid body")
			return
		}
		var raw map[string]json.RawMessage
		if err = json.Unmarshal(body, &raw); err != nil {
			h.writeRankedError(w, http.StatusBadRequest, "invalid json")
			return
		}
		steamID := rawString(raw, "steamId")
		snap, err := h.hub.UpdateConfig(code, steamID, raw, now)
		h.writeSnapError(w, snap, err)
	case "kick":
		var req rankedRequest
		if err := decodeRankedRequest(r, &req); err != nil {
			h.writeRankedError(w, http.StatusBadRequest, "invalid json")
			return
		}
		snap, err := h.hub.Kick(code, req.SteamID, req.Target, req.Ban, now)
		h.writeSnapError(w, snap, err)
	case "bans":
		var req rankedRequest
		if err := decodeRankedRequest(r, &req); err != nil {
			h.writeRankedError(w, http.StatusBadRequest, "invalid json")
			return
		}
		snap, err := h.hub.SetBans(code, req.SteamID, req.BannedIDs, now)
		h.writeSnapError(w, snap, err)
	default:
		h.writeRankedError(w, http.StatusNotFound, "unknown action")
	}
}

func rawString(raw map[string]json.RawMessage, key string) string {
	v, ok := raw[key]
	if !ok {
		return ""
	}
	var s string
	if json.Unmarshal(v, &s) == nil {
		return s
	}
	return ""
}

func (h *RankedHandler) writeSnapError(w http.ResponseWriter, snap []byte, err error) {
	if err != nil {
		base := err
		body := map[string]any{"ok": false, "error": err.Error()}
		var re *rankedError
		if errors.As(err, &re) {
			base = re.base
			body["error"] = base.Error()
			if re.code != "" {
				body["code"] = re.code
			}
			for k, v := range re.extra {
				body[k] = v
			}
		}
		// 未显式携带错误码的常见拒绝: 补上客户端可本地化的 run.err.* 码
		if _, has := body["code"]; !has {
			switch {
			case errors.Is(base, errRoomNotFound):
				body["code"] = "race_not_found"
			case errors.Is(base, errOnlyHost):
				body["code"] = "not_host"
			case errors.Is(base, errBanned):
				body["code"] = "banned"
			case errors.Is(base, errRaceFull):
				body["code"] = "race_full"
			case errors.Is(base, errVersionMismatch):
				body["code"] = "version_mismatch"
			case errors.Is(base, errRaceOver):
				body["code"] = "race_over"
			case errors.Is(base, errSpectatorsOff):
				body["code"] = "spectators_off"
			case errors.Is(base, errAlreadyRacing):
				body["code"] = "already_racing"
			case errors.Is(base, errNeedOpponent):
				body["code"] = "need_opponent"
				body["message"] = rankedDefaultNeedOpponentMsg
				body["error"] = rankedDefaultNeedOpponentMsg
			case errors.Is(base, errPcsrRoomOnly):
				body["code"] = "pcsr_room_only"
			}
		}
		status := http.StatusBadRequest
		switch {
		case errors.Is(base, errRoomNotFound), errors.Is(base, errNotFound):
			status = http.StatusNotFound
		case errors.Is(base, errOnlyHost), errors.Is(base, errBanned):
			status = http.StatusForbidden
		case errors.Is(base, errRaceFull), errors.Is(base, errRaceNotJoinable),
			errors.Is(base, errVersionMismatch), errors.Is(base, errMapSetMismatch),
			errors.Is(base, errSpectatorsOff), errors.Is(base, errAlreadyRacing),
			errors.Is(base, errNeedOpponent):
			status = http.StatusConflict
		case errors.Is(base, errRaceOver):
			status = http.StatusGone
		}
		rankedWriteCORS(w)
		w.Header().Set("Content-Type", "application/json; charset=utf-8")
		w.Header().Set("Cache-Control", "no-store")
		w.WriteHeader(status)
		_ = json.NewEncoder(w).Encode(body)
		return
	}
	writeRankedRaw(w, http.StatusOK, snap)
}

func (h *RankedHandler) handleLive(w http.ResponseWriter, r *http.Request, code string) {
	if r.Method != http.MethodGet {
		h.writeRankedError(w, http.StatusMethodNotAllowed, "method not allowed")
		return
	}
	steamID := strings.TrimSpace(r.URL.Query().Get("steamId"))
	name := strings.TrimSpace(r.URL.Query().Get("name"))
	ip := ExtractClientIP(r, h.cfg.TrustProxy)
	if steamID == "" {
		h.writeRankedError(w, http.StatusBadRequest, "missing steamId")
		return
	}
	if !h.hub.CanConnect(code, steamID) {
		h.logger.Warn("对局 WS 握手拒绝: 非活跃参与者", "room", code, "steamId", steamID, "ip", ip)
		h.writeRankedError(w, http.StatusNotFound, "not a participant")
		return
	}
	ws, err := upgradeWebSocket(w, r)
	if err != nil {
		rankedWriteCORS(w)
		http.Error(w, err.Error(), http.StatusBadRequest)
		return
	}
	startedAt := time.Now()
	conn, err := h.hub.AttachLive(code, steamID, name, ws)
	if err != nil {
		_ = ws.Close()
		h.logger.Info("对局 WS AttachLive 失败", "room", code, "steamId", steamID, "err", err)
		return
	}
	for {
		op, payload, err := ws.ReadMessage()
		if err != nil {
			h.logger.Info("对局 WS 断开", "room", code, "steamId", steamID, "ip", ip,
				"durSec", int(time.Since(startedAt).Seconds()), "reason", ws.closeInfoSnapshot())
			break
		}
		switch op {
		case wsOpText:
			h.hub.HandleText(conn, payload)
		case wsOpBinary:
			h.hub.HandleBinary(conn, payload)
		}
	}
	h.hub.Disconnect(conn)
	conn.closeWithReason("read_loop_ended")
}

// handleVerifySnapshot 供 Cloudflare 结算交叉核验回查: 返回含离房墓碑的权威快照。
// 与客户端共用 X-API-Key 鉴权 (该 key 在 RANKED 客户端本就公开, 不含敏感数据)。
func (h *RankedHandler) handleVerifySnapshot(w http.ResponseWriter, r *http.Request) {
if r.Method != http.MethodGet {
h.writeRankedError(w, http.StatusMethodNotAllowed, "method not allowed")
return
}
if !h.requireKey(w, r) || !h.allowRate(w, r) {
return
}
code := strings.ToUpper(strings.TrimSpace(strings.TrimPrefix(r.URL.Path, "/internal/races/")))
if code == "" || strings.Contains(code, "/") || !roomCodePattern.MatchString(code) {
h.writeRankedError(w, http.StatusBadRequest, "invalid race code")
return
}
snap, ok := h.hub.VerifySnapshotJSON(code, time.Now())
if !ok {
h.writeRankedError(w, http.StatusNotFound, "race not found")
return
}
writeRankedRaw(w, http.StatusOK, snap)
}