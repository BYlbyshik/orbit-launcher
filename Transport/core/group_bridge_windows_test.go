//go:build windows

package main

import (
	"bytes"
	"context"
	"io"
	"testing"
)

// Three real authenticated links. Only the IP adapters are test doubles.
func TestGroupBridgeFounderLeaves(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	open := func() (*groupService, *mockGroupDevice) {
		d := &mockGroupDevice{make(chan []byte, 8), make(chan []byte, 64), make(chan struct{})}
		g := &groupService{folder: t.TempDir(), open: func(context.Context, string, string) (io.ReadWriteCloser, error) { return d, nil }}
		g.load()
		t.Cleanup(g.close)
		return g, d
	}
	b, db := open()
	c, dc := open()
	state := func(g *groupService) groupView { g.mu.Lock(); defer g.mu.Unlock(); return g.view() }
	act := func(g *groupService, r groupRequest, ok bool) {
		g.mu.Lock()
		defer g.mu.Unlock()
		r.Room = g.profile.Room
		if g.action(r) != ok {
			t.Fatalf("unexpected result for %s", r.Action)
		}
	}
	row := func(g, other *groupService) groupMemberView {
		id := state(other).Self
		for _, m := range state(g).Members {
			if m.ID == id {
				return m
			}
		}
		return groupMemberView{}
	}
	wait := func(g *groupService, stage string) *groupPending {
		var pending *groupPending
		eventually(t, stage, func() bool { pending = state(g).Pending; return pending != nil && pending.Stage == stage })
		return pending
	}
	verify := func(x, y *groupService, access string) {
		var l, r *groupPending
		eventually(t, "manual verification required", func() bool {
			l, r = state(x).Pending, state(y).Pending
			return l != nil && r != nil && l.Stage == "verify" && r.Stage == "verify" && l.Capable && r.Capable
		})
		if l.Verify == "" || l.Verify != r.Verify || l.Local || l.Remote || r.Local || r.Remote {
			t.Fatal("automatic trust")
		}
		act(x, groupRequest{Action: "confirm", Ticket: l.Ticket, Session: l.Session}, true)
		eventually(t, "unilateral confirmation", func() bool { return state(y).Pending.Remote })
		if row(x, y).Linked || row(y, x).Linked {
			t.Fatal("premature link")
		}
		act(y, groupRequest{Action: "confirm", Ticket: r.Ticket, Session: r.Session}, true)
		eventually(t, "access selection", func() bool {
			l, r = state(x).Pending, state(y).Pending
			return l != nil && r != nil && l.Stage == "allow" && r.Stage == "allow"
		})
		act(x, groupRequest{Action: access, Ticket: l.Ticket, Session: l.Session}, true)
		eventually(t, "one access decision", func() bool { return state(y).Pending.Remote })
		if row(x, y).Linked || row(y, x).Linked {
			t.Fatal("unilateral access")
		}
		act(y, groupRequest{Action: access, Ticket: r.Ticket, Session: r.Session}, true)
		eventually(t, "linked", func() bool { return row(x, y).MediaReady && row(y, x).MediaReady })
	}
	join := func(g *groupService, alias string) {
		act(a, groupRequest{Action: "offer"}, true)
		offer := wait(a, "offer")
		act(g, groupRequest{Action: "answer", Alias: alias, Share: true, Code: offer.Code}, true)
		answer := wait(g, "answer")
		act(a, groupRequest{Action: "finish", Ticket: offer.Ticket, Code: answer.Code}, true)
		verify(a, g, "allow-chat")
	}
	join(b, "B")
	join(c, "C")
	hinted := func(g, other *groupService) groupHint {
		id := state(other).Self
		for _, h := range state(g).Hints {
			if h.ID == id {
				return h
			}
		}
		return groupHint{}
	}
	ready := func() bool { return hinted(b, c).Ticket == row(b, a).Ticket && hinted(c, b).Ticket == row(c, a).Ticket }
	eventually(t, "pair introduction", ready)
	act(c, groupRequest{Action: "settings", Alias: "C", Share: false}, true)
	eventually(t, "hint withdrawn", func() bool { return hinted(b, c).Ticket == "" })
	act(c, groupRequest{Action: "settings", Alias: "C", Share: true}, true)
	eventually(t, "hint reenabled", ready)
	h := hinted(b, c)
	act(b, groupRequest{Action: "bridge-offer", Peer: h.ID, Ticket: unique(12)}, false)
	ask := func() bridgeOffer {
		act(b, groupRequest{Action: "bridge-offer", Peer: h.ID, Ticket: h.Ticket}, true)
		var offer bridgeOffer
		eventually(t, "request forwarded", func() bool {
			state(a)
			state(b)
			view := state(c)
			if view.Pending != nil {
				t.Fatal("invitation auto-accepted")
			}
			if len(view.Offers) != 1 {
				return false
			}
			offer = view.Offers[0]
			return true
		})
		if offer.Peer != state(b).Self || offer.Via != state(a).Self || offer.Ticket != row(c, a).Ticket || offer.Alias != "B" {
			t.Fatal("incorrect invitation route")
		}
		return offer
	}
	rejected := ask()
	act(c, groupRequest{Action: "bridge-decline", Ticket: rejected.Ticket, Peer: rejected.Peer, Session: rejected.Run}, true)
	eventually(t, "decline", func() bool { return state(b).Pending == nil })
	offer := ask()
	act(c, groupRequest{Action: "bridge-answer", Ticket: offer.Ticket, Peer: offer.Peer, Session: rejected.Run}, false)
	act(c, groupRequest{Action: "bridge-answer", Ticket: offer.Ticket, Peer: offer.Via, Session: offer.Run}, false)
	act(c, groupRequest{Action: "bridge-answer", Ticket: offer.Ticket, Peer: offer.Peer, Session: offer.Run}, true)
	verify(b, c, "allow-vpn")
	if row(b, a).Allowed || row(c, a).Allowed || !row(b, c).Allowed || !row(c, b).Allowed {
		t.Fatal("consent crossed links")
	}
	act(b, groupRequest{Action: "start"}, true)
	act(c, groupRequest{Action: "start"}, true)
	eventually(t, "B-C roles", func() bool { return row(b, c).Active && row(c, b).Active })
	before := row(b, c).Ticket
	a.close()
	eventually(t, "creator offline", func() bool { return !row(b, a).Linked && !row(c, a).Linked })
	if row(b, c).Ticket != before || !row(b, c).Active || !row(c, b).Active {
		t.Fatal("dependent on relay")
	}
	for _, path := range []struct {
		source, target *groupService
		writer, reader *mockGroupDevice
	}{{b, c, db, dc}, {c, b, dc, db}} {
		targetID := state(path.target).Self
		src := path.source
		src.mu.Lock()
		frame := meshPacket(src.profile.Subnet, src.profile.Self.Slot, src.member(targetID).remote.Slot)
		src.mu.Unlock()
		path.writer.read <- frame
		eventually(t, "two-way IP after creator exited", func() bool {
			select {
			case data := <-path.reader.written:
				return bytes.Equal(data, frame)
			default:
				return false
			}
		})
	}
	act(b, groupRequest{Action: "stop"}, true)
	if !row(b, c).MediaReady || !row(c, b).MediaReady {
		t.Fatal("VPN stopped Orbit")
	}
	act(c, groupRequest{Action: "text", Ticket: row(c, b).Ticket, Peer: state(b).Self, Code: string(pack(map[string]string{"Text": "Привет", "ID": unique(16)}))}, true)
	eventually(t, "chat after VPN disconnected", func() bool { return len(state(b).Messages) == 1 })
}
