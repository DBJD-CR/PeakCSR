package live

import (
	"testing"
	"time"
)

func TestStreakHighlightValidationAndDedup(t *testing.T) {
	hub := NewLobbyChatHub(LobbyChatConfig{RequireSig: true})
	now := time.UnixMilli(1700000000000)
	hub.nowFn = func() time.Time { return now }
	steam := "76561198000000001"

	// 1. 连胜里程碑: 非里程碑拒绝, 缺 matchKey 拒绝, 合法里程碑强制绑定本人并去重
	for _, bad := range []int{2, 4, 6, 9, 11, 501, -1} {
		if kind, _ := hub.processHighlight(&HighlightEvent{
			Kind: "streak", Streak: bad, MatchKey: "R1|100|" + steam,
		}, steam, "饼饼", now); kind != "" {
			t.Fatalf("expected non-milestone %d rejected, got %q", bad, kind)
		}
	}
	if _, reason := hub.processHighlight(&HighlightEvent{Kind: "streak", Streak: 3}, steam, "饼饼", now); reason != "missing streak matchKey" {
		t.Fatalf("expected missing matchKey rejected, got %q", reason)
	}
	for _, okStreak := range []int{3, 5, 10, 15, 20, 500} {
		kind, reason := hub.processHighlight(&HighlightEvent{
			Kind: "streak", Streak: okStreak, MatchKey: "R" + string(rune('A'+okStreak)) + "|100|" + steam,
			Actor: "冒充他人", Target: "不该有的对手",
		}, steam, "饼饼", now)
		if kind != "streak" {
			t.Fatalf("expected milestone %d applied, got %q (%s)", okStreak, kind, reason)
		}
		lastEv := hub.history[len(hub.history)-1].Ev
		if lastEv.Actor != "饼饼" || lastEv.ActorSteamID != steam || lastEv.Target != "" {
			t.Fatalf("expected actor bound to reporter and target cleared, got %+v", lastEv)
		}
	}

	hub.processHighlight(&HighlightEvent{Kind: "streak", Streak: 3, MatchKey: "SAME|1|" + steam}, steam, "饼饼", now)
	if _, reason := hub.processHighlight(&HighlightEvent{
		Kind: "streak", Streak: 3, MatchKey: "SAME|1|" + steam,
	}, steam, "饼饼", now); reason != "duplicate streak" {
		t.Fatalf("expected duplicate streak rejected, got %q", reason)
	}
	// 同一玩家掉下连胜后在另一局重新打到 3 连胜: 不同 matchKey 不应被误杀
	if kind, _ := hub.processHighlight(&HighlightEvent{
		Kind: "streak", Streak: 3, MatchKey: "SAME|2|" + steam,
	}, steam, "饼饼", now); kind != "streak" {
		t.Fatalf("expected re-achieved streak in new match not blocked, got %q", kind)
	}
}

func TestStreakEndHighlightValidationAndDedup(t *testing.T) {
	hub := NewLobbyChatHub(LobbyChatConfig{RequireSig: true})
	now := time.UnixMilli(1700000000000)
	hub.nowFn = func() time.Time { return now }
	loser := "76561198000000001"
	winner := "76561198000000002"

	if _, reason := hub.processHighlight(&HighlightEvent{
		Kind: "streak_end", Streak: 4, Target: "胜者", TargetSteamID: winner, MatchKey: "M1|10|" + winner,
	}, loser, "败者本端名", now); reason != "streak_end below threshold" {
		t.Fatalf("expected streak 4 rejected, got %q", reason)
	}
	if _, reason := hub.processHighlight(&HighlightEvent{
		Kind: "streak_end", Streak: 6, Target: "胜者", MatchKey: "M1|10|" + winner,
	}, loser, "败者本端名", now); reason != "missing streak_end matchKey or target" {
		t.Fatalf("expected missing target steamId rejected, got %q", reason)
	}

	kind, reason := hub.processHighlight(&HighlightEvent{
		Kind: "streak_end", Streak: 8, Target: "胜者昵称", TargetSteamID: winner, MatchKey: "M1|10|" + winner,
		Actor: "冒名主角",
	}, loser, "真实败者", now)
	if kind != "streak_end" {
		t.Fatalf("expected valid streak_end applied, got %q (%s)", kind, reason)
	}
	lastEv := hub.history[len(hub.history)-1].Ev
	if lastEv.Actor != "真实败者" || lastEv.ActorSteamID != loser {
		t.Fatalf("expected actor bound to terminated reporter, got %+v", lastEv)
	}
	if lastEv.Target != "胜者昵称" || lastEv.TargetSteamID != winner || lastEv.Streak != 8 {
		t.Fatalf("expected terminator target and streak preserved, got %+v", lastEv)
	}

	if _, reason := hub.processHighlight(&HighlightEvent{
		Kind: "streak_end", Streak: 8, Target: "胜者昵称", TargetSteamID: winner, MatchKey: "M1|10|" + winner,
	}, loser, "真实败者", now); reason != "duplicate streak_end" {
		t.Fatalf("expected duplicate streak_end rejected, got %q", reason)
	}
}
