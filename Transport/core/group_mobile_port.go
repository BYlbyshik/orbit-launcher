package main

import (
	"context"
	"encoding/binary"
	"io"
	"net"
	"net/http"
	"net/netip"
	"strconv"
	"sync/atomic"
	"time"

	"github.com/noisysockets/netstack/pkg/buffer"
	"github.com/noisysockets/netstack/pkg/tcpip"
	"github.com/noisysockets/netstack/pkg/tcpip/adapters/gonet"
	"github.com/noisysockets/netstack/pkg/tcpip/link/channel"
	"github.com/noisysockets/netstack/pkg/tcpip/network/ipv4"
	"github.com/noisysockets/netstack/pkg/tcpip/stack"
	"github.com/noisysockets/netstack/pkg/tcpip/transport/tcp"
)

type mobilePortState struct {
	Peer, Ticket          string
	LocalPort, RemotePort int
	Connected             bool
}

func (g *groupService) mobilePortPeer(id, ticket string) *groupPeer {
	p := g.peers[ticket]
	if g.joining || !p.connected() || p.id != ticket || p.remote.ID != id ||
		!g.profile.approved(id) || !g.profile.vpnAllowed(id) || !p.checks("", true) {
		return nil
	}
	return p
}

// Only the Android command handler can request a loopback listener. The caller
// selects a verified edge, never a hostname or arbitrary destination address.
func (g *groupService) portCommand(r mobileRequest) {
	g.issue = ""
	if g.closed || g.broken || r.Room == "" || r.Room != g.profile.Room {
		g.issue = "Сеть изменилась. Выберите участника снова."
		return
	}
	if r.Action == "port-close" {
		if d := g.device; d != nil && d.port != nil && d.port.state.Peer == r.Peer && d.port.state.Ticket == r.Ticket {
			g.stopDevice()
		} else {
			g.issue = "Подключение уже изменилось."
		}
		return
	}
	if g.device != nil {
		g.issue = "Сначала отключите VPN этой сети или закройте открытый порт."
		return
	}
	p := g.mobilePortPeer(r.Peer, r.Ticket)
	if p == nil {
		g.issue = "Проверьте подключение и разрешение VPN для этого участника."
		return
	}
	if r.LocalPort < 1024 || r.LocalPort > 65535 || r.RemotePort < 1 || r.RemotePort > 65535 {
		g.issue = "Укажите порт телефона от 1024 до 65535 и порт сервиса от 1 до 65535."
		return
	}
	local := groupIP(g.profile.Subnet, g.profile.Self.Slot)
	remote := groupIP(g.profile.Subnet, p.remote.Slot)
	gateway := newMobilePort(local, remote, mobilePortState{
		Peer: r.Peer, Ticket: r.Ticket, LocalPort: r.LocalPort, RemotePort: r.RemotePort,
	})
	if gateway == nil {
		g.issue = "Не удалось открыть локальный порт. Попробуйте другой номер."
		return
	}
	// g.mu keeps attachDevice from publishing any routes until the restriction
	// below has been installed. The existing grant and packet leases still apply.
	open := func(context.Context, string, string) (io.ReadWriteCloser, error) { return gateway, nil }
	if !g.startWithRoutes(open, map[string]string{r.Peer: r.Ticket}) {
		gateway.Close()
		g.issue = "Подключение изменилось. Повторите попытку."
		return
	}
	g.device.port = gateway
	go gateway.serve()
}

// A single /32 and TCP only. There is no system dialer, DNS lookup, IP
// forwarding or TCP listener inside this stack.
type portStack struct {
	stack *stack.Stack
	nic   *channel.Endpoint
}

func newPortStack(local, remote netip.Addr) *portStack {
	s := stack.New(stack.Options{
		NetworkProtocols:   []stack.NetworkProtocolFactory{ipv4.NewProtocol},
		TransportProtocols: []stack.TransportProtocolFactory{tcp.NewProtocol},
	})
	nic := channel.New(64, ipMTU, "")
	addr := tcpip.ProtocolAddress{Protocol: ipv4.ProtocolNumber, AddressWithPrefix: tcpip.AddrFrom4(local.As4()).WithPrefix()}
	if s.CreateNIC(1, nic) != nil || s.AddProtocolAddress(1, addr, stack.AddressProperties{}) != nil {
		nic.Close()
		s.Destroy()
		return nil
	}
	s.SetRouteTable([]tcpip.Route{{Destination: tcpip.AddrFrom4(remote.As4()).WithPrefix().Subnet(), NIC: 1}})
	return &portStack{s, nic}
}

func (s *portStack) inject(data []byte) {
	packet := stack.NewPacketBuffer(stack.PacketBufferOptions{Payload: buffer.MakeWithData(data)})
	s.nic.InjectInbound(ipv4.ProtocolNumber, packet)
	packet.DecRef()
}

type mobilePort struct {
	*portStack
	state         mobilePortState
	local, remote netip.Addr
	connected     atomic.Bool
	listener      net.Listener
	ctx           context.Context
	cancel        context.CancelFunc
	server        *http.Server
	transport     *http.Transport
}

func newMobilePort(local, remote netip.Addr, state mobilePortState) *mobilePort {
	host := "127.0.0.1:" + strconv.Itoa(state.LocalPort)
	listener, err := net.Listen("tcp4", host)
	if err != nil {
		return nil
	}
	s := newPortStack(local, remote)
	if s == nil {
		listener.Close()
		return nil
	}
	ctx, cancel := context.WithCancel(context.Background())
	p := &mobilePort{portStack: s, state: state, local: local, remote: remote, listener: listener, ctx: ctx, cancel: cancel}
	authority := remote.String() + ":" + strconv.Itoa(state.RemotePort)
	target := tcpip.FullAddress{NIC: 1, Addr: tcpip.AddrFrom4(remote.As4()), Port: uint16(state.RemotePort)}
	p.transport = &http.Transport{
		MaxConnsPerHost: 16, MaxIdleConnsPerHost: 4, IdleConnTimeout: 45 * time.Second,
		ResponseHeaderTimeout: 30 * time.Second, MaxResponseHeaderBytes: 64 << 10,
		DialContext: func(request context.Context, network, address string) (net.Conn, error) {
			if network != "tcp" || address != authority || !p.connected.Load() {
				return nil, net.ErrClosed
			}
			dial, stop := context.WithTimeout(request, 12*time.Second)
			defer stop()
			unregister := context.AfterFunc(ctx, stop)
			defer unregister()
			return gonet.DialContextTCP(dial, s.stack, target, ipv4.ProtocolNumber)
		},
	}
	p.server = &http.Server{
		Handler:           portHTTP(host, authority, p.transport, p.connected.Load),
		ReadHeaderTimeout: 8 * time.Second, IdleTimeout: 45 * time.Second, MaxHeaderBytes: 32 << 10,
		BaseContext: func(net.Listener) context.Context { return ctx },
	}
	return p
}

func (p *mobilePort) serve() {
	if err := p.server.Serve(p.listener); err != nil {
		p.cancel() // Unblock Read so even an unexpected listener failure ends the grant.
	}
}

// Release the socket synchronously on revocation. Stack teardown happens in
// Close on the device worker, outside the group lock.
func (p *mobilePort) stopListening() {
	p.connected.Store(false)
	p.cancel()
	p.listener.Close()
}

func (p *mobilePort) Close() error {
	p.stopListening()
	p.server.Close()
	p.transport.CloseIdleConnections()
	p.nic.Close()
	p.stack.Destroy()
	return nil
}

func (p *mobilePort) Read(dst []byte) (int, error) {
	for p.ctx.Err() == nil {
		packet := p.nic.ReadContext(p.ctx)
		if packet == nil {
			break
		}
		view := packet.ToView()
		packet.DecRef()
		n := copy(dst, view.AsSlice())
		view.Release()
		if n >= 40 && allowIPv4(dst[:n], p.local, p.remote) && dst[9] == 6 &&
			binary.BigEndian.Uint16(dst[22:24]) == uint16(p.state.RemotePort) {
			return n, nil
		}
	}
	return 0, io.EOF
}

func (p *mobilePort) Write(data []byte) (int, error) {
	if p.connected.Load() && len(data) >= 40 && allowIPv4(data, p.remote, p.local) && data[9] == 6 &&
		binary.BigEndian.Uint16(data[20:22]) == uint16(p.state.RemotePort) {
		p.inject(data)
	}
	return len(data), nil
}
