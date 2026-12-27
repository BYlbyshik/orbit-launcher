using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using WidgetButton = System.Windows.Controls.Button;

namespace Orbit;

// The tray fixture is already isolated on a private Win32 desktop. Drive the
// same command admission code in memory, without connecting an actual phone.
sealed partial class MobileHost
{
    internal async Task<string> TrayFixtureCommand(Guid device, string key, Guid shortcut, Guid request,
        CancellationToken token, string? invitationCode = null)
    {
        var command = new Command(1, invitationCode == null ? "launch" : "begin", device, key, invitationCode,
            "Tray fixture", shortcut, request);
        return (await Process(command, null, token)).State;
    }
}

sealed partial class OrbitSession
{
    internal async Task CheckPhoneTray(Item item, RunningApp group, Action hide, Func<nint> clicks)
    {
        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Phone tray: " + step);
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var before = clicks();
        var original = group.Windows.Single();
        var device = Guid.NewGuid();
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tile = new MobileShortcut(Guid.NewGuid(), item);
        var saved = runningApps;
        using var host = mobileHost = new MobileHost(Path.GetFullPath("tray-phone"), IPAddress.Loopback,
            DispatchMobileLaunch, port: 0);
        Task<string> Start(Guid request) => host.TrayFixtureCommand(device, key, tile.Id, request, limit.Token);
        try
        {
            string code = host.NewInvitation();
            using var invite = JsonDocument.Parse(Convert.FromBase64String(code[(code.IndexOf(':') + 1)..]));
            string secret = invite.RootElement.GetProperty("invite").GetString()!;
            Check(await host.TrayFixtureCommand(device, key, tile.Id, Guid.Empty, limit.Token, secret) == "pending" &&
                host.Approve(device, allowLaunch: false), "fixture pairing");
            host.UpdateShortcuts(new[] { tile });
            hide();
            runningApps = RunningApps.IncludeBackground(Array.Empty<RunningApp>(), new[] { group });
            Check(runningApps.Single().Windows.Single().InBackground && !RunningApps.CanPreview(original),
                "expected the known window to be hidden");
            Check(await Start(Guid.NewGuid()) == "forbidden" && clicks() == before, "disabled permission");

            // Both commands enter on the dispatcher. Do not yield until the grant
            // has changed and the same wire ID was readmitted under the new grant.
            host.SetLaunchPermission(device, true);
            Guid request = Guid.NewGuid();
            var stale = Start(request);
            Check(!stale.IsCompleted, "command bypassed queued activation");
            host.SetLaunchPermission(device, false);
            host.SetLaunchPermission(device, true);
            var active = Start(request);
            var replay = Start(request);
            Check(await stale == "forbidden" && await replay == "duplicate", "stale or duplicate command executed");
            Check(await active == "accepted" && clicks() == before + 1 && RunningApps.CanPreview(original),
                "acknowledged before the original tray window was visible");

            // Reuse the non-activating Win32 helpers from GameMobileChecks. The
            // activation itself goes through the actual phone -> dock path.
            Check(ShowTestWindow(original.Handle, 7), "minimize fixture window");
            await GameConsoleChecks.Until(() => TestWindowMinimized(original.Handle));
            runningApps = new[] { group };
            host.SetLaunchPermission(device, false);
            host.SetLaunchPermission(device, true);
            var removed = Start(Guid.NewGuid());
            host.UpdateShortcuts(Array.Empty<MobileShortcut>());
            Check(await removed == "forbidden" && TestWindowMinimized(original.Handle), "removed shortcut restored");
            host.SetLaunchPermission(device, false);
            host.SetLaunchPermission(device, true);
            host.UpdateShortcuts(new[] { tile });
            Check(await Start(Guid.NewGuid()) == "accepted" && !TestWindowMinimized(original.Handle) &&
                RunningApps.CanPreview(original) && clicks() == before + 1, "minimized window used tray or failed to restore");
        }
        finally
        {
            runningApps = saved;
            mobileHost = null;
        }
    }

    // Both actions share a visible name, and join and host share a server ID.
    // Never use the real ImLauncher catalog or executable during a launch test.
    static ImLauncherCatalog PhoneTestCatalog()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "ImLauncher.Test.exe");
        File.Copy(Environment.ProcessPath!, fixture, true);
        Guid pack = Guid.NewGuid(), server = Guid.NewGuid();
        return new ImLauncherCatalog(1, fixture, new[] { new ImLauncherPack(pack, "Плато", "1.21") },
            new[] { new ImLauncherServer(server, "Плато", pack, true) });
    }

    static void WritePhoneTestCatalog(ImLauncherCatalog catalog)
    {
        string folder = Directory.CreateDirectory("mobile-test-launcher").FullName;
        Environment.SetEnvironmentVariable("IMLAUNCHER_DATA_DIR", folder);
        File.WriteAllText(Path.Combine(folder, "orbit-catalog-v1.json"), JsonSerializer.Serialize(catalog));
    }

    // Use real TLS, the same dispatch path as Android, and a synthetic library target.
    // The test listener binds only to loopback. Nothing is announced on the user's LAN.
    internal async Task CheckPhoneLaunch()
    {
        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Phone link: " + step);
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var gate = new MobileImLaunches();
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int starts = 0;
        bool StartSlow()
        {
            Interlocked.Increment(ref starts);
            release.Wait(TimeSpan.FromSeconds(8));
            return false;
        }
        Task<MobileLaunchOutcome> TryStart(bool allowed) =>
            gate.Start("test-server", () => allowed, StartSlow, () => failure.TrySetResult(), limit.Token);
        Check(await TryStart(false) == MobileLaunchOutcome.Forbidden && starts == 0, "revoked command started");
        try
        {
            Check(await TryStart(true).WaitAsync(TimeSpan.FromSeconds(3)) == MobileLaunchOutcome.Accepted &&
                gate.Pending("test-server"), "cold launch acknowledgment");
            Check(await TryStart(true) == MobileLaunchOutcome.Busy && starts == 1, "duplicate while process is starting");
        }
        finally { release.Set(); }
        await failure.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!gate.Pending("test-server") &&
            await gate.Start("test-server", () => true, () => false, () => { }, limit.Token) == MobileLaunchOutcome.Unavailable,
            "launch slot release and immediate failure");
        Console.WriteLine("ImLauncher cold launch, duplicate suppression, revocation and delayed failure passed.");
        var token = limit.Token;
        int launched = 0, resumed = 0;
        var oldCatalog = Environment.GetEnvironmentVariable("IMLAUNCHER_DATA_DIR");
        var catalog = PhoneTestCatalog();
        WritePhoneTestCatalog(catalog);
        var actions = ImLauncherIntegration.Targets(catalog).ToArray();
        var requests = new System.Collections.Generic.List<ImLauncherTarget>();
        var item = new Item("Launch fixture", Path.GetFullPath("test-program.exe"));
        var entry = new GameConsoleEntry(item.Target, item.Name, "Local", GameConsoleKind.Apps, item);
        var console = gameConsole = new GameConsoleWindow(0, settings, (selected, allowed) =>
        {
            if (allowed?.Invoke() == false) return Task.FromResult(MobileLaunchOutcome.Forbidden);
            if (selected.Target is { } target) { requests.Add(target); return Task.FromResult(MobileLaunchOutcome.Accepted); }
            Check(selected == entry, "wrong target");
            launched++;
            return Task.FromResult(MobileLaunchOutcome.Accepted);
        }, _ => { }, () => { }, () => { });
        console.ResumeGameRequested += allowed =>
        {
            if (allowed?.Invoke() == false) return Task.FromResult(MobileLaunchOutcome.Forbidden);
            resumed++;
            return Task.FromResult(MobileLaunchOutcome.Accepted);
        };
        console.SetEntries(new[] { entry });
        string folder = Directory.CreateDirectory("mobile-loopback").FullName;
        using var host = mobileHost = new MobileHost(folder, IPAddress.Loopback, DispatchMobileLaunch, port: 0);
        string code = host.NewInvitation();
        using var invitation = JsonDocument.Parse(Convert.FromBase64String(code[(code.IndexOf(':') + 1)..]));
        string pin = invitation.RootElement.GetProperty("pin").GetString()!;
        string invite = invitation.RootElement.GetProperty("invite").GetString()!;
        var device = Guid.NewGuid();
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Guid shortcut = Guid.Empty;

        async Task<JsonElement> Request(string kind, Guid requestId = default, Guid panelRevision = default, Guid? gameRevision = null)
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync(host.Address.Address, host.Address.Port, token);
            using var tls = new SslStream(socket.GetStream(), false, (_, cert, _, _) =>
                cert is not null && ChatIdentity.Fingerprint(cert) == pin);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, token);
            var request = JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1, kind, device, key, invite, name = "Test handset", shortcut, requestId, panelRevision, gameRevision
            });
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, request.Length);
            await tls.WriteAsync(header, token);
            await tls.WriteAsync(request, token);
            await tls.ReadExactlyAsync(header, token);
            int size = BinaryPrimitives.ReadInt32BigEndian(header);
            Check(size is > 0 and <= 1048576, "invalid response size");
            var buffer = new byte[size];
            await tls.ReadExactlyAsync(buffer, token);
            using var reply = JsonDocument.Parse(buffer);
            return reply.RootElement.Clone();
        }

        static string? State(JsonElement reply) => reply.GetProperty("state").GetString();
        try
        {
            var start = await Request("begin");
            Check(State(start) == "pending" && host.Pending is { } pending &&
                start.GetProperty("comparison").GetString() == pending.Comparison, "comparison");
            Check(State(await Request("launch", Guid.NewGuid())) == "denied" && launched == 0, "pre-approval launch");
            Check(host.Approve(device, allowLaunch: false), "approval");
            var paired = await Request("pair");
            Check(State(paired) == "paired" && !paired.GetProperty("canLaunch").GetBoolean() &&
                host.PhoneOnline(device), "online state or permissions");
            Check(PinToPhone(item), "pin");
            shortcut = ShortcutFor(item)!.Id;
            var panel = await Request("panel");
            foreach (string layout in new[] { "portrait", "landscape" })
                Check(panel.GetProperty(layout).EnumerateArray().Count(cell => cell.GetProperty("id").GetGuid() == shortcut) == 1, layout);
            Check(State(await Request("launch", Guid.NewGuid())) == "forbidden" && launched == 0, "disabled permission");
            Check(!panel.TryGetProperty("game", out _), "game exposed without launch permission");
            host.SetLaunchPermission(device, true);
            panel = await Request("panel");
            static Guid Revision(JsonElement response) => response.GetProperty("game").GetProperty("revision").GetGuid();
            var board = panel.GetProperty("panelRevision").GetGuid();
            var known = Revision(panel);
            host.UpdateGameActivity("private-game.exe", true);
            Check(Revision(await Request("panel")) == known, "unpublished game changed visible activity");
            var next = Request("panel-watch", panelRevision: board, gameRevision: known);
            var id = Guid.NewGuid();
            Check(State(await Request("launch", id)) == "accepted" && launched == 1 &&
                console.WindowState == WindowState.Normal && !console.IsVisible, "approved launch changed the hidden console before a foreground match");
            Check(State(await Request("launch", id)) == "duplicate" && launched == 1, "duplicate launch");
            host.UpdateGameActivity(item.Target, true);
            var activity = await next.WaitAsync(TimeSpan.FromSeconds(3), token);
            Check(State(activity) == "activity" && activity.GetProperty("game").GetProperty("starting").GetBoolean() &&
                activity.GetProperty("game").GetProperty("shortcut").GetGuid() == shortcut &&
                !activity.TryGetProperty("tiles", out _) && !activity.GetRawText().Contains("test-program.exe"),
                "launch state or payload");
            host.UpdateGameActivity(item.Target, false);
            var live = await Request("panel-watch", panelRevision: board, gameRevision: Revision(activity));
            Check(State(live) == "activity" && !live.GetProperty("game").GetProperty("starting").GetBoolean() &&
                live.GetProperty("game").GetProperty("shortcut").GetGuid() == shortcut, "running state");
            console.SetGameRun(entry, false, false);
            await Task.Delay(720, token);
            Check(State(await Request("launch", Guid.NewGuid(), gameRevision: Revision(activity))) == "changed" &&
                launched == 1 && resumed == 0, "delayed resume");
            Check(State(await Request("launch", Guid.NewGuid(), gameRevision: Revision(live))) == "accepted" && launched == 1 && resumed == 1,
                "resume instead of relaunch");
            var watch = Request("panel-watch", panelRevision: board, gameRevision: Revision(live));
            host.SetLaunchPermission(device, false);
            var restricted = await watch.WaitAsync(TimeSpan.FromSeconds(3), token);
            Check(State(restricted) == "panel" && !restricted.TryGetProperty("game", out _), "permission change during watch");
            host.SetLaunchPermission(device, true);
            host.UpdateGameActivity(null, false);
            console.SetGameRun(null, false, false);
            Check(State(await Request("launch", Guid.NewGuid(), gameRevision: Revision(live))) == "changed" &&
                launched == 1 && resumed == 1 && console.TryPhoneLaunch(item, resumeOnly: true) is { } rejected &&
                await rejected == MobileLaunchOutcome.Forbidden && launched == 1,
                "stale resume became a cold launch");
            var stopped = await Request("panel");
            Check(!stopped.GetProperty("game").TryGetProperty("shortcut", out _), "game exit");
            Check(actions.Length == 3, "ImLauncher fixture");
            console.SetEntries(actions.Select(MobileImLauncher.Entry).Append(entry).ToArray());
            foreach (var target in actions)
                Check(PinToPhone(MobileImLauncher.Tile(target)) && PinToPhone(MobileImLauncher.Tile(target)), "pin ImLauncher");
            Guid TileId(ImLauncherTarget t) => ShortcutFor(MobileImLauncher.Tile(t))!.Id;
            var pins = actions.Select(TileId).ToArray();
            Check(pins.Distinct().Count() == 3, "join and host conflated");
            await Task.Delay(150, token);
            var withPacks = await Request("panel");
            foreach (var row in actions)
            {
                var tile = withPacks.GetProperty("tiles").EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == TileId(row));
                Check(tile.GetProperty("imAction").GetString() == row.Action && tile.GetProperty("icon").GetString()?.Length > 50,
                    "action and icon");
                foreach (string layout in new[] { "portrait", "landscape" })
                    Check(withPacks.GetProperty(layout).EnumerateArray().Count(t => t.GetProperty("id").GetGuid() == TileId(row)) == 1, "unique placement");
                Check(!withPacks.GetRawText().Contains(row.Id.ToString()) && !withPacks.GetRawText().Contains("ImLauncher.Test.exe"),
                    "private launcher data leaked");
            }
            var saved = Catalog.Load();
            Check(pins.All(id => saved.MobileShortcuts.Count(t => t.Id == id && MobileImLauncher.Reserved(t.App)) == 1),
                "ImLauncher pin persistence");
            shortcut = pins[1];
            host.SetLaunchPermission(device, false);
            Check(State(await Request("launch", Guid.NewGuid())) == "forbidden" && requests.Count == 0, "unauthorized join");
            host.SetLaunchPermission(device, true);
            foreach (var target in actions)
            {
                shortcut = TileId(target);
                await Task.Delay(710, token);
                var attempt = Guid.NewGuid();
                Check(State(await Request("launch", attempt)) == "accepted" && requests.Last() == target, "exact ImLauncher action");
                Check(State(await Request("launch", attempt)) == "duplicate", "ImLauncher retry");
            }
            Check(requests.SequenceEqual(actions), "unexpected extra ImLauncher action");

            // Drive the real widget without showing a window. All three tiles are
            // loaded before the run starts and before the synthetic catalog changes.
            async Task<WidgetButton> LoadWidget(ImLauncherTarget action)
            {
                var body = ImLauncherBody(new MenuWidget
                {
                    Kind = MenuWidgetKind.ImLauncher, Source = action.Action, Content = action.Id.ToString("D")
                }, () => { });
                var play = CallTree<WidgetButton>(body).Single(button => button.Name == "ActivateImLauncher");
                body.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                await GameConsoleChecks.Until(() => play.Visibility == Visibility.Visible);
                return play;
            }
            static async Task PressWidget(WidgetButton button)
            {
                button.RaiseEvent(new RoutedEventArgs(WidgetButton.ClickEvent));
                await GameConsoleChecks.Until(() => button.IsEnabled);
            }
            var packWidget = await LoadWidget(actions[0]);
            var joinWidget = await LoadWidget(actions[1]);
            var hostWidget = await LoadWidget(actions[2]);
            var active = MobileImLauncher.Entry(actions[1]);
            shortcut = pins[1];
            gameRun = new GameConsoleRun(active, new(true, false, false), Environment.TickCount64);
            PublishMobileGame();
            var starting = (await Request("panel")).GetProperty("game");
            Check(starting.GetProperty("starting").GetBoolean() && starting.GetProperty("shortcut").GetGuid() == shortcut,
                "join must not light up host");
            gameRun.InHandoff = false;
            gameRun.Window = new RunningWindow(0, "fixture");
            UpdateConsoleRun();
            var liveJoin = Revision(await Request("panel"));
            await Task.Delay(710, token);
            Check(State(await Request("launch", Guid.NewGuid(), gameRevision: liveJoin)) == "accepted" &&
                resumed == 2 && requests.Count == 3, "resume joined game");
            WritePhoneTestCatalog(catalog with { Servers = Array.Empty<ImLauncherServer>() });
            await PressWidget(joinWidget);
            await PressWidget(hostWidget);
            Check(resumed == 3 && requests.Count == 3 && !File.Exists("im-join.txt") && !File.Exists("im-host.txt"),
                "widget must resume only the exact active action after server removal");
            WritePhoneTestCatalog(catalog);
            // Keep the published action stable at the console -> desktop boundary. Simulate the
            // window disappearing between the last heartbeat and the handset tapping Resume.
            gameConsole = null;
            desktopGame = new DesktopGame(active, gameRun.Window!);
            EndConsoleRun();
            Check(Revision(await Request("panel")) == liveJoin, "exiting the console flickered phone state");
            await Task.Delay(710, token);
            Check(State(await Request("launch", Guid.NewGuid(), gameRevision: liveJoin)) == "unavailable" &&
                desktopGame == null && !File.Exists("im-join.txt") && requests.Count == 3, "missing window became relaunch");
            Check(State(await Request("launch", Guid.NewGuid(), gameRevision: liveJoin)) == "changed", "stale join");
            desktopGame = new DesktopGame(active, new RunningWindow(0, "vanished widget session"));
            await PressWidget(joinWidget);
            Check(desktopGame == null && !File.Exists("im-join.txt"), "widget relaunched a vanished desktop session");
            WritePhoneTestCatalog(catalog with { Servers = new[] { catalog.Servers[0] with { Pack = null } } });
            await PressWidget(joinWidget);
            await PressWidget(packWidget);
            await GameConsoleChecks.Until(() => File.Exists("im-launch.txt") && new FileInfo("im-launch.txt").Length > 0);
            Check(!File.Exists("im-join.txt") && !File.Exists("im-host.txt") &&
                File.ReadAllText("im-launch.txt").Trim() == actions[0].Id.ToString("D"),
                "widget used a stale server binding or failed to start the current pack");
            Console.WriteLine("ImLauncher widget: exact console resume, missing desktop window, changed catalog and pack launch passed.");
            gameConsole = console;
            await Task.Delay(710, token);
            Check(State(await Request("launch", Guid.NewGuid())) == "unavailable" && requests.Count == 3, "unlinked server");

            // Same server ID, same pack name, different pack ID. A name comparison
            // would let the old game card, desktop widget and phone start another pack.
            var other = catalog.Packs[0] with { Id = Guid.NewGuid() };
            var changedCatalog = catalog with
            {
                Packs = catalog.Packs.Append(other).ToArray(),
                Servers = new[] { catalog.Servers[0] with { Pack = other.Id } }
            };
            var replacement = ImLauncherIntegration.Targets(changedCatalog).Single(t => t.Action == "join");
            var newTile = MobileImLauncher.Tile(replacement);
            var oldTile = MobileImLauncher.Tile(actions[1]);
            Check(replacement.Detail == actions[1].Detail && newTile.Target == oldTile.Target &&
                oldTile.ImLauncherPackId == catalog.Packs[0].Id && newTile.ImLauncherPackId == other.Id, "pack identity");
            var legacy = JsonSerializer.Deserialize<MobileShortcut>(JsonSerializer.Serialize(new
            {
                Id = shortcut, App = new { oldTile.Name, oldTile.Target }
            }))!;
            var upgraded = new System.Collections.Generic.List<MobileShortcut> { legacy };
            Check(MobileImLauncher.BindLegacyJoins(upgraded, catalog) &&
                !MobileImLauncher.BindLegacyJoins(upgraded, changedCatalog) &&
                upgraded.Single() == new MobileShortcut(shortcut, oldTile), "legacy join changed twice or lost its ID");

            WritePhoneTestCatalog(changedCatalog);
            console.SetGameRun(null, false, false);
            Check(await LaunchConsoleEntry(active, () => true) == MobileLaunchOutcome.Unavailable &&
                console.TryPhoneLaunch(oldTile, verifiedTarget: replacement) is { } blocked &&
                await blocked == MobileLaunchOutcome.Unavailable, "stale console join");
            await PressWidget(joinWidget);
            await Task.Delay(710, token);
            Check(State(await Request("launch", Guid.NewGuid())) == "unavailable" && requests.Count == 3,
                "relinked phone join opened a different game");
            gameConsole = null;
            await Task.Delay(710, token);
            Check(State(await Request("launch", Guid.NewGuid())) == "unavailable" && !File.Exists("im-join.txt"),
                "relinked server launched outside the console");
            gameConsole = console;

            // A different pack may already be running when the phone still has the old binding.
            var previousWindow = new RunningWindow(0, "original pack");
            gameRun = new GameConsoleRun(MobileImLauncher.Entry(replacement), new(true, false, false), Environment.TickCount64)
            {
                InHandoff = false, Window = new RunningWindow(0, "replacement pack")
            };
            UpdateConsoleRun();
            await Task.Delay(710, token);
            Check(!(await Request("panel")).GetProperty("game").TryGetProperty("shortcut", out _) &&
                State(await Request("launch", Guid.NewGuid())) == "unavailable" && requests.Count == 3 && resumed == 3,
                "old binding resumed a different pack");

            // Change only the running pack, then rebind a visible shortcut while
            // the original pack is still running. Neither server nor tile IDs change.
            gameRun = new GameConsoleRun(active, new(true, false, false), Environment.TickCount64)
            {
                InHandoff = false, Window = previousWindow
            };
            UpdateConsoleRun();
            var oldPanel = await Request("panel");
            Check(oldPanel.GetProperty("game").GetProperty("shortcut").GetGuid() == shortcut,
                "catalog edit alone invalidated the original session");
            string Layouts() => JsonSerializer.Serialize(new { settings.MobilePortrait, settings.MobileLandscape });
            string beforeRebind = Layouts();
            var pick = PhonePick(console, newTile, () => { }, out _);
            var refresh = CallTree<WidgetButton>(pick).Single(b => b.Name == "PinSelectedToPhone");
            foreach (int width in new[] { 284, 460, 680 })
            {
                pick.Measure(new Size(width, double.PositiveInfinity));
                pick.Arrange(new Rect(0, 0, width, pick.DesiredSize.Height));
                Check(refresh.IsEnabled && refresh.Focusable && refresh.ActualWidth > 80 &&
                    refresh.TranslatePoint(new Point(refresh.ActualWidth, 0), pick).X <= width &&
                    refresh.Content is System.Windows.Controls.TextBlock { Text: "Обновить привязку" },
                    "phone binding button clipped or missing");
            }
            Check(!GameConsoleWindow.PressPhoneButton(0x2000, refresh) &&
                GameConsoleWindow.PressPhoneButton(0x1000, refresh) && !refresh.IsEnabled &&
                !GameConsoleWindow.PressPhoneButton(0x1000, refresh), "gamepad rebind");
            var rebound = await Request("panel");
            Check(Layouts() == beforeRebind && Catalog.Load().MobileShortcuts.Single(t => t.Id == shortcut).App == newTile &&
                !rebound.GetRawText().Contains(other.Id.ToString()), "rebind lost layout or exposed a pack ID");
            Check(Revision(rebound) != Revision(oldPanel) && !rebound.GetProperty("game").TryGetProperty("shortcut", out _) &&
                State(await Request("launch", Guid.NewGuid(), gameRevision: Revision(oldPanel))) == "changed" &&
                requests.Count == 3 && resumed == 3, "new binding inherited the old session");
            await Task.Delay(710, token);
            Check(State(await Request("launch", Guid.NewGuid())) == "accepted" && requests.Count == 4 &&
                requests.Last() == replacement && resumed == 3, "updated binding did not launch the selected pack");
            gameRun = null;
            UpdateConsoleRun();
            await PressWidget(joinWidget);
            await GameConsoleChecks.Until(() => File.Exists("im-join.txt") && new FileInfo("im-join.txt").Length > 0);
            Check(File.ReadAllLines("im-join.txt").Single() == replacement.Id.ToString("D"), "widget reconfirmation");
            gameConsole = null;
            desktopGame = new DesktopGame(active, previousWindow);
            PublishMobileGame();
            Check(!(await Request("panel")).GetProperty("game").TryGetProperty("shortcut", out _),
                "desktop session for the original pack marked the rebound tile active");
            await Task.Delay(710, token);
            Check(State(await Request("launch", Guid.NewGuid())) == "accepted" && desktopGame?.Entry == active,
                "desktop tried to resume the previous pack");
            await GameConsoleChecks.Until(() => File.ReadAllLines("im-join.txt").Length == 2);
            Check(File.ReadAllLines("im-join.txt").All(line => line == replacement.Id.ToString("D")),
                "unexpected desktop join command");
            desktopGame = null;
            PublishMobileGame();
            Console.WriteLine("ImLauncher relink: active game on console and desktop, widget, phone, same names, legacy settings and gamepad confirmation passed.");
            shortcut = pins[2];
            await Task.Delay(710, token);
            Check(State(await Request("launch", Guid.NewGuid())) == "accepted", "local server outside console");
            await GameConsoleChecks.Until(() => File.Exists("im-host.txt") && new FileInfo("im-host.txt").Length > 0);
            Check(File.ReadAllText("im-host.txt").Trim() == catalog.Servers[0].Id.ToString("D"), "local server command");
            Console.WriteLine("ImLauncher: independent pack/join/host tiles, published icons, privacy, resume, stale target and desktop command passed.");
            host.Revoke(device);
            Check(State(await Request("launch", Guid.NewGuid())) == "denied" && launched == 1 && resumed == 3,
                "revocation");
            Console.WriteLine("Mobile TLS loopback: both boards, permissions, launch, compact updates, privacy, resume, exit and revocation passed.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("IMLAUNCHER_DATA_DIR", oldCatalog);
            gameRun = null;
            desktopGame = null;
            mobileHost = null;
            gameConsole = null;
            console.Close();
        }
    }
}
