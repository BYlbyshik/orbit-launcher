using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Orbit;

sealed partial class OrbitSession
{
    internal static async Task CheckDesktopSession(Application application)
    {
        static void Profile(string value) => typeof(Catalog)
            .GetProperty("Data", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, value);
        string previous = Catalog.Data;
        try
        {
            Profile(Path.GetFullPath("desktop-profile"));
            Catalog.Save(new Preferences { CompactTaskbar = true, UseWindowsKey = true,
                AutoInstallUpdates = true, PreviewStartInGames = true, GameConsoleTheme = GameConsoleTheme.Violet });
            using var preview = new OrbitSession(application, preview: false, desktopPreview: true);
            await preview.CheckDesktopSessionCore();
        }
        finally { Profile(previous); }
    }

    async Task CheckDesktopSessionCore()
    {
        static void Require(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Desktop session: " + step);
        }

        Require(desktopPreview && settings.PreviewStartInGames && !settings.UseWindowsKey &&
            !settings.CompactTaskbar && settings.Modifiers == 7 && settings.ChatHotkeyModifiers == 7,
            "preview launch defaults");
        bool installed = DesktopPreview.StableRunning();
        Require(otherDock == installed, "installed dock check");
        otherDock = true; // also exercise the coexistence policy on machines without a stable copy.
        BuildDock();
        _ = new WindowInteropHelper(dock).EnsureHandle();
        desktopReady = true;
        SetDockVisible(true, immediate: true);
        SetDesktopTimers(false);
        Require(!updateTimer.IsEnabled && windowsKey is null && !dock.IsVisible && !dockWanted &&
            !compact && !proximity.IsEnabled, "preview must not replace the other shell");
        BuildLauncher();
        Require(desktopResume is { Visibility: Visibility.Collapsed }, "unexpected Continue action");
        settingsGroup = SettingsGroup.Updates;
        Require(SettingsGroupPage() is StackPanel && checkUpdateButton is null, "preview update isolation");

        var messenger = await GetLocalChat();
        string identity = messenger.Id;
        using var remote = mobileHost = new MobileHost(MobileFolder, IPAddress.Loopback, DispatchMobileLaunch, port: 0);
        var phoneStyle = new MobileAppearance(Opacity: 70, Shade: 22, Wallpaper: new string('A', 64));
        settings.MobileLook = phoneStyle;
        settings.MobileUiScale = 110;
        var style = new GameConsoleAppearance(AccentSource: GameConsoleAccent.Custom, CustomAccent: "#AABBCC",
            Backdrop: GameConsoleBackdrop.Desktop, Scale: 110, Glow: 45);
        settings.GameConsoleAppearance = style;
        settings.GameConsolePaints = new() { ["Crimson"] = new(Edge: "#994455", Density: 67) };
        string directory = Directory.CreateDirectory("desktop-window").FullName;
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--test-window")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        })!;
        await GameConsoleChecks.Until(() => File.Exists(Path.Combine(directory, "handle.txt")));
        nint handle = nint.Parse(File.ReadAllText(Path.Combine(directory, "handle.txt")));
        var target = RunningApps.InspectGameWindow(handle)!.Windows.Single();
        var tile = new Item("Перигей", "steam://rungameid/9999917");
        var entry = new GameConsoleEntry(tile.Target, tile.Name, "Local", GameConsoleKind.Steam, tile);
        var other = new GameConsoleEntry("other", "Другой", "Local", GameConsoleKind.Apps, new Item("Другой", "other.exe"));
        try
        {
            for (int pass = 0; pass < 3; pass++)
            {
                var console = CreateGameConsole(0);
                console.SetEntries(new[] { other, entry });
                Require(console.DesktopShortcut == desktopGameShortcut && gameConsole == console, "shared shortcut");
                if (pass == 0)
                {
                    foreach (var next in new[] { GameConsoleTheme.Crimson, GameConsoleTheme.Obsidian, GameConsoleTheme.Violet })
                    {
                        Require(ShareDesktopPalette(next), "could not share theme");
                        var stored = Catalog.Load();
                        Require(console.SavedThemeForCheck() == next && stored.GameConsoleTheme == next &&
                            stored.MobileLook == phoneStyle.WithTheme(next) && stored.MobileUiScale == 110 &&
                            stored.GameConsoleAppearance?.Scale == 110 && stored.GameConsoleAppearance?.Glow == 45 &&
                            stored.GameConsoleAppearance?.Backdrop == GameConsoleBackdrop.Desktop &&
                            stored.GameConsolePaints?["Crimson"] == new GameConsolePaint(Edge: "#994455", Density: 67),
                            "shared appearance changed independent settings");
                    }
                    Require(settings.GameConsoleAppearance == style, "old active accent lost on round trip");
                    Console.WriteLine("Shared themes: live console, three dark palettes, phone wallpaper, opacity, scale, custom paint, legacy accent and persisted selection passed.");
                    gameRun = new GameConsoleRun(entry, new(true, true, true), Environment.TickCount64)
                        { InHandoff = false, Window = target };
                    UpdateConsoleRun();
                }
                else
                {
                    Require(desktopGame is null && gameRun?.Window == target && gameRun.LastActive == 0 &&
                        !GameRequiresQuiet && !GamePausesCharts &&
                        Equals(console.Library.SelectedItem, entry) && Equals(console.PlayButton.Content, "Продолжить"),
                        "game not reattached or library selection lost");
                }
                console.PhoneButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(console.PhoneOpen, "missing phone settings");
                console.Close();
                if (DesktopWorkPaused)
                {
                    Console.WriteLine($"Desktop return: foreground fullscreen {fullscreen}, game quiet {GameRequiresQuiet}, Steam timer {steamTimer.IsEnabled}.");
                    Require(fullscreen && !GameRequiresQuiet && !steamTimer.IsEnabled && !updateTimer.IsEnabled &&
                        !widgetTimer.IsEnabled && !proximity.IsEnabled, "background work resumed over another full-screen app");
                }
                // A separate full-screen app on the host may still be in front of our invisible test.
                // Simulate the handoff back to the real, windowed test process and require a complete restart.
                ApplyForegroundWindow(handle);
                Require(gameConsole is null && gameRun is null && desktopGame?.Window == target &&
                    desktopResume?.Visibility == Visibility.Visible && !gameRunWatch.IsEnabled &&
                    !updateTimer.IsEnabled && steamTimer.IsEnabled && !DesktopWorkPaused && !fullscreen,
                    "desktop return and restored timers");
                Require(mobileHost == remote && ReferenceEquals(messenger, await GetLocalChat()) &&
                    messenger.Id == identity && Catalog.Load().GameConsoleTheme == GameConsoleTheme.Violet,
                    "phone host, local identity or theme changed");
                Require(await ResumeDesktopGame(desktopGame!, () => false) == MobileLaunchOutcome.Forbidden,
                    "revoked desktop restore");
            }
            var stale = desktopGame!;
            Require(RunningApps.ClosePreview(target), "close fixture");
            await child.WaitForExitAsync();
            CheckConsoleGameLifetime();
            Require(desktopGame is null && desktopResume?.Visibility == Visibility.Collapsed &&
                await ResumeDesktopGame(stale) == MobileLaunchOutcome.Forbidden, "stale desktop resume");
            Console.WriteLine($"Desktop: three round trips with a real child window, persistent phone host, chat ID, theme, restore guards, no updates or duplicate dock passed. Installed copy detected: {installed}.");
        }
        finally
        {
            if (!child.HasExited && RunningApps.IsSameGameWindow(target)) RunningApps.ClosePreview(target);
            mobileHost = null;
            desktopReady = false;
        }
    }
}
