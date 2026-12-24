using System;
using System.Linq;

namespace Orbit;

sealed partial class LocalCall
{
    bool OffersRepair(Link link) => string.CompareOrdinal(messenger.Id, link.Peer.Id) < 0;

    void BeginRecovery(Link link)
    {
        if (link.Phase == Phase.Reconnecting) return;
        var now = DateTime.UtcNow;
        link.Phase = Phase.Reconnecting;
        DockChanged?.Invoke();
        link.Deadline = now.AddSeconds(50);
        link.RetryAt = now.AddSeconds(2);
        if (links.Values.All(other => other.Phase != Phase.Connected)) overlay?.Hide();
        browser?.Post(new { type = "reconnecting", peer = link.Peer.Id });
        if (room is null && assistance != Assistance.Idle)
        {
            _ = Send(link.Peer.Id, ChatCallAction.AssistCancel, assistanceRequest.ToString("N"));
            ResetAssistance("Связь прервалась. Запрос помощи отозван.");
        }
    }

    void TickRecovery(Link link, DateTime now)
    {
        if (!link.Established) return;
        if (!messenger.Listening)
        {
            BeginRecovery(link);
            return;
        }
        if (link.Phase != Phase.Reconnecting || link.RetryAt > now) return;
        link.RetryAt = now.AddSeconds(13);
        if (!OffersRepair(link))
        {
            _ = Send(link.Peer.Id, ChatCallAction.RepairRequest, revision: link.Revision);
            return;
        }
        link.Revision++;
        link.WaitingForRepairAnswer = true;
        browser?.Post(new { type = "repair-offer", peer = link.Peer.Id, revision = link.Revision });
    }

    void ReceiveRepair(Link link, ChatCallSignal signal)
    {
        if (!link.Established) return;
        bool offerer = OffersRepair(link);
        switch (signal.Action)
        {
            case ChatCallAction.RepairRequest when offerer && signal.Revision == link.Revision:
                BeginRecovery(link);
                break;
            case ChatCallAction.RepairOffer when !offerer && signal.Revision > link.Revision:
                BeginRecovery(link);
                link.Revision = signal.Revision;
                link.RetryAt = DateTime.UtcNow.AddSeconds(13);
                browser?.Post(new
                {
                    type = "repair-answer", peer = link.Peer.Id, revision = link.Revision, sdp = signal.Description,
                    address = messenger.VerifiedAddress(signal.Peer)
                });
                break;
            case ChatCallAction.RepairAnswer when offerer && link.Phase == Phase.Reconnecting &&
                link.WaitingForRepairAnswer && signal.Revision == link.Revision:
                link.WaitingForRepairAnswer = false;
                browser?.Post(new
                {
                    type = "repair-connect", peer = link.Peer.Id, revision = link.Revision, sdp = signal.Description,
                    address = messenger.VerifiedAddress(signal.Peer)
                });
                break;
        }
    }

    void LinkConnected(Link link)
    {
        link.Phase = Phase.Connected;
        link.Established = true;
        link.WaitingForRepairAnswer = false;
        link.Deadline = DateTime.MaxValue;
        wasConnected = true;
        DockChanged?.Invoke();
    }
}
