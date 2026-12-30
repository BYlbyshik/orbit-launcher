//go:build windows

package main

import (
	"encoding/base64"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestOrbitMeshTextBounds(t *testing.T) {
	id := unique(16)
	for _, s := range []string{"a", "Лето\nснова", "👩‍💻", "😆", strings.Repeat("界", 1000), strings.Repeat("🌟", 500)} {
		if !readableGroupText(id, s) {
			t.Fatal("valid text rejected")
		}
	}
	for _, s := range []string{"", " \n\t", "x\u202e", "\u200d", "\u2800", "\x00", "\u0301", string([]byte{0xff}), strings.Repeat("X", 1001), strings.Repeat("🌟", 500) + "1"} {
		if readableGroupText(id, s) {
			t.Fatal("bad text accepted")
		}
	}
	if readableGroupText("", "abc") || readableGroupText(strings.Repeat("z", 32), "abc") {
		t.Fatal("invalid id")
	}
	now := time.Now()
	var seen groupTextWindow
	for i := 0; i < groupTextBurst; i++ {
		key := unique(16)
		if !seen.accepts(key, now) {
			t.Fatal("burst lost")
		}
		seen.record(key, now)
		if seen.accepts(strings.ToUpper(key), now.Add(time.Minute)) {
			t.Fatal("repeat accepted")
		}
	}
	if seen.accepts(id, now) || !seen.accepts(id, now.Add(time.Second)) {
		t.Fatal("throttle")
	}
}

func TestOrbitMeshTextRetryWindow(t *testing.T) {
	var w groupChatWindow
	id, now := strings.Repeat("a", 32), time.Now()
	w.commit(-1, id, now)
	for i := 0; i <= groupTextRetryMax; i++ {
		if _, ok := w.attempt(id, now.Add(groupTextRetryDelay-time.Nanosecond)); ok {
			t.Fatal("immediate duplicate")
		}
		now = now.Add(groupTextRetryDelay)
		if _, ok := w.attempt(strings.ToUpper(id), now); ok {
			t.Fatal("case variant")
		}
		slot, ok := w.attempt(id, now)
		if ok != (i < groupTextRetryMax) || slot != 0 {
			t.Fatal("wrong retry budget")
		}
		if ok {
			w.commit(slot, id, now)
		}
	}
	if w.next != 1 {
		t.Fatal("retry displaced an ID")
	}
}

func TestOrbitMeshTextLostAck(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	ab, ba := mockMeshPair(t, a, b)
	id, body := strings.Repeat("ab", 16), "Проверка 🙂"
	post := func(key, text string) bool {
		a.mu.Lock()
		defer a.mu.Unlock()
		return a.action(groupRequest{Action: "text", Room: a.profile.Room, Ticket: ab.id, Peer: ab.remote.ID,
			Code: string(pack(map[string]string{"ID": key, "Text": text}))})
	}
	ack := func() {
		eventually(t, "real receipt for this ticket", func() bool {
			row := authorityMember(a, ab.remote.ID)
			return row.Ticket == ab.id && len(row.TextReceipts) == 1 && row.TextReceipts[0] == id
		})
	}
	if !post(id, body) {
		t.Fatal("first send")
	}
	ack()
	original := groupText{id, ba.remote.ID, ba.id, body}

	// Simulate a lost receipt and elapsed retry interval without sleeping.
	a.mu.Lock()
	ab.media.chat[0].State = "без ACK"
	ab.sentText.retries[0].after = time.Time{}
	a.mu.Unlock()
	if post(id, body+"!") || post(strings.ToUpper(id), body) || post(id, "\x00") {
		t.Fatal("changed retry sent")
	}
	b.mu.Lock()
	ba.receivedText.retries[0].after = time.Time{}
	prefix := ba.other + "." + ba.token + "."
	encoded := base64.RawStdEncoding.EncodeToString([]byte(body))
	for _, invalid := range []string{
		id + ".**", id + ".\n" + encoded, id + "." + base64.RawStdEncoding.EncodeToString([]byte(body+"!")),
		strings.ToUpper(id) + "." + encoded,
	} {
		b.receiveText(ba, prefix+invalid)
	}
	invalidAccepted := ba.receivedText.retries[0].count != 0
	b.mu.Unlock()
	if invalidAccepted || !post(id, body) || post(id, body) {
		t.Fatal("expected only the delayed exact retry to succeed")
	}
	ack()
	a.mu.Lock()
	ab.sentText.retries[0].after = time.Time{}
	out := len(ab.media.chat)
	a.mu.Unlock()
	if out != 1 || post(id, body) {
		t.Fatal("duplicate sender entry or already confirmed send")
	}
	b.mu.Lock()
	in := len(ba.media.chat)
	b.mu.Unlock()
	if in != 1 || !meshAction(a, "disconnect", ab.remote.ID, ab.id) || !meshAction(b, "disconnect", ba.remote.ID, ba.id) {
		t.Fatal("duplicate recipient entry or disconnect failed")
	}
	ab, ba = mockMeshPair(t, a, b)
	b.mu.Lock()
	prefix = ba.other + "." + ba.token + "."
	b.receiveText(ba, prefix+id+"."+base64.RawStdEncoding.EncodeToString([]byte(body+"!")))
	b.receiveText(ba, prefix+strings.ToUpper(id)+"."+encoded)
	invalidAccepted = ba.receivedText.next > 0
	b.mu.Unlock()
	if invalidAccepted || !post(id, body) {
		t.Fatal("reconnect did not admit exactly the original")
	}
	ack()
	b.mu.Lock()
	defer b.mu.Unlock()
	if len(b.messages) != 1 || b.messages[0] != original || len(ba.media.chat) != 0 {
		t.Fatal("reconnect redelivered a message")
	}
}

func TestOrbitMeshTextPrivate(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	c, _ := newMockGroup(t, a, "C", 3)
	ab, ba := mockMeshPair(t, a, b)
	ac, _ := mockMeshPair(t, a, c)
	id := unique(16)
	text := strings.Repeat("界", groupTextMax)
	code, _ := json.Marshal(map[string]string{"ID": id, "Text": text, "Peer": c.profile.Self.ID, "Ticket": ac.id})
	req := groupRequest{Action: "text", Room: a.profile.Room, Peer: ab.remote.ID, Ticket: ac.id, Code: string(code)}
	a.mu.Lock()
	wrong := a.action(req)
	req.Ticket = ab.id
	queued := a.action(req)
	repeat := a.action(req)
	outgoing := len(a.view().Messages)
	a.mu.Unlock()
	if wrong || !queued || repeat || outgoing != 0 {
		t.Fatal("invalid send semantics")
	}
	eventually(t, "direct message", func() bool { b.mu.Lock(); defer b.mu.Unlock(); return len(b.view().Messages) > 0 })
	b.mu.Lock()
	defer b.mu.Unlock()
	messages := b.view().Messages
	if len(messages) != 1 || messages[0] != (groupText{id, ba.remote.ID, ba.id, text}) || b.device != nil {
		t.Fatal("sender, edge or text mismatch")
	}
	c.mu.Lock()
	leak := len(c.view().Messages) > 0
	c.mu.Unlock()
	if leak {
		t.Fatal("forwarded to another member")
	}
	fake := base64.RawStdEncoding.EncodeToString([]byte("payload"))
	b.receiveText(ba, ba.other+"."+ba.token+"."+id+"."+fake)
	b.receiveText(ba, ba.other+"."+unique(12)+"."+unique(16)+"."+fake)
	b.receiveText(ba, unique(12)+"."+ba.token+"."+unique(16)+"."+fake)
	b.receiveText(ba, ba.other+"."+ba.token+"."+unique(16)+"."+base64.RawStdEncoding.EncodeToString([]byte("\u202E")))
	ba.engine.view.Verify = "different"
	b.receiveText(ba, ba.other+"."+ba.token+"."+unique(16)+"."+fake)
	ba.engine.view.Verify = ba.engine.ext.Verify
	if len(b.messages) != 1 {
		t.Fatal("forged, unreadable or duplicate frame accepted")
	}
	for i := 0; i < 40; i++ {
		ba.receivedText.deadline = time.Time{}
		b.receiveText(ba, ba.other+"."+ba.token+"."+fmt.Sprintf("%032x", i)+"."+fake)
	}
	if len(b.messages) != groupTextHistory || b.messages[0].ID != fmt.Sprintf("%032x", 40-groupTextHistory) || messages[0].ID != id {
		t.Fatal("bounded inbox or snapshot")
	}
	raw, err := os.ReadFile(filepath.Join(b.folder, "mesh.json"))
	if err != nil || strings.Contains(string(raw), "payload") || strings.Contains(string(raw), id) || strings.Contains(string(raw), "Messages") {
		t.Fatal("persisted text")
	}
	if !b.action(groupRequest{Action: "leave", Room: b.profile.Room}) || len(b.view().Messages) != 0 {
		t.Fatal("did not clear on leave")
	}
}
