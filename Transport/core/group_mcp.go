package main

import (
	"encoding/base64"
	"encoding/json"
	"slices"
	"strings"
	"time"
)

// Only verified OG3 peers can exchange these inert text records. No RPC,
// executable command, API token or listener address is part of this wire.
const groupMCPWireMax = groupTextWireMax + 2*(24+1)

type mcpEvent struct {
	groupText
	Self bool
	Seq  uint64
}

// All MCP state lives in memory under g.mu, separate from ordinary chat.
type groupMCP struct {
	enabled        bool
	messages, sent []groupText
	events         []mcpEvent
	seq            uint64
	stop           func() // Must not wait for a request holding or acquiring g.mu.
}

type peerMCP struct {
	local, remote  string
	confirmed      bool
	retrying       bool
	sent, received groupTextWindow
}

func (g *groupService) enableMCP() bool {
	if g.closed || g.broken || g.joining || g.profile.Room == "" || g.profile.Auth == nil || g.profile.revoked() {
		g.issue = "Сначала войдите в подтверждённую сеть Orbit."
		return false
	}
	if !g.mcp.enabled {
		g.mcp.enabled = true
		for _, p := range g.peers {
			if p.connected() {
				g.openMCPPeer(p)
			}
		}
	}
	return true
}

func (g *groupService) disableMCP(announce bool) {
	stop := g.mcp.stop
	g.mcp = groupMCP{seq: g.mcp.seq}
	if stop != nil {
		stop()
	}
	for _, p := range g.peers {
		if p.mcp.local == "" {
			continue
		}
		p.mcp.local, p.mcp.confirmed = "", false
		if announce && p.connected() {
			g.advertiseMCP(p)
		}
	}
}

func (g *groupService) openMCPPeer(p *groupPeer) {
	p.mcp.local, p.mcp.confirmed = unique(12), false
	g.advertiseMCP(p)
}

// Capability notices ride the existing ordered, pair-bound control stream.
// Empty means off. An enabled party echoes the other party's fresh generation,
// so packets queued before a toggle cannot enter a subsequently enabled inbox.
func (g *groupService) advertiseMCP(p *groupPeer) {
	if p.mcp.retrying || g.closed || !p.connected() {
		return
	}
	binding := p.mcp.local
	if binding != "" && p.mcp.remote != "" {
		binding += "." + p.mcp.remote
	}
	if len(p.link.commands) < cap(p.link.commands)-2 && p.enqueue(groupNotice{Kind: "mcp1", Binding: binding}) {
		return
	}
	// Coalesce a busy peer's pending changes. Never block revocation and
	// never close a user's ordinary chat just because the queue was full.
	pipe := p.pipe
	p.mcp.retrying = true
	time.AfterFunc(250*time.Millisecond, func() {
		g.mu.Lock()
		defer g.mu.Unlock()
		if p.pipe == pipe && g.peers[p.id] == p && !g.closed {
			p.mcp.retrying = false
			g.advertiseMCP(p)
		}
	})
}

func (g *groupService) mcpNotice(p *groupPeer, binding string) {
	if binding == "" {
		p.mcp.remote, p.mcp.confirmed = "", false
		return
	}
	remote, echo, paired := strings.Cut(binding, ".")
	if !validGroupID(remote) || paired && !validGroupID(echo) || !p.checks("", true) {
		return
	}
	changed := p.mcp.remote != remote
	p.mcp.remote = remote
	if changed {
		p.mcp.confirmed = false
	}
	if g.mcp.enabled && p.mcp.local != "" {
		if echo == p.mcp.local {
			p.mcp.confirmed = true
		}
		if changed {
			g.advertiseMCP(p)
		}
	}
}

func (g *groupService) mcpPeer(p *groupPeer) bool {
	return g.mcp.enabled && !g.closed && !g.broken && p.connected() && g.peers[p.id] == p &&
		p.mcp.local != "" && p.mcp.remote != "" && g.profile.approved(p.remote.ID) && p.checks("", true)
}

func (g *groupService) mcpReady(p *groupPeer) bool {
	return p != nil && p.mcp.confirmed && g.mcpPeer(p)
}

func (m *groupMCP) seen(peer, id string, self bool) bool {
	// A burst in the opposite direction may evict a line from the mixed
	// timeline while it remains in a directional inbox across a reconnect.
	rows := m.messages
	if self {
		rows = m.sent
	}
	for _, line := range rows {
		if line.Peer == peer && strings.EqualFold(line.ID, id) {
			return true
		}
	}
	for _, e := range m.events {
		if e.Self == self && e.Peer == peer && strings.EqualFold(e.ID, id) {
			return true
		}
	}
	return false
}

func (m *groupMCP) record(line groupText, self bool) {
	rows := &m.messages
	if self {
		rows = &m.sent
	}
	if len(*rows) == groupTextHistory {
		*rows = slices.Delete(*rows, 0, 1)
	}
	*rows = append(*rows, line)
	if len(m.events) == 2*groupTextHistory {
		m.events = slices.Delete(m.events, 0, 1)
	}
	m.seq++
	m.events = append(m.events, mcpEvent{line, self, m.seq})
}

func (m *groupMCP) forget(peer string) {
	m.messages = omitGroupTexts(m.messages, peer)
	m.sent = omitGroupTexts(m.sent, peer)
	m.events = slices.DeleteFunc(m.events, func(e mcpEvent) bool { return e.Peer == peer })
}

func (g *groupService) sendMCP(r groupRequest) bool {
	p := g.peers[r.Ticket]
	if !g.mcpReady(p) || p.remote.ID != r.Peer || r.Room != g.profile.Room {
		g.issue = "Канал MCP с этим участником недоступен."
		return false
	}
	var line struct{ ID, Text string }
	if len(r.Code) > 8192 || json.Unmarshal([]byte(r.Code), &line) != nil || !readableGroupText(line.ID, line.Text) {
		g.issue = "Введите текст до 1000 символов."
		return false
	}
	now := time.Now()
	if !p.mcp.sent.accepts(line.ID, now) || g.mcp.seen(r.Peer, line.ID, true) {
		g.issue = "Сообщение MCP повторяется или отправлено слишком быстро."
		return false
	}
	body := "g1:m" + p.token + "." + p.other + "." + p.mcp.local + "." + p.mcp.remote + "." +
		line.ID + "." + base64.RawStdEncoding.EncodeToString([]byte(line.Text))
	l := p.link
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.group == p.pipe && p.pipe.ctx.Err() == nil && len(l.commands) < cap(l.commands)-4 {
		select {
		case l.commands <- body:
			p.mcp.sent.record(line.ID, now)
			g.mcp.record(groupText{line.ID, p.remote.ID, p.id, line.Text}, true)
			return true
		default:
		}
	}
	g.issue = "Канал занят. Повторите отправку чуть позже."
	return false
}

func (g *groupService) receiveMCP(p *groupPeer, frame string) {
	// Data and control have independent queues. A valid frame that echoes
	// both generations may arrive before the corresponding control echo.
	if !g.mcpPeer(p) || len(frame) > groupMCPWireMax-4 {
		return
	}
	payload, ok := p.unwrap(frame)
	if !ok {
		return
	}
	payload, ok = strings.CutPrefix(payload, p.mcp.remote+"."+p.mcp.local+".")
	if !ok || len(payload) <= 33 || payload[32] != '.' {
		return
	}
	id := payload[:32]
	now := time.Now()
	if !p.mcp.received.accepts(id, now) || g.mcp.seen(p.remote.ID, id, false) {
		return
	}
	data, err := base64.RawStdEncoding.Strict().DecodeString(payload[33:])
	text := string(data)
	if err != nil || !readableGroupText(id, text) {
		return
	}
	p.mcp.received.record(id, now)
	g.mcp.record(groupText{id, p.remote.ID, p.id, text}, false)
}
