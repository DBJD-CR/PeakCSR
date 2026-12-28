package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/signal"
	"path"
	"path/filepath"
	"regexp"
	"strings"
	"sync"
	"syscall"
	"time"
)

var filenamePattern = regexp.MustCompile(`^DBJD-CR-PeakCSR-(\d+\.\d+\.\d+)\.zip$`)

type config struct {
	Addr                string
	Dir                 string
	ReplayDir           string
	ReplayMaxGB         int
	ReplayKeepDays      int
	AdminToken          string
	StatePath           string
	TrafficSharedPath   string
	FallbackTemplate    string
	MonthlyBudgetBytes  int64
	RatePerMinute       int
	RateBurst           int
	PerIPConcurrency    int
	GlobalConcurrency   int
	PerConnBytesPerSec  int64
	GlobalBytesPerSec   int64
	AllowedRefererHosts map[string]bool
}

func envInt(name string, def int) int {
	v := strings.TrimSpace(os.Getenv(name))
	if v == "" {
		return def
	}
	n, err := parseInt(v)
	if err != nil || n <= 0 {
		return def
	}
	return n
}

func parseInt(s string) (int, error) {
	n := 0
	if s == "" {
		return 0, errors.New("empty")
	}
	for _, c := range s {
		if c < '0' || c > '9' {
			return 0, errors.New("not digit")
		}
		n = n*10 + int(c-'0')
	}
	return n, nil
}

func loadConfig() config {
	refs := make(map[string]bool)
	for _, h := range strings.Split(os.Getenv("PCSR_DL_ALLOWED_REFERERS"), ",") {
		h = strings.ToLower(strings.TrimSpace(h))
		if h != "" {
			refs[h] = true
		}
	}
	if len(refs) == 0 {
		refs["pcsr.dbjd.cafenya.top"] = true
		refs["localhost"] = true
		refs["127.0.0.1"] = true
	}
	budgetGB := envInt("PCSR_DL_MONTHLY_BUDGET_GB", 50)
	trafficSharedPath := os.Getenv("PCSR_TRAFFIC_SHARED_FILE")
	if trafficSharedPath == "" {
		trafficSharedPath = "/var/lib/pcsr-live/traffic-guard-shared.json"
	}
	return config{
		TrafficSharedPath:   trafficSharedPath,
		Addr:                envOr("PCSR_DL_ADDR", "127.0.0.1:8789"),
		Dir:                 envOr("PCSR_DL_DIR", "/var/www/pcsr-releases"),
		ReplayDir:           envOr("PCSR_REPLAY_DIR", "/var/lib/pcsr-download/replays"),
		ReplayMaxGB:         envInt("PCSR_REPLAY_MAX_GB", 6),
		ReplayKeepDays:      envInt("PCSR_REPLAY_KEEP_DAYS", 60),
		AdminToken:          strings.TrimSpace(os.Getenv("PCSR_ADMIN_TOKEN")),
		StatePath:           envOr("PCSR_DL_STATE", "/var/lib/pcsr-download/state.json"),
		FallbackTemplate:    envOr("PCSR_DL_FALLBACK_TEMPLATE", "https://github.com/DBJD-CR/PeakCSR/releases/download/v{version}/{file}"),
		MonthlyBudgetBytes:  int64(budgetGB) * 1024 * 1024 * 1024,
		RatePerMinute:       envInt("PCSR_DL_RATE_PER_MINUTE", 15),
		RateBurst:           envInt("PCSR_DL_RATE_BURST", 6),
		PerIPConcurrency:    envInt("PCSR_DL_PER_IP_CONCURRENCY", 2),
		GlobalConcurrency:   envInt("PCSR_DL_GLOBAL_CONCURRENCY", 32),
		PerConnBytesPerSec:  int64(envInt("PCSR_DL_PER_CONN_MBPS", 4)) * 1024 * 1024,
		GlobalBytesPerSec:   int64(envInt("PCSR_DL_GLOBAL_MBPS", 24)) * 1024 * 1024,
		AllowedRefererHosts: refs,
	}
}

func envOr(k, def string) string {
	if v := strings.TrimSpace(os.Getenv(k)); v != "" {
		return v
	}
	return def
}

// 下载网关自身计数账期与 VPS 整机流量账期一致: 每月 17 号 (UTC+8) 00:00 重置
func billingPeriodKey(now time.Time) string {
	loc := time.FixedZone("CST", 8*3600)
	local := now.In(loc)
	y, m, d := local.Date()
	if d < 17 {
		m -= 1
		if m < 1 {
			m = 12
			y--
		}
	}
	return time.Date(y, m, 17, 0, 0, 0, 0, loc).Format("2006-01-02")
}

func currentMonth(now time.Time) string {
	return billingPeriodKey(now)
}

type trafficState struct {
	Month string `json:"month"`
	Bytes int64  `json:"bytes"`
}

type limiter struct {
	mu     sync.Mutex
	rate   float64
	burst  float64
	tokens float64
	last   time.Time
}

func newLimiter(bytesPerSec int64, burstSec float64) *limiter {
	if bytesPerSec <= 0 {
		return nil
	}
	burst := float64(bytesPerSec) * burstSec
	return &limiter{rate: float64(bytesPerSec), burst: burst, tokens: burst, last: time.Now()}
}

func (l *limiter) waitN(ctx context.Context, n int) {
	if l == nil || n <= 0 {
		return
	}
	need := float64(n)
	for {
		l.mu.Lock()
		now := time.Now()
		elapsed := now.Sub(l.last).Seconds()
		l.tokens += elapsed * l.rate
		if l.tokens > l.burst {
			l.tokens = l.burst
		}
		l.last = now
		if l.tokens >= need {
			l.tokens -= need
			l.mu.Unlock()
			return
		}
		waitSec := (need - l.tokens) / l.rate
		if waitSec > 0.1 {
			waitSec = 0.1
		}
		l.mu.Unlock()
		select {
		case <-ctx.Done():
			return
		case <-time.After(time.Duration(waitSec * float64(time.Second))):
		}
	}
}

type requestWindow struct {
	hits []time.Time
	last time.Time
}

type rateLimiter struct {
	mu      sync.Mutex
	windows map[string]*requestWindow
	perMin  int
	burst   int
}

func (rl *rateLimiter) allow(ip string, now time.Time) bool {
	rl.mu.Lock()
	defer rl.mu.Unlock()
	w := rl.windows[ip]
	if w == nil {
		w = &requestWindow{}
		rl.windows[ip] = w
	}
	cutoff := now.Add(-time.Minute)
	kept := w.hits[:0]
	for _, t := range w.hits {
		if t.After(cutoff) {
			kept = append(kept, t)
		}
	}
	w.hits = kept
	w.last = now
	if len(w.hits) >= rl.burst {
		return false
	}
	w.hits = append(w.hits, now)
	return true
}

func (rl *rateLimiter) cleanup(now time.Time) {
	rl.mu.Lock()
	defer rl.mu.Unlock()
	for ip, w := range rl.windows {
		if now.Sub(w.last) > 5*time.Minute {
			delete(rl.windows, ip)
		}
	}
}

type server struct {
	cfg        config
	globalSem  chan struct{}
	globalRate *limiter
	reqRate    *rateLimiter
	traffic    *trafficGuardReader
	replays    *replayStore

	mu          sync.Mutex
	perIPActive map[string]int
	month       string
	usedBytes   int64
	dirty       bool
}

func newServer(cfg config) *server {
	s := &server{
		cfg:         cfg,
		globalSem:   make(chan struct{}, cfg.GlobalConcurrency),
		globalRate:  newLimiter(cfg.GlobalBytesPerSec, 0.5),
		perIPActive: make(map[string]int),
		month:       currentMonth(time.Now()),
		traffic:     &trafficGuardReader{path: cfg.TrafficSharedPath},
		replays:     newReplayStore(cfg.ReplayDir, cfg.ReplayMaxGB, cfg.ReplayKeepDays),
		reqRate: &rateLimiter{
			windows: make(map[string]*requestWindow),
			perMin:  cfg.RatePerMinute,
			burst:   cfg.RateBurst,
		},
	}
	s.loadState()
	return s
}

func (s *server) loadState() {
	data, err := os.ReadFile(s.cfg.StatePath)
	if err != nil {
		return
	}
	var st trafficState
	if json.Unmarshal(data, &st) != nil {
		return
	}
	if st.Month == s.month {
		s.usedBytes = st.Bytes
	}
}

func (s *server) persist() {
	s.mu.Lock()
	st := trafficState{Month: s.month, Bytes: s.usedBytes}
	s.dirty = false
	s.mu.Unlock()

	if err := os.MkdirAll(filepath.Dir(s.cfg.StatePath), 0750); err != nil {
		log.Printf("create state dir: %v", err)
		return
	}
	data, _ := json.Marshal(st)
	tmp := s.cfg.StatePath + ".tmp"
	if err := os.WriteFile(tmp, data, 0640); err != nil {
		log.Printf("write state: %v", err)
		return
	}
	if err := os.Rename(tmp, s.cfg.StatePath); err != nil {
		log.Printf("rename state: %v", err)
	}
}

func (s *server) recordBytes(n int64) {
	if n <= 0 {
		return
	}
	s.mu.Lock()
	m := currentMonth(time.Now())
	if m != s.month {
		s.month = m
		s.usedBytes = 0
	}
	s.usedBytes += n
	s.dirty = true
	s.mu.Unlock()
}

func (s *server) budgetRemaining() (used int64, remaining int64, exceeded bool) {
	s.mu.Lock()
	curUsed := s.usedBytes
	m := currentMonth(time.Now())
	s.mu.Unlock()
	if m != s.month {
		curUsed = 0
	}

	// 四层流量分区: 若 VPS 整机水位达到 lowpower/protected (>=85%), 下载网关提前跳 GitHub 释放带宽
	if s.traffic != nil {
		if snap := s.traffic.read(); snap != nil {
			if snap.DownloadBlocked || snap.DownloadScale <= 0 {
				return int64(snap.UsedBytes), 0, true
			}
		}
	}

	rem := s.cfg.MonthlyBudgetBytes - curUsed
	if rem < 0 {
		rem = 0
	}
	return curUsed, rem, curUsed >= s.cfg.MonthlyBudgetBytes
}

func clientIP(r *http.Request) string {
	host, _, err := net.SplitHostPort(r.RemoteAddr)
	if err != nil {
		host = r.RemoteAddr
	}
	ip := net.ParseIP(host)
	if ip != nil && ip.IsLoopback() {
		if xff := r.Header.Get("X-Forwarded-For"); xff != "" {
			parts := strings.Split(xff, ",")
			cand := strings.TrimSpace(parts[0])
			if net.ParseIP(cand) != nil {
				return cand
			}
		}
	}
	return host
}

func (s *server) checkHotlink(r *http.Request) bool {
	switch strings.ToLower(r.Header.Get("Sec-Fetch-Dest")) {
	case "iframe", "frame", "image", "embed", "object":
		return false
	}
	ref := strings.TrimSpace(r.Header.Get("Referer"))
	if ref == "" {
		return true
	}
	u, err := url.Parse(ref)
	if err != nil {
		return false
	}
	host := strings.ToLower(u.Hostname())
	if s.cfg.AllowedRefererHosts[host] {
		return true
	}
	return false
}

func fallbackURL(tmpl, filename, version string) string {
	return strings.NewReplacer("{file}", url.PathEscape(filename), "{version}", version).Replace(tmpl)
}

func writeJSON(w http.ResponseWriter, status int, v any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.Header().Set("Cache-Control", "no-store")
	w.Header().Set("X-Content-Type-Options", "nosniff")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(v)
}

func (s *server) rejectDownload(w http.ResponseWriter, r *http.Request, ip string, status int, reason string, retryAfter string) {
	ua := r.Header.Get("User-Agent")
	log.Printf("reject ip=%s reason=%s status=%d ua=%q", ip, reason, status, ua)
	if retryAfter != "" {
		w.Header().Set("Retry-After", retryAfter)
	}
	writeJSON(w, status, map[string]any{
		"ok":        false,
		"error":     reason,
		"retryable": status == http.StatusTooManyRequests,
		"github":    "https://github.com/DBJD-CR/PeakCSR/releases/latest",
	})
}

func (s *server) handleStatus(w http.ResponseWriter, _ *http.Request) {
	used, rem, exceeded := s.budgetRemaining()
	var trafficSnap *trafficSharedSnapshot
	if s.traffic != nil {
		trafficSnap = s.traffic.read()
	}
	s.mu.Lock()
	activeTotal := 0
	for _, n := range s.perIPActive {
		activeTotal += n
	}
	s.mu.Unlock()
	body := map[string]any{
		"ok":             true,
		"periodStart":    currentMonth(time.Now()),
		"usedBytes":      used,
		"budgetBytes":    s.cfg.MonthlyBudgetBytes,
		"remainingBytes": rem,
		"exhausted":      exceeded,
		"active":         activeTotal,
		"globalMax":      s.cfg.GlobalConcurrency,
		"perConnKBps":    s.cfg.PerConnBytesPerSec / 1024,
	}
	if trafficSnap != nil {
		body["vpsTraffic"] = trafficSnap
	}
	writeJSON(w, http.StatusOK, body)
}

func (s *server) handleDownload(w http.ResponseWriter, r *http.Request) {
	filename := strings.TrimPrefix(r.URL.Path, "/dl/")
	if filename == "" || filename == r.URL.Path {
		filename = strings.TrimPrefix(r.URL.Path, "/")
	}
	if strings.ContainsAny(filename, "/\\") || path.Base(filename) != filename {
		writeJSON(w, http.StatusNotFound, map[string]any{"ok": false, "error": "文件不存在"})
		return
	}
	m := filenamePattern.FindStringSubmatch(filename)
	if m == nil {
		writeJSON(w, http.StatusNotFound, map[string]any{"ok": false, "error": "仅允许下载官方版本 zip 包"})
		return
	}
	version := m[1]
	ghURL := fallbackURL(s.cfg.FallbackTemplate, filename, version)
	ip := clientIP(r)

	if r.Method != http.MethodGet && r.Method != http.MethodHead {
		w.Header().Set("Allow", "GET, HEAD")
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "不支持的请求方法"})
		return
	}

	if !s.checkHotlink(r) {
		s.rejectDownload(w, r, ip, http.StatusForbidden, "外部站点外链下载已拦截，请前往官网下载页或 GitHub Releases", "")
		return
	}

	_, _, exhausted := s.budgetRemaining()
	if exhausted {
		w.Header().Set("Cache-Control", "no-store")
		w.Header().Set("X-PCSR-DL-Fallback", "budget")
		http.Redirect(w, r, ghURL, http.StatusFound)
		return
	}

	fullPath := filepath.Join(s.cfg.Dir, filename)
	f, err := os.Open(fullPath)
	if err != nil {
		if os.IsNotExist(err) {
			w.Header().Set("Cache-Control", "no-store")
			w.Header().Set("X-PCSR-DL-Fallback", "not-hosted")
			http.Redirect(w, r, ghURL, http.StatusFound)
			return
		}
		s.rejectDownload(w, r, ip, http.StatusInternalServerError, "服务器读取安装包失败", "")
		return
	}
	defer f.Close()
	st, err := f.Stat()
	if err != nil || !st.Mode().IsRegular() {
		writeJSON(w, http.StatusNotFound, map[string]any{"ok": false, "error": "文件不存在"})
		return
	}

	if r.Method == http.MethodGet {
		if !s.reqRate.allow(ip, time.Now()) {
			s.rejectDownload(w, r, ip, http.StatusTooManyRequests, "下载过于频繁，请 1 分钟后再试或使用 GitHub 下载", "60")
			return
		}
	}

	select {
	case s.globalSem <- struct{}{}:
	default:
		s.rejectDownload(w, r, ip, http.StatusTooManyRequests, "当前下载人数较多，请稍后再试或使用 GitHub 下载", "5")
		return
	}
	defer func() { <-s.globalSem }()

	s.mu.Lock()
	if s.perIPActive[ip] >= s.cfg.PerIPConcurrency {
		s.mu.Unlock()
		s.rejectDownload(w, r, ip, http.StatusTooManyRequests, "同一设备并发下载数已达上限，请等待当前下载完成", "5")
		return
	}
	s.perIPActive[ip]++
	s.mu.Unlock()
	defer func() {
		s.mu.Lock()
		s.perIPActive[ip]--
		if s.perIPActive[ip] <= 0 {
			delete(s.perIPActive, ip)
		}
		s.mu.Unlock()
	}()

	perConnRate := newLimiter(s.cfg.PerConnBytesPerSec, 0.5)
	globalRate := s.globalRate
	// eco 档 (75%+) 全局限速减半, lowpower 档 (85%+) 压到 20% 保底速率
	if s.traffic != nil {
		if snap := s.traffic.read(); snap != nil && snap.DownloadScale > 0 && snap.DownloadScale < 1 {
			globalRate = newLimiter(int64(float64(s.cfg.GlobalBytesPerSec)*snap.DownloadScale), 0.5)
		}
	}
	tw := &throttleWriter{
		ResponseWriter: w,
		ctx:            r.Context(),
		global:         globalRate,
		perConn:        perConnRate,
		onBytes:        s.recordBytes,
	}

	w.Header().Set("Content-Type", "application/zip")
	w.Header().Set("Content-Disposition", fmt.Sprintf(`attachment; filename="%s"`, filename))
	w.Header().Set("Cache-Control", "public, max-age=86400, immutable")
	w.Header().Set("X-Content-Type-Options", "nosniff")
	http.ServeContent(tw, r, filename, st.ModTime(), f)
}

type throttleWriter struct {
	http.ResponseWriter
	ctx     context.Context
	global  *limiter
	perConn *limiter
	onBytes func(int64)
	written int64
}

func (tw *throttleWriter) Write(p []byte) (int, error) {
	const chunk = 32 * 1024
	total := 0
	for total < len(p) {
		end := total + chunk
		if end > len(p) {
			end = len(p)
		}
		part := p[total:end]
		tw.global.waitN(tw.ctx, len(part))
		tw.perConn.waitN(tw.ctx, len(part))
		n, err := tw.ResponseWriter.Write(part)
		if n > 0 {
			tw.written += int64(n)
			tw.onBytes(int64(n))
			total += n
		}
		if err != nil {
			return total, err
		}
	}
	return total, nil
}

func (s *server) routes() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("/dl/status", s.handleStatus)
	mux.HandleFunc("/dl/healthz", func(w http.ResponseWriter, _ *http.Request) {
		writeJSON(w, http.StatusOK, map[string]any{"ok": true})
	})
	// 回放接口 (挂在 /dl/replays/* 下, 复用 Caddy 已有 /dl/* 反代, 下载流量并入 50GB 月度账本)
	if s.replays != nil {
		mux.HandleFunc("/dl/replays/upload", func(w http.ResponseWriter, r *http.Request) {
			w.Header().Set("Access-Control-Allow-Origin", "*")
			s.replays.handleUpload(w, r, s)
		})
		mux.HandleFunc("/dl/replays/list", func(w http.ResponseWriter, r *http.Request) {
			w.Header().Set("Access-Control-Allow-Origin", "*")
			s.replays.handleList(w, r)
		})
		mux.HandleFunc("/dl/replays/status", func(w http.ResponseWriter, r *http.Request) {
			w.Header().Set("Access-Control-Allow-Origin", "*")
			s.replays.handleStatus(w, r)
		})
		mux.HandleFunc("/dl/replays/download", func(w http.ResponseWriter, r *http.Request) {
			w.Header().Set("Access-Control-Allow-Origin", "*")
			s.replays.handleDownload(w, r, s)
		})
		mux.HandleFunc("/dl/replays/keep", func(w http.ResponseWriter, r *http.Request) {
			s.replays.handleSetKeep(w, r, s.cfg.AdminToken)
		})
	}
	mux.HandleFunc("/dl/", s.handleDownload)
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("X-Content-Type-Options", "nosniff")
		mux.ServeHTTP(w, r)
	})
}

func main() {
	cfg := loadConfig()
	srv := newServer(cfg)

	ctx, stop := signal.NotifyContext(context.Background(), syscall.SIGINT, syscall.SIGTERM)
	defer stop()

	go func() {
		ticker := time.NewTicker(15 * time.Second)
		defer ticker.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case now := <-ticker.C:
				srv.reqRate.cleanup(now)
				srv.mu.Lock()
				dirty := srv.dirty
				srv.mu.Unlock()
				if dirty {
					srv.persist()
				}
			}
		}
	}()

	httpServer := &http.Server{
		Addr:              cfg.Addr,
		Handler:           srv.routes(),
		ReadHeaderTimeout: 10 * time.Second,
		IdleTimeout:       60 * time.Second,
	}

	go func() {
		<-ctx.Done()
		srv.persist()
		shutCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		_ = httpServer.Shutdown(shutCtx)
	}()

	log.Printf("pcsr-download listening on %s dir=%s budgetGB=%.0f", cfg.Addr, cfg.Dir, float64(cfg.MonthlyBudgetBytes)/(1024*1024*1024))
	if err := httpServer.ListenAndServe(); err != nil && !errors.Is(err, http.ErrServerClosed) {
		log.Fatal(err)
	}
	srv.persist()
}
