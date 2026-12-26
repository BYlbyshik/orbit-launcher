using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Orbit;

// Local-only keys share the existing shortcut store. The separator cannot occur in a Windows path.
// Only an opaque shortcut ID and the tile's presentation are published to a phone.
static class MobileImLauncher
{
    const string Prefix = "ImLauncher|";
    internal static bool Reserved(Item item) => item.Target.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
    internal static string Key(ImLauncherTarget target) => $"{Prefix}{target.Action}|{target.Id:D}";

    internal static string? ActionOf(Item item)
    {
        if (!Reserved(item)) return null;
        var parts = item.Target.Split('|');
        return parts.Length == 3 && parts[1] is "launch" or "join" or "host" &&
            Guid.TryParseExact(parts[2], "D", out var id) && id != Guid.Empty ? parts[1] : null;
    }

    internal static Item Tile(ImLauncherTarget target)
    {
        string action = target.Action switch
        {
            "launch" => "Сборка", "join" => "Вход", "host" => "Свой сервер",
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        return new Item(action + " · " + target.Name, Key(target));
    }

    internal static string Title(Item item)
    {
        int split = item.Name.IndexOf(" · ", StringComparison.Ordinal);
        return Reserved(item) && split >= 0 ? item.Name[(split + 3)..] : item.Name;
    }

    internal static string Badge(Item item) => ActionOf(item) switch
    {
        "launch" => "Сборка", "join" => "Войти", "host" => "Свой сервер", _ => ""
    };

    internal static ImLauncherTarget? Resolve(Item item, ImLauncherCatalog? catalog) =>
        catalog == null || ActionOf(item) == null ? null :
            ImLauncherIntegration.Targets(catalog).FirstOrDefault(t => Key(t) == item.Target);

    internal static GameConsoleEntry Entry(ImLauncherTarget target) =>
        new(target.Action + "/" + target.Id, target.Name, target.Detail, GameConsoleKind.Packs, Target: target);

    // Reuse a single immutable drawing for each action on both the preview and the transmitted PNG.
    static readonly Dictionary<string, ImageSource> emblems = new();
    internal static ImageSource? Icon(Item item)
    {
        if (!Reserved(item)) return Catalog.Icon(item, 56);
        if (ActionOf(item) is not { } action) return null;
        if (emblems.TryGetValue(action, out var saved)) return saved;
        var (light, dark) = action switch
        {
            "join" => ("#56D5EB", "#2452BE"),
            "host" => ("#C694FF", "#6343BB"),
            _ => ("#50D5A1", "#126B65")
        };
        var shape = new DrawingGroup();
        using (var draw = shape.Open())
        {
            var surface = new LinearGradientBrush(Visuals.Brush(light).Color, Visuals.Brush(dark).Color, 58);
            draw.DrawRoundedRectangle(surface, null, new Rect(0, 0, 56, 56), 15, 15);
            var stroke = new Pen(Brushes.White, 3) { StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            if (action == "host")
            {
                foreach (double y in new[] { 13d, 31d })
                {
                    draw.DrawRoundedRectangle(null, stroke, new Rect(12, y, 32, 12), 4, 4);
                    draw.DrawEllipse(Brushes.White, null, new Point(19, y + 6), 2, 2);
                    draw.DrawLine(stroke, new Point(30, y + 6), new Point(37, y + 6));
                }
            }
            else
            {
                var outline = Geometry.Parse(action == "join"
                    ? "M27,12 L39,12 Q44,12 44,17 L44,39 Q44,44 39,44 L27,44 M11,28 L33,28 M24,19 L33,28 L24,37"
                    : "M28,10 L44,19 L44,37 L28,46 L12,37 L12,19 Z M12,19 L28,28 L44,19 M28,28 L28,46 M20,15 L36,24");
                draw.DrawGeometry(null, stroke, outline);
            }
        }
        var image = new DrawingImage(shape);
        image.Freeze();
        return emblems[action] = image;
    }
}
