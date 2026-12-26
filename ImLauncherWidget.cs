using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

sealed record ImLauncherPack(Guid Id, string Name, string Minecraft);
sealed record ImLauncherServer(Guid Id, string Name, Guid? Pack, bool Local);
sealed record ImLauncherCatalog(int Version, string Executable, ImLauncherPack[] Packs, ImLauncherServer[] Servers);
sealed record ImLauncherTarget(string Action, Guid Id, string Name, string Detail, string Button, Guid? LinkedPackId = null);

static class ImLauncherIntegration
{
    internal const string Releases = "https://github.com/BYlbyshik/ImLauncher/releases";
    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    static string CatalogPath => Path.Combine(Environment.GetEnvironmentVariable("IMLAUNCHER_DATA_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ImLauncher"),
        "orbit-catalog-v1.json");

    internal static ImLauncherCatalog? Read()
    {
        try
        {
            using var stream = File.Open(CatalogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > 1024 * 1024) return null;
            var catalog = JsonSerializer.Deserialize<ImLauncherCatalog>(stream, Json);
            if (catalog is not { Version: 1, Executable: not null, Packs: not null, Servers: not null } ||
                !Path.IsPathFullyQualified(catalog.Executable) ||
                !Path.GetFileName(catalog.Executable).StartsWith("ImLauncher", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(catalog.Executable), ".exe", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(catalog.Executable))
                return null;
            return catalog;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    internal static IEnumerable<ImLauncherTarget> Targets(ImLauncherCatalog catalog)
    {
        var packs = new Dictionary<Guid, ImLauncherPack>();
        foreach (var pack in catalog.Packs)
        {
            if (pack is not { Id: var id, Name: { Length: > 0 } } || id == Guid.Empty || !packs.TryAdd(id, pack)) continue;
            yield return new("launch", id, pack.Name, $"Сборка · Minecraft {pack.Minecraft}", "Играть");
        }
        var seen = new HashSet<Guid>();
        foreach (var server in catalog.Servers)
        {
            if (server is not { Id: var id, Name: { Length: > 0 } } || id == Guid.Empty || !seen.Add(id)) continue;
            if (server.Pack is { } pack && packs.TryGetValue(pack, out var linked))
                yield return new("join", id, server.Name, $"Вход на сервер · {linked.Name}", "Войти", linked.Id);
            if (server.Local)
                yield return new("host", id, server.Name, "Локальный сервер", "Запустить");
        }
    }

    internal static ProcessStartInfo Command(ImLauncherCatalog catalog, ImLauncherTarget? target = null)
    {
        var command = new ProcessStartInfo(catalog.Executable) { UseShellExecute = false, CreateNoWindow = true };
        if (target is null) command.ArgumentList.Add("--orbit-catalog");
        else
        {
            command.ArgumentList.Add("--orbit");
            command.ArgumentList.Add(target.Action);
            command.ArgumentList.Add(target.Id.ToString("D"));
        }
        return command;
    }

    internal static async Task<ImLauncherCatalog?> Refresh()
    {
        var catalog = await Task.Run(Read);
        if (catalog is null) return null;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var process = Process.Start(Command(catalog));
        if (process is null) return catalog;
        await process.WaitForExitAsync(budget.Token);
        return process.ExitCode == 0 ? await Task.Run(Read) : catalog;
    }
}

sealed partial class OrbitSession
{
    bool EditImLauncherWidget(MenuWidget widget)
    {
        var (dialog, body) = CreateEditor("Действие ImLauncher", 530);
        var search = Input(out var query, "Сборка или сервер", Accent, "", Glyph("\uE721", 15, Accent));
        body.Children.Add(search);
        var info = Label("Проверяем библиотеку ImLauncher…", 12, Muted);
        info.TextWrapping = TextWrapping.Wrap;
        info.Margin = new Thickness(0, 8, 0, 4);
        body.Children.Add(info);
        var options = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = options, MaxHeight = 282, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        body.Children.Add(scroll);
        var actions = new DockPanel { Margin = new Thickness(0, 11, 0, 0) };
        body.Children.Add(actions);
        var cancel = Button(Label("Закрыть", 12, Muted), () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        DockPanel.SetDock(cancel, Dock.Right);
        actions.Children.Add(cancel);
        var releases = Button(Label("Релизы ImLauncher ↗", 12, Accent), () => OpenImLauncherReleases());
        DockPanel.SetDock(releases, Dock.Left);
        actions.Children.Add(releases);
        ImLauncherTarget? choice = null;
        ImLauncherTarget[] targets = Array.Empty<ImLauncherTarget>();
        bool closed = false;
        dialog.Closed += (_, _) => closed = true;

        void Render()
        {
            options.Children.Clear();
            string filter = query.Text.Trim();
            foreach (var item in targets.Where(item => item.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ||
                item.Detail.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).Take(100))
            {
                var labels = new StackPanel();
                var name = Label(item.Name, 14, Text, true);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                labels.Children.Add(name);
                var detail = Label(item.Detail, 11.5, Muted);
                detail.TextTrimming = TextTrimming.CharacterEllipsis;
                labels.Children.Add(detail);
                bool selected = widget.Source == item.Action && widget.Content == item.Id.ToString("D");
                var row = Button(labels, () => { choice = item; dialog.DialogResult = true; },
                    Chrome(selected ? ThemeTone.Selected : ThemeTone.Control, "#56425674"), new Thickness(11, 8, 11, 8));
                row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                row.Margin = new Thickness(0, 0, 5, 6);
                options.Children.Add(row);
            }
            if (targets.Length > 0)
                info.Text = options.Children.Count == 0 ? "Совпадений нет" : "Выберите действие для этой карточки";
        }

        query.TextChanged += (_, _) => Render();
        dialog.Loaded += async (_, _) =>
        {
            try
            {
                var catalog = await ImLauncherIntegration.Refresh();
                if (closed) return;
                if (catalog is null)
                    info.Text = "Откройте свежий ImLauncher один раз, чтобы Orbit увидел библиотеку.";
                else
                {
                    targets = ImLauncherIntegration.Targets(catalog).ToArray();
                    info.Text = targets.Length == 0 ? "Создайте сборку или сервер в ImLauncher." : "";
                    Render();
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or OperationCanceledException)
            {
                if (!closed) info.Text = "ImLauncher не ответил. Откройте его и повторите выбор.";
            }
        };
        if (!ShowEditor(dialog, query) || choice is null) return false;
        widget.Content = choice.Id.ToString("D");
        widget.Source = choice.Action;
        return true;
    }

    void OpenImLauncherReleases()
    {
        try { Process.Start(new ProcessStartInfo(ImLauncherIntegration.Releases) { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception) { Report("Не удалось открыть релизы ImLauncher."); }
    }

    FrameworkElement ImLauncherBody(MenuWidget widget, Action configured)
    {
        var layout = new DockPanel { LastChildFill = true };
        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        layout.Children.Add(actions);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        layout.Children.Add(labels);
        var name = Label("Выберите сборку или сервер", 15, Text, true);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        labels.Children.Add(name);
        var detail = Label("Быстрый запуск из ImLauncher", 11.5, Muted);
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        labels.Children.Add(detail);
        ImLauncherTarget? target = null;
        bool Selected(ImLauncherTarget candidate) => candidate.Action == widget.Source &&
            Guid.TryParseExact(widget.Content, "D", out var id) && candidate.Id == id;

        ImLauncherTarget? ActiveTarget()
        {
            var entry = gameConsole is null ? desktopGame?.Entry :
                gameRun is { Waiting: true } or { Window: not null } ? gameRun.Entry : null;
            return entry?.Target is { } live && Selected(live) ? live : null;
        }

        var play = Button(Label("Открыть", 12, Dark, true), null, Accent, new Thickness(10, 4, 10, 4));
        play.Name = "ActivateImLauncher";
        play.Visibility = Visibility.Collapsed;
        actions.Children.Add(play);
        play.Click += async (_, _) =>
        {
            if (preview || exiting || !play.IsEnabled || target is null || !Selected(target)) return;
            play.IsEnabled = false;
            try
            {
                // A confirmed session survives catalog changes. Recheck it after the read
                // in case the game appeared while this widget was already on screen.
                var tile = MobileImLauncher.Tile(target);
                var catalog = ActiveTarget() is null ? await Task.Run(ImLauncherIntegration.Read) : null;
                if (exiting || !Selected(target)) return;
                if (ActiveTarget() is { } live)
                {
                    var resume = gameConsole is { } console
                        ? console.TryPhoneLaunch(tile, resumeOnly: true, verifiedTarget: live)
                        : ResumeDesktopGame(desktopGame!);
                    var result = resume is null ? MobileLaunchOutcome.Unavailable : await resume;
                    if (result == MobileLaunchOutcome.Accepted) HideLauncherImmediately();
                    detail.Text = result switch
                    {
                        MobileLaunchOutcome.Accepted => live.Detail,
                        MobileLaunchOutcome.Busy => "Игра уже открывается",
                        _ => "Окно игры пока недоступно"
                    };
                    return;
                }

                // Never use the executable or the server binding cached by Loaded.
                if (catalog is null || MobileImLauncher.Resolve(tile, catalog) is not { } current)
                {
                    detail.Text = catalog is null ? "Откройте ImLauncher для подключения" : "Действие исчезло из библиотеки";
                    return;
                }
                name.Text = current.Name;
                if (current.LinkedPackId != target.LinkedPackId)
                {
                    target = current;
                    detail.Text = "Другая сборка. Снова нажмите «Войти».";
                    detail.ToolTip = current.Detail;
                    detail.TextWrapping = TextWrapping.Wrap;
                    name.Text = current.Name + " · " + current.Detail;
                    name.ToolTip = name.Text;
                    return;
                }
                var command = ImLauncherIntegration.Command(catalog, current);
                using var process = await Task.Run(() => Process.Start(command));
                if (process is null) throw new InvalidOperationException();
                await Task.Delay(500);
                detail.Text = process.HasExited && process.ExitCode != 0 ? "ImLauncher отклонил запуск" : "Запрос передан ImLauncher";
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                detail.Text = "Откройте ImLauncher и повторите запуск";
            }
            finally { play.IsEnabled = true; }
        };
        var configure = Button(Label("Выбрать", 12, Accent, true), () =>
        {
            if (EditImLauncherWidget(widget)) configured();
        }, Chrome(ThemeTone.Control, "#4E415877"), new Thickness(9, 4, 9, 4));
        configure.Margin = new Thickness(5, 0, 0, 0);
        actions.Children.Add(configure);
        bool read = false;
        layout.Loaded += async (_, _) =>
        {
            if (read) return;
            read = true;
            var catalog = await Task.Run(ImLauncherIntegration.Read);
            target = ActiveTarget() ?? (catalog is null ? null : ImLauncherIntegration.Targets(catalog).FirstOrDefault(Selected));
            if (target is not null)
            {
                name.Text = target.Name;
                detail.Text = target.Detail;
                play.Content = Label(target.Button, 12, Dark, true);
                play.Visibility = Visibility.Visible;
            }
            else if (catalog is null) detail.Text = "Откройте ImLauncher для подключения";
            else if (widget.Content.Length > 0) detail.Text = "Действие исчезло из библиотеки";
        };
        return layout;
    }
}
