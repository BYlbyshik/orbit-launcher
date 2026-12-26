package main

import (
	"bufio"
	"context"
	"fmt"
	"net"
	"strings"
	"time"

	lib "github.com/libp2p/go-libp2p"
	"github.com/libp2p/go-libp2p/core/network"
	"github.com/libp2p/go-libp2p/core/peer"
	"github.com/libp2p/go-libp2p/core/peerstore"
	client "github.com/libp2p/go-libp2p/p2p/protocol/circuitv2/client"
	hop "github.com/libp2p/go-libp2p/p2p/protocol/circuitv2/relay"
	"github.com/libp2p/go-libp2p/p2p/transport/tcp"
	ma "github.com/multiformats/go-multiaddr"
)

const protocolID = "/orbit-lab/chat/1.0.0"

func multi(c Config) string {
	kind := "dns"
	if ip := net.ParseIP(c.Host); ip != nil {
		kind = "ip6"
		if ip.To4() != nil {
			kind = "ip4"
		}
	}
	return fmt.Sprintf("/%s/%s/tcp/%d", kind, c.Host, c.Port+2)
}
func (s *relay) allowed(id peer.ID, i int) bool {
	s.mu.Lock()
	p := s.active
	s.mu.Unlock()
	if p == nil || p.Mode != "circuit" || p.ctx.Err() != nil {
		return false
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	return strings.TrimPrefix(string(p.sdp[i]), "ready:") == id.String()
}
func (s *relay) AllowReserve(id peer.ID, _ ma.Multiaddr) bool { return s.allowed(id, 1) }
func (s *relay) AllowConnect(src peer.ID, _ ma.Multiaddr, dst peer.ID) bool {
	return s.allowed(src, 0) && s.allowed(dst, 1)
}
func (s *relay) startHop(c Config) error {
	h, err := lib.New(lib.ListenAddrStrings(multi(c)), lib.Transport(tcp.NewTCPTransport), lib.DisableRelay(), lib.DisableMetrics())
	if err != nil {
		return err
	}
	s.hop = h.ID().String()
	r, err := hop.New(h, hop.WithACL(s), hop.WithReservationAddressFilter(func(ma.Multiaddr) bool { return true }))
	if err != nil {
		h.Close()
		return err
	}
	s.closers = append(s.closers, r, h)
	return nil
}
func (w *wire) circuit() error {
	ctx, c := w.ctx, w.c
	h, err := lib.New(lib.NoListenAddrs, lib.EnableRelay(), lib.Transport(tcp.NewTCPTransport), lib.DisableMetrics())
	if err != nil {
		return err
	}
	context.AfterFunc(ctx, func() { h.Close() })
	hc := c.httpClient(false)
	defer hc.CloseIdleConnections()
	call := func(path string, data []byte) (string, error) {
		b, e := c.call(ctx, hc, path, w.key, data, 1)
		return string(b), e
	}
	rid, err := call("/hop", nil)
	if err != nil {
		return err
	}
	relayAddr, err := peer.AddrInfoFromString(multi(c) + "/p2p/" + rid)
	if err != nil {
		return err
	}
	me := h.ID().String()
	if _, err = call("/signal", []byte(me)); err != nil {
		return err
	}
	if err = h.Connect(ctx, *relayAddr); err != nil {
		return err
	}
	var st network.Stream
	if w.side == 1 {
		ch := make(chan network.Stream, 1)
		h.SetStreamHandler(protocolID, func(s network.Stream) {
			select {
			case ch <- s:
			default:
				s.Reset()
			}
		})
		if _, err = client.Reserve(ctx, h, *relayAddr); err != nil {
			return err
		}
		w.note("Circuit Relay v2 • резервирование принято")
		if _, err = call("/signal", []byte("ready:"+me)); err != nil {
			return err
		}
		select {
		case <-ctx.Done():
			return ctx.Err()
		case st = <-ch:
		}
	} else {
		var id peer.ID
		for {
			other, err := call("/signal", nil)
			if err != nil {
				return err
			}
			if strings.HasPrefix(other, "ready:") {
				id, err = peer.Decode(strings.TrimPrefix(other, "ready:"))
				if err != nil {
					return err
				}
				break
			}
			if !delay(ctx, 80*time.Millisecond) {
				return ctx.Err()
			}
		}
		path, err := ma.NewMultiaddr(multi(c) + "/p2p/" + rid + "/p2p-circuit")
		if err != nil {
			return err
		}
		h.Peerstore().AddAddr(id, path, peerstore.TempAddrTTL)
		st, err = h.NewStream(network.WithAllowLimitedConn(ctx, "orbit-chat"), id, protocolID)
		if err != nil {
			return err
		}
	}
	w.note("libp2p • " + st.Conn().ConnState().Transport)
	scanner := bufio.NewScanner(st)
	scanner.Buffer(make([]byte, 1024), maxFrame)
	w.reader(func() ([]byte, error) { return readLine(scanner) })
	w.write = func(b []byte) error { return sendLine(st, b) }
	return nil
}
