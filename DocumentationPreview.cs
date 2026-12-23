using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Orbit;

sealed partial class OrbitSession
{
    bool documentationPreview;
    string Ui(string normal, string english) => documentationPreview ? english : normal;

    void SetDocumentationPreview(string mode)
    {
        documentationPreview = true;
        var samples = new[]
        {
            new Item("Inkboard", "orbit-demo:inkboard"),
            new Item("Paperplane", "orbit-demo:paperplane"),
            new Item("Daybreak", "orbit-demo:daybreak"),
            new Item("Field Notes", "orbit-demo:field-notes"),
            new Item("Moon Atlas", "orbit-demo:moon-atlas"),
            new Item("Glasshouse", "orbit-demo:glasshouse")
        };
        settings.Pins.Clear();
        settings.Pins.AddRange(samples.Take(4));
        favorites.Clear();
        favorites.AddRange(samples.Skip(1).Take(4));
        settings.DockEffects = true;
        settings.DockScalePercent = 140;
        UpdateDockScale(1920);
        UpdateMenuSize(new System.Windows.Rect(0, 0, 1920, 1190), 1090);

        var studio = new MenuSection { Title = "Studio", Items = samples.Take(mode == "docs-workspace" ? 5 : 4).ToList() };
        settings.Sections.Add(studio);
        page = SectionPage(studio);

        if (mode is "docs-github" or "docs-github-compact")
        {
            studio.Widgets.Add(new MenuWidget { Kind = MenuWidgetKind.GitHub, Title = "GitHub", Content = "waypoint/studio",
                GitHubView = GitHubView.Issues, Columns = mode == "docs-github" ? 3 : 1, Rows = mode == "docs-github" ? 2 : 1 });
        }
        else if (mode is "docs-music" or "docs-music-queue")
        {
            bool queue = mode == "docs-music-queue";
            studio.Widgets.Add(new MenuWidget { Kind = queue ? MenuWidgetKind.AuraMusic : MenuWidgetKind.Music,
                Title = "Music", Columns = 2, Rows = queue ? 2 : 1,
                MusicLayout = queue ? MusicLayout.Queue : MusicLayout.Compact });
            var song = new MusicTrack(AuraMusicBridge.SourceId, "Aura", "Quiet Horizon", "Lake Survey", null,
                true, true, true, true, true, true, 94, 210, 1, DateTimeOffset.UtcNow);
            auraTrack = new AuraMusic("demo", song, new AuraVisual(Enumerable.Range(0, 36)
                .Select(index => .2 + .55 * Math.Pow(Math.Sin(index * .29 + .8), 2) * (1 - index / 54d)).ToArray(),
                "bars", "ocean", 1, true), "demo-track", true,
                new PlayerQueue(new[] { new QueueSong("Blue Hours", "Lake Survey"), new QueueSong("North Pier", "Slow Current") },
                    new[] { new QueueSong("Glass Tides", "Lake Survey"), new QueueSong("Distant Lantern", "Slow Current") }));
        }
        else if (mode == "docs-workspace")
        {
            var photo = new MenuWidget
            {
                Kind = MenuWidgetKind.Picture, Title = "Surface study", Content = Path.GetFullPath("Assets/Satin.png"),
                Columns = 2, Rows = 2, PictureFill = true, InAppGrid = true
            };
            var note = new MenuWidget
            {
                Kind = MenuWidgetKind.Note, Title = "Studio notes", Content = "Refine the color palette.\nPrepare the next prototype.",
                Columns = 2, InAppGrid = true
            };
            studio.Widgets.AddRange(new[] { photo, note });
            studio.TileOrder.AddRange(new[] { AppTile(samples[0]), WidgetTile(photo), AppTile(samples[1]), AppTile(samples[2]),
                WidgetTile(note), AppTile(samples[3]), AppTile(samples[4]) });
        }
        else
        {
            var metrics = new[]
            {
                (WidgetMetric.Gpu, "GPU load", 42d, "#B8F4D6"),
                (WidgetMetric.Cpu, "Processor load", 28d, "#ACD7FF"),
                (WidgetMetric.DiskRead, "Disk read", 25d, "#CFBDFF"),
                (WidgetMetric.Download, "Download", 73d, "#FFC6AF")
            };
            int index = 0;
            foreach (var (metric, title, value, color) in metrics)
            {
                var widget = new MenuWidget
                {
                    Kind = MenuWidgetKind.System, Metric = metric, Title = title, View = WidgetView.Chart, Color = color,
                    Columns = 2, HistoryMinutes = 1, IntervalSeconds = 2
                };
                studio.Widgets.Add(widget);
                MonitorFor(widget).SetPreviewHistory(Enumerable.Range(0, 30)
                    .Select(point => value * (.48 + .24 * Math.Sin(point * .26 + index) + .17 * Math.Sin(point * .71))).ToArray());
                index++;
            }
        }
    }
}
