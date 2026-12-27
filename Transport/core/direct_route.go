package main

import (
	"context"
	"errors"
	"net"
	"net/netip"
	"slices"

	"github.com/pion/ice/v4"
	"github.com/pion/transport/v4"
	"github.com/pion/transport/v4/stdnet"
	"github.com/pion/webrtc/v4"
)

// An immutable, local snapshot for one offer or answer. A nil route keeps
// the original OS-selected path. Nothing here changes the system route table.
type directRoute struct {
	name       string
	ipv4, ipv6 uint32
	addresses  []netip.Prefix
}

var errDirectRoute = errors.New("Выбранный сетевой адаптер недоступен. Подключите его или выберите другой в настройках сети Orbit.")

func (r *directRoute) owns(ip net.IP) bool {
	addr, ok := netip.AddrFromSlice(ip)
	return ok && slices.ContainsFunc(r.addresses, func(p netip.Prefix) bool { return p.Addr() == addr.Unmap() })
}

// Host candidates request a specific local address with network "udp".
// Pion also opens a wildcard socket per family for STUN. Bind that socket
// to an actual address on the same adapter before the first packet leaves.
func (r *directRoute) localUDP(network string, addr *net.UDPAddr) (string, *net.UDPAddr, uint32, error) {
	if addr == nil {
		addr = &net.UDPAddr{}
	}
	if addr.Zone != "" {
		return "", nil, 0, errDirectRoute
	}
	if network == "udp" && len(addr.IP) != 0 {
		network = "udp6"
		if addr.IP.To4() != nil {
			network = "udp4"
		}
	}
	var index uint32
	switch network {
	case "udp4":
		index = r.ipv4
	case "udp6":
		index = r.ipv6
	}
	if index == 0 || len(addr.IP) != 0 && (addr.IP.To4() != nil) != (network == "udp4") {
		return "", nil, 0, errDirectRoute
	}
	for _, prefix := range r.addresses {
		ip := prefix.Addr()
		if ip.Is4() == (network == "udp4") && (len(addr.IP) == 0 || addr.IP.IsUnspecified() || addr.IP.Equal(ip.AsSlice())) {
			return network, &net.UDPAddr{IP: ip.AsSlice(), Port: addr.Port}, index, nil
		}
	}
	return "", nil, 0, errDirectRoute
}

func (r *directRoute) listenUDP(ctx context.Context, network string, addr *net.UDPAddr) (*net.UDPConn, error) {
	if r == nil {
		return net.ListenUDP(network, addr)
	}
	family, local, index, err := r.localUDP(network, addr)
	if err != nil {
		return nil, err
	}
	return bindDirectUDP(ctx, family, local, index)
}

// Direct ICE allows only UDP host/srflx candidates. Keep the existing STUN
// response validation and mapping keep-alives outside this socket provider.
type directRouteNet struct {
	transport.Net
	ctx   context.Context
	route *directRoute
}

func (n *directRouteNet) Interfaces() ([]*transport.Interface, error) {
	r := n.route
	index := r.ipv4
	if index == 0 {
		index = r.ipv6
	}
	nic := transport.NewInterface(net.Interface{Name: r.name, Index: int(index), Flags: net.FlagUp})
	for _, p := range r.addresses {
		nic.AddAddress(&net.IPNet{IP: p.Addr().AsSlice(), Mask: net.CIDRMask(p.Bits(), p.Addr().BitLen())})
	}
	return []*transport.Interface{nic}, nil
}

func (n *directRouteNet) ListenUDP(network string, addr *net.UDPAddr) (transport.UDPConn, error) {
	return n.route.listenUDP(n.ctx, network, addr)
}

func (r *directRoute) configureICE(ctx context.Context, se *webrtc.SettingEngine, discovery *discoveryNet) {
	// DNS for the locally configured STUN hostname still uses the OS resolver.
	n := &directRouteNet{Net: &stdnet.Net{}, ctx: ctx, route: r}
	if discovery != nil {
		discovery.Net = n
	} else {
		se.SetNet(n)
	}
	se.SetICEMulticastDNSMode(ice.MulticastDNSModeDisabled)
	se.SetInterfaceFilter(func(name string) bool { return name == r.name })
	se.SetIPFilter(r.owns)
}
