package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"image"
	"image/jpeg"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

func avatarSample(t *testing.T, side int) (string, string) {
	img := image.NewGray(image.Rect(0, 0, side, side))
	var seed uint32 = 9
	for i := range img.Pix {
		seed = seed*1664525 + 1013904223
		img.Pix[i] = byte(seed >> 24)
	}
	var buf bytes.Buffer
	for q := 90; q > 0; q-- {
		buf.Reset()
		if err := jpeg.Encode(&buf, img, &jpeg.Options{Quality: q}); err != nil {
			t.Fatal(err)
		}
		if buf.Len() <= avatarLimit {
			break
		}
	}
	digest := sha256.Sum256(buf.Bytes())
	return hex.EncodeToString(digest[:]), base64.StdEncoding.EncodeToString(buf.Bytes())
}

func TestAvatarMeshDesktopMobile(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	ab, ba := mockMeshPair(t, a, b)
	hash, photo := avatarSample(t, 256)
	if len(photo) < 32768 || !avatarJPEG(photo, hash) {
		t.Fatal("fixture too small or invalid")
	}
	mobile := &mobileGroup{service: b}
	phone := func(action, code string) groupView {
		cmd := groupRequest{Room: b.profile.Room, Peer: ba.remote.ID, Ticket: ba.id, Action: action, Code: code}
		var v groupView
		if json.Unmarshal([]byte(mobile.command(b.folder, string(pack(cmd)), false)), &v) != nil {
			t.Fatal("mobile", action)
		}
		return v
	}
	pc := func(action, code string) groupView {
		cmd := groupRequest{Room: a.profile.Room, Peer: ab.remote.ID, Ticket: ab.id, Action: action, Code: code}
		request := httptest.NewRequest("POST", "/group", bytes.NewReader(pack(cmd)))
		request.Header.Set("Content-Type", "application/json")
		response := httptest.NewRecorder()
		a.serve(response, request)
		var v groupView
		if response.Code != 200 || json.Unmarshal(response.Body.Bytes(), &v) != nil {
			t.Fatal("desktop", action, response.Code)
		}
		return v
	}
	for _, reverse := range []bool{false, true} {
		host, client, send, get := a, b, pc, phone
		sender, receiver := ab, ba
		if reverse {
			host, client, send, get = b, a, phone, pc
			sender, receiver = ba, ab
		}
		send("avatar-publish", hash)
		eventually(t, "revision only", func() bool {
			row := authorityMember(client, receiver.remote.ID)
			return row.AvatarKnown && row.Avatar == hash
		})
		send("avatar-send", photo)
		client.mu.Lock()
		prefix := receiver.other + "." + receiver.token + "."
		client.receiveAvatar(receiver, prefix+"d"+hash+"0M"+photo[:avatarChunk])
		if receiver.avatar.data != "" || receiver.avatar.ready {
			client.mu.Unlock()
			t.Fatal("unsolicited photo")
		}
		client.mu.Unlock()
		get("avatar-get", hash)
		eventually(t, "explicit request", func() bool { return authorityMember(host, sender.remote.ID).AvatarRequested })
		send("avatar-send", photo)
		eventually(t, "JPEG reassembled", func() bool { return authorityMember(client, receiver.remote.ID).AvatarReady })
		client.mu.Lock()
		state := client.view()
		client.takeAvatar(&state, groupRequest{Action: "avatar-read", Room: client.profile.Room, Peer: receiver.remote.ID, Ticket: "stale", Code: hash})
		client.mu.Unlock()
		if state.AvatarData != "" || get("avatar-read", strings.Repeat("a", 64)).AvatarData != "" ||
			get("avatar-read", hash).AvatarData != photo || get("avatar-read", hash).AvatarData != "" {
			t.Fatal("read scope")
		}
		get("avatar-get", hash)
		if authorityMember(host, sender.remote.ID).AvatarRequested {
			t.Fatal("duplicate response")
		}
		send("avatar-publish", "")
		eventually(t, "removal", func() bool {
			row := authorityMember(client, receiver.remote.ID)
			return row.AvatarKnown && row.Avatar == "" && !row.AvatarReady
		})
	}
}

func TestAvatarValidation(t *testing.T) {
	hash, photo := avatarSample(t, 128)
	if avatarJPEG(photo, hash) || avatarJPEG(strings.Repeat("a", avatarChars+4), hash) || avatarRevision(strings.ToUpper(hash)) || avatarRevision("short") {
		t.Fatal("invalid image accepted")
	}
}

func TestAvatarInterruptedDownload(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	p, _ := mockMeshPair(t, a, b)
	hash, photo := avatarSample(t, 256)
	a.mu.Lock()
	prefix := p.other + "." + p.token + "."
	p.avatar = peerAvatar{known: true, revision: hash, ownKnown: true, own: hash, want: hash, lastPull: time.Now()}
	a.receiveAvatar(p, prefix+"d"+hash+"0M"+photo[:avatarChunk])
	started := p.avatar.data != ""
	pipe := p.pipe
	a.mu.Unlock()
	a.pausePeer(p, pipe, true)
	a.mu.Lock()
	a.receiveAvatar(p, prefix+"q"+hash)
	paused := !p.avatar.ownKnown && p.avatar.data == "" && !p.avatar.requested && p.avatar.want == ""
	a.mu.Unlock()
	a.pausePeer(p, pipe, false)
	if !started || !paused || authorityMember(a, p.remote.ID).AvatarOwnKnown {
		t.Fatal("restart must discard partial bytes and reannounce")
	}
}
