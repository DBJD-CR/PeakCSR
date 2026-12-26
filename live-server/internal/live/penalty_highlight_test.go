package live

import (
	"testing"
	"time"
)

func TestPenaltyHighlightValidationAndDedup(t *testing.T) {
	hub := NewLobbyChatHub(LobbyChatConfig{RequireSig: true})
	now := time.UnixMilli(1700000000000)
	hub.nowFn = func() time.Time { return now }
	steam := "76561198000000001"

	// 1. 匹配冷却: 分钟数非法拒绝, 合法广播一次且去重, 昵称强制绑定上报者
	if kind, _ := hub.processHighlight(&HighlightEvent{Kind: "penalty", PenaltyType: 1, Value: 0}, steam, "违规者", now); kind != "" {
		t.Fatalf("expected zero cooldown to be rejected")
	}
	kind, reason := hub.processHighlight(&HighlightEvent{
		Kind: "penalty", PenaltyType: 1, Value: 30, Reason: "Malicious_Pull!<script>", Actor: "冒充他人",
	}, steam, "违规者", now)
	if kind != "penalty" {
		t.Fatalf("expected cooldown penalty applied, got %q (%s)", kind, reason)
	}
	lastEv := hub.history[len(hub.history)-1].Ev
	if lastEv.Actor != "违规者" || lastEv.Reason != "malicious_pullscript" {
		t.Fatalf("expected actor bound to reporter and reason sanitized, got %+v", lastEv)
	}
	if _, reason = hub.processHighlight(&HighlightEvent{
		Kind: "penalty", PenaltyType: 1, Value: 30, Reason: "malicious_pull",
	}, steam, "违规者", now); reason != "duplicate cooldown" {
		t.Fatalf("expected duplicate cooldown rejection, got %q", reason)
	}

	// 2. 封禁: 已过期解封时间拒绝, 永久封禁广播一次并去重
	if _, reason = hub.processHighlight(&HighlightEvent{
		Kind: "penalty", PenaltyType: 2, Value: now.Add(-time.Minute).UnixMilli(),
	}, steam, "违规者", now); reason != "ban already expired" {
		t.Fatalf("expected expired ban rejection, got %q", reason)
	}
	if kind, _ = hub.processHighlight(&HighlightEvent{Kind: "penalty", PenaltyType: 2, Value: 0}, steam, "违规者", now); kind != "penalty" {
		t.Fatalf("expected permanent ban applied, got %q", kind)
	}
	if _, reason = hub.processHighlight(&HighlightEvent{Kind: "penalty", PenaltyType: 2, Value: 0}, steam, "违规者", now); reason != "duplicate ban" {
		t.Fatalf("expected duplicate ban rejection, got %q", reason)
	}

	// 3. 漏洞作废: 缺 matchKey 拒绝, 同一局同一上报者去重, 不同人上报同一局不互相吞
	if _, reason = hub.processHighlight(&HighlightEvent{
		Kind: "penalty", PenaltyType: 3, Reason: "cannon_backpack",
	}, steam, "违规者", now); reason != "missing exploit reason or matchKey" {
		t.Fatalf("expected missing matchKey rejection, got %q", reason)
	}
	if kind, _ = hub.processHighlight(&HighlightEvent{
		Kind: "penalty", PenaltyType: 3, Reason: "cannon_backpack", MatchKey: "H7BVCF|582044716",
	}, steam, "违规者", now); kind != "penalty" {
		t.Fatalf("expected exploit void applied, got %q", kind)
	}
	if _, reason = hub.processHighlight(&HighlightEvent{
		Kind: "penalty", PenaltyType: 3, Reason: "cannon_backpack", MatchKey: "H7BVCF|582044716",
	}, steam, "违规者", now); reason != "duplicate exploit void" {
		t.Fatalf("expected duplicate exploit void rejection, got %q", reason)
	}
	other := "76561198000000002"
	if kind, _ = hub.processHighlight(&HighlightEvent{
		Kind: "penalty", PenaltyType: 3, Reason: "cannon_backpack", MatchKey: "H7BVCF|582044716",
	}, other, "另一人", now); kind != "penalty" {
		t.Fatalf("expected different reporter not blocked by other player's exploit dedup, got %q", kind)
	}
}
