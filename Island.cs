using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    IslandSurface? island;

    void LayoutIsland()
    {
        if (preview || exiting) return;
        if (!settings.IslandEnabled)
        {
            island?.Dispose();
            island = null;
            return;
        }

        island ??= new IslandSurface(this);
        island.Layout(SystemParameters.WorkArea, !fullscreen || !settings.IslandHideFullscreen);
    }

    void ToggleIsland()
    {
        settings.IslandEnabled = !settings.IslandEnabled;
        Save();
        LayoutIsland();
    }

    FrameworkElement IslandOptions()
    {
        var row = new StackPanel();
        var position = new MonitorPicker<IslandAnchor>(new[]
        {
            (IslandAnchor.Center, "По центру"), (IslandAnchor.Left, "Слева"), (IslandAnchor.Right, "Справа")
        }, settings.IslandAnchor);
        var hover = Option("Раскрывать при наведении", settings.IslandOnHover);
        var fullscreenOption = Option("Скрывать в полноэкранном режиме", settings.IslandHideFullscreen);
        void Change()
        {
            settings.IslandAnchor = position.Value;
            settings.IslandOnHover = hover.IsChecked == true;
            settings.IslandHideFullscreen = fullscreenOption.IsChecked == true;
            Save();
            LayoutIsland();
        }
        position.Changed += Change;
        hover.Checked += (_, _) => Change();
        hover.Unchecked += (_, _) => Change();
        fullscreenOption.Checked += (_, _) => Change();
        fullscreenOption.Unchecked += (_, _) => Change();
        row.Children.Add(position.Control);
        row.Children.Add(hover);
        row.Children.Add(fullscreenOption);
        row.Children.Add(Button(Label("Настроить плеер", 12), () =>
        {
            if (!EditConnectedWidget(settings.IslandPlayer)) return;
            Save();
            island?.Dispose();
            island = null;
            LayoutIsland();
        }, Chrome(ThemeTone.Control, "#39495880")));
        return row;
    }

    void PreviewIsland(string output)
    {
        var now = new DateTimeOffset(2026, 12, 20, 13, 42, 0, TimeSpan.Zero);
        systemTracks = new[] { new MusicTrack("demo", "Пример", "Northern Lights", "Studio Sessions", null,
            true, true, true, true, true, true, 76, 222, 0, now) };
        using var sample = new IslandSurface(this);
        sample.RenderPreview(output, now.DateTime);
    }

    sealed class IslandSurface : IDisposable
    {
        const double PillWidth = 278;
        const double ExpandedWidth = 422;
        readonly OrbitSession owner;
        readonly Window window = Floating("Orbit · Остров");
        readonly StackPanel root = new();
        readonly Border flyout;
        readonly Border bridge = new() { Height = 6, Width = PillWidth, Background = Brushes.Transparent };
        readonly Button pill;
        readonly Border thumbnail;
        readonly TextBlock activity, status, time, largeTime, date;
        readonly TranslateTransform rise = new(0, -7);
        readonly DispatcherTimer collapse = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(270) };
        readonly DispatcherTimer clock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        readonly StackPanel meter = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Rect work;
        bool expanded, pinned, playing;
        ImageSource? artwork;
        string dateSummary = "";
        int transition;

        public IslandSurface(OrbitSession owner)
        {
            this.owner = owner;
            window.Topmost = true;
            window.ShowActivated = false;
            window.SizeToContent = SizeToContent.WidthAndHeight;
            window.Content = root;
            window.SizeChanged += (_, _) => Position();

            var compact = new DockPanel();
            thumbnail = Panel(Chrome(ThemeTone.Inset, "#483D5877"), 8);
            thumbnail.Width = thumbnail.Height = 27;
            thumbnail.VerticalAlignment = VerticalAlignment.Center;
            thumbnail.Margin = new Thickness(0, 0, 9, 0);
            thumbnail.Child = Glyph("\uE823", 14, owner.Accent);
            compact.Children.Add(thumbnail);
            time = Label("", 13, owner.Accent, true);
            time.Margin = new Thickness(8, 0, 0, 0);
            time.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(time, Dock.Right);
            compact.Children.Add(time);
            DockPanel.SetDock(meter, Dock.Right);
            compact.Children.Add(meter);
            for (int i = 0; i < 4; i++)
            {
                meter.Children.Add(new Border { Width = 2, Height = 12 - (i % 3) * 2,
                    Margin = new Thickness(1.3, 0, 1.3, 0), Background = owner.Accent, CornerRadius = new CornerRadius(1),
                    RenderTransform = new ScaleTransform(1, .6), RenderTransformOrigin = new Point(.5, .5) });
            }
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            activity = Label("", 12.5, Text, true);
            activity.TextTrimming = TextTrimming.CharacterEllipsis;
            status = Label("", 10.5, Muted);
            status.TextTrimming = TextTrimming.CharacterEllipsis;
            labels.Children.Add(activity);
            labels.Children.Add(status);
            compact.Children.Add(labels);

            pill = Button(compact, () =>
            {
                pinned = !pinned;
                Expand(pinned);
            }, Brushes.Transparent, new Thickness(9, 5, 11, 5));
            pill.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            pill.Width = PillWidth;
            pill.Height = 42;
            pill.ToolTip = "Открыть или свернуть остров Orbit";
            System.Windows.Automation.AutomationProperties.SetName(pill, "Остров Orbit");
            var shell = Panel(Chrome(ThemeTone.Popup, "#F2192336"), 23, stroke: Chrome(ThemeTone.Edge, "#766D90AD"));
            shell.HorizontalAlignment = HorizontalAlignment.Center;
            shell.Child = pill;
            root.Children.Add(shell);
            root.Children.Add(bridge);

            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });
            var left = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            var playerHeading = Label("СЕЙЧАС ИГРАЕТ", 10, owner.Accent, true);
            playerHeading.Margin = new Thickness(0, 0, 0, 8);
            left.Children.Add(playerHeading);
            left.Children.Add(owner.MusicBody(owner.settings.IslandPlayer));
            content.Children.Add(left);

            var rail = Panel(Chrome(ThemeTone.Inset, "#433A526F"), 16, new Thickness(8, 5, 8, 8));
            var railContent = new StackPanel();
            var clockLabels = new StackPanel { Margin = new Thickness(3, 4, 3, 4) };
            largeTime = Label("", 26, Text, true);
            date = Label("", 11, Muted);
            date.TextWrapping = TextWrapping.Wrap;
            clockLabels.Children.Add(largeTime);
            clockLabels.Children.Add(date);
            railContent.Children.Add(WidgetCalendar.Attach(clockLabels, owner.Accent));

            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 5, 0, 0) };
            void AddAction(string symbol, string label, Action click)
            {
                var button = Button(Glyph(symbol, 15, owner.Accent), () => { pinned = false; Expand(false, animate: false); click(); },
                    Chrome(ThemeTone.Control, "#52475D80"), new Thickness(11, 7, 11, 7));
                button.ToolTip = label;
                button.Margin = new Thickness(2, 0, 2, 0);
                System.Windows.Automation.AutomationProperties.SetName(button, label);
                actions.Children.Add(button);
            }
            AddAction("\uE8F1", "Добавить виджет на рабочий стол", () => owner.OpenWidgetLibrary(null));
            AddAction("\uE713", "Настройки острова", () => { owner.settingsGroup = SettingsGroup.Island; owner.Open("Настройки"); });
            railContent.Children.Add(actions);
            rail.Child = railContent;
            Grid.SetColumn(rail, 1);
            content.Children.Add(rail);

            flyout = Panel(Chrome(ThemeTone.Window, "#F51B2A40"), 22, new Thickness(13), Chrome(ThemeTone.Edge, "#727494AC"));
            flyout.Width = ExpandedWidth;
            flyout.Child = content;
            flyout.RenderTransform = rise;
            flyout.Opacity = 0;
            root.Children.Add(flyout);
            bridge.Visibility = flyout.Visibility = Visibility.Collapsed;

            shell.MouseEnter += (_, _) =>
            {
                collapse.Stop();
                if (owner.settings.IslandOnHover && !owner.modal) Expand(true);
            };
            window.MouseEnter += (_, _) => collapse.Stop();
            window.MouseLeave += (_, _) => ScheduleCollapse();
            flyout.PreviewMouseDown += (_, _) => pinned = true;
            window.Deactivated += (_, _) => ScheduleCollapse();
            window.PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                pinned = false;
                Expand(false);
                e.Handled = true;
            };
            collapse.Tick += (_, _) =>
            {
                collapse.Stop();
                if (MenuTheme.IsMenuOpen || Mouse.Captured is not null) { ScheduleCollapse(); return; }
                if (!window.IsMouseOver && (!pinned || !window.IsActive))
                {
                    pinned = false;
                    Expand(false);
                }
            };
            clock.Tick += (_, _) => UpdateClock(DateTime.Now);
            owner.WatchMusic(shell, UpdateMusic);
            UpdateClock(DateTime.Now);
            UpdateMusic();
        }

        void ScheduleCollapse()
        {
            if (!expanded) return;
            collapse.Stop();
            collapse.Start();
        }

        void UpdateClock(DateTime now)
        {
            time.Text = largeTime.Text = now.ToString("HH:mm");
            dateSummary = date.Text = now.ToString("ddd, d MMMM", CultureInfo.GetCultureInfo("ru-RU"));
            if (!playing) status.Text = dateSummary;
        }

        void UpdateMusic()
        {
            var track = owner.SelectedMusic(owner.settings.IslandPlayer);
            bool playingNow = track?.Playing == true;
            activity.Text = playingNow ? track!.Title : "Остров Orbit";
            status.Text = playingNow ? (string.IsNullOrWhiteSpace(track!.Artist) ? track.Source : track.Artist)
                : dateSummary;
            var art = playingNow && owner.settings.IslandPlayer.MusicArtwork ? track?.Art : null;
            if (art != artwork || playingNow != playing)
            {
                artwork = art;
                thumbnail.Background = art is null ? Chrome(ThemeTone.Inset, "#483D5877")
                    : new ImageBrush(art) { Stretch = Stretch.UniformToFill };
                thumbnail.Child = art is null ? Glyph(playingNow ? "\uE8D6" : "\uE823", 14, owner.Accent) : null;
            }
            if (playing == playingNow)
            {
                meter.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
            playing = playingNow;
            meter.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
            for (int i = 0; i < meter.Children.Count; i++)
            {
                var transform = (ScaleTransform)((Border)meter.Children[i]).RenderTransform;
                var animation = playing && !owner.preview && SystemParameters.ClientAreaAnimation
                    ? new DoubleAnimation(.32, 1, TimeSpan.FromMilliseconds(235 + i * 95))
                    { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase() } : null;
                transform.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
            }
        }

        void Expand(bool open, bool animate = true)
        {
            if (open == expanded && (animate || flyout.Visibility == Visibility.Collapsed)) return;
            expanded = open;
            int request = ++transition;
            if (open) bridge.Visibility = flyout.Visibility = Visibility.Visible;

            if (!animate || owner.preview || !SystemParameters.ClientAreaAnimation)
            {
                flyout.BeginAnimation(UIElement.OpacityProperty, null);
                rise.BeginAnimation(TranslateTransform.YProperty, null);
                flyout.Opacity = open ? 1 : 0;
                rise.Y = 0;
                if (!open) bridge.Visibility = flyout.Visibility = Visibility.Collapsed;
                return;
            }

            var duration = TimeSpan.FromMilliseconds(open ? 205 : 145);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var fade = new DoubleAnimation(flyout.Opacity, open ? 1 : 0, duration) { EasingFunction = ease };
            var slide = new DoubleAnimation(rise.Y, open ? 0 : -7, duration) { EasingFunction = ease };
            fade.Completed += (_, _) =>
            {
                if (request == transition && !open) bridge.Visibility = flyout.Visibility = Visibility.Collapsed;
            };
            flyout.BeginAnimation(UIElement.OpacityProperty, fade);
            rise.BeginAnimation(TranslateTransform.YProperty, slide);
        }

        void Position()
        {
            if (work.IsEmpty || work.Width == 0) return;
            double width = window.ActualWidth > 0 ? window.ActualWidth : PillWidth;
            double center = owner.settings.IslandAnchor switch
            {
                IslandAnchor.Left => work.Left + flyout.Width / 2 + 14,
                IslandAnchor.Right => work.Right - flyout.Width / 2 - 14,
                _ => work.Left + work.Width / 2
            };
            window.Left = Math.Clamp(center - width / 2, work.Left, Math.Max(work.Left, work.Right - width));
            window.Top = work.Top + 8;
        }

        public void Layout(Rect area, bool visible)
        {
            bool sizeChanged = work != area;
            work = area;
            if (sizeChanged) flyout.Width = Math.Min(ExpandedWidth, Math.Max(PillWidth, work.Width - 16));
            if (visible && !window.IsVisible)
            {
                Position();
                window.Show();
                clock.Start();
                UpdateClock(DateTime.Now);
            }
            else if (!visible && window.IsVisible)
            {
                pinned = false;
                Expand(false, animate: false);
                collapse.Stop();
                clock.Stop();
                window.Hide();
            }
            if (visible) Position();
        }

        public void RenderPreview(string output, DateTime now)
        {
            UpdateClock(now);
            Expand(true, animate: false);
            window.Content = null;
            var frame = new Border { Background = Brush("#172539"), Padding = new Thickness(22), Child = root };
            var size = new Size(466, 246);
            frame.Measure(size);
            frame.Arrange(new Rect(size));
            frame.UpdateLayout();
            SavePreview(frame, output, (int)size.Width, (int)size.Height);
        }

        public void Dispose()
        {
            collapse.Stop();
            clock.Stop();
            window.Close();
        }
    }
}
