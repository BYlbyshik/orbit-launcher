package main

import (
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"strings"
	"time"
	"unicode"
	"unicode/utf8"
)

// A text frame is private to one already verified Transport edge. It bypasses
// the packet device. The recipient derives the author and local ticket here,
// never from a caller-supplied member name or a forwarded address.
const (
	groupTextMax     = 1000 // UTF-16 code units, as in the Windows editor
	groupTextHistory = 32
	groupTextBurst   = 6
	groupTextWireMax = 4 + 24 + 1 + 24 + 1 + 32 + 1 + groupTextMax*4 // base64 of up to 3 UTF-8 bytes per unit
)

type groupText struct{ ID, Peer, Ticket, Text string }
type groupTextWindow struct {
	ids      [groupTextHistory]string
	next     int
	deadline time.Time
}

// A short burst is allowed, then one message per second. A duplicate consumes
// neither a delivery slot nor a new token. The throttle is local to this pair.
func (w *groupTextWindow) accepts(id string, now time.Time) bool {
	if w.deadline.After(now.Add((groupTextBurst - 1) * time.Second)) {
		return false
	}
	for _, old := range w.ids {
		if strings.EqualFold(old, id) {
			return false
		}
	}
	return true
}
func (w *groupTextWindow) record(id string, now time.Time) {
	if w.deadline.Before(now) {
		w.deadline = now
	}
	w.deadline = w.deadline.Add(time.Second)
	w.ids[w.next] = id
	w.next = (w.next + 1) % len(w.ids)
}

func readableGroupText(id, text string) bool {
	if len(id) != 32 || len(text) == 0 || len(text) > groupTextMax*3 || !utf8.ValidString(text) {
		return false
	}
	if _, err := hex.DecodeString(id); err != nil {
		return false
	}
	units := 0
	visible := false
	for _, r := range text {
		units++
		if r > 0xffff {
			units++
		}
		if units > groupTextMax || r == utf8.RuneError {
			return false
		}
		switch r {
		case '\n', '\r', '\t', '\u200c', '\u200d':
			continue
		}
		if !unicode.IsPrint(r) {
			return false
		}
		if !unicode.IsSpace(r) && !unicode.IsMark(r) && r != '\u2800' && r != '\u3164' && r != '\u115f' && r != '\u1160' && r != '\uffa0' {
			visible = true
		}
	}
	return visible
}

func (g *groupService) sendText(r groupRequest) bool {
	p := g.member(r.Peer)
	if !p.connected() || p.id != r.Ticket || !p.checks("", true) {
		g.issue = "Прямая связь с участником прервалась."
		return false
	}
	var message struct{ ID, Text string }
	if len(r.Code) > 8192 || json.Unmarshal([]byte(r.Code), &message) != nil || !readableGroupText(message.ID, message.Text) {
		g.issue = "Введите текст до 1000 символов."
		return false
	}
	now := time.Now()
	if !p.sentText.accepts(message.ID, now) {
		g.issue = "Сообщение повторяется или отправлено слишком быстро."
		return false
	}
	// Leave room for revocation and connection state changes. A queued
	// message is not a delivery or read receipt.
	body := "g1:t" + p.token + "." + p.other + "." + message.ID + "." + base64.RawStdEncoding.EncodeToString([]byte(message.Text))
	l := p.link
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.group == p.pipe && p.pipe.ctx.Err() == nil && len(l.commands) < cap(l.commands)-4 {
		select {
		case l.commands <- body:
			p.sentText.record(message.ID, now)
			p.media.record(message.ID, message.Text, true)
			return true
		default:
		}
	}
	g.issue = "Канал занят. Повторите отправку чуть позже."
	return false
}

func (g *groupService) receiveText(p *groupPeer, frame string) {
	if !p.connected() || g.peers[p.id] != p || len(frame) > groupTextWireMax-4 {
		return
	}
	payload, ok := p.unwrap(frame)
	if !ok || len(payload) <= 33 || payload[32] != '.' {
		return
	}
	id := payload[:32]
	now := time.Now()
	if !p.receivedText.accepts(id, now) || !p.checks("", true) {
		return
	}
	for _, old := range g.messages {
		if old.Peer == p.remote.ID && strings.EqualFold(old.ID, id) {
			return
		}
	}
	data, err := base64.RawStdEncoding.Strict().DecodeString(payload[33:])
	text := string(data)
	if err != nil || !readableGroupText(id, text) {
		return
	}
	p.receivedText.record(id, now)
	p.media.record(id, text, false)
	if len(p.link.commands) < cap(p.link.commands)-4 {
		p.enqueue(groupNotice{Kind: "text-ack", Binding: id})
	}
	if len(g.messages) == groupTextHistory {
		copy(g.messages, g.messages[1:])
		g.messages = g.messages[:groupTextHistory-1]
	}
	g.messages = append(g.messages, groupText{ID: id, Peer: p.remote.ID, Ticket: p.id, Text: text})
}

func (g *groupService) forgetTexts(id string) {
	g.mcp.forget(id)
	g.messages = omitGroupTexts(g.messages, id)
	g.sentMessages = omitGroupTexts(g.sentMessages, id)
}

func omitGroupTexts(rows []groupText, id string) []groupText {
	n := 0
	for _, m := range rows {
		if m.Peer != id {
			rows[n] = m
			n++
		}
	}
	clear(rows[n:])
	return rows[:n]
}
