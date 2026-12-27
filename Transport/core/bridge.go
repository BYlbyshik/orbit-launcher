package main

import (
	"context"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"time"
)

// Local API for a single Orbit panel. Structured extension messages never
// enter the chat, statistics or diagnostic logs. The session token is local.
const extensionMax = 48 * 1024
const fragmentMax = 5600
const pauseAt = 6 * time.Second
const abandonAt = 30 * time.Second

type extensionInfo struct {
	Session, Stun, Verify      string
	Capable, LocalOK, RemoteOK bool
}

func (x extensionInfo) ready() bool { return x.Capable && x.LocalOK && x.RemoteOK }

type extensionEvent struct {
	Lane string
	Data json.RawMessage
}
type extensionRequest struct {
	event  extensionEvent
	result chan error
}
type extensionPort struct {
	extensionInfo
	ctx     context.Context
	tx      chan extensionRequest
	rx      chan extensionEvent
	stream  fragmentStream
	signals networkSignals
	native  *nativePort
}
type fragmentStream struct {
	id          string
	lane        byte
	next, count int
	data        []byte
}

func newExtensions(ctx context.Context, uri string) *extensionPort {
	return &extensionPort{extensionInfo: extensionInfo{Session: unique(12), Stun: uri}, ctx: ctx, tx: make(chan extensionRequest, 16), rx: make(chan extensionEvent, 48)}
}
func validEvent(v extensionEvent) bool {
	if v.Lane == "network" {
		return validNetworkSignal(v.Data)
	}
	return (v.Lane == "call" || v.Lane == "file") && len(v.Data) > 1 && len(v.Data) <= extensionMax && v.Data[0] == '{' && json.Valid(v.Data)
}
func deliverFrames(v extensionEvent, send func(string, string, string) error) error {
	if !validEvent(v) {
		return fmt.Errorf("некорректное расширение")
	}
	id := unique(12)
	n := (len(v.Data) + fragmentMax - 1) / fragmentMax
	for i := 0; i < n; i++ {
		part := v.Data[i*fragmentMax : min(len(v.Data), (i+1)*fragmentMax)]
		text := fmt.Sprintf("%c%d%d", v.Lane[0], i, n) + base64.RawStdEncoding.EncodeToString(part)
		if err := send("x3", id, text); err != nil {
			return err
		}
	}
	return nil
}
func (f *fragmentStream) read(p Packet) (extensionEvent, bool) {
	var zero extensionEvent
	if len(p.ID) != 24 || len(p.Text) < 4 || len(p.Text) > 3+base64.RawStdEncoding.EncodedLen(fragmentMax) {
		return zero, false
	}
	lane := p.Text[0]
	i, n := int(p.Text[1])-'0', int(p.Text[2])-'0'
	if (lane != 'c' && lane != 'f' && lane != 'n') || n < 1 || n > 9 || i < 0 || i >= n {
		return zero, false
	}
	if i == 0 {
		*f = fragmentStream{id: p.ID, lane: lane, count: n}
	}
	if f.id != p.ID || f.lane != lane || f.next != i || f.count != n {
		return zero, false
	}
	b, err := base64.RawStdEncoding.Strict().DecodeString(p.Text[3:])
	if err != nil || len(b) == 0 || len(b) > fragmentMax || (i+1 < n && len(b) != fragmentMax) || len(f.data)+len(b) > extensionMax {
		return zero, false
	}
	f.data = append(f.data, b...)
	f.next++
	if i+1 < n {
		return zero, false
	}
	name := "file"
	if lane == 'c' {
		name = "call"
	} else if lane == 'n' {
		name = "network"
	}
	v := extensionEvent{Lane: name, Data: f.data}
	*f = fragmentStream{}
	return v, validEvent(v)
}
func (e *Engine) panelInfo() any {
	e.mu.Lock()
	var info *extensionInfo
	if e.ext != nil {
		tmp := e.ext.extensionInfo
		tmp.Verify = e.view.Verify
		info = &tmp
	}
	e.mu.Unlock()
	return struct {
		directDisplay
		Ext *extensionInfo
	}{e.directInfo(), info}
}
func (e *Engine) extHTTP(w http.ResponseWriter, r *http.Request) {
	e.mu.Lock()
	x := e.ext
	if x == nil || !e.view.Online || x.Session != r.Header.Get("X-Orbit-Session") {
		e.mu.Unlock()
		http.Error(w, "сеанс изменился", 409)
		return
	}
	ready, paused := x.ready(), e.view.Paused
	e.mu.Unlock()
	if r.Method == http.MethodGet {
		if !ready {
			http.Error(w, "ожидается сверка", 409)
			return
		}
		events := make([]extensionEvent, 0, 8)
		select {
		case v := <-x.rx:
			events = append(events, v)
		case <-r.Context().Done():
			return
		case <-x.ctx.Done():
			http.Error(w, "закрыто", 410)
			return
		case <-time.After(1500 * time.Millisecond):
		}
		for len(events) < 12 && len(x.rx) > 0 {
			select {
			case v := <-x.rx:
				events = append(events, v)
			default:
				goto done
			}
		}
	done:
		w.Header().Set("Content-Type", "application/json")
		w.Write(pack(events))
		return
	}
	if r.Method != "POST" || r.Header.Get("Content-Type") != "application/json" || paused {
		http.Error(w, "канал недоступен", 409)
		return
	}
	raw, err := io.ReadAll(http.MaxBytesReader(w, r.Body, extensionMax+1024))
	var event extensionEvent
	if err != nil || json.Unmarshal(raw, &event) != nil || !(validEvent(event) && ready || event.Lane == "confirm" || event.Lane == "retry" && ready || event.Lane == "forget") {
		http.Error(w, "проверьте код пары и размер", 400)
		return
	}
	if event.Lane == "network" {
		e.mu.Lock()
		allowed := e.ext == x && e.view.Online && x.ready() && !e.view.Paused &&
			len(x.tx) < cap(x.tx)/2 && x.signals.allowSend(time.Now())
		e.mu.Unlock()
		if !allowed {
			http.Error(w, "объявления временно недоступны", http.StatusTooManyRequests)
			return
		}
	}
	req := extensionRequest{event, make(chan error, 1)}
	select {
	case x.tx <- req:
	case <-x.ctx.Done():
		http.Error(w, "закрыто", 410)
		return
	default:
		http.Error(w, "очередь занята", 429)
		return
	}
	select {
	case err := <-req.result:
		if err != nil {
			http.Error(w, "команда недоступна", 409)
			return
		}
		w.WriteHeader(204)
	case <-x.ctx.Done():
		http.Error(w, "закрыто", 410)
	case <-r.Context().Done():
	}
}

type savedText struct{ peer, id, body string }

func (e *Engine) retainLocked(peer, id, body string) {
	if body == "" || peer == "" {
		return
	}
	for _, d := range e.saved {
		if d.peer == peer && d.id == id {
			return
		}
	}
	if len(e.saved) >= 16 {
		e.saved = e.saved[1:]
	}
	e.saved = append(e.saved, savedText{peer, id, body})
	e.countLocked(peer)
}
func (e *Engine) countLocked(peer string) {
	e.view.Held = 0
	for _, d := range e.saved {
		if d.peer == peer {
			e.view.Held++
		}
	}
}
func (e *Engine) removeHeldLocked(peer, id string) {
	keep := e.saved[:0]
	for _, d := range e.saved {
		if d.peer != peer || (id != "" && d.id != id) {
			keep = append(keep, d)
		}
	}
	clear(e.saved[len(keep):])
	e.saved = keep
	e.countLocked(peer)
}
func (e *Engine) retryHeld(peer string) error {
	e.mu.Lock()
	defer e.mu.Unlock()
	e.countLocked(peer)
	if e.out == nil || len(e.out)+e.view.Held > cap(e.out) {
		return fmt.Errorf("очередь занята")
	}
	for _, d := range e.saved {
		if d.peer == peer {
			e.out <- d.body
		}
	}
	e.removeHeldLocked(peer, "")
	return nil
}
