using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace Orbit;

// All state belongs to this one group host and its current confirmed identity.
// No local chat profile, delivery queue, contacts or unread counters are used.
internal sealed class NetworkMcpAccount
{
    internal sealed class Line(long sequence, bool mine, string body)
    {
        internal readonly long Sequence = sequence;
        internal readonly bool Mine = mine;
        internal readonly string Body = body;
        internal readonly DateTimeOffset At = DateTimeOffset.Now;
    }

    internal sealed class Conversation(string peer)
    {
        internal readonly string Peer = peer;
        internal readonly List<Line> Lines = new();
        internal string Draft = "";
        internal int Unread;
    }

    readonly Dictionary<string, Conversation> threads = new(StringComparer.Ordinal);
    long latest;
    int total;

    internal Conversation? Get(string peer) => threads.GetValueOrDefault(peer);

    internal static bool Available(GroupStatus group) =>
        group is { Established: true, Managed: true, Revoked: false, NeedsApproval: false } &&
        CoordinationPeer.ValidId(group.Room, 24) && CoordinationPeer.ValidId(group.Self, 24);

    internal static bool Online(GroupMember member) =>
        member is { Approved: true, Linked: true, MCPReady: true } && CoordinationPeer.ValidId(member.Ticket, 24);

    internal static bool Approved(GroupStatus group, GroupMember member) =>
        member.Approved && member.ID != group.Self && CoordinationPeer.ValidId(member.ID, 24);

    internal void Update(GroupStatus group, GroupMcpEvent[] events)
    {
        var approved = group.Members.Where(m => Approved(group, m)).ToDictionary(m => m.ID);
        foreach (var id in threads.Keys.Where(id => !approved.ContainsKey(id)).ToArray())
        {
            total -= threads[id].Lines.Count;
            threads.Remove(id);
        }
        foreach (var row in approved.Values)
            if (Online(row) && !threads.ContainsKey(row.ID)) threads.Add(row.ID, new(row.ID));

        // The core authenticates the edge on receipt. Events remain valid after
        // the connection has been replaced, but never after loss of membership.
        foreach (var item in events)
        {
            if (item == null || item.Seq <= latest) continue;
            latest = item.Seq;
            if (!CoordinationPeer.ValidId(item.Peer, 24) || !approved.ContainsKey(item.Peer) ||
                !CoordinationPeer.ValidId(item.Ticket, 24) || !CoordinationPeer.ValidId(item.ID, 32) ||
                !NetworkCoordination.ValidText(item.Text)) continue;
            if (!threads.TryGetValue(item.Peer, out var chat)) threads.Add(item.Peer, chat = new(item.Peer));
            chat.Lines.Add(new(item.Seq, item.Self, item.Text));
            if (!item.Self) chat.Unread++;
            total++;
            if (chat.Lines.Count > 128 || total > 1024)
            {
                var old = chat.Lines.Count > 128 ? chat :
                    threads.Values.Where(t => t.Lines.Count != 0).MinBy(t => t.Lines[0].Sequence)!;
                old.Lines.RemoveAt(0);
                old.Unread = Math.Min(old.Unread, old.Lines.Count(line => !line.Mine));
                total--;
            }
        }
    }
}

sealed partial class TransportWindow
{
    internal void OpenMcpAccount()
    {
        if (network?.CanOpenMcp == true) { network.OpenMcp(); return; }
        MessageBox.Show(this, "В разделе «Сети» откройте подтверждённую сеть Orbit. Затем вернитесь к настройкам аккаунта MCP.",
            "Аккаунт MCP", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}

internal sealed partial class GroupNetworkWindow
{
    NetworkMcpAccount? mcp;
    Window? mcpWindow;
    Action? refreshMcp;
    string mcpRoom = "", mcpSelf = "";

    internal bool CanOpenMcp => !meshClosed && meshLoaded && meshEndpoint != null && NetworkMcpAccount.Available(mesh);

    static bool LocalMcpEndpoint(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp &&
        uri.Host == "127.0.0.1" && uri.Port > 0 && value == $"http://127.0.0.1:{uri.Port}/mcp";

    bool MayCommandMcp(string action, string peer, string ticket)
    {
        if (!CanOpenMcp) return false;
        if (action == "mcp-on") return !mesh.MCPEnabled;
        if (!mesh.MCPEnabled || mcp == null) return false;
        return action switch
        {
            "mcp-off" => true,
            "mcp-api-on" => string.IsNullOrEmpty(mesh.MCPEndpoint),
            "mcp-api-token" or "mcp-api-off" => LocalMcpEndpoint(mesh.MCPEndpoint),
            "mcp-text" => mesh.Members.Any(m => m.ID == peer && m.Ticket == ticket &&
                NetworkMcpAccount.Approved(mesh, m) && NetworkMcpAccount.Online(m)),
            _ => false
        };
    }

    void UpdateMcp(GroupStatus group, GroupMcpEvent[] events)
    {
        if (mcpRoom != group.Room || mcpSelf != group.Self || !NetworkMcpAccount.Available(group)) StopMcp();
        if (!NetworkMcpAccount.Available(group)) return;
        mcpRoom = group.Room;
        mcpSelf = group.Self;
        if (!group.MCPEnabled) mcp = null;
        else (mcp ??= new()).Update(group, events);
        refreshMcp?.Invoke();
    }

    void StopMcp()
    {
        mcp = null;
        mcpRoom = mcpSelf = "";
        mcpWindow?.Close();
    }
}
