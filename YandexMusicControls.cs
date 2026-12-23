using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Orbit;

sealed record YandexMusicDetails(string Id, string Title, string Artist, bool CanFavorite, bool? Favorite, PlayerQueue? Queue)
{
    internal bool Matches(MusicTrack track) =>
        string.Equals(Id, track.Id, StringComparison.OrdinalIgnoreCase) && Title == track.Title && Artist == track.Artist;
}

static class YandexMusicControls
{
    internal const string SourceId = "orbit:yandex-music";
    static readonly string[] LikeNames = { "Нравится", "Мне нравится", "Добавить в «Мне нравится»", "Поставить лайк",
        "Добавить в любимые", "Добавить в избранное", "Like", "Add to favorites", "Like track" };
    static readonly string[] UnlikeNames = { "Убрать лайк", "Удалить из «Мне нравится»", "Убрать из «Мне нравится»",
        "Убрать из любимых", "Убрать из избранного", "Уже нравится", "Unlike", "Remove from favorites", "Unlike track" };
    static readonly string[] PreviousNames = { "Предыдущий трек", "Предыдущий", "Назад", "Previous track", "Previous" };
    static readonly string[] NextNames = { "Следующий трек", "Следующий", "Далее", "Next track", "Next" };
    static readonly string[] QueueNames = { "Очередь", "Очередь воспроизведения", "Открыть очередь",
        "Показать очередь", "Queue", "Playback queue", "Open queue" };

    internal static bool IsSource(string id) =>
        id.Equals(SourceId, StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith("ru.yandex.desktop.music", StringComparison.OrdinalIgnoreCase) ||
        id.Contains("Yandex.Music", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(id).Equals("Яндекс Музыка.exe", StringComparison.OrdinalIgnoreCase);

    internal static YandexMusicDetails? Read(MusicTrack track, bool includeQueue)
    {
        try
        {
            foreach (nint window in Windows(track.Id))
            {
                var app = AutomationElement.FromHandle(window);
                var player = FindPlayer(app, track, requireHeart: true);
                var heart = player is null ? null : FavoriteButton(player);
                var queue = includeQueue ? ReadQueue(app, track) : null;
                if (heart is null && queue is null) continue;
                bool? favorite = heart is null ? null : FavoriteState(heart);
                return new(track.Id, track.Title, track.Artist, heart is not null, favorite,
                    queue);
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { }
        return null;
    }

    internal static bool ToggleFavorite(MusicTrack track)
    {
        try
        {
            foreach (nint window in Windows(track.Id))
            {
                var player = FindPlayer(AutomationElement.FromHandle(window), track, requireHeart: true);
                if (player is null || FavoriteButton(player) is not { } heart) continue;
                if (heart.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
                {
                    ((InvokePattern)invoke).Invoke();
                    return true;
                }
                if (heart.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
                {
                    ((TogglePattern)toggle).Toggle();
                    return true;
                }
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { }
        return false;
    }

    internal static bool Open(MusicTrack? track, bool queue)
    {
        try
        {
            var window = Windows(track?.Id ?? SourceId).FirstOrDefault();
            if (window == 0)
            {
                string appId = track?.Id.EndsWith(".mod", StringComparison.OrdinalIgnoreCase) == true
                    ? "ru.yandex.desktop.music.mod" : "ru.yandex.desktop.music";
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", appId.EndsWith(".mod", StringComparison.Ordinal) ? "YandexMusicMod" : "YandexMusic");
                string exe = Path.Combine(folder, "Яндекс Музыка.exe");
                if (!File.Exists(exe)) return false;
                using var launched = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                return launched is not null;
            }
            ShowWindowAsync(window, IsIconic(window) ? 9 : 5);
            SetForegroundWindow(window);
            if (queue && track is not null)
            {
                var app = AutomationElement.FromHandle(window);
                var player = FindPlayer(app, track);
                if (player is not null && ReadQueue(app, track) is null)
                {
                    var toggle = FindButton(player, QueueNames) ?? FindButton(app, QueueNames);
                    if (toggle is not null && toggle.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
                        ((InvokePattern)invoke).Invoke();
                }
            }
            return true;
        }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }

    static AutomationElement? FindPlayer(AutomationElement app, MusicTrack track, bool requireHeart = false)
    {
        var next = FindButton(app, NextNames);
        if (next is null) return null;
        var panel = next;
        for (int level = 0; level < 6; level++)
        {
            var parent = TreeWalker.ControlViewWalker.GetParent(panel);
            if (parent is null || parent.Current.ControlType == ControlType.Document) return null;
            panel = parent;
            if (FindButton(panel, PreviousNames) is not null && HasText(panel, track.Title) &&
                (string.IsNullOrWhiteSpace(track.Artist) || HasText(panel, track.Artist)) &&
                (!requireHeart || FavoriteButton(panel) is not null)) return panel;
        }
        return null;
    }

    static bool HasText(AutomationElement element, string value) =>
        element.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty,
            value, PropertyConditionFlags.IgnoreCase)) is not null;

    static AutomationElement? FavoriteButton(AutomationElement panel)
    {
        var button = FindButton(panel, LikeNames.Concat(UnlikeNames));
        return button is { Current.IsEnabled: true } &&
            (button.TryGetCurrentPattern(InvokePattern.Pattern, out _) || button.TryGetCurrentPattern(TogglePattern.Pattern, out _))
            ? button : null;
    }

    static bool? FavoriteState(AutomationElement button)
    {
        if (button.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern))
        {
            var value = ((TogglePattern)pattern).Current.ToggleState;
            if (value != ToggleState.Indeterminate) return value == ToggleState.On;
        }
        string name = button.Current.Name;
        if (UnlikeNames.Contains(name, StringComparer.OrdinalIgnoreCase)) return true;
        return name.StartsWith("Добавить", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("Add to", StringComparison.OrdinalIgnoreCase) ? false : null;
    }

    static AutomationElement? FindButton(AutomationElement root, IEnumerable<string> names)
    {
        var matches = root.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new OrCondition(names.Select(name => (Condition)new PropertyCondition(
                AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase)).ToArray())));
        return matches.Count == 1 ? matches[0] : null;
    }

    static PlayerQueue? ReadQueue(AutomationElement root, MusicTrack track)
    {
        var names = QueueNames.Take(2).Concat(new[] { "Queue", "Playback queue" });
        var panels = root.FindAll(TreeScope.Descendants, new AndCondition(
            new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.List),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Pane)),
            new OrCondition(names.Select(name => (Condition)new PropertyCondition(
                AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase)).ToArray())));
        foreach (AutomationElement panel in panels)
        {
            if (panel.Current.IsOffscreen) continue;
            var rows = panel.FindAll(TreeScope.Descendants, new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem)));
            if (rows.Count < 2 || rows.Count > 150) continue;
            var songs = new List<QueueSong>();
            int current = -1;
            bool ambiguous = false;
            foreach (AutomationElement row in rows)
            {
                var labels = row.FindAll(TreeScope.Children, new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink)));
                var texts = labels.Cast<AutomationElement>().Select(label => label.Current.Name)
                    .Where(value => !string.IsNullOrWhiteSpace(value) && !TimeSpan.TryParse(value, out _)).Take(2).ToArray();
                string title = texts.FirstOrDefault() ?? row.Current.Name;
                string artist = texts.Skip(1).FirstOrDefault() ?? "";
                if (string.IsNullOrWhiteSpace(title)) continue;
                if (title.Equals(track.Title, StringComparison.OrdinalIgnoreCase) &&
                    (artist.Length == 0 || artist.Equals(track.Artist, StringComparison.OrdinalIgnoreCase)))
                {
                    if (current >= 0) { ambiguous = true; break; }
                    current = songs.Count;
                }
                songs.Add(new(title, artist));
            }
            if (current >= 0 && !ambiguous)
                return new(songs.Take(current).TakeLast(3).ToArray(), songs.Skip(current + 1).Take(3).ToArray());
        }
        return null;
    }

    static nint[] Windows(string source)
    {
        var pids = new HashSet<uint>();
        bool mod = source.EndsWith(".mod", StringComparison.OrdinalIgnoreCase);
        foreach (var name in new[] { "Яндекс Музыка", "Yandex.Music", "YandexMusic" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        string? folder = Path.GetDirectoryName(process.MainModule?.FileName);
                        bool isMod = Path.GetFileName(folder)?.Equals("YandexMusicMod", StringComparison.OrdinalIgnoreCase) == true;
                        if (isMod == mod || source == SourceId) pids.Add((uint)process.Id);
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
                }
            }
        }
        if (pids.Count == 0) return Array.Empty<nint>();
        var windows = new List<nint>();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out uint pid);
            if (pids.Contains(pid) && (ReadingClass(window) is "Chrome_WidgetWin_1" or "ApplicationFrameWindow"))
                windows.Add(window);
            return true;
        }, 0);
        return windows.ToArray();
    }

    static string ReadingClass(nint window)
    {
        var name = new System.Text.StringBuilder(80);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    static bool Unavailable(Exception ex) => ex is COMException or InvalidOperationException or
        Win32Exception or UnauthorizedAccessException or ElementNotAvailableException or ElementNotEnabledException;

    delegate bool VisitWindow(nint window, nint state);
    [DllImport("user32.dll")] static extern bool EnumWindows(VisitWindow callback, nint state);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, System.Text.StringBuilder name, int capacity);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
}
