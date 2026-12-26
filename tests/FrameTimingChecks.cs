using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Orbit;

// No game, account or audio devices needed. The child renders to a private D3D texture.
// The two reference runs have the same WPF dispatcher but no desktop/console session.
sealed class FrameTimingChecks(Process scene)
{
    sealed record Batch(string Mode, double[] DrawMs, double[] GapMs, double[] InputMs,
        double WallMs, double CpuMs, long Allocated, int Catalogs, int Pages);
    readonly List<Batch> results = new();
    int revision;
    internal static async Task Run(Application application)
    {
        using var child = Process.Start(new ProcessStartInfo(Path.GetFullPath("OrbitFrameScene.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        try
        {
            var test = new FrameTimingChecks(child);
            nint handle = (nint)long.Parse(await test.Receive(), CultureInfo.InvariantCulture);
            await test.Measure("reference");
            Catalog.Save(new Preferences { GameConsoleTheme = GameConsoleTheme.Violet,
                GameConsoleAppearance = new GameConsoleAppearance(IslandSeconds: 0, Backdrop: GameConsoleBackdrop.Matte),
                AutoCheckUpdates = false, ContinuousMonitoring = false, UseWindowsAccent = false,
                CallNotifications = false, IslandEnabled = false });
            using (var desktop = new OrbitSession(application, preview: false, desktopPreview: true))
                await desktop.CheckFrameTiming(test, handle);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await test.Measure("reference");
            test.Report();
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    async Task<string> Receive() => await scene.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(16))
        ?? throw new InvalidOperationException(await scene.StandardError.ReadToEndAsync());

    internal static GameConsoleEntry[] Library(int rev)
    {
        var items = new GameConsoleEntry[1504];
        items[0] = new("game", "Orbit " + rev, "Fixture", GameConsoleKind.Steam,
            new Item("Orbit", "steam://rungameid/9999917") { SteamInstallDirectory = Path.GetFullPath(".") });
        string path = Path.GetFullPath("OrbitFrameScene.exe");
        for (int i = 1; i < items.Length; i++)
            items[i] = new("app" + i, "App " + i, "Fixture", GameConsoleKind.Apps, new Item("App " + i, path));
        return items;
    }

    internal async Task Measure(string mode, GameConsoleWindow? panel = null)
    {
        const int count = 120;
        // Prebuild snapshots so the measured allocations belong to UI updates, not to test data generation.
        var snapshots = mode == "refresh" ? Enumerable.Range(1, 6).Select(_ => Library(++revision)).ToArray()
            : Array.Empty<GameConsoleEntry[]>();
        var input = new List<double>();
        var dispatcher = Dispatcher.CurrentDispatcher;
        using var orbit = Process.GetCurrentProcess();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        int startCatalog = panel?.CatalogUpdatesForTest ?? 0, startPage = panel?.PageRedrawsForTest ?? 0;
        var cpu = orbit.TotalProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes();
        long started = Stopwatch.GetTimestamp();
        await scene.StandardInput.WriteLineAsync(count.ToString(CultureInfo.InvariantCulture));
        var read = Receive();
        var probe = Task.Run(async () =>
        {
            int sent = 0, tick = 0;
            while (!read.IsCompleted)
            {
                await Task.Delay(55);
                if (read.IsCompleted) break;
                long stamp = Stopwatch.GetTimestamp();
                await dispatcher.InvokeAsync(() =>
                {
                    if (read.IsCompleted) return;
                    input.Add(Stopwatch.GetElapsedTime(stamp).TotalMilliseconds);
                    if (++tick % 3 == 0 && sent < snapshots.Length) panel!.SetEntries(snapshots[sent++]);
                }, DispatcherPriority.Input);
            }
            return sent;
        });
        var line = await read;
        double wall = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        double elapsed = (orbit.TotalProcessorTime - cpu).TotalMilliseconds;
        long bytes = GC.GetTotalAllocatedBytes() - allocated;
        if (await probe != snapshots.Length || input.Count == 0) throw new Exception("Incomplete UI probe");
        var pairs = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split(',')).ToArray();
        if (pairs.Length != count || pairs.Any(p => p.Length != 2)) throw new Exception("Incomplete scene sample");
        double[] Column(int i) => pairs.Select(p => double.Parse(p[i], CultureInfo.InvariantCulture)).ToArray();
        results.Add(new(mode, Column(0), Column(1), input.ToArray(), wall, elapsed, bytes,
            (panel?.CatalogUpdatesForTest ?? 0) - startCatalog, (panel?.PageRedrawsForTest ?? 0) - startPage));
    }

    void Report()
    {
        File.WriteAllBytes("frames.json", JsonSerializer.SerializeToUtf8Bytes(results));
        var report = new List<string> {
            "D3D11 1280x720, 60 Hz target, offscreen, two passes per mode. Includes GPU wait and readback.",
            "mode       frames  draw p50/p95/p99(ms)  gaps p50/p95/p99(ms)  draw>16.67ms  UI input p50/p95/max(ms)  host CPU(ms)  host allocations(MiB)  catalogs/pages"
        };
        static string Times(IEnumerable<double> values, bool peak = false)
        {
            double[] data = values.Order().ToArray();
            double At(double q) => data[(int)Math.Ceiling(q * data.Length) - 1];
            return FormattableString.Invariant($"{At(.5):F2}/{At(.95):F2}/{At(peak ? 1 : .99):F2}");
        }
        foreach (var group in results.GroupBy(r => r.Mode))
        {
            var draw = group.SelectMany(r => r.DrawMs).ToArray();
            report.Add(FormattableString.Invariant($"{group.Key,-10} {draw.Length,6}  {Times(draw),20}  {Times(group.SelectMany(r => r.GapMs)),20} {draw.Count(ms => ms > 1000d/60),13}  {Times(group.SelectMany(r => r.InputMs), true),23}  {group.Sum(r => r.CpuMs),12:F0}  {group.Sum(r => r.Allocated) / 1048576d,21:F2}  {group.Sum(r => r.Catalogs)}/{group.Sum(r => r.Pages)}"));
        }
        File.WriteAllLines("frame-summary.txt", report);
        foreach (string line in report) Console.WriteLine(line);
    }
}

sealed partial class GameConsoleWindow
{
    internal int PageRedrawsForTest { get; private set; }
    internal int CatalogUpdatesForTest { get; private set; }
    internal bool FramePlayerReady => PlayerPolling && consoleTrack?.TrackKey == "pulse";
    internal bool FrameReady(string name) => quickQuery == null && quickCards.Count > 0 &&
        quickMatches.Any(row => row.Key == "game" && row.Name == name) &&
        Library.SelectedItem is GameConsoleEntry { Key: "game" } selected && selected.Name == name;
    internal void OpenFrameQuick() { if (!QuickOpen) ToggleQuick(this, new RoutedEventArgs()); }
}

sealed partial class OrbitSession
{
    internal async Task CheckFrameTiming(FrameTimingChecks test, nint handle)
    {
        otherDock = true;
        nextDockOwnerCheck = long.MaxValue;
        BuildDock();
        _ = new WindowInteropHelper(dock).EnsureHandle();
        BuildLauncher();
        desktopReady = true;
        SetDesktopTimers(false);
        monitor.Start();
        var panel = CreateGameConsole(0);
        try
        {
            var items = FrameTimingChecks.Library(0);
            panel.Present();
            panel.CheckForeground(true);
            panel.SetEntries(items);
            panel.OpenFrameQuick();
            panel.UpdateLayout();
            await GameConsoleChecks.Until(() => panel.FrameReady("Orbit 0"));
            panel.FixtureForeground = handle;
            BeginConsoleRun(items[0]);
            panel.MinimizeForGame();
            panel.CheckForeground(false);
            ApplyForegroundWindow(handle);
            await GameConsoleChecks.Until(() => gameRun?.Foreground == true && DesktopWorkPaused);
            await Task.Delay(400);
            int catalogs = panel.CatalogUpdatesForTest, pages = panel.PageRedrawsForTest;
            foreach (string mode in new[] { "hidden", "island", "refresh", "refresh", "island", "hidden" })
            {
                if (mode == "island")
                {
                    File.WriteAllBytes(Path.Combine("fixture-player", "state.json"), JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        version = 1, stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), session = "fixture",
                        track = "pulse", title = "Pulse", artist = "Orbit", playing = true, queue = true, duration = 240, rate = 1
                    }));
                    panel.IslandToggleForCheck();
                    await GameConsoleChecks.Until(() => panel.IslandVisible && panel.FramePlayerReady);
                }
                await test.Measure(mode, panel);
                if (!DesktopWorkPaused || panel.IsConsoleForeground || steamTimer.IsEnabled || widgetTimer.IsEnabled ||
                    panel.PlayerPolling != (mode == "island") || panel.IslandVisible != (mode == "island"))
                    throw new Exception("Unexpected background state during " + mode);
                if (panel.IslandVisible) panel.IslandToggleForCheck();
            }
            if (panel.CatalogUpdatesForTest != catalogs || panel.PageRedrawsForTest != pages)
                throw new Exception("Hidden library rebuilt while the game was running");
            EndConsoleRun();
            panel.FixtureForeground = null;
            panel.Present();
            panel.CheckForeground(true);
            panel.UpdateLayout();
            await GameConsoleChecks.Until(() => panel.FrameReady("Orbit 12"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (panel.CatalogUpdatesForTest != catalogs + 1 || panel.PageRedrawsForTest != pages + 1)
                throw new Exception($"Restore count: {panel.CatalogUpdatesForTest - catalogs}/{panel.PageRedrawsForTest - pages}");
            Console.WriteLine("Restored the latest library and selected game exactly once.");
        }
        finally
        {
            monitor.Stop();
            desktopReady = false;
            panel.Close();
        }
    }
}
