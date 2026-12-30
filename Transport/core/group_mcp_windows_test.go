//go:build windows

package main

import (
	"encoding/base64"
	"encoding/json"
	"fmt"
	"strings"
	"testing"
	"time"
)

type mcpTestSnapshot struct {
	groupView
	MCPMessages, MCPSent []groupText
}

func mcpSnapshot(g *groupService) mcpTestSnapshot {
	g.mu.Lock()
	defer g.mu.Unlock()
	return mcpTestSnapshot{g.view(), append([]groupText{}, g.mcp.messages...), append([]groupText{}, g.mcp.sent...)}
}

func awaitMCPPair(t *testing.T, a, b *groupService, ab, ba *groupPeer, ready bool) {
	t.Helper()
	matches := func(g *groupService, p *groupPeer) bool {
		for _, member := range mcpSnapshot(g).Members {
			if member.ID == p.remote.ID && member.Ticket == p.id {
				return member.Linked && member.MCPReady == ready
			}
		}
		return false
	}
	eventually(t, "mutual MCP status", func() bool { return matches(a, ab) && matches(b, ba) })
}

func mcpPost(g *groupService, p *groupPeer, id, text string) bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	return g.action(groupRequest{Room: g.profile.Room, Action: "mcp-text", Peer: p.remote.ID, Ticket: p.id,
		Code: string(pack(map[string]string{"ID": id, "Text": text}))})
}

func TestOrbitMeshMCPOptIn(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	c, _ := newMockGroup(t, a, "C", 3)
	ab, ba := mockMeshPair(t, a, b)
	if mcpSnapshot(a).MCPEnabled || mcpPost(a, ab, unique(16), "off") {
		t.Fatal("not off by default")
	}
	for _, p := range []struct {
		g    *groupService
		peer *groupPeer
	}{{a, ab}, {b, ba}} {
		if !meshAction(p.g, "vpn-off", p.peer.remote.ID, p.peer.id) {
			t.Fatal("deny IP access")
		}
	}
	if !meshAction(a, "mcp-on", "", "") || mcpPost(a, ab, unique(16), "one-sided") {
		t.Fatal("one-sided send")
	}
	awaitMCPPair(t, a, b, ab, ba, false)
	if !meshAction(b, "mcp-on", "", "") {
		t.Fatal("enable B")
	}
	awaitMCPPair(t, a, b, ab, ba, true)
	if !meshAction(c, "mcp-on", "", "") {
		t.Fatal("enable C before connecting")
	}
	ac, ca := mockMeshPair(t, a, c)
	awaitMCPPair(t, a, c, ac, ca, true)
	a.mu.Lock()
	wrong := a.action(groupRequest{Room: a.profile.Room, Action: "mcp-text", Peer: ac.remote.ID, Ticket: ab.id, Code: string(pack(map[string]string{"ID": unique(16), "Text": "wrong"}))})
	a.mu.Unlock()
	id := unique(16)
	text := strings.Repeat("界", groupTextMax)
	if wrong || mcpPost(a, ab, "bad", "malformed") || mcpPost(a, ab, unique(16), text+"x") ||
		!mcpPost(a, ab, id, text) || mcpPost(a, ab, strings.ToUpper(id), "duplicate") {
		t.Fatal("send validation")
	}
	eventually(t, "first MCP delivery", func() bool { return len(mcpSnapshot(b).MCPMessages) == 1 })
	answer := unique(16)
	const inert = "{\"method\":\"mcp-off\",\"arguments\":{}}"
	if !mcpPost(b, ba, answer, inert) {
		t.Fatal("response not queued")
	}
	eventually(t, "response arrived", func() bool { return len(mcpSnapshot(a).MCPMessages) == 1 })
	av, bv, cv := mcpSnapshot(a), mcpSnapshot(b), mcpSnapshot(c)
	if !av.MCPEnabled || av.Active || bv.Active || len(av.Messages)+len(bv.Messages)+len(av.SentMessages)+len(bv.SentMessages)+len(cv.MCPEvents) != 0 ||
		len(av.MCPSent) != 1 || av.MCPSent[0] != (groupText{id, ab.remote.ID, ab.id, text}) ||
		bv.MCPMessages[0] != (groupText{id, ba.remote.ID, ba.id, text}) ||
		av.MCPMessages[0].Text != inert || len(av.MCPEvents) != 2 || !av.MCPEvents[0].Self || av.MCPEvents[1].Self || av.MCPEvents[1].Seq != av.MCPEvents[0].Seq+1 {
		t.Fatal("MCP leaked, executed or misordered")
	}
	var jsonEvents []map[string]any
	if json.Unmarshal(pack(av.MCPEvents), &jsonEvents) != nil || jsonEvents[0]["ID"] != id || jsonEvents[0]["Self"] != true || jsonEvents[1]["Text"] != inert {
		t.Fatal("flattened wire schema")
	}
	a.mu.Lock()
	leaked := a.device != nil || len(ab.media.chat) > 0 || len(ac.media.chat) > 0
	a.mu.Unlock()
	if leaked {
		t.Fatal("created IP interface or wrote to media")
	}
	checkMeshChat(t, a, b, ab, ba)
	if len(mcpSnapshot(b).MCPEvents) != 2 {
		t.Fatal("ordinary chat entered MCP")
	}
	var stopped int
	a.mu.Lock()
	a.mcp.stop = func() { stopped++ }
	a.mu.Unlock()
	if !meshAction(a, "mcp-off", "", "") || !meshAction(a, "mcp-off", "", "") || stopped != 1 {
		t.Fatal("disable hook")
	}
	awaitMCPPair(t, a, b, ab, ba, false)
	if off := mcpSnapshot(a); off.MCPEnabled || len(off.MCPEvents)+len(off.MCPMessages)+len(off.MCPSent) != 0 || mcpPost(b, ba, unique(16), "disabled") {
		t.Fatal("MCP remained enabled")
	}
	if !meshAction(a, "mcp-on", "", "") {
		t.Fatal("re-enable")
	}
	awaitMCPPair(t, a, b, ab, ba, true)
	if !mcpPost(b, ba, unique(16), "new session") {
		t.Fatal("stale capability")
	}
	eventually(t, "second session", func() bool { return len(mcpSnapshot(a).MCPMessages) == 1 })
	a.mu.Lock()
	a.mcp.stop = func() { stopped++ }
	a.mu.Unlock()
	if !meshAction(a, "disconnect", ab.remote.ID, ab.id) || !meshAction(b, "disconnect", ba.remote.ID, ba.id) || stopped != 1 || !mcpSnapshot(a).MCPEnabled {
		t.Fatal("temporary outage closed local account")
	}
	if mcpPost(a, ab, unique(16), "old ticket") {
		t.Fatal("retired route")
	}
	fresh, returning := mockMeshPair(t, a, b)
	awaitMCPPair(t, a, b, fresh, returning, true)
	if mcpPost(a, ab, unique(16), "stale") || !mcpPost(a, fresh, unique(16), "restored") {
		t.Fatal("reconnection scope")
	}
	if !meshAction(a, "revoke-member", fresh.remote.ID, fresh.id) {
		t.Fatal("revoke")
	}
	eventually(t, "self revoked", func() bool { s := mcpSnapshot(b); return s.Revoked && !s.MCPEnabled && len(s.MCPEvents) == 0 })
	if left := mcpSnapshot(a); !left.MCPEnabled || len(left.MCPEvents) != 0 || meshAction(b, "mcp-on", "", "") {
		t.Fatal("revocation retained inbox")
	}
	if !meshAction(a, "leave", "", "") || stopped != 2 || mcpSnapshot(a).MCPEnabled {
		t.Fatal("leave hook")
	}
}

func TestOrbitMeshMCPBounds(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	ab, ba := mockMeshPair(t, a, b)
	if !meshAction(a, "mcp-on", "", "") || !meshAction(b, "mcp-on", "", "") {
		t.Fatal("enable")
	}
	awaitMCPPair(t, a, b, ab, ba, true)
	for i := 0; i < groupTextBurst; i++ {
		if !mcpPost(a, ab, unique(16), "burst") {
			t.Fatal("burst lost")
		}
	}
	if mcpPost(a, ab, unique(16), "excess") {
		t.Fatal("unbounded send")
	}
	eventually(t, "bounded delivery", func() bool { return len(mcpSnapshot(b).MCPMessages) == groupTextBurst })
	checkMeshChat(t, a, b, ab, ba)
	b.mu.Lock()
	old := ba.other + "." + ba.token + "." + ba.mcp.remote + "." + ba.mcp.local + "."
	data := base64.RawStdEncoding.EncodeToString([]byte("test"))
	b.receiveMCP(ba, old+unique(16)+"."+data)
	count := len(b.mcp.events)
	b.mu.Unlock()
	if count != groupTextBurst {
		t.Fatal("unbounded receive")
	}
	meshAction(b, "mcp-off", "", "")
	awaitMCPPair(t, a, b, ab, ba, false)
	meshAction(b, "mcp-on", "", "")
	awaitMCPPair(t, a, b, ab, ba, true)
	b.mu.Lock()
	ba.mcp.received.deadline = time.Time{}
	b.receiveMCP(ba, old+unique(16)+"."+data)
	prefix := ba.other + "." + ba.token + "." + ba.mcp.remote + "." + ba.mcp.local + "."
	b.receiveMCP(ba, prefix+unique(16)+".***")
	b.receiveMCP(ba, unique(12)+prefix[24:]+unique(16)+"."+data)
	ba.engine.mu.Lock()
	ba.engine.view.Paused = true
	ba.engine.mu.Unlock()
	b.receiveMCP(ba, prefix+unique(16)+"."+data)
	ba.engine.mu.Lock()
	ba.engine.view.Paused = false
	ba.engine.mu.Unlock()
	rejected := len(b.mcp.events) == 0
	for i := 0; i < 80; i++ {
		ba.mcp.received.deadline = time.Time{}
		text := prefix + fmt.Sprintf("%032x", i) + "." + data
		b.receiveMCP(ba, text)
		b.receiveMCP(ba, text)
	}
	var stopped bool
	b.mcp.stop = func() { stopped = true }
	b.mu.Unlock()
	bv := mcpSnapshot(b)
	if !rejected || len(bv.MCPEvents) != 64 || len(bv.MCPMessages) != 32 || bv.MCPEvents[0].ID != fmt.Sprintf("%032x", 16) || bv.MCPMessages[0].ID != fmt.Sprintf("%032x", 48) {
		t.Fatal("invalid, duplicate or unbounded history")
	}
	b.close()
	if !stopped || mcpSnapshot(b).MCPEnabled || len(mcpSnapshot(b).MCPEvents) != 0 {
		t.Fatal("profile close")
	}
}

func TestOrbitMeshMCPHistoryWindows(t *testing.T) {
	var m groupMCP
	peer, ticket := unique(12), unique(12)
	sent := groupText{unique(16), peer, ticket, "out"}
	m.record(sent, true)
	for i := 0; i < 2*groupTextHistory; i++ {
		m.record(groupText{fmt.Sprintf("%032x", i), peer, ticket, "in"}, false)
	}
	if !m.seen(peer, sent.ID, true) || !m.seen(peer, fmt.Sprintf("%032x", 0), false) ||
		m.seen(peer, sent.ID, false) || m.seen(unique(12), sent.ID, true) {
		t.Fatal("duplicate detection must cover both history windows and respect sender scope")
	}
	m.forget(peer)
	if len(m.events)+len(m.sent)+len(m.messages) != 0 || m.seen(peer, sent.ID, true) {
		t.Fatal("forgotten member retained history")
	}
}
