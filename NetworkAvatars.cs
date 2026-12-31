using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class OrbitSession
{
    internal void RequestChatAvatar(string id) =>
        localChat?.RequestChatAvatar(id.StartsWith("lan:", StringComparison.Ordinal) ? id[4..] : "");
}

internal sealed partial class GroupNetworkWindow
{
    // Private loopback requests carry standard Base64. Do not expand each '+'
    // into six characters, or an otherwise valid JPEG could exceed the limit.
    static readonly JsonSerializerOptions AvatarJson = new() {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    string avatarMember = "", lastAvatarPull = "";
    long nextAvatarPull;
    bool exchangingAvatar;

    internal void RequestChatAvatar(string id)
    {
        string next = id.StartsWith("net:", StringComparison.Ordinal) ? id[4..] : "";
        if (avatarMember == next) return;
        avatarMember = next;
        if (next != "") RefreshAvatars();
    }

    bool CanExchangeAvatar(GroupMember member)
    {
        if (meshClosed || !mesh.Established || mesh.Revoked || mesh.NeedsApproval || !member.Linked || member.Recovering ||
            !member.Approved || member.Ticket.Length == 0 || LocalPause(member.ID) || Host.LocalService?.Invoke() is not { } service)
            return false;
        // An active contact lookup can intentionally hide a blocked identity.
        // Check the saved binding and the current proof independently.
        bool Blocked(string? id) => id != null && service.IsBlocked(id);
        if (Blocked(service.SavedOrbitContact(mesh.Room, member.ID)) ||
            Blocked(Host.CurrentSlot?.ReturnPeers?.GetValueOrDefault(member.ID)) ||
            Blocked(Host.NativePeer(ThreadKey(member.ID))) || Blocked(ActiveRoomContact(member.ID))) return false;
        if (roomChecks.TryGetValue(member.ID, out var check) && check.Checked != null &&
            (check.Principal == null || Blocked(check.Principal.Contact) ||
             service.SavedOrbitContact(mesh.Room, member.ID) is { } saved && saved != check.Principal.Contact)) return false;
        return true;
    }

    // One background operation per poll at most. A photo is never fetched by
    // drawing the inbox, refreshing the directory or selecting a different room.
    async void RefreshAvatars()
    {
        if (meshClosed || !meshLoaded || exchangingAvatar || meshGate.CurrentCount == 0 || !mesh.Established) return;
        exchangingAvatar = true;
        try
        {
            var active = mesh.Members.FirstOrDefault(m => m.ID == avatarMember && m.AvatarKnown && CanExchangeAvatar(m));
            if (active != null)
            {
                string key = "net:" + active.ID;
                string? alternate = AvatarAlias(active);
                if (!ChatAvatars.Matches(key, alternate, active.Avatar))
                {
                    if (active.Avatar == "")
                    {
                        await Task.Run(() => ChatAvatars.Commit(key, "", null));
                        return;
                    }
                    if (active.AvatarReady)
                    {
                        string? data = null;
                        await MeshCommand("avatar-read", active.Avatar, active.ID, active.Ticket, receiveAvatar: s => data = s);
                        if (data is { Length: >0 and <=38232 } && avatarMember == active.ID &&
                            mesh.Members.Any(m => m.ID == active.ID && m.Ticket == active.Ticket && m.AvatarKnown &&
                                m.Avatar == active.Avatar && CanExchangeAvatar(m)))
                            await Task.Run(() => ChatAvatars.Commit(key, active.Avatar, Convert.FromBase64String(data)));
                        return;
                    }
                    string pull = active.Ticket + ":" + active.Avatar;
                    if (pull != lastAvatarPull || Environment.TickCount64 >= nextAvatarPull)
                    {
                        lastAvatarPull = pull;
                        nextAvatarPull = Environment.TickCount64 + 8250;
                        await MeshCommand("avatar-get", active.Avatar, active.ID, active.Ticket);
                        return;
                    }
                }
            }

            string revision = ChatAvatars.Revision;
            foreach (var m in mesh.Members)
            {
                bool publish = !m.AvatarOwnKnown || m.AvatarOwn != revision;
                if ((!publish && !m.AvatarRequested) || !CanExchangeAvatar(m)) continue;
                if (publish) await MeshCommand("avatar-publish", revision, m.ID, m.Ticket);
                else if (ChatAvatars.OwnBytes() is { } jpeg && ChatAvatars.Revision == revision)
                    await MeshCommand("avatar-send", Convert.ToBase64String(jpeg), m.ID, m.Ticket);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or UnauthorizedAccessException)
        {
            // A damaged or inaccessible avatar must not interrupt chat or recovery.
        }
        finally { exchangingAvatar = false; }
    }
}
