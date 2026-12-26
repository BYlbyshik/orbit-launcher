//go:build windows

package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"io"
	"os"
	"reflect"
	"testing"
	"testing/iotest"
	"time"

	"golang.org/x/sys/windows"
)

// All cases are local. Never run the elevation path, load the embedded DLL,
// create an adapter, start netsh or touch the machine's network configuration.
func TestAdapterAddressScope(t *testing.T) {
	for i := 1; i <= 254; i++ {
		for side := byte(1); side <= 2; side++ {
			input := [2]byte{byte(i), side}
			pair, err := decodeAdapterPair(input)
			if err != nil {
				t.Fatal(err)
			}
			got, err := encodeAdapterPair(pair.local.String(), pair.peer.String())
			if err != nil || got != input {
				t.Fatal("pair round trip", input)
			}
		}
	}
	for _, bad := range [][2]byte{{0, 1}, {255, 2}, {1, 0}, {1, 3}, {17, 255}} {
		if _, err := decodeAdapterPair(bad); err == nil {
			t.Fatal("unexpected interface", bad)
		}
	}
	for _, bad := range [][2]string{
		{"10.214.2.1", "10.214.2.1"}, {"10.214.2.1", "10.214.3.2"},
		{"10.214.2.1", "0.0.0.0/0"}, {"192.168.10.1", "192.168.10.2"},
		{"::ffff:10.214.2.1", "10.214.2.2"}, {"10.214.1.1", "10.214.1.2/24"},
		{"10.214.2.1", "10.214.2.2 store=persistent"},
	} {
		if _, err := encodeAdapterPair(bad[0], bad[1]); err == nil {
			t.Fatal("accepted foreign address", bad)
		}
	}
	pair, _ := decodeAdapterPair([2]byte{38, 2})
	want := [][]string{
		{"interface", "ipv4", "set", "subinterface", "interface=17", "mtu=1280", "store=active"},
		{"interface", "ipv4", "add", "address", "name=17", "address=10.214.38.2", "mask=255.255.255.255", "store=active"},
		{"interface", "ipv4", "add", "route", "prefix=10.214.38.1/32", "interface=17", "store=active"},
	}
	if !reflect.DeepEqual(adapterCommands(17, pair), want) {
		t.Fatal("route scope changed")
	}
	hash := sha256.Sum256(adapterDLL)
	if hex.EncodeToString(hash[:]) != adapterDigest {
		t.Fatal("unexpected adapter library")
	}
}

func TestAdapterPacketBoundaries(t *testing.T) {
	var wire bytes.Buffer
	for _, size := range []int{20, 37, ipMTU} {
		payload := bytes.Repeat([]byte{77}, size)
		if n, err := writeAdapterPacket(&wire, payload); err != nil || n != size {
			t.Fatal("write", size, err)
		}
	}
	var buf [ipMTU]byte
	reader := iotest.OneByteReader(&wire)
	if n, err := readAdapterPacket(reader, buf[:]); n != 20 || err != nil {
		t.Fatal("first packet", n, err)
	}
	if _, err := readAdapterPacket(reader, buf[:20]); err != io.ErrShortBuffer {
		t.Fatal("did not consume oversized packet")
	}
	if n, err := readAdapterPacket(reader, buf[:]); n != ipMTU || err != nil || !bytes.Equal(buf[:], bytes.Repeat([]byte{77}, ipMTU)) {
		t.Fatal("last packet", n, err)
	}
	if _, err := readAdapterPacket(reader, buf[:]); err != io.EOF {
		t.Fatal("expected EOF")
	}
	for _, bad := range [][]byte{{0}, {0, 19}, {0, 20, 1}, {5, 1}, {255, 255}} {
		if _, err := readAdapterPacket(bytes.NewReader(bad), buf[:]); err == nil {
			t.Fatal("malformed frame")
		}
	}
	for _, n := range []int{0, 19, ipMTU + 1} {
		if _, err := writeAdapterPacket(&wire, make([]byte, n)); err == nil {
			t.Fatal("malformed write")
		}
	}
}

func TestAdapterLocalPipe(t *testing.T) {
	pid := windows.GetCurrentProcessId()
	for _, bad := range []string{"", "..", "network", "0123456789abcdef0123456789abcde/"} {
		if _, err := brokerPipeName(pid, bad); err == nil {
			t.Fatal("accepted pipe path")
		}
	}
	name, err := brokerPipeName(pid, brokerRandom())
	if err != nil {
		t.Fatal(err)
	}
	user, err := windows.GetCurrentProcessToken().GetTokenUser()
	if err != nil {
		t.Fatal(err)
	}
	sa, err := brokerSecurity("(A;;GA;;;BA)(A;;GA;;;" + user.User.Sid.String() + ")")
	if err != nil {
		t.Fatal(err)
	}
	server, err := windows.CreateNamedPipe(name, windows.PIPE_ACCESS_DUPLEX|windows.FILE_FLAG_FIRST_PIPE_INSTANCE|windows.FILE_FLAG_OVERLAPPED,
		windows.PIPE_TYPE_BYTE|windows.PIPE_REJECT_REMOTE_CLIENTS, 1, 65536, 65536, 0, sa)
	if err != nil {
		t.Fatal(err)
	}
	defer func() {
		if server != windows.InvalidHandle {
			windows.CloseHandle(server)
		}
	}()
	client, err := windows.CreateFile(name, windows.GENERIC_READ|windows.GENERIC_WRITE, 0, nil, windows.OPEN_EXISTING,
		windows.FILE_FLAG_OVERLAPPED|windows.SECURITY_SQOS_PRESENT|windows.SECURITY_IDENTIFICATION, 0)
	if err != nil {
		t.Fatal(err)
	}
	remote := os.NewFile(uintptr(client), "synthetic-adapter")
	defer remote.Close()
	self, _ := windows.GetCurrentProcess()
	if err = waitAdapterClient(context.Background(), server, self); err != nil {
		t.Fatal(err)
	}
	var other uint32
	if windows.GetNamedPipeClientProcessId(server, &other) != nil || pid != other || sameAdapterProcess(self, other) {
		t.Fatal("same-process connection could impersonate the broker")
	}
	local := os.NewFile(uintptr(server), "synthetic-adapter")
	server = windows.InvalidHandle
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	channel := &adapterChannel{pipe: local, stop: context.AfterFunc(ctx, func() { local.Close() })}
	defer channel.Close()
	if err = local.SetDeadline(time.Now().Add(5 * time.Second)); err != nil {
		t.Fatal(err)
	}
	if err = remote.SetDeadline(time.Now().Add(5 * time.Second)); err != nil {
		t.Fatal(err)
	}
	body := bytes.Repeat([]byte{37}, ipMTU)
	if _, err = channel.Write(body); err != nil {
		t.Fatal(err)
	}
	var buf [ipMTU]byte
	if n, err := readAdapterPacket(remote, buf[:]); n != ipMTU || err != nil || !bytes.Equal(buf[:], body) {
		t.Fatal("private pipe framing", err)
	}
	done := make(chan error, 1)
	go func() { _, err := channel.Read(buf[:]); done <- err }()
	cancel()
	select {
	case <-time.After(2 * time.Second):
		t.Fatal("pending read did not stop")
	case err := <-done:
		if err == nil {
			t.Fatal("unexpected packet")
		}
	}
}
