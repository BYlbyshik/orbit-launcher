//go:build windows

package main

import (
	"context"
	"errors"
	"net/http"
	"net/http/httptest"
	"sync/atomic"
	"testing"
	"time"
)

func TestRoomLostPathRecoversWithoutNewConsent(t *testing.T) {
	var requests atomic.Int64
	server := testMailbox(t, &requests)
	a, _ := newMockGroup(t, nil, "A", 1)
	b := authorityHost(t, t.TempDir())
	authorityPair(t, a, b, "offer", "", "B")
	x, y := authorityView(a), authorityView(b)
	authorityAct(t, a, groupRequest{Action: "vpn-on", Peer: y.Self, Ticket: x.Members[0].Ticket})
	authorityAct(t, b, groupRequest{Action: "vpn-off", Peer: x.Self, Ticket: y.Members[0].Ticket})
	for _, g := range []*groupService{a, b} {
		authorityAct(t, g, groupRequest{Action: "coordinator", Code: server.URL})
	}

	a.mu.Lock()
	b.mu.Lock()
	start := time.Now()
	a.member(y.Self).pipe.stop()
	b.member(x.Self).pipe.stop()
	b.mu.Unlock()
	a.mu.Unlock()
	for g, id := range map[*groupService]string{a: y.Self, b: x.Self} {
		eventually(t, "lost path never scheduled", func() bool {
			g.mu.Lock()
			defer g.mu.Unlock()
			return g.member(id) == nil && !g.coordinator.next[id].IsZero()
		})
		g.mu.Lock()
		due := g.coordinator.next[id]
		g.pollCoordinator(due.Add(-time.Millisecond))
		early := len(g.coordinator.attempts) != 0
		g.mu.Unlock()
		if early || due.Before(start.Add(roomLostLANWait)) || due.After(time.Now().Add(roomLostLANWait)) {
			t.Fatal("wrong recovery window", due.Sub(start))
		}
	}
	if requests.Load() != 0 {
		t.Fatal("skipped local discovery")
	}
	eventually(t, "did not restore both authenticated media paths", func() bool {
		l, r := authorityView(a), authorityView(b)
		return l.Members[0].MediaReady && r.Members[0].MediaReady
	})
	l, r := authorityView(a), authorityView(b)
	if requests.Load() == 0 || l.Self != x.Self || r.Self != y.Self || !l.Members[0].Allowed || r.Members[0].Allowed || l.Active || r.Active {
		t.Fatal("lost authority or changed VPN permissions")
	}
	t.Log("both media paths ready after", time.Since(start))
}

func TestContactBusyDelay(t *testing.T) {
	now := time.Date(2026, 1, 1, 0, 0, 0, 0, time.UTC)
	for _, tc := range []struct {
		header string
		want   time.Duration
	}{
		{"", 0}, {"bad", 0}, {"-10", 0}, {"0", 4 * time.Second}, {"60", time.Minute}, {"99999", time.Hour},
		{now.Add(47 * time.Second).Format(http.TimeFormat), 47 * time.Second},
		{now.Add(-time.Second).Format(http.TimeFormat), 0},
	} {
		err := retryContactAfter(tc.header, now)
		var retry *contactRetry
		if !errors.Is(err, errContactBusy) || err.Error() != errContactBusy.Error() ||
			errors.As(err, &retry) != (tc.want > 0) || retry != nil && retry.delay != tc.want {
			t.Errorf("wrong delay for %q: %#v", tc.header, err)
		}
	}
	for _, status := range []int{429, 503} {
		var requests atomic.Int64
		server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
			requests.Add(1)
			w.Header().Set("Retry-After", "31")
			http.Error(w, "private details", status)
		}))
		client := contactClient()
		_, err := contactHTTPDo(context.Background(), client, server.URL+"/v1/health", nil)
		client.CloseIdleConnections()
		server.Close()
		var retry *contactRetry
		if !errors.As(err, &retry) || retry.delay != 31*time.Second || requests.Load() != 1 || err.Error() != errContactBusy.Error() {
			t.Errorf("unsafe immediate retry or exposed server text for HTTP %d", status)
		}
	}
}
