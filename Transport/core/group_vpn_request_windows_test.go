//go:build windows

package main

import (
	"testing"
	"time"
)

func TestGroupVPNConsent(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	ab, ba := mockMeshPair(t, a, b)
	view := func(g *groupService, p *groupPeer) vpnRequestView {
		g.mu.Lock()
		defer g.mu.Unlock()
		return p.vpnRequestsView()
	}
	decide := func(ticket, nonce, what string) bool {
		b.mu.Lock()
		defer b.mu.Unlock()
		return b.action(groupRequest{Action: what, Room: b.profile.Room, Peer: ba.remote.ID, Ticket: ticket, Session: nonce})
	}
	if !meshAction(a, "vpn-off", ab.remote.ID, ab.id) || !meshAction(b, "vpn-off", ba.remote.ID, ba.id) {
		t.Fatal("disable")
	}
	eventually(t, "capability", func() bool { return view(a, ab).CanRequestVPN && view(b, ba).CanRequestVPN })
	req := func() string {
		if !meshAction(a, "vpn-request", ab.remote.ID, ab.id) {
			t.Fatal("request")
		}
		eventually(t, "incoming VPN request", func() bool { return view(b, ba).VPNRequest != "" })
		return view(b, ba).VPNRequest
	}
	next := func() {
		a.mu.Lock()
		ab.sentAt = time.Now().Add(-40 * time.Second)
		a.mu.Unlock()
		b.mu.Lock()
		ba.receivedAt = time.Now().Add(-40 * time.Second)
		b.mu.Unlock()
	}
	first := req()
	if meshAction(a, "vpn-request", ab.remote.ID, ab.id) || decide(unique(12), first, "vpn-accept") || decide(ba.id, unique(12), "vpn-accept") || !meshRoute(b, ba, false, false) {
		t.Fatal("duplicate or stale request accepted")
	}
	if !decide(ba.id, first, "vpn-decline") {
		t.Fatal("decline")
	}
	eventually(t, "declined", func() bool { return view(a, ab).VPNReply == "declined" })
	if meshAction(a, "vpn-request", ab.remote.ID, ab.id) {
		t.Fatal("no rate limit")
	}
	next()
	second := req()
	b.mu.Lock()
	ba.receivedAt = time.Now().Add(-2 * vpnRequestTTL)
	b.mu.Unlock()
	a.mu.Lock()
	ab.sentAt = time.Now().Add(-2 * vpnRequestTTL)
	a.mu.Unlock()
	if view(a, ab).VPNReply != "expired" || decide(ba.id, second, "vpn-accept") {
		t.Fatal("expired")
	}
	third := req()
	if decide(ba.id, first, "vpn-accept") || !decide(ba.id, third, "vpn-accept") || decide(ba.id, third, "vpn-accept") {
		t.Fatal("one-shot consent")
	}
	eventually(t, "reply", func() bool { return view(a, ab).VPNReply == "accepted" })
	if !meshRoute(a, ab, false, false) || !meshRoute(b, ba, true, false) {
		t.Fatal("consent changed wrong peer or activated VPN")
	}
	checkMeshChat(t, a, b, ab, ba)
}
