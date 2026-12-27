package main

import "bytes"

// Recovery is a local policy on the standard targeted OG3/GA3 exchange.
// Never infer a ticket from a member ID: an old UI action must not replace
// a newer edge, and an action on an offline record has no ticket at all.
func (g *groupService) recoverable(member, ticket string) bool {
	if g.joining || !g.profile.approved(member) {
		g.issue = "Восстановить связь можно только с подтверждённым участником этой сети."
		return false
	}
	old := g.member(member)
	if old == nil && ticket != "" || old != nil && (ticket != old.id || !old.connected() || !old.checks("", true)) {
		g.issue = "Подключение изменилось. Обновите список участников и повторите."
		return false
	}
	return true
}

// Apply the stricter identity and route constraints before the existing
// signature / revocation checks. Recovery must never act as enrollment.
func (g *groupService) recoveryCard(c groupCard, offer bool) bool {
	p := g.profile
	if !p.approved(c.Sender.ID) || c.Target != p.Self.ID || c.MembersOnly ||
		c.Room != p.Room || c.Founder != p.Founder || c.Subnet != p.Subnet ||
		!g.memberAllowed(c.Sender) || !bytes.Equal(c.Owner, p.Auth.Owner) {
		g.issue = errWrongOffer.Error()
		return false
	}
	key := p.Auth.Owner
	if c.Sender.ID != p.Founder {
		grant := p.Auth.grant(c.Sender.ID)
		if grant == nil || c.Permit == nil || c.Permit.Epoch != grant.Epoch || grant.Slot != c.Sender.Slot {
			g.issue = groupRenew
			return false
		}
		key = grant.Key
	}
	if !bytes.Equal(c.Public, key) {
		g.issue = "Ключ участника изменился. Проверьте профиль сети."
		return false
	}
	if !g.modeMatches(c, p.Stun) {
		return false
	}
	inner, err := parseCard(c.Code, !offer)
	if err != nil || inner.Mode != p.config(!offer).Mode {
		g.issue = errInvalidCard.Error()
		return false
	}
	return true
}
