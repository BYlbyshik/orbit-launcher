using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed record AuraVisual(double[] Bands, string Style, string Palette, double Intensity, bool Motion);
sealed record AuraMusic(string Session, MusicTrack Track, AuraVisual? Visual,
    string TrackKey, bool? Favorite, PlayerQueue? Queue);

sealed class AuraMusicBridge
{
    internal const string SourceId = "orbit:aura";
    static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web);
    readonly string folder;
    DateTimeOffset interestAt;
    string? artKey;
    BitmapSource? art;
    State? state;
    DateTimeOffset nextStateRead, nextQueueRead, nextArtRead;
    QueueFile? queue;

    internal AuraMusicBridge(string? folder = null)
    {
        this.folder = folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AURA", "OrbitBridge");
    }

    internal bool HasLocalData => Directory.Exists(folder);

    sealed record State(int Version, long Stamp, string? Session, string? Track, string? Title, string? Artist,
        bool Playing, bool Queue, double Position, double Duration, double Rate, bool Artwork, bool? Favorite);
    sealed record Cover(string? Track, string? Image);
    sealed record QueueFile(int Version, string? Session, string? Track, QueueSong?[]? Previous, QueueSong?[]? Next);
    sealed record Visual(int Version, long Stamp, string? Session, string? Track, double[]? Bands, string? Style,
        string? Palette, double Intensity, bool Motion);

    State? ActiveState(DateTimeOffset now)
    {
        if (now - interestAt >= TimeSpan.FromSeconds(2))
        {
            interestAt = now;
            try
            {
                Directory.CreateDirectory(folder);
                using var heartbeat = new FileStream(Path.Combine(folder, "orbit.alive"), FileMode.Create,
                    FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (Exception ex) when (FileError(ex)) { }
        }
        if (now >= nextStateRead)
        {
            nextStateRead = now.AddMilliseconds(350);
            state = ReadFile<State>("state.json", 4096) ?? state;
        }
        return state is { Version: 1 } current && Fresh(current.Stamp, now, 4000) ? current : null;
    }

    internal string PlaybackSummary()
    {
        if (ActiveState(DateTimeOffset.UtcNow) is not { Title: { Length: > 0 } title } current)
            return "Плеер не играет";
        string text = (current.Playing ? "" : "Пауза · ") + title;
        return text.Length <= 100 ? text : text[..100];
    }

    internal AuraMusic? Read(bool includeVisual, bool includeQueue = false, bool includeArtwork = true)
    {
        var now = DateTimeOffset.UtcNow;
        if (ActiveState(now) is not { Session: { Length: > 0 and <= 64 } session, Track: { Length: > 0 and <= 128 } id,
            Title: { Length: > 0 } title } current) return null;

        var key = session + "/" + id;
        if (includeArtwork && (artKey != key || !current.Artwork || art is null && now >= nextArtRead))
        {
            art = null;
            // AURA can publish the state one frame before its artwork file is ready.
            artKey = current.Artwork ? key : null;
            nextArtRead = now.AddMilliseconds(700);
            if (current.Artwork && ReadFile<Cover>("cover.json", 720 * 1024) is { Track: { } track, Image: { } base64 } &&
                track == id)
            {
                try { using var image = new MemoryStream(Convert.FromBase64String(base64)); art = MusicArt.Decode(image); }
                catch (FormatException) { }
            }
        }
        var media = new MusicTrack(SourceId, "Aura", title, current.Artist ?? "", artKey == key && current.Artwork ? art : null, current.Playing, true, true,
            current.Queue, current.Queue, current.Duration > 0, Math.Max(0, current.Position), Math.Clamp(current.Duration, 0, 604800),
            Math.Clamp(current.Rate, .25, 4), DateTimeOffset.FromUnixTimeMilliseconds(current.Stamp));
        AuraVisual? visual = null;
        if (includeVisual && current.Playing && ReadFile<Visual>("visual.json", 4096) is { Version: 1, Bands: { Length: 36 } levels } frame &&
            frame.Session == session && frame.Track == id && Fresh(frame.Stamp, now, 650))
        {
            for (int i = 0; i < levels.Length; i++) levels[i] = Math.Clamp(levels[i], 0, 1);
            visual = new AuraVisual(levels, frame.Style ?? "bars", frame.Palette ?? "prism",
                Math.Clamp(frame.Intensity, .2, 1.7), frame.Motion);
        }
        PlayerQueue? playlist = null;
        if (includeQueue)
        {
            if (now >= nextQueueRead || queue is { } last && (last.Session != session || last.Track != id))
            {
                nextQueueRead = now.AddMilliseconds(450);
                queue = ReadFile<QueueFile>("queue.json", 16 * 1024);
            }
            if (queue is { Version: 1 } known && known.Session == session && known.Track == id)
                playlist = new PlayerQueue(Songs(known.Previous), Songs(known.Next));
        }
        return new AuraMusic(session, media, visual, id, current.Favorite, playlist);
    }

    static QueueSong[] Songs(QueueSong?[]? songs) => songs?.OfType<QueueSong>()
        .Where(song => !string.IsNullOrWhiteSpace(song.Title)).Take(3).ToArray() ?? Array.Empty<QueueSong>();

    internal bool Send(string session, MusicCommand command, double position, string? track = null, bool? favorite = null)
    {
        // A minimized console can hold the last track while AURA switches songs or restarts.
        // Check the actual state before publishing any action tied to a track.
        if (command == MusicCommand.Seek || track is not null)
        {
            if (string.IsNullOrEmpty(track) || ReadFile<State>("state.json", 4096) is not { Version: 1 } playing ||
                playing.Session != session || playing.Track != track || !Fresh(playing.Stamp, DateTimeOffset.UtcNow, 4000))
                return false;
            if (command == MusicCommand.Seek && (!double.IsFinite(position) || position < 0 ||
                playing.Duration <= 0 || position > playing.Duration)) return false;
        }
        string temporary = Path.Combine(folder, "command-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var request = new { Version = 1, Stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Session = session,
                Id = Guid.NewGuid().ToString("N"), Command = command.ToString().ToLowerInvariant(), Position = position,
                Track = track, Favorite = favorite };
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(request, Protocol));
            File.Move(temporary, Path.Combine(folder, "command.json"), overwrite: true);
            return true;
        }
        catch (Exception ex) when (FileError(ex)) { return false; }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (FileError(ex)) { }
        }
    }

    T? ReadFile<T>(string name, int maximum)
    {
        try
        {
            using var stream = File.Open(Path.Combine(folder, name), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return stream.Length is > 0 && stream.Length <= maximum ? JsonSerializer.Deserialize<T>(stream, Protocol) : default;
        }
        catch (Exception ex) when (FileError(ex) || ex is JsonException) { return default; }
    }

    static bool FileError(Exception ex) => ex is IOException or UnauthorizedAccessException;
    static bool Fresh(long stamp, DateTimeOffset now, int limit) => stamp > now.ToUnixTimeMilliseconds() - limit &&
        stamp <= now.ToUnixTimeMilliseconds() + 1000;
}
