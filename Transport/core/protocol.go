package main

import (
	"context"
	"crypto/aes"
	"crypto/cipher"
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"strconv"
	"strings"
	"time"
)

const maxFrame = 8192
const ackLimit = 3 * time.Second

type Config struct {
	Compact                    bool
	ExtendedICE                bool
	Extra                      string
	direct                     *directLink
	route                      *directRoute // local only, never supplied by a peer
	Host                       string
	Port                       int
	Secret, Pin                string
	Stun, Turn, User, Password string
	Mode                       string
	Count                      int
}
type Plan struct {
	ID, Mode string
	Count    int
}
type Packet struct{ From, Type, ID, Text string }

func unique(n int) string {
	b := make([]byte, n)
	if _, err := rand.Read(b); err != nil {
		panic(err)
	}
	return hex.EncodeToString(b)
}
func hash(s string) string { return fmt.Sprintf("%x", sha256.Sum256([]byte(s))) }
func mac(key, label string) string {
	m := hmac.New(sha256.New, []byte(key))
	m.Write([]byte("orbit-lab/1/" + label))
	return hex.EncodeToString(m.Sum(nil))
}
func seal(key string) cipher.AEAD {
	k := sha256.Sum256([]byte("orbit-lab/1/message/" + key))
	a, _ := aes.NewCipher(k[:])
	box, err := cipher.NewGCMWithRandomNonce(a)
	if err != nil {
		panic(err)
	}
	return box
}
func (c Config) address(offset int) string {
	return net.JoinHostPort(c.Host, strconv.Itoa(c.Port+offset))
}
func (c Config) check() error {
	if len(c.Secret) < 24 || len(c.Secret) > 160 {
		return errors.New("Используйте ключ пары, выданный сервером (от 24 символов)")
	}
	if c.Host == "" || strings.ContainsAny(c.Host, "/\\@ ?#\r\n") || c.Port < 1 || c.Port > 65533 {
		return errors.New("Нужны адрес узла без схемы и порт от 1 до 65533")
	}
	if c.Pin != "" {
		if b, e := hex.DecodeString(c.Pin); e != nil || len(b) != 32 {
			return errors.New("Отпечаток сертификата содержит 64 шестнадцатеричные цифры")
		}
	}
	if c.Count < 1 || c.Count > 100 {
		return errors.New("Размер серии от 1 до 100")
	}
	return nil
}
func (c Config) secure() *tls.Config {
	t := &tls.Config{ServerName: c.Host, MinVersion: tls.VersionTLS13}
	if c.Pin != "" {
		// Explicit trust in the exact out-of-band certificate. No accept-all mode.
		t.InsecureSkipVerify = true
		t.VerifyConnection = func(cs tls.ConnectionState) error {
			if len(cs.PeerCertificates) == 0 {
				return errors.New("нет сертификата")
			}
			leaf := cs.PeerCertificates[0]
			if !strings.EqualFold(hash(string(leaf.Raw)), c.Pin) {
				return errors.New("отпечаток сертификата не совпал")
			}
			roots := x509.NewCertPool()
			roots.AddCert(leaf)
			_, e := leaf.Verify(x509.VerifyOptions{Roots: roots, DNSName: c.Host})
			return e
		}
	}
	return t
}
func (c Config) httpClient(h2 bool) *http.Client {
	t := &http.Transport{TLSClientConfig: c.secure(), ForceAttemptHTTP2: h2, IdleConnTimeout: 15 * time.Second, MaxIdleConnsPerHost: 4}
	if !h2 {
		t.TLSNextProto = map[string]func(string, *tls.Conn) http.RoundTripper{}
	}
	return &http.Client{Transport: t, Timeout: 9 * time.Second, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
}
func (c Config) call(ctx context.Context, h *http.Client, route, auth string, b []byte, version int) ([]byte, error) {
	method := "GET"
	if b != nil {
		method = "POST"
	}
	r, e := http.NewRequestWithContext(ctx, method, "https://"+c.address(0)+route, strings.NewReader(string(b)))
	if e != nil {
		return nil, e
	}
	r.Header.Set("Authorization", "Bearer "+auth)
	resp, e := h.Do(r)
	if e != nil {
		return nil, e
	}
	defer resp.Body.Close()
	if version != 0 && resp.ProtoMajor != version {
		return nil, fmt.Errorf("ожидался HTTP/%d, получен %s", version, resp.Proto)
	}
	if resp.StatusCode != 200 {
		return nil, fmt.Errorf("узел %s • %s", route, resp.Status)
	}
	return io.ReadAll(io.LimitReader(resp.Body, 65536))
}
func (c Config) ctrl(ctx context.Context, h *http.Client, route string, b []byte) ([]byte, error) {
	return c.call(ctx, h, route, mac(c.Secret, "control"), b, 1)
}
func pack(v any) []byte {
	b, e := json.Marshal(v)
	if e != nil {
		panic(e)
	}
	return b
}
func delay(ctx context.Context, d time.Duration) bool {
	select {
	case <-ctx.Done():
		return false
	case <-time.After(d):
		return true
	}
}
func routeKey(secret string, p Plan, side int) string {
	return mac(secret, p.ID+"/"+p.Mode+"/"+strconv.Itoa(side))
}
func modes(c Config) []string {
	a := []string{"wss", "https", "h2", "h3", "quic", "tcp", "udp", "punch", "rtc", "rtc-udp", "circuit"}
	if c.Stun != "" {
		a = append(a, "rtc-stun")
	}
	if c.Turn != "" && c.User != "" && c.Password != "" {
		a = append(a, "rtc-turn")
	}
	return a
}
