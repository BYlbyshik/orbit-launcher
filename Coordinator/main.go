package main

import (
	"context"
	"crypto/tls"
	"errors"
	"flag"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"net/netip"
	"os"
	"os/signal"
	"sync/atomic"
	"syscall"
	"time"
)

type config struct {
	listen, cert, key string
	proxy             bool
	limits
}

func (c config) validate() error {
	host, _, err := net.SplitHostPort(c.listen)
	if err != nil {
		return errors.New("use -listen IP:port")
	}
	if (c.cert == "") != (c.key == "") {
		return errors.New("provide both -tls-cert and -tls-key")
	}
	ip, ipErr := netip.ParseAddr(host)
	if (c.cert == "" || c.proxy) && (ipErr != nil || !ip.IsLoopback()) {
		return errors.New("use a literal loopback address for plain HTTP or -proxy, or configure TLS for a public listener")
	}
	if c.bytes < maxMessage || c.messages < 1 || c.perBox < 1 || c.active < 1 || c.active > 100000 || c.perIP < 1 || c.rate < 1 || c.burst < 1 {
		return errors.New("positive capacities and rates required, maximum active requests 100000")
	}
	return nil
}

func (c config) server(ctx context.Context, x *exchange) *http.Server {
	var opened atomic.Int32
	return &http.Server{
		Addr: c.listen, Handler: x, BaseContext: func(net.Listener) context.Context { return ctx },
		ErrorLog:                     log.New(io.Discard, "", 0),
		DisableGeneralOptionsHandler: true,
		TLSConfig:                    &tls.Config{MinVersion: tls.VersionTLS12},
		ReadHeaderTimeout:            5 * time.Second, ReadTimeout: 12 * time.Second, WriteTimeout: 35 * time.Second,
		IdleTimeout: 45 * time.Second, MaxHeaderBytes: 8192,
		ConnState: func(conn net.Conn, state http.ConnState) {
			switch state {
			case http.StateNew:
				if opened.Add(1) > int32(c.active*2) {
					_ = conn.Close()
				}
			case http.StateClosed, http.StateHijacked:
				opened.Add(-1)
			}
		},
	}
}

func run(ctx context.Context, c config) error {
	if err := c.validate(); err != nil {
		return err
	}
	x := newExchange(c.limits, c.proxy)
	server := c.server(ctx, x)
	protocol := "http"
	if c.cert != "" {
		pair, err := tls.LoadX509KeyPair(c.cert, c.key)
		if err != nil {
			return errors.New("cannot load TLS certificate and private key")
		}
		server.TLSConfig.Certificates = []tls.Certificate{pair}
		protocol = "https"
	}
	listener, err := net.Listen("tcp", c.listen)
	if err != nil {
		return err
	}
	defer listener.Close()
	fmt.Printf("Orbit Coordinator v1 listening on %s://%s\n", protocol, listener.Addr())
	fmt.Println("No persistent mailbox storage. Press Ctrl+C to stop.")
	go x.run(ctx)
	exited := make(chan error, 1)
	go func() {
		if c.cert != "" {
			exited <- server.ServeTLS(listener, "", "")
		} else {
			exited <- server.Serve(listener)
		}
	}()
	select {
	case err := <-exited:
		return err
	case <-ctx.Done():
		shutdown, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		if err := server.Shutdown(shutdown); err != nil {
			_ = server.Close()
			return err
		}
		err := <-exited
		if errors.Is(err, http.ErrServerClosed) {
			return nil
		}
		return err
	}
}

func main() {
	c := config{limits: defaults()}
	flag.StringVar(&c.listen, "listen", "127.0.0.1:8787", "IP:port (public addresses require TLS)")
	flag.StringVar(&c.cert, "tls-cert", "", "PEM certificate chain")
	flag.StringVar(&c.key, "tls-key", "", "PEM private key for HTTPS")
	flag.BoolVar(&c.proxy, "proxy", false, "require X-Orbit-Client-IP from an exclusive local reverse proxy")
	flag.IntVar(&c.bytes, "max-bytes", c.bytes, "maximum queued payload bytes across mailboxes")
	flag.IntVar(&c.messages, "max-messages", c.messages, "maximum queued envelopes across mailboxes")
	flag.IntVar(&c.perBox, "max-per-box", c.perBox, "maximum queued envelopes per mailbox")
	flag.IntVar(&c.active, "max-active", c.active, "maximum concurrent requests")
	flag.IntVar(&c.perIP, "active-per-ip", c.perIP, "maximum concurrent requests per source")
	flag.IntVar(&c.rate, "rate", c.rate, "sustained requests per second per source")
	flag.IntVar(&c.burst, "burst", c.burst, "request burst per source")
	version := flag.Bool("version", false, "print protocol version and exit")
	flag.Parse()
	if *version {
		fmt.Println(health)
		return
	}
	if flag.NArg() != 0 {
		flag.Usage()
		os.Exit(2)
	}
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	if err := run(ctx, c); err != nil {
		fmt.Fprintln(os.Stderr, "Orbit Coordinator:", err)
		os.Exit(1)
	}
}
