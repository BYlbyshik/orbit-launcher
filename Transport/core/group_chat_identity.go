package main

import (
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"strings"
	"time"
	"unicode/utf8"
)

// An optional identity proof on an already authenticated group edge. This
// neither starts a media page nor exposes a native packet channel. Only the
// application can verify the certificate and associate an address-book entry.
const (
	groupProofMax     = 2400
	groupProofWireMax = 4 + 2*(24+1) + 64 + 1 + groupProofMax*4/3
)

type groupChatIdentity struct {
	local, remote string
	binding       string
	offered       bool
	supported     bool
	sent, proof   string
}

// Both OG3 greetings sign fresh per-edge tokens and the participant identity.
// The same ordered transcript is available on Android and Windows even when
// the platform has no native chat port. No peer can supply our local binding.
func (g *groupService) startChatIdentity(p *groupPeer) {
	if !p.connected() || !g.profile.approved(p.remote.ID) || !validGroupID(p.token) ||
		!validGroupID(p.other) || p.token == p.other {
		return
	}
	a, b := g.profile.Self.ID, p.remote.ID
	x, y := p.token, p.other
	if a > b {
		a, b, x, y = b, a, y, x
	}
	sum := sha256.Sum256(g.profile.domain("chat-binding/1", [4]string{a, x, b, y}))
	p.chatIdentity = groupChatIdentity{local: p.token, remote: p.other, binding: hex.EncodeToString(sum[:])}
	g.offerChatIdentity(p)
}

func (g *groupService) offerChatIdentity(p *groupPeer) {
	if g.closed || !p.connected() || g.peers[p.id] != p || p.chatIdentity.offered {
		return
	}
	// Older readers silently skip unknown control notices. They receive no
	// proof data because they cannot advertise this capability in return.
	if len(p.link.commands) < cap(p.link.commands)-4 &&
		p.enqueue(groupNotice{Kind: "chat-id1", Binding: p.chatIdentity.binding}) {
		p.chatIdentity.offered = true
		return
	}
	pipe := p.pipe
	time.AfterFunc(300*time.Millisecond, func() {
		g.mu.Lock()
		defer g.mu.Unlock()
		if p.pipe == pipe {
			g.offerChatIdentity(p)
		}
	})
}

func (g *groupService) chatIdentityLive(p *groupPeer) bool {
	return !g.closed && !g.broken && !g.joining && p.connected() && g.peers[p.id] == p &&
		p.chatIdentity.offered && p.chatIdentity.local == p.token && p.chatIdentity.remote == p.other &&
		g.profile.approved(p.remote.ID) && p.checks("", true)
}

func (g *groupService) chatIdentityReady(p *groupPeer) bool {
	return p != nil && p.chatIdentity.supported && g.chatIdentityLive(p)
}

func validChatProof(code string) bool {
	return len(code) > 0 && len(code) <= groupProofMax && utf8.ValidString(code) &&
		strings.HasPrefix(strings.TrimSpace(code), "{") && json.Valid([]byte(code))
}

func (g *groupService) sendChatProof(r groupRequest) bool {
	p := g.peers[r.Ticket]
	if !g.chatIdentityReady(p) || p.remote.ID != r.Peer || p.id != r.Ticket || g.profile.Room != r.Room ||
		r.Session != "" && r.Session != p.chatIdentity.binding || !validChatProof(r.Code) {
		g.issue = "Не удалось подтвердить профиль чата для этого подключения."
		return false
	}
	// A profile change requires a new authenticated edge. Repeating the
	// same command after a lost local response does not send another frame.
	if p.chatIdentity.sent != "" {
		if p.chatIdentity.sent == r.Code {
			return true
		}
		g.issue = "Профиль чата уже отправлен для этого подключения."
		return false
	}
	frame := "g1:i" + p.token + "." + p.other + "." + p.chatIdentity.binding + "." +
		base64.RawStdEncoding.EncodeToString([]byte(r.Code))
	l := p.link
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.group == p.pipe && p.pipe.ctx.Err() == nil && len(l.commands) < cap(l.commands)-4 {
		select {
		case l.commands <- frame:
			p.chatIdentity.sent = r.Code
			return true
		default:
		}
	}
	g.issue = "Канал занят. Повторите подтверждение профиля чуть позже."
	return false
}

func (g *groupService) receiveChatProof(p *groupPeer, frame string) {
	// The separate proof queue can deliver before the matching capability
	// notice. Until both notices are present view() exposes neither field.
	if len(frame) > groupProofWireMax-4 || !g.chatIdentityLive(p) || p.chatIdentity.proof != "" {
		return
	}
	payload, ok := p.unwrap(frame)
	if !ok {
		return
	}
	encoded, ok := strings.CutPrefix(payload, p.chatIdentity.binding+".")
	if !ok {
		return
	}
	raw, err := base64.RawStdEncoding.Strict().DecodeString(encoded)
	if err == nil && validChatProof(string(raw)) {
		p.chatIdentity.proof = string(raw)
	}
}
