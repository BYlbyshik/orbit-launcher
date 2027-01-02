using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Orbit;

internal sealed record NetworkBot(long Id, string Username)
{
    public override string ToString() => nameof(NetworkBot);
}

internal sealed record NetworkBotMessage(NetworkBot Sender, string Text)
{
    public override string ToString() => nameof(NetworkBotMessage);
}

// Do not propagate Bot API bodies, webhook addresses or HttpClient exceptions:
// request URLs contain the credential, and responses can echo the original data.
internal sealed class NetworkBotException : Exception
{
    internal string Code { get; }
    internal int RetryAfter { get; }
    internal enum Failure { None, TokenFormat, Timeout, Dns, Refused, Offline, Proxy, Tls, Response, Rejected }
    readonly Failure cause;
    readonly int http;

    internal NetworkBotException(string code, int retryAfter = 0, int status = 0, Failure cause = Failure.None) : base(code)
    {
        Code = code;
        RetryAfter = retryAfter;
        http = status is >= 300 and <= 599 ? status : 0;
        this.cause = cause;
    }

    // Keep only typed categories. Even inner exception messages can contain
    // the full request URL, proxy username or a server-controlled string.
    internal static NetworkBotException Transport(Exception error)
    {
        int status = error is HttpRequestException { StatusCode: { } code } ? (int)code : 0;
        for (Exception? e = error; e != null; e = e.InnerException)
        {
            Failure cause = e switch
            {
                TimeoutException or OperationCanceledException or SocketException { SocketErrorCode: SocketError.TimedOut }
                    => Failure.Timeout,
                HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } or
                SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }
                    => Failure.Dns,
                SocketException { SocketErrorCode: SocketError.ConnectionRefused } => Failure.Refused,
                SocketException { SocketErrorCode: SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.HostUnreachable }
                    => Failure.Offline,
                AuthenticationException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
                    => Failure.Tls,
                HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } => Failure.Proxy,
                HttpRequestException { HttpRequestError: HttpRequestError.InvalidResponse or HttpRequestError.ConfigurationLimitExceeded }
                    => Failure.Response,
                _ => Failure.None
            };
            if (cause != Failure.None) return new("network", status: status, cause: cause);
        }
        return new("network", status: status);
    }

    // Error codes may have originated in a server response. Keep only the
    // categories understood by the client, never the API text or its URL.
    internal string DiagnosticReason => cause switch
    {
        Failure.TokenFormat => "token-format", Failure.Timeout => "timeout", Failure.Dns => "dns",
        Failure.Refused => "refused", Failure.Offline => "offline", Failure.Proxy => "proxy",
        Failure.Tls => "tls", Failure.Response => "response", Failure.Rejected => "rejected",
        _ => Code switch
        {
            "token" => "unauthorized", "conflict" => "conflict", "rate" => "rate-limited",
            "blocked" => "blocked", "recipient" => "recipient", "protocol" => "protocol",
            "webhook" => "webhook-active", "network" => "network", "busy" => "busy", _ => "failed"
        }
    };
    internal int DiagnosticStatus => http;

    internal string Explain(string mode)
    {
        string prefix = http == 0 ? "" : $"HTTP {http}. ";
        string route = mode switch
        {
            "socks5" => "Проверьте адрес, порт и данные для входа в SOCKS5.",
            "system" => "Проверьте подключение и системный прокси Windows.",
            _ => "Проверьте доступ к Telegram или выберите прокси."
        };
        if (http == 407) return prefix + "Прокси требует авторизации. Проверьте логин и пароль.";
        if (cause != Failure.None) return prefix + (cause switch
        {
            Failure.TokenFormat => "Неверный формат токена. Скопируйте его целиком из BotFather.",
            Failure.Timeout => "Время ожидания истекло. " + route,
            Failure.Dns => "DNS не смог определить адрес. " + route,
            Failure.Refused => "Соединение отклонено. " + route,
            Failure.Offline => "Сеть недоступна. Проверьте подключение к интернету.",
            Failure.Tls => "Не удалось установить защищённое соединение TLS. Проверьте дату, время и сертификаты Windows.",
            Failure.Proxy => "Прокси не установил соединение с Telegram. " + route,
            Failure.Rejected => "Запрос отклонён. " + route,
            _ => "Получен некорректный ответ. " + route
        });
        return prefix + (Code switch
        {
            "token" => "Telegram отклонил токен. Проверьте его в BotFather.",
            "unverified" => "Бот ещё не проверен. Сначала подключите его.",
            "webhook" => "У бота включён webhook. Создайте отдельного бота для Orbit.",
            "conflict" => "Другой клиент уже получает сообщения бота. Закройте его или подключите отдельного бота.",
            "rate" when RetryAfter > 0 => $"Telegram ограничил запросы. Повторите через {RetryAfter} с.",
            "rate" => "Слишком много запросов. Повторите позже.",
            "proxy" => "Проверьте адрес, порт и параметры прокси Telegram.",
            "blocked" or "recipient" => "Проверьте имя бота друга и режим Bot-to-Bot у обоих участников.",
            "busy" => "Бот занят. Подождите несколько секунд и повторите.",
            "size" => "Слишком большой пакет. Используйте код восстановления.",
            "invalid" => "Некорректный пакет координации. Повторите подключение.",
            _ when http >= 500 => "Сервис временно недоступен. Повторите позже.",
            _ when http >= 400 => "Запрос отклонён. " + route,
            "protocol" => "Получен некорректный ответ от Telegram. " + route,
            _ => "Нет ответа от Telegram. " + route
        });
    }
}

internal sealed class NetworkBotClient : IDisposable
{
    const int MaxText = 96 * 1024, Part = 4000, MaxParts = (MaxText + Part - 1) / Part;
    const long Lifetime = 180_000;
    const string Prefix = "ORBIT1.", Fragment = "ORBIT1.F.";
    readonly HttpClient http;
    readonly string endpoint;
    readonly Func<long> now;
    readonly Func<int, CancellationToken, Task> delay;
    readonly CancellationTokenSource lifetime = new();
    readonly Channel<Outgoing> queue = Channel.CreateBounded<Outgoing>(new BoundedChannelOptions(8)
    {
        SingleReader = true, AllowSynchronousContinuations = false
    });
    readonly Dictionary<(long Sender, string Hash), Partial> assembling = new();
    readonly Dictionary<(long Sender, string Hash), long> seen = new();
    readonly Dictionary<long, (long Start, int Count)> rates = new();
    volatile NetworkBot? identity;
    volatile string? blocked;
    int disposed, polling, verifying;
    long after, offset, nextPoll, nextSend;

    sealed class Outgoing(object target, string text, long until, CancellationToken token)
    {
        internal readonly object Target = target;
        internal readonly string Text = text;
        internal readonly long Until = until;
        internal readonly CancellationToken Token = token;
        internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    sealed class Partial(int count, long until)
    {
        internal readonly string?[] Pieces = new string?[count];
        internal long Until = until;
        internal int Have;
    }

    internal NetworkBotClient(string token) : this(token, new NetworkBotProxy().CreateHandler()) { }

    internal NetworkBotClient(string token, HttpMessageHandler handler, Func<long>? clock = null,
        Func<int, CancellationToken, Task>? wait = null)
    {
        int split = token?.IndexOf(':') ?? -1;
        if (token is null || split is < 1 or > 16 || token.Length - split - 1 is < 20 or > 128 ||
            !token[..split].All(char.IsAsciiDigit) ||
            !token[(split + 1)..].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        {
            handler.Dispose();
            throw new NetworkBotException("token", cause: NetworkBotException.Failure.TokenFormat);
        }
        endpoint = "https://api.telegram.org/bot" + token + "/";
        now = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        delay = wait ?? Task.Delay;
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(40), MaxResponseContentBufferSize = 1024 * 1024 };
        _ = SendLoop();
    }

    static bool ValidId(long id) => id is > 0 and < (1L << 52);
    static bool Username(string value) => value.Length is >= 5 and <= 32 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    static bool Body(string text) => text.Length > Prefix.Length && text.Length <= MaxText &&
        text.StartsWith(Prefix, StringComparison.Ordinal) && Base64Characters(text.AsSpan(Prefix.Length));
    static bool Base64Characters(ReadOnlySpan<char> value)
    {
        foreach (char c in value) if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '/' or '=')) return false;
        return true;
    }
    static string Fingerprint(string text) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(text)), 0, 16);

    static JsonElement Child(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;
    static string Str(JsonElement item, string key) =>
        Child(item, key) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";
    static long Num(JsonElement item, string key) =>
        Child(item, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out long n) ? n : -1;
    static bool Flag(JsonElement item, string key) => Child(item, key).ValueKind == JsonValueKind.True;
    static NetworkBot? Bot(JsonElement node)
    {
        long id = Num(node, "id");
        string user = Str(node, "username");
        return ValidId(id) && Flag(node, "is_bot") && (user.Length == 0 || Username(user)) ? new(id, user) : null;
    }

    void Available(bool verified = true)
    {
        if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(NetworkBotClient));
        if (blocked is { } problem) throw new NetworkBotException(problem);
        if (verified && identity == null) throw new NetworkBotException("unverified");
    }

    NetworkBotException Error(long code, long retry, int status, string method)
    {
        if (code == 409) return new NetworkBotException(blocked = "conflict", status: status);
        if (code == 401) return new NetworkBotException(blocked = "token", status: status);
        if (code == 429 || retry > 0)
        {
            int seconds = (int)Math.Clamp(retry > 0 ? retry : 5, 1, int.MaxValue);
            long end = now() + seconds * 1000L;
            long previous;
            do { previous = Interlocked.Read(ref after); }
            while (end > previous && Interlocked.CompareExchange(ref after, end, previous) != previous);
            return new NetworkBotException("rate", seconds, status);
        }
        if (code is 400 or 403) return new NetworkBotException("recipient", status: status,
            cause: method == "sendMessage" ? NetworkBotException.Failure.None : NetworkBotException.Failure.Rejected);
        return new NetworkBotException(code >= 500 ? "network" : "protocol", status: status);
    }

    async Task<JsonElement> Request(string method, object payload, CancellationToken token)
    {
        Available(false);
        token.ThrowIfCancellationRequested();
        long pause = Interlocked.Read(ref after) - now();
        if (pause > 0) throw new NetworkBotException("rate", (int)((pause + 999) / 1000));
        try
        {
            using var body = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
            body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var check = method is "getMe" or "getWebhookInfo" ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
            check?.CancelAfter(TimeSpan.FromSeconds(15));
            var requestToken = check?.Token ?? token;
            using var response = await http.PostAsync(endpoint + method, body, requestToken).ConfigureAwait(false);
            byte[] bytes = await response.Content.ReadAsByteArrayAsync(requestToken).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            JsonDocument json;
            try { json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 }); }
            catch (JsonException) { throw Error(status, -1, status, method); }
            using (json)
            {
                JsonElement root = json.RootElement;
                if (!response.IsSuccessStatusCode || !Flag(root, "ok"))
                {
                    long code = Num(root, "error_code");
                    if (!response.IsSuccessStatusCode || code <= 0) code = (int)response.StatusCode;
                    throw Error(code, Num(Child(root, "parameters"), "retry_after"), status, method);
                }
                var result = Child(root, "result");
                if (result.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                    throw new NetworkBotException("protocol");
                return result.Clone();
            }
        }
        catch (NetworkBotException) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested || lifetime.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (Exception error) { throw NetworkBotException.Transport(error); }
    }

    internal async Task<NetworkBot> VerifyAsync(CancellationToken token, Action? checkingWebhook = null)
    {
        Available(false);
        if (Interlocked.Exchange(ref verifying, 1) != 0) throw new NetworkBotException("busy");
        try
        {
            if (identity is { } known) return known;
            var bot = Bot(await Request("getMe", new { }, token));
            if (bot is null || bot.Username.Length == 0)
                throw new NetworkBotException("token", cause: NetworkBotException.Failure.Response);
            token.ThrowIfCancellationRequested();
            checkingWebhook?.Invoke();
            var hook = await Request("getWebhookInfo", new { }, token).ConfigureAwait(false);
            if (Child(hook, "url").ValueKind != JsonValueKind.String) throw new NetworkBotException("protocol");
            if (Str(hook, "url").Length != 0) throw new NetworkBotException(blocked = "webhook");
            return identity = bot;
        }
        finally { Volatile.Write(ref verifying, 0); }
    }

    internal Task SendAsync(NetworkBot peer, string text, CancellationToken token)
    {
        Available();
        if (!ValidId(peer.Id) || peer.Id == identity!.Id || !Username(peer.Username) ||
            peer.Username.Equals(identity.Username, StringComparison.OrdinalIgnoreCase))
            throw new NetworkBotException("recipient");
        return Enqueue(peer, text, token);
    }

    internal Task SendAsync(string username, string text, CancellationToken token)
    {
        Available();
        if (username.StartsWith('@')) username = username[1..];
        if (!Username(username) || username.Equals(identity!.Username, StringComparison.OrdinalIgnoreCase))
            throw new NetworkBotException("recipient");
        return Enqueue("@" + username, text, token);
    }

    internal Task SendAsync(long peerId, string text, CancellationToken token)
    {
        Available();
        if (!ValidId(peerId) || peerId == identity!.Id) throw new NetworkBotException("recipient");
        return Enqueue(peerId, text, token);
    }

    async Task Enqueue(object target, string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (text.Length > MaxText) throw new NetworkBotException("size");
        if (!Body(text)) throw new NetworkBotException("invalid");
        var job = new Outgoing(target, text, now() + Lifetime, token);
        if (!queue.Writer.TryWrite(job)) throw new NetworkBotException("busy");
        await job.Completion.Task.WaitAsync(token).ConfigureAwait(false);
    }

    async Task SendLoop()
    {
        await foreach (var job in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                using var scope = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, job.Token);
                await Send(job, scope.Token).ConfigureAwait(false);
                job.Completion.TrySetResult();
            }
            catch (OperationCanceledException) { job.Completion.TrySetCanceled(); }
            catch (NetworkBotException error) { job.Completion.TrySetException(error); }
            catch (Exception) { job.Completion.TrySetException(new NetworkBotException("network")); }
        }
    }

    async Task Send(Outgoing job, CancellationToken token)
    {
        var expectedBot = job.Target as NetworkBot;
        object target = expectedBot == null ? job.Target : "@" + expectedBot.Username;
        int count = (job.Text.Length + Part - 1) / Part;
        string hash = count > 1 ? Fingerprint(job.Text) : "";
        for (int i = 0; i < count; ++i)
        {
            token.ThrowIfCancellationRequested();
            long start = Math.Max(nextSend, Interlocked.Read(ref after));
            if (start >= job.Until || now() >= job.Until)
                throw new NetworkBotException("rate", (int)Math.Clamp((start - now() + 999) / 1000, 1, int.MaxValue));
            int wait = (int)Math.Clamp(start - now(), 0, Lifetime);
            if (wait > 0) await delay(wait, token).ConfigureAwait(false);
            if (now() >= job.Until) throw new NetworkBotException("rate", 1);
            string text = count == 1 ? job.Text : FormattableString.Invariant(
                $"{Fragment}{hash}.{i}.{count}.{job.Text.Substring(i * Part, Math.Min(Part, job.Text.Length - i * Part))}");
            nextSend = now() + 1050;
            var sent = await Request("sendMessage", new
            {
                chat_id = target, text, disable_notification = true, protect_content = true,
                link_preview_options = new { is_disabled = true }
            }, token).ConfigureAwait(false);
            var chat = Child(sent, "chat");
            long id = Num(chat, "id");
            if (!ValidId(id) || id == identity!.Id || Str(chat, "type") != "private" ||
                (expectedBot != null && id != expectedBot.Id) ||
                (target is long expected && id != expected)) throw new NetworkBotException("recipient");
            // Resolve @username only once. A renamed account must not redirect
            // the remaining fragments of the same transmission.
            target = id;
        }
    }

    static HashSet<long> Allowed(IReadOnlyCollection<long> ids)
    {
        var result = new HashSet<long>();
        try
        {
            foreach (long id in ids)
            {
                if (ValidId(id)) result.Add(id);
                if (result.Count > 256) throw new NetworkBotException("invalid");
            }
        }
        catch (InvalidOperationException) { result.Clear(); }
        return result;
    }

    internal async Task<IReadOnlyList<NetworkBotMessage>> PollAsync(IReadOnlyCollection<long> peerIds, CancellationToken token)
    {
        Available();
        if (Interlocked.Exchange(ref polling, 1) != 0) throw new NetworkBotException("busy");
        try
        {
            var allowed = Allowed(peerIds);
            Cleanup(allowed);
            using var scope = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
            int wait = (int)Math.Clamp(nextPoll - now(), 0, 1000);
            if (wait > 0 || allowed.Count == 0)
                await delay(allowed.Count == 0 ? 1000 : wait, scope.Token).ConfigureAwait(false);
            if (allowed.Count == 0) return Array.Empty<NetworkBotMessage>();
            nextPoll = now() + 250;
            var updates = await Request("getUpdates", new
            {
                offset, limit = 32, timeout = 25, allowed_updates = new[] { "message" }
            }, scope.Token).ConfigureAwait(false);
            if (updates.ValueKind != JsonValueKind.Array || updates.GetArrayLength() > 32)
                throw new NetworkBotException("protocol");
            scope.Token.ThrowIfCancellationRequested();
            allowed.IntersectWith(Allowed(peerIds));
            Cleanup(allowed);
            var messages = new List<NetworkBotMessage>();
            foreach (var item in updates.EnumerateArray())
            {
                long id = Num(item, "update_id");
                if (id < offset || id > int.MaxValue) continue;
                offset = id + 1;
                var m = Child(item, "message");
                var chat = Child(m, "chat");
                long date = Num(m, "date");
                long time = now();
                if (date < 1 || date > time / 1000 + 30 || date * 1000 <= time - Lifetime ||
                    Str(chat, "type") != "private" || Bot(Child(m, "from")) is not { } sender ||
                    sender.Id != Num(chat, "id") || !allowed.Contains(sender.Id) || sender.Id == identity!.Id ||
                    Child(m, "forward_origin").ValueKind != JsonValueKind.Undefined ||
                    Child(m, "business_connection_id").ValueKind != JsonValueKind.Undefined ||
                    Child(m, "via_bot").ValueKind != JsonValueKind.Undefined ||
                    Child(m, "sender_chat").ValueKind != JsonValueKind.Undefined) continue;
                string text = Str(m, "text");
                if (!text.StartsWith(Prefix, StringComparison.Ordinal) || text.Length > 4096) continue;
                var rate = rates.GetValueOrDefault(sender.Id);
                if (time - rate.Start >= 60_000) rate = (time, 0);
                if (rate.Count >= 64) continue;
                rates[sender.Id] = (rate.Start, rate.Count + 1);
                string? full = Receive(sender.Id, text, Math.Min(time, date * 1000) + Lifetime);
                if (full != null) messages.Add(new NetworkBotMessage(sender, full));
            }
            return messages;
        }
        finally { Volatile.Write(ref polling, 0); }
    }

    void Cleanup(HashSet<long> allowed)
    {
        long t = now();
        foreach (var entry in assembling.ToArray())
            if (entry.Value.Until <= t || !allowed.Contains(entry.Key.Sender)) assembling.Remove(entry.Key);
        foreach (var entry in seen.ToArray())
            if (entry.Value <= t) seen.Remove(entry.Key);
        foreach (var entry in rates.ToArray())
            if (entry.Value.Start + 60_000 <= t || !allowed.Contains(entry.Key)) rates.Remove(entry.Key);
    }

    // The fingerprint is for reassembly and replay suppression, not identity.
    // The caller must independently verify the complete ORBIT1 envelope.
    string? Receive(long sender, string text, long expires)
    {
        if (seen.Count >= 4096) return null;
        if (!text.StartsWith(Fragment, StringComparison.Ordinal))
        {
            if (!Body(text) || !seen.TryAdd((sender, Fingerprint(text)), now() + Lifetime)) return null;
            return text;
        }
        string[] f = text[Fragment.Length..].Split('.', 4);
        if (f.Length != 4 || f[0].Length != 32 || !f[0].All(Uri.IsHexDigit) ||
            !int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            !int.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
            count is < 2 or > MaxParts || index < 0 || index >= count ||
            f[3].Length is 0 or > Part || (index < count - 1 && f[3].Length != Part) ||
            index * Part + f[3].Length > MaxText ||
            (index == 0 ? !Body(f[3]) : !Base64Characters(f[3]))) return null;
        var key = (sender, f[0].ToUpperInvariant());
        if (seen.ContainsKey(key)) return null;
        if (!assembling.TryGetValue(key, out var assembly))
        {
            if (assembling.Count >= 16 || assembling.Keys.Count(k => k.Sender == sender) >= 2) return null;
            assembling[key] = assembly = new Partial(count, expires);
        }
        assembly.Until = Math.Min(assembly.Until, expires);
        if (assembly.Pieces.Length != count ||
            (assembly.Pieces[index] is { } previous && previous != f[3]))
        {
            assembling.Remove(key);
            seen[key] = now() + Lifetime;
            return null;
        }
        if (assembly.Pieces[index] is not null) return null;
        assembly.Pieces[index] = f[3];
        if (++assembly.Have != count) return null;
        assembling.Remove(key);
        seen[key] = now() + Lifetime;
        string result = string.Concat(assembly.Pieces);
        return Body(result) && Fingerprint(result) == key.Item2 ? result : null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        queue.Writer.TryComplete();
        lifetime.Cancel();
        http.Dispose();
    }
}
