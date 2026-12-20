using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    void ShowDockLaunch(Item item, FrameworkElement origin, Point? destination = null)
    {
        if (exiting || !settings.DockEffects || !SystemParameters.ClientAreaAnimation ||
            !origin.IsLoaded || PresentationSource.FromVisual(origin) is null) return;

        var start = origin.PointToScreen(new Point(origin.ActualWidth / 2, origin.ActualHeight / 2));
        if (destination is null)
        {
            var screen = System.Windows.Forms.Screen.FromPoint(
                new System.Drawing.Point((int)start.X, (int)start.Y)).WorkingArea;
            destination = new Point(screen.Left + screen.Width / 2d, screen.Top + screen.Height / 2d);
        }

        Point end = destination.Value;
        var motion = new Window
        {
            Title = "Orbit", WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            ShowActivated = false, Topmost = true, Focusable = false, IsHitTestVisible = false,
            Width = 94, Height = 94, Opacity = 0
        };
        var body = new Grid { IsHitTestVisible = false };
        var halo = new System.Windows.Shapes.Ellipse
        {
            Width = 81, Height = 81,
            Fill = new RadialGradientBrush(((SolidColorBrush)Accent).Color, Colors.Transparent),
            Opacity = .38
        };
        body.Children.Add(halo);
        var icon = AppIcon(item, 46);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        body.Children.Add(icon);
        var scale = new ScaleTransform(.74, .74);
        body.RenderTransformOrigin = new Point(.5, .5);
        body.RenderTransform = scale;
        motion.Content = body;
        motion.SourceInitialized += (_, _) => Native.MakeOverlayClickThrough(new WindowInteropHelper(motion).Handle);

        var clock = Stopwatch.StartNew();
        nint handle = 0;
        double duration = Math.Clamp((end - start).Length * .26 + 240, 280, 475);
        void Draw(object? _, EventArgs __)
        {
            double t = Math.Clamp(clock.Elapsed.TotalMilliseconds / duration, 0, 1);
            if (t >= 1 || exiting) { motion.Close(); return; }
            double travel = t * t * (3 - 2 * t);
            double bend = Math.Min(90, (end - start).Length * .14) * Math.Sin(Math.PI * travel);
            var position = new Point(start.X + (end.X - start.X) * travel,
                start.Y + (end.Y - start.Y) * travel - bend);
            Native.PlaceOverlay(handle, position);
            scale.ScaleX = scale.ScaleY = .74 + Math.Sin(travel * Math.PI) * .44 - .36 * travel;
            motion.Opacity = Math.Min(1, .2 + t * 9) * (1 - Math.Pow(travel, 4));
        }

        motion.Closed += (_, _) => CompositionTarget.Rendering -= Draw;
        try { motion.Show(); }
        catch (InvalidOperationException) { return; }
        handle = new WindowInteropHelper(motion).Handle;
        Native.PlaceOverlay(handle, start);
        CompositionTarget.Rendering += Draw;
    }
}
