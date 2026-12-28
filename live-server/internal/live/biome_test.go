package live

import "testing"

func TestAdvanceBiomePreventsDescentRollback(t *testing.T) {
	cur := ""
	for _, next := range []string{"SHORE", "SHORE", "TROPICS", "SHORE", "TROPICS", "SHORE", "ALPINE", "TROPICS", "NADIR", "SHORE"} {
		cur = advanceBiome(cur, next)
	}
	if cur != "NADIR" {
		t.Fatalf("expected biome latched at NADIR after rollback attempts, got %q", cur)
	}
	if got := advanceBiome("TROPICS", ""); got != "TROPICS" {
		t.Fatalf("empty next biome must not clear current biome, got %q", got)
	}
}
