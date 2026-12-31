package main

import (
	"strings"
	"time"
)

// A message on an authenticated, already approved edge can request access.
// Only a matching local decision changes that device's per-peer permission.
// No capability or request is saved across a reconnect.
const vpnRequestTTL = 2 * time.Minute

type vpnRequestState struct {
	capable                        bool
	incoming, outgoing, reply      string
	receivedAt, sentAt, answeredAt time.Time
}
type vpnRequestView struct {
	CanRequestVPN, VPNRequested bool
	VPNRequest, VPNReply        string
}

func (p *groupPeer) vpnRequestReady() {
	p.vpnRequestState = vpnRequestState{}
	p.enqueue(groupNotice{Kind: "vpn-request1", Binding: "ready"})
}

func (s *vpnRequestState) expire(now time.Time) {
	if s.incoming != "" && now.Sub(s.receivedAt) >= vpnRequestTTL {
		s.incoming = ""
	}
	if s.outgoing != "" && now.Sub(s.sentAt) >= vpnRequestTTL {
		s.outgoing, s.reply, s.answeredAt = "", "expired", now
	}
	if s.reply != "" && now.Sub(s.answeredAt) > time.Minute {
		s.reply = ""
	}
}

func (p *groupPeer) vpnRequestsView() vpnRequestView {
	s := &p.vpnRequestState
	s.expire(time.Now())
	return vpnRequestView{CanRequestVPN: s.capable, VPNRequest: s.incoming, VPNRequested: s.outgoing != "", VPNReply: s.reply}
}

func (g *groupService) vpnRequestNotice(p *groupPeer, n groupNotice) {
	if !p.connected() || g.member(p.remote.ID) != p || !g.profile.approved(p.remote.ID) || !p.checks("", true) {
		return
	}
	s := &p.vpnRequestState
	if n.Binding == "ready" {
		s.capable = true
		return
	}
	kind, nonce, ok := strings.Cut(n.Binding, "/")
	if !ok || !validGroupID(nonce) {
		return
	}
	now := time.Now()
	s.expire(now)
	switch kind {
	case "ask":
		// Ignore unsolicited bursts, never replace a pending decision.
		if !s.capable || s.incoming != "" || now.Sub(s.receivedAt) < 30*time.Second {
			return
		}
		s.receivedAt = now
		if g.profile.vpnAllowed(p.remote.ID) {
			p.enqueue(groupNotice{Kind: "vpn-request1", Binding: "accepted/" + nonce})
			return
		}
		s.incoming = nonce
	case "accepted", "declined":
		if s.outgoing == nonce {
			s.outgoing, s.reply, s.answeredAt = "", kind, now
		}
	}
}

func (g *groupService) vpnRequestAction(r groupRequest) bool {
	p := g.member(r.Peer)
	if !p.connected() || p.id != r.Ticket || !g.profile.approved(r.Peer) || !p.checks("", true) {
		g.issue = "Соединение с участником изменилось. Обновите список."
		return false
	}
	s := &p.vpnRequestState
	now := time.Now()
	s.expire(now)
	if !s.capable {
		g.issue = "Участнику нужно обновить Orbit для запросов VPN."
		return false
	}
	if r.Action == "vpn-request" {
		if s.outgoing != "" || now.Sub(s.sentAt) < 30*time.Second {
			g.issue = "Запрос уже отправлен. Подождите перед повторной отправкой."
			return false
		}
		id := unique(12)
		if !p.enqueue(groupNotice{Kind: "vpn-request1", Binding: "ask/" + id}) {
			g.issue = "Не удалось передать запрос VPN."
			return false
		}
		s.outgoing, s.sentAt, s.reply = id, now, ""
		return true
	}
	if s.incoming == "" || r.Session != s.incoming {
		g.issue = "Этот запрос VPN уже закрыт или истёк."
		return false
	}
	decision := "declined"
	if r.Action == "vpn-accept" {
		if !g.profile.vpnAllowed(r.Peer) && !g.applyAction(groupRequest{Action: "vpn-on", Room: r.Room, Peer: r.Peer, Ticket: r.Ticket}) {
			return false
		}
		decision = "accepted"
	} else if r.Action != "vpn-decline" {
		return false
	}
	s.incoming = ""
	if !p.enqueue(groupNotice{Kind: "vpn-request1", Binding: decision + "/" + r.Session}) {
		g.issue = "Решение принято на этом устройстве. Не удалось передать ответ участнику."
	}
	return true
}
