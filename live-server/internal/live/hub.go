package live

import (
	"context"
	"encoding/json"
	"sort"
	"sync"
	"time"
)

type HubConfig struct {
	MatchIDSalt    string
	ActiveTTL      time.Duration
	PlayerOnline   time.Duration
	FinishedLinger time.Duration
	SpectatorTTL   time.Duration
	CoalesceWindow time.Duration
	MaxConns       int
	MaxConnsPerIP  int
}

func DefaultHubConfig() HubConfig {
	return HubConfig{
		MatchIDSalt:    DefaultSharedSalt,
		ActiveTTL:      60 * time.Second,
		PlayerOnline:   25 * time.Second,
		FinishedLinger: 60 * time.Second,
		SpectatorTTL:   45 * time.Second,
		CoalesceWindow: 250 * time.Millisecond,
		MaxConns:       400,
		MaxConnsPerIP:  5,
	}
}

type sseMessage struct {
	event string
	data  []byte
}

type Subscriber struct {
	id        uint64
	ip        string
	ch        chan sseMessage
	done      chan struct{}
	closeOnce sync.Once
}

func (s *Subscriber) Messages() <-chan sseMessage {
	return s.ch
}

func (s *Subscriber) Done() <-chan struct{} {
	return s.done
}

func (s *Subscriber) closeDone() {
	s.closeOnce.Do(func() {
		close(s.done)
	})
}

type playerSlot struct {
	steamID         string
	fallbackName    string
	fallbackElo     int
	progress        float64
	biome           string
	nadir           bool
	stamina         *StaminaPayload
	inv             *InvPayload
	splits          []SplitPoint
	nadirEntryMs    int64
	down            bool
	deaths          int
	peakMs          int64
	authoritative   bool
	lastSelfAt      time.Time
	lastSeenAt      time.Time
	lastKnownOnline bool

	// 攀爬曲线: 开赛后相对毫秒 + 进度千分比; 仅内存保存, 随对局清理一起释放
	curve       []curvePoint
	curveGapMs  int64
	curveSealed bool
	events      []curveEvent
	lastPetPct  int
	lastDownEvT int64
	lastPetEvT  int64

	// 本局累计异常状态与昏迷/死亡计数 (新客户端直传优先, 旧客户端由 stamina.st 正增量自动累加兜底)
	affStats        *AffStatsPayload
	lastAffSnapshot map[string]int
	// 客户端上报的累计对局场次 (判断定级期 / 高分 K 值)
	totalGames *int
}

type liveMatch struct {
	id        string
	roomCode  string
	state     string
	format    int
	ascent    int
	route     int
	playstyle int
	// 开局宝石类型: nil 表示尚未从任一参赛者上报中得知
	seedType       *int
	segmentWeights []int
	rated          bool
	// 是否已计入近期交手台账 (仅正常结算非作废的计分局)
	recordedEncounter bool
	// 交手台账登记所用的结算时间戳 (ms), 供结束原因事后改判 void 时回滚
	encounterAtMs int64
	startedAt     int64
	endedAt       int64
	endReason     string
	winnerID      string
	createdAt     time.Time
	updatedAt     time.Time
	players       map[string]*playerSlot
	playerOrder   []string
	spectators    map[string]time.Time
	published     bool
}

// Hub 维护所有公开实时对局的内存状态，并向 SSE 订阅者做低延迟增量广播。
type Hub struct {
	cfg      HubConfig
	profiles *ProfileCache
	traffic  *TrafficGuard
	nowFn    func() time.Time

	mu       sync.RWMutex
	matches  map[string]*liveMatch // key: roomCode
	roomByID map[string]string     // matchID -> roomCode
	// "sidA|sidB" -> matchID -> 已正常结算(非作废)的结算时间戳(ms)
	// 只对 finished 且 endReason != "void" 的计分局记账, 与云端 settled_matches WHERE is_void = 0 同口径
	encounters   map[string]map[string]int64
	dirtyUpsert  map[string]struct{} // matchID
	dirtyRemove  map[string]struct{} // matchID
	subs         map[uint64]*Subscriber
	ipConns      map[string]int
	nextSubID    uint64
	startedAt    time.Time
	closed       bool
	flushSignal  chan struct{}
	stopLoop     chan struct{}
	loopFinished chan struct{}
}

func NewHub(cfg HubConfig, profiles *ProfileCache) *Hub {
	def := DefaultHubConfig()
	if cfg.MatchIDSalt == "" {
		cfg.MatchIDSalt = def.MatchIDSalt
	}
	if cfg.ActiveTTL <= 0 {
		cfg.ActiveTTL = def.ActiveTTL
	}
	if cfg.PlayerOnline <= 0 {
		cfg.PlayerOnline = def.PlayerOnline
	}
	if cfg.FinishedLinger <= 0 {
		cfg.FinishedLinger = def.FinishedLinger
	}
	if cfg.SpectatorTTL <= 0 {
		cfg.SpectatorTTL = def.SpectatorTTL
	}
	if cfg.CoalesceWindow <= 0 {
		cfg.CoalesceWindow = def.CoalesceWindow
	}
	if cfg.MaxConns <= 0 {
		cfg.MaxConns = def.MaxConns
	}
	if cfg.MaxConnsPerIP <= 0 {
		cfg.MaxConnsPerIP = def.MaxConnsPerIP
	}

	now := time.Now()
	h := &Hub{
		cfg:          cfg,
		profiles:     profiles,
		nowFn:        time.Now,
		matches:      make(map[string]*liveMatch, 32),
		roomByID:     make(map[string]string, 32),
		encounters:   make(map[string]map[string]int64, 64),
		dirtyUpsert:  make(map[string]struct{}, 16),
		dirtyRemove:  make(map[string]struct{}, 8),
		subs:         make(map[uint64]*Subscriber, 64),
		ipConns:      make(map[string]int, 64),
		startedAt:    now,
		flushSignal:  make(chan struct{}, 1),
		stopLoop:     make(chan struct{}),
		loopFinished: make(chan struct{}),
	}
	go h.runLoop()
	return h
}

func (h *Hub) SetProfileCache(cache *ProfileCache) {
	h.mu.Lock()
	h.profiles = cache
	h.mu.Unlock()
}

func (h *Hub) SetTrafficGuard(g *TrafficGuard) {
	h.mu.Lock()
	h.traffic = g
	h.mu.Unlock()
}

// OnProfileUpdated 在异步拉回某位玩家的权威档案后，自动刷新其所在对局并推给观众。
func (h *Hub) OnProfileUpdated(steamID string, _ *CachedProfile) {
	h.mu.Lock()
	changed := false
	for _, m := range h.matches {
		if _, ok := m.players[steamID]; ok && m.published {
			m.updatedAt = h.nowFn()
			h.dirtyUpsert[m.id] = struct{}{}
			changed = true
		}
	}
	h.mu.Unlock()
	if changed {
		h.notifyFlush()
	}
}

func (h *Hub) Close() {
	h.mu.Lock()
	if h.closed {
		h.mu.Unlock()
		return
	}
	h.closed = true
	close(h.stopLoop)
	for id, sub := range h.subs {
		sub.closeDone()
		delete(h.subs, id)
	}
	h.ipConns = make(map[string]int)
	h.mu.Unlock()
	<-h.loopFinished
}

func (h *Hub) Stats() (matches int, clients int, uptimeSec int64) {
	h.mu.RLock()
	defer h.mu.RUnlock()
	for _, m := range h.matches {
		if m.published {
			matches++
		}
	}
	clients = len(h.subs)
	uptimeSec = int64(h.nowFn().Sub(h.startedAt).Seconds())
	return matches, clients, uptimeSec
}

// Subscribe 注册一个 SSE 订阅者，并返回初始全量快照 JSON。
func (h *Hub) Subscribe(ip string) (*Subscriber, []byte, bool) {
	h.mu.Lock()
	if h.closed {
		h.mu.Unlock()
		return nil, nil, false
	}
	maxConns := h.cfg.MaxConns
	if h.traffic != nil {
		maxConns = h.traffic.MaxAllowedSSEConns(maxConns)
	}
	if len(h.subs) >= maxConns {
		h.mu.Unlock()
		return nil, nil, false
	}
	if ip != "" && h.ipConns[ip] >= h.cfg.MaxConnsPerIP {
		h.mu.Unlock()
		return nil, nil, false
	}

	h.nextSubID++
	sub := &Subscriber{
		id:   h.nextSubID,
		ip:   ip,
		ch:   make(chan sseMessage, 16),
		done: make(chan struct{}),
	}
	h.subs[sub.id] = sub
	if ip != "" {
		h.ipConns[ip]++
	}
	snap := h.buildSnapshotLocked(h.nowFn())
	h.mu.Unlock()

	raw, err := json.Marshal(snap)
	if err != nil {
		h.Unsubscribe(sub)
		return nil, nil, false
	}
	return sub, raw, true
}

func (h *Hub) Unsubscribe(sub *Subscriber) {
	if sub == nil {
		return
	}
	h.mu.Lock()
	if _, ok := h.subs[sub.id]; ok {
		delete(h.subs, sub.id)
		if sub.ip != "" {
			if c := h.ipConns[sub.ip]; c <= 1 {
				delete(h.ipConns, sub.ip)
			} else {
				h.ipConns[sub.ip] = c - 1
			}
		}
		sub.closeDone()
	}
	h.mu.Unlock()
}

func (h *Hub) Snapshot() SnapshotEvent {
	h.mu.RLock()
	defer h.mu.RUnlock()
	return h.buildSnapshotLocked(h.nowFn())
}

// IngestPush 处理客户端发来的赛中状态上报，并返回对外匿名 matchId。
func (h *Hub) IngestPush(p *PushPayload) (string, bool) {
	now := h.nowFn()

	h.mu.Lock()
	if h.closed {
		h.mu.Unlock()
		return "", false
	}

	m, exists := h.matches[p.RoomCode]

	// 主动离开：只更新观战/在线标记，若已结束保留滞留卡片，若未开赛直接清理
	if p.Phase == "leave" {
		if !exists {
			h.mu.Unlock()
			return "", true
		}
		delete(m.spectators, p.SteamID)
		if pl, ok := m.players[p.SteamID]; ok {
			// 让该玩家标记为离线；如果房间还在 loading/countdown 没人了就立刻移除
			pl.lastSelfAt = time.Time{}
			pl.lastKnownOnline = false
			if m.state == "loading" || m.state == "countdown" {
				anyAlive := false
				for _, other := range m.players {
					if other.steamID != p.SteamID && !other.lastSelfAt.IsZero() && now.Sub(other.lastSelfAt) < h.cfg.PlayerOnline {
						anyAlive = true
						break
					}
				}
				if !anyAlive {
					h.removeMatchLocked(m)
					h.mu.Unlock()
					h.notifyFlush()
					return m.id, true
				}
			}
			m.updatedAt = now
			if m.published {
				h.dirtyUpsert[m.id] = struct{}{}
			}
		} else if m.published {
			m.updatedAt = now
			h.dirtyUpsert[m.id] = struct{}{}
		}
		id := m.id
		h.mu.Unlock()
		h.notifyFlush()
		return id, true
	}

	// 观战者心跳：仅对已存在的房间计入观战人数，不凭空创建房间
	if p.Phase == "spectating" {
		if !exists {
			h.mu.Unlock()
			return "", true
		}
		prev := len(m.spectators)
		m.spectators[p.SteamID] = now
		if m.published && len(m.spectators) != prev {
			m.updatedAt = now
			h.dirtyUpsert[m.id] = struct{}{}
			h.mu.Unlock()
			h.notifyFlush()
			return m.id, true
		}
		id := m.id
		h.mu.Unlock()
		return id, true
	}

	// 新建内存对局（上限保护，避免内存被恶意撑爆）
	if !exists {
		if len(h.matches) >= MaxMatches {
			h.sweepExpiredLocked(now)
			if len(h.matches) >= MaxMatches {
				h.mu.Unlock()
				return "", false
			}
		}
		matchID := HashMatchID(p.RoomCode, h.cfg.MatchIDSalt)
		rated := true
		if p.Rated != nil {
			rated = *p.Rated
		}
		m = &liveMatch{
			id:         matchID,
			roomCode:   p.RoomCode,
			state:      p.Phase,
			format:     p.Format,
			ascent:     p.Ascent,
			route:      p.Route,
			playstyle:  p.Playstyle,
			rated:      rated,
			createdAt:  now,
			updatedAt:  now,
			players:    make(map[string]*playerSlot, 2),
			spectators: make(map[string]time.Time),
		}
		h.matches[p.RoomCode] = m
		h.roomByID[matchID] = p.RoomCode
	}

	// 先核验/分配上报方槽位：已满 2 人房拒绝陌生第三方，避免污染房间元数据或覆盖现有选手
	self := h.ensurePlayerLocked(m, p.SteamID)
	if self == nil {
		h.mu.Unlock()
		return "", false
	}

	// 同步房间元数据（不覆盖已落定的结束态）
	m.format = p.Format
	m.ascent = p.Ascent
	m.route = p.Route
	m.playstyle = p.Playstyle
	if p.SeedType != nil {
		v := *p.SeedType
		m.seedType = &v
	}
	if p.Rated != nil {
		m.rated = *p.Rated
	}
	if p.StartedAtMs > 0 {
		// 采用双端上报里较早且合理的开赛时间戳，减少双端微小时钟差导致的跳表抖动
		if m.startedAt == 0 || (p.StartedAtMs < m.startedAt && m.startedAt-p.StartedAtMs < 30_000) {
			m.startedAt = p.StartedAtMs
		}
	}

	// 写入上报方自身权威数据
	self.authoritative = true
	self.lastSelfAt = now
	self.lastSeenAt = now
	self.lastKnownOnline = true
	if p.Name != "" {
		self.fallbackName = p.Name
	}
	if p.Elo > 0 {
		self.fallbackElo = p.Elo
	}
	if p.Games != nil {
		g := *p.Games
		self.totalGames = &g
	}
	self.progress = p.Progress
	if p.Biome != "" {
		self.biome = advanceBiome(self.biome, p.Biome)
	}
	self.nadir = self.nadir || p.Nadir
	if p.NadirEntryMs > 0 && self.nadirEntryMs == 0 {
		self.nadirEntryMs = p.NadirEntryMs
	}
	if len(p.SegmentWeights) > 0 {
		m.segmentWeights = append([]int(nil), p.SegmentWeights...)
	}
	prevSelfDeaths := self.deaths
	prevSelfDown := self.down
	prevSelfPet := self.lastPetPct
	if p.Stamina != nil {
		self.stamina = cloneStamina(p.Stamina)
		if p.Stamina.Aff != nil {
			self.lastPetPct = p.Stamina.Aff["pet"]
		} else {
			self.lastPetPct = 0
		}
	}
	if p.Inv != nil {
		self.inv = cloneInv(p.Inv)
	}
	if len(p.Splits) > 0 {
		self.splits = mergeSplits(self.splits, p.Splits)
	}
	self.down = p.Down
	if p.Deaths > self.deaths {
		self.deaths = p.Deaths
	}
	if p.PeakMs > 0 && (self.peakMs == 0 || p.PeakMs < self.peakMs) {
		self.peakMs = p.PeakMs
	}
	updatePlayerAffStats(self, p.AffStats, p.Stamina, prevSelfDown, self.down, self.deaths)

	// 如果对方还没有自行上报（例如旧版客户端），用 oppHint 兜底补全另一侧
	// hintOpp / hintUsable 记录本次是否真的采纳了对手兜底进度, 供攀爬曲线采样
	var hintOpp *playerSlot
	hintUsable := false
	prevOppDeaths := 0
	prevOppDown := false
	if p.OppHint != nil && p.OppHint.SteamID != "" {
		if opp := h.ensurePlayerLocked(m, p.OppHint.SteamID); opp != nil {
			opp.lastSeenAt = now
			if !opp.authoritative {
				opp.lastKnownOnline = true
			}
			hintOpp = opp
			if p.OppHint.Name != "" && opp.fallbackName == "" {
				opp.fallbackName = p.OppHint.Name
			}
			if p.OppHint.Elo > 0 && opp.fallbackElo == 0 {
				opp.fallbackElo = p.OppHint.Elo
			}
			oppFreshSelf := opp.authoritative && !opp.lastSelfAt.IsZero() && now.Sub(opp.lastSelfAt) < h.cfg.PlayerOnline
			hintUsable = !oppFreshSelf
			if !oppFreshSelf {
				prevOppDeaths = opp.deaths
				prevOppDown = opp.down
				opp.progress = p.OppHint.Progress
				if p.OppHint.Biome != "" {
					opp.biome = advanceBiome(opp.biome, p.OppHint.Biome)
				}
				opp.nadir = opp.nadir || p.OppHint.Nadir
				if p.OppHint.NadirEntryMs > 0 && opp.nadirEntryMs == 0 {
					opp.nadirEntryMs = p.OppHint.NadirEntryMs
				}
				opp.down = p.OppHint.Down
				if p.OppHint.Deaths > opp.deaths {
					opp.deaths = p.OppHint.Deaths
				}
				if p.OppHint.PeakMs > 0 && (opp.peakMs == 0 || p.OppHint.PeakMs < opp.peakMs) {
					opp.peakMs = p.OppHint.PeakMs
				}
				if p.OppHint.Stamina > 0 || p.OppHint.Health > 0 {
					opp.stamina = buildHintStamina(p.OppHint.Stamina, p.OppHint.Health)
				}
				if len(p.OppHint.Splits) > 0 {
					opp.splits = mergeSplits(opp.splits, p.OppHint.Splits)
				}
				updatePlayerAffStats(opp, nil, opp.stamina, prevOppDown, opp.down, opp.deaths)
			}
		}
	} else if p.OpponentSteamID != "" && p.OpponentSteamID != p.SteamID {
		if opp := h.ensurePlayerLocked(m, p.OpponentSteamID); opp != nil {
			opp.lastSeenAt = now
			if !opp.authoritative {
				opp.lastKnownOnline = true
			}
		}
	}

	// 更新对局阶段（单调推进：loading -> countdown -> running -> finishing -> finished）
	m.state = advanceMatchState(m.state, p.Phase, m.players)
	if p.Winner != "" && m.winnerID == "" {
		m.winnerID = p.Winner
	}
	if p.EndReason != "" && m.endReason != p.EndReason && (m.endReason == "" || p.EndReason == "void") {
		m.endReason = p.EndReason
	}
	if m.state == "finished" && m.endedAt == 0 {
		m.endedAt = now.UnixMilli()
		// 作废对局（endReason == "void"）显式无胜者，绝不通过登顶时间反推胜者
		if m.winnerID == "" && m.endReason != "void" {
			m.winnerID = inferWinner(m.players)
		}
		// 终局时双方 ELO/连胜可能已变化: 主动刷新一次档案缓存, 让观众端尽快拿到结算后的权威数据
		if h.profiles != nil {
			for _, sid := range m.playerOrder {
				h.profiles.RefreshAsync(sid)
			}
		}
	}

	// 攀爬曲线采样与关键事件 (死亡 / 石化 / 倒地): 放在状态推进之后
	nowMs := now.UnixMilli()
	recordCurveSample(m, self, nowMs, p.Progress)
	recordCurveEvents(m, self, nowMs, p.Progress, prevSelfDeaths, prevSelfDown, prevSelfPet)
	if hintOpp != nil && hintUsable {
		recordCurveSample(m, hintOpp, nowMs, p.OppHint.Progress)
		recordCurveEvents(m, hintOpp, nowMs, p.OppHint.Progress, prevOppDeaths, prevOppDown, hintOpp.lastPetPct)
	}
	for _, pl := range m.players {
		sealCurveAtPeak(pl)
	}

	m.updatedAt = now

	// 只有识别到 2 名参赛者（完整 1v1）时才对外公开，避免单人未配对空房出现在列表里
	if len(m.playerOrder) >= 2 {
		h.syncEncounterLedgerLocked(m, nowMs)
		m.published = true
		delete(h.dirtyRemove, m.id)
		h.dirtyUpsert[m.id] = struct{}{}
	}

	// 触发档案缓存预热（异步不阻塞）
	if h.profiles != nil {
		for _, sid := range m.playerOrder {
			h.profiles.Lookup(sid, now)
		}
	}

	id := m.id
	shouldNotify := m.published
	h.mu.Unlock()

	if shouldNotify {
		h.notifyFlush()
	}
	return id, true
}

func (h *Hub) ensurePlayerLocked(m *liveMatch, steamID string) *playerSlot {
	if pl, ok := m.players[steamID]; ok {
		return pl
	}
	if len(m.playerOrder) >= 2 {
		// 1v1 严格上限 2 人；未知第三方绝不复用已有选手槽位
		return nil
	}
	pl := &playerSlot{steamID: steamID}
	m.players[steamID] = pl
	m.playerOrder = append(m.playerOrder, steamID)
	return pl
}

func isPlayerOnline(slot *playerSlot, now time.Time, ttl time.Duration) bool {
	if slot == nil {
		return false
	}
	// 曾经权威上报过的槽位，离开清零 lastSelfAt 后直接判定离线，不回退到对手提示 lastSeenAt
	if slot.authoritative {
		if slot.lastSelfAt.IsZero() {
			return false
		}
		return now.Sub(slot.lastSelfAt) <= ttl
	}
	if !slot.lastSeenAt.IsZero() {
		return now.Sub(slot.lastSeenAt) <= ttl
	}
	return false
}

func (h *Hub) removeMatchLocked(m *liveMatch) {
	// 台账条目按 matchID 独立键控, 卡片滞留期结束后保留有效结算记录直到滚出窗口, 不在移除卡片时删交手记录
	delete(h.matches, m.roomCode)
	delete(h.roomByID, m.id)
	delete(h.dirtyUpsert, m.id)
	if m.published {
		h.dirtyRemove[m.id] = struct{}{}
	}
}

func (h *Hub) buildMatchViewLocked(m *liveMatch, now time.Time) MatchView {
	// Snapshot 在 RLock 下调用：只读统计未过期观战者，过期清理由 sweepExpiredLocked 在写锁下完成
	activeSpectators := 0
	for _, ts := range m.spectators {
		if now.Sub(ts) <= h.cfg.SpectatorTTL {
			activeSpectators++
		}
	}

	players := make([]PlayerView, 0, len(m.playerOrder))
	// 终局后刷新成功的档案才代表结算后的权威值 (LoadedAt 晚于对局结束时刻)
	endMs := m.endedAt
	for _, sid := range m.playerOrder {
		slot := m.players[sid]
		if slot == nil {
			continue
		}
		var prof *CachedProfile
		if h.profiles != nil {
			prof = h.profiles.Lookup(sid, now)
		}
		name := slot.fallbackName
		elo := slot.fallbackElo
		// 参赛者本人实时上报的 ELO 是对局当前最新值: 结算后客户端会立刻带上新 ELO 推送终局包,
		// 而云端档案缓存有 8 分钟 TTL, 无条件用缓存覆盖会把已更新的 ELO 盖回旧值 (出现一边新一边旧)
		profFreshAfterEnd := prof != nil && !prof.Failed && endMs > 0 && prof.LoadedAt.UnixMilli() >= endMs
		liveElo := slot.authoritative && slot.fallbackElo > 0 && !profFreshAfterEnd
		country := ""
		streak := 0
		totalGames := 0
		var tier *TierView
		if prof != nil {
			if prof.Name != "" {
				name = prof.Name
			}
			if !liveElo && prof.Elo > 0 {
				elo = prof.Elo
			}
			country = prof.Country
			streak = prof.Streak
			totalGames = prof.TotalGames
			tier = prof.Tier
		}
		if slot.totalGames != nil && *slot.totalGames > totalGames {
			totalGames = *slot.totalGames
		}
		if name == "" {
			name = "匿名攀登者"
		}
		if elo <= 0 {
			elo = 1000
		}
		// ELO 取自选手实时上报时, 段位也要按这份最新 ELO 重算, 不能沿用缓存里旧 ELO 对应的段位
		if tier == nil || liveElo {
			tier = ComputeTier(elo)
		}

		online := isPlayerOnline(slot, now, h.cfg.PlayerOnline)

		players = append(players, PlayerView{
			SteamID:       slot.steamID,
			Name:          name,
			Country:       country,
			Elo:           elo,
			TotalGames:    totalGames,
			Tier:          tier,
			Streak:        streak,
			Progress:      slot.progress,
			Biome:         slot.biome,
			Nadir:         slot.nadir,
			Stamina:       cloneStamina(slot.stamina),
			Inv:           cloneInv(slot.inv),
			Splits:        cloneSplits(slot.splits),
			NadirEntryMs:  slot.nadirEntryMs,
			AffStats:      cloneAffStats(slot.affStats),
			Down:          slot.down,
			Deaths:        slot.deaths,
			PeakMs:        slot.peakMs,
			Authoritative: slot.authoritative,
			Online:        online,
		})
	}

	// 实时按当前有效交手台账与双方最新 ELO 计算, 权重 0 表示本局不结算 ELO, 不能强掰回 1.0
	antiBoost := h.computeAntiBoostLocked(m)
	return MatchView{
		ID:             m.id,
		State:          m.state,
		Format:         m.format,
		Ascent:         m.ascent,
		Route:          m.route,
		Playstyle:      m.playstyle,
		SeedType:       copyIntPtr(m.seedType),
		SegmentWeights: append([]int(nil), m.segmentWeights...),
		Rated:          m.rated,
		AntiBoost:      antiBoost,
		StartedAt:      m.startedAt,
		EndedAt:        m.endedAt,
		EndReason:      m.endReason,
		WinnerID:       m.winnerID,
		Spectators:     activeSpectators,
		UpdatedAt:      m.updatedAt.UnixMilli(),
		Players:        players,
	}
}

// 与 shared/rating-rules.json antiBoost 保持一致
const (
	antiBoostGapThreshold                       = 650
	antiBoostGapWeight                          = 0.5
	antiBoostWindowMs                     int64 = 20 * 60 * 1000
	antiBoostMaxRecentAgainstSameOpponent       = 3
	antiBoostRepeatWeight                       = 0.5
)

func (h *Hub) matchesByIDLocked(matchID string) (*liveMatch, bool) {
	if roomCode, ok := h.roomByID[matchID]; ok {
		m, exists := h.matches[roomCode]
		return m, exists && m.id == matchID
	}
	return nil, false
}

func encounterPairKey(m *liveMatch) string {
	a, b := m.playerOrder[0], m.playerOrder[1]
	if a > b {
		a, b = b, a
	}
	return a + "|" + b
}

// syncEncounterLedgerLocked 只把已正常结束且非作废的计分局写进交手台账 (对齐云端 is_void = 0 AND end_reason != 'void'),
// 未打完退房、TTL 超时清理、平局/换图作废(endReason == "void") 均不占交手次数; 事后改判 void 时同步回滚。
func (h *Hub) syncEncounterLedgerLocked(m *liveMatch, nowMs int64) {
	if m == nil || len(m.playerOrder) < 2 {
		return
	}
	wantRecord := m.rated && m.state == "finished" && m.endReason != "void"
	key := encounterPairKey(m)
	changed := false

	if wantRecord {
		atMs := m.endedAt
		if atMs <= 0 {
			atMs = nowMs
		}
		if m.recordedEncounter && m.encounterAtMs == atMs {
			return
		}
		byID := h.encounters[key]
		if byID == nil {
			byID = make(map[string]int64)
			h.encounters[key] = byID
		}
		byID[m.id] = atMs
		m.recordedEncounter = true
		m.encounterAtMs = atMs
		changed = true
	} else if m.recordedEncounter {
		if byID := h.encounters[key]; byID != nil {
			delete(byID, m.id)
			if len(byID) == 0 {
				delete(h.encounters, key)
			}
		}
		m.recordedEncounter = false
		m.encounterAtMs = 0
		changed = true
	}

	if changed {
		// 其它正在进行或刚结束的对局预估权重可能因此变化, 立即标记重推
		for _, other := range h.matches {
			if other.id != m.id && other.published {
				h.dirtyUpsert[other.id] = struct{}{}
			}
		}
	}
}

// computeAntiBoostLocked 只读计算防刷分权重, 与云端 evaluateAntiBoostWeight / countRecentEncounters 完全同口径:
// 窗口 [T_start - windowMinutes, T_start] 内非作废已结算交手次数 (不含本局自身), 判定顺序:
// 非计分/自战(0) -> 频次上限(>=3 为 0) -> 分差(>650 为 0.5) -> 第3局衰减(==2 为 0.5) -> 1.0
func (h *Hub) computeAntiBoostLocked(m *liveMatch) float64 {
	if m == nil || len(m.playerOrder) < 2 {
		return 1.0
	}
	if !m.rated {
		return 0.0
	}
	a, b := m.playerOrder[0], m.playerOrder[1]
	if a == b {
		return 0.0
	}

	refAt := m.startedAt
	if refAt <= 0 {
		refAt = m.updatedAt.UnixMilli()
		if refAt <= 0 {
			refAt = time.Now().UnixMilli()
		}
	}
	cutoff := refAt - antiBoostWindowMs
	recent := 0
	if byID := h.encounters[encounterPairKey(m)]; byID != nil {
		for matchID, ts := range byID {
			if matchID == m.id {
				continue
			}
			if ts >= cutoff && ts <= refAt {
				recent++
			}
		}
	}

	eloA, eloB := slotElo(m.players[a]), slotElo(m.players[b])
	gap := eloA - eloB
	if gap < 0 {
		gap = -gap
	}
	if recent >= antiBoostMaxRecentAgainstSameOpponent {
		return 0.0
	}
	if gap > antiBoostGapThreshold {
		return antiBoostGapWeight
	}
	if recent == 2 {
		return antiBoostRepeatWeight
	}
	return 1.0
}

func slotElo(slot *playerSlot) int {
	if slot == nil {
		return 1000
	}
	if slot.fallbackElo > 0 {
		return slot.fallbackElo
	}
	return 1000
}

func (h *Hub) buildSnapshotLocked(now time.Time) SnapshotEvent {
	list := make([]MatchView, 0, len(h.matches))
	for _, m := range h.matches {
		if !m.published {
			continue
		}
		list = append(list, h.buildMatchViewLocked(m, now))
	}
	sortMatches(list)
	return SnapshotEvent{
		Version:   1,
		ServerNow: now.UnixMilli(),
		Matches:   list,
	}
}

func sortMatches(list []MatchView) {
	sort.Slice(list, func(i, j int) bool {
		// 进行中的局排在刚刚结束的局前面；同状态按最高 ELO 降序（高分局优先展示），再按开赛时间
		fi := list[i].State == "finished"
		fj := list[j].State == "finished"
		if fi != fj {
			return !fi
		}
		ei := maxPlayerElo(list[i].Players)
		ej := maxPlayerElo(list[j].Players)
		if ei != ej {
			return ei > ej
		}
		if list[i].StartedAt != list[j].StartedAt {
			return list[i].StartedAt > list[j].StartedAt
		}
		return list[i].ID < list[j].ID
	})
}

func maxPlayerElo(players []PlayerView) int {
	best := 0
	for _, p := range players {
		if p.Elo > best {
			best = p.Elo
		}
	}
	return best
}

func (h *Hub) notifyFlush() {
	select {
	case h.flushSignal <- struct{}{}:
	default:
	}
}

func (h *Hub) runLoop() {
	defer close(h.loopFinished)

	sweepTicker := time.NewTicker(5 * time.Second)
	defer sweepTicker.Stop()

	var flushTimer *time.Timer
	var flushCh <-chan time.Time

	for {
		select {
		case <-h.stopLoop:
			if flushTimer != nil {
				flushTimer.Stop()
			}
			return

		case <-h.flushSignal:
			if flushTimer == nil {
				interval := h.cfg.CoalesceWindow
				if h.traffic != nil {
					interval = h.traffic.LiveCoalesceInterval(interval)
				}
				flushTimer = time.NewTimer(interval)
				flushCh = flushTimer.C
			}

		case <-flushCh:
			flushTimer = nil
			flushCh = nil
			h.flushDirty()

		case <-sweepTicker.C:
			h.mu.Lock()
			removed := h.sweepExpiredLocked(h.nowFn())
			h.mu.Unlock()
			if removed {
				h.flushDirty()
			}
		}
	}
}

func (h *Hub) sweepExpiredLocked(now time.Time) bool {
	changed := false
	// 清理早已滚出任何有效统计窗口的旧交手记录 (保留 2 倍窗口冗余, 不误删当前窗口), 避免 map 无限增长
	if len(h.encounters) > 0 {
		cutoff := now.UnixMilli() - 2*antiBoostWindowMs
		for k, byID := range h.encounters {
			for id, ts := range byID {
				if ts < cutoff {
					delete(byID, id)
					// 若对应卡片仍在内存中, 同步复位其入账标记, 防止后续状态刷新把过期记录写回
					if m, ok := h.matchesByIDLocked(id); ok && m.encounterAtMs == ts {
						m.recordedEncounter = false
						m.encounterAtMs = 0
					}
				}
			}
			if len(byID) == 0 {
				delete(h.encounters, k)
			}
		}
	}
	for _, m := range h.matches {
		if m.state == "finished" {
			endTime := m.updatedAt
			if m.endedAt > 0 {
				endTime = time.UnixMilli(m.endedAt)
			}
			if now.Sub(endTime) > h.cfg.FinishedLinger {
				h.removeMatchLocked(m)
				changed = true
				continue
			}
		} else if now.Sub(m.updatedAt) > h.cfg.ActiveTTL {
			h.removeMatchLocked(m)
			changed = true
			continue
		}

		// 保留对局在写锁下清理过期观战者，并检测玩家在线状态超时；
		// 仅触发 upsert 通知观众，绝不刷新 m.updatedAt 以免延长对局留存时间
		presenceChanged := false
		for sid, ts := range m.spectators {
			if now.Sub(ts) > h.cfg.SpectatorTTL {
				delete(m.spectators, sid)
				presenceChanged = true
			}
		}
		for _, pl := range m.players {
			if pl.lastKnownOnline && !isPlayerOnline(pl, now, h.cfg.PlayerOnline) {
				pl.lastKnownOnline = false
				presenceChanged = true
			}
		}
		if presenceChanged && m.published {
			h.dirtyUpsert[m.id] = struct{}{}
			changed = true
		}
	}
	return changed
}

func (h *Hub) flushDirty() {
	now := h.nowFn()

	h.mu.Lock()
	if h.closed || (len(h.dirtyUpsert) == 0 && len(h.dirtyRemove) == 0) {
		h.mu.Unlock()
		return
	}

	compact := h.traffic != nil && h.traffic.CompactSSEPayload()
	var upserts []MatchView
	if len(h.dirtyUpsert) > 0 {
		upserts = make([]MatchView, 0, len(h.dirtyUpsert))
		for id := range h.dirtyUpsert {
			if code, ok := h.roomByID[id]; ok {
				if m, ok2 := h.matches[code]; ok2 && m.published {
					view := h.buildMatchViewLocked(m, now)
					if compact {
						// 节能模式: 卡片上常规进度条已够用, 不随每次 upsert 重复推全量锚点权重数组
						// 首屏 snapshot 与展开曲线接口仍带完整字段, 网页功能不受影响
						view.SegmentWeights = nil
					}
					upserts = append(upserts, view)
				}
			}
		}
		clear(h.dirtyUpsert)
	}

	var removes []string
	if len(h.dirtyRemove) > 0 {
		removes = make([]string, 0, len(h.dirtyRemove))
		for id := range h.dirtyRemove {
			removes = append(removes, id)
		}
		clear(h.dirtyRemove)
	}

	subs := make([]*Subscriber, 0, len(h.subs))
	for _, sub := range h.subs {
		subs = append(subs, sub)
	}
	h.mu.Unlock()

	if len(subs) == 0 {
		return
	}

	if len(upserts) > 0 {
		sortMatches(upserts)
		if raw, err := json.Marshal(UpsertEvent{
			ServerNow: now.UnixMilli(),
			Matches:   upserts,
		}); err == nil {
			h.fanout(subs, sseMessage{event: "upsert", data: raw})
		}
	}

	if len(removes) > 0 {
		sort.Strings(removes)
		if raw, err := json.Marshal(RemoveEvent{
			ServerNow: now.UnixMilli(),
			IDs:       removes,
		}); err == nil {
			h.fanout(subs, sseMessage{event: "remove", data: raw})
		}
	}
}

func (h *Hub) fanout(subs []*Subscriber, msg sseMessage) {
	for _, sub := range subs {
		select {
		case <-sub.done:
			continue
		default:
		}
		select {
		case <-sub.done:
		case sub.ch <- msg:
		default:
			// 队列已满说明下游过慢：结束该订阅让前端重连并拉取最新全量快照，避免静默丢失 remove/upsert
			sub.closeDone()
		}
	}
}

func stateRank(s string) int {
	switch s {
	case "loading":
		return 1
	case "countdown":
		return 2
	case "running":
		return 3
	case "finishing":
		return 4
	case "finished":
		return 5
	default:
		return 0
	}
}

func advanceMatchState(current, incoming string, players map[string]*playerSlot) string {
	next := current
	if stateRank(incoming) > stateRank(next) {
		next = incoming
	}
	if next == "running" {
		for _, pl := range players {
			if pl.peakMs > 0 {
				next = "finishing"
				break
			}
		}
	}
	return next
}

func inferWinner(players map[string]*playerSlot) string {
	var bestID string
	var bestMs int64
	for _, pl := range players {
		if pl.peakMs > 0 && (bestMs == 0 || pl.peakMs < bestMs) {
			bestMs = pl.peakMs
			bestID = pl.steamID
		}
	}
	if bestID != "" {
		return bestID
	}
	// 无登顶用时时，如果一方死亡而另一方存活，判存活方
	var alive []string
	hasDead := false
	for _, pl := range players {
		if pl.deaths > 0 {
			hasDead = true
		} else {
			alive = append(alive, pl.steamID)
		}
	}
	if hasDead && len(alive) == 1 {
		return alive[0]
	}
	return ""
}

// updatePlayerAffStats 更新单名选手本局累计异常值与昏迷/死亡次数:
//   - 客户端直接上报 incoming 时按各项取单调最大值合并 (高精度高频采集)
//   - 旧版客户端未上报 incoming 时, 根据 stamina.Aff 正增量与 down 边沿跳变在服务端自动累加兜底
func updatePlayerAffStats(slot *playerSlot, incoming *AffStatsPayload, stamina *StaminaPayload, prevDown, curDown bool, curDeaths int) {
	if slot == nil {
		return
	}
	if slot.affStats == nil {
		slot.affStats = &AffStatsPayload{}
	}
	st := slot.affStats
	if curDeaths > st.Deaths {
		st.Deaths = clampInt(curDeaths, 0, 999)
	}
	if curDown && !prevDown {
		st.Downs = clampInt(st.Downs+1, 0, 999)
	}

	if incoming != nil {
		if incoming.Downs > st.Downs {
			st.Downs = clampInt(incoming.Downs, 0, 999)
		}
		if incoming.Deaths > st.Deaths {
			st.Deaths = clampInt(incoming.Deaths, 0, 999)
		}
		if len(incoming.Aff) > 0 {
			if st.Aff == nil {
				st.Aff = make(map[string]int, len(incoming.Aff))
			}
			for k, v := range incoming.Aff {
				if k == "wt" {
					continue
				}
				if v > st.Aff[k] {
					st.Aff[k] = clampInt(v, 0, 99999)
				}
			}
		}
		// 同步刷新最新瞬时快照, 防止后续如果退回无 incoming 包时重复累加
		if stamina != nil {
			syncAffSnapshot(slot, stamina.Aff)
		}
		return
	}

	if stamina == nil {
		return
	}
	curMap := stamina.Aff
	if slot.lastAffSnapshot == nil {
		slot.lastAffSnapshot = make(map[string]int, len(curMap))
	}
	for k, cur := range curMap {
		if k == "wt" {
			continue
		}
		prev := slot.lastAffSnapshot[k]
		if cur > prev {
			if st.Aff == nil {
				st.Aff = make(map[string]int, len(curMap))
			}
			st.Aff[k] = clampInt(st.Aff[k]+(cur-prev), 0, 99999)
		}
	}
	syncAffSnapshot(slot, curMap)
}

func syncAffSnapshot(slot *playerSlot, curMap map[string]int) {
	if slot.lastAffSnapshot == nil {
		slot.lastAffSnapshot = make(map[string]int, len(curMap))
	} else {
		clear(slot.lastAffSnapshot)
	}
	for k, v := range curMap {
		slot.lastAffSnapshot[k] = v
	}
}

func buildHintStamina(staminaPct, healthPct int) *StaminaPayload {
	st := &StaminaPayload{
		Main: clampInt(staminaPct, 0, 100),
	}
	if healthPct > 0 && healthPct < 100 {
		inj := clampInt(100-healthPct, 0, 100)
		if inj > 0 {
			st.Aff = map[string]int{"inj": inj}
		}
	}
	return st
}

func mergeSplits(existing, incoming []SplitPoint) []SplitPoint {
	if len(existing) == 0 {
		return cloneSplits(incoming)
	}
	byKey := make(map[string]int, len(existing)+len(incoming))
	out := make([]SplitPoint, 0, len(existing)+len(incoming))
	for _, s := range existing {
		byKey[s.Key] = len(out)
		out = append(out, s)
	}
	for _, s := range incoming {
		if idx, ok := byKey[s.Key]; ok {
			// 非估算值可覆盖估算值; 真实篝火记录可升级覆盖非篝火兜底记录, 并补 ne 字段
			if out[idx].Estimated && !s.Estimated {
				out[idx] = s
			} else if out[idx].NoCampfire && !s.NoCampfire {
				out[idx] = s
			} else if out[idx].NadirEntryMs == 0 && s.NadirEntryMs > 0 {
				out[idx].NadirEntryMs = s.NadirEntryMs
			}
			continue
		}
		if len(out) >= MaxSplits {
			break
		}
		byKey[s.Key] = len(out)
		out = append(out, s)
	}
	// 按累计用时排序: 实时上报到达顺序可能乱序 (例如 NADIR 后补主山段)
	sort.SliceStable(out, func(i, j int) bool { return out[i].ElapsedMs < out[j].ElapsedMs })
	return out
}

// WaitContext 在测试或关闭前可供调用方感知结束。
func (h *Hub) WaitContext(ctx context.Context) error {
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-h.loopFinished:
		return nil
	}
}
