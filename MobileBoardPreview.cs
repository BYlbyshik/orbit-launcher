using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using static Orbit.Visuals;

namespace Orbit;

sealed class MobileBoardPreview : Border
{
    sealed record BoardColors(Brush Paper, Brush Muted, Brush Accent, Brush Edge, Brush AppSurface, Brush WidgetSurface);
    static readonly Brush[] Emblems = { Brush("#FF285A56"), Brush("#FF325971"), Brush("#FF5C4E75"), Brush("#FF765A43") };
    readonly Viewbox device = new() { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
    readonly Dictionary<Guid, (Item App, ImageSource? Image)> icons = new();
    readonly Action<Guid>? select;
    internal event Action<Guid, Guid, bool>? TileDropped;
    bool? lastLandscape;

    sealed record DragTile(MobileBoardPreview Board, Guid Id);
    sealed record DropTile(Guid Id, Rect Bounds);

    internal MobileBoardPreview(double height, Action<Guid>? select = null)
    {
        this.select = select;
        Height = height;
        Background = Brush("#FF0C1721");
        BorderBrush = Brush("#FF304453");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(17);
        Padding = new Thickness(12, 10, 12, 10);
        Child = device;
    }

    internal void Render(bool landscape, IReadOnlyList<MobilePanelCell> cells, IReadOnlyDictionary<Guid, Item> apps, int scale = 100,
        MobileAppearance? appearance = null, ImageSource? wallpaper = null)
    {
        var look = MobileAppearance.Normalize(appearance);
        Color background = ReadThemeColor(look.Background)!.Value;
        Color surface = ReadThemeColor(look.Surface)!.Value;
        Color accent = ReadThemeColor(look.Accent)!.Value;
        Color paper = TextColor(surface);
        Color backdropPaper = TextColor(background);
        bool originalSurface = look.Surface == MobileAppearance.Default.Surface;
        byte opacity = (byte)Math.Round(look.Opacity * 2.55, MidpointRounding.AwayFromZero);
        var colors = new BoardColors(new SolidColorBrush(paper), new SolidColorBrush(Blend(paper, surface, .32)),
            new SolidColorBrush(VisibleAccent(accent, surface, paper)),
            originalSurface ? Brush("#FF2F4C50") : new SolidColorBrush(Blend(surface, paper, .22)),
            new SolidColorBrush(surface with { A = opacity }),
            new SolidColorBrush((originalSurface ? Color.FromRgb(30, 66, 67) : Blend(surface, accent, .11)) with { A = opacity }));
        double factor = Math.Clamp(scale, 85, 125) / 100d;
        int Dp(int value) => (int)Math.Round(value * factor, MidpointRounding.AwayFromZero);
        int gap = Dp(8);
        int width = landscape ? 760 : 390;
        int inset = Dp(landscape ? 14 : 19);
        int screenHeight = landscape ? 390 : 735;
        int available = width - 2 * inset;
        int columns = Math.Clamp(available / Dp(105), 2, landscape ? 6 : 4);
        int unit = Math.Max(Dp(54), (available + gap) / columns - gap);
        var outline = new Border
        {
            Width = width + 15, Height = screenHeight + 15,
            CornerRadius = new CornerRadius(32), BorderThickness = new Thickness(2),
            Background = Brush("#FF101A22"), BorderBrush = Brush("#FF456070"), Padding = new Thickness(6)
        };
        var screen = new Border { CornerRadius = new CornerRadius(25) };
        if (wallpaper is not null) screen.Background = new ImageBrush(wallpaper) { Stretch = Stretch.UniformToFill };
        else screen.Background = look.Background == MobileAppearance.Default.Background
            ? new LinearGradientBrush(Color.FromRgb(12, 25, 34), Color.FromRgb(22, 46, 52), 35)
            : new LinearGradientBrush(background, Blend(background, accent, .13), 35);
        outline.Child = screen;
        var layers = new Grid();
        if (wallpaper is not null)
        {
            byte shade = (byte)Math.Round(look.Shade * 2.55, MidpointRounding.AwayFromZero);
            layers.Children.Add(new Border { CornerRadius = new CornerRadius(25),
                Background = new SolidColorBrush(background with { A = shade }), IsHitTestVisible = false });
        }
        var content = new DockPanel { Margin = new Thickness(inset, Dp(landscape ? 6 : 17), inset, Dp(9)) };
        layers.Children.Add(content);
        screen.Child = layers;
        var top = new DockPanel { Height = Dp(landscape ? 47 : 54), Margin = new Thickness(0, 0, 0, Dp(6)) };
        DockPanel.SetDock(top, Dock.Top);
        content.Children.Add(top);
        var emblem = Panel(new SolidColorBrush(Blend(surface, accent, .24)), 11, stroke: colors.Edge);
        emblem.Width = emblem.Height = Dp(40);
        emblem.Margin = new Thickness(0, 0, Dp(11), 0);
        emblem.VerticalAlignment = VerticalAlignment.Top;
        var mark = Glyph("\uE7FC", Dp(22), colors.Accent);
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        mark.VerticalAlignment = VerticalAlignment.Center;
        emblem.Child = mark;
        top.Children.Add(emblem);
        var identity = new StackPanel();
        identity.Children.Add(Label("Orbit Mobile", Dp(landscape ? 19 : 23), new SolidColorBrush(backdropPaper), true));
        identity.Children.Add(Label("Панель компьютера", Dp(11), new SolidColorBrush(Blend(backdropPaper, background, .28))));
        top.Children.Add(identity);

        var canvas = new Canvas { Width = available, HorizontalAlignment = HorizontalAlignment.Left, Background = Brushes.Transparent };
        var scroll = new ScrollViewer
        {
            Content = canvas, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        content.Children.Add(scroll);
        var placement = new MobileBoardPlacement(columns);
        var dropTargets = new List<DropTile>(cells.Count);
        foreach (var cell in cells)
        {
            var slot = placement.Add(cell.Columns, cell.Rows);
            var (tileWidth, tileHeight) = (slot.Columns * (unit + gap) - gap, slot.Rows * (unit + gap) - gap);
            var card = cell.IsWidget ? Widget(cell, tileWidth, tileHeight, factor, colors) : App(cell, apps, tileHeight, factor, colors);
            FrameworkElement tile = card;
            if (select is not null)
            {
                var button = Button(card, () => select(cell.Id), Brushes.Transparent, new Thickness(0));
                button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                button.VerticalContentAlignment = VerticalAlignment.Stretch;
                tile = button;
                var title = cell.IsWidget ? cell.Title : apps[cell.Id].Name;
                tile.ToolTip = title;
                System.Windows.Automation.AutomationProperties.SetName(tile, title);
            }
            if (TileDropped is not null) EnableDrag(tile, cell.Id);
            var bounds = new Rect(slot.Column * (unit + gap), slot.Row * (unit + gap), tileWidth, tileHeight);
            dropTargets.Add(new DropTile(cell.Id, bounds));
            tile.Width = bounds.Width;
            tile.Height = bounds.Height;
            Canvas.SetLeft(tile, bounds.X);
            Canvas.SetTop(tile, bounds.Y);
            canvas.Children.Add(tile);
            canvas.Height = Math.Max(double.IsNaN(canvas.Height) ? 0 : canvas.Height, (slot.Row + slot.Rows) * (unit + gap));
        }
        if (cells.Count == 0)
        {
            var empty = Label("Панель пуста", 22, new SolidColorBrush(backdropPaper), true);
            Canvas.SetTop(empty, 18);
            Canvas.SetLeft(empty, 10);
            canvas.Height = 58;
            canvas.Children.Add(empty);
        }
        if (TileDropped is not null && dropTargets.Count > 1) EnableDrop(canvas, scroll, dropTargets, colors.Accent);
        device.Child = outline;
        if (lastLandscape.HasValue && lastLandscape != landscape && IsVisible && SystemParameters.ClientAreaAnimation)
        {
            var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
            var motion = new TranslateTransform();
            outline.RenderTransform = motion;
            motion.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(205)) { EasingFunction = easing });
            outline.BeginAnimation(OpacityProperty, new DoubleAnimation(.55, 1, TimeSpan.FromMilliseconds(175)));
        }
        lastLandscape = landscape;
    }

    void EnableDrag(FrameworkElement tile, Guid id)
    {
        Point? start = null;
        tile.PreviewMouseLeftButtonDown += (_, e) => start = e.GetPosition(this);
        tile.PreviewMouseLeftButtonUp += (_, _) => start = null;
        tile.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || start is not Point origin) return;
            Vector offset = e.GetPosition(this) - origin;
            if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            start = null;
            e.Handled = true;
            tile.Opacity = .48;
            try { DragDrop.DoDragDrop(tile, new DataObject(typeof(DragTile), new DragTile(this, id)), DragDropEffects.Move); }
            finally { tile.Opacity = 1; }
        };
        tile.Cursor = Cursors.Hand;
    }

    void EnableDrop(Canvas canvas, ScrollViewer scroll, List<DropTile> targets, Brush accent)
    {
        canvas.AllowDrop = true;
        var marker = new Border
        {
            Width = 4, Background = accent, CornerRadius = new CornerRadius(2),
            IsHitTestVisible = false, Visibility = Visibility.Collapsed
        };
        System.Windows.Controls.Panel.SetZIndex(marker, 2);
        canvas.Children.Add(marker);

        (DragTile? Drag, DropTile? Target, bool After) Destination(DragEventArgs e)
        {
            if (e.Data.GetData(typeof(DragTile)) is not DragTile drag || drag.Board != this)
                return (null, null, false);
            Point point = e.GetPosition(canvas);
            var target = targets.MinBy(tile => DistanceSquared(tile.Bounds, point));
            if (target is null || target.Id == drag.Id) return (drag, null, false);
            Rect bounds = target.Bounds;
            bool after = point.Y >= bounds.Bottom || point.Y >= bounds.Top && point.X >= bounds.Left + bounds.Width / 2;
            return (drag, target, after);
        }

        canvas.DragOver += (_, e) =>
        {
            var (_, target, after) = Destination(e);
            e.Effects = target is null ? DragDropEffects.None : DragDropEffects.Move;
            e.Handled = true;
            marker.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
            if (target is not null)
            {
                marker.Height = target.Bounds.Height - 8;
                Canvas.SetLeft(marker, (after ? target.Bounds.Right : target.Bounds.Left) - (after ? 2 : 1));
                Canvas.SetTop(marker, target.Bounds.Top + 4);
            }
            Point point = e.GetPosition(scroll);
            if (point.Y < 24) scroll.ScrollToVerticalOffset(Math.Max(0, scroll.VerticalOffset - 10));
            else if (point.Y > scroll.ActualHeight - 24) scroll.ScrollToVerticalOffset(scroll.VerticalOffset + 10);
        };
        canvas.DragLeave += (_, _) => marker.Visibility = Visibility.Collapsed;
        canvas.Drop += (_, e) =>
        {
            var (drag, target, after) = Destination(e);
            marker.Visibility = Visibility.Collapsed;
            if (drag is null || target is null) return;
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            _ = Dispatcher.InvokeAsync(() => TileDropped?.Invoke(drag.Id, target.Id, after));
        };
    }

    static double DistanceSquared(Rect bounds, Point point)
    {
        double x = point.X - Math.Clamp(point.X, bounds.Left, bounds.Right);
        double y = point.Y - Math.Clamp(point.Y, bounds.Top, bounds.Bottom);
        return x * x + y * y;
    }

    Border App(MobilePanelCell cell, IReadOnlyDictionary<Guid, Item> apps, double height, double scale, BoardColors colors)
    {
        var item = apps[cell.Id];
        var frame = Panel(colors.AppSurface, 19, new Thickness(7, 6, 7, 8), colors.Edge);
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        if (!icons.TryGetValue(cell.Id, out var saved) || saved.App != item)
            icons[cell.Id] = saved = (item, MobileImLauncher.Icon(item));
        double size = Math.Min(height / 2, 79 * scale);
        string badge = MobileImLauncher.Badge(item);
        bool compact = height < 152 * scale;
        if (badge.Length > 0) size = Math.Min(size, Math.Max(22 * scale, height - (compact ? 65 : 79) * scale));
        FrameworkElement icon;
        if (saved.Image is { } source)
            icon = new Image { Source = source, Stretch = Stretch.Uniform };
        else
        {
            var emblem = Panel(Emblems[(int)(unchecked((uint)cell.Id.GetHashCode()) % (uint)Emblems.Length)], 12);
            var initial = Label(item.Name.Length == 0 ? "?" : item.Name[..1], 23, Brush("#FFE5F4F4"), true);
            initial.HorizontalAlignment = HorizontalAlignment.Center;
            initial.VerticalAlignment = VerticalAlignment.Center;
            emblem.Child = initial;
            icon = emblem;
        }
        icon.Width = icon.Height = size;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var title = Label(MobileImLauncher.Title(item), 12 * scale, colors.Paper, true);
        title.TextAlignment = TextAlignment.Center;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.TextWrapping = TextWrapping.Wrap;
        title.MaxHeight = (compact && badge.Length > 0 ? 16 : 32) * scale;
        title.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(icon);
        stack.Children.Add(title);
        if (badge.Length > 0)
        {
            var action = Label(badge, 10 * scale, colors.Accent, true);
            action.TextAlignment = TextAlignment.Center;
            action.TextTrimming = TextTrimming.CharacterEllipsis;
            action.Margin = new Thickness(0, 4, 0, 0);
            stack.Children.Add(action);
        }
        frame.Child = stack;
        return frame;
    }

    static Border Widget(MobilePanelCell cell, double width, double height, double scale, BoardColors colors)
    {
        bool percent = WidgetMetrics.IsPercent(cell.Metric);
        bool wide = width >= height * 1.5 && width >= 158 * scale;
        bool large = height >= 176 * scale;
        bool roomy = width >= 170 * scale;
        bool ring = percent && (wide || large);
        double edge = (roomy ? 14 : 9) * scale;
        var surface = ((SolidColorBrush)colors.WidgetSurface).Color;
        var accent = ((SolidColorBrush)colors.Accent).Color;
        var ink = TextColor(surface);
        var tint = new SolidColorBrush(VisibleAccent(accent, surface, ink));
        var gradient = new LinearGradientBrush(surface, Blend(surface, accent, .085) with { A = surface.A },
            new Point(0, 1), new Point(1, 0));
        var frame = Panel(gradient, 18 * scale, new Thickness(edge, 6 * scale, edge, 6 * scale), colors.Edge);
        var layout = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var (name, badge, reading) = cell.Metric switch
        {
            WidgetMetric.Cpu => ("Процессор", "CPU", 36),
            WidgetMetric.Gpu => ("Видеокарта", "GPU", 68),
            WidgetMetric.Memory => ("Память", "RAM", 52),
            WidgetMetric.DiskUsed => ("Диск занят", "Диск", 74),
            _ => (cell.Title, "Диск", 24)
        };
        var title = Label(name, (roomy ? 13 : 11) * scale, new SolidColorBrush(ink), true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        if (!roomy && height >= 100 * scale) { title.TextWrapping = TextWrapping.Wrap; title.MaxHeight = 30 * scale; }
        stack.Children.Add(title);
        var sample = cell.Status == MobileStatusWidget.Aura ? "AURA · пауза" :
            cell.Status == MobileStatusWidget.Call ? "Нет звонка" :
            percent ? $"{reading}%" : $"12 {WidgetMetrics.Unit(cell.Metric)}".TrimEnd();
        double font = !cell.IsMetric ? (roomy ? 17 : 14) : percent ? (roomy ? 32 : 24) : (roomy ? 24 : 17);
        var value = Label(sample, font * scale, tint, true);
        value.Margin = new Thickness(0, 3 * scale, 0, 0);
        if (large && !wide) title.TextAlignment = value.TextAlignment = TextAlignment.Center;
        if (cell.IsMetric) stack.Children.Add(new Viewbox { Child = value, StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = large && !wide ? HorizontalAlignment.Center : HorizontalAlignment.Left });
        else { value.TextWrapping = TextWrapping.Wrap; value.TextTrimming = TextTrimming.CharacterEllipsis; stack.Children.Add(value); }
        var track = tint.Clone();
        track.Opacity = .17;
        if (ring)
        {
            double side = Math.Min((wide ? 70 : roomy ? 92 : 64) * scale,
                Math.Min(width - 2 * edge - 2, height - (wide ? 28 : 88) * scale));
            var dial = new Grid { Width = side, Height = side, HorizontalAlignment = HorizontalAlignment.Center,
                Margin = wide ? new Thickness(6 * scale, 0, 0, 0) : new Thickness(0, 0, 0, 10 * scale) };
            double line = side * .09, r = (side - line) / 2, angle = reading * Math.PI / 50;
            var arc = new StreamGeometry();
            using (var path = arc.Open())
            {
                path.BeginFigure(new Point(side / 2, line / 2), false, false);
                path.ArcTo(new Point(side / 2 + r * Math.Sin(angle), side / 2 - r * Math.Cos(angle)),
                    new Size(r, r), 0, reading > 50, SweepDirection.Clockwise, true, false);
            }
            arc.Freeze();
            dial.Children.Add(new System.Windows.Shapes.Ellipse { Stroke = track, StrokeThickness = line });
            dial.Children.Add(new System.Windows.Shapes.Path { Data = arc, Stroke = tint, StrokeThickness = line,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            var mark = Label(badge, side * .19, tint, true);
            mark.HorizontalAlignment = HorizontalAlignment.Center;
            dial.Children.Add(mark);
            DockPanel.SetDock(dial, wide ? Dock.Right : Dock.Top);
            layout.Children.Add(dial);
        }
        else if (percent)
        {
            var bar = Panel(track, 4);
            bar.Height = 5 * scale;
            bar.Margin = new Thickness(0, 7 * scale, 0, 0);
            var fill = Panel(tint, 4);
            fill.HorizontalAlignment = HorizontalAlignment.Left;
            fill.Width = (width - 2 * edge - 2) * reading / 100;
            bar.Child = fill;
            stack.Children.Add(bar);
        }
        layout.Children.Add(stack);
        frame.Child = layout;
        return frame;
    }

    static Color Blend(Color from, Color target, double amount) => Color.FromRgb(
        (byte)Math.Round(from.R + (target.R - from.R) * amount), (byte)Math.Round(from.G + (target.G - from.G) * amount),
        (byte)Math.Round(from.B + (target.B - from.B) * amount));

    static double Luminance(Color color)
    {
        static double Linear(double value) => value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
        return .2126 * Linear(color.R / 255d) + .7152 * Linear(color.G / 255d) + .0722 * Linear(color.B / 255d);
    }

    static Color TextColor(Color ground) => Luminance(ground) switch
    {
        >= .23 => Color.FromRgb(14, 30, 36),
        <= .15 => Color.FromRgb(229, 244, 244),
        >= .179 => Colors.Black,
        _ => Colors.White
    };

    static Color VisibleAccent(Color accent, Color ground, Color paper)
    {
        double fg = Luminance(accent), bg = Luminance(ground);
        return (Math.Max(fg, bg) + .05) / (Math.Min(fg, bg) + .05) >= 3.2 ? accent : paper;
    }
}

sealed class MobileBoardPlacement(int columns)
{
    internal readonly record struct Slot(int Column, int Row, int Columns, int Rows);
    readonly int width = Math.Clamp(columns, 1, 8);
    readonly List<int> occupancy = new();

    internal Slot Add(int columns, int rows)
    {
        int wide = Math.Clamp(columns, 1, Math.Min(width, 2));
        int tall = Math.Clamp(rows, 1, 2);
        for (int position = 0;; position++)
        {
            int row = position / width;
            int column = position % width;
            if (column + wide > width) continue;
            int mask = ((1 << wide) - 1) << column;
            while (occupancy.Count < row + tall) occupancy.Add(0);
            bool fits = true;
            for (int line = row; line < row + tall; line++)
                if ((occupancy[line] & mask) != 0) { fits = false; break; }
            if (!fits) continue;
            for (int line = row; line < row + tall; line++) occupancy[line] |= mask;
            return new Slot(column, row, wide, tall);
        }
    }
}
