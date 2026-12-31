using System;
using System.Linq;

namespace Orbit;

// Directory handles identify a row on the current admin connection only.
// They have no relationship to contact IDs or the user's local nicknames.
internal sealed class NetworkRoster
{
    internal GroupMember[] People { get; }
    internal GroupHint[] Hints { get; }
    internal GroupBridgeOffer[] Offers { get; }
    internal GroupDirectoryEntry[] Directory { get; }
    internal int Count => 1 + People.Length + Hints.Length + Offers.Length + Directory.Length;

    internal NetworkRoster(GroupStatus s)
    {
        People = s.Members.Concat(s.Forgotten)
            .Where(m=>!string.IsNullOrEmpty(m.ID) && m.ID!=s.Self)
            .DistinctBy(m=>m.ID)
            .OrderByDescending(IncomingVPN).ThenByDescending(m=>m.Founder)
            .ThenByDescending(m=>m.Linked).ThenBy(m=>m.Name).ToArray();
        var seen=People.Select(m=>m.ID).ToHashSet(StringComparer.Ordinal);
        seen.Add(s.Self);
        Offers = s.Offers.Where(o=>!string.IsNullOrEmpty(o.Peer) && !string.IsNullOrEmpty(o.Ticket) &&
                s.Members.Any(m=>m.Linked && m.ID==o.Via && m.Ticket==o.Ticket) && seen.Add(o.Peer))
            .ToArray();
        Hints = s.Hints.Where(h=>h.Share && !string.IsNullOrEmpty(h.ID) && seen.Add(h.ID)).ToArray();
        Directory = s.Directory.Where(d=>IsCurrent(s,d)).DistinctBy(d=>d.Handle)
            .OrderByDescending(d=>d.Incoming).ThenByDescending(d=>d.Outgoing)
            .ThenByDescending(d=>d.Online).ThenBy(d=>d.Label).ToArray();
    }

    internal static bool IsCurrent(GroupStatus s,GroupDirectoryEntry d) =>
        s.Established && !s.Revoked && !s.NeedsApproval && s.Managed && s.DirectoryReady &&
        !string.IsNullOrEmpty(d.Handle) && !string.IsNullOrEmpty(d.Ticket) &&
        s.Members.Any(m=>m.Founder && m.ID==s.OwnerID && m.Linked && m.Approved && m.Ticket==d.Ticket);

    static bool SupportsVPN(GroupMember m) =>
        m.Linked && !m.Recovering && m.Approved && m.CanRequestVPN && !string.IsNullOrEmpty(m.Ticket);

    internal static bool IncomingVPN(GroupMember m) => SupportsVPN(m) && !string.IsNullOrEmpty(m.VPNRequest);

    // Check once at click and again when the action reaches the front of the
    // command queue. Accepting a previous run must never answer a replacement.
    internal static bool CanSend(GroupStatus s,string action,string peer,string ticket,string session)
    {
        if (!s.Established || s.Revoked || s.NeedsApproval || string.IsNullOrEmpty(peer) ||
            string.IsNullOrEmpty(ticket)) return false;
        if (action.StartsWith("directory-",StringComparison.Ordinal))
        {
            var d=s.Directory.FirstOrDefault(e=>e.Handle==peer && e.Ticket==ticket);
            if (d==null || !IsCurrent(s,d) || !d.Online || !d.CanRequest || s.Members.Any(m=>m.Founder && m.Recovering)) return false;
            if (action=="directory-request")
                return session=="" && s.Pending==null && !d.Incoming && !d.Outgoing;
            if (string.IsNullOrEmpty(session) || d.Run!=session) return false;
            return action switch
            {
                "directory-accept" => s.Pending==null && d.Incoming,
                "directory-decline" => d.Incoming || d.Outgoing,
                _ => false
            };
        }
        var m=s.Members.FirstOrDefault(v=>v.ID==peer && v.Ticket==ticket);
        if (m==null || !SupportsVPN(m) || m.ID==s.Self) return false;
        return action switch
        {
            "vpn-request" => !m.VPNRequested && session=="",
            "vpn-accept" or "vpn-decline" => IncomingVPN(m) && session==m.VPNRequest,
            _ => false
        };
    }
}
