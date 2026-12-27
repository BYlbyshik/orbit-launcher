using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// These conversations are deliberately absent from the saved network profile.
// Only a peer's opt-in to the backup transport is persisted.
internal sealed class NetworkTextLine(string id, string body, bool mine, bool viaBot)
{
    internal readonly string Id = id;
    internal readonly string Body = body;
    internal readonly bool Mine = mine, ViaBot = viaBot;
    internal readonly DateTimeOffset At = DateTimeOffset.Now;
}

sealed partial class NetworkCoordination
{
    const int TextHistory = 64, AllTextHistory = 512;
    sealed class Conversation
    {
        internal readonly List<NetworkTextLine> History = new();
        readonly HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        readonly Queue<string> recent = new();
        internal CancellationTokenSource? Sending;
        internal int Unread;
        internal long Inbound, Outbound;

        // Also remember throttled IDs. A repeated snapshot must never turn a
        // rejected burst into a stream of new messages over the next minute.
        internal bool Remember(string id)
        {
            if (!seen.Add(id)) return false;
            recent.Enqueue(id);
            if (recent.Count > 192) seen.Remove(recent.Dequeue());
            return true;
        }
    }

    readonly Dictionary<string, Conversation> texts = new(StringComparer.Ordinal);
    readonly Dictionary<string, (bool Linked, string Ticket, string Name)> textRoster = new();
    string textRoom = "", textSelf = "";
    int textTotal;
    long textRate;

    internal event Action<string>? TextChanged;

    internal int TextCount(string member) => texts.GetValueOrDefault(member)?.History.Count ?? 0;
    internal int UnreadText(string member) => texts.GetValueOrDefault(member)?.Unread ?? 0;
    internal bool TextSending(string member) => texts.GetValueOrDefault(member)?.Sending != null;
    internal IReadOnlyList<NetworkTextLine> TextLines(string member) =>
        texts.TryGetValue(member, out var chat) ? chat.History : Array.Empty<NetworkTextLine>();

    internal void MarkTextRead(string member)
    {
        if (!texts.TryGetValue(member, out var chat) || chat.Unread == 0) return;
        chat.Unread = 0;
        TextChanged?.Invoke(member);
    }

    internal GroupMember? TextMember(string member) =>
        !closed && state.Established && state.Room == textRoom && state.Self == textSelf && member != textSelf
            ? state.Members?.FirstOrDefault(row => row.ID == member) : null;

    internal bool BackupReady(string member) =>
        Enabled && Connected && lifetime is { IsCancellationRequested: false } && profile.Fits(state) &&
        Peer(member) is { Backup: true, Paused: false } && TextMember(member) != null;

    internal void SetBackup(string member, bool allowed)
    {
        if (closed || Peer(member) is not { } p || p.Backup == allowed) return;
        if (allowed && (TextMember(member) == null || !profile.Fits(state) || p.Paused || !Connected || !Enabled))
            return;
        p.Backup = allowed;
        if (!Save()) p.Backup = false;
        Changed?.Invoke();
        TextChanged?.Invoke(member);
    }

    void ClearText(string member)
    {
        if (member.Length == 0)
        {
            foreach (var chat in texts.Values) chat.Sending?.Cancel();
            texts.Clear();
            textRoster.Clear();
            textRoom = textSelf = "";
            textTotal = 0;
            textRate = 0;
            TextChanged?.Invoke("");
        }
        else
        {
            textRoster.Remove(member);
            if (!texts.Remove(member, out var chat)) return;
            chat.Sending?.Cancel();
            textTotal -= chat.History.Count;
            TextChanged?.Invoke(member);
        }
    }

    void UpdateText(GroupStatus group)
    {
        if (!group.Established || group.Room != textRoom || group.Self != textSelf)
        {
            if (textRoom.Length != 0 || texts.Count != 0) ClearText("");
            if (!group.Established) return;
            textRoom = group.Room;
            textSelf = group.Self;
        }
        bool changed = false;
        Dictionary<string, string>? finalTickets = null;
        var members = group.Members ?? [];
        foreach (var row in members)
        {
            var next = (row.Linked, row.Ticket, row.Name);
            if (textRoster.TryGetValue(row.ID, out var old) && next == old) continue;
            // The core can accept a verified message and then lose the edge
            // before a single UI poll. Trust the previous ticket only in this
            // final snapshot for the same room, identity and offline member.
            if (old.Linked && !string.IsNullOrEmpty(old.Ticket) && !row.Linked &&
                string.IsNullOrEmpty(row.Ticket) && group.Messages is { Length: > 0 })
                (finalTickets ??= new(StringComparer.Ordinal))[row.ID] = old.Ticket;
            textRoster[row.ID] = next;
            changed = true;
        }
        if (textRoster.Count != members.Length)
        {
            foreach (var id in textRoster.Keys.ToArray())
            {
                if (members.Any(row => row.ID == id)) continue;
                ClearText(id);
                changed = true;
            }
        }
        if (changed) TextChanged?.Invoke("");
        if (group.SentMessages is { Length: > 0 } sent)
            foreach (var line in sent.TakeLast(32))
            {
                if (line == null || string.IsNullOrEmpty(line.Peer) || string.IsNullOrEmpty(line.Ticket) ||
                    !textRoster.TryGetValue(line.Peer, out var author) || line.Ticket != author.Ticket ||
                    !CoordinationPeer.ValidId(line.ID, 32) || !ValidText(line.Text)) continue;
                var chat = ConversationFor(line.Peer);
                if (chat.Remember(line.ID)) AppendText(line.Peer,chat,new NetworkTextLine(line.ID,line.Text,true,false));
            }
        if (group.Messages is not { Length: > 0 } batch) return;
        for (int i = Math.Max(0, batch.Length - 32); i < batch.Length; ++i)
        {
            var incoming = batch[i];
            if (incoming is null || string.IsNullOrEmpty(incoming.Peer) || string.IsNullOrEmpty(incoming.Ticket) ||
                !textRoster.TryGetValue(incoming.Peer, out var row)) continue;
            var expected = row.Linked ? row.Ticket : finalTickets?.GetValueOrDefault(incoming.Peer);
            if (incoming.Ticket != expected) continue;
            AcceptText(incoming.Peer, incoming.ID, incoming.Text, false);
        }
    }

    void ReceiveText(CoordinationPeer p, CoordinationSignal signal)
    {
        // A message sent explicitly over the backup link may arrive just as
        // the direct connection recovers. It still requires local permission.
        if (signal.Kind == "text" && Peer(p.Member) == p && BackupReady(p.Member))
            AcceptText(p.Member, signal.Attempt, signal.Data, true);
    }

    internal static bool ValidText(string? value)
    {
        if (value is not { Length: > 0 and <= 1000 }) return false;
        bool visible = false;
        foreach (var rune in value.EnumerateRunes())
        {
            // Match the native group parser in UTF-16 units, including emoji.
            if (rune.Value is '\n' or '\r' or '\t' or 0x200c or 0x200d or ' ') continue;
            var kind = Rune.GetUnicodeCategory(rune);
            if (rune == Rune.ReplacementChar || kind is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.SpaceSeparator or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
            if (kind is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or
                UnicodeCategory.EnclosingMark) && rune.Value is not (0x2800 or 0x3164 or 0x115f or 0x1160 or 0xffa0))
                visible = true;
        }
        return visible;
    }

    static bool PermitText(ref long until, int burst, int intervalMs)
    {
        long now = Environment.TickCount64;
        if (until > now + (burst - 1L) * intervalMs) return false;
        until = Math.Max(until, now) + intervalMs;
        return true;
    }

    Conversation ConversationFor(string member)
    {
        if (!texts.TryGetValue(member, out var chat)) texts.Add(member, chat = new());
        return chat;
    }

    void AcceptText(string member, string id, string text, bool viaBot)
    {
        if (!CoordinationPeer.ValidId(id, 32)) return;
        var chat = ConversationFor(member);
        if (!chat.Remember(id) || !ValidText(text) || !PermitText(ref chat.Inbound, 12, 750) ||
            !PermitText(ref textRate, 48, 100)) return;
        AppendText(member, chat, new NetworkTextLine(id, text, false, viaBot));
    }

    void AppendText(string member, Conversation chat, NetworkTextLine line)
    {
        chat.History.Add(line);
        if (!line.Mine) ++chat.Unread;
        ++textTotal;
        string trimmed = member;
        if (chat.History.Count > TextHistory || textTotal > AllTextHistory)
        {
            if (chat.History.Count <= TextHistory)
                trimmed = texts.Where(pair => pair.Value.History.Count > 0)
                    .MinBy(pair => pair.Value.History[0].At).Key;
            var old = texts[trimmed];
            old.History.RemoveAt(0);
            old.Unread = Math.Min(old.Unread, old.History.Count(m => !m.Mine));
            --textTotal;
        }
        if (trimmed != member) TextChanged?.Invoke(trimmed);
        TextChanged?.Invoke(member);
    }

    internal async Task<bool> SendText(string member, string text, bool viaBot)
    {
        if (!ValidText(text) || TextMember(member) is not { } row) return false;
        if (viaBot ? row.Linked || !BackupReady(member) : !row.Linked || string.IsNullOrEmpty(row.Ticket)) return false;
        var chat = ConversationFor(member);
        if (chat.Sending != null || !PermitText(ref chat.Outbound, 6, 1000)) return false;
        string id = Guid.NewGuid().ToString("N");
        using var sending = viaBot ? CancellationTokenSource.CreateLinkedTokenSource(lifetime!.Token) :
            new CancellationTokenSource();
        chat.Sending = sending;
        bool Current() => !sending.IsCancellationRequested && texts.GetValueOrDefault(member) == chat &&
            TextMember(member) != null;
        void Recheck()
        {
            if (viaBot && !BackupReady(member)) sending.Cancel();
        }
        Changed += Recheck;
        try
        {
            TextChanged?.Invoke(member);
            if (!Current()) return false;
            if (viaBot)
            {
                if (!BackupReady(member) || TextMember(member)?.Linked != false ||
                    bot is not { } client || Peer(member) is not { } p) return false;
                long before = p.Sent;
                await Send(client, p, "text", id, text, sending.Token);
                if (!Current() || client != bot || Peer(member) != p || p.Sent <= before || !BackupReady(member))
                    return false;
            }
            else
            {
                if (TextMember(member) is not { Linked: true } link || link.Ticket != row.Ticket) return false;
                var result = await command("text", JsonSerializer.Serialize(new { ID = id, Text = text }),
                    member, row.Ticket, "");
                if (!Current() || result?.Error != "") return false;
            }
            if (chat.Remember(id)) AppendText(member, chat, new NetworkTextLine(id, text, true, viaBot));
            return true;
        }
        catch (Exception ex) when (ex is NetworkBotException or OperationCanceledException or
            InvalidOperationException or System.Net.Http.HttpRequestException or System.IO.IOException or
            System.Security.Cryptography.CryptographicException or JsonException or TimeoutException)
        {
            return false;
        }
        finally
        {
            Changed -= Recheck;
            chat.Sending = null;
            if (texts.GetValueOrDefault(member) == chat) TextChanged?.Invoke(member);
        }
    }
}
