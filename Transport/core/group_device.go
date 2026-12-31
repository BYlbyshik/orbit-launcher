package main

import (
	"context"
	"encoding/base64"
	"io"
)

type groupDevice struct {
	ctx    context.Context
	stop   context.CancelFunc
	dev    io.ReadWriteCloser
	output chan deviceWrite
	// Android establishes a fixed list of /32 routes in VpnService. The
	// Windows adapter instead receives incremental route updates in output.
	fixed map[string]string // member ID -> verified edge ticket
	// A mobile HTTP gateway borrows one verified route. Its IP packets
	// terminate in an isolated userspace stack, never an OS interface.
	port *mobilePort
}

// Route commands always go through, but packets expire with this particular
// grant. Re-enabling the same peer does not release packets from an old grant.
type deviceWrite struct {
	data  []byte
	lease context.Context
}

func (w deviceWrite) valid() bool { return w.lease == nil || w.lease.Err() == nil }

// Group callers hold g.mu. Link readers also observe the lease under link.mu.
func (p *groupPeer) setRoute(on bool) {
	p.routed = on
	if p.pipe == nil {
		return
	}
	p.link.mu.Lock()
	defer p.link.mu.Unlock()
	if old := p.pipe.lease; old != nil {
		old.cancel()
		p.pipe.lease = nil
	}
	if on {
		ctx, cancel := context.WithCancel(p.pipe.ctx)
		p.pipe.lease = &portIP{ctx: ctx, cancel: cancel}
	}
}

// Propagate only this computer's permission. A remote "up" can never grant
// a local route or open an adapter. Both sides must be online and opt in.
func (g *groupService) publishVPN(p *groupPeer) {
	if d := g.device; d != nil && d.port != nil && d.fixed[p.remote.ID] != p.id {
		return // Do not publish even an "up" to non-selected members.
	}
	if d := g.device; d != nil && d.fixed != nil && (d.fixed[p.remote.ID] == p.id) != g.profile.vpnAllowed(p.remote.ID) {
		// Consent changed while Android was showing or using this interface.
		// Require a fresh VpnService descriptor before publishing new routes.
		g.stopDevice()
		return
	}
	live := g.device != nil && g.device.dev != nil && g.profile.vpnAllowed(p.remote.ID) && p.checks("", true)
	if !live {
		g.route(p, false)
		if g.device != nil && g.device.dev != nil && !p.send("down", nil) {
			p.pipe.stop()
		}
		return
	}
	if !p.send("up", nil) {
		p.pipe.stop()
		return
	}
	g.route(p, p.up)
}

// Adapter commands share a single ordered local queue with the packets.
// A pair can only contribute a validated IPv4 packet, never a command.
func (g *groupService) route(p *groupPeer, on bool) {
	if p.routed == on {
		return
	}
	if on && (p.reconnecting || g.device == nil || g.device.dev == nil || g.peers[p.id] != p || !p.connected() ||
		g.device.fixed != nil && g.device.fixed[p.remote.ID] != p.id ||
		!p.up || !g.profile.vpnAllowed(p.remote.ID) || !p.checks("", true)) {
		return
	}
	if d := g.device; d != nil && d.port != nil && !on {
		// Revocation ends this gateway, including all pending HTTP requests.
		g.stopDevice()
		return
	}
	p.setRoute(on)
	if d := g.device; d != nil && d.port != nil {
		d.port.connected.Store(true)
	}
	if d := g.device; d != nil && d.dev != nil && d.fixed == nil {
		command := make([]byte, 20)
		if on {
			command[1] = 1
		}
		command[2] = p.remote.Slot
		select {
		case d.output <- deviceWrite{data: command}:
		default:
			g.issue = "Адаптер не успел обновить маршруты. Включите сеть снова."
			g.stopDevice()
		}
	}
}

func (g *groupService) startDevice() bool {
	return g.startWithRoutes(g.open, nil)
}

func (g *groupService) startWithRoutes(open deviceFactory, fixed map[string]string) bool {
	if g.device != nil || open == nil {
		return false
	}
	ready := false
	for _, p := range g.peers {
		if p.connected() && g.profile.vpnAllowed(p.remote.ID) && p.checks("", true) {
			ready = true
			break
		}
	}
	if !ready {
		return false
	}
	ctx, cancel := context.WithCancel(context.Background())
	d := &groupDevice{ctx: ctx, stop: cancel, output: make(chan deviceWrite, groupMax+32), fixed: fixed}
	g.device = d
	local := groupIP(g.profile.Subnet, g.profile.Self.Slot).String()
	go g.attachDevice(d, local, open)
	return true
}
func (g *groupService) stopDevice() {
	if d := g.device; d != nil {
		g.device = nil
		d.stop()
		if d.port != nil {
			d.port.stopListening()
		}
		if d.dev != nil {
			go d.dev.Close()
		}
		for _, p := range g.peers {
			if d.port != nil && d.fixed[p.remote.ID] != p.id {
				continue
			}
			p.setRoute(false)
			if p.connected() && !p.send("down", nil) {
				p.pipe.stop()
			}
		}
	}
}
func (g *groupService) failedDevice(d *groupDevice) {
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.device != d {
		return
	}
	g.issue = "Сетевой адаптер недоступен. Проверьте системное разрешение и попробуйте снова."
	g.stopDevice()
}
func (g *groupService) attachDevice(d *groupDevice, local string, open deviceFactory) {
	dev, err := open(d.ctx, local, local)
	if err != nil || dev == nil {
		g.failedDevice(d)
		return
	}
	g.mu.Lock()
	if g.device != d || d.ctx.Err() != nil {
		g.mu.Unlock()
		dev.Close()
		return
	}
	d.dev = dev
	for _, p := range g.peers {
		if p.connected() {
			g.publishVPN(p)
		}
	}
	g.mu.Unlock()
	go func() {
		for {
			select {
			case <-d.ctx.Done():
				return
			case packet := <-d.output:
				if d.ctx.Err() != nil {
					return
				}
				if !packet.valid() {
					continue
				}
				b := packet.data
				if n, err := dev.Write(b); err != nil || n != len(b) {
					g.failedDevice(d)
					return
				}
			}
		}
	}()
	buf := make([]byte, ipMTU+1)
	for d.ctx.Err() == nil {
		n, err := dev.Read(buf)
		if err != nil {
			g.failedDevice(d)
			return
		}
		if n < 20 || n > ipMTU {
			continue
		}
		g.mu.Lock()
		if g.device == d {
			g.sendIP(buf[:n])
		}
		g.mu.Unlock()
	}
}

func (g *groupService) sendIP(b []byte) {
	if len(b) < 20 {
		return
	}
	p := g.peerAt(b[19])
	if p == nil || !p.routed || !allowIPv4(b, groupIP(g.profile.Subnet, g.profile.Self.Slot), groupIP(g.profile.Subnet, p.remote.Slot)) {
		return
	}
	frame := frameIP{p.pipe.lease, p.wire(base64.RawStdEncoding.EncodeToString(b)), len(b)}
	select {
	case p.link.outbound <- frame:
		p.tx += uint64(len(b))
	default:
	}
}
func (g *groupService) receiveIP(p *groupPeer, payload string) {
	d := g.device
	if d == nil || d.dev == nil || !p.routed || !p.connected() {
		return
	}
	raw, ok := p.unwrap(payload)
	if !ok || len(raw) > base64.RawStdEncoding.EncodedLen(ipMTU) {
		return
	}
	b, err := base64.RawStdEncoding.DecodeString(raw)
	if err != nil || !allowIPv4(b, groupIP(g.profile.Subnet, p.remote.Slot), groupIP(g.profile.Subnet, g.profile.Self.Slot)) {
		return
	}
	select {
	case d.output <- deviceWrite{data: b, lease: p.pipe.lease.ctx}:
		p.rx += uint64(len(b))
	default:
	}
}
