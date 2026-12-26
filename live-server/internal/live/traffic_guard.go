package live

import (
	"encoding/json"
	"fmt"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"
)

// 四层流量分区守护 (每月 17 号按中国时区 UTC+8 重置账期):
//   P0 核心对局 (房间 WS / 建房进出房 / 战报核验) : 永不降级
//   P1 基础体验 (presence / 聊天 / 排行榜)         : 轻度缓存与心跳优化, 不阻断
//   P2 赛中遥测与大厅轮询 (/api/live/push, lobbies): 下发流量保护档位让客户端拉长轮询间隔
//   P3 弹性观赏与下载 (SSE 直播, 曲线, zip 下载)    : 按水位逐级限速、限量、切回轮询、跳 GitHub
const (
	TrafficModeNormal    = 0
	TrafficModeEco       = 1
	TrafficModeLowPower  = 2
	TrafficModeProtected = 3

	trafficGuardVersion = 1
)

type TrafficGuardConfig struct {
	MonthlyBudgetBytes int64
	// 四档触发水位 (占月预算比例), 默认 0.75 / 0.85 / 0.95
	EcoRatio       float64
	LowPowerRatio  float64
	ProtectRatio   float64
	ResetDayOfMonth int
	// 中国时区偏移小时 (UTC+8), 17 号 00:00 即 UTC 16 号 16:00
	TZOffsetHours  int
	NetIface       string
	StateFilePath  string
	DownloadStatePath string
	MaxSSEConnsLowPower int
	MaxSSEConnsProtected int
	Logger interface{ Info(string, ...any); Warn(string, ...any) }
}

type trafficGuardDiskState struct {
	Version     int    `json:"version"`
	PeriodStart int64  `json:"periodStart"` // 账期起点 (Unix 毫秒, UTC 时间轴)
	NetBaseline uint64 `json:"netBaseline"` // 本期起始时网卡 RX+TX 原始读数
	OffsetBytes uint64 `json:"offsetBytes"` // 进程重启或网卡回绕补偿字节
	LastRaw     uint64 `json:"lastRaw"`     // 上次读到的网卡原始值, 用于检测回绕/重启
	UpdatedAt   int64  `json:"updatedAt"`
}

// 供 download-server 读取的共享快照 (原子写入)
type TrafficSharedSnapshot struct {
	Version         int    `json:"version"`
	PeriodStart     int64  `json:"periodStart"`
	PeriodEnd       int64  `json:"periodEnd"`
	UsedBytes       uint64 `json:"usedBytes"`
	BudgetBytes     uint64 `json:"budgetBytes"`
	Ratio           float64 `json:"ratio"`
	Level           int    `json:"level"`
	Mode            string `json:"mode"`
	DownloadScale   float64 `json:"downloadScale"`   // 下载限速倍率 (1 / 0.5 / 0.2 / 0)
	DownloadBlocked bool   `json:"downloadBlocked"` // true 时下载直接 302 跳 GitHub
	UpdatedAt       int64  `json:"updatedAt"`
}

type TrafficGuard struct {
	mu    sync.RWMutex
	cfg   TrafficGuardConfig
	iface string

	periodStart  time.Time
	periodEnd    time.Time
	baseRaw      uint64
	lastRaw      uint64
	extraBytes   uint64
	usedBytes    uint64
	level        int
	mode         string

	lastCheck time.Time
	stopCh    chan struct{}
	closed    bool
}

func defaultTrafficTZLocation(offsetHours int) *time.Location {
	return time.FixedZone("CST", offsetHours*3600)
}

// CurrentBillingPeriod 计算给定时刻所属的账期 [start, end) (按本地时区 17 号 00:00 起算)
func CurrentBillingPeriod(now time.Time, resetDay int, tzOffsetHours int) (time.Time, time.Time) {
	if resetDay < 1 || resetDay > 28 {
		resetDay = 17
	}
	loc := defaultTrafficTZLocation(tzOffsetHours)
	local := now.In(loc)
	start := time.Date(local.Year(), local.Month(), resetDay, 0, 0, 0, 0, loc)
	if local.Before(start) {
		start = time.Date(local.Year(), local.Month()-1, resetDay, 0, 0, 0, 0, loc)
	}
	end := time.Date(start.Year(), start.Month()+1, resetDay, 0, 0, 0, 0, loc)
	return start, end
}

func NewTrafficGuard(cfg TrafficGuardConfig) *TrafficGuard {
	if cfg.MonthlyBudgetBytes <= 0 {
		cfg.MonthlyBudgetBytes = 300 * 1000 * 1000 * 1000 // 300 GB
	}
	if cfg.EcoRatio <= 0 || cfg.EcoRatio >= 1 {
		cfg.EcoRatio = 0.75
	}
	if cfg.LowPowerRatio <= cfg.EcoRatio || cfg.LowPowerRatio >= 1 {
		cfg.LowPowerRatio = 0.85
	}
	if cfg.ProtectRatio <= cfg.LowPowerRatio || cfg.ProtectRatio > 1 {
		cfg.ProtectRatio = 0.95
	}
	if cfg.ResetDayOfMonth < 1 || cfg.ResetDayOfMonth > 28 {
		cfg.ResetDayOfMonth = 17
	}
	if cfg.TZOffsetHours < -12 || cfg.TZOffsetHours > 14 {
		cfg.TZOffsetHours = 8
	}
	if cfg.MaxSSEConnsLowPower <= 0 {
		cfg.MaxSSEConnsLowPower = 80
	}
	if cfg.MaxSSEConnsProtected < 0 {
		cfg.MaxSSEConnsProtected = 0
	}
	if cfg.Logger == nil {
		cfg.Logger = discardTrafficLogger{}
	}

	g := &TrafficGuard{
		cfg:    cfg,
		iface:  cfg.NetIface,
		stopCh: make(chan struct{}),
	}
	g.resolvePeriodAndBaseline(time.Now())
	g.tick(true)
	go g.loop()
	return g
}

type discardTrafficLogger struct{}

func (discardTrafficLogger) Info(string, ...any) {}
func (discardTrafficLogger) Warn(string, ...any) {}

func (g *TrafficGuard) resolvePeriodAndBaseline(now time.Time) {
	start, end := CurrentBillingPeriod(now, g.cfg.ResetDayOfMonth, g.cfg.TZOffsetHours)
	raw, ok := readNetInterfaceBytes(g.iface)
	g.iface = findTrafficInterface(g.iface)
	if raw == 0 {
		raw, _ = readNetInterfaceBytes(g.iface)
	}

	g.mu.Lock()
	defer g.mu.Unlock()
	g.periodStart = start
	g.periodEnd = end

	loaded := g.loadDiskStateLocked()
	if loaded != nil && loaded.PeriodStart == start.UnixMilli() {
		g.baseRaw = loaded.NetBaseline
		g.extraBytes = loaded.OffsetBytes
		g.lastRaw = raw
		if ok && raw >= loaded.LastRaw {
			g.lastRaw = loaded.LastRaw
		}
	} else {
		g.baseRaw = raw
		g.extraBytes = 0
		g.lastRaw = raw
	}
}

func (g *TrafficGuard) loadDiskStateLocked() *trafficGuardDiskState {
	if strings.TrimSpace(g.cfg.StateFilePath) == "" {
		return nil
	}
	data, err := os.ReadFile(g.cfg.StateFilePath)
	if err != nil {
		return nil
	}
	var st trafficGuardDiskState
	if err := json.Unmarshal(data, &st); err != nil || st.Version != trafficGuardVersion {
		return nil
	}
	return &st
}

func (g *TrafficGuard) loop() {
	ticker := time.NewTicker(5 * time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-g.stopCh:
			return
		case <-ticker.C:
			g.tick(false)
		}
	}
}

func (g *TrafficGuard) Close() {
	g.mu.Lock()
	if g.closed {
		g.mu.Unlock()
		return
	}
	g.closed = true
	close(g.stopCh)
	g.mu.Unlock()
	g.tick(true)
}

func (g *TrafficGuard) tick(forceWrite bool) {
	now := time.Now()
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.closed && !forceWrite {
		return
	}
	if !forceWrite && now.Sub(g.lastCheck) < 5*time.Second {
		return
	}
	g.lastCheck = now

	start, end := CurrentBillingPeriod(now, g.cfg.ResetDayOfMonth, g.cfg.TZOffsetHours)
	raw, ok := readNetInterfaceBytes(g.iface)
	periodChanged := !start.Equal(g.periodStart)

	if periodChanged {
		g.periodStart = start
		g.periodEnd = end
		g.baseRaw = raw
		g.extraBytes = 0
		g.lastRaw = raw
	} else if ok {
		if raw < g.lastRaw {
			// 网卡计数器回绕或宿主机重启: 把上次读数计入偏移量, 避免已用流量清零
			g.extraBytes += g.lastRaw - g.baseRaw
			g.baseRaw = 0
		}
		g.lastRaw = raw
	}

	if ok {
		var delta uint64
		if raw >= g.baseRaw {
			delta = raw - g.baseRaw
		}
		g.usedBytes = g.extraBytes + delta
	}

	prevLevel := g.level
	g.level = g.computeLevelLocked(g.usedBytes)
	g.mode = ModeName(g.level)
	if prevLevel != g.level {
		g.cfg.Logger.Info("VPS 流量保护档位切换", "level", g.level, "mode", g.mode, "usedBytes", g.usedBytes, "ratio", float64(g.usedBytes)/float64(g.cfg.MonthlyBudgetBytes))
	}

	if periodChanged || prevLevel != g.level || forceWrite || now.Unix()%30 < 6 {
		g.persistLocked()
	}
}

func (g *TrafficGuard) computeLevelLocked(used uint64) int {
	budget := float64(g.cfg.MonthlyBudgetBytes)
	if budget <= 0 {
		return TrafficModeNormal
	}
	ratio := float64(used) / budget
	lvl := TrafficModeNormal
	// 升档立即生效, 降档加 3% 回差避免边界抖动
	switch g.level {
	case TrafficModeEco:
		if ratio < g.cfg.EcoRatio-0.03 {
			lvl = TrafficModeNormal
		} else {
			lvl = TrafficModeEco
		}
	case TrafficModeLowPower:
		if ratio < g.cfg.EcoRatio-0.03 {
			lvl = TrafficModeNormal
		} else if ratio < g.cfg.LowPowerRatio-0.03 {
			lvl = TrafficModeEco
		} else {
			lvl = TrafficModeLowPower
		}
	case TrafficModeProtected:
		if ratio < g.cfg.EcoRatio-0.03 {
			lvl = TrafficModeNormal
		} else if ratio < g.cfg.LowPowerRatio-0.03 {
			lvl = TrafficModeEco
		} else if ratio < g.cfg.ProtectRatio-0.03 {
			lvl = TrafficModeLowPower
		} else {
			lvl = TrafficModeProtected
		}
	}

	for _, threshold := range []struct {
		ratio float64
		lvl   int
	}{{g.cfg.ProtectRatio, TrafficModeProtected}, {g.cfg.LowPowerRatio, TrafficModeLowPower}, {g.cfg.EcoRatio, TrafficModeEco}} {
		if ratio >= threshold.ratio && threshold.lvl > lvl {
			lvl = threshold.lvl
		}
	}
	return lvl
}

func (g *TrafficGuard) persistLocked() {
	if strings.TrimSpace(g.cfg.StateFilePath) == "" {
		return
	}
	st := trafficGuardDiskState{
		Version:     trafficGuardVersion,
		PeriodStart: g.periodStart.UnixMilli(),
		NetBaseline: g.baseRaw,
		OffsetBytes: g.extraBytes,
		LastRaw:     g.lastRaw,
		UpdatedAt:   time.Now().UnixMilli(),
	}
	writeJSONAtomic(g.cfg.StateFilePath, st)

	shared := TrafficSharedSnapshot{
		Version:         1,
		PeriodStart:     g.periodStart.UnixMilli(),
		PeriodEnd:       g.periodEnd.UnixMilli(),
		UsedBytes:       g.usedBytes,
		BudgetBytes:     uint64(g.cfg.MonthlyBudgetBytes),
		Ratio:           float64(g.usedBytes) / float64(g.cfg.MonthlyBudgetBytes),
		Level:           g.level,
		Mode:            g.mode,
		DownloadScale:   g.DownloadSpeedScaleLocked(),
		DownloadBlocked: g.DownloadBlockedLocked(),
		UpdatedAt:       st.UpdatedAt,
	}
	// 下载网关只读共享快照, 默认放在 live 状态目录同级文件名 traffic-guard-shared.json
	sharedPath := strings.TrimSuffix(g.cfg.StateFilePath, ".json") + "-shared.json"
	writeJSONAtomic(sharedPath, shared)
}

func writeJSONAtomic(path string, v any) {
	if strings.TrimSpace(path) == "" {
		return
	}
	_ = os.MkdirAll(filepath.Dir(path), 0755)
	data, err := json.Marshal(v)
	if err != nil {
		return
	}
	tmp := fmt.Sprintf("%s.tmp.%d", path, os.Getpid())
	if err := os.WriteFile(tmp, data, 0644); err != nil {
		return
	}
	_ = os.Rename(tmp, path)
}

func (g *TrafficGuard) DownloadSpeedScaleLocked() float64 {
	switch g.level {
	case TrafficModeEco:
		return 0.5
	case TrafficModeLowPower:
		return 0.2
	case TrafficModeProtected:
		return 0
	default:
		return 1
	}
}

func (g *TrafficGuard) DownloadBlockedLocked() bool {
	// 仅在整机流量达到 protected (>=95%) 时提前阻断本机镜像下载, lowpower 档仅限速 20%
	return g.level >= TrafficModeProtected
}

func ModeName(level int) string {
	switch level {
	case TrafficModeEco:
		return "eco"
	case TrafficModeLowPower:
		return "lowpower"
	case TrafficModeProtected:
		return "protected"
	default:
		return "normal"
	}
}

// Level 返回当前流量保护档位 (0=normal, 1=eco, 2=lowpower, 3=protected)
func (g *TrafficGuard) Level() int {
	if g == nil {
		return TrafficModeNormal
	}
	g.mu.RLock()
	defer g.mu.RUnlock()
	return g.level
}

// LiveCoalesceInterval 返回当前档位下的 SSE 合并窗口: 正常 250ms, 节能 800ms, 低功耗 2s, 保护模式暂停 SSE
func (g *TrafficGuard) LiveCoalesceInterval(base time.Duration) time.Duration {
	switch g.Level() {
	case TrafficModeEco:
		return base * 3
	case TrafficModeLowPower:
		return base * 8
	default:
		return base
	}
}

// CompactSSEPayload 在节能/低功耗模式下把静态不变的展示字段从 SSE upsert 剔除 (网页端本地已有或定时快照会刷新)
func (g *TrafficGuard) CompactSSEPayload() bool {
	return g.Level() >= TrafficModeEco
}

// MaxAllowedSSEConns 返回当前允许的最大 SSE 并发连接数 (normal 沿用原配置, eco 减半上限 200, lowpower 默认 80)
func (g *TrafficGuard) MaxAllowedSSEConns(normalMax int) int {
	switch g.Level() {
	case TrafficModeEco:
		if normalMax/2 > 200 {
			return 200
		}
		return normalMax / 2
	case TrafficModeLowPower:
		return g.cfg.MaxSSEConnsLowPower
	case TrafficModeProtected:
		return 0
	default:
		return normalMax
	}
}

func (g *TrafficGuard) Snapshot() TrafficSharedSnapshot {
	if g == nil {
		return TrafficSharedSnapshot{Mode: "normal", Level: 0}
	}
	g.mu.RLock()
	defer g.mu.RUnlock()
	return TrafficSharedSnapshot{
		Version:         1,
		PeriodStart:     g.periodStart.UnixMilli(),
		PeriodEnd:       g.periodEnd.UnixMilli(),
		UsedBytes:       g.usedBytes,
		BudgetBytes:     uint64(g.cfg.MonthlyBudgetBytes),
		Ratio:           float64(g.usedBytes) / float64(g.cfg.MonthlyBudgetBytes),
		Level:           g.level,
		Mode:            ModeName(g.level),
		DownloadScale:   g.DownloadSpeedScaleLocked(),
		DownloadBlocked: g.DownloadBlockedLocked(),
		UpdatedAt:       time.Now().UnixMilli(),
	}
}

// TrafficMiddleware 为响应统一打上 X-PCSR-Traffic-Level 头; 对 P3 弹性接口做降级限流与保护拦截
func (g *TrafficGuard) TrafficMiddleware(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		lvl := g.Level()
		// P0 核心对局流量 (房间 WS / 建房进出 / 核验回查 / 战报) 永不拦截
		if strings.HasPrefix(r.URL.Path, "/api/live/stream") || strings.HasPrefix(r.URL.Path, "/api/live/curve") || strings.HasPrefix(r.URL.Path, "/api/live/snapshot") {
			w.Header().Set("X-PCSR-Traffic-Level", strconv.Itoa(lvl))
			if lvl >= TrafficModeProtected {
				w.Header().Set("Retry-After", "300")
				w.Header().Set("X-PCSR-Traffic-Notice", "traffic-protected-mode")
				writeRankedJSON(w, http.StatusTooManyRequests, map[string]any{
					"ok": false, "error": "traffic_protected_mode", "mode": ModeName(lvl),
				})
				return
			}
		}
		if strings.HasPrefix(r.URL.Path, "/api/live/push") || strings.HasPrefix(r.URL.Path, "/api/presence") || strings.HasPrefix(r.URL.Path, "/ranked/races/lobbies") {
			w.Header().Set("X-PCSR-Traffic-Level", strconv.Itoa(lvl))
		}
		next.ServeHTTP(w, r)
	})
}

// readNetInterfaceBytes 读取 Linux 网卡 RX+TX 字节总和; 非 Linux 或读取失败返回 0, false
func readNetInterfaceBytes(iface string) (uint64, bool) {
	if strings.TrimSpace(iface) == "" {
		return 0, false
	}
	var total uint64
	for _, f := range []string{"rx_bytes", "tx_bytes"} {
		data, err := os.ReadFile(filepath.Join("/sys/class/net", iface, "statistics", f))
		if err != nil {
			return 0, false
		}
		n, err := strconv.ParseUint(strings.TrimSpace(string(data)), 10, 64)
		if err != nil {
			return 0, false
		}
		total += n
	}
	return total, true
}

func findTrafficInterface(preferred string) string {
	if preferred != "" {
		return preferred
	}
	// 优先从 /proc/net/route 找默认路由 (Destination 00000000) 的出口网卡
	if data, err := os.ReadFile("/proc/net/route"); err == nil {
		lines := strings.Split(string(data), "\n")
		for _, line := range lines[1:] {
			fields := strings.Fields(line)
			if len(fields) >= 2 && fields[1] == "00000000" && fields[0] != "lo" {
				return fields[0]
			}
		}
	}
	// 兜底取第一个非 lo/docker/veth/br- 且 operstate=up 的网卡
	if entries, err := os.ReadDir("/sys/class/net"); err == nil {
		for _, e := range entries {
			name := e.Name()
			if name == "lo" || strings.HasPrefix(name, "docker") || strings.HasPrefix(name, "veth") || strings.HasPrefix(name, "br-") {
				continue
			}
			if state, err := os.ReadFile(filepath.Join("/sys/class/net", name, "operstate")); err == nil && strings.TrimSpace(string(state)) == "up" {
				return name
			}
		}
	}
	// 保证 syscall 引用可用 (跨平台编译兼容)
	_ = syscall.ENOSYS
	return "eth0"
}
