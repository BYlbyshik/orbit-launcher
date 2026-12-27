//go:build windows

package main

import (
	"bytes"
	"crypto/ed25519"
	"encoding/base64"
	"encoding/json"
	"os"
	"path/filepath"
	"testing"
)

func authorityHost(t *testing.T, folder string) *groupService {
	t.Helper()
	g := &groupService{folder: folder}
	g.load()
	if g.broken {
		t.Fatal(g.issue)
	}
	t.Cleanup(g.close)
	return g
}
func authorityView(g *groupService) groupView {
	g.mu.Lock()
	defer g.mu.Unlock()
	return g.view()
}
func authorityAct(t *testing.T, g *groupService, r groupRequest) {
	t.Helper()
	g.mu.Lock()
	defer g.mu.Unlock()
	r.Room = g.profile.Room
	if !g.action(r) {
		t.Fatal(r.Action, g.issue)
	}
}
func authorityMember(g *groupService, id string) groupMemberView {
	for _, m := range authorityView(g).Members {
		if m.ID == id {
			return m
		}
	}
	return groupMemberView{}
}

// No matching by name, address or slot. This exercises the same two manual
// decisions and authenticated ICE handshakes as two actual Windows hosts.
func authorityPair(t *testing.T, left, right *groupService, action, peer, name string) {
	t.Helper()
	await := func(g *groupService, stage string) *groupPending {
		var item *groupPending
		eventually(t, action+" "+stage, func() bool {
			x, y := authorityView(left), authorityView(right)
			if x.Pending == nil && x.Error != "" {
				t.Fatal("left", x.Error)
			}
			if stage != "offer" && y.Pending == nil && y.Error != "" && y.Error != groupRenew {
				t.Fatal("right", y.Error)
			}
			item = x.Pending
			if g == right {
				item = y.Pending
			}
			return item != nil && item.Stage == stage && (stage != "verify" || item.Capable)
		})
		return item
	}
	authorityAct(t, left, groupRequest{Action: action, Peer: peer})
	offer := await(left, "offer")
	authorityAct(t, right, groupRequest{Action: "answer", Code: offer.Code, Alias: name})
	answer := await(right, "answer")
	authorityAct(t, left, groupRequest{Action: "finish", Ticket: offer.Ticket, Code: answer.Code})
	x, y := await(left, "verify"), await(right, "verify")
	if x.Verify != y.Verify || x.Verify == "" {
		t.Fatal("fingerprint mismatch")
	}
	for _, g := range []*groupService{left, right} {
		v := await(g, "verify")
		authorityAct(t, g, groupRequest{Action: "confirm", Ticket: v.Ticket, Session: v.Session})
	}
	for _, g := range []*groupService{left, right} {
		v := await(g, "allow")
		authorityAct(t, g, groupRequest{Action: "allow", Ticket: v.Ticket, Session: v.Session})
	}
	eventually(t, "member credentials", func() bool {
		a, b := authorityView(left), authorityView(right)
		if a.Pending == nil && a.Error != "" || b.Pending == nil && b.Error != "" {
			t.Fatal(a.Error, b.Error)
		}
		l, r := authorityMember(left, b.Self), authorityMember(right, a.Self)
		return a.Managed && b.Managed && l.MediaReady && r.MediaReady && l.Approved && r.Approved
	})
}

func TestGroupAuthorityMigration(t *testing.T) {
	room := unique(12)
	owner, member := groupIdentity{unique(12), "Original", 1, true}, groupIdentity{unique(12), "Member", 2, false}
	legacy := func(self, other groupIdentity) *groupService {
		folder := t.TempDir()
		p := groupProfile{Room: room, Name: "Old", Founder: owner.ID, Subnet: 11, Self: self, Members: []groupIdentity{other}, NoVPN: []string{other.ID}}
		if err := os.WriteFile(filepath.Join(folder, "mesh.json"), pack(p), 0600); err != nil {
			t.Fatal(err)
		}
		return authorityHost(t, folder)
	}
	a, b := legacy(owner, member), legacy(member, owner)
	x, y := authorityView(a), authorityView(b)
	if !x.Managed || !x.Founder || !x.CanInvite || x.OwnerID != owner.ID || x.Members[0].Approved ||
		y.Managed || y.Founder || y.CanInvite || !y.NeedsApproval || y.OwnerID != owner.ID {
		t.Fatal("legacy privileges")
	}
	if meshAction(b, "offer-member", "", "") || meshAction(b, "offer", "", "") {
		t.Fatal("legacy member issued an invitation")
	}
	authorityPair(t, b, a, "offer", owner.ID, "")
	before := authorityView(b)
	if before.NeedsApproval || before.Self != member.ID || before.Address != y.Address || before.Alias != y.Alias ||
		before.Members[0].Allowed || !authorityMember(a, member.ID).CanRevoke {
		t.Fatal("migration lost identity or permission")
	}
	a.close()
	b.close()
	copyA, copyB := authorityHost(t, a.folder), authorityHost(t, b.folder)
	if !authorityView(copyA).CanInvite || authorityView(copyB).CanInvite || authorityView(copyB).NeedsApproval ||
		!bytes.Equal(copyA.public(), a.public()) || !bytes.Equal(copyB.public(), b.public()) {
		t.Fatal("keys changed")
	}
	path := filepath.Join(a.folder, "mesh.json")
	raw, err := os.ReadFile(path)
	if err != nil || bytes.Contains(raw, []byte(base64.StdEncoding.EncodeToString(a.key.Seed()))) {
		t.Fatal("unencrypted key")
	}
	var old groupProfile
	if json.Unmarshal(raw, &old) == nil && old.valid() {
		t.Fatal("older client can overwrite the protected profile")
	}
	var store groupStore
	if json.Unmarshal(raw, &store) != nil {
		t.Fatal("profile")
	}
	store.Profile.Auth.Secret[0] ^= 1
	damaged := pack(store)
	if os.WriteFile(path, damaged, 0600) != nil {
		t.Fatal("test setup")
	}
	bad := &groupService{folder: a.folder}
	bad.load()
	if !bad.broken || meshAction(bad, "leave", "", "") {
		t.Fatal("identity reset after DPAPI failure")
	}
	after, _ := os.ReadFile(path)
	if !bytes.Equal(damaged, after) {
		t.Fatal("failed profile was overwritten")
	}
}

func TestGroupAuthorityForgottenReconnect(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b := authorityHost(t, t.TempDir())
	authorityPair(t, a, b, "offer", "", "B")
	owner, member := authorityView(a).Self, authorityView(b).Self
	if authorityMember(a, member).Allowed || authorityMember(b, owner).Allowed {
		t.Fatal("plain allow granted VPN")
	}
	authorityAct(t, a, groupRequest{Action: "vpn-on", Peer: member, Ticket: authorityMember(a, member).Ticket})
	authorityAct(t, a, groupRequest{Action: "disconnect", Peer: member, Ticket: authorityMember(a, member).Ticket})
	eventually(t, "disconnected", func() bool { return !authorityMember(b, owner).Linked })
	authorityPair(t, a, b, "offer", member, "")
	if !authorityMember(a, member).Allowed || authorityMember(b, owner).Allowed {
		t.Fatal("plain allow changed existing VPN choice")
	}
	authorityAct(t, a, groupRequest{Action: "forget", Peer: member, Ticket: authorityMember(a, member).Ticket})
	eventually(t, "forgotten", func() bool { return !authorityMember(b, owner).Linked })
	if len(authorityView(a).Forgotten) != 1 {
		t.Fatal("missing forgotten member")
	}
	authorityPair(t, a, b, "offer", member, "")
	if authorityMember(a, member).Allowed || len(authorityView(a).Forgotten) != 0 {
		t.Fatal("restored forgotten VPN permission")
	}
	b.close()
	eventually(t, "member offline", func() bool { return !authorityMember(a, member).Linked })
	authorityAct(t, a, groupRequest{Action: "revoke-member", Peer: member})
	offline := authorityHost(t, b.folder)
	if authorityView(offline).Revoked {
		t.Fatal("unexpected online contact")
	}
	a.mu.Lock()
	card := a.card("ORB3.test")
	a.mu.Unlock()
	if offline.action(groupRequest{Action: "answer", Room: offline.profile.Room, Code: card}) || !authorityView(offline).Revoked {
		t.Fatal("offline member did not apply signed update")
	}
	if !authorityView(authorityHost(t, b.folder)).Revoked {
		t.Fatal("offline revocation did not persist")
	}
}

func TestGroupAuthorityRevocation(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, c := authorityHost(t, t.TempDir()), authorityHost(t, t.TempDir())
	authorityPair(t, a, b, "offer", "", "B")
	authorityPair(t, a, c, "offer", "", "C")
	idA, idB, idC := authorityView(a).Self, authorityView(b).Self, authorityView(c).Self
	if meshAction(b, "offer", "", "") || meshAction(b, "revoke-member", idA, authorityMember(b, idA).Ticket) ||
		meshAction(a, "revoke-member", idC, authorityMember(a, idB).Ticket) {
		t.Fatal("invalid privilege or stale ticket")
	}
	authorityAct(t, a, groupRequest{Action: "disconnect", Peer: idB, Ticket: authorityMember(a, idB).Ticket})
	eventually(t, "B offline from A", func() bool { return !authorityMember(b, idA).Linked })
	// Sharing is off. There is no hint for B or C and no live link from B to A.
	authorityPair(t, b, c, "offer-member", "", "")
	b.mu.Lock()
	stale := groupCard{Room: b.profile.Room, Founder: idA, Name: b.profile.Name, Subnet: b.profile.Subnet,
		Sender: b.profile.Self, Code: "ORB3.test", MembersOnly: true}
	b.signCard(&stale)
	b.mu.Unlock()
	c.mu.Lock()
	if !c.verifyCard(stale, true) {
		t.Fatal("valid signed code")
	}
	forged := stale
	forged.Sender.ID = idA
	if c.verifyCard(forged, true) {
		t.Fatal("name substitution")
	}
	badPermit := *stale.Permit
	badPermit.Key = c.public()
	forged = stale
	forged.Permit = &badPermit
	forged.Signature = nil
	forged.Signature = ed25519.Sign(b.key, b.profile.domain("card", forged))
	if c.verifyCard(forged, true) {
		t.Fatal("grant substitution")
	}
	forgedEpochs := groupEpochs{Values: make([]byte, 2*groupMax)}
	forgedEpochs.Values[3] = 1
	forgedEpochs.Signature = ed25519.Sign(c.key, c.profile.domain("epochs", forgedEpochs.Values))
	if c.mergeEpochs(forgedEpochs) {
		t.Fatal("non-owner issued revocation")
	}
	c.mu.Unlock()
	// Forget is local. The owner can still remove a member after forgetting.
	authorityAct(t, a, groupRequest{Action: "forget", Peer: idB})
	if v := authorityView(a); len(v.Forgotten) != 1 || !v.Forgotten[0].CanRevoke || v.Forgotten[0].ID != idB {
		t.Fatal("lost authority after local forget")
	}
	keep := authorityMember(c, idA).Ticket
	authorityAct(t, a, groupRequest{Action: "revoke-member", Peer: idB})
	eventually(t, "A to C to B revocation", func() bool {
		return authorityMember(c, idB).ID == "" && authorityView(b).Revoked
	})
	if !authorityMember(c, idA).Linked || authorityMember(c, idA).Ticket != keep {
		t.Fatal("unrelated connection interrupted")
	}
	if meshAction(b, "offer-member", "", "") || meshAction(b, "offer", idA, "") {
		t.Fatal("revoked member still issuing codes")
	}
	c.close()
	b.close()
	reboot, retired := authorityHost(t, c.folder), authorityHost(t, b.folder)
	if !authorityView(retired).Revoked || reboot.verifyCard(stale, true) {
		t.Fatal("accepted retired certificate after restart")
	}
	if !reboot.mergeEpochs(groupEpochs{}) || reboot.verifyCard(stale, true) {
		t.Fatal("replayed earlier snapshot")
	}
	// The old IP can be reused without reactivating its retired certificate.
	eventually(t, "C disconnected", func() bool { return !authorityMember(a, idC).Linked })
	d := authorityHost(t, t.TempDir())
	authorityPair(t, a, d, "offer", "", "D")
	if d.profile.Self.Slot != stale.Sender.Slot || d.profile.Auth.Mine.Epoch == stale.Permit.Epoch {
		t.Fatal("slot reuse without new generation")
	}
	a.close()
	eventually(t, "owner off", func() bool { return !authorityMember(d, idA).Linked })
	authorityPair(t, reboot, d, "offer-member", "", "")
	if reboot.verifyCard(stale, true) {
		t.Fatal("old certificate valid after slot reuse")
	}
}
