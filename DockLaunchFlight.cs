using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    readonly HashSet<Window> dockFlights = new();

    void CloseDockFlights()
    {
        foreach (var flight in new List<Window>(dockFlights)) flight.Close();
    }

    void ShowDockLaunch(Item item, FrameworkElement origin, Point? destination = null, bool restoring = false)
    {
        if (exiting || !settings.DockEffects || !UseMotion ||
            !origin.IsLoaded || PresentationSource.FromVisual(origin) is null) return;

        var start = origin.PointToScreen(new Point(origin.ActualWidth / 2, origin.ActualHeight / 2));
        if (destination is null)
        {
            var screen = System.Windows.Forms.Screen.FromPoint(
                new System.Drawing.Point((int)start.X, (int)start.Y)).WorkingArea;
            destination = new Point(screen.Left + screen.Width / 2d, screen.Top + screen.Height / 2d);
        }

        PlayDockFlight(item, start, destination.Value, restoring: restoring);
    }

    void PlayDockFlight(Item item, Point start, Point end, DockMinimizeEffect minimize = DockMinimizeEffect.Off, bool restoring = false)
    {
        if (dockFlights.Count >= 2) CloseDockFlights();
        bool shrinking = minimize != DockMinimizeEffect.Off;
        bool windowFlight = restoring || shrinking;
        var motion = new Window
        {
            Title = "Orbit", WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            ShowActivated = false, Topmost = true, Focusable = false, IsHitTestVisible = false,
            Width = windowFlight ? 156 : 94, Height = windowFlight ? 106 : 94, Opacity = 0
        };
        var body = new Grid { IsHitTestVisible = false };
        Border? windowFace = null;
        if (windowFlight)
        {
            windowFace = Panel(Chrome(ThemeTone.Popup, "#F0293651"), 17,
                new Thickness(10, 7, 10, 7), Chrome(ThemeTone.Edge, "#86A7C9F0"));
            windowFace.Margin = new Thickness(10, 9, 10, 9);
            var grip = Panel(Accent, 2);
            grip.Width = 22;
            grip.Height = 3;
            grip.Opacity = .55;
            grip.VerticalAlignment = VerticalAlignment.Top;
            windowFace.Child = grip;
            body.Children.Add(windowFace);
        }
        var halo = new System.Windows.Shapes.Ellipse
        {
            Width = 81, Height = 81,
            Fill = new RadialGradientBrush(((SolidColorBrush)Accent).Color, Colors.Transparent),
            Opacity = .38
        };
        body.Children.Add(halo);
        var icon = AppIcon(item, shrinking ? 38 : 46);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        body.Children.Add(icon);
        var scale = new ScaleTransform(.74, .74);
        body.RenderTransformOrigin = new Point(.5, .5);
        body.RenderTransform = scale;
        motion.Content = body;
        motion.SourceInitialized += (_, _) => Native.MakeOverlayClickThrough(new WindowInteropHelper(motion).Handle);

        var clock = Stopwatch.StartNew();
        var watchdog = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(680) };
        nint handle = 0;
        Size pixelSize = default;
        TimeSpan? drawnFrame = null;
        double duration = Math.Clamp((end - start).Length * .18 + 215, 260, 425);
        void ReadSize()
        {
            if (Native.GetWindowRect(handle, out var rect))
                pixelSize = new Size(rect.Right - rect.Left, rect.Bottom - rect.Top);
        }
        motion.DpiChanged += (_, _) => ReadSize();
        void Draw(object? _, EventArgs __)
        {
            var frame = ((RenderingEventArgs)__).RenderingTime;
            if (drawnFrame == frame) return;
            drawnFrame = frame;
            double t = Math.Clamp(clock.Elapsed.TotalMilliseconds / duration, 0, 1);
            if (t >= 1 || exiting || fullscreen) { motion.Close(); return; }
            double travel = t * t * (3 - 2 * t);
            double bend = Math.Min(windowFlight ? 62 : 82, (end - start).Length * .14) * Math.Sin(Math.PI * travel);
            var position = new Point(start.X + (end.X - start.X) * travel,
                start.Y + (end.Y - start.Y) * travel - bend);
            Native.PlaceOverlay(handle, position, pixelSize);
            if (shrinking)
            {
                scale.ScaleX = 1 - .85 * Math.Pow(travel, .78);
                scale.ScaleY = 1 - .89 * Math.Pow(travel, minimize == DockMinimizeEffect.Fold ? .45 : .9);
                windowFace!.Opacity = 1 - .7 * travel;
                motion.Opacity = Math.Min(1, .32 + 8 * t) * (1 - Math.Pow(travel, 4));
            }
            else if (restoring)
            {
                scale.ScaleX = .22 + .78 * travel;
                scale.ScaleY = .16 + .84 * Math.Pow(travel, .8);
                windowFace!.Opacity = .28 + .72 * travel;
                motion.Opacity = Math.Min(1, .32 + 8 * t) * (1 - Math.Pow(travel, 4));
            }
            else
            {
                scale.ScaleX = scale.ScaleY = .74 + Math.Sin(travel * Math.PI) * .44 - .36 * travel;
                motion.Opacity = Math.Min(1, .2 + t * 9) * (1 - Math.Pow(travel, 4));
            }
        }

        watchdog.Tick += (_, _) => motion.Close();
        motion.Closed += (_, _) =>
        {
            watchdog.Stop();
            CompositionTarget.Rendering -= Draw;
            dockFlights.Remove(motion);
        };
        try { motion.Show(); }
        catch (InvalidOperationException) { return; }
        dockFlights.Add(motion);
        handle = new WindowInteropHelper(motion).Handle;
        ReadSize();
        Native.PlaceOverlay(handle, start, pixelSize);
        CompositionTarget.Rendering += Draw;
        watchdog.Start();
    }
}
