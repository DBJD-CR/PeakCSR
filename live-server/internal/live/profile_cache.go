package live

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"time"
)

// CachedProfile 是从云端天梯 /api/profile 拉取并缓存的玩家公开信息。
type CachedProfile struct {
	SteamID    string
	Name       string
	Country    string
	Elo        int
	Tier       *TierView
	Streak     int
	TotalGames int
	LoadedAt   time.Time
	Failed     bool
}

type profileApiResp struct {
	OK      bool `json:"ok"`
	Profile *struct {
		SteamID    string    `json:"steam_id"`
		PlayerName string    `json:"player_name"`
		Nickname   string    `json:"nickname"`
		Elo        int       `json:"elo"`
		Streak     int       `json:"streak"`
		Wins       int       `json:"wins"`
		Losses     int       `json:"losses"`
		Draws      int       `json:"draws"`
		Country    string    `json:"country"`
		Tier       *TierView `json:"tier"`
	} `json:"profile"`
}

// ProfileCache 按 steamId 缓存云端玩家档案（默认 8 分钟 TTL，失败 45 秒短缓存），
// 让 VPS 实时服务几乎不消耗 Cloudflare Worker 请求额度。
type ProfileCache struct {
	baseURL    string
	client     *http.Client
	ttl        time.Duration
	failTTL    time.Duration
	maxEntries int

	mu       sync.RWMutex
	entries  map[string]*CachedProfile
	inflight map[string]struct{}
	onUpdate func(steamID string, prof *CachedProfile)
}

func NewProfileCache(baseURL string, ttl time.Duration, onUpdate func(string, *CachedProfile)) *ProfileCache {
	if ttl <= 0 {
		ttl = 8 * time.Minute
	}
	return &ProfileCache{
		baseURL: strings.TrimRight(strings.TrimSpace(baseURL), "/"),
		client: &http.Client{
			Timeout: 4 * time.Second,
		},
		ttl:        ttl,
		failTTL:    45 * time.Second,
		maxEntries: 2000,
		entries:    make(map[string]*CachedProfile, 64),
		inflight:   make(map[string]struct{}, 16),
		onUpdate:   onUpdate,
	}
}

// Lookup 立即返回内存缓存（如有）；若未命中或过期则异步触发单次拉取，不阻塞实时推送路径。
func (c *ProfileCache) Lookup(steamID string, now time.Time) *CachedProfile {
	if c == nil || !IsValidSteamID(steamID) {
		return nil
	}

	c.mu.RLock()
	entry := c.entries[steamID]
	_, busy := c.inflight[steamID]
	c.mu.RUnlock()

	if entry != nil {
		maxAge := c.ttl
		if entry.Failed {
			maxAge = c.failTTL
		}
		if now.Sub(entry.LoadedAt) < maxAge {
			if entry.Failed {
				return nil
			}
			return entry
		}
	}

	if c.baseURL != "" && !busy {
		c.mu.Lock()
		if _, exists := c.inflight[steamID]; !exists {
			c.inflight[steamID] = struct{}{}
			go c.fetchAsync(steamID)
		}
		c.mu.Unlock()
	}

	if entry != nil && !entry.Failed {
		return entry
	}
	return nil
}

// RefreshAsync 无视 TTL 强制触发一次后台刷新 (旧值在刷新完成前继续兜底可用)。
// 对局结束时调用, 让结算后的最新 ELO/连胜尽快替代缓存里的旧档案。
func (c *ProfileCache) RefreshAsync(steamID string) {
	if c == nil || !IsValidSteamID(steamID) || c.baseURL == "" {
		return
	}
	c.mu.Lock()
	if _, busy := c.inflight[steamID]; !busy {
		c.inflight[steamID] = struct{}{}
		go c.fetchAsync(steamID)
	}
	c.mu.Unlock()
}

func (c *ProfileCache) fetchAsync(steamID string) {
	defer func() {
		c.mu.Lock()
		delete(c.inflight, steamID)
		c.mu.Unlock()
	}()

	ctx, cancel := context.WithTimeout(context.Background(), 4*time.Second)
	defer cancel()

	endpoint := c.baseURL + "/api/profile?steamId=" + url.QueryEscape(steamID)
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, endpoint, nil)
	if err != nil {
		c.storeFailure(steamID)
		return
	}
	req.Header.Set("Accept", "application/json")
	req.Header.Set("User-Agent", "PeakCSR-LiveServer/1.0")

	resp, err := c.client.Do(req)
	if err != nil {
		c.storeFailure(steamID)
		return
	}
	defer resp.Body.Close()

	if resp.StatusCode != http.StatusOK {
		_, _ = io.Copy(io.Discard, io.LimitReader(resp.Body, 4096))
		c.storeFailure(steamID)
		return
	}

	var decoded profileApiResp
	if err := json.NewDecoder(io.LimitReader(resp.Body, 16*1024)).Decode(&decoded); err != nil || !decoded.OK || decoded.Profile == nil {
		c.storeFailure(steamID)
		return
	}

	name := strings.TrimSpace(decoded.Profile.Nickname)
	if name == "" {
		name = strings.TrimSpace(decoded.Profile.PlayerName)
	}
	country := strings.ToUpper(strings.TrimSpace(decoded.Profile.Country))
	if len(country) != 2 {
		country = ""
	}
	tier := decoded.Profile.Tier
	if tier == nil && decoded.Profile.Elo > 0 {
		tier = ComputeTier(decoded.Profile.Elo)
	}

	prof := &CachedProfile{
		SteamID:    steamID,
		Name:       sanitizeDisplayName(name),
		Country:    country,
		Elo:        decoded.Profile.Elo,
		Tier:       tier,
		Streak:     decoded.Profile.Streak,
		TotalGames: decoded.Profile.Wins + decoded.Profile.Losses + decoded.Profile.Draws,
		LoadedAt:   time.Now(),
	}

	c.mu.Lock()
	if _, ok := c.entries[steamID]; !ok {
		c.evictLocked()
	}
	c.entries[steamID] = prof
	c.mu.Unlock()

	if c.onUpdate != nil {
		c.onUpdate(steamID, prof)
	}
}

func (c *ProfileCache) storeFailure(steamID string) {
	c.mu.Lock()
	if existing, ok := c.entries[steamID]; ok {
		if !existing.Failed {
			// 保留旧有效值，仅延迟下次重试
			existing.LoadedAt = time.Now().Add(-(c.ttl - c.failTTL))
		} else {
			existing.LoadedAt = time.Now()
		}
	} else {
		c.evictLocked()
		c.entries[steamID] = &CachedProfile{
			SteamID:  steamID,
			LoadedAt: time.Now(),
			Failed:   true,
		}
	}
	c.mu.Unlock()
}

func (c *ProfileCache) evictLocked() {
	if len(c.entries) < c.maxEntries {
		return
	}
	cutoff := time.Now().Add(-c.ttl)
	for k, v := range c.entries {
		if v.LoadedAt.Before(cutoff) {
			delete(c.entries, k)
		}
	}
	if len(c.entries) >= c.maxEntries {
		for k := range c.entries {
			delete(c.entries, k)
			if len(c.entries) < c.maxEntries/2 {
				break
			}
		}
	}
}
