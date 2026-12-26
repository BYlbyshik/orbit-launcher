using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class MobileHost
{
    readonly SemaphoreSlim mediaTransfers = new(2, 2);

    // Only the paired device can resume its own request. Keep the staging handle exclusive
    // and the running hash in memory so reconnecting never rereads a large prefix.
    sealed record FileSubmission(Guid Device, string Conversation, string Name, long Length, string Digest, string? Caption);
    sealed class PhoneUpload(LocalMessenger service, FileSubmission file, string path)
    {
        internal readonly LocalMessenger Service = service;
        internal readonly FileSubmission File = file;
        internal readonly FileStream Stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, useAsync: true);
        internal readonly IncrementalHash Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        internal CancellationTokenSource? Active;
        internal bool Revoked;
        internal Timer? Idle;
        internal long PausedAt;
    }

    readonly Dictionary<Guid, PhoneUpload> uploads = new();
    static readonly TimeSpan UploadLifetime = TimeSpan.FromMinutes(2);

    // All reservation and cleanup transitions run under gate. An active stream is owned by
    // its writer until cancellation completes, even if permission is immediately re-granted.
    void ClearUploads(Guid? device = null)
    {
        foreach (var (id, upload) in uploads.ToArray())
        {
            if (device.HasValue && upload.File.Device != device) continue;
            upload.Revoked = true;
            if (upload.Active is { } writer) _ = writer.CancelAsync();
            else DiscardUpload(id, upload);
        }
    }

    void DiscardUpload(Guid id, PhoneUpload upload)
    {
        uploads.Remove(id);
        upload.Idle?.Dispose();
        upload.Hash.Dispose();
        upload.Stream.Dispose();
        upload.Service.DiscardStagedMedia(upload.Stream.Name, ChatCacheKind.File);
    }

    void PauseUpload(Guid id, PhoneUpload upload)
    {
        upload.Active = null;
        upload.PausedAt = Environment.TickCount64;
        Timer? expiry = null;
        expiry = new Timer(_ =>
        {
            lock (gate)
                if (upload.Idle == expiry && uploads.GetValueOrDefault(id) == upload)
                    DiscardUpload(id, upload);
        }, null, UploadLifetime, Timeout.InfiniteTimeSpan);
        upload.Idle = expiry;
        // Bound abandoned transfers without imposing a size limit on a file.
        var paused = uploads.Where(pair => pair.Value.Idle != null).OrderBy(pair => pair.Value.PausedAt);
        if (paused.Count() > 4)
        {
            var oldest = paused.First();
            DiscardUpload(oldest.Key, oldest.Value);
        }
    }

    string ReserveUpload(LocalMessenger service, Guid id, FileSubmission file, CancellationTokenSource budget,
        out PhoneUpload? upload)
    {
        upload = null;
        var profile = service.Profile;
        if (LocalMessenger.ConflictingSubmission(profile, id, ChatCacheKind.File))
            return "invalid";
        if (!MobileChats.CanSendMedia(service, file.Conversation)) return "unavailable";
        if (profile.Attachments.FirstOrDefault(row => row.Outgoing && row.BatchId == id) is { } sent)
            return sent.CacheKind == ChatCacheKind.File && sent.Conversation == file.Conversation &&
                sent.Name == file.Name && sent.Length == file.Length && sent.Digest == file.Digest &&
                sent.Caption == file.Caption ? "queued" : "invalid";

        if (uploads.TryGetValue(id, out var saved))
        {
            if (saved.Active != null) return "busy";
            if (saved.Service != service || saved.File != file)
            {
                DiscardUpload(id, saved);
                return "invalid";
            }
            if (!LocalMessenger.HasDiskSpace(profile, saved.Stream.Name, file.Length - saved.Stream.Position))
                return "no-space";
            saved.Idle?.Dispose();
            saved.Idle = null;
            upload = saved;
        }
        else
        {
            if (!TakeChatBudget(file.Device)) return "busy";
            string path = service.NewMobileFilePath();
            if (!LocalMessenger.HasDiskSpace(profile, path, file.Length)) return "no-space";
            upload = new PhoneUpload(service, file, path);
            uploads.Add(id, upload);
        }
        upload.Active = budget;
        return "upload";
    }

    async Task ReceiveFile(LocalMessenger service, Guid id, FileSubmission file, Stream connection,
        CancellationTokenSource budget, Func<bool> permitted)
    {
        PhoneUpload? upload = null;
        string state;
        lock (gate)
            state = permitted() ? ReserveUpload(service, id, file, budget, out upload) : "denied";
        if (upload is null)
        {
            await WriteReply(connection, new Reply(state), budget.Token).ConfigureAwait(false);
            return;
        }

        bool waitingForPeer = true;
        try
        {
            long offset = upload.Stream.Position;
            await WriteReply(connection, new Reply("upload", FileOffset: offset), budget.Token).ConfigureAwait(false);
            var buffer = new byte[65536];
            while (upload.Stream.Position < file.Length)
            {
                budget.CancelAfter(TimeSpan.FromSeconds(20));
                int count = (int)Math.Min(buffer.Length, file.Length - upload.Stream.Position);
                int bytes = await connection.ReadAsync(buffer.AsMemory(0, count), budget.Token).ConfigureAwait(false);
                if (bytes == 0) throw new EndOfStreamException();
                waitingForPeer = false;
                await upload.Stream.WriteAsync(buffer.AsMemory(0, bytes), budget.Token).ConfigureAwait(false);
                upload.Hash.AppendData(buffer, 0, bytes);
                waitingForPeer = true;
            }
            waitingForPeer = false;
            upload.Stream.Dispose();
            bool valid = Convert.ToHexString(upload.Hash.GetHashAndReset()) == file.Digest;
            lock (gate)
            {
                budget.Token.ThrowIfCancellationRequested();
                state = !permitted() ? "denied" : valid ? "queued" : "invalid";
                if (state == "queued")
                    service.QueueChatMedia(file.Conversation, upload.Stream.Name, file.Name, file.Length,
                        file.Digest, file.Caption, ChatCacheKind.File, id);
            }
        }
        finally
        {
            lock (gate)
            {
                if (waitingForPeer && !upload.Revoked && upload.Stream.Position > 0 && permitted())
                    PauseUpload(id, upload);
                else DiscardUpload(id, upload);
            }
        }
        await WriteReply(connection, new Reply(state), budget.Token).ConfigureAwait(false);
    }

    async Task HandleChatMedia(Command command, Stream connection, CancellationTokenSource budget)
    {
        if (command.Device == Guid.Empty || !ValidSecret(command.Key))
        {
            await ReplyWith("denied").ConfigureAwait(false);
            return;
        }

        string secretHash = Convert.ToHexString(SHA256.HashData(Convert.FromHexString(command.Key!)));
        bool Permitted() => ChatPermitted(command, secretHash);
        bool granted;
        lock (gate) granted = Permitted();
        if (!granted)
        {
            await ReplyWith("denied").ConfigureAwait(false);
            return;
        }
        bool photo = command.Kind is "chat-photo" or "chat-photo-view" or "chat-photo-accept" or "chat-photo-decline";
        bool file = command.Kind is "chat-file" or "chat-file-view" or "chat-file-accept" or "chat-file-decline";
        ChatCacheKind? requestedKind = photo ? ChatCacheKind.Photo : file ? ChatCacheKind.File : command.Media switch
        {
            "voice" => ChatCacheKind.Voice,
            "audio" => ChatCacheKind.Audio,
            _ => null
        };
        if (command.Conversation is not { Length: > 0 and <= 72 } conversation || requestedKind is not ChatCacheKind kind)
        {
            await ReplyWith("invalid").ConfigureAwait(false);
            return;
        }

        if (!mediaTransfers.Wait(0))
        {
            await ReplyWith("busy").ConfigureAwait(false);
            return;
        }
        string? staged = null;
        LocalMessenger? service = null;
        bool sendingBody = false;
        try
        {
            service = openChat is null ? null : await openChat(this, budget.Token).ConfigureAwait(false);
            if (service is null)
            {
                await ReplyWith("unavailable").ConfigureAwait(false);
                return;
            }

            budget.CancelAfter(TimeSpan.FromSeconds(20));
            if (command.Kind is "chat-photo" or "chat-sound" or "chat-file")
            {
                string? name = kind switch
                {
                    ChatCacheKind.Photo => ChatPhoto.Name,
                    ChatCacheKind.Voice => VoiceClip.FileName,
                    _ => command.FileName
                };
                if (command.RequestId == Guid.Empty || !LocalMessenger.ValidFileName(name) ||
                    !ValidSize(kind, command.Length) ||
                    kind == ChatCacheKind.Audio && ChatAudio.Extension(name!) is null ||
                    command.Text is { Length: > LocalMessenger.MessageLimit })
                {
                    await ReplyWith("invalid").ConfigureAwait(false);
                    return;
                }
                Guid submission = MobileChats.MessageId(command.Device, command.RequestId);
                if (file && command.FileDigest is { } digestText)
                {
                    if (!ValidSecret(digestText))
                    {
                        await ReplyWith("invalid").ConfigureAwait(false);
                        return;
                    }
                    var metadata = new FileSubmission(command.Device, conversation, name!, command.Length,
                        digestText.ToUpperInvariant(), string.IsNullOrWhiteSpace(command.Text) ? null : command.Text.Trim());
                    await ReceiveFile(service, submission, metadata, connection, budget, StillPermitted).ConfigureAwait(false);
                    return;
                }
                string readiness;
                lock (gate)
                    readiness = !Permitted() ? "denied" :
                        LocalMessenger.ConflictingSubmission(service.Profile, submission, kind) ? "invalid" :
                        uploads.ContainsKey(submission) ? (file ? "busy" : "invalid") :
                        !MobileChats.CanSendMedia(service, conversation) ? "unavailable" :
                        TakeChatBudget(command.Device) ? "upload" : "busy";
                long length = command.Length;
                string? path = readiness == "upload" && file ? service.NewMobileFilePath() : null;
                if (path is not null && !LocalMessenger.HasDiskSpace(service.Profile, path, length)) readiness = "no-space";
                await ReplyWith(readiness).ConfigureAwait(false);
                if (readiness != "upload") return;
                string digest;
                if (path is not null)
                {
                    using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                    staged = path;
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    await CopyChatFile(connection, target, length, budget, StillPermitted, hash).ConfigureAwait(false);
                    digest = Convert.ToHexString(hash.GetHashAndReset());
                }
                else
                {
                    var incoming = new byte[checked((int)length)];
                    await connection.ReadExactlyAsync(incoming, budget.Token).ConfigureAwait(false);
                    if (!StillPermitted())
                    {
                        await ReplyWith("denied").ConfigureAwait(false);
                        return;
                    }
                    if (!ValidContent(kind, name!, incoming))
                    {
                        await ReplyWith("invalid").ConfigureAwait(false);
                        return;
                    }
                    var bytes = photo ? ChatPhoto.Normalize(incoming) : incoming;
                    length = bytes.Length;
                    digest = Convert.ToHexString(SHA256.HashData(bytes));
                    staged = await service.StageChatMedia(bytes, name!, kind, budget.Token).ConfigureAwait(false);
                }

                string result;
                lock (gate)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    result = !Permitted() ? "denied" :
                        LocalMessenger.ConflictingSubmission(service.Profile, submission, kind) ? "invalid" :
                        uploads.ContainsKey(submission) ? (file ? "busy" : "invalid") : "queued";
                    if (result == "queued")
                        service.QueueChatMedia(conversation, staged, name!, length, digest, command.Text, kind, submission);
                }
                await ReplyWith(result).ConfigureAwait(false);
                return;
            }

            ChatAttachment? item = null;
            Guid attachmentId = photo ? command.PhotoId : command.MediaId;
            string state;
            lock (gate)
            {
                budget.Token.ThrowIfCancellationRequested();
                if (!Permitted()) state = "denied";
                else if (attachmentId == Guid.Empty ||
                    MobileChats.Attachment(service, conversation, attachmentId, kind) is not { } target) state = "unavailable";
                else if (command.Kind is "chat-photo-view" or "chat-sound-view" or "chat-file-view")
                {
                    if (MobileChats.CanView(target)) item = target;
                    state = item is null ? "unavailable" : photo ? "photo" : file ? "file" : "sound";
                }
                else if (target.Outgoing || target.State != ChatFileState.Offered) state = "unavailable";
                else if (command.Kind is "chat-photo-accept" or "chat-sound-accept" or "chat-file-accept")
                {
                    switch (kind)
                    {
                        case ChatCacheKind.Photo: service.AcceptChatPhoto(target.Id); break;
                        case ChatCacheKind.Voice: service.AcceptVoiceClip(target.Id); break;
                        case ChatCacheKind.Audio: service.AcceptChatAudio(target); break;
                        case ChatCacheKind.File: service.AcceptMobileFile(target); break;
                    }
                    state = "updated";
                }
                else state = service.DeclineFile(target.Id) ? "updated" : "unavailable";
            }
            if (item is null)
            {
                await ReplyWith(state).ConfigureAwait(false);
                return;
            }

            using var source = new FileStream(item.Path!, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            if (!ValidSize(kind, source.Length) || source.Length != item.Length) throw new InvalidDataException();
            if (file)
            {
                if (command.FileOffset < 0 || command.FileOffset > source.Length)
                {
                    await ReplyWith("invalid").ConfigureAwait(false);
                    return;
                }
                if (FileAccessError() is { } failure)
                {
                    await ReplyWith(failure).ConfigureAwait(false);
                    return;
                }

                source.Position = command.FileOffset;
                if (command.StreamFile)
                {
                    sendingBody = true;
                    await WriteReply(connection, new Reply("file-stream", FileLength: item.Length,
                        FileDigest: item.Digest), budget.Token).ConfigureAwait(false);
                    await CopyChatFile(source, connection, source.Length - source.Position, budget,
                        () => FileAccessError() is null, null).ConfigureAwait(false);
                    return;
                }

                const int chunkSize = 64 * 1024;
                int count = (int)Math.Min(chunkSize, source.Length - source.Position);
                var part = new byte[count];
                await source.ReadExactlyAsync(part, budget.Token).ConfigureAwait(false);
                if (FileAccessError() is { } changed)
                {
                    await ReplyWith(changed).ConfigureAwait(false);
                    return;
                }
                sendingBody = true;
                await WriteReply(connection, new Reply("file", Length: count, FileLength: item.Length,
                    FileDigest: item.Digest, FileData: part), budget.Token).ConfigureAwait(false);
                return;
            }

            var content = new byte[(int)source.Length];
            await source.ReadExactlyAsync(content, budget.Token).ConfigureAwait(false);
            if (!ValidContent(kind, item.Name, content) ||
                !Convert.ToHexString(SHA256.HashData(content)).Equals(item.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();

            if (FileAccessError() is { } mediaFailure)
            {
                await ReplyWith(mediaFailure).ConfigureAwait(false);
                return;
            }

            sendingBody = true;
            await ReplyWith(state, content.Length).ConfigureAwait(false);
            for (int offset = 0; offset < content.Length;)
            {
                if (FileAccessError() is not null) return;
                int count = Math.Min(65536, content.Length - offset);
                await connection.WriteAsync(content.AsMemory(offset, count), budget.Token).ConfigureAwait(false);
                offset += count;
            }

            string? FileAccessError()
            {
                lock (gate)
                {
                    if (!Permitted()) return "denied";
                    return MobileChats.Attachment(service, conversation, item.Id, kind) == item ? null : "unavailable";
                }
            }
        }
        catch (OperationCanceledException) when (!sendingBody && !stop.IsCancellationRequested && !StillPermitted())
        {
            // Revocation cancels the resumable upload's read budget. A short,
            // independent write lets the phone discard the stale submission.
            using var reply = CancellationTokenSource.CreateLinkedTokenSource(stop);
            reply.CancelAfter(TimeSpan.FromSeconds(2));
            await WriteReply(connection, new Reply("denied"), reply.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            InvalidDataException or FormatException or NotSupportedException or ArgumentException or
            System.Runtime.InteropServices.ExternalException)
        {
            if (!sendingBody) await ReplyWith(StillPermitted() ? "unavailable" : "denied").ConfigureAwait(false);
        }
        finally
        {
            if (staged is not null) service!.DiscardStagedMedia(staged, kind);
            mediaTransfers.Release();
        }

        bool StillPermitted()
        {
            lock (gate) return Permitted();
        }

        Task ReplyWith(string state, int length = 0) => WriteReply(connection, new Reply(state, Length: length), budget.Token);
    }

    static async Task CopyChatFile(Stream source, Stream destination, long remaining, CancellationTokenSource budget,
        Func<bool> permitted, IncrementalHash? hash)
    {
        var buffer = new byte[65536];
        while (remaining > 0)
        {
            if (!permitted()) throw new UnauthorizedAccessException();
            budget.CancelAfter(TimeSpan.FromSeconds(20));
            int bytes = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), budget.Token)
                .ConfigureAwait(false);
            if (bytes == 0) throw new EndOfStreamException();
            hash?.AppendData(buffer, 0, bytes);
            await destination.WriteAsync(buffer.AsMemory(0, bytes), budget.Token).ConfigureAwait(false);
            remaining -= bytes;
        }
    }

    static bool ValidSize(ChatCacheKind kind, long length) => kind switch
    {
        ChatCacheKind.Photo => ChatPhoto.ValidSize(length),
        ChatCacheKind.Voice => VoiceClip.ValidSize(length),
        ChatCacheKind.Audio => ChatAudio.ValidSize(length),
        _ => length >= 0
    };

    static bool ValidContent(ChatCacheKind kind, string name, byte[] bytes) => kind switch
    {
        ChatCacheKind.Photo => true,
        ChatCacheKind.Voice => VoiceClip.ValidHeader(bytes, bytes.Length),
        _ => ChatAudio.ValidHeader(name, bytes, bytes.Length)
    };

    bool TakeChatBudget(Guid device)
    {
        if (!chatBudgets.TryGetValue(device, out var budget))
            chatBudgets.Add(device, budget = new ChatRequestBudget(12, 10000));
        return budget.TryTake();
    }
}
