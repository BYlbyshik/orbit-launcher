//go:build windows

package main

import (
	"context"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"strconv"
	"testing"
	"time"

	"github.com/noisysockets/netstack/pkg/tcpip"
	"github.com/noisysockets/netstack/pkg/tcpip/adapters/gonet"
	"github.com/noisysockets/netstack/pkg/tcpip/network/ipv4"
)

func TestMobilePortRequestScope(t *testing.T) {
	const host = "127.0.0.1:5000"
	const prefix = "/10.215.1.2:8080/"
	for _, tt := range []struct{ method, path, key, value string }{
		{"GET", "/", "", ""},
		{"GET", "/10.215.1.3:8080/", "", ""},
		{"GET", "/10.215.1.2:8081/", "", ""},
		{"GET", "/10.215.1.2%3A8080/", "", ""},
		{"GET", "/10.215.1.2%3A8080", "", ""},
		{"GET", "/10.215.1.2:8080", "Host", "localhost:5001"},
		{"GET", "/10.215.1.2:8080", "Host", "localhost.invalid:5000"},
		{"GET", "/10.215.1.2:8080", "Host", "localhost.:5000"},
		{"GET", "/10.215.1.2:8080", "Origin", "http://localhost:5000"},
		{"GET", "/10.215.1.2:8080", "Sec-Fetch-Site", "cross-site"},
		{"GET", "/10.215.1.2:8080", "Proxy-Authorization", "secret"},
		{"GET", "http://" + host + prefix, "", ""},
		{"GET", prefix + "/elsewhere", "", ""},
		{"GET", prefix + "%2e%2e/service", "", ""},
		{"GET", prefix + "%5cother", "", ""},
		{"TRACE", prefix, "", ""},
		{"GET", prefix, "Host", "elsewhere.invalid:5000"},
		{"GET", prefix, "Origin", "http://127.0.0.1:5001"},
		{"GET", prefix, "Origin", "null"},
		{"GET", prefix, "Sec-Fetch-Site", "cross-site"},
		{"GET", prefix, "Sec-Fetch-Site", "same-site"},
		{"GET", prefix, "Referer", "https://elsewhere.invalid"},
		{"GET", prefix, "Proxy-Authorization", "secret"},
		{"GET", prefix, "Upgrade", "websocket"},
	} {
		r := httptest.NewRequest(tt.method, tt.path, nil)
		r.Host = host
		if tt.key == "Host" {
			r.Host = tt.value
		} else if tt.key != "" {
			r.Header.Set(tt.key, tt.value)
		}
		if portBrowserRequest(r, host, prefix) {
			t.Errorf("unscoped request accepted: %v", tt)
		}
	}
}

// Simulate the remote peer's OS TCP stack entirely in memory. All HTTP
// responses must travel over authenticated mock group packets to reach us.
func serveMockPort(t *testing.T, d *mockGroupDevice, subnet byte) {
	t.Helper()
	remote := groupIP(subnet, 2)
	s := newPortStack(remote, groupIP(subnet, 1))
	if s == nil {
		t.Fatal("upstream stack")
	}
	socket, err := gonet.ListenTCP(s.stack, tcpip.FullAddress{NIC: 1, Addr: tcpip.AddrFrom4(remote.As4()), Port: 8080}, ipv4.ProtocolNumber)
	if err != nil {
		t.Fatal(err)
	}
	ctx, stop := context.WithCancel(context.Background())
	server := &http.Server{Handler: http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Host != remote.String()+":8080" || r.Header.Get("Cookie") != "" || r.Header.Get("Proxy-Authorization") != "" ||
			r.Header.Get("Authorization") != "" || r.Header.Get("X-API-Key") != "" {
			w.WriteHeader(400)
			return
		}
		switch r.URL.Path {
		case "/external":
			w.Header().Set("Location", "https://elsewhere.invalid")
			w.WriteHeader(302)
		case "/internal":
			w.Header().Set("Location", "http://"+r.Host+"/hello%20orbit?q=1#view")
			w.WriteHeader(302)
		case "/relative":
			w.Header().Set("Location", "/files")
			w.WriteHeader(307)
		default:
			w.Header().Set("Set-Cookie", "session=private")
			w.Header().Set("WWW-Authenticate", "Basic realm=example")
			w.Header().Set("Authentication-Info", "private")
			io.WriteString(w, r.RequestURI)
		}
	})}
	go server.Serve(socket)
	go func() {
		for {
			select {
			case <-ctx.Done():
				return
			case packet := <-d.written:
				if len(packet) >= 40 && packet[0] == 0x45 {
					s.inject(packet)
				}
			}
		}
	}()
	go func() {
		for pkt := s.nic.ReadContext(ctx); pkt != nil; pkt = s.nic.ReadContext(ctx) {
			view := pkt.ToView()
			pkt.DecRef()
			b := append([]byte(nil), view.AsSlice()...)
			view.Release()
			select {
			case <-ctx.Done():
				return
			case d.read <- b:
			}
		}
	}()
	t.Cleanup(func() {
		stop()
		server.Close()
		s.nic.Close()
		s.stack.Destroy()
	})
}

func TestMobilePortGateway(t *testing.T) {
	a, da := newMockGroup(t, nil, "phone", 1)
	b, db := newMockGroup(t, a, "service", 2)
	c, _ := newMockGroup(t, a, "other", 3)
	ab, ba := mockMeshPair(t, a, b)
	ac, ca := mockMeshPair(t, a, c)
	m := mobileGroup{service: a}
	defer m.close(a.folder)
	state := func() mobileGroupState { return mobileState(t, m.command(a.folder, "", false)) }
	initial := state()
	post := func(r mobileRequest) mobileGroupState {
		return mobileState(t, m.command(a.folder, string(pack(r)), false))
	}
	held, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer held.Close()
	host := held.Addr().String()
	local := held.Addr().(*net.TCPAddr).Port
	open := mobileRequest{
		groupRequest: groupRequest{Action: "port-open", Room: initial.Room, Peer: ab.remote.ID, Ticket: ab.id},
		LocalPort:    local, RemotePort: 8080,
	}
	closePort := open
	closePort.Action = "port-close"
	if got := post(open); got.Port != nil || got.Error == "" {
		t.Fatal("already bound")
	}
	held.Close()
	for _, mutate := range []func(*mobileRequest){
		func(r *mobileRequest) { r.LocalPort = 0 },
		func(r *mobileRequest) { r.LocalPort = 80 },
		func(r *mobileRequest) { r.RemotePort = 65536 },
		func(r *mobileRequest) { r.RemotePort = 0 },
		func(r *mobileRequest) { r.Ticket = ac.id },
		func(r *mobileRequest) { r.Peer = ac.remote.ID },
		func(r *mobileRequest) { r.Room = unique(12) },
	} {
		bad := open
		mutate(&bad)
		if got := post(bad); got.Port != nil || got.Error == "" {
			t.Fatal("invalid grant accepted")
		}
	}
	if !m.startVPN(da, initial.Session) || post(open).Port != nil || post(closePort).Error == "" {
		t.Fatal("conflict with OS adapter")
	}
	m.stopVPN(initial.Session)
	if !meshAction(a, "vpn-off", ab.remote.ID, ab.id) || post(open).Port != nil ||
		!meshAction(a, "vpn-on", ab.remote.ID, ab.id) {
		t.Fatal("local consent bypass")
	}
	token := state().Session
	if got := post(open); got.Port == nil || got.Port.Connected || got.Session != "" || got.Ready ||
		got.Active || got.Starting || len(got.Routes) != 0 || got.Port.LocalPort != local || got.Port.RemotePort != 8080 {
		t.Fatalf("invalid pending state: %+v", got)
	}
	if m.startVPN(mobileMockTun(), token) {
		t.Fatal("accepted stale OS consent")
	}
	m.stopVPN(token)
	base := "http://" + host
	origin := base
	prefix := "/" + groupIP(a.profile.Subnet, 2).String() + ":" + strconv.Itoa(open.RemotePort) + "/"
	client := &http.Client{Timeout: 4 * time.Second, Transport: &http.Transport{}, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	defer client.CloseIdleConnections()
	check := func(path string, status int, want, redirect string) {
		t.Helper()
		req, _ := http.NewRequest("GET", base+path, nil)
		// Pin the socket to 127.0.0.1 regardless of local DNS configuration.
		req.Host = origin[len("http://"):]
		req.Header.Set("Origin", origin)
		req.Header.Set("Sec-Fetch-Site", "same-origin")
		req.Header.Set("Cookie", "not-for-upstream=true")
		req.Header.Set("Authorization", "Bearer phone-only")
		req.Header.Set("X-API-Key", "phone-only")
		response, err := client.Do(req)
		if err != nil {
			t.Fatal(err)
		}
		defer response.Body.Close()
		body, err := io.ReadAll(response.Body)
		if err != nil || response.StatusCode != status || want != "" && string(body) != want ||
			response.Header.Get("Location") != redirect || response.Header.Get("Set-Cookie") != "" ||
			response.Header.Get("WWW-Authenticate") != "" || response.Header.Get("Authentication-Info") != "" {
			t.Fatalf("response %d, body %q, redirect %q, err %v", response.StatusCode, body, response.Header.Get("Location"), err)
		}
	}
	check(prefix, 503, "", "")
	check(prefix[:len(prefix)-1], 503, "", "")
	serveMockPort(t, db, a.profile.Subnet)
	if !meshAction(c, "start", "", "") || !meshAction(b, "start", "", "") {
		t.Fatal("mock VPN")
	}
	eventually(t, "gateway route", func() bool {
		s := state()
		return s.Port != nil && s.Port.Connected && meshRoute(a, ab, true, true) && meshRoute(b, ba, true, true)
	})
	wrong := closePort
	wrong.Ticket = ac.id
	if got := post(wrong); got.Port == nil || got.Error == "" {
		t.Fatal("stale close")
	}
	for _, alias := range []string{base, "http://localhost:" + strconv.Itoa(local)} {
		origin = alias
		check(prefix[:len(prefix)-1], 307, "", prefix)
		check(prefix[:len(prefix)-1]+"?q=x%2By&q=2", 307, "", prefix+"?q=x%2By&q=2")
		check(prefix, 200, "/", "")
		check(prefix+"hello%20orbit?q=x%2By", 200, "/hello%20orbit?q=x%2By", "")
	}
	check(prefix+"internal", 302, "", prefix+"hello%20orbit?q=1#view")
	check(prefix+"relative", 307, "", prefix+"files")
	check(prefix+"external", 502, "", "")
	check("/"+groupIP(a.profile.Subnet, 3).String()+":8080/", 403, "", "")
	if !meshRoute(a, ac, true, false) || !meshRoute(c, ca, true, false) {
		t.Fatal("gateway leaked to another member")
	}
	if !meshAction(b, "vpn-off", ba.remote.ID, ba.id) {
		t.Fatal("remote revoke")
	}
	eventually(t, "gateway closed on remote revoke", func() bool { return state().Port == nil })
	if got := post(open); got.Port == nil || got.Port.Connected {
		t.Fatal("reusing listener after revoke")
	}
	if !meshAction(a, "vpn-off", ab.remote.ID, ab.id) || state().Port != nil {
		t.Fatal("pending gateway survived local revoke")
	}
	if !meshAction(a, "vpn-on", ab.remote.ID, ab.id) || post(open).Port == nil || post(closePort).Port != nil {
		t.Fatal("manual close")
	}
	if post(open).Port == nil {
		t.Fatal("reopen")
	}
	ab.engine.mu.Lock()
	ab.engine.view.Paused = true
	ab.engine.mu.Unlock()
	if state().Port != nil {
		t.Fatal("paused connection retained its route")
	}
	ab.engine.mu.Lock()
	ab.engine.view.Paused = false
	ab.engine.mu.Unlock()
	reused, err := net.Listen("tcp4", host)
	if err != nil {
		t.Fatal("listener leaked", err)
	}
	reused.Close()
	checkMeshChat(t, a, b, ab, ba)
}
