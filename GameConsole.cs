using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class OrbitSession
{
    GameConsoleWindow? gameConsole;
    Item[] consoleSteam = Array.Empty<Item>();
    ImLauncherTarget[] consolePacks = Array.Empty<ImLauncherTarget>();
    bool gamePreviewActive, consoleReading;

    internal void StartGamePreview()
    {
        gamePreviewActive = true;
        StartForegroundMonitor();
        OpenGameConsole();
        ResumeLocalChat();
        RestoreMobileNetwork();
    }

    void OpenGameConsole()
    {
        if (exiting) return;
        CloseDockPicker();
        nint anchor = Native.GetForegroundWindow();
        HideLauncherImmediately();
        if (gameConsole is { } existing) { existing.Present(); return; }
        var console = CreateGameConsole(anchor);
        console.Present();
        RefreshConsoleLibrary();
    }

    GameConsoleWindow CreateGameConsole(nint anchor)
    {
        var console = new GameConsoleWindow(anchor, settings,
            LaunchConsoleEntry, OpenLocalChat, RefreshConsoleLibrary, Save) { DesktopShortcut = desktopGameShortcut };
        gameConsole = console;
        AttachConsoleChat(console);
        AttachConsoleRun(console);
        ReattachDesktopGame();
        console.ConnectPhone(() => MobileOptions(console));
        ConfigurePhoneEntry(console.PhoneButton, console.PhoneIcon, console.PhoneCaption, console);
        console.Closed += (_, _) =>
        {
            if (!ReferenceEquals(gameConsole, console)) return;
            gameConsole = null;
            if (gameRun is { Window: null, Previous: not null } pending) CancelConsoleLaunch(pending);
            KeepGameOnDesktop();
            EndConsoleRun();
            RefreshFullscreen();
            consoleSteam = Array.Empty<Item>();
            consolePacks = Array.Empty<ImLauncherTarget>();
            consoleReading = false;
            if (gamePreviewActive && !exiting) RequestExit();
        };
        return console;
    }

    async void RefreshConsoleLibrary()
    {
        if (consoleReading || gameConsole is not { } console) return;
        consoleReading = true;
        console.SetLoading();
        try
        {
            if (apps.Count == 0) _ = LoadApps();
            var local = await Task.Run(() =>
            {
                var steam = Catalog.SteamGames().ToArray();
                var packs = ImLauncherIntegration.Read() is { } catalog
                    ? ImLauncherIntegration.Targets(catalog).ToArray() : Array.Empty<ImLauncherTarget>();
                return (steam, packs);
            });
            if (ReferenceEquals(gameConsole, console))
            {
                consoleSteam = local.steam;
                consolePacks = local.packs;
                FillConsoleLibrary();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            if (ReferenceEquals(gameConsole, console))
            {
                FillConsoleLibrary();
                console.ShowFailure("Не удалось обновить библиотеку.");
            }
        }
        finally { if (ReferenceEquals(gameConsole, console)) consoleReading = false; }
    }

    void FillConsoleLibrary()
    {
        if (gameConsole is not { } console) return;
        var installed = consoleSteam.Where(item => !Hidden(item))
            .Select(item => new GameConsoleEntry(item.Target, item.Name, "Установлено в Steam", GameConsoleKind.Steam, item));
        var programs = favorites.Concat(apps).Where(item => !Hidden(item) &&
                !item.Target.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(item => item.Target, StringComparer.OrdinalIgnoreCase)
            .Select(item => new GameConsoleEntry(item.Target, item.Name, "Windows", GameConsoleKind.Apps, item));
        var packs = consolePacks.Select(MobileImLauncher.Entry);
        console.SetEntries(installed.Concat(programs).Concat(packs).ToArray());
    }

    async Task LaunchConsoleEntry(GameConsoleEntry entry)
    {
        if (gameConsole is not { } console || exiting) return;
        var run = gameRun is { } tracking && ReferenceEquals(tracking.Entry, entry) ? tracking : null;
        if (entry.App is { } item)
        {
            await ActivateApp(item, launchError: ShowFailure);
            return;
        }
        if (entry.Target is not { } target) return;
        try
        {
            var catalog = await Task.Run(ImLauncherIntegration.Read);
            if (exiting || !ReferenceEquals(gameConsole, console) || run is not null && !ReferenceEquals(gameRun, run)) return;
            if (catalog is null || !ImLauncherIntegration.Targets(catalog).Any(value => value.Id == target.Id && value.Action == target.Action))
            {
                ShowFailure("Сборка или сервер больше недоступны. Обнови библиотеку.");
                return;
            }
            run?.ExpectImLauncher(catalog, target);
            bool started = await Task.Run(() =>
            {
                using var process = Process.Start(ImLauncherIntegration.Command(catalog, target));
                return process is not null;
            });
            if (!started) ShowFailure("Сборка или сервер больше недоступны. Обнови библиотеку.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException)
        {
            ShowFailure("Не удалось открыть «" + target.Name + "» в ImLauncher.");
        }

        void ShowFailure(string message)
        {
            if (exiting || !ReferenceEquals(gameConsole, console)) return;
            if (run is not null && !CancelConsoleLaunch(run)) return;
            console.ShowFailure(message);
        }
    }
}
