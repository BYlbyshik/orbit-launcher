using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

internal sealed record OrbitIceServer(string Url, string Username, string Credential, string LocalIP, string PeerIP)
{
    public override string ToString() => nameof(OrbitIceServer);
}

// Only the native client can access this path. Never expose the session, the
// per-launch origin capability or TURN credentials in the UI or in diagnostics.
internal interface IOrbitChatWire
{
    Task<string?> Binding(CancellationToken token);
    Task<bool> Send(byte[] packet, CancellationToken token);
    Task<byte[]?> Receive(CancellationToken token);
    Task<OrbitIceServer?> Ice(CancellationToken token);
}

internal sealed class OrbitChatWire(TransportAddress endpoint) : IOrbitChatWire
{
    sealed record Status(string Session, string Binding, bool Ready);
    static readonly HttpClient http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(35)
    }) { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 65536 };
    string session = "";
    async Task<byte[]?> Exchange(string suffix, byte[]? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post,
            endpoint.Root + "native" + suffix);
        if (session.Length > 0) request.Headers.Add("X-Orbit-Session",session);
        if (body != null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }
        using var response = await http.SendAsync(request,token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.GatewayTimeout)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
    }

    public async Task<string?> Binding(CancellationToken token)
    {
        var bytes = await Exchange("",null,token).ConfigureAwait(false);
        if (bytes is not { Length: >0 and <=1024 } ||
            JsonSerializer.Deserialize<Status>(bytes) is not { Ready:true, Session.Length:24, Binding.Length:64 } meta ||
            !meta.Session.All(char.IsAsciiHexDigit) || !meta.Binding.All(char.IsAsciiHexDigit)) return null;
        session = meta.Session;
        return meta.Binding;
    }
    public async Task<bool> Send(byte[] packet, CancellationToken token) =>
        await Exchange("",packet,token).ConfigureAwait(false) != null;
    public Task<byte[]?> Receive(CancellationToken token) => Exchange("/inbox",null,token);
    public async Task<OrbitIceServer?> Ice(CancellationToken token)
    {
        var bytes = await Exchange("/turn",[],token).ConfigureAwait(false);
        return bytes is { Length: >0 and <=2048 } ? JsonSerializer.Deserialize<OrbitIceServer>(bytes) : null;
    }
}

// One application-level request ID across the two directions of a verified
// connection. Files cannot consume the slots reserved for messages and calls.
internal sealed class OrbitChatPipe(LocalMessenger owner, IOrbitChatWire wire, string room, string member,
    Action changed, string? expectedPeer = null)
{
    const int Header = 17;
    const byte Hello = 1, Request = 2, Reply = 3, FileRequest = 4, FileReply = 5, HelloAck = 6;
    readonly CancellationTokenSource stop = new();
    readonly ConcurrentDictionary<Guid,(byte Kind,TaskCompletionSource<byte[]?> Reply)> pending = new();
    readonly SemaphoreSlim files = new(6,6), controls = new(12,12);
    readonly SemaphoreSlim incomingFiles = new(6,6);
    volatile string? contact;
    internal string? Peer => contact;
    internal string Room => room;
    internal string Member => member;
    internal volatile bool Finished;
    internal bool Established { get; private set; }
    internal bool Current => !stop.IsCancellationRequested && contact != null;
    internal void Stop() => stop.Cancel();
    internal void Start() => _ = Task.Run(Run);
    internal static bool Failure(Exception ex) => ex is HttpRequestException or IOException or InvalidOperationException or
        JsonException or CryptographicException or OperationCanceledException or UnauthorizedAccessException or
        ArgumentException or FormatException or InvalidDataException;

    static byte[] Packet(byte kind, Guid id, byte[] data)
    {
        var packet = new byte[Header + data.Length];
        packet[0] = kind;
        id.TryWriteBytes(packet.AsSpan(1));
        data.CopyTo(packet,Header);
        return packet;
    }

    async Task Run()
    {
        var token = stop.Token;
        try
        {
            string? binding = null;
            for (int attempt=0; binding == null && attempt < 18; attempt++)
            {
                if (attempt != 0) await Task.Delay(attempt < 6 ? 360 : 1000, token).ConfigureAwait(false);
                binding = await wire.Binding(token).ConfigureAwait(false);
            }
            if (binding == null) return;
            var proof = owner.OrbitProof(binding);
            var message = Packet(Hello,Guid.Empty,proof);
            bool acknowledged = false;
            string? verified = null;
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(token);
            opening.CancelAfter(TimeSpan.FromSeconds(30));
            var receive = wire.Receive(opening.Token);
            while (!acknowledged || verified == null)
            {
                if (!await wire.Send(message, opening.Token).ConfigureAwait(false)) return;
                var resend = Task.Delay(1400,opening.Token);
                while (!resend.IsCompleted && (!acknowledged || verified == null))
                {
                    if (await Task.WhenAny(receive,resend).ConfigureAwait(false) != receive) break;
                    var packet = await receive.ConfigureAwait(false);
                    if (packet is { Length: > Header and <= 4096 } && packet[0] is Hello or HelloAck)
                    {
                        var id = owner.ConfirmOrbitProof(packet[Header..],binding,room,member,opening.Token,expectedPeer);
                        if (id == null || verified != null && id != verified) return;
                        verified = id;
                        if (packet[0] == HelloAck) acknowledged = true;
                        else if (!await wire.Send(Packet(HelloAck,Guid.Empty,proof),opening.Token).ConfigureAwait(false)) return;
                    }
                    if (!acknowledged || verified == null) receive = wire.Receive(opening.Token);
                }
                opening.Token.ThrowIfCancellationRequested();
            }
            contact = verified;
            if (!owner.RegisterOrbit(this)) return;
            Established = true;
            changed();
            int repeated = 0;
            while (!token.IsCancellationRequested)
            {
                var data = await wire.Receive(token).ConfigureAwait(false);
                if (data is not { Length: >=Header and <=65536 }) continue;
                byte kind = data[0];
                if (kind == Hello && ++repeated <= 8)
                {
                    if (!await wire.Send(Packet(HelloAck,Guid.Empty,proof),token).ConfigureAwait(false)) return;
                    continue;
                }
                var id = new Guid(data.AsSpan(1,16));
                if (id == Guid.Empty || !owner.KnowsOrbitContact(verified)) continue;
                if (kind is Reply or FileReply)
                {
                    if (pending.TryGetValue(id,out var item) && item.Kind == kind)
                        item.Reply.TrySetResult(data.Length == Header ? null : data[Header..]);
                    continue;
                }
                if (kind is not (Request or FileRequest) || data.Length == Header) continue;
                if (kind == FileRequest)
                {
                    if (data.Length <= Header+49152 && incomingFiles.Wait(0))
                        _ = ServeFile(verified,id,data[Header..],token);
                    continue;
                }
                byte[]? result = owner.OnOrbitFrame(this,verified,data[Header..]);
                await wire.Send(Packet(Reply,id,result ?? []),token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (Failure(ex)) { }
        finally
        {
            stop.Cancel();
            owner.UnregisterOrbit(this);
            Finished = true;
            changed();
        }
    }

    async Task ServeFile(string peer, Guid id, byte[] request, CancellationToken token)
    {
        try
        {
            var response = await owner.OnOrbitFile(this,peer,request,token).ConfigureAwait(false);
            if (response is { Length: >1024 }) return;
            await wire.Send(Packet(FileReply,id,response ?? []),token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Failure(ex)) { }
        finally { incomingFiles.Release(); }
    }

    internal async Task<byte[]?> Send(byte[] body, bool file, CancellationToken token)
    {
        if (!Current || body.Length is 0 or > 65536-Header || file && body.Length > 49152) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop.Token,token);
        budget.CancelAfter(file ? 15000 : 3800);
        var slots = file ? files : controls;
        var id = Guid.NewGuid();
        var completion = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await slots.WaitAsync(budget.Token).ConfigureAwait(false);
            try
            {
                if (!pending.TryAdd(id,(file ? FileReply : Reply,completion))) return null;
                if (!await wire.Send(Packet(file ? FileRequest : Request,id,body),budget.Token).ConfigureAwait(false)) return null;
                return await completion.Task.WaitAsync(budget.Token).ConfigureAwait(false);
            }
            finally { pending.TryRemove(id,out _); slots.Release(); }
        }
        catch (Exception ex) when (Failure(ex)) { return null; }
    }

    internal async Task<OrbitIceServer?> Ice(CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop.Token,token);
        wait.CancelAfter(3000);
        try { return await wire.Ice(wait.Token).ConfigureAwait(false); }
        catch (Exception ex) when (Failure(ex)) { return null; }
    }
}
