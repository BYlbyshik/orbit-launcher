package main

import (
	"crypto/rand"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"net"
	"time"

	"github.com/pion/logging"
	"github.com/pion/turn/v4"
)

const (
	nativeMTU         = 1600
	nativePortBase    = 49152
	nativeAllocations = 16
	turnIdle          = 2 * time.Minute
)

// Owned by one engine loop, which seals each frame before encoding the next.
// The JSON header is constant for the entire verified pair. Base64 requires
// no JSON escaping, so append it directly instead of allocating two strings
// and marshalling an identical header for each video or audio datagram.
type nativeMediaFrame struct {
	buf    []byte
	header int
}

func (f *nativeMediaFrame) encode(from, id string, payload []byte) []byte {
	if f.buf == nil {
		header := pack(Packet{from, "native-udp1", id, ""})
		f.header = len(header) - 2 // closing quote and object brace
		f.buf = make([]byte, f.header, len(header)+base64.RawStdEncoding.EncodedLen(nativeMTU+4))
		copy(f.buf, header)
	}
	f.buf = base64.RawStdEncoding.AppendEncode(f.buf[:f.header], payload)
	f.buf = append(f.buf, '"', '}')
	return f.buf
}

// Every allocation is an in-memory endpoint on one verified Orbit pair.
// There is no forwarding socket, routing table or OS adapter. Addresses
// in 198.18.0.0/15 exist only in WebRTC's ICE candidates for this pair.
type nativeTURN struct{ Url, Username, Credential, LocalIP, PeerIP string }

type pairTURN struct {
	n          *nativePort
	config     nativeTURN
	self, peer net.IP
	server     *turn.Server
	// All allocation and idle timer changes are serialized by n.mu.
	sockets map[int]*virtualUDP
	idle    *time.Timer
}

type turnPacket struct {
	from *virtualUDP
	data []byte
}

type virtualUDP struct {
	r    *pairTURN
	port int
	rx   chan []byte
	done chan struct{}
}

func (n *nativePort) turn() (nativeTURN, error) {
	n.mu.Lock()
	defer n.mu.Unlock()
	if n.ctx.Err() != nil || n.binding == "" {
		return nativeTURN{}, net.ErrClosed
	}
	if n.relay != nil {
		n.relay.scheduleIdle()
		return n.relay.config, nil
	}
	// Do not hand out the binding itself or any credentials derived from it.
	raw, _ := hex.DecodeString(hash("native-ice/1/" + n.binding)[:6])
	addr := func(i int) net.IP { return net.IPv4(198, 18+raw[0]%2, raw[1], 1+2*(raw[2]%127)+byte(i)) }
	u, err := net.ListenPacket("udp4", "127.0.0.1:0")
	if err != nil {
		return nativeTURN{}, err
	}
	r := &pairTURN{n: n, self: addr(n.side), peer: addr(1 - n.side), sockets: map[int]*virtualUDP{}}
	r.config = nativeTURN{"turn:" + u.LocalAddr().String() + "?transport=udp", unique(16), unique(32), r.self.String(), r.peer.String()}
	const realm = "orbit"
	key := turn.GenerateAuthKey(r.config.Username, realm, r.config.Credential)
	local := func(src net.Addr) bool {
		a, ok := src.(*net.UDPAddr)
		return ok && a.IP.IsLoopback() && n.ctx.Err() == nil
	}
	logger := logging.NewDefaultLoggerFactory()
	logger.DefaultLogLevel = logging.LogLevelDisabled
	r.server, err = turn.NewServer(turn.ServerConfig{
		Realm: realm, LoggerFactory: logger, InboundMTU: nativeMTU + 256,
		AuthHandler: func(name, domain string, src net.Addr) ([]byte, bool) {
			return key, local(src) && name == r.config.Username && domain == realm
		},
		PacketConnConfigs: []turn.PacketConnConfig{{
			PacketConn:            u,
			PermissionHandler:     func(src net.Addr, dest net.IP) bool { return local(src) && r.peer.Equal(dest) },
			RelayAddressGenerator: r,
		}},
	})
	if err != nil {
		u.Close()
		return nativeTURN{}, err
	}
	n.relay = r
	r.scheduleIdle()
	return r.config, nil
}

// Shut down the local listener when all ICE allocations have been released.
// Keep it briefly to allow renegotiation and candidate gathering.
func (r *pairTURN) scheduleIdle() {
	if r.idle != nil {
		r.idle.Stop()
		r.idle = nil
	}
	if len(r.sockets) != 0 || r != r.n.relay {
		return
	}
	var timer *time.Timer
	timer = time.AfterFunc(turnIdle, func() {
		n := r.n
		n.mu.Lock()
		if n.relay != r || r.idle != timer || len(r.sockets) != 0 {
			n.mu.Unlock()
			return
		}
		n.relay = nil
		n.mu.Unlock()
		r.server.Close()
	})
	r.idle = timer
}

func (n *nativePort) stopRelay() {
	n.mu.Lock()
	r := n.relay
	if r != nil {
		n.relay = nil
		if r.idle != nil {
			r.idle.Stop()
		}
	}
	n.mu.Unlock()
	if r != nil {
		r.server.Close()
	}
}

func (r *pairTURN) Validate() error { return nil }
func (r *pairTURN) AllocateConn(string, int) (net.Conn, net.Addr, error) {
	return nil, nil, errors.ErrUnsupported
}

func (r *pairTURN) AllocatePacketConn(network string, requested int) (net.PacketConn, net.Addr, error) {
	n := r.n
	n.mu.Lock()
	defer n.mu.Unlock()
	if network != "udp4" || n.relay != r || n.ctx.Err() != nil || len(r.sockets) >= nativeAllocations {
		return nil, nil, net.ErrClosed
	}
	port := requested
	if port == 0 {
		var b [2]byte
		rand.Read(b[:])
		port = nativePortBase + int(binary.BigEndian.Uint16(b[:]))%(65536-nativePortBase)
		for r.sockets[port] != nil {
			port++
			if port > 65535 {
				port = nativePortBase
			}
		}
	}
	if port < nativePortBase || port > 65535 || r.sockets[port] != nil {
		return nil, nil, errors.ErrUnsupported
	}
	v := &virtualUDP{r, port, make(chan []byte, 32), make(chan struct{})}
	r.sockets[port] = v
	r.scheduleIdle()
	return v, v.LocalAddr(), nil
}

func (v *virtualUDP) LocalAddr() net.Addr              { return &net.UDPAddr{IP: v.r.self, Port: v.port} }
func (v *virtualUDP) SetDeadline(time.Time) error      { return errors.ErrUnsupported }
func (v *virtualUDP) SetReadDeadline(time.Time) error  { return errors.ErrUnsupported }
func (v *virtualUDP) SetWriteDeadline(time.Time) error { return errors.ErrUnsupported }
func (v *virtualUDP) Close() error {
	r := v.r
	r.n.mu.Lock()
	defer r.n.mu.Unlock()
	if r.sockets[v.port] == v {
		delete(r.sockets, v.port)
		close(v.done)
		r.scheduleIdle()
	}
	return nil
}

func (v *virtualUDP) ReadFrom(dst []byte) (int, net.Addr, error) {
	select {
	case <-v.done:
		return 0, nil, net.ErrClosed
	case <-v.r.n.ctx.Done():
		return 0, nil, net.ErrClosed
	case b := <-v.rx:
		return copy(dst, b[4:]), &net.UDPAddr{IP: v.r.peer, Port: int(binary.BigEndian.Uint16(b))}, nil
	}
}

func (v *virtualUDP) WriteTo(src []byte, dest net.Addr) (int, error) {
	a, ok := dest.(*net.UDPAddr)
	if !ok || !a.IP.Equal(v.r.peer) || a.Port < nativePortBase || a.Port > 65535 || len(src) == 0 || len(src) > nativeMTU {
		return 0, errors.ErrUnsupported
	}
	// Only two virtual ports travel over the pair. Neither end can specify
	// an IP, select another peer, or cause a new socket to be created.
	b := make([]byte, len(src)+4)
	binary.BigEndian.PutUint16(b, uint16(v.port))
	binary.BigEndian.PutUint16(b[2:], uint16(a.Port))
	copy(b[4:], src)
	select {
	case <-v.done:
		return 0, net.ErrClosed
	case <-v.r.n.ctx.Done():
		return 0, net.ErrClosed
	case v.r.n.packets <- turnPacket{v, b}:
	default: // UDP-style drop, never stall chat, calls or the engine reader.
	}
	return len(src), nil
}

func (q turnPacket) valid() bool {
	select {
	case <-q.from.done:
		return false
	case <-q.from.r.n.ctx.Done():
		return false
	default:
		return true
	}
}

func (n *nativePort) datagram(text string) {
	if len(text) < 7 || len(text) > base64.RawStdEncoding.EncodedLen(nativeMTU+4) {
		return
	}
	b, err := base64.RawStdEncoding.Strict().DecodeString(text)
	if err != nil || len(b) <= 4 || len(b) > nativeMTU+4 || binary.BigEndian.Uint16(b) < nativePortBase {
		return
	}
	dest := int(binary.BigEndian.Uint16(b[2:]))
	n.mu.Lock()
	defer n.mu.Unlock()
	if r := n.relay; r != nil {
		if v := r.sockets[dest]; v != nil {
			select {
			case v.rx <- b:
			default:
			}
		}
	}
}
