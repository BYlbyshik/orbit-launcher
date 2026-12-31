package main

import (
	"context"
	"net/http"
	"net/netip"
	"sync"
	"time"
)

const (
	maxMessage  = 65536
	messageTTL  = 60 * time.Second
	waiterLimit = 4
	maxSources  = 8192
	sourceTTL   = 2 * time.Minute
)

type limits struct {
	bytes, messages, perBox int
	active, perIP           int
	rate, burst             int
}

func defaults() limits {
	return limits{
		bytes: 16 << 20, messages: 4096, perBox: 32,
		active: 512, perIP: 96, rate: 24, burst: 128,
	}
}

type boxID [32]byte

type envelope struct {
	payload []byte
	expires time.Time
}

type mailbox struct {
	queue   []envelope
	waiters int
	ready   chan struct{}
}

type source struct {
	tokens float64
	last   time.Time
	active int
}

type exchange struct {
	limits                  limits
	proxy                   bool
	now                     func() time.Time
	mu                      sync.Mutex
	boxes                   map[boxID]*mailbox
	sources                 map[netip.Addr]*source
	bytes, messages, active int
}

func newExchange(l limits, proxy bool) *exchange {
	return &exchange{
		limits: l, proxy: proxy, now: time.Now,
		boxes: make(map[boxID]*mailbox), sources: make(map[netip.Addr]*source),
	}
}

// Use a whole IPv6 /64 as one rate-limit bucket. No addresses are written
// to disk. Never derive the limiter key from arbitrary forwarded headers.
func (x *exchange) admit(ip netip.Addr, reading bool) (*source, int) {
	ip = ip.Unmap()
	if ip.Is6() {
		ip = netip.PrefixFrom(ip, 64).Masked().Addr()
	}
	x.mu.Lock()
	defer x.mu.Unlock()
	totalLimit, sourceLimit := x.limits.active, x.limits.perIP
	// Reserve some request slots for writers even when many polls are pending.
	if reading {
		totalLimit -= totalLimit / 8
		sourceLimit -= sourceLimit / 8
	}
	if x.active >= totalLimit {
		return nil, http.StatusServiceUnavailable
	}
	now := x.now()
	s := x.sources[ip]
	if s == nil {
		if len(x.sources) >= maxSources {
			return nil, http.StatusServiceUnavailable
		}
		s = &source{tokens: float64(x.limits.burst), last: now}
		x.sources[ip] = s
	}
	s.tokens = min(float64(x.limits.burst), s.tokens+now.Sub(s.last).Seconds()*float64(x.limits.rate))
	s.last = now
	if s.active >= sourceLimit || s.tokens < 1 {
		return nil, http.StatusTooManyRequests
	}
	s.tokens--
	s.active++
	x.active++
	return s, 0
}

func (x *exchange) done(s *source) {
	x.mu.Lock()
	defer x.mu.Unlock()
	s.active--
	x.active--
}

func (x *exchange) pop(b *mailbox) []byte {
	p := b.queue[0].payload
	b.queue[0] = envelope{}
	b.queue = b.queue[1:]
	x.bytes -= len(p)
	x.messages--
	return p
}

func (x *exchange) prune(b *mailbox, now time.Time) {
	for len(b.queue) != 0 && !now.Before(b.queue[0].expires) {
		clear(x.pop(b))
	}
}

func (x *exchange) release(id boxID, b *mailbox) {
	if len(b.queue) == 0 && b.waiters == 0 {
		delete(x.boxes, id)
	}
}

// Called periodically as well as on access. An idle client cannot keep
// expired mail deliverable. A pending GET holds no lock while waiting.
func (x *exchange) sweep() {
	x.mu.Lock()
	defer x.mu.Unlock()
	now := x.now()
	for id, b := range x.boxes {
		x.prune(b, now)
		x.release(id, b)
	}
	for ip, s := range x.sources {
		if s.active == 0 && now.Sub(s.last) >= sourceTTL {
			delete(x.sources, ip)
		}
	}
}

func (x *exchange) run(ctx context.Context) {
	tick := time.NewTicker(time.Second)
	defer tick.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-tick.C:
			x.sweep()
		}
	}
}

func (x *exchange) post(id boxID, data []byte) int {
	x.mu.Lock()
	defer x.mu.Unlock()
	now := x.now()
	b := x.boxes[id]
	if b != nil {
		x.prune(b, now)
		if len(b.queue) >= x.limits.perBox {
			return http.StatusTooManyRequests
		}
	}
	if x.messages >= x.limits.messages || x.bytes+len(data) > x.limits.bytes {
		return http.StatusServiceUnavailable
	}
	if b == nil {
		b = &mailbox{}
		x.boxes[id] = b
	}
	b.queue = append(b.queue, envelope{payload: data, expires: now.Add(messageTTL)})
	x.messages++
	x.bytes += len(data)
	if b.ready != nil {
		close(b.ready)
		b.ready = nil
	}
	return http.StatusNoContent
}

func (x *exchange) take(ctx context.Context, id boxID, wait time.Duration) ([]byte, int) {
	if wait > 0 {
		var cancel context.CancelFunc
		ctx, cancel = context.WithTimeout(ctx, wait)
		defer cancel()
	}
	x.mu.Lock()
	defer x.mu.Unlock()
	b := x.boxes[id]
	if b == nil {
		if wait == 0 {
			return nil, http.StatusNoContent
		}
		b = &mailbox{}
		x.boxes[id] = b
	}
	defer x.release(id, b)
	for ctx.Err() == nil {
		x.prune(b, x.now())
		if len(b.queue) != 0 {
			return x.pop(b), http.StatusOK
		}
		if wait == 0 {
			break
		}
		if b.waiters >= waiterLimit {
			return nil, http.StatusTooManyRequests
		}
		if b.ready == nil {
			b.ready = make(chan struct{})
		}
		b.waiters++
		ready := b.ready
		x.mu.Unlock()
		select {
		case <-ctx.Done():
		case <-ready:
		}
		x.mu.Lock()
		b.waiters--
	}
	return nil, http.StatusNoContent
}
