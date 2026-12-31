package live

import (
	"context"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"time"
)

// 全服聊天室与公告/高光广播服务:
//   - GET  /api/chat/ws         客户端长连接 (steamId + ts + sig 鉴权)
//   - POST /api/chat/highlight  赛后高光事件上报 (签名校验 + 服务端去重 + Top1 云端核验)
//   - POST /api/chat/announce   管理员一键广播 (X-Admin-Token 鉴权)
const (
	chatHistoryCap          = 120
	chatInitialHistory      = 20
	chatMaxTextRunes        = 200
	chatMaxPerMin           = 20
	chatMinSendGap          = 1500 * time.Millisecond
	chatMaxConns            = 2000
	chatMaxConnsPerIP       = 8
	chatWriteQueueSize      = 128
	chatRateLimitPerMinute  = 600
	highlightMaxPerMinute   = 8
	highlightDedupTTL       = 30 * time.Minute
	top1BoardCacheTTL       = 45 * time.Second
	top1BroadcastDedupTTL   = 10 * time.Minute
	top1MinImprovementMs    = 1
	chatHistoryFlushSeconds = 15
	chatHistoryMaxAgeMs     = 7 * 24 * 60 * 60 * 1000
	adminTokenHeader        = "X-Admin-Token"
	chatSignatureContextWS  = "chat"
	chatSignatureContextHL  = "highlight"
)

// HighlightEvent 结构化赛后高光参数, 由客户端本地渲染多语言文案
type HighlightEvent struct {
	Kind        string `json:"k"`              // close / pb / top1 / tier / penalty / streak / streak_end
	Actor       string `json:"a,omitempty"`    // 主角昵称 (streak_end 时被终结者本人, 强制绑定上报者)
	Target      string `json:"b,omitempty"`    // 对手昵称 (close / streak_end 专用)
	ActorSteamID string `json:"aid,omitempty"` // 主角 SteamID (用于昵称段位色)
	ActorElo     int    `json:"aelo,omitempty"` // 主角 ELO (服务端下发时快照)
	TargetSteamID string `json:"bid,omitempty"` // 对手 SteamID (close / streak_end 专用)
	TargetElo    int    `json:"telo,omitempty"` // 对手 ELO (可解析时填充)
	Streak       int    `json:"s,omitempty"`   // 连胜场数 (streak=当前连胜; streak_end=被终结前连胜)
	WinMs       int64  `json:"w,omitempty"`    // 胜方用时 (close)
	LoseMs      int64  `json:"l,omitempty"`    // 败方用时 (close)
	DiffMs      int64  `json:"d,omitempty"`    // 差距毫秒 (close)
	Category    int    `json:"cat,omitempty"`  // 0=AllPeak 1=Ascent 3=BiomeSegment
	SubKey      int    `json:"sub,omitempty"`  // 0 / 7,8 / 群系索引
	Playstyle   int    `json:"ps,omitempty"`   // 0 标准 / 1 纯体术
	TimeMs      int64  `json:"t,omitempty"`    // 成绩 ms
	GainMs      int64  `json:"g,omitempty"`    // PB 提升 ms
	Tier        int    `json:"tier,omitempty"` // 1=登山家 2=夏尔巴
	MatchKey    string `json:"mk,omitempty"`   // 去重键 (房间号+种子+胜者)
	Format      int    `json:"fmt,omitempty"`  // 赛制 0 全山 / 1 高难天阶 (文案展示用)
	PenaltyType int    `json:"pt,omitempty"`   // 1=匹配冷却 2=封禁 3=漏洞作废 (penalty 专用)
	Value       int64  `json:"v,omitempty"`    // 冷却分钟数 (pt=1) 或解封毫秒时间戳 (pt=2)
	Reason      string `json:"r,omitempty"`    // 行为原因码 (pt=1) 或漏洞特征 (pt=3)
}

type chatWireMessage struct {
	T    string          `json:"t"`
	Seq  int64           `json:"seq,omitempty"`
	Kind string          `json:"kind,omitempty"` // player / notice / highlight
	ID   string          `json:"id,omitempty"`
	Name string          `json:"name,omitempty"` // notice 时存标题
	M    string          `json:"m,omitempty"`
	Elo  int             `json:"elo,omitempty"` // player 发言者 ELO
	At   int64           `json:"at,omitempty"`
	Ev   *HighlightEvent `json:"ev,omitempty"`
}

type chatHistoryEnvelope struct {
	T     string            `json:"t"`
	Items []chatWireMessage `json:"items"`
}

type chatWelcomeEnvelope struct {
	T      string `json:"t"`
	SelfID string `json:"selfId"`
	Latest int64  `json:"latest"`
	Online int    `json:"online"`
}

type chatClientFrame struct {
	T string `json:"t"`
	C int64  `json:"c"`
	M string `json:"m"`
}

type chatHighlightRequest struct {
	SteamID string         `json:"steamId"`
	TS      int64          `json:"ts"`
	Sig     string         `json:"sig"`
	Ev      HighlightEvent `json:"ev"`
}

type chatHighlightResponse struct {
	OK      bool   `json:"ok"`
	Applied bool   `json:"applied"`
	Kind    string `json:"kind,omitempty"`
	Reason  string `json:"reason,omitempty"`
}

type chatAnnounceRequest struct {
	Title    string `json:"title"`
	Message  string `json:"message"`
	Sound    bool   `json:"sound"`
	Duration int    `json:"duration"`
	// Banner 为 nil 或缺省时视为 true: 既写聊天室也推顶部横幅, 保持旧行为
	// 显式传 false 时只写一条 notice 聊天消息, 不推送 announce 横幅帧
	Banner *bool `json:"banner"`
}

type chatOutbound struct {
	payload []byte
}

type chatSubscriber struct {
	id      string
	steamID string
	name    string
	ip      string
	conn    *wsConn
	out     chan chatOutbound
	done    chan struct{}
	once    sync.Once
}

func (s *chatSubscriber) close() {
	s.closeWithReason("chat_sub_close")
}

func (s *chatSubscriber) closeWithReason(reason string) {
	s.once.Do(func() {
		close(s.done)
		if s.conn != nil {
			_ = s.conn.CloseWithReason(reason)
		}
	})
}

func (s *chatSubscriber) enqueue(b []byte) bool {
	select {
	case <-s.done:
		return false
	default:
	}
	select {
	case s.out <- chatOutbound{payload: b}:
		return true
	default:
		// 慢消费者积压满队列时断开, 保护 Hub 广播不被拖垮
		return false
	}
}

type chatDedupEntry struct {
	expiresAt time.Time
	bestMs    int64
	holderID  string
}

type pbBoardTopEntry struct {
	SteamID string `json:"steam_id"`
	ValueMs int64  `json:"value_ms"`
}

type pbBoardTopResponse struct {
	OK      bool              `json:"ok"`
	Entries []pbBoardTopEntry `json:"entries"`
}

// LobbyChatHub 管理全服聊天连接、历史、限流、高光去重与 Top1 核验
type LobbyChatHub struct {
	mu           sync.Mutex
	seq          int64
	nextClientID int64
	history      []chatWireMessage
	historyDirty bool
	subs         map[*chatSubscriber]struct{}
	connBySteam  map[string]int
	ipConns      map[string]int

	salt       string
	adminToken string
	requireSig bool
	trustProxy bool
	maxConns   int
	maxPerIP   int

	profiles *ProfileCache
	logger   *slog.Logger

	rateLimiter *RateLimiter

	// 每个 SteamID 的发言节流状态
	sendMu     sync.Mutex
	lastSendAt map[string]time.Time
	sendTimes  map[string][]time.Time

	// 高光去重与 Top1 历史记录
	// tierAnnounced 为永久记录 (steamID -> 段位掩码, 不做过期清理), 随历史文件落盘
	tierAnnounced  map[string]int
	dedup          map[string]chatDedupEntry
	hlSubmits      map[string][]time.Time
	top1BoardCache map[string]top1BoardCacheEntry
	httpClient     *http.Client
	profileAPI     string
	nowFn          func() time.Time
	historyFile    string
	stopCh         chan struct{}
	persistStop    sync.Once
}

type top1BoardCacheEntry struct {
	valueMs   int64
	steamID   string
	fetchedAt time.Time
}

type LobbyChatConfig struct {
	Salt          string
	AdminToken    string
	RequireSig    bool
	TrustProxy    bool
	MaxConns      int
	MaxConnsPerIP int
	ProfileAPI    string
	HistoryFile   string
	Logger        *slog.Logger
}

func NewLobbyChatHub(cfg LobbyChatConfig) *LobbyChatHub {
	if cfg.Salt == "" {
		cfg.Salt = DefaultSharedSalt
	}
	if cfg.MaxConns <= 0 {
		cfg.MaxConns = chatMaxConns
	}
	if cfg.MaxConnsPerIP <= 0 {
		cfg.MaxConnsPerIP = chatMaxConnsPerIP
	}
	logger := cfg.Logger
	if logger == nil {
		logger = slog.Default()
	}
	h := &LobbyChatHub{
		history:        make([]chatWireMessage, 0, chatHistoryCap),
		subs:           make(map[*chatSubscriber]struct{}),
		connBySteam:    make(map[string]int),
		ipConns:        make(map[string]int),
		salt:           cfg.Salt,
		adminToken:     strings.TrimSpace(cfg.AdminToken),
		requireSig:     cfg.RequireSig,
		trustProxy:     cfg.TrustProxy,
		maxConns:       cfg.MaxConns,
		maxPerIP:       cfg.MaxConnsPerIP,
		profileAPI:     strings.TrimRight(strings.TrimSpace(cfg.ProfileAPI), "/"),
		historyFile:    strings.TrimSpace(cfg.HistoryFile),
		logger:         logger,
		rateLimiter:    NewRateLimiter(chatRateLimitPerMinute, time.Minute, 8192),
		lastSendAt:     make(map[string]time.Time),
		sendTimes:      make(map[string][]time.Time),
		tierAnnounced:  make(map[string]int),
		dedup:          make(map[string]chatDedupEntry),
		hlSubmits:      make(map[string][]time.Time),
		top1BoardCache: make(map[string]top1BoardCacheEntry),
		httpClient:     &http.Client{Timeout: 5 * time.Second},
		nowFn:          time.Now,
		stopCh:         make(chan struct{}),
	}
	if h.historyFile != "" {
		h.loadHistoryFromDisk()
	}
	go h.persistLoop()
	return h
}

type chatDiskState struct {
	Seq           int64             `json:"seq"`
	Items         []chatWireMessage `json:"items"`
	TierAnnounced map[string]int    `json:"tier_announced,omitempty"`
}

func (h *LobbyChatHub) loadHistoryFromDisk() {
	raw, err := os.ReadFile(h.historyFile)
	if err != nil {
		if !os.IsNotExist(err) {
			h.logger.Warn("聊天历史文件读取失败，将从空历史启动", "path", h.historyFile, "err", err)
		}
		return
	}
	var st chatDiskState
	if err := json.Unmarshal(raw, &st); err != nil {
		h.logger.Warn("聊天历史文件解析失败，将从空历史启动", "path", h.historyFile, "err", err)
		return
	}
	nowMs := h.nowFn().UnixMilli()
	cutoff := nowMs - chatHistoryMaxAgeMs
	items := make([]chatWireMessage, 0, chatHistoryCap)
	maxSeq := st.Seq
	for sid, mask := range st.TierAnnounced {
		if sid != "" && mask != 0 {
			h.tierAnnounced[sid] |= mask
		}
	}
	for _, it := range st.Items {
		if it.Kind == "highlight" && it.Ev != nil && it.Ev.Kind == "tier" {
			sid := it.Ev.ActorSteamID
			if sid == "" {
				sid = it.ID
			}
			mask := 1 << uint(it.Ev.Tier)
			if sid != "" && it.Ev.Tier >= 1 && h.tierAnnounced[sid]&mask == 0 {
				h.tierAnnounced[sid] |= mask
				h.historyDirty = true
			}
		}
		if it.Seq <= 0 || it.At < cutoff || it.Kind == "local" {
			continue
		}
		items = append(items, it)
		if it.Seq > maxSeq {
			maxSeq = it.Seq
		}
	}
	if len(items) > chatHistoryCap {
		items = items[len(items)-chatHistoryCap:]
	}
	h.history = items
	h.seq = maxSeq
	h.logger.Info("已恢复全服聊天历史", "count", len(items), "seq", maxSeq)
}

func (h *LobbyChatHub) persistLoop() {
	ticker := time.NewTicker(chatHistoryFlushSeconds * time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-ticker.C:
			h.mu.Lock()
			if h.historyDirty {
				h.saveHistoryLocked()
			}
			h.mu.Unlock()
		case <-h.stopCh:
			h.mu.Lock()
			if h.historyDirty {
				h.saveHistoryLocked()
			}
			h.mu.Unlock()
			return
		}
	}
}

func (h *LobbyChatHub) saveHistoryLocked() {
	if h.historyFile == "" {
		h.historyDirty = false
		return
	}
	items := make([]chatWireMessage, len(h.history))
	copy(items, h.history)
	tierCopy := make(map[string]int, len(h.tierAnnounced))
	for k, v := range h.tierAnnounced {
		tierCopy[k] = v
	}
	snapshot := chatDiskState{Seq: h.seq, Items: items, TierAnnounced: tierCopy}
	h.historyDirty = false

	if err := os.MkdirAll(filepath.Dir(h.historyFile), 0755); err != nil {
		h.logger.Warn("聊天历史目录创建失败", "dir", filepath.Dir(h.historyFile), "err", err)
		return
	}
	data, err := json.Marshal(snapshot)
	if err != nil {
		return
	}
	tmp := h.historyFile + ".tmp"
	if err := os.WriteFile(tmp, data, 0644); err != nil {
		h.logger.Warn("聊天历史落盘失败", "path", tmp, "err", err)
		return
	}
	if err := os.Rename(tmp, h.historyFile); err != nil {
		h.logger.Warn("聊天历史替换文件失败", "path", h.historyFile, "err", err)
	}
}

func (h *LobbyChatHub) SetProfileCache(profiles *ProfileCache) {
	h.mu.Lock()
	h.profiles = profiles
	h.mu.Unlock()
}

func ComputeChatTokenSignature(scope, steamID string, ts int64, salt string) string {
	return computeChatSig(scope, steamID, ts, salt)
}

// 16 位 hex 签名: sha256Hex16(scope|steamId|ts|salt)
func computeChatSig(scope, steamID string, ts int64, salt string) string {
	sum := sha256.Sum256([]byte(fmt.Sprintf("%s|%s|%d|%s", scope, steamID, ts, salt)))
	return hex.EncodeToString(sum[:8])
}

func verifyChatSig(scope, steamID string, ts int64, sig, salt string, now time.Time, maxSkew time.Duration) bool {
	if len(sig) != 16 || steamID == "" {
		return false
	}
	if maxSkew > 0 {
		t := time.UnixMilli(ts)
		if t.Before(now.Add(-maxSkew)) || t.After(now.Add(maxSkew)) {
			return false
		}
	}
	expected := computeChatSig(scope, steamID, ts, salt)
	return subtle.ConstantTimeCompare([]byte(strings.ToLower(sig)), []byte(expected)) == 1
}

func (h *LobbyChatHub) displayNameFor(steamID, fallback string, now time.Time) string {
	h.mu.Lock()
	p := h.profiles
	h.mu.Unlock()
	if p != nil {
		if prof := p.Lookup(steamID, now); prof != nil && prof.Name != "" {
			return sanitizeChatDisplayName(prof.Name)
		}
	}
	name := sanitizeChatDisplayName(fallback)
	if name == "" {
		name = "Scout#" + lastFourDigits(steamID)
	}
	return name
}

func (h *LobbyChatHub) eloForSteam(steamID string, now time.Time) int {
	if steamID == "" {
		return 0
	}
	h.mu.Lock()
	p := h.profiles
	h.mu.Unlock()
	if p != nil {
		if prof := p.Lookup(steamID, now); prof != nil && prof.Elo > 0 {
			return prof.Elo
		}
	}
	return 0
}

// sanitizeChatDisplayName 去除富文本尖括号, 防昵称/文本破坏 TMP 布局
func sanitizeChatDisplayName(raw string) string {
	s := sanitizeDisplayName(raw)
	return sanitizePlainChatText(s, 24)
}

func sanitizePlainChatText(raw string, maxRunes int) string {
	s := strings.TrimSpace(raw)
	if s == "" || maxRunes <= 0 {
		return ""
	}
	var b strings.Builder
	n := 0
	for _, r := range s {
		if r < 32 || r == 127 {
			if r == '\n' || r == '\t' {
				b.WriteRune(' ')
			}
			continue
		}
		switch r {
		case '<':
			b.WriteRune('‹')
		case '>':
			b.WriteRune('›')
		default:
			b.WriteRune(r)
		}
		n++
		if n >= maxRunes {
			break
		}
	}
	return strings.TrimSpace(b.String())
}

func lastFourDigits(steamID string) string {
	s := strings.TrimSpace(steamID)
	if len(s) <= 4 {
		return s
	}
	return s[len(s)-4:]
}

func (h *LobbyChatHub) RegisterRoutes(mux *http.ServeMux) {
	mux.HandleFunc("/api/chat/ws", h.handleWebSocket)
	mux.HandleFunc("/api/chat/highlight", h.handleHighlight)
	mux.HandleFunc("/api/chat/announce", h.handleAnnounce)
	mux.HandleFunc("/api/chat/stats", h.handleStats)
}

func (h *LobbyChatHub) handleStats(w http.ResponseWriter, r *http.Request) {
	h.mu.Lock()
	online := len(h.connBySteam)
	historyLen := len(h.history)
	h.mu.Unlock()
	writeRankedJSON(w, http.StatusOK, map[string]any{
		"ok": true, "online": online, "history": historyLen,
	})
}

func (h *LobbyChatHub) handleWebSocket(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodGet {
		writeRankedJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "method not allowed"})
		return
	}
	q := r.URL.Query()
	steamID := strings.TrimSpace(q.Get("steamId"))
	if !IsValidSteamID(steamID) {
		writeRankedJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid steamId"})
		return
	}
	now := h.nowFn()
	ts, tsErr := parseInt64Param(q.Get("ts"))
	sig := strings.TrimSpace(q.Get("sig"))
	if tsErr != nil || (h.requireSig && !verifyChatSig(chatSignatureContextWS, steamID, ts, sig, h.salt, now, 5*time.Minute)) {
		writeRankedJSON(w, http.StatusForbidden, map[string]any{"ok": false, "error": "invalid signature"})
		return
	}
	ip := ExtractClientIP(r, h.trustProxy)
	if !h.allowHandshakeSlot(ip) {
		writeRankedJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "too many connections"})
		return
	}

	sinceSeq, _ := parseInt64Param(q.Get("since"))
	conn, err := upgradeWebSocket(w, r)
	if err != nil {
		h.releaseHandshakeSlot(ip)
		return
	}

	name := h.displayNameFor(steamID, q.Get("name"), now)
	h.mu.Lock()
	if len(h.subs) >= h.maxConns || h.connBySteam[steamID] >= 4 {
		h.mu.Unlock()
		h.releaseHandshakeSlot(ip)
		_ = conn.Close()
		return
	}
	h.nextClientID++
	sub := &chatSubscriber{
		id:      fmt.Sprintf("lc_%d", h.nextClientID),
		steamID: steamID,
		name:    name,
		ip:      ip,
		conn:    conn,
		out:     make(chan chatOutbound, chatWriteQueueSize),
		done:    make(chan struct{}),
	}
	h.subs[sub] = struct{}{}
	h.connBySteam[steamID]++
	onlineCount := len(h.subs)
	historySnapshot, latest := h.historyDeltaLocked(sinceSeq)
	h.mu.Unlock()

	go h.writePump(sub)
	go h.keepalivePump(sub)

	// 先下发 welcome, 再补历史, 客户端收到 welcome 后把本地 lastSeq 对齐到 latest
	welcome := chatWelcomeEnvelope{T: "welcome", SelfID: steamID, Latest: latest, Online: onlineCount}
	if wb, err := json.Marshal(welcome); err == nil {
		sub.enqueue(wb)
	}
	// 若 sinceSeq==0 (首次连接), 只发最近 N 条; 若是断线重连, 补所有漏掉的
	if sinceSeq <= 0 && len(historySnapshot) > chatInitialHistory {
		historySnapshot = historySnapshot[len(historySnapshot)-chatInitialHistory:]
	}
	startedAt := time.Now()
	if len(historySnapshot) > 0 {
		hb, err := json.Marshal(chatHistoryEnvelope{T: "history", Items: historySnapshot})
		if err == nil {
			sub.enqueue(hb)
		}
	}

	h.runReadLoop(sub, startedAt, ip)
}

func (h *LobbyChatHub) runReadLoop(sub *chatSubscriber, startedAt time.Time, ip string) {
	defer func() {
		h.removeSubscriber(sub)
		sub.close()
	}()

	for {
		op, payload, err := sub.conn.ReadMessage()
		if err != nil {
			h.logger.Info("大厅聊天 WS 断开", "steamId", sub.steamID, "ip", ip,
				"durSec", int(time.Since(startedAt).Seconds()), "reason", sub.conn.closeInfoSnapshot())
			return
		}
		if op != wsOpText {
			continue
		}
		var frame chatClientFrame
		if err := json.Unmarshal(payload, &frame); err != nil {
			continue
		}
		switch frame.T {
		case "ping":
			pong := fmt.Sprintf(`{"t":"pong","c":%d}`, frame.C)
			sub.enqueue([]byte(pong))
		case "chat":
			h.handlePlayerChat(sub, frame.M)
		}
	}
}

func (h *LobbyChatHub) writePump(sub *chatSubscriber) {
	for {
		select {
		case <-sub.done:
			return
		case out := <-sub.out:
			if err := sub.conn.WriteText(string(out.payload)); err != nil {
				sub.closeWithReason("chat_write_err")
				return
			}
		}
	}
}

func (h *LobbyChatHub) keepalivePump(sub *chatSubscriber) {
	ticker := time.NewTicker(25 * time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-sub.done:
			return
		case <-ticker.C:
			if !sub.enqueue([]byte(`{"t":"ping"}`)) {
				sub.closeWithReason("chat_keepalive_queue_full")
				return
			}
		}
	}
}

func (h *LobbyChatHub) removeSubscriber(sub *chatSubscriber) {
	h.mu.Lock()
	if _, ok := h.subs[sub]; !ok {
		h.mu.Unlock()
		return
	}
	delete(h.subs, sub)
	h.connBySteam[sub.steamID]--
	if h.connBySteam[sub.steamID] <= 0 {
		delete(h.connBySteam, sub.steamID)
	}
	ip := sub.ip
	h.ipConns[ip]--
	if h.ipConns[ip] <= 0 {
		delete(h.ipConns, ip)
	}
	h.mu.Unlock()
}

func (h *LobbyChatHub) allowHandshakeSlot(ip string) bool {
	h.mu.Lock()
	defer h.mu.Unlock()
	if len(h.subs) >= h.maxConns {
		return false
	}
	if h.ipConns[ip] >= h.maxPerIP {
		return false
	}
	// 预占一个名额, 防止并发握手超卖; 握手失败时 releaseHandshakeSlot 退回
	h.ipConns[ip]++
	return true
}

func (h *LobbyChatHub) releaseHandshakeSlot(ip string) {
	h.mu.Lock()
	h.ipConns[ip]--
	if h.ipConns[ip] <= 0 {
		delete(h.ipConns, ip)
	}
	h.mu.Unlock()
}

func (h *LobbyChatHub) historyDeltaLocked(sinceSeq int64) ([]chatWireMessage, int64) {
	latest := h.seq
	if len(h.history) == 0 {
		return nil, latest
	}
	out := make([]chatWireMessage, 0, len(h.history))
	for i := range h.history {
		if sinceSeq <= 0 || h.history[i].Seq > sinceSeq {
			out = append(out, h.history[i])
		}
	}
	return out, latest
}

func (h *LobbyChatHub) appendAndBroadcastLocked(msg chatWireMessage) {
	h.seq++
	msg.Seq = h.seq
	msg.T = "msg"
	if msg.At <= 0 {
		msg.At = h.nowFn().UnixMilli()
	}
	h.history = append(h.history, msg)
	if len(h.history) > chatHistoryCap {
		trim := len(h.history) - chatHistoryCap
		copy(h.history, h.history[trim:])
		h.history = h.history[:chatHistoryCap]
	}
	h.historyDirty = true
	b, err := json.Marshal(msg)
	if err != nil {
		return
	}
	stale := make([]*chatSubscriber, 0)
	for sub := range h.subs {
		if !sub.enqueue(b) {
			stale = append(stale, sub)
		}
	}
	for _, sub := range stale {
		sub.closeWithReason("chat_broadcast_queue_full_slow_consumer")
	}
}

func (h *LobbyChatHub) handlePlayerChat(sub *chatSubscriber, raw string) {
	text := sanitizePlainChatText(raw, chatMaxTextRunes)
	if text == "" {
		return
	}
	// 拒绝任何 PCSR 内部协议前缀
	if strings.HasPrefix(strings.ToUpper(text), "__PCSR") {
		return
	}
	now := h.nowFn()
	if !h.allowPlayerSend(sub.steamID, now) {
		// 发送频率过快时仅静默丢弃并回送一条系统提示给本人 (不入公共历史)
		hint := chatWireMessage{
			T: "msg", Kind: "local", ID: "system", At: now.UnixMilli(),
			M: "__RATE_LIMITED__",
		}
		if b, err := json.Marshal(hint); err == nil {
			sub.enqueue(b)
		}
		return
	}

	elo := h.eloForSteam(sub.steamID, now)
	h.mu.Lock()
	name := h.displayNameForLocked(sub.steamID, sub.name, now)
	sub.name = name
	h.appendAndBroadcastLocked(chatWireMessage{
		Kind: "player",
		ID:   sub.steamID,
		Name: name,
		M:    text,
		Elo:  elo,
		At:   now.UnixMilli(),
	})
	h.mu.Unlock()
}

func (h *LobbyChatHub) displayNameForLocked(steamID, fallback string, now time.Time) string {
	if h.profiles != nil {
		if prof := h.profiles.Lookup(steamID, now); prof != nil && prof.Name != "" {
			return sanitizeChatDisplayName(prof.Name)
		}
	}
	name := sanitizeChatDisplayName(fallback)
	if name == "" {
		name = "Scout#" + lastFourDigits(steamID)
	}
	return name
}

func (h *LobbyChatHub) allowPlayerSend(steamID string, now time.Time) bool {
	h.sendMu.Lock()
	defer h.sendMu.Unlock()
	if last, ok := h.lastSendAt[steamID]; ok && now.Sub(last) < chatMinSendGap {
		return false
	}
	cutoff := now.Add(-time.Minute)
	times := h.sendTimes[steamID]
	kept := times[:0]
	for _, t := range times {
		if t.After(cutoff) {
			kept = append(kept, t)
		}
	}
	if len(kept) >= chatMaxPerMin {
		h.sendTimes[steamID] = kept
		return false
	}
	kept = append(kept, now)
	h.lastSendAt[steamID] = now
	h.sendTimes[steamID] = kept
	return true
}

// handleHighlight 校验赛后高光事件并广播
func (h *LobbyChatHub) handleHighlight(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if r.Method != http.MethodPost {
		writeRankedJSON(w, http.StatusMethodNotAllowed, chatHighlightResponse{OK: false, Reason: "method not allowed"})
		return
	}
	ip := ExtractClientIP(r, h.trustProxy)
	if !h.rateLimiter.Allow("hl|"+ip, h.nowFn()) {
		writeRankedJSON(w, http.StatusTooManyRequests, chatHighlightResponse{OK: false, Reason: "rate limited"})
		return
	}
	body, err := readRankedBody(r, maxRankedBodyBytes)
	if err != nil {
		writeRankedJSON(w, http.StatusBadRequest, chatHighlightResponse{OK: false, Reason: "read failed"})
		return
	}
	var req chatHighlightRequest
	if err := json.Unmarshal(body, &req); err != nil {
		writeRankedJSON(w, http.StatusBadRequest, chatHighlightResponse{OK: false, Reason: "invalid json"})
		return
	}
	now := h.nowFn()
	if h.requireSig && !verifyChatSig(chatSignatureContextHL, req.SteamID, req.TS, req.Sig, h.salt, now, 5*time.Minute) {
		writeRankedJSON(w, http.StatusForbidden, chatHighlightResponse{OK: false, Reason: "invalid signature"})
		return
	}
	if !IsValidSteamID(req.SteamID) {
		writeRankedJSON(w, http.StatusBadRequest, chatHighlightResponse{OK: false, Reason: "invalid steamId"})
		return
	}
	if !h.allowHighlightSubmit(req.SteamID, now) {
		writeRankedJSON(w, http.StatusOK, chatHighlightResponse{OK: true, Applied: false, Reason: "rate limited"})
		return
	}

	// 上报者本人昵称以云端档案为准, 防冒名顶替; close 事件的 Actor 由客户端按胜败双方填入 (可非本人)
	reporterName := h.displayNameFor(req.SteamID, req.Ev.Actor, now)

	appliedKind, reason := h.processHighlight(&req.Ev, req.SteamID, reporterName, now)
	writeRankedJSON(w, http.StatusOK, chatHighlightResponse{
		OK: true, Applied: appliedKind != "", Kind: appliedKind, Reason: reason,
	})
}

func (h *LobbyChatHub) allowHighlightSubmit(steamID string, now time.Time) bool {
	h.sendMu.Lock()
	defer h.sendMu.Unlock()
	cutoff := now.Add(-time.Minute)
	times := h.hlSubmits[steamID]
	kept := times[:0]
	for _, t := range times {
		if t.After(cutoff) {
			kept = append(kept, t)
		}
	}
	if len(kept) >= highlightMaxPerMinute {
		h.hlSubmits[steamID] = kept
		return false
	}
	h.hlSubmits[steamID] = append(kept, now)
	return true
}

func (h *LobbyChatHub) processHighlight(ev *HighlightEvent, steamID, actorName string, now time.Time) (string, string) {
	// 清洗昵称文本
	cleanTarget := sanitizeChatDisplayName(ev.Target)
	cleanEvent := *ev
	cleanEvent.Reason = sanitizePenaltyReason(ev.Reason)
	if cleanEvent.Kind != "close" {
		cleanEvent.Actor = sanitizeChatDisplayName(actorName)
	} else {
		cleanEvent.Actor = sanitizeChatDisplayName(cleanEvent.Actor)
	}
	cleanEvent.Target = cleanTarget
	cleanEvent.MatchKey = sanitizeShortText(ev.MatchKey, 96)

	actorElo := h.eloForSteam(steamID, now)
	if cleanEvent.Kind != "close" {
		cleanEvent.ActorSteamID = steamID
		cleanEvent.ActorElo = actorElo
	} else {
		// close 的主角是胜方, 上报者即胜方本人时可直接绑定其 ELO; 否则由客户端按昵称反查
		if strings.EqualFold(cleanEvent.Actor, actorName) {
			cleanEvent.ActorSteamID = steamID
			cleanEvent.ActorElo = actorElo
		}
	}

	switch cleanEvent.Kind {
	case "close":
		if cleanEvent.WinMs <= 0 || cleanEvent.LoseMs <= 0 || cleanEvent.DiffMs <= 0 || cleanEvent.DiffMs > 2500 {
			return "", "invalid close delta"
		}
		if cleanEvent.LoseMs <= cleanEvent.WinMs || cleanEvent.LoseMs-cleanEvent.WinMs < cleanEvent.DiffMs-2 {
			return "", "close order mismatch"
		}
		if cleanEvent.MatchKey == "" || cleanEvent.Actor == "" {
			return "", "missing matchKey or actor"
		}
		// 严禁在下方 h.mu.Lock() 内调用 eloForSteam/displayNameFor 等内部会再次 h.mu.Lock() 的函数：
		// Go Mutex 不可重入，持锁重入会自死锁并锁死全服聊天 Hub（线上已发生）
		// 所有此类查询一律放在加锁前完成，临界区内只做纯内存读写
		cleanEvent.TargetSteamID = sanitizeShortText(cleanEvent.TargetSteamID, 24)
		var targetElo int
		if cleanEvent.TargetSteamID != "" {
			targetElo = h.eloForSteam(cleanEvent.TargetSteamID, now)
		}
		dedupKey := "close|" + cleanEvent.MatchKey
		h.mu.Lock()
		defer h.mu.Unlock()
		h.pruneDedupLocked(now)
		if _, exists := h.dedup[dedupKey]; exists {
			return "", "duplicate close"
		}
		h.dedup[dedupKey] = chatDedupEntry{expiresAt: now.Add(highlightDedupTTL)}
		cleanEvent.Format = clampInt(cleanEvent.Format, 0, 2)
		if cleanEvent.TargetSteamID != "" {
			cleanEvent.TargetElo = targetElo
		}
		h.appendAndBroadcastLocked(chatWireMessage{
			Kind: "highlight",
			Ev:   &cleanEvent,
			At:   now.UnixMilli(),
		})
		return "close", ""

	case "pb":
		if !isAllowedPersonalPbCategory(cleanEvent.Category, cleanEvent.SubKey) {
			return "", "category not eligible for personal pb broadcast"
		}
		if cleanEvent.TimeMs < 30000 || cleanEvent.TimeMs > 6*60*60*1000 {
			return "", "implausible timeMs"
		}
		cleanEvent.Playstyle = clampInt(cleanEvent.Playstyle, 0, 1)
		if cleanEvent.GainMs < 0 || cleanEvent.GainMs > cleanEvent.TimeMs {
			cleanEvent.GainMs = 0
		}
		dedupKey := fmt.Sprintf("pb|%s|%d|%d|%d|%d", steamID, cleanEvent.Category, cleanEvent.SubKey, cleanEvent.Playstyle, cleanEvent.TimeMs)
		h.mu.Lock()
		defer h.mu.Unlock()
		h.pruneDedupLocked(now)
		if _, exists := h.dedup[dedupKey]; exists {
			return "", "duplicate pb"
		}
		// 同一细分维度 30 秒内已播过 top1, 跳过个人 pb 播报, 避免全服第一连弹两条
		top1RecentKey := fmt.Sprintf("top1recent|%d|%d|%d|%s", cleanEvent.Category, cleanEvent.SubKey, cleanEvent.Playstyle, steamID)
		if _, justTop1 := h.dedup[top1RecentKey]; justTop1 {
			return "", "already covered by recent top1 broadcast"
		}
		h.dedup[dedupKey] = chatDedupEntry{expiresAt: now.Add(highlightDedupTTL)}
		h.appendAndBroadcastLocked(chatWireMessage{
			Kind: "highlight",
			Ev:   &cleanEvent,
			At:   now.UnixMilli(),
		})
		return "pb", ""

	case "tier":
		if cleanEvent.Tier != 1 && cleanEvent.Tier != 2 {
			return "", "tier must be 1 (alpinist) or 2 (sherpa)"
		}
		mask := 1 << uint(cleanEvent.Tier)
		h.mu.Lock()
		defer h.mu.Unlock()
		if h.tierAnnounced[steamID]&mask != 0 {
			return "", "already announced this tier"
		}
		h.tierAnnounced[steamID] |= mask
		h.historyDirty = true
		h.appendAndBroadcastLocked(chatWireMessage{
			Kind: "highlight",
			Ev:   &cleanEvent,
			At:   now.UnixMilli(),
		})
		return "tier", ""

	case "top1":
		cleanEvent.Playstyle = clampInt(cleanEvent.Playstyle, 0, 1)
		if !isAllowedTop1Category(cleanEvent.Category, cleanEvent.SubKey) {
			return "", "category not eligible for top1 broadcast"
		}
		if cleanEvent.TimeMs < 30000 || cleanEvent.TimeMs > 6*60*60*1000 {
			return "", "implausible timeMs"
		}
		// 查云端当前榜首作为基准:
		// 1) 若榜首就是本人, 申报成绩必须与榜一一致 (防虚报更快成绩)
		// 2) 若榜首是别人 (D1 尚未落库), 申报成绩必须严格快于云端榜首 (真的破了全服纪录但还没刷新到 D1)
		bestMs, bestSteamID, ok := h.queryBoardTop(cleanEvent.Category, cleanEvent.SubKey, cleanEvent.Playstyle, false)
		if !ok {
			return "", "top1 board query unavailable"
		}
		dedupKey := fmt.Sprintf("top1|%d|%d|%d|%d", cleanEvent.Category, cleanEvent.SubKey, cleanEvent.Playstyle, cleanEvent.TimeMs)
		h.mu.Lock()
		defer h.mu.Unlock()
		h.pruneDedupLocked(now)
		recordKey := fmt.Sprintf("top1best|%d|%d|%d", cleanEvent.Category, cleanEvent.SubKey, cleanEvent.Playstyle)
		prev, hadPrev := h.dedup[recordKey]
		if _, exists := h.dedup[dedupKey]; exists {
			return "", "duplicate top1 time"
		}
		thresholdMs := bestMs
		if hadPrev && prev.bestMs > 0 && (thresholdMs <= 0 || prev.bestMs < thresholdMs) {
			thresholdMs = prev.bestMs
		}
		if bestSteamID == steamID {
			// 云端已收录本人为榜首: 只要求不比上次已播报的纪录慢即可
			if hadPrev && prev.bestMs > 0 && cleanEvent.TimeMs >= prev.bestMs {
				return "", "not faster than last announced top1"
			}
		} else {
			// 榜首是别人: 必须严格快于当前榜一 (破纪录!)
			if thresholdMs <= 0 || cleanEvent.TimeMs >= thresholdMs {
				return "", "not faster than current top1"
			}
		}
		h.dedup[dedupKey] = chatDedupEntry{expiresAt: now.Add(highlightDedupTTL), bestMs: cleanEvent.TimeMs}
		h.dedup[recordKey] = chatDedupEntry{
			expiresAt: now.Add(top1BroadcastDedupTTL * 6),
			bestMs:    cleanEvent.TimeMs,
			holderID:  steamID,
		}
		// 立即把本地基准更新成新纪录, 防并发多人拿旧基准重复通过
		h.dedup[fmt.Sprintf("top1recent|%d|%d|%d|%s", cleanEvent.Category, cleanEvent.SubKey, cleanEvent.Playstyle, steamID)] =
			chatDedupEntry{expiresAt: now.Add(30 * time.Second)}
		cacheKey := fmt.Sprintf("%d|%d|%d", cleanEvent.Category, cleanEvent.SubKey, cleanEvent.Playstyle)
		h.top1BoardCache[cacheKey] = top1BoardCacheEntry{
			valueMs:   cleanEvent.TimeMs,
			steamID:   steamID,
			fetchedAt: now,
		}
		cleanEvent.GainMs = 0
		h.appendAndBroadcastLocked(chatWireMessage{
			Kind: "highlight",
			Ev:   &cleanEvent,
			At:   now.UnixMilli(),
		})
		return "top1", ""

	case "penalty":
		// 处罚公示只绑定上报者本人昵称 (上方已强制覆盖), 客户端无法替他人发起处罚播报
		switch cleanEvent.PenaltyType {
		case 1: // 匹配冷却
			if cleanEvent.Value < 1 || cleanEvent.Value > 43200 {
				return "", "invalid cooldown minutes"
			}
			h.mu.Lock()
			defer h.mu.Unlock()
			h.pruneDedupLocked(now)
			bucket := now.Unix() / 600 // 10 分钟桶内同一冷却分钟数去重
			dedupKey := fmt.Sprintf("penalty|cool|%s|%d|%d", steamID, cleanEvent.Value, bucket)
			if _, exists := h.dedup[dedupKey]; exists {
				return "", "duplicate cooldown"
			}
			h.dedup[dedupKey] = chatDedupEntry{expiresAt: now.Add(24 * time.Hour)}
			h.appendAndBroadcastLocked(chatWireMessage{Kind: "highlight", Ev: &cleanEvent, At: now.UnixMilli()})
			return "penalty", ""

		case 2: // 封禁
			if cleanEvent.Value > 0 && cleanEvent.Value <= now.UnixMilli() {
				return "", "ban already expired"
			}
			h.mu.Lock()
			defer h.mu.Unlock()
			h.pruneDedupLocked(now)
			dedupKey := fmt.Sprintf("penalty|ban|%s|%d", steamID, cleanEvent.Value)
			if _, exists := h.dedup[dedupKey]; exists {
				return "", "duplicate ban"
			}
			h.dedup[dedupKey] = chatDedupEntry{expiresAt: now.Add(24 * time.Hour)}
			h.appendAndBroadcastLocked(chatWireMessage{Kind: "highlight", Ev: &cleanEvent, At: now.UnixMilli()})
			return "penalty", ""

		case 3: // 漏洞利用作废
			if cleanEvent.Reason == "" || cleanEvent.MatchKey == "" {
				return "", "missing exploit reason or matchKey"
			}
			h.mu.Lock()
			defer h.mu.Unlock()
			h.pruneDedupLocked(now)
			dedupKey := "penalty|exploit|" + cleanEvent.MatchKey + "|" + steamID
			if _, exists := h.dedup[dedupKey]; exists {
				return "", "duplicate exploit void"
			}
			h.dedup[dedupKey] = chatDedupEntry{expiresAt: now.Add(24 * time.Hour)}
			h.appendAndBroadcastLocked(chatWireMessage{Kind: "highlight", Ev: &cleanEvent, At: now.UnixMilli()})
			return "penalty", ""
		}
		return "", "unknown penalty type"

	case "streak":
		// 仅本人上报自己的连胜, Actor 已在上方绑定为上报者本人
		if cleanEvent.MatchKey == "" {
			return "", "missing streak matchKey"
		}
		if !isStreakMilestone(cleanEvent.Streak) || cleanEvent.Streak > 500 {
			return "", "streak not at milestone"
		}
		cleanEvent.Target = ""
		cleanEvent.TargetSteamID = ""
		cleanEvent.TargetElo = 0
		cleanEvent.Format = clampInt(cleanEvent.Format, 0, 2)
		dedupKey := "streak|" + steamID + "|" + cleanEvent.MatchKey
		h.mu.Lock()
		defer h.mu.Unlock()
		h.pruneDedupLocked(now)
		if _, exists := h.dedup[dedupKey]; exists {
			return "", "duplicate streak"
		}
		h.dedup[dedupKey] = chatDedupEntry{expiresAt: now.Add(24 * time.Hour)}
		h.appendAndBroadcastLocked(chatWireMessage{Kind: "highlight", Ev: &cleanEvent, At: now.UnixMilli()})
		return "streak", ""

	case "streak_end":
		// 被终结者本人上报自己被终结的连胜; Actor 绑定为上报者(被终结者), Target 为本局胜方(终结者)
		if cleanEvent.Streak < streakEndMinStreak || cleanEvent.Streak > 500 {
			return "", "streak_end below threshold"
		}
		if cleanEvent.MatchKey == "" || cleanEvent.Target == "" || cleanEvent.TargetSteamID == "" {
			return "", "missing streak_end matchKey or target"
		}
		// 所有档案查询必须在 h.mu.Lock() 之前完成, 防止不可重入锁死锁
		cleanEvent.TargetSteamID = sanitizeShortText(cleanEvent.TargetSteamID, 24)
		targetElo := h.eloForSteam(cleanEvent.TargetSteamID, now)
		cleanEvent.Format = clampInt(cleanEvent.Format, 0, 2)
		dedupKey := "streakend|" + steamID + "|" + cleanEvent.MatchKey
		h.mu.Lock()
		defer h.mu.Unlock()
		h.pruneDedupLocked(now)
		if _, exists := h.dedup[dedupKey]; exists {
			return "", "duplicate streak_end"
		}
		h.dedup[dedupKey] = chatDedupEntry{expiresAt: now.Add(24 * time.Hour)}
		cleanEvent.TargetElo = targetElo
		h.appendAndBroadcastLocked(chatWireMessage{Kind: "highlight", Ev: &cleanEvent, At: now.UnixMilli()})
		return "streak_end", ""

	default:
		return "", "unknown highlight kind"
	}
}

const streakEndMinStreak = 5

// isStreakMilestone 连胜播报里程碑: 3、5、10, 之后每 +5 (15、20...)
func isStreakMilestone(s int) bool {
	return s == 3 || s == 5 || (s >= 10 && s%5 == 0)
}

// sanitizePenaltyReason 仅保留行为原因码或漏洞特征需要的 ASCII 字符 (小写字母/数字/下划线/加号), 最多 80 字符
func sanitizePenaltyReason(raw string) string {
	var b strings.Builder
	n := 0
	for _, r := range strings.ToLower(strings.TrimSpace(raw)) {
		if n >= 80 {
			break
		}
		if (r >= 'a' && r <= 'z') || (r >= '0' && r <= '9') || r == '_' || r == '+' {
			b.WriteRune(r)
			n++
		}
	}
	return b.String()
}

func (h *LobbyChatHub) pruneDedupLocked(now time.Time) {
	for k, v := range h.dedup {
		if now.After(v.expiresAt) {
			delete(h.dedup, k)
		}
	}
	if len(h.dedup) > 8192 {
		// 硬保护: 超限时清最老的一半
		keys := make([]string, 0, len(h.dedup))
		for k := range h.dedup {
			keys = append(keys, k)
		}
		sort.Strings(keys)
		for i := 0; i < len(keys)/2; i++ {
			delete(h.dedup, keys[i])
		}
	}
}

func isAllowedPersonalPbCategory(cat, sub int) bool {
	switch cat {
	case 0: // AllPeak
		return sub == 0
	case 1: // Ascent 7 / 8
		return sub == 7 || sub == 8
	default:
		return false
	}
}

func isAllowedTop1Category(cat, sub int) bool {
	switch cat {
	case 0: // AllPeak
		return sub == 0
	case 1: // Ascent 7 / 8
		return sub == 7 || sub == 8
	case 3: // BiomeSegment: 0..8 常规赛段 + 10 天底 (不含顶峰 9)
		return (sub >= 0 && sub <= 8) || sub == 10
	default:
		return false
	}
}

func (h *LobbyChatHub) boardKindOf(category int) string {
	switch category {
	case 0:
		return "allpeak"
	case 1:
		return "ascent"
	default:
		return "segment"
	}
}

func (h *LobbyChatHub) queryBoardTop(category, subKey, playstyle int, skipCache bool) (int64, string, bool) {
	cacheKey := fmt.Sprintf("%d|%d|%d", category, subKey, playstyle)
	now := h.nowFn()

	h.mu.Lock()
	if c, ok := h.top1BoardCache[cacheKey]; !skipCache && ok && now.Sub(c.fetchedAt) < top1BoardCacheTTL {
		ms, sid := c.valueMs, c.steamID
		h.mu.Unlock()
		// 若缓存显示不是本人, 直接返回 (防短时间内刷榜查询)
		return ms, sid, true
	}
	base := h.profileAPI
	h.mu.Unlock()

	if base == "" {
		return 0, "", false
	}

	u := base + "/api/pbs/board?kind=" + url.QueryEscape(h.boardKindOf(category)) +
		fmt.Sprintf("&subKey=%d&playstyle=%d&view=best&limit=1", subKey, playstyle)

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, u, nil)
	if err != nil {
		return 0, "", false
	}
	req.Header.Set("Accept", "application/json")
	resp, err := h.httpClient.Do(req)
	if err != nil {
		return 0, "", false
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		_, _ = io.Copy(io.Discard, io.LimitReader(resp.Body, 2048))
		return 0, "", false
	}
	var decoded pbBoardTopResponse
	if err := json.NewDecoder(io.LimitReader(resp.Body, 32*1024)).Decode(&decoded); err != nil || !decoded.OK {
		return 0, "", false
	}
	var ms int64
	var sid string
	if len(decoded.Entries) > 0 {
		ms = decoded.Entries[0].ValueMs
		sid = strings.TrimSpace(decoded.Entries[0].SteamID)
	}
	h.mu.Lock()
	h.top1BoardCache[cacheKey] = top1BoardCacheEntry{valueMs: ms, steamID: sid, fetchedAt: now}
	h.mu.Unlock()
	return ms, sid, true
}

// handleAnnounce 管理员全服喊话: 发全服聊天消息 + 客户端高优横幅/音效
func (h *LobbyChatHub) handleAnnounce(w http.ResponseWriter, r *http.Request) {
	if r.Method == http.MethodOptions {
		rankedWriteCORS(w)
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if r.Method != http.MethodPost {
		writeRankedJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "method not allowed"})
		return
	}
	h.mu.Lock()
	expectedToken := h.adminToken
	h.mu.Unlock()
	if expectedToken == "" {
		writeRankedJSON(w, http.StatusForbidden, map[string]any{"ok": false, "error": "admin token not configured on live-server (PCSR_ADMIN_TOKEN)"})
		return
	}
	gotToken := strings.TrimSpace(r.Header.Get(adminTokenHeader))
	if gotToken == "" {
		gotToken = strings.TrimSpace(r.URL.Query().Get("token"))
	}
	if subtle.ConstantTimeCompare([]byte(gotToken), []byte(expectedToken)) != 1 {
		writeRankedJSON(w, http.StatusForbidden, map[string]any{"ok": false, "error": "invalid admin token"})
		return
	}
	ip := ExtractClientIP(r, h.trustProxy)
	if !h.rateLimiter.Allow("ann|"+ip, h.nowFn()) {
		writeRankedJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "rate limited"})
		return
	}

	body, err := readRankedBody(r, maxRankedBodyBytes)
	if err != nil {
		writeRankedJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "read failed"})
		return
	}
	var req chatAnnounceRequest
	if err := json.Unmarshal(body, &req); err != nil {
		writeRankedJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid json"})
		return
	}
	msg := sanitizePlainChatText(req.Message, 360)
	title := sanitizePlainChatText(req.Title, 80)
	if msg == "" {
		writeRankedJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "message required"})
		return
	}
	duration := req.Duration
	if duration <= 0 {
		duration = 12
	}
	duration = clampInt(duration, 4, 60)

	showBanner := req.Banner == nil || *req.Banner
	h.BroadcastAdminAnnouncement(title, msg, req.Sound, duration, showBanner)
	writeRankedJSON(w, http.StatusOK, map[string]any{"ok": true, "delivered": h.OnlineCount(), "banner": showBanner})
}

// BroadcastAdminAnnouncement 把管理员喊话写进全服历史并立刻推送
// showBanner=false 时只写 notice 聊天消息, 不推送 announce 横幅帧 (仅聊天室公告)
func (h *LobbyChatHub) BroadcastAdminAnnouncement(title, message string, sound bool, durationSec int, showBanner bool) {
	if durationSec <= 0 {
		durationSec = 12
	}
	h.mu.Lock()
	defer h.mu.Unlock()

	// 正文与标题分开存储, 客户端按各自语言统一拼装前缀, 避免回显重复括号
	h.appendAndBroadcastLocked(chatWireMessage{
		Kind: "notice",
		ID:   "admin",
		Name: title,
		M:    message,
		At:   h.nowFn().UnixMilli(),
	})

	if !showBanner {
		return
	}

	// 单独给在线连接推送带横幅参数的信令 (notice 帧携带 title/sound/duration, 离线补历史只放 msg)
	frame := map[string]any{
		"t":        "announce",
		"title":    title,
		"message":  message,
		"sound":    sound,
		"duration": durationSec,
	}
	b, err := json.Marshal(frame)
	if err == nil {
		for sub := range h.subs {
			sub.enqueue(b)
		}
	}
}

func (h *LobbyChatHub) OnlineCount() int {
	h.mu.Lock()
	defer h.mu.Unlock()
	return len(h.connBySteam)
}

// Close 断开全部全服聊天连接并强制保存历史 (优雅停机用)
func (h *LobbyChatHub) Close() {
	h.persistStop.Do(func() { close(h.stopCh) })
	h.mu.Lock()
	if h.historyFile != "" {
		h.saveHistoryLocked()
	}
	list := make([]*chatSubscriber, 0, len(h.subs))
	for sub := range h.subs {
		list = append(list, sub)
	}
	h.subs = make(map[*chatSubscriber]struct{})
	h.connBySteam = make(map[string]int)
	h.ipConns = make(map[string]int)
	h.mu.Unlock()
	for _, sub := range list {
		sub.close()
	}
}

func parseInt64Param(raw string) (int64, error) {
	raw = strings.TrimSpace(raw)
	if raw == "" {
		return 0, errors.New("empty")
	}
	var v int64
	_, err := fmt.Sscanf(raw, "%d", &v)
	return v, err
}
