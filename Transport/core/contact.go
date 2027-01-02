package main

import (
	"context"
	"encoding/base64"
	"encoding/json"
	"errors"
	"io"
	"mime"
	"net/http"
	"strings"
	"time"
)

// This endpoint is only for the native host of a regular direct panel.
// The platform owns persistence, explicit contact approval and key storage.
type contactRequest struct {
	Action, Secret, Server, Self, Peer, Key, Stun string
}

type contactStatus struct {
	OK                                          bool
	Key, Phase, Detail, Peer, Session, Platform string
}

func contactError(err error) contactStatus {
	return contactStatus{Phase: "error", Detail: err.Error()}
}

type contactLink struct {
	panel  *panel
	ctx    context.Context
	cancel context.CancelFunc
	client *http.Client
	server string
	pair   contactPair
	cfg    Config
	seen   contactHistory
	// All panel ownership transitions and status reads/writes take muPanel.
	status contactStatus
}

func (p *panel) contactHTTP(w http.ResponseWriter, r *http.Request) {
	media, _, err := mime.ParseMediaType(r.Header.Get("Content-Type"))
	if r.Method != http.MethodPost || err != nil || media != "application/json" || r.Header.Get("X-Orbit-Contact") != "1" ||
		len(r.Header.Values("Origin")) != 0 || len(r.Header.Values("Referer")) != 0 ||
		len(r.Header.Values("Sec-Fetch-Site")) != 0 || len(r.Header.Values("Sec-Fetch-Mode")) != 0 {
		http.NotFound(w, r)
		return
	}
	w.Header().Set("Content-Type", "application/json")
	data, err := io.ReadAll(http.MaxBytesReader(w, r.Body, 8192))
	var req contactRequest
	if err != nil || json.Unmarshal(data, &req) != nil {
		w.Write(pack(contactError(errors.New("Проверьте параметры подключения."))))
		return
	}
	reply := p.contactAction(r.Context(), req)
	w.Write(pack(struct {
		contactStatus
		Diagnostics []diagnosticRecord `json:",omitempty"`
	}{reply, p.contactDiagnostics.drain()}))
}

func (p *panel) contactAction(ctx context.Context, r contactRequest) contactStatus {
	off := contactStatus{OK: true, Phase: "off"}
	switch r.Action {
	case "key":
		sk, err := contactPrivate(r.Secret)
		if err != nil {
			return contactError(errContactKey)
		}
		off.Key = base64.StdEncoding.EncodeToString(sk.PublicKey().Bytes())
		return off
	case "check":
		p.contactDiagnostics.add(diagCoordStart)
		server, err := contactOrigin(r.Server)
		if err != nil {
			p.contactDiagnostics.add(diagCoordInvalid)
			return contactError(err)
		}
		client := contactClient()
		defer client.CloseIdleConnections()
		if err := contactHealth(p.contactDiagnostics.context(ctx), client, server); err != nil {
			p.contactDiagnostics.connectionError(err)
			return contactError(err)
		}
		off.Detail = "Координатор Orbit доступен."
		return off
	}
	p.muPanel.Lock()
	defer p.muPanel.Unlock()
	if p.closed {
		return contactError(errors.New("Сеанс закрыт."))
	}
	switch r.Action {
	case "status":
		if p.contact != nil {
			return p.contact.status
		}
		return off
	case "stop":
		if p.contact != nil {
			p.contactDiagnostics.add(diagDirectStop)
			p.cancelContactLocked()
			p.command("stop", Config{}, "")
		}
		return off
	case "connect":
		server, err := contactOrigin(r.Server)
		if err != nil {
			p.contactDiagnostics.add(diagCoordInvalid)
			return contactError(err)
		}
		pair, err := contactKeys(r)
		if err != nil {
			p.contactDiagnostics.add(diagCoordRejected)
			return contactError(err)
		}
		cfg := Config{Mode: "direct-rtc", Compact: true}
		if stun := strings.TrimSpace(r.Stun); stun != "" {
			if err := validateDirectSTUN(stun); err != nil {
				return contactError(err)
			}
			cfg.Mode, cfg.Stun, cfg.ExtendedICE = directSTUNMode, stun, true
		}
		if c := p.contact; c != nil {
			if c.pair.send.address == pair.send.address && c.server == server && c.cfg.Stun == cfg.Stun {
				return c.status
			}
			return contactError(errors.New("Сначала отключите текущий контакт."))
		}
		p.mu.Lock()
		busy := p.view.Running || p.view.Online || p.direct != nil
		p.mu.Unlock()
		if busy {
			return contactError(errors.New("Сначала завершите текущее прямое соединение."))
		}
		status := contactStatus{OK: true, Phase: "waiting", Peer: r.Peer, Detail: "Проверяем координатор…"}
		own, cancel := context.WithCancel(p.contactDiagnostics.context(context.Background()))
		c := &contactLink{panel: p, ctx: own, cancel: cancel, server: server, pair: pair, cfg: cfg, client: contactClient(), seen: make(contactHistory), status: status}
		p.contact = c
		go c.run()
		return status
	}
	return contactError(errors.New("Неизвестное действие."))
}

func (p *panel) cancelContactLocked() {
	if p.contact != nil {
		p.contact.cancel()
		p.contact = nil
	}
}

// A native or webview stop invalidates the owner immediately. Responses to
// in-flight HTTP requests can no longer mutate this or a later session.
func (c *contactLink) command(action, code string) error {
	p := c.panel
	p.muPanel.Lock()
	defer p.muPanel.Unlock()
	if p.closed || p.contact != c {
		return context.Canceled
	}
	if err := p.command(action, c.cfg, code); err != nil {
		return errors.New(commandIssue(action, err))
	}
	return nil
}

func (c *contactLink) update(phase, detail, session, platform string) {
	p := c.panel
	p.muPanel.Lock()
	defer p.muPanel.Unlock()
	if p.contact == c {
		c.status.Phase, c.status.Detail = phase, detail
		c.status.Session, c.status.Platform = session, platform
	}
}

// A hidden WebView can consume regular direct events once verified. While
// automation owns the panel, do not expose handoff codes or a manual confirm.
func (p *panel) contactPending() bool {
	p.muPanel.Lock()
	defer p.muPanel.Unlock()
	if p.contact == nil {
		return false
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	return p.ext == nil || !p.ext.ready()
}

func (p *panel) exchangeHTTP() any {
	p.muPanel.Lock()
	defer p.muPanel.Unlock()
	if p.contact != nil {
		p.mu.Lock()
		pending := p.ext == nil || !p.ext.ready()
		p.mu.Unlock()
		if pending {
			return directDisplay{Stage: "checking"}
		}
	}
	return p.panelInfo()
}

func waitContact(ctx context.Context, d time.Duration) bool {
	select {
	case <-ctx.Done():
		return false
	case <-time.After(d):
		return true
	}
}
