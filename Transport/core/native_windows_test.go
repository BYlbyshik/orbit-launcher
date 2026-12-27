//go:build windows

package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net"
	"net/http"
	"strings"
	"testing"
	"time"

	"github.com/pion/logging"
	"github.com/pion/turn/v4"
	"github.com/pion/webrtc/v4"
)

type nativeTestClient struct {
	t      *testing.T
	http   *http.Client
	root   string
	status nativeStatus
}

func (c *nativeTestClient) do(method, path, session string, b []byte, expect int) []byte {
	c.t.Helper()
	req, err := http.NewRequest(method, c.root+"native"+path, bytes.NewReader(b))
	if err != nil {
		c.t.Fatal("native URL")
	}
	req.Header.Set("X-Orbit-Session", session)
	if path == "/turn" {
		req.Close = true
	}
	req.Header.Set("Content-Type", "application/octet-stream")
	resp, err := c.http.Do(req)
	if err != nil {
		c.t.Fatal("native loopback request")
	}
	defer resp.Body.Close()
	data, err := io.ReadAll(resp.Body)
	if err != nil || resp.StatusCode != expect {
		c.t.Fatalf("native%s %s %d expected %d", path, method, resp.StatusCode, expect)
	}
	return data
}

func nativeClient(t *testing.T, root string) *nativeTestClient {
	client := &http.Client{Timeout: 14 * time.Second, Transport: &http.Transport{Proxy: nil}}
	t.Cleanup(client.CloseIdleConnections)
	c := &nativeTestClient{t: t, root: root, http: client}
	eventually(t, "native ready", func() bool {
		return json.Unmarshal(c.do("GET", "", "", nil, 200), &c.status) == nil && c.status.Ready
	})
	if !validGroupID(c.status.Session) || len(c.status.Binding) != 64 {
		t.Fatal("missing proof or session")
	}
	return c
}

func (c *nativeTestClient) turn() nativeTURN {
	c.t.Helper()
	var info nativeTURN
	if json.Unmarshal(c.do("POST", "/turn", c.status.Session, nil, 200), &info) != nil ||
		!strings.HasPrefix(info.Url, "turn:127.0.0.1:") || !strings.HasSuffix(info.Url, "?transport=udp") ||
		info.Username == "" || info.Credential == "" || info.LocalIP == info.PeerIP {
		c.t.Fatal("invalid local TURN endpoint")
	}
	return info
}

func testAllocation(t *testing.T, info nativeTURN, invalid bool) (*turn.Client, net.PacketConn) {
	t.Helper()
	pc, err := net.ListenPacket("udp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { pc.Close() })
	addr := strings.TrimSuffix(strings.TrimPrefix(info.Url, "turn:"), "?transport=udp")
	logger := logging.NewDefaultLoggerFactory()
	logger.DefaultLogLevel = logging.LogLevelDisabled
	client, err := turn.NewClient(&turn.ClientConfig{TURNServerAddr: addr, Username: info.Username, Password: info.Credential, Realm: "orbit", Conn: pc, RTO: 10 * time.Millisecond, LoggerFactory: logger})
	if err != nil {
		t.Fatal("create TURN client")
	}
	t.Cleanup(client.Close)
	if client.Listen() != nil {
		t.Fatal("TURN listen")
	}
	relay, err := client.Allocate()
	if invalid {
		if err == nil {
			relay.Close()
			t.Fatal("accepted other pair endpoint credentials")
		}
		return nil, nil
	}
	if err != nil {
		t.Fatal("TURN allocate", err)
	}
	t.Cleanup(func() { relay.Close() })
	local, ok := relay.LocalAddr().(*net.UDPAddr)
	if !ok || local.IP.String() != info.LocalIP || local.Port < nativePortBase || local.Port > 65535 {
		t.Fatal("wrong ICE candidate")
	}
	return client, relay
}

func exerciseNativePair(t *testing.T, left, right string) {
	a, b := nativeClient(t, left), nativeClient(t, right)
	if a.status.Binding != b.status.Binding || a.status.Session == b.status.Session {
		t.Fatal("binding or session mismatch")
	}
	for _, header := range []string{"Origin", "Referer", "Sec-Fetch-Site", "Sec-Fetch-Mode"} {
		req, _ := http.NewRequest("POST", left+"native/turn", nil)
		req.Header.Set("X-Orbit-Session", a.status.Session)
		req.Header.Set(header, "same-origin")
		resp, err := a.http.Do(req)
		if err != nil {
			t.Fatal("browser check")
		}
		resp.Body.Close()
		if resp.StatusCode == 200 {
			t.Fatal("TURN config exposed to browser", header)
		}
	}
	a.do("POST", "/turn", b.status.Session, nil, 410)
	a.do("GET", "/inbox", b.status.Session, nil, 410)
	a.do("POST", "", a.status.Session, nil, 400)
	a.do("POST", "", a.status.Session, make([]byte, nativeMax+1), 400)
	data := bytes.Repeat([]byte{0, 255, 1, 125}, nativeMax/4)
	a.do("POST", "", a.status.Session, data, 204)
	if !bytes.Equal(b.do("GET", "/inbox", b.status.Session, nil, 200), data) {
		t.Fatal("64KiB payload")
	}
	for i := 0; i < nativeWindow; i++ {
		b.do("POST", "", b.status.Session, []byte{byte(i)}, 204)
	}
	b.do("POST", "", b.status.Session, []byte{99}, 429)
	for i := 0; i < nativeWindow; i++ {
		if !bytes.Equal(a.do("GET", "/inbox", a.status.Session, nil, 200), []byte{byte(i)}) {
			t.Fatal("ordering")
		}
	}
	x, y := a.turn(), b.turn()
	if x.LocalIP != y.PeerIP || x.PeerIP != y.LocalIP || x.Credential == y.Credential || a.turn() != x {
		t.Fatal("TURN identity mismatch")
	}
	for i := 0; i < 8; i++ {
		var again nativeTURN
		if json.Unmarshal(a.do("POST", "/turn", a.status.Session, []byte("{}"), 200), &again) != nil || x != again {
			t.Fatal("session changed during ICE restart")
		}
	}
	wrong := x
	wrong.Credential = y.Credential
	testAllocation(t, wrong, true)
	xc, xr := testAllocation(t, x, false)
	yc, yr := testAllocation(t, y, false)
	if xc.CreatePermission(&net.UDPAddr{IP: net.IPv4(127, 0, 0, 1), Port: 49152}) == nil {
		t.Fatal("loopback permission")
	}
	if err := xc.CreatePermission(yr.LocalAddr()); err != nil {
		t.Fatal("local permission", err)
	}
	if err := yc.CreatePermission(xr.LocalAddr()); err != nil {
		t.Fatal("peer permission", err)
	}
	round := func(src, dst net.PacketConn, seq byte) {
		t.Helper()
		packet := bytes.Repeat([]byte{0x80, 0x6f, 0, seq}, 300)
		buf := make([]byte, 1600)
		dst.SetReadDeadline(time.Now().Add(4 * time.Second))
		// Before ChannelBind completes, Pion includes the SendIndication envelope in n.
		if n, err := src.WriteTo(packet, dst.LocalAddr()); err != nil || n < len(packet) {
			t.Fatal("write RTP", err)
		}
		n, addr, err := dst.ReadFrom(buf)
		if err != nil || addr.String() != src.LocalAddr().String() || !bytes.Equal(packet, buf[:n]) {
			t.Fatal("read RTP", err)
		}
	}
	round(xr, yr, 1)
	round(yr, xr, 2)
	round(xr, yr, 3)
	round(yr, xr, 4)
}

func TestOrbitNativeOverVerifiedPair(t *testing.T) {
	a, b := pairForIP(t)
	t.Run("Native", func(t *testing.T) { exerciseNativePair(t, a.url, b.url) })
	a.mu.Lock()
	n := a.ext.native
	a.mu.Unlock()
	if n == nil {
		t.Fatal("native port absent")
	}
	if err := a.command("stop", Config{}, ""); err != nil {
		t.Fatal("stop")
	}
	eventually(t, "native cleanup", func() bool {
		n.mu.Lock()
		defer n.mu.Unlock()
		return n.ctx.Err() != nil && n.relay == nil
	})
}

// Exercise real relay-only ICE, DTLS and SCTP over an established encrypted
// pair. Neither end is allowed a host candidate or any external STUN service.
func TestOrbitNativeRelayOnlyWebRTC(t *testing.T) {
	a, b := pairForIP(t)
	open := func(p *panel) *webrtc.PeerConnection {
		info := nativeClient(t, p.url).turn()
		pc, err := webrtc.NewPeerConnection(webrtc.Configuration{
			ICETransportPolicy: webrtc.ICETransportPolicyRelay,
			ICEServers:         []webrtc.ICEServer{{URLs: []string{info.Url}, Username: info.Username, Credential: info.Credential}},
		})
		if err != nil {
			t.Fatal("new relay WebRTC", err)
		}
		t.Cleanup(func() { pc.Close() })
		return pc
	}
	x, y := open(a), open(b)
	received := make(chan string, 1)
	y.OnDataChannel(func(ch *webrtc.DataChannel) {
		ch.OnMessage(func(m webrtc.DataChannelMessage) { received <- string(m.Data) })
	})
	ch, err := x.CreateDataChannel("native", nil)
	if err != nil {
		t.Fatal("channel", err)
	}
	ch.OnOpen(func() {
		if ch.SendText("pair") != nil {
			received <- "failed"
		}
	})
	exchange := func(from, to *webrtc.PeerConnection, offer bool) {
		var d webrtc.SessionDescription
		var err error
		if offer {
			d, err = from.CreateOffer(nil)
		} else {
			d, err = from.CreateAnswer(nil)
		}
		if err != nil {
			t.Fatal("description", err)
		}
		done := webrtc.GatheringCompletePromise(from)
		if from.SetLocalDescription(d) != nil {
			t.Fatal("local description")
		}
		select {
		case <-done:
		case <-time.After(5 * time.Second):
			t.Fatal("relay gathering")
		}
		desc := *from.LocalDescription()
		if !strings.Contains(desc.SDP, " typ relay") || strings.Contains(desc.SDP, " typ host") {
			t.Fatal("relay-only ICE required")
		}
		if to.SetRemoteDescription(desc) != nil {
			t.Fatal("remote description")
		}
	}
	exchange(x, y, true)
	exchange(y, x, false)
	select {
	case got := <-received:
		if got != "pair" {
			t.Fatal("relay payload")
		}
	case <-time.After(8 * time.Second):
		t.Fatal("native relay-only peer connection failed")
	}
}

func TestOrbitNativeBinding(t *testing.T) {
	left, right := newNative(context.Background(), 0), newNative(context.Background(), 1)
	defer left.close()
	defer right.close()
	local, peer := unique(12), unique(12)
	left.bind("secret", "same", local, peer)
	right.bind("secret", "same", peer, local)
	if left.binding == "" || left.binding != right.binding {
		t.Fatal("pair binding")
	}
	other := newNative(context.Background(), 0)
	defer other.close()
	other.bind("secret", "same", unique(12), peer)
	if left.binding == other.binding {
		t.Fatal("binding replay across reconnects")
	}
}
