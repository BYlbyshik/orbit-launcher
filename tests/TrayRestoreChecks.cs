using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Orbit;

// Compiled only into the integration fixture. Two processes run on a separate
// Win32 desktop without Explorer. Neither SwitchDesktop nor Shell_NotifyIcon is used.
static partial class TrayRestoreChecks
{
    const string DesktopFile = "tray-desktop.txt", Report = "tray-result.txt", Ready = "tray-ready.txt";
    const int Callback = 0x8000 + 141;
    const int ReadHandle = 1, Hide = 2, Destroy = 3, Quit = 4, ReadClicks = 5, Release = 6, OpenNow = 7, DoubleClick = 0x203;
    static nint receiver;
    static uint fixturePid;
    static bool hasIcon = true;
    static int clicks, shows, starts, focus, attempts;

    static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException("Tray: " + message);
    }

    static string PrivateDesktop()
    {
        var name = new StringBuilder(160);
        string expected = File.ReadAllText(DesktopFile);
        Check(expected.StartsWith("OrbitTray-", StringComparison.Ordinal) &&
            GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, name.Capacity * 2, out _) &&
            name.ToString() == expected, "refusing to run fixture windows on the user's desktop");
        return expected;
    }

    // Keep the handle returned by CreateProcess. Reopening by PID loses the
    // child's exit status if it quits before Process obtains its own handle.
    sealed class Child(nint handle, int id) : IDisposable
    {
        internal int Id => id;
        internal bool HasExited => WaitForExit(0);
        internal bool WaitForExit(uint milliseconds) => WaitForSingleObject(handle, milliseconds) switch
        {
            0 => true,
            258 => false,
            _ => throw new Win32Exception(Marshal.GetLastWin32Error())
        };
        internal Task WaitForExitAsync() => Task.Run(() => Check(WaitForExit(4000), "fixture exit timed out"));
        internal int ExitCode => GetExitCodeProcess(handle, out int status)
            ? status : throw new Win32Exception(Marshal.GetLastWin32Error());
        public void Dispose() => CloseHandle(handle);
    }

    static Child Start(string executable, string option, string desktop)
    {
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = desktop };
        if (!CreateProcess(executable, new StringBuilder($"\"{executable}\" {option}"), 0, 0, false,
            0x08000000, 0, Environment.CurrentDirectory, ref startup, out var created))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        CloseHandle(created.Thread);
        return new Child(created.Process, created.ProcessId);
    }

    // Use a clean thread for CreateDesktop. Both child startup records specify
    // this same private desktop; desktop permissions are inherited unchanged.
    static void Bootstrap()
    {
        string name = "OrbitTray-" + Guid.NewGuid().ToString("N");
        nint desktop = CreateDesktop(name, 0, 0, 0, 0x000F01FF, 0);
        if (desktop == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            File.WriteAllText(DesktopFile, name);
            using var worker = Start(Environment.ProcessPath!, "--tray", name);
            Check(worker.WaitForExit(48000), "isolated worker timed out");
            string details = File.Exists(Report) ? File.ReadAllText(Report) : "worker exited without a report";
            Check(worker.ExitCode == 0 && File.Exists(Report), $"worker {worker.ExitCode}: {details}");
            Console.WriteLine(details);
        }
        finally { CloseDesktop(desktop); }
    }

    internal static async Task Run(Application application)
    {
        if (!File.Exists(DesktopFile))
        {
            await Task.Factory.StartNew(Bootstrap, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return;
        }

        try
        {
            string desktop = PrivateDesktop();
            MenuTheme.Install(application);
            CheckNames();
            await CheckProvider();
            string executable = Path.Combine(AppContext.BaseDirectory, "TrayStar.exe");
            File.Copy(Environment.ProcessPath!, executable);
            using var child = Start(executable, "--tray-fixture", desktop);
            fixturePid = (uint)child.Id;
            try
            {
                await GameConsoleChecks.Until(() => File.Exists(Ready) || child.HasExited);
                Check(!child.HasExited, "child exited before creating its callback window");
                receiver = nint.Parse(File.ReadAllText(Ready));
                Check(Owned(receiver), "wrong callback owner");
                using var session = new OrbitSession(application, preview: false);
                session.CheckBackgroundMenu();
                await TestActivation(session, child, executable);
                File.WriteAllText(Report, "Tray: isolated desktop, process without prior HWND, same HWND, recreated HWND in same process, " +
                    "rapid clicks, stale process identity, missing icon, cold launch, Steam and AURA activation, game shortcuts and dock menu passed.");
            }
            finally
            {
                if (!child.HasExited && Owned(receiver)) Send(Quit);
                await child.WaitForExitAsync();
            }
        }
        catch (Exception ex) { File.WriteAllText(Report, ex.ToString()); throw; }
    }

    // This is the only program the scenario starts. The message-only HWND owns
    // the synthetic icon even when there is no top-level window left.
    internal static int? Fixture(string[] args)
    {
        if (ProviderFixture(args) is int provider) return provider;
        if (args is ["--tray-neighbor"])
        {
            PrivateDesktop();
            var other = new Application();
            var helper = new Window { Title = "Helper", Width = 96, Height = 96, ShowActivated = false,
                Opacity = 0, ShowInTaskbar = true };
            helper.Show();
            File.WriteAllText("helper-ready", "");
            var wait = Stopwatch.StartNew();
            var close = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
            close.Tick += (_, _) =>
            {
                if (wait.Elapsed.TotalSeconds > 8 || File.Exists("helper-close")) { close.Stop(); helper.Close(); }
            };
            close.Start();
            return other.Run();
        }
        if (args is not ["--tray-fixture"]) return null;
        PrivateDesktop();
        Check(Path.GetFileName(Environment.ProcessPath) == "TrayStar.exe", "wrong fixture executable");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Window? surface = null;
        void Open()
        {
            surface ??= new Window
            {
                Width = 180, Height = 96, Title = "TrayStar", ShowActivated = false,
                Opacity = 0, IsHitTestVisible = false, ShowInTaskbar = true
            };
            surface.Show();
        }
        using var source = new HwndSource(new HwndSourceParameters("TrayStar callback")
            { ParentWindow = (nint)(-3), WindowStyle = 0, Width = 1, Height = 1 });
        int deliveries = 0;
        bool released = false;
        var delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        delay.Tick += (_, _) =>
        {
            if (deliveries > 1 && !released) return;
            delay.Stop();
            Open();
        };
        nint Hook(nint handle, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (message != Callback || wParam != 1) return 0;
            handled = true;
            switch ((int)lParam)
            {
                case ReadHandle: return surface == null ? 0 : new WindowInteropHelper(surface).Handle;
                case ReadClicks: return deliveries;
                case Release: released = true; break;
                case OpenNow: Open(); break;
                case Hide: surface!.Hide(); break;
                case Destroy: surface!.Close(); surface = null; break;
                case DoubleClick: deliveries++; delay.Start(); break;
                case Quit: app.Dispatcher.BeginInvoke(() => app.Shutdown()); break;
                default: return 0;
            }
            return 1;
        }
        HwndSourceHook handler = Hook;
        source.AddHook(handler);
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(36) };
        timeout.Tick += (_, _) => app.Shutdown(3);
        timeout.Start();
        File.WriteAllText(Ready + ".tmp", source.Handle.ToString());
        File.Move(Ready + ".tmp", Ready);
        int exitCode = app.Run();
        GC.KeepAlive(handler);
        return exitCode;
    }

    static void CheckNames()
    {
        string root = Catalog.SteamRoot();
        string helper = Path.Combine(root, @"bin\cef\cef.win64\steamwebhelper.exe");
        string client = Path.Combine(root, "steam.exe");
        var cef = new RunningApp(helper, new Item("Steam", helper), helper, "",
            new[] { new RunningWindow(1, "Steam") { AppProcessId = 817, ProcessStarted = 1 } });
        Check(RunningApps.SteamClientForHelper(helper) == client &&
            RunningApps.Matches(new Item("Steam", client), cef) &&
            RunningApps.Matches(new Item("Steam", "steam://open/main"), cef) &&
            RunningApps.CheckGameShortcut(client, cef) &&
            !RunningApps.CanTerminate(cef) &&
            RunningApps.SteamClientForHelper(Path.Combine(root, @"steamapps\common\x\steamwebhelper.exe")) == null &&
            RunningApps.SteamClientForHelper(Path.Combine(root, @"other\bin\cef\cef.win64\steamwebhelper.exe")) == null,
            "Steam client and renderer identity");
        string[] names = { "YandexMusic" };
        var updater = Path.Combine(AppContext.BaseDirectory, "Update.exe");
        var forwarded = RunningApps.UpdaterDestination(updater, "--processStart \"Tray Star.exe\" --process-start-args demo");
        Check(forwarded.MatchesVersion(Path.Combine(AppContext.BaseDirectory, "app-1.2.3", "Tray Star.exe")) &&
            !forwarded.MatchesVersion(Path.Combine(AppContext.BaseDirectory, "other", "app-1.2.3", "Tray Star.exe")) &&
            !forwarded.MatchesVersion(Path.Combine(AppContext.BaseDirectory, "app-1.2.3", "Other.exe")) &&
            !RunningApps.UpdaterDestination(updater, @"--processStart ..\Other.exe").Versioned &&
            !RunningApps.UpdaterDestination(updater, "--processStartXYZ fake.exe").Versioned, "updater identity");
        var foreign = Path.Combine(AppContext.BaseDirectory, "TrayStar.exe");
        Check(!RunningApps.Matches(new Item("TrayStar", Path.Combine(Environment.SystemDirectory, "TrayStar.exe")),
            new RunningApp(foreign, new Item("TrayStar", foreign), foreign, "", Array.Empty<RunningWindow>())),
            "same name in different directory");
        foreach (string alias in new[] { "Яндекс Музыка", "Яндекс.Музыка", "Yandex Music", "YandexMusic" })
        {
            Check(TrayActivation.Matches(names, alias), "missed " + alias);
            Check(TrayActivation.Select(names, new[] { "Другой плеер", alias }) == 1, "wrong choice for " + alias);
        }
        Check(TrayActivation.Select(names, new[] { "Яндекс Музыка", "YandexMusic" }) == -1, "ambiguous player");
        Check(TrayActivation.Select(names, new[] { "Браузер", "Другой плеер" }) == -1, "unrelated player");
        Check(TrayActivation.Select(new[] { "TrayStar" }, new[] { "TrayStar", "TrayStar" }) == -1, "duplicate icon");
        Check(TrayActivation.Select(new[] { "TrayStar.exe" }, new[] { "TrayStar Helper", "TrayStar — на связи" }) == 1,
            "status suffix or false prefix");
        Check(!TrayActivation.Matches(names, "Другой плеер — Yandex Music") &&
            !TrayActivation.Matches(new[] { "Explorer.exe" }, "Explorer"), "foreign notification or shell icon");
    }

    static bool Owned(nint handle) => handle != 0 && fixturePid != 0 &&
        GetWindowThreadProcessId(handle, out uint pid) != 0 && pid == fixturePid;

    static nint Send(int action)
    {
        Check(Owned(receiver), "refusing callback to foreign HWND");
        if (SendMessageTimeout(receiver, Callback, 1, action, 0x23, 2000, out nint result) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Synthetic tray callback unavailable");
        return result;
    }

    // Only the copied project redirects these OS boundaries. No real notification
    // area, foreground activation, attention flash, shortcut or external launch.
    static int switched, changeFocus, appearBeforeInvoke;
    internal static nint Foreground() => Volatile.Read(ref switched) == 1 ? -1 : 0;

    internal static bool Invoke(string[] names, Func<bool> current, Func<bool> stillHidden)
    {
        if (!current()) return false;
        Interlocked.Increment(ref attempts);
        if (Volatile.Read(ref changeFocus) == 1) Volatile.Write(ref switched, 1);
        if (!Volatile.Read(ref hasIcon)) return false;
        Check(TrayActivation.Select(names, new[] { "Unrelated", "TrayStar" }) == 1,
            "wrong tooltip candidates: " + string.Join(", ", names));
        if (Interlocked.Exchange(ref appearBeforeInvoke, 0) != 0)
            Check(Send(OpenNow) == 1, "fixture did not recreate its window during icon lookup");
        if (!stillHidden() || !current()) return false;
        Check(Send(DoubleClick) == 1, "click rejected");
        if (Interlocked.Increment(ref clicks) == 1)
        {
            // The flyout holds focus both when the window appears and when
            // the shell's Invoke returns. The caller releases it in the test.
            Volatile.Write(ref switched, 1);
            Thread.Sleep(520);
        }
        return true;
    }

    internal static bool Focus(nint handle)
    {
        Check(Owned(handle) && IsWindowVisible(handle), "attempted to focus a foreign or hidden window");
        Interlocked.Increment(ref focus);
        return true;
    }

    internal static bool Show(nint handle, int command)
    {
        Check(Owned(handle), "attempted to show a foreign window");
        Interlocked.Increment(ref shows);
        return ShowWindowAsync(handle, 4); // SW_SHOWNOACTIVATE
    }

    static readonly ManualResetEventSlim releaseLaunch = new(false);

    static int wakes;
    internal static RunningWindow? VisibleClient() => RunningApps.Snapshot()
        .SelectMany(app=>app.Windows).FirstOrDefault(w=>w.AppProcessId==fixturePid);

    internal static Process? WakeClient(ProcessStartInfo start)
    {
        int n=Interlocked.Increment(ref wakes);
        Check(start.FileName==Path.Combine(AppContext.BaseDirectory,"TrayStar.exe") &&
            !start.UseShellExecute && (n==1 && start.ArgumentList.Count==0 ||
            n==2 && start.ArgumentList.SequenceEqual(new[]{"steam://open/main"})),
            "unexpected launch arguments on a client wake");
        Check(Send(OpenNow)==1, "failed to signal existing fixture process");
        return null;
    }

    internal static void Launch(Item item)
    {
        Check(item.Target == Path.Combine(AppContext.BaseDirectory, "TrayStar.exe"), "unexpected launch target");
        if (Interlocked.Increment(ref starts) == 1)
            Check(releaseLaunch.Wait(TimeSpan.FromSeconds(5)), "cold launch fixture timed out");
    }

    static async Task TestActivation(OrbitSession session, Child child, string executable)
    {
        var pin = new Item("TrayStar", executable);
        RunningApp Snapshot()
        {
            var app = RunningApps.Snapshot().Single(group => RunningApps.Matches(pin, group));
            var main = app.Windows.Single();
            Check(Owned(main.Handle) && main.Handle == Send(ReadHandle) && main.ProcessStarted > 0 &&
                main.AppProcessId == fixturePid && !main.InBackground, "incorrect window identity");
            return app;
        }
        RunningApp Background(RunningApp app, bool destroyed)
        {
            Check(Send(destroyed ? Destroy : Hide) == 1, "child could not enter background");
            var groups = RunningApps.IncludeBackground(Array.Empty<RunningApp>(), new[] { app });
            var prior = groups.Single().Windows.Single();
            Check(prior.InBackground && prior.Handle == (destroyed ? 0 : app.Windows.Single().Handle) &&
                !IsWindowVisible(prior.Handle) && !RunningApps.CanPreview(prior), "lost or previewed a background entry");
            return groups.Single();
        }
        async Task Click(RunningApp? group, RunningWindow? selected = null)
        {
            await session.ActivateTrayFixture(pin, group, selected).WaitAsync(TimeSpan.FromSeconds(6));
        }
        // The helper was already alive when Orbit started. Its message-only
        // endpoint is not a main window and nothing has appeared in the dock.
        Check(Send(ReadHandle) == 0 && !RunningApps.Snapshot().Any(app => RunningApps.Matches(pin, app)),
            "fixture unexpectedly had an initial window");
        var firstOpen = Click(null);
        await GameConsoleChecks.Until(() => IsWindowVisible(Send(ReadHandle)));
        await Task.Delay(480);
        Check(!firstOpen.IsCompleted && focus == 0, "activation failed or grabbed focus during flyout");
        Volatile.Write(ref switched, 0);
        await firstOpen;
        Check(focus > 0 && clicks == 1 && Send(ReadClicks) == 1 && starts == 0 && shows == 0, "could not restore without prior HWND");
        int initialAttempts = attempts;
        var original = Snapshot();
        var first = original.Windows.Single();
        var steam = new Item("A different title · DX12", "steam://rungameid/90124")
            { SteamInstallDirectory = AppContext.BaseDirectory };
        int beforeSteam = focus;
        Check(await RunningApps.ActivateExisting(steam, () => true, Array.Empty<RunningApp>()) is
            WindowActivation.Foreground or WindowActivation.AttentionRequired &&
            focus > beforeSteam && starts == 0 && clicks == 1, "empty Steam snapshot should restore the running process");
        Check(await RunningApps.ActivateExisting(steam, () => false, new[] { original }) ==
            WindowActivation.Unavailable, "withdrawn Steam launch was accepted");
        using (var neighbor = Start(Environment.ProcessPath!, "--tray-neighbor", PrivateDesktop()))
        {
            await GameConsoleChecks.Until(() => File.Exists("helper-ready"));
            int priorFocus = focus;
            try
            {
                Check(await RunningApps.ActivateExisting(steam, () => true, new[] { original }) ==
                    WindowActivation.Ambiguous && priorFocus == focus && starts == 0,
                    "ambiguous Steam snapshot focused a helper or launched a second copy");
            }
            finally
            {
                File.WriteAllText("helper-close", "");
                await neighbor.WaitForExitAsync();
            }
        }
        var hidden = Background(original, false);
        var seen = hidden.Windows.Single();
        foreach (var stale in new[] { seen with { ProcessStarted = seen.ProcessStarted + 1 },
            seen with { OwnerProcessId = (uint)Environment.ProcessId } })
        {
            Check(await RunningApps.Restore(stale, () => true) == WindowActivation.Unavailable, "accepted stale identity");
            await Click(hidden, stale);
            Check(attempts == initialAttempts && shows == 0 && starts == 0 && !IsWindowVisible(first.Handle), "stale choice touched live app");
        }

        // A fresh scan may see the same HWND, but without prior dock history it
        // must never expose an arbitrary hidden helper when no icon is available.
        Volatile.Write(ref hasIcon, false);
        await Click(null);
        Check(shows == 0 && starts == 0 && !IsWindowVisible(first.Handle), "exposed an unobserved background surface");
        Volatile.Write(ref hasIcon, true);
        var opening = Click(hidden);
        await GameConsoleChecks.Until(() => Volatile.Read(ref clicks) == 2 || opening.IsFaulted);
        Check(!IsWindowVisible(first.Handle), "callback was not asynchronous");
        var repeat = Click(hidden);
        var latest = Click(hidden);
        Check(Send(Release) == 1, "could not release delayed callback");
        await Task.WhenAll(opening, repeat, latest);
        await GameConsoleChecks.Until(() => IsWindowVisible(first.Handle));
        var returned = Snapshot();
        Check(returned.Windows.Single().Handle == first.Handle && clicks == 2 && Send(ReadClicks) == 2 &&
            starts == 0 && shows == 0, "duplicate click, duplicate launch or direct show before callback");

        var gone = Background(returned, true);
        Volatile.Write(ref hasIcon, false);
        int before = attempts;
        await Click(gone);
        Check(attempts > before && starts == 0 && shows == 0 && Send(ReadHandle) == 0 && !child.HasExited,
            "no HWND and no icon must remain in background");

        Volatile.Write(ref hasIcon, true);
        await Click(gone);
        await GameConsoleChecks.Until(() => IsWindowVisible(Send(ReadHandle)));
        var replacement = Snapshot();
        var next = replacement.Windows.Single();
        Check(next.Handle != first.Handle && next.ProcessStarted == first.ProcessStarted &&
            clicks == 3 && Send(ReadClicks) == 3 && starts == 0 && shows == 0, "window was not recreated by the same process");

        await session.CheckPhoneTray(pin, replacement, () => Send(Hide), () => Send(ReadClicks));
        Check(starts == 0, "mobile request started another instance");
        int afterMobile = clicks, afterShows = shows;
        var fallback = Background(Snapshot(), false);
        Volatile.Write(ref hasIcon, false);
        Volatile.Write(ref changeFocus, 1);
        await Click(fallback);
        Check(switched == 1 && shows == afterShows && !IsWindowVisible(next.Handle) && starts == 0,
            "stole focus after user switched to another app");
        Volatile.Write(ref changeFocus, 0);
        Volatile.Write(ref switched, 0);
        before = attempts;
        await Click(fallback);
        await GameConsoleChecks.Until(() => IsWindowVisible(next.Handle));
        Check(attempts > before && shows == afterShows + 1 && clicks == afterMobile && starts == 0 && focus > 0,
            "previously seen hidden window was not restored without an icon");


        Volatile.Write(ref hasIcon, true);
        // The dock retained only a process ID. Its window returns during the
        // compact tray animation, before UI Automation should even start.
        var missing = Background(Snapshot(), true);
        int priorAttempts = attempts;
        var dockState = await RunningApps.ActivateExisting(pin, () => true, group: missing, beforeTray: () =>
        {
            Check(Send(OpenNow) == 1, "window did not return during tray reveal");
            return Task.CompletedTask;
        });
        Check(dockState == WindowActivation.Foreground && attempts == priorAttempts && clicks == afterMobile &&
            starts == 0 && IsWindowVisible(Send(ReadHandle)), "dock toggled an already restored window");

        // For Resume the previous HWND is stale. Let the new window appear
        // later still, between lookup and invoking the notification icon.
        var previous = Snapshot().Windows.Single();
        var entry = new GameConsoleEntry(pin.Target, pin.Name, "Windows", GameConsoleKind.Apps, pin);
        Check(Send(Destroy) == 1, "could not destroy the previous console window");
        Volatile.Write(ref appearBeforeInvoke, 1);
        var resumed = await RunningApps.ResumeConfirmed(entry, previous, () => true, () => Task.CompletedTask);
        Check(resumed.State == WindowActivation.Foreground && resumed.Window?.Handle == Send(ReadHandle) &&
            resumed.Window?.ProcessStarted == previous.ProcessStarted && attempts == priorAttempts + 1 &&
            clicks == afterMobile && Send(ReadClicks) == afterMobile && starts == 0,
            "resume toggled or lost a window recreated during tray lookup");

        await session.CheckResumeFromTray(pin, Snapshot(), () => Send(Destroy), () => Send(ReadHandle));
        Check(starts == 0 && clicks == afterMobile + 2, "wrong number of resume requests");
        foreach (bool steamClient in new[]{false,true})
        {
            Check(Send(Destroy)==1,"client window did not close");
            var one=RunningApps.WakeFixture(executable,steamClient,next);
            var two=RunningApps.WakeFixture(executable,steamClient,next);
            Check(await one==WindowActivation.Foreground && await two==WindowActivation.Foreground &&
                VisibleClient()?.AppProcessId==fixturePid && starts==0,"single-instance activation failed");
            Check(await RunningApps.WakeFixture(executable,steamClient,next)==WindowActivation.Foreground,
                "visible client was not restored");
        }
        Check(wakes==2 && starts==0 && clicks==afterMobile+2,"client wake issued a duplicate launch or tray request");
        Check(Send(Quit) == 1, "exit command failed");
        await child.WaitForExitAsync();
        Check(child.ExitCode == 0 && !RunningApps.GameProcessStillRunning(next) &&
            RunningApps.IncludeBackground(Array.Empty<RunningApp>(), new[] { replacement }).Count == 0,
            "closed process stayed in background list");
        before = attempts;
        await Click(replacement, next);
        await Click(replacement);
        await session.ActivateExpiredFixture(pin);
        Check(starts == 0 && attempts == before, "explicit stale selection relaunched the application");
        var starting = Click(null);
        try
        {
            await GameConsoleChecks.Until(() => Volatile.Read(ref starts) == 1);
            await Task.Delay(2050);
            await Click(null);
            Check(starts == 1, "duplicate start while the shell was still opening the app");
        }
        finally { releaseLaunch.Set(); }
        await starting;
        await Click(null);
        Check(starts == 1 && attempts == before, "expected exactly one simulated cold launch after exit");
    }

}

static partial class RunningApps
{
    internal static bool CheckGameShortcut(string client,RunningApp cef)
    {
        string link=Path.Combine(AppContext.BaseDirectory, "fixture-game.lnk");
        ShortcutPaths[link]=new ShortcutDestination(client,HasArguments:true);
        try
        {
            var item=new Item("Fixture",link);
            return !Matches(item,cef) &&
                TryClientActivation(item,()=>true,null).GetAwaiter().GetResult() == (true,(WindowActivation?)null);
        }
        finally { ShortcutPaths.TryRemove(link,out _); }
    }

    internal static Task<WindowActivation> WakeFixture(string path,bool steam,RunningWindow target) =>
        RequestClientWindow(new Client(path,steam),()=>true,target);
}

static partial class TrayRestoreChecks
{

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        internal int Size;
        internal string? Reserved, Desktop, Title;
        internal int X, Y, Width, Height, Columns, Rows, Attributes, Flags;
        internal short Show, ReservedSize;
        internal nint ReservedData, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInfo
    {
        internal nint Process, Thread;
        internal int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(nint handle, uint timeout);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(nint process, out int status);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string application, StringBuilder line, nint processSecurity, nint threadSecurity,
        bool inherit, uint flags, nint environment, string directory, ref StartupInfo startup, out ProcessInfo process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll")] static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] static extern nint GetThreadDesktop(uint id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(nint handle, int index, StringBuilder value, int bytes, out int needed);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint handle, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(nint handle, int command);
    [DllImport("user32.dll", SetLastError = true)]
    static extern nint SendMessageTimeout(nint handle, int message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
}

sealed partial class OrbitSession
{
    internal async Task CheckResumeFromTray(Item pin, RunningApp group, Action destroy, Func<nint> handle)
    {
        static void Require(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Resume from tray: " + step);
        }

        var original = group.Windows.Single();
        var entry = new GameConsoleEntry(pin.Target, pin.Name, "Windows", GameConsoleKind.Apps, pin);
        desktopGame = new DesktopGame(entry, original);
        var target = desktopGame;
        destroy();
        CheckDesktopGame();
        Require(ReferenceEquals(desktopGame, target) && handle() == 0, "window loss forgot live process");
        Require(await ResumeDesktopGame(target, () => false) == MobileLaunchOutcome.Forbidden &&
            handle() == 0, "revoked command opened window");
        Require(await ResumeDesktopGame(target, () => true) == MobileLaunchOutcome.Accepted &&
            handle() != 0 && target.Window.Handle == handle() && target.Window.ProcessStarted == original.ProcessStarted,
            "desktop did not adopt new window of the same process");

        // Production launch and resume handlers on the private desktop. No
        // global hotkeys, live player, user library or personal application.
        var console = gameConsole = new GameConsoleWindow(0, settings, LaunchConsoleEntry,
            _ => { }, () => { }, () => { }, new AuraMusicBridge(Path.GetFullPath("test-player")), new AppAudioSession(() => null));
        try
        {
            console.SetEntries(new[] { entry });
            AttachConsoleRun(console);
            ReattachDesktopGame();
            Require(desktopGame == null && gameRun?.Window?.Handle == handle(), "reattach");
            destroy();
            Require(console.TryPhoneLaunch(pin, true, allowed: () => false) is { } revoked &&
                await revoked == MobileLaunchOutcome.Forbidden && handle() == 0, "console did not enforce grant");
            var pending = console.TryPhoneLaunch(pin, true, allowed: () => true);
            Require(pending != null && !pending.IsCompleted, "premature response");
            Require(console.TryPhoneLaunch(pin, true, allowed: () => true) is { } duplicate &&
                await duplicate == MobileLaunchOutcome.Busy, "duplicate command");
            Require(await pending! == MobileLaunchOutcome.Accepted && handle() != 0 &&
                gameRun?.Window?.Handle == handle() && gameRun.Window.ProcessStarted == original.ProcessStarted,
                "console resume lost identity");
        }
        finally
        {
            gameConsole = null;
            EndConsoleRun();
            console.Close();
        }
    }

    internal void CheckBackgroundMenu()
    {
        var saved=runningApps;
        try
        {
            foreach (string file in new[] { "steamwebhelper.exe","AURA.exe","TrayStar.exe" })
            {
                string path=Path.Combine(AppContext.BaseDirectory,file);
                var item=new Item("Fixture",path);
                runningApps=new[] { new RunningApp(path,item,path,"",
                    new[] { new RunningWindow(0,"Fixture") { InBackground=true } }) };
                var menu=DockContextMenu(new DockEntry(item,path),new Border());
                string[] titles=menu.Items.OfType<MenuItem>().Select(row=>row.Header?.ToString()??"").ToArray();
                bool special=file!="TrayStar.exe";
                if (titles[0]!=(special?"Показать главное окно":"Вернуть из фона") ||
                    titles.Contains("Перейти в системный трей")==special)
                    throw new InvalidOperationException("Wrong background actions");
                if (file!="AURA.exe") continue;
                menu.Measure(new Size(460,900));
                menu.Arrange(new Rect(menu.DesiredSize));
                menu.UpdateLayout();
                var image=new RenderTargetBitmap((int)Math.Ceiling(menu.ActualWidth*2),
                    (int)Math.Ceiling(menu.ActualHeight*2),192,192,PixelFormats.Pbgra32);
                image.Render(menu);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(image));
                using var output=File.Create("dock-background.png");
                png.Save(output);
            }
        }
        finally { runningApps=saved; }
    }

    internal Task ActivateExpiredFixture(Item item)
    {
        runningApps = Array.Empty<RunningApp>();
        return ActivateApp(item, runningOnly: true, launchError: _ => { });
    }

    internal Task ActivateTrayFixture(Item item, RunningApp? group, RunningWindow? selected)
    {
        runningApps = group == null ? Array.Empty<RunningApp>() : new[] { group };
        return ActivateApp(item, group: group, selected: selected, launchError: _ => { });
    }
}
