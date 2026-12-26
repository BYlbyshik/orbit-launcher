package main

import (
	"bytes"
	"context"
	"encoding/binary"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"net/netip"
	"strings"
	"testing"
	"time"
)

func eventually(t *testing.T, step string, ok func() bool) {
	t.Helper()
	until := time.Now().Add(15 * time.Second)
	for !ok() {
		if time.Now().After(until) {
			t.Fatal(step)
		}
		time.Sleep(10 * time.Millisecond)
	}
}
func pairForIP(t *testing.T) (*panel, *panel) {
	t.Helper()
	a, err := startPanel(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(a.shutdown)
	b, err := startPanel(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(b.shutdown)
	cfg := Config{Mode: "direct-rtc", Compact: true}
	if err = a.command("offer", cfg, ""); err != nil {
		t.Fatal(err)
	}
	eventually(t, "offer", func() bool { return a.directInfo().Stage == "offer" })
	if err = b.command("answer", cfg, a.directInfo().Code); err != nil {
		t.Fatal(err)
	}
	eventually(t, "answer", func() bool { return b.directInfo().Stage == "answer" })
	if err = a.command("finish", Config{}, b.directInfo().Code); err != nil {
		t.Fatal(err)
	}
	for _, p := range []*panel{a, b} {
		eventually(t, "capability", func() bool { return p.networkState().Supported })
		token := p.networkState().Session
		if p.networkCommand(token, "request", nil) {
			t.Fatal("unconfirmed network request")
		}
		r := httptest.NewRequest("POST", "/extensions", strings.NewReader("{\"Lane\":\"confirm\"}"))
		r.Header.Set("Content-Type", "application/json")
		r.Header.Set("X-Orbit-Session", token)
		w := httptest.NewRecorder()
		p.extHTTP(w, r)
		if w.Code != 204 {
			t.Fatal("confirm", w.Code)
		}
	}
	eventually(t, "confirmed peers", func() bool {
		a.mu.Lock()
		defer a.mu.Unlock()
		b.mu.Lock()
		defer b.mu.Unlock()
		return a.ext != nil && b.ext != nil && a.ext.ready() && b.ext.ready()
	})
	return a, b
}
func mockTUN(t *testing.T, p *panel) net.Conn {
	t.Helper()
	a, b := net.Pipe()
	t.Cleanup(func() { a.Close(); b.Close() })
	b.SetDeadline(time.Now().Add(5 * time.Second))
	if !p.networkCommand(p.networkState().Session, "start", func(context.Context, string, string) (io.ReadWriteCloser, error) { return a, nil }) {
		t.Fatal("cannot start mock TUN")
	}
	return b
}
func sampleIP(state NetworkState) []byte {
	data := make([]byte, ipMTU)
	data[0] = 0x45
	data[8] = 64
	data[9] = 17
	binary.BigEndian.PutUint16(data[2:4], uint16(len(data)))
	copy(data[12:], netip.MustParseAddr(state.LocalIP).AsSlice())
	copy(data[16:], netip.MustParseAddr(state.PeerIP).AsSlice())
	binary.BigEndian.PutUint16(data[20:], 12345)
	binary.BigEndian.PutUint16(data[22:], 12346)
	binary.BigEndian.PutUint16(data[24:], uint16(len(data)-20))
	return data
}
func TestIPOverActualPair(t *testing.T) {
	a, b := pairForIP(t)
	x, y := a.networkState().Session, b.networkState().Session
	if a.networkCommand(y, "request", nil) || !a.networkCommand(x, "request", nil) {
		t.Fatal("session check")
	}
	eventually(t, "approval", func() bool { return b.networkState().Remote })
	if b.networkCommand(y, "start", platformAdapterForTest) || a.networkCommand(x, "start", platformAdapterForTest) {
		t.Fatal("unilateral")
	}
	if !b.networkCommand(y, "request", nil) {
		t.Fatal("second approval")
	}
	eventually(t, "ready", func() bool { return a.networkState().Ready && b.networkState().Ready })
	left, right := mockTUN(t, a), mockTUN(t, b)
	eventually(t, "both active", func() bool { return a.networkState().RemoteActive && b.networkState().RemoteActive })
	cross := func(from, to net.Conn, local NetworkState) {
		data := sampleIP(local)
		for _, pos := range []int{0, 2, 6, 9, 12, 16} {
			bad := bytes.Clone(data)
			bad[pos] ^= 1
			if _, err := from.Write(bad); err != nil {
				t.Fatal(err)
			}
		}
		if _, err := from.Write(data); err != nil {
			t.Fatal(err)
		}
		got := make([]byte, len(data))
		if _, err := io.ReadFull(to, got); err != nil || !bytes.Equal(got, data) {
			t.Fatal("corrupt packet or policy leak", err)
		}
	}
	cross(left, right, a.networkState())
	cross(right, left, b.networkState())
	eventually(t, "traffic", func() bool { return a.networkState().Rx == ipMTU && a.networkState().Tx == ipMTU })
	if !a.networkCommand(x, "stop", nil) {
		t.Fatal("stop")
	}
	eventually(t, "withdraw", func() bool { return !b.networkState().Active && !b.networkState().Ready })
	for _, dev := range []net.Conn{left, right} {
		if _, err := dev.Read(make([]byte, 1)); err != io.EOF {
			t.Fatal("device not released", err)
		}
	}
	if !a.networkCommand(x, "request", nil) || !b.networkCommand(y, "request", nil) {
		t.Fatal("request after withdrawal")
	}
	eventually(t, "new consent", func() bool { return a.networkState().Ready && b.networkState().Ready })
	if a.networkState().Active || b.networkState().Active {
		t.Fatal("stale activation")
	}
	dev := mockTUN(t, b)
	if err := a.command("stop", Config{}, ""); err != nil {
		t.Fatal(err)
	}
	if err := b.command("stop", Config{}, ""); err != nil {
		t.Fatal(err)
	}
	if _, err := dev.Read(make([]byte, 1)); err != io.EOF {
		t.Fatal("leaked TUN", err)
	}
}
func platformAdapterForTest(context.Context, string, string) (io.ReadWriteCloser, error) {
	return nil, io.EOF
}
func TestIdleChatSnapshot(t *testing.T) {
	p := &panel{Engine: newEngine(unique(8))}
	p.chat(Message{ID: "first", Body: "visible-message"})
	if !bytes.Contains(p.safeState(""), []byte("visible-message")) || bytes.Contains(p.safeState("1"), []byte("visible-message")) {
		t.Fatal("unchanged transcript copied")
	}
	p.mark("first", "confirmed")
	if !bytes.Contains(p.safeState("1"), []byte("confirmed")) {
		t.Fatal("receipt missing")
	}
	p.command("clear", Config{}, "")
	if bytes.Contains(p.safeState("2"), []byte("visible-message")) {
		t.Fatal("retained transcript")
	}
	p.chat(Message{ID: "second", Body: "different-message"})
	if !bytes.Contains(p.safeState("2"), []byte("different-message")) {
		t.Fatal("wrong session cache")
	}
}

func TestLocalPanelBoundary(t *testing.T) {
	p, err := startPanel(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	defer p.shutdown()
	for _, v := range []struct {
		path, host, origin string
		status             int
	}{
		{"", "", "", 200}, {"state", "", "", 200}, {"licenses", "", "", 200}, {"exchange", "", "", 200},
		{"state", "example.invalid", "", 404}, {"state", "", "https://example.invalid", 404}, {"state?dummy", "", "", 404}, {"../", "", "", 404},
	} {
		r, _ := http.NewRequest("GET", p.url+v.path, nil)
		r.URL.Scheme, r.URL.Host = "", "" // origin-form request as received by net/http
		if v.host != "" {
			r.Host = v.host
		}
		if v.origin != "" {
			r.Header.Set("Origin", v.origin)
		}
		w := httptest.NewRecorder()
		p.server.Handler.ServeHTTP(w, r)
		if w.Code != v.status || w.Header().Get("Cache-Control") != "no-store" {
			t.Fatal(v, w.Code)
		}
		if v.path == "" && (bytes.Contains(w.Body.Bytes(), []byte("/*inline:")) || w.Header().Get("Content-Security-Policy") == "") {
			t.Fatal("asset packaging or CSP")
		}
	}
	for _, raw := range []string{"{}", "{\"Action\":\"listen\"}", "{\"Action\":\"offer\",\"Config\":{\"Mode\":\"relay\"}}", "{\"Action\":\"send\",\"Message\":\"x\"}"} {
		if p.commandHTTP([]byte(raw), "") {
			t.Fatal("unexpected action allowed")
		}
	}
}
