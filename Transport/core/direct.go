package main

import (
	"bytes"
	"compress/zlib"
	"context"
	"crypto/ecdh"
	"crypto/hkdf"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"strconv"
	"strings"
	"time"
)

// Only public information goes into an invitation. The private key remains on
// its originating device. Compare the locally derived fingerprint out of band.
type directCard struct {
	ID, Mode, Device, Public, Payload string
	Answer                            bool
}
type directLink struct {
	compact   bool
	secretKey *ecdh.PrivateKey
	offer     directCard
	answer    directCard
	reply     chan directCard
	side      int
	key       string
}
type directDisplay struct {
	expires          time.Time
	RemainingSeconds int
	Code, Stage      string
}

// Only these fixed, non-sensitive errors are safe to display in the UI.
var (
	errInvalidCard    = errors.New("Неверный код. Скопируйте его целиком и проверьте тип.")
	errWrongOffer     = errors.New("Ответ от другого приглашения. Попросите ответ на текущий код.")
	errOwnCard        = errors.New("Это код вашего устройства. Введите код собеседника.")
	errExpiredOffer   = errors.New("Приглашение истекло. Создайте новое.")
	errNoOffer        = errors.New("Нет активного приглашения. Создайте новое.")
	errNeedInternet   = errors.New("Приглашение для режима «Через интернет». Выберите его и укажите STUN.")
	errNeedLocal      = errors.New("Приглашение для режима «По локальной сети». Выберите его и повторите.")
)

func commandIssue(action string, err error) string {
	switch err {
	case errInvalidSTUN, errInvalidCard, errWrongOffer, errOwnCard, errExpiredOffer, errNoOffer, errNeedInternet, errNeedLocal:
		return err.Error()
	}
	if action == "answer" || action == "finish" {
		return errInvalidCard.Error()
	}
	return "Проверьте режим и состояние соединения."
}

func failureState(phase, mode string, connected bool) string {
	if connected {
		return "Связь прервана"
	}
	switch phase {
	case "offer":
		return errExpiredOffer.Error()
	case "preparing":
		return "Не удалось подготовить соединение. Проверьте подключение к сети."
	}
	if mode == "direct-rtc" {
		return "Нет подходящего сетевого пути. Для разных сетей выберите «Через интернет» на обоих устройствах."
	}
	if mode == directSTUNMode {
		return "Нет подходящего сетевого пути. Проверьте доступность UDP и STUN с обеих сторон и обменяйтесь новыми кодами."
	}
	return "Нет соединения"
}

func validateDirectSDP(s string) error { return validateCandidateSDP(s, false) }
func validateCandidateSDP(s string, allowSTUN bool) error {
	bad := errors.New("для прямого WebRTC нужны только UDP-адреса устройств и один канал данных")
	candidates, media := 0, 0
	for _, line := range strings.Split(s, "\n") {
		line = strings.TrimSpace(line)
		if strings.HasPrefix(line, "m=") {
			media++
			if !strings.HasPrefix(line, "m=application ") {
				return bad
			}
		}
		if !strings.HasPrefix(line, "a=candidate:") {
			continue
		}
		fields := strings.Fields(line)
		if len(fields) < 8 || !strings.EqualFold(fields[2], "udp") || fields[6] != "typ" || (fields[7] != "host" && !(allowSTUN && fields[7] == "srflx")) || !net.ParseIP(fields[4]).IsGlobalUnicast() {
			return bad
		}
		port, err := strconv.Atoi(fields[5])
		if err != nil || port < 1024 || port > 65535 {
			return bad
		}
		candidates++
	}
	if candidates == 0 {
		return errors.New("нет доступных сетевых адресов для WebRTC")
	}
	if media != 1 || candidates > 32 {
		return bad
	}
	return nil
}
func directMode(m string) bool {
	return m == directSTUNMode || m == "direct-rtc" || m == "direct-udp" || m == "onion"
}
func (c directCard) encode() string {
	var buf bytes.Buffer
	writer := zlib.NewWriter(&buf)
	writer.Write(pack(c))
	writer.Close()
	prefix := "ORB2."
	if c.Answer {
		prefix = "ANS2."
	}
	return prefix + base64.RawURLEncoding.EncodeToString(buf.Bytes())
}
func parseCard(s string, answer bool) (directCard, error) {
	var c directCard
	fail := errors.New("Код неполный или повреждён. Скопируйте его целиком")
	s = cleanDirectCode(s)
	if strings.HasPrefix(s, compactOffer) || strings.HasPrefix(s, compactAnswer) {
		return parseCompact(s, answer)
	}
	p := "ORB2."
	if answer {
		p = "ANS2."
	}
	if !strings.HasPrefix(s, p) {
		return c, fmt.Errorf("Нужен код, начинающийся с %s или %s3.", p, p[:3])
	}
	if len(s) > 15000 {
		return c, fail
	}
	buf, err := base64.RawURLEncoding.Strict().DecodeString(s[len(p):])
	if err != nil {
		return c, fail
	}
	compressed := bytes.NewReader(buf)
	zr, err := zlib.NewReader(compressed)
	if err != nil {
		return c, fail
	}
	defer zr.Close()
	data, err := io.ReadAll(io.LimitReader(zr, 32769))
	if err != nil || len(data) > 32768 || compressed.Len() != 0 || json.Unmarshal(data, &c) != nil || c.Answer != answer || !directMode(c.Mode) || c.Payload == "" {
		return c, fail
	}
	for v, n := range map[string]int{c.ID: 12, c.Device: 8, c.Public: 32} {
		if b, err := hex.DecodeString(v); err != nil || len(b) != n {
			return c, fail
		}
	}
	if len(c.ID) != 24 || len(c.Device) != 16 || len(c.Public) != 64 || compactMode(c.Mode) && !validCompactPayload(c) {
		return c, fail
	}
	return c, nil
}
func (d *directLink) derive() error {
	peer := d.answer.Public
	if d.side == 1 {
		peer = d.offer.Public
	}
	b, err := hex.DecodeString(peer)
	if err != nil {
		return err
	}
	k, err := ecdh.X25519().NewPublicKey(b)
	if err != nil {
		return err
	}
	shared, err := d.secretKey.ECDH(k)
	if err != nil {
		return errors.New("недопустимый ключ собеседника")
	}
	transcript := sha256.Sum256(pack([]directCard{d.offer, d.answer}))
	key, err := hkdf.Key(sha256.New, shared, transcript[:], "Orbit Network Lab / direct v2", 32)
	if err == nil {
		d.key = hex.EncodeToString(key)
	}
	return err
}
func (e *Engine) directInfo() directDisplay {
	e.mu.Lock()
	defer e.mu.Unlock()
	x := e.exchange
	if left := time.Until(x.expires); left > 0 {
		x.RemainingSeconds = int((left + time.Second - 1) / time.Second)
	}
	return x
}
func (e *Engine) showDirect(stage, code, status string, until time.Time) {
	e.mu.Lock()
	defer e.mu.Unlock()
	e.exchange = directDisplay{Code: code, Stage: stage, expires: until}
	if status != "" {
		e.view.State = status
	}
}
func (e *Engine) finishDirect(s string) error {
	c, err := parseCard(s, true)
	if err != nil {
		return err
	}
	e.mu.Lock()
	defer e.mu.Unlock()
	d := e.direct
	if d == nil || d.side != 0 || e.exchange.Stage != "offer" || !e.view.Running {
		if e.view.State == errExpiredOffer.Error() {
			return errExpiredOffer
		}
		return errNoOffer
	}
	if !e.exchange.expires.IsZero() && !time.Now().Before(e.exchange.expires) {
		return errExpiredOffer
	}
	if c.ID != d.offer.ID || c.Mode != d.offer.Mode || d.compact != strings.HasPrefix(cleanDirectCode(s), compactAnswer) {
		return errWrongOffer
	}
	if c.Device == e.view.Device || c.Public == d.offer.Public {
		return errOwnCard
	}
	e.exchange = directDisplay{Stage: "checking"}
	e.view.State = "Код принят, проверяем путь"
	d.reply <- c
	return nil
}
func (e *Engine) startDirect(action string, c Config, msg string) error {
	if !directMode(c.Mode) {
		return errors.New("Выберите способ прямого соединения")
	}
	stunURI := ""
	if c.Mode == directSTUNMode {
		stunURI = strings.TrimSpace(c.Stun)
		if err := validateDirectSTUN(stunURI); err != nil {
			return err
		}
	}
	if c.Count == 0 {
		c.Count = 5
	}
	if c.Count < 1 || c.Count > 100 {
		return errors.New("Размер серии от 1 до 100")
	}
	if len(c.Extra) > 512 {
		return errors.New("Слишком длинная настройка")
	}
	k, err := ecdh.X25519().GenerateKey(rand.Reader)
	if err != nil {
		return err
	}
	peerKey := hex.EncodeToString(k.PublicKey().Bytes())
	d := &directLink{secretKey: k, reply: make(chan directCard, 1)}
	e.mu.Lock()
	id := e.view.Device
	e.mu.Unlock()
	if action == "offer" {
		d.compact = c.Compact && compactMode(c.Mode)
		d.offer = directCard{ID: unique(12), Device: id, Mode: c.Mode, Public: peerKey}
	} else {
		d.side = 1
		d.offer, err = parseCard(msg, false)
		if err != nil {
			return err
		}
		d.compact = strings.HasPrefix(cleanDirectCode(msg), compactOffer)
		if d.offer.Device == id {
			return errOwnCard
		}
		if c.Mode != d.offer.Mode {
			if d.offer.Mode == directSTUNMode {
				return errNeedInternet
			}
			if d.offer.Mode == "direct-rtc" {
				return errNeedLocal
			}
			return fmt.Errorf("Выберите режим приглашения: %s", d.offer.Mode)
		}
		d.answer = directCard{ID: d.offer.ID, Mode: c.Mode, Device: id, Public: peerKey, Answer: true}
	}
	// No server configuration or secrets from the relay tab are inherited here.
	c = Config{Mode: c.Mode, ExtendedICE: c.ExtendedICE && d.side == 1 && c.Mode == directSTUNMode, Stun: stunURI, Extra: strings.TrimSpace(c.Extra), Count: c.Count, Secret: hash("orbit/bootstrap/" + d.offer.ID + d.offer.Public), direct: d, route: c.route}
	e.stop()
	ctx, cancel := context.WithCancel(context.Background())
	e.cancel = cancel
	e.done = make(chan struct{})
	e.mu.Lock()
	e.direct = d
	e.view = View{Device: id}
	e.exchange = directDisplay{Stage: "preparing"}
	e.view.Running = true
	e.view.State = "Подготовка"
	e.view.Verify = ""
	e.mu.Unlock()
	go func() {
		defer close(e.done)
		r := e.session(ctx, c, Plan{d.offer.ID, c.Mode, 0}, d.side, false)
		e.mu.Lock()
		e.direct = nil
		e.view.State = failureState(e.exchange.Stage, c.Mode, r.Connected)
		if c.route != nil && e.exchange.Stage == "preparing" && !r.Connected {
			e.view.State = "Не удалось подготовить связь через выбранный адаптер. Проверьте его подключение и доступность UDP."
		}
		e.exchange = directDisplay{}
		e.view.Running = false
		e.view.Verify = ""
		e.mu.Unlock()
	}()
	return nil
}
func (e *Engine) openDirect(w *wire, r *Result, timer *time.Timer) error {
	d := w.c.direct
	exchange := func(local string) (string, error) {
		if len(local) == 0 || len(local) > 28000 {
			return "", errors.New("не удалось собрать адреса соединения")
		}
		if d.side == 0 {
			d.offer.Payload = local
			code, compact := compactEncode(d.offer, d.compact)
			if d.compact && !compact {
				w.note("Orbit 3 • для этого SDP используется код ORB2 без потери данных")
			}
			d.compact = compact
			if len(code) > 15000 {
				return "", errors.New("приглашение слишком большое")
			}
			e.showDirect("offer", code, "Ждём код ответа", r.Start.Add(6*time.Minute))
			w.note("Приглашение готово • ожидается ответ пользователя")
			before := time.Now()
			select {
			case <-w.ctx.Done():
				return "", w.ctx.Err()
			case d.answer = <-d.reply:
			}
			e.mu.Lock()
			r.ManualWaitMS = ms(time.Since(before))
			e.mu.Unlock()
			if err := d.derive(); err != nil {
				return "", err
			}
			grace := 30 * time.Second
			if w.p.Mode == "onion" {
				grace = 90 * time.Second
			}
			timer.Reset(grace)
			return d.answer.Payload, nil
		}
		d.answer.Payload = local
		code, compact := compactEncode(d.answer, d.compact)
		if compact != d.compact {
			return "", errors.New("не удалось сохранить формат приглашения")
		}
		if len(code) > 15000 {
			return "", errors.New("ответ слишком большой")
		}
		if err := d.derive(); err != nil {
			return "", err
		}
		e.showDirect("answer", code, "Передайте ответ собеседнику", time.Now().Add(3*time.Minute))
		w.note("Код ответа готов • ожидается подтверждение пути")
		timer.Reset(3 * time.Minute)
		return d.offer.Payload, nil
	}
	var err error
	switch w.p.Mode {
	case "direct-udp":
		err = w.directUDP(w.c.Extra, exchange)
	case "onion":
		err = w.directOnion(w.c.Extra, exchange)
	case "direct-rtc", directSTUNMode:
		w.diagnostics = e.diagnostics
		w.diagnostics.add(diagIceStart)
		if w.p.Mode == directSTUNMode {
			w.iceReport = func(stats directICEStats) {
				e.mu.Lock()
				r.ICE = &stats
				e.view.PathHint = stats.pathHint()
				e.mu.Unlock()
			}
			e.status("Собираем адреса через STUN")
		}
		w.exchange = exchange
		err = w.rtc()
	default:
		return errors.New("неизвестный режим")
	}
	if err != nil {
		return err
	}
	if d.key == "" {
		return errors.New("ключ сессии не согласован")
	}
	check := strings.ToUpper(mac(d.key, "verification")[:12])
	e.mu.Lock()
	e.view.Verify = check[:4] + " " + check[4:8] + " " + check[8:]
	e.mu.Unlock()
	e.showDirect("checking", "", "Проверяем собеседника", time.Time{})
	return nil
}
