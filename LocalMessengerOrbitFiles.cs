using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalMessenger
{
    // One small outstanding block per transfer keeps room for chat and call control.
    // Header: version, transfer ID, group ID (zero for a personal chat), absolute
    // offset. Only a probe (-1) may have no body. No peer can supply a file path.
    const int OrbitFileHeader = 1 + 16 + 16 + sizeof(long);
    const int OrbitFileBlock = 48 * 1024 - OrbitFileHeader;
    const int OrbitFileReply = 16 + 1 + sizeof(long);
    long lastOrbitProgress;

    static byte[] OrbitBlock(ChatAttachment item, long offset, int count)
    {
        var request = new byte[OrbitFileHeader + count];
        request[0] = 1;
        item.Id.TryWriteBytes(request.AsSpan(1, 16));
        item.GroupId.GetValueOrDefault().TryWriteBytes(request.AsSpan(17, 16));
        BinaryPrimitives.WriteInt64BigEndian(request.AsSpan(33), offset);
        return request;
    }

    static byte[] OrbitBlockReply(Guid id, ChatFileState state, long offset = 0)
    {
        var response = new byte[OrbitFileReply];
        id.TryWriteBytes(response);
        response[16] = (byte)state;
        BinaryPrimitives.WriteInt64BigEndian(response.AsSpan(17), offset);
        return response;
    }

    void OrbitProgress(Guid id, long value)
    {
        fileProgress[id] = value;
        long now = Environment.TickCount64;
        long previous = Volatile.Read(ref lastOrbitProgress);
        if (now - previous >= 250 && Interlocked.CompareExchange(ref lastOrbitProgress, now, previous) == previous)
            TransferProgressChanged?.Invoke();
    }

    async Task UploadOrbitFile(ChatAttachment item, Stream source, CancellationTokenSource budget,
        Func<string, byte[], CancellationToken, Task<byte[]?>> exchange)
    {
        long offset = -1;
        while (!budget.IsCancellationRequested)
        {
            if (FindAttachment(item.Id, item.Peer, true) is not { State: ChatFileState.Accepted } ||
                !CanTransferFile(Profile, item)) return;
            budget.CancelAfter(TransferTimeout);
            int count = offset < 0 ? 0 : (int)Math.Min(OrbitFileBlock, item.Length - offset);
            var request = OrbitBlock(item, offset, count);
            if (count != 0)
                await source.ReadExactlyAsync(request.AsMemory(OrbitFileHeader), budget.Token).ConfigureAwait(false);
            byte[]? reply = await exchange(item.Peer, request, budget.Token).ConfigureAwait(false);
            if (reply is not { Length: OrbitFileReply } || new Guid(reply.AsSpan(0, 16)) != item.Id) return;
            long next = BinaryPrimitives.ReadInt64BigEndian(reply.AsSpan(17));
            var state = (ChatFileState)reply[16];
            if (state != ChatFileState.Accepted)
            {
                if (state == ChatFileState.Complete && next == item.Length ||
                    state is ChatFileState.Cancelled or ChatFileState.Declined or ChatFileState.Failed)
                    UpdateFileState(item, state);
                return;
            }
            if (next < 0 || next >= item.Length || offset >= 0 && next != offset + count) return;
            if (offset == -1) source.Position = next;
            offset = next;
            OrbitProgress(item.Id, offset);
        }
    }

    // Only dispatched after Orbit authenticates the peer. The offer and explicit
    // acceptance still come through normal file control, exactly as with LAN.
    async Task<byte[]?> ReceiveOrbitFile(string peer, byte[] request, CancellationToken token)
    {
        if (request.Length is < OrbitFileHeader or > OrbitFileHeader + OrbitFileBlock ||
            request[0] != 1 || token.IsCancellationRequested) return null;
        Guid id = new(request.AsSpan(1, 16)), group = new(request.AsSpan(17, 16));
        long offset = BinaryPrimitives.ReadInt64BigEndian(request.AsSpan(33));
        int count = request.Length - OrbitFileHeader;
        if (id == Guid.Empty || offset < -1 || (offset == -1) != (count == 0) ||
            FindAttachment(id, peer, false) is not { State: ChatFileState.Accepted, Path: not null } item ||
            item.GroupId.GetValueOrDefault() != group || !CanTransferFile(Profile, item) ||
            offset >= 0 && offset > item.Length - count || !inboundFiles.Wait(0)) return null;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (!receivingFiles.TryAdd(id, budget))
        {
            inboundFiles.Release();
            return null;
        }
        string part = PartPath(item);
        try
        {
            budget.CancelAfter(TransferTimeout);
            if (FindAttachment(id, peer, false) != item || !CanTransferFile(Profile, item)) return null;
            if (!File.Exists(part))
            {
                var recovered = await RecoverReceivedFile(item, budget.Token).ConfigureAwait(false);
                return recovered.HasValue ? OrbitBlockReply(id, recovered.Value, item.Length) : null;
            }

            // The on-disk prefix is the sole resume point for both transports.
            // Lost ACKs and old retries cannot append duplicate or sparse data.
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return null;
            long written;
            await using (var target = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.Read,
                bufferSize: 1, useAsync: true))
            {
                written = target.Length;
                if (written > item.Length)
                {
                    UpdateFileState(item, ChatFileState.Failed);
                    return OrbitBlockReply(id, ChatFileState.Failed);
                }
                if (offset == written)
                {
                    target.Position = written;
                    await target.WriteAsync(request.AsMemory(OrbitFileHeader), budget.Token).ConfigureAwait(false);
                    written += count;
                }
            }
            budget.Token.ThrowIfCancellationRequested();
            if (written < item.Length)
            {
                OrbitProgress(id, written);
                return OrbitBlockReply(id, ChatFileState.Accepted, written);
            }
            var result = await CommitReceivedFile(item, budget).ConfigureAwait(false);
            return OrbitBlockReply(id, result, written);
        }
        catch (Exception ex) when (NetworkError(ex)) { return null; }
        finally
        {
            if (FindAttachment(id, peer, false) is not { State: ChatFileState.Accepted })
            {
                DeletePart(part);
                fileProgress.TryRemove(id, out _);
            }
            receivingFiles.TryRemove(id, out _);
            inboundFiles.Release();
        }
    }
}
