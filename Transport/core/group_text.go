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
	groupTextMax        = 1000 // UTF-16 code units, as in the Windows editor
	groupTextHistory    = 32
	groupTextBurst      = 6
	groupTextRetryDelay = 3 * time.Second
	groupTextRetryMax   = 2
	groupTextWireMax    = 4 + 24 + 1 + 24 + 1 + 32 + 1 + groupTextMax*4 // base64 of up to 3 UTF-8 bytes per unit
)

type groupText struct{ ID, Peer, Ticket, Text string }
type groupTextWindow struct {
	ids      [groupTextHistory]string
	next     int
	deadline time.Time
}

// A short burst is allowed, then one message per second. A duplicate consumes
// neither a delivery slot nor a new token. The throttle is local to this pair.
func (w *groupTextWindow) lookup(id string, now time.Time) (int, bool) {
	if w.deadline.After(now.Add((groupTextBurst - 1) * time.Second)) {
		return -1, false
	}
	for i, old := range w.ids {
		if strings.EqualFold(old, id) {
			return i, true
		}
	}
	return -1, true
}
func (w *groupTextWindow) accepts(id string, now time.Time) bool {
	i, ok := w.lookup(id, now)
	return ok && i < 0
}
func (w *groupTextWindow) consume(now time.Time) {
	if w.deadline.Before(now) {
		w.deadline = now
	}
	w.deadline = w.deadline.Add(time.Second)
}
func (w *groupTextWindow) record(id string, now time.Time) {
	w.consume(now)
	w.ids[w.next] = id
	w.next = (w.next + 1) % len(w.ids)
}

// Only ordinary chat can repeat a pending send or ACK. Retries consume the
// same burst budget but do not evict other IDs or append a new message.
type groupChatWindow struct {
	groupTextWindow
	retries [groupTextHistory]struct {
		after time.Time
		count int
	}
}

func (w *groupChatWindow) attempt(id string, now time.Time) (int, bool) {
	i, ok := w.lookup(id, now)
	if !ok || i < 0 {
		return i, ok
	}
	r := w.retries[i]
	return i, w.ids[i] == id && r.count < groupTextRetryMax && !now.Before(r.after)
}

func (w *groupChatWindow) commit(i int, id string, now time.Time) {
	if i < 0 {
		i = w.next
		w.record(id, now)
		w.retries[i].count = 0
	} else {
		w.consume(now)
		w.retries[i].count++
	}
	w.retries[i].after = now.Add(groupTextRetryDelay)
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
	slot, ok := p.sentText.attempt(message.ID, now)
	if !ok || slot >= 0 && !p.media.pendingText(message.ID, message.Text) {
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
			p.sentText.commit(slot, message.ID, now)
			if slot < 0 {
				p.media.record(message.ID, message.Text, true)
			}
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
	slot, ok := p.receivedText.attempt(id, now)
	if !ok || !p.checks("", true) || strings.ContainsAny(payload[33:], "\r\n") {
		return
	}
	data, err := base64.RawStdEncoding.Strict().DecodeString(payload[33:])
	text := string(data)
	if err != nil || !readableGroupText(id, text) {
		return
	}
	// A receipt may have been lost on the previous ticket. Confirm only
	// the exact original for this authenticated peer, on the current edge.
	for _, old := range g.messages {
		if old.Peer == p.remote.ID && strings.EqualFold(old.ID, id) {
			if old.ID == id && old.Text == text {
				p.receivedText.commit(slot, id, now)
				p.ackText(id)
			}
			return
		}
	}
	if slot >= 0 {
		return // original no longer available for an exact comparison
	}
	p.receivedText.commit(slot, id, now)
	p.media.record(id, text, false)
	p.ackText(id)
	if len(g.messages) == groupTextHistory {
		copy(g.messages, g.messages[1:])
		g.messages = g.messages[:groupTextHistory-1]
	}
	g.messages = append(g.messages, groupText{ID: id, Peer: p.remote.ID, Ticket: p.id, Text: text})
}

func (p *groupPeer) ackText(id string) {
	if len(p.link.commands) < cap(p.link.commands)-4 {
		p.enqueue(groupNotice{Kind: "text-ack", Binding: id})
	}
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
