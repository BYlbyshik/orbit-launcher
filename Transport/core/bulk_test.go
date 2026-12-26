package main

import (
	"context"
	"strings"
	"testing"
	"time"
)

// An offer describes a stream. Even multi-gigabyte sizes must not reserve
// storage or make any bytes eligible for receipt before a local decision.
func TestOrbitBulkLargeOffer(t *testing.T) {
	b := newBulk(context.Background())
	defer b.shutdown()
	b.view.Capable = true
	id := strings.Repeat("a", 32)
	b.receive(id, "o"+string(pack(bulkOffer{Name: "test", Size: -1})))
	if b.active != nil {
		t.Fatal("negative size")
	}
	for _, size := range []int64{0, 5<<30 + 123, 1 << 42} {
		b.receive(id, "o"+string(pack(bulkOffer{Name: "../folder/test.bin", Size: size})))
		x := b.active
		if x == nil || b.view.Size != size || b.view.Name != "test.bin" || b.view.Phase != "incoming" {
			t.Fatal("offer metadata")
		}
		b.receive(id, "dYWJj")
		b.receive(id, "accept")
		b.receive(id, "done")
		if x.dst != nil || b.view.Done != 0 || len(x.in) != 0 || b.view.Phase != "incoming" || len(b.ctrl) != 0 {
			t.Fatal("received bytes before local consent")
		}
		b.receive(strings.Repeat("b", 32), "cancel")
		if b.active != x {
			t.Fatal("another transfer can cancel")
		}
		b.receive(id, "cancel")
		if b.active != nil || x.ctx.Err() == nil {
			t.Fatal("cancel")
		}
	}
	b.receive(id, "o"+string(pack(bulkOffer{Name: "expired", Size: 1})))
	b.tick(time.Now().Add(11 * time.Minute))
	if b.active != nil || b.view.Phase != "failed" {
		t.Fatal("consent must expire")
	}
}
