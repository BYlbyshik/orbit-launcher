using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// Local-only configuration. Persisted in the same DPAPI envelope as the bot.
// A configured endpoint is exclusive. Never retry a failed proxy request directly.
internal sealed record NetworkBotProxy
{
    public string Mode { get; init; } = "system";
    public string Address { get; init; } = "";
    public string User { get; init; } = "";
    public string Password { get; init; } = "";

    public override string ToString() => nameof(NetworkBotProxy);
    internal string Title => Mode switch
    {
        "system" => "Система", "direct" => "Напрямую", "socks5" => "SOCKS5",
        _ => "Проверьте настройки"
    };

    internal bool TryNormalize(out NetworkBotProxy value, out string error)
    {
        value = new();
        error = "Выберите режим подключения.";
        if (Mode is "system" or "direct")
        {
            value = new() {Mode=Mode};
            error = "";
            return true;
        }
        if (Mode!="socks5") return false;
        error="Укажите адрес и порт SOCKS5, например 127.0.0.1:1080.";
        if (Address is not {Length: >0 and <=2048} || User==null || Password==null) return false;
        var raw=Address.Trim();
        if (raw.IndexOfAny(['\\','#'])>=0 || raw.Any(c=>char.IsWhiteSpace(c)||char.IsControl(c))) return false;
        if (!raw.Contains("://",StringComparison.Ordinal)) raw="socks5://"+raw;
        if (!Uri.TryCreate(raw,UriKind.Absolute,out var endpoint) ||
            endpoint.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            endpoint.Port is <1 or >65535 || endpoint.UserInfo.Length!=0 ||
            endpoint.Scheme!="socks5" || endpoint.AbsolutePath is not ("" or "/") || endpoint.Query.Length>0) return false;
        error = "Для SOCKS5 укажите и логин, и пароль либо оставьте оба поля пустыми. Максимум 255 байт на поле.";
        if ((User.Length==0)!=(Password.Length==0) ||
            User.Any(char.IsControl) || Password.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(User)>255 || Encoding.UTF8.GetByteCount(Password)>255) return false;
        value = new() {Mode=Mode,Address=raw,User=User,Password=Password};
        error="";
        return true;
    }

    internal SocketsHttpHandler CreateHandler()
    {
        if (!TryNormalize(out var config,out _)) throw new NetworkBotException("proxy");
        var handler=new SocketsHttpHandler
        {
            AllowAutoRedirect=false, UseCookies=false, MaxConnectionsPerServer=3, ActivityHeadersPropagator=null,
            ConnectTimeout=TimeSpan.FromSeconds(10), PooledConnectionLifetime=TimeSpan.FromMinutes(10),
            AutomaticDecompression=DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseProxy=config.Mode is "system" or "socks5"
        };
        try
        {
            if (config.Mode=="socks5")
            {
                var proxy=new WebProxy(new Uri(config.Address),false);
                if (config.User.Length>0) proxy.Credentials=new NetworkCredential(config.User,config.Password);
                handler.Proxy=proxy;
            }
            return handler;
        }
        catch
        {
            handler.Dispose();
            throw new NetworkBotException("proxy");
        }
    }

    // Exercise the same transport and HTTPS certificate as the bot, without
    // sending credentials, consuming updates or following external redirects.
    internal async Task ProbeAsync(CancellationToken cancel)
    {
        try
        {
            using var client=new HttpClient(CreateHandler()){Timeout=TimeSpan.FromSeconds(13)};
            using var response=await client.GetAsync("https://api.telegram.org/",HttpCompletionOption.ResponseHeadersRead,cancel)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is <200 or >=400)
                throw new NetworkBotException("network", status: (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (NetworkBotException) { throw; }
        catch (Exception error) { throw NetworkBotException.Transport(error); }
    }
}
