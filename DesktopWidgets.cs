using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed class DesktopWidgets : IDisposable
{
    readonly Preferences settings;
    readonly Action save;
    readonly Action<Item> launch;
    readonly Func<DesktopMenuWidget, FrameworkElement> buildWidget;
    readonly Action clearWidgetUpdates;
    readonly Brush accent;
    readonly List<Window> windows = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    bool suspended;
    TextBlock? time;
    TextBlock? date;
    DesktopClockDial? dial;

    public DesktopWidgets(Preferences settings, Action save, Action<Item> launch,
        Func<DesktopMenuWidget, FrameworkElement> buildWidget, Action clearWidgetUpdates, Brush accent)
    {
        this.settings = settings;
        this.save = save;
        this.launch = launch;
        this.buildWidget = buildWidget;
        this.clearWidgetUpdates = clearWidgetUpdates;
        this.accent = accent;
        timer.Tick += (_, _) => Tick();
    }

    public void Refresh()
    {
        Dispose();
        if (settings.Clock)
        {
            var labels = new StackPanel();
            double scale = Math.Clamp(settings.ClockSize, 85, 155) / 100d;
            double width = (settings.ClockShowSeconds ? 166 : 143) * scale;
            if (settings.ClockFace == DesktopClockFace.Dial)
            {
                dial = new DesktopClockDial(accent, settings.ClockShowSeconds) { Width = 96 * scale, Height = 96 * scale,
                    HorizontalAlignment = HorizontalAlignment.Center };
                labels.Children.Add(dial);
            }
            else
            {
                bool minimal = settings.ClockFace == DesktopClockFace.Minimal;
                time = Label("", (minimal ? 29 : 30) * scale, minimal ? accent : Text, bold: !minimal);
                if (minimal) time.FontFamily = new FontFamily("Bahnschrift");
                time.HorizontalAlignment = HorizontalAlignment.Center;
                labels.Children.Add(time);
            }
            date = Label("", 11 * Math.Min(scale, 1.35), Muted);
            date.HorizontalAlignment = HorizontalAlignment.Center;
            var reveal = new Border { Child = date, Height = settings.ClockExpandDate ? 0 : 20, ClipToBounds = true };
            labels.Children.Add(reveal);
            Show(WidgetCalendar.Attach(labels, accent), settings.ClockX, settings.ClockY, width,
                (x, y) => { settings.ClockPlacement = ClockPlacement.Free; settings.ClockX = x; settings.ClockY = y; },
                () => { settings.Clock = false; save(); Refresh(); }, (window, menu) =>
                {
                    void Align()
                    {
                        if (settings.ClockPlacement == ClockPlacement.Free) return;
                        var work = SystemParameters.WorkArea;
                        bool right = settings.ClockPlacement is ClockPlacement.TopRight or ClockPlacement.BottomRight;
                        bool bottom = settings.ClockPlacement is ClockPlacement.BottomLeft or ClockPlacement.BottomRight;
                        window.Left = right ? work.Right - window.ActualWidth - 24 : work.Left + 24;
                        window.Top = bottom ? work.Bottom - window.ActualHeight - 24 : work.Top + 24;
                    }
                    void Expand(bool expanded)
                    {
                        if (!settings.ClockExpandDate) return;
                        var animation = new System.Windows.Media.Animation.DoubleAnimation(expanded ? 20 : 0,
                            TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 185 : 1))
                        {
                            EasingFunction = new System.Windows.Media.Animation.CubicEase
                            { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                        };
                        reveal.BeginAnimation(FrameworkElement.HeightProperty, animation);
                    }
                    window.Loaded += (_, _) => Align();
                    window.SizeChanged += (_, _) => Align();
                    window.MouseEnter += (_, _) => Expand(true);
                    window.MouseLeave += (_, _) => Expand(window.IsKeyboardFocusWithin);
                    window.IsKeyboardFocusWithinChanged += (_, _) => Expand(window.IsKeyboardFocusWithin || window.IsMouseOver);
                    var positions = new MenuItem { Header = "Расположение часов" };
                    foreach (var (position, title) in OrbitSession.ClockPositions)
                    {
                        var choice = new MenuItem { Header = title, IsCheckable = true };
                        positions.SubmenuOpened += (_, _) => choice.IsChecked = settings.ClockPlacement == position;
                        choice.Click += (_, _) =>
                        {
                            settings.ClockPlacement = position;
                            Align();
                            settings.ClockX = window.Left;
                            settings.ClockY = window.Top;
                            save();
                        };
                        positions.Items.Add(choice);
                    }
                    menu.Items.Insert(0, positions);
                });
            Tick();
            if (!suspended) timer.Start();
        }
        foreach (var entry in settings.Desktop)
        {
            var pin = entry;
            var item = pin.Item;
            string extension = Path.GetExtension(item.Target).ToLowerInvariant();
            bool photo = File.Exists(item.Target) && extension is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp";
            FrameworkElement icon = AppIcon(photo ? item with { IconPath = item.Target } : item, photo ? 122 : 28);
            var contents = new StackPanel();
            if (photo) icon.Height = 88;
            contents.Children.Add(icon);
            var name = Label(item.Name, 11);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.TextAlignment = TextAlignment.Center;
            name.Margin = new Thickness(0, 5, 0, 0);
            contents.Children.Add(name);
            var button = Button(contents, () => launch(item), padding: new Thickness(3));
            button.ToolTip = item.Target;
            Show(button, pin.X, pin.Y, photo ? 158 : 107,
                (x, y) =>
                {
                    int i = settings.Desktop.IndexOf(pin);
                    if (i >= 0) settings.Desktop[i] = pin with { X = x, Y = y };
                    pin = pin with { X = x, Y = y };
                },
                () => { settings.Desktop.Remove(pin); save(); Refresh(); });
        }
        foreach (var entry in settings.DesktopMenuWidgets) ShowResizable(entry);
    }

    void ShowResizable(DesktopMenuWidget entry)
    {
        var work = SystemParameters.WorkArea;
        double maxWidth = Math.Max(170, Math.Min(work.Width - 16, 1100));
        double maxHeight = Math.Max(130, Math.Min(work.Height - 16, 850));
        double width = Math.Clamp(entry.Width, 170, maxWidth);
        double height = Math.Clamp(entry.Height, 130, maxHeight);
        var window = new Window
        {
            Title = "Orbit · виджет", WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Width = width, Height = height,
            Left = Math.Clamp(entry.X, work.Left, Math.Max(work.Left, work.Right - width)),
            Top = Math.Clamp(entry.Y, work.Top, Math.Max(work.Top, work.Bottom - height))
        };

        var root = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
        var pill = Panel(Chrome(ThemeTone.Muted, "#879AB8"), 2);
        pill.Width = 22;
        pill.Height = 3;
        pill.VerticalAlignment = VerticalAlignment.Center;
        var grip = new Border { Height = 14, Child = pill, Background = Brushes.Transparent,
            Cursor = Cursors.SizeAll, ToolTip = "Переместить виджет" };
        DockPanel.SetDock(grip, Dock.Top);
        root.Children.Add(grip);
        grip.MouseLeftButtonDown += (_, e) =>
        {
            if (entry.Locked || e.ButtonState != MouseButtonState.Pressed) return;
            e.Handled = true;
            try { window.DragMove(); }
            catch (InvalidOperationException) { return; }
            entry.X = window.Left;
            entry.Y = window.Top;
            save();
            Native.Back(window);
        };

        var footer = new Grid { Height = 15, Background = Brushes.Transparent };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var resize = new Thumb { Width = 17, Height = 15, Cursor = Cursors.SizeNWSE,
            ToolTip = "Перетащите для изменения размера", HorizontalAlignment = HorizontalAlignment.Right };
        resize.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
            <ControlTemplate TargetType="Thumb" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <Border Background="#31203355" CornerRadius="3">
                <Path Data="M 4,11 L 12,3 M 8,12 L 13,7" Stroke="#A1B3D4" StrokeThickness="1"/>
              </Border>
            </ControlTemplate>
            """);
        footer.Children.Add(resize);
        double startX = 0, startY = 0, startWidth = 0, startHeight = 0;
        resize.DragStarted += (_, _) =>
        {
            var pointer = System.Windows.Forms.Cursor.Position;
            startX = pointer.X;
            startY = pointer.Y;
            startWidth = window.Width;
            startHeight = window.Height;
        };
        resize.DragDelta += (_, _) =>
        {
            if (entry.Locked) return;
            var pointer = System.Windows.Forms.Cursor.Position;
            var dpi = VisualTreeHelper.GetDpi(window);
            window.Width = Math.Clamp(startWidth + (pointer.X - startX) / dpi.DpiScaleX, 170, maxWidth);
            window.Height = Math.Clamp(startHeight + (pointer.Y - startY) / dpi.DpiScaleY, 130, maxHeight);
        };
        resize.DragCompleted += (_, _) =>
        {
            entry.Width = window.Width;
            entry.Height = window.Height;
            save();
            Native.Back(window);
        };
        pill.Opacity = resize.Opacity = 0;
        bool controlsVisible = false;
        void RefreshControls(bool nearby)
        {
            grip.IsHitTestVisible = resize.IsHitTestVisible = !entry.Locked;
            bool show = nearby && !entry.Locked;
            if (controlsVisible == show) return;
            controlsVisible = show;
            double target = show ? 1 : 0;
            foreach (var control in new FrameworkElement[] { pill, resize })
            {
                if (!suspended && window.IsVisible && SystemParameters.ClientAreaAnimation)
                    control.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(145)));
                else
                {
                    control.BeginAnimation(UIElement.OpacityProperty, null);
                    control.Opacity = target;
                }
            }
        }
        window.MouseEnter += (_, _) => RefreshControls(true);
        window.MouseLeave += (_, _) => RefreshControls(resize.IsMouseCaptured);
        resize.LostMouseCapture += (_, _) => RefreshControls(window.IsMouseOver);
        window.IsVisibleChanged += (_, _) => RefreshControls(window.IsVisible && window.IsMouseOver);
        RefreshControls(false);

        var content = buildWidget(entry);
        content.Margin = default;
        var widgetLayer = new Grid();
        widgetLayer.Children.Add(content);
        var outline = new Border { CornerRadius = new CornerRadius(17), BorderThickness = new Thickness(1),
            IsHitTestVisible = false };
        widgetLayer.Children.Add(outline);
        root.Children.Add(widgetLayer);
        if (content is Border card && content.ContextMenu is { } menu)
        {
            var originalFill = card.Background;
            void ApplyFrame()
            {
                card.Background = entry.Frame switch
                {
                    DesktopWidgetFrame.Glass => Material.Surface("glass", null, settings.ThemeBackground),
                    DesktopWidgetFrame.Minimal => Chrome(ThemeTone.Window, "#83151B2B"),
                    _ => originalFill
                };
                outline.BorderBrush = entry.Frame switch
                {
                    DesktopWidgetFrame.Glass => Material.Edge(),
                    DesktopWidgetFrame.Minimal => Chrome(ThemeTone.Edge, "#41567D9E"),
                    _ => Brushes.Transparent
                };
            }

            var frames = new MenuItem { Header = "Оформление на рабочем столе" };
            foreach (var (value, label) in new[]
            {
                (DesktopWidgetFrame.Original, "Обычное"),
                (DesktopWidgetFrame.Glass, "Стекло"),
                (DesktopWidgetFrame.Minimal, "Минимал")
            })
            {
                var choice = new MenuItem { Header = label, IsCheckable = true };
                frames.SubmenuOpened += (_, _) => choice.IsChecked = entry.Frame == value;
                choice.Click += (_, _) => { entry.Frame = value; ApplyFrame(); save(); };
                frames.Items.Add(choice);
            }

            var locked = new MenuItem { Header = "Зафиксировать положение и размер", IsCheckable = true, IsChecked = entry.Locked };
            locked.Click += (_, _) =>
            {
                entry.Locked = locked.IsChecked;
                RefreshControls(window.IsMouseOver);
                save();
            };
            menu.Items.Insert(0, frames);
            menu.Items.Insert(1, locked);
            ApplyFrame();
        }

        window.Content = root;
        WidgetChart? chart = null;
        window.Loaded += (_, _) => chart = FindChart(content);
        window.SizeChanged += (_, e) =>
        {
            if (chart is not null) chart.Height = Math.Clamp(e.NewSize.Height - 138, 35, 645);
        };
        window.Deactivated += (_, _) => Native.Back(window);
        RegisterWindow(window);
    }

    static WidgetChart? FindChart(DependencyObject node)
    {
        if (node is WidgetChart chart) return chart;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindChart(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
        return null;
    }

    void Tick()
    {
        var now = DateTime.Now;
        dial?.SetTime(now);
        if (time is not null) time.Text = now.ToString(settings.ClockShowSeconds ? "HH:mm:ss" : "HH:mm");
        if (date is not null) date.Text = now.ToString("dddd, d MMMM", CultureInfo.GetCultureInfo("ru-RU"));
    }

    void Show(UIElement content, double x, double y, double width, Action<double, double> moved, Action remove,
        Action<Window, ContextMenu>? customize = null)
    {
        var work = SystemParameters.WorkArea;
        var widget = new Window
        {
            Title = "Orbit · виджет", WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
            Width = width, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - width)),
            Top = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - 125))
        };
        var border = Panel(Chrome(ThemeTone.Popup, "#E91C243B"), 17, new Thickness(9, 3, 9, 9), Line);
        var stack = new StackPanel();
        var grip = Panel(Chrome(ThemeTone.Muted, "#76839F"), 2);
        grip.Width = 22;
        grip.Height = 3;
        grip.VerticalAlignment = VerticalAlignment.Center;
        grip.HorizontalAlignment = HorizontalAlignment.Center;
        var drag = new Border { Height = 14, Background = Brushes.Transparent, Child = grip, Cursor = Cursors.SizeAll, ToolTip = "Перетащите виджет" };
        drag.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            try { widget.DragMove(); }
            catch (InvalidOperationException) { return; }
            moved(widget.Left, widget.Top);
            save();
            Native.Back(widget);
        };
        stack.Children.Add(drag);
        stack.Children.Add(content);
        border.Child = stack;
        var menu = new ContextMenu();
        OrbitSession.AddMenu(menu, "Убрать с рабочего стола", remove);
        border.ContextMenu = menu;
        customize?.Invoke(widget, menu);
        widget.Content = border;
        widget.Deactivated += (_, _) => Native.Back(widget);
        RegisterWindow(widget);
    }

    void RegisterWindow(Window window)
    {
        windows.Add(window);
        if (!suspended) ShowAtBack(window);
    }

    static void ShowAtBack(Window window)
    {
        window.Show();
        Native.Back(window);
    }

    public void SetSuspended(bool value)
    {
        if (suspended == value) return;
        suspended = value;
        if (suspended)
        {
            timer.Stop();
            foreach (var window in windows) window.Hide();
        }
        else
        {
            foreach (var window in windows) ShowAtBack(window);
            if (settings.Clock)
            {
                Tick();
                timer.Start();
            }
        }
    }

    sealed class DesktopClockDial(Brush accent, bool seconds) : FrameworkElement
    {
        DateTime time;

        public void SetTime(DateTime now)
        {
            if (time == now) return;
            time = now;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var center = new Point(ActualWidth / 2, ActualHeight / 2);
            double radius = Math.Min(ActualWidth, ActualHeight) / 2 - 2;
            if (radius <= 0) return;

            Point At(double turns, double distance)
            {
                double angle = turns * Math.Tau;
                return new Point(center.X + Math.Sin(angle) * radius * distance,
                    center.Y - Math.Cos(angle) * radius * distance);
            }

            var ring = new Pen(Chrome(ThemeTone.Edge, "#705E82A8"), 1);
            dc.DrawEllipse(Chrome(ThemeTone.Inset, "#47354761"), ring, center, radius, radius);
            var markers = new Pen(Muted, 1);
            var quarters = new Pen(accent, 2);
            for (int tick = 0; tick < 12; tick++)
            {
                bool major = tick % 3 == 0;
                dc.DrawLine(major ? quarters : markers, At(tick / 12d, major ? .77 : .83), At(tick / 12d, .91));
            }

            Pen Hand(Brush color, double width) =>
                new(color, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawLine(Hand(Text, 3.2), center, At((time.Hour + time.Minute / 60d) / 12d, .47));
            dc.DrawLine(Hand(Text, 2.2), center, At((time.Minute + time.Second / 60d) / 60d, .67));
            if (seconds) dc.DrawLine(Hand(accent, 1), center, At(time.Second / 60d, .75));
            dc.DrawEllipse(accent, null, center, 2.5, 2.5);
        }
    }

    public void Dispose()
    {
        timer.Stop();
        clearWidgetUpdates();
        foreach (var window in windows) window.Close();
        windows.Clear();
        time = null;
        date = null;
        dial = null;
    }
}
