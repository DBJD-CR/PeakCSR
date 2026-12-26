package live

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"
)

func intPtr(v int) *int { return &v }

func makeSignedPush(room, sid, opp, phase string, prog float64, now time.Time) PushPayload {
	ts := now.UnixMilli()
	p := PushPayload{
		SteamID:         sid,
		RoomCode:        room,
		OpponentSteamID: opp,
		Phase:           phase,
		Format:          0,
		Ascent:          4,
		Playstyle:       0,
		StartedAtMs:     ts - 60_000,
		Progress:        prog,
		Biome:           "ALPINE",
		Stamina: &StaminaPayload{
			Main:  72,
			Extra: 18,
			Aff:   map[string]int{"inj": 12, "wt": 10},
		},
		Inv: &InvPayload{
			Selected: 0,
			HasBag:   true,
			Slots: []*ItemSlot{
				{ID: intPtr(12), Key: "RopeShooter", Uses: 2},
				{ID: intPtr(45), Key: "Lollipop"},
				nil,
			},
			Bag: []*ItemSlot{
				{ID: intPtr(7), Key: "Bandages"},
			},
		},
		Splits: []SplitPoint{
			{Key: "SHORE", ElapsedMs: 180_000},
		},
		Name: "ClimberA",
		Elo:  1520,
		TS:   ts,
	}
	p.Sig = ComputePushSignature(room, sid, phase, ts, DefaultSharedSalt)
	return p
}

func TestPushSignatureAndValidation(t *testing.T) {
	now := time.Now()
	p := makeSignedPush("ABC123", "76561198000000001", "76561198000000002", "running", 0.45, now)
	if err := ValidateAndSanitizePush(&p); err != nil {
		t.Fatalf("expected valid push, got %v", err)
	}
	if !VerifyPushSignature(&p, DefaultSharedSalt, now, 5*time.Minute) {
		t.Fatalf("expected signature verification to pass")
	}
	p.Sig = "0000000000000000"
	if VerifyPushSignature(&p, DefaultSharedSalt, now, 5*time.Minute) {
		t.Fatalf("expected tampered signature to fail")
	}
}

func TestHubEndToEndSSEAndPrivacy(t *testing.T) {
	cfg := DefaultHubConfig()
	cfg.CoalesceWindow = 15 * time.Millisecond
	hub := NewHub(cfg, nil)
	defer hub.Close()

	mux := http.NewServeMux()
	h := NewHandler(hub, ServerConfig{
		SharedSalt:        DefaultSharedSalt,
		RequireSignature:  true,
		TrustProxy:        true,
		HeartbeatInterval: 2 * time.Second,
	})
	h.RegisterRoutes(mux)

	ts := httptest.NewServer(mux)
	defer ts.Close()

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	req, err := http.NewRequestWithContext(ctx, http.MethodGet, ts.URL+"/api/live/stream", nil)
	if err != nil {
		t.Fatal(err)
	}
	resp, err := ts.Client().Do(req)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()

	if ct := resp.Header.Get("Content-Type"); !strings.HasPrefix(ct, "text/event-stream") {
		t.Fatalf("unexpected content-type: %q", ct)
	}

	scanner := bufio.NewScanner(resp.Body)
	readEvent := func() (string, string) {
		var ev, data string
		for scanner.Scan() {
			line := scanner.Text()
			if line == "" {
				if ev != "" || data != "" {
					return ev, data
				}
				continue
			}
			if strings.HasPrefix(line, "event: ") {
				ev = strings.TrimPrefix(line, "event: ")
			} else if strings.HasPrefix(line, "data: ") {
				data = strings.TrimPrefix(line, "data: ")
			}
		}
		t.Fatalf("stream closed before event arrived: %v", scanner.Err())
		return "", ""
	}

	ev, data := readEvent()
	if ev != "snapshot" {
		t.Fatalf("expected initial snapshot event, got %q", ev)
	}
	var snap SnapshotEvent
	if err := json.Unmarshal([]byte(data), &snap); err != nil {
		t.Fatalf("unmarshal snapshot: %v", err)
	}
	if len(snap.Matches) != 0 {
		t.Fatalf("expected 0 initial matches, got %d", len(snap.Matches))
	}

	// 推送一场对局（含 oppHint，即使只有单方上报也能完整成局）
	now := time.Now()
	push := makeSignedPush("SECRET99", "76561198000000001", "76561198000000002", "running", 0.42, now)
	push.OppHint = &OpponentHint{
		SteamID:  "76561198000000002",
		Name:     "ClimberB",
		Elo:      1480,
		Progress: 0.39,
		Stamina:  65,
		Health:   90,
	}
	rawPush, _ := json.Marshal(push)
	postResp, err := ts.Client().Post(ts.URL+"/api/live/push", "application/json", bytes.NewReader(rawPush))
	if err != nil {
		t.Fatal(err)
	}
	postResp.Body.Close()
	if postResp.StatusCode != http.StatusOK {
		t.Fatalf("expected push 200, got %d", postResp.StatusCode)
	}

	ev, data = readEvent()
	if ev != "upsert" {
		t.Fatalf("expected upsert event, got %q", ev)
	}
	// 确认真实房间号 SECRET99 绝对不能出现在 SSE 公开载荷里
	if strings.Contains(data, "SECRET99") {
		t.Fatalf("roomCode leaked into public SSE stream: %s", data)
	}

	var up UpsertEvent
	if err := json.Unmarshal([]byte(data), &up); err != nil {
		t.Fatalf("unmarshal upsert: %v", err)
	}
	if len(up.Matches) != 1 {
		t.Fatalf("expected 1 match in upsert, got %d", len(up.Matches))
	}
	m := up.Matches[0]
	if len(m.Players) != 2 {
		t.Fatalf("expected 2 players, got %d", len(m.Players))
	}
	if m.Players[0].Stamina == nil || m.Players[0].Stamina.Extra != 18 {
		t.Fatalf("expected extra stamina preserved, got %+v", m.Players[0].Stamina)
	}
	if m.Players[0].Inv == nil || len(m.Players[0].Inv.Slots) != 3 || m.Players[0].Inv.Slots[0].Key != "RopeShooter" {
		t.Fatalf("expected inventory preserved, got %+v", m.Players[0].Inv)
	}

	// 观战者加入后计数应变为 1
	specTs := time.Now().UnixMilli()
	specPush := PushPayload{
		SteamID:  "76561198000000099",
		RoomCode: "SECRET99",
		Phase:    "spectating",
		TS:       specTs,
		Sig:      ComputePushSignature("SECRET99", "76561198000000099", "spectating", specTs, DefaultSharedSalt),
	}
	specRaw, _ := json.Marshal(specPush)
	specResp, err := ts.Client().Post(ts.URL+"/api/live/push", "application/json", bytes.NewReader(specRaw))
	if err != nil {
		t.Fatal(err)
	}
	specResp.Body.Close()

	ev, data = readEvent()
	if ev != "upsert" {
		t.Fatalf("expected spectator upsert, got %q", ev)
	}
	if err := json.Unmarshal([]byte(data), &up); err != nil {
		t.Fatal(err)
	}
	if up.Matches[0].Spectators != 1 {
		t.Fatalf("expected 1 spectator, got %d", up.Matches[0].Spectators)
	}
}

func TestPerIPConnectionLimit(t *testing.T) {
	cfg := DefaultHubConfig()
	cfg.MaxConnsPerIP = 2
	hub := NewHub(cfg, nil)
	defer hub.Close()

	s1, _, ok1 := hub.Subscribe("1.2.3.4")
	s2, _, ok2 := hub.Subscribe("1.2.3.4")
	_, _, ok3 := hub.Subscribe("1.2.3.4")
	if !ok1 || !ok2 || ok3 {
		t.Fatalf("expected limit 2 per IP, got ok1=%v ok2=%v ok3=%v", ok1, ok2, ok3)
	}
	hub.Unsubscribe(s1)
	s4, _, ok4 := hub.Subscribe("1.2.3.4")
	if !ok4 {
		t.Fatalf("expected subscribe after release to succeed")
	}
	hub.Unsubscribe(s2)
	hub.Unsubscribe(s4)
}

func TestLiveClimbCurveEndpointAndDecimation(t *testing.T) {
	cfg := DefaultHubConfig()
	hub := NewHub(cfg, nil)
	defer hub.Close()

	baseNow := time.UnixMilli(1700000100000)
	curNow := baseNow
	hub.nowFn = func() time.Time { return curNow }

	mux := http.NewServeMux()
	h := NewHandler(hub, ServerConfig{
		SharedSalt:       DefaultSharedSalt,
		RequireSignature: false,
		TrustProxy:       true,
	})
	h.RegisterRoutes(mux)
	ts := httptest.NewServer(mux)
	defer ts.Close()

	sidA := "76561198000000101"
	sidB := "76561198000000102"
	startMs := baseNow.UnixMilli() - 10_000

	// 推进 3 个采样点 + 对手 oppHint
	for i, prog := range []float64{0.12, 0.35, 0.62} {
		curNow = baseNow.Add(time.Duration(i*5) * time.Second)
		p := PushPayload{
			SteamID:         sidA,
			RoomCode:        "CURVE1",
			OpponentSteamID: sidB,
			Phase:           "running",
			Format:          0,
			Ascent:          2,
			StartedAtMs:     startMs,
			Progress:        prog,
			Down:            i == 1,
			Deaths:          map[int]int{2: 1}[i],
			Stamina: &StaminaPayload{
				Main: 60,
				Aff:  map[string]int{"pet": map[int]int{1: 100}[i]},
			},
			OppHint: &OpponentHint{
				SteamID:  sidB,
				Name:     "ClimberB",
				Progress: prog * 0.8,
			},
			Name: "ClimberA",
			TS:   curNow.UnixMilli(),
		}
		if err := ValidateAndSanitizePush(&p); err != nil {
			t.Fatalf("validate push %d: %v", i, err)
		}
		if _, ok := hub.IngestPush(&p); !ok {
			t.Fatalf("ingest push %d failed", i)
		}
	}

	// 选手 A 登顶封口
	curNow = baseNow.Add(25 * time.Second)
	peakPush := PushPayload{
		SteamID:         sidA,
		RoomCode:        "CURVE1",
		OpponentSteamID: sidB,
		Phase:           "finishing",
		Format:          0,
		Ascent:          2,
		StartedAtMs:     startMs,
		Progress:        1.0,
		PeakMs:          32_500,
		TS:              curNow.UnixMilli(),
	}
	_ = ValidateAndSanitizePush(&peakPush)
	matchID, ok := hub.IngestPush(&peakPush)
	if !ok || !IsValidMatchID(matchID) {
		t.Fatalf("unexpected matchID=%q ok=%v", matchID, ok)
	}

	// GET /api/live/curve
	resp, err := ts.Client().Get(ts.URL + "/api/live/curve?id=" + matchID)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("expected 200, got %d", resp.StatusCode)
	}
	var view CurveView
	if err := json.NewDecoder(resp.Body).Decode(&view); err != nil {
		t.Fatalf("decode curve: %v", err)
	}
	if !view.OK || view.ID != matchID || len(view.Players) != 2 {
		t.Fatalf("unexpected curve view: %+v", view)
	}
	ptsA := view.Players[0].Points
	ptsB := view.Players[1].Points
	if len(ptsA) != 4 {
		t.Fatalf("expected 4 points for player A (3 samples + peak seal), got %d: %+v", len(ptsA), ptsA)
	}
	lastA := ptsA[len(ptsA)-1]
	if lastA[0] != 32_500 || lastA[1] != 1000 {
		t.Fatalf("expected sealed peak [32500, 1000], got %+v", lastA)
	}
	if len(ptsB) != 3 {
		t.Fatalf("expected 3 oppHint points for player B, got %d: %+v", len(ptsB), ptsB)
	}
	evsA := view.Players[0].Events
	if len(evsA) != 3 {
		t.Fatalf("expected 3 events (down, petrify, death) for player A, got %d: %+v", len(evsA), evsA)
	}
	// 验证服务端兜底自动累加了昏迷、死亡与石化异常值
	snap := hub.Snapshot()
	if len(snap.Matches) != 1 || snap.Matches[0].Players[0].AffStats == nil {
		t.Fatalf("expected affStats on player snapshot")
	}
	affA := snap.Matches[0].Players[0].AffStats
	if affA.Downs != 1 || affA.Deaths != 1 || affA.Aff["pet"] != 100 {
		t.Fatalf("unexpected fallback affStats: %+v", affA)
	}
	if _, hasWt := affA.Aff["wt"]; hasWt {
		t.Fatalf("expected weight (wt) excluded from affStats, got %+v", affA.Aff)
	}
	if sanitized := sanitizeAffStats(&AffStatsPayload{Downs: 1, Aff: map[string]int{"wt": 147, "hot": 170}}); sanitized == nil || sanitized.Aff["hot"] != 170 || sanitized.Aff["wt"] != 0 {
		t.Fatalf("expected sanitizeAffStats to strip wt and keep hot, got %+v", sanitized)
	}
	// 验证显式 item ID 0 在清洗、深拷贝与 JSON 序列化中完整保留，而缺失 ID 仍省略
	zeroSlot := sanitizeItemSlot(&ItemSlot{ID: intPtr(0), Key: "Airplane Food", Uses: 1})
	absentSlot := sanitizeItemSlot(&ItemSlot{Key: "RopeShooter"})
	if zeroSlot == nil || zeroSlot.ID == nil || *zeroSlot.ID != 0 {
		t.Fatalf("expected explicit zero ID preserved, got %+v", zeroSlot)
	}
	if absentSlot == nil || absentSlot.ID != nil {
		t.Fatalf("expected absent ID to stay nil, got %+v", absentSlot)
	}
	zeroBytes, err := json.Marshal(cloneItemSlot(zeroSlot))
	if err != nil || !strings.Contains(string(zeroBytes), `"id":0`) {
		t.Fatalf("expected serialized JSON to preserve id:0, got %s (err=%v)", string(zeroBytes), err)
	}
	absentBytes, err := json.Marshal(cloneItemSlot(absentSlot))
	if err != nil || strings.Contains(string(absentBytes), `"id"`) {
		t.Fatalf("expected serialized JSON to omit absent id, got %s (err=%v)", string(absentBytes), err)
	}

	// 非法 ID 返回 400
	badResp, err := ts.Client().Get(ts.URL + "/api/live/curve?id=bad")
	if err != nil {
		t.Fatal(err)
	}
	badResp.Body.Close()
	if badResp.StatusCode != http.StatusBadRequest {
		t.Fatalf("expected 400 for invalid id, got %d", badResp.StatusCode)
	}

	// 验证 appendCurvePoint 渐进抽稀不会超过内存上限
	slot := &playerSlot{steamID: "test"}
	for i := 1; i <= MaxCurvePoints+50; i++ {
		appendCurvePoint(slot, int64(i)*2000, (i*1000)/(MaxCurvePoints+50))
	}
	if len(slot.curve) > MaxCurvePoints {
		t.Fatalf("curve exceeded max points: %d", len(slot.curve))
	}
	// 直接构造超过输出上限的输入, 验证 downsampleCurve 等距抽稀到 MaxCurveOutPoints 且首尾必保留
	raw := make([]curvePoint, MaxCurvePoints+50)
	for i := range raw {
		raw[i] = curvePoint{t: int64(i+1) * 2000, p: (i * 1000) / (MaxCurvePoints + 50)}
	}
	out := downsampleCurve(raw, MaxCurveOutPoints)
	if len(out) != MaxCurveOutPoints {
		t.Fatalf("expected %d downsampled points, got %d", MaxCurveOutPoints, len(out))
	}
	if out[0][0] != raw[0].t || out[len(out)-1][0] != raw[len(raw)-1].t {
		t.Fatalf("downsample did not preserve endpoints")
	}
}

func TestReviewFixesSecurityAndConcurrency(t *testing.T) {
	now := time.Unix(1_750_000_000, 0)

	// 1. 极端未来时间戳（+300 年）不可因 Duration 溢出绕过校验
	farFutureMs := now.AddDate(300, 0, 0).UnixMilli()
	farPush := PushPayload{
		SteamID:  "76561198000000011",
		RoomCode: "FUTURE1",
		Phase:    "running",
		TS:       farFutureMs,
		Sig:      ComputePushSignature("FUTURE1", "76561198000000011", "running", farFutureMs, DefaultSharedSalt),
	}
	if VerifyPushSignature(&farPush, DefaultSharedSalt, now, 5*time.Minute) {
		t.Fatalf("expected extreme future timestamp to be rejected")
	}

	// 2. ExtractClientIP 忽略客户端可伪造的 CF-Connecting-IP / X-Real-IP，仅信 X-Forwarded-For
	req := httptest.NewRequest(http.MethodPost, "/api/live/push", nil)
	req.RemoteAddr = "127.0.0.1:54321"
	req.Header.Set("CF-Connecting-IP", "1.1.1.1")
	req.Header.Set("X-Real-IP", "2.2.2.2")
	req.Header.Set("X-Forwarded-For", "203.0.113.9")
	if got := ExtractClientIP(req, true); got != "203.0.113.9" {
		t.Fatalf("expected X-Forwarded-For 203.0.113.9, got %q", got)
	}

	// 3. RateLimiter 满表时绝不驱逐未过期活跃桶
	rl := NewRateLimiter(1, time.Minute, 2)
	if !rl.Allow("a", now) || rl.Allow("a", now) {
		t.Fatalf("expected key 'a' to hit limit=1")
	}
	if !rl.Allow("b", now) {
		t.Fatalf("expected key 'b' admitted")
	}
	if rl.Allow("c", now) {
		t.Fatalf("expected new key 'c' rejected when table full of active buckets")
	}
	if rl.Allow("a", now) {
		t.Fatalf("expected active bucket 'a' to stay rate limited")
	}

	// 4. Hub 槽位保护、void 无胜者、leave 后不回退在线、并发 Snapshot 只读、presence 过期 upsert、慢订阅溢出关闭
	curNow := now
	cfg := DefaultHubConfig()
	cfg.CoalesceWindow = 10 * time.Millisecond
	hub := NewHub(cfg, nil)
	defer hub.Close()
	hub.nowFn = func() time.Time { return curNow }

	sidA := "76561198000000101"
	sidB := "76561198000000102"
	sidC := "76561198000000103"

	pA := makeSignedPush("ROOM88", sidA, sidB, "running", 0.4, curNow)
	pB := makeSignedPush("ROOM88", sidB, sidA, "running", 0.5, curNow)
	if _, ok := hub.IngestPush(&pA); !ok {
		t.Fatalf("ingest A failed")
	}
	if _, ok := hub.IngestPush(&pB); !ok {
		t.Fatalf("ingest B failed")
	}

	// 陌生第三方 C 上报必须被拒绝且不改写房间格式或 B 的进度
	pC := makeSignedPush("ROOM88", sidC, sidA, "running", 0.99, curNow)
	pC.Format = 1
	if _, ok := hub.IngestPush(&pC); ok {
		t.Fatalf("expected unknown third player C to be rejected")
	}
	snap := hub.Snapshot()
	if len(snap.Matches) != 1 || snap.Matches[0].Format != 0 || snap.Matches[0].Players[1].Progress != 0.5 {
		t.Fatalf("room or slot B was polluted by C: %+v", snap.Matches)
	}

	// 权威玩家 B 主动 leave 后，即使刚有 lastSeenAt 也必须立刻离线
	leaveB := PushPayload{SteamID: sidB, RoomCode: "ROOM88", Phase: "leave", TS: curNow.UnixMilli()}
	_ = ValidateAndSanitizePush(&leaveB)
	hub.IngestPush(&leaveB)
	snap = hub.Snapshot()
	if snap.Matches[0].Players[1].Online {
		t.Fatalf("expected authoritative player B to be offline after leave")
	}

	// 观战者过期时并发调用 Snapshot 不应触发 map 并发写 race
	spec := PushPayload{SteamID: sidC, RoomCode: "ROOM88", Phase: "spectating", TS: curNow.UnixMilli()}
	_ = ValidateAndSanitizePush(&spec)
	hub.IngestPush(&spec)
	curNow = now.Add(50 * time.Second)
	var wg sync.WaitGroup
	for i := 0; i < 8; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			s := hub.Snapshot()
			if len(s.Matches) == 1 && s.Matches[0].Spectators != 0 {
				t.Errorf("expected expired spectator excluded from view, got %d", s.Matches[0].Spectators)
			}
		}()
	}
	wg.Wait()

	// sweepExpiredLocked 应检测到观战者/在线超时并标 dirtyUpsert，但不延长 m.updatedAt
	hub.mu.Lock()
	m := hub.matches["ROOM88"]
	beforeUpdated := m.updatedAt
	changed := hub.sweepExpiredLocked(curNow)
	_, isDirty := hub.dirtyUpsert[m.id]
	afterUpdated := m.updatedAt
	hub.mu.Unlock()
	if !changed || !isDirty || !afterUpdated.Equal(beforeUpdated) {
		t.Fatalf("expected sweep to emit dirty upsert without extending updatedAt (changed=%v dirty=%v)", changed, isDirty)
	}

	// void 终局即使某方曾有 peakMs 也必须保持 winnerID 为空
	curNow = now.Add(55 * time.Second)
	voidFinish := makeSignedPush("ROOM88", sidA, sidB, "finished", 1.0, curNow)
	voidFinish.PeakMs = 20_000
	voidFinish.EndReason = "void"
	hub.IngestPush(&voidFinish)
	snap = hub.Snapshot()
	if snap.Matches[0].WinnerID != "" {
		t.Fatalf("expected void match to stay winnerless, got %q", snap.Matches[0].WinnerID)
	}

	// 慢订阅者队列溢出时关闭 sub.Done() 触发重连，不 panic
	sub, _, ok := hub.Subscribe("198.51.100.7")
	if !ok {
		t.Fatalf("subscribe failed")
	}
	for i := 0; i < 32; i++ {
		hub.fanout([]*Subscriber{sub}, sseMessage{event: "upsert", data: []byte("{}")})
	}
	select {
	case <-sub.Done():
	default:
		t.Fatalf("expected slow subscriber done channel to close on overflow")
	}
	hub.Unsubscribe(sub)

	// 5. ProfileCache 满容时刷新失败应保留已有成功档案
	pc := NewProfileCache("", 8*time.Minute, nil)
	pc.maxEntries = 1
	pc.entries[sidA] = &CachedProfile{
		SteamID:  sidA,
		Name:     "AuthoritativeName",
		Elo:      1888,
		LoadedAt: now.Add(-10 * time.Minute),
	}
	pc.storeFailure(sidA)
	if got := pc.entries[sidA]; got == nil || got.Failed || got.Name != "AuthoritativeName" {
		t.Fatalf("expected previous authoritative profile preserved on refresh failure, got %+v", got)
	}
}
