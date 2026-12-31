package live

import (
	"encoding/json"
	"errors"
	"io"
	"net"
	"testing"
	"time"
)

func TestRankedParticipantJSONIncludesLastSeenAt(t *testing.T) {
	now := time.UnixMilli(1798703400000)
	p := &rankedParticipant{
		steamID:  "76561199000000001",
		name:     "TestRunner",
		state:    "running",
		role:     "player",
		progress: 0.25,
		lastSeen: now,
	}
	data, err := json.Marshal(p.toJSON())
	if err != nil {
		t.Fatalf("marshal: %v", err)
	}
	var m map[string]any
	if err := json.Unmarshal(data, &m); err != nil {
		t.Fatalf("unmarshal: %v", err)
	}
	if m["lastSeenAt"] != float64(now.UnixMilli()) {
		t.Fatalf("expected lastSeenAt=%d, got %v", now.UnixMilli(), m["lastSeenAt"])
	}

	// lastSeen 为零值时不输出 lastSeenAt, 保持 JSON 干净
	p.lastSeen = time.Time{}
	data, _ = json.Marshal(p.toJSON())
	m = make(map[string]any)
	_ = json.Unmarshal(data, &m)
	if _, ok := m["lastSeenAt"]; ok {
		t.Fatalf("zero lastSeen should omit lastSeenAt")
	}
}

func TestDescribeWSErrCategories(t *testing.T) {
	if got := DescribeWSErr(io.EOF); got != "eof_without_close_frame" {
		t.Fatalf("unexpected eof label: %s", got)
	}
	if got := DescribeWSErr(io.ErrUnexpectedEOF); got != "unexpected_eof_tcp_reset" {
		t.Fatalf("unexpected EOF label: %s", got)
	}
	timeoutErr := &net.OpError{Op: "read", Err: &timeoutNetErr{}}
	if got := DescribeWSErr(timeoutErr); got != "read_timeout_90s" {
		t.Fatalf("unexpected timeout label: %s", got)
	}
	if got := DescribeWSErr(errors.New("read tcp 10.0.0.1:8788->1.2.3.4:1234: read: connection reset by peer")); got != "tcp_reset_by_peer" {
		t.Fatalf("unexpected reset label: %s", got)
	}
}

type timeoutNetErr struct{}

func (e *timeoutNetErr) Error() string   { return "i/o timeout" }
func (e *timeoutNetErr) Timeout() bool   { return true }
func (e *timeoutNetErr) Temporary() bool { return true }
