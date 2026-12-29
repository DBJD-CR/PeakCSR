package main

import (
	"archive/zip"
	"bytes"
	"compress/gzip"
	"encoding/binary"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"net/url"
	"path/filepath"
	"strings"
	"testing"
)

func writeBinStr(buf *bytes.Buffer, s string) {
	n := len(s)
	for n >= 0x80 {
		buf.WriteByte(byte(n | 0x80))
		n >>= 7
	}
	buf.WriteByte(byte(n))
	buf.WriteString(s)
}

func buildTestPcrep(t *testing.T, steamID, playerName, matchKey string, seed int) []byte {
	t.Helper()
	code := matchKey
	for i := 0; i < len(matchKey); i++ {
		if matchKey[i] == '|' {
			code = matchKey[:i]
			break
		}
	}
	meta := map[string]any{
		"mk": matchKey, "code": code, "seed": seed, "lv": 3, "asc": 2,
		"fmt": 0, "ps": 0, "dur": 900000, "startAt": 1770000000000,
	}
	metaBytes, _ := json.Marshal(meta)

	var body bytes.Buffer
	writeBinStr(&body, string(metaBytes))
	body.WriteByte(1) // 1 track
	writeBinStr(&body, steamID)
	writeBinStr(&body, playerName)
	writeBinStr(&body, "look")
	writeBinStr(&body, "summit")
	var b8 [8]byte
	binary.LittleEndian.PutUint64(b8[:], 900000)
	body.Write(b8[:])
	binary.LittleEndian.PutUint64(b8[:], 1770000000000)
	body.Write(b8[:])
	binary.Write(&body, binary.LittleEndian, int32(1))
	writeBinStr(&body, "SHORE")
	binary.LittleEndian.PutUint64(b8[:], 60000)
	body.Write(b8[:])
	binary.Write(&body, binary.LittleEndian, int32(2))
	pool := []byte{0x01, 0x02, 0x03, 0x04}
	binary.Write(&body, binary.LittleEndian, int32(len(pool)))
	body.Write(pool)
	binary.Write(&body, binary.LittleEndian, int32(0))
	binary.Write(&body, binary.LittleEndian, int32(2))
	binary.Write(&body, binary.LittleEndian, int32(0))

	var out bytes.Buffer
	out.WriteString("PCREP")
	out.WriteByte(1)
	gz := gzip.NewWriter(&out)
	_, _ = gz.Write(body.Bytes())
	_ = gz.Close()
	return out.Bytes()
}

func TestReplayUploadPairListAndDownloadBudget(t *testing.T) {
	s, _ := testServer(t)
	s.cfg.ReplayDir = filepath.Join(t.TempDir(), "replays")
	s.replays = newReplayStore(s.cfg.ReplayDir, 6, 60)

	mk := "ABC123|424242"
	p1 := buildTestPcrep(t, "76561198000000001", "Alice", mk, 424242)
	p2 := buildTestPcrep(t, "76561198000000002", "Bob", mk, 424242)

	upload := func(data []byte, steamID string) *httptest.ResponseRecorder {
		sha := sha256Hex(data)
		sig := replaySign(steamID, mk, sha)
		u := "/dl/replays/upload?matchKey=" + url.QueryEscape(mk) + "&steamId=" + steamID + "&sha256=" + sha + "&sig=" + sig
		r := httptest.NewRequest(http.MethodPost, u, bytes.NewReader(data))
		r.Header.Set("Content-Type", "application/octet-stream")
		r.RemoteAddr = "203.0.113.50:1234"
		w := httptest.NewRecorder()
		s.routes().ServeHTTP(w, r)
		return w
	}

	r1 := upload(p1, "76561198000000001")
	if r1.Code != http.StatusOK {
		t.Fatalf("p1 upload failed: %d %s", r1.Code, r1.Body.String())
	}

	badSig := upload(p1, "76561198000000003")
	_ = badSig
	badU := "/dl/replays/upload?matchKey=" + url.QueryEscape(mk) + "&steamId=76561198000000003&sha256=abcd&sig=0000"
	badW := httptest.NewRecorder()
	s.routes().ServeHTTP(badW, httptest.NewRequest(http.MethodPost, badU, bytes.NewReader(p1)))
	if badW.Code != http.StatusForbidden {
		t.Fatalf("expected 403 bad sig, got %d", badW.Code)
	}

	r2 := upload(p2, "76561198000000002")
	if r2.Code != http.StatusOK {
		t.Fatalf("p2 upload failed: %d %s", r2.Code, r2.Body.String())
	}

	listRes := doReq(s, http.MethodGet, "/dl/replays/list", nil)
	if listRes.Code != http.StatusOK || !bytes.Contains(listRes.Body.Bytes(), []byte("Alice")) || !bytes.Contains(listRes.Body.Bytes(), []byte("Bob")) {
		t.Fatalf("list missing players: %d %s", listRes.Code, listRes.Body.String())
	}

	before := s.usedBytes
	dl := doReq(s, http.MethodGet, "/dl/replays/download?matchKey="+url.QueryEscape(mk), nil)
	if dl.Code != http.StatusOK || dl.Header().Get("Content-Type") != "application/zip" {
		t.Fatalf("download expected zip 200, got %d body=%s", dl.Code, dl.Body.String())
	}
	zr, err := zip.NewReader(bytes.NewReader(dl.Body.Bytes()), int64(dl.Body.Len()))
	if err != nil {
		t.Fatalf("downloaded zip invalid: %v", err)
	}
	pcrepCount := 0
	for _, f := range zr.File {
		if filepath.Ext(f.Name) == ".pcrep" {
			pcrepCount++
		}
	}
	if pcrepCount != 2 {
		t.Fatalf("expected 2 .pcrep tracks in zip, got %d", pcrepCount)
	}

	s.mu.Lock()
	after := s.usedBytes
	s.mu.Unlock()
	if after <= before {
		t.Fatalf("replay download must count toward 50GB budget: before=%d after=%d", before, after)
	}

	s.usedBytes = s.cfg.MonthlyBudgetBytes
	blocked := doReq(s, http.MethodGet, "/dl/replays/download?matchKey="+url.QueryEscape(mk), nil)
	if blocked.Code != http.StatusTooManyRequests {
		t.Fatalf("expected 429 when budget exhausted, got %d", blocked.Code)
	}
}

func buildTestPcrepWithTrack(t *testing.T, steamID, playerName, matchKey string, seed int, totalMs int64, frameCount int, endReason string) []byte {
	t.Helper()
	code := matchKey
	for i := 0; i < len(matchKey); i++ {
		if matchKey[i] == '|' {
			code = matchKey[:i]
			break
		}
	}
	meta := map[string]any{
		"mk": matchKey, "code": code, "seed": seed, "lv": 3, "asc": 2,
		"fmt": 0, "ps": 0, "dur": totalMs, "startAt": 1770000000000,
	}
	metaBytes, _ := json.Marshal(meta)

	var body bytes.Buffer
	writeBinStr(&body, string(metaBytes))
	body.WriteByte(1)
	writeBinStr(&body, steamID)
	writeBinStr(&body, playerName)
	writeBinStr(&body, "look")
	writeBinStr(&body, endReason)
	var b8 [8]byte
	binary.LittleEndian.PutUint64(b8[:], uint64(totalMs))
	body.Write(b8[:])
	binary.LittleEndian.PutUint64(b8[:], 1770000000000)
	body.Write(b8[:])
	binary.Write(&body, binary.LittleEndian, int32(0))
	binary.Write(&body, binary.LittleEndian, int32(frameCount))
	if frameCount > 0 {
		pool := make([]byte, frameCount*4)
		binary.Write(&body, binary.LittleEndian, int32(len(pool)))
		body.Write(pool)
		for i := 0; i < frameCount; i++ {
			binary.Write(&body, binary.LittleEndian, int32(i*4))
		}
	}
	binary.Write(&body, binary.LittleEndian, int32(0))

	var out bytes.Buffer
	out.WriteString("PCREP")
	out.WriteByte(1)
	gz := gzip.NewWriter(&out)
	_, _ = gz.Write(body.Bytes())
	_ = gz.Close()
	return out.Bytes()
}

func TestReplayUploadRejectsShorterFragmentOverwrite(t *testing.T) {
	s, _ := testServer(t)
	s.cfg.ReplayDir = filepath.Join(t.TempDir(), "replays")
	s.replays = newReplayStore(s.cfg.ReplayDir, 6, 60)

	mk := "FRG123|777"
	steamID := "76561198000000001"
	full := buildTestPcrepWithTrack(t, steamID, "Alice", mk, 777, 1439211, 2000, "summit")
	frag := buildTestPcrepWithTrack(t, steamID, "Alice", mk, 777, 1439211, 20, "left_room")
	longer := buildTestPcrepWithTrack(t, steamID, "Alice", mk, 777, 1500000, 3000, "summit")

	upload := func(data []byte) *httptest.ResponseRecorder {
		sha := sha256Hex(data)
		sig := replaySign(steamID, mk, sha)
		u := "/dl/replays/upload?matchKey=" + url.QueryEscape(mk) + "&steamId=" + steamID + "&sha256=" + sha + "&sig=" + sig
		r := httptest.NewRequest(http.MethodPost, u, bytes.NewReader(data))
		r.RemoteAddr = "203.0.113.60:1234"
		w := httptest.NewRecorder()
		s.routes().ServeHTTP(w, r)
		return w
	}

	if w := upload(full); w.Code != http.StatusOK {
		t.Fatalf("full upload failed: %d %s", w.Code, w.Body.String())
	}
	wFrag := upload(frag)
	if wFrag.Code != http.StatusOK || !bytes.Contains(wFrag.Body.Bytes(), []byte(`"skipped":true`)) {
		t.Fatalf("expected fragment skip with 200, got %d %s", wFrag.Code, wFrag.Body.String())
	}

	// 下载回来的仍应是完整轨迹
	dl := doReq(s, http.MethodGet, "/dl/replays/download?matchKey="+url.QueryEscape(mk), nil)
	if dl.Code != http.StatusOK || !bytes.Equal(dl.Body.Bytes(), full) {
		t.Fatalf("stored track was overwritten by fragment: code=%d len=%d want=%d", dl.Code, dl.Body.Len(), len(full))
	}

	// 更长的新版本必须允许覆盖
	wLonger := upload(longer)
	if wLonger.Code != http.StatusOK || bytes.Contains(wLonger.Body.Bytes(), []byte(`"skipped":true`)) {
		t.Fatalf("longer upload unexpectedly skipped: %d %s", wLonger.Code, wLonger.Body.String())
	}
	dl2 := doReq(s, http.MethodGet, "/dl/replays/download?matchKey="+url.QueryEscape(mk), nil)
	if !bytes.Equal(dl2.Body.Bytes(), longer) {
		t.Fatalf("longer track did not replace existing: len=%d want=%d", dl2.Body.Len(), len(longer))
	}
}

func TestReplayStatusValidJSONAndMetaMatchKeyCheck(t *testing.T) {
	s, _ := testServer(t)
	s.cfg.ReplayDir = filepath.Join(t.TempDir(), "replays")
	s.replays = newReplayStore(s.cfg.ReplayDir, 6, 60)

	mk := "ABC123|424242"
	p1 := buildTestPcrep(t, "76561198000000001", "Alice", mk, 424242)
	sha := sha256Hex(p1)
	sig := replaySign("76561198000000001", mk, sha)
	u := "/dl/replays/upload?matchKey=" + url.QueryEscape(mk) + "&steamId=76561198000000001&sha256=" + sha + "&sig=" + sig
	r := httptest.NewRequest(http.MethodPost, u, bytes.NewReader(p1))
	r.RemoteAddr = "203.0.113.51:1234"
	w := httptest.NewRecorder()
	s.routes().ServeHTTP(w, r)
	if w.Code != http.StatusOK {
		t.Fatalf("upload failed: %d %s", w.Code, w.Body.String())
	}

	// status 接口必须能正常 JSON 序列化 (不允许 map 自引用), 且顶层与 item 字段一致
	st := doReq(s, http.MethodGet, "/dl/replays/status?matchKey="+url.QueryEscape(mk), nil)
	if st.Code != http.StatusOK {
		t.Fatalf("status code = %d", st.Code)
	}
	var parsed map[string]any
	if err := json.Unmarshal(st.Body.Bytes(), &parsed); err != nil {
		t.Fatalf("status response is not valid JSON: %v body=%s", err, st.Body.String())
	}
	if parsed["ok"] != true || parsed["item"] == nil {
		t.Fatalf("unexpected status payload: %v", parsed)
	}

	// 上传携带胜者/作废元数据时, /list 与 /status 必须原样返回, 且作废优先清空胜者
	withOutcome := func(winner string, isVoid bool) []byte {
		code := "ABC123"
		meta := map[string]any{
			"mk": mk, "code": code, "seed": 424242, "lv": 3, "asc": 2, "dur": 900000,
			"winnerId": winner, "void": isVoid,
		}
		mb, _ := json.Marshal(meta)
		var body bytes.Buffer
		writeBinStr(&body, string(mb))
		body.WriteByte(1)
		writeBinStr(&body, "76561198000000001")
		writeBinStr(&body, "Alice")
		writeBinStr(&body, "look")
		writeBinStr(&body, "summit")
		var b8 [8]byte
		binary.LittleEndian.PutUint64(b8[:], 900000)
		body.Write(b8[:])
		binary.LittleEndian.PutUint64(b8[:], 1770000000000)
		body.Write(b8[:])
		binary.Write(&body, binary.LittleEndian, int32(0))
		binary.Write(&body, binary.LittleEndian, int32(2))
		pool := []byte{1, 2, 3, 4}
		binary.Write(&body, binary.LittleEndian, int32(len(pool)))
		body.Write(pool)
		binary.Write(&body, binary.LittleEndian, int32(0))
		binary.Write(&body, binary.LittleEndian, int32(2))
		binary.Write(&body, binary.LittleEndian, int32(0))
		var out bytes.Buffer
		out.WriteString("PCREP")
		out.WriteByte(1)
		gz := gzip.NewWriter(&out)
		_, _ = gz.Write(body.Bytes())
		_ = gz.Close()
		return out.Bytes()
	}
	data := withOutcome("76561198000000002", false)
	sha = sha256Hex(data)
	sig = replaySign("76561198000000001", mk, sha)
	u = "/dl/replays/upload?matchKey=" + url.QueryEscape(mk) + "&steamId=76561198000000001&sha256=" + sha + "&sig=" + sig
	w2 := httptest.NewRecorder()
	s.routes().ServeHTTP(w2, httptest.NewRequest(http.MethodPost, u, bytes.NewReader(data)))
	if w2.Code != http.StatusOK {
		t.Fatalf("upload with outcome failed: %d %s", w2.Code, w2.Body.String())
	}
	listOut := doReq(s, http.MethodGet, "/dl/replays/list", nil).Body.String()
	if !strings.Contains(listOut, `"winnerSteamId":"76561198000000002"`) {
		t.Fatalf("list missing winnerSteamId: %s", listOut)
	}

	voidData := withOutcome("", true)
	sha2 := sha256Hex(voidData)
	sig2 := replaySign("76561198000000001", mk, sha2)
	u2 := "/dl/replays/upload?matchKey=" + url.QueryEscape(mk) + "&steamId=76561198000000001&sha256=" + sha2 + "&sig=" + sig2
	w3 := httptest.NewRecorder()
	s.routes().ServeHTTP(w3, httptest.NewRequest(http.MethodPost, u2, bytes.NewReader(voidData)))
	if w3.Code != http.StatusOK {
		t.Fatalf("upload with void failed: %d %s", w3.Code, w3.Body.String())
	}
	listOut2 := doReq(s, http.MethodGet, "/dl/replays/list", nil).Body.String()
	if !strings.Contains(listOut2, `"isVoid":true`) || !strings.Contains(listOut2, `"winnerSteamId":""`) {
		t.Fatalf("list missing void outcome: %s", listOut2)
	}

	// matchKey 与 body 内部 code 不一致应 400 拒绝
	badMk := "XYZ999|424242"
	badBody := buildTestPcrep(t, "76561198000000001", "Alice", mk, 424242)
	bSha := sha256Hex(badBody)
	bSig := replaySign("76561198000000001", badMk, bSha)
	bu := "/dl/replays/upload?matchKey=" + url.QueryEscape(badMk) + "&steamId=76561198000000001&sha256=" + bSha + "&sig=" + bSig
	bw := httptest.NewRecorder()
	br := httptest.NewRequest(http.MethodPost, bu, bytes.NewReader(badBody))
	br.RemoteAddr = "203.0.113.52:1234"
	s.routes().ServeHTTP(bw, br)
	if bw.Code != http.StatusBadRequest {
		t.Fatalf("expected 400 for mismatched inviteCode, got %d", bw.Code)
	}
}
