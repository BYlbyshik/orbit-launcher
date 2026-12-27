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

// Android uses the same service and consent state machine as desktop. JNI
// never exposes a listening HTTP endpoint or a directory selector to a WebView.
// The outer lock serializes profile selection, lifecycle and VpnService callbacks.
// The inner service lock also protects live updates from transport goroutines.
type mobileGroup struct {
	mu      sync.Mutex
	service *groupService
	fixed   map[string]string
	session string
	started bool
}

type mobileGroupState struct {
	groupView
	Session string
	Routes  []string
	MTU     int
}

func (m *mobileGroup) reset() {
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
	if !filepath.IsAbs(folder) || len(folder) > 4096 || len(raw) > 32768 {
		return ""
	}
	var req groupRequest
	if raw != "" && (open || json.Unmarshal([]byte(raw), &req) != nil) {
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
		// A descriptor from Android's VPN consent flow is mandatory. The
		// legacy implicit "allow" must not bypass the per-member choice.
		switch req.Action {
		case "start", "stop", "allow":
			g.issue = "Выберите доступ для участника и управляйте VPN через Android."
		default:
			if !g.action(req) && g.issue == "" {
				g.issue = "Проверьте код, срок приглашения и состояние соединения."
			}
		}
	}
	return string(pack(m.snapshot()))
}

// The ticket identifies the current profile and its exact verified peer set.
// Changing an alias or toggling the remote endpoint's own VPN does not change
// the local routes. A new connection to the same member has a different ticket.
func (m *mobileGroup) snapshot() mobileGroupState {
	g := m.service
	state := mobileGroupState{groupView: g.view(), Routes: []string{}, MTU: ipMTU}
	if state.Members == nil {
		state.Members = []groupMemberView{}
	}
	if state.Hints == nil {
		state.Hints = []groupIdentity{}
	}
	fixed := make(map[string]string)
	for _, peer := range state.Members {
		if peer.Linked && peer.Allowed && peer.Ticket != "" && g.peers[peer.Ticket].checks("", true) {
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
