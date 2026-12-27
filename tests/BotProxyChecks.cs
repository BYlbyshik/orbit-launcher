using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// All fixtures bind an ephemeral loopback port. No certificate goes into a
// system trust store. The target host is used solely for CONNECT and TLS SNI.
static class BotProxyChecks
{
    const string Host = "api.telegram.org";
    const string Password = "fixture-proxy-password";
    static readonly string Token = "9100000011:" + new string('_', 36);

    static void Check(bool success, string check)
    {
        if (!success) throw new InvalidOperationException(check);
    }

    static void NoSecrets(string text) => Check(!text.Contains(Token) && !text.Contains(Password) &&
        !text.Contains("orbit-test"), "A protected value was exposed");

    static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    static async Task<byte[]> Take(Stream stream, int n, CancellationToken ct)
    {
        var bytes = new byte[n];
        await stream.ReadExactlyAsync(bytes,ct);
        return bytes;
    }

    static async Task<string[]> Headers(Stream stream, CancellationToken ct)
    {
        var bytes = new byte[16384];
        for (int n=1;n<=bytes.Length;n++)
        {
            await stream.ReadExactlyAsync(bytes.AsMemory(n-1,1),ct);
            if (n>=4 && bytes.AsSpan(n-4,4).SequenceEqual("\r\n\r\n"u8))
                return Encoding.ASCII.GetString(bytes,0,n).Split("\r\n");
        }
        throw new InvalidDataException("Header overflow");
    }

    static string Header(string[] headers,string key) =>
        headers.Single(h=>h.StartsWith(key+":",StringComparison.OrdinalIgnoreCase))[(key.Length+1)..].Trim();

    enum Failure { None, Credentials, Connect, Certificate }

    static async Task Socks(NetworkStream stream,bool authenticate,CancellationToken ct,Failure failure=Failure.None)
    {
        var hello = await Take(stream,2,ct);
        var methods = await Take(stream,hello[1],ct);
        byte auth = authenticate ? (byte)2 : (byte)0;
        Check(hello[0]==5 && methods.Contains(auth),"Unexpected SOCKS5 authentication methods");
        await stream.WriteAsync(new byte[]{5,auth},ct);
        if (authenticate)
        {
            var user = await Take(stream,2,ct);
            Check(user[0]==1 && Encoding.UTF8.GetString(await Take(stream,user[1],ct))=="orbit-test","SOCKS5 username");
            var length = (await Take(stream,1,ct))[0];
            bool deny = failure == Failure.Credentials;
            Check(Encoding.UTF8.GetString(await Take(stream,length,ct))==Password,"SOCKS5 password");
            await stream.WriteAsync(new byte[]{1,deny?(byte)1:(byte)0},ct);
            if (deny) return;
        }
        var request = await Take(stream,5,ct);
        Check(request[0]==5 && request[1]==1 && request[2]==0 && request[3]==3,"Host must be resolved by proxy");
        Check(Encoding.ASCII.GetString(await Take(stream,request[4],ct))==Host,"CONNECT destination");
        var port = await Take(stream,2,ct);
        Check(port[0]==1 && port[1]==187,"CONNECT port");
        await stream.WriteAsync(new byte[]{5,failure==Failure.Connect?(byte)5:(byte)0,0,1,127,0,0,1,0,0},ct);
    }

    static async Task Telegram(Stream stream,X509Certificate2 certificate,CancellationToken ct)
    {
        using var tls = new SslStream(stream,true);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{ServerCertificate=certificate},ct);
        Check(tls.TargetHostName==Host,"Missing Telegram TLS server name");
        foreach (var method in new[]{"getMe","getWebhookInfo","getUpdates","sendMessage"})
        {
            var headers = await Headers(tls,ct);
            Check(headers[0]=="POST /bot"+Token+"/"+method+" HTTP/1.1" && Header(headers,"Host")==Host,
                "Unexpected request inside TLS");
            NoSecrets(string.Join('\n',headers.Skip(1)));
            Check(!headers.Any(h=>h.StartsWith("Proxy-Authorization:",StringComparison.OrdinalIgnoreCase)),
                "Proxy authentication must not be forwarded to the API");
            var size = int.Parse(Header(headers,"Content-Length"));
            Check(size is >0 and <=16384,"Body size");
            using var json = JsonDocument.Parse(await Take(tls,size,ct));
            if (method=="sendMessage")
                Check(json.RootElement.GetProperty("text").GetString()=="ORBIT1.ABCD" &&
                    json.RootElement.GetProperty("chat_id").GetInt64()==92,"Send body");
            if (method=="getUpdates")
                Check(json.RootElement.GetProperty("allowed_updates")[0].GetString()=="message","Poll request");
            object result = method switch
            {
                "getMe" => new { id=91, is_bot=true, username="TestOrbitBot" },
                "getWebhookInfo" => new { url="" },
                "getUpdates" => new[] {new {update_id=7,message=new {
                    chat=new {id=92,type="private"},from=new {id=92,is_bot=true,username="PeerTestBot"},
                    date=DateTimeOffset.UtcNow.ToUnixTimeSeconds(),text="ORBIT1.EFGH"
                }}},
                _ => new { chat=new {id=92,type="private"} }
            };
            var body = JsonSerializer.SerializeToUtf8Bytes(new { ok=true,result });
            var response = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: "+body.Length+"\r\n\r\n";
            await tls.WriteAsync(Encoding.ASCII.GetBytes(response),ct);
            await tls.WriteAsync(body,ct);
        }
    }

    static async Task TestProxy(bool authenticated,X509Certificate2 certificate)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct=limit.Token;
        using var proxy=Listen();
        var address="socks5://"+proxy.LocalEndpoint;
        var config=new NetworkBotProxy {Mode="socks5",Address=address,
            User=authenticated?"orbit-test":"",Password=authenticated?Password:""};
        NoSecrets(config.ToString());
        using var handler=config.CreateHandler();
        var destination = new Uri("https://"+Host+"/");
        Check(!handler.AllowAutoRedirect && !handler.UseCookies,"Redirects and cookies must be disabled");
        Check(handler.UseProxy && handler.Proxy?.GetProxy(destination)==new Uri(address) &&
                !handler.Proxy.IsBypassed(destination),
            "Refusing an unexpected route");
        Check(handler.SslOptions.RemoteCertificateValidationCallback==null,"Production must validate TLS certificates");
        // Only this disposable handler accepts the exact test certificate.
        handler.SslOptions.RemoteCertificateValidationCallback=(_,cert,_,errors)=>
            errors==SslPolicyErrors.RemoteCertificateChainErrors && certificate.Equals(cert);
        using var bot=new NetworkBotClient(Token,handler);
        async Task Client()
        {
            var identity=await bot.VerifyAsync(ct);
            Check(identity.Id==91,"Bot identity");
            var received=(await bot.PollAsync([92],ct)).Single();
            Check(received.Sender.Id==92 && received.Text=="ORBIT1.EFGH","Poll");
            await bot.SendAsync(92,"ORBIT1.ABCD",ct);
        }
        var client=Client();
        using var connection=await proxy.AcceptTcpClientAsync(ct);
        var stream=connection.GetStream();
        await Socks(stream,authenticated,ct);
        await Task.WhenAll(Telegram(stream,certificate,ct),client);
        Console.WriteLine("PASS SOCKS5 "+(authenticated?"with credentials":"without credentials")+
            " · remote DNS, real TLS, verify, poll and send");
    }

    static async Task RejectSocks(Failure failure,X509Certificate2 certificate)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var proxy=Listen();
        var config=new NetworkBotProxy {Mode="socks5",Address=proxy.LocalEndpoint.ToString()!,
            User="orbit-test",Password=Password};
        using var bot=new NetworkBotClient(Token,config.CreateHandler());
        var verify=bot.VerifyAsync(limit.Token);
        using var connection=await proxy.AcceptTcpClientAsync(limit.Token);
        var stream=connection.GetStream();
        await Socks(stream,true,limit.Token,failure);
        if (failure==Failure.Certificate)
        {
            // Use an ordinary handler here. An untrusted TLS endpoint must
            // never receive a Bot API request, even on a working proxy.
            using var tls=new SslStream(stream,true);
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{ServerCertificate=certificate},limit.Token);
                Check(await tls.ReadAsync(new byte[1],limit.Token)==0,"Unexpected HTTPS payload");
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException) {}
        }
        try {await verify;}
        catch (NetworkBotException e)
        {
            NoSecrets(e.ToString());
            string diagnostic=e.Explain(config.Mode);
            NoSecrets(diagnostic);
            Check(diagnostic.Contains(failure==Failure.Certificate?"TLS":"SOCKS5") &&
                !diagnostic.Contains(config.Address) && !diagnostic.Contains(Host),"Unexpected proxy diagnostic");
            Check(e.Code=="network" && e.InnerException==null,"Invalid error code");
            Console.WriteLine("PASS SOCKS5 rejected failure · "+failure);
            return;
        }
        throw new InvalidOperationException("Failed to reject invalid proxy or certificate");
    }

    static async Task CheckProbe()
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var proxy=Listen();
        var config=new NetworkBotProxy {Mode="socks5",Address=proxy.LocalEndpoint.ToString()!,
            User="orbit-test",Password=Password};
        var task=config.ProbeAsync(limit.Token);
        using var connection=await proxy.AcceptTcpClientAsync(limit.Token);
        await Socks(connection.GetStream(),true,limit.Token,Failure.Credentials);
        try { await task; }
        catch (NetworkBotException e)
        {
            string message=e.Explain(config.Mode);
            NoSecrets(message);
            Check(message.Contains("SOCKS5") && !message.Contains(config.Address),"Missing SOCKS5 hint");
            Console.WriteLine("PASS Probe reports a safe SOCKS5 error");
            return;
        }
        throw new InvalidOperationException("Failed to report proxy probe error");
    }

    static async Task CheckCancellation(bool tls)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        using var proxy=Listen();
        var config=new NetworkBotProxy {Mode="socks5",Address=proxy.LocalEndpoint.ToString()!};
        using var client=new NetworkBotClient(Token,config.CreateHandler());
        var verify=client.VerifyAsync(cancel.Token);
        using var connection=await proxy.AcceptTcpClientAsync(limit.Token);
        var stream=connection.GetStream();
        if (tls)
        {
            await Socks(stream,false,limit.Token);
            Check((await Take(stream,1,limit.Token))[0]==22,"Expected TLS handshake");
        }
        else Check((await Take(stream,1,limit.Token))[0]==5,"Expected SOCKS5 handshake");
        cancel.Cancel();
        try {await verify.WaitAsync(TimeSpan.FromSeconds(3));}
        catch (OperationCanceledException) when (!limit.IsCancellationRequested)
        {
            Console.WriteLine("PASS Cancellation during "+(tls?"TLS":"SOCKS5")+" negotiation");
            return;
        }
        throw new InvalidOperationException("Failed to cancel pending connection");
    }

    static void CheckOptions()
    {
        using var system=new NetworkBotProxy().CreateHandler();
        using var direct=new NetworkBotProxy {Mode="direct"}.CreateHandler();
        Check(system.UseProxy && system.Proxy==null && !direct.UseProxy,"Default and direct modes");
        var socks=new NetworkBotProxy {Mode="socks5",Address="127.0.0.1:1080"};
        Check(socks.TryNormalize(out var normalized,out _) && normalized.Address=="socks5://127.0.0.1:1080","Host and port");
        var login=socks with {User="orbit-test",Password=Password};
        foreach (var mode in new[]{"direct","system"})
        {
            Check((login with {Mode=mode}).TryNormalize(out var clean,out _) && clean.Mode==mode &&
                clean.Address=="" && clean.User=="" && clean.Password=="","Failed to clear unused credentials");
        }
        Check((socks with {Address="[::1]:9050"}).TryNormalize(out _,out _),"IPv6 proxy");
        Check((login with {Password=new string('x',255)}).TryNormalize(out _,out _),"Maximum password length");
        foreach (var invalid in new[]{socks with {Address="127.0.0.1"},socks with {Password=Password},
            socks with {User="orbit-test"},login with {User=new string('я',128)},
            login with {Password=new string('x',256)},login with {Password="bad\r\n"},
            socks with {Address="socks5://127.0.0.1:80/path"},socks with {Address="127.0.0.1:65536"},
            socks with {Address="127.0.0.1:0"},socks with {Address="127.0.0.1:1080#fragment"},
            socks with {Address="socks5://orbit-test:"+Password+"@127.0.0.1:9050"},
            socks with {Address="127.0.0.1:9050?key="+Password},socks with {Address="https://127.0.0.1:1080"},
            login with {Mode=""},login with {Mode="unsupported"}})
        {
            Check(!invalid.TryNormalize(out _,out var reason) && reason.Length>0,"Invalid route accepted");
            NoSecrets(reason);
            try {using var ignored=invalid.CreateHandler();}
            catch (NetworkBotException error) when (error.Code=="proxy") {NoSecrets(error.ToString());continue;}
            throw new InvalidOperationException("Invalid route accepted");
        }
        Console.WriteLine("PASS Defaults, validation and redaction");
    }

    static async Task Main()
    {
        CheckOptions();
        await CheckProbe();
        using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request=new CertificateRequest("CN="+Host,key,HashAlgorithmName.SHA256);
        var names=new SubjectAlternativeNameBuilder();
        names.AddDnsName(Host);
        request.CertificateExtensions.Add(names.Build());
        using var temporary=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddHours(1));
        // Windows Schannel needs a temporary key container. Release it at
        // disposal, without installing the test certificate or trusting it globally.
        using var certificate=new X509Certificate2(temporary.Export(X509ContentType.Pfx));
        foreach (bool authenticated in new[]{false,true}) await TestProxy(authenticated,certificate);
        foreach (var failure in new[]{Failure.Credentials,Failure.Connect,Failure.Certificate})
            await RejectSocks(failure,certificate);
        await CheckCancellation(false);
        await CheckCancellation(true);
    }
}
