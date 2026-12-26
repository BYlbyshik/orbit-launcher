package main

import (
	"bufio"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"math/big"
	"net"
	"net/http"
	"slices"
	"strings"
	"sync"
	"time"

	"github.com/coder/websocket"
	"github.com/quic-go/quic-go"
	"github.com/quic-go/quic-go/http3"
)

type round struct {
	Plan
	created time.Time
	key     [2]string
	ctx     context.Context
	cancel  context.CancelFunc
	q       [2]chan []byte
	mu      sync.Mutex
	addr    [2]*net.UDPAddr
	sdp     [2][]byte
}
type relay struct {
	hop     string
	secret  string
	mu      sync.Mutex
	active  *round
	changed chan struct{}
	closers []io.Closer
}

func (s *relay) Close() {
	s.mu.Lock()
	if s.active != nil {
		s.active.cancel()
	}
	s.mu.Unlock()
	for _, c := range s.closers {
		c.Close()
	}
}
func (s *relay) lookup(token string) (*round, int) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if p := s.active; p != nil && p.ctx.Err() == nil {
		for i, key := range p.key {
			if key == token {
				return p, i
			}
		}
	}
	return nil, -1
}
func (s *relay) serve(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Cache-Control", "no-store")
	reject := func(code int) { http.Error(w, http.StatusText(code), code) }
	tk := strings.TrimPrefix(r.Header.Get("Authorization"), "Bearer ")
	route := r.URL.Path
	if route == "/retire" && r.Method == "POST" && tk == mac(s.secret, "control") {
		id, err := io.ReadAll(http.MaxBytesReader(w, r.Body, 24))
		if err != nil {
			reject(400)
			return
		}
		s.mu.Lock()
		if s.active != nil && string(id) == s.active.ID {
			s.active.cancel()
			s.active = nil
			close(s.changed)
			s.changed = make(chan struct{})
		}
		s.mu.Unlock()
		return
	}
	if route == "/plan" && tk == mac(s.secret, "control") {
		if r.Method == "POST" {
			var plan Plan
			if json.NewDecoder(io.LimitReader(r.Body, 1024)).Decode(&plan) != nil || len(plan.ID) != 24 || plan.Count < 0 || plan.Count > 100 || !slices.Contains(modes(Config{Stun: "s", Turn: "t", User: "u", Password: "p"}), plan.Mode) {
				reject(400)
				return
			}
			p := &round{Plan: plan, created: time.Now()}
			p.ctx, p.cancel = context.WithCancel(context.Background())
			for i := range p.key {
				p.key[i] = routeKey(s.secret, plan, i)
				p.q[i] = make(chan []byte, 128)
			}
			s.mu.Lock()
			if s.active != nil {
				s.active.cancel()
			}
			s.active = p
			close(s.changed)
			s.changed = make(chan struct{})
			s.mu.Unlock()
			return
		}
		s.mu.Lock()
		p, changed := s.active, s.changed
		s.mu.Unlock()
		if p == nil || time.Since(p.created) > 20*time.Second || p.ID == r.URL.Query().Get("seen") {
			select {
			case <-r.Context().Done():
				return
			case <-time.After(4 * time.Second):
				return
			case <-changed:
			}
			s.mu.Lock()
			p = s.active
			s.mu.Unlock()
		}
		if p != nil && time.Since(p.created) <= 20*time.Second {
			w.Write(pack(p.Plan))
		}
		return
	}
	p, i := s.lookup(tk)
	if p == nil {
		reject(403)
		return
	}
	switch route {
	case "/hop":
		if p.Mode != "circuit" {
			reject(409)
			return
		}
		w.Write([]byte(s.hop))
	case "/signal":
		if r.Method == "POST" {
			b, e := io.ReadAll(http.MaxBytesReader(w, r.Body, 64000))
			if e != nil {
				reject(400)
				return
			}
			p.mu.Lock()
			p.sdp[i] = b
			p.mu.Unlock()
		} else {
			p.mu.Lock()
			b := p.sdp[1-i]
			p.mu.Unlock()
			w.Write(b)
		}
	case "/peer":
		p.mu.Lock()
		a := p.addr[1-i]
		p.mu.Unlock()
		if a != nil {
			w.Write([]byte(a.String()))
		}
	case "/ws":
		if p.Mode != "wss" {
			reject(409)
			return
		}
		ws, e := websocket.Accept(w, r, nil)
		if e != nil {
			return
		}
		defer ws.CloseNow()
		ws.SetReadLimit(maxFrame)
		pump(p, i, func() ([]byte, error) { _, b, e := ws.Read(p.ctx); return b, e }, func(b []byte) error { return ws.Write(p.ctx, websocket.MessageBinary, b) }, func() { ws.CloseNow() })
	case "/frames":
		if map[string]int{"https": 1, "h2": 2, "h3": 3}[p.Mode] != r.ProtoMajor {
			reject(409)
			return
		}
		if r.Method == "POST" {
			b, e := io.ReadAll(http.MaxBytesReader(w, r.Body, maxFrame))
			if e != nil {
				reject(400)
				return
			}
			if !p.enqueue(i, b) {
				reject(503)
			}
		} else {
			select {
			case <-r.Context().Done():
			case <-p.ctx.Done():
			case <-time.After(3 * time.Second):
			case b := <-p.q[i]:
				w.Write(b)
			}
		}
	default:
		reject(404)
	}
}
func (p *round) enqueue(i int, b []byte) bool {
	select {
	case p.q[1-i] <- b:
		return true
	default:
		return false
	}
}
func pump(p *round, i int, read func() ([]byte, error), write func([]byte) error, stop func()) {
	ctx, cancel := context.WithCancel(p.ctx)
	defer cancel()
	go func() {
		defer stop()
		for {
			select {
			case <-ctx.Done():
				return
			case b := <-p.q[i]:
				if write(b) != nil {
					return
				}
			}
		}
	}()
	for {
		b, e := read()
		if e != nil || !p.enqueue(i, b) {
			return
		}
	}
}

type stream interface {
	io.ReadWriteCloser
	SetDeadline(time.Time) error
}

func sendLine(c io.Writer, b []byte) error {
	_, e := fmt.Fprintln(c, base64.RawStdEncoding.EncodeToString(b))
	return e
}
func readLine(s *bufio.Scanner) ([]byte, error) {
	if !s.Scan() {
		return nil, io.EOF
	}
	return base64.RawStdEncoding.DecodeString(s.Text())
}
func (s *relay) stream(c stream, mode string) {
	defer c.Close()
	c.SetDeadline(time.Now().Add(6 * time.Second))
	scan := bufio.NewScanner(c)
	scan.Buffer(make([]byte, 1024), maxFrame)
	if !scan.Scan() {
		return
	}
	p, i := s.lookup(scan.Text())
	if p == nil || p.Mode != mode {
		return
	}
	c.SetDeadline(time.Time{})
	pump(p, i, func() ([]byte, error) { return readLine(scan) }, func(b []byte) error { return sendLine(c, b) }, func() { c.Close() })
}
func (s *relay) packets(u *net.UDPConn) {
	b := make([]byte, maxFrame)
	for {
		n, a, e := u.ReadFromUDP(b)
		if e != nil {
			return
		}
		if n < 64 {
			continue
		}
		p, i := s.lookup(string(b[:64]))
		if p == nil || (p.Mode != "udp" && p.Mode != "punch") {
			continue
		}
		p.mu.Lock()
		p.addr[i] = a
		peer := p.addr[1-i]
		p.mu.Unlock()
		if peer != nil && n > 64 && p.Mode == "udp" {
			u.WriteToUDP(b[64:n], peer)
		}
	}
}
func (s *relay) acceptQUIC(l *quic.Listener) {
	for {
		conn, e := l.Accept(context.Background())
		if e != nil {
			return
		}
		go func() {
			defer conn.CloseWithError(0, "")
			ctx, cancel := context.WithTimeout(context.Background(), 7*time.Second)
			defer cancel()
			st, e := conn.AcceptStream(ctx)
			if e == nil {
				s.stream(st, "quic")
			}
		}()
	}
}
func labCert(host string) (tls.Certificate, error) {
	k, e := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if e != nil {
		return tls.Certificate{}, e
	}
	t := &x509.Certificate{SerialNumber: big.NewInt(time.Now().UnixNano()), NotBefore: time.Now().Add(-time.Hour), NotAfter: time.Now().Add(24 * time.Hour), KeyUsage: x509.KeyUsageDigitalSignature, ExtKeyUsage: []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth}, IPAddresses: []net.IP{net.ParseIP("127.0.0.1")}, DNSNames: []string{"localhost"}}
	if ip := net.ParseIP(host); ip != nil {
		t.IPAddresses = append(t.IPAddresses, ip)
	} else if host != "" {
		t.DNSNames = append(t.DNSNames, host)
	}
	d, e := x509.CreateCertificate(rand.Reader, t, t, &k.PublicKey, k)
	return tls.Certificate{Certificate: [][]byte{d}, PrivateKey: k}, e
}
func startRelay(c Config, cert tls.Certificate, webOnly bool) (*relay, error) {
	if len(c.Secret) < 24 {
		return nil, errors.New("слишком короткий ключ")
	}
	s := &relay{secret: c.Secret, changed: make(chan struct{})}
	failed := func(e error) (*relay, error) { s.Close(); return nil, e }
	tlsCfg := &tls.Config{Certificates: []tls.Certificate{cert}, MinVersion: tls.VersionTLS13}
	web := &http.Server{TLSConfig: tlsCfg.Clone(), Handler: http.HandlerFunc(s.serve), ReadHeaderTimeout: 6 * time.Second, ReadTimeout: 12 * time.Second, IdleTimeout: 30 * time.Second, MaxHeaderBytes: 16384}
	l, e := net.Listen("tcp", c.address(0))
	if e != nil {
		return failed(e)
	}
	s.closers = append(s.closers, web, l)
	if webOnly {
		go web.ServeTLS(l, "", "")
		return s, nil
	}
	if e = s.startHop(c); e != nil {
		return failed(e)
	}
	go web.ServeTLS(l, "", "")
	u, e := net.ListenPacket("udp", c.address(0))
	if e != nil {
		return failed(e)
	}
	h3 := &http3.Server{TLSConfig: tlsCfg.Clone(), Handler: http.HandlerFunc(s.serve)}
	s.closers = append(s.closers, h3, u)
	go h3.Serve(u)
	t, e := net.Listen("tcp", c.address(1))
	if e != nil {
		return failed(e)
	}
	s.closers = append(s.closers, t)
	go func() {
		for {
			conn, e := t.Accept()
			if e != nil {
				return
			}
			go s.stream(conn, "tcp")
		}
	}()
	pkt, e := net.ListenPacket("udp", c.address(1))
	if e != nil {
		return failed(e)
	}
	s.closers = append(s.closers, pkt)
	go s.packets(pkt.(*net.UDPConn))
	qt := tlsCfg.Clone()
	qt.NextProtos = []string{"orbit-lab/1"}
	q, e := quic.ListenAddr(c.address(2), qt, nil)
	if e != nil {
		return failed(e)
	}
	s.closers = append(s.closers, q)
	go s.acceptQUIC(q)
	return s, nil
}
