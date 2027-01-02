//go:build windows

package main

import (
	"bytes"
	"context"
	"encoding/json"
	"net"
	"net/http"
	"net/http/httptest"
	"net/http/httptrace"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func TestDiagnosticQueue(t *testing.T) {
	var d nativeDiagnostics
	d.add(diagnosticKind(255))
	if d.drain() != nil {
		t.Fatal("unrecognized event accepted")
	}
	for i := 0; i < diagnosticCapacity+5; i++ {
		d.record(diagCoordHttp, 200+i)
	}
	rows := d.drain()
	if len(rows) != diagnosticCapacity || rows[0].Event != "queue_overflow" || rows[1].Code != 206 || rows[len(rows)-1].Code != 204+diagnosticCapacity || d.drain() != nil {
		t.Fatal("bounded queue or single-consumption ordering", rows)
	}
	d.record(diagDirectOnline, 403)
	d.record(diagCoordHttp, 1000)
	for _, r := range d.drain() {
		if r.Code != 0 {
			t.Fatal("untrusted numeric payload retained")
		}
	}
}

func TestDiagnosticHTTPStages(t *testing.T) {
	var r diagnosticRequest
	var got atomic.Bool
	ctx := r.traced(context.Background(), &got)
	trace := httptrace.ContextClientTrace(ctx)
	check := func(expected, timeout diagnosticKind) {
		if r.failure(context.DeadlineExceeded) != timeout || r.failure(net.ErrClosed) != expected {
			t.Fatal("wrong network phase", expected)
		}
	}
	trace.DNSStart(httptrace.DNSStartInfo{Host: "private.invalid"})
	check(diagCoordDns, diagCoordDnsTimeout)
	trace.ConnectStart("tcp", "private.invalid:443")
	check(diagCoordTcp, diagCoordTcpTimeout)
	trace.TLSHandshakeStart()
	check(diagCoordTls, diagCoordTlsTimeout)
	trace.GotConn(httptrace.GotConnInfo{})
	check(diagCoordReadError, diagCoordResponseTimeout)
	if !got.Load() {
		t.Fatal("lost HTTP retry guard")
	}
}

func TestDiagnosticPrivateContact(t *testing.T) {
	const canary = "do-not-log"
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("X-Private", canary)
		http.Error(w, canary, http.StatusTooManyRequests)
	}))
	defer server.Close()
	p := &panel{}
	req := httptest.NewRequest(http.MethodPost, "/contact", bytes.NewReader(pack(contactRequest{Action: "check", Server: server.URL, Secret: canary, Peer: canary})))
	req.Header.Set("X-Orbit-Contact", "1")
	req.Header.Set("Content-Type", "application/json")
	w := httptest.NewRecorder()
	p.contactHTTP(w, req)
	var reply struct {
		contactStatus
		Diagnostics []diagnosticRecord
	}
	if err := json.Unmarshal(w.Body.Bytes(), &reply); err != nil || reply.OK || reply.Phase != "error" || strings.Contains(w.Body.String(), canary) || strings.Contains(w.Body.String(), server.URL) {
		t.Fatal("bad or unsafe contact reply")
	}
	if len(reply.Diagnostics) != 3 || reply.Diagnostics[0].Event != "coord_start" || reply.Diagnostics[1].Event != "coord_http" || reply.Diagnostics[1].Code != 429 || reply.Diagnostics[2].Event != "coord_busy" || p.contactDiagnostics.drain() != nil {
		t.Fatal(reply.Diagnostics)
	}
}

func TestDiagnosticRoomIPC(t *testing.T) {
	const canary = "OG3.user-text.example-private.invalid"
	raw := pack(groupRequest{Action: "answer", Code: canary, Alias: "private"})
	var mobile mobileGroup
	folder := t.TempDir()
	defer mobile.close(folder)
	mobile.command(folder, "", true)
	m := mobileState(t, mobile.command(folder, string(raw), false))
	g := &groupService{folder: t.TempDir()}
	defer g.close()
	req := httptest.NewRequest(http.MethodPost, "/group", bytes.NewReader(raw))
	req.Header.Set("Content-Type", "application/json")
	w := httptest.NewRecorder()
	g.serve(w, req)
	var v groupView
	if err := json.Unmarshal(w.Body.Bytes(), &v); err != nil {
		t.Fatal(err)
	}
	for _, rows := range [][]diagnosticRecord{m.Diagnostics, v.Diagnostics} {
		if len(rows) != 2 || rows[0].Event != "og3_invalid" || rows[1].Event != "og3_rejected" || rows[0].At <= 0 || rows[0].At > time.Now().UnixMilli() || bytes.Contains(pack(rows), []byte(canary)) {
			t.Fatal(rows)
		}
	}
	if g.diagnostics.drain() != nil || bytes.Contains([]byte(mobile.command(folder, "", false)), []byte("Diagnostics")) {
		t.Fatal("replayed local diagnostics")
	}
}
