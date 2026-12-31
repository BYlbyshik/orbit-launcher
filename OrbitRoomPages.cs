using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Web.WebView2.Wpf;
using static Orbit.Visuals;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    internal bool NeedsTextFallback => !networkChats.Values.Any(p => p.View.Visibility == Visibility.Visible);
    internal void MountRoom()
    {
        ShowNetworkMain();
        networkMain.Visibility = Visibility.Collapsed;
    }
}

sealed partial class TransportWindow
{
    // One document per opened, verified edge. A fresh ticket always means a
    // fresh document, even when the displayed name and member ID are identical.
    sealed class RoomPage(string key, string ticket, TransportSession transport, TransportAddress address)
    {
        internal readonly string Key = key, Ticket = ticket;
        internal readonly TransportSession Host = transport;
        internal readonly TransportAddress Address = address;
        internal readonly Grid Content = new() { Visibility = Visibility.Collapsed };
        internal readonly TextBlock Prompt = Label("Открываем беседу…",14,Muted);
        internal WebView2CompositionControl? Page;
        internal readonly BrowserBudget Budget = new();
        internal bool Ready;
        internal bool? WasForeground, MediaAllowed;
        internal string? Note;
        internal int Pair = -1, Call = -1, Count;
        internal TransportState Status = TransportState.Empty;
        internal bool Send(string command)
        {
            if (!Ready || Page == null || Host.Ended.IsCompleted) return false;
            try
            {
                if (Page.CoreWebView2.Source != Address.Root) return false;
                Page.CoreWebView2.PostWebMessageAsString("direct1|" + command);
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { return false; }
        }
    }

    readonly Dictionary<string,RoomPage> roomPages = new(StringComparer.Ordinal);
    readonly HashSet<string> unavailablePages = new(StringComparer.Ordinal);
    RoomPage? ActiveRoomCall => roomPages.Values.FirstOrDefault(p => p.Status.HasCall && !p.Status.Ringing)
        ?? roomPages.Values.FirstOrDefault(p => p.Status.Ringing);
    internal TransportState DisplayState
    {
        get
        {
            var current = State.HasCall || ActiveRoomCall is not { } inRoom ? State : inRoom.Status;
            return current with { Unread = State.Unread + networkUnread };
        }
    }

    bool ActiveMediaShowing => State.HasCall || ActiveRoomCall == null ? Showing :
        ReadingRoom && SelectedThread == ActiveRoomCall.Key && ActiveRoomCall.Content.IsVisible;

    bool CurrentRoom(RoomPage room) => !closed && roomPages.GetValueOrDefault(room.Key) == room &&
        network?.ThreadHost == room.Host && network.LookupThread(room.Key) is { Linked:true,MediaReady:true } member &&
        room.Ticket == member.Ticket;

    bool RoomAvailable(RoomPage room) => CanStartMedia?.Invoke() != false && !State.HasCall &&
        (ActiveRoomCall == null || ActiveRoomCall == room);

    void RoomNote(RoomPage room, string packet, bool here)
    {
        if (packet.Length > 64) return;
        if (room.Note != null && packet == "note1|done|" + room.Note) room.Note = null;
        string epoch = room.Pair + "|" + room.Call + "|";
        string begin = "note1|begin|" + epoch;
        if (room.Note == null && here && RoomAvailable(room) &&
            room.Status is { Verified:true, HasCall:false, Paused:false } &&
            packet.Length == begin.Length + 24 && packet.StartsWith(begin,StringComparison.Ordinal) &&
            packet[begin.Length..].All(char.IsAsciiHexDigitLower))
        {
            room.Note = epoch + packet[begin.Length..];
            if (!room.Send("note-ok|" + room.Note)) room.Note = null;
        }
    }

    void RoomCallChanged(RoomPage room)
    {
        if (!CurrentRoom(room)) return;
        DrawTabs();
        RefreshMediaAccess();
        Changed?.Invoke();
    }

    void RefreshRoomControls()
    {
        foreach (var room in roomPages.Values)
        {
            bool here = ReadingRoom && room.Content.IsVisible && SelectedThread == room.Key && IsActive;
            room.Budget.Update(room.Ready ? room.Page : null, room.Status.HasCall ||
                ReadingRoom && room.Content.IsVisible && SelectedThread == room.Key);
            bool available = RoomAvailable(room);
            if ((!here || !available || room.Status.HasCall || room.Status.Paused) && room.Note != null)
            {
                room.Note = null;
                room.Send("note-stop");
            }
            if (room.MediaAllowed != available && room.Send(available ? "available" : "busy")) room.MediaAllowed=available;
            if (room.WasForeground != here && room.Send(here ? "foreground" : "background")) room.WasForeground=here;
            if (here && room.Ready && network?.LookupThread(room.Key) is { } member)
            {
                network.ReadThread(member.ID);
                if (room.Status.Ringing) DirectFocused?.Invoke();
            }
        }
    }

    internal void HideRoomViews()
    {
        foreach (var room in roomPages.Values) PlaceRoom(room,false);
    }

    // WebView2 needs a measured presentation source for its first navigation.
    // A cold incoming call may arrive while the Networks control is collapsed.
    // Its muted UI is measured once, underneath the active page. It cannot
    // receive input, request any device or take focus until explicitly opened.
    void PlaceRoom(RoomPage room, bool show)
    {
        var panel = room.Content;
        panel.IsHitTestVisible = show;
        panel.Opacity = show ? 1 : 0;
        panel.Margin = show && network != null ? network.Margin : default;
        System.Windows.Controls.Panel.SetZIndex(panel,show ? 4 : -1);
        panel.Visibility = show || !room.Ready ? Visibility.Visible : Visibility.Collapsed;
        KeyboardNavigation.SetTabNavigation(panel,show ? KeyboardNavigationMode.Continue : KeyboardNavigationMode.None);
    }

    void ReleaseRoom(RoomPage page)
    {
        if (roomPages.GetValueOrDefault(page.Key) != page) return;
        roomPages.Remove(page.Key);
        page.Budget.Update(null,false);
        page.Ready = false;
        if (page.Content.Parent is Grid grid) grid.Children.Remove(page.Content);
        page.Content.Children.Clear();
        page.Page?.Dispose();
        if (page.Status.HasCall && !closed) { RefreshMediaAccess(); Changed?.Invoke(); }
    }

    internal void DropRoomViews()
    {
        foreach (var page in roomPages.Values.ToArray()) ReleaseRoom(page);
        unavailablePages.Clear();
        if (!closed && RemoteSelected && networkVisible) ReturnToChats();
        InboxChanged();
    }

    void FailRoom(RoomPage page, string? runtimeIssue = null)
    {
        if (!CurrentRoom(page)) return;
        unavailablePages.Add(page.Ticket);
        ReleaseRoom(page);
        if (network != null && networkVisible && SelectedThread == page.Key &&
            network.LookupThread(page.Key) is { } row)
        {
            network.PresentText(row.ID);
            ShowCallResult(runtimeIssue ??
                "Не удалось открыть звонки. Текстовая беседа остаётся доступной.", runtimeIssue != null);
        }
    }

    RoomPage? GetRoomPage(GroupNetworkWindow owner, GroupMember member)
    {
        if (!member.Linked || !member.MediaReady || unavailablePages.Contains(member.Ticket) ||
            owner.ThreadHost is not { } host || !host.Ready.IsCompletedSuccessfully ||
            host.Ready.Result?.Peer(member.Ticket) is not { } address) return null;
        string key = owner.ThreadKey(member.ID);
        if (roomPages.TryGetValue(key,out var existing))
        {
            if (CurrentRoom(existing)) return existing;
            ReleaseRoom(existing);
        }
        var room = new RoomPage(key,member.Ticket,host,address);
        room.Prompt.HorizontalAlignment = HorizontalAlignment.Center;
        room.Prompt.VerticalAlignment = VerticalAlignment.Center;
        room.Content.Children.Add(room.Prompt);
        PlaceRoom(room,false);
        pages.Children.Add(room.Content);
        roomPages.Add(key,room);
        _ = LoadPage(host,address,room);
        // Creating the runtime can fail synchronously. Do not mount a released page.
        return CurrentRoom(room) ? room : null;
    }

    void ShowRoomThread(GroupNetworkWindow owner, GroupMember member)
    {
        // A background incoming call may already have failed to create this view.
        // An explicit open may retry. The heartbeat below still skips failed tickets.
        unavailablePages.Remove(member.Ticket);
        if (GetRoomPage(owner,member) is not { } room) { owner.PresentText(member.ID); return; }
        owner.MountRoom();
        PlaceRoom(room,true);
        if (room.Ready && IsActive) room.Page?.Focus();
    }

    internal void UpdateRoomThreads(GroupNetworkWindow owner)
    {
        if (closed || network != owner) return;
        foreach (var room in roomPages.Values.ToArray())
            if (!CurrentRoom(room)) ReleaseRoom(room);
        unavailablePages.RemoveWhere(id => !owner.RemoteMembers.Any(m => m.Ticket == id));
        if (networkVisible && SelectedThread is { } key)
        {
            if (owner.LookupThread(key) is not { } m) ReturnToChats();
            else if (!roomPages.TryGetValue(key,out var open) || open.Content.Visibility != Visibility.Visible)
            {
                if (m.MediaReady && !unavailablePages.Contains(m.Ticket)) ShowRoomThread(owner,m);
                else if (owner.NeedsTextFallback) owner.PresentText(m.ID);
            }
            else if (ReadingRoom && IsActive && open.Ready && open.Content.IsVisible) owner.ReadThread(m.ID);
        }
        // Only a call (never a text, file, advert or passive heartbeat) can
        // wake a media document before its conversation has been opened.
        foreach (var member in owner.RemoteMembers)
            if (member.IncomingCall && !roomPages.ContainsKey(owner.ThreadKey(member.ID)) && ActiveRoomCall == null && !State.HasCall && CanStartMedia?.Invoke() != false)
            {
                GetRoomPage(owner,member);
                break;
            }
        InboxChanged();
    }
}
