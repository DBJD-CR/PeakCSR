package live

import (
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"testing"
	"time"
)

func TestCurrentBillingPeriodResetsOn17th(t *testing.T) {
	// 12/26 18:00 UTC+8 属于 12/17 - 1/17 账期
	loc := time.FixedZone("CST", 8*3600)
	now := time.Date(2026, 12, 26, 18, 0, 0, 0, loc)
	start, end := CurrentBillingPeriod(now, 17, 8)
	wantStart := time.Date(2026, 12, 17, 0, 0, 0, 0, loc)
	wantEnd := time.Date(2027, 1, 17, 0, 0, 0, 0, loc)
	if !start.Equal(wantStart) || !end.Equal(wantEnd) {
		t.Fatalf("period got [%v, %v), want [%v, %v)", start, end, wantStart, wantEnd)
	}

	// 1/16 23:59 UTC+8 仍属于 12/17 - 1/17 账期; 1/17 00:01 进入下一期
	beforeEnd := time.Date(2027, 1, 16, 23, 59, 0, 0, loc)
	s2, e2 := CurrentBillingPeriod(beforeEnd, 17, 8)
	if !s2.Equal(wantStart) || !e2.Equal(wantEnd) {
		t.Fatalf("before reset period mismatch: got [%v, %v)", s2, e2)
	}
	afterStart := time.Date(2027, 1, 17, 0, 1, 0, 0, loc)
	s3, _ := CurrentBillingPeriod(afterStart, 17, 8)
	if !s3.Equal(wantEnd) {
		t.Fatalf("after reset start got %v, want %v", s3, wantEnd)
	}
}

func TestTrafficGuardLevelsAndHysteresis(t *testing.T) {
	dir := t.TempDir()
	g := NewTrafficGuard(TrafficGuardConfig{
		MonthlyBudgetBytes: 1000,
		StateFilePath:      filepath.Join(dir, "state.json"),
	})
	defer g.Close()

	g.mu.Lock()
	g.usedBytes = 700
	lvl := g.computeLevelLocked(g.usedBytes)
	g.usedBytes = 760
	lvlEco := g.computeLevelLocked(g.usedBytes)
	g.usedBytes = 860
	lvlLow := g.computeLevelLocked(g.usedBytes)
	g.usedBytes = 960
	lvlProt := g.computeLevelLocked(g.usedBytes)
	// 仍在 95% 回差之上 (930 >= 920) 不降档: 先把当前档位置为 protected 模拟真实状态机
	g.level = TrafficModeProtected
	g.usedBytes = 930
	lvlHyst := g.computeLevelLocked(g.usedBytes)
	g.usedBytes = 700
	lvlBack := g.computeLevelLocked(g.usedBytes)
	g.mu.Unlock()

	if lvl != TrafficModeNormal || lvlEco != TrafficModeEco || lvlLow != TrafficModeLowPower || lvlProt != TrafficModeProtected {
		t.Fatalf("unexpected level ladder: %d %d %d %d", lvl, lvlEco, lvlLow, lvlProt)
	}
	if lvlHyst != TrafficModeProtected {
		t.Fatalf("expected hysteresis to keep protected at 93%%, got %d", lvlHyst)
	}
	if lvlBack != TrafficModeNormal {
		t.Fatalf("expected fallback to normal at 70%%, got %d", lvlBack)
	}
}

func TestTrafficMiddlewareProtectsP3ButNeverBlocksCore(t *testing.T) {
	g := &TrafficGuard{level: TrafficModeProtected, cfg: TrafficGuardConfig{MonthlyBudgetBytes: 1000}}
	next := http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.WriteHeader(http.StatusOK)
		_, _ = w.Write([]byte("ok"))
	})
	h := g.TrafficMiddleware(next)

	for _, path := range []string{"/api/live/stream", "/api/live/curve?id=m_123456789abc"} {
		req := httptest.NewRequest(http.MethodGet, path, nil)
		rec := httptest.NewRecorder()
		h.ServeHTTP(rec, req)
		if rec.Code != http.StatusTooManyRequests {
			t.Fatalf("P3 path %s should be 429 in protected mode, got %d", path, rec.Code)
		}
	}

	// 核心对局 WS / 房态回查 / 大厅搜索 / 战报路径经 Go mux 转发, 本中间件绝不拦截
	for _, path := range []string{"/ranked/races/ABC123/live", "/internal/races/ABC123", "/ranked/races", "/api/live/push"} {
		req := httptest.NewRequest(http.MethodGet, path, nil)
		rec := httptest.NewRecorder()
		h.ServeHTTP(rec, req)
		if rec.Code != http.StatusOK {
			t.Fatalf("core path %s must stay 200 in protected mode, got %d", path, rec.Code)
		}
	}
}
