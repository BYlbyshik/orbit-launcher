using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalCall
{
    async Task<bool> StartDirectRejoin(Guid previous)
    {
        try
        {
            for (int attempt = 0; attempt < 3 && !joined && !ended; attempt++)
            {
                await messenger.SendCall(caller!.Id, previous, ChatCallAction.DirectRejoin, null, token, member: session);
                if (!joined && !ended) await Task.Delay(2300, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        return joined;
    }

    internal void HandleDirectRejoin(ChatCallSignal signal, Guid replacement)
    {
        if (ended || room is not null || !wasConnected || signal.Peer != caller!.Id ||
            !links.TryGetValue(signal.Peer, out var link)) return;

        if (session == replacement && lastDirectRejoin == (signal.Session, replacement))
        {
            if (link.Phase == Phase.WaitingOffer) _ = Send(signal.Peer, ChatCallAction.Accept);
            return;
        }

        var now = DateTime.UtcNow;
        if (session != signal.Session || link.Deadline <= now) return;

        var deadline = now.AddSeconds(35);
        if (link.Deadline < deadline) deadline = link.Deadline;
        // Give the restored link a new session so delayed signals for the old link cannot close it.
        lastDirectRejoin = (session, replacement);
        session = replacement;
        Drop(signal.Peer);
        links.Add(signal.Peer, new Link(caller, Phase.WaitingOffer)
        {
            Generation = linkGenerations.GetValueOrDefault(signal.Peer),
            Deadline = deadline
        });
        messenger.AdvertiseDirectCall(signal.Peer, session, deadline);
        DockChanged?.Invoke();
        _ = Send(signal.Peer, ChatCallAction.Accept);
    }

    bool OffersRepair(Link link) => string.CompareOrdinal(messenger.Id, link.Peer.Id) < 0;

    void BeginRecovery(Link link)
    {
        if (link.Phase == Phase.Reconnecting) return;
        OrbitDiagnostics.Record("call","recovery",messenger.Listening ? "media-lost" : "offline");
        var now = DateTime.UtcNow;
        link.Phase = Phase.Reconnecting;
        if (speakingPeer == link || links.Values.All(other => other.Phase != Phase.Connected)) SetSpeaker();
        DockChanged?.Invoke();
        link.Deadline = now.AddSeconds(50);
        if (room is null) messenger.AdvertiseDirectCall(link.Peer.Id, session, link.Deadline);
        link.RetryAt = now.AddSeconds(2);
        if (links.Values.All(other => other.Phase != Phase.Connected)) overlay?.Hide();
        browser?.Post(new { type = "reconnecting", peer = link.Peer.Id, generation = link.Generation });
    }

    void TickRecovery(Link link, DateTime now)
    {
        if (!link.Established) return;
        if (!messenger.Listening)
        {
            BeginRecovery(link);
            link.WaitingForNetwork = true;
            return;
        }
        if (link.WaitingForNetwork)
        {
            OrbitDiagnostics.Record("call","recovery","network-returned");
            link.WaitingForNetwork = false;
            RetryRepairSoon(link, now);
        }
        if (link.Phase != Phase.Reconnecting || link.RetryAt > now) return;
        link.LastRepairAttempt = now;
        link.RetryAt = now.AddSeconds(13);
        if (!OffersRepair(link))
        {
            _ = Send(link.Peer.Id, ChatCallAction.RepairRequest, revision: link.Revision);
            return;
        }
        link.Revision++;
        link.WaitingForRepairAnswer = true;
        _ = ApplyDescription(link, "repair-offer", null, link.Revision);
    }

    static void RetryRepairSoon(Link link, DateTime now)
    {
        // Leave time for the previous signaling attempt and avoid retry bursts on a flapping route.
        var earliest = link.LastRepairAttempt.AddSeconds(5);
        var retry = earliest > now ? earliest : now;
        if (retry < link.RetryAt) link.RetryAt = retry;
    }

    void ReceiveRepair(Link link, ChatCallSignal signal)
    {
        if (!link.Established) return;
        bool offerer = OffersRepair(link);
        switch (signal.Action)
        {
            case ChatCallAction.RepairRequest when offerer && (signal.Revision == link.Revision ||
                link.Phase == Phase.Reconnecting && signal.Revision < link.Revision):
                if (link.Phase != Phase.Reconnecting) BeginRecovery(link);
                // The peer may have missed our last offer while it had no route.
                else if (link.WaitingForRepairAnswer) RetryRepairSoon(link, DateTime.UtcNow);
                break;
            case ChatCallAction.RepairOffer when !offerer && signal.Revision > link.Revision:
                BeginRecovery(link);
                link.Revision = signal.Revision;
                link.ResetMedia = signal.MediaReset && link.CanResetMedia;
                link.RetryAt = DateTime.UtcNow.AddSeconds(13);
                _ = ApplyDescription(link, "repair-answer", signal.Description, link.Revision);
                break;
            case ChatCallAction.RepairAnswer when offerer && link.Phase == Phase.Reconnecting &&
                link.WaitingForRepairAnswer && signal.Revision == link.Revision:
                link.WaitingForRepairAnswer = false;
                _ = ApplyDescription(link, "repair-connect", signal.Description, link.Revision);
                break;
        }
    }

    void LinkConnected(Link link)
    {
        if (link.Phase != Phase.Connected)
            OrbitDiagnostics.Record("call",link.Established ? "recovered" : "connected",
                link.LastMediaPath == CallMediaPath.Orbit ? "orbit" : "local");
        link.Phase = Phase.Connected;
        link.Established = true;
        link.ResetMedia = false;
        link.WaitingForRepairAnswer = false;
        link.Deadline = DateTime.MaxValue;
        wasConnected = true;
        if (room is null) messenger.AdvertiseDirectCall(link.Peer.Id, session, DateTime.MaxValue);
        DockChanged?.Invoke();
    }
}
