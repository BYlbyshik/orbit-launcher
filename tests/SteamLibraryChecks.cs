using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Orbit;

// Check-GameConsole.ps1 -Steam directs only the temporary build's registry lookups here.
// No Steam installation, game process, network connection or phone is needed.
static class SteamLibraryChecks
{
    static readonly string Root = Path.GetFullPath("fixture-steam");
    static readonly string Library = Path.GetFullPath("Игры на диске");
    internal static readonly string Current = Path.Combine(Library, "steamapps", "common", "Ледяное море");
    internal const string Target = "steam://rungameid/90101";

    internal static object GetValue(string key, string name, object? fallback) =>
        name == "SteamPath" && key.EndsWith(@"\Valve\Steam", StringComparison.Ordinal)
            ? Root.Replace('\\', '/') : throw new InvalidOperationException("Unexpected registry lookup");

    internal static void WriteFolders(bool legacy)
    {
        string path = Library.Replace(@"\", @"\\");
        string row = legacy ? $"\"1\" \"{path}\"" :
            $"\"1\" {{ \"path\" \"{path}\" \"apps\" {{ \"90101\" \"55\" }} }}";
        File.WriteAllText(Path.Combine(Root, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\" {\n // Secondary library\n" + row + "\n\"2\" \"relative\"\n}");
    }

    internal static void Prepare()
    {
        Environment.SetEnvironmentVariable("IMLAUNCHER_DATA_DIR", Path.GetFullPath("empty-imlauncher"));
        Directory.CreateDirectory(Current);
        Directory.CreateDirectory(Path.Combine(Root, "steamapps", "common", "Violet"));
        WriteFolders(false);

        static void Game(string root, string id, string name, string directory, int time, int flags = 4) =>
            File.WriteAllText(Path.Combine(root, "steamapps", $"appmanifest_{id}.acf"), $$"""
                "AppState"
                {
                    "appid" "{{id}}"
                    "name" "{{name}}"
                    "installdir" "{{directory}}"
                    "StateFlags" "{{flags}}"
                    "LastPlayed" "{{time}}"
                    "UserConfig" { "name" "ignore nested data" "LastPlayed" "99999" }
                }
                """);

        // A moved game has two manifests. Only the second library still has its game folder.
        Game(Root, "90101", "Outdated title", "Ghost", 800);
        Game(Library, "90101", "Ледяное море", "Ледяное море", 200, 36);
        Game(Root, "90102", "Violet", "Violet", 500);
        Game(Root, "90103", "No directory", "..", 100);
        Game(Root, "90104", "Download pending", "Pending", 2000, 2);
        Game(Root, "228980", "Runtime", "Runtime", 9000);
        Game(Root, "0", "Not a game", "Invalid", 3000);
        Game(Root, "+90102", "Invalid ID", "Invalid", 4000);
        File.WriteAllText(Path.Combine(Root, "steamapps", "appmanifest_broken.acf"), "}");

        var cache = Directory.CreateDirectory(Path.Combine(Root, "appcache", "librarycache", "90101")).FullName;
        var group = Directory.CreateDirectory(Path.Combine(cache, "fictional")).FullName;
        using var cover = new System.Drawing.Bitmap(96, 48);
        cover.Save(Path.Combine(group, "library_header.jpg"), System.Drawing.Imaging.ImageFormat.Jpeg);
        using var icon = new System.Drawing.Bitmap(48, 48);
        icon.Save(Path.Combine(cache, "icon.png"), System.Drawing.Imaging.ImageFormat.Png);
    }

    internal static void Check(bool success, string detail)
    {
        if (!success) throw new InvalidOperationException("Steam fixture: " + detail);
    }
}

sealed partial class OrbitSession
{
    internal async Task CheckSteamLibrary()
    {
        settings.Steam = true;
        await LoadSteam();
        var moved = games.Single(item => item.Target == SteamLibraryChecks.Target);
        SteamLibraryChecks.Check(moved.SteamInstallDirectory == SteamLibraryChecks.Current &&
            moved.Name == "Ледяное море" && moved.LastPlayed == 800, "moved title, folder or recent history");
        SteamLibraryChecks.Check(games.Select(item => item.Name).SequenceEqual(new[] { "Ледяное море", "Violet", "No directory" })
            && games[2].SteamInstallDirectory == null, "invalid, unavailable, duplicate or unsafe entries");
        SteamLibraryChecks.Check(Path.GetFileName(moved.IconPath) == "library_header.jpg" &&
            Catalog.Icon(moved, 96) is System.Windows.Media.Imaging.BitmapSource { PixelWidth: 96, PixelHeight: 48 } &&
            Catalog.Icon(moved, 48, square: true) is System.Windows.Media.Imaging.BitmapSource { PixelWidth: 48, PixelHeight: 48 },
            "cover and square icon");

        // Run the real game library refresh using legacy VDF data, an empty pack catalog and one local app.
        SteamLibraryChecks.WriteFolders(true);
        apps = new[] { new Item(moved.Name, "fixture:same-name") };
        settings.HiddenItems.Add(games[2]);
        settings.MobilePortrait = new();
        settings.MobileLandscape = new();
        GameConsoleEntry? launched = null;
        var console = gameConsole = new GameConsoleWindow(0, settings, (entry, _) =>
        {
            launched = entry;
            return Task.FromResult(MobileLaunchOutcome.Accepted);
        }, _ => { }, () => { }, () => { }, new AuraMusicBridge(Path.GetFullPath("empty-aura")), new AppAudioSession(() => null));
        try
        {
            RefreshConsoleLibrary();
            await GameConsoleChecks.Until(() => !consoleReading);
            SteamLibraryChecks.Check(consoleSteam.SequenceEqual(games), "legacy and current library paths differ");
            var entries = console.Library.Items.Cast<GameConsoleEntry>().ToArray();
            SteamLibraryChecks.Check(entries.Length == 2 && entries.All(e => e.Kind == GameConsoleKind.Steam) &&
                entries[0].App == moved && entries[1].Name == "Violet", "Steam category, hidden entries or sorting");
            var found = GameQuickLibrary.Find(entries, Array.Empty<string>(), 2, "море лед", null, default);
            SteamLibraryChecks.Check(found.Length == 1 && found[0].MobileKey == moved.Target, "quick search or phone key");
            var tile = found[0].PhoneTile!;
            SteamLibraryChecks.Check(!PinToPhone(games[2]) && PinToPhone(tile) && PinToPhone(tile), "private or duplicate pin");
            var saved = Catalog.Load();
            var shortcut = saved.MobileShortcuts.Single();
            SteamLibraryChecks.Check(saved.MobilePortrait?.Single().Id == shortcut.Id && saved.MobileLandscape?.Single().Id == shortcut.Id &&
                shortcut.App.Target == moved.Target, "saved tile for both orientations");
            // The folder is not persisted in the profile. A localized or changing
            // title cannot identify a game, nor can a similar directory prefix.
            var outside = new RunningApp("other", new Item(moved.Name, "other.exe"),
                SteamLibraryChecks.Current + "-old\\game.exe", "", new[] { new RunningWindow(0, moved.Name) });
            var inside = outside with { Executable = Path.Combine(SteamLibraryChecks.Current, "bin", "game.exe"),
                Windows = new[] { new RunningWindow(0, "Level 4 • DX12") } };
            SteamLibraryChecks.Check(shortcut.App.SteamInstallDirectory == null &&
                RunningApps.Matches(shortcut.App, inside) && !RunningApps.Matches(moved, outside) &&
                !RunningApps.Matches(games[2], outside with { Windows = new[] { new RunningWindow(0, games[2].Name) } }),
                "stored shortcut, changed caption, same-name foreign window or invalid installation");
            var helper = inside with { Key = "helper", Executable = Path.Combine(SteamLibraryChecks.Current, "helper.exe") };
            SteamLibraryChecks.Check(RunningApps.DockGroup(shortcut.App, new[] { outside, inside }) == inside &&
                RunningApps.DockGroup(shortcut.App, new[] { inside, helper }) == null, "ambiguous process on a pin");
            SteamLibraryChecks.Check(console.TryPhoneLaunch(shortcut.App) is { } operation &&
                await operation == MobileLaunchOutcome.Accepted && launched == found[0],
                "phone activation resolved the wrong target");
            Console.WriteLine("Steam: two libraries, moved game, recent order, filters, art, quick search and phone launch dispatch passed.");
        }
        finally { console.Close(); gameConsole = null; }
    }
}
