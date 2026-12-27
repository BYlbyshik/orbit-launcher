//go:build windows

package main

import (
	"bytes"
	"encoding/base64"
	"testing"
	"time"
)

func meshAction(g *groupService, action, peer, ticket string) bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	return g.action(groupRequest{Action: action, Room: g.profile.Room, Peer: peer, Ticket: ticket})
}

func meshRoute(g *groupService, p *groupPeer, allowed, routed bool) bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	for _, row := range g.view().Members {
		if row.ID == p.remote.ID {
			return row.Linked && row.Ticket == p.id && row.Allowed == allowed && row.Active == routed &&
				p.routed == routed && (p.pipe.lease != nil) == routed
		}
	}
	return false
}

func checkMeshChat(t *testing.T, a, b *groupService, ab, ba *groupPeer) {
	t.Helper()
	id := unique(16)
	const text = "Привет без VPN"
	code := string(pack(map[string]string{"ID": id, "Text": text}))
	a.mu.Lock()
	ok := a.action(groupRequest{Action: "text", Room: a.profile.Room, Peer: ab.remote.ID, Ticket: ab.id, Code: code})
	a.mu.Unlock()
	if !ok {
		t.Fatal("chat command rejected while VPN was off")
	}
	eventually(t, "chat delivery while VPN is off", func() bool {
		b.mu.Lock()
		defer b.mu.Unlock()
		for _, m := range b.messages {
			if m == (groupText{id, ba.remote.ID, ba.id, text}) {
				return true
			}
		}
		return false
	})
}

func meshPacket(subnet, from, to byte) []byte {
	b := make([]byte, 20)
	b[0], b[3], b[8], b[9] = 0x45, 20, 64, 1
	copy(b[12:], []byte{10, groupOctet, subnet, from, 10, groupOctet, subnet, to})
	return b
}

func TestOrbitMeshPermissionScope(t *testing.T) {
	a, da := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	c, dc := newMockGroup(t, a, "C", 3)
	ab, ba := mockMeshPair(t, a, b)
	ac, ca := mockMeshPair(t, a, c)
	for _, g := range []*groupService{a, b, c} {
		if !meshAction(g, "start", "", "") {
			t.Fatal("cannot start mock adapter")
		}
	}
	eventually(t, "two active routes", func() bool {
		return meshRoute(a, ab, true, true) && meshRoute(b, ba, true, true) &&
			meshRoute(a, ac, true, true) && meshRoute(c, ca, true, true)
	})
	for _, action := range []string{"vpn-off", "vpn-on", "forget", "disconnect"} {
		for _, ticket := range []string{"", ac.id, unique(12)} {
			if meshAction(a, action, ab.remote.ID, ticket) {
				t.Fatal("action accepted another ticket", action)
			}
		}
	}
	a.mu.Lock()
	old := ab.pipe.lease
	subnet := a.profile.Subnet
	a.mu.Unlock()
	queued := frameIP{owner: old}
	waiting := deviceWrite{lease: old.ctx}
	if !ab.link.valid(queued) || !waiting.valid() || !meshAction(a, "vpn-off", ab.remote.ID, ab.id) {
		t.Fatal("revoke connected member")
	}
	eventually(t, "revocation propagated to one peer only", func() bool {
		return meshRoute(a, ab, false, false) && meshRoute(b, ba, true, false) &&
			meshRoute(a, ac, true, true) && meshRoute(c, ca, true, true)
	})
	a.mu.Lock()
	tx, rx := ab.tx, ab.rx
	a.notice(ab, groupNotice{Kind: "up", From: ab.other, To: ab.token})
	a.sendIP(meshPacket(subnet, 1, 2))
	a.receiveIP(ab, ab.other+"."+ab.token+"."+base64.RawStdEncoding.EncodeToString(meshPacket(subnet, 2, 1)))
	blocked := !ab.routed && ab.tx == tx && ab.rx == rx && a.view().Ready
	a.mu.Unlock()
	if !blocked || ab.link.valid(queued) || waiting.valid() {
		t.Fatal("stale IP packet or remote up bypassed local permission")
	}
	checkMeshChat(t, a, b, ab, ba)
	checkMeshChat(t, b, a, ba, ab)
	// Another member's route continues to pass real frames through the fake adapter.
	packet := meshPacket(subnet, 1, 3)
	da.read <- packet
	deadline := time.After(2 * time.Second)
received:
	for {
		select {
		case frame := <-dc.written:
			if bytes.Equal(frame, packet) {
				break received
			}
		case <-deadline:
			t.Fatal("revocation interrupted the other route")
		}
	}
	if !meshAction(a, "vpn-on", ab.remote.ID, ab.id) {
		t.Fatal("restore just one edge")
	}
	eventually(t, "re-enabled route", func() bool {
		return meshRoute(a, ab, true, true) && meshRoute(b, ba, true, true)
	})
	if ab.link.valid(queued) || waiting.valid() {
		t.Fatal("re-enable released a packet from the previous grant")
	}
	if !meshAction(a, "stop", "", "") || !meshRoute(a, ab, true, false) {
		t.Fatal("adapter shutdown closed the chat")
	}
	checkMeshChat(t, a, b, ab, ba)
}

func TestOrbitMeshPermissionPersistence(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	ab, ba := mockMeshPair(t, a, b)
	peer := ab.remote.ID
	if !meshAction(a, "vpn-off", peer, ab.id) || meshAction(a, "start", "", "") ||
		!meshAction(b, "start", "", "") {
		t.Fatal("a blocked peer enabled the local adapter")
	}
	eventually(t, "up does not enable VPN", func() bool {
		a.mu.Lock()
		defer a.mu.Unlock()
		return ab.up && !ab.routed && !a.view().Ready && a.device == nil
	})
	checkMeshChat(t, a, b, ab, ba)
	if !meshAction(a, "disconnect", peer, ab.id) || !meshAction(b, "disconnect", ba.remote.ID, ba.id) {
		t.Fatal("disconnect")
	}
	if meshAction(a, "vpn-on", peer, ab.id) || meshAction(a, "forget", peer, ab.id) ||
		meshAction(a, "forget", unique(12), "") || meshAction(a, "vpn-on", a.profile.Self.ID, "") {
		t.Fatal("stale ticket or unknown member updated offline profile")
	}
	if !meshAction(a, "vpn-on", peer, "") || !meshAction(a, "vpn-off", peer, "") {
		t.Fatal("offline member permissions")
	}
	a.close()
	restarted := &groupService{folder: a.folder, open: a.open}
	t.Cleanup(restarted.close)
	restarted.load()
	if restarted.broken || !restarted.profile.knownMember(peer) || restarted.profile.vpnAllowed(peer) {
		t.Fatal("permission changed after restarting")
	}
	for _, invalid := range [][]string{{peer, peer}, {unique(12)}, {restarted.profile.Self.ID}} {
		profile := restarted.profile
		profile.NoVPN = invalid
		if profile.valid() {
			t.Fatal("invalid permission list accepted")
		}
	}
	ab2, ba2 := mockMeshPair(t, restarted, b)
	if !meshRoute(restarted, ab2, false, false) || meshAction(restarted, "vpn-on", peer, ab.id) ||
		meshAction(restarted, "start", "", "") {
		t.Fatal("reconnect reset the saved block")
	}
	checkMeshChat(t, b, restarted, ba2, ab2)
	if !meshAction(restarted, "forget", peer, ab2.id) || !meshAction(b, "disconnect", ba2.remote.ID, ba2.id) {
		t.Fatal("forget member")
	}
	restarted.mu.Lock()
	cleared := len(restarted.profile.NoVPN) == 0 && len(restarted.profile.Members) == 0 &&
		len(restarted.messages) == 0 && restarted.device == nil
	restarted.mu.Unlock()
	if !cleared || meshAction(restarted, "vpn-on", peer, "") {
		t.Fatal("forgotten member retained permission or messages")
	}
	// Explicit fresh consent on both sides is required to add this member back.
	ab3, ba3 := mockMeshPair(t, restarted, b)
	if !meshRoute(restarted, ab3, true, false) || meshAction(restarted, "vpn-off", peer, ab2.id) ||
		!meshAction(restarted, "start", "", "") {
		t.Fatal("fresh pair could not grant its own permission")
	}
	eventually(t, "route after new consent and local startup", func() bool {
		return meshRoute(restarted, ab3, true, true) && meshRoute(b, ba3, true, true)
	})
}
