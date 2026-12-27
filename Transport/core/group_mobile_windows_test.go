//go:build windows

package main

import (
	"bytes"
	"encoding/json"
	"testing"
	"time"
)

// Exercise the Android RPC contract on the existing all-in-memory test peers.
// No VpnService, Android device, broker, network or platform adapter is used.
func mobileState(t *testing.T, raw string) mobileGroupState {
	t.Helper()
	var state mobileGroupState
	if json.Unmarshal([]byte(raw), &state) != nil || state.MTU != ipMTU || state.Routes == nil || state.Members == nil || state.Hints == nil {
		t.Fatal("missing or malformed mobile state")
	}
	return state
}

func TestMobileGroupProfileIsolation(t *testing.T) {
	var m mobileGroup
	a, b := t.TempDir(), t.TempDir()
	t.Cleanup(func() { m.close(a); m.close(b) })
	if m.command(a, "", false) != "" || m.command("relative-profile", "", true) != "" {
		t.Fatal("opened an invalid profile")
	}
	initial := mobileState(t, m.command(a, "", true))
	if initial.Room != "" || initial.Ready || initial.Session != "" {
		t.Fatal("fresh profile")
	}
	post := func(req groupRequest) mobileGroupState {
		return mobileState(t, m.command(a, string(pack(req)), false))
	}
	created := post(groupRequest{Action: "create", Name: "Планета 🪐", Alias: "Мира"})
	if !created.Founder || created.Room == "" || created.Name != "Планета 🪐" || created.Address == "" {
		t.Fatal("create")
	}
	if fresh := mobileState(t, m.command(b, "", true)); fresh.Room != "" || fresh.Address != "" {
		t.Fatal("leaked old profile")
	}
	if m.command(a, string(pack(groupRequest{Room: created.Room, Action: "leave"})), false) != "" {
		t.Fatal("stale command")
	}
	m.close(a)
	if m.command(b, "", false) == "" {
		t.Fatal("stale close")
	}
	after := mobileState(t, m.command(a, "", true))
	if after.Room != created.Room || after.Address != created.Address || after.Active {
		t.Fatal("restored wrong profile or active VPN")
	}
	if result := post(groupRequest{Action: "leave", Room: created.Room}); result.Room != "" {
		t.Fatal("leave failed")
	}
}

func mobileMockTun() *mockGroupDevice {
	return &mockGroupDevice{make(chan []byte, 8), make(chan []byte, 64), make(chan struct{})}
}

func TestMobileGroupFixedRoutes(t *testing.T) {
	a, da := newMockGroup(t, nil, "A", 1)
	b, db := newMockGroup(t, a, "B", 2)
	c, _ := newMockGroup(t, a, "C", 3)
	ab, ba := mockMeshPair(t, a, b)
	ac, _ := mockMeshPair(t, a, c)
	m := mobileGroup{service: a}
	state := func() mobileGroupState { return mobileState(t, m.command(a.folder, "", false)) }
	post := func(req groupRequest) mobileGroupState {
		req.Room = state().Room
		return mobileState(t, m.command(a.folder, string(pack(req)), false))
	}
	both := state()
	if both.Session == "" || len(both.Routes) != 2 || !both.Ready || both.Active {
		t.Fatal("unconfigured mobile routes")
	}
	if result := post(groupRequest{Action: "start"}); result.Active || result.Starting || result.Error == "" {
		t.Fatal("RPC must never open the OS adapter")
	}
	onlyB := post(groupRequest{Action: "vpn-off", Peer: ac.remote.ID, Ticket: ac.id})
	if onlyB.Session == both.Session || len(onlyB.Routes) != 1 || onlyB.Routes[0] != groupIP(a.profile.Subnet, 2).String() {
		t.Fatal("permission downgrade did not narrow route list")
	}
	stale := mobileMockTun()
	if m.startVPN(stale, both.Session) {
		t.Fatal("accepted stale Android consent")
	}
	select {
	case <-stale.done:
	default:
		t.Fatal("descriptor leaked on stale consent")
	}
	if !m.startVPN(da, onlyB.Session) || !meshAction(b, "start", "", "") {
		t.Fatal("cannot start simulated Android VPN")
	}
	m.stopVPN(both.Session)
	eventually(t, "Android route", func() bool { return meshRoute(a, ab, true, true) && meshRoute(b, ba, true, true) })
	if current := state(); !current.Active || current.Session != onlyB.Session || !meshRoute(a, ac, false, false) {
		t.Fatal("stale stop or incorrect active routes")
	}
	inbound := meshPacket(a.profile.Subnet, 2, 1)
	db.read <- inbound
	select {
	case packet := <-da.written:
		if !bytes.Equal(packet, inbound) {
			t.Fatal("non-IP adapter command reached Android TUN")
		}
	case <-time.After(2 * time.Second):
		t.Fatal("no Android packet")
	}
	denied := post(groupRequest{Action: "vpn-off", Peer: ab.remote.ID, Ticket: ab.id})
	if denied.Session != "" || denied.Active || denied.Ready || len(denied.Routes) != 0 {
		t.Fatal("retained revoked routes")
	}
	eventually(t, "revoked mobile fd", func() bool {
		select {
		case <-da.done:
			return true
		default:
			return false
		}
	})
	checkMeshChat(t, a, b, ab, ba)
	allowed := post(groupRequest{Action: "vpn-on", Peer: ab.remote.ID, Ticket: ab.id})
	next := mobileMockTun()
	if allowed.Session == onlyB.Session || !m.startVPN(next, allowed.Session) {
		t.Fatal("fresh permission must require new consent")
	}
	m.stopVPN(allowed.Session)
	stopped := state()
	if stopped.Active || stopped.Starting || stopped.Session == allowed.Session || !stopped.Ready {
		t.Fatal("failed to invalidate old session on stop")
	}
	final := mobileMockTun()
	if !m.startVPN(final, stopped.Session) {
		t.Fatal("restart")
	}
	// The mock relay has no socket to close. Cancel the underlying link
	// exactly as a failed peer connection would, without polling the UI.
	a.mu.Lock()
	ab.pipe.stop()
	a.mu.Unlock()
	eventually(t, "link loss closes mobile fd without polling", func() bool {
		select {
		case <-final.done:
			return true
		default:
			return false
		}
	})
}
