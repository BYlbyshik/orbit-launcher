//go:build windows

package main

import (
	"context"
	"crypto/tls"
	"crypto/x509"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"sync/atomic"
	"testing"
	"time"
)

func TestCoordinatorRetryBeforeWrite(t *testing.T) {
	var dials, requests atomic.Int32
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		requests.Add(1)
		data, _ := io.ReadAll(r.Body)
		if string(data) != "test envelope" {
			t.Error("wrong request")
		}
		w.WriteHeader(http.StatusNoContent)
	}))
	defer server.Close()
	c := contactClient()
	defer c.CloseIdleConnections()
	tr := c.Transport.(*http.Transport)
	roots := x509.NewCertPool()
	roots.AddCert(server.Certificate())
	tr.TLSClientConfig = &tls.Config{RootCAs: roots}
	tr.TLSHandshakeTimeout = 350 * time.Millisecond
	dial := tr.DialContext
	tr.DialContext = func(ctx context.Context, network, addr string) (net.Conn, error) {
		if dials.Add(1) == 1 {
			left, right := net.Pipe()
			go func() { defer right.Close(); io.Copy(io.Discard, right) }()
			return left, nil
		}
		return dial(ctx, network, addr)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 4*time.Second)
	defer cancel()
	if _, err := contactHTTPDo(ctx, c, server.URL+"/v1/mail/test", []byte("test envelope")); err != nil || requests.Load() != 1 || dials.Load() != 2 {
		t.Fatalf("dials=%d posted=%d err=%v", dials.Load(), requests.Load(), err)
	}
}

func TestCoordinatorRetryNoReplay(t *testing.T) {
	for _, test := range []struct {
		name, path string
		body       []byte
		want       int32
	}{{"check", "/v1/health", nil, 2}, {"consume", "/v1/mail/secret?wait=15", nil, 1}, {"post", "/v1/mail/secret", []byte("message"), 1}} {
		t.Run(test.name, func(t *testing.T) {
			var requests atomic.Int32
			server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				io.Copy(io.Discard, r.Body)
				if requests.Add(1) == 1 {
					<-r.Context().Done()
					return
				}
				io.WriteString(w, "orbit-coordinator/1")
			}))
			defer server.Close()
			c := contactClient()
			defer c.CloseIdleConnections()
			c.Transport.(*http.Transport).ResponseHeaderTimeout = 200 * time.Millisecond
			ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
			defer cancel()
			_, err := contactHTTPDo(ctx, c, server.URL+test.path, test.body)
			if requests.Load() != test.want || (test.want == 1 && err != errContactHTTP) || (test.want == 2 && err != nil) {
				t.Fatalf("requests=%d err=%v", requests.Load(), err)
			}
		})
	}
}
