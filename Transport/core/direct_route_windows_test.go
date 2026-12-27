package main

import (
	"context"
	"encoding/json"
	"net"
	"net/netip"
	"os"
	"path/filepath"
	"strings"
	"syscall"
	"testing"
	"unsafe"

	"github.com/pion/webrtc/v4"
	"golang.org/x/sys/windows"
)

const routeFixtureID = "{3CED9F01-2AC0-4444-B00F-8A157FEE8F01}"

// Verify the actual Winsock option on local-only sockets, without sending
// packets or changing the machine's route table or VPN configuration.
func TestDirectRouteWindowsSocket(t *testing.T) {
	nics, err := net.Interfaces()
	if err != nil {
		t.Fatal(err)
	}
	for _, nic := range nics {
		if nic.Flags&net.FlagLoopback == 0 || nic.Flags&net.FlagUp == 0 {
			continue
		}
		addrs, err := nic.Addrs()
		if err != nil {
			t.Fatal(err)
		}
		tested := 0
		for _, addr := range addrs {
			ip, ok := addr.(*net.IPNet)
			if !ok || !ip.IP.IsLoopback() {
				continue
			}
			family := "udp4"
			if ip.IP.To4() == nil {
				family = "udp6"
			}
			index := uint32(nic.Index)
			c, err := bindDirectUDP(context.Background(), family, &net.UDPAddr{IP: ip.IP}, index)
			if err != nil {
				t.Fatal(family, err)
			}
			defer c.Close()
			raw, err := c.SyscallConn()
			if err != nil {
				t.Fatal(err)
			}
			level, _, _ := directSocketOption(family, index)
			var actual int
			var readErr error
			if err = raw.Control(func(fd uintptr) {
				actual, readErr = windows.GetsockoptInt(windows.Handle(fd), level, 31)
			}); err != nil || readErr != nil || actual != nic.Index || !c.LocalAddr().(*net.UDPAddr).IP.Equal(ip.IP) {
				// Windows returns the interface index in host order when queried.
				t.Fatalf("unexpected %s socket interface: raw=%v read=%v got=%d want=%d", family, err, readErr, actual, index)
			}
			tested++
		}
		if tested > 0 {
			return
		}
	}
	t.Skip("no loopback adapter available")
}

func TestDirectRoutePreference(t *testing.T) {
	dir := t.TempDir()
	put := func(text string) {
		t.Helper()
		if err := os.WriteFile(filepath.Join(dir, "direct-interface.json"), []byte(text), 0600); err != nil {
			t.Fatal(err)
		}
	}
	if r, err := loadDirectRoute(dir); err != nil || r != nil {
		t.Fatal("absent preference should preserve the existing network path")
	}
	put(`{"Id":""}`)
	if r, err := loadDirectRoute(dir); err != nil || r != nil {
		t.Fatal("explicit system route not accepted")
	}
	put("\ufeff" + `{"Id":"` + routeFixtureID + `"}`)
	if id, err := directAdapterID(dir); err != nil || id != routeFixtureID {
		t.Fatal("failed to read the stable local adapter ID")
	}
	for _, invalid := range []string{"", "{}", "null", `{"Id":null}`, `{"Id":"Wi-Fi"}`, `{"Id":"{bad}"}`,
		`{"Id":"invalid","Id":""}`, `{"Id":""}{}`, `{"Id":"","Address":""}`, strings.Repeat(" ", 1025)} {
		put(invalid)
		if r, err := loadDirectRoute(dir); err != errDirectPreference || r != nil {
			t.Fatal("malformed preference must not select a default route")
		}
	}
	g := &groupService{folder: dir}
	for _, action := range []string{"offer", "answer"} {
		if g.startPeer(groupRequest{Action: action}) || g.pending != nil || g.issue != errDirectPreference.Error() {
			t.Fatalf("%s began with an invalid interface selection", action)
		}
	}
}

func fixtureDirectAddress(ip string) *windows.IpAdapterUnicastAddress {
	u := &windows.IpAdapterUnicastAddress{DadState: windows.IpDadStatePreferred}
	u.Address.Sockaddr = new(syscall.RawSockaddrAny)
	addr := netip.MustParseAddr(ip)
	if addr.Is4() {
		sa := (*windows.RawSockaddrInet4)(unsafe.Pointer(u.Address.Sockaddr))
		sa.Family, sa.Addr = windows.AF_INET, addr.As4()
		u.Address.SockaddrLength = int32(unsafe.Sizeof(*sa))
		u.OnLinkPrefixLength = 24
	} else {
		sa := (*windows.RawSockaddrInet6)(unsafe.Pointer(u.Address.Sockaddr))
		sa.Family, sa.Addr = windows.AF_INET6, addr.As16()
		u.Address.SockaddrLength = int32(unsafe.Sizeof(*sa))
		u.OnLinkPrefixLength = 64
	}
	return u
}

func TestDirectRouteAdapterAndCandidates(t *testing.T) {
	id, _ := windows.BytePtrFromString(strings.ToLower(routeFixtureID))
	name, _ := windows.UTF16PtrFromString("Fixture Wi-Fi")
	u := fixtureDirectAddress("192.0.2.18")
	u.Next = fixtureDirectAddress("2001:db8::8")
	u.Next.Next = fixtureDirectAddress("fe80::a")
	u.Next.Next.Next = fixtureDirectAddress("192.0.2.29")
	u.Next.Next.Next.DadState = windows.IpDadStateTentative
	a := &windows.IpAdapterAddresses{AdapterName: id, FriendlyName: name, IfIndex: 37, Ipv6IfIndex: 91,
		OperStatus: windows.IfOperStatusUp, FirstUnicastAddress: u}
	wrong := *a
	wrong.AdapterName, _ = windows.BytePtrFromString("{11111111-2222-3333-4444-555555555555}")
	wrong.FirstUnicastAddress = fixtureDirectAddress("198.51.100.40")
	if _, err := findDirectAdapter(routeFixtureID, &wrong); err != errDirectRoute {
		t.Fatal("matched an adapter by name instead of id")
	}
	wrong.Next = a
	r, err := findDirectAdapter(routeFixtureID, &wrong)
	if err != nil || len(r.addresses) != 2 || !r.owns(net.ParseIP("192.0.2.18")) ||
		!r.owns(net.ParseIP("2001:db8::8")) || r.owns(net.ParseIP("198.51.100.40")) {
		t.Fatal("unexpected candidate set")
	}
	for _, change := range []func(*windows.IpAdapterAddresses){
		func(v *windows.IpAdapterAddresses) { v.OperStatus = windows.IfOperStatusDown },
		func(v *windows.IpAdapterAddresses) { v.IfType = windows.IF_TYPE_SOFTWARE_LOOPBACK },
		func(v *windows.IpAdapterAddresses) { v.FriendlyName, _ = windows.UTF16PtrFromString("Orbit 123") },
		func(v *windows.IpAdapterAddresses) { v.IfIndex, v.Ipv6IfIndex = 0, 0 },
		func(v *windows.IpAdapterAddresses) { v.FirstUnicastAddress = nil },
	} {
		invalid := *a
		change(&invalid)
		if _, err := findDirectAdapter(routeFixtureID, &invalid); err != errDirectRoute {
			t.Fatal("unusable adapter should have been rejected")
		}
	}
	var se webrtc.SettingEngine
	d := &discoveryNet{}
	r.configureICE(context.Background(), &se, d)
	nics, err := d.Interfaces()
	if err != nil || len(nics) != 1 || nics[0].Name != r.name {
		t.Fatal("ICE discovery must enumerate the selected adapter alone")
	}
	if addrs, err := nics[0].Addrs(); err != nil || len(addrs) != 2 {
		t.Fatal("ICE must not advertise tentative or link-local addresses")
	}
	if _, err := d.ListenUDP("udp", &net.UDPAddr{IP: net.ParseIP("198.51.100.40")}); err != errDirectRoute {
		t.Fatal("attempt to bind a foreign candidate")
	}
	if b, err := json.Marshal(Config{route: r}); err != nil || strings.Contains(string(b), "route") ||
		strings.Contains(string(b), r.name) {
		t.Fatal("local interface metadata must stay local")
	}
}

func TestDirectRouteSocketSelection(t *testing.T) {
	r := &directRoute{ipv4: 37, ipv6: 91, addresses: []netip.Prefix{
		netip.MustParsePrefix("192.0.2.18/24"), netip.MustParsePrefix("192.0.2.19/24"), netip.MustParsePrefix("2001:db8::8/64"),
	}}
	for _, tc := range []struct {
		network, source, family, ip string
		index                       uint32
		level, value                int
	}{
		{"udp4", "", "udp4", "192.0.2.18", 37, windows.IPPROTO_IP, 0x25000000},
		{"udp6", "::", "udp6", "2001:db8::8", 91, windows.IPPROTO_IPV6, 91},
		{"udp", "192.0.2.19", "udp4", "192.0.2.19", 37, windows.IPPROTO_IP, 0x25000000},
		{"udp", "2001:db8::8", "udp6", "2001:db8::8", 91, windows.IPPROTO_IPV6, 91},
	} {
		family, addr, index, err := r.localUDP(tc.network, &net.UDPAddr{IP: net.ParseIP(tc.source), Port: 4040})
		if err != nil || family != tc.family || addr.IP.String() != tc.ip || addr.Port != 4040 || index != tc.index {
			t.Fatal("wrong source address for ICE or STUN")
		}
		if level, value, err := directSocketOption(family, index); err != nil || level != tc.level || value != tc.value {
			t.Fatal("wrong Winsock interface index or byte order")
		}
	}
	r.ipv6 = 0
	for _, family := range []string{"udp6", "udp", "tcp"} {
		if _, _, _, err := r.localUDP(family, nil); err != errDirectRoute {
			t.Fatal("missing or ambiguous network family fell back to the OS")
		}
	}
}
