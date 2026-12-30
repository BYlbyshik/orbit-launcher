package main

import (
	"errors"
	"io"
	"log"
	"net/http"
	"net/http/httputil"
	"strings"
)

func portPath(path string) bool {
	if !strings.HasPrefix(path, "/") || strings.HasPrefix(path, "//") || strings.ContainsAny(path, "\\\x00\r\n") {
		return false
	}
	for part := range strings.SplitSeq(path, "/") {
		if part == "." || part == ".." {
			return false
		}
	}
	return true
}

func portBrowserRequest(r *http.Request, host, prefix string) bool {
	if (r.Host != host && r.Host != "localhost"+strings.TrimPrefix(host, "127.0.0.1")) ||
		r.URL.IsAbs() || r.URL.Host != "" || r.URL.Opaque != "" {
		return false
	}
	root := strings.TrimSuffix(prefix, "/")
	if (r.URL.Path != root || r.URL.EscapedPath() != root) &&
		(!strings.HasPrefix(r.URL.EscapedPath(), prefix) || !strings.HasPrefix(r.URL.Path, prefix) ||
			!portPath(r.URL.Path[len(prefix)-1:])) {
		return false
	}
	switch r.Method {
	case "GET", "HEAD", "POST", "PUT", "DELETE", "PATCH", "OPTIONS":
	default:
		return false
	}
	h := r.Header
	for _, field := range []string{"Upgrade", "Proxy-Authorization", "Service-Worker", "Sec-WebSocket-Key"} {
		if len(h.Values(field)) > 0 {
			return false
		}
	}
	origin := "http://" + r.Host
	if v := h.Values("Origin"); len(v) > 1 || len(v) == 1 && v[0] != origin {
		return false
	}
	if v := h.Values("Sec-Fetch-Site"); len(v) > 1 || len(v) == 1 && v[0] != "none" && v[0] != "same-origin" {
		return false
	}
	if v := h.Values("Referer"); len(v) > 1 || len(v) == 1 && !strings.HasPrefix(v[0], origin+prefix) {
		return false
	}
	return true
}

// Do not send browser credentials cached for another loopback service or
// let upstream responses install cookies or authentication challenges here.
func stripPortCredentials(h http.Header) {
	for _, name := range []string{"Authorization", "Proxy-Authorization", "WWW-Authenticate", "Proxy-Authenticate",
		"Authentication-Info", "Proxy-Authentication-Info", "Cookie", "Cookie2", "Set-Cookie", "Set-Cookie2",
		"X-API-Key", "X-Auth-Token"} {
		h.Del(name)
	}
}

// ReverseProxy issues one RoundTrip. Neither an HTTP request nor a redirect
// may choose another backend. Keep the path and query escaped as received.
func portHTTP(host, authority string, transport http.RoundTripper, connected func() bool) http.Handler {
	prefix := "/" + authority + "/"
	proxy := &httputil.ReverseProxy{
		Transport: transport,
		ErrorLog:  log.New(io.Discard, "", 0),
		Rewrite: func(pr *httputil.ProxyRequest) {
			req := pr.Out
			req.Host, req.URL.Host, req.URL.Scheme = authority, authority, "http"
			req.URL.Path = pr.In.URL.Path[len(prefix)-1:]
			req.URL.RawPath = pr.In.URL.EscapedPath()[len(prefix)-1:]
			stripPortCredentials(req.Header)
			req.Trailer = nil
			for _, name := range []string{"Referer", "X-Original-URL", "X-Rewrite-URL"} {
				req.Header.Del(name)
			}
			if pr.In.Header.Get("Origin") != "" {
				req.Header.Set("Origin", "http://"+authority)
			}
		},
		ModifyResponse: func(resp *http.Response) error {
			h := resp.Header
			stripPortCredentials(h)
			resp.Trailer = nil
			for _, name := range []string{"Clear-Site-Data", "Alt-Svc", "Refresh", "Link",
				"Access-Control-Allow-Origin", "Access-Control-Allow-Credentials", "Service-Worker-Allowed"} {
				h.Del(name)
			}
			h.Set("Cache-Control", "no-store")
			h.Set("Referrer-Policy", "no-referrer")
			h.Add("Content-Security-Policy", "worker-src 'none'; frame-ancestors 'none'")
			if resp.StatusCode == http.StatusSwitchingProtocols || len(h.Values("Location")) > 1 {
				return errors.New("invalid upstream response")
			}
			if location := h.Get("Location"); location != "" {
				next, err := resp.Request.URL.Parse(location)
				if err != nil || next.User != nil || next.Scheme != "http" || next.Host != authority || next.Opaque != "" {
					return errors.New("external redirect")
				}
				if next.Path == "" {
					next.Path = "/"
				}
				if !portPath(next.Path) {
					return errors.New("invalid redirect")
				}
				next.Scheme, next.Host = "", ""
				escaped := next.EscapedPath()
				next.Path, next.RawPath = prefix+next.Path[1:], prefix+escaped[1:]
				h.Set("Location", next.String())
			}
			return nil
		},
	}
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !portBrowserRequest(r, host, prefix) {
			http.Error(w, "Запрос к локальному порту отклонён.", http.StatusForbidden)
			return
		}
		if !connected() {
			http.Error(w, "Ждём включения VPN у участника.", http.StatusServiceUnavailable)
			return
		}
		if r.URL.Path == strings.TrimSuffix(prefix, "/") {
			location := prefix
			if r.URL.ForceQuery || r.URL.RawQuery != "" {
				location += "?" + r.URL.RawQuery
			}
			w.Header().Set("Cache-Control", "no-store")
			w.Header().Set("Location", location)
			w.WriteHeader(http.StatusTemporaryRedirect)
			return
		}
		proxy.ServeHTTP(w, r)
	})
}
