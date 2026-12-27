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
    // Frozen once for the whole application. The same name gets the same
    // hue in the thread, the directory, and the members popover.
    static readonly (Brush Tile, Brush Ink)[] swatches =
    [
        Swatch("#678EF4", "#304CA5", "#9FC7FF"), Swatch("#F09A63", "#A63852", "#FFB998"),
        Swatch("#39BCA8", "#135C76", "#81E6D0"), Swatch("#EA769D", "#973469", "#FFABD1"),
        Swatch("#9E87F5", "#5A399F", "#C8B2FF"), Swatch("#4CB6EA", "#31599A", "#94DEFF"),
        Swatch("#AF87EB", "#753C98", "#DCB4FF"), Swatch("#76AB70", "#2B6052", "#BCE4A6")
    ];

    static (Brush, Brush) Swatch(string top, string bottom, string tint)
    {
        var fill = new LinearGradientBrush(Brush(top).Color, Brush(bottom).Color, 62);
        fill.Freeze();
        return (fill, Chrome(ThemeTone.Data,tint));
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

    internal static Grid Avatar(string name, bool group, bool online, double size = 38)
    {
        var badge = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0), IsHitTestVisible = false };
        bool contrast = SystemParameters.HighContrast;
        var fill = contrast ? SystemColors.HighlightBrush : group ? OrbitPalette.Accent : swatches[Hue(name)].Tile;
        var ink = contrast ? SystemColors.HighlightTextBrush : group ? Dark : Brushes.White;
        var circle = Panel(fill, group ? size*.35 : size / 2, stroke:Chrome(ThemeTone.Text, "#36FFFFFF"));
        var mark = group || string.IsNullOrWhiteSpace(name)
            ? Glyph(group ? "\uE716" : "\uE77B", size * .49, ink)
            : Label(StringInfo.GetNextTextElement(name).ToUpperInvariant(), size * .425, ink, true);
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        mark.TextTrimming = TextTrimming.CharacterEllipsis;
        circle.Child = mark;
        badge.Children.Add(circle);
        if (online)
        {
            var dot = Panel(Chrome(ThemeTone.Data, "#61D8AF"), 6, default, Chrome(ThemeTone.Window, "#182137"));
            dot.Width = dot.Height = 12;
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
        var fill = outgoing ? OrbitGlass.Surface(true) : Chrome(ThemeTone.Inset, "#BB1B2740");
        var card = Panel(fill, 18, attachment ? new Thickness(13, 11, 13, 10) : new Thickness(14, 9, 14, 8),
            outgoing ? Chrome(ThemeTone.Edge, "#365C7494") : Chrome(ThemeTone.Edge, "#1E4F6483"));
        card.CornerRadius = outgoing ? new CornerRadius(18, 18, 6, 18) : new CornerRadius(18, 18, 18, 6);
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
            Data = receiptShape, Width = 17, Height = 10, Stretch = Stretch.Uniform,
            Stroke = OrbitPalette.Accent, StrokeThickness = 1.5, StrokeStartLineCap = PenLineCap.Round,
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
        var ribbon = new Grid { Margin = new Thickness(6, 6, 6, 12) };
        ribbon.ColumnDefinitions.Add(new ColumnDefinition());
        ribbon.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ribbon.ColumnDefinitions.Add(new ColumnDefinition());
        void LineAt(int column)
        {
            var line = new Border { Background = Chrome(ThemeTone.Edge, "#30587595"),
                VerticalAlignment = VerticalAlignment.Center, Height = 1 };
            Grid.SetColumn(line, column);
            ribbon.Children.Add(line);
        }
        LineAt(0);
        LineAt(2);
        var datePill = Panel(Chrome(ThemeTone.Inset,"#8C1D263E"), 12, new Thickness(12,3,12,4));
        datePill.Child = Label(caption, 11.5, Muted, true);
        datePill.Margin = new Thickness(10, 0, 10, 0);
        Grid.SetColumn(datePill, 1);
        ribbon.Children.Add(datePill);
        return ribbon;
    }

    internal static StackPanel Start(Action? internet, Action enterCode, Action nearby, bool lan, bool narrow)
    {
        var choices = new StackPanel { MaxWidth = 390, Margin = new Thickness(narrow ? 2 : 8, 4, narrow ? 2 : 8, 8) };
        if (!narrow)
            choices.Children.Add(Empty("\uE8BD", "Начните беседу",
                "Добавьте друга, чтобы переписываться, звонить и показывать экран."));
        void Route(string glyph, string title, string detail, Action choose, bool primary = false)
        {
            var line = new DockPanel();
            var symbol = Panel(primary ? OrbitPalette.Accent : OrbitGlass.Surface(true), 13);
            symbol.Width = symbol.Height = narrow ? 34 : 40;
            symbol.Margin = new Thickness(0,0,12,0);
            symbol.VerticalAlignment = VerticalAlignment.Center;
            symbol.Child = Glyph(glyph, 17, primary ? Dark : OrbitPalette.Accent);
            line.Children.Add(symbol);
            var next = Glyph("\uE76C", 12, Muted);
            next.Margin = new Thickness(10,0,1,0);
            DockPanel.SetDock(next, Dock.Right);
            line.Children.Add(next);
            var caption = Label(title, 14, Text, true);
            var hint = Label(detail, 12, Muted);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0,2,0,0);
            line.Children.Add(new StackPanel { VerticalAlignment=VerticalAlignment.Center, Children={caption,hint} });
            var item = Button(line, choose, primary ? OrbitGlass.Surface(true) : OrbitGlass.Surface(), new Thickness(12,10,14,10));
            item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            item.BorderBrush = OrbitGlass.Rim();
            item.Margin = new Thickness(0,6,0,0);
            AutomationProperties.SetName(item, title);
            AutomationProperties.SetHelpText(item, detail);
            choices.Children.Add(item);
        }
        if (internet != null) Route("\uE968", "Через интернет", "Создать приглашение Orbit без VPN", internet, true);
        Route("\uE8C8", "Ввести код", "Код друга или приглашение Orbit", enterCode, internet == null);
        Route("\uE701", "Контакты рядом",
            lan ? "Поиск в вашей локальной сети" : "Включить LAN и открыть поиск в одной сети", nearby);
        return choices;
    }

    internal static FrameworkElement Empty(string symbol, string title, string hint)
    {
        var box = new StackPanel { MaxWidth = 325, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 10, 12, 10) };
        var art = new Grid { Height = 100, Width = 165, IsHitTestVisible = false };
        foreach (int angle in new[] { -22, 16 })
            art.Children.Add(new Ellipse { Width = 159, Height = 55, Stroke = OrbitPalette.Accent,
                Opacity = angle < 0 ? .50 : .25, RenderTransformOrigin = new Point(.5,.5),
                RenderTransform = new RotateTransform(angle) });
        var icon = Panel(OrbitGlass.Surface(true), 24, stroke:OrbitGlass.Rim());
        icon.Width = icon.Height = 65;
        icon.Child = Glyph(symbol, 28, OrbitPalette.Accent);
        art.Children.Add(icon);
        art.Children.Add(new Ellipse { Fill = OrbitPalette.Accent, Width=9,Height=9, Margin=new Thickness(124,0,0,57) });
        art.Children.Add(new Ellipse { Fill = OrbitPalette.Accent, Width=5,Height=5, Margin=new Thickness(0,26,133,0) });
        box.Children.Add(art);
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
