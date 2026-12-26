package live

import (
	"testing"
	"time"
)

func boolPtr(v bool) *bool { return &v }

func pushRunningPair(h *Hub, t *testing.T, room, a, b string, startMs int64, rated bool) {
	t.Helper()
	for _, pair := range [][2]string{{a, b}, {b, a}} {
		p := makeSignedPush(room, pair[0], pair[1], "running", 0.1, time.UnixMilli(startMs))
		p.StartedAtMs = startMs
		p.Rated = boolPtr(rated)
		if _, ok := h.IngestPush(&p); !ok {
			t.Fatalf("running ingest failed for %s", room)
		}
	}
}

func pushFinishOne(h *Hub, t *testing.T, room, sid, opp string, startMs int64, endReason string, rated bool) {
	t.Helper()
	p := makeSignedPush(room, sid, opp, "finished", 1.0, time.UnixMilli(startMs))
	p.StartedAtMs = startMs
	p.Rated = boolPtr(rated)
	p.Winner = sid
	p.EndReason = endReason
	if _, ok := h.IngestPush(&p); !ok {
		t.Fatalf("finished ingest failed for %s", room)
	}
}

func getRoomAntiBoost(h *Hub, room string) float64 {
	h.mu.RLock()
	defer h.mu.RUnlock()
	m := h.matches[room]
	if m == nil {
		return -999
	}
	return h.computeAntiBoostLocked(m)
}

func TestLiveAntiBoostVoidAndUnsettledNotCounted(t *testing.T) {
	h := NewHub(DefaultHubConfig(), nil)
	defer h.Close()

	base := time.Now()
	nowOffset := time.Duration(0)
	h.nowFn = func() time.Time { return base.Add(nowOffset) }
	sidA := "76561198000000001"
	sidB := "76561198000000002"

	// 第 1 局正常结算 (T0 开赛, 5 分钟后结算)
	start1 := h.nowFn().UnixMilli()
	pushRunningPair(h, t, "R001", sidA, sidB, start1, true)
	nowOffset += 5 * time.Minute
	pushFinishOne(h, t, "R001", sidA, sidB, start1, "loser_died", true)

	// 第 2 局开赛, 之前只有 1 局有效交手 -> 权重 1.0 (不是衰减)
	nowOffset += 3 * time.Minute
	start2 := h.nowFn().UnixMilli()
	pushRunningPair(h, t, "R002", sidA, sidB, start2, true)
	if w := getRoomAntiBoost(h, "R002"); w != 1.0 {
		t.Fatalf("expected 1.0 with 1 prior settled game, got %v", w)
	}

	// 第 2 局平局/换图作废 (endReason=void): 不占交手次数
	nowOffset += 2 * time.Minute
	pushFinishOne(h, t, "R002", sidA, sidB, start2, "void", true)
	nowOffset += time.Minute
	start3 := h.nowFn().UnixMilli()
	pushRunningPair(h, t, "R003", sidA, sidB, start3, true)
	if w := getRoomAntiBoost(h, "R003"); w != 1.0 {
		t.Fatalf("expected void game NOT counted (want 1.0), got %v", w)
	}

	// 第 3 局未打完就退房/超时消失 -> 不应占交手次数
	nowOffset += time.Minute
	leave := PushPayload{SteamID: sidA, RoomCode: "R003", Phase: "leave", TS: h.nowFn().UnixMilli()}
	h.IngestPush(&leave)
	leaveB := PushPayload{SteamID: sidB, RoomCode: "R003", Phase: "leave", TS: h.nowFn().UnixMilli()}
	h.IngestPush(&leaveB)

	// 第 4 局开赛 (距 T1 结算 6 分钟): 窗口内仍只有 R001 一场有效结算 -> 权重 1.0
	nowOffset += time.Minute
	start4 := h.nowFn().UnixMilli()
	pushRunningPair(h, t, "R004", sidA, sidB, start4, true)
	if w := getRoomAntiBoost(h, "R004"); w != 1.0 {
		t.Fatalf("expected abandoned unfinished game NOT counted (want 1.0), got %v", w)
	}

	// 第 4 局正常结算 -> 有效交手累计 2 场, 第 5 局权重应为 0.5
	nowOffset += 4 * time.Minute
	pushFinishOne(h, t, "R004", sidA, sidB, start4, "loser_died", true)
	nowOffset += 2 * time.Minute
	start5 := h.nowFn().UnixMilli()
	pushRunningPair(h, t, "R005", sidA, sidB, start5, true)
	if w := getRoomAntiBoost(h, "R005"); w != 0.5 {
		t.Fatalf("expected 0.5 with 2 valid settled games, got %v", w)
	}

	// 第 5 局也结算 -> 有效交手累计 3 场, 第 6 局权重应为 0.0 且 MatchView 原样下发 0
	nowOffset += 4 * time.Minute
	pushFinishOne(h, t, "R005", sidA, sidB, start5, "loser_died", true)
	nowOffset += 2 * time.Minute
	start6 := h.nowFn().UnixMilli()
	pushRunningPair(h, t, "R006", sidA, sidB, start6, true)
	if w := getRoomAntiBoost(h, "R006"); w != 0.0 {
		t.Fatalf("expected 0.0 with 3 valid settled games, got %v", w)
	}

	snap := h.Snapshot()
	foundZero := false
	for _, mv := range snap.Matches {
		if len(mv.Players) == 2 && mv.Players[0].SteamID == sidA && mv.State == "running" && mv.AntiBoost == 0.0 {
			foundZero = true
		}
	}
	if !foundZero {
		t.Fatalf("expected MatchView to expose antiBoostWeight == 0 instead of forcing 1.0")
	}

	// 显式设定台账里 3 场有效结算的时间, 验证窗口左边界滚出逻辑
	t1SettledMs := start1 + 5*60_000
	newStartMs := t1SettledMs + 21*60_000
	h.mu.Lock()
	if byID := h.encounters[sidA+"|"+sidB]; byID != nil {
		// 清理后只保留构造的 3 场时间戳: 第 1 场在窗口外, 第 2/3 场在窗口内
		for k := range byID {
			delete(byID, k)
		}
		byID["m1"] = t1SettledMs
		byID["m2"] = newStartMs - 10*60_000
		byID["m3"] = newStartMs - 2*60_000
	}
	h.mu.Unlock()
	h.nowFn = func() time.Time { return time.UnixMilli(newStartMs) }
	start7 := h.nowFn().UnixMilli()
	pushRunningPair(h, t, "R007", sidA, sidB, start7, true)
	if w := getRoomAntiBoost(h, "R007"); w != 0.5 {
		t.Fatalf("expected window expiry to drop oldest encounter and give 0.5, got %v", w)
	}
}

func TestLiveAntiBoostVoidAfterSettleRollsBack(t *testing.T) {
	h := NewHub(DefaultHubConfig(), nil)
	defer h.Close()

	base := time.Now()
	nowOffset := time.Duration(0)
	h.nowFn = func() time.Time { return base.Add(nowOffset) }
	sidA := "76561198000000001"
	sidB := "76561198000000002"

	s1 := h.nowFn().UnixMilli()
	pushRunningPair(h, t, "V001", sidA, sidB, s1, true)
	nowOffset += 4 * time.Minute
	pushFinishOne(h, t, "V001", sidA, sidB, s1, "loser_died", true)

	nowOffset += 3 * time.Minute
	s2 := h.nowFn().UnixMilli()
	pushRunningPair(h, t, "V002", sidA, sidB, s2, true)
	nowOffset += 4 * time.Minute
	pushFinishOne(h, t, "V002", sidA, sidB, s2, "loser_died", true)

	nowOffset += 2 * time.Minute
	s3 := h.nowFn().UnixMilli()
	pushRunningPair(h, t, "V003", sidA, sidB, s3, true)
	if w := getRoomAntiBoost(h, "V003"); w != 0.5 {
		t.Fatalf("expected 0.5 with 2 valid prior games, got %v", w)
	}

	// V002 后续收到作废宣告 (endReason=void), 应回滚交手记录 -> V003 权重恢复 1.0
	pushFinishOne(h, t, "V002", sidA, sidB, s2, "void", true)
	if w := getRoomAntiBoost(h, "V003"); w != 1.0 {
		t.Fatalf("expected weight restore to 1.0 after void rollback, got %v", w)
	}
}
