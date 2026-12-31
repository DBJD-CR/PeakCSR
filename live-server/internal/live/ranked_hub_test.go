package live

import (
	"encoding/binary"
	"encoding/json"
	"errors"
	"net/http"
	"net/http/httptest"
	"strconv"
	"strings"
	"testing"
	"time"
)

func TestRankedSoloRunningGhostRoomExpiresAndHidden(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	_, snap, err := hub.CreateRoom(&rankedRequest{
		HostSteamID: "76561198000007001", PlayerName: "SoloHost", MaxPlayers: 2,
		SpectatorsAllowed: true, AutoEndMs: rankedMagicBaseMs + 1,
		GameVersion: "3.2.0", MapSetHash: "hashA",
	}, now)
	if err != nil {
		t.Fatalf("create: %v", err)
	}
	var hs rankedSnapshot
	_ = json.Unmarshal(snap, &hs)
	code := hs.Race.InviteCode

	// 模拟服务端只剩 1 人且已推进到 running (幽灵残局)
	hub.mu.Lock()
	r := hub.rooms[code]
	r.status = "running"
	r.updatedAt = now
	hub.advanceRoomLocked(r, now.Add(2*time.Second))
	hub.mu.Unlock()

	// 残局运行中: 大厅列表不应暴露 1 人计分残局的「观战」入口
	var lob struct {
		Lobbies []rankedLobbyEntry `json:"lobbies"`
	}
	_ = json.Unmarshal(hub.LobbiesJSON("hashA", "3.2.0", now.Add(5*time.Second)), &lob)
	for _, e := range lob.Lobbies {
		if e.InviteCode == code {
			t.Fatalf("solo rated running ghost room must not appear in lobbies: %+v", e)
		}
	}

	// 超过 60s 单人宽限后应收房, finished 20s 后彻底移除
	hub.mu.Lock()
	hub.advanceRoomLocked(hub.rooms[code], now.Add(70*time.Second))
	hub.advanceRoomLocked(hub.rooms[code], now.Add(100*time.Second))
	_, exists := hub.rooms[code]
	hub.mu.Unlock()
	if exists {
		t.Fatalf("solo rated ghost room must be removed after solo grace + finished linger")
	}
}

func TestRankedStaleRunnerReapedAfterOffline(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	_, snap, err := hub.CreateRoom(&rankedRequest{
		HostSteamID: "76561198000007011", PlayerName: "StaleHost", MaxPlayers: 2,
		SpectatorsAllowed: true, AutoEndMs: rankedMagicBaseMs + 1,
		GameVersion: "3.2.0", MapSetHash: "hashA",
	}, now)
	if err != nil {
		t.Fatalf("create: %v", err)
	}
	var hs rankedSnapshot
	_ = json.Unmarshal(snap, &hs)
	code := hs.Race.InviteCode

	hub.mu.Lock()
	r := hub.rooms[code]
	r.status = "running"
	r.conns = make(map[string]*rankedConn) // 全部 WS 断开且未发 /leave
	p := r.participants["76561198000007011"]
	p.lastSeen = now.Add(-3 * time.Minute)
	p.state = "running"
	hub.advanceRoomLocked(r, now)
	hub.mu.Unlock()

	var lob struct {
		Total int `json:"total"`
	}
	_ = json.Unmarshal(hub.LobbiesJSON("hashA", "3.2.0", now.Add(time.Second)), &lob)
	if lob.Total != 0 {
		t.Fatalf("room with stale disconnected runner should be removed, got total=%d", lob.Total)
	}
}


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
		AutoEndMs:         rankedMagicBaseMs + 1,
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
	if err := json.Unmarshal(hub.LobbiesJSON("hashA", "3.2.0", now), &lobbies); err != nil {
		t.Fatalf("unmarshal lobbies: %v", err)
	}
	if lobbies.Total != 1 || len(lobbies.Lobbies) != 1 || lobbies.Lobbies[0].InviteCode != code {
		t.Fatalf("unexpected lobbies: %+v", lobbies)
	}
	if lobbies.Lobbies[0].AutoEndMs != rankedMagicBaseMs+1 {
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
	if err := json.Unmarshal(hub.LobbiesJSON("hashA", "3.2.0", now), &lobbies); err != nil {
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
	if err := json.Unmarshal(hub.LobbiesJSON("hashA", "3.2.0", now), &lobbies); err != nil {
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
	if err := json.Unmarshal(hub.LobbiesJSON("hashA", "3.2.0", now), &lobbies); err != nil {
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
			AutoEndMs:         rankedMagicBaseMs + 12,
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
	if err := json.Unmarshal(hub.LobbiesJSON("hashA", "3.2.0", now), &lobbies); err != nil {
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
	// 模组白名单由 VPS 下发, 供 PCSR 门禁优先读取
	resp, err := http.Get(srv.URL + "/ranked/mods/allowlist?key=" + key)
	if err != nil {
		t.Fatal(err)
	}
	var allowBody struct {
		Mods []struct {
			Guid string `json:"guid"`
		} `json:"mods"`
	}
	if err := json.NewDecoder(resp.Body).Decode(&allowBody); err != nil {
		resp.Body.Close()
		t.Fatal(err)
	}
	resp.Body.Close()
	if resp.StatusCode != http.StatusOK || len(allowBody.Mods) == 0 || allowBody.Mods[0].Guid == "" {
		t.Fatalf("allowlist must be served on VPS, got %d (%d mods)", resp.StatusCode, len(allowBody.Mods))
	}
	// 其余非房间辅助接口仍不由 VPS 提供
	auxReq, _ := http.NewRequest(http.MethodGet, srv.URL+"/ranked/items/blocklist?key="+key, nil)
	auxResp, err := http.DefaultClient.Do(auxReq)
	if err != nil {
		t.Fatal(err)
	}
	auxResp.Body.Close()
	if auxResp.StatusCode != http.StatusNotFound {
		t.Fatalf("other aux endpoints must not be served on VPS, got %d", auxResp.StatusCode)
	}
	vreq, _ := http.NewRequest(http.MethodPost, srv.URL+"/ranked/races", strings.NewReader(`{"steamId":"76561198000000001","autoEndMs":0}`))
	vreq.Header.Set("X-API-Key", key)
	vresp, err := http.DefaultClient.Do(vreq)
	if err != nil {
		t.Fatal(err)
	}
	vresp.Body.Close()
	if vresp.StatusCode != http.StatusBadRequest {
		t.Fatalf("non-magic create must be rejected, got %d", vresp.StatusCode)
	}

	// 创建房间并验证 WS 握手 (含 /rp 前缀兼容由 main 层负责, 这里直连 /ranked)
	body := strings.NewReader(`{"steamId":"76561198000000001","playerName":"Host","seed":1,"levelIndex":2,"ascent":0,"route":0,"maxPlayers":2,"autoEnd":0,"autoEndMs":150001,"secretSeed":true,"ghostsVisible":true,"spectatorsAllowed":true,"isPublic":true,"gameVersion":"3.2.0","mapSetHash":"h"}`)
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
		AutoEndMs:         rankedMagicBaseMs + 12,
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
	if !strings.Contains(specMsgs[0], `"sp":true`) {
		t.Fatalf("spectator chat should carry sp:true marker: %s", specMsgs[0])
	}
	if len(hostMsgs) != 0 {
		t.Fatalf("spectator chat leaked to player: %v", hostMsgs)
	}

	// 观战者内部协议请求 (SPLIT_Q): 必须透传给选手, 且不带普通聊天语义干扰 (客户端自行过滤前缀)
	hub.HandleText(specC, []byte(`{"t":"chat","m":"__PCSR1V1|SPLIT_Q"}`))
	specMsgs = drain(specC)
	hostMsgs = drain(hostC)
	if len(hostMsgs) != 1 || strings.Index(hostMsgs[0], "__PCSR1V1|SPLIT_Q") < 0 {
		t.Fatalf("spectator protocol query should reach player: %v", hostMsgs)
	}
	if len(specMsgs) != 1 {
		t.Fatalf("spectator should still receive own protocol echo: %v", specMsgs)
	}

	// 选手发言: 双方都要收到, 且不带观战标记
	hub.HandleText(hostC, []byte(`{"t":"chat","m":"from player"}`))
	specMsgs = drain(specC)
	hostMsgs = drain(hostC)
	if len(hostMsgs) != 1 || strings.Index(hostMsgs[0], "from player") < 0 {
		t.Fatalf("player chat should reach player: %v", hostMsgs)
	}
	if strings.Contains(hostMsgs[0], `"sp":`) {
		t.Fatalf("player chat should not carry sp marker: %s", hostMsgs[0])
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

// 观战者加入播 sys spectate, 不播会渲染成"加入了竞速"的 sys join
func TestRankedSpectateBroadcastsSysSpectate(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	_, snap, err := hub.CreateRoom(&rankedRequest{
		HostSteamID:       "76561198000000211",
		PlayerName:        "Host",
		MaxPlayers:        2,
		SpectatorsAllowed: true,
		AutoEndMs:         rankedMagicBaseMs + 13,
		GameVersion:       "3.2.0",
		MapSetHash:        "hashA",
	}, now)
	if err != nil {
		t.Fatalf("create: %v", err)
	}
	var hostSnap rankedSnapshot
	_ = json.Unmarshal(snap, &hostSnap)
	code := hostSnap.Race.InviteCode

	hostC := &rankedConn{
		ws:      &wsConn{closed: true},
		steamID: "76561198000000211",
		name:    "Host",
		send:    make(chan wsOutMsg, 64),
		closed:  make(chan struct{}),
	}
	hub.mu.Lock()
	hostC.room = hub.rooms[code]
	hub.rooms[code].conns[hostC.steamID] = hostC
	hub.mu.Unlock()

	if _, err := hub.Spectate(code, &rankedRequest{SteamID: "76561198000000299", PlayerName: "Spec"}, now); err != nil {
		t.Fatalf("spectate: %v", err)
	}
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
	foundSpectate := false
	for _, m := range drain(hostC) {
		var msg struct {
			T    string `json:"t"`
			Name string `json:"name"`
			K    string `json:"k"`
		}
		if json.Unmarshal([]byte(m), &msg) != nil || msg.T != "sys" {
			continue
		}
		if msg.K == "join" {
			t.Fatalf("spectator join must not broadcast sys join: %s", m)
		}
		if msg.K == "spectate" && msg.Name == "Spec" {
			foundSpectate = true
		}
	}
	if !foundSpectate {
		t.Fatalf("expected sys spectate broadcast after spectator joined")
	}
}

// 观战者主动离开与被踢都下发 k="leave" + role="spectator" (原版按普通离开显示, PCSR 显示"离开了观战席")
func TestRankedSpectatorLeaveAndKickCarrySpectatorRole(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	_, snap, err := hub.CreateRoom(&rankedRequest{
		HostSteamID:       "76561198000000311",
		PlayerName:        "Host",
		MaxPlayers:        2,
		SpectatorsAllowed: true,
		AutoEndMs:         rankedMagicBaseMs + 16,
		GameVersion:       "3.2.0",
		MapSetHash:        "hashA",
	}, now)
	if err != nil {
		t.Fatalf("create: %v", err)
	}
	var hostSnap rankedSnapshot
	_ = json.Unmarshal(snap, &hostSnap)
	code := hostSnap.Race.InviteCode

	hostC := &rankedConn{
		ws:      &wsConn{closed: true},
		steamID: "76561198000000311",
		name:    "Host",
		send:    make(chan wsOutMsg, 64),
		closed:  make(chan struct{}),
	}
	hub.mu.Lock()
	hostC.room = hub.rooms[code]
	hub.rooms[code].conns[hostC.steamID] = hostC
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
	checkSpecLeave := func(label string, wantName string) {
		found := false
		for _, raw := range drain(hostC) {
			var msg struct {
				T    string `json:"t"`
				Name string `json:"name"`
				K    string `json:"k"`
				Role string `json:"role"`
			}
			if json.Unmarshal([]byte(raw), &msg) != nil || msg.T != "sys" {
				continue
			}
			if msg.K == "leave" && msg.Name == wantName {
				if msg.Role != "spectator" {
					t.Fatalf("%s: spectator leave must carry role=spectator, got %+v", label, msg)
				}
				found = true
			}
		}
		if !found {
			t.Fatalf("%s: expected spectator sys leave for %s", label, wantName)
		}
	}

	// 1. 主动离开
	if _, err := hub.Spectate(code, &rankedRequest{SteamID: "76561198000000312", PlayerName: "SpecA"}, now); err != nil {
		t.Fatalf("spectate A: %v", err)
	}
	drain(hostC)
	hub.Leave(code, "76561198000000312", now)
	checkSpecLeave("leave", "SpecA")

	// 纯观战者离开时房主仍在, 房间绝不能被回收
	hub.mu.Lock()
	_, stillOpen := hub.rooms[code]
	hub.mu.Unlock()
	if !stillOpen {
		t.Fatalf("room must not close when spectator leaves while host still present")
	}

	// 2. 被房主踢出
	if _, err := hub.Spectate(code, &rankedRequest{SteamID: "76561198000000313", PlayerName: "SpecB"}, now); err != nil {
		t.Fatalf("spectate B: %v", err)
	}
	drain(hostC)
	if _, err := hub.Kick(code, "76561198000000311", "76561198000000313", false, now); err != nil {
		t.Fatalf("kick B: %v", err)
	}
	checkSpecLeave("kick", "SpecB")

	// 3. 普通选手离开不带 role=spectator
	if _, err := hub.Join(code, &rankedRequest{SteamID: "76561198000000314", PlayerName: "RunnerB"}, now); err != nil {
		t.Fatalf("join B: %v", err)
	}
	drain(hostC)
	hub.Leave(code, "76561198000000314", now)
	for _, raw := range drain(hostC) {
		var msg struct {
			T    string `json:"t"`
			K    string `json:"k"`
			Role string `json:"role"`
		}
		if json.Unmarshal([]byte(raw), &msg) == nil && msg.T == "sys" && msg.K == "leave" {
			if msg.Role != "" {
				t.Fatalf("runner leave must not carry role=spectator: %+v", msg)
			}
		}
	}
}

// 最后一名选手离开时, 房间里的观战连接仍要收到 sys leave
func TestRankedLastRunnerLeaveStillBroadcastsSysLeave(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	_, snap, err := hub.CreateRoom(&rankedRequest{
		HostSteamID:       "76561198000000221",
		PlayerName:        "Solo",
		MaxPlayers:        2,
		SpectatorsAllowed: true,
		AutoEndMs:         rankedMagicBaseMs + 14,
		GameVersion:       "3.2.0",
		MapSetHash:        "hashA",
	}, now)
	if err != nil {
		t.Fatalf("create: %v", err)
	}
	var hostSnap rankedSnapshot
	_ = json.Unmarshal(snap, &hostSnap)
	code := hostSnap.Race.InviteCode
	if _, err := hub.Spectate(code, &rankedRequest{SteamID: "76561198000000298", PlayerName: "Spec"}, now); err != nil {
		t.Fatalf("spectate: %v", err)
	}
	specC := &rankedConn{
		ws:      &wsConn{closed: true},
		steamID: "76561198000000298",
		name:    "Spec",
		send:    make(chan wsOutMsg, 64),
		closed:  make(chan struct{}),
	}
	hub.mu.Lock()
	specC.room = hub.rooms[code]
	hub.rooms[code].conns[specC.steamID] = specC
	hub.mu.Unlock()

	// 唯一选手是房主: 其离开会触发收房, 但 leave 播报必须先发出去
	hub.Leave(code, "76561198000000221", now)
	foundLeave := false
	for {
		select {
		case m := <-specC.send:
			var msg struct {
				T    string `json:"t"`
				Name string `json:"name"`
				K    string `json:"k"`
			}
			if json.Unmarshal([]byte(m.text), &msg) == nil && msg.T == "sys" && msg.K == "leave" && msg.Name == "Solo" {
				foundLeave = true
			}
		default:
			if !foundLeave {
				t.Fatalf("expected sys leave broadcast to remaining spectator")
			}
			return
		}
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

// Join 进入新房时必须清理该玩家在其他未结束房间 (lobby/running) 的残留参赛记录,
// 否则同一 SteamID 会同时出现在"等待中 2/2"与"进行中 2/2"两个房间里
func TestRankedJoinCleansOtherRooms(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	makeRoom := func(hostID, hostName string) string {
		_, snap, err := hub.CreateRoom(&rankedRequest{
			HostSteamID:       hostID,
			PlayerName:        hostName,
			MaxPlayers:        2,
			GhostsVisible:     true,
			SecretSeed:        true,
			SpectatorsAllowed: true,
			AutoEndMs:         rankedMagicBaseMs + 15,
			GameVersion:       "3.2.0",
			MapSetHash:        "hashA",
		}, now)
		if err != nil {
			t.Fatalf("create room: %v", err)
		}
		var hs rankedSnapshot
		if err := json.Unmarshal(snap, &hs); err != nil {
			t.Fatalf("unmarshal: %v", err)
		}
		return hs.Race.InviteCode
	}

	const catID = "76561198000000311"
	// 场景 A: 猫咪先在月明的大厅里 (2/2 等待中), 随后 Join 进 dy鸡蛋的新房
	oldLobby := makeRoom("76561198000000312", "月明")
	if _, err := hub.Join(oldLobby, &rankedRequest{SteamID: catID, PlayerName: "猫咪", GameVersion: "3.2.0", MapSetHash: "hashA"}, now); err != nil {
		t.Fatalf("join old lobby: %v", err)
	}
	newLobby := makeRoom("76561198000000313", "dy鸡蛋")
	if _, err := hub.Join(newLobby, &rankedRequest{SteamID: catID, PlayerName: "猫咪", GameVersion: "3.2.0", MapSetHash: "hashA"}, now); err != nil {
		t.Fatalf("join new lobby: %v", err)
	}
	hub.mu.Lock()
	oldRoom := hub.rooms[oldLobby]
	if len(oldRoom.runnerList()) != 1 {
		hub.mu.Unlock()
		t.Fatalf("old lobby should keep only 月明, got %d runners", len(oldRoom.runnerList()))
	}
	hub.mu.Unlock()
	snapOld, ok := hub.SnapshotJSON(oldLobby, "76561198000000312", now)
	if !ok {
		t.Fatalf("snapshot old lobby missing")
	}
	var snapOldObj rankedSnapshot
	_ = json.Unmarshal(snapOld, &snapOldObj)
	if len(snapOldObj.Participants) != 1 || snapOldObj.Participants[0].SteamID == catID {
		t.Fatalf("snapshot must not include removed tombstones: %+v", snapOldObj.Participants)
	}

	var lobbies struct {
		Lobbies []rankedLobbyEntry `json:"lobbies"`
		Total   int                `json:"total"`
	}
	if err := json.Unmarshal(hub.LobbiesJSON("hashA", "3.2.0", now), &lobbies); err != nil {
		t.Fatalf("unmarshal lobbies: %v", err)
	}
	got := make(map[string]rankedLobbyEntry, len(lobbies.Lobbies))
	for _, e := range lobbies.Lobbies {
		got[e.InviteCode] = e
	}
	if got[oldLobby].Players != 1 {
		t.Fatalf("old lobby should report 1 player, got %+v", got[oldLobby])
	}
	if got[newLobby].Players != 2 {
		t.Fatalf("new lobby should report 2 players, got %+v", got[newLobby])
	}

	// 场景 B: 旧房已推进到 running, 猫咪仍应被清理 (不能只处理 lobby 状态)
	runOld := makeRoom("76561198000000314", "月明")
	if _, err := hub.Join(runOld, &rankedRequest{SteamID: catID, PlayerName: "猫咪", GameVersion: "3.2.0", MapSetHash: "hashA"}, now); err != nil {
		t.Fatalf("join running old: %v", err)
	}
	if _, err := hub.Start(runOld, "76561198000000314", now); err != nil {
		t.Fatalf("start old: %v", err)
	}
	if _, err := hub.RaceReady(runOld, "76561198000000314", now); err != nil {
		t.Fatalf("host ready: %v", err)
	}
	if _, err := hub.RaceReady(runOld, catID, now); err != nil {
		t.Fatalf("cat ready: %v", err)
	}
	snapMap, _ := hub.SnapshotJSON(runOld, "76561198000000314", now)
	var cur rankedSnapshot
	_ = json.Unmarshal(snapMap, &cur)
	if cur.Race.StartAt == nil {
		t.Fatalf("expected startAt")
	}
	advance := time.UnixMilli(*cur.Race.StartAt).Add(time.Millisecond)
	hub.mu.Lock()
	hub.advanceRoomLocked(hub.rooms[runOld], advance)
	hub.mu.Unlock()

	other := makeRoom("76561198000000315", "dy鸡蛋")
	if _, err := hub.Join(other, &rankedRequest{SteamID: catID, PlayerName: "猫咪", GameVersion: "3.2.0", MapSetHash: "hashA"}, advance); err != nil {
		t.Fatalf("join other: %v", err)
	}
	hub.mu.Lock()
	runRoom := hub.rooms[runOld]
	if runRoom == nil || len(runRoom.runnerList()) != 1 {
		hub.mu.Unlock()
		t.Fatalf("old running room should keep only its host after cat joined another room")
	}
	hub.mu.Unlock()
	snapRun, ok := hub.SnapshotJSON(runOld, "76561198000000314", advance)
	if !ok {
		t.Fatalf("snapshot old running room missing")
	}
	var snapRunObj rankedSnapshot
	_ = json.Unmarshal(snapRun, &snapRunObj)
	if len(snapRunObj.Participants) != 1 || snapRunObj.Participants[0].SteamID == catID {
		t.Fatalf("running snapshot must not include removed tombstones: %+v", snapRunObj.Participants)
	}
}

func TestRankedSnapshotHidesTombstonesAndPrunesThem(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	const hostID = "76561198000001001"
	_, snap, err := hub.CreateRoom(&rankedRequest{
		HostSteamID: hostID, PlayerName: "尘星", MaxPlayers: 2,
		GhostsVisible: true, SecretSeed: true, SpectatorsAllowed: true,
		AutoEndMs: rankedMagicBaseMs + 21, GameVersion: "3.2.0", MapSetHash: "hashA",
	}, now)
	if err != nil {
		t.Fatalf("create: %v", err)
	}
	var hs rankedSnapshot
	_ = json.Unmarshal(snap, &hs)
	code := hs.Race.InviteCode

	// 模拟多人轮流入房再退房, 形成多块墓碑
	for i := 0; i < 6; i++ {
		guest := strconv.FormatInt(int64(76561198000001010+i), 10)
		if _, err := hub.Join(code, &rankedRequest{SteamID: guest, PlayerName: "guest", GameVersion: "3.2.0", MapSetHash: "hashA"}, now); err != nil {
			t.Fatalf("join %d: %v", i, err)
		}
		hub.Leave(code, guest, now)
	}
	afterLeave, _ := hub.SnapshotJSON(code, hostID, now)
	var snapAfter rankedSnapshot
	_ = json.Unmarshal(afterLeave, &snapAfter)
	if len(snapAfter.Participants) != 1 || snapAfter.Participants[0].SteamID != hostID {
		t.Fatalf("HUD snapshot should only show active host, got %+v", snapAfter.Participants)
	}

	// 墓碑过期后从内部 map/order 彻底回收, 且回收后仍可靠重进
	hub.mu.Lock()
	hub.rooms[code].pruneTombstonesLocked(now.Add(rankedRemovedTombTTL + time.Second))
	room := hub.rooms[code]
	pCount := len(room.participants)
	oCount := len(room.order)
	hub.mu.Unlock()
	if pCount != 1 || oCount != 1 {
		t.Fatalf("expired tombstones should be pruned: participants=%d order=%d", pCount, oCount)
	}

	guestBack := "76561198000001010"
	if _, err := hub.Join(code, &rankedRequest{SteamID: guestBack, PlayerName: "guest", GameVersion: "3.2.0", MapSetHash: "hashA"}, now.Add(rankedRemovedTombTTL+time.Second)); err != nil {
		t.Fatalf("rejoin after tombstone pruned failed: %v", err)
	}
}

func TestRankedPcsrStartNeedsTwoRunnersButUnratedSoloAllowed(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	_, snap, err := hub.CreateRoom(&rankedRequest{
		HostSteamID: "76561198000002001", PlayerName: "PCSRHost", MaxPlayers: 2,
		AutoEndMs: rankedMagicBaseMs + 1, GameVersion: "3.2.0", MapSetHash: "hashA",
	}, now)
	if err != nil {
		t.Fatal(err)
	}
	var hs rankedSnapshot
	_ = json.Unmarshal(snap, &hs)
	code := hs.Race.InviteCode

	if _, err := hub.Start(code, "76561198000002001", now); err == nil {
		t.Fatalf("PCSR magic room must reject solo start")
	}

	// 对手进来再离开 (快照只有房主 1 人), 同样不能开赛
	guestID := "76561198000002002"
	_, _ = hub.Join(code, &rankedRequest{SteamID: guestID, PlayerName: "G", GameVersion: "3.2.0", MapSetHash: "hashA"}, now)
	hub.Leave(code, guestID, now)
	if _, err := hub.Start(code, "76561198000002001", now); err == nil {
		t.Fatalf("PCSR room must not start with only 1 active runner plus tombstones")
	}

	// 真正的第二名选手进来后可以开赛
	if _, err := hub.Join(code, &rankedRequest{SteamID: guestID, PlayerName: "G", GameVersion: "3.2.0", MapSetHash: "hashA"}, now); err != nil {
		t.Fatal(err)
	}
	if _, err := hub.Start(code, "76561198000002001", now); err != nil {
		t.Fatalf("start with 2 active runners should succeed: %v", err)
	}

	// 非计分 PCSR 魔数房允许房主单人开赛 (练习/私密房)
	_, vSnap, _ := hub.CreateRoom(&rankedRequest{
		HostSteamID: "76561198000002003", PlayerName: "UnratedHost", MaxPlayers: 4,
		AutoEndMs: rankedMagicBaseMs + 31, GameVersion: "3.2.0", MapSetHash: "hashA",
	}, now)
	var vs rankedSnapshot
	_ = json.Unmarshal(vSnap, &vs)
	if _, err := hub.Start(vs.Race.InviteCode, "76561198000002003", now); err != nil {
		t.Fatalf("unrated pcsr solo start should remain allowed: %v", err)
	}
	if _, _, err := hub.CreateRoom(&rankedRequest{HostSteamID: "76561198000002004", AutoEndMs: 0}, now); !errors.Is(err, errPcsrRoomOnly) {
		t.Fatalf("expected errPcsrRoomOnly, got %v", err)
	}
	if _, _, err := hub.CreateRoom(&rankedRequest{HostSteamID: "76561198000002004", AutoEndMs: rankedMagicBaseMs + 3}, now); !errors.Is(err, errPcsrRoomOnly) {
		t.Fatalf("expected errPcsrRoomOnly for hole magic, got %v", err)
	}
}

func TestRankedFinishTimeRankAndForfeitReason(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	code, _, err := hub.CreateRoom(&rankedRequest{
		HostSteamID: "76561198000006001", PlayerName: "H", MaxPlayers: 2,
		Seed: 777, Ascent: 0, AutoEndMs: rankedMagicBaseMs + 1, GameVersion: "3.2.0", MapSetHash: "h",
	}, now)
	if err != nil {
		t.Fatal(err)
	}
	guestID := "76561198000006002"
	if _, err := hub.Join(code, &rankedRequest{SteamID: guestID, PlayerName: "G", GameVersion: "3.2.0", MapSetHash: "h"}, now); err != nil {
		t.Fatal(err)
	}
	if _, err := hub.Start(code, "76561198000006001", now); err != nil {
		t.Fatal(err)
	}

	// 房主 HTTP 先报但用时更慢: rank 必须按 totalMs 排给 guest 第一
	hub.Finish(code, &rankedRequest{SteamID: "76561198000006001", Result: "Completed", TotalMs: 120000}, now)
	hub.Finish(code, &rankedRequest{SteamID: guestID, Result: "Completed", TotalMs: 119000}, now)
	snap, _ := hub.VerifySnapshotJSON(code, now)
	var st rankedSnapshot
	_ = json.Unmarshal(snap, &st)
	for _, p := range st.Participants {
		if p.SteamID == guestID && (p.Rank == nil || *p.Rank != 1) {
			t.Fatalf("expected faster guest rank=1, got %+v", p)
		}
	}

	// 投降与超时区分
	hub2 := NewRankedHub()
	defer hub2.Close()
	c2, _, _ := hub2.CreateRoom(&rankedRequest{
		HostSteamID: "76561198000006011", MaxPlayers: 2, AutoEndMs: rankedMagicBaseMs + 1,
	}, now)
	hub2.Join(c2, &rankedRequest{SteamID: "76561198000006012"}, now)
	hub2.Finish(c2, &rankedRequest{SteamID: "76561198000006012", Result: "Aborted"}, now)
	v2, _ := hub2.VerifySnapshotJSON(c2, now)
	var st2 rankedSnapshot
	_ = json.Unmarshal(v2, &st2)
	for _, p := range st2.Participants {
		if p.SteamID == "76561198000006012" && p.FinishReason != "aborted" {
			t.Fatalf("expected finishReason=aborted, got %+v", p)
		}
	}
}

func TestRankedMagicValidationAndArchiveVerifySnapshot(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	if !isPcsrMagic(150000) || isPcsrMagic(150003) || !isPcsrMagic(150060) || isPcsrMagic(150180) {
		t.Fatalf("parsePcsrMagic boundary mismatch")
	}
	rated, ok := parsePcsrMagic(150061)
	if !ok || !rated {
		t.Fatalf("150061 should be rated")
	}
	rated, ok = parsePcsrMagic(150031)
	if !ok || rated {
		t.Fatalf("150031 should be unrated")
	}

	code, _, err := hub.CreateRoom(&rankedRequest{
		HostSteamID: "76561198000005001", PlayerName: "H", MaxPlayers: 2,
		Seed: 98765, Ascent: 0, AutoEndMs: rankedMagicBaseMs + 1,
		GameVersion: "3.2.0", MapSetHash: "h",
	}, now)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := hub.Join(code, &rankedRequest{SteamID: "76561198000005002", PlayerName: "G", GameVersion: "3.2.0", MapSetHash: "h"}, now); err != nil {
		t.Fatal(err)
	}
	if snap, _ := hub.SnapshotJSON(code, "", now); strings.Contains(string(snap), `"removed":true`) {
		t.Fatalf("client snapshot must not contain tombstones")
	}
	hub.Finish(code, &rankedRequest{SteamID: "76561198000005002", Result: "Completed", TotalMs: 120000}, now)
	hub.Leave(code, "76561198000005001", now.Add(time.Second))
	vsnap, ok := hub.VerifySnapshotJSON(code, now.Add(2*time.Second))
	if !ok {
		t.Fatal("expected archived verify snapshot")
	}
	var decoded rankedSnapshot
	if err := json.Unmarshal(vsnap, &decoded); err != nil {
		t.Fatal(err)
	}
	var hostP *rankedParticipantJSON
	for i := range decoded.Participants {
		if decoded.Participants[i].SteamID == "76561198000005001" {
			hostP = &decoded.Participants[i]
		}
	}
	if hostP == nil || !hostP.Removed {
		t.Fatalf("verify snapshot must include removed host tombstone, got %+v", decoded.Participants)
	}
}

func TestRankedCrossRoomSpectateAndRoleSwitchCleanup(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	mk := func(host int64, autoEnd int, ver string) string {
		_, s, err := hub.CreateRoom(&rankedRequest{
			HostSteamID: strconv.FormatInt(host, 10), PlayerName: "H", MaxPlayers: 4, SpectatorsAllowed: true,
			AutoEndMs: autoEnd, GameVersion: ver, MapSetHash: "hashA",
		}, now)
		if err != nil {
			t.Fatal(err)
		}
		var obj rankedSnapshot
		_ = json.Unmarshal(s, &obj)
		return obj.Race.InviteCode
	}

	const u = "76561198000003001"
	roomA := mk(76561198000003101, 150031, "3.2.0")
	roomB := mk(76561198000003201, 150001, "3.2.0")

	// 1) 在 A 观战, 去 B 参赛 -> A 的观战者记录被清理
	_, _ = hub.Spectate(roomA, &rankedRequest{SteamID: u, PlayerName: "U", GameVersion: "3.2.0", MapSetHash: "hashA"}, now)
	if _, err := hub.Join(roomB, &rankedRequest{SteamID: u, PlayerName: "U", GameVersion: "3.2.0", MapSetHash: "hashA"}, now); err != nil {
		t.Fatalf("join B after spectating A failed: %v", err)
	}
	snapA, _ := hub.SnapshotJSON(roomA, "", now)
	var aObj rankedSnapshot
	_ = json.Unmarshal(snapA, &aObj)
	for _, p := range aObj.Participants {
		if p.SteamID == u {
			t.Fatalf("spectator identity leaked across rooms: %+v", aObj.Participants)
		}
	}

	// 2) 同一人在 B 是选手, 调 Spectate(B) 拒绝角色混淆
	if _, err := hub.Spectate(roomB, &rankedRequest{SteamID: u, PlayerName: "U", GameVersion: "3.2.0", MapSetHash: "hashA"}, now); err == nil {
		t.Fatalf("existing racer calling Spectate on same room must be rejected")
	}

	// 3) 大厅 compatible 校验 gameVersion (仅当查询方传了 gameVersion)
	const newcomer = "76561198000003099"
	if _, err := hub.Join(roomB, &rankedRequest{SteamID: newcomer, PlayerName: "N", GameVersion: "3.1.0", MapSetHash: "hashA"}, now); err == nil {
		t.Fatalf("version mismatch should reject join")
	}
	var withVer struct {
		Lobbies []rankedLobbyEntry `json:"lobbies"`
	}
	_ = json.Unmarshal(hub.LobbiesJSON("hashA", "3.1.0", now), &withVer)
	for _, e := range withVer.Lobbies {
		if e.InviteCode == roomB && e.Compatible {
			t.Fatalf("lobby must be incompatible for different gameVersion query")
		}
	}
	var noVer struct {
		Lobbies []rankedLobbyEntry `json:"lobbies"`
	}
	_ = json.Unmarshal(hub.LobbiesJSON("hashA", "", now), &noVer)
	foundB := false
	for _, e := range noVer.Lobbies {
		if e.InviteCode == roomB {
			foundB = true
			if !e.Compatible {
				t.Fatalf("legacy client without gameVersion query should keep compatible=true")
			}
		}
	}
	if !foundB {
		t.Fatalf("room B should appear in lobbies")
	}
}

func TestRankedRoomMaxPlayersAlwaysTwoForRunners(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()

	// 客户端试图创建 maxPlayers=8 的非计分魔数房: 服务端强制压回 2，第 3 名选手被拒，但观战不限
	code, snap, err := hub.CreateRoom(&rankedRequest{
		HostSteamID: "76561198000009001", PlayerName: "H", MaxPlayers: 8,
		AutoEndMs: 150031, SpectatorsAllowed: true, GameVersion: "3.2.0", MapSetHash: "h",
	}, now)
	if err != nil {
		t.Fatal(err)
	}
	var s rankedSnapshot
	_ = json.Unmarshal(snap, &s)
	if s.Race.MaxPlayers != 2 {
		t.Fatalf("expected maxPlayers forced to 2, got %d", s.Race.MaxPlayers)
	}

	// UpdateConfig 试图改人数同样被忽略
	upd, err := hub.UpdateConfig(code, "76561198000009001", map[string]json.RawMessage{
		"maxPlayers": json.RawMessage("10"),
	}, now)
	if err != nil {
		t.Fatal(err)
	}
	_ = json.Unmarshal(upd, &s)
	if s.Race.MaxPlayers != 2 {
		t.Fatalf("expected maxPlayers locked to 2 after config update, got %d", s.Race.MaxPlayers)
	}

	if _, err := hub.Join(code, &rankedRequest{SteamID: "76561198000009002", GameVersion: "3.2.0", MapSetHash: "h"}, now); err != nil {
		t.Fatalf("second runner join failed: %v", err)
	}
	if _, err := hub.Join(code, &rankedRequest{SteamID: "76561198000009003", GameVersion: "3.2.0", MapSetHash: "h"}, now); err == nil {
		t.Fatal("third runner must be rejected when maxPlayers=2")
	}
	for i := 0; i < 5; i++ {
		sid := strconv.Itoa(76561198000009100 + i)
		if _, err := hub.Spectate(code, &rankedRequest{SteamID: sid, GameVersion: "3.2.0", MapSetHash: "h"}, now); err != nil {
			t.Fatalf("spectator %d should not be limited by runner maxPlayers: %v", i, err)
		}
	}
}

