//go:build !android

package main

import (
	"github.com/pion/turn/v4"
	"net"
)

// Emulator test fixture: listen and allocate strictly on loopback.
func loopICE(port, pass string) (*turn.Server, error) {
	u, e := net.ListenPacket("udp4", "127.0.0.1:"+port)
	if e != nil {
		return nil, e
	}
	key := turn.GenerateAuthKey("lab", "orbit", pass)
	s, e := turn.NewServer(turn.ServerConfig{Realm: "orbit",
		AuthHandler: func(name, realm string, _ net.Addr) ([]byte, bool) { return key, name == "lab" && realm == "orbit" },
		PacketConnConfigs: []turn.PacketConnConfig{{PacketConn: u,
			PermissionHandler:     func(_ net.Addr, dest net.IP) bool { return dest.IsLoopback() },
			RelayAddressGenerator: &turn.RelayAddressGeneratorStatic{RelayAddress: net.ParseIP("127.0.0.1"), Address: "127.0.0.1"}}}})
	if e != nil {
		u.Close()
	}
	return s, e
}
