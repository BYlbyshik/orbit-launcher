package main

import (
	"context"
	"encoding/json"
	"io"
	"maps"
	"os"
	"path/filepath"
	"sync"
)

// Android uses the same service and consent state machine as desktop. Only
// a verified peer's media page can be served to a WebView. The directory
// and control API are always native.
// The outer lock serializes profile selection, lifecycle and VpnService callbacks.
// The inner service lock also protects live updates from transport goroutines.
type mobileGroup struct {
	mu          sync.Mutex
	service     *groupService
	media       *panel
	mediaTicket string
	fixed       map[string]string
	session     string
	started     bool
}

type mobileGroupState struct {
	groupView
	Session string
	Routes  []string
	MTU     int
	Port    *mobilePortState `json:",omitempty"`
}

type mobileRequest struct {
	groupRequest
	LocalPort, RemotePort int
}

func (m *mobileGroup) closePanel() {
	if m.media != nil {
		m.media.server.Close()
		m.media = nil
		m.mediaTicket = ""
	}
}

func (m *mobileGroup) openPeer(folder, ticket string) string {
	m.mu.Lock()
	defer m.mu.Unlock()
	g := m.service
	if g == nil || g.folder != folder {
		return ""
	}
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.mediaPeer(ticket) == nil {
		return ""
	}
	if m.media != nil {
		if m.mediaTicket == ticket {
			return m.media.url
		}
		if g.mediaPeer(m.mediaTicket) != nil {
			return ""
		}
		m.closePanel()
	}
	page, err := servePanel("", "", false, g, ticket)
	if err != nil {
		return ""
	}
	m.media = page
	m.mediaTicket = ticket
	return page.url
}

func (m *mobileGroup) closePeer(ticket string) {
	m.mu.Lock()
	defer m.mu.Unlock()
	if ticket == m.mediaTicket {
		m.closePanel()
	}
}

func (m *mobileGroup) peerEngine(ticket, session string) *Engine {
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.media == nil || m.service == nil || (ticket != "" && ticket != m.mediaTicket) {
		return nil
	}
	g := m.service
	g.mu.Lock()
	defer g.mu.Unlock()
	if p := g.mediaPeer(m.mediaTicket); p != nil && (session == "" || p.media.session == session) {
		return p.engine
	}
	return nil
}

func (m *mobileGroup) reset() {
	m.closePanel()
	if m.service != nil {
		m.service.close()
	}
	m.service = nil
	m.fixed = nil
	m.session = ""
	m.started = false
}

func (m *mobileGroup) close(folder string) {
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.service != nil && m.service.folder == folder {
		m.reset()
	}
}

func (m *mobileGroup) command(folder, raw string, open bool) string {
	if !filepath.IsAbs(folder) || len(folder) > 4096 || len(raw) > 65536 {
		return ""
	}
	var req mobileRequest
	if raw != "" && (open || json.Unmarshal([]byte(raw), &req) != nil || len(raw) > 32768 && req.Action != "avatar-send") {
		return ""
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.service == nil || m.service.folder != folder {
		if !open || os.MkdirAll(folder, 0700) != nil {
			return ""
		}
		m.reset()
		m.service = &groupService{folder: folder}
	}
	g := m.service
	g.mu.Lock()
	defer g.mu.Unlock()
	g.load()
	if raw != "" {
		// OS routes require a descriptor from Android's VPN consent flow.
		// The legacy implicit "allow" must not bypass the per-member choice.
		switch {
		case req.Action == "port-open" || req.Action == "port-close":
			g.portCommand(req)
		case req.Action == "start" || req.Action == "stop" ||
			req.Action == "allow" && (g.pending == nil || !g.pending.recovery):
			g.issue = "Выберите доступ для участника и управляйте VPN через Android."
		default:
			if !g.action(req.groupRequest) && g.issue == "" {
				g.issue = "Проверьте код, срок приглашения и состояние соединения."
			}
		}
	}
	state := m.snapshot()
	g.takeAvatar(&state.groupView, req.groupRequest)
	g.mcpAPIToken(&state.groupView, req.Action)
	state.Diagnostics = g.diagnostics.drain()
	return string(pack(state))
}

// The ticket identifies the current profile and its exact verified peer set.
// Changing an alias or toggling the remote endpoint's own VPN does not change
// the local routes. A new connection to the same member has a different ticket.
func (m *mobileGroup) snapshot() mobileGroupState {
	g := m.service
	if d := g.device; d != nil && d.port != nil {
		port := d.port.state
		if g.mobilePortPeer(port.Peer, port.Ticket) == nil {
			g.stopDevice()
		}
	}
	state := mobileGroupState{groupView: g.view(), Routes: []string{}, MTU: ipMTU}
	if state.Members == nil {
		state.Members = []groupMemberView{}
	}
	if state.Hints == nil {
		state.Hints = []groupHint{}
	}
	if d := g.device; d != nil && d.port != nil {
		// This adapter is private to the gateway. Invalidate any outstanding
		// Android VpnService consent ticket and never advertise OS routes.
		m.fixed, m.session, m.started = nil, "", false
		state.Active, state.Starting, state.Ready = false, false, false
		for i := range state.Members {
			state.Members[i].Active = false
		}
		port := d.port.state
		port.Connected = d.port.connected.Load()
		state.Port = &port
		return state
	}
	fixed := make(map[string]string)
	for _, peer := range state.Members {
		// Preserve an existing Android VPN descriptor while just one peer is
		// paused. Its IP lease has already been invalidated. Never add a
		// paused peer to a new descriptor or retain a changed permission.
		held := peer.Phase == "recovering" && m.started && m.fixed[peer.ID] == peer.Ticket
		if peer.Linked && peer.Allowed && peer.Ticket != "" && (held || g.peers[peer.Ticket].checks("", true)) {
			state.Routes = append(state.Routes, peer.Address)
			fixed[peer.ID] = peer.Ticket
		}
	}
	state.Ready = len(fixed) > 0
	if !maps.Equal(fixed, m.fixed) || (m.started && g.device == nil) {
		if g.device != nil {
			g.stopDevice()
			state.Starting, state.Active = false, false
			for i := range state.Members {
				state.Members[i].Active = false
			}
		}
		m.fixed = fixed
		m.started = false
		m.session = ""
	}
	if state.Ready && m.session == "" {
		m.session = unique(16)
	}
	state.Session = m.session
	return state
}

// Ownership passes to the lease on success. A stale Android consent result
// still consumes its descriptor and can never start a replacement network.
func (m *mobileGroup) startVPN(dev io.ReadWriteCloser, session string) bool {
	if dev == nil {
		return false
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	if g := m.service; g != nil && session != "" && session == m.session {
		g.mu.Lock()
		defer g.mu.Unlock()
		if state := m.snapshot(); state.Session == session && state.Ready &&
			g.startWithRoutes(func(context.Context, string, string) (io.ReadWriteCloser, error) { return dev, nil }, m.fixed) {
			m.started = true
			g.issue = ""
			return true
		}
	}
	dev.Close()
	return false
}

func (m *mobileGroup) stopVPN(session string) {
	m.mu.Lock()
	defer m.mu.Unlock()
	if g := m.service; g != nil && session != "" && session == m.session {
		g.mu.Lock()
		defer g.mu.Unlock()
		g.stopDevice()
		m.session = ""
		m.started = false
	}
}
