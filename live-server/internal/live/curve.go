package live

import (
	"math"
	"regexp"
)

// 攀爬曲线: 记录每位选手"开赛后经过毫秒 → 进度千分比"的时间序列, 供网页观战端绘制攀爬曲线。
//
// 严守盲打防剧透红线: 只存进度比例与相对时间, 不含坐标 / seed / 未到达路线。
// 仅在内存中保留, 随对局被清理时一并释放, 不落盘。
const (
	// 单人内存采样上限; 超出后整体抽稀并把采样间隔翻倍, 内存有界且全程覆盖
	MaxCurvePoints = 1800
	// 对外输出的曲线点数上限 (网页端轮询, 控制单次响应体积)
	MaxCurveOutPoints = 360

	// 单人内存事件上限 (死亡/石化/倒地)
	MaxCurveEvents = 32

	curveBaseGapMs   int64 = 1500
	curveMinJumpPerm       = 10
	curveMaxElapsed  int64 = 12 * 60 * 60 * 1000
	downEventGapMs   int64 = 10_000
	petEventGapMs    int64 = 15_000
	// 石化事件: 额外体力条占满 (100%) 才触发
	petEventThresh = 100
)

var matchIDPattern = regexp.MustCompile(`^m_[0-9a-f]{12}$`)

type curvePoint struct {
	t int64 // 开赛后经过的毫秒
	p int   // 进度千分比 0..1000
}

type curveEvent struct {
	kind string // "death" | "petrify" | "down"
	t    int64
	p    int
}

// CurveEventView 是对外输出的曲线事件节点。
type CurveEventView struct {
	Kind string `json:"k"`
	T    int64  `json:"t"`
	P    int    `json:"p"`
}

// CurvePlayerView 是单个选手的曲线, points 为 [[t, p], ...]。
type CurvePlayerView struct {
	SteamID string           `json:"steamId"`
	Points  [][2]int64       `json:"points"`
	Events  []CurveEventView `json:"events,omitempty"`
}

// CurveView 是 GET /api/live/curve 的响应体。
type CurveView struct {
	OK        bool              `json:"ok"`
	ID        string            `json:"id"`
	State     string            `json:"state"`
	ServerNow int64             `json:"serverNow"`
	StartedAt int64             `json:"startedAt,omitempty"`
	Players   []CurvePlayerView `json:"players"`
}

func IsValidMatchID(id string) bool {
	return matchIDPattern.MatchString(id)
}

// recordCurveEvents 在对局进行中检测并记录 死亡 / 石化 / 倒地 边缘事件。
func recordCurveEvents(m *liveMatch, slot *playerSlot, nowMs int64, progress float64, prevDeaths int, prevDown bool, prevPet int) {
	if m == nil || slot == nil || m.startedAt <= 0 {
		return
	}
	if m.state != "running" && m.state != "finishing" && m.state != "finished" {
		return
	}
	t := nowMs - m.startedAt
	if t <= 0 || t > curveMaxElapsed {
		return
	}
	p := clampPermille(progress)

	if slot.deaths > prevDeaths {
		appendCurveEvent(slot, "death", t, p)
	}
	if slot.down && !prevDown && (slot.lastDownEvT == 0 || t-slot.lastDownEvT >= downEventGapMs) {
		appendCurveEvent(slot, "down", t, p)
		slot.lastDownEvT = t
	}
	if slot.lastPetPct >= petEventThresh && prevPet < petEventThresh && (slot.lastPetEvT == 0 || t-slot.lastPetEvT >= petEventGapMs) {
		appendCurveEvent(slot, "petrify", t, p)
		slot.lastPetEvT = t
	}
}

func appendCurveEvent(slot *playerSlot, kind string, t int64, p int) {
	if len(slot.events) >= MaxCurveEvents {
		return
	}
	slot.events = append(slot.events, curveEvent{kind: kind, t: t, p: p})
}

func clampPermille(progress float64) int {
	if math.IsNaN(progress) || math.IsInf(progress, 0) {
		return 0
	}
	p := int(math.Round(progress * 1000))
	if p < 0 {
		return 0
	}
	if p > 1000 {
		return 1000
	}
	return p
}

// recordCurveSample 在对局进行中为某个选手追加一个采样点。
// 调用方需持有 hub 写锁。
func recordCurveSample(m *liveMatch, slot *playerSlot, nowMs int64, progress float64) {
	if m == nil || slot == nil || slot.curveSealed {
		return
	}
	if m.startedAt <= 0 || (m.state != "running" && m.state != "finishing") {
		return
	}
	t := nowMs - m.startedAt
	if t <= 0 || t > curveMaxElapsed {
		return
	}
	if math.IsNaN(progress) || math.IsInf(progress, 0) {
		return
	}
	p := int(math.Round(progress * 1000))
	if p < 0 {
		p = 0
	}
	if p > 1000 {
		p = 1000
	}
	appendCurvePoint(slot, t, p)
}

func appendCurvePoint(slot *playerSlot, t int64, p int) {
	gap := slot.curveGapMs
	if gap <= 0 {
		gap = curveBaseGapMs
		slot.curveGapMs = gap
	}
	if n := len(slot.curve); n > 0 {
		last := slot.curve[n-1]
		if t <= last.t {
			return
		}
		// 间隔太短且进度几乎没变就不记, 进度大幅跳变时放宽
		if t-last.t < gap && abs(p-last.p) < curveMinJumpPerm {
			return
		}
	}
	slot.curve = append(slot.curve, curvePoint{t: t, p: p})
	if len(slot.curve) > MaxCurvePoints {
		decimateCurve(slot)
	}
}

// decimateCurve 丢弃奇数下标的点 (保留首尾), 并把后续采样间隔翻倍。
func decimateCurve(slot *playerSlot) {
	src := slot.curve
	out := make([]curvePoint, 0, len(src)/2+2)
	for i := 0; i < len(src); i += 2 {
		out = append(out, src[i])
	}
	if last := src[len(src)-1]; out[len(out)-1] != last {
		out = append(out, last)
	}
	slot.curve = out
	slot.curveGapMs *= 2
}

// sealCurveAtPeak 在选手登顶后用权威用时补一个 100% 终点, 之后不再采样。
func sealCurveAtPeak(slot *playerSlot) {
	if slot == nil || slot.curveSealed || slot.peakMs <= 0 {
		return
	}
	c := slot.curve
	// 终点必须晚于最后一个采样, 否则丢掉越过终点的采样 (权威用时优先)
	for len(c) > 0 && c[len(c)-1].t >= slot.peakMs {
		c = c[:len(c)-1]
	}
	c = append(c, curvePoint{t: slot.peakMs, p: 1000})
	slot.curve = c
	slot.curveSealed = true
}

// downsampleCurve 等距抽稀到 max 点内, 首尾必保留, 返回可直接 JSON 序列化的 [[t,p],...]。
func downsampleCurve(src []curvePoint, max int) [][2]int64 {
	n := len(src)
	if n == 0 {
		return [][2]int64{}
	}
	take := n
	if take > max {
		take = max
	}
	out := make([][2]int64, 0, take)
	if take == n {
		for _, pt := range src {
			out = append(out, [2]int64{pt.t, int64(pt.p)})
		}
		return out
	}
	for i := 0; i < take; i++ {
		idx := int(math.Round(float64(i) * float64(n-1) / float64(take-1)))
		pt := src[idx]
		out = append(out, [2]int64{pt.t, int64(pt.p)})
	}
	return out
}

// CurveSnapshot 返回某场已公开对局的双方攀爬曲线; 对局不存在或未公开时 ok=false。
func (h *Hub) CurveSnapshot(matchID string) (CurveView, bool) {
	h.mu.RLock()
	defer h.mu.RUnlock()

	code, ok := h.roomByID[matchID]
	if !ok {
		return CurveView{}, false
	}
	m, ok := h.matches[code]
	if !ok || !m.published {
		return CurveView{}, false
	}

	players := make([]CurvePlayerView, 0, len(m.playerOrder))
	for _, sid := range m.playerOrder {
		slot := m.players[sid]
		if slot == nil {
			continue
		}
		var evs []CurveEventView
		if len(slot.events) > 0 {
			evs = make([]CurveEventView, len(slot.events))
			for i, e := range slot.events {
				evs[i] = CurveEventView{Kind: e.kind, T: e.t, P: e.p}
			}
		}
		players = append(players, CurvePlayerView{
			SteamID: slot.steamID,
			Points:  downsampleCurve(slot.curve, MaxCurveOutPoints),
			Events:  evs,
		})
	}
	return CurveView{
		OK:        true,
		ID:        m.id,
		State:     m.state,
		ServerNow: h.nowFn().UnixMilli(),
		StartedAt: m.startedAt,
		Players:   players,
	}, true
}

func abs(v int) int {
	if v < 0 {
		return -v
	}
	return v
}
