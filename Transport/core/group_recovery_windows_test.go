//go:build windows

package main

import "testing"

func recoveryStage(t *testing.T, g *groupService, stage string, others ...*groupService) *groupPending {
	t.Helper()
	var p *groupPending
	eventually(t, "recovery "+stage, func() bool {
		for _, other := range others {
			authorityView(other) // service polls drive the verified channel binding
		}
		v := authorityView(g)
		p = v.Pending
		if p == nil || !p.Recovery {
			t.Fatal("lost recovery ticket", stage, v.Error)
		}
		return p.Stage == stage && (stage != "verify" || p.Capable)
	})
	return p
}

func recoverPair(t *testing.T, left, right *groupService, cancel bool) {
	t.Helper()
	a, b := authorityView(left), authorityView(right)
	ab, ba := authorityMember(left, b.Self), authorityMember(right, a.Self)
	unchanged := func() {
		t.Helper()
		if authorityMember(left, b.Self).Ticket != ab.Ticket || authorityMember(right, a.Self).Ticket != ba.Ticket {
			t.Fatal("existing connection interrupted before bilateral consent")
		}
	}
	authorityAct(t, left, groupRequest{Action: "recover", Peer: b.Self, Ticket: ab.Ticket})
	offer := recoveryStage(t, left, "offer")
	authorityAct(t, right, groupRequest{Action: "recover", Peer: a.Self, Ticket: ba.Ticket, Code: offer.Code})
	answer := recoveryStage(t, right, "answer")
	if offer.Peer != b.Self || answer.Peer != a.Self || offer.Allowed != ab.Allowed || answer.Allowed != ba.Allowed {
		t.Fatal("wrong recovery participants or grants")
	}
	unchanged()
	if cancel {
		left.mu.Lock()
		out := left.member(b.Self)
		left.mu.Unlock()
		right.mu.Lock()
		in := right.member(a.Self)
		right.mu.Unlock()
		checkMeshChat(t, left, right, out, in)
		authorityAct(t, left, groupRequest{Action: "cancel", Ticket: offer.Ticket})
		authorityAct(t, right, groupRequest{Action: "cancel", Ticket: answer.Ticket})
		unchanged()
		return
	}
	authorityAct(t, left, groupRequest{Action: "finish", Ticket: offer.Ticket, Code: answer.Code})
	x, y := recoveryStage(t, left, "verify"), recoveryStage(t, right, "verify")
	if x.Verify == "" || x.Verify != y.Verify {
		t.Fatal("fingerprint mismatch")
	}
	authorityAct(t, left, groupRequest{Action: "confirm", Ticket: x.Ticket, Session: x.Session})
	authorityAct(t, right, groupRequest{Action: "confirm", Ticket: y.Ticket, Session: y.Session})
	x, y = recoveryStage(t, left, "allow", right), recoveryStage(t, right, "allow", left)
	// A recovery is never permission to add a VPN grant or replace the
	// current local policy. Exercise Android's RPC check on one side too.
	mobile := mobileGroup{service: right}
	post := func(action string) string {
		cmd := groupRequest{Room: b.Room, Action: action, Ticket: y.Ticket, Session: y.Session}
		return mobileState(t, mobile.command(right.folder, string(pack(cmd)), false)).Error
	}
	if post("allow-vpn") == "" || post("allow-chat") == "" {
		t.Fatal("Android allowed VPN choices during recovery")
	}
	authorityAct(t, left, groupRequest{Action: "allow", Ticket: x.Ticket, Session: x.Session})
	unchanged()
	if err := post("allow"); err != "" {
		t.Fatal("mobile recovery", err)
	}
	eventually(t, "replacement direct connection", func() bool {
		l, r := authorityMember(left, b.Self), authorityMember(right, a.Self)
		return l.MediaReady && r.MediaReady && l.Ticket == x.Ticket && r.Ticket == y.Ticket &&
			l.Allowed == ab.Allowed && r.Allowed == ba.Allowed && l.Address == ab.Address && r.Address == ba.Address
	})
	if authorityView(left).Room != a.Room || authorityView(right).Room != b.Room ||
		authorityView(left).Self != a.Self || authorityView(right).Self != b.Self {
		t.Fatal("replaced a profile")
	}
}

func TestGroupRecovery(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, c := authorityHost(t, t.TempDir()), authorityHost(t, t.TempDir())
	authorityPair(t, a, b, "offer", "", "B")
	authorityPair(t, a, c, "offer", "", "B") // duplicate names are not identities
	member, other := authorityView(b).Self, authorityView(c).Self
	ab, ac := authorityMember(a, member), authorityMember(a, other)
	authorityAct(t, a, groupRequest{Action: "vpn-on", Peer: member, Ticket: ab.Ticket})
	if meshAction(a, "recover", member, "") || meshAction(a, "recover", member, ac.Ticket) ||
		meshAction(b, "recover", other, "") || meshAction(a, "recover", "", "") {
		t.Fatal("missing or wrong ticket, or unknown participant accepted")
	}
	authorityAct(t, a, groupRequest{Action: "recover", Peer: member, Ticket: ab.Ticket})
	offer := recoveryStage(t, a, "offer")
	owner := authorityView(a).Self
	otherTicket := authorityMember(c, owner).Ticket
	c.mu.Lock()
	accepted := c.action(groupRequest{Action: "recover", Room: c.profile.Room, Peer: owner, Ticket: otherTicket, Code: offer.Code})
	c.mu.Unlock()
	if accepted || authorityView(c).Pending != nil || authorityMember(c, owner).Ticket != otherTicket {
		t.Fatal("targeted offer reached a different device with the same name")
	}
	authorityAct(t, a, groupRequest{Action: "cancel", Ticket: offer.Ticket})
	recoverPair(t, a, b, true)
	recoverPair(t, a, b, false)
	if meshAction(a, "recover", member, ab.Ticket) || authorityMember(a, other).Ticket != ac.Ticket {
		t.Fatal("stale click or unrelated member affected")
	}
	if !meshAction(a, "disconnect", member, authorityMember(a, member).Ticket) {
		t.Fatal("disconnect")
	}
	eventually(t, "offline", func() bool { return !authorityMember(b, owner).Linked })
	recoverPair(t, b, a, false)
	if !meshAction(a, "forget", member, authorityMember(a, member).Ticket) || meshAction(a, "recover", member, "") {
		t.Fatal("forgotten relationship must be verified anew")
	}
}

func TestGroupRecoveryRevocation(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b := authorityHost(t, t.TempDir())
	authorityPair(t, a, b, "offer", "", "B")
	member := authorityView(b).Self
	ab := authorityMember(a, member)
	authorityAct(t, a, groupRequest{Action: "recover", Peer: member, Ticket: ab.Ticket})
	recoveryStage(t, a, "offer")
	authorityAct(t, a, groupRequest{Action: "revoke-member", Peer: member, Ticket: ab.Ticket})
	if authorityView(a).Pending != nil || meshAction(a, "recover", member, "") {
		t.Fatal("revocation left a usable recovery request")
	}
}
