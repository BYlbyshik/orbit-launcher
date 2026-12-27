package main

import (
	"context"
	"encoding/hex"
	"encoding/json"
	"strings"
	"sync"
	"time"
)

// A group can have many peers and usually no WebView at all. Delay call
// invitations until the user opens a conversation. Never retain SDP, offers or
// voice notes in the group profile, and never let a sleeping view tear down VPN.
type peerInbox struct {
	mu     sync.Mutex
	notify chan struct{}
	queue  []peerPacket
}

type peerPacket struct {
	event      extensionEvent
	expires    time.Time
	invitation string
}

func (l *ipLink) receiveMedia(event extensionEvent) bool {
	l.mu.Lock()
	q := l.group
	var inbox *peerInbox
	if q != nil {
		inbox = q.media
	}
	l.mu.Unlock()
	if inbox != nil {
		inbox.push(event, time.Now())
	}
	return q != nil
}

// Queuing and retiring events use one lock. A cancelled call must not ring
// minutes later merely because its chat has just been selected.
func (m *peerInbox) trim(now time.Time, remove string) bool {
	n := 0
	removed := false
	for _, packet := range m.queue {
		if !now.Before(packet.expires) {
			continue
		}
		if remove != "" && packet.invitation == remove {
			removed = true
			continue
		}
		m.queue[n] = packet
		n++
	}
	clear(m.queue[n:])
	m.queue = m.queue[:n]
	return removed
}

func (m *peerInbox) push(event extensionEvent, now time.Time) {
	if event.Lane != "call" && event.Lane != "file" {
		return
	}
	var signal struct {
		V, Of               int
		ID, Type, Media, Op string
	}
	if json.Unmarshal(event.Data, &signal) != nil || len(signal.ID) != 32 || strings.ToLower(signal.ID) != signal.ID {
		return
	}
	if _, err := hex.DecodeString(signal.ID); err != nil {
		return
	}
	record := peerPacket{event: event, expires: now.Add(45 * time.Second)}
	key := event.Lane + signal.ID
	cancel := false
	switch event.Lane {
	case "call":
		if signal.V != 1 {
			return
		}
		cancel = signal.Type == "end"
		if signal.Type == "invite" {
			if signal.Media != "audio" && signal.Media != "video" {
				return
			}
			record.invitation = key
		}
	case "file":
		if signal.Of != 1 {
			return
		}
		cancel = signal.Op == "cancel"
		if signal.Op == "offer" {
			record.invitation = key
		}
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	if cancel {
		if m.trim(now, key) {
			return
		}
	} else if record.invitation != "" || len(m.queue) >= 48 {
		m.trim(now, "")
	}
	if record.invitation != "" {
		for _, pending := range m.queue {
			if pending.invitation == record.invitation {
				return
			}
		}
	}
	if len(m.queue) >= 48 {
		return
	}
	m.queue = append(m.queue, record)
	select {
	case m.notify <- struct{}{}:
	default:
	}
}

func (m *peerInbox) pending(now time.Time) (call, file bool) {
	m.mu.Lock()
	defer m.mu.Unlock()
	m.trim(now, "")
	for _, record := range m.queue {
		call = call || strings.HasPrefix(record.invitation, "call")
		file = file || strings.HasPrefix(record.invitation, "file")
	}
	return
}

func (m *peerInbox) pop(now time.Time) []extensionEvent {
	m.mu.Lock()
	defer m.mu.Unlock()
	m.trim(now, "")
	count := min(12, len(m.queue))
	if count == 0 {
		return nil
	}
	result := make([]extensionEvent, count)
	for i, p := range m.queue[:count] {
		result[i] = p.event
	}
	copy(m.queue, m.queue[count:])
	clear(m.queue[len(m.queue)-count:])
	m.queue = m.queue[:len(m.queue)-count]
	return result
}

func (m *peerInbox) poll(request, link context.Context) []extensionEvent {
	timer := time.NewTimer(1500 * time.Millisecond)
	defer timer.Stop()
	for request.Err() == nil && link.Err() == nil {
		if events := m.pop(time.Now()); events != nil {
			return events
		}
		select {
		case <-request.Done():
			return nil
		case <-link.Done():
			return nil
		case <-timer.C:
			return []extensionEvent{}
		case <-m.notify:
		}
	}
	return nil
}
