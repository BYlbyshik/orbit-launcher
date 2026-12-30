package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"strconv"
	"time"
)

// A confirmed group edge owns an independent Engine. The embedded panel
// borrows that exact session and can neither start nor replace a pair.
type peerMedia struct {
	session, self, other string
	chat                 []Message
	revision             uint64
	inbox                peerInbox
}

// g.mu protects this mapping for the entire lifetime of the edge. Never
// retarget an outstanding picker or WebView request to a replacement.
func (m *peerMedia) start(p *groupPeer) {
	// Older clients expose only the native group text channel. Advertising a
	// media panel for them would result in calls nobody can answer.
	if !p.bridgeCapable {
		return
	}
	e := p.engine
	e.mu.Lock()
	defer e.mu.Unlock()
	if !groupCodeMatches(e) || !e.ext.ready() || e.lan != p.link {
		return
	}
	p.link.mu.Lock()
	defer p.link.mu.Unlock()
	if p.link.group != p.pipe || p.pipe.ctx.Err() != nil {
		return
	}
	m.session = e.ext.Session
	m.self = e.view.Device
	m.other = p.remote.ID
	m.inbox.notify = make(chan struct{}, 1)
	p.pipe.media = &m.inbox
	if e.ext.native != nil {
		context.AfterFunc(p.pipe.ctx, e.ext.native.close)
	}
}

func (m *peerMedia) status(p *groupPeer, row *groupMemberView) {
	if m.session == "" || !p.checks("", true) {
		return
	}
	row.MediaReady = true
	row.IncomingCall, row.IncomingFile = m.inbox.pending(time.Now())
	row.IncomingFile = row.IncomingFile || p.engine.bulkInfo().Phase == "incoming"
}

func (g *groupService) mediaPeer(ticket string) *groupPeer {
	if g.closed || !validGroupID(ticket) {
		return nil
	}
	p := g.peers[ticket]
	if !p.connected() || p.id != ticket || p.media.session == "" || !g.profile.knownMember(p.remote.ID) {
		return nil
	}
	e := p.engine
	e.mu.Lock()
	ok := e.view.Online && e.ext != nil && e.ext.Session == p.media.session && e.ext.Verify != "" &&
		e.ext.Verify == e.view.Verify && e.ext.ready() && e.lan == p.link
	e.mu.Unlock()
	if !ok {
		return nil
	}
	return p
}

func (g *groupService) picker(session string) *Engine {
	if !validGroupID(session) {
		return nil
	}
	g.mu.Lock()
	defer g.mu.Unlock()
	for ticket, p := range g.peers {
		if p.media.session == session && g.mediaPeer(ticket) == p {
			return p.engine
		}
	}
	return nil
}

// Group chat stays on the existing g1:t channel for compatibility. Only
// receipts authenticated by the same edge promote a line to delivered.
func (m *peerMedia) record(id, body string, mine bool) {
	from, state := m.other, "принято"
	if mine {
		from, state = m.self, "без ACK"
	}
	if len(m.chat) == 64 {
		copy(m.chat, m.chat[1:])
		m.chat = m.chat[:63]
	}
	m.chat = append(m.chat, Message{ID: id, Time: time.Now().Format("15:04:05"), Body: body, From: from, State: state})
	m.revision++
}

func (m *peerMedia) pendingText(id, body string) bool {
	for i := len(m.chat) - 1; i >= 0; i-- {
		line := &m.chat[i]
		if line.ID == id && line.From == m.self && line.State == "без ACK" {
			return line.Body == body
		}
	}
	return false
}

func (m *peerMedia) ack(id string) {
	if len(id) != 32 {
		return
	}
	for i := len(m.chat) - 1; i >= 0; i-- {
		line := &m.chat[i]
		if line.ID == id && line.From == m.self && line.State == "без ACK" {
			line.State = "✓"
			m.revision++
			return
		}
	}
}

// A snapshot is scoped to one live, approved edge. A queued send, an inbound
// message or an acknowledgment for an unknown ID cannot produce a receipt.
func (m *peerMedia) textReceipts() []string {
	var ids []string
	for _, line := range m.chat {
		if line.From == m.self && line.State == "✓" {
			ids = append(ids, line.ID)
		}
	}
	if len(ids) > groupTextHistory {
		ids = ids[len(ids)-groupTextHistory:]
	}
	return ids
}

func (g *groupService) panelSend(p *groupPeer, body []byte) bool {
	var req struct{ Action, Message string }
	if json.Unmarshal(body, &req) != nil || req.Action != "send" {
		return false
	}
	id := unique(16)
	code := pack(struct{ ID, Text string }{id, req.Message})
	prior := g.issue
	accepted := g.sendText(groupRequest{Peer: p.remote.ID, Ticket: p.id, Code: string(code)})
	g.issue = prior
	if !accepted {
		return false
	}
	if len(g.sentMessages) == groupTextHistory {
		copy(g.sentMessages, g.sentMessages[1:])
		g.sentMessages = g.sentMessages[:groupTextHistory-1]
	}
	g.sentMessages = append(g.sentMessages, groupText{id, p.remote.ID, p.id, req.Message})
	return true
}

func (m *peerMedia) snapshot(e *Engine, known string) []byte {
	e.mu.Lock()
	defer e.mu.Unlock()
	view := e.view
	view.Rows = nil
	view.Logs = nil
	view.Chat = nil
	revision := strconv.FormatUint(m.revision, 10)
	if revision != known {
		view.Chat = m.chat
	}
	return pack(struct {
		View
		ChatRevision string
		GroupPeer    bool
		Bulk         BulkState
	}{view, revision, true, e.bulkSnapshotLocked()})
}

func (m *peerMedia) exchange(e *Engine) []byte {
	e.mu.Lock()
	defer e.mu.Unlock()
	if e.ext == nil || e.ext.Session != m.session {
		return []byte("{}")
	}
	return pack(struct{ Ext extensionInfo }{e.ext.extensionInfo})
}

func (g *groupService) serveMedia(ticket, path string, page []byte, w http.ResponseWriter, r *http.Request) {
	if nativePath(path) {
		g.mu.Lock()
		p := g.mediaPeer(ticket)
		g.mu.Unlock()
		if p == nil {
			http.NotFound(w, r)
			return
		}
		p.engine.nativeHTTP(path, w, r)
		return
	}
	session := r.Header.Get("X-Orbit-Session")
	var body []byte
	if r.Method == http.MethodPost {
		if r.Header.Get("Content-Type") != "application/json" || (path != "extensions" && path != "bulk" && path != "command") {
			http.NotFound(w, r)
			return
		}
		limit := int64(16384)
		if path == "extensions" {
			limit = extensionMax + 1024
		}
		var err error
		body, err = io.ReadAll(http.MaxBytesReader(w, r.Body, limit))
		if err != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
	} else if r.Method != http.MethodGet {
		w.WriteHeader(http.StatusMethodNotAllowed)
		return
	}
	g.mu.Lock()
	p := g.mediaPeer(ticket)
	if p == nil || ((r.Method == http.MethodPost || path == "extensions") && session != p.media.session) {
		g.mu.Unlock()
		http.NotFound(w, r)
		return
	}
	media, e, ctx := &p.media, p.engine, p.pipe.ctx
	if r.Method == http.MethodGet {
		var content []byte
		w.Header().Set("Content-Type", "application/json")
		switch path {
		case "":
			w.Header().Set("Content-Type", "text/html; charset=utf-8")
			content = page
		case "state":
			content = media.snapshot(e, r.Header.Get("X-Orbit-Chat"))
		case "exchange":
			content = media.exchange(e)
		case "network":
			content = pack(NetworkState{Session: media.session})
		case "licenses":
			w.Header().Set("Content-Type", "text/plain; charset=utf-8")
			content, _ = panelFiles.ReadFile("THIRD_PARTY.txt")
		case "extensions":
			g.mu.Unlock()
			events := media.inbox.poll(r.Context(), ctx)
			if events == nil || ctx.Err() != nil {
				w.WriteHeader(http.StatusGone)
				return
			}
			w.Write(pack(events))
			return
		default:
			g.mu.Unlock()
			http.NotFound(w, r)
			return
		}
		g.mu.Unlock()
		if ctx.Err() != nil {
			w.WriteHeader(http.StatusGone)
			return
		}
		w.Write(content)
		return
	}
	var ok bool
	switch path {
	case "command":
		ok = g.panelSend(p, body)
	case "bulk":
		var req struct {
			Action, ID string
			Limit      int
		}
		ok = json.Unmarshal(body, &req) == nil && e.bulkCommand(session, req.Action, req.ID, req.Limit)
	case "extensions":
		g.mu.Unlock()
		var event extensionEvent
		if json.Unmarshal(body, &event) != nil || (event.Lane != "call" && event.Lane != "file") || !validEvent(event) || ctx.Err() != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		// Delegate framing and current-session checks to the ordinary call engine.
		r.Body = io.NopCloser(bytes.NewReader(body))
		e.extHTTP(w, r)
		return
	}
	g.mu.Unlock()
	if !ok {
		w.WriteHeader(http.StatusConflict)
		return
	}
	w.WriteHeader(http.StatusNoContent)
}
