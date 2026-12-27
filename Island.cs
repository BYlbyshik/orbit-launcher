using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
    MusicTrack? lastIslandTrack;

    MusicTrack? IslandTrack()
    {
        var current = SelectedMusic(settings.IslandPlayer, lastIslandTrack);
        string source = settings.IslandPlayer.Source;
        if (current is not null && (!settings.IslandKeepMedia || current.Playing || source.Length > 0 ||
            lastIslandTrack is null || lastIslandTrack.Id == current.Id))
            return lastIslandTrack = current;

        if (!settings.IslandKeepMedia || lastIslandTrack is not { } last ||
            source.Length > 0 && !string.Equals(last.Id, source, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!last.Playing && !last.CanPlay && !last.CanPause && !last.CanPrevious && !last.CanNext && !last.CanSeek)
            return last;

        return lastIslandTrack = last with
        {
            Playing = false, CanPlay = false, CanPause = false, CanPrevious = false, CanNext = false,
            CanSeek = false, Position = last.CurrentPosition
        };
    }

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
        island.Layout(SystemParameters.WorkArea, !ConsoleQuiet && (!fullscreen || !settings.IslandHideFullscreen));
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
        var size = new MonitorPicker<IslandSize>(new[]
        {
            (IslandSize.Compact, "Компактная панель"), (IslandSize.Standard, "Обычная панель"), (IslandSize.Wide, "Широкая панель")
        }, settings.IslandSize);
        size.Control.Margin = new Thickness(0, 5, 0, 0);
        var hover = Option("Раскрывать при наведении", settings.IslandOnHover);
        var fullscreenOption = Option("Скрывать в полноэкранном режиме", settings.IslandHideFullscreen);
        var keepMedia = Option("Держать плеер в компактной плашке", settings.IslandKeepMedia);
        var prioritizeCalls = Option("Показывать звонок вместо музыки", settings.IslandPrioritizeCalls);
        void Change()
        {
            settings.IslandAnchor = position.Value;
            settings.IslandSize = size.Value;
            settings.IslandOnHover = hover.IsChecked == true;
            settings.IslandHideFullscreen = fullscreenOption.IsChecked == true;
            settings.IslandKeepMedia = keepMedia.IsChecked == true;
            settings.IslandPrioritizeCalls = prioritizeCalls.IsChecked == true;
            Save();
            island?.RefreshCountdown();
            LayoutIsland();
        }
        position.Changed += Change;
        size.Changed += Change;
        hover.Checked += (_, _) => Change();
        hover.Unchecked += (_, _) => Change();
        fullscreenOption.Checked += (_, _) => Change();
        fullscreenOption.Unchecked += (_, _) => Change();
        keepMedia.Checked += (_, _) => Change();
        keepMedia.Unchecked += (_, _) => Change();
        prioritizeCalls.Checked += (_, _) => Change();
        prioritizeCalls.Unchecked += (_, _) => Change();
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
        row.Children.Add(size.Control);
        row.Children.Add(hover);
        row.Children.Add(fullscreenOption);
        row.Children.Add(keepMedia);
        if (OrbitComponents.Transport) row.Children.Add(prioritizeCalls);
        row.Children.Add(Button(Label("Собрать облачко", 12, Accent, true), EditIslandLayout, Chrome(ThemeTone.Control, "#39495880")));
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

    void PreviewIsland(string output, string mode)
    {
        var now = new DateTimeOffset(2026, 12, 20, 13, 42, 0, TimeSpan.Zero);
        systemTracks = new[] { new MusicTrack("demo", "Пример", "Northern Lights", "Studio Sessions", null,
            true, true, true, true, true, true, 76, 222, 0, now) };
        if (mode == "island-timer")
        {
            settings.IslandName = "Полярная станция";
            islandCountdown.Start(TimeSpan.FromMinutes(25));
            islandCountdown.Pause();
        }
        if (mode == "island-note")
        {
            settings.IslandSize = IslandSize.Wide;
            settings.IslandNote = "Заметки к проекту\n• Подобрать обложку\n• Проверить ночную палитру";
        }
        using var sample = new IslandSurface(this);
        sample.RenderPreview(output, now.DateTime, mode == "island-note");
    }

    sealed class IslandSurface : IDisposable
    {
        const double PillWidth = 278;
        static double WidthFor(IslandSize size) => size switch { IslandSize.Compact => 430, IslandSize.Wide => 620, _ => 510 };
        readonly OrbitSession owner;
        readonly Window window = Floating("Orbit · Остров");
        readonly StackPanel root = new();
        readonly Grid islandLayer = new();
        readonly IslandContour contour = new(PillWidth) { IsHitTestVisible = false, Opacity = 0, Visibility = Visibility.Collapsed };
        readonly Border flyout, shell;
        readonly Border bridge = new() { Height = 6, Width = PillWidth, Background = Brushes.Transparent };
        readonly Button pill;
        readonly Border thumbnail;
        readonly TextBlock activity, status, time, largeTime, date;
        readonly TranslateTransform rise = new(0, -9);
        readonly ScaleTransform scale = new(1, .93);
        readonly Grid activityContents = new() { Height = 162, ClipToBounds = true };
        readonly Border activityHost = new();
        string? selectedTab;
        readonly DispatcherTimer noteSave = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(600) };
        TextBox? noteField;
        readonly DispatcherTimer collapse = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(270) };
        readonly DispatcherTimer clock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        readonly StackPanel meter = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Rect work;
        bool expanded, pinned, meterAnimated;
        ImageSource? artwork;
        string dateSummary = "", compactSymbol = "";
        Action? refreshCountdownControls;
        Action? refreshVisibleShortcuts;
        Action? showTimer, showNote, showHome;
        Func<bool>? showChats;
        Func<int, bool>? cycleTab;
        int transition;

        public IslandSurface(OrbitSession owner)
        {
            this.owner = owner;
            window.Topmost = true;
            window.ShowActivated = false;
            window.SizeToContent = SizeToContent.Height;
            islandLayer.Children.Add(contour);
            islandLayer.Children.Add(root);
            window.Content = islandLayer;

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
            shell = Panel(Chrome(ThemeTone.Popup, "#F2192336"), 23, stroke: Chrome(ThemeTone.Edge, "#766D90AD"));
            shell.IsHitTestVisible = false;
            var cap = new Grid { HorizontalAlignment = HorizontalAlignment.Center, Background = Brushes.Transparent };
            cap.Children.Add(shell);
            cap.Children.Add(pill);
            root.Children.Add(cap);
            root.Children.Add(bridge);

            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(131) });
            var left = new StackPanel { Margin = new Thickness(0, 0, 9, 0) };
            left.Children.Add(activityHost);
            content.Children.Add(left);

            var rail = Panel(Chrome(ThemeTone.Inset, "#433A526F"), 16, new Thickness(8, 5, 8, 8));
            var railContent = new StackPanel();
            var clockLabels = new StackPanel { Margin = new Thickness(3, 4, 3, 4) };
            largeTime = Label("", 28, Text, true);
            largeTime.FontFamily = new FontFamily("Bahnschrift");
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
            AddAction("\uE710", "Добавить виджет", () =>
                owner.OpenWidgetLibrary(null, widget => { pinned = true; Expand(true); owner.AddIslandWidget(widget); }));
            AddAction("\uE8A9", "Собрать облачко", owner.EditIslandLayout);
            var openMenu = Button(Label("Открыть Orbit", 11.5, owner.Accent, true), () =>
            {
                pinned = false;
                Expand(false, animate: false);
                owner.Open(FavoritesPage);
            }, Chrome(ThemeTone.Control, "#52475D80"), new Thickness(4, 6, 4, 6));
            openMenu.Margin = new Thickness(0, 7, 0, 0);
            openMenu.HorizontalContentAlignment = HorizontalAlignment.Center;
            railContent.Children.Add(openMenu);
            railContent.Children.Add(actions);
            rail.Child = railContent;
            Grid.SetColumn(rail, 1);
            content.Children.Add(rail);

            flyout = Panel(Brushes.Transparent, 22, new Thickness(13, 16, 13, 13));
            ConfigureSize();
            flyout.Child = content;
            flyout.RenderTransformOrigin = new Point(.5, 0);
            flyout.RenderTransform = new TransformGroup { Children = { scale, rise } };
            flyout.Opacity = 0;
            root.Children.Add(flyout);
            bridge.Visibility = flyout.Visibility = Visibility.Collapsed;

            cap.MouseEnter += (_, _) =>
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
                if (expanded && Keyboard.Modifiers == ModifierKeys.Control &&
                    e.Key is Key.PageUp or Key.PageDown)
                {
                    e.Handled = cycleTab?.Invoke(e.Key == Key.PageUp ? -1 : 1) == true;
                    return;
                }
                if (e.Key != Key.Escape) return;
                pinned = false;
                Expand(false);
                e.Handled = true;
            };
            collapse.Tick += (_, _) =>
            {
                collapse.Stop();
                if (owner.modal || owner.draggingWidget is not null || MenuTheme.IsMenuOpen || Mouse.Captured is not null)
                {
                    ScheduleCollapse();
                    return;
                }
                if (!window.IsMouseOver && (!pinned || !window.IsActive))
                {
                    pinned = false;
                    Expand(false);
                }
            };
            clock.Tick += (_, _) => UpdateClock(DateTime.Now);
            noteSave.Tick += (_, _) => FlushNote();
            owner.EnableWidgetDrop(cap, widget => owner.AddIslandWidget(widget.Copy()));
            RebuildTabs();
            owner.WatchMusic(cap, UpdateMusic);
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

        public void RefreshCall()
        {
            if (window.IsVisible) UpdateMusic();
        }

        public void RebuildTabs(string? preferred = null)
        {
            FlushNote();
            noteField = null;
            refreshCountdownControls = null;
            activityContents.Children.Clear();
            if (activityContents.Parent is Panel old) old.Children.Remove(activityContents);
            activityHost.Child = null;
            activityHost.Child = BuildActivityTabs(preferred ?? selectedTab);
        }

        FrameworkElement BuildActivityTabs(string? preferred)
        {
            var root = new DockPanel();
            var nav = Panel(Chrome(ThemeTone.Inset, "#70101C30"), 13, new Thickness(4),
                Chrome(ThemeTone.Edge, "#324E6889"));
            nav.Width = owner.settings.IslandSize == IslandSize.Compact ? 76 : 96;
            nav.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(nav, Dock.Left);
            var tabs = new StackPanel();
            nav.Child = new ScrollViewer
            {
                Content = tabs, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Height = activityContents.Height
            };
            var scroller = (ScrollViewer)nav.Child;
            scroller.SetBinding(FrameworkElement.HeightProperty, new System.Windows.Data.Binding(nameof(FrameworkElement.Height))
                { Source = activityContents });
            scroller.Resources[typeof(ScrollBar)] = ScrollbarStyle;
            root.Children.Add(nav);
            var pane = new DockPanel { LastChildFill = true };
            var header = new DockPanel { Margin = new Thickness(3, 1, 0, 7) };
            var home = Button(Glyph("\uE80F", 13, Muted), null, padding: new Thickness(6, 3, 6, 3));
            DockPanel.SetDock(home, Dock.Right);
            header.Children.Add(home);
            var pageName = Label("", 15, Text, true);
            pageName.TextTrimming = TextTrimming.CharacterEllipsis;
            header.Children.Add(pageName);
            DockPanel.SetDock(header, Dock.Top);
            pane.Children.Add(header);
            pane.Children.Add(activityContents);
            root.Children.Add(pane);

            var pages = owner.IslandTabs().Where(tab => !owner.settings.HiddenIslandTabs.Contains(tab.Key)).ToList();
            void UpdateHome()
            {
                bool isHome = selectedTab is not null && owner.settings.IslandHomeTab == selectedTab;
                string tooltip = isHome ? "Убрать стартовую вкладку" : "Сделать стартовой вкладкой";
                home.Content = Glyph("\uE80F", 13, isHome ? owner.Accent : Muted);
                home.Background = isHome ? Chrome(ThemeTone.Selected, "#8C405C7A") : Brushes.Transparent;
                home.ToolTip = tooltip;
                System.Windows.Automation.AutomationProperties.SetName(home, tooltip);
            }
            home.Click += (_, _) =>
            {
                if (selectedTab is not { } tab) return;
                owner.settings.IslandHomeTab = owner.settings.IslandHomeTab == tab ? "" : tab;
                owner.Save();
                UpdateHome();
            };
            var buttons = new Dictionary<string, Button>();
            var bodies = new Dictionary<string, FrameworkElement>();
            UniformGrid? shortcuts = null;
            Item[]? displayedShortcuts = null;

            void RefreshShortcuts()
            {
                if (selectedTab != "launch" || shortcuts is null) return;
                var items = owner.settings.Pins.Concat(owner.favorites).Where(item => !owner.Hidden(item))
                    .DistinctBy(item => item.Target, StringComparer.OrdinalIgnoreCase).Take(6).ToArray();
                if (displayedShortcuts is not null && displayedShortcuts.SequenceEqual(items)) return;
                displayedShortcuts = items;
                shortcuts.Children.Clear();
                foreach (var item in items)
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
                {
                    var empty = Label("Добавьте приложения в избранное", 11, Muted);
                    empty.TextWrapping = TextWrapping.Wrap;
                    shortcuts.Children.Add(empty);
                }
            }

            FrameworkElement CreatePage(IslandTab tab) => tab.Key switch
            {
                "music" => owner.MusicBody(owner.settings.IslandPlayer),
                "timer" => BuildCountdownControls(),
                "launch" => shortcuts = new UniformGrid { Columns = 2, VerticalAlignment = VerticalAlignment.Top },
                "note" => BuildNote(),
                "chats" => owner.IslandChatPage(() =>
                {
                    pinned = false;
                    Expand(false, animate: false);
                }),
                _ => new ScrollViewer
                {
                    Content = owner.BuildWidget(owner.settings.IslandWidgets, tab.Widget!),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                }
            };

            void Select(string key)
            {
                var tab = pages.FirstOrDefault(entry => entry.Key == key);
                if (tab is null) return;
                string? previous = selectedTab;
                selectedTab = key;
                pageName.Text = tab.Caption;
                UpdateHome();
                if (!bodies.TryGetValue(key, out var panel))
                {
                    bodies.Add(key, panel = CreatePage(tab));
                    activityContents.Children.Add(panel);
                }
                RefreshShortcuts();
                foreach (var (bodyKey, body) in bodies)
                    body.Visibility = bodyKey == key ? Visibility.Visible : Visibility.Collapsed;
                foreach (var (buttonKey, button) in buttons)
                {
                    button.Background = buttonKey == key ? Chrome(ThemeTone.Selected, "#8C405C7A") : Brushes.Transparent;
                    button.BorderBrush = buttonKey == key ? Chrome(ThemeTone.Edge, "#5C7C9ABB") : Brushes.Transparent;
                }
                if (previous is null || previous == key || !window.IsVisible || !owner.UseMotion) return;
                var slide = new TranslateTransform();
                panel.RenderTransform = slide;
                var duration = TimeSpan.FromMilliseconds(165);
                var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
                panel.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(.55, 1, duration) { FillBehavior = FillBehavior.Stop });
                slide.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(5, 0, duration) { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
            }

            foreach (var entry in pages)
            {
                var caption = new DockPanel();
                var icon = Glyph(entry.Symbol, 12, owner.Accent);
                icon.Margin = new Thickness(0, 0, 5, 0);
                caption.Children.Add(icon);
                var title = Label(entry.Caption, 10.5, Text);
                title.TextTrimming = TextTrimming.CharacterEllipsis;
                caption.Children.Add(title);
                var tab = Button(caption, () => Select(entry.Key), padding: new Thickness(4, 6, 4, 6));
                tab.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                System.Windows.Automation.AutomationProperties.SetName(tab, entry.Caption);
                tab.ToolTip = entry.Caption;
                buttons.Add(entry.Key, tab);
                tab.Margin = new Thickness(0, 0, 0, 3);
                EnableIslandTabDrag(tab, entry.Key);
                owner.EnableIslandTabDrop(tab, entry.Key, () => RebuildTabs());
                tabs.Children.Add(tab);
            }

            refreshVisibleShortcuts = RefreshShortcuts;
            showTimer = () => Select("timer");
            showNote = () => Select("note");
            showHome = () => Select(owner.settings.IslandHomeTab);
            showChats = () =>
            {
                if (!buttons.ContainsKey("chats")) return false;
                Select("chats");
                return true;
            };
            cycleTab = delta =>
            {
                if (pages.Count == 0) return false;
                int index = pages.FindIndex(tab => tab.Key == selectedTab);
                string key = pages[(Math.Max(index, 0) + delta + pages.Count) % pages.Count].Key;
                Select(key);
                buttons[key].Focus();
                return true;
            };
            if (pages.Count == 0)
            {
                selectedTab = null;
                home.Visibility = Visibility.Collapsed;
                pageName.Text = owner.IslandName;
                activityContents.Children.Add(Button(Label("Собрать облачко", 12, owner.Accent, true),
                    owner.EditIslandLayout, Chrome(ThemeTone.Control, "#52475D80")));
            }
            else Select(pages.Any(tab => tab.Key == preferred) ? preferred! :
                pages.Any(tab => tab.Key == owner.settings.IslandHomeTab) ? owner.settings.IslandHomeTab : pages[0].Key);
            return root;
        }

        FrameworkElement BuildNote()
        {
            var body = new DockPanel();
            var actions = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
            DockPanel.SetDock(actions, Dock.Bottom);
            body.Children.Add(actions);
            var pin = Button(Label("На рабочий стол", 11, owner.Accent, true), () =>
            {
                FlushNote();
                if (owner.preview || string.IsNullOrWhiteSpace(owner.settings.IslandNote)) return;
                pinned = false;
                Expand(false, animate: false);
                owner.PinDesktopWidget(new MenuWidget { Kind = MenuWidgetKind.Note, Title = "Заметка", Content = owner.settings.IslandNote, Columns = 2 });
            }, Chrome(ThemeTone.Control, "#52475D80"), new Thickness(9, 5, 9, 5));
            DockPanel.SetDock(pin, Dock.Right);
            actions.Children.Add(pin);

            var editor = Input(out var field, "Быстрая заметка", owner.Accent, owner.settings.IslandNote ?? "", multiline: true);
            noteField = field;
            field.MaxLength = 3000;
            pin.IsEnabled = !string.IsNullOrWhiteSpace(field.Text);
            field.TextChanged += (_, _) =>
            {
                pin.IsEnabled = !string.IsNullOrWhiteSpace(field.Text);
                if (owner.preview) return;
                noteSave.Stop();
                noteSave.Start();
            };
            field.LostKeyboardFocus += (_, _) => FlushNote();
            body.Children.Add(editor);
            return body;
        }

        void FlushNote()
        {
            noteSave.Stop();
            if (noteField is null || owner.settings.IslandNote == noteField.Text) return;
            owner.settings.IslandNote = noteField.Text;
            owner.Save();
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
            var track = owner.IslandTrack();
            var state = owner.islandCountdown.State;
            bool timerShown = state != CountdownState.Ready;
            var call = !timerShown && owner.settings.IslandPrioritizeCalls ? owner.localCall : null;
            var direct = !timerShown && owner.settings.IslandPrioritizeCalls && call is null &&
                owner.DirectState is { HasCall: true } link ? link : null;
            bool live = call is not null || direct is not null;
            bool musicShown = !timerShown && !live && track is not null &&
                (track.Playing || owner.settings.IslandKeepMedia);
            bool playingNow = musicShown && track?.Playing == true;
            activity.Text = state switch
            {
                CountdownState.Finished => "Время вышло",
                CountdownState.Paused => "Таймер на паузе",
                CountdownState.Running => "Таймер",
                _ => call?.DockTitle ?? (direct is not null ? DirectTitle(direct) : musicShown ? track!.Title : owner.IslandName)
            };
            status.Text = call is not null ? call.DockStatus + (call.MicMuted ? " · микрофон выключен" : "") :
                direct is not null ? DirectDescription(direct) :
                musicShown ? (string.IsNullOrWhiteSpace(track!.Artist) ? track.Source : track.Artist)
                : timerShown ? owner.IslandName : dateSummary;
            string description = live ? activity.Text + " · " + status.Text : owner.IslandName;
            if (!Equals(pill.ToolTip, description))
            {
                pill.ToolTip = description;
                System.Windows.Automation.AutomationProperties.SetName(pill, description);
            }
            time.Text = timerShown ? IslandCountdown.FormatRemaining(owner.islandCountdown.Remaining) : largeTime.Text;
            var art = musicShown && owner.settings.IslandPlayer.MusicArtwork ? track?.Art : null;
            string symbol = timerShown ? "\uE916" : live ? "\uE717" : musicShown ? "\uE8D6" : "\uE823";
            if (art != artwork || symbol != compactSymbol)
            {
                artwork = art;
                compactSymbol = symbol;
                thumbnail.Background = art is null ? Chrome(ThemeTone.Inset, "#483D5877")
                    : new ImageBrush(art) { Stretch = Stretch.UniformToFill };
                thumbnail.Child = art is null ? Glyph(symbol, 14, owner.Accent) : null;
            }
            meter.Visibility = playingNow ? Visibility.Visible : Visibility.Collapsed;
            bool animate = playingNow && !owner.preview && window.IsVisible && owner.UseMotion;
            if (meterAnimated == animate) return;
            meterAnimated = animate;
            for (int i = 0; i < meter.Children.Count; i++)
            {
                var transform = (ScaleTransform)((Border)meter.Children[i]).RenderTransform;
                var animation = animate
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
                else
                {
                    if (!owner.settings.IslandPrioritizeCalls ||
                        (owner.localCall is null && !owner.DirectState.HasCall) || showChats?.Invoke() != true)
                        showHome?.Invoke();
                    refreshVisibleShortcuts?.Invoke();
                }
                contour.Visibility = bridge.Visibility = flyout.Visibility = Visibility.Visible;
             }

            if (!animate || owner.preview || !owner.UseMotion)
            {
                flyout.BeginAnimation(UIElement.OpacityProperty, null);
                contour.BeginAnimation(UIElement.OpacityProperty, null);
                shell.BeginAnimation(UIElement.OpacityProperty, null);
                rise.BeginAnimation(TranslateTransform.YProperty, null);
                 scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                flyout.Opacity = contour.Opacity = open ? 1 : 0;
                shell.Opacity = open ? 0 : 1;
                rise.Y = open ? 0 : -9;
                 scale.ScaleY = open ? 1 : .93;
                if (!open) CollapseSurface();
                return;
            }

            var duration = TimeSpan.FromMilliseconds(open ? 235 : 155);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var fade = new DoubleAnimation(flyout.Opacity, open ? 1 : 0, duration) { EasingFunction = ease };
            var slide = new DoubleAnimation(rise.Y, open ? 0 : -9, duration) { EasingFunction = ease };
            fade.Completed += (_, _) =>
            {
                if (request == transition && !open) CollapseSurface();
            };
            flyout.BeginAnimation(UIElement.OpacityProperty, fade);
            contour.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(contour.Opacity, open ? 1 : 0, duration) { EasingFunction = ease });
            shell.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(shell.Opacity, open ? 0 : 1, duration) { EasingFunction = ease });
            rise.BeginAnimation(TranslateTransform.YProperty, slide);
             scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(scale.ScaleY, open ? 1 : .93, duration) { EasingFunction = ease });
        }

        void CollapseSurface()
        {
            contour.Visibility = bridge.Visibility = flyout.Visibility = Visibility.Collapsed;
         }

        void Position()
        {
            if (work.IsEmpty || work.Width == 0) return;
            double width = flyout.Width;
            double center = owner.settings.IslandAnchor switch
            {
                IslandAnchor.Left => work.Left + flyout.Width / 2 + 14,
                IslandAnchor.Right => work.Right - flyout.Width / 2 - 14,
                _ => work.Left + work.Width / 2
            };
            window.Left = Math.Clamp(center - width / 2, work.Left, Math.Max(work.Left, work.Right - width));
            window.Top = work.Top + 8;
        }

        void ConfigureSize()
        {
            double wanted = WidthFor(owner.settings.IslandSize);
            window.Width = flyout.Width = work.Width > 0 ? Math.Min(wanted, Math.Max(PillWidth, work.Width - 16)) : wanted;
            activityContents.Height = owner.settings.IslandSize == IslandSize.Wide ? 198 : 162;
        }

        public void Layout(Rect area, bool visible)
        {
            work = area;
            ConfigureSize();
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
                UpdateMusic();
            }
            if (visible) Position();
        }

        public void RenderPreview(string output, DateTime now, bool note)
        {
            UpdateClock(now);
            Expand(true, animate: false);
            if (note) showNote?.Invoke();
            window.Content = null;
            var frame = new Border { Background = Brush("#172539"), Padding = new Thickness(22), Child = islandLayer };
            frame.Measure(new Size(flyout.Width + 44, double.PositiveInfinity));
            var size = new Size(Math.Ceiling(frame.DesiredSize.Width), Math.Ceiling(frame.DesiredSize.Height));
            frame.Arrange(new Rect(size));
            frame.UpdateLayout();
            SavePreview(frame, output, (int)size.Width, (int)size.Height);
        }

        public void Dispose()
        {
            FlushNote();
            collapse.Stop();
            clock.Stop();
            window.Close();
        }
    }
}
