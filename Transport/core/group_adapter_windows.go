//go:build windows

package main

import (
	"context"
	"net/netip"
	"strconv"
)

func init() { platformGroupAdapter = openAdapter }

// Group and pair endpoints have disjoint encodings. Each subnet supplies
// 250 stable virtual slots. Reserved bytes never represent a route.
func decodeGroupAdapter(b [2]byte) (adapterPair, error) {
	if b[0] == 0 || b[0] == 255 || b[1] < 4 || b[1] > groupMax+3 {
		return adapterPair{}, errAdapter
	}
	a := groupIP(b[0], b[1]-3)
	return adapterPair{a, a}, nil
}

func adapterPeers(pair adapterPair) []netip.Addr {
	if pair.local == pair.peer {
		return nil
	}
	return []netip.Addr{pair.peer}
}

func adapterAllows(pair adapterPair, packet []byte, outbound bool) bool {
	peer := pair.peer
	if pair.local == peer {
		if len(packet) < 20 {
			return false
		}
		slot := packet[15]
		if outbound {
			slot = packet[19]
		}
		if slot == 0 || slot > groupMax {
			return false
		}
		peer = groupIP(pair.local.As4()[2], slot)
		if peer == pair.local {
			return false
		}
	}
	if outbound {
		return allowIPv4(packet, pair.local, peer)
	}
	return allowIPv4(packet, peer, pair.local)
}

func groupRouteCommand(index uint32, pair adapterPair, b []byte) []string {
	if pair.local != pair.peer || pair.local.As4()[1] != groupOctet || index == 0 || len(b) != 20 || b[0] != 0 || b[1] > 1 || b[2] == 0 || b[2] > groupMax || b[2] == pair.local.As4()[3] {
		return nil
	}
	for _, v := range b[3:] {
		if v != 0 {
			return nil
		}
	}
	action := "delete"
	if b[1] == 1 {
		action = "add"
	}
	peer := groupIP(pair.local.As4()[2], b[2])
	return []string{"interface", "ipv4", action, "route", "prefix=" + peer.String() + "/32", "interface=" + strconv.FormatUint(uint64(index), 10), "store=active"}
}

func (d *windowsAdapter) changeGroupRoute(ctx context.Context, pair adapterPair, b []byte) bool {
	args := groupRouteCommand(d.index, pair, b)
	if args == nil {
		return false
	}
	return runAdapterCommands(ctx, [][]string{args}) == nil
}
