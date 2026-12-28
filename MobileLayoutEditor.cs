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
        double editorWidth = Math.Min(sideBySide ? 1150 : 680, work.Width - 36);
        double editorHeight = Math.Clamp(work.Height - (sideBySide ? 240 : 290), 260, 710);
        int scale = Math.Clamp(settings.MobileUiScale, 85, 125);
        var (dialog, body) = CreateEditor("Панель телефона", editorWidth);
        dialog.MaxHeight = work.Height - 26;
        dialog.Content = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var orientation = new MonitorPicker<bool>(new[] { (false, "Вертикальная"), (true, "Горизонтальная") }, landscape);
        body.Children.Add(orientation.Control);

        var rows = new StackPanel();
        var cards = new Dictionary<Guid, Border>();
        Guid selected = Guid.Empty;
        var preview = new MobileBoardPreview(editorHeight, PickCell);
        var scaleSlider = new Slider
        {
            Minimum = 85, Maximum = 125, TickFrequency = 5, IsSnapToTickEnabled = true, Value = scale,
            AutoToolTipPlacement = AutoToolTipPlacement.TopLeft, VerticalAlignment = VerticalAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(scaleSlider, "Размер интерфейса телефона");
        var scaleLabel = Label("", 12, Muted);
        void PaintScale() => scaleLabel.Text = $"Размер интерфейса  {scale}%";
        PaintScale();
        var scaleRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        scaleLabel.Margin = new Thickness(0, 0, 12, 0);
        scaleRow.Children.Add(scaleLabel);
        scaleRow.Children.Add(scaleSlider);
        body.Children.Add(scaleRow);
        var scroll = new ScrollViewer
        {
            Height = sideBySide ? editorHeight : Math.Min(editorHeight, 220), Content = rows,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 9, 0, 9)
        };
        scroll.Resources[typeof(ScrollBar)] = ScrollbarStyle;
        var stage = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        if (sideBySide)
        {
            stage.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62, GridUnitType.Star) });
            stage.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38, GridUnitType.Star) });
            preview.Margin = new Thickness(0, 0, 12, 0);
            Grid.SetColumn(scroll, 1);
        }
        else
        {
            stage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            stage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(scroll, 1);
        }
        stage.Children.Add(preview);
        stage.Children.Add(scroll);
        body.Children.Add(stage);
        var app = new MonitorPicker<Guid>(new[] { (Guid.Empty, "Добавить приложение") }, Guid.Empty);
        var widgetOptions = new[] { ((WidgetMetric.Default, MobileStatusWidget.None), "Добавить виджет"),
            ((WidgetMetric.Default, MobileStatusWidget.Aura), "Музыка AURA"),
            ((WidgetMetric.Default, MobileStatusWidget.Call), "Звонок Orbit") }
            .Where(item => OrbitComponents.Transport || item.Item1.Item2 != MobileStatusWidget.Call)
            .Concat(Enum.GetValues<WidgetMetric>().Where(kind => kind != WidgetMetric.Default)
                .Select(kind => ((kind, MobileStatusWidget.None), WidgetMetrics.Label(kind)))).ToArray();
        var metric = new MonitorPicker<(WidgetMetric Metric, MobileStatusWidget Status)>(widgetOptions, default);
        var add = new UniformGrid { Columns = 2 };
        app.Control.Margin = new Thickness(0, 0, 5, 0);
        metric.Control.Margin = new Thickness(5, 0, 0, 0);
        add.Children.Add(app.Control);
        add.Children.Add(metric.Control);
        body.Children.Add(add);
        var save = Button(Label("Сохранить", 12, Dark, true), () => dialog.DialogResult = true, Accent);
        save.IsDefault = true;
        save.Margin = new Thickness(0, 10, 0, 0);
        save.HorizontalAlignment = HorizontalAlignment.Right;
        body.Children.Add(save);

        List<MobilePanelCell> Board() => orientation.Value ? sideways : upright;

        var look = PhoneLook();
        var wallpaper = MobileWallpaperFor(look)?.Preview;
        void RenderPreview() => preview.Render(orientation.Value, Board(), apps, scale, look, wallpaper);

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
        }

        void PickCell(Guid id)
        {
            selected = id;
            foreach (var (key, card) in cards)
                card.BorderBrush = key == id ? Accent : Chrome(ThemeTone.Edge, "#334F6483");
            if (cards.TryGetValue(id, out var item)) item.BringIntoView();
        }

        void Render(bool top = false)
        {
            var board = Board();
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
                    Describe(button, label);
                    actions.Children.Add(button);
                }
                Action("\uE70E", "Выше", () => MoveTile(cell.Id, board[index - 1].Id, false), index > 0);
                Action("\uE70D", "Ниже", () => MoveTile(cell.Id, board[index + 1].Id, true), index + 1 < board.Count);
                Action("\uE711", "Убрать с панели", () => { board.RemoveAt(index); Render(); });

                var sizes = cell.IsWidget ? new[] { (1, 1), (2, 1), (1, 2), (2, 2) } : new[] { (1, 1), (2, 2) };
                var size = new MonitorPicker<(int, int)>(sizes.Select(pair => (pair, $"{pair.Item1}×{pair.Item2}")),
                    (cell.Columns, cell.Rows));
                size.Control.Height = 30;
                size.Control.Width = 66;
                size.Control.Margin = new Thickness(4, 0, 4, 0);
                size.Changed += () =>
                {
                    board[index] = board[index] with { Columns = size.Value.Item1, Rows = size.Value.Item2 };
                    RenderPreview();
                };
                DockPanel.SetDock(size.Control, Dock.Right);
                row.Children.Add(size.Control);
                var name = Label(cell.IsWidget ? cell.Title : catalog[cell.Id], 12, Text, true);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.VerticalAlignment = VerticalAlignment.Center;
                name.Margin = new Thickness(4, 0, 3, 0);
                row.Children.Add(name);
                rows.Children.Add(plate);
            }

            var available = catalog.Where(pair => !board.Any(cell => cell.Id == pair.Key))
                .Select(pair => (pair.Key, pair.Value)).Prepend((Guid.Empty, "Добавить приложение")).ToArray();
            app.Replace(available, Guid.Empty);
            app.Control.IsEnabled = available.Length > 1;
            metric.Control.IsEnabled = board.Count(cell => cell.IsWidget) < MobilePanelCell.MetricLimit;
            scroll.ScrollToVerticalOffset(offset);
            RenderPreview();
        }

        BindMobilePreview(preview, RenderPreview);
        scaleSlider.ValueChanged += (_, e) =>
        {
            scale = (int)e.NewValue;
            PaintScale();
            RenderPreview();
        };
        preview.TileDropped += MoveTile;
        orientation.Changed += () => Render(top: true);
        app.Changed += () =>
        {
            if (app.Value == Guid.Empty) return;
            Board().Add(new MobilePanelCell(app.Value));
            Render();
        };
        metric.Changed += () =>
        {
            if (metric.Value == default) return;
            Board().Add(new MobilePanelCell(Guid.NewGuid(), 2, 1, metric.Value.Metric, Status: metric.Value.Status));
            metric.Replace(widgetOptions, default);
            Render();
        };
        Render();
        if (!ShowEditor(dialog, orientation.Control)) return;

        settings.MobilePortrait = upright;
        settings.MobileLandscape = sideways;
        settings.MobileUiScale = scale;
        Save();
        if (mobileHost is { } host) PublishMobileShortcuts(host);
    }
}
