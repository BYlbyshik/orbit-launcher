using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed record CustomWidgetDefinition(string Id, string Title, string Description, int Columns, int Rows);
sealed record CustomWidgetContent(string Text, string Value, double? Progress, string Accent, string? Link, string LinkLabel);

static class CustomWidgets
{
    internal static readonly string Folder = Path.Combine(Catalog.Data, "Widgets");
    static readonly Regex IdPattern = new(@"\A[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.CultureInvariant);
    static readonly Regex ColorPattern = new(@"\A#[a-fA-F0-9]{6}\z", RegexOptions.CultureInvariant);
    static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web);
    sealed record Manifest(int SchemaVersion, string? Title, string? Description, int Columns, int Rows,
        string? Text, string? Value, double? Progress, string? Accent, string? Link, string? LinkLabel);
    sealed record State(string? Text, string? Value, double? Progress, string? Accent);

    internal static CustomWidgetDefinition[] List()
    {
        try
        {
            if (!Ordinary(Folder, directory: true)) return Array.Empty<CustomWidgetDefinition>();
            return Directory.EnumerateDirectories(Folder).Select(Path.GetFileName).OfType<string>()
                .Take(128).Select(ReadDefinition).OfType<CustomWidgetDefinition>().OrderBy(entry => entry.Title).ToArray();
        }
        catch (Exception ex) when (FileError(ex)) { return Array.Empty<CustomWidgetDefinition>(); }
    }

    static CustomWidgetDefinition? ReadDefinition(string id)
    {
        var manifest = ReadManifest(id);
        if (manifest is not { Title: { Length: > 0 } title }) return null;
        return new CustomWidgetDefinition(id, Limit(title, 48), Limit(manifest.Description, 180),
            Math.Clamp(manifest.Columns, 1, 3), Math.Clamp(manifest.Rows, 1, 3));
    }

    internal static CustomWidgetContent? ReadContent(string id)
    {
        var manifest = ReadManifest(id);
        if (manifest is null) return null;
        var state = Read<State>(Path.Combine(Folder, id, "state.json"));
        var color = state?.Accent ?? manifest.Accent ?? "";
        var progress = state?.Progress ?? manifest.Progress;
        return new CustomWidgetContent(Limit(state?.Text ?? manifest.Text, 600), Limit(state?.Value ?? manifest.Value, 80),
            progress is { } fraction ? Math.Clamp(fraction, 0, 1) : null, ColorPattern.IsMatch(color) ? color : "",
            LinkAddress(manifest.Link), Limit(manifest.LinkLabel, 42));
    }

    internal static string? LinkAddress(string? link) =>
        link is { Length: > 0 and <= 2000 } && Uri.TryCreate(link, UriKind.Absolute, out var url) &&
        url.Scheme is ("http" or "https") && !string.IsNullOrEmpty(url.Host) && url.UserInfo.Length == 0 ? url.AbsoluteUri : null;

    static Manifest? ReadManifest(string id)
    {
        if (id.Length > 63 || !IdPattern.IsMatch(id) || !Ordinary(Folder, directory: true)) return null;
        string directory = Path.Combine(Folder, id);
        return Ordinary(directory, directory: true) && Read<Manifest>(Path.Combine(directory, "manifest.json")) is
            { SchemaVersion: 1 } manifest && !string.IsNullOrWhiteSpace(manifest.Title) ? manifest : null;
    }

    static T? Read<T>(string file)
    {
        try
        {
            if (!Ordinary(file, directory: false)) return default;
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.Length is > 0 and <= 32768 ? JsonSerializer.Deserialize<T>(stream, Protocol) : default;
        }
        catch (Exception ex) when (FileError(ex) || ex is JsonException) { return default; }
    }

    static bool Ordinary(string path, bool directory)
    {
        try
        {
            FileAttributes kind = File.GetAttributes(path);
            return (kind & FileAttributes.ReparsePoint) == 0 && kind.HasFlag(FileAttributes.Directory) == directory;
        }
        catch (Exception ex) when (FileError(ex)) { return false; }
    }

    static bool FileError(Exception ex) => ex is IOException or UnauthorizedAccessException;
    static string Limit(string? value, int length) => value is null ? "" : value.Length <= length ? value : value[..length];
}

sealed partial class OrbitSession
{
    void ShowCustomWidgetFolder()
    {
        try
        {
            Directory.CreateDirectory(CustomWidgets.Folder);
            using var process = Process.Start(new ProcessStartInfo(CustomWidgets.Folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        { Report("Не удалось открыть папку виджетов."); }
    }

    void AddCustomWidget(List<MenuWidget> widgets, CustomWidgetDefinition entry)
    {
        var widget = new MenuWidget { Kind = MenuWidgetKind.Custom, Source = entry.Id, Title = entry.Title,
            Columns = entry.Columns, Rows = entry.Rows };
        AppendWorkspaceWidget(widgets, widget);
        Save();
        RenderResults();
    }

    void RefreshVisible(FrameworkElement element, TimeSpan interval, Func<Task> refresh)
    {
        bool busy = false;
        async void Tick()
        {
            if (busy || exiting || !element.IsVisible) return;
            busy = true;
            try { await refresh(); }
            finally { busy = false; }
        }

        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = interval };
        timer.Tick += (_, _) => Tick();
        void VisibilityChanged()
        {
            if (element.IsLoaded && element.IsVisible && !preview) { timer.Start(); Tick(); }
            else timer.Stop();
        }
        element.Loaded += (_, _) => VisibilityChanged();
        element.Unloaded += (_, _) => timer.Stop();
        element.IsVisibleChanged += (_, _) => VisibilityChanged();
    }

    FrameworkElement CustomWidgetBody(MenuWidget widget)
    {
        var body = new StackPanel();
        var value = Label("", 23, Accent, true);
        value.TextTrimming = TextTrimming.CharacterEllipsis;
        body.Children.Add(value);
        var text = Label("Загружаем виджет…", 12, Muted);
        text.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(text);
        var bar = new ProgressBar { Height = 5, Maximum = 1, Margin = new Thickness(0, 8, 0, 0),
            Background = Chrome(ThemeTone.Inset, "#46537395"), Foreground = Accent, Visibility = Visibility.Collapsed };
        body.Children.Add(bar);

        CustomWidgetContent? previous = null;
        var link = Button(Label("Открыть", 12, Accent, true), () =>
        {
            if (previous?.Link is { } url) Launch(new Item(widget.Title, url));
        }, Chrome(ThemeTone.Control, "#4A566D96"));
        link.HorizontalAlignment = HorizontalAlignment.Left;
        link.Margin = new Thickness(0, 7, 0, 0);
        link.Visibility = Visibility.Collapsed;
        body.Children.Add(link);
        bool first = true;
        RefreshVisible(body, TimeSpan.FromSeconds(2), async () =>
        {
            var data = await Task.Run(() => CustomWidgets.ReadContent(widget.Source));
            if (exiting || (!first && data == previous)) return;
            first = false;
            previous = data;
            value.Text = data?.Value ?? "";
            value.Visibility = value.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            text.Text = data?.Text ?? "Папка пользовательского виджета недоступна.";
            bar.Visibility = data?.Progress is null ? Visibility.Collapsed : Visibility.Visible;
            bar.Value = data?.Progress ?? 0;
            link.Visibility = data?.Link is null ? Visibility.Collapsed : Visibility.Visible;
            link.Content = Label(data is { LinkLabel.Length: > 0 } ? data.LinkLabel : "Открыть", 12, Accent, true);
            bar.Foreground = value.Foreground = data is { Accent.Length: > 0 } ? Chrome(ThemeTone.Data, data.Accent) : Accent;
        });
        return body;
    }
}
