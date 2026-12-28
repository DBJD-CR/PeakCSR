package live

import (
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"math"
	"regexp"
	"strings"
)

const (
	MaxPushBodyBytes = 8 * 1024
	MaxSlots         = 4
	MaxBagSlots      = 6
	MaxSplits        = 12
	MaxMatches       = 200
)

var (
	steamIDPattern  = regexp.MustCompile(`^\d{17}$`)
	roomCodePattern = regexp.MustCompile(`^[A-Za-z0-9]{3,16}$`)
	itemKeyPattern  = regexp.MustCompile(`^[A-Za-z0-9 _\-]{1,48}$`)
	biomeKeyPattern = regexp.MustCompile(`^[A-Za-z0-9 _\-]{1,24}$`)
)

// 允许透传的异常状态键名（与 CharacterAfflictions.STATUSTYPE 0..14 一一对应）
var allowedStatusKeys = map[string]struct{}{
	"inj":  {}, // 0 受伤 Injury
	"hun":  {}, // 1 饥饿 Hunger
	"cld":  {}, // 2 寒冷 Cold
	"poi":  {}, // 3 中毒 Poison
	"crab": {}, // 4 螃蟹 Crab
	"cur":  {}, // 5 诅咒 Curse
	"drw":  {}, // 6 困倦 Drowsy
	"wt":   {}, // 7 负重 Weight
	"hot":  {}, // 8 高温 Hot
	"thn":  {}, // 9 荆棘 Thorns
	"spr":  {}, // 10 孢子 Spores
	"web":  {}, // 11 蛛网 Web
	"arr":  {}, // 12 箭伤 Arrow
	"pet":  {}, // 13 石化 Petrify
	"fly":  {}, // 14 捕蝇草 FlyTrap
}

// PushPayload 是游戏客户端发往 POST /api/live/push 的实时上报载荷。
// 严守盲打防剧透红线：不包含 seed / levelIndex / 未到达的后续群系路线。
type PushPayload struct {
	SteamID         string           `json:"steamId"`
	RoomCode        string           `json:"roomCode"`
	OpponentSteamID string           `json:"opponentSteamId,omitempty"`
	Phase           string           `json:"phase"`
	Format          int              `json:"format"`
	Ascent          int              `json:"ascent"`
	Route           int              `json:"route,omitempty"`
	Playstyle       int              `json:"playstyle"`
	// 本局开局宝石类型 (0 黄 / 1 蓝 / 2 红 / 3 绿), 未知时不报
	SeedType        *int             `json:"seedType,omitempty"`
	Games           *int             `json:"games,omitempty"`
	Rated           *bool            `json:"rated,omitempty"`
	StartedAtMs     int64            `json:"startedAtMs,omitempty"`
	Progress        float64          `json:"progress"`
	Biome           string           `json:"biome,omitempty"`
	Nadir           bool             `json:"nadir,omitempty"`
	Stamina         *StaminaPayload  `json:"stamina,omitempty"`
	Inv             *InvPayload      `json:"inv,omitempty"`
	Splits          []SplitPoint     `json:"splits,omitempty"`
	SegmentWeights  []int            `json:"segmentWeights,omitempty"`
	NadirEntryMs    int64            `json:"nadirEntryMs,omitempty"`
	AffStats        *AffStatsPayload `json:"affStats,omitempty"`
	Down            bool             `json:"down,omitempty"`
	Deaths          int              `json:"deaths,omitempty"`
	PeakMs          int64            `json:"peakMs,omitempty"`
	Winner          string           `json:"winner,omitempty"`
	EndReason       string           `json:"endReason,omitempty"`
	Name            string           `json:"name,omitempty"`
	Elo             int              `json:"elo,omitempty"`
	OppHint         *OpponentHint    `json:"oppHint,omitempty"`
	TS              int64            `json:"ts"`
	Sig             string           `json:"sig"`
}

// OpponentHint 让单方更新了新客户端的对局也能展示对手基础赛况（若对手已自行上报则以对手权威为准）。
type OpponentHint struct {
	SteamID  string       `json:"steamId"`
	Name     string       `json:"name,omitempty"`
	Elo      int          `json:"elo,omitempty"`
	Progress float64      `json:"progress"`
	Stamina  int          `json:"stamina,omitempty"`
	Health   int          `json:"health,omitempty"`
	Biome    string       `json:"biome,omitempty"`
	Nadir    bool         `json:"nadir,omitempty"`
	Down     bool         `json:"down,omitempty"`
	Deaths   int          `json:"deaths,omitempty"`
	PeakMs       int64        `json:"peakMs,omitempty"`
	Splits       []SplitPoint `json:"splits,omitempty"`
	NadirEntryMs int64        `json:"nadirEntryMs,omitempty"`
}

type StaminaPayload struct {
	Main      int            `json:"s"`
	Extra     int            `json:"ex,omitempty"`
	Aff       map[string]int `json:"st,omitempty"`
	Invincible bool          `json:"inv,omitempty"` // 无敌/护符牛奶金盾状态 (旧客户端忽略)
}

// AffStatsPayload 是单名选手本局累计承受的异常状态总值与昏迷/死亡次数。
type AffStatsPayload struct {
	Downs  int            `json:"downs"`
	Deaths int            `json:"deaths"`
	Aff    map[string]int `json:"aff,omitempty"`
}

type ItemSlot struct {
	ID      *int   `json:"id,omitempty"`
	Key     string `json:"k"`
	Uses    int    `json:"u,omitempty"`
	Percent *int   `json:"p,omitempty"`
	Cook    int    `json:"c,omitempty"`
}

type InvPayload struct {
	Selected int         `json:"sel"`
	HasBag   bool        `json:"hasBag,omitempty"`
	Held     *ItemSlot   `json:"held,omitempty"`
	Slots    []*ItemSlot `json:"slots,omitempty"`
	Bag      []*ItemSlot `json:"bag,omitempty"`
}

type SplitPoint struct {
	Key       string `json:"k"`
	ElapsedMs int64  `json:"ms"`
	Estimated bool   `json:"est,omitempty"`
	NoCampfire bool  `json:"nc,omitempty"`
	NadirEntryMs int64 `json:"ne,omitempty"`
}

// TierView 与前端 game.js 的 tierInfo 口径一致。
type TierView struct {
	Key         string `json:"key"`
	Subdivision string `json:"subdivision,omitempty"`
}

// PlayerView 是通过 SSE 推给网页端的单个参赛者实时快照。
type PlayerView struct {
	SteamID       string           `json:"steamId"`
	Name          string           `json:"name"`
	Country       string           `json:"country,omitempty"`
	Elo           int              `json:"elo"`
	TotalGames    int              `json:"totalGames"`
	Tier          *TierView        `json:"tier,omitempty"`
	Streak        int              `json:"streak,omitempty"`
	Progress      float64          `json:"progress"`
	Biome         string           `json:"biome,omitempty"`
	Nadir         bool             `json:"nadir,omitempty"`
	Stamina       *StaminaPayload  `json:"stamina,omitempty"`
	Inv           *InvPayload      `json:"inv,omitempty"`
	Splits        []SplitPoint     `json:"splits,omitempty"`
	NadirEntryMs  int64            `json:"nadirEntryMs,omitempty"`
	AffStats      *AffStatsPayload `json:"affStats,omitempty"`
	Down          bool             `json:"down,omitempty"`
	Deaths        int              `json:"deaths,omitempty"`
	PeakMs        int64            `json:"peakMs,omitempty"`
	Authoritative bool             `json:"authoritative"`
	Online        bool             `json:"online"`
}

// MatchView 是通过 SSE 推给网页端的单场公开实时对局（不包含真实 roomCode）。
type MatchView struct {
	ID         string       `json:"id"`
	State      string       `json:"state"`
	Format     int          `json:"format"`
	Ascent     int          `json:"ascent"`
	Route      int          `json:"route,omitempty"`
	Playstyle  int          `json:"playstyle"`
	// 开局宝石类型: 客户端尚未预测出来时不下发
	SeedType   *int         `json:"seedType,omitempty"`
	SegmentWeights []int      `json:"segmentWeights,omitempty"`
	Rated      bool         `json:"rated"`
	AntiBoost  float64      `json:"antiBoostWeight"`
	StartedAt  int64        `json:"startedAt,omitempty"`
	EndedAt    int64        `json:"endedAt,omitempty"`
	EndReason  string       `json:"endReason,omitempty"`
	WinnerID   string       `json:"winnerId,omitempty"`
	Spectators int          `json:"spectators"`
	UpdatedAt  int64        `json:"updatedAt"`
	Players    []PlayerView `json:"players"`
}

type SnapshotEvent struct {
	Version   int         `json:"v"`
	ServerNow int64       `json:"serverNow"`
	Matches   []MatchView `json:"matches"`
}

type UpsertEvent struct {
	ServerNow int64       `json:"serverNow"`
	Matches   []MatchView `json:"matches"`
}

type RemoveEvent struct {
	ServerNow int64    `json:"serverNow"`
	IDs       []string `json:"ids"`
}

var (
	ErrInvalidSteamID  = errors.New("invalid steamId")
	ErrInvalidRoomCode = errors.New("invalid roomCode")
	ErrInvalidPhase    = errors.New("invalid phase")
)

func IsValidSteamID(s string) bool {
	return steamIDPattern.MatchString(strings.TrimSpace(s))
}

func NormalizeRoomCode(raw string) string {
	cleaned := strings.ToUpper(strings.TrimSpace(raw))
	if !roomCodePattern.MatchString(cleaned) {
		return ""
	}
	return cleaned
}

func HashMatchID(roomCode, salt string) string {
	sum := sha256.Sum256([]byte("match|" + roomCode + "|" + salt))
	return "m_" + hex.EncodeToString(sum[:6])
}

func NormalizePhase(raw string) (string, bool) {
	switch strings.ToLower(strings.TrimSpace(raw)) {
	case "loading", "countdown", "running", "finishing", "finished", "spectating", "leave":
		return strings.ToLower(strings.TrimSpace(raw)), true
	default:
		return "", false
	}
}

func ValidateAndSanitizePush(p *PushPayload) error {
	p.SteamID = strings.TrimSpace(p.SteamID)
	if !IsValidSteamID(p.SteamID) {
		return ErrInvalidSteamID
	}
	p.RoomCode = NormalizeRoomCode(p.RoomCode)
	if p.RoomCode == "" {
		return ErrInvalidRoomCode
	}
	phase, ok := NormalizePhase(p.Phase)
	if !ok {
		return ErrInvalidPhase
	}
	p.Phase = phase

	p.OpponentSteamID = strings.TrimSpace(p.OpponentSteamID)
	if p.OpponentSteamID != "" && !IsValidSteamID(p.OpponentSteamID) {
		p.OpponentSteamID = ""
	}
	p.Winner = strings.TrimSpace(p.Winner)
	if p.Winner != "" && !IsValidSteamID(p.Winner) {
		p.Winner = ""
	}

	p.Format = clampInt(p.Format, 0, 2)
	p.Ascent = clampInt(p.Ascent, -1, 8)
	p.Route = clampInt(p.Route, 0, 16)
	p.Playstyle = clampInt(p.Playstyle, 0, 2)
	if p.SeedType != nil {
		st := *p.SeedType
		if st < 0 || st > 3 {
			p.SeedType = nil
		}
	}
	if p.Games != nil {
		g := clampInt(*p.Games, 0, 99999)
		p.Games = &g
	}
	p.Progress = clampProgress(p.Progress)
	p.Biome = sanitizeBiome(p.Biome)
	p.Deaths = clampInt(p.Deaths, 0, 99)
	if p.PeakMs < 0 || p.PeakMs > 12*60*60*1000 {
		p.PeakMs = 0
	}
	if p.StartedAtMs < 0 {
		p.StartedAtMs = 0
	}
	p.EndReason = sanitizeShortText(p.EndReason, 32)
	p.Name = sanitizeDisplayName(p.Name)
	p.Elo = clampInt(p.Elo, 0, 5000)

	p.Stamina = sanitizeStamina(p.Stamina)
	p.Inv = sanitizeInv(p.Inv)
	p.Splits = sanitizeSplits(p.Splits)
	if p.NadirEntryMs < 0 || p.NadirEntryMs > 12*60*60*1000 {
		p.NadirEntryMs = 0
	}
	p.SegmentWeights = sanitizeSegmentWeights(p.SegmentWeights)
	p.AffStats = sanitizeAffStats(p.AffStats)

	if p.OppHint != nil {
		p.OppHint.SteamID = strings.TrimSpace(p.OppHint.SteamID)
		if !IsValidSteamID(p.OppHint.SteamID) || p.OppHint.SteamID == p.SteamID {
			p.OppHint = nil
		} else {
			p.OppHint.Name = sanitizeDisplayName(p.OppHint.Name)
			p.OppHint.Elo = clampInt(p.OppHint.Elo, 0, 5000)
			p.OppHint.Progress = clampProgress(p.OppHint.Progress)
			p.OppHint.Stamina = clampInt(p.OppHint.Stamina, 0, 100)
			p.OppHint.Health = clampInt(p.OppHint.Health, 0, 100)
			p.OppHint.Biome = sanitizeBiome(p.OppHint.Biome)
			p.OppHint.Deaths = clampInt(p.OppHint.Deaths, 0, 99)
			if p.OppHint.PeakMs < 0 || p.OppHint.PeakMs > 12*60*60*1000 {
				p.OppHint.PeakMs = 0
			}
			p.OppHint.Splits = sanitizeSplits(p.OppHint.Splits)
			if p.OppHint.NadirEntryMs < 0 || p.OppHint.NadirEntryMs > 12*60*60*1000 {
				p.OppHint.NadirEntryMs = 0
			}
		}
	}
	return nil
}

func sanitizeSegmentWeights(raw []int) []int {
	if len(raw) < 2 || len(raw) > 9 || raw[0] != 0 {
		return nil
	}
	out := make([]int, len(raw))
	prev := -1
	for i, n := range raw {
		if n <= prev || n > 1000 {
			return nil
		}
		prev = n
		out[i] = n
	}
	if out[len(out)-1] != 1000 {
		return nil
	}
	return out
}

func clampInt(v, minV, maxV int) int {
	if v < minV {
		return minV
	}
	if v > maxV {
		return maxV
	}
	return v
}

func clampProgress(v float64) float64 {
	if math.IsNaN(v) || math.IsInf(v, 0) || v < 0 {
		return 0
	}
	if v > 1 {
		return 1
	}
	return math.Round(v*1000) / 1000
}

func sanitizeBiome(raw string) string {
	s := strings.ToUpper(strings.TrimSpace(raw))
	if s == "" || !biomeKeyPattern.MatchString(s) {
		return ""
	}
	return s
}

func biomeAdvanceRank(key string) int {
	switch strings.ToUpper(strings.TrimSpace(key)) {
	case "SHORE":
		return 0
	case "TROPICS", "ROOTS":
		return 1
	case "ALPINE", "MESA":
		return 2
	case "CALDERA", "GLOOM":
		return 3
	case "THE KILN", "KILN", "THE CITADEL", "CITADEL":
		return 4
	case "NADIR":
		return 5
	case "PEAK", "SUMMIT":
		return 6
	}
	return -1
}

// advanceBiome 只允许群系标识沿主山槽位单调前进, 拒绝下山高度回落造成的旧段回退。
func advanceBiome(cur, next string) string {
	if next == "" {
		return cur
	}
	if cur == "" {
		return next
	}
	cr, nr := biomeAdvanceRank(cur), biomeAdvanceRank(next)
	if cr >= 0 && nr >= 0 && nr < cr {
		return cur
	}
	return next
}

func sanitizeShortText(raw string, maxRunes int) string {
	s := strings.TrimSpace(raw)
	if s == "" {
		return ""
	}
	r := []rune(s)
	if len(r) > maxRunes {
		r = r[:maxRunes]
	}
	return string(r)
}

func sanitizeDisplayName(raw string) string {
	s := strings.TrimSpace(raw)
	if s == "" {
		return ""
	}
	var b strings.Builder
	count := 0
	for _, r := range s {
		if r < 32 || r == 127 {
			continue
		}
		b.WriteRune(r)
		count++
		if count >= 32 {
			break
		}
	}
	return strings.TrimSpace(b.String())
}

func sanitizeStamina(st *StaminaPayload) *StaminaPayload {
	if st == nil {
		return nil
	}
	out := &StaminaPayload{
		Main:      clampInt(st.Main, 0, 100),
		Extra:     clampInt(st.Extra, 0, 100),
		Invincible: st.Invincible,
	}
	if len(st.Aff) > 0 {
		clean := make(map[string]int, len(st.Aff))
		for k, v := range st.Aff {
			key := strings.ToLower(strings.TrimSpace(k))
			if _, ok := allowedStatusKeys[key]; !ok {
				continue
			}
			clamped := clampInt(v, 0, 100)
			if clamped > 0 {
				clean[key] = clamped
			}
		}
		if len(clean) > 0 {
			out.Aff = clean
		}
	}
	return out
}

func sanitizeAffStats(st *AffStatsPayload) *AffStatsPayload {
	if st == nil {
		return nil
	}
	out := &AffStatsPayload{
		Downs:  clampInt(st.Downs, 0, 999),
		Deaths: clampInt(st.Deaths, 0, 999),
	}
	if len(st.Aff) > 0 {
		clean := make(map[string]int, len(st.Aff))
		for k, v := range st.Aff {
			key := strings.ToLower(strings.TrimSpace(k))
			if key == "wt" {
				continue
			}
			if _, ok := allowedStatusKeys[key]; !ok {
				continue
			}
			clamped := clampInt(v, 0, 99999)
			if clamped > 0 {
				clean[key] = clamped
			}
		}
		if len(clean) > 0 {
			out.Aff = clean
		}
	}
	return out
}

func cloneAffStats(s *AffStatsPayload) *AffStatsPayload {
	if s == nil {
		return nil
	}
	cp := &AffStatsPayload{Downs: s.Downs, Deaths: s.Deaths}
	if len(s.Aff) > 0 {
		cp.Aff = make(map[string]int, len(s.Aff))
		for k, v := range s.Aff {
			cp.Aff[k] = v
		}
	}
	return cp
}

func sanitizeInv(inv *InvPayload) *InvPayload {
	if inv == nil {
		return nil
	}
	out := &InvPayload{
		Selected: clampInt(inv.Selected, -1, MaxSlots-1),
		HasBag:   inv.HasBag,
		Held:     sanitizeItemSlot(inv.Held),
	}
	if len(inv.Slots) > 0 {
		n := len(inv.Slots)
		if n > MaxSlots {
			n = MaxSlots
		}
		out.Slots = make([]*ItemSlot, n)
		for i := 0; i < n; i++ {
			out.Slots[i] = sanitizeItemSlot(inv.Slots[i])
		}
	}
	if len(inv.Bag) > 0 {
		n := len(inv.Bag)
		if n > MaxBagSlots {
			n = MaxBagSlots
		}
		out.Bag = make([]*ItemSlot, n)
		for i := 0; i < n; i++ {
			out.Bag[i] = sanitizeItemSlot(inv.Bag[i])
		}
	}
	return out
}

func sanitizeItemSlot(slot *ItemSlot) *ItemSlot {
	if slot == nil {
		return nil
	}
	key := strings.TrimSpace(slot.Key)
	if key == "" || !itemKeyPattern.MatchString(key) {
		return nil
	}
	var id *int
	if slot.ID != nil && *slot.ID >= 0 && *slot.ID <= 65535 {
		v := *slot.ID
		id = &v
	}
	uses := slot.Uses
	if uses < 0 || uses > 999 {
		uses = 0
	}
	var pct *int
	if slot.Percent != nil && *slot.Percent >= 0 && *slot.Percent <= 100 {
		v := *slot.Percent
		pct = &v
	}
	cook := slot.Cook
	if cook < 0 || cook > 12 {
		cook = 0
	}
	return &ItemSlot{
		ID:      id,
		Key:     key,
		Uses:    uses,
		Percent: pct,
		Cook:    cook,
	}
}

func sanitizeSplits(raw []SplitPoint) []SplitPoint {
	if len(raw) == 0 {
		return nil
	}
	n := len(raw)
	if n > MaxSplits {
		n = MaxSplits
	}
	out := make([]SplitPoint, 0, n)
	seen := make(map[string]struct{}, n)
	for i := 0; i < n; i++ {
		k := sanitizeBiome(raw[i].Key)
		if k == "" || raw[i].ElapsedMs <= 0 || raw[i].ElapsedMs > 12*60*60*1000 {
			continue
		}
		if _, dup := seen[k]; dup {
			continue
		}
		seen[k] = struct{}{}
		ne := raw[i].NadirEntryMs
		if k != "NADIR" || ne <= 0 || ne >= raw[i].ElapsedMs {
			ne = 0
		}
		out = append(out, SplitPoint{
			Key:          k,
			ElapsedMs:    raw[i].ElapsedMs,
			Estimated:    raw[i].Estimated,
			NoCampfire:   raw[i].NoCampfire || k == "NADIR",
			NadirEntryMs: ne,
		})
	}
	if len(out) == 0 {
		return nil
	}
	return out
}

func cloneStamina(s *StaminaPayload) *StaminaPayload {
	if s == nil {
		return nil
	}
	cp := &StaminaPayload{Main: s.Main, Extra: s.Extra, Invincible: s.Invincible}
	if len(s.Aff) > 0 {
		cp.Aff = make(map[string]int, len(s.Aff))
		for k, v := range s.Aff {
			cp.Aff[k] = v
		}
	}
	return cp
}

func cloneItemSlot(slot *ItemSlot) *ItemSlot {
	if slot == nil {
		return nil
	}
	cp := *slot
	if slot.ID != nil {
		v := *slot.ID
		cp.ID = &v
	}
	if slot.Percent != nil {
		v := *slot.Percent
		cp.Percent = &v
	}
	return &cp
}

func cloneInv(inv *InvPayload) *InvPayload {
	if inv == nil {
		return nil
	}
	cp := &InvPayload{Selected: inv.Selected, HasBag: inv.HasBag}
	if inv.Held != nil {
		cp.Held = cloneItemSlot(inv.Held)
	}
	if len(inv.Slots) > 0 {
		cp.Slots = make([]*ItemSlot, len(inv.Slots))
		for i, sl := range inv.Slots {
			cp.Slots[i] = cloneItemSlot(sl)
		}
	}
	if len(inv.Bag) > 0 {
		cp.Bag = make([]*ItemSlot, len(inv.Bag))
		for i, sl := range inv.Bag {
			cp.Bag[i] = cloneItemSlot(sl)
		}
	}
	return cp
}

func cloneSplits(sp []SplitPoint) []SplitPoint {
	if len(sp) == 0 {
		return nil
	}
	cp := make([]SplitPoint, len(sp))
	copy(cp, sp)
	return cp
}

// ComputeTier 与 shared/rating-rules.json / website/src/core/game.js 保持一致。
func ComputeTier(elo int) *TierView {
	switch {
	case elo >= 2000:
		return &TierView{Key: "sherpa"}
	case elo >= 1800:
		return &TierView{Key: "alpinist", Subdivision: "III"}
	case elo >= 1650:
		return &TierView{Key: "alpinist", Subdivision: "II"}
	case elo >= 1500:
		return &TierView{Key: "alpinist", Subdivision: "I"}
	case elo >= 1400:
		return &TierView{Key: "climber", Subdivision: "III"}
	case elo >= 1300:
		return &TierView{Key: "climber", Subdivision: "II"}
	case elo >= 1200:
		return &TierView{Key: "climber", Subdivision: "I"}
	case elo >= 1100:
		return &TierView{Key: "hiker", Subdivision: "III"}
	case elo >= 1000:
		return &TierView{Key: "hiker", Subdivision: "II"}
	case elo >= 900:
		return &TierView{Key: "hiker", Subdivision: "I"}
	case elo >= 800:
		return &TierView{Key: "scout", Subdivision: "III"}
	case elo >= 700:
		return &TierView{Key: "scout", Subdivision: "II"}
	case elo >= 600:
		return &TierView{Key: "scout", Subdivision: "I"}
	case elo >= 500:
		return &TierView{Key: "tenderfoot", Subdivision: "III"}
	case elo >= 400:
		return &TierView{Key: "tenderfoot", Subdivision: "II"}
	default:
		return &TierView{Key: "tenderfoot", Subdivision: "I"}
	}
}
