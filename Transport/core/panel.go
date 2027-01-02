package main

import (
	"bytes"
	"embed"
	"encoding/hex"
	"encoding/json"
	"io"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"
)

//go:embed index.html bridge.js files.js call.js bridge.css files.css call.css THIRD_PARTY.txt
var panelFiles embed.FS

type panel struct {
	*Engine
	contactDiagnostics nativeDiagnostics
	server  *http.Server
	url     string
	muPanel sync.Mutex
	contact *contactLink
	group   groupService
	closed  bool
}

func (p *panel) shutdown() {
	p.server.Close()
	p.group.close()
	p.mu.Lock()
	b := p.bulk
	p.mu.Unlock()
	if b != nil {
		b.shutdown()
	}
	p.muPanel.Lock()
	defer p.muPanel.Unlock()
	p.closed = true
	p.cancelContactLocked()
	p.command("clear", Config{}, "")
}
func (p *panel) commandHTTP(body []byte, session string) bool {
	return p.commandProblem(body, session) == ""
}

func (p *panel) commandProblem(body []byte, session string) string {
	const unavailable = "Действие недоступно. Проверьте состояние соединения."
	var req struct {
		Action, Message string
		Config          struct {
			Mode, Stun           string
			Compact, ExtendedICE bool
		}
	}
	if json.Unmarshal(body, &req) != nil {
		return unavailable
	}
	p.muPanel.Lock()
	defer p.muPanel.Unlock()
	if p.closed {
		return unavailable
	}
	if p.contact != nil {
		switch req.Action {
		case "stop", "clear":
			p.cancelContactLocked()
		case "offer", "answer", "finish":
			return "Сначала отключите соединение с контактом."
		}
	}
	var cfg Config
	switch req.Action {
	case "send":
		p.mu.Lock()
		ok := p.lan != nil && p.ext != nil && session == p.ext.Session && p.view.Online && p.lan.trusted(p.ext)
		p.mu.Unlock()
		if !ok {
			return unavailable
		}
	case "offer", "answer":
		c := req.Config
		if c.Mode != "direct-rtc" && c.Mode != directSTUNMode {
			return unavailable
		}
		cfg = Config{Mode: c.Mode, Compact: c.Compact, ExtendedICE: c.ExtendedICE, Stun: c.Stun}
	case "finish", "stop", "clear":
	default:
		return unavailable
	}
	if err := p.command(req.Action, cfg, req.Message); err != nil {
		return commandIssue(req.Action, err)
	}
	return ""
}
func (p *panel) safeState(knownChat string) []byte {
	p.mu.Lock()
	defer p.mu.Unlock()
	v := p.view
	v.Logs = nil
	v.Rows = nil
	for _, row := range p.view.Rows {
		v.Rows = append(v.Rows, &Result{
			Mode: row.Mode, Role: row.Role, UpMS: row.UpMS, ManualWaitMS: row.ManualWaitMS,
			ExtTx: row.ExtTx, ExtRx: row.ExtRx, Sent: row.Sent, Received: row.Received,
			Ack: row.Ack, Expired: row.Expired, Pauses: row.Pauses, Recoveries: row.Recoveries,
			Tx: row.Tx, Rx: row.Rx, ConnectMS: row.ConnectMS,
		})
	}
	// Avoid serializing up to 300 unchanged messages on every status refresh.
	var revision string
	if len(v.Chat) != 0 {
		revision = strconv.FormatUint(p.chatRevision, 10)
		if knownChat == revision {
			v.Chat = nil
		}
	}
	return pack(struct {
		View
		ChatRevision string
		Bulk         BulkState
	}{v, revision, p.bulkSnapshotLocked()})
}
func startPanel(dir string) (*panel, error) { return startPanelMode(dir, false) }
func startPanelMode(dir string, groupOnly bool) (*panel, error) {
	if err := os.MkdirAll(dir, 0700); err != nil {
		return nil, err
	}
	name := filepath.Join(dir, "transport-device")
	b, err := os.ReadFile(name)
	_, bad := hex.DecodeString(string(b))
	if os.IsNotExist(err) || err == nil && (len(b) != 16 || bad != nil) {
		b = []byte(unique(8))
		err = os.WriteFile(name, b, 0600)
	}
	if err != nil {
		return nil, err
	}
	return servePanel(dir, string(b), groupOnly, nil, "")
}

// An Android group conversation gets an independent, single-ticket origin.
// It never exposes group administration, pairing, VPN control or the direct engine.
func servePanel(dir, device string, groupOnly bool, pinnedGroup *groupService, ticket string) (*panel, error) {
	page, err := panelFiles.ReadFile("index.html")
	if err != nil {
		return nil, err
	}
	for _, f := range []string{"bridge.js", "files.js", "call.js", "bridge.css", "files.css", "call.css"} {
		asset, err := panelFiles.ReadFile(f)
		if err != nil {
			return nil, err
		}
		page = bytes.ReplaceAll(page, []byte("/*inline:"+f+"*/"), asset)
	}
	ln, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		return nil, err
	}
	host := ln.Addr().String()
	origin := "http://" + host
	prefix := "/" + unique(24) + "/"
	p := &panel{Engine: newEngine(device), url: origin + prefix}
	p.Engine.diagnostics = &p.contactDiagnostics
	if groupOnly {
		p.group.folder = dir
	}
	server := &http.Server{ReadHeaderTimeout: 4 * time.Second, ReadTimeout: 12 * time.Second, WriteTimeout: 20 * time.Second, IdleTimeout: 30 * time.Second, MaxHeaderBytes: 8192}
	p.server = server
	server.Handler = http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		h := w.Header()
		h.Set("Cache-Control", "no-store")
		h.Set("Referrer-Policy", "no-referrer")
		h.Set("X-Content-Type-Options", "nosniff")
		h.Set("Cross-Origin-Resource-Policy", "same-origin")
		h.Set("Content-Security-Policy", "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src data: blob:; media-src 'self' blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'")
		path, ok := strings.CutPrefix(r.URL.EscapedPath(), prefix)
		if !ok || r.Host != host || r.URL.RawQuery != "" || r.URL.IsAbs() || r.Header.Get("Origin") != "" && r.Header.Get("Origin") != origin || r.Header.Get("Sec-Fetch-Site") == "cross-site" {
			http.NotFound(w, r)
			return
		}
		if pinnedGroup != nil {
			if nativePath(path) {
				http.NotFound(w, r)
				return
			}
			pinnedGroup.serveMedia(ticket, path, page, w, r)
			return
		}
		if groupOnly {
			if path == "group" && r.Header.Get("Origin") == "" && r.Header.Get("Sec-Fetch-Site") == "" {
				p.group.serve(w, r)
			} else if tail, found := strings.CutPrefix(path, "peer/"); found {
				peer, resource, ok := strings.Cut(tail, "/")
				if !ok {
					http.NotFound(w, r)
					return
				}
				p.group.serveMedia(peer, resource, page, w, r)
			} else {
				http.NotFound(w, r)
			}
			return
		}
		if path == "contact" {
			p.contactHTTP(w, r)
			return
		}
		if nativePath(path) {
			p.nativeHTTP(path, w, r)
			return
		}
		session := r.Header.Get("X-Orbit-Session")
		if path == "extensions" {
			if r.Method == http.MethodPost && p.contactPending() {
				http.Error(w, "Идёт проверка контакта", http.StatusConflict)
				return
			}
			if r.Method == "GET" {
				h.Set("Content-Type", "application/json")
			}
			p.extHTTP(w, r)
			return
		}
		if r.Method == "GET" {
			h.Set("Content-Type", "application/json")
			switch path {
			case "":
				h.Set("Content-Type", "text/html; charset=utf-8")
				w.Write(page)
			case "state":
				w.Write(p.safeState(r.Header.Get("X-Orbit-Chat")))
			case "exchange":
				w.Write(pack(p.exchangeHTTP()))
			case "network":
				w.Write(pack(p.networkState()))
			case "licenses":
				h.Set("Content-Type", "text/plain; charset=utf-8")
				b, _ := panelFiles.ReadFile("THIRD_PARTY.txt")
				w.Write(b)
				w.Write(driverLicense)
			default:
				http.NotFound(w, r)
			}
			return
		}
		if r.Method != "POST" || r.Header.Get("Content-Type") != "application/json" {
			http.Error(w, "Недоступно", 403)
			return
		}
		body, err := io.ReadAll(http.MaxBytesReader(w, r.Body, 16384))
		if err != nil {
			http.Error(w, "Проверьте размер", 400)
			return
		}
		var action struct {
			Action, ID string
			Limit      int
		}
		if path == "bulk" {
			if json.Unmarshal(body, &action) == nil && p.bulkCommand(session, action.Action, action.ID, action.Limit) {
				w.WriteHeader(204)
			} else {
				http.Error(w, "Transfer unavailable", 409)
			}
			return
		}
		if path == "command" {
			if issue := p.commandProblem(body, session); issue != "" {
				http.Error(w, issue, http.StatusConflict)
			} else {
				w.WriteHeader(http.StatusNoContent)
			}
			return
		}
		if path == "network" && json.Unmarshal(body, &action) == nil && p.networkCommand(session, action.Action, platformAdapter) {
			w.WriteHeader(204)
			return
		}
		http.Error(w, "Проверьте код, режим и состояние соединения", 409)
	})
	go server.Serve(ln)
	return p, nil
}
