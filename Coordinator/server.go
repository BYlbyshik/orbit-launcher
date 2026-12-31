package main

import (
	"bytes"
	"encoding/hex"
	"io"
	"net/http"
	"net/netip"
	"strconv"
	"strings"
	"time"
)

const health = "orbit-coordinator/1"

func (x *exchange) client(r *http.Request) (netip.Addr, bool) {
	remote, err := netip.ParseAddrPort(r.RemoteAddr)
	if err != nil {
		return netip.Addr{}, false
	}
	ip := remote.Addr().Unmap()
	if !x.proxy {
		return ip, true
	}
	if !ip.IsLoopback() || len(r.Header.Values("X-Orbit-Client-IP")) != 1 {
		return netip.Addr{}, false
	}
	ip, err = netip.ParseAddr(r.Header.Get("X-Orbit-Client-IP"))
	return ip, err == nil && ip.Zone() == ""
}

func parseBox(path string) (boxID, bool) {
	var id boxID
	name, ok := strings.CutPrefix(path, "/v1/mail/")
	if !ok || len(name) != hex.EncodedLen(len(id)) || name != strings.ToLower(name) {
		return id, false
	}
	_, err := hex.Decode(id[:], []byte(name))
	return id, err == nil
}

func parseWait(query string) (time.Duration, bool) {
	if query == "" {
		return 0, true
	}
	s, ok := strings.CutPrefix(query, "wait=")
	if !ok || len(s) == 0 || len(s) > 2 {
		return 0, false
	}
	n, err := strconv.ParseUint(s, 10, 8)
	return time.Duration(n) * time.Second, err == nil && n <= 25
}

func status(w http.ResponseWriter, n int) {
	if n == http.StatusTooManyRequests || n == http.StatusServiceUnavailable {
		w.Header().Set("Retry-After", "2")
	}
	w.WriteHeader(n)
}

func (x *exchange) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Cache-Control", "no-store")
	w.Header().Set("Referrer-Policy", "no-referrer")
	w.Header().Set("X-Content-Type-Options", "nosniff")
	ip, ok := x.client(r)
	if !ok || r.Header.Get("Origin") != "" || r.Header.Get("Sec-Fetch-Site") == "cross-site" {
		status(w, http.StatusForbidden)
		return
	}
	address, result := x.admit(ip, r.Method == http.MethodGet && r.URL.Path != "/v1/health")
	if address == nil {
		status(w, result)
		return
	}
	defer x.done(address)
	// Use a single handler. A mux could redirect or reflect a sensitive path.
	if r.URL.RawPath != "" || r.URL.IsAbs() || r.URL.ForceQuery {
		status(w, http.StatusBadRequest)
		return
	}
	if r.URL.Path == "/v1/health" {
		if r.Method != http.MethodGet {
			w.Header().Set("Allow", "GET")
			status(w, http.StatusMethodNotAllowed)
			return
		}
		if r.URL.RawQuery != "" || r.ContentLength != 0 {
			status(w, http.StatusBadRequest)
			return
		}
		w.Header().Set("Content-Type", "text/plain; charset=utf-8")
		_, _ = io.WriteString(w, health)
		return
	}
	id, ok := parseBox(r.URL.Path)
	if !ok {
		status(w, http.StatusNotFound)
		return
	}
	switch r.Method {
	case http.MethodGet:
		wait, ok := parseWait(r.URL.RawQuery)
		if !ok || r.ContentLength != 0 {
			status(w, http.StatusBadRequest)
			return
		}
		data, code := x.take(r.Context(), id, wait)
		if code != http.StatusOK {
			status(w, code)
			return
		}
		defer clear(data)
		w.Header().Set("Content-Type", "application/octet-stream")
		w.Header().Set("Content-Length", strconv.Itoa(len(data)))
		_, _ = w.Write(data)
	case http.MethodPost:
		if r.URL.RawQuery != "" || r.ContentLength == 0 || r.Header.Get("Content-Encoding") != "" {
			status(w, http.StatusBadRequest)
			return
		}
		if r.ContentLength > maxMessage {
			status(w, http.StatusRequestEntityTooLarge)
			return
		}
		data, err := io.ReadAll(io.LimitReader(r.Body, maxMessage+1))
		if len(data) > maxMessage {
			status(w, http.StatusRequestEntityTooLarge)
			return
		}
		if err != nil || len(data) == 0 {
			status(w, http.StatusBadRequest)
			return
		}
		// Avoid pinning a full read buffer for each tiny queued envelope.
		status(w, x.post(id, bytes.Clone(data)))
	default:
		w.Header().Set("Allow", "GET, POST")
		status(w, http.StatusMethodNotAllowed)
	}
}
