package main

import (
	"context"
	"crypto/hmac"
	"errors"
	"fmt"
	"net"
	"net/netip"
	"slices"
	"strconv"
	"strings"
	"time"

	"github.com/wlynxg/anet"
)

// The signaling path is entirely supplied by the caller. No DNS, STUN, port
// mapping, or relay. Keep the same sockets through signaling and data transfer.
const maxDirectUDP = 8

type udpPath struct {
	socket  *net.UDPConn
	address netip.AddrPort
}

func (p udpPath) send(data []byte) error {
	_, err := p.socket.WriteToUDPAddrPort(data, p.address)
	return err
}

type udpEvent struct {
	udpPath
	data []byte
	err  error
}

// Accept unicast only. Filter subnet broadcasts even when not ending in .255.
// Loopback is permitted only for an explicitly loopback-only test harness.
func directUnicast(ip netip.Addr, local []netip.Prefix) bool {
	if !ip.IsValid() || ip.Zone() != "" || ip.Is4In6() {
		return false
	}
	if ip.IsLoopback() {
		return len(local) == 1 && local[0].Addr().IsLoopback() && local[0].Addr() == ip
	}
	if !ip.IsGlobalUnicast() {
		return false
	}
	if ip.Is6() {
		return ip.IsPrivate() || ip.As16()[0]>>5 == 1
	}
	b := ip.As4()
	if b[0] == 0 || b[0] >= 224 || b[3] == 255 {
		return false
	}
	next := ip.Next()
	for _, p := range local {
		if p.Bits() < 31 && p.Contains(ip) && !p.Contains(next) {
			return false
		}
	}
	return true
}

func directLocalIPs() []netip.Prefix {
	var result []netip.Prefix
	ifaces, _ := anet.Interfaces()
	for i := range ifaces {
		nic := &ifaces[i]
		if nic.Flags&net.FlagUp == 0 || nic.Flags&net.FlagLoopback != 0 || !directInterface(nic.Name) {
			continue
		}
		addrs, _ := anet.InterfaceAddrsByInterface(nic)
		for _, a := range addrs {
			p, e := netip.ParsePrefix(a.String())
			if e == nil && directUnicast(p.Addr(), nil) {
				result = append(result, p)
			}
		}
	}
	return result
}

func directExtra(s string, local []netip.Prefix) (netip.AddrPort, error) {
	s = strings.TrimSpace(s)
	if s == "" {
		return netip.AddrPort{}, nil
	}
	ep, e := netip.ParseAddrPort(s)
	if e != nil {
		ip, err := netip.ParseAddr(s)
		if err != nil {
			return netip.AddrPort{}, errors.New("укажите собственный IP, IP:порт или [IPv6]:порт")
		}
		ep = netip.AddrPortFrom(ip, 0)
	} else if ep.Port() == 0 {
		return netip.AddrPort{}, errors.New("нулевой UDP-порт недопустим")
	}
	ip := ep.Addr()
	own := slices.ContainsFunc(local, func(p netip.Prefix) bool { return ip == p.Addr() })
	if !directUnicast(ip, local) || ip.IsLoopback() || (ip.IsPrivate() && !own) || netip.MustParsePrefix("100.64.0.0/10").Contains(ip) {
		return netip.AddrPort{}, errors.New("укажите собственный внешний IP или адрес своего сетевого интерфейса")
	}
	return ep, nil
}

// Bind to the invitation role and reject a malformed candidate list. The
// bootstrap value is public. Peer authentication is performed after exchange.
func (w *wire) udpInvitation(side int, body string) string {
	return mac(w.c.Secret, "udp-invite/"+w.p.ID+"/"+strconv.Itoa(side)+"/"+body)
}

func (w *wire) udpRemote(invite string, local []netip.Prefix) (string, []netip.AddrPort, error) {
	bad := errors.New("неверное приглашение UDP, сеанс или ключ пары")
	if len(invite) > 640 {
		return "", nil, bad
	}
	body, sig, ok := strings.Cut(invite, "|")
	if !ok || !hmac.Equal([]byte(sig), []byte(w.udpInvitation(1-w.side, body))) {
		return "", nil, bad
	}
	nonce, addrs, ok := strings.Cut(body, ";")
	if !ok || len(nonce) != 24 {
		return "", nil, bad
	}
	parts := strings.Split(addrs, ",")
	if len(parts) > maxDirectUDP {
		return "", nil, bad
	}
	var remote []netip.AddrPort
	for _, s := range parts {
		ep, e := netip.ParseAddrPort(s)
		if e != nil || ep.Port() == 0 || !directUnicast(ep.Addr(), local) || slices.Contains(remote, ep) {
			return "", nil, bad
		}
		remote = append(remote, ep)
	}
	return sig, remote, nil
}

func directRead(ctx context.Context, s *net.UDPConn, events chan<- udpEvent) {
	var buf [maxFrame + 1]byte
	for ctx.Err() == nil {
		n, addr, err := s.ReadFromUDPAddrPort(buf[:])
		if err != nil {
			n = 0
		} else if n <= 0 || n > maxFrame {
			continue
		}
		ev := udpEvent{udpPath{s, addr}, slices.Clone(buf[:n]), err}
		select {
		case events <- ev:
		case <-ctx.Done():
			return
		}
		if err != nil {
			return
		}
	}
}

func (w *wire) directUDP(localExtra string, exchange func(string) (string, error)) error {
	if w.c.route != nil {
		return w.directUDPOn(localExtra, exchange, w.c.route.addresses)
	}
	return w.directUDPOn(localExtra, exchange, directLocalIPs())
}

func (w *wire) directUDPOn(localExtra string, exchange func(string) (string, error), local []netip.Prefix) error {
	if err := w.ctx.Err(); err != nil {
		return err
	}
	if (w.side != 0 && w.side != 1) || len(w.c.Secret) < 24 || w.p.ID == "" {
		return errors.New("не задан ключ или сеанс прямой связи")
	}
	extra, err := directExtra(localExtra, local)
	if err != nil {
		return err
	}
	sockets := make(map[bool]*net.UDPConn)
	ctx, cancel := context.WithCancel(w.ctx)
	opened := false
	defer func() {
		if !opened {
			cancel()
		}
	}()
	var advertised []string
	var bindErr error
	for _, is4 := range []bool{false, true} {
		family := "udp6"
		if is4 {
			family = "udp4"
		}
		manual := extra.IsValid() && extra.Addr().Is4() == is4
		if !manual && !slices.ContainsFunc(local, func(p netip.Prefix) bool { return p.Addr().Is4() == is4 }) {
			continue
		}
		port := 0
		if manual {
			port = int(extra.Port())
		}
		addr := &net.UDPAddr{Port: port}
		if w.c.route != nil && manual && w.c.route.owns(extra.Addr().AsSlice()) {
			addr.IP = extra.Addr().AsSlice()
		}
		conn, e := w.c.route.listenUDP(ctx, family, addr)
		if e != nil {
			if manual {
				return fmt.Errorf("привязка %s: %w", family, e)
			}
			bindErr = e
			continue
		}
		sockets[is4] = conn
		context.AfterFunc(ctx, func() { conn.Close() })
		if manual {
			advertised = append(advertised, netip.AddrPortFrom(extra.Addr(), conn.LocalAddr().(*net.UDPAddr).AddrPort().Port()).String())
		}
	}
	// Prefer public addresses over local-only routes. Keep both families when possible.
	for _, priv := range []bool{false, true} {
		for _, p := range local {
			ip := p.Addr()
			conn := sockets[ip.Is4()]
			if len(advertised) >= maxDirectUDP || conn == nil || ip.IsPrivate() != priv || !directUnicast(ip, local) {
				continue
			}
			if w.c.route != nil && !conn.LocalAddr().(*net.UDPAddr).IP.Equal(ip.AsSlice()) {
				continue
			}
			ep := netip.AddrPortFrom(ip, conn.LocalAddr().(*net.UDPAddr).AddrPort().Port()).String()
			if !slices.Contains(advertised, ep) {
				advertised = append(advertised, ep)
			}
		}
	}
	if len(advertised) == 0 {
		if bindErr != nil {
			return bindErr
		}
		return errors.New("нет доступных локальных IP для UDP")
	}
	body := unique(12) + ";" + strings.Join(advertised, ",")
	own := w.udpInvitation(w.side, body)
	answer, err := exchange(body + "|" + own)
	if err != nil {
		return err
	}
	if ctx.Err() != nil {
		return ctx.Err()
	}
	other, remote, err := w.udpRemote(answer, local)
	if err != nil {
		return err
	}
	var probes []udpPath
	// A signed candidate can be in another routed private LAN, including
	// when one client is in an emulator behind its own virtual router.
	for _, addr := range remote {
		if conn := sockets[addr.Addr().Is4()]; conn != nil {
			probes = append(probes, udpPath{conn, addr})
		}
	}
	if len(probes) == 0 {
		return errors.New("у пары нет общей версии IP для UDP")
	}
	w.note(fmt.Sprintf("Прямой UDP • своих адресов %d, доступных целей %d", len(advertised), len(probes)))
	if w.side == 1 {
		own, other = other, own
	}
	secret := w.c.Secret
	if d := w.c.direct; d != nil {
		// In the manual flow exchange has now derived a per-session key
		// bound to both cards, independent of the public bootstrap value.
		if d.key == "" {
			return errors.New("не согласован ключ для проверки пути UDP")
		}
		secret = d.key
	}
	key := mac(secret, "udp-path/"+own+"/"+other)
	// Fixed-size, mutually authenticated control messages. No arbitrary responses.
	tag := func(name string) []byte { return []byte("OU1." + mac(key, name)[:32]) }
	knock0, knock1 := tag("knock0"), tag("knock1")
	reply, choose, ready := tag("reply1"), tag("select0"), tag("ready1")
	knock := knock0
	budget := 15 * time.Second
	if w.side == 1 {
		knock = knock1
		budget = 3 * time.Minute
	}
	events := make(chan udpEvent, 16)
	for _, socket := range sockets {
		go directRead(ctx, socket, events)
	}
	started := time.Now()
	deadline := time.NewTimer(budget)
	defer deadline.Stop()
	tick := time.NewTimer(0)
	defer tick.Stop()
	var selected udpPath
	replies := 0
	live := len(sockets)
	for {
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-deadline.C:
			return errors.New("прямой UDP недоступен: проверьте маршрутизацию, адреса и ограничения NAT")
		case <-tick.C:
			for _, p := range probes {
				_ = p.send(knock)
			}
			d := 400 * time.Millisecond
			if w.side == 1 && time.Since(started) > 6*time.Second {
				d = 3 * time.Second
			}
			tick.Reset(d)
		case ev := <-events:
			if ev.err != nil {
				live--
				if live == 0 {
					return ev.err
				}
				continue
			}
			if len(ev.data) != len(knock) || !directUnicast(ev.address.Addr(), local) || ev.address.Port() == 0 || replies >= 512 {
				continue
			}
			// The leader chooses one endpoint so that IPv4/IPv6 races cannot leave
			// peers communicating on different paths. Repeated probes recover loss.
			if w.side == 0 {
				switch {
				case hmac.Equal(ev.data, knock1):
					replies++
					_ = ev.send(knock0)
				case hmac.Equal(ev.data, reply):
					if selected.socket == nil {
						selected = ev.udpPath
					}
					if selected == ev.udpPath {
						replies++
						_ = selected.send(choose)
					}
				case hmac.Equal(ev.data, ready) && ev.udpPath == selected:
					goto connected
				}
			} else {
				switch {
				case hmac.Equal(ev.data, knock0):
					replies++
					_ = ev.send(reply)
				case hmac.Equal(ev.data, choose):
					if ev.send(ready) != nil {
						continue
					}
					selected = ev.udpPath
					goto connected
				}
			}
		}
	}
connected:
	for _, s := range sockets {
		if s != selected.socket {
			s.Close()
		}
	}
	family := "IPv6"
	if selected.address.Addr().Is4() {
		family = "IPv4"
	}
	w.note("Прямой UDP • подтверждён путь " + family)
	w.write = selected.send
	opened = true
	established := time.Now()
	go func() {
		defer cancel()
		for {
			select {
			case <-ctx.Done():
				return
			case ev := <-events:
				if ev.socket != selected.socket {
					continue
				}
				if ev.err != nil {
					w.fail(ev.err)
					return
				}
				if ev.udpPath != selected {
					continue
				}
				if len(ev.data) == len(knock) && string(ev.data[:4]) == "OU1." {
					// Re-answer lost confirmations for the leader's bounded retry window.
					if w.side == 1 && replies < 512 && time.Since(established) < 15*time.Second {
						if hmac.Equal(ev.data, choose) {
							replies++
							_ = ev.send(ready)
						}
						if hmac.Equal(ev.data, knock0) {
							replies++
							_ = ev.send(reply)
						}
					}
					continue
				}
				w.receive(ev.data)
			}
		}
	}()
	return nil
}
