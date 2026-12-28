package live

import (
	"bytes"
	"bufio"
	"encoding/binary"
	"encoding/json"
	"net"
	"testing"
	"time"
)

func makeWorldUpsert(records ...[]byte) []byte {
	out := make([]byte, 4)
	out[0] = worldSyncMagic
	out[1] = worldMsgUpsert
	binary.LittleEndian.PutUint16(out[2:4], uint16(len(records)))
	for _, r := range records {
		var l [2]byte
		binary.LittleEndian.PutUint16(l[:], uint16(len(r)))
		out = append(out, l[:]...)
		out = append(out, r...)
	}
	return out
}

func makeWorldRemove(keys ...uint32) []byte {
	out := make([]byte, 4)
	out[0] = worldSyncMagic
	out[1] = worldMsgRemove
	binary.LittleEndian.PutUint16(out[2:4], uint16(len(keys)))
	for _, k := range keys {
		out = append(out, byte(k), byte(k>>8), byte(k>>16))
	}
	return out
}

func TestWorldBinaryRoutesOnlyToSpectatorsAndKeepsSlotsIsolated(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()
	code := createWorldTestRoom(t, hub, now, rankedMagicBaseMs+1)

	r := hub.rooms[code]
	hostC := newFakeWorldConn(r, "765611980000000001", 0, false)
	guestC := newFakeWorldConn(r, "765611980000000002", 1, false)
	specC := newFakeWorldConn(r, "765611980000000003", 2, true)
	t.Cleanup(func() { hostC.ws.conn.Close(); guestC.ws.conn.Close(); specC.ws.conn.Close() })
	r.conns[hostC.steamID] = hostC
	r.conns[guestC.steamID] = guestC
	r.conns[specC.steamID] = specC

	// host(slot 0) 与 guest(slot 1) 使用完全相同的记录键 (0x000101), 必须各自隔离
	hub.HandleWorldBinary(hostC, makeWorldUpsert([]byte{0x01, 0x01, 0x00, 'A'}))
	hub.HandleWorldBinary(guestC, makeWorldUpsert([]byte{0x01, 0x01, 0x00, 'B'}))

	hostBin := countBinaryInChannel(hostC.send)
	if hostBin != 0 {
		t.Fatalf("racer must not receive world sync binaries, got %d", hostBin)
	}
	specMsgs := drainBinaryChannel(specC.send)
	if len(specMsgs) != 2 {
		t.Fatalf("spectator expected 2 live upserts, got %d", len(specMsgs))
	}
	for _, m := range specMsgs {
		if len(m) < 7 || m[0] != worldSyncMagic || m[1] != worldMsgUpsert {
			t.Fatalf("unexpected world frame header: %v", m)
		}
	}
	if specMsgs[0][2] != 0 || specMsgs[1][2] != 1 {
		t.Fatalf("slot header mismatch: %v / %v", specMsgs[0][:3], specMsgs[1][:3])
	}
	if r.worldState[0].records[0x000101].data[3] != 'A' || r.worldState[1].records[0x000101].data[3] != 'B' {
		t.Fatalf("slot buckets collided: %+v", r.worldState)
	}

	// WS 抖动 Disconnect 不应清掉 placed 缓存 (由 TTL 和 markRemoved 负责清理)
	r.placed[0] = make(map[string]rankedPlacedItem)
	r.placed[0]["x"] = rankedPlacedItem{id: "x", d: "rope|abc"}
	hub.Disconnect(hostC)
	if len(r.placed[0]) != 1 {
		t.Fatalf("WS disconnect must not wipe placed cache for reconnect")
	}
	// 恢复 host 连接
	r.conns[hostC.steamID] = hostC

	// Remove 只删指定槽位的键, 观战者收到 Remove 帧
	if !hub.HandleWorldBinary(hostC, makeWorldRemove(0x000101)) {
		t.Fatalf("world binary should be handled")
	}
	_ = drainBinaryChannel(specC.send)
	if b0 := r.worldState[0]; b0 != nil {
		if _, ok := b0.records[0x000101]; ok {
			t.Fatalf("slot 0 record should be removed")
		}
	}
	if _, ok := r.worldState[1].records[0x000101]; !ok {
		t.Fatalf("slot 1 record must survive slot 0 removal")
	}

	// 中途加入的新观战者请求 Resync, 只收到尚未删除的 slot 1 快照; 观战者自己发 Upsert 不允许写入桶
	lateSpec := newFakeWorldConn(r, "765611980000000004", 3, true)
	r.conns[lateSpec.steamID] = lateSpec
	t.Cleanup(func() { lateSpec.ws.conn.Close() })
	hub.HandleWorldBinary(lateSpec, makeWorldUpsert([]byte{0x01, 0x09, 0x00, 'X'}))
	if _, ok := r.worldState[2]; ok {
		t.Fatalf("spectator upsert must not create world bucket")
	}
	hub.HandleWorldBinary(lateSpec, []byte{worldSyncMagic, worldMsgResync})
	resyncMsgs := drainBinaryChannel(lateSpec.send)
	joined := bytes.Join(resyncMsgs, nil)
	if !bytes.Contains(joined, []byte("B")) || bytes.Contains(joined, []byte("A")) {
		t.Fatalf("resync snapshot mismatch: %v", resyncMsgs)
	}

	// 过期桶 TTL 清理
	r.worldState[1].records[0x000101] = worldBucketRecord{
		data:      []byte{0x01, 0x01, 0x00, 'B'},
		updatedAt: time.Now().Add(-worldRecordTTL - time.Second),
	}
	r.pruneWorldStateLocked(time.Now())
	if _, ok := r.worldState[1]; ok {
		t.Fatalf("expired slot bucket should be pruned")
	}
}

func TestWorldEventRateLimitAndTrafficLevelGuard(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()
	code := createWorldTestRoom(t, hub, now, rankedMagicBaseMs+1)
	r := hub.rooms[code]
	hostC := newFakeWorldConn(r, "765611980000000001", 0, false)
	specC := newFakeWorldConn(r, "765611980000000003", 2, true)
	t.Cleanup(func() { hostC.ws.conn.Close(); specC.ws.conn.Close() })
	r.conns[hostC.steamID] = hostC
	r.conns[specC.steamID] = specC

	ev := []byte{worldSyncMagic, worldMsgEvent, 0x01, 0x02, 0x03}
	hub.HandleWorldBinary(hostC, ev)
	hub.HandleWorldBinary(hostC, ev) // 50ms 内第二条应被限流
	if got := len(drainBinaryChannel(specC.send)); got != 1 {
		t.Fatalf("event rate limit failed, got %d frames", got)
	}

	// 高流量档位 (level>=2) 丢弃 upsert 转发, 但 remove 仍然透传
	g := NewTrafficGuard(TrafficGuardConfig{MonthlyBudgetBytes: 100})
	g.level = 2
	hub.SetTrafficGuard(g)
	hub.HandleWorldBinary(hostC, makeWorldUpsert([]byte{0x01, 0x02, 0x00, 0x55}))
	if got := len(drainBinaryChannel(specC.send)); got != 0 {
		t.Fatalf("lowpower level must suppress world upserts, got %d", got)
	}
	hub.HandleWorldBinary(hostC, makeWorldRemove(2))
	if got := len(drainBinaryChannel(specC.send)); got != 1 {
		t.Fatalf("remove must not be suppressed in lowpower level, got %d", got)
	}
}

func TestWorldEcoPendingForwardEventuallyDeliversAndSplitsLargeFrames(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()
	code := createWorldTestRoom(t, hub, now, rankedMagicBaseMs+1)
	r := hub.rooms[code]
	hostC := newFakeWorldConn(r, "765611980000000001", 0, false)
	specC := newFakeWorldConn(r, "765611980000000003", 2, true)
	t.Cleanup(func() { hostC.ws.conn.Close(); specC.ws.conn.Close() })
	r.conns[hostC.steamID] = hostC
	r.conns[specC.steamID] = specC

	g := NewTrafficGuard(TrafficGuardConfig{MonthlyBudgetBytes: 100})
	g.level = 1
	hub.SetTrafficGuard(g)

	// 连续发多批不同 key 的 Upsert: 第一次立即转发, 后续在 330ms 内进入 pendingForward 而不丢失
	hub.HandleWorldBinary(hostC, makeWorldUpsert([]byte{0x01, 0x01, 0x00, 'A'}))
	first := drainBinaryChannel(specC.send)
	if len(first) != 1 {
		t.Fatalf("expected immediate first forward, got %d", len(first))
	}
	hub.HandleWorldBinary(hostC, makeWorldUpsert([]byte{0x01, 0x02, 0x00, 'B'}))
	hub.HandleWorldBinary(hostC, makeWorldUpsert([]byte{0x01, 0x03, 0x00, 'C'}))
	if got := len(drainBinaryChannel(specC.send)); got != 0 {
		t.Fatalf("expected rate-limited frames to be held, got %d", got)
	}
	// 时间推进超过 330ms 后再来一批, 之前积压的 B/C 必须随本轮一起转发出去
	hub.nowFn = func() time.Time { return now.Add(400 * time.Millisecond) }
	hub.HandleWorldBinary(hostC, makeWorldUpsert([]byte{0x01, 0x04, 0x00, 'D'}))
	later := bytes.Join(drainBinaryChannel(specC.send), nil)
	if !bytes.Contains(later, []byte("B")) || !bytes.Contains(later, []byte("C")) || !bytes.Contains(later, []byte("D")) {
		t.Fatalf("eco pending records were lost: %q", later)
	}
	hub.nowFn = time.Now

	// 大批量大包分片测试: 200 条 1.8KB 记录, 每个下行包不得超过 worldMaxDownFrameBytes 且总记录数无损
	hub.SetTrafficGuard(nil)
	bigRecords := make([][]byte, 200)
	for i := 0; i < 200; i++ {
		rec := make([]byte, 1800)
		rec[0], rec[1], rec[2] = 0x01, byte(i), byte(i>>8)
		rec[3] = 'Z'
		bigRecords[i] = rec
	}
	hub.HandleWorldBinary(hostC, makeWorldUpsert(bigRecords...))
	frames := drainBinaryChannel(specC.send)
	if len(frames) < 2 {
		t.Fatalf("expected large batch to be split into multiple frames, got %d", len(frames))
	}
	totalRecords := 0
	for _, f := range frames {
		if len(f) > worldMaxDownFrameBytes+16 {
			t.Fatalf("down frame too large: %d bytes", len(f))
		}
		totalRecords += int(binary.LittleEndian.Uint16(f[3:5]))
	}
	if totalRecords != 200 {
		t.Fatalf("expected 200 records after split, got %d", totalRecords)
	}
}

func TestWorldResyncOnlyToRacersAndMarkRemovedClearsWorld(t *testing.T) {
	now := time.Now()
	hub := NewRankedHub()
	defer hub.Close()
	code := createWorldTestRoom(t, hub, now, rankedMagicBaseMs+1)
	r := hub.rooms[code]
	hostC := newFakeWorldConn(r, "765611980000000001", 0, false)
	guestC := newFakeWorldConn(r, "765611980000000002", 1, false)
	specC := newFakeWorldConn(r, "765611980000000003", 2, true)
	spec2C := newFakeWorldConn(r, "765611980000000004", 3, true)
	for _, c := range []*rankedConn{hostC, guestC, specC, spec2C} {
		t.Cleanup(func() { c.ws.conn.Close() })
		r.conns[c.steamID] = c
	}
	r.participants["765611980000000004"] = &rankedParticipant{
		steamID: "765611980000000004", name: "Spec2", slot: 3, role: "spectator", state: "joined", lastSeen: now,
	}

	// 上行 0x50 帧不会发给选手 (包括 0x50 0x05 请求)
	hub.HandleWorldBinary(specC, []byte{worldSyncMagic, worldMsgResync})
	for _, c := range []*rankedConn{specC, spec2C} {
		for _, m := range drainBinaryChannel(c.send) {
			if m[0] == worldSyncMagic {
				t.Fatalf("spectator must not receive world resync request")
			}
		}
	}
	resyncPayload := func(ch chan wsOutMsg) []byte {
		var out []byte
		for _, m := range drainBinaryChannel(ch) {
			if len(m) == 2 && m[0] == worldSyncMagic {
				out = append(out, m...)
			}
		}
		return out
	}
	if got := resyncPayload(hostC.send); !bytes.Equal(got, []byte{worldSyncMagic, worldMsgResync}) {
		t.Fatalf("racer host should receive resync request, got %v", got)
	}
	_ = resyncPayload(guestC.send)

	// 3s 内再次请求: 服务端桶仍回放, 但不再触发选手重发
	hub.HandleWorldBinary(specC, []byte{worldSyncMagic, worldMsgResync})
	if got := resyncPayload(hostC.send); len(got) != 0 {
		t.Fatalf("resync to racers must be rate limited within 3s, got %v", got)
	}

	// 桶有数据后 markRemoved 广播 Clear
	hub.HandleWorldBinary(hostC, makeWorldUpsert([]byte{0x01, 0x05, 0x00, 'K'}))
	_ = drainBinaryChannel(specC.send)
	p := r.participants[hostC.steamID]
	r.markRemovedLocked(p, now)
	_ = drainBinaryChannel(hostC.send)
	_ = drainBinaryChannel(guestC.send)
	specGot := drainBinaryChannel(specC.send)
	foundClear := false
	for _, m := range specGot {
		if len(m) == 3 && m[0] == worldSyncMagic && m[1] == worldMsgClear {
			foundClear = true
		}
	}
	if !foundClear {
		t.Fatalf("expected Clear frame broadcast after markRemoved")
	}
}

func drainBinaryChannel(ch chan wsOutMsg) [][]byte {
	var out [][]byte
	for {
		select {
		case m := <-ch:
			if m.binary != nil {
				out = append(out, m.binary)
			}
		default:
			return out
		}
	}
}

func countBinaryInChannel(ch chan wsOutMsg) int {
	return len(drainBinaryChannel(ch))
}

func createWorldTestRoom(t *testing.T, hub *RankedHub, now time.Time, autoEnd int) string {
	t.Helper()
	_, snap, err := hub.CreateRoom(&rankedRequest{
		HostSteamID: "765611980000000001", PlayerName: "WorldHost", MaxPlayers: 2,
		GhostsVisible: true, SecretSeed: true, SpectatorsAllowed: true,
		AutoEndMs: autoEnd, GameVersion: "3.2.0", MapSetHash: "worldtest",
	}, now)
	if err != nil {
		t.Fatalf("create world room failed: %v", err)
	}
	r := hub.rooms[stringFromRoomCode(t, snap)]
	// 直接注册一名 runner 以满足结构完整, 再手动挂上测试 conn
	r.participants["765611980000000002"] = &rankedParticipant{
		steamID: "765611980000000002", name: "Guest", slot: 1, role: "runner", state: "running", lastSeen: now,
	}
	r.participants["765611980000000003"] = &rankedParticipant{
		steamID: "765611980000000003", name: "Spec", slot: 2, role: "spectator", state: "joined", lastSeen: now,
	}
	return r.code
}

func newFakeWorldConn(r *rankedRoom, steamID string, slot int, spec bool) *rankedConn {
	a, b := net.Pipe()
	_ = a
	return &rankedConn{
		ws:      &wsConn{conn: b, br: bufio.NewReader(b)},
		room:    r,
		steamID: steamID,
		slot:    slot,
		spectating: spec,
		send:    make(chan wsOutMsg, 64),
		closed:  make(chan struct{}),
	}
}

func stringFromRoomCode(t *testing.T, snap []byte) string {
	t.Helper()
	var m map[string]any
	if err := json.Unmarshal(snap, &m); err != nil {
		t.Fatalf("parse room snap: %v", err)
	}
	race := m["race"].(map[string]any)
	return race["inviteCode"].(string)
}
