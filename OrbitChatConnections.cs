using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    internal string RoomId => mesh.Room;
    readonly HashSet<string> importing = new(StringComparer.Ordinal);

    // Only migrate lines still held by the old room engine. An offline peer,
    // a nickname or a cached slot alone never authenticates new messages.
    internal async void ImportRoomText(string member)
    {
        if (meshClosed || coordinator is not { } control || control.TextCount(member) == 0 ||
            Host.LocalService?.Invoke() is not { } service ||
            (Host.NativePeer(ThreadKey(member)) ?? ActiveRoomContact(member) ?? ConfirmedContact(member)) is not { } id ||
            !importing.Add(member)) return;
        try
        {
            while (!meshClosed && control == coordinator &&
                (Host.NativePeer(ThreadKey(member)) ?? ActiveRoomContact(member) ?? ConfirmedContact(member)) == id)
            {
                var lines = control.TextLines(member).ToArray();
                var latest = lines.LastOrDefault();
                if (latest == null) break;
                int unread = control.UnreadText(member);
                if (!await Task.Run(()=>service.ImportOrbitText(id,lines,unread))) break;
                if (meshClosed || coordinator != control) break;
                if (control.TextLines(member).LastOrDefault() != latest) continue;
                control.MarkTextRead(member);
                break;
            }
        }
        catch (Exception ex) when (OrbitChatPipe.Failure(ex)) { }
        finally { importing.Remove(member); }
    }
    internal void RefreshNativeThreads()
    {
        if (meshClosed || !meshLoaded || meshHost is not { } host ||
            !host.Ready.IsCompletedSuccessfully || host.Ready.Result is not { } origin) return;
        ReconcileRoomChecks();
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in RemoteMembers)
        {
            if (!m.Linked || !m.MediaReady || m.Ticket.Length == 0 || origin.Peer(m.Ticket) is not { } endpoint) continue;
            // The phone handles OG3 text and media directly. Stop probing it for a desktop RPC pipe.
            if (roomChecks.TryGetValue(m.ID,out var match) && match.Principal?.Platform == "android") continue;
            var key = ThreadKey(m.ID);
            active.Add(key);
            Host.AttachChat(key,endpoint,mesh.Room,m.ID);
        }
        Host.TrimChats(true,active);
    }

    internal string? ChatIdentityFor(GroupMember member)
    {
        var current = Host.NativePeer(ThreadKey(member.ID)) ?? ActiveRoomContact(member.ID) ?? ConfirmedContact(member.ID);
        if (current != null) return current;
        // An offline roster entry is just a reference to previously verified
        // history. A saved association never grants a new connection access.
        var saved = Host.LocalService?.Invoke()?.SavedOrbitContact(mesh.Room,member.ID);
        if (member.Linked && member.ChatBinding.Length>0 && member.ChatProof.Length>0 &&
            roomChecks.TryGetValue(member.ID,out var check) && check.Checked!=null &&
            (check.Principal == null || saved!=null && check.Principal.Contact!=saved)) return null;
        return saved ?? (member.Approved && !member.Linked ? DirectoryContact(member.ID) : null);
    }
}

sealed partial class TransportWindow
{
    sealed class ChatConnection(string root,OrbitChatPipe pipe)
    {
        internal readonly string Root = root;
        internal readonly OrbitChatPipe Pipe = pipe;
        internal long Retry;
    }
    readonly Dictionary<string,ChatConnection> chatLinks = new(StringComparer.Ordinal);
    internal Action<string>? OpenContact;
    internal Action? PrepareContacts;
    internal string? NativePeer(string key) =>
        chatLinks.GetValueOrDefault(key)?.Pipe is { Current:true, Peer: { } peer } &&
        LocalService?.Invoke() is { } service && service.KnowsOrbitContact(peer) ? peer : null;
    internal bool ChatStarting(string key) => chatLinks.GetValueOrDefault(key)?.Pipe is { Finished:false, Peer:null };

    internal void TrimChats(bool rooms,HashSet<string>? keep = null)
    {
        foreach (var key in chatLinks.Keys.Where(k=>k.StartsWith("orbit/room/",StringComparison.Ordinal) == rooms &&
            keep?.Contains(k) != true).ToArray())
            if (chatLinks.Remove(key,out var link)) link.Pipe.Stop();
    }

    internal void RefreshPairChat()
    {
        if (!closed && DirectMobile == null && State.Verified && !State.Paused && session is { } host &&
            host.Ready.IsCompletedSuccessfully && host.Ready.Result is { } address)
        {
            TrimChats(false,new(StringComparer.Ordinal) { DirectThread });
            AttachChat(DirectThread,address,"","");
        }
        else TrimChats(false);
    }

    internal void AttachChat(string key,TransportAddress endpoint,string room,string member)
    {
        if (closed) return;
        if (LocalService?.Invoke() is not { } service) { PrepareContacts?.Invoke(); return; }
        if (chatLinks.TryGetValue(key,out var old))
        {
            if (old.Root == endpoint.Root && (!old.Pipe.Finished || old.Retry == 0 ||
                Environment.TickCount64 < old.Retry)) return;
            old.Pipe.Stop();
        }
        ChatConnection? link = null;
        void Changed()
        {
            if (Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (closed || link == null || chatLinks.GetValueOrDefault(key) != link) return;
                if (link.Pipe.Finished)
                {
                    link.Retry = Environment.TickCount64 + (link.Pipe.Established ? 1500 : 30000);
                    if (room.Length == 0) _ = RetryPair(link,key);
                }
                if (room.Length > 0 && link.Pipe.Current) network?.ImportRoomText(member);
                if (key == DirectThread && link.Pipe.Current) pairedContact = link.Pipe.Peer;
                InboxChanged();
                if (SelectedThread == key && NativePeer(key) is { } id && !State.HasCall &&
                    ActiveRoomCall == null && !link.Pipe.Finished) OpenContact?.Invoke(id);
            });
        }
        var pipe = new OrbitChatPipe(service,new OrbitChatWire(endpoint),room,member,Changed,room.Length == 0 ? contactTarget?.Id : null);
        chatLinks[key] = link = new(endpoint.Root,pipe);
        pipe.Start();
    }

    async Task RetryPair(ChatConnection current,string key)
    {
        try { await Task.Delay(current.Pipe.Established ? 1600 : 30100,signalLifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (!closed && chatLinks.GetValueOrDefault(key) == current) RefreshPairChat();
    }

    internal void ChatServiceReady()
    {
        if (closed) return;
        RefreshPairChat();
        network?.RefreshNativeThreads();
        InboxChanged();
    }
}

sealed partial class OrbitSession
{
    bool startingOrbitContacts;
    async void PrepareOrbitContacts(TransportWindow center)
    {
        if (startingOrbitContacts || exiting) return;
        startingOrbitContacts = true;
        try
        {
            await GetLocalChat();
            if (!exiting) center.ChatServiceReady();
        }
        catch (Exception ex) when (ChatError(ex)) { if (!exiting) center.ShowCallResult(ex.Message); }
        finally { startingOrbitContacts=false; }
    }
}
