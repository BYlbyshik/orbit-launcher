using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed record ContactPin(string Id, string Key, string Server);
sealed record ContactServer(string Server, string Secret, string Key)
{
    public override string ToString() => Server;

    internal static string Origin(string? value)
    {
        var s = value?.Trim() ?? "";
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        if (s.Length > 300 || !Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Port <= 0 ||
            u.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            u.Scheme != "https" && !(u.Scheme == "http" && u.Host is "127.0.0.1" or "[::1]") ||
            u.Host.EndsWith('.') || s.TrimEnd('/').EndsWith(':') ||
            s.Any(c => c >= 127 || char.IsControl(c) || char.IsWhiteSpace(c)) ||
            s.IndexOfAny(['\\', '#', '?', '@', '%']) >= 0 ||
            !s.StartsWith(u.Scheme + "://", StringComparison.OrdinalIgnoreCase) ||
            s[(u.Scheme.Length + 3)..].TrimEnd('/').Contains('/') || s.EndsWith("//", StringComparison.Ordinal))
            throw new FormatException("Укажите https://имя-сервера без пути, пароля и параметров. HTTP подходит только для 127.0.0.1 или [::1].");
        return u.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }
}

sealed record ContactCard(string Id, string Name, string Key, string Server, string? Lan = "")
{
    internal const string Prefix = "orbit-chat2:";
    internal string Code()
    {
        string Pack(ContactCard card) => Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(card));
        string code = Pack(this);
        return code.Length <= 8192 ? code : Pack(this with { Lan = "" });
    }

    internal static ContactCard Parse(string code)
    {
        code = code.Trim();
        const string error = "Код контакта повреждён. Попросите друга скопировать его заново.";
        if (!code.StartsWith(Prefix, StringComparison.Ordinal) || code.Length > 8192) throw new FormatException(error);
        ContactCard? card;
        try { card = JsonSerializer.Deserialize<ContactCard>(Convert.FromBase64String(code[Prefix.Length..])); }
        catch (Exception ex) when (ex is JsonException or FormatException) { throw new FormatException(error, ex); }
        if (card is not { Id.Length: 64, Name.Length: > 0 and <= 48, Key.Length: 44, Server.Length: > 0 } ||
            !card.Id.All(char.IsAsciiHexDigit) || string.IsNullOrWhiteSpace(card.Name) ||
            card.Name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
            !Convert.TryFromBase64String(card.Key, new byte[32], out int size) || size != 32 ||
            Convert.FromBase64String(card.Key).All(b => b == 0) ||
            Convert.ToBase64String(Convert.FromBase64String(card.Key)) != card.Key) throw new FormatException(error);
        if (!card.Server.Contains("://", StringComparison.Ordinal)) throw new FormatException(error);
        card = card with { Id = card.Id.ToUpperInvariant(), Server = ContactServer.Origin(card.Server) };
        if (card.Lan is { Length: > 0 } && ChatContact.FromCode(card.Lan).Id != card.Id) throw new FormatException(error);
        return card;
    }

    internal string Fingerprint => Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(Key)))[..16];
    internal ChatContact Contact => Lan is { Length: > 0 } ? ChatContact.FromCode(Lan) with { Name = Name } : new(Id, Name, []);
}

sealed partial class LocalMessenger
{
    internal ContactServer? ActiveCoordinator =>
        Profile is { CoordinatorPaused:false, Coordinator: { Server.Length: > 0, Key.Length: 44, Secret.Length: 44 } server } ? server : null;
    internal string? SetupCoordinator => Profile is { CoordinatorPaused:false, Coordinator: { Server.Length: > 0, Key: "" } pending } ? pending.Server : null;
    internal string NetworkCoordinator => Profile.RestoreNetworks ? ActiveCoordinator?.Server ?? "" : "";

    // One-time handoff from the interactive installer. No DNS, key creation
    // or transport startup on login. A saved preference always takes priority.
    internal void ImportCoordinatorSetup(string path)
    {
        try
        {
            if (new FileInfo(path) is not { Exists:true, Length: >0 and <=1024 } file ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            if (Profile.Coordinator == null)
            {
                var origin = ContactServer.Origin(File.ReadAllText(path));
                Change(value => value.Coordinator != null ? value : value with { Coordinator = new(origin,"","") });
            }
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or CryptographicException) { }
    }

    internal void SaveCoordinator(ContactServer? setting, bool restoreNetworks = false)
    {
        // Pausing preserves the address and keys. No route is used until the
        // address is checked again. An installer or chat card cannot opt a room in.
        Change(value => value with
        {
            Coordinator = setting ?? value.Coordinator,
            CoordinatorPaused = setting == null,
            RestoreNetworks = setting != null ? restoreNetworks : value.RestoreNetworks
        });
    }

    internal void ForgetDirect(string id) =>
        Change(value => value with { DirectPins = value.DirectPins.Where(p => p.Id != id).ToArray() });

    internal ContactPin? DirectPin(string id) => ActiveCoordinator is { } config && !IsBlocked(id)
        ? Profile.DirectPins.FirstOrDefault(pin => pin.Id == id && pin.Server == config.Server) : null;

    internal async Task<string> UnifiedCode(CancellationToken token)
    {
        var server = ActiveCoordinator;
        if (server == null) return await ContactCodeWithVpn(token);
        string lan = LanListening ? await ContactCodeWithVpn(token) : "";
        return new ContactCard(Id, Profile.Name, server.Key, server.Server, lan).Code();
    }
}

internal sealed record ContactReply(bool OK, string? Key, string? Phase, string? Detail, string? Peer, string? Platform)
{
    public OrbitDiagnostics.Signal[]? Diagnostics { get; set; }
}
internal static class ContactControl
{
    // Private IPC to the embedded process only. Neither WebView nor the rendezvous server receives this request.
    static readonly HttpClient local = new(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(18), MaxResponseContentBufferSize = 16384 };

    internal static async Task<ContactReply> Request(TransportAddress endpoint, object payload, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Root + "contact");
            request.Headers.Add("X-Orbit-Contact", "1");
            request.Content = JsonContent.Create(payload, options: new JsonSerializerOptions());
            using var response = await local.SendAsync(request, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode &&
                await response.Content.ReadFromJsonAsync<ContactReply>(cancellationToken: token).ConfigureAwait(false) is { } reply)
            {
                OrbitDiagnostics.FromTransport(reply.Diagnostics);
                reply.Diagnostics = null;
                if (reply.OK) return reply;
                OrbitDiagnostics.Record("contact","request","rejected");
                throw new InvalidOperationException(reply.Detail ?? "Проверьте адрес координатора и соединение.");
            }
            OrbitDiagnostics.Record("contact","ipc","invalid",(int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        { OrbitDiagnostics.Failure("contact","ipc",ex); token.ThrowIfCancellationRequested(); }
        throw new InvalidOperationException("Сетевой модуль Orbit недоступен. Перезапустите Orbit и повторите попытку.");
    }
}
