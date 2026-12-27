//go:build windows

package main

import (
	"bytes"
	"encoding/json"
	"io"
	"net/http"
	"strings"
	"testing"
	"time"
)

// Run the actual OG3/GA3, confirmation and chat-only flow. The tests never
// request a physical adapter, external STUN, credentials or media devices.
func TestGroupMediaOnChatOnlyLink(t *testing.T) {
	open := func() *panel {
		p, err := startPanelMode(t.TempDir(), true)
		if err != nil {
			t.Fatal(err)
		}
		t.Cleanup(p.shutdown)
		p.group.load()
		return p
	}
	a, b := open(), open()
	action := func(p *panel, r groupRequest) {
		g := &p.group
		g.mu.Lock()
		defer g.mu.Unlock()
		r.Room = g.profile.Room
		if !g.action(r) {
			t.Fatal("failed", r.Action)
		}
	}
	state := func(p *panel) groupView {
		g := &p.group
		g.mu.Lock()
		defer g.mu.Unlock()
		v := g.view()
		if v.Active || v.Starting || v.Ready || g.device != nil {
			t.Fatal("unexpected IP device or permission")
		}
		return v
	}
	wait := func(p *panel, stage string) *groupPending {
		var current *groupPending
		eventually(t, stage, func() bool {
			if stage == "allow" {
				state(a)
				state(b)
			}
			current = state(p).Pending
			return current != nil && current.Stage == stage && (stage != "verify" || current.Capable)
		})
		return current
	}
	action(a, groupRequest{Action: "create", Name: "Group", Alias: "A"})
	action(a, groupRequest{Action: "offer"})
	x := wait(a, "offer")
	action(b, groupRequest{Action: "answer", Alias: "B", Code: x.Code})
	y := wait(b, "answer")
	action(a, groupRequest{Action: "finish", Ticket: x.Ticket, Code: y.Code})
	x, y = wait(a, "verify"), wait(b, "verify")
	if x.Verify != y.Verify {
		t.Fatal("verification")
	}
	address := func(p *panel, ticket string) string { return p.url + "peer/" + ticket + "/" }
	left, right := address(a, x.Ticket), address(b, y.Ticket)
	client := &http.Client{Timeout: 4 * time.Second, Transport: &http.Transport{Proxy: nil}}
	defer client.CloseIdleConnections()
	request := func(url, session, body string, want int) []byte {
		method := "GET"
		if body != "" {
			method = "POST"
		}
		req, err := http.NewRequest(method, url, strings.NewReader(body))
		if err != nil {
			t.Fatal("request")
		}
		req.Header.Set("Content-Type", "application/json")
		req.Header.Set("X-Orbit-Session", session)
		resp, err := client.Do(req)
		if err != nil {
			t.Fatal("loopback request failed")
		}
		defer resp.Body.Close()
		got, err := io.ReadAll(resp.Body)
		if resp.StatusCode != want || err != nil {
			t.Fatalf("expected %d, received %d", want, resp.StatusCode)
		}
		return got
	}
	request(left, "", "", 404)
	request(left+"native", "", "", 404)
	for _, p := range []*panel{a, b} {
		v := wait(p, "verify")
		action(p, groupRequest{Action: "confirm", Ticket: v.Ticket, Session: v.Session})
	}
	for _, p := range []*panel{a, b} {
		v := wait(p, "allow")
		request(left, "", "", 404)
		action(p, groupRequest{Action: "allow-chat", Ticket: v.Ticket, Session: v.Session})
	}
	for _, p := range []*panel{a, b} {
		eventually(t, "two confirmations", func() bool {
			v := state(p)
			return v.Pending == nil && len(v.Members) == 1 && v.Members[0].MediaReady
		})
	}
	t.Run("NativeWithoutAdapter", func(t *testing.T) { exerciseNativePair(t, left, right) })
	if !bytes.Contains(request(left, "", "", 200), []byte("orbitCall")) {
		t.Fatal("chat page unavailable")
	}
	if request(left+"exchange", "", "", 200) == nil || a.group.picker(y.Session) != nil || a.group.picker(x.Session) == nil {
		t.Fatal("wrong session for picker")
	}
	request(left+"group", x.Session, "", 404)
	request(left+"network", x.Session, "{}", 404)
	request(left+"command", x.Session, "{\"Action\":\"stop\"}", 409)
	request(left+"command", x.Session, "{\"Action\":\"offer\"}", 409)
	request(left+"extensions", x.Session, "{\"Lane\":\"confirm\",\"Data\":{}}", 400)
	request(left+"command", y.Session, "{\"Action\":\"send\",\"Message\":\"sent\"}", 404)
	request(left+"command", x.Session, "{\"Action\":\"send\",\"Message\":\"Привет 🌙\"}", 204)
	eventually(t, "group chat sync", func() bool {
		v := state(b)
		return len(v.Messages) == 1 && v.Messages[0].Text == "Привет 🌙"
	})
	if v := state(a); len(v.SentMessages) != 1 || len(v.Messages) != 0 {
		t.Fatal("message direction")
	}
	var conv struct {
		View
		GroupPeer bool
	}
	eventually(t, "per-ticket ACK", func() bool {
		return json.Unmarshal(request(left+"state", "", "", 200), &conv) == nil && conv.GroupPeer && len(conv.Chat) == 1 && conv.Chat[0].From == conv.Device && conv.Chat[0].State == "✓"
	})
	action(b, groupRequest{Action: "text", Peer: state(a).Self, Ticket: y.Ticket, Code: string(pack(map[string]string{"ID": unique(16), "Text": "hello"}))})
	eventually(t, "native to panel message", func() bool {
		return json.Unmarshal(request(left+"state", "", "", 200), &conv) == nil && len(conv.Chat) == 2 && conv.Chat[1].From != conv.Device && conv.Chat[1].Body == "hello"
	})
	send := func(root, session, lane string, data map[string]any) {
		request(root+"extensions", session, string(pack(extensionEvent{Lane: lane, Data: pack(data)})), 204)
	}
	id := unique(16)
	send(left, x.Session, "call", map[string]any{"v": 1, "id": id, "type": "invite", "media": "video"})
	eventually(t, "incoming call surfaced before panel opens", func() bool { return state(b).Members[0].IncomingCall })
	received := request(right+"extensions", y.Session, "", 200)
	if !bytes.Contains(received, []byte(id)) || state(b).Members[0].IncomingCall {
		t.Fatal("incoming ring missing or repeated")
	}
	send(right, y.Session, "call", map[string]any{"v": 1, "id": id, "type": "accept"})
	if !bytes.Contains(request(left+"extensions", x.Session, "", 200), []byte("accept")) {
		t.Fatal("reply")
	}
	send(left, x.Session, "call", map[string]any{"v": 1, "id": id, "type": "offer", "sdp": strings.Repeat("a", 9000)})
	if !bytes.Contains(request(right+"extensions", y.Session, "", 200), bytes.Repeat([]byte("a"), 9000)) {
		t.Fatal("fragmented media signaling")
	}
	e := a.group.picker(x.Session)
	eventually(t, "bulk available", func() bool { return e.bulkInfo().Ready })
	if !e.bulkChoose(x.Session, "test.txt", 4, io.NopCloser(strings.NewReader("test"))) {
		t.Fatal("file selection")
	}
	offer := e.bulkInfo().ID
	request(left+"bulk", x.Session, string(pack(map[string]string{"Action": "offer", "ID": offer})), 204)
	eventually(t, "incoming file before panel opens", func() bool { return state(b).Members[0].IncomingFile })
	request(right+"bulk", y.Session, string(pack(map[string]string{"Action": "cancel", "ID": offer})), 204)
	eventually(t, "decline", func() bool { return !state(b).Members[0].IncomingFile })
	action(a, groupRequest{Action: "disconnect", Ticket: x.Ticket, Peer: state(b).Self})
	request(left+"state", "", "", 404)
	if a.group.picker(x.Session) != nil {
		t.Fatal("stale picker")
	}
}

func TestGroupMediaTicketIsolation(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	c, _ := newMockGroup(t, a, "C", 3)
	ab, _ := mockMeshPair(t, a, b)
	ac, _ := mockMeshPair(t, a, c)
	a.mu.Lock()
	ab.bridgeCapable = false
	var legacy peerMedia
	legacy.start(ab)
	ab.bridgeCapable = true
	a.mu.Unlock()
	if legacy.session != "" {
		t.Fatal("media advertised to a text-only client")
	}
	m := &mobileGroup{service: a}
	defer m.reset()
	if m.openPeer(a.folder, unique(12)) != "" || m.openPeer(b.folder, ab.id) != "" {
		t.Fatal("wrong folder or ticket")
	}
	url := m.openPeer(a.folder, ab.id)
	if url == "" || m.openPeer(a.folder, ac.id) != "" || m.peerEngine(ac.id, "") != nil || m.peerEngine("", ac.media.session) != nil {
		t.Fatal("peer isolation")
	}
	m.closePeer(ac.id)
	if m.peerEngine(ab.id, "") != ab.engine {
		t.Fatal("closed wrong view")
	}
	m.closePeer(ab.id)
	if m.peerEngine(ab.id, "") != nil || m.openPeer(a.folder, ac.id) == "" {
		t.Fatal("switch")
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.mediaPeer(ab.id) != ab || a.mediaPeer(ac.id) != ac {
		t.Fatal("switch dropped existing peer")
	}
}

func TestGroupMediaExpiry(t *testing.T) {
	m := &peerInbox{notify: make(chan struct{}, 1)}
	now := time.Now()
	id := unique(16)
	signal := func(kind string) extensionEvent {
		return extensionEvent{Lane: "call", Data: pack(map[string]any{"v": 1, "id": id, "type": kind, "media": "audio"})}
	}
	m.push(signal("invite"), now)
	m.push(signal("invite"), now)
	if len(m.queue) != 1 {
		t.Fatal("duplicate")
	}
	m.push(signal("end"), now)
	if len(m.pop(now)) != 0 {
		t.Fatal("withdrawn invitation replayed")
	}
	m.push(signal("invite"), now)
	if len(m.pop(now.Add(time.Minute))) != 0 {
		t.Fatal("expired invitation replayed")
	}
}
