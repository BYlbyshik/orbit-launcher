using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static Orbit.TransportChecks;

namespace Orbit;

// No test in this file constructs a real HTTP handler, contacts a service,
// loads credentials, or uses the system clock for expiry and pacing.
static class NetworkBotChecks
{
    const long Self = 9100000001, Peer = 9100000002, Another = 9100000003;
    static readonly string Fake = Self + ":" + new string('_', 36);
    static readonly CancellationToken None = CancellationToken.None;

    sealed class Fixture : HttpMessageHandler
    {
        internal readonly List<(long Time, string Target, string Text)> Sends = new();
        internal readonly Queue<object> Received = new();
        internal long Time = 1806050525184, Next = 1, LastOffset;
        internal int Calls, Polls, Status;
        internal string Hook = "";
        internal bool Throw;
        internal Exception? Fault;
        internal Action? OnPoll;
        internal TaskCompletionSource? Hold, Started;
        internal NetworkBotClient Client() => new(Fake, this, () => Time, (ms, token) =>
        {
            token.ThrowIfCancellationRequested();
            Time += ms;
            return Task.CompletedTask;
        });

        static HttpResponseMessage Reply(object data, int code = 200) =>
            new((HttpStatusCode)code) { Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(data)) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            ++Calls;
            Verify(req.Method == HttpMethod.Post && req.RequestUri is
                { Scheme: "https", Host: "api.telegram.org", Query: "", Fragment: "" });
            if (Throw) throw new HttpRequestException("private-test-value " + Fake);
            if (Fault != null) throw Fault;
            if (Status != 0)
            {
                int code = Status;
                Status = 0;
                return Reply(new { ok = false, error_code = code, description = "private-test-value " + Fake,
                    parameters = new { retry_after = code == 429 ? 7 : 0 } }, code);
            }
            using var json = JsonDocument.Parse(await req.Content!.ReadAsByteArrayAsync(token));
            var body = json.RootElement;
            switch (req.RequestUri!.Segments[^1])
            {
                case "getMe":
                    return Reply(new { ok = true, result = new { id = Self, is_bot = true, username = "FixtureBot" } });
                case "getWebhookInfo":
                    return Reply(new { ok = true, result = new { url = Hook } });
                case "getUpdates":
                    ++Polls;
                    Verify(body.GetProperty("timeout").GetInt32() >= 20);
                    Verify(body.GetProperty("allowed_updates").GetRawText() == "[\"message\"]");
                    LastOffset = body.GetProperty("offset").GetInt64();
                    OnPoll?.Invoke();
                    var items = Received.Take(32).ToArray();
                    foreach (var _ in items) Received.Dequeue();
                    return Reply(new { ok = true, result = items });
                case "sendMessage":
                    var recipient = body.GetProperty("chat_id");
                    long id = recipient.ValueKind == JsonValueKind.String ? Peer : recipient.GetInt64();
                    var text = body.GetProperty("text").GetString()!;
                    Verify(text.Length <= 4096 && body.GetProperty("disable_notification").GetBoolean() &&
                        body.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean());
                    Sends.Add((Time, recipient.ToString(), text));
                    Started?.TrySetResult();
                    if (Hold != null) await Hold.Task.WaitAsync(token);
                    return Reply(new { ok = true, result = new { chat = new { type = "private", id } } });
                default: throw new InvalidOperationException();
            }
        }

        internal void Push(string text, long from = Peer, bool bot = true, long? chat = null,
            string type = "private", int age = 0, string username = "PeerBot")
        {
            Received.Enqueue(new { update_id = Next++, message = new { date = Time / 1000 - age, text,
                from = new { id = from, is_bot = bot, username }, chat = new { type, id = chat ?? from } } });
        }
    }

    static async Task Expect(string code, Func<Task> command, int seconds = 0, string contains = "")
    {
        try { await command(); }
        catch (NetworkBotException ex)
        {
            Verify(ex.Code == code && ex.RetryAfter == seconds && !ex.ToString().Contains(Fake) &&
                !ex.ToString().Contains("private-test-value") && ex.InnerException == null);
            foreach (var mode in new[]{"direct","system","socks5","private-test-value"})
            {
                string hint = ex.Explain(mode);
                Verify(hint.Length > 0 && hint.Contains(contains) && !hint.Contains(Fake) && !hint.Contains("private-test-value"));
            }
            return;
        }
        throw new InvalidOperationException();
    }

    internal static async Task Run()
    {
        Step("Local Bot API fixture: webhook and conflict refuse takeover, secrets omitted");
        var first = new Fixture { Hook = "https://example.invalid/private-test-value" };
        using (var bot = first.Client())
        {
            await Expect("unverified", () => bot.SendAsync(Peer, "ORBIT1.ABCD", None));
            await Expect("webhook", () => bot.VerifyAsync(None));
            await Expect("webhook", () => bot.PollAsync(new[] { Peer }, None));
            Verify(first.Calls == 2);
        }
        var conflict = new Fixture();
        using (var bot = conflict.Client())
        {
            Verify(await bot.VerifyAsync(None) == new NetworkBot(Self, "FixtureBot"));
            conflict.Status = 409;
            await Expect("conflict", () => bot.PollAsync(new[] { Peer }, None));
            await Expect("conflict", () => bot.SendAsync(Peer, "ORBIT1.ABCD", None));
            Verify(conflict.Calls == 3);
        }
        var throwing = new Fixture { Throw = true };
        using (var bot = throwing.Client()) await Expect("network", () => bot.VerifyAsync(None));
        Step("Safe bot diagnostics and verification stage order");
        await Expect("token", () => new NetworkBotClient("private-test-value", new Fixture()).VerifyAsync(None),
            contains: "Неверный формат");
        foreach (var (status,code) in new[]{(401,"token"), (403,"recipient"), (407,"protocol"), (502,"network")})
        {
            using var bot = new Fixture { Status=status }.Client();
            await Expect(code, () => bot.VerifyAsync(None), contains: $"HTTP {status}");
        }
        var limited = new Fixture {Status=429};
        using (var bot = limited.Client()) await Expect("rate", () => bot.VerifyAsync(None), 7, "7 с");
        foreach (var (failure,hint) in new (Exception,string)[] {
            (new TaskCanceledException("private-test-value"),"Время ожидания"),
            (new HttpRequestException(HttpRequestError.NameResolutionError, Fake),"DNS"),
            (new HttpRequestException(Fake,new SocketException((int)SocketError.ConnectionRefused)),"отклонено"),
            (new HttpRequestException(HttpRequestError.InvalidResponse, Fake),"некорректный"),
            (new HttpRequestException(HttpRequestError.SecureConnectionError, Fake),"TLS")
        })
        {
            using var bot = new Fixture { Fault=failure }.Client();
            await Expect("network", () => bot.VerifyAsync(None), contains: hint);
        }
        var stage = new Fixture();
        using (var bot = stage.Client())
        {
            int callbacks = 0;
            var context = SynchronizationContext.Current;
            await bot.VerifyAsync(None, () => {
                Verify(stage.Calls == 1 && SynchronizationContext.Current == context);
                callbacks++;
            });
            await bot.VerifyAsync(None, () => callbacks++);
            Verify(stage.Calls == 2 && callbacks == 1);
        }

        Step("Private verified peers only, update IDs and removal during long poll");
        var f = new Fixture();
        using var client = f.Client();
        await client.VerifyAsync(None);
        var allowed = new HashSet<long> { Peer, Another };
        const string shortText = "ORBIT1.VEVTVA==";
        f.Push(shortText, Self);
        f.Push(shortText, 10000000000);
        f.Push(shortText, bot: false);
        f.Push(shortText, chat: Another);
        f.Push(shortText, type: "group");
        f.Push(shortText, age: 181);
        f.Push("not an Orbit packet");
        f.Push(shortText, username: "ChangedBot");
        f.Push(shortText);
        var received = await client.PollAsync(allowed, None);
        Verify(received.Count == 1 && received[0].Sender == new NetworkBot(Peer, "ChangedBot") &&
            received[0].Text == shortText && !received[0].ToString().Contains(shortText));
        long expected = f.Next;
        f.Push(shortText, Another);
        f.OnPoll = () => allowed.Remove(Another);
        Verify((await client.PollAsync(allowed, None)).Count == 0 && f.LastOffset == expected && f.Sends.Count == 0);
        f.OnPoll = null;
        allowed.Add(Another);

        Step("96 KiB envelope, pinned numeric recipient, out-of-order assembly and replay guard");
        await Expect("size", () => client.SendAsync(Peer, "ORBIT1." + new string('A', 96 * 1024), None));
        await Expect("recipient", () => client.SendAsync("@FixtureBot", shortText, None));
        await Expect("invalid", () => client.SendAsync(Peer, "not-an-envelope", None));
        string payload = "ORBIT1." + new string('A', 96 * 1024 - 7);
        await Expect("recipient", () => client.SendAsync(new NetworkBot(Another,"PeerBot"),payload,None));
        Verify(f.Sends.Count==1);
        f.Sends.Clear();
        await client.SendAsync(new NetworkBot(Peer,"PeerBot"), payload, None);
        Verify(f.Sends.Count == 25 && f.Sends[0].Target == "@PeerBot" &&
            f.Sends.Skip(1).All(s => s.Target == Peer.ToString()));
        Verify(f.Sends.Zip(f.Sends.Skip(1), (a, b) => b.Time - a.Time).All(gap => gap >= 1000));
        foreach (var sent in f.Sends.AsEnumerable().Reverse().Skip(1)) f.Push(sent.Text);
        f.Push(f.Sends[0].Text);
        f.Push(f.Sends[^1].Text, Another);
        Verify((await client.PollAsync(allowed, None)).Count == 0);
        f.Push(f.Sends[^1].Text, username: "RenamedBot");
        received = await client.PollAsync(allowed, None);
        Verify(received.Count == 1 && received.Single().Text == payload && received[0].Sender.Username == "RenamedBot");
        foreach (var sent in f.Sends) f.Push(sent.Text);
        Verify((await client.PollAsync(allowed, None)).Count == 0);
        f.Time += 181000;
        foreach (var sent in f.Sends.SkipLast(1)) f.Push(sent.Text, Another);
        Verify((await client.PollAsync(allowed, None)).Count == 0);
        f.Push(f.Sends[^1].Text, Another);
        Verify((await client.PollAsync(allowed, None)).Single().Text == payload);

        Step("Conflicting parts and altered payloads cannot produce a message");
        string Alter(string text) => text[..^1] + (text[^1] == 'A' ? 'B' : 'A');
        f.Time += 181000;
        f.Push(f.Sends[0].Text);
        f.Push(Alter(f.Sends[0].Text));
        foreach (var sent in f.Sends.Skip(1)) f.Push(sent.Text);
        Verify((await client.PollAsync(allowed, None)).Count == 0);
        foreach (var sent in f.Sends.SkipLast(1)) f.Push(sent.Text, Another);
        f.Push(Alter(f.Sends[^1].Text), Another);
        Verify((await client.PollAsync(allowed, None)).Count == 0);

        Step("Server retry_after, FIFO send limit, cancelled job and no implicit replies");
        int calls = f.Calls;
        long before = f.Time;
        f.Status = 429;
        await Expect("rate", () => client.SendAsync(Peer, shortText, None), 7);
        await Expect("rate", () => client.PollAsync(allowed, None), 7);
        Verify(f.Calls == calls + 1);
        f.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = client.SendAsync(Peer, shortText, None);
        await f.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Verify(f.Sends[^1].Time >= before + 7000);
        using var cancel = new CancellationTokenSource();
        var dropped = client.SendAsync(Another, shortText, cancel.Token);
        cancel.Cancel();
        var queue = Enumerable.Range(0, 7).Select(i => client.SendAsync(Peer, "ORBIT1.AAA" + i, None)).ToArray();
        await Expect("busy", () => client.SendAsync(Peer, shortText, None));
        f.Hold.TrySetResult();
        await pending;
        await Task.WhenAll(queue);
        try { await dropped; throw new InvalidOperationException(); } catch (OperationCanceledException) { }
        Verify(f.Sends.Count == 33);
        Verify(f.Sends.TakeLast(7).Select(s => s.Text).SequenceEqual(Enumerable.Range(0, 7).Select(i => "ORBIT1.AAA" + i)));
    }
}
