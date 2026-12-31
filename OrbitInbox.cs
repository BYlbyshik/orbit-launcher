using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Orbit;

// The room key belongs to a transient connection. Only a verified certificate
// ID can own a conversation. Invitations and tickets never become contacts.
internal sealed record OrbitThread(string Key, string Name, string Route, bool Online, int Unread, string? LocalContact = null);

internal sealed partial class GroupNetworkWindow
{
    internal string ThreadKey(string id) => "orbit/room/" + mesh.Room + "/" + id;
    internal string? AvatarAlias(GroupMember member) =>
        ChatIdentityFor(member) is { } id ? "lan:" + id : null;
    internal TransportSession? ThreadHost => meshLoaded && !meshClosed ? meshHost : null;
    internal IEnumerable<GroupMember> RemoteMembers => meshLoaded && mesh.Established && !meshClosed
        ? mesh.Members.Where(m => m.ID != mesh.Self && !string.IsNullOrEmpty(m.ID)) : [];
    internal GroupMember? LookupThread(string key) => RemoteMembers.FirstOrDefault(m => ThreadKey(m.ID) == key);
    internal void ReadThread(string member) => coordinator?.MarkTextRead(member);
    internal IEnumerable<OrbitThread> RoomThreads()
    {
        foreach (var m in RemoteMembers)
        {
            bool online = m.Linked && m.Ticket.Length != 0;
            string? contact = ChatIdentityFor(m);
            // Old releases kept silent offline roster members in Chats even
            // when the user had never exchanged a message with them.
            if (contact == null && !online && (coordinator?.TextLines(m.ID).Count ?? 0) == 0) continue;
            if (contact == null && Host.ChatStarting(ThreadKey(m.ID)) && !m.IncomingCall && !m.IncomingFile) continue;
            string state = !online ? "Не в сети" : m.IncomingCall ? "Входящий звонок" :
                m.IncomingFile ? "Входящий файл" : mesh.Active && m.Active ? "Orbit + VPN" : "Orbit";
            yield return new(ThreadKey(m.ID), m.Name, state + "  ·  " + mesh.Name, online,
                contact == null ? coordinator?.UnreadText(m.ID) ?? 0 : 0, contact);
        }
    }
}

sealed partial class TransportWindow
{
    Action requestChats = null!;
    internal event Action? ChatListChanged;
    internal Action<bool>? LayoutInbox;
    internal string? SelectedThread { get; private set; }
    string? requestedThread, pairedName, pairedContact;
    string DirectThread => "orbit/pair/" + link;
    internal bool RemoteSelected => SelectedThread != null;
    internal void RequestRoomAvatar(string key) => network?.RequestChatAvatar(key);
    internal bool ReadingRoom => RemoteSelected && networkVisible && IsVisible && WindowState != WindowState.Minimized;
    int networkUnread;
    bool inboxQueued;
    OrbitThread[] lastRoster = [];

    internal IEnumerable<OrbitThread> ThreadRows()
    {
        if (State.Verified && (DirectMobile != null || !ChatStarting(DirectThread) || State.HasCall || State.Unread > 0))
        {
            string status = State.Paused ? "Восстанавливаем связь" : State.Ringing ? "Входящий звонок" :
                State.HasCall ? "Звонок Orbit" : "На связи · Orbit Network";
            yield return new(DirectThread, pairedName ?? "Друг в Orbit", status, !State.Paused, State.Unread,NativePeer(DirectThread) ?? DirectMobile ?? pairedContact);
        }
        if (network != null)
            foreach (var row in network.RoomThreads().OrderByDescending(t => t.Online).ThenBy(t => t.Name))
                yield return row;
    }

    // Coalesce bursts from one poll and avoid rebuilding the sidebar on every
    // heartbeat, byte counter, draft edit or microphone change.
    internal void InboxChanged()
    {
        if (closed || inboxQueued) return;
        inboxQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            inboxQueued = false;
            if (closed) return;
            var rows = ThreadRows().ToArray();
            if (lastRoster.SequenceEqual(rows)) return;
            lastRoster = rows;
            foreach (var row in rows)
                if (row.Key == DirectThread) Post("peer|" + row.Name);
                else if (roomPages.TryGetValue(row.Key,out var room)) room.Send("peer|" + row.Name);
            networkUnread = rows.Where(t => t.Key != DirectThread).Sum(t => t.Unread);
            ChatListChanged?.Invoke();
            DrawTabs();
            Changed?.Invoke();
        }, DispatcherPriority.Background);
    }

    internal void LayoutThread(double left)
    {
        var inset = new Thickness(left,0,0,0);
        if (!networkVisible) stage.Margin = inset;
        else if (network != null)
        {
            network.Margin = inset;
            if (SelectedThread is { } key && roomPages.TryGetValue(key,out var room))
                room.Content.Margin = inset;
        }
    }

    void HideRemote()
    {
        SelectedThread = null;
        stage.Margin = default;
        if (network != null)
        {
            network.Margin = default;
            network.ShowNetworkMain();
        }
        HideRoomViews();
        LayoutInbox?.Invoke(false);
    }

    internal void ReturnToChats()
    {
        requestedThread = null;
        if (closed) return;
        if (localPage == null) { requestChats(); return; }
        PresentLocal(localPage,false);
        LayoutInbox?.Invoke(true);
        ChatListChanged?.Invoke();
    }

    internal void SelectThread(string key, bool media = false)
    {
        if (closed) return;
        var member = network?.LookupThread(key);
        if (member == null && (key != DirectThread || !State.Verified)) return;
        if (localPage == null)
        {
            requestedThread = key;
            requestChats();
            return;
        }
        var known = NativePeer(key) ?? (member != null ? network?.ChatIdentityFor(member) : null);
        if (!media && known != null && LocalService?.Invoke()?.KnowsOrbitContact(known) == true &&
            OpenContact != null && member?.IncomingCall != true && member?.IncomingFile != true &&
            !State.HasCall && !roomPages.Values.Any(page=>page.Key==key && page.Status.HasCall))
        {
            OpenContact(known);
            return;
        }
        if (pages.Visibility == Visibility.Collapsed) CollapseCall();
        CancelPending();
        guide.Visibility = entryBar.Visibility = Visibility.Collapsed;
        HasVisitedPage = true;
        requestedThread = null;
        SelectedThread = key;
        localVisible = false;
        networkVisible = member != null;
        localPage.Visibility = Visibility.Visible;
        stage.Visibility = networkVisible ? Visibility.Collapsed : Visibility.Visible;
        if (network != null) network.Visibility = networkVisible ? Visibility.Visible : Visibility.Collapsed;
        HideRoomViews();
        LayoutInbox?.Invoke(false);
        if (member != null) ShowRoomThread(network!,member);
        ChatListChanged?.Invoke();
        DrawTabs();
        UpdateVisibility();
        if (member == null && ready && IsActive) view?.Focus();
        SetNetworkBadge();
    }

    void ShowConnectedDirect()
    {
        if (closed || !State.Verified || localVisible || networkVisible || SelectedThread == DirectThread) return;
        SelectThread(DirectThread);
    }

    void DirectConversationChanged()
    {
        if (!State.Verified || !State.Paused && SelectedThread != DirectThread) pairedName = null;
        InboxChanged();
        if (!networkVisible && RemoteSelected && !State.Verified) ReturnToChats();
        if (DirectPeer is not { } target) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (closed || target != DirectPeer) return;
            if (IsVisible) ShowConnectedDirect();
            // The profile alias is sent only to this confirmed peer, never in a LAN broadcast.
            var alias = LocalService?.Invoke()?.Profile.Name;
            if (alias is { Length: > 0 and <= 48 })
                _ = SendSignal(target,new RoomSignal("profile",Name:alias));
        }, DispatcherPriority.Loaded);
    }

    internal void OpenCurrentThread()
    {
        var room = ActiveRoomCall;
        if (room != null) SelectThread(room.Key);
        else if (State.Verified && (State.HasCall || State.Unread > 0)) SelectThread(DirectThread);
        else if (ThreadRows().FirstOrDefault(t => t.Unread > 0) is { } unread) SelectThread(unread.Key);
        else if (State.Verified) SelectThread(DirectThread);
        else ReturnToChats();
        BringForward();
    }
}
