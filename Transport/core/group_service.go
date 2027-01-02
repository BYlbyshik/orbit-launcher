package main

import (
	"crypto/ed25519"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"
	"unicode"
	"unicode/utf8"
)

type groupIdentity struct {
	ID    string
	Alias string
	Slot  byte
	Share bool
}
type groupProfile struct {
	Auth                *groupAuthority `json:",omitempty"`
	NoVPN               []string        `json:",omitempty"`
	Stun                string          `json:",omitempty"`
	Room, Name, Founder string
	Subnet              byte
	Self                groupIdentity
	Members             []groupIdentity
}
type groupCard struct {
	Owner, Public, Signature []byte
	Epochs                   *groupEpochs `json:",omitempty"`
	Permit                   *groupPermit `json:",omitempty"`
	MembersOnly              bool         `json:",omitempty"`
	Target                   string       `json:",omitempty"`
	Extended                 bool         `json:",omitempty"`
	Room, Name, Founder      string
	Subnet                   byte
	Sender                   groupIdentity
	Used                     []byte
	Code                     string
}
type groupRequest struct {
	pair                                                   *groupIdentity // Local only, never populated by JSON.
	Paused                                                 []string
	Stun                                                   string
	Action, Name, Alias, Code, Room, Ticket, Peer, Session string
	Share                                                  bool
}
type groupMemberView struct {
	AvatarKnown, AvatarOwnKnown, AvatarRequested, AvatarReady bool `json:",omitempty"`
	Avatar, AvatarOwn string `json:",omitempty"`
	vpnRequestView
	TextReceipts                              []string `json:",omitempty"`
	ChatBinding, ChatProof                    string   `json:",omitempty"`
	MCPReady                                  bool
	Approved, CanRevoke                       bool
	ID, Ticket, Name, Address, Phase, Binding string
	Founder, Allowed, Remote, Linked, Active  bool
	MediaReady, IncomingCall, IncomingFile    bool
	Tx, Rx                                    uint64
}
type groupPending struct {
	Coordinated                                      bool
	Recovery, Allowed                                bool
	Bridged                                          bool
	ViaName                                          string
	PathHint                                         string
	Ticket, Peer, Session, Code, Verify, Name, Stage string
	Seconds                                          int
	Local, Remote, Capable                           bool
}
type groupView struct {
	Diagnostics []diagnosticRecord `json:",omitempty"`
	AvatarData string `json:",omitempty"`
	Directory                                        []directoryEntry
	DirectoryReady                                   bool
	Coordination                                     string
	MCPEnabled                                       bool
	MCPEndpoint                                      string
	MCPToken                                         string `json:",omitempty"`
	MCPEvents                                        []mcpEvent
	Managed, NeedsApproval, Revoked, CanInvite       bool
	OwnerID                                          string
	Forgotten                                        []groupMemberView
	Messages, SentMessages                           []groupText
	Stun                                             string
	Room, Self, Name, Alias, Address, Error          string
	Share, Founder, Starting, Active, Ready, Joining bool
	Members                                          []groupMemberView
	Hints                                            []groupHint
	Offers                                           []bridgeOffer
	Pending                                          *groupPending
}
type groupService struct {
	diagnostics nativeDiagnostics
	coordinator                     *roomCoordinator
	mcp                             groupMCP
	mcpAPI                          *orbitMCPServer
	key                             ed25519.PrivateKey
	messages, sentMessages          []groupText
	mu                              sync.Mutex
	closed, loaded, joining, broken bool
	folder                          string
	profile                         groupProfile
	peers                           map[string]*groupPeer
	hints                           map[string]groupHint
	bridge                          bridgeDirectory
	pending                         *groupPeer
	device                          *groupDevice
	issue                           string
	open                            deviceFactory
}

type groupPeer struct {
	diagnosticVerification bool
	avatar peerAvatar
	reconnecting bool
	vpnRequestState
	directory                       peerDirectory
	coordinated                     bool
	chatIdentity                    groupChatIdentity
	mcp                             peerMCP
	recovery                        bool
	replaces                        string
	owner, public                   []byte
	permit, issued                  *groupPermit
	epochs                          groupEpochs
	admitted, membersOnly           bool
	expectedSlot                    byte
	bridgeCapable                   bool
	bridge                          *bridgeProgress
	access                          string
	sentText, receivedText          groupChatWindow
	media                           peerMedia
	binding                         string
	id, expected                    string
	remote                          groupIdentity
	engine                          *Engine
	link                            *ipLink
	pipe                            *groupPipe
	born                            time.Time
	hello, mine, theirs, up, routed bool
	token, other                    string
	tx, rx                          uint64
}

func validGroupID(s string) bool {
	if len(s) != 24 {
		return false
	}
	_, err := hex.DecodeString(s)
	return err == nil
}
func groupLabel(s string) bool {
	if s == "" || strings.TrimSpace(s) != s || utf8.RuneCountInString(s) > 30 {
		return false
	}
	for _, r := range s {
		if !unicode.IsPrint(r) {
			return false
		}
	}
	return true
}
func (id groupIdentity) valid() bool {
	return validGroupID(id.ID) && groupLabel(id.Alias) && id.Slot > 0 && id.Slot <= groupMax
}

// A remote invitation can describe the ICE mode, never the STUN endpoint.
func validGroupStun(uri string) bool {
	return uri == "" || validateDirectSTUN(uri) == nil
}
func (p groupProfile) config(answer bool) Config {
	cfg := Config{Mode: "direct-rtc", Count: 1, Compact: true}
	if p.Stun != "" {
		cfg.Mode = directSTUNMode
		cfg.Stun = p.Stun
		cfg.ExtendedICE = answer
	}
	return cfg
}
func (g *groupService) modeMatches(c groupCard, local string) bool {
	if c.Extended == (local != "") {
		return true
	}
	g.diagnostics.add(diagCoordModeMismatch)
	g.issue = "Разные режимы. Выберите на обоих ПК «Через интернет» со STUN или «По локальной сети» и обменяйтесь новыми кодами."
	return false
}
func (p groupProfile) valid() bool {
	if !validGroupStun(p.Stun) {
		return false
	}
	if !validGroupID(p.Room) || !validGroupID(p.Founder) || !groupLabel(p.Name) || !p.Self.valid() || p.Subnet == 0 || p.Subnet == 255 {
		return false
	}
	ids := map[string]bool{p.Self.ID: true}
	slots := map[byte]bool{p.Self.Slot: true}
	for _, id := range p.Members {
		if !id.valid() || ids[id.ID] || slots[id.Slot] {
			return false
		}
		ids[id.ID] = true
		slots[id.Slot] = true
	}
	for _, id := range p.NoVPN {
		if !ids[id] || id == p.Self.ID {
			return false
		}
		delete(ids, id)
	}
	return p.authValid()
}
func (p groupProfile) knownMember(id string) bool {
	for _, m := range p.Members {
		if m.ID == id {
			return true
		}
	}
	return false
}

func (p groupProfile) vpnAllowed(id string) bool {
	for _, blocked := range p.NoVPN {
		if id == blocked {
			return false
		}
	}
	return p.knownMember(id)
}

func (p groupProfile) withVPN(id string, on bool) groupProfile {
	before := p.NoVPN
	p.NoVPN = nil
	for _, other := range before {
		if other != id {
			p.NoVPN = append(p.NoVPN, other)
		}
	}
	if !on {
		p.NoVPN = append(p.NoVPN, id)
	}
	return p
}
func (g *groupService) load() {
	if g.loaded {
		return
	}
	g.loaded = true
	if g.open == nil {
		g.open = platformGroupAdapter
	}
	g.peers = make(map[string]*groupPeer)
	g.hints = make(map[string]groupHint)
	b, err := os.ReadFile(filepath.Join(g.folder, "mesh.json"))
	if os.IsNotExist(err) {
		return
	}
	read := err == nil && g.readProfile(b)
	if read && !validGroupStun(g.profile.Stun) {
		// Older group settings accepted endpoints the transport could not use.
		// Keep the room, identities and address assignments recoverable.
		g.profile.Stun = ""
		g.issue = "Проверьте адрес STUN в настройках сети. Пока доступен только локальный режим."
	}
	if !read || !g.profile.valid() {
		g.profile = groupProfile{}
		g.broken = true
		g.issue = "Не удалось прочитать профиль сети или открыть ключ текущего пользователя. Файл сохранён без изменений."
		return
	}
	if g.profile.Auth == nil && g.profile.Self.ID == g.profile.Founder {
		if g.profile.Self.Slot != 1 || !g.initOwner(g.profile) {
			g.broken = true
			g.issue = "Не удалось защитить ключ создателя. Старый профиль сохранён."
		}
	} else if g.profile.Auth == nil {
		g.issue = groupRenew
	}
}
func (g *groupService) save(profile groupProfile) bool {
	if g.broken || !profile.valid() {
		return false
	}
	var record any = profile
	if profile.Auth != nil {
		if !ed25519.PublicKey(profile.localPublic()).Equal(ed25519.PublicKey(g.public())) {
			return false
		}
		record = groupStore{Version: 2, Profile: profile}
	}
	data, err := json.Marshal(record)
	if err != nil {
		return false
	}
	filename := filepath.Join(g.folder, "mesh.json")
	temp := filename + "." + unique(6) + ".tmp"
	if os.WriteFile(temp, data, 0600) != nil || os.Rename(temp, filename) != nil {
		os.Remove(temp)
		g.issue = "Не удалось сохранить профиль сети."
		return false
	}
	g.profile = profile
	g.joining = false
	return true
}

func (g *groupService) close() {
	g.mu.Lock()
	defer g.mu.Unlock()
	g.closed = true
	g.disconnect()
}
func (g *groupService) disconnect() {
	g.stopCoordinator()
	g.disableMCP(false)
	g.messages, g.sentMessages = nil, nil
	g.bridge = bridgeDirectory{}
	g.stopDevice()
	for _, p := range g.peers {
		g.drop(p)
	}
	g.pending = nil
}
func (g *groupService) drop(p *groupPeer) {
	g.removeBridge(p)
	g.unbind(p)
	delete(g.peers, p.id)
	if p == g.pending {
		g.pending = nil
		if g.joining {
			g.profile = groupProfile{}
			g.joining = false
		}
	}
	if p.engine != nil {
		go p.engine.command("clear", Config{}, "")
	}
}
func (g *groupService) memberAllowed(i groupIdentity) bool {
	if !i.valid() || i.ID == g.profile.Self.ID || i.Slot == g.profile.Self.Slot {
		return false
	}
	for _, m := range g.profile.Members {
		if (m.ID == i.ID) != (m.Slot == i.Slot) {
			return false
		}
	}
	return true
}
func (g *groupService) remember(p *groupPeer) bool { return g.rememberWith(p, g.profile) }
func (g *groupService) rememberWith(p *groupPeer, next groupProfile) bool {
	if !g.memberAllowed(p.remote) {
		return false
	}
	next.Members = nil
	for _, m := range g.profile.Members {
		if m.ID != p.remote.ID {
			next.Members = append(next.Members, m)
		}
	}
	next.Members = append(next.Members, p.remote)
	// A user's explicit choice only applies to this handshake. Automatic
	// reconnects and later alias updates always preserve existing restrictions.
	if g.pending == p {
		// Plain allow may restore an existing, signed relationship, never
		// silently enable a new IP route after enrollment, migration or forget.
		keep := p.access == "allow" && g.profile.approved(p.remote.ID)
		if !keep {
			next = next.withVPN(p.remote.ID, p.access == "allow-vpn")
		}
	}
	if !g.save(next) {
		return false
	}
	delete(g.hints, p.remote.ID)
	return true
}
func (g *groupService) member(id string) *groupPeer {
	for _, p := range g.peers {
		// During manual recovery the verified old edge remains the only
		// selectable route until the replacement passes bilateral consent.
		if p.remote.ID == id && !(p == g.pending && p.recovery) {
			return p
		}
	}
	return nil
}

func (g *groupService) card(raw string) string {
	if !strings.HasPrefix(raw, "ORB3.") && !strings.HasPrefix(raw, "ANS3.") {
		return ""
	}
	p := g.profile
	c := groupCard{Room: p.Room, Name: p.Name, Founder: p.Founder, Subnet: p.Subnet, Sender: p.Self, Code: raw, Extended: p.Stun != ""}
	if g.pending != nil {
		c.Target = g.pending.expected
		c.MembersOnly = g.pending.membersOnly
	}
	var used [256]bool
	used[1] = true
	if p.Auth != nil {
		for _, m := range p.Auth.Grants {
			used[m.Slot] = true
		}
	}
	for _, m := range p.Members {
		used[m.Slot] = true
	}
	for _, m := range g.hints {
		used[m.Slot] = true
	}
	for slot := byte(1); slot <= groupMax; slot++ {
		if used[slot] || p.Auth != nil && p.Auth.Epochs.at(slot) == 65535 {
			c.Used = append(c.Used, slot)
		}
	}
	g.signCard(&c)
	b, _ := json.Marshal(c)
	prefix := "OG3."
	if strings.HasPrefix(raw, "ANS3.") {
		prefix = "GA3."
	}
	return prefix + base64.RawURLEncoding.EncodeToString(b)
}
func readGroupCard(raw string, offer bool) (groupCard, bool) {
	raw = cleanDirectCode(raw)
	prefix, inside := "GA3.", "ANS3."
	if offer {
		prefix, inside = "OG3.", "ORB3."
	}
	var c groupCard
	if !strings.HasPrefix(raw, prefix) || len(raw) > 28000 {
		return c, false
	}
	b, err := base64.RawURLEncoding.Strict().DecodeString(raw[len(prefix):])
	if err != nil || json.Unmarshal(b, &c) != nil || len(c.Code) > 15000 || !strings.HasPrefix(c.Code, inside) ||
		!c.Sender.valid() || !validGroupID(c.Room) || !validGroupID(c.Founder) || !groupLabel(c.Name) || c.Subnet == 0 || c.Subnet == 255 {
		return c, false
	}
	return c, true
}
func (g *groupService) compatible(c groupCard) bool {
	return g.compatibleReplacing(c, "")
}
func (g *groupService) compatibleReplacing(c groupCard, replaces string) bool {
	p := g.profile
	old := g.member(c.Sender.ID)
	if (c.Target != "" && c.Target != p.Self.ID) || p.Room != c.Room || p.Subnet != c.Subnet || p.Founder != c.Founder || !g.memberAllowed(c.Sender) || old != nil && old.id != replaces {
		g.issue = "Проверьте сеть и адрес. Нельзя заменить активного участника или занять уже известный адрес."
		return false
	}
	return true
}

func (g *groupService) startPeer(r groupRequest) bool {
	if g.pending != nil {
		g.diagnostics.add(diagOg3Busy)
		return false
	}
	recovery := r.Action == "recover"
	var replaces string
	if recovery {
		r.Action = "offer"
		if r.Code != "" {
			r.Action = "answer"
		}
		replaces = r.Ticket
	}
	membersOnly := r.Action == "offer-member"
	if membersOnly {
		r.Action = "offer"
	}
	if g.profile.revoked() {
		g.issue = groupDenied
		return false
	}
	// Read the local choice afresh on both sides of each new ICE exchange.
	// Existing connections keep their sockets until the user reconnects.
	route, err := loadDirectRoute(g.folder)
	if err != nil {
		g.diagnostics.add(diagOg3RouteFailed)
		g.issue = err.Error()
		return false
	}
	if r.Action == "offer" {
		if g.profile.Auth == nil {
			if g.profile.Room == "" || membersOnly || r.Peer != g.profile.Founder {
				g.issue = groupRenew
				return false
			}
		} else if !g.profile.owner() && r.Peer == "" && !membersOnly {
			g.issue = "Приглашать новых участников может только создатель сети."
			return false
		}
	}
	var card groupCard
	if r.Action == "answer" {
		var ok bool
		card, ok = readGroupCard(r.Code, true)
		if !ok || (r.Peer != "" && card.Sender.ID != r.Peer) || (card.Target != "" && card.Target != g.profile.Self.ID) {
			g.diagnostics.add(diagOg3Invalid)
			g.issue = errInvalidCard.Error()
			return false
		}
		if recovery {
			r.Peer = card.Sender.ID
		}
	}
	var id groupIdentity
	var msg string
	var slot byte
	if recovery {
		if !g.recoverable(r.Peer, replaces) {
			return false
		}
		if r.Action == "answer" && !g.recoveryCard(card, true) {
			return false
		}
	}
	if r.Peer != "" {
		if !recovery && g.member(r.Peer) != nil {
			return false
		}
		if !g.profile.knownMember(r.Peer) && r.Peer != g.profile.Founder && !(g.profile.owner() && g.profile.Auth.grant(r.Peer) != nil) && !(membersOnly && validGroupID(r.Peer)) {
			hint, ok := g.hints[r.Peer]
			if r.pair != nil && r.pair.ID == r.Peer && g.memberAllowed(*r.pair) {
				slot = r.pair.Slot
			} else if !ok || !hint.Share || !g.memberAllowed(hint.groupIdentity) {
				return false
			} else {
				slot = hint.Slot
			}
		}
	}
	if r.Action == "answer" {
		c := card
		if slot != 0 && slot != c.Sender.Slot {
			g.issue = errInvalidCard.Error()
			return false
		}
		if !g.verifyCard(c, true) {
			return false
		}
		if c.MembersOnly && g.profile.Auth == nil {
			g.issue = groupRenew
			return false
		}
		local := g.profile.Stun
		if g.profile.Room == "" {
			local = r.Stun
		}
		if !g.modeMatches(c, local) {
			return false
		}
		if g.profile.Room == "" {
			if !groupLabel(r.Alias) {
				return false
			}
			var taken [256]bool
			taken[c.Sender.Slot] = true
			for _, slot := range c.Used {
				taken[slot] = true
			}
			var slot byte
			for n := byte(1); n <= groupMax; n++ {
				if !taken[n] {
					slot = n
					break
				}
			}
			if slot == 0 {
				g.issue = "В этой сети нет свободных адресов."
				return false
			}
			g.profile = groupProfile{Stun: r.Stun, Room: c.Room, Name: c.Name, Founder: c.Founder, Subnet: c.Subnet, Self: groupIdentity{unique(12), r.Alias, slot, r.Share}}
			g.joining = true
		}
		if !g.compatibleReplacing(c, replaces) {
			if g.joining {
				g.profile = groupProfile{}
				g.joining = false
			}
			return false
		}
		id = c.Sender
		msg = c.Code
	} else if g.profile.Room == "" {
		return false
	}
	p := &groupPeer{id: unique(12), expected: r.Peer, expectedSlot: slot, engine: newEngine(unique(8)), born: time.Now(), remote: id}
	p.engine.diagnostics = &g.diagnostics
	p.recovery, p.replaces = recovery, replaces
	if g.profile.Auth == nil && !g.newKey() {
		if g.joining {
			g.profile = groupProfile{}
			g.joining = false
		}
		return false
	}
	p.owner = card.Owner
	if g.profile.Auth != nil {
		p.owner = g.profile.Auth.Owner
	}
	p.public, p.permit = card.Public, card.Permit
	p.membersOnly = membersOnly || card.MembersOnly
	cfg := g.profile.config(r.Action == "answer")
	cfg.route = route
	if recovery {
		g.diagnostics.add(diagOg3Recover)
	}
	if r.Action == "answer" {
		g.diagnostics.add(diagOg3Answer)
	} else {
		g.diagnostics.add(diagOg3Offer)
	}
	if err := p.engine.command(r.Action, cfg, msg); err != nil {
		g.diagnostics.add(diagOg3Failed)
		g.issue = commandIssue(r.Action, err)
		if g.joining {
			g.profile = groupProfile{}
			g.joining = false
		}
		return false
	}
	g.peers[p.id] = p
	g.pending = p
	return true
}

type groupConfirm struct{ ok bool }

func (*groupConfirm) Header() http.Header         { return make(http.Header) }
func (*groupConfirm) Write(b []byte) (int, error) { return len(b), nil }
func (w *groupConfirm) WriteHeader(code int)      { w.ok = code == http.StatusNoContent }

func (g *groupService) action(r groupRequest) bool {
	if p := g.pending; p != nil && p.coordinated {
		switch r.Action {
		case "finish", "confirm", "allow", "allow-chat", "allow-vpn", "cancel":
			g.diagnostics.add(diagOg3Busy)
			return false
		}
	}
	return g.applyAction(r)
}

func (g *groupService) applyAction(r groupRequest) (accepted bool) {
	if strings.HasPrefix(r.Action, "avatar-") {
		g.avatarAction(r)
		return true // stale background polls must not clear, or replace, the user's last error
	}
	switch r.Action {
	case "offer", "offer-member", "answer", "finish", "confirm", "allow", "allow-chat", "allow-vpn", "recover":
		defer func() {
			if accepted {
				return
			}
			if g.profile.revoked() || g.issue == groupDenied || g.issue == groupRenew {
				g.diagnostics.add(diagOg3Denied)
			} else {
				g.diagnostics.add(diagOg3Rejected)
			}
		}()
	}
	if g.broken || g.closed || r.Room != g.profile.Room {
		return false
	}
	g.issue = ""
	if !validGroupStun(r.Stun) {
		g.diagnostics.add(diagCoordInvalid)
		g.issue = "Укажите адрес своей службы STUN в формате stun:имя:порт или отключите STUN."
		return false
	}
	if (r.Action == "confirm" || r.Action == "allow" || r.Action == "allow-chat" || r.Action == "allow-vpn") && r.Peer != "" && (g.pending == nil || g.pending.remote.ID != r.Peer) {
		return false
	}
	switch r.Action {
	case "vpn-request", "vpn-accept", "vpn-decline":
		return g.vpnRequestAction(r)
	case "directory-request", "directory-accept", "directory-decline":
		return g.directoryAction(r)
	case "coordinator":
		return g.configureCoordinator(r)
	case "bridge-offer", "bridge-answer", "bridge-manual", "bridge-decline":
		return g.bridgeAction(r)
	case "create":
		if g.profile.Room != "" || !groupLabel(r.Name) || !groupLabel(r.Alias) {
			return false
		}
		id := groupIdentity{unique(12), r.Alias, 1, r.Share}
		room := unique(12)
		a, _ := hex.DecodeString(room)
		return g.initOwner(groupProfile{Stun: r.Stun, Room: room, Name: r.Name, Founder: id.ID, Subnet: 1 + a[0]%254, Self: id})
	case "revoke-member":
		return g.revokeMember(r)
	case "offer", "offer-member", "answer", "recover":
		return g.startPeer(r)
	case "finish":
		p := g.pending
		if p == nil || p.id != r.Ticket || p.remote.ID != "" {
			g.issue = errNoOffer.Error()
			return false
		}
		c, ok := readGroupCard(r.Code, false)
		if !ok {
			g.diagnostics.add(diagOg3Invalid)
			g.issue = errInvalidCard.Error()
			return false
		}
		if c.Room != g.profile.Room || (r.Peer != "" && r.Peer != c.Sender.ID) || (p.expected != "" && p.expected != c.Sender.ID) || (p.expectedSlot != 0 && p.expectedSlot != c.Sender.Slot) {
			g.diagnostics.add(diagOg3Mismatch)
			g.issue = errWrongOffer.Error()
			return false
		}
		if p.recovery && !g.recoveryCard(c, false) {
			return false
		}
		if !g.verifyCard(c, false) {
			return false
		}
		if p.membersOnly && c.Sender.ID != g.profile.Founder && c.Permit == nil {
			g.issue = groupRenew
			return false
		}
		if !g.modeMatches(c, g.profile.Stun) || !g.compatibleReplacing(c, p.replaces) {
			return false
		}
		if err := p.engine.command("finish", Config{}, c.Code); err != nil {
			g.diagnostics.add(diagOg3Failed)
			g.issue = commandIssue("finish", err)
			return false
		}
		p.remote = c.Sender
		p.public, p.permit = c.Public, c.Permit
		if g.profile.Auth == nil {
			p.owner = c.Owner
		}
		return true
	case "confirm":
		p := g.pending
		if p == nil || p.id != r.Ticket || r.Session == "" || !p.checks(r.Session, false) {
			return false
		}
		req, _ := http.NewRequest("POST", "/extensions", strings.NewReader("{\"Lane\":\"confirm\",\"Data\":{}}"))
		req.Header.Set("Content-Type", "application/json")
		req.Header.Set("X-Orbit-Session", r.Session)
		var w groupConfirm
		p.engine.extHTTP(&w, req)
		return w.ok
	case "cancel":
		if g.pending == nil || g.pending.id != r.Ticket {
			return false
		}
		g.diagnostics.add(diagOg3Cancelled)
		g.drop(g.pending)
		return true
	case "allow", "allow-chat", "allow-vpn":
		p := g.pending
		if p != nil && p.recovery && (r.Action != "allow" || !g.profile.approved(p.expected)) {
			return false
		}
		if p == nil || p.id != r.Ticket || !p.hello || p.mine || p.pipe == nil || p.pipe.ctx.Err() != nil || p.token != r.Session || !p.checks("", true) {
			return false
		}
		if !p.send("allow", nil) {
			return false
		}
		p.access = r.Action
		p.mine = true
		g.diagnostics.add(diagOg3Allowed)
		g.consent(p)
		return true
	case "chat-proof":
		return g.sendChatProof(r)
	case "mcp-on":
		return g.enableMCP()
	case "mcp-off":
		g.disableMCP(true)
		return true
	case "mcp-text":
		return g.sendMCP(r)
	case "mcp-api-on", "mcp-api-off", "mcp-api-token":
		return g.mcpAPICommand(r.Action)
	case "text":
		return g.sendText(r)
	case "bind":
		p := g.member(r.Peer)
		return p.connected() && p.id == r.Ticket && p.checks("", true) && validGroupBinding(r.Code) && p.enqueue(groupNotice{Kind: "coord1", Binding: r.Code})
	case "start":
		return g.startDevice()
	case "stop":
		g.stopDevice()
		return true
	case "vpn-on", "vpn-off", "disconnect", "forget":
		// Online actions belong to the exact edge the user saw. An offline
		// record has no ticket and cannot approve a pending handshake.
		p := g.member(r.Peer)
		if !g.profile.knownMember(r.Peer) ||
			p != nil && (p.id != r.Ticket || !p.connected()) ||
			p == nil && (r.Ticket != "" || g.pending != nil && g.pending.expected == r.Peer) {
			return false
		}
		if r.Action == "vpn-on" || r.Action == "vpn-off" {
			on := r.Action == "vpn-on"
			if on && (!g.profile.approved(r.Peer) || p != nil && !p.checks("", true)) {
				return false
			}
			if g.profile.vpnAllowed(r.Peer) == on {
				return true
			}
			if !g.save(g.profile.withVPN(r.Peer, on)) {
				return false
			}
			if on {
				g.diagnostics.add(diagVpnAllowed)
			} else {
				g.diagnostics.add(diagVpnDenied)
			}
			if p != nil {
				g.publishVPN(p)
			}
			return true
		}
		if g.pending != nil && g.pending.recovery && g.pending.expected == r.Peer {
			g.drop(g.pending)
		}
		if p != nil {
			g.drop(p)
		}
		if r.Action == "disconnect" {
			if p != nil {
				g.diagnostics.add(diagPeerDisconnect)
			}
			if g.coordinator != nil {
				g.coordinator.paused[r.Peer] = true
			}
			return p != nil
		}
		next := g.profile.withVPN(r.Peer, true)
		next.Members = nil
		for _, m := range g.profile.Members {
			if m.ID != r.Peer {
				next.Members = append(next.Members, m)
			}
		}
		if !g.save(next) {
			return false
		}
		g.forgetTexts(r.Peer)
		return true
	case "settings":
		if g.profile.Room == "" || g.joining || g.pending != nil || !groupLabel(r.Alias) {
			return false
		}
		next := g.profile
		next.Stun = r.Stun
		next.Self.Alias = r.Alias
		next.Self.Share = r.Share
		if !g.save(next) {
			return false
		}
		for _, p := range g.peers {
			if p.connected() {
				p.send("profile", &next.Self)
			}
		}
		return true
	case "leave":
		if g.profile.Room == "" {
			return false
		}
		g.disconnect()
		if err := os.Remove(filepath.Join(g.folder, "mesh.json")); err != nil && !os.IsNotExist(err) {
			return false
		}
		g.profile = groupProfile{}
		g.hints = make(map[string]groupHint)
		g.key = nil
		return true
	}
	return false
}

func (g *groupService) serve(w http.ResponseWriter, r *http.Request) {
	if platformGroupAdapter == nil {
		http.NotFound(w, r)
		return
	}
	var input groupRequest
	if r.Method == "POST" {
		b, err := io.ReadAll(http.MaxBytesReader(w, r.Body, 65536))
		if r.Header.Get("Content-Type") != "application/json" || err != nil || json.Unmarshal(b, &input) != nil || len(b) > 32768 && input.Action != "avatar-send" {
			w.WriteHeader(400)
			return
		}
	} else if r.Method != "GET" {
		w.WriteHeader(405)
		return
	}
	g.mu.Lock()
	if g.closed {
		g.mu.Unlock()
		w.WriteHeader(410)
		return
	}
	g.load()
	if r.Method == "POST" && !g.action(input) {
		if g.issue == "" {
			g.issue = "Проверьте код, срок приглашения и состояние соединения."
		}
	}
	state := g.view()
	g.takeAvatar(&state, input)
	g.mcpAPIToken(&state, input.Action)
	state.Diagnostics = g.diagnostics.drain()
	g.mu.Unlock()
	w.Header().Set("Content-Type", "application/json")
	json.NewEncoder(w).Encode(state)
}
