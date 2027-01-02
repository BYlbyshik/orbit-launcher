package main

import (
	"context"
	"net/netip"
)

// One mesh edge per mutually verified Transport session. Nothing in this
// channel can select a peer's privileged adapter or change the default route.
const groupOctet = 215
const groupMax = 250

var platformGroupAdapter deviceFactory

func groupIP(subnet, slot byte) netip.Addr {
	return netip.AddrFrom4([4]byte{10, groupOctet, subnet, slot})
}

type groupPipe struct {
	onPause func(bool)
	ctx     context.Context
	stop    context.CancelFunc
	lease   *portIP
	control chan string
	data    chan frameIP
	texts   chan string
	mcp     chan string
	proofs  chan string
	avatars chan string
	media   *peerInbox
	signals <-chan extensionEvent
}

// A short interruption does not replace the identity of a verified mesh
// peer. Keep the control channel, but retire outstanding IP traffic. Never
// hold the link mutex when reaching back into the group or engine.
func (l *ipLink) pauseTraffic(paused bool) {
	l.mu.Lock()
	q := l.group
	if q == nil || q.onPause == nil {
		if paused {
			l.reset(true)
		}
		l.mu.Unlock()
		return
	}
	l.mu.Unlock()
	q.onPause(paused)
}

// Called only after updating the engine state and releasing e.mu. Resume
// requires a fresh authenticated peer packet and the exact same live link.
func (g *groupService) pausePeer(p *groupPeer, q *groupPipe, paused bool) {
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.closed || g.peers[p.id] != p || p.pipe != q || q.ctx.Err() != nil {
		return
	}
	if !p.connected() || !g.profile.approved(p.remote.ID) {
		q.stop()
		return
	}
	if p.reconnecting == paused {
		return
	}
	if paused {
		g.diagnostics.add(diagPeerPaused)
		p.reconnecting = true
		// A queued announcement may have been lost. Republish on resume
		// and never combine partial transfers across interruptions.
		p.avatar = peerAvatar{known: p.avatar.known, revision: p.avatar.revision}
		g.directoryPause(p, true)
		g.route(p, false)
		return
	}
	if !p.checks("", true) {
		q.stop()
		return
	}
	p.reconnecting = false
	g.diagnostics.add(diagPeerRestored)
	g.directoryPause(p, false)
	g.publishVPN(p)
}

func (p *groupPipe) receive(s string) {
	if len(s) >= 4 && s[:4] == "g1:v" {
		if len(s) <= avatarChunk+200 {
			select {
			case p.avatars <- s[4:]:
			default:
			}
		}
		return
	}
	if len(s) >= 4 && s[:4] == "g1:i" {
		if len(s) <= groupProofWireMax {
			select {
			case p.proofs <- s[4:]:
			default:
			}
		}
		return
	}
	if len(s) >= 4 && s[:4] == "g1:m" {
		if len(s) <= groupMCPWireMax {
			select {
			case p.mcp <- s[4:]:
			default:
			}
		}
		return
	}
	if len(s) >= 4 && s[:4] == "g1:t" {
		if len(s) <= groupTextWireMax {
			select {
			case p.texts <- s[4:]:
			default:
			}
		}
		return
	}
	if len(s) < 4 || len(s) > 2048 || s[:3] != "g1:" {
		return
	}
	if s[3] == 'd' {
		if p.lease == nil {
			return
		}
		select {
		case p.data <- frameIP{owner: p.lease, body: s[4:]}:
		default:
		}
	} else {
		select {
		case p.control <- s[3:]:
		default:
			p.stop()
		}
	}
}
