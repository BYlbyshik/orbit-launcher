package main

import (
	"encoding/json"
	"strings"
	"time"
)

// S1 is opt-in per ping. A pre-S1 client ignores Text and sends an empty
// pong. Only the direct WebRTC + STUN profile advertises this extension.
const statsRequest = "S1"

type peerStats struct {
	Sent, Ack, Expired, Received int64
	MinUS, MeanUS, MaxUS         int64
	AtUpMS                       float64
}

// A session owns one accumulator. No scan of the RTT history on every ping.
type timelyRTT struct{ min, max, sum, n int64 }

func (t *timelyRTT) add(d time.Duration) {
	u := d.Microseconds()
	if t.n == 0 || u < t.min {
		t.min = u
	}
	if u > t.max {
		t.max = u
	}
	t.sum += u
	t.n++
}
func (t timelyRTT) answer(r *Result) string {
	var mean int64
	if t.n > 0 {
		mean = (t.sum + t.n/2) / t.n
	}
	return "S1/" + string(pack([7]int64{int64(r.Sent), int64(r.Ack), int64(r.Expired), int64(r.Received), t.min, mean, t.max}))
}

// Only accept a compact, canonical array. These are assertions by the
// peer, never a substitute for matching an ACK to a locally pending ID.
func parseStats(body string) (peerStats, bool) {
	var a [7]int64
	if len(body) > 128 || !strings.HasPrefix(body, "S1/") || json.Unmarshal([]byte(body[3:]), &a) != nil || string(pack(a)) != body[3:] {
		return peerStats{}, false
	}
	for _, v := range a {
		if v < 0 || v > 1<<53-1 {
			return peerStats{}, false
		}
	}
	if a[1]+a[2] > a[0] || a[4] > a[5] || a[5] > a[6] || a[6] > ackLimit.Microseconds() || a[1] == 0 && a[6] != 0 {
		return peerStats{}, false
	}
	return peerStats{Sent: a[0], Ack: a[1], Expired: a[2], Received: a[3], MinUS: a[4], MeanUS: a[5], MaxUS: a[6]}, true
}

type statsQuery struct {
	id     string
	issued time.Time
}
type statsWindow struct{ recent [4]statsQuery }

func (s *statsWindow) request(id string, now time.Time) string {
	copy(s.recent[1:], s.recent[:3])
	s.recent[0] = statsQuery{id, now}
	return statsRequest
}
func (s *statsWindow) accept(id, body string, now time.Time) (peerStats, bool) {
	if id == "" {
		return peerStats{}, false
	}
	for i, q := range s.recent {
		if q.id != id {
			continue
		}
		clear(s.recent[i:]) // Never roll back when a delayed pong arrives.
		if age := now.Sub(q.issued); age < 0 || age > 6*time.Second {
			break
		}
		return parseStats(body)
	}
	return peerStats{}, false
}
