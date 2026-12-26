using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

static class OrbitFramesChecks
{
    sealed class Pieces(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], token);
    }

    static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    static async Task Expect<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    static async Task CheckBounds(int limit, int expected)
    {
        Check(limit == expected, "v1 limit changed");
        foreach (int length in new[] { int.MinValue, -1, 0, limit + 1, int.MaxValue })
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, length);
            using var source = new Pieces(bytes);
            await Expect<InvalidDataException>(() => OrbitFrames.ReadAsync(source, limit, default));
        }
        foreach (int length in new[] { 0, limit + 1 })
        {
            using var target = new MemoryStream();
            await Expect<InvalidDataException>(() => OrbitFrames.WriteAsync(target, new byte[length], limit, default));
            Check(target.Length == 0, "Invalid frame sent a header");
        }
        foreach (int length in new[] { 1, limit })
        {
            using var stream = new MemoryStream();
            var payload = Enumerable.Repeat((byte)42, length).ToArray();
            await OrbitFrames.WriteAsync(stream, payload, limit, default);
            using var source = new Pieces(stream.ToArray());
            Check(payload.SequenceEqual(await OrbitFrames.ReadAsync(source, limit, default)), "Boundary mismatch");
        }
    }

    static async Task Main(string[] args)
    {
        var greeting = Encoding.UTF8.GetBytes("Привет, Orbit \U0001F6F0\uFE0F");
        var json = Encoding.UTF8.GetBytes("{}");
        byte[] raw = { 0, 1, 255 };
        if (args is ["write", var destination])
        {
            await CheckBounds(OrbitFrames.Peer, 65536);
            await CheckBounds(OrbitFrames.AssistantRequest, 16384);
            await CheckBounds(OrbitFrames.AssistantReply, 262144);
            using var stream = new MemoryStream();
            await OrbitFrames.WriteAsync(stream, greeting, OrbitFrames.Peer, default);
            var first = stream.ToArray();
            for (int i = 0; i < first.Length; ++i)
            {
                using var partial = new Pieces(first[..i]);
                await Expect<EndOfStreamException>(() => OrbitFrames.ReadAsync(partial, OrbitFrames.Peer, default));
            }
            using var cancelled = new Pieces(first);
            await Expect<OperationCanceledException>(() =>
                OrbitFrames.ReadAsync(cancelled, OrbitFrames.Peer, new CancellationToken(true)));
            await OrbitFrames.WriteAsync(stream, json, OrbitFrames.AssistantReply, default);
            stream.Write(raw);
            File.WriteAllBytes(destination, stream.ToArray());
        }
        else if (args is ["read", var file])
        {
            using var source = new Pieces(File.ReadAllBytes(file));
            Check(greeting.SequenceEqual(await OrbitFrames.ReadAsync(source, OrbitFrames.Peer, default)), "UTF-8");
            Check(json.SequenceEqual(await OrbitFrames.ReadAsync(source, OrbitFrames.AssistantRequest, default)), "JSON");
            var suffix = new byte[3];
            await source.ReadExactlyAsync(suffix);
            Check(suffix.SequenceEqual(raw) && source.Position == source.Length, "Attachment boundary");
            Console.WriteLine("Windows read the Android stream. v1 checks passed in both directions.");
        }
        else throw new ArgumentException("Expected read or write followed by a filename");
    }
}
