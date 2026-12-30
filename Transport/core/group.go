package main

import (
	"context"
	"net/netip"
)

// One mesh edge per mutually verified Transport session. Nothing in this
// channel can select a peer's privileged adapter or change the default route.
const groupOctet = 215
const groupMax = 250

var platformGroupAdapter deviceFactory

func groupIP(subnet, slot byte) netip.Addr {
	return netip.AddrFrom4([4]byte{10, groupOctet, subnet, slot})
}

type groupPipe struct {
	ctx     context.Context
	stop    context.CancelFunc
	lease   *portIP
	control chan string
	data    chan frameIP
	texts   chan string
	mcp     chan string
	proofs  chan string
	media   *peerInbox
	signals <-chan extensionEvent
}

func (p *groupPipe) receive(s string) {
	if len(s) >= 4 && s[:4] == "g1:i" {
		if len(s) <= groupProofWireMax {
			select {
			case p.proofs <- s[4:]:
			default:
			}
		}
		return
	}
	if len(s) >= 4 && s[:4] == "g1:m" {
		if len(s) <= groupMCPWireMax {
			select {
			case p.mcp <- s[4:]:
			default:
			}
		}
		return
	}
	if len(s) >= 4 && s[:4] == "g1:t" {
		if len(s) <= groupTextWireMax {
			select {
			case p.texts <- s[4:]:
			default:
			}
		}
		return
	}
	if len(s) < 4 || len(s) > 2048 || s[:3] != "g1:" {
		return
	}
	if s[3] == 'd' {
		if p.lease == nil {
			return
		}
		select {
		case p.data <- frameIP{owner: p.lease, body: s[4:]}:
		default:
		}
	} else {
		select {
		case p.control <- s[3:]:
		default:
			p.stop()
		}
	}
}
