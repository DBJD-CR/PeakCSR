package main

import (
	"archive/zip"
	"bytes"
	"compress/gzip"
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"log"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

// PCSR 双人回放托管 (挂在 download-server 下, 与模组安装包共用月度流量预算 / 四层限速档位):
//   <ReplayDir>/tracks/<safeMatchKey>/<steamId>.pcrep   半轨文件
//   <ReplayDir>/meta.json                               全量元数据索引 (内存 map + 原子写盘)

const (
	replaySalt            = "PEAKCSR_CLOUD_V1_2026"
	replayMaxUploadBytes  = 16 * 1024 * 1024 // 放宽至 16MB 以兼容超长对局高世界事件密度 (测试仍兼容小文件)
	replayMaxIndexEntries = 20000
)

var (
	replaySteamIDPattern  = regexp.MustCompile(`^\d{17}$`)
	replayMatchKeyPattern = regexp.MustCompile(`^[A-Za-z0-9]{2,16}\|-?\d{1,12}$`)
	replayRoomPattern     = regexp.MustCompile(`^[A-Za-z0-9]{2,16}$`)
)

type replayTrackMeta struct {
	SteamID  string `json:"steamId"`
	RelPath  string `json:"relPath"`
	Bytes    int64  `json:"bytes"`
	SHA256   string `json:"sha256"`
	Uploaded int64  `json:"uploadedAt"`
}

type replayEntryMeta struct {
	MatchKey   string                     `json:"matchKey"`
	InviteCode string                     `json:"inviteCode"`
	Seed       int64                      `json:"seed"`
	LevelIndex int                        `json:"lv"`
	Ascent     int                        `json:"asc"`
	Format     int                        `json:"fmt"`
	Playstyle  int                        `json:"ps"`
	DurationMs int64                      `json:"dur"`
	SettledAt  int64                      `json:"settledAt"`
	UpdatedAt  int64                      `json:"updatedAt"`
	CreatedAt  int64                      `json:"createdAt"`
	Keep       bool                       `json:"keep"`
	WinnerID   string                     `json:"winnerSteamId,omitempty"`
	IsVoid     bool                       `json:"isVoid"`
	Downloads  int64                      `json:"downloads"`
	Tracks     map[string]replayTrackMeta `json:"tracks"`
	TrackNames map[string]string          `json:"trackNames"`
	TrackCount int                        `json:"tracksCount"`
	TotalBytes int64                      `json:"totalBytes"`
	EndReason  string                     `json:"endReason,omitempty"`
	BiomeCode  string                     `json:"biomeCode,omitempty"`
	Route      int                        `json:"route,omitempty"`
}

type replayIndexFile struct {
	Version int                         `json:"version"`
	Items   map[string]*replayEntryMeta `json:"items"`
}

type replayStore struct {
	mu               sync.Mutex
	dir              string
	maxBytes         int64
	keepDays         int
	minFreeMB        int64
	items            map[string]*replayEntryMeta
	uploadMu         map[string]*timeWindowCounter
	lastPrune        time.Time
	lastDownloadSave time.Time
}

type timeWindowCounter struct {
	hits []time.Time
}

func newReplayStore(dir string, maxGB, keepDays int) *replayStore {
	if maxGB <= 0 {
		maxGB = 6
	}
	if keepDays <= 0 {
		keepDays = 60
	}
	s := &replayStore{
		dir:       dir,
		maxBytes:  int64(maxGB) * 1024 * 1024 * 1024,
		keepDays:  keepDays,
		minFreeMB: 2500,
		items:     make(map[string]*replayEntryMeta),
		uploadMu:  make(map[string]*timeWindowCounter),
	}
	os.MkdirAll(filepath.Join(dir, "tracks"), 0755)
	s.loadIndex()
	return s
}

func (s *replayStore) indexPath() string { return filepath.Join(s.dir, "meta.json") }

func (s *replayStore) loadIndex() {
	data, err := os.ReadFile(s.indexPath())
	if err != nil {
		return
	}
	var f replayIndexFile
	if json.Unmarshal(data, &f) != nil || f.Items == nil {
		return
	}
	s.items = f.Items
	for mk, it := range s.items {
		if it.Tracks == nil {
			it.Tracks = make(map[string]replayTrackMeta)
		}
		if it.TrackNames == nil {
			it.TrackNames = make(map[string]string)
		}
		it.recalc(s.dir)
		if it.MatchKey == "" {
			it.MatchKey = mk
		}
		// 旧索引没有 EndReason: 任一轨道已 summit 则回填 summit (非 summit 原因不盲猜, 留待新半轨补充)
		if it.EndReason == "" && !it.IsVoid {
			for _, tr := range it.Tracks {
				if st, err := parseReplayTrackStatsAt(filepath.Join(s.dir, filepath.FromSlash(tr.RelPath))); err == nil && st.endReason == "summit" {
					it.EndReason = "summit"
					break
				}
			}
		}
		if it.IsVoid {
			it.EndReason = "void"
		}
	}
	s.pruneExpiredLocked()
	s.saveIndexLocked()
}

func (it *replayEntryMeta) recalc(rootDir string) {
	it.TrackCount = 0
	it.TotalBytes = 0
	for sid, tr := range it.Tracks {
		full := filepath.Join(rootDir, filepath.FromSlash(tr.RelPath))
		if st, err := os.Stat(full); err == nil && st.Mode().IsRegular() {
			it.TrackCount++
			it.TotalBytes += st.Size()
		} else {
			delete(it.Tracks, sid)
			delete(it.TrackNames, sid)
		}
	}
}

func (s *replayStore) saveIndexLocked() {
	tmp := s.indexPath() + ".tmp"
	data, err := json.Marshal(replayIndexFile{Version: 1, Items: s.items})
	if err != nil {
		return
	}
	if os.WriteFile(tmp, data, 0644) == nil {
		_ = os.Rename(tmp, s.indexPath())
	}
}

func safeKeyDir(matchKey string) string {
	return strings.NewReplacer("|", "_", "/", "_", "\\", "_").Replace(matchKey)
}

func sha256Hex(b []byte) string {
	sum := sha256.Sum256(b)
	return hex.EncodeToString(sum[:])
}

func replaySign(steamID, matchKey, sha string) string {
	full := sha256Hex([]byte(steamID + "|" + matchKey + "|" + sha + "|" + replaySalt))
	return full[:16]
}

type replayHeaderInfo struct {
	steamID    string
	playerName string
	inviteCode string
	winnerID   string
	isVoid     bool
	isPcsr     bool
	seed       int64
	levelIndex int64
	ascent     int64
	format     int64
	playstyle  int64
	route      int64
	dur        int64
	startAt    int64
	autoEndMs  int64
	endReason  string
	biomeCode  string
	maxPlayers int64 // 0 = 未携带 mp 字段的旧包
}

// parsePcsrMagicAutoEnd 与客户端 RoomMagicCodec.IsCurrentCsrMagicMs 结构完全一致
func parsePcsrMagicAutoEnd(autoEndMs int64) bool {
	offset := autoEndMs - 150000
	if offset < 0 || offset >= 180 {
		return false
	}
	playIdx := offset / 60
	if playIdx < 0 || playIdx > 2 {
		return false
	}
	within := offset % 60
	eff := within
	if eff >= 30 {
		eff -= 30
	}
	if eff < 0 || eff >= 30 {
		return false
	}
	fmtIdx := eff / 10
	ascent := (eff % 10) - 1
	if fmtIdx < 0 || fmtIdx > 2 {
		return false
	}
	switch fmtIdx {
	case 0:
		return ascent >= -1 && ascent <= 0
	case 1:
		return ascent >= 1 && ascent <= 8
	default:
		return ascent >= -1 && ascent <= 8
	}
}

func parseReplayHeader(data []byte) (h replayHeaderInfo, err error) {
	if len(data) < 7 || string(data[:5]) != "PCREP" || data[5] != 1 {
		err = fmt.Errorf("missing PCREP magic or unsupported version")
		return
	}
	gz, gerr := gzip.NewReader(bytes.NewReader(data[6:]))
	if gerr != nil {
		err = gerr
		return
	}
	defer gz.Close()
	raw, rerr := io.ReadAll(io.LimitReader(gz, 32*1024*1024))
	if rerr != nil {
		err = rerr
		return
	}
	p := 0
	metaStr, p2, ok := readBinStr(raw, p)
	if !ok || len(metaStr) > 256*1024 {
		err = fmt.Errorf("bad meta string")
		return
	}
	p = p2
	var metaMap map[string]any
	if json.Unmarshal([]byte(metaStr), &metaMap) != nil || metaMap == nil {
		err = fmt.Errorf("bad meta json")
		return
	}
	h.inviteCode, _ = metaMap["code"].(string)
	h.seed = int64FromAny(metaMap["seed"])
	h.levelIndex = int64FromAny(metaMap["lv"])
	h.ascent = int64FromAny(metaMap["asc"])
	h.format = int64FromAny(metaMap["fmt"])
	h.playstyle = int64FromAny(metaMap["ps"])
	if h.playstyle < 0 || h.playstyle > 2 {
		h.playstyle = 0
	}
	h.dur = int64FromAny(metaMap["dur"])
	h.route = int64FromAny(metaMap["rt"])
	h.startAt = int64FromAny(metaMap["startAt"])
	h.endReason, _ = metaMap["er"].(string)
	h.biomeCode, _ = metaMap["bio"].(string)
	h.winnerID, _ = metaMap["winnerId"].(string)
	if v, okV := metaMap["void"].(bool); okV {
		h.isVoid = v
	}
	if h.isVoid {
		h.winnerID = ""
		h.endReason = "void"
	}
	if v, okV := metaMap["isPcsr"].(bool); okV {
		h.isPcsr = v
	} else {
		h.isPcsr = true // 缺省兼容
	}
	h.autoEndMs = int64FromAny(metaMap["autoEnd"])
	if v, exists := metaMap["mp"]; exists {
		h.maxPlayers = int64FromAny(v)
	}

	if len(raw) <= p {
		err = fmt.Errorf("missing track count")
		return
	}
	trackCount := int(raw[p])
	p++
	if trackCount < 1 || trackCount > 2 {
		err = fmt.Errorf("bad track count")
		return
	}
	sid, np, ok1 := readBinStr(raw, p)
	if !ok1 {
		err = fmt.Errorf("bad steamId")
		return
	}
	pname, _, ok2 := readBinStr(raw, np)
	if !ok2 || len(pname) > 256 {
		err = fmt.Errorf("bad playerName")
		return
	}
	h.steamID = sid
	h.playerName = pname
	return
}

func int64FromAny(v any) int64 {
	switch x := v.(type) {
	case float64:
		return int64(x)
	case string:
		n, _ := strconv.ParseInt(x, 10, 64)
		return n
	}
	return 0
}

type replayTrackStats struct {
	endReason  string
	totalMs    int64
	frameCount int
}

// parseReplayTrackStats 读取包内第一条轨道的 endReason / totalMs / frameCount (不做全量解码)
func parseReplayTrackStats(data []byte) (replayTrackStats, error) {
	var st replayTrackStats
	if len(data) < 7 || string(data[:5]) != "PCREP" || data[5] != 1 {
		return st, fmt.Errorf("bad magic")
	}
	gz, err := gzip.NewReader(bytes.NewReader(data[6:]))
	if err != nil {
		return st, err
	}
	defer gz.Close()
	raw, err := io.ReadAll(io.LimitReader(gz, 32*1024*1024))
	if err != nil {
		return st, err
	}
	_, p, ok := readBinStr(raw, 0)
	if !ok || p >= len(raw) {
		return st, fmt.Errorf("bad meta")
	}
	p++                      // trackCount
	for i := 0; i < 4; i++ { // steamId, playerName, lookData, endReason
		s, np, okStr := readBinStr(raw, p)
		if !okStr {
			return st, fmt.Errorf("bad track string %d", i)
		}
		p = np
		if i == 3 {
			st.endReason = s
		}
	}
	if p+16+4 > len(raw) {
		return st, fmt.Errorf("short track header")
	}
	st.totalMs = int64(binary.LittleEndian.Uint64(raw[p:]))
	p += 16 // totalMs + matchStartAtUnixMs
	splitCount := int(binary.LittleEndian.Uint32(raw[p:]))
	p += 4
	if splitCount < 0 || splitCount > 200 {
		return st, fmt.Errorf("bad split count")
	}
	for i := 0; i < splitCount; i++ {
		_, np, okS := readBinStr(raw, p)
		if !okS || np+8 > len(raw) {
			return st, fmt.Errorf("bad split")
		}
		p = np + 8
	}
	if p+4 > len(raw) {
		return st, fmt.Errorf("missing frameCount")
	}
	st.frameCount = int(int32(binary.LittleEndian.Uint32(raw[p:])))
	if st.frameCount < 0 {
		return st, fmt.Errorf("negative frameCount")
	}
	return st, nil
}

func readBinStr(b []byte, pos int) (string, int, bool) {
	if pos >= len(b) {
		return "", pos, false
	}
	length := uint64(0)
	shift := uint(0)
	for {
		if pos >= len(b) || shift > 35 {
			return "", pos, false
		}
		c := b[pos]
		pos++
		length |= uint64(c&0x7F) << shift
		if c&0x80 == 0 {
			break
		}
		shift += 7
	}
	if length > 1<<20 || uint64(pos)+length > uint64(len(b)) {
		return "", pos, false
	}
	s := string(b[pos : pos+int(length)])
	return s, pos + int(length), true
}

func (s *replayStore) allowUploadIP(ip string) bool {
	now := time.Now()
	s.mu.Lock()
	defer s.mu.Unlock()
	// 定期清理过期限频桶, 防止 IP 字典随时间无界增长
	if now.Sub(s.lastPrune) > 10*time.Minute {
		s.lastPrune = now
		cutoffAll := now.Add(-2 * time.Minute)
		for k, w := range s.uploadMu {
			if len(w.hits) == 0 || !w.hits[len(w.hits)-1].After(cutoffAll) {
				delete(s.uploadMu, k)
			}
		}
	}
	w := s.uploadMu[ip]
	if w == nil {
		w = &timeWindowCounter{}
		s.uploadMu[ip] = w
	}
	cut := now.Add(-time.Minute)
	kept := w.hits[:0]
	for _, t := range w.hits {
		if t.After(cut) {
			kept = append(kept, t)
		}
	}
	w.hits = kept
	if len(w.hits) >= 10 {
		return false
	}
	w.hits = append(w.hits, now)
	return true
}

func (s *replayStore) handleUpload(w http.ResponseWriter, r *http.Request, srv *server) {
	if r.Method != http.MethodPost {
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "POST required"})
		return
	}
	ip := clientIP(r)
	if !s.allowUploadIP(ip) {
		w.Header().Set("Retry-After", "60")
		writeJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "upload rate limited"})
		return
	}

	q := r.URL.Query()
	matchKey := strings.ToUpper(strings.TrimSpace(q.Get("matchKey")))
	steamID := strings.TrimSpace(q.Get("steamId"))
	sha := strings.ToLower(strings.TrimSpace(q.Get("sha256")))
	sig := strings.ToLower(strings.TrimSpace(q.Get("sig")))

	// 先做纯字符串正则与签名校验 (不读 body 即拦截无效签名, 防伪造大 body 刷带宽)
	if !replayMatchKeyPattern.MatchString(matchKey) || !replaySteamIDPattern.MatchString(steamID) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid matchKey or steamId"})
		return
	}
	expectedSig := replaySign(steamID, matchKey, sha)
	if sha == "" || sig != expectedSig {
		writeJSON(w, http.StatusForbidden, map[string]any{"ok": false, "error": "invalid signature"})
		return
	}

	r.Body = http.MaxBytesReader(w, r.Body, replayMaxUploadBytes+1024)
	body, err := io.ReadAll(r.Body)
	if err != nil || len(body) == 0 || len(body) > replayMaxUploadBytes {
		writeJSON(w, http.StatusRequestEntityTooLarge, map[string]any{"ok": false, "error": "payload too large or unreadable"})
		return
	}
	if sha256Hex(body) != sha {
		writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "sha256 mismatch"})
		return
	}

	hdr, perr := parseReplayHeader(body)
	if perr != nil || hdr.steamID != steamID {
		writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid .pcrep payload or steamId mismatch"})
		return
	}

	parts := strings.Split(matchKey, "|")
	roomPart := strings.ToUpper(parts[0])
	if !replayRoomPattern.MatchString(roomPart) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "invalid invite code"})
		return
	}
	// 严格校验轨道内部 meta 与 matchKey 一致, 防止合并时客户端把 Meta.MatchKey 重写成别的编号
	seedFromKey, _ := strconv.ParseInt(parts[1], 10, 64)
	if hdr.inviteCode != "" && strings.ToUpper(hdr.inviteCode) != roomPart {
		writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "inviteCode mismatch with matchKey"})
		return
	}
	if hdr.seed > 0 && hdr.seed != seedFromKey {
		writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "seed mismatch with matchKey"})
		return
	}

	// 1v1 PCSR 归属校验: 必须是合法 PCSR 魔数房, 且不得声明非 2 人房 (拦截多人魔数房上传污染全服库)
	if !hdr.isPcsr || !parsePcsrMagicAutoEnd(hdr.autoEndMs) {
		writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "replay is not from a PCSR magic room"})
		return
	}
	if hdr.maxPlayers != 0 && hdr.maxPlayers != 2 {
		writeJSON(w, http.StatusBadRequest, map[string]any{"ok": false, "error": "replay is not a 1v1 room"})
		return
	}
	winnerID, isVoid := hdr.winnerID, hdr.isVoid
	if winnerID != "" && !replaySteamIDPattern.MatchString(winnerID) {
		winnerID = ""
	}
	lv, asc, fmtV, dur := hdr.levelIndex, hdr.ascent, hdr.format, hdr.dur
	pname := hdr.playerName

	s.mu.Lock()
	defer s.mu.Unlock()

	if !s.ensureCapacityLocked(int64(len(body))) {
		writeJSON(w, http.StatusInsufficientStorage, map[string]any{"ok": false, "error": "replay storage quota full, please retry later"})
		return
	}

	relPath := filepath.ToSlash(filepath.Join("tracks", safeKeyDir(matchKey), steamID+".pcrep"))
	fullPath := filepath.Join(s.dir, filepath.FromSlash(relPath))

	// 防碎片覆盖: 完赛静止碎片与完整轨迹的 totalMs 可能完全相同 (计时器冻结),
	// 只有完整轨迹已有大量帧、而本次上传帧数骤降时才拦截覆盖, 正常重录/补传更长版本仍放行
	if existingBody, rerr := os.ReadFile(fullPath); rerr == nil {
		exSt, exErr := parseReplayTrackStats(existingBody)
		inSt, inErr := parseReplayTrackStats(body)
		if exErr == nil && inErr == nil && exSt.frameCount >= 100 {
			fragmentDrop := inSt.frameCount*2 < exSt.frameCount && inSt.totalMs <= exSt.totalMs+10000
			summitDowngrade := exSt.endReason == "summit" && inSt.endReason != "summit" && inSt.frameCount < exSt.frameCount
			if fragmentDrop || summitDowngrade {
				writeJSON(w, http.StatusOK, map[string]any{
					"ok": true, "skipped": true, "reason": "kept_longer_existing_track",
					"existingFrames": exSt.frameCount, "incomingFrames": inSt.frameCount,
				})
				return
			}
		}
	}

	// 写新文件前先记录其它半轨/旧轨的 summit 结束原因 (写入后旧文件会被覆盖)
	incomingEndReason := hdr.endReason
	if incomingEndReason == "" {
		incomingEndReason = s.bestExistingEndReason(s.items[matchKey], steamID, fullPath)
	}
	if hdr.isVoid {
		incomingEndReason = "void"
	}

	if err := os.MkdirAll(filepath.Dir(fullPath), 0755); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"ok": false, "error": "mkdir failed"})
		return
	}
	tmp := fullPath + ".tmp"
	if err := os.WriteFile(tmp, body, 0644); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"ok": false, "error": "write failed"})
		return
	}
	if err := os.Rename(tmp, fullPath); err != nil {
		writeJSON(w, http.StatusInternalServerError, map[string]any{"ok": false, "error": "rename failed"})
		return
	}

	nowMs := time.Now().UnixMilli()
	it := s.items[matchKey]
	if it == nil {
		it = &replayEntryMeta{
			MatchKey:   matchKey,
			InviteCode: roomPart,
			Seed:       seedFromKey,
			LevelIndex: int(lv),
			Ascent:     int(asc),
			Format:     int(fmtV),
			Playstyle:  int(hdr.playstyle),
			CreatedAt:  nowMs,
			Tracks:     make(map[string]replayTrackMeta),
			TrackNames: make(map[string]string),
		}
		s.items[matchKey] = it
	}
	it.Playstyle = int(hdr.playstyle)
	if hdr.route > 0 {
		it.Route = int(hdr.route)
	}
	if incomingEndReason != "" {
		it.EndReason = incomingEndReason
	}
	if hdr.biomeCode != "" {
		it.BiomeCode = hdr.biomeCode
	}
	if dur > it.DurationMs {
		it.DurationMs = dur
	}
	it.UpdatedAt = nowMs
	if it.SettledAt == 0 {
		it.SettledAt = nowMs
	}
	// 任一半轨携带已结算的作废标记则整局标作废; 明确胜者仅在未作废且为合法 17 位 SteamID 时采纳
	it.Tracks[steamID] = replayTrackMeta{SteamID: steamID, RelPath: relPath, Bytes: int64(len(body)), SHA256: sha, Uploaded: nowMs}
	if isVoid {
		it.IsVoid = true
		it.WinnerID = ""
	} else if !it.IsVoid && winnerID != "" && replaySteamIDPattern.MatchString(winnerID) {
		it.WinnerID = winnerID
	}
	it.TrackNames[steamID] = pname
	it.recalc(s.dir)

	if len(s.items) > replayMaxIndexEntries {
		s.pruneOldestLocked(200)
	}
	s.pruneExpiredLocked()
	s.saveIndexLocked()

	writeJSON(w, http.StatusOK, map[string]any{
		"ok":      true,
		"tracks":  it.TrackCount,
		"bytes":   it.TotalBytes,
		"partial": it.TrackCount < 2,
	})
}

func (s *replayStore) ensureCapacityLocked(incoming int64) bool {
	s.pruneExpiredLocked()
	used := int64(0)
	for _, it := range s.items {
		used += it.TotalBytes
	}
	for used+incoming > s.maxBytes && len(s.items) > 0 {
		victim := s.oldestNonKeepLocked()
		if victim == nil {
			victim = s.oldestAnyLocked()
		}
		if victim == nil {
			break
		}
		s.deleteEntryLocked(victim)
		used = 0
		for _, it := range s.items {
			used += it.TotalBytes
		}
	}
	return used+incoming <= s.maxBytes
}

func (s *replayStore) pruneExpiredLocked() {
	cutoff := time.Now().Add(-time.Duration(s.keepDays) * 24 * time.Hour).UnixMilli()
	dirty := false
	for _, it := range s.items {
		if it.Keep {
			continue
		}
		ref := it.UpdatedAt
		if it.SettledAt > 0 && it.SettledAt < ref {
			ref = it.SettledAt
		}
		if ref > 0 && ref < cutoff {
			s.deleteEntryLocked(it)
			dirty = true
		}
	}
	_ = dirty // 索引统一由外层上传/启动流程落盘, 避免单次过期清理重复写盘
}

func (s *replayStore) pruneOldestLocked(n int) {
	for i := 0; i < n; i++ {
		v := s.oldestNonKeepLocked()
		if v == nil {
			break
		}
		s.deleteEntryLocked(v)
	}
}

func (s *replayStore) oldestNonKeepLocked() *replayEntryMeta {
	var best *replayEntryMeta
	for _, it := range s.items {
		if it.Keep {
			continue
		}
		if best == nil || it.UpdatedAt < best.UpdatedAt {
			best = it
		}
	}
	return best
}

func (s *replayStore) oldestAnyLocked() *replayEntryMeta {
	var best *replayEntryMeta
	for _, it := range s.items {
		if best == nil || it.UpdatedAt < best.UpdatedAt {
			best = it
		}
	}
	return best
}

func (s *replayStore) deleteEntryLocked(it *replayEntryMeta) {
	delete(s.items, it.MatchKey)
	dir := filepath.Join(s.dir, "tracks", safeKeyDir(it.MatchKey))
	_ = os.RemoveAll(dir)
}

func (s *replayStore) itemJSON(it *replayEntryMeta) map[string]any {
	sids := make([]string, 0, len(it.Tracks))
	for sid := range it.Tracks {
		sids = append(sids, sid)
	}
	sort.Strings(sids)
	p1, p2 := "", ""
	if len(sids) > 0 {
		p1 = it.TrackNames[sids[0]]
	}
	if len(sids) > 1 {
		p2 = it.TrackNames[sids[1]]
	}
	sid1, sid2 := "", ""
	if len(sids) > 0 {
		sid1 = sids[0]
	}
	if len(sids) > 1 {
		sid2 = sids[1]
	}
	return map[string]any{
		"matchKey":      it.MatchKey,
		"inviteCode":    it.InviteCode,
		"p1":            sid1,
		"p2":            sid2,
		"p1n":           p1,
		"p2n":           p2,
		"seed":          it.Seed,
		"lv":            it.LevelIndex,
		"asc":           it.Ascent,
		"fmt":           it.Format,
		"ps":            it.Playstyle,
		"dur":           it.DurationMs,
		"settledAt":     it.SettledAt,
		"updatedAt":     it.UpdatedAt,
		"tracks":        it.TrackCount,
		"bytes":         it.TotalBytes,
		"keep":          it.Keep,
		"winnerSteamId": it.WinnerID,
		"isVoid":        it.IsVoid,
		"downloads":     it.Downloads,
		"endReason":     it.EndReason,
		"biomeCode":     it.BiomeCode,
		"route":         it.Route,
	}
}

// 旧半轨或未带 er 字段的补传包上传时, 尝试从包内 track.endReason / 其它已有半轨保留结束原因
func (s *replayStore) bestExistingEndReason(it *replayEntryMeta, incomingSID, incomingPath string) string {
	if st, err := parseReplayTrackStatsAt(incomingPath); err == nil && st.endReason == "summit" {
		return "summit"
	}
	if it == nil {
		return ""
	}
	for sid, tr := range it.Tracks {
		if sid == incomingSID {
			continue
		}
		if st, err := parseReplayTrackStatsAt(filepath.Join(s.dir, filepath.FromSlash(tr.RelPath))); err == nil && st.endReason == "summit" {
			return "summit"
		}
	}
	return ""
}

func parseReplayTrackStatsAt(path string) (replayTrackStats, error) {
	data, err := os.ReadFile(path)
	if err != nil {
		return replayTrackStats{}, err
	}
	return parseReplayTrackStats(data)
}

// 仅在真实 GET 下载响应即将发出前调用 (HEAD 探测与 4xx/429 不计数); 索引落盘做 30s 节流避免每次下载全量重写 meta.json
func (s *replayStore) noteDownload(matchKey string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	it := s.items[matchKey]
	if it == nil {
		return
	}
	it.Downloads++
	if time.Since(s.lastDownloadSave) >= 30*time.Second {
		s.lastDownloadSave = time.Now()
		s.saveIndexLocked()
	}
}

func (s *replayStore) handleStatus(w http.ResponseWriter, r *http.Request) {
	mk := strings.ToUpper(strings.TrimSpace(r.URL.Query().Get("matchKey")))
	s.mu.Lock()
	defer s.mu.Unlock()
	it := s.items[mk]
	if it == nil || it.TrackCount == 0 {
		writeJSON(w, http.StatusOK, map[string]any{"ok": false})
		return
	}
	m := s.itemJSON(it)
	m["ok"] = true
	m["item"] = s.itemJSON(it)
	writeJSON(w, http.StatusOK, m)
}

func (s *replayStore) handleList(w http.ResponseWriter, r *http.Request) {
	q := r.URL.Query()
	limit, _ := strconv.Atoi(q.Get("limit"))
	if limit <= 0 || limit > 100 {
		limit = 30
	}
	steamFilter := strings.TrimSpace(q.Get("steamId"))
	roomFilter := strings.ToUpper(strings.TrimSpace(q.Get("room")))
	if strings.Contains(roomFilter, "|") {
		roomFilter = strings.SplitN(roomFilter, "|", 2)[0]
	}
	nameQ := strings.ToLower(strings.TrimSpace(q.Get("q")))
	steamIdsParam := strings.TrimSpace(q.Get("steamIds"))
	steamSet := make(map[string]bool)
	if steamFilter != "" {
		steamSet[steamFilter] = true
	}
	for _, sid := range strings.Split(steamIdsParam, ",") {
		sid = strings.TrimSpace(sid)
		if replaySteamIDPattern.MatchString(sid) {
			steamSet[sid] = true
		}
	}
	// 传了 steamIds 参数但全是无效值时直接返回空集, 防止退化成全量列表
	emptyIdSet := steamIdsParam != "" && len(steamSet) == 0

	s.mu.Lock()
	defer s.mu.Unlock()

	matchName := func(it *replayEntryMeta) bool {
		if nameQ == "" {
			return false
		}
		for _, nm := range it.TrackNames {
			if strings.Contains(strings.ToLower(nm), nameQ) {
				return true
			}
		}
		return false
	}

	list := make([]*replayEntryMeta, 0, len(s.items))
	for _, it := range s.items {
		if it.TrackCount == 0 {
			continue
		}
		if roomFilter != "" && strings.ToUpper(it.InviteCode) != roomFilter {
			continue
		}
		// steamId 精确筛选参数存在时只按 ID 过滤; steamIds 批量候选则与 q 的 Steam 名模糊匹配取并集
		if steamFilter != "" {
			if _, ok := it.Tracks[steamFilter]; !ok {
				continue
			}
		} else if steamIdsParam != "" {
			if emptyIdSet {
				continue
			}
			idHit := false
			for sid := range steamSet {
				if _, ok := it.Tracks[sid]; ok {
					idHit = true
					break
				}
			}
			if !idHit && !matchName(it) {
				continue
			}
		} else if roomFilter == "" && nameQ != "" && !matchName(it) {
			continue
		}
		list = append(list, it)
	}
	sort.Slice(list, func(i, j int) bool { return list[i].UpdatedAt > list[j].UpdatedAt })
	if len(list) > limit {
		list = list[:limit]
	}
	out := make([]map[string]any, 0, len(list))
	for _, it := range list {
		out = append(out, s.itemJSON(it))
	}
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "items": out})
}

// 打包下载: 单轨直接给 .pcrep; 双轨打包成 zip (Store 不二次压缩, 内部已 GZip 过)
// 注意: srv.perIPActive 与 srv.mu 配对 (必须与 main.go 的安装包下载共用 srv.mu, 严禁用 replayStore.s.mu 保护 srv 字段!)
func (s *replayStore) handleDownload(w http.ResponseWriter, r *http.Request, srv *server) {
	if r.Method != http.MethodGet && r.Method != http.MethodHead {
		w.Header().Set("Allow", "GET, HEAD")
		writeJSON(w, http.StatusMethodNotAllowed, map[string]any{"ok": false, "error": "GET required"})
		return
	}
	mk := strings.ToUpper(strings.TrimSpace(r.URL.Query().Get("matchKey")))
	s.mu.Lock()
	it := s.items[mk]
	if it == nil || it.TrackCount == 0 {
		s.mu.Unlock()
		writeJSON(w, http.StatusNotFound, map[string]any{"ok": false, "error": "replay_not_found"})
		return
	}
	tracks := make(map[string]replayTrackMeta, len(it.Tracks))
	for k, v := range it.Tracks {
		tracks[k] = v
	}
	itemSnap := *it
	s.mu.Unlock()

	_, _, exhausted := srv.budgetRemaining()
	if exhausted {
		writeJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "replay_traffic_budget_exhausted"})
		return
	}

	ip := clientIP(r)
	if !srv.reqRate.allow(ip, time.Now()) {
		w.Header().Set("Retry-After", "60")
		writeJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "download rate limited"})
		return
	}

	select {
	case srv.globalSem <- struct{}{}:
	default:
		w.Header().Set("Retry-After", "5")
		writeJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "server busy"})
		return
	}
	defer func() { <-srv.globalSem }()

	srv.mu.Lock()
	if srv.perIPActive[ip] >= srv.cfg.PerIPConcurrency {
		srv.mu.Unlock()
		w.Header().Set("Retry-After", "5")
		writeJSON(w, http.StatusTooManyRequests, map[string]any{"ok": false, "error": "too many concurrent downloads"})
		return
	}
	srv.perIPActive[ip]++
	srv.mu.Unlock()
	defer func() {
		srv.mu.Lock()
		srv.perIPActive[ip]--
		if srv.perIPActive[ip] <= 0 {
			delete(srv.perIPActive, ip)
		}
		srv.mu.Unlock()
	}()

	perConnRate := newLimiter(srv.cfg.PerConnBytesPerSec, 0.5)
	globalRate := srv.globalRate
	if srv.traffic != nil {
		if snap := srv.traffic.read(); snap != nil && snap.DownloadScale > 0 && snap.DownloadScale < 1 {
			globalRate = newLimiter(int64(float64(srv.cfg.GlobalBytesPerSec)*snap.DownloadScale), 0.5)
		}
	}

	if len(tracks) == 1 {
		for _, tr := range tracks {
			full := filepath.Join(s.dir, filepath.FromSlash(tr.RelPath))
			f, err := os.Open(full)
			if err != nil {
				writeJSON(w, http.StatusNotFound, map[string]any{"ok": false, "error": "track file missing"})
				return
			}
			defer f.Close()
			st, err := f.Stat()
			if err != nil {
				writeJSON(w, http.StatusNotFound, map[string]any{"ok": false, "error": "stat failed"})
				return
			}
			tw := &throttleWriter{ResponseWriter: w, ctx: r.Context(), global: globalRate, perConn: perConnRate, onBytes: srv.recordBytes}
			w.Header().Set("Content-Type", "application/octet-stream")
			w.Header().Set("Content-Disposition", fmt.Sprintf(`attachment; filename="%s.pcrep"`, safeKeyDir(itemSnap.MatchKey)))
			w.Header().Set("Content-Length", strconv.FormatInt(st.Size(), 10))
			w.Header().Set("Cache-Control", "private, max-age=60")
			w.WriteHeader(http.StatusOK)
			if r.Method != http.MethodHead {
				s.noteDownload(itemSnap.MatchKey)
				_, _ = io.Copy(tw, f)
			}
			return
		}
	}

	// 双轨 zip 全部读盘成功再回写响应头, 避免部分轨道缺失导致发出残缺 zip 还计入流量
	type zipPart struct {
		name string
		data []byte
	}
	parts := make([]zipPart, 0, len(tracks))
	sids := make([]string, 0, len(tracks))
	for sid := range tracks {
		sids = append(sids, sid)
	}
	sort.Strings(sids)
	for i, sid := range sids {
		full := filepath.Join(s.dir, filepath.FromSlash(tracks[sid].RelPath))
		data, err := os.ReadFile(full)
		if err != nil {
			writeJSON(w, http.StatusNotFound, map[string]any{"ok": false, "error": "track file missing"})
			return
		}
		parts = append(parts, zipPart{name: fmt.Sprintf("track%d_%s.pcrep", i+1, sid), data: data})
	}

	var buf bytes.Buffer
	zw := zip.NewWriter(&buf)
	for _, p := range parts {
		entry, err := zw.CreateHeader(&zip.FileHeader{Name: p.name, Method: zip.Store})
		if err != nil {
			writeJSON(w, http.StatusInternalServerError, map[string]any{"ok": false, "error": "zip failed"})
			return
		}
		if _, err := entry.Write(p.data); err != nil {
			writeJSON(w, http.StatusInternalServerError, map[string]any{"ok": false, "error": "zip write failed"})
			return
		}
	}
	manifest := map[string]any{
		"matchKey": itemSnap.MatchKey,
		"meta": map[string]any{
			"mk": itemSnap.MatchKey, "code": itemSnap.InviteCode, "seed": itemSnap.Seed,
			"lv": itemSnap.LevelIndex, "asc": itemSnap.Ascent, "fmt": itemSnap.Format,
			"dur": itemSnap.DurationMs, "startAt": itemSnap.SettledAt,
			"er": itemSnap.EndReason, "bio": itemSnap.BiomeCode, "rt": itemSnap.Route,
		},
	}
	mj, _ := json.Marshal(manifest)
	me, err := zw.Create("manifest.json")
	if err == nil {
		_, _ = me.Write(mj)
	}
	_ = zw.Close()

	tw := &throttleWriter{ResponseWriter: w, ctx: r.Context(), global: globalRate, perConn: perConnRate, onBytes: srv.recordBytes}
	w.Header().Set("Content-Type", "application/zip")
	w.Header().Set("Content-Disposition", fmt.Sprintf(`attachment; filename="%s.pcrep.zip"`, safeKeyDir(itemSnap.MatchKey)))
	w.Header().Set("Content-Length", strconv.Itoa(buf.Len()))
	w.Header().Set("Cache-Control", "private, max-age=60")
	w.WriteHeader(http.StatusOK)
	if r.Method != http.MethodHead {
		s.noteDownload(itemSnap.MatchKey)
		_, _ = tw.Write(buf.Bytes())
	}
	log.Printf("replay download mk=%s bytes=%d tracks=%d", itemSnap.MatchKey, buf.Len(), len(parts))
}

func (s *replayStore) handleSetKeep(w http.ResponseWriter, r *http.Request, adminToken string) {
	if adminToken == "" || r.Header.Get("X-Admin-Token") != adminToken {
		writeJSON(w, http.StatusForbidden, map[string]any{"ok": false})
		return
	}
	mk := strings.ToUpper(strings.TrimSpace(r.URL.Query().Get("matchKey")))
	keep := r.URL.Query().Get("keep") == "true" || r.URL.Query().Get("keep") == "1"
	s.mu.Lock()
	defer s.mu.Unlock()
	it := s.items[mk]
	if it == nil {
		writeJSON(w, http.StatusNotFound, map[string]any{"ok": false})
		return
	}
	it.Keep = keep
	s.saveIndexLocked()
	writeJSON(w, http.StatusOK, map[string]any{"ok": true, "keep": keep})
}
