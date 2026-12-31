package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"image/jpeg"
	"strings"
	"time"
)

// Metadata rides an existing verified pair. No photos in the directory,
// coordination messages, presence history or ordinary status responses.
const (
	avatarLimit = 28 * 1024
	avatarChunk = 8192
	avatarChars = (avatarLimit + 2) / 3 * 4
)

type peerAvatar struct {
	known, ownKnown, requested, ready bool
	revision, own, want, data         string
	lastPull, lastSend                time.Time
}

func (a *peerAvatar) view(m *groupMemberView) {
	if (a.want != "" || a.ready) && time.Since(a.lastPull) > time.Minute {
		a.want, a.data, a.ready = "", "", false
	}
	m.AvatarKnown, m.Avatar = a.known, a.revision
	m.AvatarOwnKnown, m.AvatarOwn = a.ownKnown, a.own
	m.AvatarRequested, m.AvatarReady = a.requested, a.ready
}

func avatarRevision(s string) bool {
	if len(s) == 0 {
		return true
	} // explicit removal
	if len(s) != 64 || s != strings.ToLower(s) {
		return false
	}
	_, err := hex.DecodeString(s)
	return err == nil
}

func avatarJPEG(code, revision string) bool {
	if len(code) > avatarChars || strings.ContainsAny(code, "\r\n") {
		return false
	}
	raw, err := base64.StdEncoding.Strict().DecodeString(code)
	if err != nil || len(raw) < 128 || len(raw) > avatarLimit || !bytes.HasSuffix(raw, []byte{255, 217}) {
		return false
	}
	sum := sha256.Sum256(raw)
	if hex.EncodeToString(sum[:]) != revision {
		return false
	}
	cfg, err := jpeg.DecodeConfig(bytes.NewReader(raw))
	return err == nil && cfg.Width == 256 && cfg.Height == 256
}

func (g *groupService) avatarAllowed(p *groupPeer) bool {
	return !g.broken && !g.closed && p.connected() && !p.reconnecting &&
		g.peers[p.id] == p && g.profile.approved(p.remote.ID) && p.checks("", true)
}

func (g *groupService) avatarPeer(r groupRequest) *groupPeer {
	if r.Room == g.profile.Room && r.Ticket != "" {
		if p := g.peers[r.Ticket]; p != nil && p.remote.ID == r.Peer && g.member(r.Peer) == p && g.avatarAllowed(p) {
			return p
		}
	}
	return nil
}

// Keep spare command slots for call control, receipts and recovery.
// The ordered channel preserves chunk order, and a retry starts at zero.
func (p *groupPeer) queueAvatar(parts ...string) bool {
	l := p.link
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.group != p.pipe || p.pipe.ctx.Err() != nil || cap(l.commands)-len(l.commands) < len(parts)+4 {
		return false
	}
	for _, part := range parts {
		select {
		case l.commands <- "g1:v" + p.token + "." + p.other + "." + part:
		default:
			return false
		}
	}
	return true
}

func (g *groupService) avatarAction(r groupRequest) {
	p := g.avatarPeer(r)
	if p == nil {
		return
	}
	a := &p.avatar
	switch r.Action {
	case "avatar-publish":
		if avatarRevision(r.Code) && (!a.ownKnown || a.own != r.Code) && p.queueAvatar("h"+r.Code) {
			a.ownKnown, a.own, a.requested = true, r.Code, false
		}
	case "avatar-get":
		if a.known && a.revision != "" && a.revision == r.Code && !a.ready &&
			time.Since(a.lastPull) >= 8*time.Second && p.queueAvatar("q"+r.Code) {
			a.want, a.data, a.lastPull = r.Code, "", time.Now()
		}
	case "avatar-send":
		if !a.requested || !avatarJPEG(r.Code, a.own) {
			return
		}
		parts := make([]string, 0, 5)
		for s := r.Code; len(s) > 0; {
			n := min(avatarChunk, len(s))
			marker := "M"
			if n == len(s) {
				marker = "L"
			}
			parts = append(parts, "d"+a.own+string(byte('0'+len(parts)))+marker+s[:n])
			s = s[n:]
		}
		if p.queueAvatar(parts...) {
			a.requested, a.lastSend = false, time.Now()
		}
	}
}

func (g *groupService) receiveAvatar(p *groupPeer, frame string) {
	if len(frame) > avatarChunk+200 || !g.avatarAllowed(p) {
		return
	}
	s, ok := p.unwrap(frame)
	if !ok || len(s) == 0 {
		return
	}
	a := &p.avatar
	body := s[1:]
	switch s[0] {
	case 'h':
		if avatarRevision(body) && (!a.known || a.revision != body) {
			a.known, a.revision, a.ready, a.want, a.data = true, body, false, "", ""
			// A new photo should not wait for the previous retry interval.
			// Keep a short floor on pulls even for a rapidly changing peer.
			if floor := time.Now().Add(-6 * time.Second); a.lastPull.After(floor) {
				a.lastPull = floor
			}
		}
	case 'q':
		if a.ownKnown && a.own != "" && body == a.own && time.Since(a.lastSend) >= 2*time.Second {
			a.requested = true
		}
	case 'd':
		if a.ready || a.want == "" || len(body) <= 66 || body[:64] != a.want || a.want != a.revision ||
			time.Since(a.lastPull) > 30*time.Second {
			return
		}
		if body[64] == '0' {
			a.data = ""
		}
		piece := body[66:]
		if int(body[64])-int('0') != len(a.data)/avatarChunk || len(piece) > avatarChunk ||
			len(a.data)+len(piece) > avatarChars || (body[65] != 'L' && (body[65] != 'M' || len(piece) != avatarChunk)) {
			return
		}
		a.data += piece
		if body[65] == 'L' {
			a.ready = avatarJPEG(a.data, a.want)
			if !a.ready {
				a.data = ""
			}
			a.want = ""
		}
	}
}

func (g *groupService) takeAvatar(v *groupView, r groupRequest) {
	if r.Action != "avatar-read" {
		return
	}
	p := g.avatarPeer(r)
	if p == nil || !p.avatar.ready || r.Code != p.avatar.revision {
		return
	}
	v.AvatarData, p.avatar.data, p.avatar.ready = p.avatar.data, "", false
	for i := range v.Members {
		if v.Members[i].Ticket == p.id {
			v.Members[i].AvatarReady = false
		}
	}
}
