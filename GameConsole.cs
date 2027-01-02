using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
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
        if (exiting || !OrbitComponents.Desktop) return;
        OrbitDiagnostics.Record("game","open");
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
            LaunchConsoleEntry, OpenLocalChat, RefreshConsoleLibrary, Save)
        {
            DesktopShortcut = desktopGameShortcut,
            OpenPlayer = current => OpenConsoleAura(current, AuraAppLauncher.Open)
        };
        gameConsole = console;
        if (OrbitComponents.Transport)
        {
            AttachConsoleChat(console);
            console.ConnectPhone(() => MobileOptions(console));
            ConfigurePhoneEntry(console.PhoneButton, console.PhoneIcon, console.PhoneCaption, console);
        }
        AttachConsoleRun(console);
        ReattachDesktopGame();
        console.AppearanceCommitted += () =>
        {
            if (page != "Настройки" || settingsGroup != SettingsGroup.Appearance) return;
            if (launcher.IsVisible && !DesktopWorkPaused) RenderResults(results?.VerticalOffset);
            else refreshAfterMenu = true;
        };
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

    delegate Task<MusicOpenResult> PlayerActivation(Func<bool> current,
        IReadOnlyList<RunningApp>? groups, Func<Task>? beforeTray);

    async Task<MusicOpenResult?> OpenConsoleAura(Func<bool> consoleCurrent, PlayerActivation activate)
    {
        if (exiting || !consoleCurrent()) return null;
        // Capture the dock's latest immutable snapshot on the UI thread, not at console creation.
        var groups = runningApps;
        int request = Interlocked.Increment(ref appActivation);
        bool Current() => !Volatile.Read(ref exiting) && request == Volatile.Read(ref appActivation) && consoleCurrent();
        var result = await Task.Run(() => activate(Current, groups, () => PrepareNotificationArea(Current)));
        return Current() ? result : null;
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
                console.ShowFailure("Не удалось обновить библиотеку.", restoreWindow: false);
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

    async Task<MobileLaunchOutcome> LaunchConsoleEntry(GameConsoleEntry entry, Func<bool>? allowed)
    {
        if (gameConsole is not { } console || exiting) return MobileLaunchOutcome.Unavailable;
        var run = gameRun is { } tracking && ReferenceEquals(tracking.Entry, entry) ? tracking : null;
        bool Current() => !Volatile.Read(ref exiting) && ReferenceEquals(Volatile.Read(ref gameConsole), console) &&
            (run is null || ReferenceEquals(Volatile.Read(ref gameRun), run)) && (allowed == null || allowed());
        MobileLaunchOutcome Cancelled()
        {
            if (run is not null) CancelConsoleLaunch(run);
            return allowed?.Invoke() == false ? MobileLaunchOutcome.Forbidden : MobileLaunchOutcome.Unavailable;
        }

        if (!Current()) return Cancelled();
        if (entry.App is { } item)
        {
            var result = await ActivateApp(item, launchError: ShowFailure, allowed: Current, fromConsole: true);
            if (result == WindowActivation.Foreground) return MobileLaunchOutcome.Accepted;
            if (run != null) CancelConsoleLaunch(run);
            if (allowed?.Invoke() == false) return MobileLaunchOutcome.Forbidden;
            return result == WindowActivation.Busy ? MobileLaunchOutcome.Busy : MobileLaunchOutcome.Unavailable;
        }
        if (entry.Target is not { } target) return Cancelled();
        try
        {
            var catalog = await Task.Run(ImLauncherIntegration.Read);
            if (!Current()) return Cancelled();
            var targets = catalog is null ? Array.Empty<ImLauncherTarget>() : ImLauncherIntegration.Targets(catalog).ToArray();
            var current = targets.FirstOrDefault(value => value.Id == target.Id && value.Action == target.Action);
            if (catalog is null || current is null)
            {
                ShowFailure("Сборка или сервер больше недоступны. Обнови библиотеку.");
                return MobileLaunchOutcome.Unavailable;
            }
            if (current.LinkedPackId != target.LinkedPackId)
            {
                consolePacks = targets;
                FillConsoleLibrary();
                ShowFailure("У сервера другая сборка. Проверь её и снова нажми «Войти».");
                return MobileLaunchOutcome.Unavailable;
            }
            run?.ExpectImLauncher(catalog, current);
            bool started = await Task.Run(() =>
            {
                var command = ImLauncherIntegration.Command(catalog, current);
                if (!Current()) return false;
                using var process = Process.Start(command);
                return process is not null;
            });
            if (started) return MobileLaunchOutcome.Accepted;
            if (!Current()) return Cancelled();
            ShowFailure("Сборка или сервер больше недоступны. Обнови библиотеку.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException)
        {
            ShowFailure("Не удалось открыть «" + target.Name + "» в ImLauncher.");
        }
        return MobileLaunchOutcome.Unavailable;

        void ShowFailure(string message)
        {
            if (exiting || !ReferenceEquals(gameConsole, console)) return;
            if (run is not null && !CancelConsoleLaunch(run)) return;
            if (allowed is null) console.ReportLaunchIssue(entry, message);
        }
    }
}
