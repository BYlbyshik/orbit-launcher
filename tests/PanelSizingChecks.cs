using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed partial class OrbitSession
{
    readonly MobileShortcut[] sizingTiles = Enumerable.Range(1, 36)
        .Select(i => new MobileShortcut(Guid.NewGuid(), new Item($"Луна {i:D2}", "fixture-panel-" + i + ".exe"))).ToArray();

    void PublishTestPanel(MobileHost host, int scale, bool changed = false)
    {
        var tiles = sizingTiles.ToArray();
        if (changed) tiles[^1] = tiles[^1] with { App = new Item("Зенит", tiles[^1].App.Target) };
        host.UpdateShortcuts(tiles, scale: scale);
    }

    static void CheckPanelFields()
    {
        static void Require(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Panel grid: " + step);
        }

        // Match MobileGridChecks.java after subtracting the standard header and insets.
        var wide = new MobileViewport(852, 399, 160, 0);
        var original = wide.Grid(true, 100, false, new());
        Require(original.Columns == 6 && original.PitchX == original.PitchY, "legacy layout");
        var dense = wide.Grid(true, 100, false, new(10, 4, 75));
        Require(dense == new MobileViewport.GridSize(10, 83, 84, 4), "dense layout");
        var narrow = new MobileViewport(338, 311, 160, 0);
        var limited = narrow.Grid(false, 100, false, new(12, 12, 65));
        Require(limited == new MobileViewport.GridSize(5, 61, 56, 4), "minimum touch area");
        Require(narrow.Grid(false, 100, true, new(2, 2)).PitchY == 90, "music footer");
        var prefs = System.Text.Json.JsonSerializer.Deserialize<Preferences>(
            """{"MobilePortraitGrid":null,"MobileLandscapeGrid":{"Columns":1,"Rows":40,"IconScale":5}}""")!;
        Require(prefs.MobilePortraitGrid == new MobileGridOptions() &&
            prefs.MobileLandscapeGrid == new MobileGridOptions(2, 12, 65), "safe preferences");
        var layout = new MobileBoardPlacement(12);
        Require(layout.Add(2, 2) == new MobileBoardPlacement.Slot(0, 0, 2, 2), "large app");
        for (int i = 2; i < 12; i++)
            Require(layout.Add(1, 1) == new MobileBoardPlacement.Slot(i, 0, 1, 1), "12 columns");
        Require(layout.Add(2, 1) == new MobileBoardPlacement.Slot(2, 1, 2, 1), "mixed spans");
    }

    async Task CheckMeasuredPanel(MobileHost host, Guid id, CancellationToken token)
    {
        static void Check(bool success, string label)
        {
            if (!success) throw new InvalidOperationException("Panel size: " + label);
        }
        async Task Wait(Func<bool> ready, string checkpoint)
        {
            File.WriteAllText("stage", checkpoint);
            while (!ready())
            {
                if (File.Exists("cancel")) throw new Exception("Aborted at " + checkpoint);
                await Task.Delay(70, token);
            }
        }
        Task Marker(string label) => Wait(() => File.Exists(label), label);
        static void Mark(string label, string value = "ok") => File.WriteAllText(label, value);
        var board = new MobileBoardPreview(560, _ => { }) { Computer = "Полюс" };
        var apps = sizingTiles.ToDictionary(tile => tile.Id, tile => tile.App);
        var layout = sizingTiles.Select(tile => new MobilePanelCell(tile.Id)).ToArray();
        var area = new Size(800, 560);
        ScrollViewer Render(bool wide, int scale)
        {
            board.Render(wide, layout, apps, scale);
            board.Measure(area);
            board.Arrange(new Rect(area));
            board.UpdateLayout();
            T Find<T>(DependencyObject root) where T : DependencyObject
            {
                if (root is T result) return result;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                    if (Find<T>(VisualTreeHelper.GetChild(root, i)) is { } match) return match;
                return null!;
            }
            return Find<ScrollViewer>(board) ?? throw new Exception("Missing preview");
        }
        async Task Capture(string title, bool wide, int scale)
        {
            await Wait(() => host.PreviewDevices().SingleOrDefault()?.Screen(wide) != null, title);
            board.Phone = host.PreviewDevices().Single();
            var view = board.Phone.Screen(wide)!;
            Check(view.LocalScale == 0, "unexpected size override");
            var scroll = Render(wide, scale);
            var first = (FrameworkElement)((Canvas)scroll.Content).Children[0];
            Check(first.ActualHeight > 0 && first.ActualWidth == first.ActualHeight, "not square");
            int px = (int)Math.Round(first.ActualWidth * view.DensityDpi / 160d);
            int columns = view.Columns(wide, scale);
            var bitmap = new RenderTargetBitmap(800, 560, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(board);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(title + ".png")) png.Save(file);
            Console.WriteLine($"{title}: {view.Width}x{view.Height}, density {view.DensityDpi}, {scale}%, {columns} columns, {px}px tile");
            Mark(title, $"{columns} {px}");
        }

        CheckPanelFields();
        Check(MobileViewport.Read(0, 800, 240, 0) == null && MobileViewport.Read(320, 700, 0, 0) == null &&
            MobileViewport.Read(100000, 700, 160, 0) == null && MobileViewport.Read(320, 700, 160, -42) == null,
            "invalid geometry accepted");
        Check(new MobileViewport(915, 1600, 320, 0).Columns(false, 100) == 3 &&
            new MobileViewport(916, 1600, 320, 0).Columns(false, 100) == 4 &&
            new MobileViewport(916, 1600, 320, 125).Columns(false, 100) == 3, "column boundary or override");
        await Capture("preview-tall", false, 125);
        await Marker("scroll-down");
        PublishTestPanel(host, 125, true);
        await Marker("now-wide");
        await Capture("preview-wide", true, 125);
        await Marker("reset-scale");
        PublishTestPanel(host, 100);
        await Capture("preview-reset", true, 100);
        var portrait = Render(false, 125);
        portrait.ScrollToVerticalOffset(232);
        board.UpdateLayout();
        var same = Render(false, 125);
        Check(Math.Abs(same.VerticalOffset - 232) <= 1, "scroll after edit: " + same.VerticalOffset);
        var other = Render(true, 100);
        other.ScrollToVerticalOffset(95);
        board.UpdateLayout();
        Check(Math.Abs(Render(false, 125).VerticalOffset - 232) <= 1 &&
            Math.Abs(Render(true, 100).VerticalOffset - 95) <= 1, "orientation offsets");
        await Marker("revoke");
        host.Revoke(id);
        Check(host.PreviewDevices().Length == 0, "revoked geometry retained");
        Console.WriteLine("Panel sizes, scroll restoration, local override, bad metrics and device revocation passed.");
        Mark("passed");
    }
}
