package main

import (
	"context"
	"crypto/hmac"
	"crypto/sha3"
	"encoding/base32"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"net"
	"net/netip"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"time"

	"golang.org/x/net/proxy"
)

const onionReady = "orbit-onion-v1-ready"

// Onion is a relayed transport. Only the local, explicitly chosen SOCKS
// endpoint sees the v3 hostname. Orbit never resolves it through system DNS.
func onionSOCKS(s string) (string, error) {
	s = strings.TrimSpace(s)
	if s == "" {
		s = "127.0.0.1:9050"
	}
	a, err := netip.ParseAddrPort(s)
	if err != nil || !a.Addr().IsLoopback() || a.Addr().Zone() != "" || a.Port() == 0 {
		return "", errors.New("для Tor нужен локальный SOCKS5, например 127.0.0.1:9050")
	}
	return a.String(), nil
}

func validOnion(s string) bool {
	if len(s) != 62 || !strings.HasSuffix(s, ".onion") || s != strings.ToLower(s) {
		return false
	}
	b, err := base32.StdEncoding.WithPadding(base32.NoPadding).DecodeString(strings.ToUpper(s[:56]))
	if err != nil || len(b) != 35 || b[34] != 3 {
		return false
	}
	// Tor rend-spec ONIONADDRESS. Verify the v3 version and both checksum bytes.
	preimage := append([]byte(".onion checksum"), b[:32]...)
	check := sha3.Sum256(append(preimage, 3))
	return hmac.Equal(b[32:34], check[:2])
}

// Accept only an explicitly configured local executable, never a command
// line from the invitation, a system PATH search, or an executable URL.
func onionProgram(setting string) (string, error) {
	if runtime.GOOS != "windows" {
		return "", errors.New("создать временную onion-службу может клиент Windows")
	}
	path := strings.TrimSpace(setting)
	if path == "" {
		exe, e := os.Executable()
		if e != nil {
			return "", e
		}
		path = filepath.Join(filepath.Dir(exe), "tor.exe")
	}
	local := func(p string) bool {
		return filepath.IsAbs(p) && len(filepath.VolumeName(p)) == 2 && !strings.Contains(p[2:], ":") && strings.EqualFold(filepath.Base(p), "tor.exe")
	}
	if !local(path) {
		return "", errors.New("нужен абсолютный путь к локальному tor.exe")
	}
	path, e := filepath.EvalSymlinks(path)
	if e != nil || !local(path) {
		return "", errors.New("tor.exe не найден. Укажите файл из Tor Expert Bundle")
	}
	f, e := os.Stat(path)
	if e != nil || !f.Mode().IsRegular() {
		return "", errors.New("tor.exe должен быть обычным файлом")
	}
	return path, nil
}

func onionArgs(dir, addr string) []string {
	return []string{
		"-f", filepath.Join(dir, "torrc"),
		"--DataDirectory", filepath.Join(dir, "data"),
		"--ClientOnly", "1", "--SocksPort", "0", "--ControlPort", "0",
		"--RunAsDaemon", "0", "--__OwningControllerProcess", strconv.Itoa(os.Getpid()),
		"--HiddenServiceDir", filepath.Join(dir, "service"),
		"--HiddenServiceVersion", "3", "--HiddenServicePort", "443 " + addr,
	}
}

// The process and state directory belong to this session alone. Passing
// a private torrc avoids picking up the user's existing services.
func (w *wire) serveOnion(setting string, exchange func(string) (string, error)) error {
	path, e := onionProgram(setting)
	if e != nil {
		return e
	}
	ln, e := net.Listen("tcp4", "127.0.0.1:0")
	if e != nil {
		return e
	}
	defer ln.Close()
	ctx, cancel := context.WithCancel(w.ctx)
	context.AfterFunc(ctx, func() { ln.Close() })
	ok := false
	defer func() {
		if !ok {
			cancel()
		}
	}()
	dir, e := os.MkdirTemp("", "orbit-onion-")
	if e != nil {
		return e
	}
	cleanup := func() {
		// Remove only our freshly created directory, rooted in its parent.
		root, err := os.OpenRoot(filepath.Dir(dir))
		if err == nil {
			defer root.Close()
			err = root.RemoveAll(filepath.Base(dir))
		}
		if err != nil {
			w.note("Tor • временный каталог не удалось удалить")
		}
	}
	if e = os.WriteFile(filepath.Join(dir, "torrc"), []byte("# Temporary Orbit session\n"), 0600); e != nil {
		cleanup()
		return e
	}
	cmd := exec.CommandContext(ctx, path, onionArgs(dir, ln.Addr().String())...)
	cmd.Dir = dir
	if e = cmd.Start(); e != nil {
		cleanup()
		return errors.New("не удалось запустить tor.exe. Проверьте путь и комплект библиотек")
	}
	go func() {
		_ = cmd.Wait()
		if ctx.Err() == nil {
			w.fail(errors.New("процесс временной onion-службы завершился"))
		}
		cancel()
		cleanup()
	}()
	w.note("Tor • запущен отдельный процесс, ожидаем локальный адрес службы")
	start := time.Now()
	var host string
	for {
		if ctx.Err() != nil {
			return errors.New("Tor остановлен до создания адреса службы")
		}
		b, err := os.ReadFile(filepath.Join(dir, "service", "hostname"))
		if err == nil && validOnion(strings.TrimSpace(string(b))) {
			host = strings.TrimSpace(string(b))
			break
		}
		if time.Since(start) > 45*time.Second {
			return errors.New("Tor не создал адрес onion v3 за 45 с")
		}
		delay(ctx, 150*time.Millisecond)
	}
	w.note("Tor • адрес создан, публикация в сети ещё не подтверждена")
	exchanged := make(chan error, 1)
	go func() {
		reply, err := exchange(host)
		if err == nil && reply != onionReady {
			err = errors.New("некорректный ответ для Tor")
		}
		exchanged <- err
	}()
	select {
	case <-ctx.Done():
		return errors.New("Tor остановлен до обмена приглашениями")
	case err := <-exchanged:
		if err != nil {
			return err
		}
	}
	w.note("Tor • ожидание входящего потока через onion-службу")
	if e = w.acceptOnion(ctx, ln, host); e != nil {
		return e
	}
	ok = true
	return nil
}

func (w *wire) acceptOnion(ctx context.Context, ln net.Listener, host string) error {
	for {
		conn, err := ln.Accept()
		if err != nil {
			return err
		}
		if err = w.onionChannel(ctx, conn, host); err == nil {
			return nil
		}
		if ctx.Err() != nil {
			return ctx.Err()
		}
		w.note("Tor • постороннее или оборванное подключение отклонено")
	}
}

func (w *wire) directOnion(setting string, exchange func(string) (string, error)) error {
	if w.ctx.Err() != nil {
		return w.ctx.Err()
	}
	if w.side == 0 {
		return w.serveOnion(setting, exchange)
	}
	endpoint, e := onionSOCKS(setting)
	if e != nil {
		return e
	}
	host, e := exchange(onionReady)
	if e != nil {
		return e
	}
	if !validOnion(host) {
		return errors.New("ожидался корректный адрес службы onion v3")
	}
	dial, e := proxy.SOCKS5("tcp", endpoint, nil, &net.Dialer{Timeout: 5 * time.Second})
	if e != nil {
		return e
	}
	cd, ok := dial.(proxy.ContextDialer)
	if !ok {
		return errors.New("локальный SOCKS5 не поддерживает отмену")
	}
	// Tor can assign its hostname before publishing the descriptor. Retry
	// short-lived routing failures, but never fall back to an Internet socket.
	for n := 1; n <= 12; n++ {
		w.note(fmt.Sprintf("Tor • соединение через локальный SOCKS5, попытка %d", n))
		attempt, stop := context.WithTimeout(w.ctx, 25*time.Second)
		conn, err := cd.DialContext(attempt, "tcp", net.JoinHostPort(host, "443"))
		stop()
		if err == nil {
			if err = w.onionChannel(w.ctx, conn, host); err == nil {
				return nil
			}
			if errors.Is(err, errOnionPeer) {
				return err
			}
		}
		if n < 12 && !delay(w.ctx, 3*time.Second) {
			return w.ctx.Err()
		}
	}
	return errors.New("Tor не установил связь. Проверьте локальный SOCKS5 и доступность onion-службы")
}

var errOnionPeer = errors.New("Tor • не подтверждён секрет пары")

// Bind the stream to both random nonces, the expected service and the
// session ID before letting a connection claim the session.
func (w *wire) onionAuth(conn net.Conn, host string) error {
	// Only the key derived after exchange proves possession of a private
	// key. The bootstrap value in Config.Secret is public.
	if w.c.direct == nil || len(w.c.direct.key) != 64 {
		return errOnionPeer
	}
	key := w.c.direct.key
	nonce := unique(16)
	var r [32]byte
	if _, e := io.WriteString(conn, nonce); e != nil {
		return e
	}
	if _, e := io.ReadFull(conn, r[:]); e != nil {
		return e
	}
	a, b := nonce, string(r[:])
	if w.side == 1 {
		a, b = b, a
	}
	label := "onion/v1/" + host + "/" + w.p.ID + "/" + a + b + "/"
	var proof [64]byte
	if _, e := io.WriteString(conn, mac(key, label+strconv.Itoa(w.side))); e != nil {
		return e
	}
	if _, e := io.ReadFull(conn, proof[:]); e != nil {
		return e
	}
	if !hmac.Equal(proof[:], []byte(mac(key, label+strconv.Itoa(1-w.side)))) {
		return errOnionPeer
	}
	return nil
}

func (w *wire) onionChannel(ctx context.Context, conn net.Conn, host string) error {
	closeConn := func() { conn.Close() }
	stop := context.AfterFunc(ctx, closeConn)
	reject := func(err error) error { stop(); closeConn(); return err }
	if err := conn.SetDeadline(time.Now().Add(15 * time.Second)); err != nil {
		return reject(err)
	}
	if err := w.onionAuth(conn, host); err != nil {
		return reject(err)
	}
	if err := conn.SetDeadline(time.Time{}); err != nil {
		return reject(err)
	}
	w.write = func(b []byte) error {
		if len(b) == 0 || len(b) > maxFrame {
			return errors.New("некорректный размер кадра Tor")
		}
		if err := conn.SetWriteDeadline(time.Now().Add(10 * time.Second)); err != nil {
			return err
		}
		_, err := conn.Write(append(binary.BigEndian.AppendUint16(nil, uint16(len(b))), b...))
		return err
	}
	w.reader(func() ([]byte, error) {
		var h [2]byte
		if _, e := io.ReadFull(conn, h[:]); e != nil {
			return nil, e
		}
		n := binary.BigEndian.Uint16(h[:])
		if n == 0 || n > maxFrame {
			return nil, errors.New("недопустимая длина входящего кадра Tor")
		}
		buf := make([]byte, n)
		_, e := io.ReadFull(conn, buf)
		return buf, e
	})
	w.note("Tor • проверка пары в потоке пройдена, ожидаем прикладной ответ")
	return nil
}
