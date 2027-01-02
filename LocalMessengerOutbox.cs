using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalMessenger
{
    const int OutboxLimit = 96;
    readonly Timer outboxTimer;
    readonly SemaphoreSlim outboxRun = new(1, 1);
    readonly ConcurrentDictionary<(string Peer, string Conversation), (long Due, int Delay)> deliveryDelays = new();

    internal ChatMessage QueueMessage(string conversation, string text, Guid? retryId = null)
    {
        text = text.Trim();
        if (text.Length is < 1 or > MessageLimit) throw new FormatException("Введите сообщение до 2000 знаков.");
        ChatMessage message = new(retryId ?? Guid.NewGuid(), conversation, text, DateTimeOffset.UtcNow, true, false);
        Change(value =>
        {
            if (retryId is Guid request && ConflictingSubmission(value, request, null))
                throw new InvalidOperationException("Сообщение уже удалено или запрос занят другим вложением.");
            if (retryId.HasValue && value.Messages.FirstOrDefault(row => row.Outgoing && row.Id == retryId) is { } queued)
            {
                if (queued.Conversation != conversation || queued.Text != text)
                    throw new InvalidOperationException("Этот запрос уже использован для другого сообщения.");
                message = queued;
                return value;
            }
            if (value.Messages.Count(row => row.Waiting) >= OutboxLimit)
                throw new InvalidOperationException("Очередь заполнена. Дождитесь доставки или отмените старые сообщения.");

            if (value.Groups.FirstOrDefault(group => group.Conversation == conversation) is { State: ChatGroupState.Joined } room)
            {
                var recipients = room.Members.Where(member => member != Id && !IsBlocked(value, member)).ToArray();
                if (recipients.Length == 0) throw new InvalidOperationException("В группе нет доступных получателей.");
                message = message with
                {
                    Peer = Id,
                    GroupId = room.Id,
                    PendingRecipients = recipients,
                    SkippedRecipients = room.Members.Length - 1 - recipients.Length
                };
            }
            else if (IsBlocked(value, conversation))
                throw new InvalidOperationException("Контакт заблокирован.");
            else if (!value.Contacts.Any(contact => contact.Id == conversation))
                throw new InvalidOperationException("Этот чат недоступен.");
            return Append(value, message);
        });
        OrbitDiagnostics.Record("chat",message.GroupId.HasValue ? "group-message" : "message",
            !message.Waiting ? "settled" : Listening ? "queued" : "queued-offline");
        WakeOutbox();
        return message;
    }

    internal Task<bool> Send(string peer, string text, CancellationToken token) =>
        Retry(QueueMessage(peer, text).Id, token);

    internal Task<bool> SendGroup(Guid group, string text, CancellationToken token) =>
        Retry(QueueMessage("group:" + group.ToString("N"), text).Id, token);

    internal void CancelSend(Guid id) => Change(value =>
    {
        if (!value.Messages.Any(row => row.Id == id && row.Waiting)) return value;
        return value with { Messages = TrimHistory(value.Messages.Select(row => row.Id == id && row.Waiting ? Cancel(row) : row)) };
    });

    internal async Task<bool> Retry(Guid id, CancellationToken token)
    {
        await outboxRun.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Listening)
            {
                var ready = HeadDeliveries().Where(item => item.Message.Id == id);
                await Task.WhenAll(ready.Select(item => SendQueued(item, token))).ConfigureAwait(false);
            }
            return Profile.Messages.Any(row => row.Id == id && row.Outgoing && row.Delivered);
        }
        finally
        {
            outboxRun.Release();
            WakeOutbox();
        }
    }

    static ChatMessage Cancel(ChatMessage message) =>
        message with { Cancelled = true, PendingRecipients = Array.Empty<string>() };

    static ChatMessage SettleRecipient(ChatMessage message, string peer, bool declined)
    {
        var pending = message.PendingRecipients.Where(member => member != peer).ToArray();
        int skipped = message.SkippedRecipients + (declined ? 1 : 0);
        return message with { PendingRecipients = pending, SkippedRecipients = skipped, Delivered = pending.Length == 0 && skipped == 0 };
    }

    static bool WaitsFor(ChatMessage message, string peer) => message.Waiting &&
        (message.GroupId.HasValue ? message.PendingRecipients.Contains(peer) : message.Peer == peer);

    // Keep unsent rows independently of the visible history limit.
    static ChatMessage[] TrimHistory(IEnumerable<ChatMessage> rows)
    {
        int remaining = HistoryLimit;
        return rows.Reverse().Where(row => row.Waiting || remaining-- > 0).Reverse().ToArray();
    }

    void WakeOutbox(int delay = 0)
    {
        if (!Listening || !Profile.Messages.Any(row => row.Waiting)) return;
        try { outboxTimer.Change(delay, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    Delivery[] HeadDeliveries()
    {
        var value = Profile;
        var contacts = value.Contacts.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var visited = new HashSet<(string, string)>();
        var deliveries = new List<Delivery>();
        foreach (var row in value.Messages.Where(row => row.Waiting))
        {
            var peers = row.GroupId.HasValue ? row.PendingRecipients : new[] { row.Peer };
            foreach (var peer in peers)
            {
                if (contacts.TryGetValue(peer, out var contact) && visited.Add((peer, row.Conversation)))
                    deliveries.Add(new Delivery(row, contact));
            }
        }
        return deliveries.ToArray();
    }

    async Task DrainOutbox()
    {
        if (!Listening) return;
        if (!outboxRun.Wait(0))
        {
            WakeOutbox(300);
            return;
        }
        int nextCheck = Timeout.Infinite;
        try
        {
            long now = Environment.TickCount64;
            var ready = HeadDeliveries().Where(item => !deliveryDelays.TryGetValue(item.Key, out var retry) || retry.Due <= now);
            await Task.WhenAll(ready.Take(3).Select(item => SendQueued(item, CancellationToken.None))).ConfigureAwait(false);

            var heads = HeadDeliveries().Select(item => item.Key).ToHashSet();
            foreach (var key in deliveryDelays.Keys)
                if (!heads.Contains(key)) deliveryDelays.TryRemove(key, out _);
            now = Environment.TickCount64;
            if (heads.Count > 0)
                nextCheck = (int)Math.Clamp(heads.Min(key =>
                    deliveryDelays.TryGetValue(key, out var retry) ? retry.Due - now : 0), 100, 16000);
        }
        catch (Exception ex) when (NetworkError(ex))
        {
            // The profile remains the source of truth if a write fails.
            nextCheck = 4000;
        }
        finally
        {
            outboxRun.Release();
            if (nextCheck != Timeout.Infinite) WakeOutbox(nextCheck);
        }
    }

    async Task SendQueued(Delivery item, CancellationToken token)
    {
        var message = Profile.Messages.FirstOrDefault(row => row.Id == item.Message.Id && WaitsFor(row, item.Contact.Id));
        if (message is null) return;
        string kind = message.GroupId.HasValue ? "group-text" : "text";
        string? receipt = await ExchangeReceipt(item.Contact, new Frame(1, kind, message.Id, message.Text, message.GroupId), token)
            .ConfigureAwait(false);
        if (receipt is null or RateLimited)
        {
            if (Listening && !token.IsCancellationRequested)
            {
                int delay = deliveryDelays.TryGetValue(item.Key, out var old) ? Math.Min(old.Delay * 2, 16000) : 1500;
                // Once when a delivery first stalls and once at the backoff cap.
                // Offline contacts can remain in the queue for days.
                if (OrbitDiagnostics.Enabled && (old.Delay == 0 || delay == 16000 && old.Delay < delay))
                {
                    string result = receipt == RateLimited ? "rate-limited" : old.Delay > 0 ? "backoff" :
                        HasOrbitRoute(item.Contact.Id) ? "orbit-no-receipt" :
                        !message.GroupId.HasValue && MobileRoute(item.Contact.Id) != null ? "mobile-no-receipt" :
                        !LanListening ? "no-route" :
                        item.Contact.TailnetName == null && !CandidateRoutes(item.Contact).Any() ? "no-address" :
                        "lan-no-receipt";
                    OrbitDiagnostics.Record("chat","delivery",result);
                }
                deliveryDelays[item.Key] = (Environment.TickCount64 + delay, delay);
            }
            return;
        }

        Change(value => value.Messages.Any(row => row.Id == message.Id && WaitsFor(row, item.Contact.Id))
            ? value with
            {
                Messages = TrimHistory(value.Messages.Select(row => row.Id != message.Id || !WaitsFor(row, item.Contact.Id)
                    ? row : row.GroupId.HasValue ? SettleRecipient(row, item.Contact.Id, receipt == "group-declined")
                    : row with { Delivered = true }))
            }
            : value);
        bool retried = deliveryDelays.TryRemove(item.Key, out _);
        OrbitDiagnostics.Record("chat","delivery",receipt == "group-declined" ? "declined" : retried ? "recovered" : "ack");
    }

    sealed record Delivery(ChatMessage Message, ChatContact Contact)
    {
        internal (string Peer, string Conversation) Key => (Contact.Id, Message.Conversation);
    }
}
