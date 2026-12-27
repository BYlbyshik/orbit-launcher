package main

import (
	"bytes"
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

func signalForTest(payload string) extensionEvent {
	return extensionEvent{Lane: "network", Data: pack(map[string]string{"payload": payload})}
}

func postTestSignal(e *Engine, session string, v extensionEvent) int {
	r := httptest.NewRequest(http.MethodPost, "/extensions", bytes.NewReader(pack(v)))
	r.Header.Set("Content-Type", "application/json")
	r.Header.Set("X-Orbit-Session", session)
	w := httptest.NewRecorder()
	e.extHTTP(w, r)
	return w.Code
}

func TestNetworkSignalBounds(t *testing.T) {
	for _, invalid := range []string{"", "A+A", "X=", "X|", "a\n", "é", strings.Repeat("X", networkSignalMax+1)} {
		if validEvent(signalForTest(invalid)) {
			t.Fatal("invalid payload accepted")
		}
	}
	for _, raw := range []string{`{"payload":"A","payload":"B"}`, `{"payload":"0","action":"start"}`, `{}`, `{"payload":true}`} {
		if validEvent(extensionEvent{"network", json.RawMessage(raw)}) {
			t.Fatal("unexpected fields accepted")
		}
	}
	x := newExtensions(context.Background(), "")
	x.Capable, x.LocalOK = true, true
	e := newEngine("local")
	e.ext, e.view.Online = x, true
	small := signalForTest("A")
	if postTestSignal(e, x.Session, small) != 400 {
		t.Fatal("unverified sender")
	}
	var packet Packet
	if err := deliverFrames(small, func(kind, id, text string) error {
		packet = Packet{Type: kind, ID: id, Text: text}
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	now := time.Now()
	x.receiveNetworkSignal(packet, now)
	if len(x.rx) != 0 {
		t.Fatal("unverified receiver")
	}
	x.RemoteOK, e.view.Paused = true, true
	if postTestSignal(e, x.Session, small) != 409 || len(x.tx) != 0 {
		t.Fatal("send during pause")
	}
	for i := 0; i < groupTextBurst; i++ {
		if !x.signals.allowSend(now) {
			t.Fatal("missing initial burst")
		}
		packet.ID = unique(12)
		x.receiveNetworkSignal(packet, now)
		x.receiveNetworkSignal(packet, now)
	}
	packet.ID = unique(12)
	x.receiveNetworkSignal(packet, now)
	if len(x.rx) != groupTextBurst || x.signals.allowSend(now) {
		t.Fatal("replay or excess burst")
	}
	now = now.Add(time.Second)
	x.receiveNetworkSignal(packet, now)
	if len(x.rx) != groupTextBurst+1 || !x.signals.allowSend(now) {
		t.Fatal("rate limit failed to refill")
	}
	for len(x.rx) < cap(x.rx)/4 {
		x.rx <- small
	}
	packet.ID = unique(12)
	x.receiveNetworkSignal(packet, now.Add(time.Minute))
	if len(x.rx) != cap(x.rx)/4 {
		t.Fatal("signal consumed reserved call capacity")
	}
}

func TestNetworkSignalVerifiedPair(t *testing.T) {
	a, b := pairForIP(t)
	x, y := a.networkState().Session, b.networkState().Session
	v := signalForTest(strings.Repeat("A1_-z", networkSignalMax/5))
	if postTestSignal(a.Engine, y, v) != 409 || postTestSignal(a.Engine, x, v) != 204 {
		t.Fatal("wrong session accepted or valid request rejected")
	}
	r := httptest.NewRequest(http.MethodGet, "/extensions", nil)
	r.Header.Set("X-Orbit-Session", y)
	w := httptest.NewRecorder()
	b.extHTTP(w, r)
	var batch []extensionEvent
	if w.Code != 200 || json.Unmarshal(w.Body.Bytes(), &batch) != nil || len(batch) != 1 ||
		batch[0].Lane != v.Lane || !bytes.Equal(batch[0].Data, v.Data) {
		t.Fatal("service message did not reach the verified peer intact")
	}
	for _, p := range []*panel{a, b} {
		if state := p.networkState(); state.Ready || state.Active || state.Remote {
			t.Fatal("signal unexpectedly changed VPN access")
		}
		if bytes.Contains(p.snapshot(), []byte("A1_-z")) {
			t.Fatal("signal leaked into logs or history")
		}
	}
}
