package main

// F2 moves original files in a bounded window on the verified transport.
// File handles come exclusively from the native picker. A peer can supply
// a display name, never a path. No disk IO takes place on the channel loop.
import (
	"context"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"io"
	"strconv"
	"strings"
	"sync"
	"time"
	"unicode"
	"unicode/utf8"
)

const (
	bulkChunk  = 24 * 1024
	bulkWindow = 16
)

type BulkState struct {
	Session, ID, Name, Phase, Error string
	Size, Done                      int64
	Capable, Ready                  bool
	Direction                       string
	Limit                           int
}
type bulkOffer struct {
	Name string
	Size int64
}
type bulkMessage struct {
	id, body   string
	generation *bulkTransfer
}
type bulkTransfer struct {
	ctx      context.Context
	stop     context.CancelFunc
	src      io.ReadCloser
	dst      io.WriteCloser
	finish   func(bool) error
	in       chan string
	notify   chan struct{}
	offer    bulkOffer
	id       string
	closed   sync.Once
	closeErr error
	sent     int64
	hashSent bool
	deadline time.Time
}

func (t *bulkTransfer) closeIO() error {
	t.closed.Do(func() {
		if t.src != nil {
			t.closeErr = t.src.Close()
		}
		if t.dst != nil {
			t.closeErr = t.dst.Close()
		}
	})
	return t.closeErr
}

type bulkLink struct {
	mu     sync.Mutex
	ctx    context.Context
	view   BulkState
	active *bulkTransfer
	// Separate control and data queues keep receipts independent of disk reads.
	ctrl, data chan bulkMessage
	wg         sync.WaitGroup
	closed     bool
}

func newBulk(ctx context.Context) *bulkLink {
	return &bulkLink{ctx: ctx, view: BulkState{Phase: "idle"}, ctrl: make(chan bulkMessage, 32), data: make(chan bulkMessage, 4)}
}

func displayFileName(s string) string {
	if i := strings.LastIndexAny(s, "/\\"); i >= 0 {
		s = s[i+1:]
	}
	var b strings.Builder
	for _, r := range s {
		if b.Len()+utf8.RuneLen(r) > 220 {
			break
		}
		if unicode.IsControl(r) || unicode.In(r, unicode.Cf) || strings.ContainsRune("<>:\"|?*", r) {
			r = '_'
		}
		b.WriteRune(r)
	}
	s = strings.Trim(b.String(), " .")
	if s == "" {
		return "Orbit.bin"
	}
	return s
}
func (e *Engine) bulkInfo() BulkState {
	e.mu.Lock()
	defer e.mu.Unlock()
	return e.bulkSnapshotLocked()
}
func (e *Engine) bulkSnapshotLocked() BulkState {
	b := e.bulk
	if b == nil || e.ext == nil || !e.view.Online || !e.ext.ready() {
		return BulkState{}
	}
	b.mu.Lock()
	defer b.mu.Unlock()
	v := b.view
	v.Session = e.ext.Session
	v.Ready = v.Capable && !e.view.Paused && !b.closed
	return v
}
func (e *Engine) bulkAction(session string, allowPaused bool, f func(*bulkLink) bool) bool {
	e.mu.Lock()
	defer e.mu.Unlock()
	b := e.bulk
	if b == nil || e.ext == nil || !e.view.Online || !e.ext.ready() || session == "" || e.ext.Session != session || (!allowPaused && e.view.Paused) {
		return false
	}
	b.mu.Lock()
	defer b.mu.Unlock()
	return !b.closed && b.ctx.Err() == nil && b.view.Capable && f(b)
}
func (b *bulkLink) begin(id, phase, dir string, offer bulkOffer) *bulkTransfer {
	ctx, cancel := context.WithCancel(b.ctx)
	t := &bulkTransfer{id: id, offer: offer, ctx: ctx, stop: cancel, in: make(chan string, bulkWindow+2),
		notify: make(chan struct{}, 1), deadline: time.Now().Add(10 * time.Minute)}
	b.active = t
	b.view = BulkState{ID: id, Name: offer.Name, Size: offer.Size, Phase: phase, Direction: dir, Capable: true, Limit: b.view.Limit}
	return t
}
func (b *bulkLink) control(id, body string) bool {
	select {
	case b.ctrl <- bulkMessage{id: id, body: body}:
		return true
	default:
		return false
	}
}
func (b *bulkLink) stopLocked(phase, msg, signal string) {
	t := b.active
	if t == nil {
		return
	}
	if signal != "" {
		b.control(t.id, signal)
	}
	b.active = nil
	b.view.Phase = phase
	b.view.Error = msg
	t.stop()
	go t.closeIO()
}
func (b *bulkLink) fail(t *bulkTransfer, msg string) {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.active == t {
		b.stopLocked("failed", msg, "error")
	}
}
func (b *bulkLink) shutdown() {
	b.mu.Lock()
	b.closed = true
	if b.view.Phase != "saving" {
		b.stopLocked("cancelled", "", "")
	}
	b.mu.Unlock()
	// A verified, finished file may be inside the atomic final rename.
	b.wg.Wait()
}
func (e *Engine) bulkChoose(session, name string, size int64, src io.ReadCloser) bool {
	if src == nil {
		return false
	}
	ok := size >= 0 && e.bulkAction(session, false, func(b *bulkLink) bool {
		if b.active != nil {
			return false
		}
		t := b.begin(unique(16), "chosen", "out", bulkOffer{displayFileName(name), size})
		t.src = src
		return true
	})
	if !ok {
		src.Close()
	}
	return ok
}
func (e *Engine) bulkAccept(session, id string, dst io.WriteCloser, finish func(bool) error) bool {
	ok := dst != nil && e.bulkAction(session, false, func(b *bulkLink) bool {
		t := b.active
		if t == nil || t.id != id || b.view.Phase != "incoming" || !b.control(id, "accept") {
			return false
		}
		t.dst = dst
		t.finish = finish
		t.deadline = time.Now().Add(2 * time.Minute)
		b.view.Error = ""
		b.view.Phase = "receiving"
		b.wg.Add(1)
		go b.writeFile(t)
		return true
	})
	if !ok {
		if dst != nil {
			dst.Close()
		}
		if finish != nil {
			go finish(false)
		}
	}
	return ok
}
func (e *Engine) bulkCommand(session, cmd, id string, limit int) bool {
	return e.bulkAction(session, cmd == "cancel", func(b *bulkLink) bool {
		if cmd == "limit" {
			if limit != 0 && limit != 256 && limit != 1024 && limit != 4096 && limit != 16384 {
				return false
			}
			b.view.Limit = limit
			return true
		}
		t := b.active
		if t == nil || t.id != id {
			return false
		}
		switch cmd {
		case "offer":
			if b.view.Phase != "chosen" || !b.control(id, "o"+string(pack(t.offer))) {
				return false
			}
			b.view.Phase = "offered"
			t.deadline = time.Now().Add(10 * time.Minute)
		case "cancel":
			if b.view.Phase == "saving" {
				return false
			}
			signal := "cancel"
			if b.view.Phase == "chosen" {
				signal = ""
			}
			b.stopLocked("cancelled", "", signal)
		default:
			return false
		}
		return true
	})
}
func (b *bulkLink) tick(now time.Time) {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.active != nil && b.view.Phase != "saving" && now.After(b.active.deadline) {
		b.stopLocked("failed", "Нет ответа. Предложите файл повторно.", "cancel")
	}
}
func (b *bulkLink) receive(id, body string) {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.closed || !b.view.Capable || len(id) != 32 || len(body) == 0 || len(body) > bulkChunk*4/3+64 {
		return
	}
	if _, err := hex.DecodeString(id); err != nil {
		return
	}
	t := b.active
	if body[0] == 'o' && len(body) <= 1600 {
		if t != nil {
			if t.id != id {
				b.control(id, "busy")
			}
			return
		}
		var offer bulkOffer
		if json.Unmarshal([]byte(body[1:]), &offer) != nil || offer.Size < 0 || offer.Name == "" {
			return
		}
		offer.Name = displayFileName(offer.Name)
		b.begin(id, "incoming", "in", offer)
		return
	}
	if t == nil || t.id != id || b.view.Phase == "saving" {
		return
	}
	switch body {
	case "cancel":
		b.stopLocked("cancelled", "Собеседник отменил передачу.", "")
		return
	case "error", "busy":
		b.stopLocked("failed", "Собеседник занят или не смог сохранить файл.", "")
		return
	case "accept":
		if b.view.Phase != "offered" {
			return
		}
		b.view.Phase = "sending"
		t.deadline = time.Now().Add(2 * time.Minute)
		b.wg.Add(1)
		go b.readFile(t)
		return
	case "done":
		if b.view.Phase == "sending" && t.sent == t.offer.Size && t.hashSent {
			b.view.Done = t.offer.Size
			b.stopLocked("sent", "", "")
		}
		return
	}
	if b.view.Phase == "sending" && body[0] == 'k' {
		n, err := strconv.ParseInt(body[1:], 10, 64)
		if err == nil && n > b.view.Done && n <= t.sent {
			t.deadline = time.Now().Add(2 * time.Minute)
			b.view.Done = n
			select {
			case t.notify <- struct{}{}:
			default:
			}
		}
		return
	}
	if b.view.Phase != "receiving" {
		return
	}
	if body[0] == 'd' || body[0] == 'h' {
		select {
		case t.in <- body:
		default:
			b.stopLocked("failed", "Превышено окно передачи.", "error")
		}
	}
}

// sendData schedules a bounded window, without holding the dispatcher or
// queueing the whole file. Acks mean bytes written to the receiver's sink.
func (b *bulkLink) sendData(t *bulkTransfer, body string) bool {
	select {
	case b.data <- bulkMessage{id: t.id, body: body, generation: t}:
		return true
	case <-t.ctx.Done():
		return false
	}
}
func (b *bulkLink) validPacket(f bulkMessage) bool {
	b.mu.Lock()
	defer b.mu.Unlock()
	return f.generation != nil && b.active == f.generation && b.view.Phase == "sending"
}
func (b *bulkLink) readFile(t *bulkTransfer) {
	defer b.wg.Done()
	defer t.closeIO()
	buf := make([]byte, bulkChunk)
	sum := sha256.New()
	var off int64
	for off < t.offer.Size {
		b.mu.Lock()
		active := b.active == t
		wait := off-b.view.Done >= bulkWindow*bulkChunk
		limit := b.view.Limit
		b.mu.Unlock()
		if !active || t.ctx.Err() != nil {
			return
		}
		if wait {
			select {
			case <-t.ctx.Done():
				return
			case <-t.notify:
			}
			continue
		}
		start := time.Now()
		part := buf[:min(int64(len(buf)), t.offer.Size-off)]
		if _, err := io.ReadFull(t.src, part); err != nil {
			b.fail(t, "Файл изменился или недоступен для чтения.")
			return
		}
		sum.Write(part)
		body := "d" + strconv.FormatInt(off, 10) + ":" + base64.RawStdEncoding.EncodeToString(part)
		off += int64(len(part))
		b.mu.Lock()
		t.sent = off
		b.mu.Unlock()
		if !b.sendData(t, body) {
			return
		}
		if limit > 0 {
			rest := time.Second*time.Duration(len(part))/time.Duration(limit*1024) - time.Since(start)
			if rest > 0 {
				select {
				case <-t.ctx.Done():
					return
				case <-time.After(rest):
				}
			}
		}
	}
	if t.closeIO() != nil {
		b.fail(t, "Ошибка закрытия исходного файла.")
		return
	}
	b.mu.Lock()
	t.hashSent = true
	b.mu.Unlock()
	b.sendData(t, "h"+hex.EncodeToString(sum.Sum(nil)))
}
func (b *bulkLink) writeFile(t *bulkTransfer) {
	defer b.wg.Done()
	committed := false
	defer func() {
		t.closeIO()
		if !committed && t.finish != nil {
			t.finish(false)
		}
	}()
	sum := sha256.New()
	var written, ack int64
	buf := make([]byte, bulkChunk)
	for {
		var body string
		select {
		case <-t.ctx.Done():
			return
		case body = <-t.in:
		}
		if t.ctx.Err() != nil {
			return
		}
		if body[0] == 'h' {
			if written != t.offer.Size || body[1:] != hex.EncodeToString(sum.Sum(nil)) {
				b.fail(t, "Не совпали размер или SHA-256. Файл отклонён.")
				return
			}
			if t.closeIO() != nil {
				b.fail(t, "Не удалось завершить запись.")
				return
			}
			b.mu.Lock()
			if b.active != t || b.closed || t.ctx.Err() != nil {
				b.mu.Unlock()
				return
			}
			b.view.Phase = "saving"
			b.mu.Unlock()
			committed = true
			if t.finish != nil && t.finish(true) != nil {
				b.fail(t, "Не удалось сохранить файл.")
				return
			}
			b.mu.Lock()
			if b.active == t {
				b.stopLocked("received", "", "done")
			}
			b.mu.Unlock()
			return
		}
		number, encoded, ok := strings.Cut(body[1:], ":")
		want := min(int64(bulkChunk), t.offer.Size-written)
		if !ok || want <= 0 || number != strconv.FormatInt(written, 10) ||
			len(encoded) != base64.RawStdEncoding.EncodedLen(int(want)) {
			b.fail(t, "Неверный размер или порядок блоков.")
			return
		}
		n, err := base64.RawStdEncoding.Strict().Decode(buf, []byte(encoded))
		if err != nil || int64(n) != want {
			b.fail(t, "Повреждён блок файла.")
			return
		}
		if count, err := t.dst.Write(buf[:n]); err != nil || count != n {
			b.fail(t, "Не удалось записать файл. Проверьте свободное место.")
			return
		}
		sum.Write(buf[:n])
		written += int64(n)
		b.mu.Lock()
		if b.active != t {
			b.mu.Unlock()
			return
		}
		b.view.Done = written
		t.deadline = time.Now().Add(2 * time.Minute)
		if written-ack >= 4*bulkChunk || written == t.offer.Size {
			if !b.control(t.id, "k"+strconv.FormatInt(written, 10)) {
				b.stopLocked("failed", "Нет места в очереди подтверждений.", "error")
				b.mu.Unlock()
				return
			}
			ack = written
		}
		b.mu.Unlock()
	}
}
