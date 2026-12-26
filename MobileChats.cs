using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Orbit;

sealed record MobileChatInfo(string Id, string Name, bool Group, bool CanSend, int Unread, long Updated);
sealed record MobileChatAttachment(Guid Id, string State, bool CanView, string? Name = null, long Length = 0, int Duration = 0);
sealed record MobileChatMessage(string Key, string Text, string? Author, long Time, bool Outgoing, string? Delivery, bool Unread,
    MobileChatAttachment? Photo = null, MobileChatAttachment? Voice = null, MobileChatAttachment? Audio = null,
    MobileChatAttachment? File = null);

static class MobileChats
{
    internal const int PageSize = 16;
    internal const int ConversationPageSize = 80;

    internal static MobileChatInfo[] Conversations(LocalMessenger service, int start)
    {
        var profile = service.Profile;
        var activity = profile.Messages.Select(row => (row.Conversation, row.Stamp, row.Unread))
            .Concat(profile.Attachments.Where(row => AttachmentKind(row).HasValue)
                .Select(row => (row.Conversation, row.Stamp, Unread: !row.Outgoing && row.State == ChatFileState.Offered)))
            .GroupBy(row => row.Conversation).ToDictionary(
                rows => rows.Key, rows => (Unread: rows.Count(row => row.Unread),
                    Updated: rows.Max(row => row.Stamp).ToUnixTimeMilliseconds()), StringComparer.Ordinal);
        return profile.Contacts.Select(contact => Describe(contact.Id, contact.DisplayName, false, !service.IsBlocked(contact.Id)))
            .Concat(profile.Groups.Where(group => group.State == ChatGroupState.Joined)
                .Select(group => Describe(group.Conversation, group.Name, true,
                    group.Members.Any(peer => peer != service.Id && !service.IsBlocked(peer)))))
            .OrderByDescending(chat => chat.Updated).ThenBy(chat => chat.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(chat => chat.Id, StringComparer.Ordinal).Skip(start).Take(ConversationPageSize + 1).ToArray();

        MobileChatInfo Describe(string id, string name, bool group, bool canSend)
        {
            var (unread, updated) = activity.GetValueOrDefault(id);
            return new MobileChatInfo(id, TrimName(name), group, canSend, unread, updated);
        }
    }

    internal static (MobileChatMessage[] Messages, bool More, long Revision)? History(LocalMessenger service, string conversation, string? before) =>
        ReadHistory(service.Profile, conversation, before, PageSize);

    internal static (MobileChatMessage[] Messages, bool More, long Revision)? ReadHistory(ChatProfile profile,
        string conversation, string? before, int limit)
    {
        if (!Accessible(profile, conversation)) return null;
        var names = profile.Contacts.ToDictionary(contact => contact.Id, contact => TrimName(contact.DisplayName), StringComparer.Ordinal);
        string? Author(string peer, bool outgoing, Guid? group) => outgoing || group is null ? null :
            names.GetValueOrDefault(peer, "Участник");
        var messages = profile.Messages.Where(row => row.Conversation == conversation).Select(row =>
            new MobileChatMessage(Key(row), row.Text, Author(row.Peer, row.Outgoing, row.GroupId),
                row.Stamp.ToUnixTimeMilliseconds(), row.Outgoing, row.Outgoing ? Delivery(row) : null, row.Unread));
        var attachments = profile.Attachments.Where(row => row.Conversation == conversation && AttachmentKind(row).HasValue)
            .GroupBy(row => row.Outgoing ? row.BatchId ?? row.Id : row.Id).Select(batch =>
            {
                var row = batch.First();
                var kind = AttachmentKind(row)!.Value;
                string state = State(batch);
                var attachment = new MobileChatAttachment(row.Id, state, CanView(row),
                    kind is ChatCacheKind.Audio or ChatCacheKind.File ? row.Name : null, row.Length, row.Voice ?
                        (int)((row.Length - VoiceClip.HeaderSize) * 1000 / VoiceClip.BytesPerSecond) : 0);
                return new MobileChatMessage(AttachmentPrefix(kind) + batch.Key.ToString("N"), row.Caption ?? "",
                    Author(row.Peer, row.Outgoing, row.GroupId), row.Stamp.ToUnixTimeMilliseconds(), row.Outgoing,
                    null, false, row.Photo ? attachment : null, row.Voice ? attachment : null,
                    kind == ChatCacheKind.Audio ? attachment : null, kind == ChatCacheKind.File ? attachment : null);
            });
        var rows = messages.Concat(attachments).OrderBy(row => row.Time).ToArray();
        int end = before is null ? rows.Length : Array.FindIndex(rows, row => row.Key == before);
        if (end < 0) return (Array.Empty<MobileChatMessage>(), false, profile.HistoryRevision);
        int start = Math.Max(0, end - limit);
        return (rows[start..end], start > 0, profile.HistoryRevision);
    }

    internal static bool Delete(LocalMessenger service, string conversation, string key)
    {
        var profile = service.Profile;
        if (!Accessible(profile, conversation) || key.Length != 34 ||
            !Guid.TryParseExact(key.AsSpan(2), "N", out var id)) return false;
        switch (key[..2])
        {
            case "p:":
            case "v:":
            case "a:":
            case "f:":
                var attachment = profile.Attachments.FirstOrDefault(row => row.Conversation == conversation &&
                    AttachmentKind(row) is ChatCacheKind kind && AttachmentPrefix(kind) == key[..2] &&
                    (row.Outgoing ? row.BatchId ?? row.Id : row.Id) == id);
                if (attachment is not null) service.DeleteAttachment(attachment);
                return true;
            case "s:":
            case "r:":
                var message = profile.Messages.FirstOrDefault(row => row.Conversation == conversation &&
                    string.Equals(Key(row), key, StringComparison.OrdinalIgnoreCase));
                if (message is not null) service.DeleteMessage(message);
                return true;
            default:
                return false;
        }
    }

    internal static bool MarkRead(LocalMessenger service, string conversation, string[] keys)
    {
        var profile = service.Profile;
        if (!Accessible(profile, conversation)) return false;
        var seen = keys.ToHashSet(StringComparer.Ordinal);
        var rows = profile.Messages.Where(row => row.Unread && row.Conversation == conversation && seen.Contains(Key(row)))
            .Select(row => (row.Id, row.Peer)).ToHashSet();
        if (rows.Count > 0) service.MarkRead(conversation, rows);
        return true;
    }

    internal static Guid MessageId(Guid device, Guid request)
    {
        Span<byte> input = stackalloc byte[32];
        device.TryWriteBytes(input);
        request.TryWriteBytes(input[16..]);
        return new Guid(SHA256.HashData(input).AsSpan(0, 16));
    }

    internal static string Key(ChatMessage message)
    {
        if (message.Outgoing) return "s:" + message.Id.ToString("N");
        byte[] source = Encoding.UTF8.GetBytes(message.Id.ToString("N") + "/" + message.Peer);
        return "r:" + Convert.ToHexString(SHA256.HashData(source).AsSpan(0, 16));
    }

    internal static bool CanSendMedia(LocalMessenger service, string conversation) =>
        Accessible(service.Profile, conversation) && !service.IsBlocked(conversation);

    internal static ChatAttachment? Attachment(LocalMessenger service, string conversation, Guid id, ChatCacheKind kind)
    {
        var profile = service.Profile;
        return Accessible(profile, conversation) ?
            profile.Attachments.FirstOrDefault(row => row.Id == id && row.Conversation == conversation &&
                AttachmentKind(row) == kind) : null;
    }

    internal static bool CanView(ChatAttachment item) =>
        item.Path is not null && (item.Outgoing || item.State == ChatFileState.Complete);

    static ChatCacheKind? AttachmentKind(ChatAttachment row) => row.CacheKind ??
        (row.IsAudio && ChatAudio.ValidSize(row.Length) ? ChatCacheKind.Audio :
            row.Length >= 0 ? ChatCacheKind.File : null);

    static string AttachmentPrefix(ChatCacheKind kind) => kind switch
    {
        ChatCacheKind.Photo => "p:",
        ChatCacheKind.Voice => "v:",
        ChatCacheKind.Audio => "a:",
        _ => "f:"
    };

    static string State(IGrouping<Guid, ChatAttachment> batch)
    {
        var row = batch.First();
        if (!row.Outgoing) return row.State.ToString().ToLowerInvariant();
        if (batch.Any(copy => copy.State == ChatFileState.Accepted)) return "accepted";
        if (batch.Any(copy => copy.Pending)) return "offered";
        int completed = batch.Count(copy => copy.State == ChatFileState.Complete);
        return completed > 0 && completed < batch.Count() ? "partial" : row.State.ToString().ToLowerInvariant();
    }

    static bool Accessible(ChatProfile profile, string conversation) =>
        profile.Contacts.Any(contact => contact.Id == conversation) ||
        profile.Groups.Any(group => group.Conversation == conversation && group.State == ChatGroupState.Joined);

    static string TrimName(string name) => name.Length > 48 ? name[..48] : name;

    static string Delivery(ChatMessage row) => row.Cancelled ? "cancelled" : row.Delivered ? "delivered" :
        row.Waiting ? "queued" : "partial";
}
