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
enum ChatCacheKind { Photo, Voice, Audio, File }

sealed record ChatAttachment(Guid Id, string Peer, string Name, long Length, string Digest, DateTimeOffset Stamp, bool Outgoing,
    ChatFileState State = ChatFileState.Offered, string? Path = null, long SourceWriteTime = 0, bool NotifyCancel = false)
{
    public Guid? GroupId { get; init; }
    public Guid? BatchId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Caption { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Voice { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Photo { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool InlineAudio { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool InlineFile { get; init; }
    internal ChatCacheKind? CacheKind => Voice ? ChatCacheKind.Voice : Photo ? ChatCacheKind.Photo :
        InlineAudio ? ChatCacheKind.Audio : InlineFile ? ChatCacheKind.File : null;
    internal bool CachedMedia => CacheKind.HasValue;
    internal bool IsAudio => !Voice && !Photo && !InlineFile && ChatAudio.Extension(Name) is not null;
    internal string Conversation => GroupId is Guid group ? "group:" + group.ToString("N") : Peer;
    internal bool Pending => State is ChatFileState.Offered or ChatFileState.Accepted;
}

sealed partial class LocalMessenger
{
    internal const int MaxClipboardImageSize = 16 * 1024 * 1024;
    string ClipboardAttachmentFolder => Path.Combine(Path.GetDirectoryName(profilePath)!, "clipboard-attachments");
    string VoiceAttachmentFolder => Path.Combine(Path.GetDirectoryName(profilePath)!, "voice-attachments");
    string PhotoAttachmentFolder => Path.Combine(Path.GetDirectoryName(profilePath)!, "photo-attachments");
    string AudioAttachmentFolder => Path.Combine(Path.GetDirectoryName(profilePath)!, "audio-attachments");
    string FileAttachmentFolder => Path.Combine(Path.GetDirectoryName(profilePath)!, "file-attachments");
    const int FileHistoryLimit = 96;
    const int PendingFileLimit = 12;
    const int PendingFilesPerPeer = 3;
    const int TransferTimeout = 15000;
    readonly Timer fileTimer;
    readonly SemaphoreSlim filePump = new(1, 1);
    readonly SemaphoreSlim inboundFiles = new(2, 2);
    readonly SemaphoreSlim outboundFiles = new(2, 2);
    readonly ConcurrentDictionary<Guid, CancellationTokenSource> receivingFiles = new();
    readonly ConcurrentDictionary<Guid, CancellationTokenSource> sendingFiles = new();
    internal bool Transferring => !sendingFiles.IsEmpty || !receivingFiles.IsEmpty;
    readonly ConcurrentDictionary<Guid, long> fileProgress = new();
    // Guarded by profileLock. A receipt is only useful for this pending ID and network session.
    readonly Dictionary<Guid, CancellationTokenSource> confirmedOffers = new();

    sealed record FilePacket(Guid Id, string? Name = null, long Length = 0, string? Digest = null,
        ChatFileState State = ChatFileState.Offered, long Offset = 0,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool Voice = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool Photo = false);

    internal event Action? TransferProgressChanged;

    internal long FileProgress(Guid id) => fileProgress.GetValueOrDefault(id);

    internal async Task OfferFile(string conversation, string file, CancellationToken token, string? caption = null,
        string? displayName = null, bool voice = false)
    {
        ResolveFileRecipients(Profile, conversation);
        var info = new FileInfo(file);
        string name = displayName ?? info.Name;
        if (!ValidFileName(name)) throw new InvalidDataException("Выберите файл с допустимым именем.");
        caption = caption?.Trim();
        if (caption is { Length: > MessageLimit }) throw new InvalidDataException("Подпись слишком длинная.");
        if (caption is "") caption = null;
        long length;
        string digest;
        long sourceWriteTime = info.LastWriteTimeUtc.Ticks;
        using (var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
        {
            length = stream.Length;
            digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        }
        token.ThrowIfCancellationRequested();
        QueueAttachment(conversation, info.FullName, name, length, digest, sourceWriteTime, caption,
            voice ? ChatCacheKind.Voice : null);
    }

    bool QueueAttachment(string conversation, string path, string name, long length, string digest,
        long sourceWriteTime, string? caption, ChatCacheKind? cache = null, Guid? submission = null)
    {
        bool queued = false;
        Change(profile =>
        {
            if (submission is Guid request && ConflictingSubmission(profile, request, cache))
                throw new InvalidOperationException("Вложение уже удалено или запрос занят другим сообщением.");
            if (submission.HasValue && profile.Attachments.FirstOrDefault(row => row.Outgoing &&
                row.BatchId == submission) is { } known)
            {
                if (known.Conversation != conversation || known.Caption != caption || known.Digest != digest ||
                    known.Name != name || known.CacheKind != cache)
                    throw new InvalidOperationException("Этот запрос уже использован для другого вложения.");
                return profile;
            }
            var (group, recipients) = ResolveFileRecipients(profile, conversation);
            if (!CanQueueOffers(profile, recipients))
                throw new InvalidOperationException("Слишком много незавершённых передач.");
            var stamp = DateTimeOffset.UtcNow;
            Guid? batch = submission ?? (group.HasValue ? Guid.NewGuid() : null);
            var offers = recipients.Select(peer => new ChatAttachment(Guid.NewGuid(), peer, name, length, digest,
                stamp, true, Path: path, SourceWriteTime: sourceWriteTime)
                {
                    GroupId = group, BatchId = batch, Caption = caption,
                    Voice = cache == ChatCacheKind.Voice, Photo = cache == ChatCacheKind.Photo,
                    InlineAudio = cache == ChatCacheKind.Audio, InlineFile = cache == ChatCacheKind.File
                });
            queued = true;
            return AppendAttachments(profile, offers);
        });
        if (queued) OrbitDiagnostics.Record("transfer","offer","queued");
        WakeFiles();
        return queued;
    }

    // A large draft can be sent from several conversations at once. Serialize only
    // image decoding, leaving the chat, file transfers and calls free to proceed.
    static readonly SemaphoreSlim PhotoPreparation = new(1, 1);

    internal async Task OfferChatPhoto(string conversation, byte[] image, string caption, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ResolveFileRecipients(Profile, conversation);
        if (image.Length is 0 or > MaxClipboardImageSize)
            throw new InvalidDataException("Выберите изображение до 16 МБ или отправьте оригинал файлом.");

        byte[] jpeg;
        await PhotoPreparation.WaitAsync(token).ConfigureAwait(false);
        try { jpeg = await Task.Run(() => ChatPhoto.NormalizeDraft(image, token), token).ConfigureAwait(false); }
        finally { PhotoPreparation.Release(); }

        string path = await StageChatMedia(jpeg, ChatPhoto.Name, ChatCacheKind.Photo, token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            QueueChatMedia(conversation, path, ChatPhoto.Name, jpeg.Length, Convert.ToHexString(SHA256.HashData(jpeg)),
                caption, ChatCacheKind.Photo, Guid.NewGuid());
        }
        finally { DiscardStagedMedia(path, ChatCacheKind.Photo); }
    }

    internal async Task OfferClipboardImage(string conversation, byte[] png, CancellationToken token, string? caption)
    {
        if (png.Length is 0 or > MaxClipboardImageSize) throw new InvalidDataException("Изображение превышает 16 МБ.");
        ResolveFileRecipients(Profile, conversation);
        var directory = Directory.CreateDirectory(ClipboardAttachmentFolder);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Папка вложений недоступна.");

        string path = Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + ".png");
        try
        {
            await File.WriteAllBytesAsync(path, png, token).ConfigureAwait(false);
            await OfferFile(conversation, path, token, caption, "Изображение.png").ConfigureAwait(false);
        }
        catch
        {
            ReleaseClipboardImage(path);
            throw;
        }
    }

    internal async Task OfferVoiceClip(string conversation, VoiceClip clip, CancellationToken token, string? caption)
    {
        if (!VoiceClip.ValidHeader(clip.Wav, clip.Wav.Length)) throw new InvalidDataException("Голосовая запись повреждена.");
        ResolveFileRecipients(Profile, conversation);
        string path = await StageChatMedia(clip.Wav, VoiceClip.FileName, ChatCacheKind.Voice, token).ConfigureAwait(false);
        try { await OfferFile(conversation, path, token, caption, VoiceClip.FileName, voice: true).ConfigureAwait(false); }
        finally { DiscardStagedMedia(path, ChatCacheKind.Voice); }
    }

    internal async Task<string> StageChatMedia(byte[] bytes, string name, ChatCacheKind kind, CancellationToken token)
    {
        string path = CachedMediaPath(Guid.NewGuid(), kind, name);
        bool created = false;
        try
        {
            using var source = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            created = true;
            await source.WriteAsync(bytes, token).ConfigureAwait(false);
            return path;
        }
        catch
        {
            if (created) DiscardStagedMedia(path, kind);
            throw;
        }
    }

    internal static bool HasDiskSpace(ChatProfile profile, string path, long length)
    {
        string? root = Path.GetPathRoot(path);
        if (root is null) return true;
        long available;
        try { available = new DriveInfo(root).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Some network paths and removable volumes report capacity only when written to.
            return true;
        }

        foreach (var row in profile.Attachments.Where(row => !row.Outgoing && row.State == ChatFileState.Accepted &&
                     row.Path is not null && string.Equals(Path.GetPathRoot(row.Path), root, StringComparison.OrdinalIgnoreCase)))
        {
            long remaining;
            try
            {
                var partial = new FileInfo(PartPath(row));
                remaining = partial.Exists ? Math.Max(0, row.Length - partial.Length) :
                    File.Exists(row.Path) ? 0 : row.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { remaining = row.Length; }
            if (remaining > available - length) return false;
            available -= remaining;
        }
        return length <= available;
    }

    internal string NewMobileFilePath() => CachedMediaPath(Guid.NewGuid(), ChatCacheKind.File, "");

    internal void QueueChatMedia(string conversation, string staged, string name, long length, string digest,
        string? caption, ChatCacheKind kind, Guid submission)
    {
        caption = string.IsNullOrWhiteSpace(caption) ? null : caption.Trim();
        if (caption is { Length: > MessageLimit }) throw new InvalidDataException("Подпись слишком длинная.");
        QueueAttachment(conversation, staged, name, length, digest,
            File.GetLastWriteTimeUtc(staged).Ticks, caption, kind, submission);
    }

    internal void DiscardStagedMedia(string path, ChatCacheKind kind)
    {
        if (!Profile.Attachments.Any(item => item.CacheKind == kind && item.Path == path)) DeleteCachedMediaFile(path, kind);
    }

    string MediaFolder(ChatCacheKind kind) => kind switch
    {
        ChatCacheKind.Voice => VoiceAttachmentFolder,
        ChatCacheKind.Audio => AudioAttachmentFolder,
        ChatCacheKind.File => FileAttachmentFolder,
        _ => PhotoAttachmentFolder
    };

    static string? MediaExtension(ChatCacheKind kind, string name) => kind switch
    {
        ChatCacheKind.Voice => ".wav",
        ChatCacheKind.Audio => ChatAudio.Extension(name),
        ChatCacheKind.File => ".blob",
        _ => ".jpg"
    };

    string CachedMediaPath(Guid id, ChatCacheKind kind, string name)
    {
        string extension = MediaExtension(kind, name) ?? throw new InvalidDataException("Формат файла недоступен.");
        var directory = Directory.CreateDirectory(MediaFolder(kind));
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Папка вложений недоступна.");
        return Path.Combine(directory.FullName, id.ToString("N") + extension);
    }

    void RemoveRetiredMediaFiles(ChatAttachment[] previous, ChatAttachment[] current)
    {
        var kept = current.Where(row => row.CachedMedia && row.Path is not null).Select(row => row.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in previous.Where(row => row.CachedMedia && row.Path is not null).DistinctBy(row => row.Path))
            if (!kept.Contains(item.Path)) DeleteCachedMediaFile(item.Path!, item.CacheKind!.Value);
    }

    void RemoveOrphanedMediaFiles(ChatCacheKind kind)
    {
        try
        {
            var directory = new DirectoryInfo(MediaFolder(kind));
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) return;
            var kept = Profile.Attachments.Where(row => row.CacheKind == kind && row.Path is not null)
                .SelectMany(row => row.Outgoing || row.State != ChatFileState.Accepted
                    ? new[] { row.Path! } : new[] { row.Path!, PartPath(row) })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in directory.EnumerateFiles())
                if (!kept.Contains(file.FullName)) DeleteCachedMediaFile(file.FullName, kind);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void DeleteCachedMediaFile(string path, ChatCacheKind kind)
    {
        string folder = MediaFolder(kind);
        if (!string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase)) return;
        var name = Path.GetFileName(path).Split('.');
        if (name.Length < 2 || MediaExtension(kind, name[0] + "." + name[1]) != "." + name[1]) return;
        bool clip = name.Length == 2;
        bool partial = name.Length == 4 && name[3] == "orbit-part" && name[2] == name[0];
        if ((!clip && !partial) || !Guid.TryParseExact(name[0], "N", out _)) return;
        try
        {
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0) DeletePart(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void RemoveOrphanedClipboardImages()
    {
        try
        {
            var directory = new DirectoryInfo(ClipboardAttachmentFolder);
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) return;
            foreach (var file in directory.EnumerateFiles("*.png").Take(128)) ReleaseClipboardImage(file.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void ReleaseClipboardImage(string? path)
    {
        if (path is null || !string.Equals(Path.GetDirectoryName(path), ClipboardAttachmentFolder, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _) ||
            Profile.Attachments.Any(row => row.Outgoing && row.Pending && string.Equals(row.Path, path, StringComparison.OrdinalIgnoreCase)))
            return;
        try
        {
            if ((File.GetAttributes(ClipboardAttachmentFolder) & FileAttributes.ReparsePoint) == 0) DeletePart(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    (Guid? Group, string[] Recipients) ResolveFileRecipients(ChatProfile profile, string conversation)
    {
        var room = profile.Groups.FirstOrDefault(group => group.Conversation == conversation);
        if (room is not null)
        {
            if (room.State != ChatGroupState.Joined) throw new InvalidOperationException("Эта группа недоступна.");
            var recipients = room.Members.Where(peer => peer != Id && FileContactAvailable(profile, peer)).ToArray();
            if (recipients.Length == 0) throw new InvalidOperationException("В группе нет доступных получателей.");
            return (room.Id, recipients);
        }
        if (!FileContactAvailable(profile, conversation)) throw new InvalidOperationException("Этот контакт недоступен.");
        return (null, new[] { conversation });
    }

    static bool FileContactAvailable(ChatProfile profile, string peer) =>
        !IsBlocked(profile, peer) && profile.Contacts.Any(contact => contact.Id == peer);

    static ChatGroup? FileGroup(ChatProfile profile, Guid id, string peer) =>
        profile.Groups.FirstOrDefault(group => group.Id == id && group.Members.Contains(peer));

    static bool CanTransferFile(ChatProfile profile, ChatAttachment file) =>
        FileContactAvailable(profile, file.Peer) &&
        (file.GroupId is not Guid group || FileGroup(profile, group, file.Peer)?.State == ChatGroupState.Joined);

    internal void AcceptVoiceClip(Guid id) => AcceptFile(id, CachedMediaPath(id, ChatCacheKind.Voice, VoiceClip.FileName),
        ChatCacheKind.Voice);

    internal void AcceptChatPhoto(Guid id) => AcceptFile(id, CachedMediaPath(id, ChatCacheKind.Photo, ChatPhoto.Name),
        ChatCacheKind.Photo);

    internal void AcceptChatAudio(ChatAttachment item) => AcceptFile(item.Id,
        CachedMediaPath(item.Id, ChatCacheKind.Audio, item.Name), ChatCacheKind.Audio);

    internal void AcceptMobileFile(ChatAttachment item) => AcceptFile(item.Id,
        CachedMediaPath(item.Id, ChatCacheKind.File, ""), ChatCacheKind.File);

    internal void AcceptFile(Guid id, string destination) => AcceptFile(id, destination, null);

    void AcceptFile(Guid id, string destination, ChatCacheKind? cache)
    {
        string path = Path.GetFullPath(destination);
        string? staged = null;
        try
        {
            Change(profile =>
            {
                var item = profile.Attachments.FirstOrDefault(row => row.Id == id && !row.Outgoing && row.State == ChatFileState.Offered);
                if (item is null || !CanTransferFile(profile, item) || !(cache switch
                {
                    ChatCacheKind.Audio => !item.CachedMedia && item.IsAudio && ChatAudio.ValidSize(item.Length),
                    ChatCacheKind.File => !item.CachedMedia,
                    _ => item.CacheKind == cache
                }))
                    throw new InvalidOperationException("Предложение уже недоступно.");
                if (File.Exists(path) || profile.Attachments.Any(row => !row.Outgoing && row.Pending &&
                    string.Equals(row.Path, path, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("Этот файл уже существует. Выберите другое имя.");

                if (!HasDiskSpace(profile, path, item.Length))
                    throw new IOException("Недостаточно места для сохранения файла.");
                var accepted = item with { Path = path, State = ChatFileState.Accepted, InlineAudio = cache == ChatCacheKind.Audio, InlineFile = cache == ChatCacheKind.File };
                using (File.Open(PartPath(accepted), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                staged = PartPath(accepted);
                return ReplaceAttachment(profile, accepted);
            });
            OrbitDiagnostics.Record("transfer","accept");
        }
        catch (Exception ex)
        {
            OrbitDiagnostics.Failure("transfer","accept",ex);
            if (staged is not null) DeletePart(staged);
            throw;
        }
    }

    internal void CancelFile(Guid id) => CancelFile(id, onlyOffered: false);

    internal bool DeclineFile(Guid id) => CancelFile(id, onlyOffered: true);

    bool CancelFile(Guid id, bool onlyOffered)
    {
        ChatAttachment? cancelled = null;
        Change(profile =>
        {
            var item = profile.Attachments.FirstOrDefault(row => row.Id == id && row.Pending &&
                (!onlyOffered || !row.Outgoing && row.State == ChatFileState.Offered));
            if (item is null) return profile;
            cancelled = item;
            return ReplaceAttachment(profile, CancelledAttachment(profile, item));
        });
        if (cancelled is not null)
        {
            OrbitDiagnostics.Record("transfer","cancel",!cancelled.Outgoing && cancelled.State == ChatFileState.Offered
                ? "declined" : "cancelled");
            StopCancelledTransfer(cancelled);
        }
        WakeFiles();
        return cancelled is not null;
    }

    static ChatAttachment CancelledAttachment(ChatProfile profile, ChatAttachment item) => item with
    {
        State = !item.Outgoing && item.State == ChatFileState.Offered ? ChatFileState.Declined : ChatFileState.Cancelled,
        NotifyCancel = item.Outgoing && FileContactAvailable(profile, item.Peer)
    };

    void StopCancelledTransfer(ChatAttachment item)
    {
        fileProgress.TryRemove(item.Id, out _);
        var active = item.Outgoing ? sendingFiles : receivingFiles;
        if (active.TryGetValue(item.Id, out var transfer))
        {
            try { transfer.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        if (item.Outgoing) ReleaseClipboardImage(item.Path);
        else if (item.Path is not null) DeletePart(PartPath(item));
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
        profile.Attachments.Count(row => (row.Pending || row.NotifyCancel) && row.Peer == peer) < PendingFilesPerPeer;

    bool CanQueueOffers(ChatProfile profile, string[] recipients)
    {
        var pending = profile.Attachments.Where(row => row.Pending || row.NotifyCancel).ToArray();
        if (pending.Length + recipients.Length > PendingFileLimit ||
            recipients.Any(peer => pending.Count(row => row.Peer == peer) >= PendingFilesPerPeer)) return false;

        // Two offline senders must still be able to receive each other's first offer.
        // Once either side has a real prompt, the recipient can free a slot by deciding.
        var session = Volatile.Read(ref listening);
        foreach (var id in confirmedOffers.Keys)
            if (!pending.Any(row => row.Id == id && row.Outgoing && row.Pending)) confirmedOffers.Remove(id);
        var waiting = pending.Where(row => row.Outgoing &&
            (session is null || confirmedOffers.GetValueOrDefault(row.Id) != session)).ToArray();
        return waiting.Length + recipients.Length < PendingFileLimit &&
            recipients.All(peer => waiting.Count(row => row.Peer == peer) < PendingFilesPerPeer - 1);
    }

    static ChatProfile AppendAttachments(ChatProfile profile, IEnumerable<ChatAttachment> items) =>
        profile with
        {
            Attachments = profile.Attachments.Where(row => row.Pending || row.NotifyCancel)
                .Concat(profile.Attachments.Where(row => !row.Pending && !row.NotifyCancel).TakeLast(FileHistoryLimit - PendingFileLimit))
                .Concat(items).OrderBy(row => row.Stamp).ToArray()
        };

    static ChatProfile ReplaceAttachment(ChatProfile profile, ChatAttachment item) =>
        profile with { Attachments = profile.Attachments.Select(row => row.Id == item.Id ? item : row).ToArray() };

    ChatAttachment? FindAttachment(Guid id, string peer, bool outgoing) => Profile.Attachments.FirstOrDefault(row =>
        row.Id == id && row.Peer == peer && row.Outgoing == outgoing);

    internal static bool ValidFileName(string? name) =>
        name is { Length: > 0 and <= 180 } && name is not ("." or "..") &&
        !name.EndsWith(' ') && !name.EndsWith('.') && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    static string PartPath(ChatAttachment attachment) => attachment.Path! + "." + attachment.Id.ToString("N") + ".orbit-part";

    static void DeletePart(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static Frame FileResult(Frame request, ChatFileState state, long offset = 0) =>
        new(1, "file-result", request.Id, GroupId: request.GroupId,
            File: new FilePacket(request.File!.Id, State: state, Offset: offset));

    Frame? ReceiveFileControl(string peer, Frame request)
    {
        if (request.File is not { Id: var id } packet || id == Guid.Empty || IsBlocked(peer)) return null;
        var receipt = new ChatReceipt(id, peer, request.GroupId);
        if (request.Kind == "file-cancel")
            return ReceiveFileCancellation(peer, request, receipt);
        if (!ValidFileName(packet.Name) || packet.Length < 0 ||
            request.Text is { Length: > MessageLimit } ||
            (packet.Voice && (packet.Photo || packet.Name != VoiceClip.FileName || !VoiceClip.ValidSize(packet.Length))) ||
            (packet.Photo && (packet.Name != ChatPhoto.Name || !ChatPhoto.ValidSize(packet.Length))) ||
            packet.Digest is not { Length: 64 } digest || !digest.All(Uri.IsHexDigit)) return null;
        string? caption = string.IsNullOrWhiteSpace(request.Text) ? null : request.Text.Trim();
        ChatFileState? state = ChatFileState.Declined;
        bool newOffer = false;
        Change(profile =>
        {
            if (!FileContactAvailable(profile, peer)) return profile;
            if (profile.Attachments.FirstOrDefault(row => row.Id == id) is { } known)
            {
                if (!known.Outgoing && known.Peer == peer && known.GroupId == request.GroupId &&
                    known.Name == packet.Name && known.Length == packet.Length && known.Caption == caption &&
                    known.Voice == packet.Voice && known.Photo == packet.Photo &&
                    known.Digest.Equals(digest, StringComparison.OrdinalIgnoreCase))
                    state = known.State;
                return profile;
            }
            if (profile.FileCancellations.Contains(receipt) || profile.RemovedFileReceipts.Contains(receipt))
            {
                state = ChatFileState.Cancelled;
                return profile;
            }
            if (request.GroupId is Guid group)
            {
                var membership = FileGroup(profile, group, peer)?.State;
                if (membership != ChatGroupState.Joined)
                {
                    if (membership != ChatGroupState.Left) state = null;
                    return profile;
                }
            }
            if (!HasFileSpace(profile, peer) || !LimitsFor(peer).FileOffers.TryTake())
            {
                // In v1 a declined offer is final. No receipt keeps a temporary limit retryable.
                state = null;
                return profile;
            }
            state = ChatFileState.Offered;
            newOffer = true;
            var offer = new ChatAttachment(id, peer, packet.Name!, packet.Length, digest.ToUpperInvariant(),
                DateTimeOffset.UtcNow, false) { GroupId = request.GroupId, Caption = caption, Voice = packet.Voice, Photo = packet.Photo };
            return AppendAttachments(profile, new[] { offer });
        });
        if (newOffer) OrbitDiagnostics.Record("transfer","offer","received");
        return state is ChatFileState result ? FileResult(request, result) : null;
    }

    Frame? ReceiveFileCancellation(string peer, Frame request, ChatReceipt receipt)
    {
        ChatAttachment? cancelled = null;
        ChatFileState? state = null;
        Change(profile =>
        {
            if (!FileContactAvailable(profile, peer)) return profile;
            var known = profile.Attachments.FirstOrDefault(row => row.Id == receipt.Id && row.Peer == peer &&
                !row.Outgoing && row.GroupId == receipt.GroupId);
            if (known is null)
            {
                // A cancellation can beat its offer. Only acknowledge it once a late offer will be suppressed.
                bool recorded = profile.FileCancellations.Contains(receipt) || profile.RemovedFileReceipts.Contains(receipt);
                if (!recorded && !LimitsFor(peer).FileOffers.TryTake()) return profile;
                state = ChatFileState.Cancelled;
                if (recorded) return profile;
                return profile with { FileCancellations = profile.FileCancellations.Append(receipt).TakeLast(256).ToArray() };
            }
            if (!known.Pending)
            {
                state = known.State;
                return profile;
            }
            cancelled = known;
            state = ChatFileState.Cancelled;
            return ReplaceAttachment(profile, known with { State = ChatFileState.Cancelled });
        });
        if (cancelled is not null) StopCancelledTransfer(cancelled);
        return state is ChatFileState result ? FileResult(request, result) : null;
    }

    bool NeedsFileControl(ChatAttachment file) =>
        file.Outgoing && (file.NotifyCancel || file.Pending && !sendingFiles.ContainsKey(file.Id));

    void WakeFiles(int delay = 0)
    {
        var profile = Profile;
        if (!Listening || profile.RemovedFileCancellations.Length == 0 && !profile.Attachments.Any(NeedsFileControl)) return;
        try { fileTimer.Change(delay, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    async Task RunFileQueue()
    {
        if (!Listening || !filePump.Wait(0)) return;
        try
        {
            var profile = Profile;
            var queued = profile.Attachments.Where(NeedsFileControl).ToArray();
            await Task.WhenAll(queued.Select(UpdateOfferedFile).Concat(
                SendRemovedFileCancellations(profile.RemovedFileCancellations))).ConfigureAwait(false);
        }
        catch (Exception ex) when (NetworkError(ex)) { }
        finally
        {
            filePump.Release();
            WakeFiles(3000);
        }
    }

    void RememberOfferReply(ChatAttachment item, CancellationTokenSource? session, ChatFileState? state)
    {
        lock (profileLock)
        {
            if (session is null || session != Volatile.Read(ref listening)) return;
            if (!item.NotifyCancel && state is ChatFileState.Offered or ChatFileState.Accepted)
                confirmedOffers[item.Id] = session;
            else confirmedOffers.Remove(item.Id);
        }
    }

    async Task UpdateOfferedFile(ChatAttachment item)
    {
        if (FindAttachment(item.Id, item.Peer, true) != item || Contact(item.Peer) is not { } contact) return;
        var frame = item.NotifyCancel
            ? new Frame(1, "file-cancel", Guid.NewGuid(), GroupId: item.GroupId, File: new FilePacket(item.Id))
            : new Frame(1, "file-offer", Guid.NewGuid(), Text: item.Caption, GroupId: item.GroupId,
                File: new FilePacket(item.Id, item.Name, item.Length, item.Digest, Voice: item.Voice, Photo: item.Photo));
        var session = Volatile.Read(ref listening);
        var reply = await ExchangeReply(contact, frame, CancellationToken.None).ConfigureAwait(false);
        RememberOfferReply(item, session, reply?.File?.State);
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
            ReleaseClipboardImage(item.Path);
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
            if (current is null || !CanTransferFile(profile, current)) return profile;
            updated = true;
            return current.State == state ? profile : ReplaceAttachment(profile, current with { State = state, NotifyCancel = notifyCancel });
        });
        if (updated && state is not (ChatFileState.Offered or ChatFileState.Accepted))
        {
            OrbitDiagnostics.Record("transfer",item.Outgoing ? "upload" : "download",state switch
            {
                ChatFileState.Complete => "complete", ChatFileState.Declined => "declined",
                ChatFileState.Cancelled => "cancelled", _ => "failed"
            });
            fileProgress.TryRemove(item.Id, out _);
            if (item.Outgoing) ReleaseClipboardImage(item.Path);
        }
        return updated;
    }

    async Task UploadFile(ChatContact peer, ChatAttachment item, CancellationToken token)
    {
        using var budget = NetworkBudget(token, 4000);
        if (budget is null) return;
        try
        {
            if (FindAttachment(item.Id, item.Peer, true) is not { State: ChatFileState.Accepted } ||
                !CanTransferFile(Profile, item)) return;
            var info = new FileInfo(item.Path!);
            if (!info.Exists || info.Length != item.Length || info.LastWriteTimeUtc.Ticks != item.SourceWriteTime)
            {
                UpdateFileState(item, ChatFileState.Failed, notifyCancel: true);
                return;
            }
            using var source = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true);
            // Prefer a nearby TCP path for bulk data. A stale LAN address must not
            // stall the verified Orbit channel for an entire connection timeout.
            using var dial = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            if (HasOrbitRoute(peer.Id)) dial.CancelAfter(550);
            using var link = LanListening ? await Fastest(peer, dial.Token).ConfigureAwait(false) : null;
            if (link is null)
            {
                if (HasOrbitRoute(peer.Id))
                    await UploadOrbitFile(item, source, budget, OrbitFileRequest).ConfigureAwait(false);
                return;
            }
            budget.CancelAfter(TransferTimeout);
            var request = new Frame(1, "file-upload", Guid.NewGuid(), GroupId: item.GroupId, File: new FilePacket(item.Id));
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
        catch (Exception ex) when (NetworkError(ex) || ex is System.Text.Json.JsonException)
        {
            if (!token.IsCancellationRequested) OrbitDiagnostics.Failure("transfer","upload",ex);
        }
    }

    async Task ReceiveUpload(string peer, Frame request, SslStream stream, CancellationTokenSource budget)
    {
        if (request.File is not { } packet || packet.Id == Guid.Empty) return;
        var incoming = FindAttachment(packet.Id, peer, outgoing: false);
        if (incoming is not { State: ChatFileState.Accepted, Path: not null } || incoming.GroupId != request.GroupId ||
            !CanTransferFile(Profile, incoming))
        {
            var state = incoming is not null && incoming.GroupId == request.GroupId && incoming.State != ChatFileState.Accepted
                ? incoming.State : ChatFileState.Declined;
            await Write(stream, FileResult(request, state), budget.Token).ConfigureAwait(false);
            return;
        }
        if (!receivingFiles.TryAdd(incoming.Id, budget)) return;
        string part = PartPath(incoming);
        try
        {
            if (FindAttachment(incoming.Id, peer, false) != incoming || !CanTransferFile(Profile, incoming)) return;
            budget.CancelAfter(TransferTimeout);
            if (!File.Exists(part))
            {
                var recovered = await RecoverReceivedFile(incoming, budget.Token).ConfigureAwait(false);
                if (recovered.HasValue)
                    await Write(stream, FileResult(request, recovered.Value), budget.Token).ConfigureAwait(false);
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
            var result = await CommitReceivedFile(incoming, budget).ConfigureAwait(false);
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

    async Task<ChatFileState?> RecoverReceivedFile(ChatAttachment incoming, CancellationToken token)
    {
        var recovered = File.Exists(incoming.Path) &&
            await MatchesDigest(incoming.Path!, incoming, token).ConfigureAwait(false)
            ? ChatFileState.Complete : ChatFileState.Failed;
        return UpdateFileState(incoming, recovered) ? recovered : null;
    }

    // Both transports share consent, final validation, and no-overwrite publication.
    async Task<ChatFileState> CommitReceivedFile(ChatAttachment incoming, CancellationTokenSource budget)
    {
        string part = PartPath(incoming);
        budget.CancelAfter(TimeSpan.FromMinutes(2));
        if (!await MatchesDigest(part, incoming, budget.Token).ConfigureAwait(false))
        {
            OrbitDiagnostics.Record("transfer","download","digest-mismatch");
            UpdateFileState(incoming, ChatFileState.Failed);
            DeletePart(part);
            return ChatFileState.Failed;
        }
        var result = ChatFileState.Complete;
        Change(profile =>
        {
            budget.Token.ThrowIfCancellationRequested();
            if (!CanTransferFile(profile, incoming) || !profile.Attachments.Contains(incoming)) throw new OperationCanceledException();
            try { File.Move(part, incoming.Path!); }
            catch (IOException) when (File.Exists(incoming.Path)) { result = ChatFileState.Failed; }
            return ReplaceAttachment(profile, incoming with { State = result });
        });
        OrbitDiagnostics.Record("transfer","download",result == ChatFileState.Complete ? "complete" : "save-failed");
        return result;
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
        if (stream.Length != item.Length) return false;
        if (item.Voice)
        {
            if (!VoiceClip.ValidSize(item.Length)) return false;
            var header = new byte[VoiceClip.HeaderSize];
            await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
            if (!VoiceClip.ValidHeader(header, item.Length)) return false;
            stream.Position = 0;
        }
        if (item.Photo)
        {
            if (!ChatPhoto.Validate(stream)) return false;
            stream.Position = 0;
        }
        if (item.InlineAudio)
        {
            if (!ChatAudio.ValidSize(item.Length)) return false;
            var header = new byte[ChatAudio.HeaderSize];
            await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
            if (!ChatAudio.ValidHeader(item.Name, header, item.Length)) return false;
            stream.Position = 0;
        }
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false))
            .Equals(item.Digest, StringComparison.OrdinalIgnoreCase);
    }

    static bool FileReplyMatches(Frame request, Frame reply) => reply.Version == 1 && reply.Kind == "file-result" &&
        reply.Id == request.Id && reply.GroupId == request.GroupId &&
        reply.File is { } result && result.Id == request.File?.Id && Enum.IsDefined(result.State);
}
