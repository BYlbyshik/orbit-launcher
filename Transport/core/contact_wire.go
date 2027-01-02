package main

import (
	"bytes"
	"context"
	"crypto/aes"
	"crypto/cipher"
	"crypto/ecdh"
	"crypto/hkdf"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync/atomic"
	"time"
)

// A coordinator only sees opaque packets in two unguessable, directional
// mailboxes. The platform supplies the local secret and a peer key accepted
// out of band. Neither an identity nor a public key is learned from the server.
const contactMax = 65536

var (
	errContactURL  = errors.New("Укажите адрес HTTPS без пути, параметров и логина.")
	errContactKey  = errors.New("Проверьте код контакта и ключ устройства.")
	errContactHTTP = errors.New("Координатор недоступен. Проверьте адрес сервера, сертификат и подключение.")
	errContactBusy = errors.New("Координатор перегружен. Повторим подключение.")
	errContactMail = errors.New("Не удалось проверить ответ. Проверьте время и коды на обоих устройствах.")
)

// Keep server text, mailbox paths and raw headers out of the UI. Limit a
// remote hint to a single reasonable cooldown for this in-memory attempt.
type contactRetry struct{ delay time.Duration }

func (*contactRetry) Error() string { return errContactBusy.Error() }
func (*contactRetry) Unwrap() error { return errContactBusy }

func retryContactAfter(value string, now time.Time) error {
	value = strings.TrimSpace(value)
	var delay time.Duration
	if seconds, err := strconv.ParseUint(value, 10, 32); err == nil {
		delay = time.Duration(seconds) * time.Second
	} else if t, err := http.ParseTime(value); err == nil {
		delay = t.Sub(now)
	} else {
		return errContactBusy
	}
	if delay < 0 {
		return errContactBusy
	}
	return &contactRetry{delay: min(time.Hour, max(4*time.Second, delay))}
}

func contactOrigin(raw string) (string, error) {
	s := strings.TrimSpace(raw)
	u, err := url.Parse(s)
	if err != nil || len(s) > 2048 || strings.ContainsAny(s, "?#%\\") || u.User != nil || u.Hostname() == "" || u.Opaque != "" || u.Path != "" && u.Path != "/" || strings.HasSuffix(u.Host, ":") {
		return "", errContactURL
	}
	if p := u.Port(); p != "" {
		if n, err := strconv.ParseUint(p, 10, 16); err != nil || n == 0 {
			return "", errContactURL
		}
	}
	// No unencrypted coordination over the network, including the LAN.
	if u.Scheme != "https" && !(u.Scheme == "http" && net.ParseIP(u.Hostname()).IsLoopback()) {
		return "", errContactURL
	}
	return u.Scheme + "://" + u.Host, nil
}

func contactClient() *http.Client {
	// Some routes negotiate h2 but stall before the first response byte.
	// Use TLS with HTTP/1.1 from the start: retrying a mailbox POST can
	// duplicate a signal, and replaying a consuming GET can lose one.
	protocols := new(http.Protocols)
	protocols.SetHTTP1(true)
	return &http.Client{
		Timeout: 22 * time.Second,
		Transport: &http.Transport{
			DialContext:         (&net.Dialer{Timeout: 5 * time.Second, KeepAlive: 30 * time.Second}).DialContext,
			TLSHandshakeTimeout: 5 * time.Second, IdleConnTimeout: 45 * time.Second, MaxIdleConnsPerHost: 4,
			DisableCompression: true, Protocols: protocols, MaxResponseHeaderBytes: 8192,
		},
		CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
	}
}

// Never return server-supplied text, mailbox URLs or transport errors to the UI.
func contactHTTPDo(ctx context.Context, client *http.Client, address string, body []byte) ([]byte, error) {
	method := http.MethodGet
	if body != nil {
		if len(body) == 0 || len(body) > contactMax {
			return nil, errContactMail
		}
		method = http.MethodPost
	}
	health := body == nil && strings.HasSuffix(address, "/v1/health")
	diagnostics := diagnosticSink(ctx)
	for attempt := 0; ; attempt++ {
		var acquired atomic.Bool
		var phase diagnosticRequest
		try := phase.traced(ctx, &acquired)
		var cancel context.CancelFunc
		if health {
			try, cancel = context.WithTimeout(try, 7*time.Second)
		}
		data, err := contactHTTPAttempt(try, client, method, address, body)
		if err != nil && !errors.Is(err, errContactHTTP) && !errors.Is(err, errContactBusy) {
			diagnostics.add(phase.failure(err))
		}
		if cancel != nil {
			cancel()
		}
		if err == nil || errors.Is(err, errContactBusy) {
			return data, err
		}
		// Once a connection was assigned even a timed-out GET may have
		// consumed mail. Only the read-only health check is safe to repeat.
		var ne net.Error
		if attempt != 0 || ctx.Err() != nil || (!health && acquired.Load()) || !errors.As(err, &ne) || !ne.Timeout() {
			return nil, errContactHTTP
		}
		diagnostics.add(diagCoordRetry)
	}
}

// Raw network errors never leave contactHTTPDo.
func contactHTTPAttempt(ctx context.Context, client *http.Client, method, address string, body []byte) ([]byte, error) {
	req, err := http.NewRequestWithContext(ctx, method, address, bytes.NewReader(body))
	if err != nil {
		return nil, errContactHTTP
	}
	if body != nil {
		req.Header.Set("Content-Type", "application/octet-stream")
	}
	req.Header.Set("Cache-Control", "no-store")
	res, err := client.Do(req)
	if err != nil {
		return nil, err
	}
	defer res.Body.Close()
	sink := diagnosticSink(ctx)
	sink.record(diagCoordHttp, res.StatusCode)
	switch res.StatusCode {
	case http.StatusNoContent:
		return nil, nil
	case http.StatusTooManyRequests, http.StatusServiceUnavailable:
		return nil, retryContactAfter(res.Header.Get("Retry-After"), time.Now())
	case http.StatusOK:
		if body == nil {
			data, err := io.ReadAll(io.LimitReader(res.Body, contactMax+1))
			if err != nil {
				return nil, err
			}
			if len(data) > 0 && len(data) <= contactMax {
				return data, nil
			}
		}
	}
	return nil, errContactHTTP
}

func contactHealth(parent context.Context, client *http.Client, origin string) error {
	ctx, cancel := context.WithTimeout(parent, 14*time.Second)
	defer cancel()
	b, err := contactHTTPDo(ctx, client, origin+"/v1/health", nil)
	if err != nil {
		return err
	}
	if strings.TrimSpace(string(b)) != "orbit-coordinator/1" {
		diagnosticSink(parent).add(diagCoordIncompatible)
		return errors.New("По этому адресу нет совместимого координатора Orbit.")
	}
	return nil
}

func contactPrivate(secret string) (*ecdh.PrivateKey, error) {
	b, err := base64.StdEncoding.Strict().DecodeString(secret)
	if err != nil || len(b) != 32 || len(secret) != 44 || bytes.Equal(b, make([]byte, 32)) {
		return nil, errContactKey
	}
	return ecdh.X25519().NewPrivateKey(b)
}

type contactBox struct {
	address string
	cipher.AEAD
}

type contactPair struct {
	send, recv contactBox
	leader     bool
}

func contactKeys(r contactRequest) (contactPair, error) {
	var p contactPair
	sk, err := contactPrivate(r.Secret)
	pub, decErr := base64.StdEncoding.Strict().DecodeString(r.Key)
	self, a := hex.DecodeString(r.Self)
	peer, b := hex.DecodeString(r.Peer)
	if err != nil || decErr != nil || len(r.Key) != 44 || len(pub) != 32 || a != nil || b != nil || len(self) != 32 || len(peer) != 32 || bytes.Equal(self, peer) || bytes.Equal(sk.PublicKey().Bytes(), pub) {
		return p, errContactKey
	}
	pk, err := ecdh.X25519().NewPublicKey(pub)
	if err != nil {
		return p, errContactKey
	}
	shared, err := sk.ECDH(pk)
	if err != nil {
		return p, errContactKey
	}
	p.leader = bytes.Compare(self, peer) < 0
	// Both fixed-size ID + public key bindings are part of the KDF. Changing
	// either contact card therefore changes both addresses and both keys.
	left, right := append(self, sk.PublicKey().Bytes()...), append(peer, pub...)
	out, in := &p.send, &p.recv
	if !p.leader {
		left, right = right, left
		out, in = in, out
	}
	salt := sha256.Sum256(append(left, right...))
	for direction, box := range []*contactBox{out, in} {
		label := "Orbit/contact/v1/" + strconv.Itoa(direction) + "/"
		id, err := hkdf.Key(sha256.New, shared, salt[:], label+"mailbox", 32)
		if err != nil {
			return p, errContactKey
		}
		key, err := hkdf.Key(sha256.New, shared, salt[:], label+"signal", 32)
		if err != nil {
			return p, errContactKey
		}
		block, err := aes.NewCipher(key)
		if err != nil {
			return p, errContactKey
		}
		box.address = hex.EncodeToString(id)
		box.AEAD, err = cipher.NewGCMWithRandomNonce(block)
		if err != nil {
			return p, errContactKey
		}
	}
	return p, nil
}

type contactPacket struct {
	Kind, Nonce, Echo, Data, Platform string
	Seq                               uint64
	At                                int64
}

// A packet is fresh only for its particular attempt. The clock check limits
// stale knocks after a restart. No offer or answer is accepted on time alone.
type contactSequence struct {
	seq uint64
	at  int64
}
type contactHistory map[string]contactSequence

func (b contactBox) encode(packet contactPacket) []byte {
	return b.Seal(nil, nil, pack(packet), []byte(b.address))
}

func (b contactBox) decode(data []byte, seen contactHistory, now int64) (m contactPacket, err error) {
	return b.decodeBounded(data, seen, now, 15000)
}

func (b contactBox) decodeBounded(data []byte, seen contactHistory, now int64, limit int) (m contactPacket, err error) {
	if len(data) <= b.Overhead() || len(data) > contactMax {
		return m, errContactMail
	}
	raw, err := b.Open(nil, nil, data, []byte(b.address))
	if err != nil || json.Unmarshal(raw, &m) != nil || len(m.Nonce) != 32 || m.Seq == 0 || m.At < now-300 || m.At > now+300 || len(m.Data) > limit {
		return m, errContactMail
	}
	if _, err := hex.DecodeString(m.Nonce); err != nil {
		return m, errContactMail
	}
	if m.Seq <= seen[m.Nonce].seq {
		return contactPacket{}, nil
	}
	if len(seen) >= 256 {
		for nonce, s := range seen {
			if s.at < now-300 {
				delete(seen, nonce)
			}
		}
		if len(seen) >= 256 {
			return m, errContactMail
		}
	}
	seen[m.Nonce] = contactSequence{m.Seq, m.At}
	return m, nil
}
