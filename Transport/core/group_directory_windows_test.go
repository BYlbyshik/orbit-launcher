//go:build windows

package main

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"testing"
	"time"
)

// Three real authenticated participants. No one opted into public hints.
// Merely receiving the roster must not alter Members, contact trust or VPN.
func TestGroupPrivateDirectory(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, c := authorityHost(t, t.TempDir()), authorityHost(t, t.TempDir())
	authorityPair(t, a, b, "offer", "", "Private-B")
	authorityPair(t, a, c, "offer", "", "Private-C")
	ida, idb, idc := authorityView(a).Self, authorityView(b).Self, authorityView(c).Self
	row := func(g *groupService) directoryEntry {
		v := authorityView(g)
		if !v.DirectoryReady || len(v.Directory) != 1 {
			return directoryEntry{}
		}
		return v.Directory[0]
	}
	eventually(t, "two distinct private entries", func() bool { return row(b).CanRequest && row(c).CanRequest })
	for _, pair := range []struct {
		g            *groupService
		other, alias string
	}{{b, idc, "Private-C"}, {c, idb, "Private-B"}} {
		v := authorityView(pair.g)
		e := row(pair.g)
		if !e.Online || !validGroupID(e.Handle) || e.Ticket != authorityMember(pair.g, ida).Ticket || e.Name != "" ||
			bytes.Contains(pack(v.Directory), []byte(pair.other)) || bytes.Contains(pack(v.Directory), []byte(pair.alias)) ||
			len(v.Members) != 1 || len(v.Hints) != 0 || v.Ready || v.Share || v.Pending != nil {
			t.Fatal("unapproved peer is visible or trusted")
		}
	}
	req := func(action string, e directoryEntry) groupRequest {
		return groupRequest{Action: "directory-" + action, Ticket: e.Ticket, Peer: e.Handle, Session: e.Run}
	}
	reject := func(g *groupService, r groupRequest) {
		g.mu.Lock()
		defer g.mu.Unlock()
		r.Room = g.profile.Room
		if g.action(r) {
			t.Fatal("unexpected success", r.Action)
		}
	}
	bad := req("request", row(b))
	bad.Ticket = unique(12)
	reject(b, bad)
	authorityAct(t, b, req("request", row(b)))
	eventually(t, "anonymous request", func() bool { return row(c).Incoming && row(b).Outgoing })
	incoming := row(c)
	if incoming.Name != "" || incoming.Run == "" || authorityView(c).Pending != nil {
		t.Fatal("premature reveal")
	}
	bad = req("accept", incoming)
	bad.Session = unique(12)
	reject(c, bad)
	reject(b, req("accept", row(b)))
	authorityAct(t, c, req("decline", incoming))
	eventually(t, "request declined", func() bool { return !row(b).Outgoing && !row(c).Incoming })
	reject(c, req("accept", incoming))
	authorityAct(t, c, req("request", row(c)))
	eventually(t, "fresh reverse request", func() bool { return row(b).Incoming && row(c).Outgoing })
	authorityAct(t, b, req("accept", row(b)))
	var left, right *groupPending
	eventually(t, "manual verification required", func() bool {
		left, right = authorityView(b).Pending, authorityView(c).Pending
		return left != nil && right != nil && left.Stage == "verify" && right.Stage == "verify" && left.Capable && right.Capable
	})
	if left.Verify == "" || left.Verify != right.Verify || left.Local || right.Local || len(authorityView(b).Members) != 1 || len(authorityView(c).Members) != 1 {
		t.Fatal("verification bypassed")
	}
	for _, g := range []*groupService{b, c} {
		p := authorityView(g).Pending
		authorityAct(t, g, groupRequest{Action: "confirm", Ticket: p.Ticket, Session: p.Session})
	}
	eventually(t, "both choose access", func() bool {
		l, r := authorityView(b).Pending, authorityView(c).Pending
		return l != nil && r != nil && l.Stage == "allow" && r.Stage == "allow"
	})
	for _, g := range []*groupService{b, c} {
		p := authorityView(g).Pending
		authorityAct(t, g, groupRequest{Action: "allow-chat", Ticket: p.Ticket, Session: p.Session})
	}
	eventually(t, "authorized new edge", func() bool { return authorityMember(b, idc).Linked && authorityMember(c, idb).Linked })
	if authorityMember(b, idc).Allowed || authorityMember(c, idb).Allowed || authorityView(b).Share || authorityView(c).Share ||
		len(authorityView(b).Directory) != 0 || len(authorityView(c).Directory) != 0 {
		t.Fatal("implicit IP route, global visibility or duplicate")
	}
	a.close()
	eventually(t, "founder offline", func() bool { return !authorityView(b).DirectoryReady && !authorityView(c).DirectoryReady })
	if !authorityMember(b, idc).Linked || !authorityMember(c, idb).Linked {
		t.Fatal("relay dependency")
	}
}

func TestGroupDirectoryOfflineRevoked(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, c := authorityHost(t, t.TempDir()), authorityHost(t, t.TempDir())
	authorityPair(t, a, b, "offer", "", "B")
	authorityPair(t, a, c, "offer", "", "C")
	id := authorityView(c).Self
	eventually(t, "online", func() bool { v := authorityView(b); return len(v.Directory) == 1 && v.Directory[0].Online })
	authorityAct(t, a, groupRequest{Action: "disconnect", Peer: id, Ticket: authorityMember(a, id).Ticket})
	eventually(t, "offline entry retained", func() bool {
		v := authorityView(b)
		return len(v.Directory) == 1 && !v.Directory[0].Online && !v.Directory[0].CanRequest && v.Directory[0].Name == ""
	})
	authorityAct(t, a, groupRequest{Action: "revoke-member", Peer: id})
	eventually(t, "revoked entry removed", func() bool { v := authorityView(b); return v.DirectoryReady && len(v.Directory) == 0 })
}

// Populate the largest possible room without opening additional network
// sessions. Every grant is genuine, but no other member published a name.
func TestGroupDirectoryPaging(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	mockMeshPair(t, a, b)
	eventually(t, "first snapshot", func() bool { return authorityView(b).DirectoryReady })
	func() {
		a.mu.Lock()
		defer a.mu.Unlock()
		profile := a.profile
		auth := *profile.Auth
		profile.Auth = &auth
		for slot := byte(3); slot <= groupMax; slot++ {
			pub, _, err := ed25519.GenerateKey(nil)
			if err != nil {
				t.Fatal(err)
			}
			id := groupIdentity{ID: unique(12), Alias: "Unlisted", Slot: slot}
			auth.Grants = append(auth.Grants, *profile.issueGrant(a.key, id, pub))
		}
		if !a.save(profile) {
			t.Fatal("save room")
		}
		a.directoryChanged()
	}()
	eventually(t, "whole snapshot", func() bool {
		v := authorityView(b)
		if len(v.Directory) == 0 {
			return false
		}
		if len(v.Directory) != groupMax-2 || len(v.Members) != 1 || !v.DirectoryReady {
			t.Fatal("partial or corrupt roster", len(v.Directory))
		}
		seen := map[string]bool{}
		for _, r := range v.Directory {
			if r.Name != "" || r.CanRequest || r.Online || !validGroupID(r.Handle) || seen[r.Handle] {
				t.Fatal("invalid private entry")
			}
			seen[r.Handle] = true
		}
		return true
	})
}

// A full control queue is transient. Retry from ordinary view updates,
// without a timer or another goroutine for each inactive peer.
func TestGroupDirectoryBusyQueue(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	p, _ := mockMeshPair(t, a, b)
	eventually(t, "first snapshot", func() bool { return authorityView(b).DirectoryReady })
	// A separate link, without a reader, makes queue saturation deterministic.
	a.mu.Lock()
	defer a.mu.Unlock()
	q := &groupPeer{id: unique(12), remote: p.remote, token: unique(12), other: unique(12), hello: true, mine: true, theirs: true, admitted: true,
		pipe: &groupPipe{ctx: context.Background()}, link: &ipLink{commands: make(chan string, 1)}}
	q.directory.ready = true
	q.directory.dirty = true
	q.link.commands <- "busy"
	a.directoryPage(q)
	if !q.directory.dirty || q.directory.sending {
		t.Fatal("dropped snapshot")
	}
	<-q.link.commands
	a.peers[q.id] = q
	defer delete(a.peers, q.id)
	a.directoryView(&groupView{})
	if !q.directory.sending || len(q.link.commands) != 1 {
		t.Fatal("missing snapshot retry")
	}
	q.directory.sentAt = time.Time{}
	<-q.link.commands
	a.directoryView(&groupView{})
	if !q.directory.sending || len(q.link.commands) != 1 || q.directory.sentAt.IsZero() {
		t.Fatal("stale snapshot stalled")
	}
	q.directoryReply("next")
	if q.directory.reply != "next" {
		t.Fatal("lost busy acknowledgement")
	}
	<-q.link.commands
	q.directoryReply(q.directory.reply)
	if q.directory.reply != "" || len(q.link.commands) != 1 {
		t.Fatal("acknowledgement never sent")
	}
}

// Interrupted traffic retires an active lease immediately, while keeping
// the authenticated peer and its ticket. Regrant only after local consent,
// a valid live link and a matching verification code.
func TestGroupTrafficPause(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	p, _ := mockMeshPair(t, a, b)
	for _, g := range []*groupService{a, b} {
		authorityAct(t, g, groupRequest{Action: "start"})
	}
	a.mu.Lock()
	id, ticket, link := p.remote.ID, p.id, p.link
	a.mu.Unlock()
	eventually(t, "active VPN route", func() bool { return authorityMember(a, id).Active })
	lease := func() *portIP {
		a.mu.Lock()
		defer a.mu.Unlock()
		if p.pipe == nil {
			return nil
		}
		return p.pipe.lease
	}
	first := lease()
	if first == nil || first.ctx.Err() != nil {
		t.Fatal("missing initial lease")
	}
	link.pauseTraffic(true)
	row := authorityMember(a, id)
	if row.Phase != "recovering" || !row.Linked || row.Active || row.Ticket != ticket || first.ctx.Err() == nil || lease() != nil {
		t.Fatal("pause did not retire only the current route")
	}
	// A delayed peer "up" must not reopen a lease while paused.
	a.mu.Lock()
	a.route(p, true)
	a.mu.Unlock()
	if lease() != nil {
		t.Fatal("route enabled before recovery")
	}
	link.pauseTraffic(false)
	row = authorityMember(a, id)
	second := lease()
	if !row.Active || row.Phase != "linked" || row.Ticket != ticket || second == nil || second == first || second.ctx.Err() != nil || first.ctx.Err() == nil {
		t.Fatal("did not recover with a fresh lease")
	}
	link.pauseTraffic(true)
	authorityAct(t, a, groupRequest{Action: "vpn-off", Peer: id, Ticket: ticket})
	link.pauseTraffic(false)
	row = authorityMember(a, id)
	if !row.Linked || row.Active || row.Allowed || lease() != nil || second.ctx.Err() == nil {
		t.Fatal("recovery restored withdrawn VPN consent")
	}
	link.pauseTraffic(true)
	p.engine.mu.Lock()
	p.engine.view.Verify = "ABCD EFGH PQRS"
	p.engine.mu.Unlock()
	link.pauseTraffic(false)
	if lease() != nil || authorityMember(a, id).Linked {
		t.Fatal("mismatched session recovered")
	}
}
