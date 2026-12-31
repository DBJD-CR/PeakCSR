package live

import (
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestLobbyChatSignatureAndSanitize(t *testing.T) {
	now := time.UnixMilli(1700000000000)
	sig := computeChatSig(chatSignatureContextWS, "76561198000000001", now.UnixMilli(), DefaultSharedSalt)
	if !verifyChatSig(chatSignatureContextWS, "76561198000000001", now.UnixMilli(), sig, DefaultSharedSalt, now, 5*time.Minute) {
		t.Fatalf("expected valid signature to pass")
	}
	// 过期时间戳拒绝
	if verifyChatSig(chatSignatureContextWS, "76561198000000001", now.UnixMilli(), sig, DefaultSharedSalt, now.Add(10*time.Minute), 5*time.Minute) {
		t.Fatalf("expected stale timestamp to be rejected")
	}
	// 换 scope 不能用
	if verifyChatSig(chatSignatureContextHL, "76561198000000001", now.UnixMilli(), sig, DefaultSharedSalt, now, 5*time.Minute) {
		t.Fatalf("expected cross-scope signature replay to be rejected")
	}

	got := sanitizePlainChatText("  <b>Hello</b>\nWorld  ", 50)
	if strings.Contains(got, "<") || strings.Contains(got, ">") || strings.Contains(got, "\n") {
		t.Fatalf("expected rich text tags and newlines stripped, got %q", got)
	}
}

func TestLobbyChatHighlightValidationAndDedup(t *testing.T) {
	hub := NewLobbyChatHub(LobbyChatConfig{RequireSig: true})
	now := time.UnixMilli(1700000000000)
	hub.nowFn = func() time.Time { return now }

	steam := "76561198000000001"
	// 1. 极限绝杀: 合法广播一次, 同房间第二次去重 (带 TargetSteamID 防持锁内重入 h.mu 死锁回归)
	done := make(chan struct{})
	go func() {
		defer close(done)
		kind, reason := hub.processHighlight(&HighlightEvent{
			Kind: "close", Actor: "饼饼", Target: "对手A", TargetSteamID: "76561198000000002",
			WinMs: 842110, LoseMs: 843050, DiffMs: 940, MatchKey: "ABC123|999", Format: 0,
		}, steam, "饼饼", now)
		if kind != "close" {
			t.Errorf("expected close applied, got %q (%s)", kind, reason)
		}
	}()
	select {
	case <-done:
	case <-time.After(2 * time.Second):
		t.Fatalf("processHighlight(close with TargetSteamID) deadlocked")
	}
	kind, reason := "close", ""
	_, reason = hub.processHighlight(&HighlightEvent{
		Kind: "close", Actor: "饼饼", Target: "对手A", WinMs: 842110, LoseMs: 843050, DiffMs: 940, MatchKey: "ABC123|999",
	}, steam, "饼饼", now)
	if reason != "duplicate close" {
		t.Fatalf("expected duplicate close rejection, got %s", reason)
	}
	// 差距 5 秒不算极限绝杀
	_, reason = hub.processHighlight(&HighlightEvent{
		Kind: "close", Target: "对手B", WinMs: 800000, LoseMs: 805000, DiffMs: 5000, MatchKey: "XYZ999|1",
	}, steam, "饼饼", now)
	if reason == "" {
		t.Fatalf("expected >2.5s close to be rejected")
	}

	// 2. 个人 PB: 支持全山(标准+纯体术)与天阶7/8, 不支持天阶6/赛段
	kind, _ = hub.processHighlight(&HighlightEvent{
		Kind: "pb", Category: 0, SubKey: 0, Playstyle: 1, TimeMs: 600000, GainMs: 5000,
	}, steam, "饼饼", now)
	if kind != "pb" {
		t.Fatalf("expected pure-body allpeak personal PB allowed")
	}
	_, reason = hub.processHighlight(&HighlightEvent{
		Kind: "pb", Category: 1, SubKey: 6, Playstyle: 0, TimeMs: 600000, GainMs: 5000,
	}, steam, "饼饼", now)
	if reason != "category not eligible for personal pb broadcast" {
		t.Fatalf("expected ascent 6 personal PB to be filtered, got %s", reason)
	}
	kind, _ = hub.processHighlight(&HighlightEvent{
		Kind: "pb", Category: 1, SubKey: 8, Playstyle: 0, TimeMs: 550000, GainMs: 3000,
	}, steam, "饼饼", now)
	if kind != "pb" {
		t.Fatalf("expected ascent 8 personal PB allowed")
	}

	// 3. 段位晋升: 只允许 1(登山家) 和 2(夏尔巴), 且同段位终身只播一次 (不随 TTL 过期, 重启不丢)
	_, reason = hub.processHighlight(&HighlightEvent{Kind: "tier", Tier: 3}, steam, "饼饼", now)
	if reason == "" {
		t.Fatalf("expected invalid tier 3 to be rejected")
	}
	kind, _ = hub.processHighlight(&HighlightEvent{Kind: "tier", Tier: 1}, steam, "饼饼", now)
	if kind != "tier" {
		t.Fatalf("expected alpinist tier allowed")
	}
	_, reason = hub.processHighlight(&HighlightEvent{Kind: "tier", Tier: 1}, steam, "饼饼", now)
	if reason != "already announced this tier" {
		t.Fatalf("expected duplicate tier to be rejected, got %s", reason)
	}
	if _, reason := hub.processHighlight(&HighlightEvent{Kind: "tier", Tier: 1}, steam, "饼饼", now.Add(48*time.Hour)); reason != "already announced this tier" {
		t.Fatalf("expected tier dedup after 48h, got %s", reason)
	}
	kind, _ = hub.processHighlight(&HighlightEvent{Kind: "tier", Tier: 2}, steam, "饼饼", now)
	if kind != "tier" {
		t.Fatalf("expected sherpa tier allowed")
	}
}

func TestLobbyChatTop1BoardVerification(t *testing.T) {
	var leaderID string = "76561198000000001"
	var leaderMs int64 = 700000
	var queryCount int

	// 伪造云端 PB 榜接口
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		queryCount++
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{
			"ok": true,
			"entries": []map[string]any{
				{"steam_id": leaderID, "value_ms": leaderMs},
			},
		})
	}))
	defer srv.Close()

	hub := NewLobbyChatHub(LobbyChatConfig{RequireSig: true, ProfileAPI: srv.URL})
	now := time.UnixMilli(1700000000000)
	hub.nowFn = func() time.Time { return now }

	steam := "76561198000000001"
	other := "76561198000000002"

	// 榜首是 steam 且成绩匹配 -> 通过
	kind, reason := hub.processHighlight(&HighlightEvent{
		Kind: "top1", Category: 0, SubKey: 0, Playstyle: 0, TimeMs: 700000,
	}, steam, "饼饼", now)
	if kind != "top1" {
		t.Fatalf("expected top1 applied, got %s", reason)
	}

	// 别人比现有榜首慢 -> 不是破纪录, 拒绝
	_, reason = hub.processHighlight(&HighlightEvent{
		Kind: "top1", Category: 0, SubKey: 0, Playstyle: 0, TimeMs: 710000,
	}, other, "小明", now)
	if reason != "not faster than current top1" {
		t.Fatalf("expected slower than current leader rejected, got %s", reason)
	}

	// D1 还没落库场景: 云端榜首还是别人 (比如旧纪录 700000), 小明跑出 695000 破了纪录 -> 放行!
	leaderID = other
	leaderMs = 700000
	_, reason = hub.processHighlight(&HighlightEvent{
		Kind: "top1", Category: 0, SubKey: 0, Playstyle: 0, TimeMs: 695000,
	}, other, "小明", now)
	if reason != "not faster than current top1" {
		// 注意: 上一步刚把基准缓存更新成 695000? 上一步失败不会更新基准, 当前基准仍是 700000; 但第一次成功的 steam 是 700000
	}
	// 重新核对: 第一次成功是 steam (700000), 当前 recordKey bestMs=700000; 695000 < 700000 应放行
	if reason != "" {
		t.Fatalf("expected faster than current leader to pass, got %s", reason)
	}

	// 云端已收录本人为榜首后, 相同成绩重复播报 -> 拒绝
	hub.mu.Lock()
	hub.top1BoardCache = make(map[string]top1BoardCacheEntry)
	hub.mu.Unlock()
	_, reason = hub.processHighlight(&HighlightEvent{
		Kind: "top1", Category: 0, SubKey: 0, Playstyle: 0, TimeMs: 695000,
	}, other, "小明", now)
	if reason != "not faster than last announced top1" && reason != "duplicate top1 time" {
		t.Fatalf("expected duplicate/same time rejected, got %s", reason)
	}

	// 细分维度独立 (标准 vs 纯体术)
	leaderID = steam
	leaderMs = 820000
	kind, reason = hub.processHighlight(&HighlightEvent{
		Kind: "top1", Category: 0, SubKey: 0, Playstyle: 1, TimeMs: 820000,
	}, steam, "饼饼", now)
	if kind != "top1" {
		t.Fatalf("expected purebody top1 independent from standard top1, got %s", reason)
	}
	if queryCount == 0 {
		t.Fatalf("expected upstream board queries to run")
	}
}

func TestLobbyChatWebSocketEndToEndAndAnnounce(t *testing.T) {
	hub := NewLobbyChatHub(LobbyChatConfig{
		RequireSig: true,
		AdminToken: "secret-admin-token",
	})
	mux := http.NewServeMux()
	hub.RegisterRoutes(mux)
	srv := httptest.NewServer(mux)
	defer srv.Close()
	defer hub.Close()

	// 直接测管理员广播接口与历史记录
	body := `{"title":"停服维护","message":"今晚22点停服更新，请提前结束对局","sound":true,"duration":15}`
	req, _ := http.NewRequest(http.MethodPost, srv.URL+"/api/chat/announce", strings.NewReader(body))
	req.Header.Set(adminTokenHeader, "wrong-token")
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
	if resp.StatusCode != http.StatusForbidden {
		t.Fatalf("expected 403 for bad admin token, got %d", resp.StatusCode)
	}

	req2, _ := http.NewRequest(http.MethodPost, srv.URL+"/api/chat/announce", strings.NewReader(body))
	req2.Header.Set(adminTokenHeader, "secret-admin-token")
	resp2, err := http.DefaultClient.Do(req2)
	if err != nil {
		t.Fatal(err)
	}
	defer resp2.Body.Close()
	if resp2.StatusCode != http.StatusOK {
		t.Fatalf("expected 200 for valid admin token, got %d", resp2.StatusCode)
	}

	hub.mu.Lock()
	last := hub.history[len(hub.history)-1]
	hub.mu.Unlock()
	if last.Kind != "notice" || !strings.Contains(last.M, "今晚22点停服更新") || last.Name != "停服维护" {
		t.Fatalf("expected announcement recorded in history with separated title/body, got %+v", last)
	}
}

func TestLobbyChatHighlightCarriesEloAndActorID(t *testing.T) {
	hub := NewLobbyChatHub(LobbyChatConfig{})
	now := time.Now()
	hub.nowFn = func() time.Time { return now }

	kind, reason := hub.processHighlight(&HighlightEvent{
		Kind: "pb", Category: 0, SubKey: 0, Playstyle: 0, TimeMs: 600000, GainMs: 2000,
	}, "76561198000000001", "饼饼", now)
	if kind != "pb" {
		t.Fatalf("expected pb applied, got %q (%s)", kind, reason)
	}
	last := hub.history[len(hub.history)-1]
	if last.Ev == nil || last.Ev.ActorSteamID != "76561198000000001" {
		t.Fatalf("expected highlight actor steamId persisted, got %+v", last.Ev)
	}
}

func TestLobbyChatHistoryPersistAndSeqResume(t *testing.T) {
	file := filepath.Join(t.TempDir(), "chat-history.json")
	now := time.Now()

	h1 := NewLobbyChatHub(LobbyChatConfig{HistoryFile: file})
	h1.nowFn = func() time.Time { return now }
	h1.mu.Lock()
	for i := 0; i < chatHistoryCap+10; i++ {
		h1.appendAndBroadcastLocked(chatWireMessage{Kind: "player", ID: "76561198000000001", Name: "A", M: fmt.Sprintf("msg-%d", i), At: now.UnixMilli()})
	}
	h1.mu.Unlock()
	lastSeqBefore := h1.seq
	// Close 应立即把脏历史同步落盘
	h1.Close()

	h2 := NewLobbyChatHub(LobbyChatConfig{HistoryFile: file})
	h2.nowFn = func() time.Time { return now }
	defer h2.Close()

	h2.mu.Lock()
	defer h2.mu.Unlock()
	if h2.seq != lastSeqBefore {
		t.Fatalf("expected seq restored to %d, got %d", lastSeqBefore, h2.seq)
	}
	if len(h2.history) != chatHistoryCap {
		t.Fatalf("expected capped history %d, got %d", chatHistoryCap, len(h2.history))
	}
	if h2.history[0].Seq != lastSeqBefore-chatHistoryCap+1 {
		t.Fatalf("history order or first seq wrong: %+v", h2.history[0])
	}

	h2.appendAndBroadcastLocked(chatWireMessage{Kind: "player", ID: "76561198000000002", Name: "B", M: "after-restart"})
	if h2.seq != lastSeqBefore+1 || h2.history[len(h2.history)-1].Seq != lastSeqBefore+1 {
		t.Fatalf("new message after restart must continue seq, got %d", h2.seq)
	}
}

func TestLobbyChatTierHighlightPersistAndBackfill(t *testing.T) {
	file := filepath.Join(t.TempDir(), "chat-history.json")
	now := time.Now()
	steam := "76561198000000001"

	h1 := NewLobbyChatHub(LobbyChatConfig{HistoryFile: file})
	h1.nowFn = func() time.Time { return now }
	if kind, _ := h1.processHighlight(&HighlightEvent{Kind: "tier", Tier: 1}, steam, "饼饼", now); kind != "tier" {
		t.Fatal("expected first alpinist highlight")
	}
	h1.Close()

	h2 := NewLobbyChatHub(LobbyChatConfig{HistoryFile: file})
	defer h2.Close()
	h2.nowFn = func() time.Time { return now.Add(72 * time.Hour) }
	if _, reason := h2.processHighlight(&HighlightEvent{Kind: "tier", Tier: 1}, steam, "饼饼", now.Add(72*time.Hour)); reason != "already announced this tier" {
		t.Fatalf("expected persisted tier dedup after restart, got %s", reason)
	}
	if kind, _ := h2.processHighlight(&HighlightEvent{Kind: "tier", Tier: 2}, steam, "饼饼", now); kind != "tier" {
		t.Fatalf("expected sherpa tier still allowed, got %q", kind)
	}

	// 模拟旧版落盘文件只有聊天历史、没有 tier_announced 字段: 加载时应从消息里回填
	raw, err := json.Marshal(chatDiskState{
		Seq: 5,
		Items: []chatWireMessage{
			{Seq: 5, Kind: "highlight", T: "m", At: now.UnixMilli(), Ev: &HighlightEvent{Kind: "tier", Tier: 1, ActorSteamID: steam}},
		},
	})
	if err != nil {
		t.Fatal(err)
	}
	file2 := filepath.Join(t.TempDir(), "legacy-chat-history.json")
	if err := os.WriteFile(file2, raw, 0644); err != nil {
		t.Fatal(err)
	}
	h3 := NewLobbyChatHub(LobbyChatConfig{HistoryFile: file2})
	defer h3.Close()
	if _, reason := h3.processHighlight(&HighlightEvent{Kind: "tier", Tier: 1}, steam, "饼饼", now.Add(72*time.Hour)); reason != "already announced this tier" {
		t.Fatalf("expected tier dedup backfilled from history items, got %s", reason)
	}
}
