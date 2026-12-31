package main

import (
	"encoding/base64"
	"encoding/json"
	"sort"
	"time"
)

// A common friend can introduce two visible peers. Only the invitation and
// reply travel through that friend. Establishing trust, choosing access and
// carrying traffic still happen independently on the new direct connection.
type groupHint struct {
	groupIdentity
	Via, ViaName, Ticket string
	viaTicket            string
	capable              bool
}

type bridgeOffer struct {
	Peer, Alias, Via, ViaName, Ticket, Run string
	Internet                               bool
	code                                   string
	expiry                                 time.Time
}
type bridgeSignal struct {
	Room, Run, From, To, Via, Kind, Code string
}
type bridgeProgress struct {
	offer           bridgeOffer
	answering, sent bool
}
type bridgeForward struct {
	left, right string
	expiry      time.Time
}
type bridgeDirectory struct {
	offers    map[string]bridgeOffer
	forwarded map[string]bridgeForward
}

const bridgeTTL = 2 * time.Minute

func (g *groupService) visibleHint(h groupHint) groupHint {
	if via := g.peers[h.viaTicket]; h.capable && g.profile.Self.Share && via.connected() && via.checks("", true) {
		h.Via, h.ViaName, h.Ticket = via.remote.ID, via.remote.Alias, via.id
	}
	return h
}

func (g *groupService) shareHint(p *groupPeer, enable bool) {
	if g.closed || (enable && !p.connected()) || (!enable && !(p.mine && p.theirs && p.hello)) {
		return
	}
	for _, q := range g.peers {
		if q == p || !q.connected() {
			continue
		}
		if enable {
			q.enqueue(groupNotice{Kind: "hint", Who: &p.remote, Bridge: p.bridgeCapable})
		} else {
			q.enqueue(groupNotice{Kind: "unhint", Who: &groupIdentity{ID: p.remote.ID}})
		}
	}
}

func (g *groupService) removeBridge(p *groupPeer) {
	if p.remote.Share {
		g.shareHint(p, false)
	}
	for key, h := range g.hints {
		if h.viaTicket == p.id {
			delete(g.hints, key)
		}
	}
	for run, offer := range g.bridge.offers {
		if offer.Ticket == p.id {
			delete(g.bridge.offers, run)
		}
	}
	for run, forward := range g.bridge.forwarded {
		if forward.left == p.id || forward.right == p.id {
			delete(g.bridge.forwarded, run)
		}
	}
	if p.bridge != nil && !p.hello {
		progress := p.bridge
		if !progress.answering && progress.sent {
			g.sendBridge(progress.offer, "cancel", "")
		}
		if progress.answering && !progress.sent {
			g.sendBridge(progress.offer, "decline", "")
		}
		o := progress.offer
		if via := g.peers[o.Ticket]; via != nil && g.privateIntroduction(via, o.Peer, o.Run) {
			via.sendDirectory(directorySignal{Kind: "end", Handle: directoryHandle(via.token, o.Peer), Run: o.Run})
			via.finishIntroduction(via.token, o.Peer, o.Run)
		}
	}
}

func (g *groupService) pruneBridge(now time.Time) {
	for run, offer := range g.bridge.offers {
		h := g.hints[offer.Peer]
		if !g.profile.Self.Share || h.viaTicket != offer.Ticket || g.member(offer.Peer) != nil || !now.Before(offer.expiry) {
			delete(g.bridge.offers, run)
		}
	}
	for run, f := range g.bridge.forwarded {
		if !now.Before(f.expiry) {
			delete(g.bridge.forwarded, run)
		}
	}
}
func (g *groupService) bridgeOffers() []bridgeOffer {
	g.pruneBridge(time.Now())
	list := make([]bridgeOffer, 0, len(g.bridge.offers))
	for _, offer := range g.bridge.offers {
		list = append(list, offer)
	}
	sort.Slice(list, func(i, j int) bool { return list[i].Run < list[j].Run })
	return list
}

// Reuse the bounded, separately rate-limited network lane. Never enqueue an
// address on the text or IP channel, and never relay arbitrary user bytes.
func (p *groupPeer) sendBridge(s bridgeSignal) bool {
	if !p.connected() || !p.bridgeCapable || !p.checks("", true) {
		return false
	}
	event := extensionEvent{Lane: "network", Data: pack(struct {
		Payload string `json:"payload"`
	}{base64.RawURLEncoding.EncodeToString(pack(s))})}
	if !validEvent(event) {
		return false
	}
	e := p.engine
	e.mu.Lock()
	defer e.mu.Unlock()
	x := e.ext
	if x == nil || x.Session != p.media.session || !x.ready() || len(x.tx) >= cap(x.tx)/2 || !x.signals.allowSend(time.Now()) {
		return false
	}
	select {
	case x.tx <- extensionRequest{event, make(chan error, 1)}:
		return true
	default:
		return false
	}
}

func (g *groupService) sendBridge(offer bridgeOffer, kind, code string) bool {
	via := g.peers[offer.Ticket]
	if !via.connected() || via.remote.ID != offer.Via || !g.profile.Self.Share && !g.privateIntroduction(via, offer.Peer, offer.Run) {
		return false
	}
	return via.sendBridge(bridgeSignal{Room: g.profile.Room, From: g.profile.Self.ID, To: offer.Peer, Via: offer.Via, Run: offer.Run, Kind: kind, Code: code})
}

func (g *groupService) bridgeAction(r groupRequest) bool {
	if g.joining || g.profile.Room == "" {
		return false
	}
	if r.Action == "bridge-manual" {
		if g.pending == nil || g.pending.id != r.Ticket || g.pending.bridge == nil {
			return false
		}
		g.pending.bridge = nil
		return true
	}
	now := time.Now()
	g.pruneBridge(now)
	h := g.visibleHint(g.hints[r.Peer])
	if h.Ticket == "" || h.Ticket != r.Ticket || !h.Share {
		return false
	}
	offer := g.bridge.offers[r.Session]
	if r.Action != "bridge-offer" && (offer.Peer != h.ID || offer.Ticket != h.Ticket || offer.Via != h.Via) {
		return false
	}
	if r.Action == "bridge-decline" {
		delete(g.bridge.offers, r.Session)
		g.sendBridge(offer, "decline", "")
		return true
	}
	answering := r.Action == "bridge-answer"
	next := groupRequest{Action: "offer", Peer: r.Peer, Room: g.profile.Room}
	if answering {
		next.Action = "answer"
		next.Code = offer.code
	} else {
		offer = bridgeOffer{Peer: h.ID, Alias: h.Alias, Via: h.Via, ViaName: h.ViaName, Ticket: h.Ticket, Run: unique(12), expiry: now.Add(bridgeTTL)}
	}
	if !g.startPeer(next) {
		return false
	}
	g.pending.bridge = &bridgeProgress{offer: offer, answering: answering}
	if answering {
		delete(g.bridge.offers, r.Session)
	}
	return true
}

func (g *groupService) progressBridge(out *groupPending) {
	p := g.pending
	if p == nil || p.bridge == nil {
		return
	}
	step := p.bridge
	if out.Stage == "verify" || out.Stage == "allow" {
		p.bridge = nil
		return
	}
	offer := step.offer
	if !step.sent && (!time.Now().Before(offer.expiry) || !g.profile.Self.Share && !g.privateIntroduction(g.peers[offer.Ticket], offer.Peer, offer.Run) || !g.peers[offer.Ticket].connected()) {
		p.bridge = nil
		g.issue = "Посредник недоступен. Можно передать код вручную."
		return
	}
	if !step.answering && step.sent && p.remote.ID == "" && (!g.peers[offer.Ticket].connected() || !time.Now().Before(offer.expiry)) {
		p.bridge = nil
		g.issue = "Ответ не получен. Передайте код вручную."
		return
	}
	if !step.sent && out.Code != "" {
		kind := "offer"
		if step.answering {
			kind = "answer"
		}
		if out.Stage != kind || !g.sendBridge(offer, kind, out.Code) {
			p.bridge = nil
			g.issue = "Не удалось передать код через общего участника. Передайте его вручную."
			return
		}
		step.sent = true
		if via := g.peers[offer.Ticket]; step.answering && via != nil {
			via.finishIntroduction(via.token, offer.Peer, offer.Run)
		}
	}
	out.Bridged = true
	out.ViaName = offer.ViaName
	if out.Peer == "" {
		out.Peer = offer.Peer
		out.Name = offer.Alias
	}
}

func (g *groupService) receiveBridge(p *groupPeer, event extensionEvent) {
	if !p.connected() || !p.bridgeCapable || !p.checks("", true) || !validEvent(event) {
		return
	}
	var env struct{ Payload string }
	if json.Unmarshal(event.Data, &env) != nil {
		return
	}
	raw, err := base64.RawURLEncoding.Strict().DecodeString(env.Payload)
	var s bridgeSignal
	if err != nil || json.Unmarshal(raw, &s) != nil || s.Room != g.profile.Room || !validGroupID(s.Run) ||
		!validGroupID(s.From) || !validGroupID(s.To) || s.From == s.To || s.From == s.Via || s.To == s.Via {
		return
	}
	var card groupCard
	switch s.Kind {
	case "offer", "answer":
		var ok bool
		card, ok = readGroupCard(s.Code, s.Kind == "offer")
		if !ok || card.Name != g.profile.Name || card.Target != s.To || card.Sender.ID != s.From ||
			card.Room != g.profile.Room || card.Founder != g.profile.Founder || card.Subnet != g.profile.Subnet {
			return
		}
		if _, err := parseCard(card.Code, s.Kind == "answer"); err != nil {
			return
		}
	case "decline", "cancel":
		if s.Code != "" {
			return
		}
	default:
		return
	}
	now := time.Now()
	g.pruneBridge(now)
	if s.Via == g.profile.Self.ID {
		// At most one hop, with public visibility or one mutually agreed
		// introduction. New tickets cannot complete an earlier request.
		to := g.member(s.To)
		if p.remote.ID != s.From || !to.connected() || (!p.remote.Share || !to.remote.Share) && !g.privateForward(p, to, s) ||
			(s.Code != "" && p.remote != card.Sender) {
			return
		}
		run, exists := g.bridge.forwarded[s.Run]
		if s.Kind == "offer" {
			if exists || len(g.bridge.forwarded) >= 64 {
				return
			}
			for _, r := range g.bridge.forwarded {
				if r.left == p.id && r.right == to.id {
					return
				}
			}
			if !to.sendBridge(s) {
				return
			}
			if g.bridge.forwarded == nil {
				g.bridge.forwarded = make(map[string]bridgeForward)
			}
			g.bridge.forwarded[s.Run] = bridgeForward{p.id, to.id, now.Add(bridgeTTL)}
			return
		}
		if !exists {
			return
		}
		if s.Kind == "cancel" {
			if run.left != p.id || run.right != to.id {
				return
			}
		} else if run.right != p.id || run.left != to.id {
			return
		}
		if to.sendBridge(s) {
			delete(g.bridge.forwarded, s.Run)
			p.finishIntroduction(p.other, s.To, s.Run)
			to.finishIntroduction(to.other, s.From, s.Run)
		}
		return
	}
	if s.To != g.profile.Self.ID || s.Via != p.remote.ID {
		return
	}
	h := g.hints[s.From]
	if g.privateIntroduction(p, s.From, s.Run) {
		key := directoryHandle(p.token, s.From)
		x := p.directory.pair(key)
		if x.outgoing != (s.Kind == "decline" || s.Kind == "answer") {
			return
		}
		if s.Kind == "offer" {
			if !g.startDirectoryBridge(p, card.Sender, s.Run, s.Code) {
				p.sendDirectory(directorySignal{Kind: "end", Handle: key, Run: s.Run})
				delete(p.directory.pairs, key)
			}
			return
		}
		delete(p.directory.pairs, key)
		if s.Kind == "cancel" {
			if pending := g.pending; pending != nil && pending.bridge != nil && pending.bridge.offer.Ticket == p.id && pending.bridge.offer.Peer == s.From && pending.bridge.offer.Run == s.Run {
				g.drop(pending)
			}
			return
		}
	} else if !g.profile.Self.Share || h.viaTicket != p.id || !h.capable || !h.Share || (s.Code != "" && card.Sender != h.groupIdentity) {
		return
	}
	switch s.Kind {
	case "offer":
		if len(g.bridge.offers) >= 8 || !g.compatible(card) {
			return
		}
		for _, o := range g.bridge.offers {
			if o.Peer == s.From {
				return
			}
		}
		if g.bridge.offers == nil {
			g.bridge.offers = make(map[string]bridgeOffer)
		}
		if _, exists := g.bridge.offers[s.Run]; exists {
			return
		}
		g.bridge.offers[s.Run] = bridgeOffer{Peer: s.From, Alias: h.Alias, Ticket: p.id, Via: s.Via, ViaName: p.remote.Alias, Run: s.Run, Internet: card.Extended, code: s.Code, expiry: now.Add(bridgeTTL)}
	case "cancel":
		if o := g.bridge.offers[s.Run]; o.Peer == s.From && o.Ticket == p.id {
			delete(g.bridge.offers, s.Run)
		}
	case "decline", "answer":
		pending := g.pending
		if pending == nil || pending.bridge == nil || pending.bridge.answering || !pending.bridge.sent || pending.remote.ID != "" {
			return
		}
		o := pending.bridge.offer
		if o.Ticket != p.id || o.Peer != s.From || o.Run != s.Run {
			return
		}
		if s.Kind == "decline" {
			g.drop(pending)
			g.issue = "Друг отклонил предложение связи."
			return
		}
		if !g.action(groupRequest{Action: "finish", Room: s.Room, Ticket: pending.id, Peer: s.From, Code: s.Code}) {
			pending.bridge = nil
		}
	}
}
