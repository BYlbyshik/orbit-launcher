using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed record MobileMusicRequest(string? Source = null, string? Track = null, string? Action = null,
    long Position = 0, string? Artwork = null, string? PreviousSource = null);
sealed record MobileMusicSource(string Id, string Name, bool Playing);
sealed record MobileNowPlaying(string Source, string Track, string Title, string Artist, bool Playing, bool CanPlay,
    bool CanPause, bool CanPrevious, bool CanNext, bool CanSeek, long Position, long Duration, double Rate,
    bool? Favorite, string? Artwork);
sealed record MobileMusicState(MobileMusicSource[] Sources, MobileNowPlaying? Track);
sealed record MobileMusicResult(string State, MobileMusicState? Music = null);

sealed class MobileMusic(string? auraFolder = null)
{
    const long MaxTime = 604800000;
    readonly SystemMusic system = new();
    readonly AuraMusicBridge aura = new(auraFolder);
    readonly SemaphoreSlim sampling = new(1, 1);
    Player[] known = Array.Empty<Player>();
    long nextRead, nextCommand;
    string? coverTrack, cover;
    long nextCover;

    sealed record Player(string Key, string Version, MusicTrack Track, AuraMusic? Aura);

    internal async Task<MobileMusicResult> Handle(MobileMusicRequest request, Func<bool> permitted, CancellationToken token)
    {
        MusicCommand? command = request.Action switch
        {
            "play" => MusicCommand.Play,
            "pause" => MusicCommand.Pause,
            "previous" => MusicCommand.Previous,
            "next" => MusicCommand.Next,
            "seek" => MusicCommand.Seek,
            "favorite" => MusicCommand.Favorite,
            _ => null
        };
        if ((request.Source is not null && !ValidKey(request.Source)) ||
            (request.Artwork is not null && !ValidKey(request.Artwork)) ||
            (request.PreviousSource is not null && !ValidKey(request.PreviousSource)) ||
            (request.Action is not null && (command is null || !ValidKey(request.Source) || !ValidKey(request.Track))) ||
            request.Position is < 0 or > MaxTime)
            return new("invalid");
        if (!await sampling.WaitAsync(0, token).ConfigureAwait(false)) return new("busy");
        try
        {
            if (!permitted()) return new("denied");
            long now = Environment.TickCount64;
            if (command.HasValue && now < nextCommand) return new("busy");
            if (command.HasValue || now >= nextRead) await Sample(token).ConfigureAwait(false);
            if (!permitted()) return new("denied");

            var selected = known.FirstOrDefault(source => source.Key == request.Source);
            if (command is MusicCommand action)
            {
                if (selected is null || selected.Version != request.Track) return new("changed");
                if (!Available(selected, action, request.Position)) return new("unavailable");
                token.ThrowIfCancellationRequested();
                nextCommand = Environment.TickCount64 + 230;
                nextRead = 0;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(1100);
                bool accepted = selected.Aura is { } bridge
                    ? aura.Send(bridge.Session, action, request.Position / 1000d, bridge.TrackKey,
                        action == MusicCommand.Favorite && bridge.Favorite is bool liked ? !liked : null)
                    : await system.Send(selected.Track.Id, action, request.Position / 1000d, deadline.Token).ConfigureAwait(false);
                return new(accepted ? "updated" : "unavailable");
            }

            var sources = known.Select(player => new MobileMusicSource(player.Key, Clean(player.Track.Source, 56), player.Track.Playing)).ToArray();
            selected ??= known.FirstOrDefault(player => player.Track.Playing) ??
                known.FirstOrDefault(player => player.Key == request.PreviousSource) ?? known.FirstOrDefault();
            if (selected is null) return new("music", new(sources, null));
            var track = selected.Track;
            string? art = request.Artwork == selected.Version ? null : await Artwork(selected, token).ConfigureAwait(false);
            if (!permitted()) return new("denied");
            var playing = new MobileNowPlaying(selected.Key, selected.Version, Clean(track.Title, 140), Clean(track.Artist, 120),
                track.Playing, track.CanPlay, track.CanPause, track.CanPrevious, track.CanNext, track.CanSeek,
                Milliseconds(track.CurrentPosition), Milliseconds(track.Duration),
                double.IsFinite(track.Rate) ? Math.Clamp(track.Rate, .25, 4) : 1, selected.Aura?.Favorite, art);
            return new("music", new(sources, playing));
        }
        finally { sampling.Release(); }
    }

    async Task Sample(CancellationToken token)
    {
        var tracks = await system.Read(includeArtwork: false, token: token).ConfigureAwait(false);
        var bridge = aura.Read(includeVisual: false, includeArtwork: false);
        var players = tracks.Where(track => bridge is null || !string.Equals(track.Source, "Aura", StringComparison.OrdinalIgnoreCase))
            .Select(track => Describe(track, null));
        if (bridge is not null) players = players.Append(Describe(bridge.Track, bridge));
        var current = system.CurrentId;
        known = players.OrderByDescending(player => player.Track.Playing)
            .ThenByDescending(player => string.Equals(player.Track.Id, current, StringComparison.OrdinalIgnoreCase) ||
                player.Aura is not null && IsNativeAura(current))
            .ThenBy(player => player.Track.Source, StringComparer.CurrentCultureIgnoreCase).ToArray();
        nextRead = Environment.TickCount64 + 1200;
    }

    static bool IsNativeAura(string? id) => id?.Contains("app.aura.music", StringComparison.OrdinalIgnoreCase) == true;

    static Player Describe(MusicTrack track, AuraMusic? bridge) => new(
        Key(Encoding.UTF8.GetBytes(track.Id.ToUpperInvariant())),
        Key(JsonSerializer.SerializeToUtf8Bytes(new[] { track.Id, track.Title, track.Artist, bridge?.Session, bridge?.TrackKey })),
        track, bridge);

    async Task<string?> Artwork(Player player, CancellationToken token)
    {
        if (coverTrack == player.Version && (cover is not null || Environment.TickCount64 < nextCover)) return cover;
        coverTrack = player.Version;
        cover = null;
        nextCover = Environment.TickCount64 + 8000;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(800);
        BitmapSource? art;
        if (player.Aura is { } expected)
        {
            var current = aura.Read(includeVisual: false);
            art = current is not null && current.Session == expected.Session && current.TrackKey == expected.TrackKey
                ? current.Track.Art : null;
        }
        else art = await system.Artwork(player.Track, budget.Token).ConfigureAwait(false);
        if (art is null) return null;
        try
        {
            var jpeg = new JpegBitmapEncoder { QualityLevel = 77 };
            jpeg.Frames.Add(BitmapFrame.Create(art));
            using var stream = new MemoryStream();
            jpeg.Save(stream);
            if (stream.Length is > 0 and <= 24000) cover = Convert.ToBase64String(stream.ToArray());
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or NotSupportedException
            or System.Runtime.InteropServices.COMException) { }
        return cover;
    }

    static bool Available(Player player, MusicCommand action, long position) => action switch
    {
        MusicCommand.Play => player.Track.CanPlay || player.Track.Playing,
        MusicCommand.Pause => player.Track.CanPause || !player.Track.Playing,
        MusicCommand.Previous => player.Track.CanPrevious,
        MusicCommand.Next => player.Track.CanNext,
        MusicCommand.Seek => player.Track.CanSeek && position <= Milliseconds(player.Track.Duration),
        MusicCommand.Favorite => player.Aura?.Favorite is not null,
        _ => false
    };

    static long Milliseconds(double seconds) => double.IsFinite(seconds) ? (long)Math.Clamp(seconds * 1000, 0, MaxTime) : 0;

    static bool ValidKey(string? value) => value is { Length: 32 } && value.All(Uri.IsHexDigit);

    static string Key(byte[] value) => Convert.ToHexString(SHA256.HashData(value).AsSpan(0, 16));

    static string Clean(string text, int limit) => new(text.Where(character => !char.IsControl(character)).Take(limit).ToArray());
}

sealed partial class MobileHost
{
    internal void SetMusicPermission(Guid id, bool allowed)
    {
        lock (gate)
        {
            if (closed || !devices.Any(entry => entry.Device.Id == id && entry.Device.CanControlMusic != allowed)) return;
            SaveDevices(devices.Select(entry => entry.Device.Id == id
                ? entry with { Device = entry.Device with { CanControlMusic = allowed } } : entry).ToArray());
        }
        Changed?.Invoke();
    }

    async Task<Reply> HandleMusic(Command command, string digest, CancellationToken token)
    {
        bool Permitted()
        {
            lock (gate) return !closed && devices.Any(entry => entry.Device.Id == command.Device &&
                entry.Device.CanControlMusic && MatchesSecret(entry.KeyHash, digest));
        }

        if (!Permitted()) return new Reply("denied");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(3600);
        try
        {
            var result = await music.Handle(command.Music ?? new MobileMusicRequest(), Permitted, budget.Token).ConfigureAwait(false);
            return Permitted() ? new Reply(result.State, Music: result.Music) : new Reply("denied");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new Reply("unavailable");
        }
    }
}
