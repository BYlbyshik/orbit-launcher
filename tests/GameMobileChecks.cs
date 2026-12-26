using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class OrbitSession
{
    // One disposable, loopback-only host for a headless Android emulator. Every
    // external command can only start the local test executables or restore their invisible window.
    [DllImport("user32.dll", EntryPoint = "ShowWindowAsync")]
    static extern bool ShowTestWindow(nint hwnd, int how);
    [DllImport("user32.dll", EntryPoint = "IsIconic")]
    static extern bool TestWindowMinimized(nint hwnd);

    internal async Task CheckAndroidRemote()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        async Task Until(Func<bool> ready)
        {
            while (!ready())
            {
                if (File.Exists("cancel")) throw new OperationCanceledException("Android remote fixture cancelled");
                await Task.Delay(80, limit.Token);
            }
        }
        Task Marker(string name) => Until(() => File.Exists(name));
        static void Mark(string name, string text = "ok") => File.WriteAllText(name, text);
        static void Require(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Android remote: " + step);
        }

        string exe = Environment.ProcessPath!;
        var item = new Item("Перигей", exe);
        var entry = new GameConsoleEntry(exe, item.Name, "Local", GameConsoleKind.Apps, item);
        var shortcut = new MobileShortcut(Guid.NewGuid(), item);
        var status = new MobilePanelCell(Guid.NewGuid(), 2, 1, Status: MobileStatusWidget.Call);
        var small = new MobilePanelCell(shortcut.Id);
        var large = new MobilePanelCell(shortcut.Id, 2, 2);
        Process? child = null;
        nint window = 0;
        int launches = 0, resumes = 0;
        var oldCatalog = Environment.GetEnvironmentVariable("IMLAUNCHER_DATA_DIR");
        var console = gameConsole = new GameConsoleWindow(0, settings, (selected, allowed) =>
        {
            if (allowed?.Invoke() == false) return Task.FromResult(MobileLaunchOutcome.Forbidden);
            if (selected.Target != null) return LaunchConsoleEntry(selected, allowed);
            if (selected == entry && ++launches == 1)
                child = Process.Start(new ProcessStartInfo(exe, "--mobile-window")
                    { WorkingDirectory = Environment.CurrentDirectory, UseShellExecute = false });
            return Task.FromResult(MobileLaunchOutcome.Accepted);
        }, _ => { }, () => { }, () => { });
        console.LaunchStarting += selected =>
        {
            BeginConsoleRun(selected);
            // Supply only our fixture's handle instead of observing the user's desktop.
            gameRunWatch.Stop();
        };
        console.ResumeGameRequested += allowed =>
        {
            if (allowed?.Invoke() == false) return Task.FromResult(MobileLaunchOutcome.Forbidden);
            if (gameRun?.Window is { } tracked && tracked.Handle == window &&
                RunningApps.IsSameGameWindow(tracked) && TestWindowMinimized(window))
            {
                ++resumes;
                ShowTestWindow(window, 4); // SW_SHOWNOACTIVATE
                return Task.FromResult(MobileLaunchOutcome.Accepted);
            }
            return Task.FromResult(MobileLaunchOutcome.Unavailable);
        };
        console.SetEntries(new[] { entry });

        int delayLaunch = 0, metricCount = 0;
        async Task<MobileLaunchOutcome> TestLaunch(MobileHost current, MobileLaunchRequest command, CancellationToken token)
        {
            if (Interlocked.Exchange(ref delayLaunch, 0) != 0)
            {
                // Hold a real admitted request while the Android panel is busy.
                // A separate metrics connection and a live permission change must still work.
                int samples = Volatile.Read(ref metricCount);
                Mark("launch-held");
                while (Volatile.Read(ref metricCount) <= samples || !File.Exists("tap-disabled"))
                    await Task.Delay(35, token);
                current.SetLaunchPermission(command.Device, false);
                var denied = await DispatchMobileLaunch(current, command, token);
                Require(denied == MobileLaunchOutcome.Forbidden, "pending request survived revocation");
                Mark("launch-denied");
                return denied;
            }
            return await DispatchMobileLaunch(current, command, token);
        }

        MobileHost Start(int port)
        {
            var host = mobileHost = new MobileHost("host", IPAddress.Loopback, TestLaunch,
                port: port, readStatus: _ => { Interlocked.Increment(ref metricCount); return "Свободен"; },
                dispatchCall: (_, _, _, _) => Task.FromResult(new MobileCallResult("call", new MobileCallInfo(null, "idle", ""))));
            host.UpdateShortcuts(new[] { shortcut }, portraitLayout: new[] { small, status },
                landscapeLayout: new[] { large, status });
            PublishMobileGame();
            return host;
        }

        try
        {
            var host = Start(0);
            string code = host.NewInvitation();
            int split = code.IndexOf(':') + 1;
            var config = JsonNode.Parse(Convert.FromBase64String(code[split..]))!;
            config["host"] = "10.0.2.2";
            Mark("invite-code", code[..split] + Convert.ToBase64String(Encoding.UTF8.GetBytes(config.ToJsonString())));
            await Until(() => host.Pending != null);
            var pending = host.Pending!;
            Mark("comparison", pending.Comparison);
            await Marker("approve");
            bool sizing = File.Exists("panel-sizing");
            if (sizing) PublishTestPanel(host, 125);
            Require(host.Approve(pending.Id, allowLaunch: true, allowMetrics: true,
                allowChat: sizing, allowCalls: sizing, allowMusic: sizing), "pair");
            await Until(() => host.PhoneOnline(pending.Id));
            Mark("paired");
            if (sizing)
            {
                await CheckMeasuredPanel(host, pending.Id, limit.Token);
                return;
            }
            await Marker("handle.txt");
            window = nint.Parse(File.ReadAllText("handle.txt"));
            Require(child != null && launches == 1, "launch");
            await Marker("ready");
            ObserveConsoleGame(window);
            await GameConsoleChecks.Until(() => gameRun?.Window is not null);
            Require(gameRun!.Window!.AppProcessId == child!.Id, "identity");
            ShowTestWindow(window, 7); // SW_SHOWMINNOACTIVE
            await GameConsoleChecks.Until(() => TestWindowMinimized(window));
            Mark("minimized");
            await Until(() => resumes != 0 && !TestWindowMinimized(window));
            Require(launches == 1 && resumes == 1, "duplicate");
            Mark("restored");
            await Marker("disconnect");
            int port = host.Address.Port;
            mobileHost = null;
            host.Dispose();
            Mark("offline");
            await Marker("restart");
            host = Start(port);
            await Until(() => host.PhoneOnline(pending.Id));
            Mark("recovered");
            await Marker("restrict");
            host.SetLaunchPermission(pending.Id, false);
            await Marker("allow");
            host.SetLaunchPermission(pending.Id, true);
            await Marker("exit-game");
            child.CloseMainWindow();
            if (!child.HasExited && RunningApps.IsSameGameWindow(gameRun.Window))
                CloseTestWindow(window, 0x0010, 0, 0);
            await child.WaitForExitAsync(limit.Token);
            CheckConsoleGameLifetime();
            Require(gameRun is null && launches == 1 && resumes == 1, "exit");
            Mark("ended");
            await Until(() => File.Exists("im-test") || File.Exists("revoke"));
            if (File.Exists("im-test"))
            {
                var catalog = PhoneTestCatalog();
                WritePhoneTestCatalog(catalog);
                var targets = ImLauncherIntegration.Targets(catalog).ToArray();
                console.SetEntries(targets.Select(MobileImLauncher.Entry).Append(entry).ToArray());
                settings.MobileShortcuts = new() { shortcut };
                settings.MobilePortrait = new() { small, status };
                settings.MobileLandscape = new() { large, status };
                foreach (var target in targets) Require(PinToPhone(MobileImLauncher.Tile(target)), "pin " + target.Action);
                Interlocked.Exchange(ref delayLaunch, 1);
                Mark("im-published");
                await Marker("grant-again");
                Require(!File.Exists("im-launch.txt") && launches == 1, "delayed or disabled launch executed");
                host.SetLaunchPermission(pending.Id, true);
                foreach (var target in targets)
                {
                    string path = "im-" + target.Action + ".txt";
                    await Marker(path);
                    await Until(() => new FileInfo(path).Length > 0);
                    Require(File.ReadAllText(path).Trim() == target.Id.ToString("D"), "wrong " + target.Action);
                    if (target.Action == "launch")
                    {
                        // Model an unrelated foreground event after the 1.4s shell handoff.
                        await Task.Delay(2200, limit.Token);
                        ObserveConsoleGame(0);
                        UpdateConsoleRun();
                        Require(gameRun is { InHandoff: false, Waiting: true, Quiet: false, Window: null } &&
                            console.TryPhoneLaunch(MobileImLauncher.Tile(target), verifiedTarget: target) is { } retry &&
                            await retry == MobileLaunchOutcome.Busy, "duplicate while waiting for the game window");
                        Mark("slow-game");
                        await Marker("observe-done");
                    }
                    EndConsoleRun();
                    UpdateConsoleRun();
                    Mark(target.Action + "-checked");
                }
                WritePhoneTestCatalog(catalog with { Servers = Array.Empty<ImLauncherServer>() });
                Mark("im-removed");
                await Marker("revoke");
                Require(launches == 1, "disabled app tap was replayed after permission change");
                foreach (var target in targets)
                    Require(File.ReadAllLines("im-" + target.Action + ".txt").Length == 1, "duplicate " + target.Action);
            }
            await Marker("revoke");
            host.Revoke(pending.Id);
            await Task.Delay(1500);
            Mark("passed");
        }
        finally
        {
            Environment.SetEnvironmentVariable("IMLAUNCHER_DATA_DIR", oldCatalog);
            mobileHost?.Dispose();
            mobileHost = null;
            if (child is { HasExited: false } && gameRun?.Window is { } w && RunningApps.IsSameGameWindow(w))
                CloseTestWindow(w.Handle, 0x0010, 0, 0);
            child?.Dispose();
            EndConsoleRun();
            gameConsole = null;
            console.Close();
        }
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    static extern bool CloseTestWindow(nint hwnd, uint message, nint w, nint l);
}
