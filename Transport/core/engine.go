package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net/http"
	"runtime"
	"slices"
	"strings"
	"sync"
	"time"
)

type Result struct {
	Pauses, Recoveries                               int
	RecoveryMS                                       []float64
	ExtTx, ExtRx                                     int
	RunTag                                           string
	PeerStats                                        *peerStats
	WriteFailed, Interrupted                         int
	ICE                                              *directICEStats
	ManualWaitMS                                     float64
	ID, Mode, Role, Peer, Status, Error              string
	Start                                            time.Time
	Connected, Reconnect                             bool
	ConnectMS, ElapsedMS, UpMS                       float64
	Sent, Received, Ack, Expired, Duplicates, Tx, Rx int
	RTT                                              []float64
}
type Message struct{ Time, From, Body, State, ID string }
type View struct {
	PathHint                  string
	Paused                    bool
	Queued, Held              int
	Verify                    string
	Device, State, Mode, Peer string
	Running, Online           bool
	Rows                      []*Result
	Logs                      []string
	Chat                      []Message
}
type Engine struct {
	diagnostics *nativeDiagnostics
lan *ipLink; bulk *bulkLink; chatRevision uint64
	ext      *extensionPort
	saved    []savedText
	direct   *directLink
	exchange directDisplay
	mu       sync.Mutex
	view     View
	cancel   context.CancelFunc
	done     chan struct{}
	out      chan string
	serial   sync.Mutex
}

func newEngine(id string) *Engine  { return &Engine{view: View{Device: id, State: "Ожидание"}} }
func (e *Engine) snapshot() []byte { e.mu.Lock(); defer e.mu.Unlock(); return pack(e.view) }
func (e *Engine) logf(format string, a ...any) {
	e.mu.Lock()
	defer e.mu.Unlock()
	l := append(e.view.Logs, time.Now().UTC().Format("15:04:05.000")+"  "+fmt.Sprintf(format, a...))
	if len(l) > 4000 {
		l = l[len(l)-4000:]
	}
	e.view.Logs = l
}
func (e *Engine) status(s string) { e.mu.Lock(); defer e.mu.Unlock(); e.view.State = s }
func (e *Engine) chat(m Message) {
	e.mu.Lock()
	defer e.mu.Unlock()
	m.Time = time.Now().Format("15:04:05")
	c := append(e.view.Chat, m)
	if len(c) > 300 {
		c = c[len(c)-300:]
	}
	e.view.Chat = c
e.chatRevision++
}
func (e *Engine) mark(id, s string) {
	e.mu.Lock()
	defer e.mu.Unlock()
	for j := len(e.view.Chat) - 1; j >= 0; j-- {
		if e.view.Chat[j].ID == id {
			e.view.Chat[j].State = s
e.chatRevision++
			return
		}
	}
}
func (e *Engine) send(s string) error {
	e.mu.Lock()
	defer e.mu.Unlock()
	if !e.view.Online || e.out == nil {
		return errors.New("нет соединения с парой")
	}
	if len(s) > 720 {
		return errors.New("лимит сообщения 720 байт UTF-8")
	}
	select {
	case e.out <- s:
		if e.view.Paused {
			e.view.Queued = len(e.out)
		}
		return nil
	default:
		return errors.New("очередь заполнена")
	}
}
func (e *Engine) stop() {
	if e.cancel != nil {
		e.cancel()
		<-e.done
		e.cancel = nil
		e.mu.Lock()
		e.view.State = "Остановлено"
		e.view.PathHint = ""
		e.mu.Unlock()
	}
}
func (e *Engine) command(action string, c Config, msg string) error {
	e.serial.Lock()
	defer e.serial.Unlock()
	switch action {
	case "offer", "answer":
		return e.startDirect(action, c, msg)
	case "finish":
		return e.finishDirect(msg)
	case "send":
		if strings.TrimSpace(msg) == "" {
			return errors.New("пустое сообщение")
		}
		return e.send(msg)
	case "batch":
		return e.send("")
	case "stop":
		e.stop()
		e.status("Остановлено")
		return nil
	case "clear":
		e.stop()
		e.mu.Lock()
		e.saved = nil
		e.view = View{Device: e.view.Device, State: "Ожидание"}
		e.mu.Unlock()
		return nil
	case "connect", "auto", "all", "listen", "reconnect":
	default:
		return errors.New("неизвестное действие")
	}
	if err := c.check(); err != nil {
		return err
	}
	if (action == "connect" || action == "reconnect") && !slices.Contains(modes(c), c.Mode) {
		return errors.New("для выбранного режима нужны настройки STUN или TURN")
	}
	e.stop()
	ctx, cancel := context.WithCancel(context.Background())
	e.cancel = cancel
	e.done = make(chan struct{})
	e.mu.Lock()
	e.view.Running = true
	e.view.State = "Запуск"
	e.mu.Unlock()
	go func() {
		defer close(e.done)
		defer func() { e.mu.Lock(); e.view.Running = false; e.mu.Unlock() }()
		if action == "listen" {
			e.listen(ctx, c)
		} else {
			e.lead(ctx, c, action)
		}
	}()
	return nil
}
func (e *Engine) listen(ctx context.Context, c Config) {
	h := c.httpClient(false)
	defer h.CloseIdleConnections()
	var stop context.CancelFunc
	var done chan struct{}
	end := func() {
		if stop != nil {
			stop()
			<-done
		}
	}
	defer end()
	e.status("Ждём ведущего")
	seen := ""
	for ctx.Err() == nil {
		b, err := c.ctrl(ctx, h, "/plan?seen="+seen, nil)
		if err != nil {
			if ctx.Err() != nil {
				return
			}
			e.logf("Сигнализация • %v", err)
			if seen == "" {
				e.status("Узел недоступен • повтор")
			}
			delay(ctx, time.Second)
			continue
		}
		if len(b) == 0 {
			continue
		}
		var p Plan
		if json.Unmarshal(b, &p) != nil || len(p.ID) != 24 || p.Count > 100 || p.Count < 0 || p.ID == seen {
			continue
		}
		seen = p.ID
		end()
		local, cancel := context.WithCancel(ctx)
		stop = cancel
		done = make(chan struct{})
		go func(d chan struct{}, plan Plan, sub context.Context) {
			defer close(d)
			defer cancel()
			e.session(sub, c, plan, 1, false)
			if sub.Err() == nil {
				e.status("Ждём ведущего")
			}
		}(done, p, local)
	}
}
func (e *Engine) lead(ctx context.Context, c Config, action string) {
	list := []string{c.Mode}
	if action == "all" {
		list = modes(c)
	}
	if action == "auto" {
		list = []string{"punch", "rtc", "quic", "wss", "h2", "https", "h3", "tcp", "udp"}
		if c.Stun != "" {
			list = append([]string{"rtc-stun"}, list...)
		}
		if c.Turn != "" && c.User != "" && c.Password != "" {
			list = append(list, "rtc-turn")
		}
	}
	again := action == "reconnect"
	for ctx.Err() == nil {
		for _, mode := range list {
			count := 0
			if action == "all" {
				count = c.Count
			}
			r := e.session(ctx, c, Plan{unique(12), mode, count}, 0, again)
			if ctx.Err() != nil {
				return
			}
			if action == "auto" && r.Connected {
				again = true
			}
			if action == "connect" || action == "reconnect" {
				if !r.Connected {
					e.status("Нет соединения")
				} else {
					e.status("Связь прервана")
				}
				return
			}
		}
		if action != "auto" {
			e.status("Тесты завершены")
			return
		}
		e.status("Повтор выбора через 2 с")
		delay(ctx, 2*time.Second)
	}
}
func ms(d time.Duration) float64 { return float64(d.Microseconds()) / 1000 }
func (e *Engine) session(parent context.Context, c Config, p Plan, side int, reconnect bool) *Result {
	start := time.Now()
	r := &Result{ID: p.ID, Mode: p.Mode, Start: start.UTC(), Role: []string{"lead", "peer"}[side], Reconnect: reconnect, Status: "opening"}
	if p.Mode == directSTUNMode && c.direct != nil {
		r.RunTag = hash("orbit/run-tag/1/" + p.ID)[:24]
	}
	ctx, cancel := context.WithCancel(parent)
	defer cancel()
	timeout := 7 * time.Second
	if strings.HasPrefix(p.Mode, "rtc") {
		timeout = 18 * time.Second
	}
	if c.direct != nil {
		timeout = 6 * time.Minute
	}
	timer := time.AfterFunc(timeout, cancel)
	defer timer.Stop()
	out := make(chan string, 16)
	var ext *extensionPort
	var extra <-chan extensionRequest
	enabled := c.direct != nil && (p.Mode == directSTUNMode || p.Mode == "direct-rtc")
	if enabled {
		ext = newExtensions(ctx, c.Stun)
		extra = ext.tx
	}
link := newLink(ctx, p.ID, side)
            defer link.close()
            bulk := newBulk(ctx)
            defer bulk.shutdown()
        
	unsent := map[string]string{}
	var pausedAt time.Time
	var peer string
	e.mu.Lock()
	id := e.view.Device
	e.ext = nil
	e.view.Paused = false
	e.view.Queued = 0
	e.view.Held = 0
	e.view.State = "Соединение"
	e.view.Mode = p.Mode
	e.view.Peer = ""
	e.view.Online = false
	e.view.Rows = append(e.view.Rows, r)
	e.mu.Unlock()
	note := func(s string) { e.logf("%s / %s  %s", p.Mode, p.ID[:6], s) }
	note("Начало • " + r.Role)
	var up time.Time
	pending := map[string]time.Duration{}
	finish := func(err error) *Result {
		if parent.Err() != nil {
			err = nil
		} else if ctx.Err() != nil && up.IsZero() {
			err = errors.New("нет подтверждения пары до тайм-аута")
		}
		e.mu.Lock()
		e.view.Online = false
		e.out = nil
		e.ext = nil
e.lan = nil; e.bulk=nil
		e.view.Paused = false
		e.view.Queued = 0
		if enabled {
			for k, body := range unsent {
				e.retainLocked(peer, k, body)
			}
			for len(out) > 0 {
				e.retainLocked(peer, unique(12), <-out)
			}
		}
		r.ElapsedMS = ms(time.Since(start))
		if !up.IsZero() {
			r.UpMS = ms(time.Since(up))
		}
		r.Interrupted += len(pending)
		r.Expired += len(pending)
		r.Status = "closed"
		if err != nil {
			r.Error = err.Error()
			r.Status = "failed"
		} else if parent.Err() != nil {
			r.Status = "stopped"
		} else if p.Count > 0 {
			r.Status = "done"
		}
		e.mu.Unlock()
		for k := range pending {
			e.mark(k, "без ACK")
		}
		note(fmt.Sprintf("%s • ACK %d/%d • %s", r.Status, r.Ack, r.Sent, r.Error))
		return r
	}
	if side == 0 && c.direct == nil {
		h := c.httpClient(false)
		defer h.CloseIdleConnections()
		_, err := c.ctrl(ctx, h, "/plan", pack(p))
		if err != nil {
			return finish(err)
		}
		defer func() {
			// A later listener must never replay a completed batch.
			cleanup, stop := context.WithTimeout(context.Background(), 750*time.Millisecond)
			defer stop()
			if _, err := c.ctrl(cleanup, h, "/retire", []byte(p.ID)); err != nil {
				note("Не удалось снять задание с сервера")
			}
		}()
	}
	w := &wire{ctx: ctx, p: p, side: side, key: routeKey(c.Secret, p, side), c: c, note: note, incoming: make(chan []byte, 128), broken: make(chan error, 1)}
	secret := c.Secret
	expected := ""
	if c.direct != nil {
		if err := e.openDirect(w, r, timer); err != nil {
			return finish(err)
		}
		secret = c.direct.key
		expected = c.direct.offer.Device
		if side == 0 {
			expected = c.direct.answer.Device
		}
	} else if err := w.open(); err != nil {
		return finish(err)
	}
	box := seal(secret)
	aad := func(i int) []byte { return []byte(p.ID + "/" + p.Mode + fmt.Sprint(i)) }
	txAAD, rxAAD := aad(side), aad(1-side)
	sendFrame := func(data []byte) error {
		b := box.Seal(nil, nil, data, txAAD)
		if err := w.write(b); err != nil {
			return err
		}
		e.mu.Lock()
		r.Tx += len(b)
		e.mu.Unlock()
		return nil
	}
	send := func(kind, key, value string) error {
		return sendFrame(pack(Packet{id, kind, key, value}))
	}
	var mediaFrame nativeMediaFrame
	var plaintext []byte
	challenge := unique(12)
	var native *nativePort
	var nativeRequests <-chan *nativeRequest
	var nativePackets <-chan turnPacket
	if enabled && runtime.GOOS == "windows" {
		native = newNative(ctx, side)
		ext.native = native
		nativeRequests, nativePackets = native.requests, native.packets
		defer native.close()
	}
	nativeReady := func() bool {
		if native == nil || native.binding == "" || native.ctx.Err() != nil {
			return false
		}
		e.mu.Lock()
		defer e.mu.Unlock()
		return e.ext == ext && ext.ready() && groupCodeMatches(e)
	}
	lastHello, lastPacket, lastPing := time.Time{}, time.Now(), time.Now()
	seen := map[string]bool{}
	withStats := r.RunTag != ""
	var meter timelyRTT
	var probes statsWindow
	remaining, number := p.Count, 0
	var next, settled time.Time
	batch := func(text string, manual bool) error {
		key := unique(12)
		now := stamp()
		e.mu.Lock()
		r.Sent++
		e.mu.Unlock()
		pending[key] = now
		if enabled && manual {
			unsent[key] = text
		}
		e.chat(Message{From: id, Body: text, State: "отправка", ID: key})
		note("TX " + key)
		if err := send("msg", key, text); err != nil {
			delete(pending, key)
			e.mu.Lock()
			r.WriteFailed++
			r.Expired++
			e.mu.Unlock()
			e.mark(key, "ошибка отправки")
			return err
		}
		return nil
	}
	tick := time.NewTicker(25 * time.Millisecond)
	defer tick.Stop()
	for {
		if up.IsZero() && time.Since(lastHello) >= 220*time.Millisecond {
			if err := send("hello", challenge, ""); err != nil {
				return finish(err)
			}
			lastHello = time.Now()
		}
		activeOut := out
		if !pausedAt.IsZero() {
			activeOut = nil
		}
var bulkData,bulkControls <-chan bulkMessage
        if enabled && !up.IsZero() && pausedAt.IsZero() && ext.ready() {
            bulkControls=bulk.ctrl
            if len(activeOut)==0 && len(extra)==0 && len(link.outbound)==0 && len(nativeRequests)==0 && len(nativePackets)==0 &&
                (w.buffered==nil || w.buffered()<192*1024) {bulkData=bulk.data}
        }
		select {

		case q := <-nativeRequests:
			allow := nativeReady() && pausedAt.IsZero() && (w.buffered == nil || w.buffered() < 192*1024)
			if err := native.transmit(q, allow, send); err != nil {
				return finish(err)
			}
		case frame := <-nativePackets:
			if nativeReady() && pausedAt.IsZero() && frame.valid() && (w.buffered == nil || w.buffered() < 96*1024) {
				if err := sendFrame(mediaFrame.encode(id, p.ID, frame.data)); err != nil {
					return finish(err)
				}
			}
        case ctl := <-bulkControls:
            if err:=send("file2",ctl.id,ctl.body);err!=nil {return finish(err)}
        case payload := <-bulkData:
            if bulk.validPacket(payload) {
                if err:=send("file2",payload.id,payload.body);err!=nil {return finish(err)}
            }
        case ctl := <-link.commands:
            if enabled && !up.IsZero() {
                if err := send("lan1",p.ID,ctl); err != nil {return finish(err)}
            }
        case frame := <-link.outbound:
            if pausedAt.IsZero() && enabled && ext.ready() && link.valid(frame) && (w.buffered == nil || w.buffered() < 96*1024) {
                if err := send("lan1",p.ID,frame.body); err != nil {return finish(err)}
            }
        
		case <-ctx.Done():
			return finish(ctx.Err())
		case req := <-extra:
			v := req.event
			var err error
			if !pausedAt.IsZero() || up.IsZero() {
				req.result <- errors.New("нет связи")
				continue
			}
			switch v.Lane {
			case "confirm":
				e.mu.Lock()
				allowed := ext.Capable && !ext.LocalOK
				if allowed {
					ext.LocalOK = true
				}
				e.mu.Unlock()
				if !allowed {
					req.result <- errors.New("ожидание пары")
					continue
				}
				err = send("verified3", p.ID, "")
			case "forget":
				e.mu.Lock()
				e.removeHeldLocked(peer, "")
				e.mu.Unlock()
			case "retry":
				if !ext.ready() {
					req.result <- errors.New("нет сверки")
					continue
				}
				req.result <- e.retryHeld(peer)
				continue
			default:
				if !ext.ready() {
					req.result <- errors.New("нет сверки")
					continue
				}
				err = deliverFrames(v, send)
				if err == nil {
					e.mu.Lock()
					r.ExtTx++
					e.mu.Unlock()
				}
			}
			req.result <- err
			if err != nil {
				return finish(err)
			}
		case err := <-w.broken:
			return finish(err)
		case text := <-activeOut:
			if text == "" {
				remaining = c.Count
				next = time.Now()
			} else if err := batch(text, true); err != nil {
				return finish(err)
			}
		case b := <-w.incoming:
			e.mu.Lock()
			r.Rx += len(b)
			e.mu.Unlock()
			data, err := box.Open(plaintext[:0], nil, b, rxAAD)
			if err != nil {
				note("Отброшен кадр • проверка подлинности")
				continue
			}
			// Only retain a small scratch buffer for a typical media frame.
			// Unmarshal copies strings before the next iteration.
			if native != nil && cap(data) <= 4096 {
				plaintext = data
			}
			var v Packet
			if json.Unmarshal(data, &v) != nil || v.From == id || v.From == "" || (expected != "" && v.From != expected) || (peer != "" && v.From != peer) {
				continue
			}
			lastPacket = time.Now()
			if !pausedAt.IsZero() {
				dur := ms(lastPacket.Sub(pausedAt))
				pausedAt = time.Time{}
				e.mu.Lock()
				r.Recoveries++
				r.RecoveryMS = append(r.RecoveryMS, dur)
				e.view.State = "На связи"
				e.view.Paused = false
				e.view.Queued = 0
				e.mu.Unlock()
				link.pauseTraffic(false)
				note(fmt.Sprintf("Приём восстановлен через %.1f мс после паузы", dur))
			}
			switch v.Type {
case "file2":
            if enabled && !up.IsZero() && ext.Capable {
                if v.Text=="cap" && v.ID==p.ID {
                    bulk.mu.Lock(); bulk.view.Capable=true; bulk.mu.Unlock()
                } else if ext.ready() {
                    bulk.receive(v.ID,v.Text)
                }
            }
        case "lan1":
            if enabled && v.ID==p.ID && !up.IsZero() && ext.Capable {
                link.receive(v.Text,ext.ready())
            }
        
			case "native-cap1":
				if native != nil && v.ID == p.ID && ext.Capable {
					e.mu.Lock()
					native.bind(secret, p.ID, challenge, v.Text)
					e.mu.Unlock()
				}
			case "native1":
				if nativeReady() {
					err = native.receive(v, send)
				}
			case "native-ack1":
				if nativeReady() && (v.Text == "ok" || v.Text == "busy") {
					if v.Text == "ok" {
						native.receipt(v.ID, http.StatusNoContent)
					} else {
						native.receipt(v.ID, http.StatusTooManyRequests)
					}
				}
			case "native-udp1":
				if nativeReady() && v.ID == p.ID {
					native.datagram(v.Text)
				}
			case "cap3":
				if enabled && v.ID == p.ID && v.Text == "F1+C1" {
					e.mu.Lock()
					ext.Capable = true
					e.mu.Unlock()
				}
			case "verified3":
				if enabled && v.ID == p.ID && ext.Capable {
					e.mu.Lock()
					ext.RemoteOK = true
					e.mu.Unlock()
				}
			case "x3":
				if enabled && !up.IsZero() && ext.ready() {
					if len(v.Text) > 0 && v.Text[0] == 'n' {
						// Best effort: stale advertisements must never evict a call
						// or disconnect a peer whose panel is temporarily asleep.
						ext.receiveNetworkSignal(v, lastPacket)
						continue
					}
					if obj, ok := ext.stream.read(v); ok {
						if link.receiveMedia(obj) { continue }
						select {
						case ext.rx <- obj:
							e.mu.Lock()
							r.ExtRx++
							e.mu.Unlock()
						default:
							return finish(errors.New("приложение не успевает обработать данные"))
						}
					}
				}
			case "end":
				if side == 1 && p.Count > 0 && v.ID == p.ID {
					note("Серия завершена ведущим")
					return finish(nil)
				}
			case "hello":
				err = send("welcome", v.ID, "")
			case "welcome":
				if v.ID != challenge || !up.IsZero() {
					continue
				}
				timer.Stop()
				up = time.Now()
				peer = v.From
				e.mu.Lock()
				r.Connected = true
				r.ConnectMS = ms(up.Sub(start))
				r.Peer = peer
				r.Status = "online"
				e.view.State = "На связи"
				e.view.Peer = peer
				e.ext = ext
if enabled && ext!=nil && ext.Verify=="" && e.view.Verify!="" { ext.Verify=e.view.Verify }
				if enabled {
e.lan = link; link.online = up; e.bulk=bulk
					e.countLocked(peer)
				}
				e.out = out
				e.view.Online = true
				e.mu.Unlock()
				note(fmt.Sprintf("Пара %s • %.2f мс", peer, r.ConnectMS))
				if enabled {
					err = send("cap3", p.ID, "F1+C1")
					if err == nil && native != nil {
						err = send("native-cap1", p.ID, challenge)
					}
if err == nil {err = send("lan1",p.ID,"cap")}; if err==nil {err=send("file2",p.ID,"cap")}
				}
			case "ping":
				reply := ""
				if withStats && !up.IsZero() && v.Text == statsRequest && len(v.ID) == 12 {
					reply = meter.answer(r)
				}
				err = send("pong", v.ID, reply)
			case "pong":
				if withStats && !up.IsZero() {
					now := time.Now()
					if totals, ok := probes.accept(v.ID, v.Text, now); ok {
						totals.AtUpMS = ms(now.Sub(up))
						e.mu.Lock()
						first := r.PeerStats == nil
						r.PeerStats = &totals
						e.mu.Unlock()
						if first {
							note("S1 • получены счётчики второй стороны")
						}
					}
				}
			case "msg":
if !enabled || up.IsZero() || !link.trusted(ext) {continue}
				if len(v.Text) > 720 || len(v.ID) != 24 {
					continue
				}
				if !seen[v.ID] {
					seen[v.ID] = true
					e.chat(Message{From: v.From, Body: v.Text, ID: v.ID, State: "принято"})
					e.mu.Lock()
					r.Received++
					e.mu.Unlock()
					note("RX " + v.ID)
				} else {
					e.mu.Lock()
					r.Duplicates++
					e.mu.Unlock()
				}
				err = send("ack", v.ID, "")
			case "ack":
				if enabled {
					delete(unsent, v.ID)
					e.mu.Lock()
					e.removeHeldLocked(peer, v.ID)
					e.mu.Unlock()
				}
				if t, ok := pending[v.ID]; ok {
					dt := stamp() - t
					delete(pending, v.ID)
					if dt > ackLimit {
						e.mu.Lock()
						r.Expired++
						e.mu.Unlock()
						e.mark(v.ID, "поздний ACK")
						note("Late ACK " + v.ID)
						continue
					}
					meter.add(dt)
					d := ms(dt)
					e.mu.Lock()
					r.Ack++
					r.RTT = append(r.RTT, d)
					e.mu.Unlock()
					e.mark(v.ID, fmt.Sprintf("✓ %.1f мс", d))
					note(fmt.Sprintf("ACK %s • %.3f мс", v.ID, d))
				}
			}
			if err != nil {
				return finish(err)
			}
		case now := <-tick.C:
			if up.IsZero() {
				continue
			}
bulk.tick(now)
			e.mu.Lock()
			r.UpMS = ms(time.Since(up))
			e.mu.Unlock()
			if now.Sub(lastPacket) > pauseAt {
				if !enabled {
					return finish(errors.New("нет ответа 6 с"))
				}
				if now.Sub(lastPacket) > abandonAt {
					return finish(errors.New("нет ответа 30 с, требуется новое приглашение"))
				}
				if pausedAt.IsZero() {
					pausedAt = now
					e.mu.Lock()
					e.view.Paused = true
					e.view.State = "Ждём восстановления"
					e.view.Queued = len(out)
					r.Pauses++
					e.mu.Unlock()
					link.pauseTraffic(true)
					note("Пауза 6 с • ждём старый канал, новые тексты остаются в очереди")
				}
			}
			if now.Sub(lastPing) > 1500*time.Millisecond {
				lastPing = now
				pingID, payload := unique(6), ""
				if withStats {
					payload = probes.request(pingID, time.Now())
				}
				if err := send("ping", pingID, payload); err != nil {
					return finish(err)
				}
			}
			for k, t := range pending {
				if stamp()-t > ackLimit {
					delete(pending, k)
					e.mu.Lock()
					if text, ok := unsent[k]; ok {
						e.retainLocked(peer, k, text)
						delete(unsent, k)
					}
					r.Expired++
					e.mu.Unlock()
					e.mark(k, "без ACK")
					note("Timeout " + k)
				}
			}
			if pausedAt.IsZero() && remaining > 0 && now.After(next) {
				remaining--
				number++
				next = now.Add(110 * time.Millisecond)
				if err := batch(fmt.Sprintf("Orbit • %s • %03d", p.Mode, number), false); err != nil {
					return finish(err)
				}
			}
			if p.Count > 0 && side == 0 && remaining == 0 && len(pending) == 0 {
				if settled.IsZero() {
					settled = now
				}
				if (r.Received >= p.Count && now.Sub(settled) > 350*time.Millisecond) || now.Sub(settled) > ackLimit {
					if err := send("end", p.ID, ""); err != nil {
						return finish(err)
					}
					delay(ctx, 100*time.Millisecond)
					return finish(nil)
				}
			}
		}
	}
}
