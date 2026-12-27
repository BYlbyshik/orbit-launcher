//go:build windows

package main

import (
	"context"
	"encoding/base64"
	"encoding/binary"
	"io"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
	"time"
)

// All links below use in-memory channels and a fake packet device. The
// production broker, network listeners and OS route commands are never run.
type mockGroupDevice struct {
	read, written chan []byte
	done          chan struct{}
}

func (d *mockGroupDevice) Read(b []byte) (int, error) {
	select {
	case <-d.done:
		return 0, io.EOF
	case p := <-d.read:
		return copy(b, p), nil
	}
}
func (d *mockGroupDevice) Write(b []byte) (int, error) {
	select {
	case <-d.done:
		return 0, io.EOF
	case d.written <- append([]byte(nil), b...):
		return len(b), nil
	}
}
func (d *mockGroupDevice) Close() error { close(d.done); return nil }

func newMockGroup(t *testing.T, first *groupService, name string, slot byte) (*groupService, *mockGroupDevice) {
	t.Helper()
	d := &mockGroupDevice{make(chan []byte, 8), make(chan []byte, 64), make(chan struct{})}
	g := &groupService{folder: t.TempDir(), open: func(ctx context.Context, a, b string) (io.ReadWriteCloser, error) { return d, nil }}
	t.Cleanup(g.close)
	g.load()
	if first == nil {
		if !g.action(groupRequest{Action: "create", Name: "Club", Alias: name, Share: true}) {
			t.Fatal("create")
		}
	} else {
		p := first.profile
		p.Self = groupIdentity{unique(12), name, slot, true}
		p.Members = nil
		if !g.newKey() {
			t.Fatal("fixture key")
		}
		p.Auth = g.authority(first.profile.Auth.Owner)
		if p.Auth == nil {
			t.Fatal("fixture protection")
		}
		p.Auth.Mine = first.profile.issueGrant(first.key, p.Self, g.public())
		if !g.save(p) {
			t.Fatal("join fixture")
		}
	}
	return g, d
}

func mockEdge(g *groupService, friend groupIdentity) (*groupPeer, *groupPipe) {
	g.mu.Lock()
	defer g.mu.Unlock()
	p := &groupPeer{id: unique(12), born: time.Now(), remote: friend}
	l := newLink(context.Background(), unique(12), 0)
	l.capable = true
	p.engine = mockMeshEngine(l)
	g.peers[p.id] = p
	g.pending = p
	g.bind(p, l)
	return p, p.pipe
}
func mockMeshPair(t *testing.T, a, b *groupService) (*groupPeer, *groupPeer) {
	t.Helper()
	left, right := a.profile.Self, b.profile.Self
	p, x := mockEdge(a, right)
	q, y := mockEdge(b, left)
	a.mu.Lock()
	p.public, p.owner, p.permit = b.public(), a.profile.Auth.Owner, b.profile.Auth.Mine
	a.mu.Unlock()
	b.mu.Lock()
	q.public, q.owner, q.permit = a.public(), b.profile.Auth.Owner, a.profile.Auth.Mine
	b.mu.Unlock()
	relay := func(from, to *ipLink, pipe *groupPipe) {
		for {
			select {
			case <-pipe.ctx.Done():
				return
			case s := <-from.commands:
				to.receive(s, true)
			case f := <-from.outbound:
				if from.valid(f) {
					to.receive(f.body, true)
				}
			}
		}
	}
	go relay(p.link, q.link, x)
	go relay(q.link, p.link, y)
	a.mu.Lock()
	a.greet(p, "hello")
	a.mu.Unlock()
	for _, entry := range []struct {
		g *groupService
		p *groupPeer
	}{{a, p}, {b, q}} {
		g, peer := entry.g, entry.p
		eventually(t, "mesh greeting", func() bool { g.mu.Lock(); defer g.mu.Unlock(); return peer.hello })
		g.mu.Lock()
		access := "allow"
		if !g.profile.knownMember(peer.remote.ID) {
			access = "allow-vpn"
		}
		ok := g.action(groupRequest{Action: access, Room: g.profile.Room, Ticket: peer.id, Session: peer.token})
		g.mu.Unlock()
		if !ok {
			t.Fatal("allow")
		}
	}
	for _, g := range []*groupService{a, b} {
		eventually(t, "bilateral consent", func() bool { g.mu.Lock(); defer g.mu.Unlock(); return g.pending == nil })
	}
	return p, q
}

func mockMeshEngine(l *ipLink) *Engine {
	e := newEngine(unique(8))
	e.ext = &extensionPort{}
	e.ext.Session = unique(12)
	e.ext.Verify = "ABCD EFGH JKLM"
	e.ext.Capable = true
	e.ext.LocalOK = true
	e.ext.RemoteOK = true
	e.view.Online = true
	e.view.Running = true
	e.view.Verify = e.ext.Verify
	e.lan = l
	return e
}

func TestOrbitMeshVerificationMismatch(t *testing.T) {
	g, _ := newMockGroup(t, nil, "A", 1)
	l := newLink(context.Background(), unique(12), 0)
	l.capable = true
	e := mockMeshEngine(l)
	p := &groupPeer{id: unique(12), born: time.Now(), remote: groupIdentity{unique(12), "B", 2, true}, engine: e}
	g.mu.Lock()
	defer g.mu.Unlock()
	g.peers[p.id] = p
	g.pending = p
	r := groupRequest{Action: "confirm", Room: g.profile.Room, Peer: p.remote.ID, Ticket: p.id, Session: e.ext.Session}
	e.view.Verify = "ABCD EFGH PQRS"
	if g.action(r) || p.checks(r.Session, false) {
		t.Fatal("confirmed conflicting code")
	}
	e.mu.Lock()
	g.bind(p, l)
	e.mu.Unlock()
	if p.pipe != nil || l.group != nil {
		t.Fatal("attached despite conflicting code")
	}
	e.view.Verify = e.ext.Verify
	e.mu.Lock()
	g.bind(p, l)
	e.mu.Unlock()
	if p.pipe == nil {
		t.Fatal("matching code failed to bind")
	}
	p.hello = true
	p.other = unique(12)
	p.theirs = true
	r.Action = "allow"
	r.Session = p.token
	r.Peer = unique(12)
	if g.action(r) {
		t.Fatal("wrong member accepted")
	}
	r.Peer = p.remote.ID
	e.view.Verify = "ABCD EFGH PQRS"
	if g.action(r) || p.mine || p.connected() || len(g.profile.Members) != 0 {
		t.Fatal("allow accepted changed code")
	}
	if v := g.view(); v.Pending != nil || v.Ready || p.pipe != nil || l.group != nil {
		t.Fatal("conflicting pair not revoked")
	}
}

func TestOrbitMeshBindingScope(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	c, _ := newMockGroup(t, a, "C", 3)
	ab, ba := mockMeshPair(t, a, b)
	ac, ca := mockMeshPair(t, a, c)
	const binding = "Synthetic-Binding_012345"
	for _, r := range []groupRequest{
		{Peer: ac.remote.ID, Ticket: ab.id, Code: binding},
		{Peer: ab.remote.ID, Ticket: unique(12), Code: binding},
		{Peer: ab.remote.ID, Ticket: ab.id, Code: "invalid."},
		{Peer: ab.remote.ID, Ticket: ab.id, Code: strings.Repeat("X", 513)},
		{Peer: ab.remote.ID, Ticket: ab.id, Code: ""},
	} {
		r.Action = "bind"
		r.Room = a.profile.Room
		a.mu.Lock()
		ok := a.action(r)
		a.mu.Unlock()
		if ok {
			t.Fatal("binding escaped intended pair")
		}
	}
	b.mu.Lock()
	b.notice(ba, groupNotice{Kind: "coord1", From: ba.other, To: unique(12), Binding: binding})
	b.notice(ba, groupNotice{Kind: "coord1", From: unique(12), To: ba.token, Binding: binding})
	wrong := ba.binding != ""
	b.mu.Unlock()
	if wrong {
		t.Fatal("wrong token accepted")
	}
	a.mu.Lock()
	ok := a.action(groupRequest{Action: "bind", Room: a.profile.Room, Peer: ab.remote.ID, Ticket: ab.id, Code: binding})
	a.mu.Unlock()
	if !ok {
		t.Fatal("valid binding rejected")
	}
	eventually(t, "peer binding", func() bool {
		b.mu.Lock()
		defer b.mu.Unlock()
		return b.view().Members[0].Binding == binding
	})
	c.mu.Lock()
	forwarded := ca.binding != ""
	c.mu.Unlock()
	if forwarded {
		t.Fatal("binding forwarded")
	}
	b.mu.Lock()
	if !b.remember(ba) {
		b.mu.Unlock()
		t.Fatal("profile")
	}
	b.drop(ba)
	if ba.binding != "" || b.view().Members[0].Binding != "" {
		b.mu.Unlock()
		t.Fatal("stale binding")
	}
	b.mu.Unlock()
	raw, err := os.ReadFile(filepath.Join(b.folder, "mesh.json"))
	if err != nil || strings.Contains(string(raw), binding) {
		t.Fatal("binding persisted")
	}
}

func TestOrbitMeshLocalStunOnly(t *testing.T) {
	g, _ := newMockGroup(t, nil, "A", 1)
	if c := g.profile.config(true); c.Mode != "direct-rtc" || c.Stun != "" || c.ExtendedICE {
		t.Fatal("external service by default")
	}
	direct := g.card("ORB3.test")
	for _, bad := range []string{"stun:host", "stun:host:0", "stun:host:70000", "stun:host:100?foo", "stun:user@host:444", "turn:host:111", "https://host:111", "stun:host:1\n"} {
		if g.action(groupRequest{Action: "settings", Room: g.profile.Room, Alias: "A", Stun: bad}) || g.profile.Stun != "" {
			t.Fatal("accepted invalid endpoint")
		}
	}
	const local = "stun:local.invalid:3478"
	if !g.action(groupRequest{Action: "settings", Room: g.profile.Room, Alias: "A", Stun: local}) {
		t.Fatal("save STUN")
	}
	restarted := &groupService{folder: g.folder, open: g.open}
	restarted.load()
	for _, answer := range []bool{false, true} {
		c := restarted.profile.config(answer)
		if c.Mode != directSTUNMode || c.Stun != local || c.ExtendedICE != answer || !c.Compact {
			t.Fatal("unexpected saved mode")
		}
	}
	extended := g.card("ORB3.test")
	bytes, err := base64.RawURLEncoding.DecodeString(strings.TrimPrefix(extended, "OG3."))
	if err != nil || strings.Contains(string(bytes), local) || strings.Contains(string(bytes), "Stun") {
		t.Fatal("private endpoint leaked")
	}
	c, ok := readGroupCard(extended, true)
	if !ok || !c.Extended || !g.modeMatches(c, "stun:other.invalid:6000") {
		t.Fatal("independent local service")
	}
	newcomer := &groupService{folder: t.TempDir(), open: g.open}
	newcomer.load()
	for _, r := range []groupRequest{
		{Action: "answer", Alias: "B", Code: extended},
		{Action: "answer", Alias: "B", Stun: local, Code: direct},
	} {
		if newcomer.action(r) || newcomer.pending != nil || newcomer.profile.Room != "" || !strings.Contains(newcomer.issue, "STUN") {
			t.Fatal("mode mismatch")
		}
	}
	if !g.action(groupRequest{Action: "settings", Room: g.profile.Room, Alias: "A"}) || g.profile.Stun != "" || g.profile.config(true).Mode != "direct-rtc" {
		t.Fatal("opt out")
	}
}

func TestOrbitMeshDirectTraffic(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, db := newMockGroup(t, a, "B", 2)
	c, dc := newMockGroup(t, a, "C", 3)
	mockMeshPair(t, a, b)
	mockMeshPair(t, a, c)
	for _, g := range []*groupService{a, b, c} {
		g.mu.Lock()
		if !g.startDevice() {
			g.mu.Unlock()
			t.Fatal("start")
		}
		g.mu.Unlock()
	}
	var subnet byte
	b.mu.Lock()
	subnet = b.profile.Subnet
	b.mu.Unlock()
	packet := make([]byte, 20)
	packet[0] = 0x45
	packet[8] = 64
	packet[9] = 1
	binary.BigEndian.PutUint16(packet[2:4], 20)
	copy(packet[12:], []byte{10, 215, subnet, 2, 10, 215, subnet, 3})
	// No friend-of-a-friend forwarding, even while the founder is active.
	b.mu.Lock()
	b.sendIP(packet)
	if b.peerAt(3) != nil {
		b.mu.Unlock()
		t.Fatal("a hint granted access")
	}
	b.mu.Unlock()
	bc, cb := mockMeshPair(t, b, c)
	eventually(t, "live peer addition", func() bool {
		b.mu.Lock()
		left := bc.routed
		b.mu.Unlock()
		c.mu.Lock()
		right := cb.routed
		c.mu.Unlock()
		return left && right
	})
	a.close()
	for _, e := range []struct {
		g *groupService
		p *groupPeer
	}{{b, bc}, {c, cb}} {
		e.g.mu.Lock()
		for _, p := range e.g.peers {
			if p != e.p {
				p.link.withdraw()
			}
		}
		e.g.mu.Unlock()
		eventually(t, "founder departed", func() bool { e.g.mu.Lock(); defer e.g.mu.Unlock(); return len(e.g.peers) == 1 && e.p.routed })
	}
	db.read <- packet
	deadline := time.After(2 * time.Second)
received:
	for {
		select {
		case frame := <-dc.written:
			if frame[0] == 0 {
				continue
			}
			if !reflect.DeepEqual(frame, packet) {
				t.Fatal("packet changed")
			}
			break received
		case <-deadline:
			t.Fatal("direct edge depended on founder")
		}
	}
	// An authenticated peer still cannot impersonate another source, supply a
	// broker control frame, reach an outside destination or inject IP fragments.
	c.mu.Lock()
	n := cb.rx
	for _, offset := range []int{0, 6, 15, 16, 19} {
		bad := append([]byte(nil), packet...)
		bad[offset] ^= 1
		c.receiveIP(cb, cb.other+"."+cb.token+"."+base64.RawStdEncoding.EncodeToString(bad))
	}
	if cb.rx != n {
		c.mu.Unlock()
		t.Fatal("spoof accepted")
	}
	c.mu.Unlock()
	b.mu.Lock()
	profile := b.profile
	b.mu.Unlock()
	reboot := &groupService{folder: b.folder, open: b.open}
	reboot.load()
	if !reflect.DeepEqual(profile, reboot.profile) || len(reboot.peers) != 0 || reboot.device != nil {
		t.Fatal("member data missing or trust restored automatically")
	}
	b.mu.Lock()
	b.stopDevice()
	b.mu.Unlock()
	eventually(t, "withdrawal", func() bool { c.mu.Lock(); defer c.mu.Unlock(); return cb.connected() && !cb.routed })
}

func TestOrbitMeshAdapterBounds(t *testing.T) {
	for slot := byte(1); slot <= groupMax; slot++ {
		local := groupIP(48, slot)
		encoded, err := encodeAdapterPair(local.String(), local.String())
		if err != nil {
			t.Fatal("valid mesh slot")
		}
		pair, err := decodeAdapterPair(encoded)
		if err != nil || pair.local != local || pair.peer != local || len(adapterCommands(7, pair)) != 2 {
			t.Fatal("initial route")
		}
		add := make([]byte, 20)
		add[1] = 1
		add[2] = slot
		if groupRouteCommand(7, pair, add) != nil {
			t.Fatal("self route")
		}
		add[2] = 1 + slot%groupMax
		args := groupRouteCommand(7, pair, add)
		if len(args) != 7 || args[4] != "prefix="+groupIP(48, add[2]).String()+"/32" || args[6] != "store=active" {
			t.Fatal("unexpected route scope")
		}
		add[3] = 9
		if groupRouteCommand(7, pair, add) != nil {
			t.Fatal("control payload accepted")
		}
	}
}
