using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalMessenger
{
    internal const int GroupMemberLimit = 8;
    const int GroupLimit = 32;

    internal ChatGroup CreateGroup(string name, IEnumerable<string> peers)
    {
        name = name.Trim();
        if (!ValidGroupName(name)) throw new FormatException("Назовите группу. Максимум 48 знаков.");
        var ids = peers.Where(peer => peer != Id).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length is < 2 or >= GroupMemberLimit)
            throw new FormatException("Выберите от 2 до 7 контактов.");
        var group = new ChatGroup(Guid.NewGuid(), name, Id, ids.Prepend(Id).ToArray(), ChatGroupState.Joined);
        Change(value =>
        {
            if (value.Groups.Length >= GroupLimit) throw new InvalidOperationException("Достигнут лимит групп.");
            if (ids.Any(id => value.Contacts.All(contact => contact.Id != id)))
                throw new InvalidOperationException("Сначала добавьте всех выбранных людей в контакты.");
            return value with { Groups = value.Groups.Append(group).ToArray() };
        });
        return group;
    }

    internal async Task<int> InviteGroup(Guid groupId, CancellationToken token)
    {
        var group = Group(groupId);
        if (group is not { State: ChatGroupState.Joined } || group.Owner != Id) return 0;
        var offer = new Frame(1, "group-invite", Guid.NewGuid(), group.Name, group.Id, group.Members);
        var results = await Task.WhenAll(group.Members.Where(member => member != Id)
            .Select(member => DeliverTo(member, offer, token))).ConfigureAwait(false);
        return results.Count(member => member is not null);
    }

    internal void DecideGroup(Guid groupId, bool join)
    {
        Change(value =>
        {
            var group = value.Groups.FirstOrDefault(item => item.Id == groupId);
            if (group is null || join && group.State != ChatGroupState.Invited || group.State == ChatGroupState.Left)
                return value;
            var next = group with { State = join ? ChatGroupState.Joined : ChatGroupState.Left };
            return value with { Groups = value.Groups.Select(item => item.Id == groupId ? next : item).ToArray() };
        });
    }

    internal async Task<bool> SendGroup(Guid groupId, string text, CancellationToken token)
    {
        text = text.Trim();
        if (text.Length is < 1 or > MessageLimit) throw new FormatException("Введите сообщение до 2000 знаков.");
        var group = Group(groupId);
        if (group is not { State: ChatGroupState.Joined }) return false;
        var message = new ChatMessage(Guid.NewGuid(), Id, text, DateTimeOffset.UtcNow, true, false)
        {
            GroupId = groupId, PendingRecipients = group.Members.Where(member => member != Id).ToArray()
        };
        Change(value => Append(value, message));
        return await DeliverGroup(message, token).ConfigureAwait(false);
    }

    async Task<bool> DeliverGroup(ChatMessage message, CancellationToken token)
    {
        if (message.GroupId is not Guid id || Group(id) is not { State: ChatGroupState.Joined } group) return false;
        var frame = new Frame(1, "group-text", message.Id, message.Text, id);
        var results = await Task.WhenAll(message.PendingRecipients.Where(member => group.Members.Contains(member))
            .Select(member => DeliverTo(member, frame, token))).ConfigureAwait(false);
        var delivered = results.OfType<string>().ToHashSet(StringComparer.Ordinal);
        bool complete = false;
        Change(value =>
        {
            var stored = value.Messages.FirstOrDefault(row => row.Outgoing && row.Id == message.Id && row.GroupId == id);
            if (stored is null) return value;
            var pending = stored.PendingRecipients.Where(member => !delivered.Contains(member)).ToArray();
            complete = pending.Length == 0;
            if (pending.Length == stored.PendingRecipients.Length) return value;
            return value with
            {
                Messages = value.Messages.Select(row => row == stored
                    ? stored with { PendingRecipients = pending, Delivered = complete } : row).ToArray()
            };
        });
        return complete;
    }

    async Task<string?> DeliverTo(string member, Frame frame, CancellationToken token) =>
        Contact(member) is { } contact && await Exchange(contact, frame, token).ConfigureAwait(false) ? member : null;

    ChatGroup? Group(Guid id) => Profile.Groups.FirstOrDefault(group => group.Id == id);

    bool ReceiveFrame(string peer, Frame frame) => frame.Kind switch
    {
        "ping" => true,
        "text" when frame.GroupId is null => ReceiveText(peer, frame),
        "group-text" when frame.GroupId.HasValue => ReceiveText(peer, frame),
        "group-invite" => ReceiveInvite(peer, frame),
        "call" => ReceiveCall(peer, frame),
        _ => false
    };

    bool ReceiveText(string peer, Frame frame)
    {
        if (frame.Text is not { Length: > 0 and <= MessageLimit } text || string.IsNullOrWhiteSpace(text))
            return false;
        bool accepted = false;
        Change(value =>
        {
            if (value.Contacts.All(contact => contact.Id != peer)) return value;
            if (frame.GroupId is Guid id && !value.Groups.Any(group => group.Id == id &&
                group.State == ChatGroupState.Joined && group.Members.Contains(peer))) return value;
            accepted = true;
            if (value.Messages.Any(message => message.Peer == peer && message.Id == frame.Id && message.GroupId == frame.GroupId))
                return value;
            var message = new ChatMessage(frame.Id, peer, text, DateTimeOffset.UtcNow, false, true) { GroupId = frame.GroupId };
            return Append(value, message);
        });
        return accepted;
    }

    bool ReceiveInvite(string peer, Frame frame)
    {
        if (frame.GroupId is not Guid id || id == Guid.Empty || !ValidGroupName(frame.Text) ||
            frame.Members is not { Length: >= 3 and <= GroupMemberLimit } ids ||
            ids.Any(member => member is not { Length: 64 } || member.Any(ch => !Uri.IsHexDigit(ch))) ||
            ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Length) return false;
        var members = ids.Select(member => member.ToUpperInvariant()).ToArray();
        if (!members.Contains(Id) || !members.Contains(peer)) return false;
        bool known = false;
        Change(value =>
        {
            if (value.Contacts.All(contact => contact.Id != peer)) return value;
            if (value.Groups.FirstOrDefault(group => group.Id == id) is { } existing)
            {
                known = existing.Owner == peer && existing.Name == frame.Text && existing.Members.SequenceEqual(members);
                return value;
            }
            if (value.Groups.Length >= GroupLimit) return value;
            known = true;
            return value with { Groups = value.Groups.Append(new ChatGroup(id, frame.Text!, peer, members, ChatGroupState.Invited)).ToArray() };
        });
        return known;
    }

    static bool ValidGroupName(string? name) =>
        name is { Length: >= 1 and <= 48 } && !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);
}
