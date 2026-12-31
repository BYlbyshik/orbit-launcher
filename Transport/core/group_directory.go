package main

import (
	"crypto/sha256"
	"encoding/hex"
	"sort"
	"time"
)

// A room roster is not a contact list. Only the authenticated founder can
// supply it. Do not copy it into Members, permits, routes or chat history.
// Handles change on every founder connection. A client can recognise a
// previously verified ID, but never learns an undisclosed ID or slot.
type directoryEntry struct {
	Handle, Name, Ticket, Run              string
	Online, CanRequest, Incoming, Outgoing bool
}
type directoryItem struct {
	Handle             string
	Name               string `json:",omitempty"`
	Online, CanRequest bool
}
type directorySignal struct {
	Kind   string
	Rows   []directoryItem `json:",omitempty"`
	Offset int             `json:",omitempty"`
	More   bool            `json:",omitempty"`
	Handle string          `json:",omitempty"`
	Run    string          `json:",omitempty"`
	Reveal *groupIdentity  `json:",omitempty"`
}
type directoryPair struct {
	run, via           string
	outgoing, accepted bool
	expiry             time.Time
}
type peerDirectory struct {
	ready, dirty, sending bool
	rows                  []directoryItem
	offset                int
	next                  []directoryItem
	pairs                 map[string]directoryPair
	cooldown              time.Time
	sentAt                time.Time
	reply                 string
}

func directoryHandle(viewerToken, id string) string {
	h := sha256.Sum256([]byte("orbit-directory/1/" + viewerToken + "/" + id))
	return hex.EncodeToString(h[:12])
}

func (p *groupPeer) sendDirectory(s directorySignal) bool {
	return p.connected() && p.enqueue(groupNotice{Kind: "directory1", Directory: &s})
}

// The link's control queue is deliberately bounded. Never block its
// readers under the service lock or discard a page acknowledgement.
func (p *groupPeer) directoryReply(kind string) {
	p.directory.reply = ""
	if !p.sendDirectory(directorySignal{Kind: kind}) {
		p.directory.reply = kind
	}
}
func (g *groupService) directoryJoined(p *groupPeer) {
	if p.remote.ID == g.profile.Founder {
		p.directoryReply("ready")
	}
	g.directoryChanged()
}

// Short disconnects keep the same verified ticket, but a page or its
// acknowledgement may have been lost. Start a fresh roster on recovery.
func (g *groupService) directoryPause(p *groupPeer, paused bool) {
	if !p.admitted {
		return
	}
	if g.profile.owner() {
		d := &p.directory
		if d.ready {
			d.sending = false
			d.offset = len(d.rows)
		}
		g.directoryChanged()
	} else if !paused && p.remote.ID == g.profile.Founder {
		p.directoryReply("ready")
	}
}

func (g *groupService) directoryGone(p *groupPeer) {
	if !p.admitted || g.closed || !g.profile.owner() {
		return
	}
	for _, q := range g.peers {
		for h, x := range q.directory.pairs {
			if x.via == p.id {
				delete(q.directory.pairs, h)
				q.sendDirectory(directorySignal{Kind: "end", Handle: h, Run: x.run})
			}
		}
	}
	g.directoryChanged()
}
func (g *groupService) directoryChanged() {
	if g.closed || !g.profile.owner() {
		return
	}
	for _, p := range g.peers {
		if p.connected() && !p.reconnecting && p.directory.ready {
			p.directory.dirty = true
			if !p.directory.sending {
				g.directoryPage(p)
			}
		}
	}
}

// A large room cannot fit the control queue in one burst. Send one page at
// a time; the receiver acknowledges each page before the next one is sent.
func (g *groupService) directoryPage(p *groupPeer) {
	d := &p.directory
	if d.offset == len(d.rows) {
		d.sending = false
		if !d.dirty {
			return
		}
		d.dirty = false
		d.rows = nil
		d.offset = 0
		live := make(map[string]*groupPeer, len(g.peers))
		for _, q := range g.peers {
			if q.connected() && !q.reconnecting {
				live[q.remote.ID] = q
			}
		}
		for _, grant := range g.profile.Auth.Grants {
			if grant.ID == p.remote.ID {
				continue
			}
			item := directoryItem{Handle: directoryHandle(p.other, grant.ID)}
			if q := live[grant.ID]; q != nil {
				item.Online = true
				item.CanRequest = q.directory.ready && q.bridgeCapable && p.bridgeCapable
				if q.remote.Share {
					item.Name = q.remote.Alias
				}
			}
			d.rows = append(d.rows, item)
		}
		sort.Slice(d.rows, func(i, j int) bool { return d.rows[i].Handle < d.rows[j].Handle })
	}
	end := d.offset
	size := 0
	for end < len(d.rows) {
		size += len(pack(d.rows[end])) + 1
		if size > 1450 {
			break
		}
		end++
	}
	if p.sendDirectory(directorySignal{Kind: "page", Rows: d.rows[d.offset:end], Offset: d.offset, More: end < len(d.rows)}) {
		d.offset = end
		d.sending = true
		d.sentAt = time.Now()
	} else {
		d.dirty = true
		d.sending = false
		d.offset = len(d.rows)
	}
}
func (d *peerDirectory) pair(h string) directoryPair {
	if x := d.pairs[h]; time.Now().Before(x.expiry) {
		return x
	}
	delete(d.pairs, h)
	return directoryPair{}
}
func (d *peerDirectory) put(h string, x directoryPair) bool {
	if d.pairs == nil {
		d.pairs = make(map[string]directoryPair)
	}
	if len(d.pairs) >= 12 {
		for k := range d.pairs {
			d.pair(k)
		}
		if len(d.pairs) >= 12 {
			return false
		}
	}
	d.pairs[h] = x
	return true
}
func (g *groupService) directoryView(v *groupView) {
	if g.profile.owner() {
		for _, p := range g.peers {
			if !p.connected() || p.reconnecting || !p.directory.ready {
				continue
			}
			d := &p.directory
			if d.sending && time.Since(d.sentAt) > 10*time.Second {
				d.offset = len(d.rows)
				d.dirty, d.sending = true, false
			}
			if d.dirty && !d.sending {
				g.directoryPage(p)
			}
		}
		return
	}
	p := g.member(g.profile.Founder)
	if !p.connected() || p.reconnecting || !g.profile.approved(p.remote.ID) {
		return
	}
	if p.directory.reply != "" {
		p.directoryReply(p.directory.reply)
	}
	if !p.directory.ready {
		return
	}
	v.DirectoryReady = true
	exclude := map[string]bool{}
	hide := func(id string) { exclude[directoryHandle(p.token, id)] = true }
	for _, m := range v.Members {
		hide(m.ID)
	}
	if v.Pending != nil {
		hide(v.Pending.Peer)
	}
	for _, o := range v.Offers {
		hide(o.Peer)
	}
	shown := map[string]bool{}
	for _, row := range p.directory.rows {
		if exclude[row.Handle] {
			continue
		}
		x := p.directory.pair(row.Handle)
		item := directoryEntry{Handle: row.Handle, Name: row.Name, Ticket: p.id, Online: row.Online, CanRequest: row.CanRequest, Run: x.run}
		if x.run != "" {
			item.Incoming = !x.outgoing && !x.accepted
			item.Outgoing = !item.Incoming
		}
		shown[row.Handle] = true
		v.Directory = append(v.Directory, item)
	}
	// Preserve existing public bridge buttons when available, never list the
	// same person twice. A pending private request takes priority.
	hints := v.Hints[:0]
	for _, h := range v.Hints {
		k := directoryHandle(p.token, h.ID)
		if !shown[k] || h.Ticket != "" && p.directory.pair(k).run == "" {
			hints = append(hints, h)
			delete(shown, k)
		}
	}
	v.Hints = hints
	rows := v.Directory[:0]
	for _, item := range v.Directory {
		if shown[item.Handle] {
			rows = append(rows, item)
		}
	}
	v.Directory = rows
}
func (g *groupService) directoryNotice(p *groupPeer, s *directorySignal) {
	if s == nil || !g.profile.approved(p.remote.ID) || !p.checks("", true) {
		return
	}
	d := &p.directory
	if g.profile.owner() {
		switch s.Kind {
		case "ready":
			if !d.ready {
				d.ready = true
				g.directoryChanged()
			} else if !p.reconnecting {
				// A peer may recover before the other end detects a pause.
				d.dirty = true
				if !d.sending {
					g.directoryPage(p)
				}
			}
		case "next":
			if d.sending {
				g.directoryPage(p)
			}
		case "request", "accept", "end":
			g.directoryForward(p, s)
		}
		return
	}
	if p.remote.ID != g.profile.Founder {
		return
	}
	if s.Kind == "page" {
		if s.Offset == 0 {
			d.next = nil
		}
		if s.Offset != len(d.next) || len(d.next)+len(s.Rows) > groupMax || s.More && len(s.Rows) == 0 {
			return
		}
		for _, row := range s.Rows {
			if !validGroupID(row.Handle) || row.Name != "" && !groupLabel(row.Name) || row.CanRequest && !row.Online || len(d.next) > 0 && d.next[len(d.next)-1].Handle >= row.Handle {
				return
			}
			d.next = append(d.next, row)
		}
		if !s.More {
			d.rows = d.next
			d.next = nil
			d.ready = true
		}
		p.directoryReply("next")
		return
	}
	if !validGroupID(s.Run) || !validGroupID(s.Handle) || !d.ready {
		return
	}
	x := d.pair(s.Handle)
	switch s.Kind {
	case "request":
		if x.run == "" {
			d.put(s.Handle, directoryPair{run: s.Run, expiry: time.Now().Add(bridgeTTL)})
		}
	case "end":
		if x.run == s.Run {
			delete(d.pairs, s.Handle)
			if pending := g.pending; pending != nil && pending.bridge != nil && pending.bridge.offer.Ticket == p.id && pending.bridge.offer.Run == s.Run && directoryHandle(p.token, pending.bridge.offer.Peer) == s.Handle {
				g.drop(pending)
				g.issue = "Запрос на связь отменён."
			}
		}
	case "open":
		if !x.outgoing || x.accepted || s.Run != x.run || s.Reveal == nil || directoryHandle(p.token, s.Reveal.ID) != s.Handle {
			return
		}
		x.accepted = true
		d.pairs[s.Handle] = x
		if !g.startDirectoryBridge(p, *s.Reveal, s.Run, "") {
			delete(d.pairs, s.Handle)
			p.sendDirectory(directorySignal{Kind: "end", Handle: s.Handle, Run: s.Run})
		}
	}
}

func (g *groupService) directoryAction(r groupRequest) bool {
	p := g.peers[r.Ticket]
	if !p.connected() || p.reconnecting || p.remote.ID != g.profile.Founder || !p.directory.ready || !p.checks("", true) || !g.profile.approved(p.remote.ID) {
		return false
	}
	d := &p.directory
	var listed bool
	for _, row := range d.rows {
		if row.Handle == r.Peer && row.Online && row.CanRequest {
			listed = true
			break
		}
	}
	if !listed {
		return false
	}
	for _, m := range g.profile.Members {
		if directoryHandle(p.token, m.ID) == r.Peer {
			return false
		}
	}
	x := d.pair(r.Peer)
	s := directorySignal{Handle: r.Peer, Run: x.run}
	switch r.Action {
	case "directory-request":
		if x.run != "" || r.Session != "" || g.pending != nil {
			return false
		}
		s.Kind, s.Run = "request", unique(12)
		if !d.put(r.Peer, directoryPair{run: s.Run, outgoing: true, expiry: time.Now().Add(bridgeTTL)}) {
			return false
		}
		if !p.sendDirectory(s) {
			delete(d.pairs, r.Peer)
			return false
		}
		return true
	case "directory-accept", "directory-decline":
		if x.run == "" || x.run != r.Session {
			return false
		}
		if r.Action == "directory-accept" {
			if g.pending != nil || x.outgoing || x.accepted {
				return false
			}
			s.Kind = "accept"
			if !p.sendDirectory(s) {
				return false
			}
			x.accepted = true
			d.pairs[r.Peer] = x
			return true
		}
		s.Kind = "end"
		delete(d.pairs, r.Peer)
		return p.sendDirectory(s)
	}
	return false
}

// Only the founder knows both link tickets. Both users must agree to this
// exact run. Neither the administrator nor either peer can grant VPN here.
func (g *groupService) directoryForward(p *groupPeer, s *directorySignal) {
	if !p.directory.ready || !validGroupID(s.Run) || !validGroupID(s.Handle) {
		return
	}
	end := directorySignal{Kind: "end", Handle: s.Handle, Run: s.Run}
	var q *groupPeer
	for _, peer := range g.peers {
		if peer != p && peer.connected() && !peer.reconnecting && peer.directory.ready && directoryHandle(p.other, peer.remote.ID) == s.Handle {
			q = peer
			break
		}
	}
	if q == nil || !g.profile.approved(q.remote.ID) || !q.checks("", true) {
		p.sendDirectory(end)
		return
	}
	back := directoryHandle(q.other, p.remote.ID)
	l, r := p.directory.pair(s.Handle), q.directory.pair(back)
	if s.Kind == "request" {
		now := time.Now()
		if now.Before(p.directory.cooldown) || l.run != "" || r.run != "" {
			p.sendDirectory(end)
			return
		}
		p.directory.cooldown = now.Add(time.Second)
		exp := now.Add(bridgeTTL)
		if !p.directory.put(s.Handle, directoryPair{run: s.Run, via: q.id, outgoing: true, expiry: exp}) ||
			!q.directory.put(back, directoryPair{run: s.Run, via: p.id, expiry: exp}) ||
			!q.sendDirectory(directorySignal{Kind: "request", Run: s.Run, Handle: back}) {
			delete(p.directory.pairs, s.Handle)
			delete(q.directory.pairs, back)
			p.sendDirectory(end)
		}
		return
	}
	if l.run != s.Run || r.run != s.Run || l.via != q.id || r.via != p.id {
		return
	}
	if s.Kind == "accept" {
		if l.outgoing || !r.outgoing || l.accepted || r.accepted {
			return
		}
		if q.sendDirectory(directorySignal{Kind: "open", Handle: back, Run: r.run, Reveal: &p.remote}) {
			l.accepted = true
			r.accepted = true
			p.directory.pairs[s.Handle], q.directory.pairs[back] = l, r
			return
		}
		p.sendDirectory(end)
	}
	delete(p.directory.pairs, s.Handle)
	delete(q.directory.pairs, back)
	if r, ok := g.bridge.forwarded[s.Run]; ok && ((r.left == p.id && r.right == q.id) || (r.left == q.id && r.right == p.id)) {
		delete(g.bridge.forwarded, s.Run)
	}
	q.sendDirectory(directorySignal{Kind: "end", Run: s.Run, Handle: back})
}

func (g *groupService) startDirectoryBridge(via *groupPeer, who groupIdentity, run, code string) bool {
	if g.pending != nil || g.profile.knownMember(who.ID) || !g.memberAllowed(who) || g.profile.revoked() {
		return false
	}
	r := groupRequest{Action: "offer", Peer: who.ID, pair: &who, Room: g.profile.Room}
	if code != "" {
		r.Action = "answer"
		r.Code = code
	}
	if !g.startPeer(r) {
		return false
	}
	offer := bridgeOffer{Peer: who.ID, Alias: who.Alias, Via: via.remote.ID, ViaName: via.remote.Alias, Ticket: via.id, Run: run, expiry: time.Now().Add(bridgeTTL)}
	g.pending.bridge = &bridgeProgress{offer: offer, answering: code != ""}
	return true
}

// A directory introduction is single use. Retire both halves once the
// answer has been forwarded, irrespective of later personal verification.
func (p *groupPeer) finishIntroduction(token, peer, run string) {
	h := directoryHandle(token, peer)
	if p.directory.pair(h).run == run {
		delete(p.directory.pairs, h)
	}
}

func (g *groupService) privateIntroduction(p *groupPeer, peer, run string) bool {
	if !p.connected() || p.remote.ID != g.profile.Founder {
		return false
	}
	x := p.directory.pair(directoryHandle(p.token, peer))
	return x.accepted && x.run == run
}
func (g *groupService) privateForward(p, q *groupPeer, s bridgeSignal) bool {
	if !g.profile.owner() || !q.connected() || p.reconnecting || q.reconnecting || !g.profile.approved(p.remote.ID) || !g.profile.approved(q.remote.ID) {
		return false
	}
	x := p.directory.pair(directoryHandle(p.other, q.remote.ID))
	y := q.directory.pair(directoryHandle(q.other, p.remote.ID))
	return x.accepted && y.accepted && x.via == q.id && y.via == p.id && x.run == s.Run && y.run == s.Run && x.outgoing != y.outgoing && x.outgoing == (s.Kind == "offer" || s.Kind == "cancel")
}
