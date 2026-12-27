//go:build !windows

package main

import (
	"context"
	"net"
)

// Per-room adapter selection is currently a Windows setting only.
func loadDirectRoute(string) (*directRoute, error) { return nil, nil }

func bindDirectUDP(context.Context, string, *net.UDPAddr, uint32) (*net.UDPConn, error) {
	return nil, errDirectRoute
}
