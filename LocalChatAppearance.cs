using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using static Orbit.Visuals;

namespace Orbit;

// Shared by the directory, conversation header and nearby contacts. Keep the
// actual palette brushes on the elements so open chats follow theme changes.
static class LocalChatAppearance
{
    // Frozen once for the whole application. Keep the same hue for each
    // person across the transcript, the directory and the members popover.
    static readonly (Brush Tile, Brush Ink)[] swatches =
    [
        Swatch("#628DF9", "#3635A5", "#9FC7FF"), Swatch("#F78854", "#AF2C61", "#FFB998"),
        Swatch("#18B099", "#14557E", "#81E6D0"), Swatch("#F15A93", "#93275E", "#FFABD1"),
        Swatch("#9672F6", "#4734A0", "#C8B2FF"), Swatch("#3DACE9", "#284095", "#94DEFF"),
        Swatch("#C578EE", "#71329D", "#DCB4FF"), Swatch("#6FAE62", "#196446", "#BCE4A6")
    ];

    static (Brush, Brush) Swatch(string top, string bottom, string tint)
    {
        var color = Brush(top).Color;
        var fill = new RadialGradientBrush
        {
            Center = new Point(.23, .05), GradientOrigin = new Point(.23, .05), RadiusX = 1.06, RadiusY = 1.1,
            GradientStops = {
                new(Mix(color, Colors.White, .42), 0), new(color, .32), new(Brush(bottom).Color, 1)
            }
        };
        fill.Freeze();
        return (fill, Chrome(ThemeTone.Data,tint));
    }

    static Color Mix(Color a, Color b, double amount)
    {
        byte Channel(byte x, byte y) => (byte)Math.Round(x + (y - x) * amount);
        return Color.FromRgb(Channel(a.R, b.R), Channel(a.G, b.G), Channel(a.B, b.B));
    }

    // Share one set of paints across the whole transcript, including a live
    // theme switch. There are no bindings or event handlers per message.
    static readonly SolidColorBrush incoming = new(), receipt = new();
    static readonly LinearGradientBrush outgoingFill = new(Colors.Transparent, Colors.Transparent, 30);
    static readonly LinearGradientBrush groups = new(Colors.Transparent, Colors.Transparent, 65);
    static readonly RadialGradientBrush planet = new()
    {
        Center = new Point(.24,.08), GradientOrigin = new Point(.22,.06), RadiusX = .92, RadiusY = 1.05,
        GradientStops = { new(Colors.White,0), new(Colors.Transparent,.36), new(Colors.Transparent,.84), new(Colors.Transparent,1) }
    };

    static LocalChatAppearance()
    {
        Paint();
        OrbitPalette.Changed += Paint;
    }

    static void Paint()
    {
        Color accent = OrbitPalette.Accent.Color;
        Color surface = Chrome(ThemeTone.Surface, "#273451").Color;
        bool light = OrbitPalette.IsLight;
        Color limit = light ? Colors.White : Colors.Black;
        Color ink = ((SolidColorBrush)Text).Color, detail = ((SolidColorBrush)Muted).Color;
        Color Tint(Color tone)
        {
            for (int step=0; step<20; step++)
            {
                Color value = Mix(tone, limit, step*.05);
                if (OrbitPalette.Contrast(value, ink) >= 5 && OrbitPalette.Contrast(value, detail) >= 4.5)
                    return value;
            }
            return limit;
        }
        incoming.Color = Tint(light ? Mix(surface, Colors.White, .88) : Mix(surface, ink, .065));
        // Preserve the hue of pastel accents as we darken them behind white text.
        int peak = Math.Max(accent.R, Math.Max(accent.G, accent.B));
        byte Deepen(byte c) => (byte)Math.Max(0, c - (peak - c) * .8);
        Color tint = light ? accent : Color.FromRgb(Deepen(accent.R), Deepen(accent.G), Deepen(accent.B));
        outgoingFill.GradientStops[0].Color = Tint(Mix(surface, tint, light ? .28 : .45));
        outgoingFill.GradientStops[1].Color = Tint(Mix(surface, tint, light ? .19 : .31));
        receipt.Color = OrbitPalette.ReadableDataColor(accent, outgoingFill.GradientStops[0].Color, light);
        groups.GradientStops[0].Color = Mix(accent, Colors.White, light ? .05 : .28);
        groups.GradientStops[1].Color = Mix(accent, Colors.Black, light ? .18 : .08);
        planet.GradientStops[1].Color = Mix(accent, Colors.White, .24);
        planet.GradientStops[2].Color = Mix(accent, Color.FromRgb(48, 23, 126), .66);
        planet.GradientStops[3].Color = Mix(accent, Color.FromRgb(18, 12, 72), .76);
    }

    static int Hue(string name)
    {
        uint hash=2166136261;
        foreach (char c in name) hash=unchecked((hash ^ c)*16777619);
        // Avoid indexing on only the lowest bits of a UTF-16 name.
        hash=unchecked((hash ^ (hash>>16))*16777619u);
        return (int)(((ulong)hash * (uint)swatches.Length)>>32);
    }

    internal static Brush SenderInk(string name) =>
        SystemParameters.HighContrast ? SystemColors.WindowTextBrush : swatches[Hue(name)].Ink;

    internal static string MemberCount(int count)
    {
        string form = (count % 100) is >=11 and <=14 ? "участников" : (count % 10) switch
        {
            1 => "участник", 2 or 3 or 4 => "участника", _ => "участников"
        };
        return $"{count} {form}";
    }

    internal static Grid Avatar(string name, bool group, bool online, double size = 38,
        string? peer = null, string? linked = null)
    {
        var badge = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0), IsHitTestVisible = false };
        bool contrast = SystemParameters.HighContrast;
        var fill = contrast ? SystemColors.HighlightBrush : group ? groups : swatches[Hue(name)].Tile;
        var ink = contrast ? SystemColors.HighlightTextBrush : group ? Dark : Brushes.White;
        var circle = Panel(fill, group ? size*.36 : size / 2);
        var mark = group || string.IsNullOrWhiteSpace(name)
            ? Glyph(group ? "\uE716" : "\uE77B", size * .49, ink)
            : Label(StringInfo.GetNextTextElement(name).ToUpperInvariant(), size * .425, ink, true);
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        mark.TextTrimming = TextTrimming.CharacterEllipsis;
        circle.Child = mark;
        if (!group && peer != null) ChatAvatars.Bind(circle, peer, linked);
        badge.Children.Add(circle);
        if (online)
        {
            double diameter = Math.Clamp(Math.Round(size*.3), 9, 14);
            var dot = Panel(Chrome(ThemeTone.Data, "#59DEA8"), diameter / 2, default, Chrome(ThemeTone.Window, "#182137"));
            dot.Width = dot.Height = diameter;
            dot.BorderThickness = new Thickness(2);
            dot.HorizontalAlignment = HorizontalAlignment.Right;
            dot.VerticalAlignment = VerticalAlignment.Bottom;
            badge.Children.Add(dot);
        }
        return badge;
    }

    // Use the original text so the clipboard never includes wrapping, sender,
    // timestamps, delivery state or the local path of an attachment.
    internal static ContextMenu MessageMenu(string text, Action<string> onError)
    {
        var menu = new ContextMenu();
        OrbitSession.AddMenu(menu, "Копировать текст", () =>
        {
            try { Clipboard.SetText(text); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
            {
                onError("Буфер обмена недоступен. Попробуйте ещё раз.");
            }
        });
        return menu;
    }

    internal static Border Bubble(bool outgoing, bool attachment = false)
    {
        bool contrast = SystemParameters.HighContrast;
        Brush fill = contrast ? SystemColors.WindowBrush : outgoing ? outgoingFill : incoming;
        var card = Panel(fill, 18, attachment ? new Thickness(14, 11, 14, 10) : new Thickness(14, 9, 14, 8),
            contrast ? SystemColors.WindowTextBrush : null);
        card.CornerRadius = outgoing ? new CornerRadius(18, 18, 5, 18) : new CornerRadius(18, 18, 18, 5);
        card.HorizontalAlignment = outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        card.MaxWidth = attachment ? 410 : 470;
        card.Margin = outgoing ? new Thickness(24, 0, 0, 8) : new Thickness(0, 0, 24, 8);
        return card;
    }

    internal static Border WithSender(Border bubble,string name)
    {
        // Keep the search target at the row level, including the avatar.
        var row = new Border { HorizontalAlignment = HorizontalAlignment.Left, Margin = bubble.Margin,
            Tag = bubble.Tag, CornerRadius = new CornerRadius(18), ContextMenu = bubble.ContextMenu };
        bubble.Tag=null;
        bubble.ContextMenu=null;
        var avatar = Avatar(name,false,false,31);
        avatar.Margin = new Thickness(0,0,8,2);
        avatar.VerticalAlignment = VerticalAlignment.Bottom;
        bubble.Margin = default;
        row.Child = new DockPanel { Children = { avatar,bubble } };
        return row;
    }

    internal static FrameworkElement Receipt()
    {
        var marks = new System.Windows.Shapes.Path
        {
            Data = receiptShape, Width = 16, Height = 10, Stretch = Stretch.Uniform,
            Stroke = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : receipt,
            StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6,1,1,0),
            ToolTip = "Доставлено"
        };
        AutomationProperties.SetName(marks,"Доставлено");
        return marks;
    }

    static readonly Geometry receiptShape = Geometry.Parse("M1,5 L4,8 11,1 M7.5,6 L9.5,8 16.5,1");

    internal static Grid Day(DateTime date)
    {
        string caption = date == DateTime.Today ? "Сегодня" : date == DateTime.Today.AddDays(-1) ? "Вчера"
            : date.ToString(date.Year == DateTime.Today.Year ? "d MMMM" : "d MMMM yyyy",
                CultureInfo.GetCultureInfo("ru-RU"));
        var ribbon = new Grid { Margin = new Thickness(6, 8, 6, 13), HorizontalAlignment = HorizontalAlignment.Center };
        var datePill = Panel(Chrome(ThemeTone.Edge,"#19778EAF"), 13, new Thickness(13,4,13,5));
        datePill.Child = Label(caption, 12, Muted, true);
        ribbon.Children.Add(datePill);
        return ribbon;
    }

    internal static StackPanel Start(Action? internet, Action enterCode, Action nearby, bool lan, bool narrow)
    {
        var choices = new StackPanel { MaxWidth = 346, Margin = new Thickness(narrow ? 2 : 10, 4, narrow ? 2 : 10, 12) };
        if (!narrow)
        {
            choices.Children.Add(OrbitArt());
            var title = Label("Начните общение", 25, Text, true);
            title.TextAlignment = TextAlignment.Center;
            title.TextWrapping = TextWrapping.Wrap;
            title.Margin = new Thickness(0, 3, 0, 7);
            choices.Children.Add(title);
            var intro = Label("Переписывайтесь, звоните и делитесь экраном с друзьями.", 14, Muted);
            intro.MaxWidth = 231;
            intro.LineHeight = 20;
            intro.TextAlignment = TextAlignment.Center;
            intro.TextWrapping = TextWrapping.Wrap;
            intro.Margin = new Thickness(8, 0, 8, 15);
            choices.Children.Add(intro);
        }
        void Route(string glyph, string title, string detail, Action choose, bool primary = false, string? action = null)
        {
            var ink = primary ? Dark : Text;
            var line = new DockPanel();
            var symbol = Glyph(glyph, 19, primary ? Dark : OrbitPalette.Accent);
            symbol.Width = 24;
            symbol.Margin = new Thickness(0,0,12,0);
            line.Children.Add(symbol);
            var next = Glyph(primary ? "\uE72A" : "\uE76C", primary ? 16 : 11, primary ? ink : Muted);
            next.Margin = new Thickness(10,0,1,0);
            DockPanel.SetDock(next, Dock.Right);
            line.Children.Add(next);
            var caption = Label(title, 14.5, ink, true);
            caption.TextWrapping = TextWrapping.Wrap;
            var hint = Label(detail, 12.5, primary ? ink : Muted);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0,1,0,0);
            line.Children.Add(new StackPanel { VerticalAlignment=VerticalAlignment.Center, Children={caption,hint} });
            var item = Button(line, choose, primary ? OrbitPalette.Accent : Chrome(ThemeTone.Control,"#A4415071"),
                new Thickness(16,narrow ? 8 : 11,16,narrow ? 8 : 11));
            item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            item.Margin = new Thickness(0,8,0,0);
            AutomationProperties.SetName(item, action ?? title);
            AutomationProperties.SetHelpText(item, detail);
            choices.Children.Add(item);
        }
        if (internet != null) Route("\uE8FA", "Пригласить друга", "Связаться через интернет без VPN", internet, true, "Через интернет");
        Route("\uE8C8", "Ввести код", "Принять приглашение друга", enterCode, internet == null);
        Route("\uE701", "Контакты рядом",
            lan ? "Найти друзей в локальной сети" : "Включить поиск в локальной сети", nearby);
        return choices;
    }

    // A speech bubble with a planetary ring. Draw at logical coordinates and
    // let the viewbox scale for small panels and fractional Windows DPI.
    static Viewbox OrbitArt()
    {
        var sky = new Canvas { Width=280, Height=158, IsHitTestVisible=false };
        void Shape(string path, Brush? fill, Brush? stroke=null, double width=1, double opacity=1) =>
            sky.Children.Add(new System.Windows.Shapes.Path
            {
                Data=Geometry.Parse(path), Fill=fill, Stroke=stroke, StrokeThickness=width,
                StrokeLineJoin=PenLineJoin.Round, StrokeStartLineCap=PenLineCap.Round,
                StrokeEndLineCap=PenLineCap.Round, Opacity=opacity
            });
        void Dot(double x, double y, double radius, Brush color, double opacity=1)
        {
            var disk=new Ellipse { Width=radius*2, Height=radius*2, Fill=color, Opacity=opacity };
            Canvas.SetLeft(disk,x-radius);
            Canvas.SetTop(disk,y-radius);
            sky.Children.Add(disk);
        }
        var accent=OrbitPalette.Accent;
        var ring=Chrome(ThemeTone.Glow, "#ADBCFF");
        Shape("M15,116 A131,43 -17 1 1 265,42 A131,43 -17 1 1 15,116",null,accent,1,.13);
        Shape("M33,112 C7,64 246,-8 247,44",null,accent,2,.56);
        Shape("M70,12 Q71,20 78,21 Q71,22 70,30 Q69,22 62,21 Q69,20 70,12 Z",accent);
        Shape("M218,102 Q220,114 230,116 Q220,118 218,130 Q216,118 206,116 Q216,114 218,102 Z",accent);
        Dot(93,38,2.4,ring,.7);
        Dot(182,13,2,accent,.65);
        Dot(246,93,2,accent,.55);
        Dot(47,64,3,accent,.64);
        Dot(144,144,2.4,ring,.9);
        Dot(60,139,1.8,ring,.55);
        Dot(220,28,10,planet);
        Shape("M88,72 C88,42 110,21 140,21 C170,21 192,42 192,72 C192,102 169,124 140,124 "+
            "C130,124 124,122 117,119 Q107,125 94,125 Q90,125 92,121 Q99,111 100,105 Q88,91 88,72 Z",
            planet, Brush("#51FFFFFF"),1.2);
        Shape("M100,53 Q111,30 138,28", null, Brush("#94FFFFFF"), 2.4);
        var shade = Brush("#461E1442");
        foreach (int x in new[] {120,140,160})
        {
            Dot(x,73,5.3,shade);
            Dot(x,71,5.1,Brushes.White);
        }
        const string front="M33,112 C44,145 248,84 247,44";
        Shape(front,null,accent,8,.13);
        Shape(front,null,ring,2.6);
        Shape("M98,115 Q162,106 207,79",null,Brush("#D2FFFFFF"),1.4);
        Dot(69,121,13,planet);
        return new Viewbox { Child=sky, Stretch=Stretch.Uniform, MaxWidth=280, MaxHeight=158,
            HorizontalAlignment=HorizontalAlignment.Center, IsHitTestVisible=false };
    }

    internal static FrameworkElement Empty(string symbol, string title, string hint)
    {
        var box = new StackPanel { MaxWidth = 325, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 10, 12, 10) };
        var icon = Panel(Chrome(ThemeTone.Edge, "#1F7D9BD0"), 28);
        icon.Width = icon.Height = 56;
        icon.Child = Glyph(symbol, 25, OrbitPalette.Accent);
        box.Children.Add(icon);
        var heading = Label(title, 20, Text, true);
        heading.Margin = new Thickness(0, 12, 0, 4);
        heading.TextAlignment = TextAlignment.Center;
        heading.TextWrapping = TextWrapping.Wrap;
        box.Children.Add(heading);
        var explanation = Label(hint, 14, Muted);
        explanation.TextAlignment = TextAlignment.Center;
        explanation.TextWrapping = TextWrapping.Wrap;
        explanation.LineHeight = 21;
        box.Children.Add(explanation);
        return box;
    }
}
