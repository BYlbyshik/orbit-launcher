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
