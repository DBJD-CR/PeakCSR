package live

import (
	"encoding/binary"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

func TestRankedCreateJoinStartLifecycle(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	hostID := "76561198000000001"
	guestID := "76561198000000002"
	_, snap, err := hub.CreateRoom(&rankedRequest{
		HostSteamID:       hostID,
		PlayerName:        "Host",
		Seed:              123456,
		LevelIndex:        3,
		Ascent:            2,
		Route:             0,
		MaxPlayers:        2,
		AutoStart:         false,
		GhostsVisible:     true,
		SecretSeed:        true,
		SpectatorsAllowed: true,
		AutoEndMs:         rankedMagicBaseMs + 21,
		GameVersion:       "3.2.0",
		MapSetHash:        "hashA",
	}, now)
	if err != nil {
		t.Fatalf("create room: %v", err)
	}
	var hostSnap rankedSnapshot
	if err := json.Unmarshal(snap, &hostSnap); err != nil {
		t.Fatalf("unmarshal host snapshot: %v", err)
	}
	if hostSnap.Race.InviteCode == "" || hostSnap.HostToken == "" {
		t.Fatalf("expected invite code and host token, got %+v", hostSnap)
	}
	if hostSnap.Race.HasSpectators {
		t.Fatalf("fresh room should not have spectators")
	}
	code := hostSnap.Race.InviteCode

	// 大厅列表包含刚建的公开房
	var lobbies struct {
		Lobbies []rankedLobbyEntry `json:"lobbies"`
		Total   int                `json:"total"`
	}
	if err := json.Unmarshal(hub.LobbiesJSON("hashA", now), &lobbies); err != nil {
		t.Fatalf("unmarshal lobbies: %v", err)
	}
	if lobbies.Total != 1 || len(lobbies.Lobbies) != 1 || lobbies.Lobbies[0].InviteCode != code {
		t.Fatalf("unexpected lobbies: %+v", lobbies)
	}
	if lobbies.Lobbies[0].AutoEndMs != rankedMagicBaseMs+21 {
		t.Fatalf("autoEndMs magic must be preserved for PCSR matching, got %d", lobbies.Lobbies[0].AutoEndMs)
	}

	// 版本不一致拒绝加入
	if _, err := hub.Join(code, &rankedRequest{SteamID: guestID, PlayerName: "Guest", GameVersion: "3.1.0", MapSetHash: "hashA"}, now); err == nil {
		t.Fatalf("expected version mismatch rejection")
	}
	// 正常加入
	joinSnap, err := hub.Join(code, &rankedRequest{SteamID: guestID, PlayerName: "Guest", GameVersion: "3.2.0", MapSetHash: "hashA"}, now)
	if err != nil {
		t.Fatalf("join: %v", err)
	}
	var guestSnap rankedSnapshot
	if err := json.Unmarshal(joinSnap, &guestSnap); err != nil {
		t.Fatalf("unmarshal join snapshot: %v", err)
	}
	if len(guestSnap.Participants) != 2 {
		t.Fatalf("expected 2 participants, got %d", len(guestSnap.Participants))
	}
	if guestSnap.HostToken != "" {
		t.Fatalf("guest must not receive hostToken")
	}

	// 非房主不能开赛
	if _, err := hub.Start(code, guestID, now); err != errOnlyHost {
		t.Fatalf("expected errOnlyHost, got %v", err)
	}
	// 房主开赛 → loading
	if _, err := hub.Start(code, hostID, now); err != nil {
		t.Fatalf("start: %v", err)
	}
	if _, err := hub.RaceReady(code, hostID, now); err != nil {
		t.Fatalf("host ready: %v", err)
	}
	if _, err := hub.RaceReady(code, guestID, now); err != nil {
		t.Fatalf("guest ready: %v", err)
	}
	// 双方就绪 → countdown (startAt = now+3s)
	snapMap, ok := hub.SnapshotJSON(code, hostID, now)
	if !ok {
		t.Fatalf("snapshot missing")
	}
	var afterReady rankedSnapshot
	_ = json.Unmarshal(snapMap, &afterReady)
	if afterReady.Race.Status != "countdown" || afterReady.Race.StartAt == nil {
		t.Fatalf("expected countdown with startAt, got status=%s startAt=%v", afterReady.Race.Status, afterReady.Race.StartAt)
	}
	// countdown 期间也要出现在大厅列表, 供玩家点「观战」
	if err := json.Unmarshal(hub.LobbiesJSON("hashA", now), &lobbies); err != nil {
		t.Fatalf("unmarshal lobbies: %v", err)
	}
	if lobbies.Total != 1 || lobbies.Lobbies[0].InviteCode != code || lobbies.Lobbies[0].Status != "countdown" {
		t.Fatalf("countdown room should be listed for spectating: %+v", lobbies)
	}
	// 推进到 running
	advance := time.UnixMilli(*afterReady.Race.StartAt).Add(time.Millisecond)
	hub.mu.Lock()
	hub.advanceRoomLocked(hub.rooms[code], advance)
	hub.mu.Unlock()
	snapMap, _ = hub.SnapshotJSON(code, hostID, advance)
	var running rankedSnapshot
	_ = json.Unmarshal(snapMap, &running)
	if running.Race.Status != "running" {
		t.Fatalf("expected running, got %s", running.Race.Status)
	}
	// running 且允许观战的公开房同样要出现在大厅列表
	if err := json.Unmarshal(hub.LobbiesJSON("hashA", now), &lobbies); err != nil {
		t.Fatalf("unmarshal lobbies: %v", err)
	}
	if lobbies.Total != 1 || lobbies.Lobbies[0].InviteCode != code || lobbies.Lobbies[0].Status != "running" {
		t.Fatalf("running room with spectators allowed should be listed: %+v", lobbies)
	}
	// 房主完赛 → 首个 finish 开启 autoEnd, 但 running 仍持续 (对手未完赛)
	if _, err := hub.Finish(code, &rankedRequest{SteamID: hostID, Result: "Completed", TotalMs: 120000}, advance); err != nil {
		t.Fatalf("finish host: %v", err)
	}
	snapMap, _ = hub.SnapshotJSON(code, hostID, advance)
	var afterHostFinish rankedSnapshot
	_ = json.Unmarshal(snapMap, &afterHostFinish)
	if afterHostFinish.Race.EndAt == nil {
		t.Fatalf("expected endAt set after first finish")
	}
	if afterHostFinish.Race.Status != "running" {
		t.Fatalf("room should stay running until all done, got %s", afterHostFinish.Race.Status)
	}
	// 客方完赛 → 3 秒后 finished
	if _, err := hub.Finish(code, &rankedRequest{SteamID: guestID, Result: "Completed", TotalMs: 121000}, advance); err != nil {
		t.Fatalf("finish guest: %v", err)
	}
	hub.mu.Lock()
	r := hub.rooms[code]
	hub.advanceRoomLocked(r, advance.Add(4*time.Second))
	hub.mu.Unlock()
	snapMap, _ = hub.SnapshotJSON(code, hostID, advance.Add(4*time.Second))
	var finished rankedSnapshot
	_ = json.Unmarshal(snapMap, &finished)
	if finished.Race.Status != "finished" {
		t.Fatalf("expected finished, got %s", finished.Race.Status)
	}
	// finished 的房间不再出现在大厅列表
	if err := json.Unmarshal(hub.LobbiesJSON("hashA", now), &lobbies); err != nil {
		t.Fatalf("unmarshal lobbies: %v", err)
	}
	if lobbies.Total != 0 {
		t.Fatalf("finished room must not be listed: %+v", lobbies)
	}
}

// 进行中的公开房仅在允许观战时才出现在大厅列表
func TestLobbiesRunningRoomRespectsSpectatorsAllowed(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	makeRunning := func(hostID, guestID string, spectatorsAllowed bool) string {
		_, snap, err := hub.CreateRoom(&rankedRequest{
			HostSteamID:       hostID,
			PlayerName:        "Host",
			Seed:              123456,
			LevelIndex:        2,
			Ascent:            1,
			MaxPlayers:        2,
			GhostsVisible:     true,
			SecretSeed:        true,
			SpectatorsAllowed: spectatorsAllowed,
			AutoEndMs:         rankedMagicBaseMs + 7,
			GameVersion:       "3.2.0",
			MapSetHash:        "hashA",
		}, now)
		if err != nil {
			t.Fatalf("create room: %v", err)
		}
		var hostSnap rankedSnapshot
		if err := json.Unmarshal(snap, &hostSnap); err != nil {
			t.Fatalf("unmarshal: %v", err)
		}
		code := hostSnap.Race.InviteCode
		if _, err := hub.Join(code, &rankedRequest{SteamID: guestID, PlayerName: "Guest", GameVersion: "3.2.0", MapSetHash: "hashA"}, now); err != nil {
			t.Fatalf("join: %v", err)
		}
		if _, err := hub.Start(code, hostID, now); err != nil {
			t.Fatalf("start: %v", err)
		}
		if _, err := hub.RaceReady(code, hostID, now); err != nil {
			t.Fatalf("host ready: %v", err)
		}
		if _, err := hub.RaceReady(code, guestID, now); err != nil {
			t.Fatalf("guest ready: %v", err)
		}
		snapMap, _ := hub.SnapshotJSON(code, hostID, now)
		var cur rankedSnapshot
		_ = json.Unmarshal(snapMap, &cur)
		if cur.Race.StartAt == nil {
			t.Fatalf("expected startAt after both ready")
		}
		advance := time.UnixMilli(*cur.Race.StartAt).Add(time.Millisecond)
		hub.mu.Lock()
		hub.advanceRoomLocked(hub.rooms[code], advance)
		hub.mu.Unlock()
		return code
	}

	openCode := makeRunning("76561198000000101", "76561198000000102", true)
	closedCode := makeRunning("76561198000000103", "76561198000000104", false)

	var lobbies struct {
		Lobbies []rankedLobbyEntry `json:"lobbies"`
		Total   int                `json:"total"`
	}
	if err := json.Unmarshal(hub.LobbiesJSON("hashA", now), &lobbies); err != nil {
		t.Fatalf("unmarshal lobbies: %v", err)
	}
	got := make(map[string]rankedLobbyEntry, len(lobbies.Lobbies))
	for _, e := range lobbies.Lobbies {
		got[e.InviteCode] = e
	}
	open, ok := got[openCode]
	if !ok || open.Status != "running" || !open.SpectatorsAllowed {
		t.Fatalf("running room with spectators allowed must be listed: %+v", open)
	}
	if _, ok := got[closedCode]; ok {
		t.Fatalf("running room with spectators disabled must stay hidden")
	}
}

func TestDecodeAndFilterSample(t *testing.T) {
	// 构造一个带 Time/Progress/Position/Pose/State/Flags 的完整样本帧
	mask := 1 | 2 | 4 | 0x2000 | 0x200 | 0x800
	total := 2
	for i := 0; i < 14; i++ {
		if mask&(1<<i) != 0 {
			total += rankedFieldBytes[i]
		}
	}
	raw := make([]byte, 1+total)
	raw[0] = 1
	binary.LittleEndian.PutUint16(raw[1:3], uint16(mask))
	pos := 3
	binary.LittleEndian.PutUint32(raw[pos:pos+4], 4321)
	pos += 4
	binary.LittleEndian.PutUint16(raw[pos:pos+2], 32768)
	pos += 2
	pos += 12    // position (field 2)
	raw[pos] = 3 // State = running (field 9)
	pos++
	raw[pos] = 0x80 // flags (field 11)
	pos++
	pos += 74 // pose (field 13, 排在 flags 之后)

	full, stripped, info, ok := decodeAndFilterSample(raw)
	if !ok {
		t.Fatalf("expected valid sample")
	}
	if len(full) != total {
		t.Fatalf("full len %d != %d", len(full), total)
	}
	if !info.hasProgress || info.progress != 32768 {
		t.Fatalf("progress parse failed: %+v", info)
	}
	if !info.hasState || info.state != 3 {
		t.Fatalf("state parse failed: %+v", info)
	}
	newMask := binary.LittleEndian.Uint16(stripped[:2])
	if newMask&4 != 0 || newMask&0x2000 != 0 {
		t.Fatalf("position/pose should be stripped, mask=0x%x", newMask)
	}
	if newMask&1 == 0 || newMask&2 == 0 || newMask&0x200 == 0 || newMask&0x800 == 0 {
		t.Fatalf("required fields missing after filter, mask=0x%x", newMask)
	}
	if len(stripped) >= len(full) {
		t.Fatalf("expected stripped frame smaller: %d vs %d", len(stripped), len(full))
	}
}

// 中途加入的观战者必须立即收到含全部已知字段的合成帧, 否则差分帧里未变化的进度会一直停在 0
func TestRankedPrimingFramesForLateSpectator(t *testing.T) {
	room := &rankedRoom{}
	racer := &rankedParticipant{steamID: "76561198000000001", slot: 0}
	// 首帧带 progress(字段1) + state(字段9) + 位置(字段2)
	racer.lastFields[1] = []byte{0x00, 0x80}
	racer.lastFields[9] = []byte{3}
	racer.lastFields[2] = make([]byte, 12)
	room.participants = map[string]*rankedParticipant{racer.steamID: racer}

	spectator := &rankedConn{
		room:       room,
		steamID:    "76561198000000099",
		slot:       2,
		spectating: true,
		send:       make(chan wsOutMsg, 4),
		closed:     make(chan struct{}),
	}
	sendPrimingFramesLocked(room, spectator)

	select {
	case msg := <-spectator.send:
		if len(msg.binary) < 5 || msg.binary[0] != 2 || msg.binary[1] != 1 {
			t.Fatalf("unexpected bundle header: %v", msg.binary)
		}
		if msg.binary[2] != 0 {
			t.Fatalf("bundle slot should be 0, got %d", msg.binary[2])
		}
		// bundle 体是 [mask(2 LE)][fields...], 前面补 1 复用样本解析器
		sampleRaw := append([]byte{1}, msg.binary[3:]...)
		full, stripped, info, ok := decodeAndFilterSample(sampleRaw)
		if !ok || len(full) == 0 || len(stripped) == 0 {
			t.Fatalf("invalid priming frame")
		}
		if !info.hasProgress || info.progress != 0x8000 {
			t.Fatalf("priming frame missing progress: %+v", info)
		}
		if !info.hasState || info.state != 3 {
			t.Fatalf("priming frame missing state: %+v", info)
		}
		mask := binary.LittleEndian.Uint16(msg.binary[3:5])
		// 观战者需要 ghost 字段, 应保留位置字段 (bit 2)
		if mask&4 == 0 {
			t.Fatalf("spectator priming frame should retain position field, mask=0x%x", mask)
		}
	default:
		t.Fatalf("late spectator received no priming frame")
	}
}

func TestRankedHandlerHTTPAndWS(t *testing.T) {
	hub := NewRankedHub()
	defer hub.Close()
	handler := NewRankedHandler(hub, RankedConfig{TrustProxy: true, RequireKey: true})
	mux := http.NewServeMux()
	handler.RegisterRoutes(mux)
	srv := httptest.NewServer(mux)
	defer srv.Close()

	key := "FMP_2024_PEAK_CLIMB_AUTH_v1_7B8C9D2E"
	// allowlist 必须是 RANKED 客户端可解析的 {mods:[{guid}]} 结构
	resp, err := http.Get(srv.URL + "/ranked/mods/allowlist?key=" + key)
	if err != nil {
		t.Fatal(err)
	}
	var allow struct {
		Mods []struct {
			GUID string `json:"guid"`
		} `json:"mods"`
	}
	if err := json.NewDecoder(resp.Body).Decode(&allow); err != nil {
		t.Fatalf("allowlist json: %v", err)
	}
	resp.Body.Close()
	if len(allow.Mods) != len(rankedAllowedMods) || allow.Mods[0].GUID == "" {
		t.Fatalf("unexpected allowlist: %d entries", len(allow.Mods))
	}

	// 创建房间并验证 WS 握手 (含 /rp 前缀兼容由 main 层负责, 这里直连 /ranked)
	body := strings.NewReader(`{"steamId":"76561198000000001","playerName":"Host","seed":1,"levelIndex":2,"ascent":0,"route":0,"maxPlayers":2,"autoEnd":0,"autoEndMs":150021,"secretSeed":true,"ghostsVisible":true,"spectatorsAllowed":true,"isPublic":true,"gameVersion":"3.2.0","mapSetHash":"h"}`)
	req, _ := http.NewRequest(http.MethodPost, srv.URL+"/ranked/races", body)
	req.Header.Set("X-API-Key", key)
	resp, err = http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("create status %d", resp.StatusCode)
	}
	var snap rankedSnapshot
	_ = json.NewDecoder(resp.Body).Decode(&snap)
	resp.Body.Close()
	if snap.Race.InviteCode == "" || snap.HostToken == "" {
		t.Fatalf("bad create snapshot: %+v", snap)
	}

	// 未参与者的 WS 连接应被拒绝
	badReq, _ := http.NewRequest(http.MethodGet, srv.URL+"/ranked/races/"+snap.Race.InviteCode+"/live?steamId=76561198000000099", nil)
	badReq.Header.Set("X-API-Key", key)
	badResp, err := http.DefaultClient.Do(badReq)
	if err != nil {
		t.Fatal(err)
	}
	badResp.Body.Close()
	if badResp.StatusCode == http.StatusSwitchingProtocols {
		t.Fatalf("unexpected ws upgrade for non participant")
	}
}

// 房内系统播报与聊天隔离:
//   - 玩家进/离房要向其余连接广播 {"t":"sys","name":...,"k":"join"|"leave"}
//   - 观战者发言只发给观战者, 选手看不到
func TestRankedSysBroadcastAndSpectatorChatIsolation(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	_, snap, err := hub.CreateRoom(&rankedRequest{
		HostSteamID:       "76561198000000201",
		PlayerName:        "Alice",
		MaxPlayers:        2,
		SpectatorsAllowed: true,
		AutoEndMs:         rankedMagicBaseMs + 3,
		GameVersion:       "3.2.0",
		MapSetHash:        "hashA",
	}, now)
	if err != nil {
		t.Fatalf("create: %v", err)
	}
	var hostSnap rankedSnapshot
	if err := json.Unmarshal(snap, &hostSnap); err != nil {
		t.Fatalf("unmarshal: %v", err)
	}
	code := hostSnap.Race.InviteCode
	if _, err := hub.Spectate(code, &rankedRequest{SteamID: "76561198000000299", PlayerName: "Spec"}, now); err != nil {
		t.Fatalf("spectate: %v", err)
	}

	newConn := func(sid, name string, spectating bool) *rankedConn {
		return &rankedConn{
			ws:         &wsConn{closed: true},
			steamID:    sid,
			name:       name,
			spectating: spectating,
			send:       make(chan wsOutMsg, 64),
			closed:     make(chan struct{}),
		}
	}
	hostC := newConn("76561198000000201", "Alice", false)
	specC := newConn("76561198000000299", "Spec", false)

	hub.mu.Lock()
	r := hub.rooms[code]
	hostC.room = r
	specC.room = r
	r.conns[hostC.steamID] = hostC
	r.conns[specC.steamID] = specC
	hub.mu.Unlock()

	drain := func(c *rankedConn) []string {
		var out []string
		for {
			select {
			case m := <-c.send:
				out = append(out, string(m.text))
			default:
				return out
			}
		}
	}

	// 观战者发言: 只能送到观战者自己, 选手收不到
	hub.HandleText(specC, []byte(`{"t":"chat","m":"from spectator"}`))
	specMsgs := drain(specC)
	hostMsgs := drain(hostC)
	if len(specMsgs) != 1 || strings.Index(specMsgs[0], "from spectator") < 0 {
		t.Fatalf("spectator should receive own chat: %v", specMsgs)
	}
	if len(hostMsgs) != 0 {
		t.Fatalf("spectator chat leaked to player: %v", hostMsgs)
	}

	// 选手发言: 双方都要收到
	hub.HandleText(hostC, []byte(`{"t":"chat","m":"from player"}`))
	specMsgs = drain(specC)
	hostMsgs = drain(hostC)
	if len(hostMsgs) != 1 || strings.Index(hostMsgs[0], "from player") < 0 {
		t.Fatalf("player chat should reach player: %v", hostMsgs)
	}
	if len(specMsgs) != 1 || strings.Index(specMsgs[0], "from player") < 0 {
		t.Fatalf("player chat should reach spectator: %v", specMsgs)
	}

	// 离房应向剩余连接广播 sys leave
	hub.Leave(code, specC.steamID, now)
	hostMsgs = drain(hostC)
	foundLeave := false
	for _, m := range hostMsgs {
		var msg struct {
			T    string `json:"t"`
			Name string `json:"name"`
			K    string `json:"k"`
		}
		if json.Unmarshal([]byte(m), &msg) == nil && msg.T == "sys" && msg.K == "leave" && msg.Name == "Spec" {
			foundLeave = true
			break
		}
	}
	if !foundLeave {
		t.Fatalf("expected sys leave broadcast after spectator left: %v", hostMsgs)
	}
}

// 错误响应必须带上 RANKED 客户端可识别的 code 字段
func TestRankedErrorCodes(t *testing.T) {
	hub := NewRankedHub()
	defer hub.Close()
	handler := NewRankedHandler(hub, RankedConfig{TrustProxy: true, RequireKey: true})
	mux := http.NewServeMux()
	handler.RegisterRoutes(mux)
	srv := httptest.NewServer(mux)
	defer srv.Close()

	key := "FMP_2024_PEAK_CLIMB_AUTH_v1_7B8C9D2E"
	post := func(path, payload string) (int, map[string]any) {
		req, _ := http.NewRequest(http.MethodPost, srv.URL+path, strings.NewReader(payload))
		req.Header.Set("X-API-Key", key)
		resp, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		defer resp.Body.Close()
		var body map[string]any
		_ = json.NewDecoder(resp.Body).Decode(&body)
		return resp.StatusCode, body
	}

	// 不存在的房间观战 → 404 + race_not_found
	if _, body := post("/ranked/races/ABC234/spectate", `{"steamId":"76561198000000301","playerName":"Spec"}`); body["code"] != "race_not_found" {
		t.Fatalf("expected race_not_found code, got %v", body)
	}
}
