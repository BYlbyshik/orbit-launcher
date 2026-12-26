using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.Media.Control;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Playback = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace Orbit;

enum MusicCommand { Play, Pause, Previous, Next, Seek, Favorite }

sealed record MusicTrack(string Id, string Source, string Title, string Artist, BitmapSource? Art,
    bool Playing, bool CanPlay, bool CanPause, bool CanPrevious, bool CanNext, bool CanSeek,
    double Position, double Duration, double Rate, DateTimeOffset Stamp)
{
    internal double CurrentPosition => Math.Clamp(Position + (Playing ? Math.Max(0, (DateTimeOffset.UtcNow - Stamp).TotalSeconds) * Rate : 0),
        0, Duration > 0 ? Duration : Math.Max(Position, 0));
}

sealed class SystemMusic
{
    const long MissingGraceMs = 8000;
    readonly Dictionary<string, (MusicTrack Track, long Seen)> last = new(StringComparer.OrdinalIgnoreCase);
    Manager? manager;
    internal string? CurrentId { get; private set; }

    internal Task<MusicTrack[]> Read() => Read(includeArtwork: true);

    internal async Task<MusicTrack[]> Read(bool includeArtwork, CancellationToken token = default)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        MusicTrack[] fresh = Array.Empty<MusicTrack>();
        try
        {
            manager ??= await Manager.RequestAsync().AsTask(budget.Token);
            CurrentId = manager.GetCurrentSession()?.SourceAppUserModelId;
            var sessions = manager.GetSessions().Where(session => !string.IsNullOrWhiteSpace(session.SourceAppUserModelId))
                .GroupBy(session => session.SourceAppUserModelId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.FirstOrDefault(session => session.GetPlaybackInfo()?.PlaybackStatus == Playback.Playing) ?? group.First())
                .Take(16).ToArray();
            var tracks = await Task.WhenAll(sessions.Select(session => ReadTrack(session, includeArtwork, budget.Token)));
            fresh = tracks.OfType<MusicTrack>().ToArray();
            long now = Environment.TickCount64;
            foreach (var track in fresh) last[track.Id] = (track, now);
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            CurrentId = null;
            manager = null;
        }

        long sampledAt = Environment.TickCount64;
        foreach (var id in last.Where(pair => sampledAt - pair.Value.Seen > MissingGraceMs).Select(pair => pair.Key).ToArray())
            last.Remove(id);
        var liveIds = fresh.Select(track => track.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return fresh.Concat(last.Where(pair => !liveIds.Contains(pair.Key)).Select(pair =>
        {
            var track = pair.Value.Track;
            return track.Playing ? track with { Playing = false, Position = track.CurrentPosition } : track;
        })).ToArray();
    }

    async Task<MusicTrack?> ReadTrack(Session session, bool includeArtwork, CancellationToken cancellation)
    {
        try
        {
            string id = session.SourceAppUserModelId;
            var playback = session.GetPlaybackInfo();
            if (playback is null || playback.PlaybackStatus is Playback.Closed) return null;
            last.TryGetValue(id, out var cached);
            var previous = cached.Track;
            GlobalSystemMediaTransportControlsSessionMediaProperties? info = null;
            try { info = await session.TryGetMediaPropertiesAsync().AsTask(cancellation); }
            catch (Exception ex) when (previous is not null && Unavailable(ex) &&
                playback.PlaybackStatus is (Playback.Paused or Playback.Stopped)) { }
            bool hasTitle = !string.IsNullOrWhiteSpace(info?.Title);
            if (!hasTitle && (previous is null || playback.PlaybackStatus is not (Playback.Paused or Playback.Stopped))) return null;
            string title = hasTitle ? info!.Title : previous!.Title;
            string artist = hasTitle ? info!.Artist : previous!.Artist;
            BitmapSource? art = null;
            if (previous is not null && previous.Title == title && previous.Artist == artist && previous.Art is not null)
                art = previous.Art;
            else if (includeArtwork && info is not null) art = await ReadArtwork(info, cancellation);

            var timeline = session.GetTimelineProperties();
            var controls = playback.Controls;
            double duration = Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds);
            return new MusicTrack(id, SourceName(id), title, artist, art, playback.PlaybackStatus == Playback.Playing,
                controls.IsPlayEnabled || controls.IsPlayPauseToggleEnabled,
                controls.IsPauseEnabled || controls.IsPlayPauseToggleEnabled, controls.IsPreviousEnabled, controls.IsNextEnabled,
                controls.IsPlaybackPositionEnabled && duration > 0, Math.Max(0, (timeline.Position - timeline.StartTime).TotalSeconds),
                duration, playback.PlaybackRate.GetValueOrDefault(1), timeline.LastUpdatedTime);
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    static async Task<BitmapSource?> ReadArtwork(GlobalSystemMediaTransportControlsSessionMediaProperties info, CancellationToken token)
    {
        if (info.Thumbnail is not { } thumbnail) return null;
        try
        {
            using var reference = await thumbnail.OpenReadAsync().AsTask(token);
            using var stream = reference.AsStreamForRead();
            return MusicArt.Decode(stream);
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal async Task<BitmapSource?> Artwork(MusicTrack expected, CancellationToken token)
    {
        try
        {
            if (SessionFor(expected.Id) is not { } session) return null;
            var info = await session.TryGetMediaPropertiesAsync().AsTask(token);
            return info is not null && info.Title == expected.Title && info.Artist == expected.Artist
                ? await ReadArtwork(info, token) : null;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    Session? SessionFor(string id)
    {
        var sessions = manager?.GetSessions().Where(candidate =>
            candidate.SourceAppUserModelId.Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
        return sessions?.FirstOrDefault(candidate => candidate.GetPlaybackInfo()?.PlaybackStatus == Playback.Playing)
            ?? sessions?.FirstOrDefault();
    }

    internal async Task<bool> Send(string id, MusicCommand command, double position, CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var session = SessionFor(id);
            var playback = session?.GetPlaybackInfo();
            if (session is null || playback?.Controls is not { } controls) return false;
            if (command == MusicCommand.Play && playback.PlaybackStatus == Playback.Playing ||
                command == MusicCommand.Pause && playback.PlaybackStatus is (Playback.Paused or Playback.Stopped)) return true;
            return command switch
            {
                MusicCommand.Play => controls.IsPlayEnabled ? await session.TryPlayAsync().AsTask(token) :
                    controls.IsPlayPauseToggleEnabled && await session.TryTogglePlayPauseAsync().AsTask(token),
                MusicCommand.Pause => controls.IsPauseEnabled ? await session.TryPauseAsync().AsTask(token) :
                    controls.IsPlayPauseToggleEnabled && await session.TryTogglePlayPauseAsync().AsTask(token),
                MusicCommand.Previous => controls.IsPreviousEnabled && await session.TrySkipPreviousAsync().AsTask(token),
                MusicCommand.Next => controls.IsNextEnabled && await session.TrySkipNextAsync().AsTask(token),
                MusicCommand.Seek => controls.IsPlaybackPositionEnabled && await session.TryChangePlaybackPositionAsync(
                    session.GetTimelineProperties().StartTime.Ticks + TimeSpan.FromSeconds(position).Ticks).AsTask(token),
                _ => false
            };
        }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }

    static bool Unavailable(Exception ex) => ex is COMException or IOException or UnauthorizedAccessException or OperationCanceledException or
        InvalidOperationException or ArgumentException or NotSupportedException;

    static string SourceName(string id)
    {
        if (YandexMusicControls.IsSource(id)) return "Яндекс Музыка";
        foreach (var (name, keyword) in new[] { ("Aura", "app.aura.music"), ("Spotify", "spotify"), ("Chrome", "chrome"),
            ("Edge", "msedge"), ("Firefox", "firefox"), ("VLC", "vlc"),
            ("Медиаплеер Windows", "zunemusic"), ("Apple Music", "applemusic"), ("MusicBee", "musicbee") })
            if (id.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return name;
        string alias = Path.GetFileName(id).Split('!')[0];
        return alias.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? alias[..^4] : alias;
    }
}

static class MusicArt
{
    internal static BitmapSource? Decode(Stream stream)
    {
        const int maxBytes = 2 * 1024 * 1024;
        if (!stream.CanSeek || stream.Length is <= 0 or > maxBytes) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 160;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or InvalidOperationException
            or FileFormatException or COMException) { return null; }
    }
}
