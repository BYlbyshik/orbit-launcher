package main

import (
	"bytes"
	"encoding/base64"
	"testing"
)

func TestNativeMediaFrame(t *testing.T) {
	const from, id = "0123456789abcdef", "abcdef0123456789abcdef01"
	var frame nativeMediaFrame
	data := make([]byte, nativeMTU+4)
	for i := range data {
		data[i] = byte(i)
	}
	for _, n := range []int{1200, 5, 6, 7, len(data), 99} {
		want := pack(Packet{from, "native-udp1", id, base64.RawStdEncoding.EncodeToString(data[:n])})
		if !bytes.Equal(frame.encode(from, id, data[:n]), want) {
			t.Fatalf("wire format changed at length %d", n)
		}
	}
	if allocs := testing.AllocsPerRun(100, func() { frame.encode(from, id, data) }); allocs != 0 {
		t.Fatalf("steady-state media formatting allocated %g objects", allocs)
	}
}

func BenchmarkNativeMediaFrame(b *testing.B) {
	const from, id = "0123456789abcdef", "abcdef0123456789abcdef01"
	data := make([]byte, 1200)
	b.Run("legacy", func(b *testing.B) {
		for b.Loop() {
			pack(Packet{from, "native-udp1", id, base64.RawStdEncoding.EncodeToString(data)})
		}
	})
	b.Run("reused", func(b *testing.B) {
		var frame nativeMediaFrame
		for b.Loop() {
			frame.encode(from, id, data)
		}
	})
}
