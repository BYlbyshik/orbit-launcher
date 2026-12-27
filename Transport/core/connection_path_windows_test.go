//go:build windows

package main

import (
	"encoding/json"
	"errors"
	"net"
	"strings"
	"testing"
	"time"

	"github.com/pion/stun/v3"
)

// Keep discovery on loopback. The mapped address is another address of this
// same computer, so all ICE checks stay local. No adapter or public STUN is used.
func localPathSTUN(t *testing.T) string {
	t.Helper()
	var mapped net.IP
	ifaces, err := net.Interfaces()
	if err != nil {
		t.Fatal("cannot read interfaces")
	}
	for _, iface := range ifaces {
		if !directInterface(iface.Name) || iface.Flags&net.FlagUp == 0 {
			continue
		}
		addrs, _ := iface.Addrs()
		for _, addr := range addrs {
			if a, ok := addr.(*net.IPNet); ok && a.IP.To4() != nil && a.IP.IsGlobalUnicast() {
				mapped = a.IP.To4()
				break
			}
		}
		if mapped != nil {
			break
		}
	}
	if mapped == nil {
		t.Skip("direct transport requires a local IPv4 interface")
	}
	conn, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal("cannot start local STUN")
	}
	done := make(chan struct{})
	t.Cleanup(func() { conn.Close(); <-done })
	go func() {
		defer close(done)
		buf := make([]byte, 1500)
		for {
			n, from, err := conn.ReadFromUDP(buf)
			if err != nil {
				return
			}
			var m stun.Message
			if !from.IP.IsLoopback() || stun.Decode(buf[:n], &m) != nil || m.Type != stun.BindingRequest {
				continue
			}
			reply, err := stun.Build(stun.BindingSuccess, stun.NewTransactionIDSetter(m.TransactionID),
				&stun.XORMappedAddress{IP: mapped, Port: from.Port})
			if err == nil {
				_, _ = conn.WriteToUDP(reply.Raw, from)
			}
		}
	}()
	return "stun:" + conn.LocalAddr().String()
}

func TestOrbitPathManualAnswer(t *testing.T) {
	stunURI := localPathSTUN(t)
	for _, compact := range []bool{false, true} {
		prefix := "ORB2."
		if compact {
			prefix = "ORB3."
		}
		t.Run(prefix[:4], func(t *testing.T) {
			a, b := &panel{Engine: newEngine(unique(8))}, &panel{Engine: newEngine(unique(8))}
			t.Cleanup(func() { a.command("clear", Config{}, ""); b.command("clear", Config{}, "") })
			cfg := Config{Mode: directSTUNMode, Compact: compact, Stun: stunURI}
			if a.command("offer", cfg, "") != nil {
				t.Fatal("offer")
			}
			eventually(t, "waiting for offer", func() bool { return a.directInfo().Stage == "offer" })
			offer := a.directInfo().Code
			if !strings.HasPrefix(offer, prefix) {
				t.Fatal("wrong wire format")
			}
			if err := b.command("answer", Config{Mode: "direct-rtc"}, offer); !errors.Is(err, errNeedInternet) {
				t.Fatal("route mismatch accepted")
			}
			cfg.ExtendedICE = true
			if b.command("answer", cfg, offer) != nil {
				t.Fatal("answer")
			}
			eventually(t, "waiting for answer", func() bool { return b.directInfo().Stage == "answer" })
			answer := b.directInfo().Code
			other, err := parseCard(answer, true)
			if err != nil {
				t.Fatal("generated answer invalid")
			}
			other.ID = unique(12)
			wrong, _ := compactEncode(other, compact)
			for code, expected := range map[string]error{"ANS3.bad": errInvalidCard, wrong: errWrongOffer} {
				body := pack(map[string]string{"Action": "finish", "Message": code})
				if a.commandProblem(body, "") != expected.Error() || a.directInfo().Code != offer {
					t.Fatal("invalid answer consumed invitation or returned wrong issue")
				}
			}
			if compact {
				// Longer than Pion’s default check sequence.
				time.Sleep(3 * time.Second)
			}
			if a.command("finish", Config{}, answer) != nil {
				t.Fatal("valid answer rejected")
			}
			var verification string
			for _, p := range []*panel{a, b} {
				eventually(t, "waiting for verification", func() bool {
					p.mu.Lock()
					defer p.mu.Unlock()
					return groupCodeMatches(p.Engine)
				})
				p.mu.Lock()
				stats, code := p.view.Rows[0].ICE, p.view.Verify
				p.mu.Unlock()
				if stats == nil || stats.LocalSrflx == 0 || stats.RemoteSrflx == 0 || stats.Selected == "" || stats.Extended != (p == b) {
					t.Fatal("missing STUN/check evidence")
				}
				if verification != "" && verification != code {
					t.Fatal("verification mismatch")
				}
				verification = code
				var v View
				data := p.safeState("")
				if json.Unmarshal(data, &v) != nil || v.PathHint != "" || strings.Contains(string(data), stunURI) || len(v.Logs) != 0 || v.Rows[0].ICE != nil {
					t.Fatal("unexpected diagnostic disclosure")
				}
			}
		})
	}
}

func TestOrbitMeshRealPath(t *testing.T) {
	stunURI := localPathSTUN(t)
	a, _ := newMockGroup(t, nil, "A", 1)
	b := &groupService{folder: t.TempDir(), open: a.open}
	b.load()
	t.Cleanup(b.close)
	if !a.action(groupRequest{Action: "settings", Room: a.profile.Room, Alias: "A", Stun: stunURI}) ||
		!a.action(groupRequest{Action: "offer", Room: a.profile.Room}) {
		t.Fatal("offer request")
	}
	waitFor := func(g *groupService, stage string) *groupPending {
		var pending *groupPending
		eventually(t, "waiting for "+stage, func() bool {
			g.mu.Lock()
			defer g.mu.Unlock()
			v := g.view()
			if v.Pending == nil || v.Active || v.Ready || v.Starting {
				t.Fatal("pair lost or premature network access")
			}
			pending = v.Pending
			return pending.Stage == stage
		})
		return pending
	}
	offer := waitFor(a, "offer")
	wrap := func(s string) string {
		return "\uFEFF**" + strings.ReplaceAll(s[:6]+"\r\n"+s[6:], "_", "\\_") + "**"
	}
	req := groupRequest{Action: "answer", Alias: "B", Code: wrap(offer.Code)}
	if !strings.HasPrefix(offer.Code, "OG3.") || b.action(req) || b.pending != nil || b.profile.Room != "" {
		t.Fatal("group mode mismatch")
	}
	req.Stun = stunURI
	if !b.action(req) {
		t.Fatal("valid group invitation rejected")
	}
	answer := waitFor(b, "answer")
	req = groupRequest{Action: "finish", Room: a.profile.Room, Ticket: offer.Ticket, Code: "GA3.bad"}
	if !strings.HasPrefix(answer.Code, "GA3.") || a.action(req) || waitFor(a, "offer").Code != offer.Code {
		t.Fatal("group bad answer consumed invitation")
	}
	req.Code = wrap(answer.Code)
	if !a.action(req) {
		t.Fatal("group finish rejected")
	}
	left, right := waitFor(a, "verify"), waitFor(b, "verify")
	if left.Verify != right.Verify || len(strings.Fields(left.Verify)) != 3 || left.Local || left.Remote || right.Local || right.Remote {
		t.Fatal("expected matching codes without trust")
	}
}

func TestOrbitPathFeedback(t *testing.T) {
	for _, input := range []string{"stun:127.0.0.1:3478", "stun:host:0012", "stun:999:77", "stun:[::]:99", "stun:invalid_host:1"} {
		if validGroupStun(input) != (validateDirectSTUN(input) == nil) {
			t.Fatal("STUN validation diverged")
		}
	}
	for n := 1; n <= 32; n++ {
		limit := answerCheckLimit(n-1, 1)
		if limit < 50 || int(limit)*n > 1840 || n <= 2 && limit != 920 {
			t.Fatal("incorrect bounded retransmission budget")
		}
	}
	stats := directICEStats{LocalHost: 1, RemoteSrflx: -1}
	if stats.pathHint() == "" || failureState("offer", directSTUNMode, false) == failureState("checking", directSTUNMode, false) {
		t.Fatal("missing path diagnostics")
	}
	if strings.Contains(commandIssue("finish", errors.New("private-address")), "private-address") {
		t.Fatal("raw error exposed")
	}
}
