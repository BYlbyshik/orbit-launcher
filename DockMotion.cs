using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Orbit;

sealed class DockMotion(Func<bool> allowMotion)
{
    readonly List<Slot> slots = new();
    FrameworkElement? dock;
    double? pointer;
    double sweptMin = double.PositiveInfinity;
    double sweptMax = double.NegativeInfinity;
    TimeSpan? lastFrame;
    bool running;

    RadialGradientBrush? reflection;
    Border? film;
    double highlightX;

    internal Border CreateReflection()
    {
        reflection = new RadialGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(204, 255, 182, 183), 0), new(Color.FromArgb(174, 255, 27, 55), .22),
            new(Color.FromArgb(0, 245, 0, 47), 1)
        }) { MappingMode = BrushMappingMode.Absolute, RadiusX = 124, RadiusY = 62 };
        film = new Border { CornerRadius = new(18), Background = reflection, Opacity = 0 };
        return new Border { CornerRadius = new(18), Child = film, IsHitTestVisible = false,
            Background = new LinearGradientBrush(Color.FromArgb(40, 255, 218, 228), Color.FromArgb(22, 237, 7, 42), 96) };
    }

    bool StepReflection(double dt)
    {
        if (reflection is null || film is null) return false;
        double target = pointer.HasValue ? .8 : 0;
        double next = pointer ?? highlightX;
        if (film.Opacity == 0) highlightX = next;
        highlightX += (next - highlightX) * (1 - Math.Exp(-dt / .055));
        if (Math.Abs(next - highlightX) < .1) highlightX = next;
        reflection.Center = reflection.GradientOrigin = new Point(highlightX, -2);
        film.Opacity += (target - film.Opacity) * (1 - Math.Exp(-dt / .07));
        if (Math.Abs(target - film.Opacity) < .004) film.Opacity = target;
        return film.Opacity != target || highlightX != next;
    }

    public void Attach(FrameworkElement surface)
    {
        dock = surface;
        surface.MouseMove += (_, e) =>
        {
            if (!allowMotion()) { Stop(clear: true); return; }
            double x = e.GetPosition(surface).X;
            sweptMin = Math.Min(sweptMin, Math.Min(pointer ?? x, x));
            sweptMax = Math.Max(sweptMax, Math.Max(pointer ?? x, x));
            pointer = x;
            Start();
        };
        surface.MouseLeave += (_, _) => { pointer = null; Start(); };
        surface.Unloaded += (_, _) => Stop(clear: true);
        surface.IsVisibleChanged += (_, _) => { if (!surface.IsVisible) Stop(clear: true); };
    }

    void Start()
    {
        if (running || dock?.IsVisible != true) return;
        running = true;
        lastFrame = null;
        CompositionTarget.Rendering += Frame;
    }

    void Stop(bool clear)
    {
        if (running)
        {
            running = false;
            CompositionTarget.Rendering -= Frame;
        }
        if (!clear) return;
        if (film != null) film.Opacity = 0;
        pointer = null;
        sweptMin = double.PositiveInfinity;
        sweptMax = double.NegativeInfinity;
        foreach (var slot in slots) slot.Clear();
    }

    void Frame(object? sender, EventArgs e)
    {
        if (dock?.IsVisible != true || !allowMotion()) { Stop(clear: true); return; }
        var mark = ((RenderingEventArgs)e).RenderingTime;
        if (mark == lastFrame) return;
        double dt = Math.Clamp(lastFrame is { } previous ? (mark - previous).TotalSeconds : .016, .001, .05);
        lastFrame = mark;
        bool moving = StepReflection(dt);
        foreach (var slot in slots)
        {
            if (!slot.Anchor.IsLoaded) continue;
            double center = slot.Anchor.TranslatePoint(new Point(slot.Anchor.ActualWidth / 2, 0), dock).X;
            double offset = pointer is double x ? center - x : double.PositiveInfinity;
            double distance = Math.Abs(offset);
            double target = Math.Pow(Math.Max(0, 1 - distance / 96), 1.45);
            double spread = Math.Tanh(offset / 25) * Math.Max(0, 1 - distance / 134) * 13;
            bool crossed = sweptMax - sweptMin > 14 && center >= sweptMin - 7 && center <= sweptMax + 7;
            moving |= slot.Step(target, spread, crossed, dt);
        }
        sweptMin = sweptMax = pointer ?? double.NaN;
        if (pointer is null) { sweptMin = double.PositiveInfinity; sweptMax = double.NegativeInfinity; }
        if (!moving) Stop(clear: false);
    }

    public FrameworkElement Wrap(FrameworkElement icon, Brush accent, FrameworkElement anchor, FrameworkElement card)
    {
        var art = new Grid { Width = 36, Height = 36 };
        var fill = new RadialGradientBrush();
        var center = new GradientStop(((SolidColorBrush)accent).Color, 0);
        BindingOperations.SetBinding(center, GradientStop.ColorProperty,
            new Binding(nameof(SolidColorBrush.Color)) { Source = accent });
        fill.GradientStops.Add(center);
        fill.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        var halo = new Ellipse
        {
            Margin = new Thickness(-9), IsHitTestVisible = false, Opacity = 0, Fill = fill
        };
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        art.Children.Add(halo);
        art.Children.Add(icon);
        slots.Add(new Slot(art, halo, anchor, card));
        return art;
    }

    sealed class Slot
    {
        public readonly FrameworkElement Anchor;
        readonly FrameworkElement halo;
        readonly TranslateTransform spacing = new();
        readonly ScaleTransform scale = new(1, 1);
        readonly TranslateTransform shift = new();
        double current;
        double impulse;

        public Slot(FrameworkElement art, FrameworkElement halo, FrameworkElement anchor, FrameworkElement card)
        {
            Anchor = anchor;
            card.RenderTransform = spacing;
            this.halo = halo;
            var transforms = new TransformGroup();
            transforms.Children.Add(scale);
            transforms.Children.Add(shift);
            art.RenderTransform = transforms;
            art.RenderTransformOrigin = new Point(.5, .82);
        }

        public bool Step(double target, double spread, bool crossed, double dt)
        {
            impulse = crossed ? Math.Max(impulse, .68) : impulse * Math.Exp(-dt * 12);
            if (impulse < .004) impulse = 0;
            double desired = Math.Max(target, impulse);
            current += (desired - current) * (1 - Math.Exp(-dt / (desired > current ? .034 : .069)));
            if (Math.Abs(current - desired) < .003) current = desired;
            spacing.X += (spread - spacing.X) * (1 - Math.Exp(-dt / .065));
            if (Math.Abs(spacing.X - spread) < .04) spacing.X = spread;
            Draw();
            return current != desired || impulse > 0 || spacing.X != spread;
        }

        public void Clear()
        {
            current = impulse = spacing.X = 0;
            Draw();
        }

        void Draw()
        {
            scale.ScaleX = scale.ScaleY = 1 + .46 * current;
            shift.Y = -7 * current;
            halo.Opacity = .38 * current;
        }
    }
}
