package live

import (
	"encoding/json"
	"io"
	"log/slog"
	"net/http"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

// 全服在线状态 (presence) 内存服务:
//   - POST /api/presence          心跳/状态变更上报 (lobby / queued / active / spectating; idle/offline=true 主动下线)
//   - GET  /api/presence/summary  全服四态聚合 + 赛制/天阶分桶
//   - GET  /api/presence/trend    5 分钟粒度在线趋势 (内存聚合 + 本地 JSON 落盘)
//
// 彻底脱离 D1 写入, 单个状态切换成本仅为一次内存 map 更新
const (
	presenceDefaultTTL        = 90 * time.Second
	presenceDefaultBucketMs   = 5 * 60 * 1000
	presenceRetentionMs       = 7 * 24 * 60 * 60 * 1000
	presenceMaxBodyBytes      = 2048
	presenceDefaultMaxPlayers = 10000
	presenceWriteIPPerMin     = 1200 // 兼容网吧/NAT 同出口 IP 大量玩家, 主要靠 steamId 桶限单人
	presenceWriteSteamPerMin  = 30   // 正常稳态每分钟 1~2 次, 状态跳变最多再加几次
	presenceReadIPPerMin      = 240
)

type presencePhase string

const (
	phaseLobby      presencePhase = "lobby"
	phaseQueued     presencePhase = "queued"
	phaseActive     presencePhase = "active"
	phaseSpectating presencePhase = "spectating"
)

type presenceEntry struct {
	phase     presencePhase
	format    int
	ascent    int
	playstyle int
	roomCode  string
	lastSeen  int64 // UnixMilli
}

type presenceFormatRow struct {
	Format  int `json:"format"`
	Waiting int `json:"waiting"`
	Active  int `json:"active"`
	Players int `json:"players"`
}

type presenceCellRow struct {
	Format    int `json:"format"`
	Ascent    int `json:"ascent"`
	Playstyle int `json:"playstyle"`
	Waiting   int `json:"waiting"`
	Active    int `json:"active"`
	Players   int `json:"players"`
}

type presenceAggregate struct {
	Online      int                 `json:"online"`
	Lobby       int                 `json:"lobby"`
	Waiting     int                 `json:"waiting"`
	Active      int                 `json:"active"`
	Spectating  int                 `json:"spectating"`
	ByFormat    []presenceFormatRow `json:"byFormat"`
	Ascents     []presenceCellRow   `json:"ascents"`
	GeneratedAt int64               `json:"generatedAt"`
}

type presencePostBody struct {
	SteamID   string `json:"steamId"`
	Phase     string `json:"phase"`
	Offline   bool   `json:"offline"`
	Format    *int   `json:"format"`
	Ascent    *int   `json:"ascent"`
	Playstyle *int   `json:"playstyle"`
	RoomCode  string `json:"roomCode"`
}

type presenceTrendPoint struct {
	At         int64 `json:"at"`
	Online     int   `json:"online"`
	Lobby      int   `json:"lobby"`
	Waiting    int   `json:"waiting"`
	Active     int   `json:"active"`
	Spectating int   `json:"spectating"`
}

type presenceDiskState struct {
	Points []presenceTrendPoint `json:"points"`
}

type PresenceConfig struct {
	TTL           time.Duration
	MaxPlayers    int
	TrustProxy    bool
	StateFilePath string // 空则关闭趋势落盘 (仅内存保留)
	Logger        *slog.Logger
}

type PresenceHub struct {
	mu sync.Mutex

	players    map[string]presenceEntry
	ttl        time.Duration
	maxPlayers int
	trustProxy bool

	trend         map[int64]presenceTrendPoint
	stateFilePath string

	steamLimiter *RateLimiter
	ipLimiter    *RateLimiter
	readLimiter  *RateLimiter

	logger   *slog.Logger
	nowFn    func() time.Time
	done     chan struct{}
	closeOne sync.Once
}

func NewPresenceHub(cfg PresenceConfig) *PresenceHub {
	ttl := cfg.TTL
	if ttl <= 0 {
		ttl = presenceDefaultTTL
	}
	maxPlayers := cfg.MaxPlayers
	if maxPlayers <= 0 {
		maxPlayers = presenceDefaultMaxPlayers
	}
	logger := cfg.Logger
	if logger == nil {
		logger = slog.Default()
	}
	h := &PresenceHub{
		players:       make(map[string]presenceEntry),
		ttl:           ttl,
		maxPlayers:    maxPlayers,
		trustProxy:    cfg.TrustProxy,
		trend:         make(map[int64]presenceTrendPoint),
		stateFilePath: strings.TrimSpace(cfg.StateFilePath),
		steamLimiter:  NewRateLimiter(presenceWriteSteamPerMin, time.Minute, 16384),
		ipLimiter:     NewRateLimiter(presenceWriteIPPerMin, time.Minute, 8192),
		readLimiter:   NewRateLimiter(presenceReadIPPerMin, time.Minute, 8192),
		logger:        logger,
		nowFn:         time.Now,
		done:          make(chan struct{}),
	}
	h.loadTrendFromDisk()
	go h.loop()
	return h
}

func (h *PresenceHub) RegisterRoutes(mux *http.ServeMux) {
	mux.HandleFunc("/api/presence", h.handlePost)
	mux.HandleFunc("/api/presence/", h.handleSubPath)
}

func (h *PresenceHub) handleSubPath(w http.ResponseWriter, r *http.Request) {
	switch strings.TrimPrefix(r.URL.Path, "/api/presence/") {
	case "summary":
		h.handleSummary(w, r)
	case "trend":
		h.handleTrend(w, r)
	default:
		writeRankedJSON(w, http.StatusNotFound, map[string]any{"ok": false, "error": "not found"})
	}
}

func (h *PresenceHub) Close() {
	h.closeOne.Do(func() {
		close(h.done)
		h.mu.Lock()
		h.saveTrendLocked()
		h.mu.Unlock()
	})
}

func (h *PresenceHub) loop() {
	ticker := time.NewTicker(5 * time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-h.done:
			return
		case now := <-ticker.C:
			h.tick(now)
		}
	}
}

func (h *PresenceHub) sweepExpiredLocked(now time.Time) {
	ms := now.UnixMilli()
	cutoff := ms - h.ttl.Milliseconds()
	for id, e := range h.players {
		if e.lastSeen < cutoff {
			delete(h.players, id)
		}
	}
}

func (h *PresenceHub) tick(now time.Time) {
	ms := now.UnixMilli()
	h.mu.Lock()
	defer h.mu.Unlock()

	h.sweepExpiredLocked(now)

	// 每 5 分钟对齐一个桶, 桶内保留最新一次快照
	bucket := (ms / presenceDefaultBucketMs) * presenceDefaultBucketMs
	cutoff := ms - presenceRetentionMs
	changed := false
	for at := range h.trend {
		if at < cutoff {
			delete(h.trend, at)
			changed = true
		}
	}
	if _, exists := h.trend[bucket]; !exists {
		agg := h.aggregateLocked(now)
		h.trend[bucket] = presenceTrendPoint{
			At: bucket, Online: agg.Online, Lobby: agg.Lobby,
			Waiting: agg.Waiting, Active: agg.Active, Spectating: agg.Spectating,
		}
		changed = true
	}
	if changed {
		h.saveTrendLocked()
	}
}

func (h *PresenceHub) loadTrendFromDisk() {
	if h.stateFilePath == "" {
		return
	}
	raw, err := os.ReadFile(h.stateFilePath)
	if err != nil {
		if !os.IsNotExist(err) {
			h.logger.Warn("presence 趋势文件读取失败，将从空历史开始", "path", h.stateFilePath, "err", err)
		}
		return
	}
	var st presenceDiskState
	if err := json.Unmarshal(raw, &st); err != nil {
		h.logger.Warn("presence 趋势文件解析失败，将从空历史开始", "path", h.stateFilePath, "err", err)
		return
	}
	now := h.nowFn().UnixMilli()
	cutoff := now - presenceRetentionMs
	for _, p := range st.Points {
		if p.At >= cutoff {
			h.trend[p.At] = p
		}
	}
}

// saveTrendLocked 原子写入趋势文件 (先写 tmp 再 rename, 避免中途断电留下半截 JSON)
func (h *PresenceHub) saveTrendLocked() {
	if h.stateFilePath == "" {
		return
	}
	points := make([]presenceTrendPoint, 0, len(h.trend))
	for _, p := range h.trend {
		points = append(points, p)
	}
	sort.Slice(points, func(i, j int) bool { return points[i].At < points[j].At })
	data, err := json.Marshal(presenceDiskState{Points: points})
	if err != nil {
		return
	}
	dir := filepath.Dir(h.stateFilePath)
	if err := os.MkdirAll(dir, 0755); err != nil {
		h.logger.Warn("presence 趋势目录创建失败", "dir", dir, "err", err)
		return
	}
	tmp := h.stateFilePath + ".tmp"
	if err := os.WriteFile(tmp, data, 0644); err != nil {
		h.logger.Warn("presence 趋势写入失败", "path", tmp, "err", err)
		return
	}
	if err := os.Rename(tmp, h.stateFilePath); err != nil {
		h.logger.Warn("presence 趋势替换失败", "path", h.stateFilePath, "err", err)
	}
}

func clampPresenceInt(v *int, minV, maxV, fallback int) int {
	if v == nil {
		return fallback
	}
	if *v < minV {
		return minV
	}
	if *v > maxV {
		return maxV
	}
	return *v
}

func normalizePresenceRoomCode(raw string) string {
	s := strings.ToUpper(strings.TrimSpace(raw))
	var b strings.Builder
	for _, r := range s {
		if (r >= 'A' && r <= 'Z') || (r >= '0' && r <= '9') {
			b.WriteRune(r)
		}
		if b.Len() >= 16 {
			break
		}
	}
	return b.String()
}

func (h *PresenceHub) aggregateLocked(now time.Time) presenceAggregate {
	h.sweepExpiredLocked(now)
	ms := now.UnixMilli()
	var lobby, waiting, active, spectating int
	type fmtKey struct {
		format, playstyle, ascent int
	}
	cells := make(map[fmtKey]*presenceCellRow)
	formats := make(map[int]*presenceFormatRow)

	for _, e := range h.players {
		if ms-e.lastSeen > h.ttl.Milliseconds() {
			continue
		}
		switch e.phase {
		case phaseLobby:
			lobby++
			continue
		case phaseSpectating:
			spectating++
			continue
		case phaseQueued:
			waiting++
		case phaseActive:
			active++
		default:
			continue
		}

		ck := fmtKey{e.format, e.playstyle, e.ascent}
		cell := cells[ck]
		if cell == nil {
			cell = &presenceCellRow{Format: e.format, Ascent: e.ascent, Playstyle: e.playstyle}
			cells[ck] = cell
		}
		f := formats[e.format]
		if f == nil {
			f = &presenceFormatRow{Format: e.format}
			formats[e.format] = f
		}
		if e.phase == phaseQueued {
			cell.Waiting++
			f.Waiting++
		} else {
			cell.Active++
			f.Active++
		}
	}

	ascents := make([]presenceCellRow, 0, len(cells))
	for _, c := range cells {
		c.Players = c.Waiting + c.Active
		ascents = append(ascents, *c)
	}
	sort.Slice(ascents, func(i, j int) bool {
		if ascents[i].Format != ascents[j].Format {
			return ascents[i].Format < ascents[j].Format
		}
		if ascents[i].Playstyle != ascents[j].Playstyle {
			return ascents[i].Playstyle < ascents[j].Playstyle
		}
		return ascents[i].Ascent < ascents[j].Ascent
	})

	byFormat := make([]presenceFormatRow, 0, len(formats))
	for _, f := range formats {
		f.Players = f.Waiting + f.Active
		byFormat = append(byFormat, *f)
	}
	sort.Slice(byFormat, func(i, j int) bool { return byFormat[i].Format < byFormat[j].Format })

	return presenceAggregate{
		Online:      lobby + waiting + active + spectating,
		Lobby:       lobby,
		Waiting:     waiting,
		Active:      active,
		Spectating:  spectating,
		ByFormat:    byFormat,
		Ascents:     ascents,
		GeneratedAt: ms,
	}
}

func summaryBody(agg presenceAggregate, nowMs int64) map[string]any {
	return map[string]any{
		"ok":          true,
		"online":      agg.Online,
		"lobby":       agg.Lobby,
		"waiting":     agg.Waiting,
		"active":      agg.Active,
		"spectating":  agg.Spectating,
		"byFormat":    agg.ByFormat,
		"ascents":     agg.Ascents,
		"refreshedAt": nowMs,
		"empty":       agg.Online == 0,
	}
}

func (h *PresenceHub) handlePost(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		writeRankedJSON(w, http.StatusNoContent, map[string]any{"ok": true})
		return
	}
	if r.Method != http.MethodPost {
		writeRankedJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "method not allowed"})
		return
	}

	now := h.nowFn()
	ip := ExtractClientIP(r, h.trustProxy)
	if !h.ipLimiter.Allow("p:"+ip, now) {
		w.Header().Set("Retry-After", "30")
		writeRankedJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "rate limited"})
		return
	}

	r.Body = http.MaxBytesReader(w, r.Body, presenceMaxBodyBytes)
	defer r.Body.Close()
	bodyBytes, err := io.ReadAll(r.Body)
	if err != nil {
		writeRankedJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid body"})
		return
	}
	var req presencePostBody
	if err := json.Unmarshal(bodyBytes, &req); err != nil {
		writeRankedJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid json"})
		return
	}
	steamID := strings.TrimSpace(req.SteamID)
	if !IsValidSteamID(steamID) {
		writeRankedJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid steamId"})
		return
	}
	rawPhase := strings.ToLower(strings.TrimSpace(req.Phase))
	isOffline := req.Offline || rawPhase == "idle" || rawPhase == "offline"
	phase := presencePhase(rawPhase)
	if !isOffline {
		switch phase {
		case phaseLobby, phaseQueued, phaseActive, phaseSpectating:
		default:
			writeRankedJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid phase"})
			return
		}
	}

	// 参数先校验再扣 steamId 配额, 避免伪造脏包消耗目标玩家的限流额度
	if !h.steamLimiter.Allow("s:"+steamID, now) {
		w.Header().Set("Retry-After", "15")
		writeRankedJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "rate limited"})
		return
	}

	h.mu.Lock()
	if isOffline {
		delete(h.players, steamID)
	} else {
		if _, exists := h.players[steamID]; !exists && len(h.players) >= h.maxPlayers {
			// 先剔除过期项; 若仍满员则拒绝新名额但不动已有玩家
			cutoff := now.UnixMilli() - h.ttl.Milliseconds()
			for id, e := range h.players {
				if e.lastSeen < cutoff {
					delete(h.players, id)
				}
			}
			if len(h.players) >= h.maxPlayers {
				h.mu.Unlock()
				writeRankedJSON(w, http.StatusServiceUnavailable, map[string]any{"ok": false, "error": "presence capacity full"})
				return
			}
		}
		h.players[steamID] = presenceEntry{
			phase:     phase,
			format:    clampPresenceInt(req.Format, -1, 2, -1),
			ascent:    clampPresenceInt(req.Ascent, -1, 8, -1),
			playstyle: clampPresenceInt(req.Playstyle, 0, 2, 0),
			roomCode:  normalizePresenceRoomCode(req.RoomCode),
			lastSeen:  now.UnixMilli(),
		}
	}
	agg := h.aggregateLocked(now)
	h.mu.Unlock()

	nowMs := now.UnixMilli()
	stats := summaryBody(agg, nowMs)
	delete(stats, "ok")
	writeRankedJSON(w, http.StatusOK, map[string]any{
		"ok":        true,
		"stats":     stats,
		"serverNow": nowMs,
	})
}

func (h *PresenceHub) handleSummary(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet && r.Method != http.MethodOptions {
		writeRankedJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "method not allowed"})
		return
	}
	if r.Method == http.MethodOptions {
		writeRankedJSON(w, http.StatusNoContent, map[string]any{"ok": true})
		return
	}
	now := h.nowFn()
	if !h.readLimiter.Allow("sum:"+ExtractClientIP(r, h.trustProxy), now) {
		writeRankedJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "rate limited"})
		return
	}
	h.mu.Lock()
	agg := h.aggregateLocked(now)
	h.mu.Unlock()
	writeRankedJSON(w, http.StatusOK, summaryBody(agg, now.UnixMilli()))
}

func (h *PresenceHub) handleTrend(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet && r.Method != http.MethodOptions {
		writeRankedJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "method not allowed"})
		return
	}
	if r.Method == http.MethodOptions {
		writeRankedJSON(w, http.StatusNoContent, map[string]any{"ok": true})
		return
	}
	now := h.nowFn()
	if !h.readLimiter.Allow("trd:"+ExtractClientIP(r, h.trustProxy), now) {
		writeRankedJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "rate limited"})
		return
	}
	hours := 24
	if raw := r.URL.Query().Get("hours"); raw != "" {
		if v, err := strconv.Atoi(raw); err == nil {
			if v < 1 {
				v = 1
			}
			if v > 72 {
				v = 72
			}
			hours = v
		}
	}
	nowMs := now.UnixMilli()
	since := nowMs - int64(hours)*3600*1000
	curBucket := (nowMs / presenceDefaultBucketMs) * presenceDefaultBucketMs

	h.mu.Lock()
	points := make([]presenceTrendPoint, 0, len(h.trend))
	for at, p := range h.trend {
		if at >= since && at != curBucket {
			points = append(points, p)
		}
	}
	// 末尾拼上当前实时桶的最新值, 保证曲线最右端跟卡片一致
	curAgg := h.aggregateLocked(now)
	h.mu.Unlock()

	points = append(points, presenceTrendPoint{
		At: curBucket, Online: curAgg.Online, Lobby: curAgg.Lobby,
		Waiting: curAgg.Waiting, Active: curAgg.Active, Spectating: curAgg.Spectating,
	})
	sort.Slice(points, func(i, j int) bool { return points[i].At < points[j].At })

	writeRankedJSON(w, http.StatusOK, map[string]any{
		"ok": true, "hours": hours, "bucketMs": presenceDefaultBucketMs,
		"points": points, "refreshedAt": nowMs,
	})
}
