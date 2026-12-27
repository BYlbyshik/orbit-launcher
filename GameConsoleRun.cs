using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Orbit;

sealed record GameLaunchProfile(bool QuietDesktop, bool PauseCharts, bool ReturnToConsole, bool ControllerShortcut = false)
{
    internal static GameLaunchProfile For(Preferences settings, GameConsoleEntry entry) =>
        settings.GameLaunchProfiles is { } profiles && profiles.TryGetValue(entry.Key, out var saved) && saved is not null
            ? saved : entry.Kind == GameConsoleKind.Apps ? new(false, false, false) : new(true, false, true);
}

sealed class GameConsoleRun(GameConsoleEntry entry, GameLaunchProfile profile, long start, GameConsoleRun? previous = null)
{
    internal GameConsoleEntry Entry { get; } = entry;
    internal GameLaunchProfile Profile { get; set; } = profile;
    internal long HandoffUntil { get; } = start + 1400;
    internal long ObserveUntil { get; } = start + 120000;
    internal RunningWindow? Window { get; set; }
    internal nint Candidate { get; private set; }
    internal int Observation { get; private set; }
    internal bool Inspecting { get; set; }
    internal long LastActive { get; set; }
    internal bool Foreground { get; set; }
    internal bool InHandoff { get; set; } = true;
    // Keep only the last confirmed game while a replacement is still launching.
    // A chain of failed attempts must not retain older sessions.
    internal GameConsoleRun? Previous { get; private set; } = previous?.Window is not null ? previous : previous?.Previous;
    internal string? ImLauncher { get; private set; }
    Guid? imPack;
    internal Guid? ConfirmedPack => Entry.Kind == GameConsoleKind.Packs && Window is not null ? imPack : null;
    long imLaunchTime;
    internal long NextInspection { get; private set; }
    int retries;
    long firstMatch, replacementUntil;
    bool replacementUsed;
    internal bool ChangingWindows => replacementUntil != 0;
    // The short shell handoff controls the quiet profile. A slow native or
    // Java game can still be launching long after focus has returned to Orbit.
    internal bool Handoff => InHandoff || ChangingWindows;
    internal bool TracksStartup => Entry.Kind == GameConsoleKind.Packs ||
        Entry is { Kind: GameConsoleKind.Steam, App.SteamInstallDirectory.Length: > 0 };
    internal bool Waiting => Handoff || Window is null && Environment.TickCount64 < ObserveUntil && TracksStartup;

    // Keep the user's performance profile across a short bootstrap-to-game
    // window gap, but release it as soon as another application takes focus.
    bool ProfileActive => Foreground || InHandoff || ChangingWindows && LastActive != 0;
    internal bool Quiet => Profile.QuietDesktop && ProfileActive;
    internal bool PauseCharts => Profile.PauseCharts && ProfileActive;
    internal bool ShouldReturn(long now, nint foreground) => Profile.ReturnToConsole &&
        (Window is not null || ChangingWindows) && LastActive > 0 && now - LastActive is >= 0 and < 3200 &&
        foreground != 0 && Native.IsDesktopWindow(foreground);

    internal void Match(RunningWindow window, long now)
    {
        if (firstMatch == 0) firstMatch = now;
        Previous = null;
        InHandoff = false;
        Window = window;
        Foreground = true;
        LastActive = now;
        replacementUntil = NextInspection = 0;
    }

    // A server entry names the server, so its pack can only be recovered from
    // the catalog resolved at launch. Never infer it from the entry key.
    internal static GameConsoleRun Reattach(GameConsoleEntry entry, GameLaunchProfile profile,
        RunningWindow window, Guid? confirmedPack) => new(entry, profile, Environment.TickCount64)
    {
        InHandoff = false, Window = window, imPack = confirmedPack
    };

    internal void ExpectImLauncher(ImLauncherCatalog catalog, ImLauncherTarget target)
    {
        ImLauncher = catalog.Executable;
        imPack = target.Action == "launch" ? target.Id :
            catalog.Servers.FirstOrDefault(server => server?.Id == target.Id)?.Pack;
        // GetProcessTimes returns a UTC FILETIME. Timestamp only a verified
        // launch, not a restored desktop session or an existing game window.
        imLaunchTime = DateTime.UtcNow.ToFileTimeUtc();
        ChangeCandidate(0);
    }

    internal void RetryInspection(long now)
    {
        // The foreground event can precede both visibility and process metadata.
        // Bound retries to startup so an unrelated foreground window is never polled indefinitely.
        NextInspection = Window is null && now < ObserveUntil && retries < 2 ? now + (++retries * 350) : 0;
    }

    internal bool WaitForReplacement(long now)
    {
        if (ChangingWindows) return now < replacementUntil;
        if (replacementUsed || Entry.Kind == GameConsoleKind.Apps || firstMatch == 0 || LastActive == 0 ||
            now - firstMatch > 12000 || now - LastActive >= 1500) return false;
        // Allow one short gap between a bootstrap window and the main game process.
        replacementUsed = true;
        replacementUntil = now + 1450;
        Window = null;
        Foreground = false;
        ChangeCandidate(0);
        return true;
    }

    internal void ChangeCandidate(nint handle)
    {
        Candidate = handle;
        Observation++;
        Inspecting = false;
        NextInspection = retries = 0;
    }

    internal RunningWindow? Inspect(nint handle, RunningWindow? prior, string? launcher)
    {
        var app = RunningApps.InspectGameWindow(handle);
        var window = app?.Windows.FirstOrDefault(candidate => candidate.Handle == handle);
        return app is not null && window is not null && Matches(app, window, prior, launcher) ? window : null;
    }

    // Resolve only on an explicit resume request. A game can recreate its main HWND
    // hours after launch, well after the startup observation deadline.
    internal static RunningWindow? FindResumeWindow(RunningWindow previous)
    {
        if (!RunningApps.GameProcessStillRunning(previous)) return null;
        if (RunningApps.CanPreview(previous)) return previous;
        // A shared host (e.g. ApplicationFrameHost) can own other apps' windows.
        // Leave those to the normal foreground inspection path.
        if (previous.OwnerProcessId != previous.AppProcessId) return null;
        try
        {
            using var process = Process.GetProcessById((int)previous.AppProcessId);
            var candidate = previous with { Handle = process.MainWindowHandle };
            return RunningApps.CanPreview(candidate) && RunningApps.GameProcessStillRunning(candidate) ? candidate : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or
            ArgumentException or NotSupportedException) { return null; }
    }

    internal bool Matches(RunningApp app, RunningWindow window, RunningWindow? prior, string? launcher)
    {
        if (prior is not null)
        {
            if (prior.AppProcessId == window.AppProcessId)
                return prior.ProcessStarted > 0 && prior.ProcessStarted == window.ProcessStarted;
            // Do not hand a long-running session to another copy of the same
            // executable or a helper from the same Steam directory.
            if (Environment.TickCount64 >= ObserveUntil ||
                Entry.Kind == GameConsoleKind.Packs && RunningApps.GameProcessStillRunning(prior)) return false;
        }
        switch (Entry.Kind)
        {
            case GameConsoleKind.Steam:
                return Entry.App?.SteamInstallDirectory is { Length: > 0 } directory && IsBelow(app.Executable, directory);
            case GameConsoleKind.Apps:
                return Entry.App is { } item && RunningApps.Matches(item, app);
            case GameConsoleKind.Packs:
                if (launcher is null || Path.GetFileName(app.Executable).ToLowerInvariant() is not ("java.exe" or "javaw.exe"))
                    return false;
                // The same launcher can parent several Java games. A pre-existing
                // process is eligible only when it is the confirmed instance of
                // this pack (including a server join that reuses the same game).
                if (window.ProcessStarted < imLaunchTime &&
                    (imPack is null || Previous is not { Window: { } known } old || old.imPack != imPack ||
                     known.AppProcessId != window.AppProcessId || known.ProcessStarted != window.ProcessStarted)) return false;
                return RunningApps.IsLaunchedBy(window, launcher);
            default:
                return false;
        }
    }

    internal static bool IsBelow(string executable, string directory)
    {
        if (!Path.IsPathFullyQualified(executable) || !Path.IsPathFullyQualified(directory)) return false;
        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(executable).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }
}

sealed partial class OrbitSession
{
    readonly DispatcherTimer gameRunWatch = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(850) };
    GameConsoleRun? gameRun;
    bool restoringConsoleGame;

    bool GameRequiresQuiet => gameRun?.Quiet == true;
    bool GamePausesCharts => gameRun?.PauseCharts == true && gameConsole?.IsConsoleForeground != true;

    void AttachConsoleRun(GameConsoleWindow console)
    {
        console.LaunchStarting += BeginConsoleRun;
        console.LaunchProfileChanged += ConsoleRunProfileChanged;
        console.ResumeGameRequested += ResumeConsoleGame;
        console.ForegroundChanged += active =>
        {
            if (active && gameRun is { } run)
            {
                run.ChangeCandidate(0);
                run.Foreground = run.InHandoff = false;
                run.LastActive = 0;
            }
            if (!ApplyDesktopFocus()) RefreshIncomingCallNotice();
        };
    }

    void BeginConsoleRun(GameConsoleEntry entry)
    {
        if (exiting) return;
        // Opening an auxiliary program or hosting a server should not displace a running game.
        if (entry.Target?.Action == "host") return;
        var profile = GameLaunchProfile.For(settings, entry);
        if (entry.Kind == GameConsoleKind.Apps && !profile.QuietDesktop && !profile.PauseCharts &&
            !profile.ReturnToConsole && !profile.ControllerShortcut &&
            gameRun is { Entry.Kind: not GameConsoleKind.Apps } active && (active.Window != null || active.Waiting)) return;
        gameRun = new GameConsoleRun(entry, profile, Environment.TickCount64, gameRun);
        if (!monitor.IsEnabled) gameRunWatch.Start();
        ApplyDesktopFocus();
    }

    // An error may arrive after a second request, even for the same entry.
    // Restore only the process identity, never stale focus, an in-flight
    // inspection, or permission to steal focus on a later process exit.
    bool CancelConsoleLaunch(GameConsoleRun attempt)
    {
        if (!ReferenceEquals(gameRun, attempt) || attempt.Window is not null) return false;
        if (attempt.Previous is { Window: { } window } prior && RunningApps.GameProcessStillRunning(window))
        {
            prior.ChangeCandidate(0);
            prior.InHandoff = prior.Foreground = false;
            prior.LastActive = 0;
            gameRun = prior;
            ApplyDesktopFocus();
        }
        else EndConsoleRun();
        return true;
    }

    void ConsoleRunProfileChanged(GameConsoleEntry entry, GameLaunchProfile profile)
    {
        if (gameRun is not { } run) return;
        // A pending launch may fail or time out after the user edits the last
        // confirmed game. Keep its saved choices without applying them to a different game.
        if (run.Previous is { } prior && prior.Entry.Key == entry.Key) prior.Profile = profile;
        if (run.Entry.Key != entry.Key) return;
        run.Profile = profile;
        ApplyDesktopFocus();
    }

    void ObserveConsoleGame(nint foreground)
    {
        if (gameRun is not { } run) return;
        long now = Environment.TickCount64;
        if (run.InHandoff && now >= run.HandoffUntil) run.InHandoff = false;
        // The foreground hook often precedes the next 950 ms lifetime check.
        // Detect an exited bootstrap before re-enabling the dock and timers.
        if (run.Window is { } previous && !RunningApps.IsSameGameWindow(previous) &&
            !RunningApps.GameProcessStillRunning(previous))
            run.WaitForReplacement(now);
        bool external = foreground != 0 && !Native.IsOwnWindow(foreground) && !Native.IsDesktopWindow(foreground);
        bool changed = foreground != run.Candidate;
        if (changed) run.ChangeCandidate(foreground);
        run.Foreground = external && run.Window is { } tracked && tracked.Handle == foreground &&
            RunningApps.IsSameGameWindow(tracked);
        if (run.Foreground) run.LastActive = now;
        else if (external && !run.Inspecting && (changed || run.NextInspection > 0 && now >= run.NextInspection)
            && (now < run.ObserveUntil || run.Window is not null))
            InspectConsoleCandidate(run, foreground);
    }

    async void InspectConsoleCandidate(GameConsoleRun run, nint handle)
    {
        // Resolving a shortcut, a packaged app or Java's parent can take longer than a frame.
        // Do not block the high-priority foreground hook, or adopt a stale result after Alt+Tab.
        int observation = run.Observation;
        run.Inspecting = true;
        var prior = run.Window;
        var launcher = run.ImLauncher;
        RunningWindow? result = null;
        try { result = await Task.Run(() => run.Inspect(handle, prior, launcher)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        if (exiting || !ReferenceEquals(gameRun, run) || observation != run.Observation || run.Candidate != handle) return;
        run.Inspecting = false;
        run.InHandoff = false;
        if (result is not null && RunningApps.IsSameGameWindow(result))
        {
            bool firstWindow = prior is null && !run.ChangingWindows;
            run.Match(result, Environment.TickCount64);
            // A successful Process.Start is not a window. Keep the scene behind
            // the launcher until the requested process actually owns focus.
            if (firstWindow && gameConsole is { IsVisible: true } console && console.CurrentForeground() == handle)
                console.MinimizeForGame();
        }
        else
        {
            // A confirmed switch away must not pull the console back over
            // a user's desktop if both windows close in quick succession.
            run.LastActive = 0;
            run.RetryInspection(Environment.TickCount64);
        }
        ApplyDesktopFocus();
    }

    void TickConsoleRun()
    {
        if (gameRun is null || exiting) { gameRunWatch.Stop(); return; }
        RefreshFullscreen();
        CheckConsoleGameLifetime();
    }

    void CheckConsoleGameLifetime()
    {
        if (!exiting && desktopGame is not null) CheckDesktopGame();
        if (gameRun is not { } run || exiting) return;
        long now = Environment.TickCount64;
        if (run.Inspecting && now < run.ObserveUntil) return;
        // Return only when the tracked process exited and the desktop is still in front.
        if (run.ChangingWindows || run.Window is { } window && !RunningApps.GameProcessStillRunning(window))
        {
            if (run.WaitForReplacement(now)) { ApplyDesktopFocus(); return; }
            nint foreground = Native.GetForegroundWindow();
            bool returnNow = run.ShouldReturn(now, foreground);
            EndConsoleRun();
            if (returnNow && foreground == Native.GetForegroundWindow()) gameConsole?.Present();
        }
        else if (run.Window is null && now >= run.ObserveUntil && CancelConsoleLaunch(run) && run.TracksStartup)
            gameConsole?.ReportLaunchIssue(run.Entry, "Окно игры не найдено. Проверьте запуск в лаунчере.");
    }

    void UpdateConsoleRun()
    {
        gameConsole?.UpdateIslandTarget(gameRun is { Foreground: true } ? gameRun.Window : null);
        gameConsole?.WatchGameController(gameRun is { Foreground: true, Profile.ControllerShortcut: true } ? gameRun.Window : null);
        gameConsole?.SetGameRun(gameRun?.Window is not null ? gameRun.Entry : null,
            waiting: gameRun?.Handoff == true, chartsPaused: GamePausesCharts, monitoring: gameRun?.Entry,
            openingKey: gameRun is { Waiting: true } pending ? pending.Entry.Key : null);
        PublishMobileGame();
    }

    void PublishMobileGame()
    {
        if (mobileHost is not { } host) return;
        var run = gameRun;
        var entry = run is { Waiting: true } or { Window: not null } ? run.Entry : desktopGame?.Entry;
        host.UpdateGameActivity(entry?.MobileKey, run?.Waiting == true, entry?.Target?.LinkedPackId);
    }

    void EndConsoleRun()
    {
        if (gameRun is null) return;
        gameRun = null;
        gameRunWatch.Stop();
        ApplyDesktopFocus();
    }

    void ResumeWindowUnavailable(GameConsoleRun run, RunningWindow window)
    {
        // Keep the process identity while no HWND is available. The next
        // foreground change or manual retry can recover the same game.
        run.ChangeCandidate(0);
        if (!RunningApps.GameProcessStillRunning(window)) EndConsoleRun();
        else
        {
            run.Foreground = false;
            ApplyDesktopFocus();
        }
    }

    async Task<MobileLaunchOutcome> ResumeConsoleGame(Func<bool>? allowed)
    {
        if (restoringConsoleGame) return MobileLaunchOutcome.Busy;
        if (gameConsole is not { } console || gameRun is not { Window: { } window } run)
            return MobileLaunchOutcome.Unavailable;
        if (allowed?.Invoke() == false) return MobileLaunchOutcome.Forbidden;
        int activation = Interlocked.Increment(ref appActivation);
        // The foreground hook can observe a recreated HWND during the await.
        // Match the process lifetime, not the identity of the old record.
        bool Current() => !Volatile.Read(ref exiting) && Volatile.Read(ref appActivation) == activation &&
            ReferenceEquals(Volatile.Read(ref gameRun), run) && ReferenceEquals(Volatile.Read(ref gameConsole), console) &&
            run.Window is { } now && now.AppProcessId == window.AppProcessId && now.ProcessStarted == window.ProcessStarted &&
            (allowed == null || allowed());
        restoringConsoleGame = true;
        try
        {
            var (result, target) = await Task.Run(() => RunningApps.ResumeConfirmed(run.Entry, window, Current,
                () => PrepareNotificationArea(Current)));
            if (!Current()) return allowed?.Invoke() == false ? MobileLaunchOutcome.Forbidden : MobileLaunchOutcome.Unavailable;
            if (target is not null && run.Window?.Handle != target.Handle)
            {
                run.ChangeCandidate(0);
                run.Window = target;
                run.Foreground = false;
                ApplyDesktopFocus();
            }
            if (result == WindowActivation.Foreground)
            {
                console.MinimizeForGame();
                RefreshFullscreen();
                return MobileLaunchOutcome.Accepted;
            }
            if (result is WindowActivation.Unavailable or WindowActivation.Background)
            {
                ResumeWindowUnavailable(run, window);
                if (allowed is null) console.ShowFailure("Окно игры пока недоступно.", restoreWindow: false);
            }
            else if (allowed is null)
                console.ShowFailure(result == WindowActivation.Busy ? "Окно игры пока не отвечает." : "Windows ждёт подтверждения в панели задач.",
                    restoreWindow: false);
            return result == WindowActivation.Busy ? MobileLaunchOutcome.Busy : MobileLaunchOutcome.Unavailable;
        }
        finally { restoringConsoleGame = false; }
    }
}
