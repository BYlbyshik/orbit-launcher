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
    sealed record BoardColors(Brush Paper, Brush Muted, Brush Accent, Brush Edge, Brush AppSurface, Brush WidgetSurface,
        Brush IconSurface, bool UsePalette);
    static readonly Brush[] Emblems = { Brush("#FF285A56"), Brush("#FF325971"), Brush("#FF5C4E75"), Brush("#FF765A43") };
    readonly Viewbox device = new() { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
    readonly Dictionary<Guid, (Item App, ImageSource? Image)> icons = new();
    readonly Action<Guid>? select;
    internal event Action<Guid, Guid, bool>? TileDropped;
    bool? lastLandscape;
    internal MobilePreviewDevice? Phone { get; set; }
    internal string Computer { get; set; } = "Компьютер";
    readonly TextBlock details = Label("", 11, Muted);
    readonly Dictionary<(Guid, bool), (double Offset, Guid Anchor, double Delta)> positions = new();
    (Guid Id, bool Wide) lastKey;
    ScrollViewer? currentScroll;
    List<DropTile>? currentTiles;

    internal void SetSelector(Button selector)
    {
        Child = null;
        var host = new DockPanel();
        DockPanel.SetDock(selector, Dock.Top);
        host.Children.Add(selector);
        details.TextAlignment = TextAlignment.Center;
        details.TextWrapping = TextWrapping.Wrap;
        details.Margin = new Thickness(0, 5, 0, 0);
        DockPanel.SetDock(details, Dock.Bottom);
        host.Children.Add(details);
        host.Children.Add(device);
        Child = host;
    }

    void PreservePosition(Guid id, bool landscape, ScrollViewer scroll, List<DropTile> tiles)
    {
        if (currentScroll is { } previous && previous.ViewportHeight > 0 && currentTiles != null)
        {
            double y = previous.VerticalOffset;
            var anchor = currentTiles.FirstOrDefault(tile => tile.Bounds.Bottom > y);
            positions[lastKey] = (y, anchor?.Id ?? Guid.Empty, y - (anchor?.Bounds.Top ?? 0));
        }
        lastKey = (id, landscape);
        currentTiles = tiles;
        currentScroll = scroll;
        if (positions.TryGetValue(lastKey, out var saved) && saved.Offset > 0)
        {
            var tile = tiles.FirstOrDefault(cell => cell.Id == saved.Anchor);
            double offset = tile == null ? saved.Offset : tile.Bounds.Top + Math.Min(saved.Delta, tile.Bounds.Height - 1);
            scroll.ScrollToVerticalOffset(Math.Max(0, offset));
        }
    }

    sealed record DragTile(MobileBoardPreview Board, Guid Id);
    sealed record DropTile(Guid Id, Rect Bounds);

    internal MobileBoardPreview(double height, Action<Guid>? select = null)
    {
        this.select = select;
        Height = height;
        Background = Chrome(ThemeTone.Inset, "#FF0C1721");
        BorderBrush = Chrome(ThemeTone.Edge, "#FF304453");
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
        bool original = originalSurface && look.Accent == MobileAppearance.Default.Accent;
        var iconSurface = new SolidColorBrush((original ? Color.FromRgb(44, 81, 84) : Blend(surface, accent, .22)) with { A = opacity });
        var colors = new BoardColors(new SolidColorBrush(paper), new SolidColorBrush(Blend(paper, surface, .32)),
            new SolidColorBrush(VisibleAccent(accent, surface, paper)),
            originalSurface ? Brush("#FF2F4C50") : new SolidColorBrush(Blend(surface, paper, .22)),
            new SolidColorBrush(surface with { A = opacity }),
            new SolidColorBrush((originalSurface ? Color.FromRgb(30, 66, 67) : Blend(surface, accent, .11)) with { A = opacity }),
            iconSurface, original);
        var measured = Phone?.Screen(landscape);
        var view = measured ?? MobileViewport.Example(landscape);
        int effective = view.Scale(scale);
        double density = view.DensityDpi / 160d;
        double factor = effective / 100d;
        int Px(int value) => view.Px(value, scale);
        double Dp(int value) => Px(value) / density;
        double gap = Dp(8);
        double width = view.Width / density;
        int edge = landscape ? 14 : 19;
        double inset = Dp(edge);
        double screenHeight = view.Height / density;
        int gridWidth = view.Width - 2 * Px(edge);
        double available = gridWidth / density;
        int columns = view.Columns(landscape, scale);
        double pitch = ((gridWidth + Px(8)) / columns) / density;
        bool hideWidgets = Phone?.Device.CanReadMetrics == false && cells.Any(cell => cell.IsWidget);
        if (hideWidgets) cells = cells.Where(cell => !cell.IsWidget).ToArray();
        string info = measured == null ? "Пример" : $"{view.Width} × {view.Height} px";
        details.Text = $"{info}  ·  Сетка {columns}  ·  {effective}%" +
            (view.LocalScale == 0 ? "" : " на телефоне") +
            (Phone != null && measured == null ? "\nПоверните телефон для точного размера" : "") +
            (hideWidgets ? "\nВиджеты скрыты в правах телефона" : "");
        var outline = new Border
        {
            Width = width + 16, Height = screenHeight + 16,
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
        var content = new DockPanel { Margin = new Thickness(inset, Dp(landscape ? 6 : 17), inset, landscape ? Dp(4) : 0) };
        layers.Children.Add(content);
        screen.Child = layers;
        bool stacked = gridWidth < Px(landscape ? 320 : 260);
        bool small = gridWidth < Px(landscape ? 430 : 370);
        var top = new DockPanel { Height = Dp(stacked ? 80 : landscape ? 47 : 54) };
        DockPanel.SetDock(top, Dock.Top);
        content.Children.Add(top);
        var emblem = Panel(colors.AppSurface, Dp(13), stroke: colors.Edge);
        emblem.Width = Dp(42);
        emblem.Height = Dp(40);
        emblem.Margin = new Thickness(0, 0, Dp(11), 0);
        emblem.VerticalAlignment = VerticalAlignment.Center;
        // Same 96-unit vector as the Android launcher panel.
        var mark = new Canvas { Width = 96, Height = 96 };
        foreach (var (path, weight, alpha) in new[] { ("M76,42 A28,28 0 1 0 57,75", 5.8, 1d),
            ("M34,59 C46,45 54,40 65,38", 3.3, .74) })
            mark.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse(path), Stroke = colors.Accent,
                StrokeThickness = weight, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Opacity = alpha });
        mark.Children.Add(new System.Windows.Shapes.Path { Data = new EllipseGeometry(new Point(69, 55), 7, 7), Fill = colors.Accent });
        emblem.Child = new Viewbox { Child = mark };
        if (!small) top.Children.Add(emblem);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Height = Dp(stacked ? 48 : 44), VerticalAlignment = VerticalAlignment.Center };
        void Key(string text, int w, bool icon = false, int before = 0, int after = 0, bool call = false)
        {
            var button = Panel(call ? colors.IconSurface : colors.AppSurface, Dp(12), default, colors.Edge);
            var glyph = icon ? Glyph(text, Dp(15), colors.Accent) : Label(text, Dp(13), colors.Paper, true);
            glyph.VerticalAlignment = VerticalAlignment.Center;
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            button.Child = glyph;
            button.Width = Dp(w);
            button.Height = Dp(44);
            button.Margin = new Thickness(Dp(before), 0, Dp(after), 0);
            actions.Children.Add(button);
        }
        if (Phone?.Device.CanUseChats == true) Key("Чаты", 62);
        if (landscape && Phone?.Device.CanControlMusic == true) Key("\uE8D6", 46, true, 6, 6);
        if (Phone?.Device.CanControlCalls == true) Key("\uE717", 47, true, after: 6, call: true);
        Key("\uE712", 48, true);
        DockPanel.SetDock(actions, stacked ? Dock.Bottom : Dock.Right);
        top.Children.Add(actions);
        var identity = new DockPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, stacked ? 0 : Dp(6), 0) };
        var state = Label(Phone == null ? "Панель компьютера" : small ? "На связи" : Computer + " · На связи",
            Dp(11), Phone == null ? new SolidColorBrush(Blend(backdropPaper, background, .28)) : colors.Accent);
        state.TextTrimming = TextTrimming.CharacterEllipsis;
        state.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(state, stacked ? Dock.Right : Dock.Bottom);
        identity.Children.Add(state);
        var titleLine = Label(small && Phone != null ? Computer : "Orbit Mobile", Dp(small ? 16 : landscape ? 19 : 23),
            new SolidColorBrush(backdropPaper), true);
        titleLine.TextTrimming = TextTrimming.CharacterEllipsis;
        identity.Children.Add(titleLine);
        top.Children.Add(identity);

        if (!landscape && Phone?.Device.CanControlMusic == true)
        {
            var music = Panel(colors.AppSurface, Dp(12), default, colors.Edge);
            music.Height = Dp(42);
            music.Margin = new Thickness(0, Dp(5), 0, Dp(6));
            var text = Label("♪  Музыка на ПК", Dp(13), colors.Paper, true);
            text.VerticalAlignment = VerticalAlignment.Center;
            text.HorizontalAlignment = HorizontalAlignment.Center;
            music.Child = text;
            DockPanel.SetDock(music, Dock.Bottom);
            content.Children.Add(music);
        }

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
            var (tileWidth, tileHeight) = (slot.Columns * pitch - gap, slot.Rows * pitch - gap);
            var card = cell.IsWidget ? Widget(cell, tileWidth, tileHeight, factor, colors) : App(cell, apps, tileHeight, factor, colors, landscape);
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
            var bounds = new Rect(slot.Column * pitch, slot.Row * pitch + Dp(6), tileWidth, tileHeight);
            dropTargets.Add(new DropTile(cell.Id, bounds));
            tile.Width = bounds.Width;
            tile.Height = bounds.Height;
            Canvas.SetLeft(tile, bounds.X);
            Canvas.SetTop(tile, bounds.Y);
            canvas.Children.Add(tile);
            canvas.Height = Math.Max(double.IsNaN(canvas.Height) ? 0 : canvas.Height, bounds.Bottom + gap);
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
        PreservePosition(Phone?.Device.Id ?? Guid.Empty, landscape, scroll, dropTargets);
        device.Child = outline;
        if (lastLandscape.HasValue && lastLandscape != landscape && IsVisible && OrbitPalette.MotionEnabled)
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

    Border App(MobilePanelCell cell, IReadOnlyDictionary<Guid, Item> apps, double height, double scale, BoardColors colors, bool landscape)
    {
        var item = apps[cell.Id];
        var frame = Panel(colors.AppSurface, 19 * scale, new Thickness(7 * scale, 6 * scale, 7 * scale, 8 * scale), colors.Edge);
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        if (!icons.TryGetValue(cell.Id, out var saved) || saved.App != item)
            icons[cell.Id] = saved = (item, MobileImLauncher.Icon(item));
        double size = Math.Min(height / 2, 79 * scale);
        string badge = MobileImLauncher.Badge(item);
        bool compact = height < 152 * scale;
        if (badge.Length > 0) size = Math.Min(size, Math.Max(22 * scale, height - (compact ? 65 : 79) * scale));
        var icon = Panel(colors.IconSurface, 13 * scale, default);
        if (saved.Image is { } source)
            icon.Child = new Image { Source = source, Stretch = Stretch.Uniform, Margin = new Thickness(6 * scale) };
        else
        {
            // Android hashes the lowercase string representation of the UUID.
            int hash = 0;
            foreach (char c in cell.Id.ToString("D")) hash = unchecked(hash * 31 + c);
            if (colors.UsePalette) icon.Background = Emblems[(int)((uint)hash % Emblems.Length)];
            string name = MobileImLauncher.Title(item);
            var initial = Label(name.Length == 0 ? "?" : System.Globalization.StringInfo.GetNextTextElement(name).ToUpperInvariant(),
                (landscape ? 22 : 24) * scale, new SolidColorBrush(TextColor(((SolidColorBrush)icon.Background).Color)), true);
            initial.HorizontalAlignment = HorizontalAlignment.Center;
            initial.VerticalAlignment = VerticalAlignment.Center;
            icon.Child = initial;
        }
        icon.Width = icon.Height = size;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var title = Label(MobileImLauncher.Title(item), 12 * scale, colors.Paper, true);
        title.TextAlignment = TextAlignment.Center;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.TextWrapping = TextWrapping.Wrap;
        title.MaxHeight = (compact && badge.Length > 0 ? 16 : 32) * scale;
        title.Margin = new Thickness(0, 6 * scale, 0, 0);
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
