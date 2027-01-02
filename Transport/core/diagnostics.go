package main

import (
	"context"
	"errors"
	"net"
	"net/http/httptrace"
	"sync"
	"sync/atomic"
	"time"
)

// Events are generated locally. No logs, errors, strings from a remote,
// identifiers, keys, content or endpoint addresses are copied into IPC.
// This type is never part of a network frame or persisted room profile.
type diagnosticKind uint8

const (
	diagQueueOverflow diagnosticKind = iota
	diagCoordOn
	diagCoordOff
	diagCoordInvalid
	diagCoordStart
	diagCoordMatch
	diagCoordWait
	diagCoordHttp
	diagCoordRetry
	diagCoordDns
	diagCoordTcp
	diagCoordTls
	diagCoordTimeout
	diagCoordDnsTimeout
	diagCoordTcpTimeout
	diagCoordTlsTimeout
	diagCoordResponseTimeout
	diagCoordReadError
	diagCoordIncompatible
	diagCoordBusy
	diagCoordRejected
	diagCoordInvalidMail
	diagCoordModeMismatch
	diagCoordCancelled
	diagCoordNoContact
	diagCoordNoPath
	diagCoordError
	diagDirectStart
	diagDirectWait
	diagDirectConnect
	diagDirectVerify
	diagDirectOnline
	diagDirectLost
	diagDirectStop
	diagOg3Offer
	diagOg3Answer
	diagOg3Recover
	diagOg3Rejected
	diagOg3Invalid
	diagOg3Mismatch
	diagOg3Busy
	diagOg3Denied
	diagOg3RouteFailed
	diagOg3Expired
	diagOg3Cancelled
	diagOg3Verify
	diagOg3Verified
	diagOg3Permission
	diagOg3Allowed
	diagOg3Failed
	diagIceStart
	diagIceChecking
	diagIceConnected
	diagIceFailed
	diagIceNoLocalStun
	diagIceNoRemoteStun
	diagIceNoResponse
	diagPeerLinked
	diagPeerPaused
	diagPeerRestored
	diagPeerLost
	diagPeerDisconnect
	diagPeerRevoked
	diagPeerDenied
	diagRecoveryScheduled
	diagRecoveryStarted
	diagRecoveryWait
	diagRecoverySuccess
	diagRecoveryFailed
	diagVpnAllowed
	diagVpnDenied
)

var diagnosticNames = [...]string{
	diagQueueOverflow:        "queue_overflow",
	diagCoordOn:              "coord_on",
	diagCoordOff:             "coord_off",
	diagCoordInvalid:         "coord_invalid",
	diagCoordStart:           "coord_start",
	diagCoordMatch:           "coord_match",
	diagCoordWait:            "coord_wait",
	diagCoordHttp:            "coord_http",
	diagCoordRetry:           "coord_retry",
	diagCoordDns:             "coord_dns",
	diagCoordTcp:             "coord_tcp",
	diagCoordTls:             "coord_tls",
	diagCoordTimeout:         "coord_timeout",
	diagCoordDnsTimeout:      "coord_dns_timeout",
	diagCoordTcpTimeout:      "coord_tcp_timeout",
	diagCoordTlsTimeout:      "coord_tls_timeout",
	diagCoordResponseTimeout: "coord_response_timeout",
	diagCoordReadError:       "coord_read_error",
	diagCoordIncompatible:    "coord_incompatible",
	diagCoordBusy:            "coord_busy",
	diagCoordRejected:        "coord_rejected",
	diagCoordInvalidMail:     "coord_invalid_mail",
	diagCoordModeMismatch:    "coord_mode_mismatch",
	diagCoordCancelled:       "coord_cancelled",
	diagCoordNoContact:       "coord_no_contact",
	diagCoordNoPath:          "coord_no_path",
	diagCoordError:           "coord_error",
	diagDirectStart:          "direct_start",
	diagDirectWait:           "direct_wait",
	diagDirectConnect:        "direct_connect",
	diagDirectVerify:         "direct_verify",
	diagDirectOnline:         "direct_online",
	diagDirectLost:           "direct_lost",
	diagDirectStop:           "direct_stop",
	diagOg3Offer:             "og3_offer",
	diagOg3Answer:            "og3_answer",
	diagOg3Recover:           "og3_recover",
	diagOg3Rejected:          "og3_rejected",
	diagOg3Invalid:           "og3_invalid",
	diagOg3Mismatch:          "og3_mismatch",
	diagOg3Busy:              "og3_busy",
	diagOg3Denied:            "og3_denied",
	diagOg3RouteFailed:       "og3_route_failed",
	diagOg3Expired:           "og3_expired",
	diagOg3Cancelled:         "og3_cancelled",
	diagOg3Verify:            "og3_verify",
	diagOg3Verified:          "og3_verified",
	diagOg3Permission:        "og3_permission",
	diagOg3Allowed:           "og3_allowed",
	diagOg3Failed:            "og3_failed",
	diagIceStart:             "ice_start",
	diagIceChecking:          "ice_checking",
	diagIceConnected:         "ice_connected",
	diagIceFailed:            "ice_failed",
	diagIceNoLocalStun:       "ice_no_local_stun",
	diagIceNoRemoteStun:      "ice_no_remote_stun",
	diagIceNoResponse:        "ice_no_response",
	diagPeerLinked:           "peer_linked",
	diagPeerPaused:           "peer_paused",
	diagPeerRestored:         "peer_restored",
	diagPeerLost:             "peer_lost",
	diagPeerDisconnect:       "peer_disconnect",
	diagPeerRevoked:          "peer_revoked",
	diagPeerDenied:           "peer_denied",
	diagRecoveryScheduled:    "recovery_scheduled",
	diagRecoveryStarted:      "recovery_started",
	diagRecoveryWait:         "recovery_wait",
	diagRecoverySuccess:      "recovery_success",
	diagRecoveryFailed:       "recovery_failed",
	diagVpnAllowed:           "vpn_allowed",
	diagVpnDenied:            "vpn_denied",
}

type diagnosticRecord struct {
	At    int64
	Event string
	Code  int
}

const diagnosticCapacity = 64

type nativeDiagnostics struct {
	mu          sync.Mutex
	ring        [diagnosticCapacity]diagnosticRecord
	head, count int
	overflow    bool
}

func (d *nativeDiagnostics) add(kind diagnosticKind) { d.record(kind, 0) }
func (d *nativeDiagnostics) record(kind diagnosticKind, status int) {
	if d == nil || int(kind) >= len(diagnosticNames) || diagnosticNames[kind] == "" {
		return
	}
	if kind != diagCoordHttp || status < 100 || status > 599 {
		status = 0
	}
	d.mu.Lock()
	defer d.mu.Unlock()
	d.ring[d.head] = diagnosticRecord{At: time.Now().UnixMilli(), Event: diagnosticNames[kind], Code: status}
	d.head = (d.head + 1) % diagnosticCapacity
	if d.count < diagnosticCapacity {
		d.count++
	} else {
		d.overflow = true
	}
}

// A local host consumes each event once, including events that occurred
// between polls. No worker waits for the UI or creates a file on its own.
func (d *nativeDiagnostics) drain() []diagnosticRecord {
	d.mu.Lock()
	defer d.mu.Unlock()
	if d.count == 0 {
		return nil
	}
	out := make([]diagnosticRecord, d.count)
	first := (d.head + diagnosticCapacity - d.count) % diagnosticCapacity
	n := copy(out, d.ring[first:])
	copy(out[n:], d.ring[:d.head])
	if d.overflow {
		out[0].Event = diagnosticNames[diagQueueOverflow]
		out[0].Code = 0
	}
	clear(d.ring[:])
	d.head, d.count, d.overflow = 0, 0, false
	return out
}

type diagnosticSinkKey struct{}

func (d *nativeDiagnostics) context(ctx context.Context) context.Context {
	return context.WithValue(ctx, diagnosticSinkKey{}, d)
}
func diagnosticSink(ctx context.Context) *nativeDiagnostics {
	d, _ := ctx.Value(diagnosticSinkKey{}).(*nativeDiagnostics)
	return d
}

func (d *nativeDiagnostics) connectionError(err error) {
	switch {
	case err == nil:
		return
	case errors.Is(err, context.Canceled):
		d.add(diagCoordCancelled)
	case errors.Is(err, context.DeadlineExceeded):
		d.add(diagCoordTimeout)
	case errors.Is(err, errContactURL):
		d.add(diagCoordInvalid)
	case errors.Is(err, errContactBusy):
		d.add(diagCoordBusy)
	case errors.Is(err, errContactMail):
		d.add(diagCoordInvalidMail)
	case errors.Is(err, errContactMode):
		d.add(diagCoordModeMismatch)
	case errors.Is(err, errContactKey):
		d.add(diagCoordRejected)
	case errors.Is(err, errContactPath):
		d.add(diagCoordNoPath)
	case errors.Is(err, errContactLost):
		d.add(diagDirectLost)
	default:
		d.add(diagCoordError)
	}
}

// HTTP trace callbacks can run concurrently and after Do returns. Retain
// only the current phase, never the hook arguments or underlying errors.
type diagnosticRequest struct{ phase atomic.Uint32 }

func (r *diagnosticRequest) traced(ctx context.Context, acquired *atomic.Bool) context.Context {
	return httptrace.WithClientTrace(ctx, &httptrace.ClientTrace{
		DNSStart:          func(httptrace.DNSStartInfo) { r.phase.Store(uint32(diagCoordDns)) },
		ConnectStart:      func(string, string) { r.phase.Store(uint32(diagCoordTcp)) },
		TLSHandshakeStart: func() { r.phase.Store(uint32(diagCoordTls)) },
		GotConn:           func(httptrace.GotConnInfo) { r.phase.Store(uint32(diagCoordResponseTimeout)); acquired.Store(true) },
	})
}
func (r *diagnosticRequest) failure(err error) diagnosticKind {
	if errors.Is(err, context.Canceled) {
		return diagCoordCancelled
	}
	var ne net.Error
	timedOut := errors.Is(err, context.DeadlineExceeded) || errors.As(err, &ne) && ne.Timeout()
	var de *net.DNSError
	phase := diagnosticKind(r.phase.Load())
	if errors.As(err, &de) {
		phase = diagCoordDns
	}
	if timedOut {
		switch phase {
		case diagCoordDns:
			return diagCoordDnsTimeout
		case diagCoordTcp:
			return diagCoordTcpTimeout
		case diagCoordTls:
			return diagCoordTlsTimeout
		case diagCoordResponseTimeout:
			return diagCoordResponseTimeout
		default:
			return diagCoordTimeout
		}
	}
	switch phase {
	case diagCoordDns, diagCoordTcp, diagCoordTls:
		return phase
	case diagCoordResponseTimeout:
		return diagCoordReadError
	default:
		return diagCoordError
	}
}
