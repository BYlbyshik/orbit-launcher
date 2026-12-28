using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    Dictionary<Guid, Item> PhonePreviewCatalog() => settings.MobileShortcuts.Where(tile => !Hidden(tile.App))
        .DistinctBy(tile => tile.Id).ToDictionary(tile => tile.Id, tile => tile.App);

    void EditMobileLayouts(bool landscape)
    {
        var apps = PhonePreviewCatalog();
        var catalog = apps.ToDictionary(pair => pair.Key, pair => pair.Value.Name);
        var upright = MobilePanelCell.Normalize(settings.MobilePortrait, catalog.Keys).ToList();
        var sideways = MobilePanelCell.Normalize(settings.MobileLandscape, catalog.Keys).ToList();
        Rect work = SystemParameters.WorkArea;
        bool sideBySide = work.Width >= 850;
        double editorWidth = Math.Min(sideBySide ? 1240 : 680, work.Width - 36);
        double editorHeight = Math.Clamp(work.Height - (sideBySide ? 286 : 558), 292, 740);
        int scale = Math.Clamp(settings.MobileUiScale, 85, 125);
        var tallField = settings.MobilePortraitGrid;
        var wideField = settings.MobileLandscapeGrid;
        MobileGridOptions Field() => landscape ? wideField : tallField;
        List<MobilePanelCell> Board() => landscape ? sideways : upright;

        var (dialog, body) = CreateEditor("Панель телефона", editorWidth);
        dialog.MaxHeight = work.Height - 26;
        var page = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        page.Resources[typeof(ScrollBar)] = ScrollbarStyle;
        dialog.Content = page;
        var heading = (TextBlock)body.Children[0];
        body.Children.RemoveAt(0);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        heading.Margin = new Thickness(0, 0, 10, 0);
        if (editorWidth < 610) DockPanel.SetDock(heading, Dock.Top);
        header.Children.Add(heading);
        Action<Orientation>? onSwitch = null;
        var tabs = SettingsTabs(new[] { (Orientation.Vertical, "Вертикально"), (Orientation.Horizontal, "Горизонтально") },
            landscape ? Orientation.Horizontal : Orientation.Vertical, value => onSwitch?.Invoke(value), out var paintOrientation);
        tabs.HorizontalAlignment = HorizontalAlignment.Right;
        tabs.MaxWidth = 350;
        tabs.MinWidth = Math.Min(305, editorWidth - 80);
        tabs.Margin = new Thickness(0);
        header.Children.Add(tabs);
        body.Children.Add(header);

        var rows = new StackPanel();
        var cards = new Dictionary<Guid, Border>();
        Guid selected = Guid.Empty;
        Action<Guid>? selectCell = null;
        var preview = new MobileBoardPreview(editorHeight, id => selectCell?.Invoke(id));
        var look = PhoneLook();
        var wallpaper = MobileWallpaperFor(look)?.Preview;
        void RenderPreview() => preview.Render(landscape, Board(), apps, scale, look, wallpaper, Field());
        bool queued = false;
        void QueuePreview()
        {
            if (queued) return;
            queued = true;
            _ = dialog.Dispatcher.InvokeAsync(() =>
            {
                queued = false;
                if (dialog.IsLoaded) RenderPreview();
            }, System.Windows.Threading.DispatcherPriority.Render);
        }

        // Separate portrait and landscape preferences. The UI scale is shared.
        var options = new UniformGrid { Columns = sideBySide ? 4 : editorWidth >= 420 ? 2 : 1 };
        body.Children.Add(options);
        bool changing = false;
        void SetField(MobileGridOptions next)
        {
            if (landscape) wideField = next;
            else tallField = next;
        }
        var columns = Control("Столбцы", 0, 11, 1, n => n == 0 ? 0 : n + 1,
            value => SetField(Field() with { Columns = value }), "Авто подбирает число столбцов по ширине экрана.");
        var lines = Control("Ряды", 0, 12, 1, n => n, value => SetField(Field() with { Rows = value }),
            "Авто сохраняет квадратные ячейки. Выберите число рядов на экране. Остальные доступны при прокрутке.");
        var icons = Control("Значки", 65, 145, 5, n => n, value => SetField(Field() with { IconScale = value }),
            "Размер значков внутри плиток в этой ориентации.");
        var ui = Control("Интерфейс", 85, 125, 5, n => n, value => scale = value,
            "Общий масштаб для обеих ориентаций. Собственный масштаб телефона имеет приоритет.");

        Slider Control(string name, int min, int max, int step, Func<int, int> map, Action<int> set, string hint)
        {
            var box = Panel(Chrome(ThemeTone.Inset, "#7D1B2740"), 14, new Thickness(12, 8, 12, 6),
                Chrome(ThemeTone.Edge, "#334F6483"));
            box.Margin = new Thickness(3);
            box.ToolTip = hint;
            options.Children.Add(box);
            var contents = new StackPanel();
            box.Child = contents;
            var caption = new DockPanel();
            var reading = Label("", 13, Accent, true);
            DockPanel.SetDock(reading, Dock.Right);
            caption.Children.Add(reading);
            caption.Children.Add(Label(name, 12, Text, true));
            contents.Children.Add(caption);
            var slider = new Slider { Minimum = min, Maximum = max, TickFrequency = step, SmallChange = step,
                LargeChange = step, IsSnapToTickEnabled = true, IsMoveToPointEnabled = true, Height = 26,
                Style = MenuTheme.PlaybackSlider };
            contents.Children.Add(slider);
            System.Windows.Automation.AutomationProperties.SetName(slider, name);
            void Readout(int value)
            {
                reading.Text = value == 0 ? "Авто" : min == 0 ? value.ToString() : $"{value}%";
                System.Windows.Automation.AutomationProperties.SetItemStatus(slider, reading.Text);
            }
            Readout(map((int)slider.Value));
            slider.ValueChanged += (_, e) =>
            {
                int value = map((int)e.NewValue);
                Readout(value);
                if (changing) return;
                set(value);
                QueuePreview();
            };
            return slider;
        }

        void ReadField()
        {
            changing = true;
            columns.Value = Math.Max(0, Field().Columns - 1);
            lines.Value = Field().Rows;
            icons.Value = Field().IconScale;
            ui.Value = scale;
            changing = false;
        }
        ReadField();

        var scroll = new ScrollViewer
        {
            Content = rows,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 9, 0, 9)
        };
        scroll.Resources[typeof(ScrollBar)] = ScrollbarStyle;
        var list = new DockPanel { Height = sideBySide ? editorHeight : 312 };
        var chosen = Label("", 13, Text, true);
        chosen.TextTrimming = TextTrimming.CharacterEllipsis;
        chosen.Margin = new Thickness(3, 0, 3, 6);
        DockPanel.SetDock(chosen, Dock.Top);
        list.Children.Add(chosen);
        var sizes = new UniformGrid { Rows = 1 };
        DockPanel.SetDock(sizes, Dock.Top);
        list.Children.Add(sizes);
        var app = new MonitorPicker<Guid>(new[] { (Guid.Empty, "Добавить приложение") }, Guid.Empty);
        var widgetOptions = new[] { ((WidgetMetric.Default, MobileStatusWidget.None), "Добавить виджет"),
            ((WidgetMetric.Default, MobileStatusWidget.Aura), "Музыка AURA"),
            ((WidgetMetric.Default, MobileStatusWidget.Call), "Звонок Orbit") }
            .Where(item => OrbitComponents.Transport || item.Item1.Item2 != MobileStatusWidget.Call)
            .Concat(Enum.GetValues<WidgetMetric>().Where(kind => kind != WidgetMetric.Default)
                .Select(kind => ((kind, MobileStatusWidget.None), WidgetMetrics.Label(kind)))).ToArray();
        var metric = new MonitorPicker<(WidgetMetric Metric, MobileStatusWidget Status)>(widgetOptions, default);
        var choices = new[] { (1, 1), (2, 1), (1, 2), (2, 2) };
        foreach (var (w, h) in choices)
        {
            var badge = new StackPanel { Orientation = Orientation.Horizontal };
            var glyph = new UniformGrid { Columns = w, Rows = h, Margin = new Thickness(0, 0, 6, 0),
                Width = 8 * w, Height = 8 * h, VerticalAlignment = VerticalAlignment.Center };
            for (int i = 0; i < w * h; i++)
            {
                var square = Panel(Accent, 1.5);
                square.Margin = new Thickness(.7);
                glyph.Children.Add(square);
            }
            badge.Children.Add(glyph);
            badge.Children.Add(Label($"{w}×{h}", 12, Text, true));
            var button = Button(badge, () =>
            {
                var board = Board();
                int index = board.FindIndex(cell => cell.Id == selected);
                if (index < 0) return;
                board[index] = board[index] with { Columns = w, Rows = h };
                Render();
                PickCell(selected);
            }, padding: new Thickness(2, 6, 2, 6));
            button.Height = 34;
            button.Margin = new Thickness(2, 0, 2, 0);
            Describe(button, $"Размер плитки {w} × {h}");
            sizes.Children.Add(button);
        }
        void ShowSizes()
        {
            var tile = Board().FirstOrDefault(cell => cell.Id == selected);
            chosen.Text = tile == null ? "Выберите плитку" :
                "Размер  ·  " + (tile.IsWidget ? tile.Title : catalog[tile.Id]);
            sizes.IsEnabled = tile != null;
            for (int i = 0; i < choices.Length; i++)
            {
                var button = (Button)sizes.Children[i];
                bool active = tile != null && choices[i] == (tile.Columns, tile.Rows);
                button.BorderBrush = active ? Accent : System.Windows.Media.Brushes.Transparent;
                button.Background = Chrome(active ? ThemeTone.Selected : ThemeTone.Control, active ? "#A2476385" : "#503C4E68");
                System.Windows.Automation.AutomationProperties.SetItemStatus(button, active ? "Выбрано" : "");
            }
        }
        var stage = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        if (sideBySide)
        {
            stage.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            stage.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(editorWidth * .35, 310, 430)) });
            preview.Margin = new Thickness(0, 0, 12, 0);
            Grid.SetColumn(list, 1);
        }
        else
        {
            stage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            stage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(list, 1);
        }
        stage.Children.Add(preview);
        stage.Children.Add(list);
        body.Children.Add(stage);
        var add = new UniformGrid { Columns = 2 };
        app.Control.Margin = new Thickness(0, 0, 5, 0);
        metric.Control.Margin = new Thickness(5, 0, 0, 0);
        add.Children.Add(app.Control);
        add.Children.Add(metric.Control);
        DockPanel.SetDock(add, Dock.Bottom);
        list.Children.Add(add);
        list.Children.Add(scroll);
        var actionsBar = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var save = Button(Label("Сохранить", 12, Dark, true), () => dialog.DialogResult = true, Accent);
        save.IsDefault = true;
        DockPanel.SetDock(save, Dock.Right);
        actionsBar.Children.Add(save);
        var reset = Button(Label("Сбросить сетку", 12, Muted), () =>
        {
            SetField(new());
            ReadField();
            RenderPreview();
        });
        Describe(reset, "Вернуть автоматическую сетку и исходный размер значков для этой ориентации.");
        DockPanel.SetDock(reset, Dock.Left);
        actionsBar.Children.Add(reset);
        var help = Label("Выберите плитку, чтобы изменить размер. Меняйте порядок прямо в предпросмотре.", 12, Muted);
        help.Margin = new Thickness(14, 0, 14, 0);
        help.TextWrapping = TextWrapping.Wrap;
        if (editorWidth < 610) help.Visibility = Visibility.Collapsed;
        actionsBar.Children.Add(help);
        body.Children.Add(actionsBar);

        void MoveTile(Guid id, Guid target, bool after)
        {
            var board = Board();
            int origin = board.FindIndex(cell => cell.Id == id);
            int destination = board.FindIndex(cell => cell.Id == target);
            if (origin < 0 || destination < 0 || origin == destination) return;
            if (after) destination++;
            if (origin < destination) destination--;
            if (origin == destination) return;
            var moved = board[origin];
            board.RemoveAt(origin);
            board.Insert(destination, moved);
            selected = id;
            Render();
            PickCell(id);
        }

        void PickCell(Guid id)
        {
            selected = id;
            foreach (var (key, card) in cards)
                card.BorderBrush = key == id ? Accent : Chrome(ThemeTone.Edge, "#334F6483");
            if (cards.TryGetValue(id, out var item)) item.BringIntoView();
            preview.Highlight(id, reveal: true);
            ShowSizes();
        }

        void Render(bool top = false)
        {
            var board = Board();
            if (!board.Any(cell => cell.Id == selected)) selected = board.FirstOrDefault()?.Id ?? Guid.Empty;
            var offset = top ? 0 : scroll.VerticalOffset;
            rows.Children.Clear();
            cards.Clear();
            if (board.Count == 0) rows.Children.Add(Label("Добавьте приложение или показатель.", 12, Muted));
            for (int i = 0; i < board.Count; i++)
            {
                int index = i;
                var cell = board[index];
                var row = new DockPanel();
                var plate = Panel(Chrome(ThemeTone.Inset, "#7D1B2740"), 9, new Thickness(6),
                    Chrome(ThemeTone.Edge, "#334F6483"));
                plate.Child = row;
                if (selected == cell.Id) plate.BorderBrush = Accent;
                cards[cell.Id] = plate;
                plate.Margin = new Thickness(0, 0, 4, 5);
                var actions = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(actions, Dock.Right);
                row.Children.Add(actions);
                void Action(string icon, string label, Action click, bool enabled = true)
                {
                    var button = Button(Glyph(icon, 11, Accent), click, padding: new Thickness(6, 4, 6, 4));
                    button.IsEnabled = enabled;
                    if (!enabled) button.Opacity = .35;
                    Describe(button, label);
                    actions.Children.Add(button);
                }
                Action("\uE70E", "Выше", () => MoveTile(cell.Id, board[index - 1].Id, false), index > 0);
                Action("\uE70D", "Ниже", () => MoveTile(cell.Id, board[index + 1].Id, true), index + 1 < board.Count);
                Action("\uE711", "Убрать с панели", () => { board.RemoveAt(index); Render(); });

                var label = new DockPanel();
                var span = Label($"{cell.Columns}×{cell.Rows}", 12, Muted);
                DockPanel.SetDock(span, Dock.Right);
                label.Children.Add(span);
                var name = Label(cell.IsWidget ? cell.Title : catalog[cell.Id], 12, Text, true);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.Margin = new Thickness(0, 0, 6, 0);
                label.Children.Add(name);
                var select = Button(label, () => PickCell(cell.Id), System.Windows.Media.Brushes.Transparent,
                    new Thickness(4, 4, 8, 4));
                select.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                Describe(select, $"{name.Text} · {span.Text}");
                row.Children.Add(select);
                rows.Children.Add(plate);
            }

            var available = catalog.Where(pair => !board.Any(cell => cell.Id == pair.Key))
                .Select(pair => (pair.Key, pair.Value)).Prepend((Guid.Empty, "Добавить приложение")).ToArray();
            app.Replace(available, Guid.Empty);
            app.Control.IsEnabled = available.Length > 1;
            metric.Control.IsEnabled = board.Count(cell => cell.IsWidget) < MobilePanelCell.MetricLimit;
            scroll.ScrollToVerticalOffset(offset);
            preview.Highlight(selected);
            ShowSizes();
            RenderPreview();
        }

        selectCell = PickCell;
        BindMobilePreview(preview, RenderPreview);
        onSwitch = value =>
        {
            bool wide = value == Orientation.Horizontal;
            if (wide == landscape) return;
            landscape = wide;
            paintOrientation(value);
            ReadField();
            Render(top: true);
        };
        preview.TileDropped += MoveTile;
        app.Changed += () =>
        {
            if (app.Value == Guid.Empty) return;
            selected = app.Value;
            Board().Add(new MobilePanelCell(selected));
            Render();
            PickCell(selected);
        };
        metric.Changed += () =>
        {
            if (metric.Value == default) return;
            selected = Guid.NewGuid();
            Board().Add(new MobilePanelCell(selected, 2, 1, metric.Value.Metric, Status: metric.Value.Status));
            metric.Replace(widgetOptions, default);
            Render();
            PickCell(selected);
        };
        Render();
        if (!ShowEditor(dialog, columns)) return;

        settings.MobilePortraitGrid = tallField;
        settings.MobileLandscapeGrid = wideField;

        settings.MobilePortrait = upright;
        settings.MobileLandscape = sideways;
        settings.MobileUiScale = scale;
        Save();
        if (mobileHost is { } host) PublishMobileShortcuts(host);
    }
}
