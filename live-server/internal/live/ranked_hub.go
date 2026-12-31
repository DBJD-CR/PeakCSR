package live

import (
	"crypto/rand"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"sort"
	"strings"
	"sync"
	"time"
)

const (
	rankedFinishedLinger    = 20 * time.Second
	rankedDoneDelay         = 3 * time.Second
	rankedCountdownDelay    = 10 * time.Second
	rankedLoadingForceStart = 45 * time.Second
	rankedLobbyIdleTTL      = 10 * time.Minute
	// 选手超过 2 分钟无任何 HTTP/WS 活跃且没有在线 WS 连接, 视为已离线离场并回收
	rankedRunnerStaleTTL = 2 * time.Minute
	// 任何房间硬存活上限 4 小时, 杜绝永久残留
	rankedRoomMaxAge = 4 * time.Hour
	// 计分房 running 只剩不足 2 名选手时的自动收房宽限
	rankedSoloRunningGrace = 60 * time.Second
	// removed 墓碑仅用于区分"重进"与"首次加入", 不应无限累积在内存中
	rankedRemovedTombTTL = 10 * time.Minute
	rankedInviteAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
	rankedInviteLen      = 6
	// 结算核验归档保留时长: 房间关闭后仍可供 Cloudflare 回查房态
	rankedArchiveTTL = 30 * time.Minute
)

var (
	errRoomNotFound    = errors.New("race not found")
	errPcsrRoomOnly    = errors.New("pcsr magic autoEndMs required")
	errRaceNotJoinable = errors.New("race not joinable")
	errRaceFull        = errors.New("race full")
	errOnlyHost        = errors.New("only host can perform this action")
	errBanned          = errors.New("banned from this race")
	errVersionMismatch = errors.New("version mismatch")
	errMapSetMismatch  = errors.New("mapSetHash mismatch")
	errNotFound        = errors.New("not found")
	errSpectatorsOff   = errors.New("spectating not allowed")
	errAlreadyRacing   = errors.New("you are racing in it")
	errRaceOver        = errors.New("race is over")
	errNeedOpponent    = errors.New("need at least two players to start")
)

// rankedError 携带 RANKED 客户端可识别的错误码 (run.err.*) 与附加字段。
type rankedError struct {
	base  error
	code  string
	extra map[string]any
}

func (e *rankedError) Error() string { return e.base.Error() }
func (e *rankedError) Unwrap() error { return e.base }

func newRankedError(base error, code string, extra map[string]any) error {
	return &rankedError{base: base, code: code, extra: extra}
}

// rankedFieldBytes 与 RankedPeak.Live.LiveFrame.FieldBytes 一一对应 (bit 0..13)
var rankedFieldBytes = [14]int{4, 2, 12, 11, 2, 15, 2, 6, 10, 1, 1, 1, 7, 74}

// rankedKeepMask 保留 PCSR 判定必需的字段:
// TimeMs(0), Progress(1), Vitals(4), Status(5), Item(6), Belt(7), Pack(8), State(9), Rank(10), Flags(11)
// 裁掉 Position(2), Anim(3), Look(12), Pose(13) —— 这四个字段只在观战者/幽灵渲染时需要。
const rankedKeepMask = 0x0FF3

var rankedStateCodes = [7]string{"joined", "loading", "race_ready", "running", "finished", "dnf", "disconnected"}

type rankedParticipant struct {
	steamID      string
	name         string
	state        string
	finishReason string
	role         string
	removed      bool
	rank         *int
	totalMs      *int64
	deaths       int
	progress     float64
	stamina      *float64
	extraStamina *float64
	handItem     *int
	topStatus    *int
	belt         []int
	backpackType *int
	backpackSlot *int
	pack         []int
	slot         int
	lastSeen     time.Time
	removedAt    time.Time
	// 最近一次收到该参与者的各字段原始字节: 用于中途加入的观战者立即补发完整帧
	lastFields [14][]byte
}

func copyIntPtr(v *int) *int {
	if v == nil {
		return nil
	}
	out := *v
	return &out
}

func copyInt64Ptr(v *int64) *int64 {
	if v == nil {
		return nil
	}
	out := *v
	return &out
}

func (p *rankedParticipant) toJSON() rankedParticipantJSON {
	out := rankedParticipantJSON{
		SteamID:       p.steamID,
		PlayerName:    p.name,
		State:         p.state,
		FinishReason:  p.finishReason,
		Role:          p.role,
		Removed:       p.removed,
		Rank:          copyIntPtr(p.rank),
		TotalMs:       copyInt64Ptr(p.totalMs),
		Deaths:        p.deaths,
		Progress:      p.progress,
		Stamina:       p.stamina,
		ExtraStamina:  p.extraStamina,
		HandItem:      copyIntPtr(p.handItem),
		TopStatus:     copyIntPtr(p.topStatus),
		Belt:          p.belt,
		BackpackType:  copyIntPtr(p.backpackType),
		BackpackSlots: copyIntPtr(p.backpackSlot),
		Pack:          p.pack,
	}
	if !p.lastSeen.IsZero() {
		out.LastSeenAt = p.lastSeen.UnixMilli()
	}
	return out
}

type rankedPlacedItem struct {
	id string
	d  string
}

type wsOutMsg struct {
	text   []byte
	binary []byte
}

type rankedConn struct {
	ws         *wsConn
	room       *rankedRoom
	steamID    string
	name       string
	slot       int
	spectating bool
	send       chan wsOutMsg
	closed     chan struct{}
	closeOnce  sync.Once
}

func (c *rankedConn) close() {
	c.closeWithReason("server_close")
}

func (c *rankedConn) closeWithReason(reason string) {
	c.closeOnce.Do(func() {
		close(c.closed)
		_ = c.ws.CloseWithReason(reason)
	})
}

func (c *rankedConn) trySendText(b []byte) {
	if len(b) == 0 {
		return
	}
	select {
	case c.send <- wsOutMsg{text: b}:
	case <-c.closed:
	default:
		go c.closeWithReason("queue_full_slow_consumer")
	}
}

func (c *rankedConn) trySendBinary(b []byte) {
	if len(b) == 0 {
		return
	}
	select {
	case c.send <- wsOutMsg{binary: b}:
	case <-c.closed:
	default:
		go c.closeWithReason("queue_full_slow_consumer")
	}
}

func (c *rankedConn) writeLoop() {
	for {
		select {
		case msg := <-c.send:
			var err error
			if msg.binary != nil {
				err = c.ws.WriteBinary(msg.binary)
			} else {
				err = c.ws.WriteText(string(msg.text))
			}
			if err != nil {
				c.close()
				return
			}
		case <-c.closed:
			return
		}
	}
}

func (c *rankedConn) needsGhostFields() bool {
	if c.spectating {
		return true
	}
	r := c.room
	if r == nil {
		return false
	}
	p := r.participants[c.steamID]
	return p != nil && p.role == "spectator"
}

type rankedRoom struct {
	code              string
	hostSteamID       string
	hostToken         string
	mode              string
	seed              int
	levelIndex        int
	ascent            int
	route             int
	maxPlayers        int
	autoStart         bool
	ghostsVisible     bool
	secretSeed        bool
	spectatorsAllowed bool
	autoEndMs         int
	voiceChat         bool
	voiceRegion       string
	reviveDead        bool
	customRules       json.RawMessage
	customRuleCount   int
	gameVersion       string
	mapSetHash        string
	isPublic          bool
	status            string
	startAt           *int64
	endAt             *int64
	loadingSince      time.Time
	doneAt            time.Time
	finishedAt        time.Time
	createdAt         time.Time
	updatedAt         time.Time
	participants      map[string]*rankedParticipant
	order             []string
	banned            map[string]struct{}
	bannedOrder       []string
	conns             map[string]*rankedConn
	nextSlot          int
	looks             map[int]string
	placed            map[int]map[string]rankedPlacedItem
	worldState        map[int]*worldSlotBucket
	lastWorldResyncAt time.Time
	closed            bool
}

func (r *rankedRoom) putParticipantLocked(p *rankedParticipant) {
	if _, exists := r.participants[p.steamID]; !exists {
		r.order = append(r.order, p.steamID)
	}
	r.participants[p.steamID] = p
}

func (r *rankedRoom) runnerList() []*rankedParticipant {
	out := make([]*rankedParticipant, 0, len(r.order))
	for _, sid := range r.order {
		p := r.participants[sid]
		if p == nil || p.removed || p.role == "spectator" {
			continue
		}
		out = append(out, p)
	}
	return out
}

func (r *rankedRoom) markRemovedLocked(p *rankedParticipant, now time.Time) {
	if p == nil || p.removed {
		return
	}
	p.removed = true
	p.removedAt = now
	p.lastFields = [14][]byte{}
	delete(r.looks, p.slot)
	delete(r.placed, p.slot)
	if _, hadWorld := r.worldState[p.slot]; hadWorld {
		delete(r.worldState, p.slot)
		broadcastWorldToSpectatorsCore(r, makeWorldDownFrame(worldMsgClear, p.slot, nil), "")
	}
	if c := r.conns[p.steamID]; c != nil {
		delete(r.conns, p.steamID)
		// 给 writeLoop 留一点时间把已入队的 kicked 帧发出去再断连
		go func(conn *rankedConn) {
			time.Sleep(300 * time.Millisecond)
			conn.closeWithReason("participant_removed_leave_or_kick")
		}(c)
	}
}

// pruneTombstonesLocked 清理过期的离房墓碑 (只进不出会撑大内存和参与人数上限)
func (r *rankedRoom) pruneTombstonesLocked(now time.Time) {
	if len(r.order) == len(r.participants) {
		// 快速路径: 多数房间没有墓碑
		hasRemoved := false
		for _, p := range r.participants {
			if p != nil && p.removed {
				hasRemoved = true
				break
			}
		}
		if !hasRemoved {
			return
		}
	}
	kept := make([]string, 0, len(r.order))
	for _, sid := range r.order {
		p := r.participants[sid]
		if p == nil {
			continue
		}
		if p.removed && (p.removedAt.IsZero() || now.Sub(p.removedAt) >= rankedRemovedTombTTL) {
			delete(r.participants, sid)
			continue
		}
		kept = append(kept, sid)
	}
	r.order = kept
}

func (r *rankedRoom) spectatorCount() int {
	n := 0
	for _, p := range r.participants {
		if p != nil && !p.removed && p.role == "spectator" {
			n++
		}
	}
	return n
}

// hasSpectatorsLocked 判断房间当前是否有人在看:
// 显式观战角色, 或已完赛后点了观战键的参赛者连接。
func (r *rankedRoom) hasSpectatorsLocked() bool {
	if r.spectatorCount() > 0 {
		return true
	}
	for _, c := range r.conns {
		if c != nil && c.spectating {
			return true
		}
	}
	return false
}

func (r *rankedRoom) allRunnersDone() bool {
	runners := r.runnerList()
	if len(runners) == 0 {
		return false
	}
	for _, p := range runners {
		if p.state != "finished" && p.state != "dnf" {
			return false
		}
	}
	return true
}

func (r *rankedRoom) isBanned(steamID string) bool {
	if r.banned == nil {
		return false
	}
	_, ok := r.banned[steamID]
	return ok
}

func (r *rankedRoom) addBanLocked(steamID string) {
	if r.banned == nil {
		r.banned = make(map[string]struct{})
	}
	if _, ok := r.banned[steamID]; !ok {
		r.banned[steamID] = struct{}{}
		r.bannedOrder = append(r.bannedOrder, steamID)
	}
}

func (r *rankedRoom) snapshotLocked(now time.Time, requester string) rankedSnapshot {
	return r.buildSnapshotLocked(now, requester, false)
}

func (r *rankedRoom) buildSnapshotLocked(now time.Time, requester string, includeRemoved bool) rankedSnapshot {
	race := rankedRaceJSON{
		InviteCode:        r.code,
		HostSteamID:       r.hostSteamID,
		Mode:              r.mode,
		Seed:              r.seed,
		LevelIndex:        r.levelIndex,
		Ascent:            r.ascent,
		Route:             r.route,
		MaxPlayers:        r.maxPlayers,
		AutoStart:         r.autoStart,
		GhostsVisible:     r.ghostsVisible,
		SpectatorsAllowed: r.spectatorsAllowed,
		SecretSeed:        r.secretSeed,
		Status:            r.status,
		StartAt:           copyInt64Ptr(r.startAt),
		AutoEndMs:         r.autoEndMs,
		EndAt:             copyInt64Ptr(r.endAt),
		CustomRules:       r.customRules,
		VoiceChat:         r.voiceChat,
		ReviveDead:        r.reviveDead,
		IsPublic:          r.isPublic,
		HasSpectators:     r.hasSpectatorsLocked(),
	}
	if r.voiceRegion != "" {
		race.VoiceRegion = r.voiceRegion
	}
	// 只下发当前在房成员: RANKED 原版 HUD / RunnerCount 不过滤 removed
	parts := make([]rankedParticipantJSON, 0, len(r.participants))
	for _, sid := range r.order {
		p := r.participants[sid]
		if p == nil || (p.removed && !includeRemoved) {
			continue
		}
		parts = append(parts, p.toJSON())
	}
	snap := rankedSnapshot{
		ServerNow:    now.UnixMilli(),
		Race:         race,
		Participants: parts,
	}
	if r.hostToken != "" && requester != "" && requester == r.hostSteamID {
		snap.HostToken = r.hostToken
	}
	return snap
}

func (r *rankedRoom) marshalSnapshotLocked(now time.Time, requester string) ([]byte, error) {
	return json.Marshal(r.snapshotLocked(now, requester))
}

func (r *rankedRoom) slotsLocked() []rankedSlotJSON {
	conns := make([]*rankedConn, 0, len(r.conns))
	for _, c := range r.conns {
		conns = append(conns, c)
	}
	sort.Slice(conns, func(i, j int) bool { return conns[i].slot < conns[j].slot })
	slots := make([]rankedSlotJSON, 0, len(conns))
	for _, c := range conns {
		slots = append(slots, rankedSlotJSON{Slot: c.slot, Name: c.name, SteamID: c.steamID})
	}
	return slots
}

func (r *rankedRoom) looksLocked(slots []rankedSlotJSON) []rankedLookJSON {
	out := make([]rankedLookJSON, 0, len(slots))
	for _, s := range slots {
		if d, ok := r.looks[s.Slot]; ok && d != "" {
			out = append(out, rankedLookJSON{Slot: s.Slot, D: d})
		}
	}
	return out
}

func (r *rankedRoom) placedLocked(slots []rankedSlotJSON) []rankedPlacedJSON {
	out := make([]rankedPlacedJSON, 0)
	for _, s := range slots {
		items := r.placed[s.Slot]
		if len(items) == 0 {
			continue
		}
		ids := make([]string, 0, len(items))
		for id := range items {
			ids = append(ids, id)
		}
		sort.Strings(ids)
		for _, id := range ids {
			out = append(out, rankedPlacedJSON{Slot: s.Slot, ID: id, D: items[id].d})
		}
	}
	return out
}

func (r *rankedRoom) broadcastTextLocked(b []byte, skipSteamID string) {
	if len(b) == 0 {
		return
	}
	for sid, c := range r.conns {
		if skipSteamID != "" && sid == skipSteamID {
			continue
		}
		c.trySendText(b)
	}
}

func (r *rankedRoom) broadcastBinaryLocked(b []byte, skipSteamID string) {
	if len(b) == 0 {
		return
	}
	for sid, c := range r.conns {
		if sid == skipSteamID {
			continue
		}
		c.trySendBinary(b)
	}
}

// connIsSpectatorLocked 判断某条连接当前是否属于观战者:
// 纯观战角色 (role == spectator), 或完赛后按观战键切到观战态的人。
func (r *rankedRoom) connIsSpectatorLocked(c *rankedConn) bool {
	if c == nil {
		return false
	}
	if c.spectating {
		return true
	}
	if p := r.participants[c.steamID]; p != nil && p.role == "spectator" {
		return true
	}
	return false
}

// broadcastChatLocked 按发送者身份路由聊天:
// 观战者发言只发给观战者 (选手不可见); 选手发言发给全部 (含观战者)。
func (r *rankedRoom) broadcastChatLocked(b []byte, fromSpectator bool) {
	if len(b) == 0 {
		return
	}
	for _, c := range r.conns {
		if fromSpectator && !r.connIsSpectatorLocked(c) {
			continue
		}
		c.trySendText(b)
	}
}

// displayNameFor 取系统播报展示名: 优先档案缓存里的 PCSR 昵称, 回退房间里上报的 Steam 名
func (h *RankedHub) displayNameFor(steamID, fallback string, now time.Time) string {
	if h.profiles != nil {
		if prof := h.profiles.Lookup(steamID, now); prof != nil && prof.Name != "" {
			return prof.Name
		}
	}
	return fallback
}

// broadcastSysLocked 下发 RANKED 原生系统播报 (join / leave / spectate)。
// role 非空时附带 "role" 字段 (例如观战者离开: k="leave", role="spectator"):
//   - 原版客户端只认 k=="leave", 会显示为普通离场, 绝不会因未知 k 误显示成"加入了";
//   - PCSR 客户端识别 role=="spectator" 渲染成"离开了观战席", 与加入观战席文案对称。
func (r *rankedRoom) broadcastSysLocked(name, kind, skipSteamID string, role ...string) {
	display := sanitizeDisplayName(name)
	if display == "" {
		display = "?"
	}
	payload := map[string]any{"t": "sys", "name": display, "k": kind}
	if len(role) > 0 && role[0] != "" {
		payload["role"] = role[0]
	}
	b, err := json.Marshal(payload)
	if err != nil {
		return
	}
	for sid, c := range r.conns {
		if skipSteamID != "" && sid == skipSteamID {
			continue
		}
		c.trySendText(b)
	}
}

func sysLeaveKindAndRole(p *rankedParticipant) (string, string) {
	if p != nil && p.role == "spectator" {
		return "leave", "spectator"
	}
	return "leave", ""
}

// RankedHub 维护 RANKED 兼容的房间状态机与实时 WebSocket 连接。
type rankedHubArchive struct {
	snap       rankedSnapshot
	archivedAt time.Time
}

type RankedHub struct {
	mu       sync.Mutex
	rooms    map[string]*rankedRoom
	archived map[string]*rankedHubArchive
	profiles *ProfileCache
	traffic  *TrafficGuard
	nowFn    func() time.Time
	stop     chan struct{}
	done     chan struct{}
	closed   bool
}

// SetProfileCache 注入玩家档案缓存: 大厅列表用其中的昵称优先展示名。
func (h *RankedHub) SetProfileCache(cache *ProfileCache) {
	h.mu.Lock()
	h.profiles = cache
	h.mu.Unlock()
}

func NewRankedHub() *RankedHub {
	h := &RankedHub{
		rooms:    make(map[string]*rankedRoom, 32),
		archived: make(map[string]*rankedHubArchive, 64),
		nowFn:    time.Now,
		stop:     make(chan struct{}),
		done:     make(chan struct{}),
	}
	go h.runLoop()
	return h
}

func (h *RankedHub) Close() {
	h.mu.Lock()
	if h.closed {
		h.mu.Unlock()
		return
	}
	h.closed = true
	close(h.stop)
	rooms := make([]*rankedRoom, 0, len(h.rooms))
	for _, r := range h.rooms {
		rooms = append(rooms, r)
	}
	h.mu.Unlock()
	for _, r := range rooms {
		h.removeRoom(r)
	}
	<-h.done
}

func (h *RankedHub) runLoop() {
	defer close(h.done)
	ticker := time.NewTicker(500 * time.Millisecond)
	defer ticker.Stop()
	for {
		select {
		case <-h.stop:
			return
		case <-ticker.C:
			h.mu.Lock()
			now := h.nowFn()
			for _, r := range h.rooms {
				r.pruneWorldStateLocked(now)
				h.advanceRoomLocked(r, now)
			}
			for code, a := range h.archived {
				if a == nil || now.Sub(a.archivedAt) >= rankedArchiveTTL {
					delete(h.archived, code)
				}
			}
			h.mu.Unlock()
		}
	}
}

func (h *RankedHub) removeRoom(r *rankedRoom) {
	if r == nil {
		return
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	h.removeRoomLocked(r)
}

func (h *RankedHub) removeRoomLocked(r *rankedRoom) {
	if r == nil || r.closed {
		return
	}
	// 归档含墓碑快照: 客户端在离房后 404 属正常流程, 但结算核验仍可在 30 分钟内回查对手是否离场
	archiveSnap := r.buildSnapshotLocked(h.nowFn(), "", true)
	h.archived[r.code] = &rankedHubArchive{snap: archiveSnap, archivedAt: h.nowFn()}
	r.closed = true
	if h.rooms[r.code] == r {
		delete(h.rooms, r.code)
	}
	conns := make([]*rankedConn, 0, len(r.conns))
	for _, c := range r.conns {
		conns = append(conns, c)
	}
	r.conns = make(map[string]*rankedConn)
	for _, c := range conns {
		go c.closeWithReason("room_removed_or_hub_closed")
	}
}

func (h *RankedHub) finishRoomLocked(r *rankedRoom, now time.Time) {
	if r == nil || r.closed || r.status == "finished" {
		return
	}
	r.status = "finished"
	r.finishedAt = now
	if r.endAt == nil {
		ae := effectiveAutoEndMs(r.autoEndMs)
		if ae <= 0 {
			ae = rankedDefaultAutoEndMs
		}
		t := now.Add(time.Duration(ae) * time.Millisecond).UnixMilli()
		r.endAt = &t
	}
	for _, p := range r.runnerList() {
		if p.state != "finished" && p.state != "dnf" {
			p.state = "dnf"
			p.finishReason = "timeout"
		}
	}
	r.updatedAt = now
	h.broadcastStateLocked(r, now)
}

func (h *RankedHub) advanceRoomLocked(r *rankedRoom, now time.Time) {
	if r == nil || r.closed {
		return
	}
	if now.Sub(r.createdAt) > rankedRoomMaxAge {
		h.removeRoomLocked(r)
		return
	}
	switch r.status {
	case "lobby":
		r.pruneTombstonesLocked(now)
		if len(r.runnerList()) == 0 {
			h.removeRoomLocked(r)
			return
		}
		if len(r.conns) == 0 && now.Sub(r.updatedAt) > rankedLobbyIdleTTL {
			h.removeRoomLocked(r)
			return
		}
	case "loading":
		// 长时间卡在 loading 且无活跃连接时回收, 防止断线客户端把房永久挂在列表
		if len(r.conns) == 0 && now.Sub(r.updatedAt) > rankedSoloRunningGrace {
			h.removeRoomLocked(r)
			return
		}
		h.reapStaleRunnersLocked(r, now)
		if r.closed {
			return
		}
		runners := r.runnerList()
		ready := len(runners) > 0
		for _, p := range runners {
			if p.state != "race_ready" {
				ready = false
				break
			}
		}
		if !ready && now.Sub(r.loadingSince) < rankedLoadingForceStart {
			return
		}
		startAt := now.Add(rankedCountdownDelay).UnixMilli()
		r.startAt = &startAt
		r.status = "countdown"
		r.updatedAt = now
		h.broadcastStateLocked(r, now)
	case "countdown":
		if r.startAt == nil || now.UnixMilli() < *r.startAt {
			return
		}
		r.status = "running"
		for _, p := range r.runnerList() {
			if p.state == "joined" || p.state == "race_ready" {
				p.state = "running"
			}
		}
		r.updatedAt = now
		h.broadcastStateLocked(r, now)
	case "running":
		h.reapStaleRunnersLocked(r, now)
		if r.closed {
			return
		}
		if r.endAt != nil && now.UnixMilli() >= *r.endAt {
			h.finishRoomLocked(r, now)
			return
		}
		// 计分排位房 normal running 必须满 2 人; 有人离场/掉线导致只剩 <=1 人时开启 60s 收房宽限,
		// 宽限到期自动 finished 并从大厅列表清理, 不再永久挂着 1 人残局。
		if _, ratedMagic := parsePcsrMagic(r.autoEndMs); ratedMagic && len(r.runnerList()) < 2 {
			if r.endAt == nil {
				t := now.Add(rankedSoloRunningGrace).UnixMilli()
				r.endAt = &t
				r.updatedAt = now
				h.broadcastStateLocked(r, now)
			}
		}
		if r.allRunnersDone() {
			if r.doneAt.IsZero() {
				r.doneAt = now.Add(rankedDoneDelay)
				h.broadcastStateLocked(r, now)
				return
			}
			if !now.Before(r.doneAt) {
				h.finishRoomLocked(r, now)
			}
		}
	case "finished":
		if now.Sub(r.finishedAt) >= rankedFinishedLinger {
			h.removeRoomLocked(r)
			return
		}
	}
	if (r.status == "loading" || r.status == "countdown" || r.status == "running") &&
		len(r.runnerList()) == 0 && len(r.conns) == 0 {
		h.removeRoomLocked(r)
	}
}

// reapStaleRunnersLocked 清理 running/loading 房间里早已无任何连接的死亡心跳选手记录
func (h *RankedHub) reapStaleRunnersLocked(r *rankedRoom, now time.Time) {
	if r == nil || r.closed {
		return
	}
	stale := make([]string, 0)
	for _, p := range r.runnerList() {
		if p == nil || p.role != "player" {
			continue
		}
		if p.state == "finished" || p.state == "dnf" {
			continue
		}
		if now.Sub(p.lastSeen) > rankedRunnerStaleTTL {
			if _, hasConn := r.conns[p.steamID]; !hasConn {
				stale = append(stale, p.steamID)
			}
		}
	}
	for _, sid := range stale {
		h.detachFromRoomLocked(r, sid, now)
		if r.closed {
			return
		}
	}
}

func (h *RankedHub) broadcastStateLocked(r *rankedRoom, now time.Time) {
	snap := r.snapshotLocked(now, "")
	msg := rankedStateMsg{
		T:            "state",
		ServerNow:    snap.ServerNow,
		Race:         snap.Race,
		Participants: snap.Participants,
	}
	if b, err := json.Marshal(msg); err == nil {
		r.broadcastTextLocked(b, "")
	}
}

func (h *RankedHub) broadcastJoinedLocked(r *rankedRoom) {
	slots := r.slotsLocked()
	b, err := json.Marshal(map[string]any{"t": "joined", "slots": slots})
	if err == nil {
		r.broadcastTextLocked(b, "")
	}
}

func (h *RankedHub) broadcastGoneLocked(r *rankedRoom, slot int) {
	slots := r.slotsLocked()
	b, err := json.Marshal(map[string]any{"t": "gone", "slot": slot, "slots": slots})
	if err == nil {
		r.broadcastTextLocked(b, "")
	}
}

func randomHex(n int) (string, error) {
	buf := make([]byte, n)
	if _, err := rand.Read(buf); err != nil {
		return "", err
	}
	return hex.EncodeToString(buf), nil
}

func (h *RankedHub) newCodeLocked() (string, error) {
	buf := make([]byte, rankedInviteLen)
	for attempt := 0; attempt < 32; attempt++ {
		if _, err := rand.Read(buf); err != nil {
			return "", err
		}
		var sb strings.Builder
		sb.Grow(rankedInviteLen)
		for _, b := range buf {
			sb.WriteByte(rankedInviteAlphabet[int(b)%len(rankedInviteAlphabet)])
		}
		code := sb.String()
		if _, exists := h.rooms[code]; !exists {
			return code, nil
		}
	}
	return "", errors.New("failed to allocate invite code")
}

// detachFromRoomLocked 把一名活跃成员从房间中移除, 附带完整清理与广播 (与 Leave 语义一致)
func (h *RankedHub) detachFromRoomLocked(r *rankedRoom, steamID string, now time.Time) {
	if r == nil || r.closed {
		return
	}
	p := r.participants[steamID]
	if p == nil || p.removed {
		return
	}
	isHost := steamID == r.hostSteamID
	r.markRemovedLocked(p, now)
	r.updatedAt = now
	leaveName := h.displayNameFor(p.steamID, p.name, now)

	sysKind, sysRole := sysLeaveKindAndRole(p)
	if len(r.runnerList()) == 0 && p.role != "spectator" {
		// 最后一名选手离开: 先向剩余观战连接播报 leave 再收房 (纯观战者离开不触发收房)
		r.broadcastSysLocked(leaveName, sysKind, steamID, sysRole)
		h.removeRoomLocked(r)
		return
	}
	r.broadcastSysLocked(leaveName, sysKind, steamID, sysRole)
	h.broadcastGoneLocked(r, p.slot)
	if isHost && r.status == "lobby" {
		// 大厅阶段房主离开: 通知剩余玩家房间已收尾以便重新排队
		h.finishRoomLocked(r, now)
		return
	}
	h.broadcastStateLocked(r, now)
}

// leaveOtherRoomsLocked 清理该玩家在其他未结束房间里的所有身份 (参赛选手或观战者)
// excludeCode 非空时跳过该房间 (Join/Spectate 的目标房)
func (h *RankedHub) leaveOtherRoomsLocked(steamID, excludeCode string, now time.Time) {
	codes := make([]string, 0)
	for code, r := range h.rooms {
		if r == nil || r.closed || r.status == "finished" {
			continue
		}
		if excludeCode != "" && code == excludeCode {
			continue
		}
		p := r.participants[steamID]
		if p == nil || p.removed {
			continue
		}
		codes = append(codes, code)
	}
	for _, code := range codes {
		h.detachFromRoomLocked(h.rooms[code], steamID, now)
	}
}

// CreateRoom 创建房间并返回邀请码与含 hostToken 的快照 JSON。
func (h *RankedHub) CreateRoom(req *rankedRequest, now time.Time) (string, []byte, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if !isPcsrMagic(req.AutoEndMs) {
		return "", nil, newRankedError(errPcsrRoomOnly, "pcsr_room_only", nil)
	}
	steamID := strings.TrimSpace(req.SteamID)
	if steamID == "" {
		steamID = strings.TrimSpace(req.HostSteamID)
	}
	if steamID == "" || len(steamID) > 64 {
		return "", nil, errors.New("invalid steamId")
	}
	if len(h.rooms) >= maxRankedRooms {
		for _, r := range h.rooms {
			h.advanceRoomLocked(r, now)
		}
		if len(h.rooms) >= maxRankedRooms {
			return "", nil, errors.New("server busy")
		}
	}
	h.leaveOtherRoomsLocked(steamID, "", now)
	token, err := randomHex(16)
	if err != nil {
		return "", nil, err
	}
	code, err := h.newCodeLocked()
	if err != nil {
		return "", nil, err
	}
	rules, ruleCount := normalizeCustomRules(req.CustomRules)
	isPublic := true
	if req.IsPublic != nil {
		isPublic = *req.IsPublic
	}
	mode := sanitizeShortText(req.Mode, 32)
	if mode == "" {
		mode = "CustomRace"
	}
	r := &rankedRoom{
		code:              code,
		hostSteamID:       steamID,
		hostToken:         token,
		mode:              mode,
		seed:              req.Seed,
		levelIndex:        req.LevelIndex,
		ascent:            clampInt(req.Ascent, -1, 8),
		route:             clampInt(req.Route, 0, 16),
		// PCSR VPS 只托管 1v1 对局房，无论客户端传什么人数上限一律固定为 2 (观战人数不受此限)
		maxPlayers:        2,
		autoStart:         req.AutoStart,
		ghostsVisible:     req.GhostsVisible,
		secretSeed:        req.SecretSeed,
		spectatorsAllowed: req.SpectatorsAllowed,
		autoEndMs:         clampInt(req.AutoEndMs, 0, 600000),
		voiceChat:         req.VoiceChat,
		voiceRegion:       sanitizeShortText(req.VoiceRegion, 16),
		reviveDead:        req.ReviveDead,
		customRules:       rules,
		customRuleCount:   ruleCount,
		gameVersion:       sanitizeShortText(req.GameVersion, 64),
		mapSetHash:        sanitizeShortText(req.MapSetHash, 128),
		isPublic:          isPublic,
		status:            "lobby",
		createdAt:         now,
		updatedAt:         now,
		participants:      make(map[string]*rankedParticipant, 4),
		order:             make([]string, 0, 4),
		banned:            make(map[string]struct{}),
		bannedOrder:       make([]string, 0),
		conns:             make(map[string]*rankedConn, 4),
		nextSlot:          0,
		looks:             make(map[int]string),
		placed:            make(map[int]map[string]rankedPlacedItem),
	}
	for _, id := range req.BannedIDs {
		id = strings.TrimSpace(id)
		if id != "" && len(id) <= 64 {
			r.addBanLocked(id)
		}
	}
	host := &rankedParticipant{
		steamID:  steamID,
		name:     sanitizeDisplayName(req.PlayerName),
		state:    "joined",
		role:     "player",
		slot:     r.nextSlot,
		lastSeen: now,
	}
	r.nextSlot++
	r.putParticipantLocked(host)
	h.rooms[code] = r
	b, err := r.marshalSnapshotLocked(now, steamID)
	return code, b, err
}

// LobbiesJSON 返回当前公开房间列表 (与 RaceService.ParseLobbies 字段对齐)。
// lobby 状态的房间供玩家加入; loading/countdown/running 且允许观战的房间也返回,
// 让 RANKED 原生大厅浏览器把按钮显示为「观战」。finished 等收尾态不列出。
func (h *RankedHub) LobbiesJSON(queryMapSetHash, queryGameVersion string, now time.Time) []byte {
	h.mu.Lock()
	defer h.mu.Unlock()
	entries := make([]rankedLobbyEntry, 0, len(h.rooms))
	for _, r := range h.rooms {
		if r == nil || r.closed || !r.isPublic {
			continue
		}
		if r.status != "lobby" {
			if !r.spectatorsAllowed {
				continue
			}
			if r.status != "loading" && r.status != "countdown" && r.status != "running" {
				continue
			}
		}
		runners := r.runnerList()
		if len(runners) == 0 {
			continue
		}
		// 计分魔数房在非大厅态只剩 <=1 名选手时属于残局(无法再加入也无法计分), 不再向大厅暴露「观战」入口
		if r.status != "lobby" && len(runners) < 2 {
			if _, ratedMagic := parsePcsrMagic(r.autoEndMs); ratedMagic {
				continue
			}
		}
		compatible := true
		if r.mapSetHash != "" && queryMapSetHash != "" && !strings.EqualFold(r.mapSetHash, queryMapSetHash) {
			compatible = false
		}
		// 仅当查询方携带 gameVersion 时做比对: 不传该参数的旧客户端保持原有行为
		if r.gameVersion != "" && queryGameVersion != "" && !strings.EqualFold(r.gameVersion, queryGameVersion) {
			compatible = false
		}
		item := rankedLobbyEntry{
			InviteCode:        r.code,
			Status:            r.status,
			Players:           len(runners),
			MaxPlayers:        r.maxPlayers,
			Spectators:        r.spectatorCount(),
			SpectatorsAllowed: r.spectatorsAllowed,
			SecretSeed:        r.secretSeed,
			Ascent:            r.ascent,
			Route:             r.route,
			GhostsVisible:     r.ghostsVisible,
			AutoEndMs:         r.autoEndMs,
			VoiceChat:         r.voiceChat,
			ReviveDead:        r.reviveDead,
			CustomRules:       r.customRuleCount,
			GameVersion:       r.gameVersion,
			Compatible:        compatible,
		}
		lvl := r.levelIndex
		item.LevelIndex = &lvl
		// 参与者名单: 优先用档案缓存里的 PCSR 昵称, 回退房间里的 Steam 名。
		for _, p := range runners {
			name := p.name
			if h.profiles != nil {
				if prof := h.profiles.Lookup(p.steamID, now); prof != nil && prof.Name != "" {
					name = prof.Name
				}
			}
			item.Participants = append(item.Participants, rankedLobbyParticipant{
				SteamID: p.steamID,
				Name:    name,
			})
			if p.steamID == r.hostSteamID {
				item.HostName = name
			}
		}
		if item.HostName == "" && len(runners) > 0 {
			item.HostName = runners[0].name
		}
		if r.voiceRegion != "" {
			item.VoiceRegion = r.voiceRegion
		}
		entries = append(entries, item)
	}
	sort.Slice(entries, func(i, j int) bool { return entries[i].InviteCode < entries[j].InviteCode })
	payload := map[string]any{"lobbies": entries, "total": len(entries)}
	b, err := json.Marshal(payload)
	if err != nil {
		return []byte(`{"lobbies":[],"total":0}`)
	}
	return b
}

// SnapshotJSON 返回单房快照; 请求者是房主时附带 hostToken。
func (h *RankedHub) SnapshotJSON(code, requester string, now time.Time) ([]byte, bool) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r, ok := h.rooms[strings.ToUpper(strings.TrimSpace(code))]
	if !ok || r == nil || r.closed {
		return nil, false
	}
	b, err := r.marshalSnapshotLocked(now, requester)
	if err != nil {
		return nil, false
	}
	return b, true
}

// VerifySnapshotJSON 供 Cloudflare 结算交叉核验回查: 返回含墓碑的完整快照 (优先查在途房, 再查归档)。
func (h *RankedHub) VerifySnapshotJSON(code string, now time.Time) ([]byte, bool) {
	h.mu.Lock()
	defer h.mu.Unlock()
	code = strings.ToUpper(strings.TrimSpace(code))
	if r, ok := h.rooms[code]; ok && r != nil && !r.closed {
		snap := r.buildSnapshotLocked(now, "", true)
		for i := range snap.Participants {
			p := snap.Participants[i]
			if p.Role == "player" && (p.State == "running" || p.State == "loading" || p.State == "race_ready") {
				if src, ok := r.participants[p.SteamID]; ok && now.Sub(src.lastSeen) > 45*time.Second {
					snap.Participants[i].LiveStale = true
				}
			}
		}
		b, err := json.Marshal(snap)
		if err == nil {
			return b, true
		}
	}
	if a, ok := h.archived[code]; ok && a != nil && now.Sub(a.archivedAt) < rankedArchiveTTL {
		snap := a.snap
		snap.ServerNow = now.UnixMilli()
		snap.HostToken = ""
		b, err := json.Marshal(snap)
		if err == nil {
			return b, true
		}
	}
	return nil, false
}

func (h *RankedHub) lookupRoomLocked(code string) *rankedRoom {
	r, ok := h.rooms[strings.ToUpper(strings.TrimSpace(code))]
	if !ok || r == nil || r.closed {
		return nil
	}
	return r
}

func (h *RankedHub) Join(code string, req *rankedRequest, now time.Time) ([]byte, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	steamID := strings.TrimSpace(req.SteamID)
	if steamID == "" || len(steamID) > 64 {
		return nil, errors.New("invalid steamId")
	}
	r := h.lookupRoomLocked(code)
	if r == nil {
		return nil, newRankedError(errRoomNotFound, "race_not_found", nil)
	}
	if existing := r.participants[steamID]; existing != nil && !existing.removed {
		if existing.role != "player" {
			return nil, newRankedError(errAlreadyRacing, "already_racing", nil)
		}
		// 已在目标房参赛: 仍需把其它房间的残留身份清干净
		h.leaveOtherRoomsLocked(steamID, r.code, now)
		return r.marshalSnapshotLocked(now, steamID)
	}
	if r.status != "lobby" {
		if r.status == "finished" {
			return nil, newRankedError(errRaceOver, "race_over", nil)
		}
		return nil, newRankedError(errRaceNotJoinable, "race_started", nil)
	}
	if r.isBanned(steamID) {
		return nil, newRankedError(errBanned, "banned", nil)
	}
	if req.GameVersion != "" && r.gameVersion != "" && !strings.EqualFold(req.GameVersion, r.gameVersion) {
		return nil, newRankedError(errVersionMismatch, "version_mismatch", map[string]any{
			"raceGameVersion": r.gameVersion,
			"yourGameVersion": req.GameVersion,
		})
	}
	if req.MapSetHash != "" && r.mapSetHash != "" && !strings.EqualFold(req.MapSetHash, r.mapSetHash) {
		return nil, errMapSetMismatch
	}
	if len(r.runnerList()) >= r.maxPlayers {
		return nil, newRankedError(errRaceFull, "race_full", nil)
	}
	// 校验全部通过: 先退出该玩家仍挂着的其他未结束房间, 防止同一 SteamID 同时出现在多个房间
	h.leaveOtherRoomsLocked(steamID, r.code, now)
	p := &rankedParticipant{
		steamID:  steamID,
		name:     sanitizeDisplayName(req.PlayerName),
		state:    "joined",
		role:     "player",
		slot:     r.nextSlot,
		lastSeen: now,
	}
	r.nextSlot++
	r.putParticipantLocked(p)
	r.updatedAt = now
	r.broadcastSysLocked(h.displayNameFor(p.steamID, p.name, now), "join", steamID)
	h.broadcastJoinedLocked(r)
	h.broadcastStateLocked(r, now)
	return r.marshalSnapshotLocked(now, steamID)
}

func (h *RankedHub) Spectate(code string, req *rankedRequest, now time.Time) ([]byte, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	steamID := strings.TrimSpace(req.SteamID)
	if steamID == "" || len(steamID) > 64 {
		return nil, errors.New("invalid steamId")
	}
	r := h.lookupRoomLocked(code)
	if r == nil {
		return nil, newRankedError(errRoomNotFound, "race_not_found", nil)
	}
	if existing := r.participants[steamID]; existing != nil && !existing.removed {
		// 已在房内: 参赛者不能被「观战」入口重复加入, 满足观战角色则返回当前快照
		if existing.role != "spectator" {
			return nil, newRankedError(errAlreadyRacing, "already_racing", nil)
		}
		h.leaveOtherRoomsLocked(steamID, r.code, now)
		return r.marshalSnapshotLocked(now, steamID)
	}
	if r.status == "finished" {
		return nil, newRankedError(errRaceOver, "race_over", nil)
	}
	if !r.spectatorsAllowed {
		return nil, newRankedError(errSpectatorsOff, "spectators_off", nil)
	}
	if r.isBanned(steamID) {
		return nil, newRankedError(errBanned, "banned", nil)
	}
	if req.GameVersion != "" && r.gameVersion != "" && !strings.EqualFold(req.GameVersion, r.gameVersion) {
		return nil, newRankedError(errVersionMismatch, "version_mismatch", map[string]any{
			"raceGameVersion": r.gameVersion,
			"yourGameVersion": req.GameVersion,
		})
	}
	if req.MapSetHash != "" && r.mapSetHash != "" && !strings.EqualFold(req.MapSetHash, r.mapSetHash) {
		return nil, errMapSetMismatch
	}
	h.leaveOtherRoomsLocked(steamID, r.code, now)
	p := &rankedParticipant{
		steamID:  steamID,
		name:     sanitizeDisplayName(req.PlayerName),
		state:    "joined",
		role:     "spectator",
		slot:     r.nextSlot,
		lastSeen: now,
	}
	r.nextSlot++
	r.putParticipantLocked(p)
	r.updatedAt = now
	// 观战者加入用独立 kind, 避免客户端把 join 渲染成"xxx 加入了竞速"
	r.broadcastSysLocked(h.displayNameFor(p.steamID, p.name, now), "spectate", steamID)
	h.broadcastJoinedLocked(r)
	h.broadcastStateLocked(r, now)
	return r.marshalSnapshotLocked(now, steamID)
}

func (h *RankedHub) Leave(code, steamID string, now time.Time) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.lookupRoomLocked(code)
	if r == nil {
		return
	}
	steamID = strings.TrimSpace(steamID)
	h.detachFromRoomLocked(r, steamID, now)
}

func (h *RankedHub) Start(code, steamID string, now time.Time) ([]byte, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.lookupRoomLocked(code)
	if r == nil {
		return nil, errRoomNotFound
	}
	if strings.TrimSpace(steamID) != r.hostSteamID {
		return nil, errOnlyHost
	}
	if r.status == "lobby" {
		// 仅限制 PCSR 排位魔数房必须满 2 名活跃选手才能开赛, 不影响原版自建 1 人测试房
		if rated, ok := parsePcsrMagic(r.autoEndMs); ok && rated && len(r.runnerList()) < 2 {
			return nil, newRankedError(errNeedOpponent, "need_opponent", nil)
		}
		r.status = "loading"
		r.loadingSince = now
		for _, p := range r.runnerList() {
			if p.state == "joined" {
				p.state = "loading"
			}
		}
		r.updatedAt = now
		h.broadcastStateLocked(r, now)
	}
	return r.marshalSnapshotLocked(now, steamID)
}

func (h *RankedHub) RaceReady(code, steamID string, now time.Time) ([]byte, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.lookupRoomLocked(code)
	if r == nil {
		return nil, errRoomNotFound
	}
	steamID = strings.TrimSpace(steamID)
	p := r.participants[steamID]
	if p == nil || p.removed {
		return nil, errNotFound
	}
	if p.role == "player" && p.state != "finished" && p.state != "dnf" {
		p.state = "race_ready"
	}
	r.updatedAt = now
	if r.status == "loading" || r.status == "countdown" || r.status == "running" {
		h.advanceRoomLocked(r, now)
	}
	return r.marshalSnapshotLocked(now, steamID)
}

func (h *RankedHub) Finish(code string, req *rankedRequest, now time.Time) ([]byte, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.lookupRoomLocked(code)
	if r == nil {
		return nil, errRoomNotFound
	}
	steamID := strings.TrimSpace(req.SteamID)
	p := r.participants[steamID]
	if p == nil || p.removed {
		return nil, errNotFound
	}
	result := strings.ToLower(strings.TrimSpace(req.Result))
	switch result {
	case "completed":
		p.state = "finished"
		p.finishReason = "completed"
		if req.TotalMs > 0 {
			ms := req.TotalMs
			p.totalMs = &ms
		}
		// 完赛名次按 totalMs 升序重算 (同毫秒按完成先后稳定排序), 避免 HTTP 到达先后导致误判
		finishedRunners := make([]*rankedParticipant, 0, len(r.runnerList()))
		for _, rp := range r.runnerList() {
			if rp.state == "finished" {
				finishedRunners = append(finishedRunners, rp)
			}
		}
		sort.SliceStable(finishedRunners, func(i, j int) bool {
			ti, tj := int64(1<<62-1), int64(1<<62-1)
			if finishedRunners[i].totalMs != nil {
				ti = *finishedRunners[i].totalMs
			}
			if finishedRunners[j].totalMs != nil {
				tj = *finishedRunners[j].totalMs
			}
			return ti < tj
		})
		for idx, rp := range finishedRunners {
			rank := idx + 1
			rp.rank = &rank
		}
	case "died":
		p.state = "dnf"
		p.finishReason = "died"
		// died 是客户端死亡判负的权威结果: 确保 deaths >= 1, 以便结算核验与收房超时 dnf 区分
		if req.Deaths > p.deaths {
			p.deaths = req.Deaths
		}
		if p.deaths == 0 {
			p.deaths = 1
		}
	case "aborted":
		p.state = "dnf"
		p.finishReason = "aborted"
	}
	if result != "completed" && result != "died" && result != "aborted" && req.Deaths > p.deaths {
		p.deaths = req.Deaths
	}
	r.updatedAt = now
	// 首位完赛者开始 autoEnd 收房倒计时
	if r.endAt == nil {
		ae := effectiveAutoEndMs(r.autoEndMs)
		if ae > 0 {
			t := now.Add(time.Duration(ae) * time.Millisecond).UnixMilli()
			r.endAt = &t
		}
	}
	if r.status == "running" && r.allRunnersDone() && r.doneAt.IsZero() {
		r.doneAt = now.Add(rankedDoneDelay)
	}
	h.broadcastStateLocked(r, now)
	return r.marshalSnapshotLocked(now, steamID)
}

func (h *RankedHub) Death(code, steamID string, now time.Time) ([]byte, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.lookupRoomLocked(code)
	if r == nil {
		return nil, errRoomNotFound
	}
	steamID = strings.TrimSpace(steamID)
	p := r.participants[steamID]
	if p == nil || p.removed {
		return nil, errNotFound
	}
	p.deaths++
	r.updatedAt = now
	return r.marshalSnapshotLocked(now, steamID)
}

func (h *RankedHub) Progress(code string, req *rankedRequest, now time.Time) ([]byte, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.lookupRoomLocked(code)
	if r == nil {
		return nil, errRoomNotFound
	}
	steamID := strings.TrimSpace(req.SteamID)
	p := r.participants[steamID]
	if p == nil || p.removed {
		return nil, errNotFound
	}
	p.progress = clampRankedProgress(req.Progress)
	p.lastSeen = now
	r.updatedAt = now
	return r.marshalSnapshotLocked(now, steamID)
}

func (h *RankedHub) UpdateConfig(code, steamID string, raw map[string]json.RawMessage, now time.Time) ([]byte, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.lookupRoomLocked(code)
	if r == nil {
		return nil, errRoomNotFound
	}
	steamID = strings.TrimSpace(steamID)
	if steamID != r.hostSteamID {
		return nil, errOnlyHost
	}
	if hostToken := rawString(raw, "hostToken"); hostToken != "" && r.hostToken != "" && hostToken != r.hostToken {
		return nil, errOnlyHost
	}
	if r.status == "lobby" {
		applyBool(raw, "isPublic", &r.isPublic)
		applyBool(raw, "autoStart", &r.autoStart)
		applyBool(raw, "ghostsVisible", &r.ghostsVisible)
		applyBool(raw, "secretSeed", &r.secretSeed)
		applyBool(raw, "spectatorsAllowed", &r.spectatorsAllowed)
		applyBool(raw, "voiceChat", &r.voiceChat)
		applyBool(raw, "reviveDead", &r.reviveDead)
		if v, ok := raw["seed"]; ok {
			var n int
			if json.Unmarshal(v, &n) == nil {
				r.seed = n
			}
		}
		if v, ok := raw["levelIndex"]; ok {
			var n int
			if json.Unmarshal(v, &n) == nil {
				r.levelIndex = n
			}
		}
		if v, ok := raw["ascent"]; ok {
			var n int
			if json.Unmarshal(v, &n) == nil {
				r.ascent = clampInt(n, -1, 8)
			}
		}
		if v, ok := raw["route"]; ok {
			var n int
			if json.Unmarshal(v, &n) == nil {
				r.route = clampInt(n, 0, 16)
			}
		}
		// 魔数 1v1 房人数上限恒为 2，忽略外部把 maxPlayers 改成多人的请求
		r.maxPlayers = 2
		if v, ok := raw["autoEndMs"]; ok {
			var n int
			if json.Unmarshal(v, &n) == nil && isPcsrMagic(n) {
				r.autoEndMs = n
			}
		}
		if v, ok := raw["voiceRegion"]; ok {
			var s string
			if json.Unmarshal(v, &s) == nil {
				r.voiceRegion = sanitizeShortText(s, 16)
			}
		}
		if v, ok := raw["customRules"]; ok {
			rules, count := normalizeCustomRules(v)
			r.customRules = rules
			r.customRuleCount = count
		}
		r.updatedAt = now
		h.broadcastStateLocked(r, now)
	}
	return r.marshalSnapshotLocked(now, steamID)
}

func applyBool(raw map[string]json.RawMessage, key string, dst *bool) {
	v, ok := raw[key]
	if !ok {
		return
	}
	var b bool
	if json.Unmarshal(v, &b) == nil {
		*dst = b
	}
}

func (h *RankedHub) Kick(code, hostSteamID, targetSteamID string, ban bool, now time.Time) ([]byte, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.lookupRoomLocked(code)
	if r == nil {
		return nil, errRoomNotFound
	}
	hostSteamID = strings.TrimSpace(hostSteamID)
	if hostSteamID != r.hostSteamID {
		return nil, errOnlyHost
	}
	targetSteamID = strings.TrimSpace(targetSteamID)
	if targetSteamID == r.hostSteamID {
		return nil, newRankedError(errOnlyHost, "cannot_kick_host", nil)
	}
	target := r.participants[targetSteamID]
	if target == nil || target.removed {
		return r.marshalSnapshotLocked(now, hostSteamID)
	}
	isLastRunner := !target.removed && target.role != "spectator" && len(r.runnerList()) <= 1
	if ban {
		r.addBanLocked(targetSteamID)
	}
	leaveName := h.displayNameFor(target.steamID, target.name, now)
	if c := r.conns[targetSteamID]; c != nil {
		kind := "kick"
		if ban {
			kind = "ban"
		}
		if b, err := json.Marshal(map[string]any{"t": "kicked", "kind": kind}); err == nil {
			c.trySendText(b)
		}
	}
	r.markRemovedLocked(target, now)
	r.updatedAt = now
	sysKind, sysRole := sysLeaveKindAndRole(target)
	if isLastRunner || (len(r.runnerList()) == 0 && target.role != "spectator") {
		r.broadcastSysLocked(leaveName, sysKind, targetSteamID, sysRole)
		b, err := r.marshalSnapshotLocked(now, hostSteamID)
		// 延迟收房关闭, 让 target 先把 kicked 文本帧写出去
		code := r.code
		time.AfterFunc(500*time.Millisecond, func() {
			h.mu.Lock()
			defer h.mu.Unlock()
			if cur := h.rooms[code]; cur == r {
				h.removeRoomLocked(r)
			}
		})
		return b, err
	}
	r.broadcastSysLocked(leaveName, sysKind, targetSteamID, sysRole)
	h.broadcastGoneLocked(r, target.slot)
	h.broadcastStateLocked(r, now)
	return r.marshalSnapshotLocked(now, hostSteamID)
}

func (h *RankedHub) SetBans(code, hostSteamID string, ids []string, now time.Time) ([]byte, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.lookupRoomLocked(code)
	if r == nil {
		return nil, errRoomNotFound
	}
	hostSteamID = strings.TrimSpace(hostSteamID)
	if hostSteamID != r.hostSteamID {
		return nil, errOnlyHost
	}
	r.banned = make(map[string]struct{}, len(ids))
	r.bannedOrder = make([]string, 0, len(ids))
	for _, id := range ids {
		id = strings.TrimSpace(id)
		if id == "" || len(id) > 64 {
			continue
		}
		r.addBanLocked(id)
	}
	r.updatedAt = now
	return r.marshalSnapshotLocked(now, hostSteamID)
}

func (h *RankedHub) CanConnect(code, steamID string) bool {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.lookupRoomLocked(code)
	if r == nil {
		return false
	}
	p := r.participants[strings.TrimSpace(steamID)]
	return p != nil && !p.removed
}

func (h *RankedHub) AttachLive(code, steamID, name string, ws *wsConn) (*rankedConn, error) {
	h.mu.Lock()
	defer h.mu.Unlock()
	r := h.lookupRoomLocked(code)
	if r == nil {
		return nil, errRoomNotFound
	}
	steamID = strings.TrimSpace(steamID)
	p := r.participants[steamID]
	if p == nil || p.removed {
		return nil, errNotFound
	}
	if old := r.conns[steamID]; old != nil {
		go old.closeWithReason("replaced_by_new_connection_same_steam")
	}
	if name != "" && p.name == "" {
		p.name = sanitizeDisplayName(name)
	}
	now := h.nowFn()
	p.lastSeen = now
	c := &rankedConn{
		ws:      ws,
		room:    r,
		steamID: steamID,
		name:    p.name,
		slot:    p.slot,
		send:    make(chan wsOutMsg, 128),
		closed:  make(chan struct{}),
	}
	r.conns[steamID] = c

	slots := r.slotsLocked()
	snap := r.snapshotLocked(now, "")
	hello := rankedHelloMsg{
		T:             "hello",
		Slot:          c.slot,
		GhostsVisible: r.ghostsVisible,
		Slots:         slots,
		Looks:         r.looksLocked(slots),
		Placed:        r.placedLocked(slots),
		ServerNow:     now.UnixMilli(),
		Race:          snap.Race,
		Participants:  snap.Participants,
	}
	if b, err := json.Marshal(hello); err == nil {
		c.trySendText(b)
	}
	// 中途加入的观战者/重连客户端: 立即补发各参赛者当前最新字段的合成帧,
	// 避免差分帧里"暂时未变化"的字段 (如进度) 长时间停留在初始 0
	sendPrimingFramesLocked(r, c)
	// 已处于观战态的重连连接: 同步补发当前世界实体桶, 不必等下一次 Resync
	if r.connIsSpectatorLocked(c) {
		h.replayWorldBucketsLocked(r, c)
	}
	go c.writeLoop()
	h.broadcastJoinedLocked(r)
	return c, nil
}

func (h *RankedHub) Disconnect(c *rankedConn) {
	if c == nil {
		return
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	r := c.room
	if r == nil || r.closed {
		return
	}
	if r.conns[c.steamID] != c {
		return
	}
	delete(r.conns, c.steamID)
	// WS 抖动重连时保留 looks 与 placed 缓存, 避免重连后 hello 回放空放置物列表导致已拉绳索消失
	r.updatedAt = h.nowFn()
	// 不在这里发 sys leave: WS 抖动会自动重连, 只有 HTTP leave/kick 才算真的离房
	h.broadcastGoneLocked(r, c.slot)
}

func (h *RankedHub) HandleText(c *rankedConn, payload []byte) {
	var env struct {
		T  string `json:"t"`
		C  int64  `json:"c"`
		M  string `json:"m"`
		D  string `json:"d"`
		ID string `json:"id"`
		On bool   `json:"on"`
	}
	if err := json.Unmarshal(payload, &env); err != nil {
		return
	}
	h.mu.Lock()
	defer h.mu.Unlock()
	r := c.room
	if r == nil || r.closed || r.conns[c.steamID] != c {
		return
	}
	now := h.nowFn()
	if p := r.participants[c.steamID]; p != nil {
		p.lastSeen = now
	}
	switch env.T {
	case "ping":
		if b, err := json.Marshal(map[string]any{"t": "pong", "c": env.C}); err == nil {
			c.trySendText(b)
		}
	case "chat":
		text := sanitizeChatText(env.M, 200)
		if text == "" {
			return
		}
		fromSpec := r.connIsSpectatorLocked(c)
		payload := map[string]any{
			"t": "chat", "id": c.steamID, "name": c.name, "m": text,
		}
		if fromSpec {
			// 观战发言附带身份标记, 客户端渲染 [观战] 标签与柔和配色 (旧客户端忽略未知字段)
			payload["sp"] = true
		}
		if b, err := json.Marshal(payload); err == nil {
			// 观战者普通发言只发给观战者; PCSR 内部协议包 (如 SPLIT_Q / SEEDTYPE_Q) 需透传给选手,
			// 客户端聊天渲染层会静默过滤 __PCSR1V1| 前缀, 不会污染选手聊天框
			isProtocol := strings.HasPrefix(text, "__PCSR1V1|")
			r.broadcastChatLocked(b, fromSpec && !isProtocol)
		}
	case "look":
		d := sanitizeShortText(env.D, 512)
		if d == "" {
			return
		}
		r.looks[c.slot] = d
		if b, err := json.Marshal(map[string]any{"t": "look", "slot": c.slot, "d": d}); err == nil {
			r.broadcastTextLocked(b, c.steamID)
		}
	case "placed":
		id := sanitizeShortText(env.ID, 64)
		d := sanitizeShortText(env.D, 2048)
		if id == "" || d == "" {
			return
		}
		m := r.placed[c.slot]
		if m == nil {
			m = make(map[string]rankedPlacedItem)
			r.placed[c.slot] = m
		}
		m[id] = rankedPlacedItem{id: id, d: d}
		if b, err := json.Marshal(map[string]any{"t": "placed", "slot": c.slot, "id": id, "d": d}); err == nil {
			r.broadcastTextLocked(b, c.steamID)
		}
	case "unplaced":
		id := sanitizeShortText(env.ID, 64)
		if id == "" {
			return
		}
		if m := r.placed[c.slot]; m != nil {
			delete(m, id)
		}
		if b, err := json.Marshal(map[string]any{"t": "unplaced", "slot": c.slot, "id": id}); err == nil {
			r.broadcastTextLocked(b, c.steamID)
		}
	case "spectate":
		if c.spectating != env.On {
			c.spectating = env.On
			h.broadcastStateLocked(r, now)
			// 刚切到观战态: 补发当前完整字段, 避免幽灵位置/进度等字段等下一次变化才出现
			if c.spectating {
				sendPrimingFramesLocked(r, c)
				h.replayWorldBucketsLocked(r, c)
				h.requestWorldResyncFromRacersLocked(r, c)
			}
		}
	}
}

// sendPrimingFramesLocked 向指定连接立即补发其他参与者的"最新字段合成帧"。
// 调用方需持有 hub 写锁。
func sendPrimingFramesLocked(r *rankedRoom, dst *rankedConn) {
	if r == nil || dst == nil {
		return
	}
	full := dst.needsGhostFields()
	for sid, p := range r.participants {
		if p == nil || p.removed || sid == dst.steamID {
			continue
		}
		var mask int
		for i := 0; i < 14; i++ {
			if p.lastFields[i] == nil {
				continue
			}
			if !full && rankedKeepMask&(1<<i) == 0 {
				continue
			}
			mask |= 1 << i
		}
		if mask == 0 {
			continue
		}
		buf := make([]byte, 0, 2+300)
		buf = append(buf, byte(mask), byte(mask>>8))
		for i := 0; i < 14; i++ {
			if mask&(1<<i) != 0 {
				buf = append(buf, p.lastFields[i]...)
			}
		}
		dst.trySendBinary(makeRankedBundle(p.slot, buf))
	}
}

// parseSampleFields 取出客户端上行样本帧里每个已有字段的原始字节 (仅索引, 不做语义解析)。
func parseSampleFields(raw []byte) (fields [14][]byte, ok bool) {
	if len(raw) < 3 || raw[0] != 1 {
		return fields, false
	}
	body := raw[1:]
	mask := int(binary.LittleEndian.Uint16(body[:2]))
	if mask&^0x3FFF != 0 {
		return fields, false
	}
	total := 2
	for i := 0; i < 14; i++ {
		if mask&(1<<i) != 0 {
			total += rankedFieldBytes[i]
		}
	}
	if total > len(body) {
		return fields, false
	}
	pos := 2
	for i := 0; i < 14; i++ {
		if mask&(1<<i) == 0 {
			continue
		}
		n := rankedFieldBytes[i]
		seg := make([]byte, n)
		copy(seg, body[pos:pos+n])
		fields[i] = seg
		pos += n
	}
	return fields, true
}

func sanitizeChatText(raw string, maxRunes int) string {
	s := strings.TrimSpace(raw)
	if s == "" {
		return ""
	}
	var sb strings.Builder
	count := 0
	for _, r := range s {
		if r < 32 || r == 127 {
			continue
		}
		sb.WriteRune(r)
		count++
		if count >= maxRunes {
			break
		}
	}
	return strings.TrimSpace(sb.String())
}

type sampleInfo struct {
	progress    uint16
	hasProgress bool
	state       byte
	hasState    bool
}

// decodeAndFilterSample 解析客户端上行样本帧:
// 输入 raw = [1][mask(2 LE)][fields...]
// 返回 full = [mask][fields...] 原样切片, stripped = 仅保留判定必需字段的 [mask][fields...]
func decodeAndFilterSample(raw []byte) (full, stripped []byte, info sampleInfo, ok bool) {
	if len(raw) < 3 || raw[0] != 1 {
		return nil, nil, info, false
	}
	body := raw[1:]
	mask := int(binary.LittleEndian.Uint16(body[:2]))
	if mask&^0x3FFF != 0 {
		return nil, nil, info, false
	}
	total := 2
	for i := 0; i < 14; i++ {
		if mask&(1<<i) != 0 {
			total += rankedFieldBytes[i]
		}
	}
	if total > len(body) {
		return nil, nil, info, false
	}
	var fields [14][]byte
	pos := 2
	for i := 0; i < 14; i++ {
		if mask&(1<<i) == 0 {
			continue
		}
		n := rankedFieldBytes[i]
		fields[i] = body[pos : pos+n]
		pos += n
	}
	if fields[1] != nil {
		info.progress = binary.LittleEndian.Uint16(fields[1])
		info.hasProgress = true
	}
	if fields[9] != nil {
		info.state = fields[9][0]
		info.hasState = true
	}
	full = body[:total]
	nm := mask & rankedKeepMask
	if nm == mask {
		return full, full, info, true
	}
	out := make([]byte, 0, 2+total)
	out = append(out, byte(nm), byte(nm>>8))
	for i := 0; i < 14; i++ {
		if nm&(1<<i) != 0 {
			out = append(out, fields[i]...)
		}
	}
	return full, out, info, true
}

func makeRankedBundle(slot int, payload []byte) []byte {
	b := make([]byte, 0, 3+len(payload))
	b = append(b, 2, 1, byte(slot))
	b = append(b, payload...)
	return b
}

func (h *RankedHub) requestWorldResyncFromRacersLocked(r *rankedRoom, except *rankedConn) {
	if r == nil {
		return
	}
	now := h.nowFn()
	// 全房间 3 秒内最多触发一次选手全量重发, 防止多个观战者频繁请求或恶意刷包导致流量洪峰
	if !r.lastWorldResyncAt.IsZero() && now.Sub(r.lastWorldResyncAt) < worldResyncMinInterval {
		return
	}
	r.lastWorldResyncAt = now
	req := []byte{worldSyncMagic, worldMsgResync}
	for _, rc := range r.conns {
		if rc == nil || rc == except {
			continue
		}
		// 只发给参赛选手, 不把 Resync 请求发给其它观战连接
		if r.connIsSpectatorLocked(rc) {
			continue
		}
		rc.trySendBinary(req)
	}
}

func (h *RankedHub) HandleBinary(c *rankedConn, raw []byte) {
	if h.HandleWorldBinary(c, raw) {
		return
	}
	full, stripped, info, ok := decodeAndFilterSample(raw)
	if !ok {
		return
	}
	sampleFields, fieldsOK := parseSampleFields(raw)
	h.mu.Lock()
	defer h.mu.Unlock()
	r := c.room
	if r == nil || r.closed || r.conns[c.steamID] != c {
		return
	}
	now := h.nowFn()
	r.updatedAt = now
	if p := r.participants[c.steamID]; p != nil {
		p.lastSeen = now
		if fieldsOK {
			// 差分帧只带变化字段: 按字段合并保存最新值, 供后续补发
			for i := 0; i < 14; i++ {
				if sampleFields[i] != nil {
					p.lastFields[i] = sampleFields[i]
				}
			}
		}
		if info.hasProgress {
			p.progress = float64(info.progress) / 65535.0
		}
		if info.hasState && int(info.state) < len(rankedStateCodes) {
			name := rankedStateCodes[info.state]
			switch name {
			case "race_ready", "running":
				if p.state != "finished" && p.state != "dnf" {
					p.state = name
				}
			case "finished", "dnf":
				p.state = name
			}
		}
	}
	if len(r.conns) <= 1 {
		return
	}
	var fullBundle, strippedBundle []byte
	for sid, dst := range r.conns {
		if sid == c.steamID {
			continue
		}
		if dst.needsGhostFields() {
			if fullBundle == nil {
				fullBundle = makeRankedBundle(c.slot, full)
			}
			dst.trySendBinary(fullBundle)
			continue
		}
		if strippedBundle == nil {
			strippedBundle = makeRankedBundle(c.slot, stripped)
		}
		dst.trySendBinary(strippedBundle)
	}
}
