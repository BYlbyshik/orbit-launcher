package main

import (
	"bytes"
	"compress/zlib"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"hash/crc32"
	"io"
	"strings"
)

// Compact transport is an alternative encoding of the existing public
// directCard, not a change to the transcript or session key schedule.
const (
	compactOffer         = "ORB3."
	compactAnswer        = "ANS3."
	compactSTUN     byte = 1
	compactExtended byte = 128
	compactHeader        = 1 + 12 + 8 + 32
)

var errCompact = errors.New("Код Orbit 3 неполный или повреждён. Скопируйте его целиком")

func cleanDirectCode(s string) string {
	s = strings.Join(strings.Fields(s), "")
	s = strings.Trim(s, "\uFEFF\u200B")
	for len(s) >= 2 && s[0] == s[len(s)-1] && strings.ContainsRune("`*\"", rune(s[0])) {
		s = s[1 : len(s)-1]
	}
	// Messaging apps can escape an underscore or replace a pair with '*'.
	s = strings.ReplaceAll(s, "\\_", "_")
	return strings.ReplaceAll(s, "*", "__")
}

func compactMode(mode string) bool { return mode == "direct-rtc" || mode == directSTUNMode }

// The checksum detects copying errors only. Peer identity still depends
// on comparing the verification codes through a trusted channel.
func compactChecksum(prefix string, body []byte) uint32 {
	return crc32.Update(crc32.ChecksumIEEE([]byte(prefix)), crc32.IEEETable, body)
}

func compactEncode(c directCard, want bool) (string, bool) {
	if !want || !compactMode(c.Mode) {
		return c.encode(), false
	}
	payload, ok := compactSDPBytes(c)
	var flags byte
	if c.Mode == directSTUNMode {
		flags = compactSTUN
	}
	if !ok {
		if !c.Answer {
			return c.encode(), false
		}
		// Keep the agreed version even if only the answer uses unfamiliar SDP.
		var b bytes.Buffer
		writer := zlib.NewWriter(&b)
		_, _ = writer.Write([]byte(c.Payload))
		_ = writer.Close()
		payload = b.Bytes()
		flags |= compactExtended
	}
	body := []byte{flags}
	for _, f := range []struct {
		s string
		n int
	}{{c.ID, 12}, {c.Device, 8}, {c.Public, 32}} {
		raw, err := hex.DecodeString(f.s)
		if err != nil || len(raw) != f.n || hex.EncodeToString(raw) != f.s {
			return c.encode(), false
		}
		body = append(body, raw...)
	}
	body = append(body, payload...)
	prefix := compactOffer
	if c.Answer {
		prefix = compactAnswer
	}
	body = binary.BigEndian.AppendUint32(body, compactChecksum(prefix, body))
	token := prefix + base64.RawURLEncoding.EncodeToString(body)
	if !c.Answer {
		if legacy := c.encode(); len(token) >= len(legacy) {
			return legacy, false
		}
	}
	return token, true
}

func parseCompact(s string, answer bool) (directCard, error) {
	var zero directCard
	prefix := compactOffer
	if answer {
		prefix = compactAnswer
	}
	if len(s) > 15000 || !strings.HasPrefix(s, prefix) {
		return zero, errCompact
	}
	raw, err := base64.RawURLEncoding.Strict().DecodeString(s[len(prefix):])
	if err != nil || len(raw) <= compactHeader+4 {
		return zero, errCompact
	}
	b := raw[:len(raw)-4]
	if binary.BigEndian.Uint32(raw[len(b):]) != compactChecksum(prefix, b) {
		return zero, errCompact
	}
	flags := b[0]
	if flags & ^(compactSTUN|compactExtended) != 0 || (!answer && flags&compactExtended != 0) {
		return zero, errCompact
	}
	c := directCard{ID: hex.EncodeToString(b[1:13]), Device: hex.EncodeToString(b[13:21]), Public: hex.EncodeToString(b[21:53]), Answer: answer, Mode: "direct-rtc"}
	if flags&compactSTUN != 0 {
		c.Mode = directSTUNMode
	}
	body := b[compactHeader:]
	if flags&compactExtended != 0 {
		in := bytes.NewReader(body)
		r, e := zlib.NewReader(in)
		if e != nil {
			return zero, errCompact
		}
		data, e := io.ReadAll(io.LimitReader(r, 28001))
		closeErr := r.Close()
		if e != nil || closeErr != nil || in.Len() != 0 || len(data) == 0 || len(data) > 28000 {
			return zero, errCompact
		}
		c.Payload = string(data)
	} else {
		c.Payload, err = expandCompactSDP(body, answer)
		if err != nil {
			return zero, errCompact
		}
	}
	if !validCompactPayload(c) {
		return zero, errCompact
	}
	return c, nil
}
