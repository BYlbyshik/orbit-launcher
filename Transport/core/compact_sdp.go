package main

import (
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"net/netip"
	"strconv"
	"strings"

	"github.com/pion/webrtc/v4"
)

func validCompactPayload(c directCard) bool {
	var d webrtc.SessionDescription
	if len(c.Payload) > 28000 || json.Unmarshal([]byte(c.Payload), &d) != nil {
		return false
	}
	typ := webrtc.SDPTypeOffer
	if c.Answer {
		typ = webrtc.SDPTypeAnswer
	}
	return d.Type == typ && validateCandidateSDP(d.SDP, c.Mode == directSTUNMode) == nil
}

// Only the canonical Pion data-channel profile can use this encoding.
// All redundant lines, spelling, and ordering are checked by reconstructing
// the complete JSON string before committing to this profile.
func compactSDPBytes(c directCard) ([]byte, bool) {
	var d webrtc.SessionDescription
	if !validCompactPayload(c) || json.Unmarshal([]byte(c.Payload), &d) != nil {
		return nil, false
	}
	lines := strings.Split(d.SDP, "\r\n")
	if len(lines) < 21 || len(lines) > 51 || len(lines)%2 != 1 {
		return nil, false
	}
	origin := strings.Fields(lines[1])
	if len(origin) != 6 {
		return nil, false
	}
	id, e := strconv.ParseUint(origin[1], 10, 64)
	if e != nil {
		return nil, false
	}
	revision, e := strconv.ParseUint(origin[2], 10, 32)
	if e != nil {
		return nil, false
	}
	b := binary.BigEndian.AppendUint64(nil, id)
	b = binary.BigEndian.AppendUint32(b, uint32(revision))
	fp := strings.TrimPrefix(lines[5], "a=fingerprint:sha-256 ")
	digest, e := hex.DecodeString(strings.ReplaceAll(fp, ":", ""))
	if e != nil || len(digest) != 32 {
		return nil, false
	}
	b = append(b, digest...)
	// Pion generates 16 and 32 characters of ICE credentials. Store all six
	// bits per alphabet character, without padding or truncation.
	for _, cred := range []struct {
		value string
		size  int
	}{{strings.TrimPrefix(lines[15], "a=ice-ufrag:"), 12}, {strings.TrimPrefix(lines[16], "a=ice-pwd:"), 24}} {
		raw, e := base64.RawStdEncoding.Strict().DecodeString(cred.value)
		if e != nil || len(raw) != cred.size {
			return nil, false
		}
		b = append(b, raw...)
	}
	b = append(b, byte((len(lines)-19)/2))
	for i := 17; i < len(lines)-2; i += 2 {
		f := strings.Fields(lines[i])
		if len(f) != 10 && len(f) != 14 {
			return nil, false
		}
		foundation, e := strconv.ParseUint(strings.TrimPrefix(f[0], "a=candidate:"), 10, 32)
		if e != nil {
			return nil, false
		}
		priority, e := strconv.ParseUint(f[3], 10, 32)
		if e != nil {
			return nil, false
		}
		ip, e := netip.ParseAddr(f[4])
		if e != nil {
			return nil, false
		}
		port, e := strconv.ParseUint(f[5], 10, 16)
		if e != nil {
			return nil, false
		}
		var flags byte
		if ip.Is6() {
			flags = 1
		}
		var related []byte
		if len(f) == 14 {
			flags |= 2
			r, e := netip.ParseAddr(f[9])
			if e != nil {
				return nil, false
			}
			if r.Is6() {
				flags |= 4
			}
			rp, e := strconv.ParseUint(f[11], 10, 16)
			if e != nil {
				return nil, false
			}
			related = binary.BigEndian.AppendUint16(related, uint16(rp))
			related = append(related, r.AsSlice()...)
		}
		b = append(b, flags)
		b = binary.BigEndian.AppendUint32(b, uint32(foundation))
		b = binary.BigEndian.AppendUint32(b, uint32(priority))
		b = binary.BigEndian.AppendUint16(b, uint16(port))
		b = append(b, ip.AsSlice()...)
		b = append(b, related...)
	}
	expanded, e := expandCompactSDP(b, c.Answer)
	if e != nil || expanded != c.Payload {
		return nil, false
	}
	return b, true
}

func expandCompactSDP(b []byte, answer bool) (string, error) {
	if len(b) < 81 || b[80] < 1 || b[80] > 16 {
		return "", errCompact
	}
	typ, setup := webrtc.SDPTypeOffer, "actpass"
	if answer {
		typ, setup = webrtc.SDPTypeAnswer, "active"
	}
	var s strings.Builder
	fmt.Fprintf(&s, "v=0\r\no=- %d %d IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\na=msid-semantic:WMS *\r\na=fingerprint:sha-256 %s\r\n",
		binary.BigEndian.Uint64(b), binary.BigEndian.Uint32(b[8:]), strings.ReplaceAll(fmt.Sprintf("% X", b[12:44]), " ", ":"))
	ufrag := base64.RawStdEncoding.EncodeToString(b[44:56])
	pwd := base64.RawStdEncoding.EncodeToString(b[56:80])
	s.WriteString("a=extmap-allow-mixed\r\na=group:BUNDLE 0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\nc=IN IP4 0.0.0.0\r\n")
	fmt.Fprintf(&s, "a=setup:%s\r\na=mid:0\r\na=sendrecv\r\na=sctp-port:5000\r\na=max-message-size:1073741823\r\na=ice-ufrag:%s\r\na=ice-pwd:%s\r\n", setup, ufrag, pwd)
	count := int(b[80])
	b = b[81:]
	readAddr := func(ipv6 bool) (string, uint16) {
		size := 4
		if ipv6 {
			size = 16
		}
		if len(b) < 2+size {
			return "", 0
		}
		port := binary.BigEndian.Uint16(b)
		ip, _ := netip.AddrFromSlice(b[2 : 2+size])
		b = b[2+size:]
		return ip.String(), port
	}
	for i := 0; i < count; i++ {
		if len(b) < 9 {
			return "", errCompact
		}
		flags := b[0]
		if flags > 7 || flags&6 == 4 {
			return "", errCompact
		}
		foundation, priority := binary.BigEndian.Uint32(b[1:]), binary.BigEndian.Uint32(b[5:])
		b = b[9:]
		ip, port := readAddr(flags&1 != 0)
		if ip == "" {
			return "", errCompact
		}
		kind := "host"
		if flags&2 != 0 {
			r, rp := readAddr(flags&4 != 0)
			if r == "" {
				return "", errCompact
			}
			kind = fmt.Sprintf("srflx raddr %s rport %d", r, rp)
		}
		for component := 1; component <= 2; component++ {
			fmt.Fprintf(&s, "a=candidate:%d %d udp %d %s %d typ %s ufrag %s\r\n", foundation, component, priority, ip, port, kind, ufrag)
		}
	}
	if len(b) != 0 {
		return "", errCompact
	}
	s.WriteString("a=end-of-candidates\r\n")
	return string(pack(webrtc.SessionDescription{Type: typ, SDP: s.String()})), nil
}
