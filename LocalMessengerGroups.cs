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
            if (ids.Any(id => IsBlocked(value, id) || value.Contacts.All(contact => contact.Id != id)))
                throw new InvalidOperationException("Выберите доступные контакты.");
            return value with { Groups = value.Groups.Append(group).ToArray() };
        });
        OrbitDiagnostics.Record("group","create");
        return group;
    }

    internal async Task<int> InviteGroup(Guid groupId, CancellationToken token)
    {
        var group = Group(groupId);
        if (group is not { State: ChatGroupState.Joined } || group.Owner != Id) return 0;
        var offer = new Frame(1, "group-invite", Guid.NewGuid(), group.Name, group.Id, group.Members);
        var results = await Task.WhenAll(group.Members.Where(member => member != Id)
            .Select(member => DeliverTo(member, offer, token))).ConfigureAwait(false);
        int delivered = results.Count(member => member is not null);
        OrbitDiagnostics.Record("group","invite",delivered == 0 ? "unreachable" :
            delivered == results.Length ? "ack" : "partial",delivered);
        return delivered;
    }

    internal void DecideGroup(Guid groupId, bool join)
    {
        ChatAttachment[] cancelled = Array.Empty<ChatAttachment>();
        bool changed = false;
        Change(value =>
        {
            var group = value.Groups.FirstOrDefault(item => item.Id == groupId);
            if (group is null || join && group.State != ChatGroupState.Invited || group.State == ChatGroupState.Left)
                return value;
            var next = group with { State = join ? ChatGroupState.Joined : ChatGroupState.Left };
            changed = true;
            if (!join) cancelled = value.Attachments.Where(file => file.GroupId == groupId && file.Pending).ToArray();
            return value with
            {
                Groups = value.Groups.Select(item => item.Id == groupId ? next : item).ToArray(),
                Attachments = cancelled.Length == 0 ? value.Attachments : value.Attachments.Select(file =>
                    file.GroupId == groupId && file.Pending ? CancelledAttachment(value, file) : file).ToArray(),
                Messages = join ? value.Messages :
                    TrimHistory(value.Messages.Select(row => row.GroupId != groupId ? row :
                        row.Waiting ? Cancel(row) : row.Unread ? row with { Unread = false } : row))
            };
        });
        if (changed) OrbitDiagnostics.Record("group","membership",join ? "joined" : "left");
        foreach (var file in cancelled) StopCancelledTransfer(file);
        if (cancelled.Length > 0) WakeFiles();
    }

    async Task<string?> DeliverTo(string member, Frame frame, CancellationToken token) =>
        Contact(member) is { } contact && await Exchange(contact, frame, token).ConfigureAwait(false) ? member : null;

    ChatGroup? Group(Guid id) => Profile.Groups.FirstOrDefault(group => group.Id == id);

    string? ReceiveFrame(string peer, Frame frame) => Contact(peer) is null ? null : frame.Kind switch
    {
        "ping" => "ack",
        NetworkSignalKind when ReceiveNetworkSignal(peer, frame) => "ack",
        "text" when frame.GroupId is null => ReceiveText(peer, frame),
        "group-text" when frame.GroupId.HasValue => ReceiveText(peer, frame),
        "group-invite" when ReceiveInvite(peer, frame) => "ack",
        "call" or RepeatableCall when ReceiveCall(peer, frame) => "ack",
        _ => null
    };

    string? ReceiveText(string peer, Frame frame)
    {
        if (frame.Text is not { Length: > 0 and <= MessageLimit } text || string.IsNullOrWhiteSpace(text))
            return null;
        string? receiptKind = null;
        bool stored = false;
        Change(value =>
        {
            if (IsBlocked(value, peer) || value.Contacts.All(contact => contact.Id != peer)) return value;
            var receipt = new ChatReceipt(frame.Id, peer, frame.GroupId);
            if (value.Receipts.Contains(receipt) || value.Messages.Any(row =>
                !row.Outgoing && row.Peer == peer && row.Id == frame.Id && row.GroupId == frame.GroupId))
            {
                receiptKind = "ack";
                return value;
            }
            if (frame.GroupId is Guid id)
            {
                var group = value.Groups.FirstOrDefault(row => row.Id == id && row.Members.Contains(peer));
                if (group is not { State: ChatGroupState.Joined })
                {
                    if (group?.State == ChatGroupState.Left) receiptKind = "group-declined";
                    return value;
                }
            }
            if (!LimitsFor(peer).Messages.TryTake())
            {
                receiptKind = RateLimited;
                return value;
            }
            receiptKind = "ack";
            stored = true;
            var message = new ChatMessage(frame.Id, peer, text, DateTimeOffset.UtcNow, false, true) { GroupId = frame.GroupId, Unread = true };
            return Append(value, message) with { Receipts = value.Receipts.Append(receipt).TakeLast(4096).ToArray() };
        });
        if (stored) OrbitDiagnostics.Record("chat",frame.GroupId.HasValue ? "group-message" : "message","received");
        return receiptKind;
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
            if (IsBlocked(value, peer) || value.Contacts.All(contact => contact.Id != peer)) return value;
            if (value.Groups.FirstOrDefault(group => group.Id == id) is { } existing)
            {
                known = existing.Owner == peer && existing.Name == frame.Text && existing.Members.SequenceEqual(members);
                return value;
            }
            if (value.Groups.Length >= GroupLimit || !LimitsFor(peer).GroupInvites.TryTake()) return value;
            known = true;
            return value with { Groups = value.Groups.Append(new ChatGroup(id, frame.Text!, peer, members, ChatGroupState.Invited)).ToArray() };
        });
        return known;
    }

    static bool ValidGroupName(string? name) =>
        name is { Length: >= 1 and <= 48 } && !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);
}
