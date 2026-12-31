//go:build windows

package main

import (
	"bytes"
	"context"
	"crypto/tls"
	"crypto/x509"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// Reproduce a network where the edge advertises h2 but only HTTP/1.1
// responses reach the peer. Keep a poll open while posting on the same client.
func TestCoordinatorHTTPSCompatibility(t *testing.T) {
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	poll, posted := make(chan struct{}), make(chan struct{})
	const mailbox = "/v1/mail/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
	server := httptest.NewUnstartedServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.TLS == nil || r.Proto != "HTTP/1.1" {
			t.Errorf("coordinator requires HTTPS with HTTP/1.1, got %s", r.Proto)
			w.WriteHeader(http.StatusBadGateway)
			return
		}
		switch {
		case r.URL.Path == "/v1/health":
			io.WriteString(w, "orbit-coordinator/1")
		case r.URL.Path == mailbox && r.Method == http.MethodGet && r.URL.Query().Get("wait") == "15":
			close(poll)
			select {
			case <-posted:
				io.WriteString(w, "envelope")
			case <-r.Context().Done():
			}
		case r.URL.Path == mailbox && r.Method == http.MethodPost:
			close(posted)
			w.WriteHeader(http.StatusNoContent)
		default:
			http.NotFound(w, r)
		}
	}))
	server.EnableHTTP2 = true
	server.TLS = &tls.Config{NextProtos: []string{"h2", "http/1.1"}}
	server.StartTLS()
	defer server.Close()
	client := contactClient()
	defer client.CloseIdleConnections()
	roots := x509.NewCertPool()
	roots.AddCert(server.Certificate())
	client.Transport.(*http.Transport).TLSClientConfig = &tls.Config{RootCAs: roots}
	if err := contactHealth(ctx, client, server.URL); err != nil {
		t.Fatal(err)
	}
	result := make(chan error, 1)
	go func() {
		data, err := contactHTTPDo(ctx, client, server.URL+mailbox+"?wait=15", nil)
		if err == nil && string(data) != "envelope" {
			err = errContactMail
		}
		result <- err
	}()
	select {
	case <-poll:
	case err := <-result:
		t.Fatalf("poll stopped before POST: %v", err)
	case <-ctx.Done():
		t.Fatal(ctx.Err())
	}
	if _, err := contactHTTPDo(ctx, client, server.URL+mailbox, []byte("envelope")); err != nil {
		t.Fatal(err)
	}
	if err := <-result; err != nil {
		t.Fatal(err)
	}
}

func testContactRequests(t *testing.T, server string) (contactRequest, contactRequest) {
	t.Helper()
	l := contactRequest{Action: "connect", Server: server, Secret: base64.StdEncoding.EncodeToString([]byte(unique(16))), Self: strings.Repeat("a", 64), Peer: strings.Repeat("B", 64)}
	r := contactRequest{Action: "connect", Server: server, Secret: base64.StdEncoding.EncodeToString([]byte(unique(16))), Self: strings.Repeat("b", 64), Peer: strings.Repeat("A", 64)}
	for _, item := range []struct {
		local      *contactRequest
		peerSecret string
	}{{&l, r.Secret}, {&r, l.Secret}} {
		key, err := contactPrivate(item.peerSecret)
		if err != nil {
			t.Fatal(err)
		}
		item.local.Key = base64.StdEncoding.EncodeToString(key.PublicKey().Bytes())
	}
	return l, r
}

func TestContactSignals(t *testing.T) {
	l, r := testContactRequests(t, "")
	left, err := contactKeys(l)
	if err != nil {
		t.Fatal(err)
	}
	right, err := contactKeys(r)
	if err != nil {
		t.Fatal(err)
	}
	if left.leader == right.leader || left.send.address == left.recv.address || left.recv.address != right.send.address || left.send.address != right.recv.address {
		t.Fatal("direction or mailbox")
	}
	wrong := l
	wrong.Peer = strings.Repeat("c", 64)
	unrelated, err := contactKeys(wrong)
	if err != nil || unrelated.send.address == left.send.address {
		t.Fatal("peer ID not bound")
	}
	bad := l
	bad.Key = base64.StdEncoding.EncodeToString(make([]byte, 32))
	if _, err := contactKeys(bad); err == nil {
		t.Fatal("invalid contact key")
	}
	m := contactPacket{Kind: "hello", At: 12345, Nonce: unique(16), Seq: 1, Data: "private test signal"}
	raw := left.send.encode(m)
	if bytes.Contains(raw, []byte(m.Data)) || bytes.Equal(raw, left.send.encode(m)) {
		t.Fatal("missing signal encryption or nonce")
	}
	seen := make(contactHistory)
	for _, other := range []contactBox{left.recv, unrelated.send} {
		if _, err := other.decode(raw, seen, m.At); err == nil {
			t.Fatal("reflection or wrong pair")
		}
	}
	badData := bytes.Clone(raw)
	badData[len(badData)-1] ^= 1
	if _, err := right.recv.decode(badData, seen, m.At); err == nil {
		t.Fatal("modified envelope")
	}
	if _, err := right.recv.decode(raw, seen, m.At+301); err == nil {
		t.Fatal("expired envelope")
	}
	if got, err := right.recv.decode(raw, seen, m.At); err != nil || got != m {
		t.Fatal("could not read envelope")
	}
	if got, _ := right.recv.decode(raw, seen, m.At); got.Kind != "" {
		t.Fatal("replayed envelope accepted")
	}
}

func newContactTestPanel(t *testing.T, group bool) *panel {
	p, err := startPanelMode(t.TempDir(), group)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(p.shutdown)
	return p
}

func doContactTest(t *testing.T, p *panel, r contactRequest) contactStatus {
	t.Helper()
	req, err := http.NewRequest(http.MethodPost, p.url+"contact", bytes.NewReader(pack(r)))
	if err != nil {
		t.Fatal(err)
	}
	req.Header.Set("X-Orbit-Contact", "1")
	req.Header.Set("Content-Type", "application/json; charset=utf-8")
	res, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal("loopback contact request", err)
	}
	defer res.Body.Close()
	var s contactStatus
	if res.StatusCode != 200 || json.NewDecoder(res.Body).Decode(&s) != nil {
		t.Fatal("contact result", res.StatusCode)
	}
	return s
}

func TestContactIsolation(t *testing.T) {
	direct, group := newContactTestPanel(t, false), newContactTestPanel(t, true)
	for _, header := range []string{"Origin", "Sec-Fetch-Site", "Referer", "Sec-Fetch-Mode", "missing", "group"} {
		p := direct
		if header == "group" {
			p = group
		}
		req, _ := http.NewRequest("POST", p.url+"contact", strings.NewReader("{}"))
		req.Header.Set("Content-Type", "application/json")
		if header != "missing" {
			req.Header.Set("X-Orbit-Contact", "1")
		}
		if header == "Origin" {
			req.Header.Set("Origin", "http://"+req.Host)
		} else if header != "group" {
			req.Header.Set(header, "same-origin")
		}
		res, err := http.DefaultClient.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		res.Body.Close()
		if res.StatusCode != 404 {
			t.Fatalf("contact available to %s (%d)", header, res.StatusCode)
		}
	}
	for _, raw := range []string{"", "http://example.test", "http://192.168.1.1", "https://example.test/a", "https://user@example.test", "https://example.test?arg", "https://example.test#", "https://example.test:0", "https://example.test:65536"} {
		if _, err := contactOrigin(raw); err == nil {
			t.Fatal("unsafe origin", raw)
		}
	}
	for _, raw := range []string{"http://127.0.0.1:1234", "http://[::1]:8443", "https://orbit.example.test/", "https://example.test:443"} {
		if _, err := contactOrigin(raw); err != nil {
			t.Fatal("valid origin rejected", raw)
		}
	}
	redirected := atomic.Bool{}
	redirect := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/other" {
			redirected.Store(true)
		}
		http.Redirect(w, r, "/other", http.StatusTemporaryRedirect)
	}))
	defer redirect.Close()
	if s := doContactTest(t, direct, contactRequest{Action: "check", Server: redirect.URL}); s.OK || redirected.Load() {
		t.Fatal("coordinator redirect followed")
	}
	if s := doContactTest(t, direct, contactRequest{Action: "key", Secret: "bad"}); s.OK || s.Key != "" {
		t.Fatal("invalid private key")
	}
}

// Queue opaque data, just like the standalone server. The broker has no
// access to panel URLs, contact secrets, decoded messages or connection state.
func testMailbox(t *testing.T, requests *atomic.Int64) *httptest.Server {
	var boxes sync.Map
	s := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		requests.Add(1)
		if r.URL.Path == "/v1/health" && r.Method == "GET" {
			io.WriteString(w, "orbit-coordinator/1\n")
			return
		}
		key, ok := strings.CutPrefix(r.URL.Path, "/v1/mail/")
		if _, err := hex.DecodeString(key); !ok || len(key) != 64 || strings.ToLower(key) != key || err != nil {
			t.Error("wrong mailbox address")
			w.WriteHeader(400)
			return
		}
		v, _ := boxes.LoadOrStore(key, make(chan []byte, 32))
		box := v.(chan []byte)
		if r.Method == "POST" {
			data, err := io.ReadAll(r.Body)
			if err != nil || len(data) == 0 || len(data) > 65536 || r.Header.Get("Content-Type") != "application/octet-stream" {
				t.Error("wrong mailbox POST")
				w.WriteHeader(400)
				return
			}
			for _, bad := range []string{"ORB3.", "ANS3.", "candidate:", strings.Repeat("a", 64), "hello", "proof"} {
				if bytes.Contains(data, []byte(bad)) {
					t.Error("plaintext in mailbox")
				}
			}
			select {
			case box <- data:
				w.WriteHeader(204)
			default:
				w.WriteHeader(429)
			}
			return
		}
		if r.Method != "GET" || r.URL.RawQuery != "wait=15" {
			t.Error("incorrect poll")
			w.WriteHeader(400)
			return
		}
		select {
		case data := <-box:
			w.Write(data)
		case <-r.Context().Done():
		case <-time.After(15 * time.Second):
			w.WriteHeader(204)
		}
	}))
	t.Cleanup(s.Close)
	return s
}

func TestContactConnectionAndRecovery(t *testing.T) {
	var requests atomic.Int64
	s := testMailbox(t, &requests)
	exerciseContactPair(t, s.URL, "", &requests)
}

func TestContactSTUN(t *testing.T) {
	var requests atomic.Int64
	s := testMailbox(t, &requests)
	exerciseContactPair(t, s.URL, localPathSTUN(t), &requests)
}

func TestContactWithCoordinator(t *testing.T) {
	raw := os.Getenv("ORBIT_TEST_COORDINATOR")
	if raw == "" {
		t.Skip("set ORBIT_TEST_COORDINATOR to the loopback HTTP address of a test coordinator")
	}
	server, err := contactOrigin(raw)
	if err != nil || !strings.HasPrefix(server, "http://") {
		t.Fatal("only loopback HTTP servers can be tested")
	}
	exerciseContactPair(t, server, localPathSTUN(t), &atomic.Int64{})
}

func exerciseContactPair(t *testing.T, server, stun string, requests *atomic.Int64) {
	a, b := newContactTestPanel(t, false), newContactTestPanel(t, false)
	l, r := testContactRequests(t, server)
	l.Stun, r.Stun = stun, stun
	if got := doContactTest(t, a, contactRequest{Action: "key", Secret: l.Secret}); !got.OK || got.Key != r.Key {
		t.Fatal("public key")
	}
	if got := doContactTest(t, a, contactRequest{Action: "check", Server: l.Server}); !got.OK {
		t.Fatal(got.Detail)
	}
	if got := doContactTest(t, a, l); !got.OK || got.Phase != "waiting" {
		t.Fatal("waiting", got.Detail)
	}
	if a.commandHTTP([]byte("{\"Action\":\"offer\",\"Config\":{\"Mode\":\"direct-rtc\"}}"), "") {
		t.Fatal("manual flow replaced active contact")
	}
	if got := doContactTest(t, b, r); !got.OK {
		t.Fatal(got.Detail)
	}
	status := contactRequest{Action: "status"}
	waitPair := func(old string) string {
		deadline := time.Now().Add(25 * time.Second)
		var x, y contactStatus
		for time.Now().Before(deadline) {
			x, y = doContactTest(t, a, status), doContactTest(t, b, status)
			if x.Phase == "online" && y.Phase == "online" && x.Session != old {
				if x.Peer != l.Peer || y.Peer != r.Peer || x.Platform != "windows" || y.Platform != "windows" || len(x.Session) != 24 || len(y.Session) != 24 {
					t.Fatal("bad contact identity")
				}
				left, _ := a.nativeInfo()
				right, _ := b.nativeInfo()
				if left.Ready && right.Ready && left.Binding == right.Binding && left.Session == x.Session && right.Session == y.Session {
					return x.Session
				}
			}
			time.Sleep(80 * time.Millisecond)
		}
		t.Fatal("pair did not connect", x.Phase, x.Detail, y.Phase, y.Detail)
		return ""
	}
	first := waitPair("")
	if stun != "" {
		for _, p := range []*panel{a, b} {
			p.mu.Lock()
			ice := p.view.Rows[0].ICE
			verified := ice != nil && ice.LocalSrflx != 0 && ice.RemoteSrflx != 0 && ice.Selected != "" && ice.Extended == (p == b)
			p.mu.Unlock()
			if !verified {
				t.Fatal("no STUN evidence on verified contact")
			}
		}
	}
	before := requests.Load()
	if !a.commandHTTP([]byte("{\"Action\":\"send\",\"Message\":\"hello world\"}"), first) {
		t.Fatal("chat unavailable")
	}
	delivered := false
	for i := 0; i < 60; i++ {
		b.mu.Lock()
		delivered = len(b.view.Chat) > 0 && b.view.Chat[0].Body == "hello world"
		b.mu.Unlock()
		if delivered {
			break
		}
		time.Sleep(50 * time.Millisecond)
	}
	if !delivered || requests.Load() != before {
		t.Fatal("message not delivered independently of server")
	}
	// Lose both physical links while retaining the two contact controllers.
	a.Engine.command("stop", Config{}, "")
	b.Engine.command("stop", Config{}, "")
	waitPair(first)
	if !a.commandHTTP([]byte("{\"Action\":\"stop\"}"), "") || doContactTest(t, a, status).Phase != "off" {
		t.Fatal("webview hangup did not release controller")
	}
	if got := doContactTest(t, b, contactRequest{Action: "stop"}); !got.OK || got.Phase != "off" {
		t.Fatal("native stop did not release controller")
	}
	if !a.commandHTTP([]byte("{\"Action\":\"offer\",\"Config\":{\"Mode\":\"direct-rtc\"}}"), "") {
		t.Fatal("manual offer")
	}
	if got := doContactTest(t, a, l); got.OK {
		t.Fatal("active manual flow replaced")
	}
	doContactTest(t, a, contactRequest{Action: "stop"})
	a.mu.Lock()
	running := a.view.Running
	a.mu.Unlock()
	if !running {
		t.Fatal("manual offer cancelled by contact stop")
	}
}

func TestContactCancelPending(t *testing.T) {
	var requests atomic.Int64
	s := testMailbox(t, &requests)
	p := newContactTestPanel(t, false)
	_, r := testContactRequests(t, s.URL)
	if !doContactTest(t, p, r).OK {
		t.Fatal("contact startup")
	}
	for i := 0; i < 80 && requests.Load() < 2; i++ {
		time.Sleep(20 * time.Millisecond)
	}
	if requests.Load() < 2 {
		t.Fatal("missing long poll")
	}
	p.muPanel.Lock()
	owned := p.contact
	p.muPanel.Unlock()
	p.shutdown()
	if owned.ctx.Err() != context.Canceled || owned.command("offer", "") == nil {
		t.Fatal("late takeover after shutdown")
	}
}
