using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace Orbit;

static partial class CoordinationChecks
{
    // Two real group processes. Only the authenticated contact transport is
    // simulated: it knows the sender ID and forwards the payload unchanged.
    static async Task LanResumeCheck(string image, string path)
    {
        Stage("Approve one chat-only contact on both hosts, without Telegram or an adapter");
        int botRequests = requests;
        using var a = new Side(image, path, 0);
        using var b = new Side(image, path, 1);
        Side[] online = [a, b];
        var routes = new Dictionary<Side, NetworkLanResume>();
        var queue = new Queue<(Side Recipient, string Sender, string Payload)>();
        var actions = new List<(Side Source, string Action)>();
        var blocked = new HashSet<Side>();
        int offline = 0, delivered = 0, denied = 0;
        bool invalid = false;
        static GroupMember Edge(Side d) => d.Status.Members.Single();
        static bool Linked(Side d) => d.Status.Pending == null && d.Status.Members is
            [{ Approved: true, Linked: true, Allowed: false, Active: false, Ticket.Length: > 0 }];

        async Task Poll()
        {
            await Task.Delay(110);
            foreach (var side in online)
            {
                await side.Command();
                Check(!side.Status.Ready && !side.Status.Active && !side.Coordinator.Enabled &&
                    side.Status.Members.All(m => !m.Allowed && !m.Active));
                if (routes.TryGetValue(side, out var route)) route.Update(side.Status);
            }
            // Defer responses until the next turn, as on a real contact link.
            int batch = queue.Count;
            while (batch-- > 0)
            {
                var (to, sender, payload) = queue.Dequeue();
                routes[to].Receive(sender, payload);
                delivered++;
                if (blocked.Contains(to)) denied++;
            }
            Check(!invalid && requests == botRequests);
        }
        async Task Until(Func<bool> done, int seconds = 22)
        {
            var watch = Stopwatch.StartNew();
            while (!done())
            {
                if (watch.Elapsed.TotalSeconds > seconds)
                {
                    Console.WriteLine("LAN resume timeout: {0}/{1}, sent {2}, commands {3}",
                        a.Status.Pending?.Stage ?? "-", b.Status.Pending?.Stage ?? "-", delivered, actions.Count);
                    throw new TimeoutException();
                }
                await Poll();
            }
        }

        await a.Start();
        await b.Start();
        await a.Command("create");
        await a.Command("offer");
        await Until(() => a.Status.Pending?.Stage == "offer");
        await b.Command("answer", a.Status.Pending!.Code);
        await Until(() => b.Status.Pending?.Stage == "answer");
        await a.Command("finish", b.Status.Pending!.Code, ticket: a.Status.Pending!.Ticket);
        await Until(() => online.All(s => s.Status.Pending is { Stage: "verify", Capable: true }));
        Check(a.Status.Pending!.Verify == b.Status.Pending!.Verify);
        await a.Progress("confirm");
        await b.Progress("confirm");
        await Until(() => online.All(s => s.Status.Pending?.Stage == "allow"));
        await a.Progress("allow-chat");
        await b.Progress("allow-chat");
        await Until(() => online.All(Linked));
        var identities = online.ToDictionary(s => s, s => s.Status.Self);
        var tickets = online.ToDictionary(s => s, s => Edge(s).Ticket);
        string room = a.Status.Room;
        var (leader, friend) = string.CompareOrdinal(a.Status.Self, b.Status.Self) < 0 ? (a, b) : (b, a);

        async Task Restart(Side side)
        {
            var other = side == a ? b : a;
            string peer = identities[other];
            await side.Start();
            Check(side.Status.Self == identities[side] && side.Status.Room == room && side.Status.Pending == null);
            Check(Edge(side) is { Approved: true, Linked: false, Allowed: false } && Edge(side).ID == peer);
            routes[side] = new NetworkLanResume(
                (action, code, member, ticket, session) =>
                {
                    actions.Add((side, action));
                    if (member != peer || blocked.Contains(side) ||
                        action is not ("offer" or "answer" or "finish" or "confirm" or "allow" or "cancel") ||
                        (action is "finish" or "confirm" or "allow") && !routes[side].Owns(ticket))
                    {
                        invalid = true;
                        return Task.FromResult<GroupStatus?>(null);
                    }
                    return side.Command(action, code, member, ticket, session);
                },
                (member, payload) =>
                {
                    if (member != peer || string.IsNullOrEmpty(payload) || blocked.Contains(side)) invalid = true;
                    if (!routes.ContainsKey(other)) { offline++; return Task.FromResult(false); }
                    queue.Enqueue((other, identities[side], payload));
                    return Task.FromResult(true);
                },
                member => member == peer && !blocked.Contains(side));
            routes[side].Update(side.Status);
        }
        void StopRoutes()
        {
            foreach (var route in routes.Values) route.Dispose();
            routes.Clear();
            queue.Clear();
        }

        // No more manual commands or sharing codes below. An absent contact
        // must not consume the invitation slot. No messages are stored for it.
        a.Stop();
        b.Stop();
        try
        {
            Stage("Restart the first PC alone, drop its probe, start the friend later and resume automatically");
            online = [leader];
            await Restart(leader);
            await Until(() => offline > 0);
            Check(leader.Status.Pending == null && actions.Count == 0);
            await Restart(friend);
            online = [leader, friend];
            await Until(() => online.All(Linked));
            Check(delivered > 0 && !invalid && requests == botRequests);
            foreach (var side in online)
            {
                Check(Edge(side).Ticket != tickets[side]);
                Check(actions.Count(x => x == (side, "confirm")) == 1 && actions.Count(x => x == (side, "allow")) == 1);
            }
            Stage("Verify bidirectional text on the renewed direct link, with VPN still forbidden");
            foreach (var from in online)
            {
                var to = from == a ? b : a;
                string text = "LAN resume fixture " + from.Index;
                Check(await from.Coordinator.SendText(identities[to], text, false));
                await Until(() => to.Coordinator.TextLines(identities[from]).Any(m => !m.Mine && m.Body == text));
                var received = to.Coordinator.TextLines(identities[from]).Single(m => !m.Mine);
                Check(!received.ViaBot && received.Id == from.Coordinator.TextLines(identities[to]).Single(m => m.Mine).Id);
                Check(online.All(Linked) && requests == botRequests);
            }

            Stage("A single recipient withholding permission blocks resume despite working contact delivery");
            StopRoutes();
            a.Stop();
            b.Stop();
            actions.Clear();
            blocked.Add(friend);
            await Restart(friend);
            await Restart(leader);
            await Until(() => denied > 0);
            for (int i = 0; i < 6; i++) await Poll();
            Check(actions.Count == 0 && online.All(s => s.Status.Pending == null && !Edge(s).Linked));
            Check(!await leader.Coordinator.SendText(identities[friend], "Must stay offline", false));
            Check(requests == botRequests && !invalid);
            Console.WriteLine("PASS contact restart, delayed peer, direct delivery, no VPN, unilateral refusal");
        }
        finally { StopRoutes(); }
    }
}
