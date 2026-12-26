package main

import (
	"encoding/json"
	"os"
	"sync"
	"time"
)

// 与 pcsr-live 的 TrafficSharedSnapshot 字段对齐: 下载网关共享 pcsr-live 的网卡流量水位
// 账期同样是每月 17 号 (UTC+8) 00:00, 由 pcsr-live 主进程负责精确累计与写出
type trafficSharedSnapshot struct {
	PeriodStart     int64   `json:"periodStart"`
	PeriodEnd       int64   `json:"periodEnd"`
	UsedBytes       uint64  `json:"usedBytes"`
	BudgetBytes     uint64  `json:"budgetBytes"`
	Ratio           float64 `json:"ratio"`
	Level           int     `json:"level"`
	Mode            string  `json:"mode"`
	DownloadScale   float64 `json:"downloadScale"`
	DownloadBlocked bool    `json:"downloadBlocked"`
	UpdatedAt       int64   `json:"updatedAt"`
}

type trafficGuardReader struct {
	mu        sync.Mutex
	path      string
	cached    *trafficSharedSnapshot
	cachedAt  time.Time
}

func (r *trafficGuardReader) read() *trafficSharedSnapshot {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.path == "" {
		return nil
	}
	now := time.Now()
	if r.cached != nil && now.Sub(r.cachedAt) < 10*time.Second {
		return r.cached
	}
	data, err := os.ReadFile(r.path)
	if err != nil {
		return r.cached
	}
	var snap trafficSharedSnapshot
	if err := json.Unmarshal(data, &snap); err != nil || snap.BudgetBytes == 0 {
		return r.cached
	}
	// 快照超过 2 分钟未更新视为对端进程可能停机, 不做阻断只按常规 50GB 预算走
	if snap.UpdatedAt > 0 && now.UnixMilli()-snap.UpdatedAt > 120000 {
		return nil
	}
	r.cached = &snap
	r.cachedAt = now
	return &snap
}
