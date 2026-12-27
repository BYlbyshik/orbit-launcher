package main

import (
	"bytes"
	"encoding/hex"
	"time"
)

// The payload is an opaque envelope for the two verified desktop clients.
// In particular, receiving a signal never changes membership or a VPN adapter.
// Older endpoints ignore the unknown 'n' extension lane.
const networkSignalMax = 43000

type networkSignals struct {
	stream fragmentStream
	in     groupTextWindow // independent per-peer duplicate and burst limits
	next   time.Time       // outbound, guarded by Engine.mu
}

func validNetworkSignal(data []byte) bool {
	// Only the canonical envelope made by bridge.js is accepted. Extra
	// properties, duplicate keys, whitespace and escapes cannot be forwarded.
	const start, end = `{"payload":"`, `"}`
	length := len(data) - len(start) - len(end)
	if length < 1 || length > networkSignalMax || !bytes.HasPrefix(data, []byte(start)) || !bytes.HasSuffix(data, []byte(end)) {
		return false
	}
	for _, c := range data[len(start) : len(data)-len(end)] {
		if !(c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '_' || c == '-') {
			return false
		}
	}
	return true
}

func (s *networkSignals) allowSend(now time.Time) bool {
	if s.next.After(now.Add((groupTextBurst - 1) * time.Second)) {
		return false
	}
	if s.next.Before(now) {
		s.next = now
	}
	s.next = s.next.Add(time.Second)
	return true
}

// Only the session's event loop calls this function. Bound the very first
// fragment, even if a peer never sends the rest. Reserve most of the shared
// extension queue for call control and files. Signals are never retried.
func (x *extensionPort) receiveNetworkSignal(p Packet, now time.Time) {
	if !x.ready() || len(p.ID) != 24 || len(p.Text) < 4 || p.Text[0] != 'n' || len(x.rx) >= cap(x.rx)/4 {
		return
	}
	s := &x.signals
	if p.Text[1] == '0' {
		if !s.in.accepts(p.ID, now) {
			return
		}
		if _, err := hex.DecodeString(p.ID); err != nil {
			return
		}
		s.in.record(p.ID, now)
	}
	if event, ok := s.stream.read(p); ok {
		select {
		case x.rx <- event:
		default:
		}
	}
}
