using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Orbit;

record Item(string Name, string Target, string? IconPath = null, long LastPlayed = 0)
{
    internal string? SteamInstallDirectory { get; init; }
    // Local metadata for a pinned ImLauncher join. The phone receives only
    // the opaque shortcut ID and the existing display fields.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ImLauncherPackId { get; init; }
}
record DesktopPin(Item Item, double X, double Y);
enum MenuWidgetKind { Clock, Note, System, Storage, Network, Steam, Picture, Music, Custom, GitHub, Html, ImLauncher, YandexMusic, AuraMusic, LocalChat, LocalCall }
enum FavoriteGameStyle { Icon, Cover, FullCover }
enum CardShape { Regular, Square, Wide }
enum ClockPlacement { Free, TopLeft, TopRight, BottomLeft, BottomRight }
enum DesktopClockFace { Digital, Dial, Minimal }
enum MusicLayout { Compact, Artwork, Queue }
enum IslandAnchor { Center, Left, Right }
enum IslandSize { Standard, Compact, Wide }
enum DesktopWidgetFrame { Original, Glass, Minimal }
enum DockMinimizeEffect { Off, Glide, Fold }
enum WidgetMetric { Default, Cpu, Memory, FreeMemory, DiskUsed, DiskActive, DiskRead, DiskWrite, Download, Upload, Gpu }
enum WidgetView { Number, Bar, Chart }
sealed class MenuWidget
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Columns { get; set; } = 1;
    public int Rows { get; set; } = 1;
    public bool PictureFill { get; set; } = true;
    public bool? PictureCaption { get; set; }
    public double PictureX { get; set; } = .5;
    public double PictureY { get; set; } = .5;
    public double PictureZoom { get; set; } = 1;
    public bool InAppGrid { get; set; }
    public GitHubView GitHubView { get; set; } = GitHubView.Repository;
    public bool GitHubSignedIn { get; set; }
    public bool ChatQuickCall { get; set; }
    public bool MusicArtwork { get; set; } = true;
    public bool MusicSpectrum { get; set; } = true;
    public bool MusicSeek { get; set; } = true;
    public MusicLayout MusicLayout { get; set; }
    public bool SteamRecentOnly { get; set; } = true;
    public int SteamWidgetLimit { get; set; } = 3;
    public int GitHubRowLimit { get; set; } = 8;
    public MenuWidget Copy()
    {
        var copy = (MenuWidget)MemberwiseClone();
        copy.Id = Guid.NewGuid();
        return copy;
    }
    public MenuWidgetKind Kind { get; set; }
    public string Content { get; set; } = "";
    public string Title { get; set; } = "";
    public WidgetMetric Metric { get; set; }
    public WidgetView View { get; set; }
    public string Source { get; set; } = "";
    public string Color { get; set; } = "";
    public int IntervalSeconds { get; set; } = 2;
    public int HistoryMinutes { get; set; } = 2;
    public double? ScaleMaximum { get; set; }
}
sealed class MenuSection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public List<Item> Items { get; set; } = new();
    public List<MenuWidget> Widgets { get; set; } = new();
    public List<string> TileOrder { get; set; } = new();
    public Dictionary<string, WorkspacePosition> TilePositions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
sealed class DesktopMenuWidget
{
    public MenuWidget Widget { get; set; } = new();
    public double X { get; set; } = 32;
    public double Y { get; set; } = 150;
    public double Width { get; set; } = 275;
    public double Height { get; set; } = 195;
    public DesktopWidgetFrame Frame { get; set; }
    public bool Locked { get; set; }
}
sealed class Preferences
{
    public Guid ActiveNetwork { get; set; }
    public Dictionary<Guid,NetworkSlot> Networks { get; set; } = new();
    public bool Steam { get; set; }
    public GameConsoleTheme GameConsoleTheme { get; set; }
    public bool GameFollowTheme { get; set; } = true;
    public bool? MobileFollowTheme { get; set; }
    public bool InterfaceMotion { get; set; } = true;
    public bool PreviewStartInGames { get; set; }
    public GameConsoleAppearance? GameConsoleAppearance { get; set; }
    public Dictionary<string, GameConsolePaint>? GameConsolePaints { get; set; }
    public List<string> GameQuickPins { get; set; } = new();
    public bool GameQuickHome { get; set; }
    public bool GameQuickWidgets { get; set; }
    public Dictionary<string, GameLaunchProfile> GameLaunchProfiles { get; set; } = new(StringComparer.Ordinal);
    public GameConsolePreset GameConsolePreset { get; set; } = GameConsolePreset.Balanced;
    public GameConsoleTelemetryOptions? GameConsoleTelemetry { get; set; }
    public bool ContinuousMonitoring { get; set; }
    public bool Clock { get; set; }
    public ClockPlacement ClockPlacement { get; set; }
    public bool ClockShowSeconds { get; set; }
    public bool ClockExpandDate { get; set; } = true;
    public DesktopClockFace ClockFace { get; set; }
    public int ClockSize { get; set; } = 100;
    public bool IslandEnabled { get; set; }
    public bool MobileEnabled { get; set; }
    // Installing Launcher must never silently resume the Messenger listener.
    // A user may opt into the phone remote separately for this edition.
    public bool LauncherPhoneEnabled { get; set; }
    public string MobileAddress { get; set; } = "";
    public string MobileAdapter { get; set; } = "";
    public List<MobileShortcut> MobileShortcuts { get; set; } = new();
    public List<MobilePanelCell>? MobilePortrait { get; set; }
    public List<MobilePanelCell>? MobileLandscape { get; set; }
    public int MobileUiScale { get; set; } = 100;
    MobileGridOptions mobilePortraitGrid = new(), mobileLandscapeGrid = new();
    public MobileGridOptions MobilePortraitGrid
    {
        get => mobilePortraitGrid;
        set => mobilePortraitGrid = value?.Normalize() ?? new();
    }
    public MobileGridOptions MobileLandscapeGrid
    {
        get => mobileLandscapeGrid;
        set => mobileLandscapeGrid = value?.Normalize() ?? new();
    }
    public MobileAppearance MobileLook { get; set; } = new();
    public string IslandName { get; set; } = "";
    public bool IslandOnHover { get; set; } = true;
    public bool IslandKeepMedia { get; set; } = true;
    public bool IslandPrioritizeCalls { get; set; } = true;
    public List<string> IslandChatPins { get; set; } = new();
    public bool IslandHideFullscreen { get; set; } = true;
    public IslandAnchor IslandAnchor { get; set; }
    public IslandSize IslandSize { get; set; }
    public string IslandNote { get; set; } = "";
    public string IslandHomeTab { get; set; } = "";
    public MenuWidget IslandPlayer { get; set; } = new() { Kind = MenuWidgetKind.Music };
    public List<string> IslandOrder { get; set; } = new();
    public List<string> HiddenIslandTabs { get; set; } = new();
    public List<MenuWidget> IslandWidgets { get; set; } = new();
    public bool CompactTaskbar { get; set; }
    public bool DockTopmost { get; set; } = true;
    public bool AutoHideDock { get; set; }
    public bool AutoHideTray { get; set; }
    public string DockSize { get; set; } = "compact";
    public int? DockScalePercent { get; set; }
    public int? MenuWidthPercent { get; set; }
    public int? MenuHeightPercent { get; set; }
    public bool DockEffects { get; set; }
    public DockMinimizeEffect MinimizeEffect { get; set; } = DockMinimizeEffect.Glide;
    public bool ShowRunningApps { get; set; } = true;
    public bool DockWindowPreviews { get; set; } = true;
    public FavoriteGameStyle GameStyle { get; set; }
    public CardShape AppCardShape { get; set; }
    public CardShape GameCardShape { get; set; } = CardShape.Wide;
    public List<string> RecentThemeColors { get; set; } = new();
    internal const string DefaultAccent = "#B8F4D6";
    public string Accent { get; set; } = DefaultAccent;
    public bool UseWindowsAccent { get; set; }
    public bool UseWindowsKey { get; set; } = true;
    public bool WinOnlyLauncher { get; set; }
    public bool OpenLauncherAtLogin { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public bool AutoInstallUpdates { get; set; }
    public string Hotkey { get; set; } = "Space";
    public uint Modifiers { get; set; } = 3;
    public string ChatHotkey { get; set; } = "M";
    public uint ChatHotkeyModifiers { get; set; } = 3;
    public double ChatWindowWidth { get; set; } = 1000;
    public double ChatWindowHeight { get; set; } = 680;
    public bool ChatSinglePane { get; set; }
    public bool CallNotifications { get; set; } = true;
    public bool CallNotificationsInFullscreen { get; set; }
    public double Opacity { get; set; } = 0.92;
    public bool DesktopLiquid { get; set; }
    public string ThemeBackground { get; set; } = "";
    public string ThemeButtons { get; set; } = "";
    public double ButtonOpacity { get; set; } = 1;
    public double DockOpacity { get; set; } = .96;
    public string MenuBackground { get; set; } = "satin";
    public string? BackgroundPath { get; set; }
    public List<Item> Pins { get; set; } = new()
    {
        new("Проводник", "explorer.exe"),
        new("Параметры", "ms-settings:"),
        new("Блокнот", "notepad.exe"),
        new("Калькулятор", "calculator:")
    };
    public List<Item>? Favorites { get; set; }
    public List<MenuWidget> FavoriteWidgets { get; set; } = new();
    public List<string> FavoriteTileOrder { get; set; } = new();
    public Dictionary<string, WorkspacePosition> FavoriteTilePositions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<DesktopMenuWidget> DesktopMenuWidgets { get; set; } = new();
    public List<MenuSection> Sections { get; set; } = new();
    public List<Item> HiddenItems { get; set; } = new();
    public List<DesktopPin> Desktop { get; set; } = new();
    public double ClockX { get; set; } = 32;
    public double ClockY { get; set; } = 32;
}

static class Catalog
{
    internal static string Data { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrbitLauncher");
    static string Settings => Path.Combine(Data, "settings.json");

    internal static void UseNetworkPreviewProfile() => Data = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrbitNetworkPreview");

    internal static void UseMobilePreviewProfile() => Data = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrbitMobilePreview");

    internal static void UseGamePreviewProfile() => Data = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrbitGamePreview");

    public static Preferences Load() => LoadFrom(Settings);

    internal static Preferences LoadFrom(string path)
    {
        try { return JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path)) ?? new(); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return new Preferences { UseWindowsAccent = true }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public static void Save(Preferences preferences)
    {
        Directory.CreateDirectory(Data);
        string temporary = Settings + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(preferences, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, Settings, true);
    }

    public static Item FromPath(string path)
    {
        var name = Directory.Exists(path) ? new DirectoryInfo(path).Name : Path.GetFileNameWithoutExtension(path);
        return new Item(string.IsNullOrWhiteSpace(name) ? path : name, path);
    }

    public static IReadOnlyList<Item> Apps()
    {
        var apps = new List<Item>();
        foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
        {
            var root = Environment.GetFolderPath(folder);
            if (!Directory.Exists(root)) continue;
            foreach (var path in Directory.EnumerateFiles(root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                if (Path.GetExtension(path).ToLowerInvariant() is ".lnk" or ".appref-ms" or ".url")
                    apps.Add(FromPath(path));
            }
        }

        object? shell = null;
        object? folderShell = null;
        object? entries = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!);
            folderShell = ((dynamic)shell!).NameSpace("shell:AppsFolder");
            entries = ((dynamic)folderShell!).Items();
            int count = ((dynamic)entries!).Count;
            for (int i = 0; i < count; i++)
            {
                dynamic entry = ((dynamic)entries!).Item(i);
                try
                {
                    string name = entry.Name;
                    string path = entry.Path;
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path))
                        apps.Add(new Item(name, "shell:AppsFolder\\" + path));
                }
                finally { Release(entry); }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        finally { Release(entries); Release(folderShell); Release(shell); }
        return apps.GroupBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => g.First()).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    static void Release(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
    }

    internal static string SteamRoot() => (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
        ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam"))
        .Replace('/', Path.DirectorySeparatorChar);

    // Pins saved in preferences contain a public launch URI, not a local install
    // path. Publish a complete snapshot after each scan. Dock painting only reads it.
    static volatile Dictionary<string, string?>? steamFolders;

    internal static string? SteamFolder(Item item, bool resolvePin = false)
    {
        const string prefix = "steam://rungameid/";
        if (!item.Target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !uint.TryParse(item.Target.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return null;
        var folders = steamFolders;
        if (folders == null && resolvePin && item.SteamInstallDirectory == null)
        {
            // An explicit launch may precede the first background scan.
            SteamGames();
            folders = steamFolders;
        }
        return folders != null && folders.TryGetValue(item.Target, out string? folder) ? folder : item.SteamInstallDirectory;
    }

    public static IReadOnlyList<Item> SteamGames()
    {
        string root = SteamRoot();
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
        foreach (var pair in Pairs(Read(Path.Combine(root, "steamapps", "libraryfolders.vdf"))))
        {
            bool libraryPath = pair.Depth == 2 && pair.Key.Equals("path", StringComparison.OrdinalIgnoreCase);
            bool legacyPath = pair.Depth == 1 && uint.TryParse(pair.Key, out _);
            if ((libraryPath || legacyPath) && Path.IsPathFullyQualified(pair.Value))
                libraries.Add(pair.Value);
        }

        var games = new Dictionary<uint, Item>();
        foreach (var library in libraries)
        {
            string manifests = Path.Combine(library, "steamapps");
            foreach (var file in ManifestFiles(manifests))
            {
                var fields = Pairs(Read(file)).Where(pair => pair.Depth == 1)
                    .GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
                if (!uint.TryParse(fields.GetValueOrDefault("appid"), NumberStyles.None, CultureInfo.InvariantCulture, out var appId) ||
                    appId is 0 or 1007 or 228980 || !fields.TryGetValue("name", out var name) ||
                    string.IsNullOrWhiteSpace(name)) continue;
                if (!int.TryParse(fields.GetValueOrDefault("StateFlags"), out int state) || (state & 4) == 0) continue;
                long.TryParse(fields.GetValueOrDefault("LastPlayed"), NumberStyles.None, CultureInfo.InvariantCulture, out long played);
                string? directory = fields.GetValueOrDefault("installdir");
                string? installed = directory is { Length: > 0 } && directory is not ("." or "..") &&
                    directory.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                    ? Path.Combine(manifests, "common", directory) : null;
                // After a move the old manifest can outlive the game folder. Probe folders only
                // for duplicates, and keep the latest play time even if it came from the old copy.
                if (games.TryGetValue(appId, out var prior))
                {
                    bool oldPresent = Directory.Exists(prior.SteamInstallDirectory);
                    bool newPresent = Directory.Exists(installed);
                    if (oldPresent == newPresent ? prior.LastPlayed >= played : oldPresent)
                    {
                        name = prior.Name;
                        installed = prior.SteamInstallDirectory;
                    }
                    played = Math.Max(played, prior.LastPlayed);
                }
                string id = appId.ToString(CultureInfo.InvariantCulture);
                games[appId] = new Item(name, "steam://rungameid/" + id, prior is null ? SteamCover(root, id) : prior.IconPath, played)
                    { SteamInstallDirectory = installed };
            }
        }

        steamFolders = games.Values.ToDictionary(g => g.Target, g => g.SteamInstallDirectory, StringComparer.OrdinalIgnoreCase);
        return games.Values.OrderByDescending(g => g.LastPlayed).ThenBy(g => g.Name).ToArray();
    }

    static string? SteamCover(string root, string id)
    {
        string cache = Path.Combine(root, "appcache", "librarycache");
        string folder = Path.Combine(cache, id);
        var known = new[]
        {
            Path.Combine(cache, id + "_header.jpg"),
            Path.Combine(folder, "library_header.jpg"),
            Path.Combine(folder, "header.jpg")
        };
        var cover = known.FirstOrDefault(File.Exists);
        if (cover is not null) return cover;
        try
        {
            foreach (var group in Directory.EnumerateDirectories(folder))
            {
                foreach (var name in new[] { "library_header.jpg", "header.jpg" })
                {
                    string path = Path.Combine(group, name);
                    if (File.Exists(path)) return path;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> SteamIcons = new(StringComparer.OrdinalIgnoreCase);

    public static string? SteamGameIcon(string target)
    {
        const string prefix = "steam://rungameid/";
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !uint.TryParse(target.AsSpan(prefix.Length), out uint id)) return null;
        if (SteamIcons.TryGetValue(target, out var saved) && File.Exists(saved)) return saved;

        string cache = Path.Combine(SteamRoot(), "appcache", "librarycache");
        string folder = Path.Combine(cache, id.ToString(CultureInfo.InvariantCulture));
        var direct = new[] { Path.Combine(cache, id + "_icon.jpg"), Path.Combine(folder, "icon.png") };
        try
        {
            var files = Directory.Exists(folder) ? Directory.EnumerateFiles(folder) : Enumerable.Empty<string>();
            foreach (string path in direct.Concat(files))
            {
                if (Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg") || !File.Exists(path))
                    continue;
                try
                {
                    using var image = System.Drawing.Image.FromFile(path);
                    if (image.Width == image.Height && image.Width is >= 24 and <= 256)
                        return SteamIcons[target] = path;
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or OutOfMemoryException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    static string Read(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    static string[] ManifestFiles(string directory)
    {
        try { return Directory.GetFiles(directory, "appmanifest_*.acf"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    static readonly Regex VdfTokens = new("""//[^\r\n]*|"(?:\\.|[^"\\])*"|[{}]|[^\s"{}]+""");
    static readonly Regex VdfEscapes = new("""\\([\\"])""");

    static IEnumerable<(int Depth, string Key, string Value)> Pairs(string content)
    {
        int depth = 0;
        string? key = null;
        foreach (Match match in VdfTokens.Matches(content))
        {
            string token = match.Value;
            if (token.StartsWith("//", StringComparison.Ordinal)) continue;
            if (token is "{" or "}")
            {
                depth += token == "{" ? 1 : -1;
                key = null;
                if (depth < 0) yield break;
                continue;
            }
            if (token[0] == '"') token = VdfEscapes.Replace(token[1..^1], "$1");
            if (key is null) key = token;
            else
            {
                yield return (depth, key, token);
                key = null;
            }
        }
    }

    public static void Launch(Item item) =>
        Process.Start(new ProcessStartInfo(item.Target) { UseShellExecute = true });

    internal static readonly IconMemoryCache Icons = new(32L * 1024 * 1024, 512);

    internal static string IconKey(Item item, int width, bool square) =>
        square ? $"square|{width}|{item.Target}" : item.IconPath is { } path ? $"art|{width}|{path}" : $"shell|{item.Target}";

    public static ImageSource? Icon(Item item, int decodeWidth = 144, bool square = false) =>
        ReadIcon(item, decodeWidth, square, false);

    internal static ImageSource? PhoneIcon(Item item) =>
        ReadIcon(item, 256, false, true);

    static ImageSource? ReadIcon(Item item, int decodeWidth, bool square, bool jumbo)
    {
        string key = (jumbo ? "phone|" : "") + IconKey(item, decodeWidth, square);
        if (Icons.TryGet(key, out var cached)) return cached;
        if (square) item = item with { IconPath = SteamGameIcon(item.Target) };
        ImageSource? result = null;
        try
        {
            if (item.IconPath is not null && File.Exists(item.IconPath))
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = decodeWidth;
                bitmap.UriSource = new Uri(item.IconPath);
                bitmap.EndInit();
                result = bitmap;
            }
            else
            {
                string iconTarget = item.Target;
                if (iconTarget.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
                {
                    result = ShellIcon(iconTarget, jumbo);
                }
                else
                {
                    if (!Path.IsPathRooted(iconTarget) && iconTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        iconTarget = iconTarget.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
                            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), iconTarget)
                            : Path.Combine(Environment.SystemDirectory, iconTarget);
                    if (File.Exists(iconTarget) || Directory.Exists(iconTarget)) result = ShellIcon(iconTarget, jumbo);
                }
            }
            result?.Freeze();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or COMException
            or UnauthorizedAccessException or InvalidOperationException or FormatException) { result = null; }
        Icons.Remember(key, result);
        return result;
    }

    static ImageSource? ShellIcon(string path, bool jumbo)
    {
        nint pidl = 0;
        try
        {
            if (SHParseDisplayName(path, 0, out pidl, 0, out _) != 0) return null;
            const uint ShellIconIndexFromPidl = 0x4000 | 0x0008;
            const uint TransparentIcon = 0x0001;
            nint images = SHGetFileInfo(pidl, 0, out var info, (uint)Marshal.SizeOf<ShellInfo>(), ShellIconIndexFromPidl);
            if (images == 0) return null;
            if (jumbo)
            {
                // The system index also addresses the 256px shell image list.
                var iid = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");
                if (SHGetImageList(4, ref iid, out var list) >= 0 && list != 0)
                {
                    try
                    {
                        nint large = ImageList_GetIcon(list, info.Index, TransparentIcon);
                        if (large != 0)
                        {
                            try
                            {
                                var bitmap = Imaging.CreateBitmapSourceFromHIcon(large, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                                if (MobilePanelIcons.Unpad(bitmap) is { } cropped) return cropped;
                            }
                            finally { DestroyIcon(large); }
                        }
                    }
                    finally { Marshal.Release(list); }
                }
            }
            nint icon = ImageList_GetIcon(images, info.Index, TransparentIcon);
            if (icon == 0) return null;
            try { return Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); }
            finally { DestroyIcon(icon); }
        }
        finally { if (pidl != 0) Marshal.FreeCoTaskMem(pidl); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShellInfo
    {
        public nint Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string Type;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHParseDisplayName(string name, nint context, out nint pidl, uint mask, out uint attributes);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern nint SHGetFileInfo(nint pidl, uint attributes, out ShellInfo info, uint size, uint flags);
    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int SHGetImageList(int size, ref Guid iid, out nint images);
    [DllImport("comctl32.dll")] static extern nint ImageList_GetIcon(nint images, int index, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);
}
