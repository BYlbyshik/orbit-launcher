using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalMessenger
{
    // An ordinary ping/ack advertises only a digest. The receiver requests a
    // JPEG for the open conversation over a new pinned LAN connection. A
    // missing field is an old client, never a request to delete cached data.
    const string AvatarGet = "avatar-get-v1", AvatarResponse = "avatar-v1";
    const int AvatarLimit = 28 * 1024, EncodedAvatarLimit = (AvatarLimit * 4 + 2) / 3;
    readonly object avatarLock = new();
    readonly ChatRequestBudget avatarBudget = new(64, 20000);
    readonly Timer avatarTimer;
    string avatarPeer = "";
    string? avatarHint;
    long avatarGeneration, avatarNext, avatarAnnouncement;
    bool avatarBusy;

    static bool ValidAvatarHash(string? value) => value is "" ||
        value is { Length:64 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    static bool ValidAvatar(string hash, byte[]? bytes) =>
        bytes is { Length: >= 128 and <= AvatarLimit } &&
        bytes[0] == 255 && bytes[1] == 216 && bytes[^2] == 255 && bytes[^1] == 217 &&
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() == hash;

    static bool AvatarEnvelope(Frame packet) => packet is { Version:1, GroupId:null, Members:null,
        File:null, CallAction:null, CallId:null, CallProposal:null, CallMember:null, CallTarget:null,
        CallReserved:false, CallScreenAudio:false, CallRevision:0 } && packet.Id != Guid.Empty;

    Frame? AnswerAvatar(string peer, Frame request)
    {
        if (!LanListening || Contact(peer) == null || request.Kind != AvatarGet || !AvatarEnvelope(request) ||
            !ValidAvatarHash(request.Text)) return null;
        var limits = LimitsFor(peer);
        lock (limits.AvatarIds)
        {
            if (limits.AvatarIds.Contains(request.Id) || !limits.AvatarRequests.TryTake() || !avatarBudget.TryTake())
                return null;
            limits.AvatarIds.Enqueue(request.Id);
            if (limits.AvatarIds.Count > 64) limits.AvatarIds.Dequeue();
        }
        string hash = ChatAvatars.Revision;
        if (!ValidAvatarHash(hash)) return null;
        string? text = null;
        if (hash.Length != 0 && hash != request.Text)
        {
            var bytes = ChatAvatars.OwnBytes();
            if (!ValidAvatar(hash, bytes)) return null;
            text = Convert.ToBase64String(bytes!).TrimEnd('=').Replace('+','-').Replace('/','_');
        }
        if (hash != ChatAvatars.Revision || !LanListening || Contact(peer) == null) return null;
        return new Frame(1, AvatarResponse, request.Id, Text:text, AvatarHash:hash);
    }

    void AnnounceAvatar()
    {
        if (disposed || !LanListening) return;
        // Reuse the bounded presence queue. Changing a photo never creates a chat message.
        Interlocked.Increment(ref avatarAnnouncement);
        announcedNames.Clear();
        WakeNameSync();
    }

    internal void RequestChatAvatar(string id)
    {
        lock (avatarLock)
        {
            string target = !disposed && !string.IsNullOrEmpty(id) && Contact(id) != null ? id : "";
            if (avatarPeer == target) return;
            avatarPeer = target;
            InvalidateAvatar(null);
        }
    }

    void ForgetAvatarRequest(string peer)
    {
        lock (avatarLock)
        {
            if (peer != avatarPeer) return;
            avatarPeer = "";
            InvalidateAvatar(null);
        }
    }

    void RefreshAvatarRoute()
    {
        lock (avatarLock) InvalidateAvatar(null);
    }

    void ObserveAvatar(string peer, Frame frame)
    {
        if (frame.Kind is not ("ping" or "ack") || !ValidAvatarHash(frame.AvatarHash)) return;
        lock (avatarLock)
        {
            if (avatarPeer == peer && avatarHint != frame.AvatarHash && Contact(peer) != null)
                InvalidateAvatar(frame.AvatarHash);
        }
    }

    void InvalidateAvatar(string? hint)
    {
        avatarGeneration++;
        avatarHint = hint;
        ScheduleAvatar();
    }

    void ScheduleAvatar()
    {
        if (disposed || avatarBusy) return;
        int delay = avatarPeer.Length == 0 || !LanListening ? Timeout.Infinite :
            (int)Math.Clamp(avatarNext - Environment.TickCount64, 160, 1500);
        avatarTimer.Change(delay, Timeout.Infinite);
    }

    bool CurrentAvatar(string peer, long generation)
    {
        lock (avatarLock)
            return generation == avatarGeneration && peer == avatarPeer &&
                !disposed && LanListening && Contact(peer) != null;
    }

    async Task FetchAvatar()
    {
        long generation;
        ChatContact contact;
        string? hint;
        lock (avatarLock)
        {
            if (avatarBusy || disposed || !LanListening || Contact(avatarPeer) is not { } target) return;
            if (Environment.TickCount64 < avatarNext) { ScheduleAvatar(); return; }
            avatarBusy = true;
            avatarNext = Environment.TickCount64 + 1500;
            generation = avatarGeneration;
            contact = target;
            hint = avatarHint;
        }
        string peer = contact.Id, key = "lan:" + peer;
        string? accepted = null;
        try
        {
            using var budget = NetworkBudget(CancellationToken.None, 4200);
            if (budget is null) return;
            string? other = ChatAvatars.LinkedKey(Profile,peer,null);
            if (hint != null && ChatAvatars.Matches(key,other,hint)) { accepted = hint; return; }
            // Ask conditionally with the freshest verified route's revision.
            // A first LAN visit after an Orbit download needs no second copy.
            string cached = ChatAvatars.CachedHash(key,other);
            if (!CurrentAvatar(peer, generation)) return;
            var request = new Frame(1, AvatarGet, Guid.NewGuid(), Text:cached);
            var result = await ExchangeOnRoute(Fastest(contact,budget.Token), request, budget.Token,
                (_,_) => Task.FromResult(CurrentAvatar(peer,generation))).ConfigureAwait(false);
            if (result?.Reply is not { AvatarHash: { } hash } reply || !AvatarEnvelope(reply) ||
                !ValidAvatarHash(hash) || !CurrentAvatar(peer,generation) || budget.IsCancellationRequested) return;
            byte[]? jpeg = null;
            if (cached == hash || hash.Length == 0)
            {
                if (reply.Text != null) return;
            }
            else
            {
                if (reply.Text is not { Length: >0 and <= EncodedAvatarLimit } data ||
                    !data.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return;
                jpeg = Convert.FromBase64String(data.Replace('-','+').Replace('_','/').PadRight((data.Length+3)/4*4,'='));
                if (!ValidAvatar(hash, jpeg)) return;
            }
            if (!CurrentAvatar(peer,generation) || budget.IsCancellationRequested) return;
            if (hash.Length == 0 ? !ChatAvatars.Matches(key,other,"") : hash != cached)
                ChatAvatars.Commit(key,hash,jpeg);
            accepted = hash;
        }
        catch (Exception ex) when (NetworkError(ex) || ex is FormatException or ArgumentException or NotSupportedException) { }
        finally
        {
            lock (avatarLock)
            {
                avatarBusy = false;
                if (avatarGeneration != generation) ScheduleAvatar();
                else avatarHint = accepted;
            }
        }
    }
}
