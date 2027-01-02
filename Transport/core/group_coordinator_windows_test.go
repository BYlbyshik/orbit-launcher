//go:build windows

package main

import (
	"os"
	"sync/atomic"
	"testing"
	"time"
)

func skipLANWait(g *groupService) {
	g.mu.Lock()
	defer g.mu.Unlock()
	g.pollCoordinator(time.Now())
	g.pollCoordinator(time.Now().Add(10 * time.Second))
}

func TestRoomCoordinatorRejoin(t *testing.T) {
	var requests atomic.Int64
	s := testMailbox(t, &requests)
	testRestoreRoom(t, s.URL, "")
	if requests.Load() == 0 {
		t.Fatal("no coordinator traffic")
	}
}

func TestRoomCoordinatorInternetMode(t *testing.T) {
	var requests atomic.Int64
	s := testMailbox(t, &requests)
	testRestoreRoom(t, s.URL, localPathSTUN(t))
}

// Explicit opt-in only. Uses fresh test identities, no real room data,
// public STUN service, chat history or VPN adapter.
func TestRoomCoordinatorHTTPS(t *testing.T) {
	raw := os.Getenv("ORBIT_TEST_ROOM_HTTPS")
	if raw == "" {
		t.Skip("set ORBIT_TEST_ROOM_HTTPS to the HTTPS origin of a test coordinator")
	}
	server, err := contactOrigin(raw)
	if err != nil || len(server) < 9 || server[:8] != "https://" {
		t.Fatal("expected a test HTTPS origin")
	}
	testRestoreRoom(t, server, "")
}

func testRestoreRoom(t *testing.T, server, stun string) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b := authorityHost(t, t.TempDir())
	authorityPair(t, a, b, "offer", "", "B")
	if stun != "" {
		for _, g := range []*groupService{a, b} {
			authorityAct(t, g, groupRequest{Action: "settings", Stun: stun, Alias: authorityView(g).Alias})
		}
	}
	x, y := authorityView(a), authorityView(b)
	authorityAct(t, a, groupRequest{Action: "vpn-on", Peer: y.Self, Ticket: x.Members[0].Ticket})
	authorityAct(t, b, groupRequest{Action: "vpn-off", Peer: x.Self, Ticket: y.Members[0].Ticket})
	a.close()
	b.close()
	// No chat contact, bot pairing, OS adapter or fresh invitation.
	a = authorityHost(t, a.folder)
	b = authorityHost(t, b.folder)
	mobile := mobileGroup{service: b}
	apply := func(paused ...string) {
		t.Helper()
		r := groupRequest{Action: "coordinator", Room: y.Room, Code: server, Paused: paused}
		if v := mobileState(t, mobile.command(b.folder, string(pack(r)), false)); v.Error != "" || v.Coordination == "" {
			t.Fatal("mobile settings", v.Error)
		}
	}
	apply(x.Self)
	skipLANWait(b)
	if len(b.coordinator.attempts) > 0 {
		t.Fatal("paused peer probed")
	}
	apply()
	authorityAct(t, a, groupRequest{Action: "coordinator", Code: server})
	authorityView(a)
	if len(a.coordinator.attempts) > 0 || len(b.coordinator.attempts) > 0 {
		t.Fatal("LAN priority lost")
	}
	skipLANWait(a)
	skipLANWait(b)
	eventually(t, "restore approved connection without Telegram", func() bool {
		left, right := authorityView(a), authorityView(b)
		for _, v := range []groupView{left, right} {
			if v.Error != "" {
				t.Fatal(v.Error)
			}
			if p := v.Pending; p != nil && (!p.Coordinated || !p.Recovery || p.Code != "" || p.Session != "" || p.Verify != "") {
				t.Fatal("automatic ticket exposed")
			}
		}
		return left.Members[0].MediaReady && right.Members[0].MediaReady
	})
	left, right := authorityView(a), authorityView(b)
	if server != os.Getenv("ORBIT_TEST_ROOM_HTTPS") {
		for _, g := range []*groupService{a, b} {
			seen := map[string]bool{}
			for _, row := range g.diagnostics.drain() {
				seen[row.Event] = true
			}
			for _, event := range []string{"coord_http", "coord_match", "og3_recover", "ice_start", "ice_connected", "og3_verify", "peer_linked", "recovery_success"} {
				if !seen[event] {
					t.Fatalf("missing diagnostic %s in %v", event, seen)
				}
			}
		}
	}
	if !left.Members[0].Allowed || right.Members[0].Allowed || left.Active || right.Active ||
		left.Self != x.Self || right.Self != y.Self || left.Address != x.Address || right.Address != y.Address {
		t.Fatal("wrong permission, identity or route")
	}
	authorityAct(t, a, groupRequest{Action: "coordinator"})
	if v := authorityView(a); v.Coordination != "" || !v.Members[0].Linked {
		t.Fatal("toggle dropped active route")
	}
	authorityAct(t, b, groupRequest{Action: "disconnect", Peer: x.Self, Ticket: right.Members[0].Ticket})
	skipLANWait(b)
	if len(b.coordinator.attempts) > 0 {
		t.Fatal("manual disconnect retried")
	}
}

func TestRoomCoordinatorYields(t *testing.T) {
	var requests atomic.Int64
	s := testMailbox(t, &requests)
	a, _ := newMockGroup(t, nil, "A", 1)
	b := authorityHost(t, t.TempDir())
	authorityPair(t, a, b, "offer", "", "B")
	id := authorityView(b).Self
	a.close()
	b.close()
	a = authorityHost(t, a.folder)
	authorityAct(t, a, groupRequest{Action: "coordinator", Code: s.URL})
	skipLANWait(a)
	eventually(t, "server poll", func() bool { return requests.Load() > 0 })
	// A foreground / bot / LAN recovery wins while HTTPS is waiting.
	authorityAct(t, a, groupRequest{Action: "recover", Peer: id})
	p := recoveryStage(t, a, "offer")
	authorityAct(t, a, groupRequest{Action: "coordinator"})
	v := authorityView(a)
	if v.Coordination != "" || v.Pending == nil || v.Pending.Ticket != p.Ticket || v.Pending.Coordinated {
		t.Fatal("canceled someone else's recovery")
	}
	for _, bad := range []string{"http://example.org", "https://user:pass@example.org", "https://example.org/a"} {
		if a.action(groupRequest{Action: "coordinator", Room: v.Room, Code: bad}) {
			t.Fatal("invalid origin accepted")
		}
	}
}
