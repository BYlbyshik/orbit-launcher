package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"math/bits"
	"net"
	"net/netip"
	"os"
	"path/filepath"
	"strings"
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
)

var errDirectPreference = errors.New("Не удалось прочитать выбор сетевого адаптера. Сохраните его ещё раз в настройках сети Orbit.")

func loadDirectRoute(folder string) (*directRoute, error) {
	if folder == "" {
		return nil, nil
	}
	id, err := directAdapterID(folder)
	if err != nil || id == "" {
		return nil, err
	}
	// Indices may change after a reboot. Only the adapter GUID is persistent.
	const flags = windows.GAA_FLAG_INCLUDE_PREFIX | windows.GAA_FLAG_SKIP_ANYCAST |
		windows.GAA_FLAG_SKIP_MULTICAST | windows.GAA_FLAG_SKIP_DNS_SERVER
	size := uint32(15000)
	for tries := 0; tries < 3 && size > 0 && size <= 4<<20; tries++ {
		buf := make([]byte, size)
		first := (*windows.IpAdapterAddresses)(unsafe.Pointer(&buf[0]))
		err = windows.GetAdaptersAddresses(windows.AF_UNSPEC, flags, 0, first, &size)
		if err == windows.ERROR_BUFFER_OVERFLOW {
			continue
		}
		if err == nil && size != 0 {
			return findDirectAdapter(id, first)
		}
		break
	}
	return nil, errDirectRoute
}

func directAdapterID(folder string) (string, error) {
	f, err := os.Open(filepath.Join(folder, "direct-interface.json"))
	if os.IsNotExist(err) {
		return "", nil
	}
	if err != nil {
		return "", errDirectPreference
	}
	defer f.Close()
	b, err := io.ReadAll(io.LimitReader(f, 1025))
	if err != nil || len(b) > 1024 {
		return "", errDirectPreference
	}
	// Only an explicit empty string selects the default. Truncated, null,
	// duplicate or unknown settings must not silently revert to another path.
	d := json.NewDecoder(bytes.NewReader(bytes.TrimPrefix(b, []byte{0xef, 0xbb, 0xbf})))
	next := func() json.Token { token, _ := d.Token(); return token }
	if next() != json.Delim('{') || next() != "Id" {
		return "", errDirectPreference
	}
	id, ok := next().(string)
	if !ok || next() != json.Delim('}') {
		return "", errDirectPreference
	}
	if _, err := d.Token(); err != io.EOF {
		return "", errDirectPreference
	}
	if id != "" {
		if len(id) != 38 || id[0] != '{' || id[37] != '}' {
			return "", errDirectPreference
		}
		if _, err := windows.GUIDFromString(id); err != nil {
			return "", errDirectPreference
		}
	}
	return id, nil
}

func findDirectAdapter(id string, first *windows.IpAdapterAddresses) (*directRoute, error) {
	for a := first; a != nil; a = a.Next {
		if !strings.EqualFold(windows.BytePtrToString(a.AdapterName), id) {
			continue
		}
		name := windows.UTF16PtrToString(a.FriendlyName)
		if a.OperStatus != windows.IfOperStatusUp || a.IfType == windows.IF_TYPE_SOFTWARE_LOOPBACK ||
			name == "" || strings.HasPrefix(strings.ToLower(name), "orbit ") {
			break
		}
		r := &directRoute{name: name, ipv4: a.IfIndex, ipv6: a.Ipv6IfIndex}
		for u := a.FirstUnicastAddress; u != nil; u = u.Next {
			if u.DadState != windows.IpDadStatePreferred || u.Address.Sockaddr == nil {
				continue
			}
			ip, ok := netip.AddrFromSlice(u.Address.IP())
			if !ok || !ip.IsGlobalUnicast() || ip.Is4In6() || ip.Is4() && r.ipv4 == 0 || ip.Is6() && r.ipv6 == 0 {
				continue
			}
			if prefix := netip.PrefixFrom(ip, int(u.OnLinkPrefixLength)); prefix.IsValid() {
				r.addresses = append(r.addresses, prefix)
			}
		}
		if len(r.addresses) > 0 {
			return r, nil
		}
		break
	}
	return nil, errDirectRoute
}

func directSocketOption(family string, index uint32) (int, int, error) {
	// Winsock requires network byte order for IPv4, host order for IPv6.
	if index != 0 {
		switch family {
		case "udp4":
			return windows.IPPROTO_IP, int(bits.ReverseBytes32(index)), nil
		case "udp6":
			return windows.IPPROTO_IPV6, int(index), nil
		}
	}
	return 0, 0, errDirectRoute
}

func bindDirectUDP(ctx context.Context, family string, local *net.UDPAddr, index uint32) (*net.UDPConn, error) {
	level, value, err := directSocketOption(family, index)
	if err != nil {
		return nil, err
	}
	cfg := net.ListenConfig{Control: func(_, _ string, raw syscall.RawConn) error {
		const unicastIF = 31 // IP_UNICAST_IF and IPV6_UNICAST_IF in ws2ipdef.h
		var optErr error
		if err := raw.Control(func(fd uintptr) {
			optErr = windows.SetsockoptInt(windows.Handle(fd), level, unicastIF, value)
		}); err != nil {
			return err
		}
		return optErr
	}}
	conn, err := cfg.ListenPacket(ctx, family, local.String())
	if err != nil {
		return nil, errDirectRoute
	}
	return conn.(*net.UDPConn), nil
}
