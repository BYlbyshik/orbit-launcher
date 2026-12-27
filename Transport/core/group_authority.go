package main

import (
	"bytes"
	"crypto/ed25519"
	"encoding/binary"
	"encoding/json"
)

// New enrollment requires the owner's signing key. Later handshakes only
// need the pinned owner key, a grant and proof of the member's private key.
// The mutable alias, visibility and IP permission are never credentials.
type groupPermit struct {
	ID, Name       string
	Slot           byte
	Epoch          uint16
	Key, Signature []byte
}

// A signed, monotonically increasing generation per address allows slot
// reuse without accumulating an unlimited list of retired certificates.
type groupEpochs struct {
	Values, Signature []byte
}

type groupAuthority struct {
	Owner, Secret []byte
	Mine          *groupPermit  `json:",omitempty"`
	Grants        []groupPermit `json:",omitempty"`
	Epochs        groupEpochs
}

// Enveloping the profile prevents old clients from silently stripping the
// keys and revocation history when writing an alias or a VPN preference.
type groupStore struct {
	Version int
	Profile groupProfile
}

func (g *groupService) readProfile(b []byte) bool {
	var store groupStore
	if len(b) > 512*1024 || json.Unmarshal(b, &store) != nil {
		return false
	}
	if store.Version == 0 {
		if len(b) > 131072 || store.Profile.Room != "" || json.Unmarshal(b, &g.profile) != nil || g.profile.Auth != nil {
			return false
		}
		return true
	}
	if store.Version != 2 || store.Profile.Auth == nil {
		return false
	}
	g.profile = store.Profile
	a := g.profile.Auth
	seed := groupSecret(a.Secret, false)
	if len(seed) != ed25519.SeedSize {
		return false
	}
	g.key = ed25519.NewKeyFromSeed(seed)
	clear(seed)
	return bytes.Equal(g.public(), g.profile.localPublic())
}

func (g *groupService) public() []byte {
	if len(g.key) != ed25519.PrivateKeySize {
		return nil
	}
	return g.key.Public().(ed25519.PublicKey)
}

func (g *groupService) newKey() bool {
	_, key, err := ed25519.GenerateKey(nil)
	if err != nil {
		return false
	}
	g.key = key
	return true
}
func (g *groupService) authority(owner []byte) *groupAuthority {
	seed := g.key.Seed()
	defer clear(seed)
	secret := groupSecret(seed, true)
	if len(secret) == 0 {
		return nil
	}
	return &groupAuthority{Owner: owner, Secret: secret}
}

func (g *groupService) initOwner(p groupProfile) bool {
	if !g.newKey() {
		return false
	}
	p.Auth = g.authority(g.public())
	return p.Auth != nil && g.save(p)
}

func (p groupProfile) owner() bool {
	return p.Auth != nil && p.Self.ID == p.Founder && p.Self.Slot == 1 && p.Auth.Mine == nil
}
func (p groupProfile) localPublic() []byte {
	if p.Auth == nil {
		return nil
	}
	if p.Auth.Mine != nil {
		return p.Auth.Mine.Key
	}
	return p.Auth.Owner
}
func (p groupProfile) approved(id string) bool {
	return p.Auth != nil && !p.revoked() && p.knownMember(id) && (p.Founder == id || p.Auth.grant(id) != nil)
}
func (p groupProfile) revoked() bool {
	return p.Auth != nil && p.Auth.Mine != nil && p.Auth.Mine.Epoch < p.Auth.Epochs.at(p.Self.Slot)
}

func (a *groupAuthority) grant(id string) *groupPermit {
	if a != nil {
		for i := range a.Grants {
			if a.Grants[i].ID == id {
				return &a.Grants[i]
			}
		}
	}
	return nil
}

func (p groupProfile) domain(kind string, data any) []byte {
	return pack(struct {
		Protocol, Room, Founder string
		Subnet                  byte
		Payload                 any
	}{"orbit-membership/1/" + kind, p.Room, p.Founder, p.Subnet, data})
}
func (p groupProfile) issueGrant(key ed25519.PrivateKey, id groupIdentity, public []byte) *groupPermit {
	m := groupPermit{ID: id.ID, Name: id.Alias, Slot: id.Slot, Key: public, Epoch: p.Auth.Epochs.at(id.Slot)}
	m.Signature = ed25519.Sign(key, p.domain("grant", m))
	return &m
}
func (p groupProfile) checkGrant(m groupPermit, owner []byte) bool {
	if len(owner) != ed25519.PublicKeySize || len(m.Key) != ed25519.PublicKeySize || bytes.Equal(owner, m.Key) ||
		!validGroupID(m.ID) || !groupLabel(m.Name) || m.ID == p.Founder || m.Slot <= 1 || m.Slot > groupMax {
		return false
	}
	sig := m.Signature
	m.Signature = nil
	return ed25519.Verify(owner, p.domain("grant", m), sig)
}

func (v groupEpochs) at(slot byte) uint16 {
	if len(v.Values) != 2*groupMax || slot == 0 || slot > groupMax {
		return 0
	}
	return binary.BigEndian.Uint16(v.Values[2*(int(slot)-1):])
}
func (v groupEpochs) valid(p groupProfile, owner []byte) bool {
	if len(v.Values) == 0 {
		return len(v.Signature) == 0
	}
	return len(v.Values) == 2*groupMax && v.at(1) == 0 && len(owner) == ed25519.PublicKeySize &&
		ed25519.Verify(owner, p.domain("epochs", v.Values), v.Signature)
}

func (p groupProfile) authValid() bool {
	a := p.Auth
	if a == nil {
		return true
	} // legacy profile, cannot authorize a connection
	if len(a.Secret) == 0 || len(a.Secret) > 4096 || len(a.Owner) != ed25519.PublicKeySize ||
		!a.Epochs.valid(p, a.Owner) || len(a.Grants) >= groupMax {
		return false
	}
	if !p.owner() {
		m := a.Mine
		if m == nil || m.Slot != p.Self.Slot || m.ID != p.Self.ID || !p.checkGrant(*m, a.Owner) || m.Epoch > a.Epochs.at(m.Slot) {
			return false
		}
	}
	seen := map[string]bool{p.Self.ID: true}
	slots := map[byte]string{p.Self.Slot: p.Self.ID}
	for _, m := range a.Grants {
		if seen[m.ID] || slots[m.Slot] != "" || !p.checkGrant(m, a.Owner) || m.Epoch != a.Epochs.at(m.Slot) {
			return false
		}
		seen[m.ID] = true
		slots[m.Slot] = m.ID
	}
	for _, member := range p.Members {
		if member.ID == p.Founder && member.Slot != 1 || slots[member.Slot] != "" && slots[member.Slot] != member.ID ||
			seen[member.ID] && slots[member.Slot] != member.ID {
			return false
		}
	}
	return true
}

func (g *groupService) signCard(c *groupCard) {
	c.Public = g.public()
	if a := g.profile.Auth; a != nil {
		c.Owner = a.Owner
		c.Permit = a.Mine
		if len(a.Epochs.Values) > 0 {
			c.Epochs = &a.Epochs
		}
	} else if g.pending != nil {
		c.Owner = g.pending.owner
	}
	c.Signature = ed25519.Sign(g.key, g.profile.domain("card", *c))
}

const groupUpgrade = "Нужна новая версия Orbit на обоих устройствах. Обновите Orbit и обменяйтесь новыми кодами."
const groupRenew = "Для подтверждения участия обменяйтесь кодами с создателем сети и сверьте код лично."
const groupDenied = "Участие в сети отозвано создателем. Для нового подключения запросите новое приглашение."

func (g *groupService) verifyCard(c groupCard, offer bool) bool {
	if len(c.Public) != ed25519.PublicKeySize || len(c.Signature) != ed25519.SignatureSize {
		g.issue = groupUpgrade
		return false
	}
	sig := c.Signature
	c.Signature = nil
	p := g.profile
	context := groupProfile{Room: c.Room, Founder: c.Founder, Subnet: c.Subnet}
	if !ed25519.Verify(c.Public, context.domain("card", c), sig) {
		g.issue = "Подпись приглашения не прошла проверку. Попросите новый код."
		return false
	}
	// An offline member may next see only an invitation. Apply updates
	// signed by the pinned owner before deciding whether its address is
	// occupied or the local certificate has itself been retired.
	if p.Auth != nil && c.Epochs != nil && c.Room == p.Room && c.Founder == p.Founder &&
		c.Subnet == p.Subnet && bytes.Equal(c.Owner, p.Auth.Owner) {
		if !g.mergeEpochs(*c.Epochs) {
			g.issue = "Не удалось проверить подписанный состав сети."
			return false
		}
		p = g.profile
	}
	if p.revoked() {
		g.issue = groupDenied
		return false
	}
	if c.Sender.ID == c.Founder {
		if c.Sender.Slot == 1 && c.Permit == nil && bytes.Equal(c.Owner, c.Public) && (p.Auth == nil || bytes.Equal(c.Owner, p.Auth.Owner)) {
			return true
		}
		g.issue = "Ключ создателя не совпадает. Проверьте приглашение."
		return false
	}
	if p.Auth == nil {
		g.issue = groupRenew
		return false
	}
	if m := c.Permit; m != nil {
		if bytes.Equal(p.Auth.Owner, c.Owner) && m.ID == c.Sender.ID && m.Slot == c.Sender.Slot && bytes.Equal(m.Key, c.Public) &&
			p.checkGrant(*m, p.Auth.Owner) {
			if m.Epoch < p.Auth.Epochs.at(m.Slot) {
				g.issue = groupDenied
				return false
			}
			if !offer || c.Target == p.Self.ID || c.Target == "" && c.MembersOnly {
				return true
			}
		}
	} else if p.owner() && c.Sender.Slot > 1 && (bytes.Equal(c.Owner, p.Auth.Owner) || len(c.Owner) == 0 && offer) &&
		(!offer || c.Target == p.Founder && p.knownMember(c.Sender.ID)) {
		// A fresh device may only answer a new owner invitation. An unsigned
		// legacy device may initiate enrollment only toward its known founder.
		for _, known := range p.Auth.Grants {
			if known.ID == c.Sender.ID || known.Slot == c.Sender.Slot {
				if known.ID == c.Sender.ID && known.Slot == c.Sender.Slot && bytes.Equal(known.Key, c.Public) {
					return true
				}
				g.issue = "У этого участника уже есть другой ключ или занят адрес. Проверьте состав сети."
				return false
			}
		}
		return true
	}
	g.issue = "Только создатель может принять нового участника. Для повторного подключения нужен его действующий допуск."
	return false
}

func (g *groupService) memberStatus(v *groupView) {
	p := g.profile
	v.OwnerID = p.Founder
	v.Managed = p.Auth != nil
	v.NeedsApproval = !v.Managed && !g.joining
	v.Revoked = p.revoked()
	v.CanInvite = p.owner()
	if v.Revoked {
		v.Error = groupDenied
	}
	if p.owner() {
		for _, m := range p.Auth.Grants {
			if !p.knownMember(m.ID) {
				v.Forgotten = append(v.Forgotten, groupMemberView{ID: m.ID, Name: m.Name, Address: groupIP(p.Subnet, m.Slot).String(), Phase: "offline", Approved: true, CanRevoke: true})
			}
		}
	}
}
