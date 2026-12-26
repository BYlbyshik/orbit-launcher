using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalMessenger
{
    const int RemovedHistoryLimit = 4096;
    int removedFileCursor;

    // A mobile request belongs to exactly one kind of outgoing message. Incoming IDs
    // are chosen by peers and must never block a local submission.
    internal static bool ConflictingSubmission(ChatProfile profile, Guid id, ChatCacheKind? kind) =>
        profile.DeletedSubmissions.Contains(id) ||
        (kind.HasValue && profile.Messages.Any(row => row.Outgoing && row.Id == id)) ||
        profile.Attachments.Any(row => row.Outgoing && row.BatchId == id && (!kind.HasValue || row.CacheKind != kind));

    static ChatProfile RememberTrimmedSubmissions(ChatProfile before, ChatProfile next)
    {
        // Explicit deletions already record their IDs. Keep automatic eviction and
        // its retry protection in the same profile write, including on delivery.
        if (next.HistoryRevision != before.HistoryRevision) return next;
        bool messages = before.Messages.Length >= HistoryLimit && !ReferenceEquals(before.Messages, next.Messages);
        bool files = before.Attachments.Length > FileHistoryLimit - PendingFileLimit &&
            !ReferenceEquals(before.Attachments, next.Attachments);
        if (!messages && !files) return next;

        var removed = new HashSet<Guid>();
        if (messages)
        {
            foreach (var row in before.Messages)
                if (row.Outgoing) removed.Add(row.Id);
            foreach (var row in next.Messages)
                if (row.Outgoing) removed.Remove(row.Id);
        }
        if (files)
        {
            // A group upload is still replayable while any recipient's copy remains.
            foreach (var row in before.Attachments)
                if (row.Outgoing && row.CachedMedia && row.BatchId is Guid id) removed.Add(id);
            foreach (var row in next.Attachments)
                if (row.Outgoing && row.BatchId is Guid id) removed.Remove(id);
        }
        return removed.Count == 0 ? next : next with
        {
            DeletedSubmissions = RememberRemoval(next.DeletedSubmissions, removed, RemovedHistoryLimit)
        };
    }

    internal void DeleteMessage(ChatMessage message)
    {
        Change(profile =>
        {
            bool Matches(ChatMessage row) => row.Id == message.Id && row.Peer == message.Peer &&
                row.GroupId == message.GroupId && row.Outgoing == message.Outgoing;
            if (!profile.Messages.Any(Matches)) return profile;
            return profile with
            {
                Messages = profile.Messages.Where(row => !Matches(row)).ToArray(),
                Receipts = message.Outgoing ? profile.Receipts : RememberRemoval(profile.Receipts,
                    new[] { new ChatReceipt(message.Id, message.Peer, message.GroupId) }, RemovedHistoryLimit),
                DeletedSubmissions = message.Outgoing ? RememberRemoval(profile.DeletedSubmissions,
                    new[] { message.Id }, RemovedHistoryLimit) : profile.DeletedSubmissions,
                HistoryRevision = profile.HistoryRevision + 1
            };
        });
    }

    internal void DeleteAttachment(ChatAttachment attachment)
    {
        ChatAttachment[] removed = Array.Empty<ChatAttachment>();
        Change(profile =>
        {
            bool Matches(ChatAttachment row) => row.Conversation == attachment.Conversation &&
                row.Outgoing == attachment.Outgoing && (attachment.Outgoing && attachment.BatchId is Guid batch
                    ? row.BatchId == batch : row.Id == attachment.Id && row.Peer == attachment.Peer);
            removed = profile.Attachments.Where(Matches).ToArray();
            if (removed.Length == 0) return profile;
            var incoming = removed.Where(row => !row.Outgoing).Select(FileReceipt);
            var outgoing = removed.Where(row => row.Outgoing && (row.Pending || row.NotifyCancel)).Select(FileReceipt);
            var submissions = removed.Where(row => row.Outgoing && row.CachedMedia && row.BatchId.HasValue)
                .Select(row => row.BatchId!.Value);
            return profile with
            {
                Attachments = profile.Attachments.Where(row => !Matches(row)).ToArray(),
                RemovedFileReceipts = RememberRemoval(profile.RemovedFileReceipts, incoming, RemovedHistoryLimit),
                RemovedFileCancellations = RememberRemoval(profile.RemovedFileCancellations, outgoing, 256),
                DeletedSubmissions = RememberRemoval(profile.DeletedSubmissions, submissions, RemovedHistoryLimit),
                HistoryRevision = profile.HistoryRevision + 1
            };
        });

        foreach (var item in removed)
        {
            if (item.Pending || item.NotifyCancel) StopCancelledTransfer(item);
            else if (item.Outgoing) ReleaseClipboardImage(item.Path);
        }
        if (removed.Length != 0)
        {
            RemoveRetiredMediaFiles(removed, Profile.Attachments);
            WakeFiles();
        }
    }

    static ChatReceipt FileReceipt(ChatAttachment item) => new(item.Id, item.Peer, item.GroupId);

    static T[] RememberRemoval<T>(T[] existing, IEnumerable<T> added, int limit) =>
        existing.Concat(added).Reverse().Distinct().Take(limit).Reverse().ToArray();

    IEnumerable<Task> SendRemovedFileCancellations(ChatReceipt[] pending)
    {
        if (pending.Length == 0) return Array.Empty<Task>();
        int start = removedFileCursor % pending.Length;
        int count = Math.Min(3, pending.Length);
        removedFileCursor = (start + count) % pending.Length;
        return Enumerable.Range(0, count).Select(i => SendRemovedFileCancellation(pending[(start + i) % pending.Length]));
    }

    async Task SendRemovedFileCancellation(ChatReceipt receipt)
    {
        if (Contact(receipt.Peer) is { } contact)
        {
            var frame = new Frame(1, "file-cancel", Guid.NewGuid(), GroupId: receipt.GroupId, File: new FilePacket(receipt.Id));
            if (await ExchangeReply(contact, frame, CancellationToken.None).ConfigureAwait(false) is null) return;
        }
        Change(profile => !profile.RemovedFileCancellations.Contains(receipt) ? profile : profile with
        {
            RemovedFileCancellations = profile.RemovedFileCancellations.Where(row => row != receipt).ToArray()
        });
    }
}
