//go:build windows

package main

import (
	"encoding/base64"
	"encoding/hex"
	"fmt"
	"slices"
	"strings"
	"testing"
)

func awaitChatBinding(t *testing.T, a, b *groupService, ab, ba *groupPeer) string {
	t.Helper()
	var binding string
	eventually(t, "matching OG3 chat binding", func() bool {
		left, right := authorityMember(a, ab.remote.ID), authorityMember(b, ba.remote.ID)
		binding = left.ChatBinding
		_, err := hex.DecodeString(binding)
		return err == nil && len(binding) == 64 && left.Ticket == ab.id && right.Ticket == ba.id && right.ChatBinding == binding
	})
	return binding
}

func TestOrbitMeshChatProof(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	c, _ := newMockGroup(t, a, "B", 3)
	ab, ba := mockMeshPair(t, a, b)
	ac, ca := mockMeshPair(t, a, c)
	binding := awaitChatBinding(t, a, b, ab, ba)
	other := awaitChatBinding(t, a, c, ac, ca)
	if other == binding {
		t.Fatal("binding shared by distinct edges")
	}
	if !meshAction(a, "vpn-off", ab.remote.ID, ab.id) || !meshAction(b, "vpn-off", ba.remote.ID, ba.id) {
		t.Fatal("disable IP")
	}
	code := "{\"field\":\"" + strings.Repeat("x", groupProofMax-len("{\"field\":\"\"}")) + "\"}"
	post := func(r groupRequest) bool { a.mu.Lock(); defer a.mu.Unlock(); return a.action(r) }
	req := groupRequest{Action: "chat-proof", Room: a.profile.Room, Peer: ab.remote.ID, Ticket: ab.id, Session: binding, Code: code}
	for _, change := range []func(*groupRequest){
		func(r *groupRequest) { r.Peer = ac.remote.ID },
		func(r *groupRequest) { r.Ticket = ac.id },
		func(r *groupRequest) { r.Session = other },
		func(r *groupRequest) { r.Room = unique(12) },
		func(r *groupRequest) { r.Code += " " },
		func(r *groupRequest) { r.Code = "[]" },
		func(r *groupRequest) { r.Code = "{" },
	} {
		bad := req
		change(&bad)
		if post(bad) {
			t.Fatal("invalid proof request accepted")
		}
	}
	if !post(req) || !post(req) {
		t.Fatal("valid or idempotent send rejected")
	}
	eventually(t, "exact opaque proof", func() bool { return authorityMember(b, ba.remote.ID).ChatProof == code })
	if authorityMember(c, ca.remote.ID).ChatProof != "" || authorityMember(a, ab.remote.ID).ChatProof != "" ||
		len(authorityView(b).Messages) != 0 || len(authorityView(a).SentMessages) != 0 || len(authorityView(b).MCPEvents) != 0 {
		t.Fatal("identity proof leaked into another channel")
	}
	reply := "{\"name\":\"Профиль 🪐\"}"
	authorityAct(t, b, groupRequest{Action: "chat-proof", Peer: ba.remote.ID, Ticket: ba.id, Code: reply})
	eventually(t, "reverse proof", func() bool { return authorityMember(a, ab.remote.ID).ChatProof == reply })
	if !meshAction(a, "disconnect", ab.remote.ID, ab.id) || !meshAction(b, "disconnect", ba.remote.ID, ba.id) {
		t.Fatal("disconnect")
	}
	if offline := authorityMember(a, ab.remote.ID); offline.ChatBinding != "" || offline.ChatProof != "" {
		t.Fatal("offline identity leak")
	}
	fresh, back := mockMeshPair(t, a, b)
	next := awaitChatBinding(t, a, b, fresh, back)
	if next == binding || post(req) || authorityMember(a, fresh.remote.ID).ChatProof != "" {
		t.Fatal("stale edge")
	}
	req.Ticket = fresh.id
	if post(req) {
		t.Fatal("binding from retired session accepted")
	}
	a.mu.Lock()
	blob := base64.RawStdEncoding.EncodeToString([]byte(reply))
	a.receiveChatProof(fresh, fresh.other+"."+fresh.token+"."+binding+"."+blob)
	a.receiveChatProof(fresh, unique(12)+"."+fresh.token+"."+next+"."+blob)
	a.receiveChatProof(fresh, fresh.other+"."+fresh.token+"."+next+".**")
	a.receiveChatProof(fresh, fresh.other+"."+fresh.token+"."+next+"."+base64.RawStdEncoding.EncodeToString([]byte("[]")))
	stale := fresh.chatIdentity.proof != ""
	a.mu.Unlock()
	if stale {
		t.Fatal("ignored binding, token or JSON validation")
	}
	req.Session = next
	if !post(req) {
		t.Fatal("fresh edge")
	}
	eventually(t, "fresh proof", func() bool { return authorityMember(b, back.remote.ID).ChatProof == code })
	if !meshAction(a, "revoke-member", fresh.remote.ID, fresh.id) || post(req) {
		t.Fatal("revocation not honored")
	}
}

func TestOrbitMeshChatProofLegacyAndReceipt(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	ab, ba := mockMeshPair(t, a, b)
	awaitChatBinding(t, a, b, ab, ba)
	// Simulate an older implementation that never returns a capability.
	a.mu.Lock()
	ab.chatIdentity.supported = false
	a.notice(ab, groupNotice{Kind: "chat-id1", Binding: unique(32), From: ab.other, To: ab.token})
	rejected := !a.action(groupRequest{Room: a.profile.Room, Action: "chat-proof", Peer: ab.remote.ID, Ticket: ab.id, Code: "{}"})
	a.mu.Unlock()
	if !rejected || authorityMember(a, ab.remote.ID).ChatBinding != "" {
		t.Fatal("proof allowed without mutual capability")
	}
	id := unique(16)
	authorityAct(t, a, groupRequest{Action: "text", Peer: ab.remote.ID, Ticket: ab.id, Code: string(pack(map[string]string{"ID": id, "Text": "ack"}))})
	eventually(t, "outbound text acknowledged", func() bool { return slices.Equal(authorityMember(a, ab.remote.ID).TextReceipts, []string{id}) })
	if len(authorityMember(b, ba.remote.ID).TextReceipts) != 0 {
		t.Fatal("incoming text exposed as outgoing receipt")
	}
	if !meshAction(a, "disconnect", ab.remote.ID, ab.id) || len(authorityMember(a, ab.remote.ID).TextReceipts) != 0 {
		t.Fatal("receipt survived disconnect")
	}
}

func TestGroupTextReceiptBounds(t *testing.T) {
	m := peerMedia{self: "me", other: "them"}
	for i := 0; i < 40; i++ {
		id := fmt.Sprintf("%032x", i)
		m.record(id, "line", true)
		m.ack(id)
	}
	m.record(unique(16), "pending", true)
	m.record(unique(16), "incoming", false)
	m.ack(unique(16))
	got := m.textReceipts()
	if len(got) != 32 || got[0] != fmt.Sprintf("%032x", 8) || got[31] != fmt.Sprintf("%032x", 39) {
		t.Fatal("receipt bounds")
	}
}
