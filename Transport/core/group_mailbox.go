package main

import (
	"context"
	"crypto/ecdh"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"net/http"
	"time"
)

// An already approved edge can rendezvous without an online founder or a
// second exchange of contact cards. The coordinator never supplies identity
// keys. Room and grant data are local inputs only, not fields on the wire.
type mailboxPin struct {
	ID    string
	Slot  byte
	Epoch uint16
	Key   ed25519.PublicKey
}

func (p groupProfile) mailboxPin(id string) (mailboxPin, bool) {
	if id == p.Founder {
		return mailboxPin{id, 1, 0, p.Auth.Owner}, len(p.Auth.Owner) == ed25519.PublicKeySize
	}
	m := p.Auth.Mine
	if id != p.Self.ID {
		m = p.Auth.grant(id)
	}
	if m == nil || m.ID != id || m.Epoch != p.Auth.Epochs.at(m.Slot) || !p.checkGrant(*m, p.Auth.Owner) {
		return mailboxPin{}, false
	}
	return mailboxPin{id, m.Slot, m.Epoch, m.Key}, true
}

type mailboxEdge struct {
	domain [32]byte
	remote ed25519.PublicKey
	leader bool
}

func (p groupProfile) mailboxEdge(key ed25519.PrivateKey, peer string) (mailboxEdge, error) {
	if len(key) != ed25519.PrivateKeySize || !p.approved(peer) || peer == p.Self.ID {
		return mailboxEdge{}, errContactKey
	}
	left, ok := p.mailboxPin(p.Self.ID)
	right, valid := p.mailboxPin(peer)
	if !ok || !valid || !left.Key.Equal(key.Public()) || left.Key.Equal(right.Key) {
		return mailboxEdge{}, errContactKey
	}
	edge := mailboxEdge{remote: right.Key, leader: left.ID < right.ID}
	if !edge.leader {
		left, right = right, left
	}
	edge.domain = sha256.Sum256(p.domain("mailbox/1", struct {
		Owner       []byte
		Left, Right mailboxPin
	}{p.Auth.Owner, left, right}))
	return edge, nil
}

// Separate the rendezvous handles from each other and from the synthetic
// IDs used by contactKeys. The latter must preserve the order of member IDs.
func (e mailboxEdge) handle(label string, challenge []byte) string {
	h := sha256.New()
	h.Write([]byte("Orbit/room-mail/1/" + label + "/"))
	h.Write(e.domain[:])
	h.Write(challenge)
	return hex.EncodeToString(h.Sum(nil))
}

func (e mailboxEdge) pair(local *ecdh.PrivateKey, remote []byte) (contactPair, error) {
	a, b := "0"+e.handle("left", nil)[1:], "1"+e.handle("right", nil)[1:]
	if !e.leader {
		a, b = b, a
	}
	return contactKeys(contactRequest{Self: a, Peer: b, Secret: base64.StdEncoding.EncodeToString(local.Bytes()),
		Key: base64.StdEncoding.EncodeToString(remote)})
}

// Fixed wire format: timestamp, ephemeral X25519 public key, signature.
// The leader's fresh ephemeral public key also serves as its challenge.
// Signing a response binds the exact signed request via the reply handle.
func mailboxHello(key ed25519.PrivateKey, handle string, ephemeral []byte, now int64) []byte {
	msg := binary.BigEndian.AppendUint64(nil, uint64(now))
	msg = append(msg, ephemeral...)
	sig := ed25519.Sign(key, append([]byte("Orbit/room-mail/1/sign/"+handle), msg...))
	return append(msg, sig...)
}

func validMailboxHello(key ed25519.PublicKey, handle string, raw []byte, now int64) bool {
	if len(raw) != 40+ed25519.SignatureSize {
		return false
	}
	at := int64(binary.BigEndian.Uint64(raw))
	return at >= now-14 && at <= now+15 && ed25519.Verify(key,
		append([]byte("Orbit/room-mail/1/sign/"+handle), raw[:40]...), raw[40:])
}

func groupMailbox(ctx context.Context, client *http.Client, server string, profile groupProfile, key ed25519.PrivateKey, peer string) (contactPair, error) {
	origin, err := contactOrigin(server)
	if err != nil {
		return contactPair{}, err
	}
	e, err := profile.mailboxEdge(key, peer)
	if err != nil {
		return contactPair{}, err
	}
	local, err := ecdh.X25519().GenerateKey(rand.Reader)
	if err != nil {
		return contactPair{}, errContactKey
	}
	ctx, cancel := context.WithTimeout(ctx, 18*time.Second)
	defer cancel()
	prefix := origin + "/v1/mail/"
	post := func(handle string) ([]byte, error) {
		raw := mailboxHello(key, handle, local.PublicKey().Bytes(), time.Now().Unix())
		_, err := contactHTTPDo(ctx, client, prefix+handle, raw)
		return raw, err
	}
	inbox := e.handle("request", nil)
	if e.leader {
		raw, err := post(inbox)
		if err != nil {
			return contactPair{}, err
		}
		inbox = e.handle("reply", raw)
	}
	// A mailbox can hold 32 envelopes. Skip stale requests in one bounded
	// pass instead of losing a whole connection attempt for each of them.
	for i := 0; i < 32; i++ {
		before := time.Now()
		raw, err := contactHTTPDo(ctx, client, prefix+inbox+"?wait=15", nil)
		if ctx.Err() != nil {
			return contactPair{}, ctx.Err()
		}
		if err != nil {
			return contactPair{}, err
		}
		if raw == nil {
			if time.Since(before) < time.Second {
				return contactPair{}, errContactHTTP
			}
			return contactPair{}, context.DeadlineExceeded
		}
		if !validMailboxHello(e.remote, inbox, raw, time.Now().Unix()) {
			continue
		}
		pair, err := e.pair(local, raw[8:40])
		if err != nil {
			continue
		}
		if !e.leader {
			if _, err := post(e.handle("reply", raw)); err != nil {
				return contactPair{}, err
			}
		}
		return pair, nil
	}
	return contactPair{}, errContactMail
}
