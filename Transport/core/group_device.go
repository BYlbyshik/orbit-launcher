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
	output chan []byte
}

// Adapter commands share a single ordered local queue with the packets.
// A pair can only contribute a validated IPv4 packet, never a command.
func (g *groupService) route(p *groupPeer, on bool) {
	if p.routed == on {
		return
	}
	if on && (!p.connected() || !p.up) {
		return
	}
	p.routed = on
	if d := g.device; d != nil && d.dev != nil {
		command := make([]byte, 20)
		if on {
			command[1] = 1
		}
		command[2] = p.remote.Slot
		select {
		case d.output <- command:
		default:
			g.issue = "Адаптер не успел обновить маршруты. Включите сеть снова."
			g.stopDevice()
		}
	}
}

func (g *groupService) startDevice() bool {
	if g.device != nil || g.open == nil {
		return false
	}
	ready := false
	for _, p := range g.peers {
		if p.connected() {
			ready = true
			break
		}
	}
	if !ready {
		return false
	}
	ctx, cancel := context.WithCancel(context.Background())
	d := &groupDevice{ctx: ctx, stop: cancel, output: make(chan []byte, groupMax+32)}
	g.device = d
	local := groupIP(g.profile.Subnet, g.profile.Self.Slot).String()
	go g.attachDevice(d, local, g.open)
	return true
}
func (g *groupService) stopDevice() {
	if d := g.device; d != nil {
		g.device = nil
		d.stop()
		if d.dev != nil {
			go d.dev.Close()
		}
		for _, p := range g.peers {
			p.routed = false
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
			if !p.send("up", nil) {
				p.pipe.stop()
				continue
			}
			g.route(p, p.up)
		}
	}
	g.mu.Unlock()
	go func() {
		for {
			select {
			case <-d.ctx.Done():
				return
			case b := <-d.output:
				if d.ctx.Err() != nil {
					return
				}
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
	case d.output <- b:
		p.rx += uint64(len(b))
	default:
	}
}
