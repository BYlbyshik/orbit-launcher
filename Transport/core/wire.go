package main

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net"
	"net/http"
	"strings"
	"sync"
	"time"

	"github.com/coder/websocket"
	"github.com/pion/webrtc/v4"
	"github.com/quic-go/quic-go"
	"github.com/quic-go/quic-go/http3"
)

type wire struct {
	diagnostics *nativeDiagnostics
buffered func() uint64
	iceReport func(directICEStats)
	exchange  func(string) (string, error)
	ctx       context.Context
	c         Config
	p         Plan
	side      int
	key       string
	note      func(string)
	incoming  chan []byte
	broken    chan error
	write     func([]byte) error
}

func (w *wire) fail(e error) {
	if e != nil {
		select {
		case w.broken <- e:
		default:
		}
	}
}
func (w *wire) receive(b []byte) {
	select {
	case w.incoming <- b:
	case <-w.ctx.Done():
	}
}
func (w *wire) reader(read func() ([]byte, error)) {
	go func() {
		for w.ctx.Err() == nil {
			b, e := read()
			if e != nil {
				w.fail(e)
				return
			}
			if len(b) > 0 {
				w.receive(b)
			}
		}
	}()
}
func (w *wire) open() error {
	ctx, c, mode, key := w.ctx, w.c, w.p.Mode, w.key
	if ctx.Err() != nil {
		return ctx.Err()
	}
	switch mode {
	case "circuit":
		return w.circuit()
	case "https", "h2", "h3":
		ver := map[string]int{"https": 1, "h2": 2, "h3": 3}[mode]
		h := c.httpClient(ver == 2)
		if ver == 3 {
			t := &http3.Transport{TLSClientConfig: c.secure()}
			h.Transport = t
			context.AfterFunc(ctx, func() { t.Close() })
		}
		context.AfterFunc(ctx, h.CloseIdleConnections)
		w.reader(func() ([]byte, error) { return c.call(ctx, h, "/frames", key, nil, ver) })
		w.write = func(b []byte) error { _, e := c.call(ctx, h, "/frames", key, b, ver); return e }
	case "wss":
		h := c.httpClient(false)
		ws, _, e := websocket.Dial(ctx, "wss://"+c.address(0)+"/ws", &websocket.DialOptions{HTTPClient: h, HTTPHeader: http.Header{"Authorization": {"Bearer " + key}}})
		if e != nil {
			return e
		}
		ws.SetReadLimit(maxFrame)
		context.AfterFunc(ctx, func() { ws.CloseNow(); h.CloseIdleConnections() })
		w.reader(func() ([]byte, error) { _, b, e := ws.Read(ctx); return b, e })
		w.write = func(b []byte) error { return ws.Write(ctx, websocket.MessageBinary, b) }
	case "tcp", "quic":
		var st stream
		if mode == "tcp" {
			a, e := (&net.Dialer{}).DialContext(ctx, "tcp", c.address(1))
			if e != nil {
				return e
			}
			st = a
			context.AfterFunc(ctx, func() { a.Close() })
		} else {
			t := c.secure()
			t.NextProtos = []string{"orbit-lab/1"}
			q, e := quic.DialAddr(ctx, c.address(2), t, nil)
			if e != nil {
				return e
			}
			context.AfterFunc(ctx, func() { q.CloseWithError(0, "") })
			st, e = q.OpenStreamSync(ctx)
			if e != nil {
				return e
			}
		}
		if _, e := fmt.Fprintln(st, key); e != nil {
			return e
		}
		s := bufio.NewScanner(st)
		s.Buffer(make([]byte, 1024), maxFrame)
		w.reader(func() ([]byte, error) { return readLine(s) })
		w.write = func(b []byte) error { return sendLine(st, b) }
	case "udp", "punch":
		dest, e := net.ResolveUDPAddr("udp", c.address(1))
		if e != nil {
			return e
		}
		u, e := net.ListenUDP("udp", nil)
		if e != nil {
			return e
		}
		context.AfterFunc(ctx, func() { u.Close() })
		if mode == "punch" {
			h := c.httpClient(false)
			defer h.CloseIdleConnections()
			for {
				if _, e = u.WriteToUDP([]byte(key), dest); e != nil {
					return e
				}
				reply, e := c.call(ctx, h, "/peer", key, nil, 1)
				if e != nil {
					return e
				}
				if len(reply) > 0 {
					dest, e = net.ResolveUDPAddr("udp", string(reply))
					if e != nil {
						return e
					}
					break
				}
				if !delay(ctx, 100*time.Millisecond) {
					return ctx.Err()
				}
			}
			w.note("Получен наблюдаемый UDP-адрес. Проверяем прямой канал")
		}
		w.reader(func() ([]byte, error) {
			b := make([]byte, maxFrame)
			for {
				n, a, e := u.ReadFromUDP(b)
				if e != nil {
					return nil, e
				}
				if a.IP.Equal(dest.IP) && a.Port == dest.Port {
					return b[:n], nil
				}
			}
		})
		w.write = func(b []byte) error {
			if mode == "udp" {
				b = append([]byte(key), b...)
			}
			_, e := u.WriteToUDP(b, dest)
			return e
		}
	default:
		if strings.HasPrefix(mode, "rtc") {
			return w.rtc()
		}
		return errors.New("неизвестный транспорт")
	}
	return nil
}

func (w *wire) rtc() error {
	c, ctx := w.c, w.ctx
	cfg := webrtc.Configuration{}
	switch w.p.Mode {
	case "rtc-stun", directSTUNMode:
		if c.Stun == "" {
			return errors.New("не задан STUN")
		}
		cfg.ICEServers = []webrtc.ICEServer{{URLs: []string{c.Stun}}}
	case "rtc-turn":
		if c.Turn == "" {
			return errors.New("не задан TURN")
		}
		cfg.ICEServers = []webrtc.ICEServer{{URLs: []string{c.Turn}, Username: c.User, Credential: c.Password}}
		cfg.ICETransportPolicy = webrtc.ICETransportPolicyRelay
	}
	se := webrtc.SettingEngine{}
	direct := c.direct != nil
	withSTUN := direct && w.p.Mode == directSTUNMode
	var discovery *discoveryNet
	stats := directICEStats{RemoteHost: -1, RemoteSrflx: -1}
	update := func() {
		if w.iceReport != nil {
			w.iceReport(stats)
		}
	}
	if withSTUN {
		if err := validateDirectSTUN(c.Stun); err != nil {
			return err
		}
		disc, stopDiscovery := context.WithCancel(ctx)
		defer stopDiscovery()
		n, err := newDiscoveryNet(disc, c.Stun)
		if err != nil {
			return err
		}
		// The answering peer starts ICE before the other person copies the answer.
		// Only a local opt-in can extend retries on a validated offer.
		if c.ExtendedICE && w.side == 1 {
			var offer webrtc.SessionDescription
			if json.Unmarshal([]byte(c.direct.offer.Payload), &offer) == nil && validateCandidateSDP(offer.SDP, true) == nil {
				h, s := directCounts(offer.SDP)
				if limit := answerCheckLimit(h, s); limit > 0 {
					// The outer answer timer still expires after 180 s.
					se.SetICEMaxBindingRequests(limit)
					stats.Extended = true
					w.note("ICE • продлены повторы на время ввода ответа")
				}
			}
		}
		configureSearchICE(&se, n, w.side == 0, stats.Extended)
		discovery = n
		se.SetSTUNGatherTimeout(6 * time.Second)
		w.note("STUN • сбор адресов по UDP, без TURN")
	}
	se.SetIncludeLoopbackCandidate(!direct)
	if direct {
		se.SetICETimeouts(15*time.Second, 180*time.Second, 3*time.Second)
		if c.route != nil {
			c.route.configureICE(ctx, &se, discovery)
		} else {
			se.SetIPFilter(func(ip net.IP) bool { return ip.IsGlobalUnicast() })
			se.SetInterfaceFilter(directInterface)
		}
	}
	se.SetNetworkTypes([]webrtc.NetworkType{webrtc.NetworkTypeUDP4, webrtc.NetworkTypeUDP6})
	pc, e := webrtc.NewAPI(webrtc.WithSettingEngine(se)).NewPeerConnection(cfg)
	if e != nil {
		return e
	}
	context.AfterFunc(ctx, func() { pc.Close() })
	pc.OnICEConnectionStateChange(func(s webrtc.ICEConnectionState) {
		w.note("ICE • " + s.String())
		switch s {
		case webrtc.ICEConnectionStateChecking:
			w.diagnostics.add(diagIceChecking)
		case webrtc.ICEConnectionStateConnected:
			w.diagnostics.add(diagIceConnected)
		case webrtc.ICEConnectionStateFailed:
			w.diagnostics.add(diagIceFailed)
		}
		if s == webrtc.ICEConnectionStateFailed {
			w.fail(errors.New("ICE failed"))
		}
	})
	opened := make(chan *webrtc.DataChannel, 1)
	var once sync.Once
	bind := func(dc *webrtc.DataChannel) {
		dc.OnMessage(func(msg webrtc.DataChannelMessage) { w.receive(msg.Data) })
		dc.OnOpen(func() { once.Do(func() { opened <- dc }) })
		dc.OnClose(func() { w.fail(errors.New("закрыт DataChannel")) })
		dc.OnError(w.fail)
	}
	var h *http.Client
	if !direct {
		h = c.httpClient(false)
		defer h.CloseIdleConnections()
	}
	apply := func(raw string) error {
		var desc webrtc.SessionDescription
		if json.Unmarshal([]byte(raw), &desc) != nil {
			return errors.New("повреждено описание WebRTC")
		}
		if (w.side == 0 && desc.Type != webrtc.SDPTypeAnswer) || (w.side == 1 && desc.Type != webrtc.SDPTypeOffer) {
			return errors.New("неверный тип WebRTC")
		}
		if err := validateCandidateSDP(desc.SDP, withSTUN); err != nil {
			return err
		}
		if withSTUN {
			stats.RemoteHost, stats.RemoteSrflx = directCounts(desc.SDP)
			if stats.RemoteSrflx == 0 {
				w.diagnostics.add(diagIceNoRemoteStun)
			}
			update()
			w.note(fmt.Sprintf("Пара • host %d / srflx %d", stats.RemoteHost, stats.RemoteSrflx))
		}
		if pc.SetRemoteDescription(desc) != nil {
			return errors.New("описание WebRTC несовместимо")
		}
		return nil
	}
	remote := func() error {
		if direct {
			return apply(c.direct.offer.Payload)
		}
		for {
			b, e := c.call(ctx, h, "/signal", w.key, nil, 1)
			if e != nil {
				return e
			}
			if len(b) > 0 {
				var desc webrtc.SessionDescription
				if e = json.Unmarshal(b, &desc); e != nil {
					return e
				}
				return pc.SetRemoteDescription(desc)
			}
			if !delay(ctx, 80*time.Millisecond) {
				return ctx.Err()
			}
		}
	}
	var d webrtc.SessionDescription
	if w.side == 0 {
		opts := &webrtc.DataChannelInit{}
		if w.p.Mode == "rtc-udp" {
			v := false
			n := uint16(0)
			opts.Ordered = &v
			opts.MaxRetransmits = &n
		}
		dc, e := pc.CreateDataChannel("orbit", opts)
		if e != nil {
			return e
		}
		bind(dc)
		d, e = pc.CreateOffer(nil)
		if e != nil {
			return e
		}
	} else {
		pc.OnDataChannel(bind)
		if e = remote(); e != nil {
			return e
		}
		d, e = pc.CreateAnswer(nil)
		if e != nil {
			return e
		}
	}
	gatherStart := time.Now()
	gather := webrtc.GatheringCompletePromise(pc)
	if e = pc.SetLocalDescription(d); e != nil {
		return e
	}
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-gather:
	}
	local := pc.LocalDescription()
	if local == nil {
		return errors.New("нет SDP")
	}
	if withSTUN {
		// Marshal the filtered SDP only. Do not mutate Pion state.
		local = &webrtc.SessionDescription{Type: local.Type, SDP: localSTUNSDP(local.SDP)}
		stats.GatherMS = ms(time.Since(gatherStart))
		stats.LocalHost, stats.LocalSrflx = directCounts(local.SDP)
		update()
		if stats.LocalSrflx == 0 {
			w.diagnostics.add(diagIceNoLocalStun)
			w.note("STUN • нет пригодного srflx, проверяем локальные адреса")
		} else {
			w.note(fmt.Sprintf("STUN • собрано %d уникальных srflx за %.1f мс", stats.LocalSrflx, stats.GatherMS))
		}
	}
	w.note(fmt.Sprintf("ICE • host %d / srflx %d / relay %d", strings.Count(local.SDP, " typ host"), strings.Count(local.SDP, " typ srflx"), strings.Count(local.SDP, " typ relay")))
	if w.p.Mode == "rtc-stun" && !strings.Contains(local.SDP, " typ srflx") {
		return errors.New("STUN не вернул srflx-кандидат")
	}
	if direct {
		if err := validateCandidateSDP(local.SDP, withSTUN); err != nil {
			return err
		}
		payload, err := w.exchange(string(pack(local)))
		if err != nil {
			return err
		}
		if w.side == 0 {
			if err = apply(payload); err != nil {
				return err
			}
		}
	} else if _, e = c.call(ctx, h, "/signal", w.key, pack(local), 1); e != nil {
		return e
	}
	if !direct && w.side == 0 {
		if e = remote(); e != nil {
			return e
		}
	}
	var ticks <-chan time.Time
	sample := func() {
		if withSTUN && stats.recordChecks(pc.GetStats()) {
			update()
		}
	}
	if withSTUN {
		clock := time.NewTicker(400 * time.Millisecond)
		defer clock.Stop()
		ticks = clock.C
		sample()
		defer func() {
			if stats.Selected == "" && stats.RequestsSent > 0 && stats.ResponsesReceived == 0 {
				w.diagnostics.add(diagIceNoResponse)
			}
			if stats.CheckPairs > 0 {
				w.note(fmt.Sprintf("ICE • пар %d, запросы исходящие %d, входящие %d, ответы получены %d, отправлены %d, интервал запросов %.0f мс", stats.CheckPairs, stats.RequestsSent, stats.RequestsReceived, stats.ResponsesReceived, stats.ResponsesSent, stats.RequestSpanMS))
			} else {
				w.note("ICE • нет снимка проверок пар")
			}
		}()
	}
	for {
		select {
		case <-ticks:
			sample()
		case <-ctx.Done():
			return ctx.Err()
		case e := <-w.broken:
			sample()
			return e
		case dc := <-opened:
			sample()
			if pair, err := pc.SCTP().Transport().ICETransport().GetSelectedCandidatePair(); err == nil && pair != nil {
				w.note("ICE • выбран путь " + pair.Local.Typ.String() + " ↔ " + pair.Remote.Typ.String())
				if withSTUN {
					stats.Selected = pair.Local.Typ.String() + " ↔ " + pair.Remote.Typ.String()
					update()
				}
			}
			w.write = dc.Send
w.buffered = dc.BufferedAmount
			return nil
		}
	}
}

func directInterface(name string) bool {
	name = strings.ToLower(name)
	for _, t := range []string{"radmin", "tailscale", "zerotier", "virtualbox", "vethernet", "vpn", "wireguard", "vmware", "hamachi", "wg0", "tun", "tap"} {
		if strings.Contains(name, t) {
			return false
		}
	}
	return true
}
