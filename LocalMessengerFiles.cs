using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

enum ChatFileState { Offered, Accepted, Complete, Declined, Cancelled, Failed }

sealed record ChatAttachment(Guid Id, string Peer, string Name, long Length, string Digest, DateTimeOffset Stamp, bool Outgoing,
    ChatFileState State = ChatFileState.Offered, string? Path = null, long SourceWriteTime = 0, bool NotifyCancel = false)
{
    internal bool Pending => State is ChatFileState.Offered or ChatFileState.Accepted;
}

sealed partial class LocalMessenger
{
    internal const long MaxAttachmentSize = 1024L * 1024 * 1024;
    const int FileHistoryLimit = 96;
    const int PendingFileLimit = 12;
    const int TransferTimeout = 15000;
    readonly Timer fileTimer;
    readonly SemaphoreSlim filePump = new(1, 1);
    readonly SemaphoreSlim inboundFiles = new(2, 2);
    readonly SemaphoreSlim outboundFiles = new(2, 2);
    readonly ConcurrentDictionary<Guid, CancellationTokenSource> receivingFiles = new();
    readonly ConcurrentDictionary<Guid, CancellationTokenSource> sendingFiles = new();
    readonly ConcurrentDictionary<Guid, long> fileProgress = new();

    sealed record FilePacket(Guid Id, string? Name = null, long Length = 0, string? Digest = null,
        ChatFileState State = ChatFileState.Offered, long Offset = 0);

    internal event Action? TransferProgressChanged;

    internal long FileProgress(Guid id) => fileProgress.GetValueOrDefault(id);

    internal async Task OfferFile(string peer, string file, CancellationToken token)
    {
        if (Contact(peer) is null) throw new InvalidOperationException("Этот контакт недоступен.");
        var info = new FileInfo(file);
        if (!ValidFileName(info.Name)) throw new InvalidDataException("Выберите файл с допустимым именем.");
        long length;
        string digest;
        long sourceWriteTime = info.LastWriteTimeUtc.Ticks;
        using (var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
        {
            length = stream.Length;
            if (length > MaxAttachmentSize) throw new InvalidDataException("Можно отправить файл размером до 1 ГБ.");
            digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        }
        token.ThrowIfCancellationRequested();
        Change(profile =>
        {
            if (IsBlocked(profile, peer) || profile.Contacts.All(contact => contact.Id != peer))
                throw new InvalidOperationException("Этот контакт недоступен.");
            if (!HasFileSpace(profile, peer)) throw new InvalidOperationException("Слишком много незавершённых передач.");
            return AddAttachment(profile, new ChatAttachment(Guid.NewGuid(), peer, info.Name, length, digest,
                DateTimeOffset.UtcNow, true, Path: info.FullName, SourceWriteTime: sourceWriteTime));
        });
        WakeFiles();
    }

    internal void AcceptFile(Guid id, string destination)
    {
        string path = Path.GetFullPath(destination);
        string? staged = null;
        try
        {
            Change(profile =>
            {
                var item = profile.Attachments.FirstOrDefault(row => row.Id == id && !row.Outgoing && row.State == ChatFileState.Offered);
                if (item is null || IsBlocked(profile, item.Peer)) throw new InvalidOperationException("Предложение уже недоступно.");
                if (File.Exists(path) || profile.Attachments.Any(row => !row.Outgoing && row.Pending &&
                    string.Equals(row.Path, path, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("Этот файл уже существует. Выберите другое имя.");

                var accepted = item with { Path = path, State = ChatFileState.Accepted };
                using (File.Open(PartPath(accepted), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                staged = PartPath(accepted);
                return ReplaceAttachment(profile, accepted);
            });
        }
        catch
        {
            if (staged is not null) DeletePart(staged);
            throw;
        }
    }

    internal void CancelFile(Guid id)
    {
        ChatAttachment? cancelled = null;
        Change(profile =>
        {
            var item = profile.Attachments.FirstOrDefault(row => row.Id == id && row.Pending);
            if (item is null) return profile;
            cancelled = item;
            return ReplaceAttachment(profile, item with
            {
                State = !item.Outgoing && item.State == ChatFileState.Offered ? ChatFileState.Declined : ChatFileState.Cancelled,
                NotifyCancel = item.Outgoing && !IsBlocked(profile, item.Peer) &&
                    profile.Contacts.Any(contact => contact.Id == item.Peer)
            });
        });
        if (cancelled is not null)
        {
            fileProgress.TryRemove(id, out _);
            var active = cancelled.Outgoing ? sendingFiles : receivingFiles;
            if (active.TryGetValue(id, out var transfer))
            {
                try { transfer.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
        if (cancelled is { Outgoing: false, Path: not null } item) DeletePart(PartPath(item));
        WakeFiles();
    }

    void CancelPeerFiles(string peer)
    {
        foreach (var item in Profile.Attachments.Where(row => row.Peer == peer && row.Pending).ToArray())
            CancelFile(item.Id);
        Change(profile => profile.Attachments.Any(row => row.Peer == peer && row.NotifyCancel)
            ? profile with
            {
                Attachments = profile.Attachments.Select(row => row.Peer == peer && row.NotifyCancel
                    ? row with { NotifyCancel = false } : row).ToArray()
            }
            : profile);
    }

    static bool HasFileSpace(ChatProfile profile, string peer) =>
        profile.Attachments.Count(row => row.Pending || row.NotifyCancel) < PendingFileLimit &&
        profile.Attachments.Count(row => (row.Pending || row.NotifyCancel) && row.Peer == peer) < 3;

    static ChatProfile AddAttachment(ChatProfile profile, ChatAttachment item) =>
        profile with
        {
            Attachments = profile.Attachments.Where(row => row.Pending || row.NotifyCancel)
                .Concat(profile.Attachments.Where(row => !row.Pending && !row.NotifyCancel).TakeLast(FileHistoryLimit - PendingFileLimit))
                .Append(item).OrderBy(row => row.Stamp).ToArray()
        };

    static ChatProfile ReplaceAttachment(ChatProfile profile, ChatAttachment item) =>
        profile with { Attachments = profile.Attachments.Select(row => row.Id == item.Id ? item : row).ToArray() };

    ChatAttachment? FindAttachment(Guid id, string peer, bool outgoing) => Profile.Attachments.FirstOrDefault(row =>
        row.Id == id && row.Peer == peer && row.Outgoing == outgoing);

    static bool ValidFileName(string? name) =>
        name is { Length: > 0 and <= 180 } && name is not ("." or "..") &&
        !name.EndsWith(' ') && !name.EndsWith('.') && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    static string PartPath(ChatAttachment attachment) => attachment.Path! + "." + attachment.Id.ToString("N") + ".orbit-part";

    static void DeletePart(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static Frame FileResult(Frame request, ChatFileState state, long offset = 0) =>
        new(1, "file-result", request.Id, File: new FilePacket(request.File!.Id, State: state, Offset: offset));

    Frame? ReceiveFileControl(string peer, Frame request)
    {
        if (request.File is not { Id: var id } packet || id == Guid.Empty || request.GroupId.HasValue || IsBlocked(peer)) return null;
        if (request.Kind == "file-cancel")
        {
            if (FindAttachment(id, peer, outgoing: false) is { } known && known.Pending) CancelFile(known.Id);
            return FileResult(request, FindAttachment(id, peer, outgoing: false)?.State ?? ChatFileState.Cancelled);
        }
        if (!ValidFileName(packet.Name) || packet.Length is < 0 or > MaxAttachmentSize ||
            packet.Digest is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit)) return null;
        var state = ChatFileState.Declined;
        Change(profile =>
        {
            if (IsBlocked(profile, peer) || profile.Contacts.All(contact => contact.Id != peer)) return profile;
            if (profile.Attachments.FirstOrDefault(row => row.Id == id) is { } known)
            {
                if (!known.Outgoing && known.Peer == peer && known.Name == packet.Name && known.Length == packet.Length &&
                    known.Digest.Equals(digest, StringComparison.OrdinalIgnoreCase)) state = known.State;
                return profile;
            }
            if (!HasFileSpace(profile, peer) || !LimitsFor(peer).FileOffers.TryTake()) return profile;
            state = ChatFileState.Offered;
            return AddAttachment(profile, new ChatAttachment(id, peer, packet.Name!, packet.Length, digest.ToUpperInvariant(),
                DateTimeOffset.UtcNow, false));
        });
        return FileResult(request, state);
    }

    bool NeedsFileControl(ChatAttachment file) =>
        file.Outgoing && (file.NotifyCancel || file.Pending && !sendingFiles.ContainsKey(file.Id));

    void WakeFiles(int delay = 0)
    {
        if (!Listening || !Profile.Attachments.Any(NeedsFileControl)) return;
        try { fileTimer.Change(delay, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    async Task RunFileQueue()
    {
        if (!Listening || !filePump.Wait(0)) return;
        try
        {
            var queued = Profile.Attachments.Where(NeedsFileControl).ToArray();
            await Task.WhenAll(queued.Select(UpdateOfferedFile)).ConfigureAwait(false);
        }
        catch (Exception ex) when (NetworkError(ex)) { }
        finally
        {
            filePump.Release();
            WakeFiles(3000);
        }
    }

    async Task UpdateOfferedFile(ChatAttachment item)
    {
        if (Contact(item.Peer) is not { } contact) return;
        var frame = item.NotifyCancel
            ? new Frame(1, "file-cancel", Guid.NewGuid(), File: new FilePacket(item.Id))
            : new Frame(1, "file-offer", Guid.NewGuid(), File: new FilePacket(item.Id, item.Name, item.Length, item.Digest));
        var reply = await ExchangeReply(contact, frame, CancellationToken.None).ConfigureAwait(false);
        if (reply?.File is not { } remote) return;
        if (item.NotifyCancel)
        {
            Change(profile => profile.Attachments.FirstOrDefault(row => row.Id == item.Id && row.NotifyCancel) is { } current
                ? ReplaceAttachment(profile, current with { NotifyCancel = false,
                    State = remote.State == ChatFileState.Complete ? remote.State : current.State }) : profile);
            return;
        }
        bool active = UpdateFileState(item, remote.State);
        if (active && remote.State == ChatFileState.Accepted) StartFileUpload(contact, item);
    }

    void StartFileUpload(ChatContact peer, ChatAttachment item)
    {
        if (!outboundFiles.Wait(0)) return;
        var stop = new CancellationTokenSource();
        if (sendingFiles.TryAdd(item.Id, stop))
        {
            _ = RunFileUpload(peer, item, stop);
            return;
        }
        stop.Dispose();
        outboundFiles.Release();
    }

    async Task RunFileUpload(ChatContact peer, ChatAttachment item, CancellationTokenSource stop)
    {
        try { await UploadFile(peer, item, stop.Token).ConfigureAwait(false); }
        finally
        {
            if (FindAttachment(item.Id, peer.Id, true) is not { State: ChatFileState.Accepted })
                fileProgress.TryRemove(item.Id, out _);
            sendingFiles.TryRemove(item.Id, out _);
            stop.Dispose();
            outboundFiles.Release();
            WakeFiles(3000);
        }
    }

    bool UpdateFileState(ChatAttachment item, ChatFileState state, bool notifyCancel = false)
    {
        bool updated = false;
        Change(profile =>
        {
            var current = profile.Attachments.FirstOrDefault(row => row.Id == item.Id && row.Peer == item.Peer &&
                row.Outgoing == item.Outgoing && row.Pending);
            if (current is null || IsBlocked(profile, item.Peer)) return profile;
            updated = true;
            return current.State == state ? profile : ReplaceAttachment(profile, current with { State = state, NotifyCancel = notifyCancel });
        });
        if (updated && state is not (ChatFileState.Offered or ChatFileState.Accepted)) fileProgress.TryRemove(item.Id, out _);
        return updated;
    }

    async Task UploadFile(ChatContact peer, ChatAttachment item, CancellationToken token)
    {
        using var budget = NetworkBudget(token, 4000);
        if (budget is null) return;
        try
        {
            if (FindAttachment(item.Id, item.Peer, true) is not { State: ChatFileState.Accepted }) return;
            var info = new FileInfo(item.Path!);
            if (!info.Exists || info.Length != item.Length || info.LastWriteTimeUtc.Ticks != item.SourceWriteTime)
            {
                UpdateFileState(item, ChatFileState.Failed, notifyCancel: true);
                return;
            }
            using var source = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
            using var link = await Fastest(peer, budget.Token).ConfigureAwait(false);
            if (link is null) return;
            budget.CancelAfter(TransferTimeout);
            var request = new Frame(1, "file-upload", Guid.NewGuid(), File: new FilePacket(item.Id));
            await Write(link.Stream, WithRouteHints(request, link.LocalListenPort), budget.Token).ConfigureAwait(false);
            var start = await Read(link.Stream, budget.Token).ConfigureAwait(false);
            if (!FileReplyMatches(request, start)) return;
            if (start.File!.State != ChatFileState.Accepted)
            {
                UpdateFileState(item, start.File.State);
                return;
            }
            if (start.File.Offset < 0 || start.File.Offset > item.Length) return;
            source.Position = start.File.Offset;
            await CopyAttachment(source, link.Stream, item, source.Position, budget).ConfigureAwait(false);
            var completion = await Read(link.Stream, budget.Token).ConfigureAwait(false);
            if (FileReplyMatches(request, completion)) UpdateFileState(item, completion.File!.State);
        }
        catch (Exception ex) when (NetworkError(ex) || ex is System.Text.Json.JsonException) { }
    }

    async Task ReceiveUpload(string peer, Frame request, SslStream stream, CancellationTokenSource budget)
    {
        if (request.File is not { } packet || packet.Id == Guid.Empty || request.GroupId.HasValue) return;
        var incoming = FindAttachment(packet.Id, peer, outgoing: false);
        if (incoming is not { State: ChatFileState.Accepted, Path: not null } || IsBlocked(peer))
        {
            await Write(stream, FileResult(request, incoming?.State ?? ChatFileState.Declined), budget.Token).ConfigureAwait(false);
            return;
        }
        if (!receivingFiles.TryAdd(incoming.Id, budget)) return;
        string part = PartPath(incoming);
        try
        {
            if (FindAttachment(incoming.Id, peer, false) != incoming || IsBlocked(peer)) return;
            budget.CancelAfter(TransferTimeout);
            if (!File.Exists(part))
            {
                var recovered = File.Exists(incoming.Path) &&
                    await MatchesDigest(incoming.Path, incoming, budget.Token).ConfigureAwait(false)
                    ? ChatFileState.Complete : ChatFileState.Failed;
                if (UpdateFileState(incoming, recovered))
                    await Write(stream, FileResult(request, recovered), budget.Token).ConfigureAwait(false);
                return;
            }

            using (var target = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.Read, 131072, useAsync: true))
            {
                long offset = target.Length;
                if (offset > incoming.Length)
                {
                    if (UpdateFileState(incoming, ChatFileState.Failed))
                        await Write(stream, FileResult(request, ChatFileState.Failed), budget.Token).ConfigureAwait(false);
                    return;
                }
                target.Position = offset;
                await Write(stream, FileResult(request, ChatFileState.Accepted, offset), budget.Token).ConfigureAwait(false);
                await CopyAttachment(stream, target, incoming, offset, budget).ConfigureAwait(false);
                await target.FlushAsync(budget.Token).ConfigureAwait(false);
            }
            budget.CancelAfter(TimeSpan.FromMinutes(2));
            if (!await MatchesDigest(part, incoming, budget.Token).ConfigureAwait(false))
            {
                UpdateFileState(incoming, ChatFileState.Failed);
                DeletePart(part);
                await Write(stream, FileResult(request, ChatFileState.Failed), budget.Token).ConfigureAwait(false);
                return;
            }
            var result = ChatFileState.Complete;
            Change(profile =>
            {
                if (IsBlocked(profile, peer) || !profile.Attachments.Contains(incoming)) throw new OperationCanceledException();
                try { File.Move(part, incoming.Path); }
                catch (IOException) when (File.Exists(incoming.Path)) { result = ChatFileState.Failed; }
                return ReplaceAttachment(profile, incoming with { State = result });
            });
            await Write(stream, FileResult(request, result), budget.Token).ConfigureAwait(false);
        }
        finally
        {
            if (FindAttachment(incoming.Id, peer, false) is not { State: ChatFileState.Accepted })
            {
                DeletePart(part);
                fileProgress.TryRemove(incoming.Id, out _);
            }
            receivingFiles.TryRemove(incoming.Id, out _);
        }
    }

    async Task CopyAttachment(Stream input, Stream output, ChatAttachment item, long offset, CancellationTokenSource budget)
    {
        var buffer = new byte[131072];
        long nextUpdate = 0;
        while (offset < item.Length)
        {
            if (IsBlocked(item.Peer) || FindAttachment(item.Id, item.Peer, item.Outgoing) is not { State: ChatFileState.Accepted })
                throw new OperationCanceledException();
            budget.CancelAfter(TransferTimeout);
            int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, item.Length - offset)),
                budget.Token).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException();
            await output.WriteAsync(buffer.AsMemory(0, read), budget.Token).ConfigureAwait(false);
            offset += read;
            fileProgress[item.Id] = offset;
            long now = Environment.TickCount64;
            if (now >= nextUpdate)
            {
                nextUpdate = now + 250;
                TransferProgressChanged?.Invoke();
            }
        }
    }

    static async Task<bool> MatchesDigest(string path, ChatAttachment item, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
        return stream.Length == item.Length &&
            Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)).Equals(item.Digest, StringComparison.OrdinalIgnoreCase);
    }

    static bool FileReplyMatches(Frame request, Frame reply) => reply.Version == 1 && reply.Kind == "file-result" &&
        reply.Id == request.Id && reply.File is { } result && result.Id == request.File?.Id && Enum.IsDefined(result.State);
}
