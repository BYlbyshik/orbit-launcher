using System;
using System.Globalization;
using System.Linq;
using System.Media;
using System.Windows.Controls.Primitives;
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
    const string DefaultIslandName = "Остров Orbit";
    readonly IslandCountdown islandCountdown = new(TimeProvider.System);
    readonly DispatcherTimer islandTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
    IslandSurface? island;

    string IslandName => string.IsNullOrWhiteSpace(settings.IslandName) ? DefaultIslandName : settings.IslandName;

    void RenameIsland(string name)
    {
        settings.IslandName = name;
        Save();
        island?.RefreshName();
        BuildLauncher();
    }

    void UpdateIslandTimer()
    {
        if (exiting) return;
        if (islandCountdown.Tick() && !preview)
        {
            SystemSounds.Asterisk.Play();
            tray.ShowBalloonTip(3500, IslandName, "Время вышло", System.Windows.Forms.ToolTipIcon.Info);
        }
        if (islandCountdown.State == CountdownState.Running && !preview) islandTimer.Start();
        else islandTimer.Stop();
        island?.RefreshCountdown();
    }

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
        var nameActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var rename = Button(Label(IslandName, 12, Accent, true), () =>
        {
            if (EditText("Название острова", "Введите название", IslandName, 32) is { } name) RenameIsland(name);
        }, Chrome(ThemeTone.Control, "#39495880"));
        rename.ToolTip = "Переименовать остров";
        System.Windows.Automation.AutomationProperties.SetName(rename, "Переименовать остров");
        rename.Margin = new Thickness(0, 0, 4, 4);
        nameActions.Children.Add(rename);
        if (!string.IsNullOrWhiteSpace(settings.IslandName))
            nameActions.Children.Add(Button(Label("Сбросить имя", 12), () => RenameIsland("")));
        row.Children.Add(nameActions);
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

    void PreviewIsland(string output, bool timer)
    {
        var now = new DateTimeOffset(2026, 12, 20, 13, 42, 0, TimeSpan.Zero);
        systemTracks = new[] { new MusicTrack("demo", "Пример", "Northern Lights", "Studio Sessions", null,
            true, true, true, true, true, true, 76, 222, 0, now) };
        if (timer)
        {
            settings.IslandName = "Полярная станция";
            islandCountdown.Start(TimeSpan.FromMinutes(25));
            islandCountdown.Pause();
        }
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
        string dateSummary = "", compactSymbol = "";
        Action? refreshCountdownControls;
        Action? refreshVisibleShortcuts;
         Action? showTimer;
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
            var shell = Panel(Chrome(ThemeTone.Popup, "#F2192336"), 23, stroke: Chrome(ThemeTone.Edge, "#766D90AD"));
            shell.HorizontalAlignment = HorizontalAlignment.Center;
            shell.Child = pill;
            root.Children.Add(shell);
            root.Children.Add(bridge);

            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });
            var left = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            left.Children.Add(BuildActivityTabs(owner.MusicBody(owner.settings.IslandPlayer)));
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
            RefreshName();
        }

        public void RefreshName()
        {
            window.Title = owner.IslandName;
            pill.ToolTip = owner.IslandName;
            System.Windows.Automation.AutomationProperties.SetName(pill, owner.IslandName);
            UpdateMusic();
        }

        public void RefreshCountdown()
        {
            refreshCountdownControls?.Invoke();
            UpdateMusic();
        }

        FrameworkElement BuildActivityTabs(FrameworkElement music)
        {
            var root = new StackPanel();
            var tabs = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 7) };
            root.Children.Add(tabs);
            var contents = new Grid { Height = 142, ClipToBounds = true };
            root.Children.Add(contents);

            var shortcuts = new UniformGrid { Columns = 2, VerticalAlignment = VerticalAlignment.Top };
            void RefreshShortcuts()
            {
                shortcuts.Children.Clear();
                foreach (var item in owner.settings.Pins.Where(item => !owner.Hidden(item)).Take(6))
                {
                    var icon = AppIcon(item, 17);
                    icon.Margin = new Thickness(0, 0, 4, 0);
                    var name = Label(item.Name, 11);
                    name.TextTrimming = TextTrimming.CharacterEllipsis;
                    var row = new DockPanel();
                    row.Children.Add(icon);
                    row.Children.Add(name);
                    var open = Button(row, () =>
                    {
                        pinned = false;
                        Expand(false, animate: false);
                        owner.Launch(item);
                    }, Chrome(ThemeTone.Control, "#52475D80"), new Thickness(6, 6, 6, 6));
                    open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    open.Margin = new Thickness(0, 0, 4, 5);
                    open.ToolTip = item.Name;
                    System.Windows.Automation.AutomationProperties.SetName(open, "Открыть " + item.Name);
                    shortcuts.Children.Add(open);
                }
                if (shortcuts.Children.Count == 0)
                    shortcuts.Children.Add(Label("Закрепите приложения в доке", 12, Muted));
            }

            var pages = new (string Label, FrameworkElement Body)[]
            {
                ("Музыка", music), ("Таймер", BuildCountdownControls()), ("Запуск", shortcuts)
            };
            var buttons = new Button[pages.Length];
            int currentPage = 0;
            refreshVisibleShortcuts = () =>
            {
                if (currentPage == 2) RefreshShortcuts();
            };
            void Select(int selected)
            {
                currentPage = selected;
                refreshVisibleShortcuts();
                for (int i = 0; i < pages.Length; i++)
                {
                    pages[i].Body.Visibility = i == selected ? Visibility.Visible : Visibility.Collapsed;
                    buttons[i].Background = Chrome(i == selected ? ThemeTone.Selected : ThemeTone.Control,
                        i == selected ? "#7461759D" : "#404A5E7A");
                }
            }

            for (int i = 0; i < pages.Length; i++)
            {
                int index = i;
                var entry = pages[i];
                var tab = Button(Label(entry.Label, 11, Text), () => Select(index), padding: new Thickness(5, 6, 5, 6));
                buttons[i] = tab;
                tab.Margin = new Thickness(0, 0, 4, 0);
                tabs.Children.Add(tab);
                contents.Children.Add(entry.Body);
            }
            showTimer = () => Select(1);
            Select(0);
            return root;
        }

        FrameworkElement BuildCountdownControls()
        {
            var countdown = owner.islandCountdown;
            var panel = new StackPanel();
            var amount = Label("05:00", 23, owner.Accent, true);
            amount.FontFamily = new FontFamily("Bahnschrift");
            panel.Children.Add(amount);

            var progress = new ScaleTransform();
            var fill = Panel(owner.Accent, 2);
            fill.RenderTransform = progress;
            var bar = Panel(Chrome(ThemeTone.Inset, "#8057799B"), 2);
            bar.Height = 3;
            bar.Margin = new Thickness(0, 3, 0, 8);
            bar.ClipToBounds = true;
            bar.Child = fill;
            panel.Children.Add(bar);

            var durationRow = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            var input = Input(out var minutes, "Минуты", owner.Accent,
                countdown.Duration > TimeSpan.Zero ? countdown.Duration.TotalMinutes.ToString("0") : "5");
            minutes.MaxLength = 3;
            System.Windows.Automation.AutomationProperties.SetName(minutes, "Длительность таймера в минутах");
            input.Width = 50;
            input.Height = 36;
            DockPanel.SetDock(input, Dock.Left);
            durationRow.Children.Add(input);
            var presets = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center };
            foreach (int duration in new[] { 5, 15, 25 })
            {
                var preset = Button(Label($"{duration} м", 11), () => minutes.Text = duration.ToString(),
                    Chrome(ThemeTone.Control, "#52475D80"), new Thickness(6, 4, 6, 4));
                preset.Margin = new Thickness(0, 0, 3, 0);
                presets.Children.Add(preset);
            }
            durationRow.Children.Add(presets);
            panel.Children.Add(durationRow);

            bool ValidMinutes(out int value) => int.TryParse(minutes.Text, out value) && value is >= 1 and <= 720;
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            var primary = Button(null, () =>
            {
                switch (countdown.State)
                {
                    case CountdownState.Running: countdown.Pause(); break;
                    case CountdownState.Paused: countdown.Resume(); break;
                    default:
                        if (ValidMinutes(out int value)) countdown.Start(TimeSpan.FromMinutes(value));
                        break;
                }
                owner.UpdateIslandTimer();
                if (owner.preview) RefreshCountdown();
            }, owner.Accent, new Thickness(8, 5, 8, 5));
            var reset = Button(Label("Сбросить", 12), () =>
            {
                countdown.Reset();
                owner.UpdateIslandTimer();
                if (owner.preview) RefreshCountdown();
            }, Chrome(ThemeTone.Control, "#52475D80"), new Thickness(8, 5, 8, 5));
            primary.Margin = new Thickness(0, 0, 5, 0);
            actions.Children.Add(primary);
            actions.Children.Add(reset);
            panel.Children.Add(actions);

            CountdownState? displayedState = null;
            void Update()
            {
                bool active = countdown.State is CountdownState.Paused or CountdownState.Running;
                amount.Text = countdown.State == CountdownState.Finished ? "Время вышло"
                    : active ? IslandCountdown.FormatRemaining(countdown.Remaining)
                    : ValidMinutes(out int duration) ? IslandCountdown.FormatRemaining(TimeSpan.FromMinutes(duration)) : "01–720 мин";
                progress.ScaleX = countdown.Duration > TimeSpan.Zero
                    ? Math.Clamp(countdown.Remaining / countdown.Duration, 0, 1)
                    : 0;
                primary.IsEnabled = active || ValidMinutes(out _);
                if (displayedState == countdown.State) return;
                displayedState = countdown.State;
                durationRow.IsEnabled = !active;
                reset.Visibility = countdown.State == CountdownState.Ready ? Visibility.Collapsed : Visibility.Visible;
                string label = countdown.State switch
                {
                    CountdownState.Running => "Пауза",
                    CountdownState.Paused => "Продолжить",
                    CountdownState.Finished => "Запустить снова",
                    _ => "Запустить"
                };
                primary.Content = Label(label, 12, Dark, true);
                System.Windows.Automation.AutomationProperties.SetName(primary, label);
            }
            minutes.TextChanged += (_, _) => Update();
            refreshCountdownControls = Update;
            Update();
            return panel;
        }

        void ScheduleCollapse()
        {
            if (!expanded) return;
            collapse.Stop();
            collapse.Start();
        }

        void UpdateClock(DateTime now)
        {
            largeTime.Text = now.ToString("HH:mm");
            dateSummary = date.Text = now.ToString("ddd, d MMMM", CultureInfo.GetCultureInfo("ru-RU"));
            UpdateMusic();
        }

        void UpdateMusic()
        {
            var track = owner.SelectedMusic(owner.settings.IslandPlayer);
            var state = owner.islandCountdown.State;
            bool timerShown = state != CountdownState.Ready;
            bool playingNow = !timerShown && track?.Playing == true;
            activity.Text = state switch
            {
                CountdownState.Finished => "Время вышло",
                CountdownState.Paused => "Таймер на паузе",
                CountdownState.Running => "Таймер",
                _ => playingNow ? track!.Title : owner.IslandName
            };
            status.Text = playingNow ? (string.IsNullOrWhiteSpace(track!.Artist) ? track.Source : track.Artist)
                : timerShown ? owner.IslandName : dateSummary;
            time.Text = timerShown ? IslandCountdown.FormatRemaining(owner.islandCountdown.Remaining) : largeTime.Text;
            var art = playingNow && owner.settings.IslandPlayer.MusicArtwork ? track?.Art : null;
            string symbol = timerShown ? "\uE916" : playingNow ? "\uE8D6" : "\uE823";
            if (art != artwork || symbol != compactSymbol)
            {
                artwork = art;
                compactSymbol = symbol;
                thumbnail.Background = art is null ? Chrome(ThemeTone.Inset, "#483D5877")
                    : new ImageBrush(art) { Stretch = Stretch.UniformToFill };
                thumbnail.Child = art is null ? Glyph(symbol, 14, owner.Accent) : null;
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
            if (open)
            {
                if (owner.islandCountdown.State != CountdownState.Ready) showTimer?.Invoke();
                else refreshVisibleShortcuts?.Invoke();
                 bridge.Visibility = flyout.Visibility = Visibility.Visible;
            }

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
            var size = new Size(466, 310);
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
