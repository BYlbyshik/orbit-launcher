using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    readonly Dictionary<char, Window> captureSamples = new();

    void OpenCaptureSample(char label)
    {
        if (captureSamples.TryGetValue(label, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        bool alternate = label == 'B';
        string title = "Тестовый экран " + label;
        var work = SystemParameters.WorkArea;
        var sample = new Window
        {
            Title = "Orbit · " + title, Width = Math.Min(1960, work.Width), Height = Math.Min(1120, work.Height),
            MinWidth = 390, MinHeight = 270, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = Chrome(ThemeTone.Window, "#182137"), Foreground = Text, FontFamily = launcher.FontFamily
        };
        sample.SourceInitialized += (_, _) => Native.SetDarkTitle(sample, !OrbitPalette.IsLight);
        captureSamples.Add(label, sample);

        var root = new DockPanel { Margin = new Thickness(18) };
        sample.Content = root;
        var heading = Label(title, 25, Text, true);
        heading.Margin = new Thickness(0, 0, 0, 12);
        DockPanel.SetDock(heading, Dock.Top);
        root.Children.Add(heading);
        var elapsed = Label("00:00", 16, Muted);
        elapsed.Margin = new Thickness(0, 10, 0, 0);
        DockPanel.SetDock(elapsed, Dock.Bottom);
        root.Children.Add(elapsed);

        var panel = Panel(Brush(alternate ? "#36283D" : "#1C3848"), 15);
        panel.ClipToBounds = true;
        root.Children.Add(panel);
        var stage = new Grid();
        panel.Child = stage;
        var stripes = new UniformGrid { Rows = 1 };
        stage.Children.Add(stripes);
        var divider = Brush(alternate ? "#5E4564" : "#365B70");
        for (int i = 0; i < 10; i++)
            stripes.Children.Add(new Border { BorderBrush = divider, BorderThickness = new Thickness(0, 0, 1, 0) });

        var offset = new TranslateTransform();
        var marker = new Border
        {
            Width = 60, Margin = new Thickness(0, 14, 0, 14), HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(10), Background = Brush(alternate ? "#F7A8CB" : "#88F1D9"),
            RenderTransform = offset
        };
        stage.Children.Add(marker);
        stage.SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged) return;
            double end = Math.Max(0, args.NewSize.Width - marker.Width);
            offset.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(alternate ? end : 0, alternate ? 0 : end, TimeSpan.FromSeconds(2))
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        };

        var watch = Stopwatch.StartNew();
        var tick = new DispatcherTimer(DispatcherPriority.Background, sample.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        tick.Tick += (_, _) => elapsed.Text = watch.Elapsed.ToString(@"mm\:ss");
        sample.Closed += (_, _) =>
        {
            tick.Stop();
            offset.BeginAnimation(TranslateTransform.XProperty, null);
            captureSamples.Remove(label);
        };
        sample.Show();
        tick.Start();
    }
}
