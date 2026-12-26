package live

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func newTestPresenceHub(t *testing.T, cfg PresenceConfig) (*PresenceHub, *time.Time) {
	t.Helper()
	// 用当前真实时间向下对齐到 5 分钟桶, 避免 loadTrendFromDisk 按真实时钟清理 7 天前的测试数据
	cur := time.UnixMilli((time.Now().UnixMilli() / presenceDefaultBucketMs) * presenceDefaultBucketMs)
	cfg.TTL = 90 * time.Second
	h := NewPresenceHub(cfg)
	curPtr := new(time.Time)
	*curPtr = cur
	h.nowFn = func() time.Time { return *curPtr }
	t.Cleanup(h.Close)
	return h, curPtr
}

func postPresence(h *PresenceHub, body string, xff string) *httptest.ResponseRecorder {
	req := httptest.NewRequest(http.MethodPost, "/api/presence", strings.NewReader(body))
	if xff != "" {
		req.Header.Set("X-Forwarded-For", xff)
	}
	rec := httptest.NewRecorder()
	h.handlePost(rec, req)
	return rec
}

func getPresenceSummary(h *PresenceHub) map[string]any {
	req := httptest.NewRequest(http.MethodGet, "/api/presence/summary", nil)
	rec := httptest.NewRecorder()
	h.handleSummary(rec, req)
	var out map[string]any
	_ = json.Unmarshal(rec.Body.Bytes(), &out)
	return out
}

func TestPresenceFourPhaseMutualExclusionAndOffline(t *testing.T) {
	h, nowPtr := newTestPresenceHub(t, PresenceConfig{TrustProxy: true})

	players := []string{
		"76561198000000001", "76561198000000002", "76561198000000003",
		"76561198000000004", "76561198000000005",
	}
	phases := []string{"lobby", "queued", "active", "spectating"}
	for i, ph := range phases {
		res := postPresence(h, `{"steamId":"`+players[i]+`","phase":"`+ph+`","format":1,"ascent":7,"playstyle":1}`, "1.2.3.4")
		if res.Code != http.StatusOK {
			t.Fatalf("push %s status=%d body=%s", ph, res.Code, res.Body.String())
		}
	}

	sum := getPresenceSummary(h)
	if sum["online"].(float64) != 4 || sum["lobby"].(float64) != 1 ||
		sum["waiting"].(float64) != 1 || sum["active"].(float64) != 1 || sum["spectating"].(float64) != 1 {
		t.Fatalf("unexpected summary: %v", sum)
	}
	ascents := sum["ascents"].([]any)
	// queued 与 active 同赛制/天阶/玩法 -> 合并到 1 个分桶格子, 各自 waiting=1, active=1
	if len(ascents) != 1 {
		t.Fatalf("expected 1 merged ascent cell (waiting=1, active=1), got %d", len(ascents))
	}
	cell0 := ascents[0].(map[string]any)
	if cell0["waiting"].(float64) != 1 || cell0["active"].(float64) != 1 || cell0["players"].(float64) != 2 {
		t.Fatalf("unexpected ascent cell: %v", cell0)
	}

	// 同一个人从 queued 切到 lobby: 总人数不变, 计数互斥迁移
	res := postPresence(h, `{"steamId":"`+players[1]+`","phase":"lobby"}`, "1.2.3.4")
	if res.Code != http.StatusOK {
		t.Fatalf("switch to lobby failed: %d", res.Code)
	}
	sum = getPresenceSummary(h)
	if sum["online"].(float64) != 4 || sum["lobby"].(float64) != 2 || sum["waiting"].(float64) != 0 {
		t.Fatalf("phase switch not mutually exclusive: %v", sum)
	}

	// 主动离线删除
	res = postPresence(h, `{"steamId":"`+players[0]+`","phase":"idle"}`, "1.2.3.4")
	if res.Code != http.StatusOK {
		t.Fatalf("idle status=%d", res.Code)
	}
	sum = getPresenceSummary(h)
	if sum["online"].(float64) != 3 || sum["lobby"].(float64) != 1 {
		t.Fatalf("idle should remove player: %v", sum)
	}

	// 过期 TTL 后观战者也消失
	*nowPtr = nowPtr.Add(91 * time.Second)
	sum = getPresenceSummary(h)
	if sum["online"].(float64) != 0 || sum["empty"].(bool) != true {
		t.Fatalf("expired entries should not be counted: %v", sum)
	}
}

func TestPresenceValidationRateLimitAndCapacity(t *testing.T) {
	h, _ := newTestPresenceHub(t, PresenceConfig{MaxPlayers: 2, TrustProxy: true})

	if res := postPresence(h, `{"steamId":"123","phase":"lobby"}`, "1.1.1.1"); res.Code != http.StatusBadRequest {
		t.Fatalf("invalid steamId should 400, got %d", res.Code)
	}
	if res := postPresence(h, `{"steamId":"76561198000000001","phase":"bogus"}`, "1.1.1.1"); res.Code != http.StatusBadRequest {
		t.Fatalf("invalid phase should 400, got %d", res.Code)
	}

	// steamId 桶: 30 次/分钟, 第 31 次拒绝
	for i := 0; i < 30; i++ {
		if res := postPresence(h, `{"steamId":"76561198000000001","phase":"lobby"}`, "1.1.1.1"); res.Code != http.StatusOK {
			t.Fatalf("request %d should pass, got %d", i, res.Code)
		}
	}
	if res := postPresence(h, `{"steamId":"76561198000000001","phase":"lobby"}`, "1.1.1.1"); res.Code != http.StatusTooManyRequests {
		t.Fatalf("expected 429 after 30 steam pushes, got %d", res.Code)
	}

	// 容量上限: 已满 2 人且都未过期时第 3 人拒绝
	h2, _ := newTestPresenceHub(t, PresenceConfig{MaxPlayers: 1, TrustProxy: true})
	if res := postPresence(h2, `{"steamId":"76561198000000001","phase":"lobby"}`, "1.1.1.1"); res.Code != http.StatusOK {
		t.Fatalf("first player should pass, got %d", res.Code)
	}
	if res := postPresence(h2, `{"steamId":"76561198000000002","phase":"lobby"}`, "2.2.2.2"); res.Code != http.StatusServiceUnavailable {
		t.Fatalf("over capacity should 503, got %d", res.Code)
	}
}

func TestPresenceTrendPersistAndReload(t *testing.T) {
	dir := t.TempDir()
	file := filepath.Join(dir, "trend.json")

	h, nowPtr := newTestPresenceHub(t, PresenceConfig{StateFilePath: file, TrustProxy: true})
	postPresence(h, `{"steamId":"76561198000000001","phase":"lobby"}`, "1.1.1.1")
	postPresence(h, `{"steamId":"76561198000000002","phase":"active","format":0,"ascent":3}`, "1.1.1.1")

	h.tick(*nowPtr)
	*nowPtr = nowPtr.Add(5 * time.Minute)
	h.tick(*nowPtr)

	// 模拟重启: 新 Hub 读同一文件, 保留 7 天内历史
	h.Close()
	h2, _ := newTestPresenceHub(t, PresenceConfig{StateFilePath: file, TrustProxy: true})

	req := httptest.NewRequest(http.MethodGet, "/api/presence/trend?hours=24", nil)
	rec := httptest.NewRecorder()
	h2.handleTrend(rec, req)
	if rec.Code != http.StatusOK {
		t.Fatalf("trend status=%d", rec.Code)
	}
	var out struct {
		Points []struct {
			At      int64 `json:"at"`
			Online  int   `json:"online"`
			Lobby   int   `json:"lobby"`
			Waiting int   `json:"waiting"`
			Active  int   `json:"active"`
		} `json:"points"`
	}
	if err := json.Unmarshal(rec.Body.Bytes(), &out); err != nil {
		t.Fatalf("trend decode err: %v", err)
	}
	if len(out.Points) < 2 {
		t.Fatalf("expected persisted trend points, got %+v", out.Points)
	}
}
