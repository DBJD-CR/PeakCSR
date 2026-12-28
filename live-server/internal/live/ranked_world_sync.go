package live

import (
	"encoding/binary"
	"time"
)

// PCSR 观战世界同步专用 WS 二进制通道 (魔数 0x50 与 RANKED 0x01/0x02 帧彻底区分, 原版客户端收到也直接忽略).
//
// 上行 (选手 -> 服务端):
//   [0x50][type:1][payload...]
//     type=0x01 Upsert: [count:uint16 LE] 重复 { [len:uint16 LE][record bytes (前 3 字节为 kind+id LE)] }
//     type=0x02 Remove: [count:uint16 LE] 重复 { [kind:1][idLo:1][idHi:1] }
//     type=0x03 ClearSlot: 无负载, 清空本槽位全部桶
//     type=0x04 Event:   透明事件负载 (不落桶, 立即只发给观战者, 限速 20Hz)
//     type=0x05 Resync:  观战者请求补发全部桶 (服务端回放桶, 并限频通知选手重发全量)
//
// 下行 (服务端 -> 观战者, 绝不发给任何非观战连接, 防选手改包透视):
//   [0x50][type][ownerSlot:1][payload...]
//   例外: Resync 请求会以 2 字节 [0x50][0x05] 单发给选手, 选手客户端处理后全量重发.
//
// 服务端桶 TTL 30 秒, 由选手端周期性心跳刷新; 异常掉线或杀进程的残留桶最多 30 秒自动清除.

const (
	worldSyncMagic          byte = 0x50
	worldMsgUpsert          byte = 0x01
	worldMsgRemove          byte = 0x02
	worldMsgClear           byte = 0x03
	worldMsgEvent           byte = 0x04
	worldMsgResync          byte = 0x05
	worldRecordTTL               = 30 * time.Second
	worldMaxRecordBytes          = 2048
	worldMaxRecordsPerBatch      = 512
	worldMaxDownRecordsPerFrame  = 96    // 单下行包最多 96 条 (与客户端 MaxBatchRecords 对齐)
	worldMaxDownFrameBytes       = 11264 // 单下行包最大字节 (11KB, 留足余量且避免撑爆发送 channel)
	worldEcoForwardInterval      = 330 * time.Millisecond
	worldEventMinInterval        = 50 * time.Millisecond
	worldResyncMinInterval       = 3 * time.Second
)

type worldBucketRecord struct {
	data           []byte
	updatedAt      time.Time
	pendingForward bool
}

type worldSlotBucket struct {
	records       map[uint32]worldBucketRecord
	lastForwardAt time.Time
	lastEventAt   time.Time
}

func (h *RankedHub) SetTrafficGuard(g *TrafficGuard) {
	h.mu.Lock()
	h.traffic = g
	h.mu.Unlock()
}

func (h *RankedHub) worldTrafficLevel() int {
	if h.traffic == nil {
		return 0
	}
	return h.traffic.Level()
}

func (r *rankedRoom) ensureWorldBucketLocked(slot int) *worldSlotBucket {
	if r.worldState == nil {
		r.worldState = make(map[int]*worldSlotBucket)
	}
	b := r.worldState[slot]
	if b == nil {
		b = &worldSlotBucket{records: make(map[uint32]worldBucketRecord)}
		r.worldState[slot] = b
	}
	return b
}

func worldRecordKey(rec []byte) uint32 {
	return uint32(rec[0]) | uint32(rec[1])<<8 | uint32(rec[2])<<16
}

func makeWorldDownFrame(msgType byte, slot int, payload []byte) []byte {
	out := make([]byte, 0, 3+len(payload))
	out = append(out, worldSyncMagic, msgType, byte(slot))
	out = append(out, payload...)
	return out
}

// sendWorldRecordsLocked 将一批完整记录按 <=11KB 且 <=96 条切分为多个 Upsert 下行帧发送, 防止大包撑爆发送队列.
func sendWorldRecordsLocked(dst *rankedConn, slot int, records [][]byte) {
	if dst == nil || len(records) == 0 {
		return
	}
	for start := 0; start < len(records); {
		count := 0
		bytes := 2
		for start+count < len(records) && count < worldMaxDownRecordsPerFrame {
			sz := 2 + len(records[start+count])
			if count > 0 && bytes+sz > worldMaxDownFrameBytes {
				break
			}
			bytes += sz
			count++
		}
		if count <= 0 {
			count = 1
		}
		buf := make([]byte, 2, bytes)
		binary.LittleEndian.PutUint16(buf, uint16(count))
		for i := 0; i < count; i++ {
			rec := records[start+i]
			var lbuf [2]byte
			binary.LittleEndian.PutUint16(lbuf[:], uint16(len(rec)))
			buf = append(buf, lbuf[:]...)
			buf = append(buf, rec...)
		}
		dst.trySendBinary(makeWorldDownFrame(worldMsgUpsert, slot, buf))
		start += count
	}
}

// broadcastWorldRecordsToSpectatorsLocked 广播一批 Upsert 记录给全部观战者 (已按帧大小切分).
func (h *RankedHub) broadcastWorldRecordsToSpectatorsLocked(r *rankedRoom, slot int, records [][]byte) {
	if r == nil || len(records) == 0 {
		return
	}
	for start := 0; start < len(records); {
		count := 0
		bytes := 2
		for start+count < len(records) && count < worldMaxDownRecordsPerFrame {
			sz := 2 + len(records[start+count])
			if count > 0 && bytes+sz > worldMaxDownFrameBytes {
				break
			}
			bytes += sz
			count++
		}
		if count <= 0 {
			count = 1
		}
		buf := make([]byte, 2, bytes)
		binary.LittleEndian.PutUint16(buf, uint16(count))
		for i := 0; i < count; i++ {
			rec := records[start+i]
			var lbuf [2]byte
			binary.LittleEndian.PutUint16(lbuf[:], uint16(len(rec)))
			buf = append(buf, lbuf[:]...)
			buf = append(buf, rec...)
		}
		h.broadcastWorldToSpectatorsLocked(r, makeWorldDownFrame(worldMsgUpsert, slot, buf), "")
		start += count
	}
}

func (h *RankedHub) broadcastWorldToSpectatorsLocked(r *rankedRoom, b []byte, skipSteamID string) {
	broadcastWorldToSpectatorsCore(r, b, skipSteamID)
}

func broadcastWorldToSpectatorsCore(r *rankedRoom, b []byte, skipSteamID string) {
	if r == nil || len(b) == 0 {
		return
	}
	for _, c := range r.conns {
		if c == nil || c.steamID == skipSteamID {
			continue
		}
		// 与 needsGhostFields 同源判定: 仅显式观战角色或已切观战键的连接能收到
		p := r.participants[c.steamID]
		if c.spectating || (p != nil && p.role == "spectator") {
			c.trySendBinary(b)
		}
	}
}

func (h *RankedHub) replayWorldBucketsLocked(r *rankedRoom, dst *rankedConn) {
	if r == nil || dst == nil || len(r.worldState) == 0 {
		return
	}
	now := h.nowFn()
	for slot, b := range r.worldState {
		if b == nil || len(b.records) == 0 {
			continue
		}
		records := make([][]byte, 0, len(b.records))
		for _, rec := range b.records {
			if now.Sub(rec.updatedAt) > worldRecordTTL {
				continue
			}
			records = append(records, rec.data)
		}
		sendWorldRecordsLocked(dst, slot, records)
	}
}

func (h *RankedHub) HandleWorldBinary(c *rankedConn, raw []byte) bool {
	if len(raw) < 2 || raw[0] != worldSyncMagic {
		return false
	}
	msgType := raw[1]
	h.mu.Lock()
	defer h.mu.Unlock()

	r := c.room
	if r == nil || r.closed || r.conns[c.steamID] != c {
		return true
	}
	p := r.participants[c.steamID]
	isSpectator := c.spectating || (p != nil && p.role == "spectator")

	if msgType == worldMsgResync {
		// 观战者请求世界快照: 立刻回放桶给该连接, 并限频通知选手立刻补发最新全量
		if isSpectator {
			h.replayWorldBucketsLocked(r, c)
			h.requestWorldResyncFromRacersLocked(r, c)
		}
		return true
	}

	// 观战连接禁止向世界桶写数据, 防止伪造实体污染他人视野
	if isSpectator {
		return true
	}
	r.updatedAt = h.nowFn()

	switch msgType {
	case worldMsgUpsert:
		if len(raw) < 4 {
			return true
		}
		count := int(binary.LittleEndian.Uint16(raw[2:4]))
		if count <= 0 || count > worldMaxRecordsPerBatch {
			return true
		}
		now := h.nowFn()
		lvl := h.worldTrafficLevel()
		// level>=2 不转发实时 Upsert (保留桶用于恢复档位后回放), 但仍处理 Remove
		allowForward := lvl < 2
		bucket := r.ensureWorldBucketLocked(c.slot)
		pos := 4
		for i := 0; i < count; i++ {
			if pos+2 > len(raw) {
				return true
			}
			recLen := int(binary.LittleEndian.Uint16(raw[pos : pos+2]))
			pos += 2
			if recLen < 3 || recLen > worldMaxRecordBytes || pos+recLen > len(raw) {
				return true
			}
			rec := raw[pos : pos+recLen]
			pos += recLen
			key := worldRecordKey(rec)
			cp := make([]byte, recLen)
			copy(cp, rec)
			bucket.records[key] = worldBucketRecord{data: cp, updatedAt: now, pendingForward: allowForward}
		}
		// Upsert 转发节流 (level 1 约 3Hz): 未到期时记录保留 pendingForward 标记, 不丢数据, 下轮或到期时合并补发
		if allowForward {
			interval := time.Duration(0)
			if lvl == 1 {
				interval = worldEcoForwardInterval
			}
			shouldForward := interval <= 0 || bucket.lastForwardAt.IsZero() || now.Sub(bucket.lastForwardAt) >= interval
			if shouldForward {
				bucket.lastForwardAt = now
				forwardRecords := make([][]byte, 0, len(bucket.records))
				for k, rec := range bucket.records {
					if !rec.pendingForward {
						continue
					}
					if now.Sub(rec.updatedAt) > worldRecordTTL {
						delete(bucket.records, k)
						continue
					}
					rec.pendingForward = false
					bucket.records[k] = rec
					forwardRecords = append(forwardRecords, rec.data)
				}
				h.broadcastWorldRecordsToSpectatorsLocked(r, c.slot, forwardRecords)
			}
		}
	case worldMsgRemove:
		if len(raw) < 4 {
			return true
		}
		count := int(binary.LittleEndian.Uint16(raw[2:4]))
		if count <= 0 || count > worldMaxRecordsPerBatch || 4+3*count > len(raw) {
			return true
		}
		bucket := r.worldState[c.slot]
		if bucket != nil {
			for i := 0; i < count; i++ {
				off := 4 + i*3
				key := uint32(raw[off]) | uint32(raw[off+1])<<8 | uint32(raw[off+2])<<16
				delete(bucket.records, key)
			}
			if len(bucket.records) == 0 {
				delete(r.worldState, c.slot)
			}
		}
		// Remove 不受流量档位抑制, 必须保证实体清退信号送达
		broadcastWorldToSpectatorsCore(r, makeWorldDownFrame(worldMsgRemove, c.slot, append([]byte(nil), raw[2:]...)), "")
	case worldMsgClear:
		delete(r.worldState, c.slot)
		broadcastWorldToSpectatorsCore(r, makeWorldDownFrame(worldMsgClear, c.slot, nil), "")
	case worldMsgEvent:
		payload := raw[2:]
		if len(payload) == 0 || len(payload) > 1024 {
			return true
		}
		now := h.nowFn()
		bucket := r.ensureWorldBucketLocked(c.slot)
		if !bucket.lastEventAt.IsZero() && now.Sub(bucket.lastEventAt) < worldEventMinInterval {
			return true
		}
		bucket.lastEventAt = now
		// Event 转发不创建多余的空实体记录 (若桶为空则避免无意义占内存, 但保留 lastEventAt 限频状态)
		broadcastWorldToSpectatorsCore(r, makeWorldDownFrame(worldMsgEvent, c.slot, payload), "")
	}
	return true
}

// pruneWorldStateLocked 供 runLoop 周期调用清理超时世界桶记录
func (r *rankedRoom) pruneWorldStateLocked(now time.Time) {
	if len(r.worldState) == 0 {
		return
	}
	for slot, b := range r.worldState {
		if b == nil || len(b.records) == 0 {
			delete(r.worldState, slot)
			continue
		}
		if now.Sub(b.lastForwardAt) >= worldEcoForwardInterval {
			var pending [][]byte
			for k, rec := range b.records {
				if rec.pendingForward {
					rec.pendingForward = false
					b.records[k] = rec
					if now.Sub(rec.updatedAt) <= worldRecordTTL {
						pending = append(pending, rec.data)
					}
				}
			}
			if len(pending) > 0 {
				b.lastForwardAt = now
				// 复用分段发送逻辑逐段推给全部观战者
				for i := 0; i < len(pending); i += worldMaxDownRecordsPerFrame {
					end := i + worldMaxDownRecordsPerFrame
					if end > len(pending) {
						end = len(pending)
					}
					broadcastChunkedWorldRecords(r, slot, pending[i:end])
				}
			}
		}
		for key, rec := range b.records {
			if now.Sub(rec.updatedAt) > worldRecordTTL {
				delete(b.records, key)
			}
		}
		if len(b.records) == 0 {
			delete(r.worldState, slot)
		}
	}
}

func broadcastChunkedWorldRecords(r *rankedRoom, slot int, records [][]byte) {
	for start := 0; start < len(records); {
		count := 0
		bytes := 2
		for start+count < len(records) && count < worldMaxDownRecordsPerFrame {
			sz := 2 + len(records[start+count])
			if count > 0 && bytes+sz > worldMaxDownFrameBytes {
				break
			}
			bytes += sz
			count++
		}
		if count <= 0 {
			count = 1
		}
		buf := make([]byte, 2, bytes)
		binary.LittleEndian.PutUint16(buf, uint16(count))
		for i := 0; i < count; i++ {
			rec := records[start+i]
			var lbuf [2]byte
			binary.LittleEndian.PutUint16(lbuf[:], uint16(len(rec)))
			buf = append(buf, lbuf[:]...)
			buf = append(buf, rec...)
		}
		broadcastWorldToSpectatorsCore(r, makeWorldDownFrame(worldMsgUpsert, slot, buf), "")
		start += count
	}
}
