package main

import (
	"context"
	"crypto/sha256"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"io"
	"net/netip"
	"strings"
	"sync"
	"time"
)

// A point-to-point, session-only route. No default route, bridging, DNS or subnet sharing.
const ipMTU = 1280

type NetworkState struct {
	Session, LocalIP, PeerIP, Error                                                            string
	Supported, Local, Remote, Ready, Active, RemoteActive, Starting, LegacyAvailable, LegacyOK bool
	Rx, Tx                                                                                     uint64
}
type frameIP struct {
	owner *portIP
	body  string
	size  int
}
type portIP struct {
	ctx     context.Context
	cancel  context.CancelFunc
	dev     io.ReadWriteCloser
	inbound chan []byte
}
type ipLink struct {
	group                               *groupPipe
	mu                                  sync.Mutex
	ctx                                 context.Context
	online                              time.Time
	self, other                         netip.Addr
	local, remote                       string
	capable, remoteUp, trusted2, closed bool
	port                                *portIP
	commands                            chan string
	outbound                            chan frameIP
	tx, rx                              uint64
	issue                               string
}

func newLink(ctx context.Context, id string, side int) *ipLink {
	h := sha256.Sum256([]byte(id))
	addr := func(last int) netip.Addr { return netip.AddrFrom4([4]byte{10, 214, 1 + h[0]%254, byte(last)}) }
	return &ipLink{ctx: ctx, self: addr(1 + side), other: addr(2 - side), commands: make(chan string, 16), outbound: make(chan frameIP, 32)}
}
func (l *ipLink) trusted(ext *extensionPort) bool {
	l.mu.Lock()
	defer l.mu.Unlock()
	return ext.ready() || (!ext.Capable && l.trusted2)
}
func (l *ipLink) ready() bool {
	return !l.closed && l.ctx.Err() == nil && l.capable && l.local != "" && l.remote != ""
}
func (l *ipLink) active() bool { return l.port != nil && l.port.dev != nil }
func (l *ipLink) legacy(e *Engine) bool {
	return e.direct != nil && !e.direct.compact && !e.ext.Capable && time.Since(l.online) >= 3*time.Second
}
func (e *Engine) networkState() NetworkState {
	e.mu.Lock()
	defer e.mu.Unlock()
	l := e.lan
	if l == nil || e.ext == nil || !e.view.Online {
		return NetworkState{}
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	return NetworkState{Session: e.ext.Session, LocalIP: l.self.String(), PeerIP: l.other.String(),
		Supported: l.capable, Local: l.local != "", Remote: l.remote != "", Ready: l.ready() && e.ext.ready() && !e.view.Paused,
		Active: l.active(), Starting: l.port != nil && !l.active(), RemoteActive: l.remoteUp, Tx: l.tx, Rx: l.rx, Error: l.issue,
		LegacyAvailable: l.legacy(e), LegacyOK: l.trusted2 && !e.ext.Capable}
}

type deviceFactory func(context.Context, string, string) (io.ReadWriteCloser, error)

func (e *Engine) networkCommand(session, cmd string, open deviceFactory) bool {
	e.mu.Lock()
	defer e.mu.Unlock()
	l := e.lan
	if l == nil || e.ext == nil || !e.view.Online || e.ext.Session != session {
		return false
	}
	l.mu.Lock()
	defer l.mu.Unlock()
	if cmd == "stop" {
		l.reset(true)
		return true
	}
	if l.closed || l.ctx.Err() != nil || e.view.Paused {
		return false
	}
	if cmd == "trust2" && l.legacy(e) {
		l.trusted2 = true
		return true
	}
	if !e.ext.ready() || !l.capable {
		return false
	}
	switch cmd {
	case "request":
		if l.local != "" {
			return true
		}
		token := unique(12)
		// Always leave capacity for a withdrawal and activation.
		if len(l.commands) >= cap(l.commands)-2 {
			return false
		}
		l.local = token
		l.issue = ""
		l.commands <- "ask:" + token
		return true
	case "start":
		if !l.ready() || l.port != nil || open == nil {
			return false
		}
		ctx, cancel := context.WithCancel(l.ctx)
		p := &portIP{ctx: ctx, cancel: cancel, inbound: make(chan []byte, 32)}
		l.port = p
		l.issue = ""
		go l.attach(p, open)
		return true
	}
	return false
}
func (l *ipLink) reset(notify bool) {
	if l.group != nil {
		l.group.stop()
		l.group = nil
	}
	if notify && (l.local != "" || l.remote != "") {
		select {
		case l.commands <- "off":
		default:
		}
	}
	l.local, l.remote = "", ""
	l.remoteUp = false
	if p := l.port; p != nil {
		l.port = nil
		p.cancel()
		if p.dev != nil {
			go p.dev.Close()
		}
	}
}
func (l *ipLink) withdraw() { l.mu.Lock(); defer l.mu.Unlock(); l.reset(true) }
func (l *ipLink) close()    { l.mu.Lock(); defer l.mu.Unlock(); l.closed = true; l.reset(false) }
func (l *ipLink) failed(p *portIP) {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.port == p {
		l.issue = "Не удалось подключить сетевой адаптер. Проверьте разрешение системы."
		l.reset(true)
	}
}
func (l *ipLink) attach(p *portIP, open deviceFactory) {
	dev, err := open(p.ctx, l.self.String(), l.other.String())
	if err != nil || dev == nil {
		l.failed(p)
		return
	}
	l.mu.Lock()
	if l.port != p || !l.ready() {
		l.mu.Unlock()
		dev.Close()
		return
	}
	p.dev = dev
	tag := l.local + ":" + l.remote
	l.commands <- "up:" + tag
	l.mu.Unlock()
	go func() {
		for {
			select {
			case <-p.ctx.Done():
				return
			case buf := <-p.inbound:
				if p.ctx.Err() != nil {
					return
				}
				if n, err := dev.Write(buf); err != nil || n != len(buf) {
					l.failed(p)
					return
				}
				l.mu.Lock()
				l.rx += uint64(len(buf))
				l.mu.Unlock()
			}
		}
	}()
	buf := make([]byte, ipMTU+1)
	for p.ctx.Err() == nil {
		n, err := dev.Read(buf)
		if err != nil {
			l.failed(p)
			return
		}
		if n < 20 || n > ipMTU || !allowIPv4(buf[:n], l.self, l.other) {
			continue
		}
		l.mu.Lock()
		if l.port == p && l.remoteUp {
			msg := frameIP{p, "ip:" + tag + ":" + base64.RawStdEncoding.EncodeToString(buf[:n]), n}
			select {
			case l.outbound <- msg:
			default:
			}
		}
		l.mu.Unlock()
	}
}
func (l *ipLink) valid(f frameIP) bool {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.group != nil {
		return f.owner != nil && f.owner == l.group.lease && l.group.ctx.Err() == nil
	}
	if l.port != f.owner || !l.ready() || !l.remoteUp {
		return false
	}
	l.tx += uint64(f.size)
	return true
}
func (l *ipLink) receive(s string, verified bool) {
	l.mu.Lock()
	defer l.mu.Unlock()
	if l.closed || l.ctx.Err() != nil {
		return
	}
	if s == "cap" {
		l.capable = true
		return
	}
	if !l.capable || !verified {
		return
	}
	if l.group != nil {
		l.group.receive(s)
		return
	}
	if s == "off" {
		l.reset(false)
		return
	}
	if strings.HasPrefix(s, "ask:") && len(s) == 28 && l.remote == "" {
		if _, err := hex.DecodeString(s[4:]); err == nil {
			l.remote = s[4:]
		}
		return
	}
	if !l.ready() {
		return
	}
	tag := l.remote + ":" + l.local
	if s == "up:"+tag {
		l.remoteUp = true
		return
	}
	if !l.active() || !l.remoteUp {
		return
	}
	raw, ok := strings.CutPrefix(s, "ip:"+tag+":")
	if !ok || len(raw) > base64.RawStdEncoding.EncodedLen(ipMTU) {
		return
	}
	data, err := base64.RawStdEncoding.DecodeString(raw)
	if err == nil && allowIPv4(data, l.other, l.self) {
		select {
		case l.port.inbound <- data:
		default:
		}
	}
}
func allowIPv4(b []byte, src, dst netip.Addr) bool {
	// No source routing options, IP fragments, relay protocols or extra bytes.
	if len(b) < 20 || len(b) > ipMTU || b[0] != 0x45 || int(binary.BigEndian.Uint16(b[2:4])) != len(b) || b[8] == 0 || binary.BigEndian.Uint16(b[6:8])&0xbfff != 0 {
		return false
	}
	if b[9] != 1 && b[9] != 6 && b[9] != 17 {
		return false
	}
	return netip.AddrFrom4([4]byte(b[12:16])) == src && netip.AddrFrom4([4]byte(b[16:20])) == dst
}
