package main

import "github.com/pion/webrtc/v4"

// Pion exposes cumulative check counts on each ICE pair. Take a single
// snapshot across all pairs, including unsuccessful ones. No addresses,
// discovery traffic, absolute timestamps or credentials enter this record.
// A missing report on teardown must not erase the last available sample.
func (s *directICEStats) recordChecks(report webrtc.StatsReport) bool {
	next := directICEStats{}
	var first, last webrtc.StatsTimestamp
	for _, entry := range report {
		p, ok := entry.(webrtc.ICECandidatePairStats)
		if !ok {
			continue
		}
		next.CheckPairs++
		next.RequestsSent += p.RequestsSent
		next.RequestsReceived += p.RequestsReceived
		next.ResponsesSent += p.ResponsesSent
		next.ResponsesReceived += p.ResponsesReceived
		if p.RequestsSent > 0 && p.FirstRequestTimestamp > 0 && (first == 0 || p.FirstRequestTimestamp < first) {
			first = p.FirstRequestTimestamp
		}
		if p.LastRequestTimestamp > last {
			last = p.LastRequestTimestamp
		}
	}
	if next.CheckPairs == 0 {
		return false
	}
	if first > 0 && last >= first {
		next.RequestSpanMS = float64(last - first)
	}
	s.RequestSpanMS = next.RequestSpanMS
	s.CheckPairs = next.CheckPairs
	s.RequestsSent = next.RequestsSent
	s.RequestsReceived = next.RequestsReceived
	s.ResponsesSent = next.ResponsesSent
	s.ResponsesReceived = next.ResponsesReceived
	return true
}
