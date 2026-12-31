package main

import (
	"bytes"
	"context"
	"fmt"
	"io"
	"net/http/httptest"
	"net/netip"
	"strings"
	"sync"
	"testing"
	"time"
)

var (
	boxA = "/v1/mail/" + strings.Repeat("a", 64)
	boxB = "/v1/mail/" + strings.Repeat("b", 64)
)

func request(t *testing.T, x *exchange, method, path string, body []byte, want int, headers ...string) []byte {
	t.Helper()
	r := httptest.NewRequest(method, path, bytes.NewReader(body))
	for i := 0; i < len(headers); i += 2 {
		r.Header.Add(headers[i], headers[i+1])
	}
	w := httptest.NewRecorder()
	x.ServeHTTP(w, r)
	if w.Code != want || w.Header().Get("Cache-Control") != "no-store" || w.Header().Get("Location") != "" {
		t.Fatalf("%s %s: got %d %v, want %d", method, path, w.Code, w.Header(), want)
	}
	if want != 200 && w.Body.Len() != 0 {
		t.Fatal("unexpected response body")
	}
	if (want == 429 || want == 503) && w.Header().Get("Retry-After") == "" {
		t.Fatal("missing backoff")
	}
	return w.Body.Bytes()
}

func TestHTTPContract(t *testing.T) {
	x := newExchange(defaults(), false)
	if string(request(t, x, "GET", "/v1/health", nil, 200)) != health {
		t.Fatal("health body")
	}
	request(t, x, "POST", "/v1/health", nil, 405)
	request(t, x, "OPTIONS", boxA, nil, 405)
	for _, path := range []string{"/", "/v1/mail/", "/v1/mail/../v1/health", boxA + "1", boxA[:len(boxA)-1], boxA + "/", "/v1/mail/" + strings.Repeat("F", 64), "/v1/mail/" + strings.Repeat("g", 64)} {
		request(t, x, "GET", path, nil, 404)
	}
	for _, suffix := range []string{"?wait=26", "?wait=0&wait=1", "?wait=-1", "?wait", "?wait=+1", "?wait=1.5", "?", "?token=a"} {
		request(t, x, "GET", boxA+suffix, nil, 400)
	}
	request(t, x, "GET", boxA, []byte("x"), 400)
	request(t, x, "GET", boxA+"?wait=0", nil, 204)
	request(t, x, "POST", boxA, nil, 400)
	request(t, x, "POST", boxA+"?wait=1", []byte("x"), 400)
	request(t, x, "POST", boxA, []byte("x"), 400, "Content-Encoding", "gzip")
	request(t, x, "POST", boxA, []byte("x"), 403, "Origin", "https://example.org")
	request(t, x, "GET", boxA, nil, 403, "Sec-Fetch-Site", "cross-site")
	request(t, x, "POST", boxA, make([]byte, maxMessage+1), 413)
	r := httptest.NewRequest("POST", boxA, io.NopCloser(bytes.NewReader(make([]byte, maxMessage+1))))
	r.ContentLength = -1
	w := httptest.NewRecorder()
	x.ServeHTTP(w, r)
	if w.Code != 413 {
		t.Fatal("unbounded chunked body")
	}
	if len(x.boxes) != 0 || x.active != 0 {
		t.Fatal("invalid input retained")
	}
	for _, p := range [][]byte{{0}, []byte{0, 255, 1}, bytes.Repeat([]byte{9}, maxMessage)} {
		request(t, x, "POST", boxA, p, 204)
	}
	request(t, x, "GET", boxB, nil, 204)
	for _, p := range [][]byte{{0}, []byte{0, 255, 1}, bytes.Repeat([]byte{9}, maxMessage)} {
		if !bytes.Equal(request(t, x, "GET", boxA+"?wait=25", nil, 200), p) {
			t.Fatal("lost order or damaged payload")
		}
	}
	request(t, x, "GET", boxA, nil, 204)
	if len(x.boxes) != 0 || x.bytes != 0 || x.messages != 0 || x.active != 0 {
		t.Fatal("empty mailbox retained")
	}
}

func TestExpiryCapacityAndRates(t *testing.T) {
	l := defaults()
	l.bytes = 5
	l.perBox = 2
	l.messages = 3
	x := newExchange(l, false)
	now := time.Now()
	x.now = func() time.Time { return now }
	request(t, x, "POST", boxA, []byte("abc"), 204)
	now = now.Add(30 * time.Second)
	request(t, x, "POST", boxA, []byte("de"), 204)
	request(t, x, "POST", boxA, []byte("x"), 429)
	request(t, x, "POST", boxB, []byte("x"), 503)
	now = now.Add(30 * time.Second)
	if string(request(t, x, "GET", boxA, nil, 200)) != "de" {
		t.Fatal("expired envelope delivered")
	}
	request(t, x, "POST", boxA, []byte("1"), 204)
	request(t, x, "POST", boxA, []byte("2"), 204)
	request(t, x, "POST", boxB, []byte("3"), 204)
	request(t, x, "POST", boxB, []byte("4"), 503)
	now = now.Add(sourceTTL)
	x.sweep()
	if len(x.boxes)+len(x.sources)+x.bytes+x.messages != 0 {
		t.Fatal("expiry sweep failed")
	}
	x.limits.burst = 2
	x.limits.rate = 1
	request(t, x, "GET", boxA, nil, 204)
	request(t, x, "GET", boxA, nil, 204)
	request(t, x, "GET", boxA, nil, 429, "X-Orbit-Client-IP", "127.0.0.1")
	now = now.Add(time.Second)
	request(t, x, "GET", boxA, nil, 204)
}

func TestSourceLimits(t *testing.T) {
	l := defaults()
	l.active = 8
	l.perIP = 2
	x := newExchange(l, false)
	var active []*source
	for i := 0; i < 7; i++ {
		ip := netip.MustParseAddr(fmt.Sprintf("2001:db8:%d::1", i))
		s, status := x.admit(ip, true)
		if status != 0 {
			t.Fatal(status)
		}
		active = append(active, s)
		if i == 0 {
			s, status = x.admit(netip.MustParseAddr("2001:db8::2"), true)
			if status != 0 {
				t.Fatal(status)
			}
			if _, status = x.admit(netip.MustParseAddr("2001:db8::3"), true); status != 429 {
				t.Fatal("IPv6 limiter bypass")
			}
			x.done(s)
		}
	}
	ip := netip.MustParseAddr("192.0.2.1")
	if _, status := x.admit(ip, true); status != 503 {
		t.Fatal("no room reserved for senders")
	}
	last, status := x.admit(ip, false)
	if status != 0 {
		t.Fatal(status)
	}
	for _, s := range append(active, last) {
		x.done(s)
	}
	if x.active != 0 {
		t.Fatal("request accounting")
	}
}

func TestTrustedLocalProxy(t *testing.T) {
	x := newExchange(defaults(), true)
	for _, tc := range []struct {
		peer, header string
		want         int
	}{
		{"127.0.0.1:42", "", 403},
		{"127.0.0.1:42", "192.0.2.3, 10.1.2.3", 403},
		{"192.0.2.3:42", "192.0.2.1", 403},
		{"[::1]:42", "192.0.2.1", 204},
		{"127.0.0.1:42", "2001:db8::2", 204},
	} {
		r := httptest.NewRequest("GET", boxA, nil)
		r.RemoteAddr = tc.peer
		if tc.header != "" {
			r.Header.Set("X-Orbit-Client-IP", tc.header)
		}
		w := httptest.NewRecorder()
		x.ServeHTTP(w, r)
		if w.Code != tc.want {
			t.Fatal(w.Code)
		}
	}
	if len(x.sources) != 2 {
		t.Fatal("source IP accounting")
	}
}

func TestRequirePublicTLS(t *testing.T) {
	c := config{limits: defaults(), listen: "127.0.0.1:0"}
	if err := c.validate(); err != nil {
		t.Fatal(err)
	}
	for _, listen := range []string{":8787", "0.0.0.0:8787", "[::]:8787", "localhost:8787", "192.168.0.2:8787"} {
		c.listen = listen
		if c.validate() == nil {
			t.Fatal("accepted invalid bind", listen)
		}
	}
	c.cert = "chain.pem"
	if c.validate() == nil {
		t.Fatal("unpaired cert")
	}
	c.key = "server.key"
	if c.validate() != nil {
		t.Fatal("invalid TLS bind")
	}
	c.proxy = true
	if c.validate() == nil {
		t.Fatal("nonlocal proxy bind")
	}
}

func waitForReaders(t *testing.T, x *exchange, n int) {
	t.Helper()
	end := time.Now().Add(4 * time.Second)
	for time.Now().Before(end) {
		x.mu.Lock()
		readers := 0
		for _, b := range x.boxes {
			readers += b.waiters
		}
		x.mu.Unlock()
		if readers == n {
			return
		}
		time.Sleep(5 * time.Millisecond)
	}
	t.Fatalf("waiting for %d polls", n)
}

func TestLongPollIsolation(t *testing.T) {
	x := newExchange(defaults(), false)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	var id boxID
	var wg sync.WaitGroup
	replies := make(chan string, waiterLimit)
	for range waiterLimit {
		wg.Add(1)
		go func() {
			defer wg.Done()
			p, _ := x.take(ctx, id, 3*time.Second)
			if len(p) > 0 {
				replies <- string(p)
			}
		}()
	}
	waitForReaders(t, x, waiterLimit)
	if _, status := x.take(ctx, id, time.Second); status != 429 {
		t.Fatal("waiter limit")
	}
	x.post(id, []byte("one"))
	waitForReaders(t, x, waiterLimit-1)
	cancel()
	wg.Wait()
	if len(replies) != 1 || <-replies != "one" {
		t.Fatal("one envelope delivered multiple times")
	}
	if len(x.boxes) != 0 {
		t.Fatal("long poll leak")
	}
	if _, status := x.take(context.Background(), id, 20*time.Millisecond); status != 204 {
		t.Fatal("timeout status")
	}
}

func TestConcurrentHTTPSMail(t *testing.T) {
	for _, version := range []int{1, 2} {
		t.Run(fmt.Sprintf("HTTP-%d", version), func(t *testing.T) {
			concurrentMail(t, version)
		})
	}
}

func concurrentMail(t *testing.T, version int) {
	t.Helper()
	x := newExchange(defaults(), false)
	server := httptest.NewUnstartedServer(x)
	server.Config = (&config{limits: defaults()}).server(context.Background(), x)
	server.EnableHTTP2 = version == 2
	// httptest calls Serve with a TLS listener instead of ServeTLS. Its
	// ALPN advertisement must match the server's protocol configuration.
	if server.EnableHTTP2 {
		server.Config.TLSConfig.NextProtos = []string{"h2"}
	}
	server.TLS = server.Config.TLSConfig
	server.StartTLS()
	defer server.Close()
	client := server.Client()
	client.Timeout = 6 * time.Second
	const n = 32
	result := make(chan error, n)
	url := func(i int) string { return fmt.Sprintf("%s/v1/mail/%064x", server.URL, i) }
	for i := range n {
		go func() {
			response, err := client.Get(url(i) + "?wait=5")
			if err == nil {
				defer response.Body.Close()
				p, readErr := io.ReadAll(response.Body)
				if readErr != nil || response.ProtoMajor != version || response.StatusCode != 200 || !bytes.Equal(p, []byte{byte(i), 255}) {
					err = fmt.Errorf("mail %d got %s status %d with %v bytes, %v", i, response.Proto, response.StatusCode, len(p), readErr)
				}
			}
			result <- err
		}()
	}
	waitForReaders(t, x, n)
	for i := range n {
		w, err := client.Post(url(i), "application/octet-stream", bytes.NewReader([]byte{byte(i), 255}))
		if err != nil {
			t.Fatal(err)
		}
		w.Body.Close()
		if w.StatusCode != 204 {
			t.Fatal(w.StatusCode)
		}
	}
	for range n {
		if err := <-result; err != nil {
			t.Fatal(err)
		}
	}
}
