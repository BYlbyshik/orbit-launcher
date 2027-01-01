package main

import (
	"context"
	"sync/atomic"
	"testing"
	"time"

	"github.com/pion/ice/v4"
	"github.com/pion/logging"
	"github.com/pion/transport/v4/vnet"
	"github.com/pion/webrtc/v4"
)

func TestOrbitAdaptiveICEBudget(t *testing.T) {
	initiator := &pacedICENet{initiator: true}
	answer := &pacedICENet{}
	for _, step := range []struct{ elapsed, want time.Duration }{
		{0, 200 * time.Millisecond}, {time.Second - time.Nanosecond, 200 * time.Millisecond},
		{time.Second, 500 * time.Millisecond}, {6 * time.Second, 500 * time.Millisecond},
	} {
		for _, n := range []*pacedICENet{initiator, answer} {
			if got := n.OrbitCheckInterval(step.elapsed, 200*time.Millisecond); got != step.want {
				t.Fatalf("interval at %v = %v", step.elapsed, got)
			}
		}
	}
	for pairs := 1; pairs <= 32*32; pairs++ {
		budget := 1 + int(initiator.OrbitBindingLimit(pairs, 23))
		if budget < 8 || budget > 24 || pairs <= 8 && budget != 24 || budget > 8 && budget*pairs > 192 {
			t.Fatalf("%d pairs received %d checks each", pairs, budget)
		}
		if answer.OrbitBindingLimit(pairs, 920) != 920 || initiator.OrbitBindingLimit(pairs, 7) != 7 {
			t.Fatal("changed the answer or a stricter caller limit")
		}
	}
}

// Exercise the prepared Pion scheduler and a real WebRTC data channel with
// every ICE packet dropped for six seconds on two isolated in-memory NICs.
// No host interfaces, public STUN, credentials, coordinator or VPN adapter.
func TestOrbitAdaptiveICERecovery(t *testing.T) {
	if testing.Short() {
		t.Skip("uses six seconds of real time")
	}
	const outage = 6 * time.Second
	router, err := vnet.NewRouter(&vnet.RouterConfig{CIDR: "10.71.0.0/24", LoggerFactory: logging.NewDefaultLoggerFactory()})
	if err != nil {
		t.Fatal(err)
	}
	var first atomic.Int64
	var lost atomic.Int64
	begin := time.Now()
	router.AddChunkFilter(func(vnet.Chunk) bool {
		elapsed := time.Since(begin)
		first.CompareAndSwap(0, int64(elapsed))
		if elapsed-time.Duration(first.Load()) < outage {
			lost.Add(1)
			return false
		}
		return true
	})
	t.Cleanup(func() { _ = router.Stop() })
	peer := func(initiator bool) *webrtc.PeerConnection {
		t.Helper()
		adapter, e := vnet.NewNet(&vnet.NetConfig{})
		if e != nil {
			t.Fatal(e)
		}
		if e = router.AddNet(adapter); e != nil {
			t.Fatal(e)
		}
		se := webrtc.SettingEngine{}
		se.SetICEMulticastDNSMode(ice.MulticastDNSModeDisabled)
		se.SetNetworkTypes([]webrtc.NetworkType{webrtc.NetworkTypeUDP4})
		if !initiator {
			se.SetICEMaxBindingRequests(answerCheckLimit(1, 0))
		}
		configureSearchICE(&se, adapter, initiator, !initiator)
		pc, e := webrtc.NewAPI(webrtc.WithSettingEngine(se)).NewPeerConnection(webrtc.Configuration{})
		if e != nil {
			t.Fatal(e)
		}
		t.Cleanup(func() { _ = pc.Close() })
		return pc
	}
	left, right := peer(true), peer(false)
	if err = router.Start(); err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithTimeout(context.Background(), outage+6*time.Second)
	defer cancel()
	got := make(chan string, 1)
	right.OnDataChannel(func(channel *webrtc.DataChannel) {
		channel.OnMessage(func(m webrtc.DataChannelMessage) {
			select {
			case got <- string(m.Data):
			default:
			}
		})
	})
	channel, err := left.CreateDataChannel("check", nil)
	if err != nil {
		t.Fatal(err)
	}
	channel.OnOpen(func() { _ = channel.SendText("ready") })
	signal := func(from, to *webrtc.PeerConnection, desc webrtc.SessionDescription, e error) {
		t.Helper()
		if e != nil {
			t.Fatal(e)
		}
		gathered := webrtc.GatheringCompletePromise(from)
		if e = from.SetLocalDescription(desc); e != nil {
			t.Fatal(e)
		}
		select {
		case <-gathered:
		case <-ctx.Done():
			t.Fatal("ICE gathering stalled")
		}
		local := from.LocalDescription()
		if local == nil || validateCandidateSDP(local.SDP, false) != nil {
			t.Fatal("invalid local candidates")
		}
		if e = to.SetRemoteDescription(*local); e != nil {
			t.Fatal(e)
		}
	}
	offer, err := left.CreateOffer(nil)
	signal(left, right, offer, err)
	reply, err := right.CreateAnswer(nil)
	signal(right, left, reply, err)
	select {
	case <-ctx.Done():
		t.Fatal("ICE did not recover within the original offer")
	case msg := <-got:
		elapsed := time.Since(begin) - time.Duration(first.Load())
		if msg != "ready" || elapsed < outage || lost.Load() < 10 || lost.Load() > 44 {
			t.Fatalf("unexpected recovery %v, lost=%d", elapsed, lost.Load())
		}
		t.Logf("data channel ready %v after recovery, %d lost UDP packets", elapsed-outage, lost.Load())
	}
}
