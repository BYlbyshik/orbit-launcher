package main

import (
	"context"
	"encoding/json"
	"sort"
	"strings"
	"time"
)

// Each pair is established and approved separately. Its member ID is a
// routing hint, never a credential. A confirmed call/chat cannot join here.
type groupNotice struct {
	Directory            *directorySignal `json:",omitempty"`
	Proof                []byte           `json:",omitempty"`
	Permit               *groupPermit     `json:",omitempty"`
	Epochs               *groupEpochs     `json:",omitempty"`
	Bridge               bool             `json:",omitempty"`
	Kind, Room, From, To string
	Who                  *groupIdentity
	Binding              string
}

func validGroupBinding(s string) bool {
	if len(s) == 0 || len(s) > 512 {
		return false
	}
	for _, r := range s {
		if !(r >= 'a' && r <= 'z' || r >= 'A' && r <= 'Z' || r >= '0' && r <= '9' || r == '-' || r == '_') {
			return false
		}
	}
	return true
}

func (p *groupPeer) connected() bool {
	return p != nil && p.pipe != nil && p.pipe.ctx.Err() == nil && p.hello && p.mine && p.theirs && p.admitted
}

// Caller holds e.mu. The welcome snapshot and current display must agree,
// including on a delayed click after the last poll.
func groupCodeMatches(e *Engine) bool {
	return e != nil && e.view.Online && !e.view.Paused && e.ext != nil &&
		e.ext.Session != "" && e.ext.Verify != "" && e.ext.Verify == e.view.Verify
}

func (p *groupPeer) checks(session string, bound bool) bool {
	if p == nil || p.engine == nil {
		return false
	}
	e := p.engine
	e.mu.Lock()
	defer e.mu.Unlock()
	if !groupCodeMatches(e) {
		return false
	}
	if bound {
		return e.ext.ready() && e.lan == p.link && p.pipe != nil && p.pipe.ctx.Err() == nil
	}
	return e.ext.Session == session && e.ext.Capable
}

// The engine lock also covers reading the code and attaching the link.
func (g *groupService) bind(p *groupPeer, l *ipLink) {
	if p.pipe != nil || !groupCodeMatches(p.engine) || !p.engine.ext.ready() || l == nil || p.engine.lan != l {
		return
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.closed || l.ctx.Err() != nil || !l.capable || l.group != nil || l.port != nil {
		return
	}
	ctx, cancel := context.WithCancel(l.ctx)
	q := &groupPipe{ctx: ctx, stop: cancel, signals: p.engine.ext.rx, control: make(chan string, 16), data: make(chan frameIP, 32), texts: make(chan string, groupTextBurst)}
	q.mcp = make(chan string, groupTextBurst)
	q.proofs = make(chan string, 2)
	q.avatars = make(chan string, 10)
	p.pipe = q
	g.diagnostics.add(diagOg3Verified)
	p.link = l
	q.onPause = func(paused bool) { g.pausePeer(p, q, paused) }
	l.group = q
	p.token = unique(12)
	go g.runPeer(p, q)
}
func (g *groupService) unbind(p *groupPeer) {
	if p.pipe == nil {
		return
	}
	if d := g.device; d != nil && d.fixed != nil && d.fixed[p.remote.ID] == p.id {
		g.stopDevice()
	}
	g.route(p, false)
	p.link.mu.Lock()
	if p.link.group == p.pipe {
		p.link.group = nil
	}
	p.pipe.stop()
	p.link.mu.Unlock()
	p.binding = ""
	p.mcp = peerMCP{}
	p.chatIdentity = groupChatIdentity{}
	p.avatar = peerAvatar{}
	p.pipe = nil
	g.directoryGone(p)
}
func (g *groupService) runPeer(p *groupPeer, q *groupPipe) {
	pulse := time.NewTicker(time.Second)
	defer pulse.Stop()
	for {
		var notice groupNotice
		var frame frameIP
		var textFrame, mcpFrame, proofFrame, avatarFrame string
		var signal extensionEvent
		var tick bool
		select {
		case <-q.ctx.Done():
		case body := <-q.control:
			if json.Unmarshal([]byte(body), &notice) != nil {
				continue
			}
		case frame = <-q.data:
		case textFrame = <-q.texts:
		case mcpFrame = <-q.mcp:
		case proofFrame = <-q.proofs:
		case avatarFrame = <-q.avatars:
		case signal = <-q.signals:
		case <-pulse.C:
			tick = true
		}
		g.mu.Lock()
		if g.closed || p.pipe != q {
			g.mu.Unlock()
			return
		}
		if q.ctx.Err() != nil {
			g.diagnostics.add(diagPeerLost)
			replacing := g.pending != nil && g.pending.recovery && g.pending.replaces == p.id
			if !replacing {
				if p.admitted && g.profile.approved(p.remote.ID) {
					g.issue = "Связь прервалась. Orbit проверит доступные способы восстановления. При необходимости нажмите «Связаться»."
				} else {
					g.issue = "Прямая связь прервана. Обменяйтесь новыми кодами с этим участником."
				}
			}
			g.drop(p)
			if p.admitted && !replacing {
				g.lostRoomPath(p.remote.ID, time.Now())
			}
			g.mu.Unlock()
			return
		}
		switch {
		case tick:
			if p.connected() {
				pulse.Stop()
			}
			if !p.hello {
				g.greet(p, "hello")
			}
			if !p.connected() && time.Since(p.born) > 10*time.Minute {
				g.diagnostics.add(diagOg3Expired)
				g.drop(p)
			}
		case signal.Lane == "network":
			g.receiveBridge(p, signal)
		case textFrame != "":
			g.receiveText(p, textFrame)
		case mcpFrame != "":
			g.receiveMCP(p, mcpFrame)
		case proofFrame != "":
			g.receiveChatProof(p, proofFrame)
		case avatarFrame != "":
			g.receiveAvatar(p, avatarFrame)
		case frame.owner != nil:
			if frame.owner == q.lease {
				g.receiveIP(p, frame.body)
			}
		default:
			g.notice(p, notice)
		}
		g.mu.Unlock()
	}
}

func (p *groupPeer) enqueue(n groupNotice) bool {
	if p.pipe == nil || p.pipe.ctx.Err() != nil {
		return false
	}
	n.From = p.token
	n.To = p.other
	b, err := json.Marshal(n)
	if err != nil || len(b) > 1900 {
		return false
	}
	select {
	case p.link.commands <- "g1:" + string(b):
		return true
	default:
		return false
	}
}
func (p *groupPeer) send(kind string, id *groupIdentity) bool {
	return p.enqueue(groupNotice{Kind: kind, Who: id})
}

// Authenticated greetings and membership are handled in group_membership.go.
func (g *groupService) notice(p *groupPeer, n groupNotice) {
	if !validGroupID(n.From) || p.other != "" && p.other != n.From {
		return
	}
	if n.Kind == "hello" || n.Kind == "welcome" {
		g.greeting(p, n)
		return
	}
	if !p.hello || n.From != p.other || n.To != p.token {
		return
	}
	if n.Kind == "permit" && g.pending == p && p.mine && p.theirs && p.remote.ID == g.profile.Founder && g.profile.Auth == nil && n.Permit != nil {
		p.issued = n.Permit
		g.consent(p)
		return
	}
	if n.Kind == "allow" {
		p.theirs = true
		g.consent(p)
		return
	}
	if !p.connected() {
		return
	}
	switch n.Kind {
	case "vpn-request1":
		g.vpnRequestNotice(p, n)
	case "directory1":
		g.directoryNotice(p, n.Directory)
	case "chat-id1":
		if n.Binding == p.chatIdentity.binding && n.Binding != "" {
			p.chatIdentity.supported = true
		}
	case "mcp1":
		g.mcpNotice(p, n.Binding)
	case "epochs":
		if n.Epochs != nil {
			g.mergeEpochs(*n.Epochs)
		}
	case "text-ack":
		p.media.ack(n.Binding)
	case "coord1":
		if validGroupBinding(n.Binding) {
			p.binding = n.Binding
		}
	case "up":
		p.up = true
		g.route(p, g.device != nil && g.device.dev != nil)
	case "down":
		p.up = false
		g.route(p, false)
	case "profile":
		if n.Who != nil && n.Who.valid() && p.remote.ID == n.Who.ID && p.remote.Slot == n.Who.Slot && p.remote != *n.Who {
			p.remote = *n.Who
			g.remember(p)
			g.shareHint(p, p.remote.Share)
			g.directoryChanged()
		}
	case "unhint":
		if n.Who != nil && g.hints[n.Who.ID].viaTicket == p.id {
			delete(g.hints, n.Who.ID)
		}
	case "hint":
		// Only consented, directly known neighbours are advertised, never
		// forwarded addresses or an automatic trust relationship.
		if n.Who != nil && n.Who.Share && g.memberAllowed(*n.Who) && len(g.hints) < groupMax {
			for _, m := range g.profile.Members {
				if m.ID == n.Who.ID {
					return
				}
			}
			g.hints[n.Who.ID] = groupHint{groupIdentity: *n.Who, viaTicket: p.id, capable: p.bridgeCapable && n.Bridge}
		}
	}
}
func (g *groupService) consent(p *groupPeer) {
	if g.pending != p || !p.hello || !p.mine || !p.theirs || p.admitted {
		return
	}
	if g.profile.Auth == nil && p.issued == nil {
		return
	}
	var old *groupPeer
	if p.recovery {
		old = g.member(p.expected)
		if !g.profile.approved(p.expected) || p.remote.ID != p.expected || p.access != "allow" ||
			old != nil && old.id != p.replaces {
			g.diagnostics.add(diagPeerDenied)
			g.drop(p)
			return
		}
	}
	if !p.checks("", true) || !g.admission(p) {
		g.diagnostics.add(diagPeerDenied)
		g.drop(p)
		return
	}
	// OG3 has no sender timestamp. Only the issuer knows whether its live
	// offer has expired. Switch after finish, code verification and mutual
	// consent, never on a pasted or cancelled code.
	if old != nil {
		g.drop(old)
	}
	p.admitted = true
	g.pending = nil
	g.diagnostics.add(diagPeerLinked)
	if p.recovery {
		g.diagnostics.add(diagRecoverySuccess)
	}
	p.media.start(p)
	g.startChatIdentity(p)
	if g.mcp.enabled {
		g.openMCPPeer(p)
	}
	if len(g.profile.Auth.Epochs.Values) > 0 {
		p.enqueue(groupNotice{Kind: "epochs", Epochs: &g.profile.Auth.Epochs})
	}
	g.publishVPN(p)
	p.vpnRequestReady()
	g.directoryJoined(p)
	for _, other := range g.peers {
		if other == p || !other.connected() {
			continue
		}
		if p.remote.Share {
			other.enqueue(groupNotice{Kind: "hint", Who: &p.remote, Bridge: p.bridgeCapable})
		}
		if other.remote.Share {
			p.enqueue(groupNotice{Kind: "hint", Who: &other.remote, Bridge: other.bridgeCapable})
		}
	}
}

func (g *groupService) progress(p *groupPeer) *groupPending {
	v := &groupPending{Ticket: p.id, Peer: p.remote.ID, Name: p.remote.Alias, Stage: "preparing"}
	if v.Peer == "" {
		v.Peer = p.expected
	}
	if p.recovery {
		v.Recovery = true
		v.Allowed = g.profile.approved(v.Peer) && g.profile.vpnAllowed(v.Peer)
	}
	e := p.engine
	e.mu.Lock()
	running, online, paused := e.view.Running, e.view.Online, e.view.Paused
	state := e.view.State
	v.PathHint = e.view.PathHint
	mismatch := online && e.ext != nil && e.ext.Verify != "" && e.ext.Verify != e.view.Verify
	if groupCodeMatches(e) {
		if !p.diagnosticVerification {
			p.diagnosticVerification = true
			g.diagnostics.add(diagOg3Verify)
		}
		v.Stage = "verify"
		v.Session = e.ext.Session
		v.Verify = e.ext.Verify
		v.Local = e.ext.LocalOK
		v.Remote = e.ext.RemoteOK
		v.Capable = e.ext.Capable
		if e.ext.ready() && e.lan != nil && !paused {
			g.bind(p, e.lan)
		}
	}
	e.mu.Unlock()
	if mismatch {
		g.diagnostics.add(diagOg3Mismatch)
		g.issue = "Код сверки изменился. Подключение отменено."
		g.drop(p)
		return nil
	}
	if !running || paused || time.Since(p.born) > 10*time.Minute {
		switch {
		case !running && state != "":
			g.diagnostics.add(diagOg3Failed)
			g.issue = strings.TrimSpace(state + " " + v.PathHint)
		case paused:
			g.diagnostics.add(diagPeerLost)
			g.issue = "Связь прервана до сверки. Обменяйтесь новыми кодами."
		default:
			g.diagnostics.add(diagOg3Expired)
			g.issue = errExpiredOffer.Error()
		}
		g.drop(p)
		return nil
	}
	if p.hello {
		v.Stage = "allow"
		v.Local = p.mine
		v.Remote = p.theirs
		v.Session = p.token
	} else if !online {
		info := e.directInfo()
		if info.Stage == "checking" {
			v.Stage = "checking"
		}
		if (info.Stage == "offer" || info.Stage == "answer") && info.Code != "" {
			v.Code = g.card(info.Code)
			if v.Code == "" {
				g.issue = "Нужен компактный код Orbit 3."
				g.drop(p)
				return nil
			}
			v.Stage = info.Stage
			v.Seconds = int(info.RemainingSeconds)
		}
	}
	return v
}
func (g *groupService) view() groupView {
	var pending *groupPending
	if g.pending != nil {
		pending = g.progress(g.pending)
		if pending != nil {
			g.progressBridge(pending)
			if g.pending != nil && g.pending.coordinated {
				pending.Coordinated = true
				pending.Code, pending.Verify, pending.Session = "", "", ""
			}
		}
	}
	profile := g.profile
	v := groupView{Messages: append([]groupText{}, g.messages...), SentMessages: append([]groupText{}, g.sentMessages...), Stun: profile.Stun, Room: profile.Room, Self: profile.Self.ID, Name: profile.Name, Alias: profile.Self.Alias, Share: profile.Self.Share, Error: g.issue,
		Founder: profile.owner(), Joining: g.joining, Pending: pending}
	v.Coordination = g.pollCoordinator(time.Now())
	v.MCPEnabled = g.mcp.enabled
	g.mcpAPIStatus(&v)
	v.MCPEvents = append([]mcpEvent{}, g.mcp.events...)
	if profile.Room == "" {
		return v
	}
	g.memberStatus(&v)
	if g.device != nil {
		v.Active = g.device.dev != nil
		v.Starting = !v.Active
	}
	v.Members = []groupMemberView{}
	v.Hints = []groupHint{}
	v.Offers = g.bridgeOffers()
	v.Address = groupIP(profile.Subnet, profile.Self.Slot).String()
	for _, m := range profile.Members {
		row := groupMemberView{ID: m.ID, Name: m.Alias, Address: groupIP(profile.Subnet, m.Slot).String(), Phase: "offline", Founder: m.ID == profile.Founder}
		row.Approved = profile.approved(m.ID)
		row.CanRevoke = profile.owner() && row.Approved && !row.Founder
		row.Allowed = row.Approved && profile.vpnAllowed(m.ID)
		if p := g.member(m.ID); p != nil && p.connected() {
			row.Ticket = p.id
			row.Binding = p.binding
			row.Phase = "linked"
			row.Linked = true
			if p.reconnecting {
				row.Phase = "recovering"
			}
			row.vpnRequestView = p.vpnRequestsView()
			if row.Approved && p.checks("", true) {
				row.TextReceipts = p.media.textReceipts()
				if !p.reconnecting {
					p.avatar.view(&row)
				}
			}
			if g.chatIdentityReady(p) {
				row.ChatBinding = p.chatIdentity.binding
				row.ChatProof = p.chatIdentity.proof
			}
			row.MCPReady = g.mcpReady(p)
			p.media.status(p, &row)
			row.Remote = p.up
			row.Active = p.routed
			row.Tx = p.tx
			row.Rx = p.rx
			v.Ready = v.Ready || row.Allowed
		}
		v.Members = append(v.Members, row)
	}
	for _, hint := range g.hints {
		if g.member(hint.ID) == nil {
			v.Hints = append(v.Hints, g.visibleHint(hint))
		}
	}
	g.directoryView(&v)
	sort.Slice(v.Hints, func(i, j int) bool { return v.Hints[i].ID < v.Hints[j].ID })
	return v
}

// A lease belongs to a verified direct edge, not to the entire room.
func (g *groupService) peerAt(slot byte) *groupPeer {
	for _, p := range g.peers {
		if p.remote.Slot == slot && p.connected() {
			return p
		}
	}
	return nil
}
func (p *groupPeer) wire(payload string) string {
	return "g1:d" + p.token + "." + p.other + "." + payload
}
func (p *groupPeer) unwrap(encoded string) (string, bool) {
	return strings.CutPrefix(encoded, p.other+"."+p.token+".")
}
