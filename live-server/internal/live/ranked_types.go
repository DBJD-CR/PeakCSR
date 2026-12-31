package live

import (
	"encoding/json"
	"math"
	"strings"
)

const (
	// PCSR 房间魔数基址 (与 src/Core/Rules/RoomMagicCodec.cs 保持一致)
	rankedMagicBaseMs = 150000
	// 魔数区段 (3 种玩法 * 60, 结构非法的洞位不算合法魔数)
	rankedMagicSpanMs = 180
	// 魔数房间的默认收尾时长: 客户端按 30s 展示, 服务端同步用 30s
	rankedDefaultAutoEndMs = 30000
	// 双方就绪后的倒计时时长
	rankedCountdownMs = 3000
	// 最大房间数 (内存保护)
	maxRankedRooms = 512
)

// rankedRaceJSON 与 RankedPeak.Services.RaceService.ParseState 的 race 字段严格对齐。
type rankedRaceJSON struct {
	InviteCode        string          `json:"inviteCode"`
	HostSteamID       string          `json:"hostSteamId"`
	Mode              string          `json:"mode"`
	Seed              int             `json:"seed"`
	LevelIndex        int             `json:"levelIndex"`
	Ascent            int             `json:"ascent"`
	Route             int             `json:"route"`
	MaxPlayers        int             `json:"maxPlayers"`
	AutoStart         bool            `json:"autoStart"`
	GhostsVisible     bool            `json:"ghostsVisible"`
	SpectatorsAllowed bool            `json:"spectatorsAllowed"`
	SecretSeed        bool            `json:"secretSeed"`
	Status            string          `json:"status"`
	StartAt           *int64          `json:"startAt,omitempty"`
	AutoEndMs         int             `json:"autoEndMs"`
	EndAt             *int64          `json:"endAt,omitempty"`
	CustomRules       json.RawMessage `json:"customRules"`
	VoiceChat         bool            `json:"voiceChat"`
	ReviveDead        bool            `json:"reviveDead"`
	VoiceRegion       any             `json:"voiceRegion"`
	IsPublic          bool            `json:"isPublic"`
	// HasSpectators: 供 PCSR 客户端决定是否上报幽灵渲染字段; 旧客户端忽略
	HasSpectators bool `json:"hasSpectators"`
}

// rankedParticipantJSON 与 RaceService.ParseState 的 participants 字段对齐。
type rankedParticipantJSON struct {
	SteamID        string   `json:"steamId"`
	PlayerName     string   `json:"playerName"`
	State          string   `json:"state"`
	Role           string   `json:"role"`
	Removed        bool     `json:"removed,omitempty"`
	Rank           *int     `json:"rank,omitempty"`
	TotalMs        *int64   `json:"totalMs,omitempty"`
	Deaths         int      `json:"deaths,omitempty"`
	// LiveStale: 仅内部核验快照下发, 表示该选手运行中但超过 45 秒无任何 HTTP/WS 活跃 (杀进程强退特征)
	LiveStale      bool     `json:"liveStale,omitempty"`
	// FinishReason: completed / died / aborted / timeout, 区分主动投降与收房超时 dnf
	FinishReason   string   `json:"finishReason,omitempty"`
	Progress       float64  `json:"progress,omitempty"`
	Stamina        *float64 `json:"stamina,omitempty"`
	ExtraStamina   *float64 `json:"extraStamina,omitempty"`
	HandItem       *int     `json:"handItem,omitempty"`
	TopStatus      *int     `json:"topStatus,omitempty"`
	Belt           []int    `json:"belt,omitempty"`
	BackpackType   *int     `json:"backpackType,omitempty"`
	BackpackSlots  *int     `json:"backpackSlots,omitempty"`
	Pack           []int    `json:"pack,omitempty"`
	// LastSeenAt: 该参与者最近一次 HTTP/WS 活跃的服务端 Unix 毫秒时间, 供客户端在 WS 抖动时交叉验证对手是否仍在线
	LastSeenAt     int64    `json:"lastSeenAt,omitempty"`
	HiddenProgress bool     `json:"-"`
}

type rankedSnapshot struct {
	ServerNow    int64                   `json:"serverNow"`
	HostToken    string                  `json:"hostToken,omitempty"`
	Race         rankedRaceJSON          `json:"race"`
	Participants []rankedParticipantJSON `json:"participants"`
}

type rankedStateMsg struct {
	T            string                  `json:"t"`
	ServerNow    int64                   `json:"serverNow"`
	Race         rankedRaceJSON          `json:"race"`
	Participants []rankedParticipantJSON `json:"participants"`
}

type rankedSlotJSON struct {
	Slot    int    `json:"slot"`
	Name    string `json:"name"`
	SteamID string `json:"steamId"`
}

type rankedLookJSON struct {
	Slot int    `json:"slot"`
	D    string `json:"d"`
}

type rankedPlacedJSON struct {
	Slot int    `json:"slot"`
	ID   string `json:"id"`
	D    string `json:"d"`
}

// rankedHelloMsg 同时携带 hello 字段与完整对局快照:
// 客户端的 hello 处理会直接走 ServerState -> RaceService.ApplyState, 必须含 race/participants。
type rankedHelloMsg struct {
	T             string                  `json:"t"`
	Slot          int                     `json:"slot"`
	GhostsVisible bool                    `json:"ghostsVisible"`
	Slots         []rankedSlotJSON        `json:"slots"`
	Looks         []rankedLookJSON        `json:"looks"`
	Placed        []rankedPlacedJSON      `json:"placed"`
	ServerNow     int64                   `json:"serverNow"`
	Race          rankedRaceJSON          `json:"race"`
	Participants  []rankedParticipantJSON `json:"participants"`
}

type rankedLobbyParticipant struct {
	SteamID string `json:"steamId"`
	Name    string `json:"name"`
}

type rankedLobbyEntry struct {
	InviteCode        string                   `json:"inviteCode"`
	HostName          string                   `json:"hostName,omitempty"`
	Participants      []rankedLobbyParticipant `json:"participants,omitempty"`
	Status            string                   `json:"status"`
	Players           int                      `json:"players"`
	MaxPlayers        int                      `json:"maxPlayers"`
	Spectators        int                      `json:"spectators"`
	SpectatorsAllowed bool                     `json:"spectatorsAllowed"`
	LevelIndex        *int                     `json:"levelIndex,omitempty"`
	SecretSeed        bool                     `json:"secretSeed"`
	Ascent            int                      `json:"ascent"`
	Route             int                      `json:"route"`
	GhostsVisible     bool                     `json:"ghostsVisible"`
	AutoEndMs         int                      `json:"autoEndMs"`
	VoiceChat         bool                     `json:"voiceChat"`
	VoiceRegion       any                      `json:"voiceRegion"`
	ReviveDead        bool                     `json:"reviveDead"`
	CustomRules       int                      `json:"customRules"`
	GameVersion       string                   `json:"gameVersion,omitempty"`
	Compatible        bool                     `json:"compatible"`
}

// PCSR 魔数房双人开赛门槛的默认英文提示 (新版客户端会走 code 本地化)
const rankedDefaultNeedOpponentMsg = "PCSR ranked rooms need at least 2 players"

type rankedRequest struct {
	SteamID string `json:"steamId"`
	// 建房请求(RaceService.CreateRace)用 hostSteamId 而不是 steamId
	HostSteamID       string          `json:"hostSteamId"`
	PlayerName        string          `json:"playerName"`
	Mode              string          `json:"mode"`
	Seed              int             `json:"seed"`
	LevelIndex        int             `json:"levelIndex"`
	Ascent            int             `json:"ascent"`
	Route             int             `json:"route"`
	MaxPlayers        int             `json:"maxPlayers"`
	AutoStart         bool            `json:"autoStart"`
	GhostsVisible     bool            `json:"ghostsVisible"`
	SecretSeed        bool            `json:"secretSeed"`
	SpectatorsAllowed bool            `json:"spectatorsAllowed"`
	AutoEndMs         int             `json:"autoEndMs"`
	VoiceChat         bool            `json:"voiceChat"`
	VoiceRegion       string          `json:"voiceRegion"`
	ReviveDead        bool            `json:"reviveDead"`
	CustomRules       json.RawMessage `json:"customRules"`
	GameVersion       string          `json:"gameVersion"`
	MapSetHash        string          `json:"mapSetHash"`
	IsPublic          *bool           `json:"isPublic"`
	HostToken         string          `json:"hostToken"`
	Target            string          `json:"target"`
	Ban               bool            `json:"ban"`
	BannedIDs         []string        `json:"bannedIds"`
	Result            string          `json:"result"`
	TotalMs           int64           `json:"totalMs"`
	Deaths            int             `json:"deaths"`
	Progress          float64         `json:"progress"`
}

// parsePcsrMagic 与客户端 RoomMagicCodec.TryParseCore 结构完全一致:
// 只落在区段内还不够, 赛制/天阶/计分槽位必须自洽, 防止普通房随便填个 150xxx 混进 PCSR 池。
func parsePcsrMagic(autoEndMs int) (rated bool, ok bool) {
	offset := autoEndMs - rankedMagicBaseMs
	if offset < 0 || offset >= rankedMagicSpanMs {
		return false, false
	}
	within := offset % 60
	rated = within < 30
	eff := within
	if !rated {
		eff = within - 30
	}
	fmtIdx := eff / 10
	ascent := (eff % 10) - 1
	if fmtIdx < 0 || fmtIdx > 2 {
		return false, false
	}
	switch fmtIdx {
	case 0:
		return rated, ascent >= -1 && ascent <= 0
	case 1:
		return rated, ascent >= 1 && ascent <= 8
	default:
		return rated, ascent >= -1 && ascent <= 8
	}
}

func isPcsrMagic(autoEndMs int) bool {
	_, ok := parsePcsrMagic(autoEndMs)
	return ok
}

func effectiveAutoEndMs(autoEndMs int) int64 {
	if isPcsrMagic(autoEndMs) {
		return rankedDefaultAutoEndMs
	}
	if autoEndMs <= 0 {
		return 0
	}
	if autoEndMs > 600000 {
		return 600000
	}
	return int64(autoEndMs)
}

func round3(v float64) float64 {
	if math.IsNaN(v) || math.IsInf(v, 0) {
		return 0
	}
	return math.Round(v*1000) / 1000
}

func clampRankedProgress(v float64) float64 {
	if math.IsNaN(v) || math.IsInf(v, 0) || v < 0 {
		return 0
	}
	if v > 1 {
		return 1
	}
	return round3(v)
}

// normalizeCustomRules 清洗客户端上报的自定义规则, 空对象/null 统一为 nil
func normalizeCustomRules(raw json.RawMessage) (json.RawMessage, int) {
	trimmed := strings.TrimSpace(string(raw))
	if trimmed == "" || trimmed == "null" || trimmed == "{}" {
		return nil, 0
	}
	var parsed struct {
		Items    map[string]int `json:"items"`
		Settings map[string]int `json:"settings"`
	}
	if err := json.Unmarshal(raw, &parsed); err != nil {
		return nil, 0
	}
	count := len(parsed.Items) + len(parsed.Settings)
	if count == 0 {
		return nil, 0
	}
	// 规整为固定形状, 避免透传任意大 JSON
	clean, err := json.Marshal(map[string]any{
		"items":    parsed.Items,
		"settings": parsed.Settings,
	})
	if err != nil {
		return nil, 0
	}
	return clean, count
}
