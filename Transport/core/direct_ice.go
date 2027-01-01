package main

import (
	"time"

	"github.com/pion/ice/v4"
	"github.com/pion/transport/v4"
	"github.com/pion/webrtc/v4"
)

// Only direct STUN sessions use this adapter. Plain LAN, relayed traffic,
// discovery itself and established connections keep their existing timings.
// The assertion makes builds without the verified prepare.py hook fail closed.
type pacedICENet struct {
	transport.Net
	initiator bool
}

var _ ice.OrbitCheckPolicy = (*pacedICENet)(nil)

const (
	directInitialChecks = 24
	directDefaultChecks = 8
	directSearchBudget  = directInitialChecks * 8
)

// The caller has already checked the SDP and the local extended-answer
// preference. A remote invitation cannot turn on extended retries by itself.
func configureSearchICE(se *webrtc.SettingEngine, n transport.Net, initiator, extendedAnswer bool) {
	if !initiator && !extendedAnswer {
		se.SetNet(n)
		return
	}
	if initiator {
		// ICE v4.2.1 marks a pair failed on count > limit, starting at zero.
		se.SetICEMaxBindingRequests(directInitialChecks - 1)
	}
	se.SetNet(&pacedICENet{n, initiator})
}

func (*pacedICENet) OrbitCheckInterval(elapsed, original time.Duration) time.Duration {
	if elapsed < time.Second {
		return original
	}
	return max(original, 500*time.Millisecond)
}

func (n *pacedICENet) OrbitBindingLimit(pairs int, original uint16) uint16 {
	if !n.initiator || pairs <= 0 {
		return original
	}
	// The initiator only learns the answer after its ICE agent is created.
	// Use the live checklist, including both local and remote addresses.
	// Divide 192 probes across pairs, with no extra probes above 24 pairs.
	checks := max(directDefaultChecks, min(directInitialChecks, directSearchBudget/pairs))
	return min(original, uint16(checks-1))
}
