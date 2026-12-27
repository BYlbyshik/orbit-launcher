using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Orbit;

// Compiled only by Check-GameConsole.ps1, with its own profile in a new temporary directory.
static class GameConsoleChecks
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args is ["--orbit", "launch" or "join" or "host", var target] &&
            Path.GetFileName(Environment.ProcessPath) == "ImLauncher.Test.exe" && Guid.TryParseExact(target, "D", out _))
        {
            File.AppendAllText("im-" + args[1] + ".txt", target + Environment.NewLine);
            return 0;
        }
        if (TrayRestoreChecks.Fixture(args) is int fixture) return fixture;
        if (TaskbarRecoveryChecks.FixtureProcess(args) is int result) return result;
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (args is ["--test-window"] or ["--mobile-window"] or ["--recreate-window"])
        {
            static Window CreateFixture() => new Window
            {
                Width = 96, Height = 96, ShowActivated = false, Opacity = 0, ShowInTaskbar = false,
                WindowStyle = WindowStyle.None, Title = "Orbit window fixture"
            };
            var child = CreateFixture();
            void Shutdown(object? sender, EventArgs e) => application.Shutdown();
            child.Closed += Shutdown;
            child.Show();
            if (args[0] == "--recreate-window")
            {
                var swap = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                swap.Tick += (_, _) =>
                {
                    if (!File.Exists("recreate")) return;
                    swap.Stop();
                    var old = child;
                    child = CreateFixture();
                    child.Closed += Shutdown;
                    var next = new WindowInteropHelper(child).EnsureHandle();
                    old.Closed -= Shutdown;
                    old.Close();
                    File.WriteAllText("gap", "ready");
                    var show = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                    show.Tick += (_, _) =>
                    {
                        if (!File.Exists("show-replacement")) return;
                        show.Stop();
                        child.Show();
                        File.WriteAllText("new.tmp", next.ToString());
                        File.Move("new.tmp", "new.txt");
                    };
                    show.Start();
                };
                swap.Start();
            }
            File.WriteAllText("handle.tmp", new WindowInteropHelper(child).Handle.ToString());
            File.Move("handle.tmp", "handle.txt");
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(args[0] == "--mobile-window" ? 600 : 25) };
            timeout.Tick += (_, _) => child.Close();
            timeout.Start();
            return application.Run();
        }

        int exitCode = 1;
        application.Startup += async (_, _) =>
        {
            try
            {
                typeof(Catalog).GetProperty("Data", BindingFlags.Static | BindingFlags.NonPublic)!
                    .SetValue(null, Path.GetFullPath("profile"));
                if (args is ["--tray"])
                {
                    await TrayRestoreChecks.Run(application);
                    exitCode = 0;
                    return;
                }
                if (args is ["--taskbar"])
                {
                    await TaskbarRecoveryChecks.Run();
                    exitCode = 0;
                    return;
                }
                if (args is ["--steam"])
                {
                    MenuTheme.Install(application);
                    SteamLibraryChecks.Prepare();
                    using var desktop = new OrbitSession(application, preview: false);
                    await desktop.CheckSteamLibrary();
                    exitCode = 0;
                    return;
                }
                if (args is ["--game-direct"])
                {
                    MenuTheme.Install(application);
                    await GameConsoleWindow.CheckDirectGameCalls();
                    exitCode = 0;
                    return;
                }
                if (args is ["--game-player"])
                {
                    MenuTheme.Install(application);
                    await GameConsoleWindow.CheckPlayerSeek();
                    await GameConsoleWindow.CheckQuickVolumePad();
                    await GameConsoleWindow.CheckPlayerStandby();
                    exitCode = 0;
                    return;
                }
                if (args is ["--covers"])
                {
                    MenuTheme.Install(application);
                    await GameConsoleWindow.CheckCoverTransitions();
                    exitCode = 0;
                    return;
                }
                if (args is ["--boards"])
                {
                    MenuTheme.Install(application);
                    await GameConsoleWindow.CheckBoards();
                    exitCode = 0;
                    return;
                }
                if (args is ["--sampling"])
                {
                    await Task.Run(WidgetSamplingChecks.Run);
                    exitCode = 0;
                    return;
                }
                if (args is ["--frame-timing"])
                {
                    MenuTheme.Install(application);
                    await FrameTimingChecks.Run(application);
                    exitCode = 0;
                    return;
                }
                if (args is ["--game-chat"] or ["--phone-viewer"] or ["--direct-phone"])
                {
                    MenuTheme.Install(application);
                    Catalog.Save(new Preferences { CallNotifications = false, UseWindowsAccent = false,
                        GameConsoleTheme = GameConsoleTheme.Violet });
                    using var desktop = new OrbitSession(application, preview: false, desktopPreview: true);
                    if (args[0] == "--direct-phone") await desktop.CheckDirectPhone();
                    else await desktop.CheckGameChat(args[0] == "--phone-viewer");
                    exitCode = 0;
                    return;
                }
                if (args is ["--desktop-windows"])
                {
                    MenuTheme.Install(application);
                    using var desktop = new OrbitSession(application, preview: false, desktopPreview: true);
                    await desktop.CheckWindowsCycle();
                    exitCode = 0;
                    return;
                }
                using var session = new OrbitSession(application, preview: false);
                if (args is ["--mobile-emulator"])
                {
                    await session.CheckAndroidRemote();
                    exitCode = 0;
                    return;
                }
                await OrbitSession.CheckDesktopSession(application);
                await session.CheckGameRuns();
                await session.CheckPhoneLaunch();
                await GameConsoleWindow.CheckQuickLaunch(args.Contains("--quick-screens"));
                await TaskbarRecoveryChecks.Run();
                await CheckBridge();
                await GameConsoleWindow.CheckPlayerSeek();
                if (args.Contains("--check-audio")) await Task.Run(CheckAppAudio);
                if (args.Contains("--inspect-aura"))
                {
                    var readOnly = await Task.Run(() => new AppAudioSession(AuraAppLauncher.FindExecutable).Read());
                    Console.WriteLine("AURA render session found (read-only): " + (readOnly is not null));
                }
                exitCode = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { application.Shutdown(); }
        };
        application.Run();
        return exitCode;
    }

    internal static async Task Until(Func<bool> ready)
    {
        long deadline = Environment.TickCount64 + 7500;
        while (!ready())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Timed out waiting for fixture.");
            await Task.Delay(20);
        }
    }

    [DllImport("user32.dll")] internal static extern nint GetShellWindow();

    static async Task CheckBridge()
    {
        var folder = Directory.CreateDirectory(Path.GetFullPath("test-player")).FullName;
        var bridge = new AuraMusicBridge(folder);
        void Write(string file, object data) => File.WriteAllBytes(Path.Combine(folder, file), JsonSerializer.SerializeToUtf8Bytes(data));
        void State(string track, int age = 0) => Write("state.json", new
        {
            version = 1, stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - age,
            session = "fixture", track, title = "Orbit", artwork = true, duration = 180, rate = 1
        });
        State("first");
        Write("cover.json", new { track = "first", image = "invalid!" });
        if (bridge.Read(false) is not { Track.Art: null })
            throw new InvalidOperationException("Bad cover suppressed playback or produced an image.");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { 70, 42, 91, 255 }, 4)));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        Write("cover.json", new { track = "first", image = Convert.ToBase64String(buffer.ToArray()) });
        await Until(() => bridge.Read(false)?.Track.Art != null);
        if (!bridge.Send("fixture", MusicCommand.Seek, 71, "first"))
            throw new InvalidOperationException("Valid seek rejected.");
        var path = Path.Combine(folder, "command.json");
        var original = File.ReadAllText(path);
        using var command = JsonDocument.Parse(original);
        var root = command.RootElement;
        if (root.GetProperty("position").GetDouble() != 71 || root.GetProperty("track").GetString() != "first" ||
            root.GetProperty("command").GetString() != "seek" || root.GetProperty("session").GetString() != "fixture")
            throw new InvalidOperationException("Unexpected seek payload.");
        if (new[] { -1d, 181d, double.NaN, double.PositiveInfinity }.Any(p => bridge.Send("fixture", MusicCommand.Seek, p, "first")) ||
            bridge.Send("other", MusicCommand.Seek, 9, "first") || bridge.Send("fixture", MusicCommand.Seek, 9))
            throw new InvalidOperationException("Invalid seek accepted.");
        State("second");
        if (bridge.Send("fixture", MusicCommand.Seek, 9, "first"))
            throw new InvalidOperationException("Seek crossed a track change.");
        if (bridge.Send("fixture", MusicCommand.Next, 0, "first") ||
            bridge.Send("old-session", MusicCommand.Play, 0, "second") || File.ReadAllText(path) != original)
            throw new InvalidOperationException("Stale island track or session overrode playback.");
        State("second", 8000);
        if (bridge.Send("fixture", MusicCommand.Seek, 8, "second") || File.ReadAllText(path) != original)
            throw new InvalidOperationException("A stale command overwrote a valid seek.");
        Console.WriteLine("AURA fixture: delayed cover recovery, seek position, range, cache race and session freshness passed.");
    }

    static void CheckAppAudio()
    {
        string processPath = Environment.ProcessPath!;
        if (RunningApps.MatchingProcessStart((uint)Environment.ProcessId, processPath) <= 0 ||
            RunningApps.MatchingProcessStart((uint)Environment.ProcessId, processPath[..^1]) != 0 ||
            RunningApps.MatchingProcessStart((uint)Environment.ProcessId, processPath[..^1] + "!") != 0)
            throw new InvalidOperationException("Audio scan did not match exactly one executable path.");
        // A short loop of digital silence in the temporary test executable's own render session.
        // Never open a real player and never write to an endpoint or to another process.
        using var pcm = new MemoryStream();
        using var writer = new BinaryWriter(pcm, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + 96000);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(48000);
        writer.Write(96000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(96000);
        writer.Write(new byte[96000]);
        pcm.Position = 0;
        using var silence = new System.Media.SoundPlayer(pcm);
        silence.PlayLooping();
        var audio = new AppAudioSession(() => Environment.ProcessPath);
        AppAudioLevel? initial = null;
        for (int attempt = 0; attempt < 30 && initial is null; attempt++)
        {
            System.Threading.Thread.Sleep(100);
            initial = audio.Read();
        }
        if (initial is null || initial.Key.ProcessId != Environment.ProcessId)
            throw new InvalidOperationException("The private silent output session could not be located.");
        var key = initial.Key;
        try
        {
            if (audio.Change(key with { Instance = key.Instance + "-stale" }, 12, null) is not null ||
                audio.Change(key with { Started = key.Started - 1 }, 19, null) is not null ||
                audio.Change(key, -1, null) is not null || audio.Change(key, 101, null) is not null ||
                audio.Read() != initial)
                throw new InvalidOperationException("Invalid volume or stale process/session was accepted.");
            if (audio.Change(key, 23, null) is not { Percent: 23 } ||
                audio.Change(key, null, true) is not { Percent: 23, Muted: true } ||
                audio.Change(key, 17, null) is not { Percent: 17, Muted: true } ||
                audio.Read() is not { Percent: 17, Muted: true })
                throw new InvalidOperationException("Audio volume and mute changed each other.");
        }
        finally
        {
            var restored = audio.Change(key, initial.Percent, initial.Muted);
            silence.Stop();
            if (restored != initial) throw new InvalidOperationException("Failed to restore the private session.");
        }
        Console.WriteLine("Silent test session: Windows volume/mute, invalid levels, identity guards and restoration passed.");
    }
}

sealed partial class OrbitSession
{
    internal async Task CheckGameRuns()
    {
        static void Check(bool success, string detail)
        {
            if (!success) throw new InvalidOperationException(detail);
        }

        string exe = Environment.ProcessPath!;
        string directory = Path.GetDirectoryName(exe)!;
        var game = new Item("Demo", "steam://rungameid/9999917") { SteamInstallDirectory = directory };
        var entry = new GameConsoleEntry(game.Target, game.Name, "Local", GameConsoleKind.Steam, game);
        var program = new GameConsoleEntry(exe, "Demo", "Local", GameConsoleKind.Apps, new Item("Demo", exe));
        var pack = new GameConsoleEntry("pack", "Demo", "Local", GameConsoleKind.Packs);
        Check(GameConsoleRun.IsBelow(exe, directory.ToUpperInvariant()) &&
            !GameConsoleRun.IsBelow(directory + "-extra/game.exe", directory) &&
            !GameConsoleRun.IsBelow(Path.Combine(directory, "..", "game.exe"), directory), "Steam directory boundary");
        Check(GameLaunchProfile.For(settings, program) == new GameLaunchProfile(false, false, false) &&
            GameLaunchProfile.For(settings, pack) == new GameLaunchProfile(true, false, true), "Profile defaults");
        GameConsoleWindow.CheckControllerReader();
        await GameConsoleWindow.CheckSlowControllerProbe();

        var console = gameConsole = new GameConsoleWindow(0, settings, (_, _) => Task.FromResult(MobileLaunchOutcome.Accepted), _ => { }, () => { }, Save);
        AttachConsoleRun(console);
        console.SetEntries(new[] { entry, program });
        CheckPhonePanel(console, game, program.App!);
        void Click(string name) => ((Button)console.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click("RunProfileButton");
        Click("ChartsOption");
        Click("ControllerOption");
        Click("RunSaveButton");
        Check(GameLaunchProfile.For(Catalog.Load(), entry) == new GameLaunchProfile(true, true, true, true), "Profile persistence");
        Click("RunProfileButton");
        Click("ControllerOption");
        Click("RunCancelButton");
        Check(GameLaunchProfile.For(settings, entry).ControllerShortcut &&
            !GameLaunchProfile.For(settings, program).ControllerShortcut, "Profile cancel or cross-game leak");
        settings.ContinuousMonitoring = true;
        settings.AutoCheckUpdates = false;
        SetDesktopTimers(false);
        using var child = Process.Start(new ProcessStartInfo(exe, "--test-window")
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden })!;
        await GameConsoleChecks.Until(() => File.Exists("handle.txt"));
        nint handle = (nint)long.Parse(File.ReadAllText("handle.txt"));
        var app = RunningApps.InspectGameWindow(handle) ?? throw new InvalidOperationException("No test window");
        var found = app.Windows.Single();
        Check(found.AppProcessId == child.Id && RunningApps.GameProcessStillRunning(found), "Wrong process");
        await GameConsoleWindow.CheckWindowDeck(app);
        Check(!RunningApps.GameProcessStillRunning(found with { ProcessStarted = found.ProcessStarted + 1 }), "Reused PID");
        var packRun = new GameConsoleRun(pack, new(true, false, true), Environment.TickCount64);
        var java = app with { Executable = Path.Combine(directory, "javaw.exe") };
        Check(packRun.Matches(java, found, null, exe) && !packRun.Matches(app, found, null, exe) &&
            !packRun.Matches(java, found, null, exe + ".other"), "ImLauncher parent chain");
        Check(new GameConsoleRun(program, new(false, false, false), 0).Inspect(handle, null, null) == found, "Windows match");
        Check(!packRun.ShouldReturn(Environment.TickCount64, GameConsoleChecks.GetShellWindow()), "Unconfirmed return");
        Console.WriteLine("Real HWND, child process identity, parent chain, Steam path boundaries and profile persistence passed.");

        BeginConsoleRun(entry);
        Check(gameRunWatch.IsEnabled, "Missing preview watcher");
        // Supply foreground changes deterministically without moving focus on the user's desktop.
        gameRunWatch.Stop();
        var run = gameRun!;
        ObserveConsoleGame(handle);
        ObserveConsoleGame(0);
        await Task.Delay(120);
        Check(run.Window is null && !run.Foreground, "Stale result after rapid Alt+Tab");
        ObserveConsoleGame(handle);
        await GameConsoleChecks.Until(() => !run.Inspecting);
        Check(run.Window == found && run.Foreground && GameRequiresQuiet && GamePausesCharts, "Window match");
        BeginConsoleRun(program);
        Check(ReferenceEquals(run, gameRun), "Utility program displaced the game");
        Check(run.ShouldReturn(run.LastActive + 1, GameConsoleChecks.GetShellWindow()) &&
            !run.ShouldReturn(run.LastActive + 1, handle) && !run.ShouldReturn(run.LastActive + 1, 0) &&
            !run.ShouldReturn(run.LastActive + 5000, GameConsoleChecks.GetShellWindow()), "Auto-return focus guard");
        SetDesktopTimers(DesktopWorkPaused);
        Check(!steamTimer.IsEnabled && !updateTimer.IsEnabled && !widgetTimer.IsEnabled, "Quiet timers");
        ConsoleRunProfileChanged(entry, new(true, false, false));
        SetDesktopTimers(DesktopWorkPaused);
        Check(!widgetTimer.IsEnabled && !steamTimer.IsEnabled && !updateTimer.IsEnabled, "No charts should mean no background ticks");
        await CheckChartSleep();
        ObserveConsoleGame(0);
        SetDesktopTimers(DesktopWorkPaused);
        Check(!run.Foreground && !GameRequiresQuiet && steamTimer.IsEnabled && updateTimer.IsEnabled &&
            !widgetTimer.IsEnabled, "Restore after Alt+Tab with no visible widgets");
        ObserveConsoleGame(handle);
        Check(run.Foreground && !run.Inspecting, "Return should reuse the confirmed window");

        // The same button may start another attempt for the same key before an
        // old asynchronous error arrives. Keep the confirmed game, not a chain
        // of abandoned launches or permission to steal focus from the desktop.
        ConsoleRunProfileChanged(entry, new(true, true, true));
        const string otherTarget = "steam://rungameid/9999918";
        var otherGame = entry with { Key = otherTarget, App = game with { Target = otherTarget } };
        BeginConsoleRun(otherGame);
        var firstAttempt = gameRun!;
        firstAttempt.InHandoff = false;
        UpdateConsoleRun();
        // Admit the request, but deny any further action should this guard regress.
        int admissions = 0;
        Check(firstAttempt.Waiting && !firstAttempt.Quiet && await ActivateApp(otherGame.App!,
            allowed: () => System.Threading.Interlocked.Increment(ref admissions) == 1) == WindowActivation.Busy,
            "a desktop pin repeated the pending launch or kept the quiet profile active");
        BeginConsoleRun(otherGame);
        gameRunWatch.Stop();
        var nextAttempt = gameRun!;
        Check(firstAttempt != nextAttempt && !CancelConsoleLaunch(firstAttempt) && gameRun == nextAttempt,
            "A late failure cancelled another attempt");
        void ToggleConfirmedProfile()
        {
            Click("RunProfileButton");
            Click("QuietOption");
            Click("ChartsOption");
            Click("ReturnOption");
            Click("RunSaveButton");
        }
        var pendingProfile = nextAttempt.Profile;
        ToggleConfirmedProfile();
        var editedProfile = GameLaunchProfile.For(settings, entry);
        Check(editedProfile == new GameLaunchProfile(false, false, false, true) && nextAttempt.Profile == pendingProfile &&
            nextAttempt.Quiet && !nextAttempt.PauseCharts, "Editing the confirmed game changed the pending game's profile");
        Check(CancelConsoleLaunch(nextAttempt) && gameRun == run && run.Window == found &&
            !run.Foreground && !run.Quiet && !run.PauseCharts && !run.ShouldReturn(Environment.TickCount64, GameConsoleChecks.GetShellWindow()) &&
            Equals(((Button)console.FindName("PlayButton")).Content, "Продолжить"), "A failed replacement lost the game or stale focus survived");
        ObserveConsoleGame(handle);
        Check(run.Profile == editedProfile && run.Foreground && !GameRequiresQuiet && !GamePausesCharts &&
            !run.ShouldReturn(run.LastActive + 1, GameConsoleChecks.GetShellWindow()), "Failed launch restored stale profile options");
        gameRun = new GameConsoleRun(otherGame, new(true, false, true), Environment.TickCount64 - 125000, run);
        ToggleConfirmedProfile();
        CheckConsoleGameLifetime();
        Check(gameRun == run && GameConsoleRun.FindResumeWindow(found) == found, "Timed-out launch lost resume");
        ObserveConsoleGame(handle);
        Check(run.Profile == GameLaunchProfile.For(settings, entry) && run.Foreground && GameRequiresQuiet && GamePausesCharts &&
            run.ShouldReturn(run.LastActive + 1, GameConsoleChecks.GetShellWindow()), "Timeout restored stale profile options");
        var sameKey = gameRun = new GameConsoleRun(entry, run.Profile, Environment.TickCount64, run);
        Click("RunProfileButton");
        Click("ControllerOption");
        Click("RunSaveButton");
        Check(!sameKey.Profile.ControllerShortcut && CancelConsoleLaunch(sameKey) && gameRun == run &&
            !run.Profile.ControllerShortcut, "A same-key retry lost the controller option on rollback");
        ObserveConsoleGame(handle);

        var late = new GameConsoleRun(entry, new(true, false, true), 1);
        late.RetryInspection(100);
        Check(late.NextInspection == 450, "Retry before window metadata is ready");
        late.RetryInspection(450);
        Check(late.NextInspection == 1150, "Retry delay");
        late.RetryInspection(1150);
        Check(late.NextInspection == 0, "Unbounded process inspection");
        late.Match(found, 1500);
        Check(late.WaitForReplacement(1600) && late.ChangingWindows && late.Window is null &&
            !late.WaitForReplacement(3100), "Splash wait must expire");
        var utility = new GameConsoleRun(program, new(true, false, true), 1);
        utility.Match(found, 1500);
        Check(!utility.WaitForReplacement(1550), "No splash delay on utility exit");
        var longGame = new GameConsoleRun(entry, new(true, false, true), 1);
        longGame.Match(found, 1500);
        longGame.LastActive = 60000;
        Check(!longGame.WaitForReplacement(60001), "No splash delay on normal game exit");

        // Two real child processes with the same parent. Only the executable
        // label is synthetic, as in the Java ancestry check above.
        var a = new ImLauncherPack(Guid.NewGuid(), "Demo", "1.21");
        var b = new ImLauncherPack(Guid.NewGuid(), "Demo", "1.21");
        var server = new ImLauncherServer(Guid.NewGuid(), "Demo", a.Id, true);
        var catalog = new ImLauncherCatalog(1, exe, new[] { a, b }, new[] { server });
        var choices = ImLauncherIntegration.Targets(catalog).Select(MobileImLauncher.Entry).ToArray();
        var firstPack = choices.Single(row => row.Target!.Id == a.Id);
        var secondPack = choices.Single(row => row.Target!.Id == b.Id);
        var join = choices.Single(row => row.Target!.Action == "join");
        var host = choices.Single(row => row.Target!.Action == "host");

        GameConsoleRun DesktopRoundTrip(GameConsoleRun active)
        {
            Check(!desktopReady && desktopGame is null && gameRun == active && active.Foreground &&
                active.Window == found, "Expected only the isolated test window");
            // Only exercise the synchronous capture. Never enable desktop effects
            // or dispatch messages while the fixture pretends the desktop is ready.
            desktopReady = true;
            try { KeepGameOnDesktop(); }
            finally { desktopReady = false; }
            EndConsoleRun();
            Check(gameRun is null && desktopGame?.Window == found, "Lost the pack window on exit");
            ReattachDesktopGame();
            var restored = gameRun ?? throw new InvalidOperationException("Lost the desktop game on return");
            Check(restored != active && desktopGame is null && restored.Entry == active.Entry &&
                restored.Window == found && !restored.Foreground && !restored.Waiting && restored.LastActive == 0 &&
                !restored.Quiet && !restored.PauseCharts && restored.Previous is null && restored.ImLauncher is null,
                "Returning from Windows carried over launch or focus state");
            return restored;
        }

        BeginConsoleRun(firstPack);
        gameRunWatch.Stop();
        var playing = gameRun!;
        playing.ExpectImLauncher(catalog, firstPack.Target!);
        playing.Match(found, Environment.TickCount64);
        BeginConsoleRun(host);
        Check(gameRun == playing, "Hosting a server displaced its game");
        BeginConsoleRun(join);
        gameRunWatch.Stop();
        var joining = gameRun!;
        joining.ExpectImLauncher(catalog, join.Target!);
        Check(joining.Matches(java, found, null, exe) && CancelConsoleLaunch(joining) &&
            gameRun == playing, "Joining a linked server rejected its existing pack or forgot it on failure");
        playing.Match(found, Environment.TickCount64);
        playing = DesktopRoundTrip(playing);
        BeginConsoleRun(join);
        gameRunWatch.Stop();
        joining = gameRun!;
        joining.ExpectImLauncher(catalog, join.Target!);
        Check(joining.Matches(java, found, null, exe) &&
            !joining.Matches(java, found with { ProcessStarted = found.ProcessStarted + 1 }, null, exe),
            "Joining after a desktop round trip lost the pack or accepted a reused PID");
        joining.Match(found, Environment.TickCount64);
        playing = DesktopRoundTrip(joining);
        BeginConsoleRun(firstPack);
        gameRunWatch.Stop();
        var samePack = gameRun!;
        samePack.ExpectImLauncher(catalog, firstPack.Target!);
        Check(samePack.Matches(java, found, null, exe) && CancelConsoleLaunch(samePack) && gameRun == playing,
            "Restored server entry did not retain the linked pack identity");
        BeginConsoleRun(secondPack);
        gameRunWatch.Stop();
        var launchingPack = gameRun!;
        launchingPack.ExpectImLauncher(catalog, secondPack.Target!);
        Check(!launchingPack.Matches(java, found, null, exe), "A different pack stole an existing Java process");
        string second = Directory.CreateDirectory("main-game-window").FullName;
        using var mainGame = Process.Start(new ProcessStartInfo(exe, "--recreate-window")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = second
        })!;
        await GameConsoleChecks.Until(() => File.Exists(Path.Combine(second, "handle.txt")));
        nint mainHandle = (nint)long.Parse(File.ReadAllText(Path.Combine(second, "handle.txt")));
        var nextApp = RunningApps.InspectGameWindow(mainHandle) ?? throw new InvalidOperationException("No second window");
        var nextWindow = nextApp.Windows.Single();
        var nextJava = nextApp with { Executable = java.Executable };
        Check(launchingPack.Matches(nextJava, nextWindow, null, exe), "The newly launched Java process was rejected");
        launchingPack.Match(nextWindow, Environment.TickCount64);
        Check(!launchingPack.Matches(java, found, nextWindow, exe) &&
            launchingPack.Matches(nextJava, nextWindow, nextWindow, exe) &&
            launchingPack.Previous is null && !CancelConsoleLaunch(launchingPack),
            "A confirmed pack changed process or rolled back after success");
        gameRun = run;
        ObserveConsoleGame(handle);
        Console.WriteLine("Failed replacement, timeout, late callbacks, same-launcher Java isolation and server reuse across Windows round trips passed.");
        Check(RunningApps.ClosePreview(found), "Closing the test window");
        await child.WaitForExitAsync();
        Check(!RunningApps.CanPreview(found) && !RunningApps.ClosePreview(found) &&
            await RunningApps.Restore(found, () => true) == WindowActivation.Unavailable, "Stale window target");
        gameRun = new GameConsoleRun(otherGame, new(true, false, true), Environment.TickCount64, playing);
        Check(CancelConsoleLaunch(gameRun) && gameRun is null, "Failure restored an exited game process");
        gameRun = run;
        ConsoleRunProfileChanged(entry, new(true, true, true));
        ApplyForegroundWindow(0);
        SetDesktopTimers(DesktopWorkPaused);
        Check(run.ChangingWindows && GameRequiresQuiet && GamePausesCharts && !steamTimer.IsEnabled &&
            !updateTimer.IsEnabled && !widgetTimer.IsEnabled, "Desktop work restarted between splash and main window");
        ApplyForegroundWindow(GameConsoleChecks.GetShellWindow());
        Check(run.Quiet && run.PauseCharts && run.Waiting, "Shell activation interrupted the game profile");
        ConsoleRunProfileChanged(entry, new(false, false, true));
        Check(!GameRequiresQuiet && !GamePausesCharts, "Disabled game options ignored during handoff");
        ConsoleRunProfileChanged(entry, new(true, true, true));
        CheckConsoleGameLifetime();
        Check(gameRun == run && run.ChangingWindows && run.Window is null &&
            !((Button)console.FindName("PlayButton")).IsEnabled, "Lost game or enabled duplicate launch during splash transition");
        ObserveConsoleGame(mainHandle);
        await GameConsoleChecks.Until(() => !run.Inspecting);
        var mainWindow = run.Window ?? throw new InvalidOperationException("Replacement game not found.");
        Check(!run.Waiting && mainWindow.AppProcessId == mainGame.Id && run.Foreground && GameRequiresQuiet &&
            Equals(((Button)console.FindName("PlayButton")).Content, "Продолжить"), "Did not adopt the new game process");
        var foreign = new GameConsoleRun(pack, new(true, true, true), Environment.TickCount64);
        foreign.Match(found, Environment.TickCount64);
        gameRun = foreign;
        ObserveConsoleGame(mainHandle);
        await GameConsoleChecks.Until(() => !foreign.Inspecting);
        Check(!foreign.Foreground && !GameRequiresQuiet && !GamePausesCharts &&
            !foreign.ShouldReturn(Environment.TickCount64, GameConsoleChecks.GetShellWindow()), "Unrelated app retained the game profile or auto-return");
        // A display-mode change recreates an HWND without ending the process.
        // Simulate elapsed play time and supply foreground events directly.
        long now = Environment.TickCount64;
        gameRun = run = new GameConsoleRun(entry, new(true, true, true), now - 130000);
        run.Match(mainWindow, now - 125000);
        ApplyDesktopFocus();
        Check(!run.Matches(app, found, mainWindow, null) &&
            !run.Matches(app, mainWindow with { ProcessStarted = mainWindow.ProcessStarted + 1 }, mainWindow, null),
            "old session accepted another process or reused PID");
        File.WriteAllText(Path.Combine(second, "recreate"), "");
        await GameConsoleChecks.Until(() => File.Exists(Path.Combine(second, "gap")));
        Check(RunningApps.GameProcessStillRunning(mainWindow) && !RunningApps.IsSameGameWindow(mainWindow) &&
            GameConsoleRun.FindResumeWindow(mainWindow) is null, "lost HWND still resolvable in the gap");
        ResumeWindowUnavailable(run, mainWindow);
        CheckConsoleGameLifetime();
        Check(gameRun == run && !run.Foreground && !GameRequiresQuiet &&
            Equals(((Button)console.FindName("PlayButton")).Content, "Продолжить"),
            "resume failure forgot a live process after the startup deadline");

        File.WriteAllText(Path.Combine(second, "show-replacement"), "");
        await GameConsoleChecks.Until(() => File.Exists(Path.Combine(second, "new.txt")));
        nint replacement = (nint)long.Parse(File.ReadAllText(Path.Combine(second, "new.txt")));
        ObserveConsoleGame(replacement);
        await GameConsoleChecks.Until(() => !run.Inspecting);
        mainWindow = run.Window ?? throw new InvalidOperationException("Lost live game");
        Check(replacement != mainHandle && mainWindow.Handle == replacement && mainWindow.AppProcessId == mainGame.Id &&
            GameConsoleRun.FindResumeWindow(mainWindow) == mainWindow && run.Foreground && GameRequiresQuiet && GamePausesCharts &&
            Equals(((Button)console.FindName("PlayButton")).Content, "Продолжить"), "replacement HWND was not adopted");
        Console.WriteLine("Game resume: same-process HWND recreation after 130 seconds and foreign identity guards passed.");
        Check(RunningApps.Close(mainWindow), "Closing the second game window");
        await mainGame.WaitForExitAsync();
        CheckConsoleGameLifetime();
        Check(gameRun is null && !gameRunWatch.IsEnabled && !DesktopWorkPaused, "Exit cleanup");
        Check(await RunningApps.Restore(found, () => true) == WindowActivation.Unavailable, "Stale handle restoration");
        gameRun = new GameConsoleRun(entry, new(true, true, true), Environment.TickCount64 - 125000);
        ObserveConsoleGame(0);
        CheckConsoleGameLifetime();
        Check(gameRun is null && !GamePausesCharts && !DesktopWorkPaused, "Launch timeout recovery");
        Console.WriteLine("Game handoff: splash exit, second process, profile and resume, bounded retries, no duplicate launch or exit delay passed.");
        Console.WriteLine("Focus race, quiet mode, timer recovery, return policy, process exit, stale handle and timeout passed.");
    }

    void CheckPhonePanel(GameConsoleWindow console, Item game, Item appItem)
    {
        _ = Visuals.Input(out var box, "Fixture", System.Windows.Media.Brushes.Cyan);
        foreach (var evt in new[] { FrameworkElement.UnloadedEvent, FrameworkElement.LoadedEvent,
            FrameworkElement.LoadedEvent, FrameworkElement.UnloadedEvent, FrameworkElement.UnloadedEvent })
            box.RaiseEvent(new RoutedEventArgs(evt));

        var existing = new MobileShortcut(Guid.NewGuid(), appItem);
        var chart = new MobilePanelCell(Guid.NewGuid(), 2, 1, WidgetMetric.Memory);
        var prior = new MobilePanelCell(existing.Id, 2, 2);
        settings.MobileShortcuts = new() { existing };
        settings.MobilePortrait = new() { chart, prior };
        settings.MobileLandscape = new() { prior, chart };
        if (!PinToPhone(game) || !PinToPhone(game) || ShortcutFor(game) is not { } tile)
            throw new InvalidOperationException("Phone pin failed.");
        var saved = Catalog.Load();
        if (saved.MobileShortcuts.Count != 2 || saved.MobilePortrait is null || saved.MobileLandscape is null ||
            !saved.MobilePortrait.SequenceEqual(new[] { chart, prior, new MobilePanelCell(tile.Id) }) ||
            !saved.MobileLandscape.SequenceEqual(new[] { prior, chart, new MobilePanelCell(tile.Id) }))
            throw new InvalidOperationException("Pin changed prior placements, failed to persist, or made duplicates.");
        settings.MobileLandscape.RemoveAt(2);
        if (!PinToPhone(game) || settings.MobileLandscape.Count != 3 || settings.MobilePortrait.Count != 3 ||
            console.TryPhoneLaunch(new Item(game.Name, "fixture:unpublished")) is not null)
            throw new InvalidOperationException("Phone layout or shortcut lookup mismatch.");
        Console.WriteLine("Phone: repeated input lifecycle, both orientations, saved spans, single pin, exact target routing passed.");
    }

    async Task CheckChartSleep()
    {
        var chart = new MenuWidget { Kind = MenuWidgetKind.System, View = WidgetView.Chart, Metric = WidgetMetric.Memory, IntervalSeconds = 3 };
        var bar = new MenuWidget { Kind = MenuWidgetKind.System, View = WidgetView.Bar, Metric = WidgetMetric.Cpu };
        settings.FavoriteWidgets.Add(chart);
        settings.IslandWidgets.Add(bar);
        var history = MonitorFor(chart);
        int ticks = 0;
        void Count(object? sender, EventArgs e) => ticks++;
        widgetTimer.Tick += Count;
        desktopReady = true;
        try
        {
            ScheduleWidgetTimer(DesktopWorkPaused);
            await GameConsoleChecks.Until(() => history.Revision >= 1 && !samplingWidgets);
            if (!widgetTimer.IsEnabled || widgetTimer.Interval.TotalMilliseconds is < 1800 or > 3000)
                throw new InvalidOperationException("The scheduler did not use the chart deadline.");
            await GameConsoleChecks.Until(() => history.Revision >= 2 && !samplingWidgets);
            if (ticks != 2 || monitors.ContainsKey(bar) || history.Revision != 2)
                throw new InvalidOperationException("Unexpected background widget polling.");
            settings.FavoriteWidgets.Remove(chart);
            ScheduleWidgetTimer(paused: true);
            if (widgetTimer.IsEnabled) throw new InvalidOperationException("Empty chart timer still running.");
            Console.WriteLine("Quiet desktop: 2 memory readings, 2 timer ticks at a 3 s interval, no hidden bar sampled, stopped after last chart.");
        }
        finally
        {
            desktopReady = false;
            widgetTimer.Tick -= Count;
            settings.FavoriteWidgets.Remove(chart);
            settings.IslandWidgets.Remove(bar);
            widgetTimer.Stop();
        }
    }
}
