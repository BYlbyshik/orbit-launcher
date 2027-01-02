package main

import (
	"context"
	"crypto/hmac"
	"errors"
	"runtime"
	"time"
)

var (
	errContactLost = errors.New("Прямая связь прервалась. Восстанавливаем соединение.")
	errContactPath = errors.New("Не удалось установить прямую связь. Проверьте UDP и настройки STUN.")
	errContactMode = errors.New("Настройки различаются. Для связи через интернет включите STUN на обоих устройствах.")
)

type contactAttempt struct {
	*contactLink
	room             bool
	nonce, peerNonce string
	seq              uint64
}

func (c *contactLink) run() {
	defer c.client.CloseIdleConnections()
	delay := 3 * time.Second
	for c.ctx.Err() == nil {
		c.panel.contactDiagnostics.add(diagDirectStart)
		a := contactAttempt{contactLink: c, nonce: unique(16)}
		err := a.connect()
		if c.ctx.Err() != nil {
			return
		}
		c.panel.contactDiagnostics.connectionError(err)
		if err == errContactLost {
			delay = 2 * time.Second
		}
		wait := delay
		var retry *contactRetry
		if errors.As(err, &retry) {
			wait = max(wait, retry.delay)
		} else if errors.Is(err, errContactBusy) {
			wait = max(wait, 20*time.Second)
		}
		c.update("error", err.Error(), "", "")
		c.panel.contactDiagnostics.add(diagCoordRetry)
		if c.command("stop", "") != nil || !waitContact(c.ctx, wait) {
			return
		}
		delay = min(30*time.Second, 2*delay)
	}
}

func (a *contactAttempt) post(ctx context.Context, kind, data string) error {
	a.seq++
	packet := contactPacket{Kind: kind, Nonce: a.nonce, Echo: a.peerNonce, Seq: a.seq, At: time.Now().Unix(), Data: data, Platform: runtime.GOOS}
	box := a.pair.send
	timeout, cancel := context.WithTimeout(ctx, 7*time.Second)
	defer cancel()
	_, err := contactHTTPDo(timeout, a.client, a.server+"/v1/mail/"+box.address, box.encode(packet))
	return err
}

func (a *contactAttempt) next(ctx context.Context) (contactPacket, error) {
	before := time.Now()
	box := a.pair.recv
	data, err := contactHTTPDo(ctx, a.client, a.server+"/v1/mail/"+box.address+"?wait=15", nil)
	if ctx.Err() != nil {
		return contactPacket{}, errContactPath
	}
	if err != nil {
		return contactPacket{}, err
	}
	if data == nil {
		// A misconfigured server returning an instant 204 must not cause a spin.
		if time.Since(before) < time.Second {
			return contactPacket{}, errContactHTTP
		}
		return contactPacket{}, nil
	}
	if a.room {
		// Targeted OG3/GA3 cards wrap the compact direct offer and its signature.
		return box.decodeBounded(data, a.seen, time.Now().Unix(), 28000)
	}
	return box.decode(data, a.seen, time.Now().Unix())
}

func (a *contactAttempt) receive(ctx context.Context, kind string) (contactPacket, error) {
	for i := 0; i < 64; i++ {
		m, err := a.next(ctx)
		if err != nil {
			return contactPacket{}, err
		}
		if m.Kind == kind && m.Echo == a.nonce && m.Nonce == a.peerNonce {
			return m, nil
		}
	}
	return contactPacket{}, errContactMail
}

// Lower chat ID initiates. Both devices must show live possession of their
// contact keys before either accepts an SDP. Old queued knocks can at most
// elicit an acknowledgement, never a connection or a list of addresses.
func (a *contactAttempt) introduce() (string, error) {
	if a.pair.leader {
		for {
			if err := a.post(a.ctx, "hello", a.cfg.Mode); err != nil {
				return "", err
			}
			for i := 0; i < 64; i++ {
				m, err := a.next(a.ctx)
				if err != nil {
					return "", err
				}
				if m.Kind == "" {
					break
				}
				if m.Kind == "ack" && m.Echo == a.nonce {
					if m.Data != a.cfg.Mode {
						return "", errContactMode
					}
					a.peerNonce = m.Nonce
					return "", nil
				}
			}
		}
	}
	for a.ctx.Err() == nil {
		m, err := a.next(a.ctx)
		if err != nil {
			return "", err
		}
		if m.Kind == "hello" && m.Echo == "" {
			if m.Nonce != a.peerNonce {
				a.peerNonce, a.nonce, a.seq = m.Nonce, unique(16), 0
			}
			if err := a.post(a.ctx, "ack", a.cfg.Mode); err != nil {
				return "", err
			}
			if m.Data != a.cfg.Mode {
				return "", errContactMode
			}
		}
		if m.Kind == "offer" && m.Nonce == a.peerNonce && m.Echo == a.nonce {
			return m.Data, nil
		}
	}
	return "", context.Canceled
}

func (a *contactAttempt) sendCode(ctx context.Context, stage string) error {
	p := a.panel
	for {
		p.mu.Lock()
		running, x := p.view.Running, p.exchange
		p.mu.Unlock()
		if !running {
			return errContactPath
		}
		if x.Stage == stage && x.Code != "" {
			return a.post(ctx, stage, x.Code)
		}
		if !waitContact(ctx, 80*time.Millisecond) {
			return errContactPath
		}
	}
}

func (a *contactAttempt) exchange(offer string) error {
	ctx, cancel := context.WithTimeout(a.ctx, 40*time.Second)
	defer cancel()
	if !a.pair.leader {
		if err := a.command("answer", offer); err != nil {
			return err
		}
		return a.sendCode(ctx, "answer")
	}
	if err := a.command("offer", ""); err != nil {
		return err
	}
	if err := a.sendCode(ctx, "offer"); err != nil {
		return err
	}
	answer, err := a.receive(ctx, "answer")
	if err != nil {
		return err
	}
	return a.command("finish", answer.Data)
}

func (a *contactAttempt) waitOnline() (*extensionPort, string, error) {
	ctx, cancel := context.WithTimeout(a.ctx, 38*time.Second)
	defer cancel()
	p := a.panel
	for {
		p.mu.Lock()
		if groupCodeMatches(p.Engine) && p.direct != nil && p.ext.Capable && p.direct.key != "" {
			x, secret := p.ext, p.direct.key
			p.mu.Unlock()
			return x, secret, nil
		}
		running := p.view.Running
		p.mu.Unlock()
		if !running || !waitContact(ctx, 100*time.Millisecond) {
			return nil, "", errContactPath
		}
	}
}

// Authenticate this particular *direct* transcript with both contact keys.
// A server acknowledgement, chat name or short display code is insufficient.
func (a *contactAttempt) confirm(x *extensionPort, secret string) (string, error) {
	ctx, cancel := context.WithTimeout(a.ctx, 25*time.Second)
	defer cancel()
	proof := func(own, peer, platform string) string {
		return mac(secret, "contact/v1/"+own+"/"+peer+"/"+platform)
	}
	if err := a.post(ctx, "proof", proof(a.nonce, a.peerNonce, runtime.GOOS)); err != nil {
		return "", err
	}
	m, err := a.receive(ctx, "proof")
	if err != nil {
		return "", err
	}
	if m.Platform != "android" && m.Platform != "windows" || !hmac.Equal([]byte(m.Data), []byte(proof(a.peerNonce, a.nonce, m.Platform))) {
		return "", errContactMail
	}
	p := a.panel
	p.muPanel.Lock()
	p.mu.Lock()
	valid := p.contact == a.contactLink && p.ext == x && groupCodeMatches(p.Engine) && x.Capable && !x.LocalOK
	p.mu.Unlock()
	req := extensionRequest{event: extensionEvent{Lane: "confirm"}, result: make(chan error, 1)}
	if valid {
		select {
		case x.tx <- req:
		default:
			valid = false
		}
	}
	p.muPanel.Unlock()
	if !valid {
		return "", errContactPath
	}
	select {
	case err := <-req.result:
		if err != nil {
			return "", errContactPath
		}
	case <-x.ctx.Done():
		return "", errContactPath
	case <-ctx.Done():
		return "", errContactPath
	}
	for {
		p.mu.Lock()
		ready := p.ext == x && groupCodeMatches(p.Engine) && x.ready()
		p.mu.Unlock()
		if ready {
			return m.Platform, nil
		}
		if x.ctx.Err() != nil || !waitContact(ctx, 80*time.Millisecond) {
			return "", errContactPath
		}
	}
}

func (a *contactAttempt) connect() error {
	if err := contactHealth(a.ctx, a.client, a.server); err != nil {
		return err
	}
	a.panel.contactDiagnostics.add(diagDirectWait)
	a.update("waiting", "Ждём контакт. Оба устройства должны выбрать друг друга и один сервер.", "", "")
	offer, err := a.introduce()
	if err != nil {
		return err
	}
	a.panel.contactDiagnostics.add(diagDirectConnect)
	a.update("connecting", "Устанавливаем прямое соединение…", "", "")
	if err := a.exchange(offer); err != nil {
		return err
	}
	x, secret, err := a.waitOnline()
	if err != nil {
		return err
	}
	a.panel.contactDiagnostics.add(diagDirectVerify)
	a.update("connecting", "Проверяем ключи контакта и сеанса…", "", "")
	platform, err := a.confirm(x, secret)
	if err != nil {
		return err
	}
	// The coordinator is no longer needed while this session is active.
	a.client.CloseIdleConnections()
	a.panel.contactDiagnostics.add(diagDirectOnline)
	a.update("online", "На связи", x.Session, platform)
	ticker := time.NewTicker(2 * time.Second)
	defer ticker.Stop()
	paused := false
	for {
		select {
		case <-a.ctx.Done():
			return context.Canceled
		case <-x.ctx.Done():
			return errContactLost
		case <-ticker.C:
			p := a.panel
			p.mu.Lock()
			alive, suspended := p.ext == x && p.view.Online, p.view.Paused
			p.mu.Unlock()
			if !alive {
				return errContactLost
			}
			if suspended != paused {
				paused = suspended
				if paused {
					a.panel.contactDiagnostics.add(diagPeerPaused)
					a.update("connecting", "Проверяем доступность собеседника…", "", "")
				} else {
					a.panel.contactDiagnostics.add(diagPeerRestored)
					a.update("online", "На связи", x.Session, platform)
				}
			}
		}
	}
}
