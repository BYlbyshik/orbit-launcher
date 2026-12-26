using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// Only the JSON envelope is length-prefixed. The callers own authentication,
// message semantics and any attachment bytes immediately following the JSON.
static class OrbitFrames
{
    internal const int Peer = 64 * 1024;
    internal const int AssistantRequest = 16 * 1024;
    internal const int AssistantReply = 256 * 1024;

    internal static async Task<byte[]> ReadAsync(Stream stream, int limit, CancellationToken token)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length < 1 || length > limit) throw new InvalidDataException("Недопустимый размер сообщения.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return payload;
    }

    internal static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> payload, int limit, CancellationToken token)
    {
        if (payload.IsEmpty || payload.Length > limit) throw new InvalidDataException("Недопустимый размер сообщения.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
    }
}
