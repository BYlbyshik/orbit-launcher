using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalMessenger
{
    readonly Timer nameSyncTimer;
    readonly ConcurrentDictionary<string, long> announcedNames = new(StringComparer.Ordinal);
    int announcingName;

    internal void Rename(string text)
    {
        string name = text.Trim();
        if (name.Length is < 1 or > 48 || name.Any(char.IsControl))
            throw new FormatException("Имя должно содержать от 1 до 48 знаков.");
        Change(value => value.Name == name ? value : value with
        {
            Name = name, NameRevision = Math.Max(DateTimeOffset.UtcNow.Ticks, value.NameRevision + 1)
        });
        WakeNameSync();
    }

    internal void SetContactAlias(string peer, string text)
    {
        string? alias = text.Trim();
        if (alias.Length > 48 || alias.Any(char.IsControl))
            throw new FormatException("Псевдоним может содержать до 48 знаков.");
        if (alias.Length == 0) alias = null;
        Change(value =>
        {
            var contact = value.Contacts.FirstOrDefault(item => item.Id == peer)
                ?? throw new InvalidOperationException("Контакт больше недоступен.");
            return contact.Alias == alias ? value : ReplaceContact(value, contact with { Alias = alias });
        });
    }

    static ChatProfile ReplaceContact(ChatProfile value, ChatContact contact) => value with
    {
        Contacts = value.Contacts.Select(item => item.Id == contact.Id ? contact : item).ToArray()
    };

    void RememberName(string peer, Frame frame)
    {
        if (frame.AdvertisedName is not { Length: > 0 and <= 48 } rawName ||
            string.IsNullOrWhiteSpace(rawName) || rawName.Any(char.IsControl) ||
            Contact(peer) is not { } contact || frame.NameRevision <= contact.NameRevision) return;
        try
        {
            string name = rawName.Trim();
            Change(value =>
            {
                var current = value.Contacts.FirstOrDefault(item => item.Id == peer);
                return current is null || IsBlocked(value, peer) || frame.NameRevision <= current.NameRevision
                    ? value : ReplaceContact(value, current with { Name = name, NameRevision = frame.NameRevision });
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    bool NeedsNameAnnouncement(ChatProfile current, ChatContact contact) =>
        !IsBlocked(current, contact.Id) && announcedNames.GetValueOrDefault(contact.Id) < Math.Max(1, current.NameRevision);

    void WakeNameSync(int delay = 350)
    {
        lock (networkLock)
        {
            if (disposed || !Listening) return;
            var current = Profile;
            if (current.Contacts.Any(contact => NeedsNameAnnouncement(current, contact)))
                nameSyncTimer.Change(delay, Timeout.Infinite);
        }
    }

    async Task AnnounceName()
    {
        if (Interlocked.Exchange(ref announcingName, 1) != 0) return;
        var current = Profile;
        long photo = Volatile.Read(ref avatarAnnouncement);
        long revision = Math.Max(1, current.NameRevision);
        try
        {
            using var budget = NetworkBudget(CancellationToken.None, Timeout.Infinite);
            if (budget is null) return;
            var recipients = current.Contacts.Where(contact => NeedsNameAnnouncement(current, contact));
            await Parallel.ForEachAsync(recipients, new ParallelOptions
            {
                MaxDegreeOfParallelism = 3, CancellationToken = budget.Token
            }, async (contact, token) =>
            {
                if (await Ping(contact.Id, token).ConfigureAwait(false) &&
                    !token.IsCancellationRequested && Contact(contact.Id) is not null)
                {
                    announcedNames.AddOrUpdate(contact.Id, revision, (_, previous) => Math.Max(previous, revision));
                    if (photo != Volatile.Read(ref avatarAnnouncement)) announcedNames.TryRemove(contact.Id, out _);
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            Interlocked.Exchange(ref announcingName, 0);
            WakeNameSync(Profile.NameRevision == current.NameRevision &&
                photo == Volatile.Read(ref avatarAnnouncement) ? 90000 : 350);
        }
    }
}
