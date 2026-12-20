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
	rankedAPIKey        = "FMP_2024_PEAK_CLIMB_AUTH_v1_7B8C9D2E"
	maxRankedBodyBytes  = 64 * 1024
	maxRankedClimbBytes = 16 * 1024 * 1024
	rankedAllowedCORS   = "*"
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

func (h *RankedHandler) RegisterRoutes(mux *http.ServeMux) {
	mux.HandleFunc("/ranked/races/lobbies", h.handleLobbies)
	mux.HandleFunc("/ranked/races", h.handleCreate)
	mux.HandleFunc("/ranked/races/", h.handleRace)
	mux.HandleFunc("/ranked/rating/mine", h.handleRating)
	mux.HandleFunc("/ranked/mods/allowlist", h.handleAllowlist)
	mux.HandleFunc("/ranked/items/blocklist", h.handleBlocklist)
	mux.HandleFunc("/ranked/items/catalog", h.handleCatalog)
	mux.HandleFunc("/ranked/updates/check/", h.handleUpdateCheck)
	mux.HandleFunc("/ranked/daily", h.handleDaily)
	mux.HandleFunc("/ranked/runs", h.handleRunUpload)
	mux.HandleFunc("/api/climbs", h.handleClimbUpload)
	mux.HandleFunc("/ranked/", h.handleMisc)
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
	writeRankedRaw(w, http.StatusOK, h.hub.LobbiesJSON(mapSetHash, time.Now()))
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
		h.writeRankedError(w, http.StatusBadRequest, err.Error())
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
			errors.Is(base, errSpectatorsOff), errors.Is(base, errAlreadyRacing):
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
	if steamID == "" {
		h.writeRankedError(w, http.StatusBadRequest, "missing steamId")
		return
	}
	if !h.hub.CanConnect(code, steamID) {
		h.writeRankedError(w, http.StatusNotFound, "not a participant")
		return
	}
	ws, err := upgradeWebSocket(w, r)
	if err != nil {
		rankedWriteCORS(w)
		http.Error(w, err.Error(), http.StatusBadRequest)
		return
	}
	conn, err := h.hub.AttachLive(code, steamID, name, ws)
	if err != nil {
		_ = ws.Close()
		return
	}
	for {
		op, payload, err := ws.ReadMessage()
		if err != nil {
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
	conn.close()
}

// ===== 辅助接口 (避免 RANKED 客户端对原后端反复重试) =====

func (h *RankedHandler) handleRating(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if !h.requireKey(w, r) {
		return
	}
	steamID := strings.TrimSpace(r.URL.Query().Get("steamId"))
	writeRankedJSON(w, http.StatusOK, map[string]any{
		"steamId": steamID, "playerName": "", "elo": 0, "tier": "UNRANKED",
		"placementGames": 0, "placementRemaining": 3, "ranked": false,
	})
}

// rankedAllowedMods 是 RANKED 官方帮助页「允许的模组」清单一对齐版本。
// 字段对应客户端 ModAllowlistService.AllowlistEntry: 只有 guid, 大小写敏感。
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
	if !h.requireKey(w, r) {
		return
	}
	mods := make([]map[string]string, 0, len(rankedAllowedMods))
	for _, guid := range rankedAllowedMods {
		mods = append(mods, map[string]string{"guid": guid})
	}
	writeRankedJSON(w, http.StatusOK, map[string]any{"mods": mods})
}

func (h *RankedHandler) handleBlocklist(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if !h.requireKey(w, r) {
		return
	}
	writeRankedJSON(w, http.StatusOK, map[string]any{"version": "", "items": []any{}})
}

func (h *RankedHandler) handleCatalog(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if !h.requireKey(w, r) {
		return
	}
	_, _ = readRankedBody(r, maxRankedBodyBytes)
	writeRankedJSON(w, http.StatusOK, map[string]any{"ok": true})
}

func (h *RankedHandler) handleUpdateCheck(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if !h.requireKey(w, r) {
		return
	}
	writeRankedJSON(w, http.StatusOK, map[string]any{"hasUpdate": false})
}

func (h *RankedHandler) handleDaily(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if !h.requireKey(w, r) {
		return
	}
	now := time.Now().UTC()
	rotation := now.Add(-17 * time.Hour)
	date := rotation.Format("2006-01-02")
	seed := int(hashString("pcsr|"+date) & 0x7fffffff)
	if seed <= 0 {
		seed = 1
	}
	nextRot := time.Date(now.Year(), now.Month(), now.Day(), 17, 0, 0, 0, time.UTC)
	if !nextRot.After(now) {
		nextRot = nextRot.Add(24 * time.Hour)
	}
	seasonIdx := (now.Year()-2026)*12 + int(now.Month()-time.August)
	if seasonIdx < 0 {
		seasonIdx = 0
	}
	nextSeason := time.Date(now.Year(), now.Month(), 1, 17, 0, 0, 0, time.UTC)
	if !nextSeason.After(now) {
		nextSeason = nextSeason.AddDate(0, 1, 0)
	}
	writeRankedJSON(w, http.StatusOK, map[string]any{
		"date":                    date,
		"seed":                    seed,
		"secondsUntilRotation":    int64(nextRot.Sub(now).Seconds()),
		"season":                  "S" + itoa(seasonIdx+1),
		"secondsUntilSeasonReset": int64(nextSeason.Sub(now).Seconds()),
	})
}

func itoa(v int) string {
	if v <= 0 {
		return "0"
	}
	var buf [12]byte
	i := len(buf)
	for v > 0 {
		i--
		buf[i] = byte('0' + v%10)
		v /= 10
	}
	return string(buf[i:])
}

func hashString(s string) int32 {
	var h uint32 = 2166136261
	for i := 0; i < len(s); i++ {
		h ^= uint32(s[i])
		h *= 16777619
	}
	return int32(h)
}

func (h *RankedHandler) handleRunUpload(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if !h.requireKey(w, r) {
		return
	}
	discardRankedBody(r, maxRankedClimbBytes)
	writeRankedJSON(w, http.StatusOK, map[string]any{"status": "ok"})
}

func (h *RankedHandler) handleClimbUpload(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if !h.requireKey(w, r) {
		return
	}
	discardRankedBody(r, maxRankedClimbBytes)
	writeRankedJSON(w, http.StatusCreated, map[string]any{"status": "ok"})
}

// discardRankedBody 流式丢弃请求体: 不把大段 climb/run 数据读进内存, 避免分配与 GC 抖动
func discardRankedBody(r *http.Request, limit int64) {
	defer r.Body.Close()
	_, _ = io.Copy(io.Discard, io.LimitReader(r.Body, limit))
}

func (h *RankedHandler) handleMisc(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if !h.requireKey(w, r) {
		return
	}
	// RANKED 主菜单的榜单/赛季/名人堂等页面查询: 无数据时返回空对象, 不阻塞启动
	writeRankedJSON(w, http.StatusOK, map[string]any{})
}
