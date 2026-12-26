package main

import (
	"bytes"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func testServer(t *testing.T) (*server, string) {
	t.Helper()
	dir := t.TempDir()
	cfg := config{
		Addr:                "127.0.0.1:0",
		Dir:                 dir,
		StatePath:           filepath.Join(t.TempDir(), "state.json"),
		FallbackTemplate:    "https://github.com/DBJD-CR/PeakCSR/releases/download/v{version}/{file}",
		MonthlyBudgetBytes:  100 * 1024 * 1024,
		RatePerMinute:       100,
		RateBurst:           50,
		PerIPConcurrency:    2,
		GlobalConcurrency:   4,
		PerConnBytesPerSec:  64 * 1024 * 1024,
		GlobalBytesPerSec:   64 * 1024 * 1024,
		AllowedRefererHosts: map[string]bool{"pcsr.dbjd.cafenya.top": true},
	}
	s := newServer(cfg)
	return s, dir
}

func doReq(s *server, method, path string, hdr map[string]string) *httptest.ResponseRecorder {
	r := httptest.NewRequest(method, path, nil)
	r.RemoteAddr = "203.0.113.10:12345"
	for k, v := range hdr {
		r.Header.Set(k, v)
	}
	w := httptest.NewRecorder()
	s.routes().ServeHTTP(w, r)
	return w
}

func TestFilenameWhitelist(t *testing.T) {
	s, _ := testServer(t)
	bad := []string{
		"/dl/../../etc/passwd",
		"/dl/DBJD-CR-PeakCSR-0.7.23.exe",
		"/dl/Other.zip",
		"/dl/DBJD-CR-PeakCSR-0.7.zip",
	}
	for _, p := range bad {
		w := doReq(s, "GET", p, nil)
		if w.Code == http.StatusFound || w.Code == http.StatusOK {
			t.Fatalf("expected rejection for %s, got %d", p, w.Code)
		}
	}
}

func TestMissingFileRedirectsToGitHub(t *testing.T) {
	s, _ := testServer(t)
	w := doReq(s, "GET", "/dl/DBJD-CR-PeakCSR-0.6.30.zip", nil)
	if w.Code != http.StatusFound {
		t.Fatalf("expected 302, got %d body=%s", w.Code, w.Body.String())
	}
	want := "https://github.com/DBJD-CR/PeakCSR/releases/download/v0.6.30/DBJD-CR-PeakCSR-0.6.30.zip"
	if loc := w.Header().Get("Location"); loc != want {
		t.Fatalf("location=%q want=%q", loc, want)
	}
}

func TestFullAndRangeDownloadAndHotlink(t *testing.T) {
	s, dir := testServer(t)
	payload := bytes.Repeat([]byte("pcsr"), 1000) // 4000 bytes
	name := "DBJD-CR-PeakCSR-0.7.23.zip"
	if err := os.WriteFile(filepath.Join(dir, name), payload, 0644); err != nil {
		t.Fatal(err)
	}

	w := doReq(s, "GET", "/dl/"+name, nil)
	if w.Code != http.StatusOK || !bytes.Equal(w.Body.Bytes(), payload) {
		t.Fatalf("full download failed: code=%d len=%d", w.Code, w.Body.Len())
	}
	if got := w.Header().Get("Content-Disposition"); got != `attachment; filename="`+name+`"` {
		t.Fatalf("bad disposition: %s", got)
	}

	w = doReq(s, "GET", "/dl/"+name, map[string]string{"Range": "bytes=10-109"})
	if w.Code != http.StatusPartialContent || w.Body.Len() != 100 {
		t.Fatalf("range failed: code=%d len=%d", w.Code, w.Body.Len())
	}

	s.mu.Lock()
	used := s.usedBytes
	s.mu.Unlock()
	if used != 4100 {
		t.Fatalf("byte accounting got %d, want 4100", used)
	}

	w = doReq(s, "GET", "/dl/"+name, map[string]string{"Referer": "https://evil.example.com/page"})
	if w.Code != http.StatusForbidden {
		t.Fatalf("hotlink should be 403, got %d", w.Code)
	}

	w = doReq(s, "GET", "/dl/"+name, map[string]string{
		"Referer": "https://pcsr.dbjd.cafenya.top/",
	})
	if w.Code != http.StatusOK {
		t.Fatalf("own referer should pass, got %d", w.Code)
	}

	// Persist and reload state across restart (same month)
	s.persist()
	s2 := newServer(s.cfg)
	if s2.usedBytes != s.usedBytes {
		t.Fatalf("persisted bytes mismatch: got %d want %d", s2.usedBytes, s.usedBytes)
	}
}

func TestBudgetExhaustedRedirects(t *testing.T) {
	s, dir := testServer(t)
	name := "DBJD-CR-PeakCSR-0.7.23.zip"
	_ = os.WriteFile(filepath.Join(dir, name), []byte("hello"), 0644)
	s.usedBytes = s.cfg.MonthlyBudgetBytes

	w := doReq(s, "GET", "/dl/"+name, nil)
	if w.Code != http.StatusFound || w.Header().Get("X-PCSR-DL-Fallback") != "budget" {
		t.Fatalf("expected budget redirect, got %d hdr=%v", w.Code, w.Header())
	}

	res := doReq(s, "GET", "/dl/status", nil)
	var st map[string]any
	_ = json.Unmarshal(res.Body.Bytes(), &st)
	if st["exhausted"] != true {
		t.Fatalf("status endpoint should report exhausted: %s", res.Body.String())
	}
}

func TestRateLimit(t *testing.T) {
	s, dir := testServer(t)
	name := "DBJD-CR-PeakCSR-0.7.23.zip"
	_ = os.WriteFile(filepath.Join(dir, name), []byte("zip-data"), 0644)
	s.cfg.RateBurst = 2
	s.reqRate.burst = 2

	for i := 0; i < 2; i++ {
		w := doReq(s, "GET", "/dl/"+name, nil)
		if w.Code != http.StatusOK {
			t.Fatalf("req %d expected 200, got %d", i, w.Code)
		}
	}
	w := doReq(s, "GET", "/dl/"+name, nil)
	if w.Code != http.StatusTooManyRequests {
		t.Fatalf("expected rate limit 429, got %d", w.Code)
	}
	if w.Header().Get("Retry-After") != "60" {
		t.Fatalf("expected Retry-After header")
	}
}

func TestPerIPConcurrencyLimit(t *testing.T) {
	s, dir := testServer(t)
	name := "DBJD-CR-PeakCSR-0.7.23.zip"
	_ = os.WriteFile(filepath.Join(dir, name), make([]byte, 8*1024*1024), 0644)
	s.cfg.PerIPConcurrency = 1
	slowDone := make(chan int, 1)
	go func() {
		r := httptest.NewRequest("GET", "/dl/"+name, nil)
		r.RemoteAddr = "198.51.100.7:1111"
		w := &slowRecorder{ResponseRecorder: httptest.NewRecorder()}
		s.routes().ServeHTTP(w, r)
		slowDone <- w.Code
	}()

	for i := 0; i < 200; i++ {
		s.mu.Lock()
		n := s.perIPActive["198.51.100.7"]
		s.mu.Unlock()
		if n >= 1 {
			break
		}
		time.Sleep(5 * time.Millisecond)
	}

	hit429 := false
	for i := 0; i < 20; i++ {
		r := httptest.NewRequest("GET", "/dl/"+name, nil)
		r.RemoteAddr = "198.51.100.7:2222"
		w := httptest.NewRecorder()
		s.routes().ServeHTTP(w, r)
		_, _ = io.Copy(io.Discard, w.Result().Body)
		if w.Code == http.StatusTooManyRequests && strings.Contains(w.Body.String(), "并发") {
			hit429 = true
			break
		}
	}
	<-slowDone
	if !hit429 {
		t.Fatal("expected per-IP concurrency limit 429")
	}
}

type slowRecorder struct {
	*httptest.ResponseRecorder
}

func (sr *slowRecorder) Write(p []byte) (int, error) {
	time.Sleep(2 * time.Millisecond)
	return sr.ResponseRecorder.Write(p)
}
