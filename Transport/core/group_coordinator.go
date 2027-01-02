package main

import (
	"context"
	"crypto/ed25519"
	"crypto/hmac"
	"errors"
	"net/http"
	"time"
)

// The host owns the preference. A room never supplies a URL to a client.
// All scheduler state lives under groupService.mu. No HTTP work holds it.
type roomCoordinator struct {
	server, room string
	client       *http.Client
	paused       map[string]bool
	next         map[string]time.Time
	attempts     map[string]*roomAttempt
	cursor       int
	detail       string
	until        time.Time
}

type roomAttempt struct {
	*roomCoordinator
	group   *groupService
	peer    string
	ctx     context.Context
	cancel  context.CancelFunc
	pending *groupPeer
}

const (
	// Cold startup lets LAN discovery populate the contact list first. An
	// admitted path that just failed already has a verified identity.
	roomInitialLANWait = 9 * time.Second
	roomLostLANWait    = time.Second
	// Manual answers need time for copy/paste. A coordinated answer only
	// needs the initiator's checking window and a little signaling slack.
	roomCheckWindow = 35 * time.Second
)

// Called with g.mu held, only after the established pipe unexpectedly died.
// Manual disconnect, revoke, replacement and close unbind before cancellation.
func (g *groupService) lostRoomPath(id string, now time.Time) {
	c := g.coordinator
	if c == nil || !c.eligible(g, id) || c.attempts[id] != nil {
		return
	}
	if due := c.next[id]; due.After(now) {
		return // Never shorten a server cooldown.
	}
	c.next[id] = now.Add(roomLostLANWait)
	g.diagnostics.add(diagRecoveryScheduled)
}

func (g *groupService) stopCoordinator() {
	if c := g.coordinator; c != nil {
		g.diagnostics.add(diagCoordOff)
		g.coordinator = nil
		for _, a := range c.attempts {
			a.stop()
		}
		c.client.CloseIdleConnections()
	}
}

func (g *groupService) configureCoordinator(r groupRequest) bool {
	if r.Code == "" {
		g.stopCoordinator()
		return true
	}
	origin, err := contactOrigin(r.Code)
	if err != nil {
		g.diagnostics.add(diagCoordInvalid)
		g.issue = errContactURL.Error()
		return false
	}
	if g.joining || g.profile.Room == "" || g.profile.revoked() || len(r.Paused) > groupMax {
		g.diagnostics.add(diagCoordRejected)
		return false
	}
	paused := make(map[string]bool)
	for _, id := range r.Paused {
		if !validGroupID(id) {
			return false
		}
		paused[id] = true
	}
	c := g.coordinator
	if c == nil || c.room != r.Room || c.server != origin {
		g.stopCoordinator()
		c = &roomCoordinator{server: origin, room: r.Room, client: contactClient(),
			next: make(map[string]time.Time), attempts: make(map[string]*roomAttempt)}
		g.coordinator = c
		g.diagnostics.add(diagCoordOn)
	}
	c.paused = paused
	for id, a := range c.attempts {
		if paused[id] {
			g.diagnostics.add(diagCoordCancelled)
			a.stop()
		}
	}
	return true
}

func (a *roomAttempt) stop() {
	a.cancel()
	delete(a.attempts, a.peer)
	if a.pending != nil && a.group.pending == a.pending {
		a.group.drop(a.pending)
	}
}

func (c *roomCoordinator) eligible(g *groupService, id string) bool {
	return g.coordinator == c && g.profile.Room == c.room && !g.closed && !g.broken &&
		!g.joining && !c.paused[id] && g.profile.approved(id) && g.member(id) == nil
}

// Piggyback on normal status refreshes. Give LAN a head start on every
// outage, rotate through offline members, and stop polling linked peers.
// Probes do not reserve the room's single invitation slot.
func (g *groupService) pollCoordinator(now time.Time) string {
	c := g.coordinator
	if c == nil {
		return ""
	}
	if g.closed || g.broken || g.profile.revoked() || g.profile.Room != c.room {
		g.stopCoordinator()
		return ""
	}
	for id, a := range c.attempts {
		if !c.eligible(g, id) || a.pending != nil && g.pending != a.pending {
			a.stop()
		}
	}
	for id := range c.next {
		if !c.eligible(g, id) {
			delete(c.next, id)
		}
	}
	if g.pending != nil {
		if g.pending.coordinated {
			return "Сервер · восстанавливаем прямую связь"
		}
		return "Сервер · ждём завершения подключения"
	}
	members := g.profile.Members
	start := c.cursor
	for i := range members {
		pos := (start + i) % len(members)
		id := members[pos].ID
		if !c.eligible(g, id) {
			continue
		}
		due, ok := c.next[id]
		if !ok {
			c.next[id] = now.Add(roomInitialLANWait)
			g.diagnostics.add(diagRecoveryWait)
			continue
		}
		if now.Before(due) || c.attempts[id] != nil || len(c.attempts) >= 4 {
			continue
		}
		ctx, cancel := context.WithTimeout(g.diagnostics.context(context.Background()), 85*time.Second)
		a := &roomAttempt{roomCoordinator: c, group: g, peer: id, ctx: ctx, cancel: cancel}
		c.attempts[id] = a
		c.cursor = pos + 1
		g.diagnostics.add(diagRecoveryStarted)
		// Profiles are replaced, not mutated, by membership transactions.
		go a.run(g.profile, g.key)
	}
	switch {
	case now.Before(c.until) && len(c.next) > 0:
		return c.detail
	case len(c.attempts) > 0:
		return "Сервер · ищем подтверждённых участников"
	case len(c.next) > 0:
		return "Сервер · ожидаем повторной попытки"
	case len(members) == 0:
		return "Сервер · сначала подтвердите участника сети"
	default:
		return "Сервер · включён"
	}
}

func (a *roomAttempt) run(profile groupProfile, key ed25519.PrivateKey) {
	err := a.exchange(profile, key)
	g := a.group
	g.mu.Lock()
	defer g.mu.Unlock()
	if a.attempts[a.peer] != a {
		return
	}
	if err != nil {
		g.diagnostics.connectionError(err)
		g.diagnostics.add(diagRecoveryFailed)
	}
	a.stop()
	if !a.eligible(g, a.peer) {
		delete(a.next, a.peer)
		return
	}
	delay := 4 * time.Second
	switch {
	case errors.Is(err, errContactBusy), errors.Is(err, errContactHTTP):
		delay = 20 * time.Second
		var retry *contactRetry
		if errors.As(err, &retry) {
			delay = retry.delay
		}
		a.detail, a.until = err.Error(), time.Now().Add(delay)
	case errors.Is(err, errContactMode), errors.Is(err, errContactMail), errors.Is(err, errContactKey), errors.Is(err, errContactPath):
		delay = 10 * time.Second
		a.detail, a.until = err.Error(), time.Now().Add(delay)
	}
	a.next[a.peer] = time.Now().Add(delay)
}

// Only known, signed room members can reach this path. The ephemeral mailbox
// proves liveness before we send an offer. Then use exactly the same targeted
// recovery, code checks and bilateral permissions as a manual reconnect.
func (a *roomAttempt) exchange(profile groupProfile, key ed25519.PrivateKey) error {
	a.group.diagnostics.add(diagCoordWait)
	pair, err := groupMailbox(a.ctx, a.client, a.server, profile, key, a.peer)
	if err != nil {
		if errors.Is(err, context.DeadlineExceeded) {
			a.group.diagnostics.add(diagCoordNoContact)
		}
		return err
	}
	a.group.diagnostics.add(diagCoordMatch)
	intro, cancel := context.WithTimeout(a.ctx, 18*time.Second)
	defer cancel()
	link := &contactLink{ctx: intro, client: a.client, server: a.server, pair: pair,
		cfg: profile.config(false), seen: make(contactHistory)}
	signal := contactAttempt{contactLink: link, room: true, nonce: unique(16)}
	offer, err := signal.introduce()
	cancel()
	if err != nil {
		return err
	}
	if !pair.leader && offer == "" {
		return errContactMail
	}
	if !a.command("recover", offer, "") {
		return context.Canceled
	}
	stage := "answer"
	if pair.leader {
		stage = "offer"
	}
	p, _ := a.wait(a.ctx, stage)
	if p == nil || p.Code == "" {
		return errContactPath
	}
	if err := signal.post(a.ctx, stage, p.Code); err != nil {
		return err
	}
	if pair.leader {
		reply, err := signal.receive(a.ctx, "answer")
		if err != nil {
			return err
		}
		if !a.command("finish", reply.Data, "") {
			return errContactMail
		}
	}
	checking, done := context.WithTimeout(a.ctx, roomCheckWindow)
	p, secret := a.wait(checking, "verify")
	done()
	if p == nil || secret == "" {
		return errContactPath
	}
	proof := func(x, y string) string { return mac(secret, "orbit-room-recovery/v1/"+x+"/"+y) }
	if err := signal.post(a.ctx, "proof", proof(signal.nonce, signal.peerNonce)); err != nil {
		return err
	}
	m, err := signal.receive(a.ctx, "proof")
	if err != nil {
		return err
	}
	if !hmac.Equal([]byte(m.Data), []byte(proof(signal.peerNonce, signal.nonce))) ||
		!a.command("confirm", "", p.Session) {
		return errContactMail
	}
	p, _ = a.wait(a.ctx, "allow")
	if p == nil || !a.command("allow", "", p.Session) {
		return errContactPath
	}
	// Keep ownership until *both* confirmations have arrived. Never clear
	// another recovery or an established edge when a deadline expires.
	for {
		g := a.group
		g.mu.Lock()
		linked, pending := a.pending.connected(), g.pending == a.pending
		g.mu.Unlock()
		if linked {
			return nil
		}
		if !pending || !waitContact(a.ctx, 100*time.Millisecond) {
			return errContactPath
		}
	}
}

func (a *roomAttempt) command(action, code, session string) bool {
	g := a.group
	g.mu.Lock()
	defer g.mu.Unlock()
	if a.ctx.Err() != nil || !a.eligible(g, a.peer) || g.pending != a.pending {
		return false
	}
	r := groupRequest{Action: action, Room: a.room, Peer: a.peer, Code: code, Session: session}
	if a.pending != nil {
		r.Ticket = a.pending.id
	}
	// An unrelated foreground command may have an error awaiting display.
	issue := g.issue
	ok := g.applyAction(r)
	if !g.broken {
		g.issue = issue
	}
	if ok && action == "recover" {
		a.pending = g.pending
		a.pending.coordinated = true
	}
	return ok
}

func (a *roomAttempt) wait(ctx context.Context, stage string) (*groupPending, string) {
	g := a.group
	for ctx.Err() == nil {
		g.mu.Lock()
		if !a.eligible(g, a.peer) || g.pending != a.pending {
			g.mu.Unlock()
			break
		}
		p := g.progress(a.pending)
		var secret string
		if stage == "verify" && p != nil && p.Stage == stage && p.Capable {
			e := a.pending.engine
			e.mu.Lock()
			if groupCodeMatches(e) && e.ext.Session == p.Session && e.direct != nil {
				secret = e.direct.key
			}
			e.mu.Unlock()
		}
		g.mu.Unlock()
		if p == nil || p.Stage == stage && (stage != "verify" || secret != "") {
			return p, secret
		}
		if !waitContact(ctx, 100*time.Millisecond) {
			break
		}
	}
	return nil, ""
}
