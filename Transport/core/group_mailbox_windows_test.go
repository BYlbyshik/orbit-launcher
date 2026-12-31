//go:build windows

package main

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func mailboxProfiles(t *testing.T) ([3]groupProfile, [3]ed25519.PrivateKey) {
	t.Helper()
	var profiles [3]groupProfile
	var keys [3]ed25519.PrivateKey
	// Lexicographic order is intentionally independent of network role.
	ids := []groupIdentity{{strings.Repeat("b", 24), "Founder", 1, true},
		{strings.Repeat("a", 24), "Same name", 2, true}, {strings.Repeat("c", 24), "Same name", 3, false}}
	for i := range keys {
		_, k, err := ed25519.GenerateKey(nil)
		if err != nil {
			t.Fatal(err)
		}
		keys[i] = k
	}
	for i, self := range ids {
		p := groupProfile{Room: "abcde0123abcde0123abcde0", Name: "Private", Founder: ids[0].ID, Subnet: 133, Self: self,
			Auth: &groupAuthority{Owner: keys[0].Public().(ed25519.PublicKey), Secret: []byte("test")}}
		for j, other := range ids {
			if i != j {
				p.Members = append(p.Members, other)
			}
			if j == 0 {
				continue
			}
			grant := p.issueGrant(keys[0], other, keys[j].Public().(ed25519.PublicKey))
			if i == j {
				p.Auth.Mine = grant
			} else {
				p.Auth.Grants = append(p.Auth.Grants, *grant)
			}
		}
		if !p.valid() {
			t.Fatal("bad fixture")
		}
		profiles[i] = p
	}
	return profiles, keys
}

func TestGroupMailboxIntroduction(t *testing.T) {
	profiles, keys := mailboxProfiles(t)
	client := contactClient()
	defer client.CloseIdleConnections()
	server := testMailbox(t, &atomic.Int64{})
	ctx, cancel := context.WithTimeout(t.Context(), 5*time.Second)
	defer cancel()
	type result struct {
		pair contactPair
		err  error
	}
	seen := map[string]bool{}
	for _, both := range [][2]int{{1, 0}, {0, 2}, {1, 2}, {1, 2}} {
		i, j := both[0], both[1]
		a, b := profiles[i], profiles[j]
		edge, err := a.mailboxEdge(keys[i], b.Self.ID)
		if err != nil {
			t.Fatal(err)
		}
		handle := edge.handle("request", nil)
		old := mailboxHello(keys[i], handle, bytes.Repeat([]byte{7}, 32), time.Now().Unix()-45)
		for _, data := range [][]byte{old, []byte("invalid")} {
			if _, err := contactHTTPDo(ctx, client, server.URL+"/v1/mail/"+handle, data); err != nil {
				t.Fatal(err)
			}
		}
		ready := make(chan result, 1)
		go func() {
			p, err := groupMailbox(ctx, client, server.URL, a, keys[i], b.Self.ID)
			ready <- result{p, err}
		}()
		right, err := groupMailbox(ctx, client, server.URL, b, keys[j], a.Self.ID)
		left := <-ready
		if err != nil || left.err != nil {
			t.Fatal("intro", err, left.err)
		}
		if !left.pair.leader || right.leader || left.pair.send.address != right.recv.address ||
			left.pair.recv.address != right.send.address || seen[right.recv.address] {
			t.Fatal("direction or stale keys")
		}
		seen[right.recv.address] = true
		m := contactPacket{Kind: "ready", Nonce: unique(16), Seq: 1, At: time.Now().Unix()}
		if got, err := right.recv.decode(left.pair.send.encode(m), make(contactHistory), m.At); err != nil || got != m {
			t.Fatal("no shared contact keys")
		}
	}
}

func TestGroupMailboxPins(t *testing.T) {
	profiles, keys := mailboxProfiles(t)
	p, q := profiles[1], profiles[2]
	edge, err := p.mailboxEdge(keys[1], q.Self.ID)
	if err != nil {
		t.Fatal(err)
	}
	hello := edge.handle("request", nil)
	now := time.Now().Unix()
	challenge := mailboxHello(keys[1], hello, bytes.Repeat([]byte{1}, 32), now)
	reply := edge.handle("reply", challenge)
	raw := mailboxHello(keys[2], reply, bytes.Repeat([]byte{2}, 32), now)
	if len(raw) != 104 || bytes.Contains(raw, []byte(p.Self.ID)) || bytes.Contains(raw, q.localPublic()) ||
		!validMailboxHello(edge.remote, reply, raw, now) {
		t.Fatal("wrong wire format")
	}
	if validMailboxHello(edge.remote, edge.handle("reply", raw), raw, now) ||
		validMailboxHello(edge.remote, hello, raw, now) || validMailboxHello(edge.remote, reply, raw, now-30) ||
		validMailboxHello(edge.remote, reply, raw, now+30) || validMailboxHello(p.localPublic(), reply, raw, now) {
		t.Fatal("wrong signer, time or challenge")
	}
	raw[15] ^= 1
	if validMailboxHello(edge.remote, reply, raw, now) {
		t.Fatal("altered ephemeral key")
	}
	if _, err := p.mailboxEdge(keys[0], q.Self.ID); err == nil {
		t.Fatal("wrong private key")
	}
	unknown := p
	unknown.Members = nil
	if _, err := unknown.mailboxEdge(keys[1], q.Self.ID); err == nil {
		t.Fatal("forgotten participant")
	}
	p.Auth.Epochs.Values = make([]byte, 2*groupMax)
	p.Auth.Epochs.Values[5] = 1
	if _, err := p.mailboxEdge(keys[1], q.Self.ID); err == nil {
		t.Fatal("revoked participant")
	}
	p.Auth.Grants[0] = *p.issueGrant(keys[0], q.Self, q.localPublic())
	next, err := p.mailboxEdge(keys[1], q.Self.ID)
	if err != nil || next.domain == edge.domain {
		t.Fatal("grant epoch not bound")
	}
}
