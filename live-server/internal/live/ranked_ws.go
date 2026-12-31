package live

import (
	"bufio"
	"crypto/sha1"
	"encoding/base64"
	"encoding/binary"
	"errors"
	"io"
	"log/slog"
	"net"
	"net/http"
	"strings"
	"sync"
	"time"
)

const (
	wsAcceptGUID   = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
	wsReadTimeout  = 90 * time.Second
	wsWriteTimeout = 10 * time.Second

	wsOpContinuation byte = 0x0
	wsOpText         byte = 0x1
	wsOpBinary       byte = 0x2
	wsOpClose        byte = 0x8
	wsOpPing         byte = 0x9
	wsOpPong         byte = 0xA

	maxWSMessageBytes = 64 * 1024
)

// 极简服务端 WebSocket (RFC6455): 只覆盖本项目需要的文本/二进制/关闭/心跳帧。
// live-server 保持零第三方依赖, 单二进制部署不需要额外模块。
type wsConn struct {
	conn      net.Conn
	br        *bufio.Reader
	mu        sync.Mutex
	closed    bool
	closeMu   sync.Mutex
	closeCode int
	closeInfo string
}

func upgradeWebSocket(w http.ResponseWriter, r *http.Request) (*wsConn, error) {
	if !wsHeaderHasToken(r.Header.Get("Connection"), "upgrade") ||
		!strings.EqualFold(strings.TrimSpace(r.Header.Get("Upgrade")), "websocket") {
		return nil, errors.New("not a websocket handshake")
	}
	key := strings.TrimSpace(r.Header.Get("Sec-WebSocket-Key"))
	if key == "" {
		return nil, errors.New("missing Sec-WebSocket-Key")
	}
	hj, ok := w.(http.Hijacker)
	if !ok {
		return nil, errors.New("hijacking unsupported")
	}
	conn, rw, err := hj.Hijack()
	if err != nil {
		return nil, err
	}
	// 清掉 http.Server 在本连接上留下的读写超时, 长连接由帧级 deadline 自管
	_ = conn.SetDeadline(time.Time{})
	sum := sha1.Sum([]byte(key + wsAcceptGUID))
	accept := base64.StdEncoding.EncodeToString(sum[:])
	resp := "HTTP/1.1 101 Switching Protocols\r\n" +
		"Upgrade: websocket\r\n" +
		"Connection: Upgrade\r\n" +
		"Sec-WebSocket-Accept: " + accept + "\r\n\r\n"
	if _, err := rw.WriteString(resp); err != nil {
		_ = conn.Close()
		return nil, err
	}
	if err := rw.Flush(); err != nil {
		_ = conn.Close()
		return nil, err
	}
	return &wsConn{conn: conn, br: rw.Reader}, nil
}

func wsHeaderHasToken(header, token string) bool {
	for _, part := range strings.Split(header, ",") {
		if strings.EqualFold(strings.TrimSpace(part), token) {
			return true
		}
	}
	return false
}

func (c *wsConn) ReadMessage() (byte, []byte, error) {
	var msgOp byte
	var payload []byte
	for {
		fin, op, frame, err := c.readFrame()
		if err != nil {
			c.noteCloseInfo("read_err: " + DescribeWSErr(err))
			return 0, nil, err
		}
		switch op {
		case wsOpPing:
			_ = c.writeFrame(wsOpPong, frame)
			continue
		case wsOpPong:
			continue
		case wsOpClose:
			c.noteCloseInfo("peer_close_frame")
			_ = c.writeFrame(wsOpClose, nil)
			return 0, nil, io.EOF
		case wsOpContinuation:
			if msgOp == 0 {
				return 0, nil, errors.New("unexpected continuation frame")
			}
			if len(payload)+len(frame) > maxWSMessageBytes {
				return 0, nil, errors.New("ws message too large")
			}
			payload = append(payload, frame...)
		default:
			msgOp = op
			payload = append(payload[:0], frame...)
		}
		if fin && msgOp != 0 {
			return msgOp, payload, nil
		}
	}
}

// DescribeWSErr 把底层网络错误归类为便于检索的断因标签
func DescribeWSErr(err error) string {
	if err == nil {
		return "nil"
	}
	var ne net.Error
	if errors.Is(err, io.EOF) {
		return "eof_without_close_frame"
	}
	if errors.Is(err, io.ErrUnexpectedEOF) {
		return "unexpected_eof_tcp_reset"
	}
	if errors.As(err, &ne) && ne.Timeout() {
		return "read_timeout_90s"
	}
	msg := strings.ToLower(err.Error())
	switch {
	case strings.Contains(msg, "connection reset by peer"):
		return "tcp_reset_by_peer"
	case strings.Contains(msg, "use of closed network connection") || errors.Is(err, net.ErrClosed):
		return "local_socket_closed"
	case strings.Contains(msg, "broken pipe"):
		return "broken_pipe"
	}
	if len(msg) > 80 {
		msg = msg[:80]
	}
	return "other: " + msg
}

func (c *wsConn) noteCloseInfo(info string) {
	c.closeMu.Lock()
	if c.closeInfo == "" {
		c.closeInfo = info
	}
	c.closeMu.Unlock()
}

func (c *wsConn) setServerCloseReason(reason string) {
	c.closeMu.Lock()
	if c.closeInfo == "" {
		c.closeInfo = "server_close: " + reason
	}
	c.closeMu.Unlock()
}

func (c *wsConn) closeInfoSnapshot() string {
	c.closeMu.Lock()
	defer c.closeMu.Unlock()
	if c.closeInfo == "" {
		return "unknown"
	}
	return c.closeInfo
}

func (c *wsConn) readFrame() (bool, byte, []byte, error) {
	_ = c.conn.SetReadDeadline(time.Now().Add(wsReadTimeout))
	var head [2]byte
	if _, err := io.ReadFull(c.br, head[:]); err != nil {
		return false, 0, nil, err
	}
	fin := head[0]&0x80 != 0
	op := head[0] & 0x0F
	masked := head[1]&0x80 != 0
	length := int(head[1] & 0x7F)
	switch length {
	case 126:
		var ext [2]byte
		if _, err := io.ReadFull(c.br, ext[:]); err != nil {
			return false, 0, nil, err
		}
		length = int(binary.BigEndian.Uint16(ext[:]))
	case 127:
		var ext [8]byte
		if _, err := io.ReadFull(c.br, ext[:]); err != nil {
			return false, 0, nil, err
		}
		v := binary.BigEndian.Uint64(ext[:])
		if v > maxWSMessageBytes {
			return false, 0, nil, errors.New("ws frame too large")
		}
		length = int(v)
	}
	if length < 0 || length > maxWSMessageBytes {
		return false, 0, nil, errors.New("ws frame too large")
	}
	var mask [4]byte
	if masked {
		if _, err := io.ReadFull(c.br, mask[:]); err != nil {
			return false, 0, nil, err
		}
	}
	payload := make([]byte, length)
	if _, err := io.ReadFull(c.br, payload); err != nil {
		return false, 0, nil, err
	}
	if masked {
		for i := 0; i < length; i++ {
			payload[i] ^= mask[i%4]
		}
	}
	return fin, op, payload, nil
}

func (c *wsConn) WriteText(s string) error { return c.writeFrame(wsOpText, []byte(s)) }

func (c *wsConn) WriteBinary(b []byte) error { return c.writeFrame(wsOpBinary, b) }

func (c *wsConn) writeFrame(op byte, payload []byte) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.closed {
		return io.ErrClosedPipe
	}
	var header [10]byte
	header[0] = 0x80 | op
	n := 2
	switch {
	case len(payload) <= 125:
		header[1] = byte(len(payload))
	case len(payload) <= 0xFFFF:
		header[1] = 126
		binary.BigEndian.PutUint16(header[2:4], uint16(len(payload)))
		n = 4
	default:
		header[1] = 127
		binary.BigEndian.PutUint64(header[2:10], uint64(len(payload)))
		n = 10
	}
	_ = c.conn.SetWriteDeadline(time.Now().Add(wsWriteTimeout))
	if _, err := c.conn.Write(header[:n]); err != nil {
		c.noteCloseInfo("write_err: " + DescribeWSErr(err))
		return err
	}
	if len(payload) > 0 {
		if _, err := c.conn.Write(payload); err != nil {
			c.noteCloseInfo("write_payload_err: " + DescribeWSErr(err))
			return err
		}
	}
	return nil
}

func (c *wsConn) Close() error {
	return c.CloseWithReason("server_close")
}

func (c *wsConn) CloseWithReason(reason string) error {
	c.setServerCloseReason(reason)
	c.mu.Lock()
	if c.closed {
		c.mu.Unlock()
		return nil
	}
	c.closed = true
	if c.conn != nil {
		_ = c.conn.SetWriteDeadline(time.Now().Add(time.Second))
		_, _ = c.conn.Write([]byte{0x88, 0x00})
	}
	c.mu.Unlock()
	return c.conn.Close()
}

func wsLogger() *slog.Logger {
	return slog.Default()
}
