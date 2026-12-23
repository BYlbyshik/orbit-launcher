using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

sealed record QueueSong(string Title, string Artist);
sealed record PlayerQueue(QueueSong[] Previous, QueueSong[] Next);

sealed partial class OrbitSession
{
    readonly Dictionary<string, List<QueueSong>> musicHistory = new(StringComparer.OrdinalIgnoreCase);

    void RememberMusic(IEnumerable<MusicTrack> tracks)
    {
        foreach (var track in tracks.Where(track => track.Playing))
        {
            if (!musicHistory.TryGetValue(track.Id, out var history))
            {
                if (musicHistory.Count >= 24) musicHistory.Remove(musicHistory.Keys.First());
                musicHistory[track.Id] = history = new();
            }
            var song = new QueueSong(track.Title, track.Artist);
            if (history.Count > 0 && history[^1] == song) continue;
            history.Add(song);
            if (history.Count > 8) history.RemoveAt(0);
        }
    }

    PlayerQueue? KnownQueue(MusicTrack? track)
    {
        if (track is null) return null;
        if (track.Id == AuraMusicBridge.SourceId) return auraTrack?.Queue;
        if (YandexMusicControls.IsSource(track.Id) && yandexDetails?.Matches(track) == true)
            return yandexDetails.Queue;
        return null;
    }

    QueueSong[] PreviousSongs(MusicTrack? track)
    {
        if (track is null || !musicHistory.TryGetValue(track.Id, out var history)) return Array.Empty<QueueSong>();
        int end = history.Count;
        if (end > 0 && history[^1] == new QueueSong(track.Title, track.Artist)) end--;
        return history.Skip(Math.Max(0, end - 3)).Take(Math.Min(end, 3)).ToArray();
    }

    void RenderQueueRows(StackPanel panel, string title, IReadOnlyList<QueueSong> songs, string? empty = null)
    {
        panel.Children.Clear();
        if (songs.Count == 0 && empty is null) return;
        var heading = Label(title, 10.5, Accent, true);
        heading.Margin = new Thickness(2, 4, 0, 3);
        panel.Children.Add(heading);
        if (songs.Count == 0)
        {
            var message = Label(empty!, 11, Muted);
            message.TextWrapping = TextWrapping.Wrap;
            message.Margin = new Thickness(2, 0, 0, 2);
            panel.Children.Add(message);
            return;
        }
        foreach (var song in songs)
        {
            var row = new DockPanel();
            var glyph = Glyph("\uE8D6", 11, Muted);
            glyph.Margin = new Thickness(0, 0, 7, 0);
            glyph.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(glyph);
            var label = Label(string.IsNullOrWhiteSpace(song.Artist) ? song.Title : $"{song.Title} · {song.Artist}", 11, Text);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Children.Add(label);
            var layer = Panel(Chrome(ThemeTone.Inset, "#473E5272"), 6, new Thickness(6, 3, 5, 3));
            layer.Child = row;
            layer.Margin = new Thickness(0, 0, 0, 2);
            layer.ToolTip = label.Text;
            panel.Children.Add(layer);
        }
    }
}
