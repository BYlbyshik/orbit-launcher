package main

import (
	"bytes"
	"context"
	"encoding/base64"
	"io"
	"net/http"
	"sync"
	"time"
)

// Native calls and chat have their own bounded, session-owned inbox. The web
// panel must neither consume these events nor obtain a local TURN credential.
const (
	nativeMax    = 64 * 1024
	nativeWindow = 16
	nativeParts  = (nativeMax + fragmentMax - 1) / fragmentMax
)

type nativeStatus struct {
	Session string
	Ready   bool
	Binding string
}

type nativeRequest struct {
	id     string
	data   []byte
	result chan int
}

type nativePort struct {
	ctx      context.Context
	stop     context.CancelFunc
	side     int
	binding  string // set once in the engine loop under e.mu
	inbox    chan []byte
	requests chan *nativeRequest
	stream   fragmentStream // owned by the ordered engine reader
	mu       sync.Mutex
	wait     map[string]*nativeRequest
	relay    *pairTURN
	packets  chan turnPacket
}

func newNative(ctx context.Context, side int) *nativePort {
	ctx, stop := context.WithCancel(ctx)
	return &nativePort{ctx: ctx, stop: stop, side: side, inbox: make(chan []byte, nativeWindow),
		requests: make(chan *nativeRequest, nativeWindow), wait: make(map[string]*nativeRequest), packets: make(chan turnPacket, 64)}
}

func (n *nativePort) close() {
	n.stop()
	n.stopRelay()
}

// Each endpoint contributes a new random challenge for every physical
// connection. No reusable device identifier, host session or TURN password
// is sent to the other endpoint.
func (n *nativePort) bind(secret, id, local, remote string) {
	if n.binding != "" || !validGroupID(remote) || remote == local {
		return
	}
	if n.side == 1 {
		local, remote = remote, local
	}
	n.binding = mac(secret, "native-binding/1/"+id+"/"+local+"/"+remote)
}

func (n *nativePort) receipt(id string, status int) {
	n.mu.Lock()
	defer n.mu.Unlock()
	if q := n.wait[id]; q != nil {
		delete(n.wait, id)
		q.result <- status
	}
}

func (n *nativePort) submit(ctx context.Context, b []byte) int {
	q := &nativeRequest{unique(12), b, make(chan int, 1)}
	n.mu.Lock()
	if len(n.wait) >= nativeWindow {
		n.mu.Unlock()
		return http.StatusTooManyRequests
	}
	n.wait[q.id] = q
	n.mu.Unlock()
	defer func() {
		n.mu.Lock()
		delete(n.wait, q.id)
		n.mu.Unlock()
	}()
	select {
	case n.requests <- q:
	default:
		return http.StatusTooManyRequests
	}
	timer := time.NewTimer(6 * time.Second)
	defer timer.Stop()
	select {
	case s := <-q.result:
		return s
	case <-n.ctx.Done():
		return http.StatusGone
	case <-ctx.Done():
		return http.StatusGone
	case <-timer.C:
		return http.StatusGatewayTimeout
	}
}

// Only direct-rtc and direct-stun sessions use this protocol. They carry
// ordered reliable SCTP, so all fragments of a request are contiguous. ACK
// means accepted into the opposite core's bounded inbox, not read by a user.
func (n *nativePort) transmit(q *nativeRequest, allow bool, send func(string, string, string) error) error {
	n.mu.Lock()
	valid := n.wait[q.id] == q
	n.mu.Unlock()
	if !valid {
		return nil
	}
	if !allow || n.ctx.Err() != nil {
		n.receipt(q.id, http.StatusTooManyRequests)
		return nil
	}
	count := (len(q.data) + fragmentMax - 1) / fragmentMax
	for i := 0; i < count; i++ {
		piece := q.data[i*fragmentMax : min(len(q.data), (i+1)*fragmentMax)]
		text := string([]byte{'A' + byte(i), 'A' + byte(count-1)}) + base64.RawStdEncoding.EncodeToString(piece)
		if err := send("native1", q.id, text); err != nil {
			return err
		}
	}
	return nil
}

func (n *nativePort) receive(p Packet, send func(string, string, string) error) error {
	if !validGroupID(p.ID) || len(p.Text) < 4 || len(p.Text) > 2+base64.RawStdEncoding.EncodedLen(fragmentMax) {
		return nil
	}
	i, count := int(p.Text[0])-'A', int(p.Text[1])-'A'+1
	if count < 1 || count > nativeParts || i < 0 || i >= count {
		return nil
	}
	f := &n.stream
	if i == 0 {
		*f = fragmentStream{id: p.ID, count: count}
	}
	if f.id != p.ID || f.next != i || f.count != count {
		return nil
	}
	piece, err := base64.RawStdEncoding.Strict().DecodeString(p.Text[2:])
	if err != nil || len(piece) == 0 || len(piece) > fragmentMax || (i+1 < count && len(piece) != fragmentMax) || len(f.data)+len(piece) > nativeMax {
		return nil
	}
	if count == 1 {
		f.data = piece
	} else {
		f.data = append(f.data, piece...)
	}
	f.next++
	if i+1 < count {
		return nil
	}
	data := f.data
	*f = fragmentStream{}
	select {
	case n.inbox <- data:
		return send("native-ack1", p.ID, "ok")
	default:
		return send("native-ack1", p.ID, "busy")
	}
}

func nativePath(path string) bool {
	return path == "native" || path == "native/inbox" || path == "native/turn"
}

func (e *Engine) nativeInfo() (s nativeStatus, n *nativePort) {
	e.mu.Lock()
	defer e.mu.Unlock()
	if e.ext != nil {
		n = e.ext.native
		s.Session = e.ext.Session
		if n != nil && n.binding != "" && n.ctx.Err() == nil && e.ext.ready() && groupCodeMatches(e) {
			s.Ready = true
			s.Binding = n.binding
		}
	}
	return
}

func (e *Engine) nativeHTTP(path string, w http.ResponseWriter, r *http.Request) {
	// In addition to the loopback host and unguessable origin path enforced
	// by panel.go, reject browser requests even from the panel's own origin.
	if r.Header.Get("Origin") != "" || r.Header.Get("Referer") != "" || r.Header.Get("Sec-Fetch-Site") != "" || r.Header.Get("Sec-Fetch-Mode") != "" {
		http.NotFound(w, r)
		return
	}
	s, n := e.nativeInfo()
	if path == "native" && r.Method == http.MethodGet {
		w.Header().Set("Content-Type", "application/json")
		w.Write(pack(s))
		return
	}
	if !s.Ready || r.Header.Get("X-Orbit-Session") != s.Session {
		w.WriteHeader(http.StatusGone)
		return
	}
	switch {
	case path == "native" && r.Method == http.MethodPost:
		if r.Header.Get("Content-Type") != "application/octet-stream" {
			w.WriteHeader(http.StatusUnsupportedMediaType)
			return
		}
		b, err := io.ReadAll(http.MaxBytesReader(w, r.Body, nativeMax))
		if err != nil || len(b) == 0 {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		if current, p := e.nativeInfo(); p != n || !current.Ready {
			w.WriteHeader(http.StatusGone)
			return
		}
		w.WriteHeader(n.submit(r.Context(), b))
	case path == "native/inbox" && r.Method == http.MethodGet:
		timer := time.NewTimer(12 * time.Second)
		defer timer.Stop()
		select {
		case b := <-n.inbox:
			if current, p := e.nativeInfo(); p != n || !current.Ready {
				w.WriteHeader(http.StatusGone)
				return
			}
			w.Header().Set("Content-Type", "application/octet-stream")
			w.Write(b)
		case <-timer.C:
			w.WriteHeader(http.StatusNoContent)
		case <-r.Context().Done():
			return
		case <-n.ctx.Done():
			w.WriteHeader(http.StatusGone)
		}
	case path == "native/turn" && r.Method == http.MethodPost:
		// Native clients send either an empty POST or {}. Consume both before
		// replying, including on short-lived Connection: close requests.
		body, err := io.ReadAll(http.MaxBytesReader(w, r.Body, 64))
		if err != nil || len(body) != 0 && !bytes.Equal(bytes.TrimSpace(body), []byte("{}")) {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		if current, p := e.nativeInfo(); p != n || !current.Ready {
			w.WriteHeader(http.StatusGone)
			return
		}
		cfg, err := n.turn()
		if err != nil {
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		w.Write(pack(cfg))
	default:
		w.WriteHeader(http.StatusMethodNotAllowed)
	}
}
