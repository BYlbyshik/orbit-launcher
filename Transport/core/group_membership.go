package main

import (
	"bytes"
	"crypto/ed25519"
	"encoding/binary"
	"time"
)

// Card signatures bind the key to the ICE exchange. A second signature
// inside the verified channel must answer a fresh challenge from this
// exact edge. An alias, a claimed ID or a forwarded card is not enough.
func (g *groupService) greet(p *groupPeer, kind string) {
	n := groupNotice{Kind: kind, Room: g.profile.Room, Who: &g.profile.Self, Bridge: true, From: p.token, To: p.other}
	if a := g.profile.Auth; a != nil {
		n.Epochs = &a.Epochs
	}
	n.Proof = ed25519.Sign(g.key, g.profile.domain("hello", n))
	p.enqueue(n)
}

func (g *groupService) greeting(p *groupPeer, n groupNotice) {
	if n.Room != g.profile.Room || n.Who == nil || *n.Who != p.remote || n.Kind == "welcome" && n.To != p.token {
		g.diagnostics.add(diagOg3Mismatch)
		g.issue = "Сведения в приглашении не совпадают. Создайте новое приглашение."
		g.drop(p)
		return
	}
	sig := n.Proof
	n.Proof = nil
	if len(p.public) != ed25519.PublicKeySize || !ed25519.Verify(p.public, g.profile.domain("hello", n), sig) {
		g.diagnostics.add(diagPeerDenied)
		g.issue = "Не удалось подтвердить ключ участника. " + groupUpgrade
		g.drop(p)
		return
	}
	p.other = n.From
	if n.Kind == "hello" {
		g.greet(p, "welcome")
		return
	}
	if p.hello {
		return
	}
	if n.Epochs != nil {
		if !n.Epochs.valid(g.profile, p.owner) {
			g.diagnostics.add(diagPeerDenied)
			g.issue = "Не удалось проверить состав сети."
			g.drop(p)
			return
		}
		if g.profile.Auth == nil {
			p.epochs = *n.Epochs
		} else if !g.mergeEpochs(*n.Epochs) || g.peers[p.id] != p {
			if g.peers[p.id] == p {
				g.drop(p)
			}
			return
		}
	}
	if p.permit != nil && (g.profile.Auth == nil || p.permit.Epoch != g.profile.Auth.Epochs.at(p.remote.Slot)) {
		g.diagnostics.add(diagPeerRevoked)
		g.issue = groupDenied
		g.drop(p)
		return
	}
	p.bridgeCapable = n.Bridge
	p.hello = true
	g.diagnostics.add(diagOg3Permission)
	g.greet(p, "welcome")
}

func (g *groupService) admission(p *groupPeer) bool {
	next := g.profile
	if next.Auth == nil {
		if p.remote.ID != next.Founder || p.issued == nil {
			return false
		}
		next.Auth = g.authority(p.owner)
		if next.Auth == nil {
			g.issue = "Не удалось защитить ключ сети. Профиль сохранён без изменений."
			return false
		}
		next.Auth.Mine = p.issued
		next.Auth.Epochs = p.epochs
	}
	if next.revoked() {
		g.issue = groupDenied
		return false
	}
	if p.remote.ID == next.Founder {
		if !bytes.Equal(next.Auth.Owner, p.public) {
			return false
		}
	} else {
		m := p.permit
		if m == nil && next.owner() {
			m = next.Auth.grant(p.remote.ID)
			if m == nil {
				m = next.issueGrant(g.key, p.remote, p.public)
			}
		}
		if m == nil || m.ID != p.remote.ID || m.Slot != p.remote.Slot || !bytes.Equal(m.Key, p.public) ||
			m.Epoch != next.Auth.Epochs.at(m.Slot) || !next.checkGrant(*m, next.Auth.Owner) {
			return false
		}
		if known := next.Auth.grant(m.ID); known != nil {
			if !bytes.Equal(known.Key, m.Key) || known.Slot != m.Slot {
				return false
			}
		} else {
			a := *next.Auth
			a.Grants = append(append([]groupPermit(nil), a.Grants...), *m)
			next.Auth = &a
		}
	}
	if !g.rememberWith(p, next) {
		return false
	}
	if next.owner() && p.permit == nil {
		if !p.enqueue(groupNotice{Kind: "permit", Permit: next.Auth.grant(p.remote.ID)}) {
			return false
		}
	}
	return true
}

func (g *groupService) revokeMember(r groupRequest) bool {
	profile := g.profile
	if !profile.owner() || r.Peer == profile.Self.ID {
		return false
	}
	m := profile.Auth.grant(r.Peer)
	if m == nil {
		return false
	}
	peer := g.member(r.Peer)
	if peer != nil && (!peer.connected() || peer.id != r.Ticket) || peer == nil && r.Ticket != "" {
		return false
	}
	old := profile.Auth.Epochs
	if old.at(m.Slot) == 65535 {
		g.issue = "Лимит смен адреса исчерпан."
		return false
	}
	v := groupEpochs{Values: make([]byte, 2*groupMax)}
	copy(v.Values, old.Values)
	binary.BigEndian.PutUint16(v.Values[2*(int(m.Slot)-1):], old.at(m.Slot)+1)
	v.Signature = ed25519.Sign(g.key, profile.domain("epochs", v.Values))
	return g.mergeEpochs(v)
}

// A bounded signed snapshot is gossiped once on change and again at each
// authenticated reconnect. Offline partitions learn the update on contact.
// Never roll a slot back, even when a peer still has a valid old signature.
func (g *groupService) mergeEpochs(v groupEpochs) bool {
	old := g.profile.Auth
	if old == nil || !v.valid(g.profile, old.Owner) {
		return false
	}
	higher, lower := false, false
	for slot := byte(1); slot <= groupMax; slot++ {
		before, after := old.Epochs.at(slot), v.at(slot)
		higher = higher || after > before
		lower = lower || after < before
	}
	if !higher {
		return true
	}
	if lower {
		g.issue = "Конфликт версий состава сети. Подключитесь к создателю."
		return false
	}
	next := g.profile
	a := *old
	a.Epochs = v
	a.Grants = nil
	removed := make(map[string]bool)
	for _, m := range old.Grants {
		if m.Epoch < v.at(m.Slot) {
			removed[m.ID] = true
		} else {
			a.Grants = append(a.Grants, m)
		}
	}
	next.Auth = &a
	next.Members = nil
	for _, m := range g.profile.Members {
		if removed[m.ID] {
			next = next.withVPN(m.ID, true)
		} else {
			next.Members = append(next.Members, m)
		}
	}
	if !g.save(next) {
		// Fail closed on a verified revocation, even if the disk is unavailable.
		g.issue = "Не удалось сохранить обновление состава сети. Соединения остановлены."
		g.broken = true
		g.disconnect()
		return false
	}
	for id, h := range g.hints {
		if v.at(h.Slot) != old.Epochs.at(h.Slot) {
			delete(g.hints, id)
		}
	}
	for _, p := range g.peers {
		if p.connected() {
			if !p.enqueue(groupNotice{Kind: "epochs", Epochs: &v}) {
				p.pipe.stop()
			}
		}
	}
	for _, p := range g.peers {
		if next.revoked() || removed[p.remote.ID] || p.recovery && removed[p.expected] || p.permit != nil && p.permit.Epoch < v.at(p.permit.Slot) {
			// Remove permissions and leases synchronously. Give only the already
			// queued final control notice a chance to reach the retired transport.
			e := p.engine
			g.removeBridge(p)
			g.unbind(p)
			delete(g.peers, p.id)
			if g.pending == p {
				g.pending = nil
			}
			if e != nil {
				time.AfterFunc(500*time.Millisecond, func() { e.command("clear", Config{}, "") })
			}
		}
	}
	for id := range removed {
		g.diagnostics.add(diagPeerRevoked)
		g.forgetTexts(id)
	}
	g.directoryChanged()
	if next.revoked() {
		g.diagnostics.add(diagPeerRevoked)
		g.disableMCP(false)
		g.stopDevice()
		g.issue = groupDenied
	}
	return true
}
