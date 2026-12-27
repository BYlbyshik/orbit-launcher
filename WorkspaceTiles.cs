using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Orbit;

sealed partial class OrbitSession
{
    MenuWidget? draggingWidget;
    List<MenuWidget>? widgetDragSource;

    static string AppTile(Item item) => "app:" + item.Target;
    static string WidgetTile(MenuWidget widget) => "widget:" + widget.Id.ToString("N");

    static List<string> OrderedTiles(List<string> stored, List<Item> items, List<MenuWidget> widgets)
    {
        var existing = widgets.Select(WidgetTile).Concat(items.Select(AppTile)).ToArray();
        var keys = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return stored.Where(keys.Contains).Concat(existing).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    void AddWorkspace(StackPanel content, MenuSection? section)
    {
        var items = section?.Items ?? favorites;
        var widgets = section?.Widgets ?? settings.FavoriteWidgets;
        var stored = section?.TileOrder ?? settings.FavoriteTileOrder;
        if (widgets.Any(OrbitComponents.Includes))
        {
            var shelfTitle = Visuals.Label(Ui("Полка виджетов", "Widget shelf"), 15, bold: true);
            var shelf = Visuals.Panel(Visuals.Chrome(ThemeTone.Inset, "#21304366"), 14, new Thickness(12, 8, 12, 3));
            shelf.Margin = new Thickness(0, 0, 2, 12);
            var rows = new StackPanel();
            shelf.Child = rows;
            shelfTitle.Margin = new Thickness(0, 0, 0, 7);
            rows.Children.Add(shelfTitle);
            if (widgets.Any(widget => !widget.InAppGrid && OrbitComponents.Includes(widget)))
                AddWorkspaceGrid(rows, section, items, widgets, stored, shelf: true);
            else
                rows.Children.Add(Visuals.Label(Ui("Перетащите виджет сюда, чтобы вернуть его на полку.", "Drop a widget here to return it to the shelf."), 12, Visuals.Muted));
            EnableWidgetDrop(shelf, widget => MoveWorkspaceWidget(widgets, widget, toApps: false));
            content.Children.Add(shelf);
        }
        AddWorkspaceGrid(content, section, items, widgets, stored, shelf: false);
    }

    CardShape ShapeFor(Item item) => IsGame(item) ? settings.GameCardShape : settings.AppCardShape;

    Dictionary<string, WorkspacePosition> TilePositions(MenuSection? section) =>
        section?.TilePositions ?? settings.FavoriteTilePositions;

    WorkspaceSlot AppSlot(Item item, int columns) =>
        new(0, 0, 1, ShapeFor(item) == CardShape.Wide ? Math.Min(2, columns) : 1);

    static WorkspaceSlot WidgetSlot(MenuWidget widget, int columns) =>
        new(0, 0, Math.Clamp(widget.Rows, 1, 3), Math.Clamp(widget.Columns, 1, Math.Min(columns, 3)));

    void MoveWorkspaceWidget(List<MenuWidget> widgets, MenuWidget widget, bool toApps)
    {
        if (widgets.Contains(widget))
        {
            if (widget.InAppGrid == toApps) return;
        }
        else if (!TryTransferWidget(widgets, widget)) return;

        widget.InAppGrid = toApps;
        Save();
        RenderResults();
    }

    void AddWorkspaceGrid(StackPanel content, MenuSection? section, List<Item> items,
        List<MenuWidget> widgets, List<string> stored, bool shelf)
    {
        var apps = items.Where(item => !shelf && !Hidden(item)).GroupBy(AppTile, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var widgetsById = widgets.Where(widget => widget.InAppGrid != shelf && OrbitComponents.Includes(widget)).GroupBy(WidgetTile)
            .ToDictionary(group => group.Key, group => group.First());
        int columns = Math.Clamp((int)((launcher.Width - 48) / 176), 1, 10);
        var sizes = new Dictionary<string, WorkspaceSlot>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in OrderedTiles(stored, items, widgets))
        {
            if (widgetsById.TryGetValue(key, out var widget)) sizes.Add(key, WidgetSlot(widget, columns));
            else if (apps.TryGetValue(key, out var item)) sizes.Add(key, AppSlot(item, columns));
        }

        if (sizes.Count == 0)
        {
            if (!shelf && widgets.Any(OrbitComponents.Includes))
            {
                var drop = Visuals.Panel(Visuals.Chrome(ThemeTone.Inset, "#21304366"), 12, new Thickness(12, 8, 12, 8));
                drop.Child = Visuals.Label(Ui("Перетащите виджет сюда, чтобы разместить его среди приложений.", "Drop a widget here to place it among the apps."), 12, Visuals.Muted);
                EnableWidgetDrop(drop, move => MoveWorkspaceWidget(widgets, move, toApps: true));
                content.Children.Add(drop);
            }
            return;
        }

        var positions = TilePositions(section);
        var layout = WorkspaceGridLayout.Arrange(sizes,
            new Dictionary<string, WorkspacePosition>(positions, StringComparer.OrdinalIgnoreCase), columns, shelf);
        var grid = new Grid { Margin = new Thickness(0, 0, 3, 10), Background = Brushes.Transparent };
        int rows = layout.Values.Max(slot => slot.Row + slot.Rows);
        double rowHeight = widgetsById.Count > 0 ? 170 : 110;
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < rows; i++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(rowHeight) });

        foreach (var (key, slot) in layout.OrderBy(pair => pair.Value.Row).ThenBy(pair => pair.Value.Column))
        {
            FrameworkElement tile;
            if (widgetsById.TryGetValue(key, out var widget)) tile = BuildWidget(widgets, widget);
            else
            {
                var item = apps[key];
                firstResult ??= item;
                var button = CreateCard(item, featured: true, game: false);
                if (ShapeFor(item) != CardShape.Square) button.Height = double.NaN;
                tile = button;
            }

            var clipped = new Border { Child = tile, Margin = new Thickness(0, 0, 7, 7), Background = Brushes.Transparent, ClipToBounds = true };
            tile.Margin = default;
            SetWorkspaceSlot(clipped, slot);
            grid.Children.Add(clipped);
        }

        var highlight = new Border
        {
            Margin = new Thickness(1, 1, 8, 8), CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1), BorderBrush = Visuals.Chrome(ThemeTone.Edge, "#969BC8ED"),
            Background = Visuals.Chrome(ThemeTone.Glow, "#197CA8DA"), IsHitTestVisible = false, Visibility = Visibility.Collapsed
        };
        grid.Children.Add(highlight);
        grid.AllowDrop = true;
        grid.DragLeave += (_, _) => highlight.Visibility = Visibility.Collapsed;
        grid.PreviewDragOver += (_, e) => PlaceTile(e, commit: false);
        grid.PreviewDrop += (_, e) => PlaceTile(e, commit: true);
        content.Children.Add(grid);

        void PlaceTile(DragEventArgs e, bool commit)
        {
            var widget = draggingWidget;
            var app = shelf ? null : dragging;
            if (widget is null && (app is null || Hidden(app))) return;

            var pointer = e.GetPosition(grid);
            int row = Math.Clamp((int)(pointer.Y / rowHeight), 0, rows - 1);
            int column = Math.Clamp((int)(pointer.X * columns / grid.ActualWidth), 0, columns - 1);
            string key = widget is not null ? WidgetTile(widget) : AppTile(app!);
            var size = widget is not null ? WidgetSlot(widget, columns) : AppSlot(app!, columns);
            bool fits = WorkspaceGridLayout.TryMove(layout, key, size, row, column, columns, out var slot, out var swap);
            bool alreadyPlaced = layout.TryGetValue(key, out var previous);
            if (fits && !commit)
            {
                SetWorkspaceSlot(highlight, slot with { Rows = Math.Min(slot.Rows, rows - slot.Row) });
                highlight.Visibility = Visibility.Visible;
            }
            else highlight.Visibility = Visibility.Collapsed;

            if (!fits && swap is not null && !alreadyPlaced) return;
            e.Handled = true;
            e.Effects = !fits ? DragDropEffects.None : widget is not null ? DragDropEffects.Move : DragDropEffects.Copy;
            if (!commit || !fits || alreadyPlaced && previous == slot && swap is null) return;

            if (widget is not null)
            {
                if (!widgets.Contains(widget) && !TryTransferWidget(widgets, widget)) return;
                widget.InAppGrid = !shelf;
            }
            else if (app is not null && !items.Any(item => SameTarget(item, app))) items.Add(app);

            foreach (var (other, current) in layout)
                positions[other] = new WorkspacePosition(current.Row, current.Column, shelf);
            if (swap is not null)
                positions[swap] = new WorkspacePosition(previous.Row, previous.Column, shelf);
            positions[key] = new WorkspacePosition(slot.Row, slot.Column, shelf);
            Save();
            RenderResults(results?.VerticalOffset);
        }
    }

    static void SetWorkspaceSlot(UIElement element, WorkspaceSlot slot)
    {
        Grid.SetRow(element, slot.Row);
        Grid.SetColumn(element, slot.Column);
        Grid.SetRowSpan(element, slot.Rows);
        Grid.SetColumnSpan(element, slot.Columns);
    }

    void TransferWidget(List<MenuWidget> destination, MenuWidget widget)
    {
        if (!TryTransferWidget(destination, widget)) return;
        Save();
        RenderResults();
    }

    bool TryTransferWidget(List<MenuWidget> destination, MenuWidget widget)
    {
        if (destination.Contains(widget) || widgetDragSource is not { } source || !source.Remove(widget)) return false;
        var section = settings.Sections.FirstOrDefault(entry => ReferenceEquals(entry.Widgets, source));
        TilePositions(section).Remove(WidgetTile(widget));
        AppendWorkspaceWidget(destination, widget);
        return true;
    }

    void AppendWorkspaceWidget(List<MenuWidget> widgets, MenuWidget widget)
    {
        var section = settings.Sections.FirstOrDefault(entry => ReferenceEquals(entry.Widgets, widgets));
        var stored = section?.TileOrder ?? settings.FavoriteTileOrder;
        var order = OrderedTiles(stored, section?.Items ?? favorites, widgets);
        widgets.Add(widget);
        stored.Clear();
        stored.AddRange(order);
        stored.Add(WidgetTile(widget));
    }

    string? PickWidgetImage()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp" };
        bool previous = modal;
        modal = true;
        try
        {
            bool? selected = launcher.IsVisible ? dialog.ShowDialog(launcher) : dialog.ShowDialog();
            return selected == true ? dialog.FileName : null;
        }
        finally { modal = previous; }
    }

    void EnableWidgetDrag(FrameworkElement header, Button options, List<MenuWidget> widgets, MenuWidget widget)
    {
        Point? start = null;
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (options.IsMouseOver) return;
            start = e.GetPosition(header);
            header.CaptureMouse();
        };
        header.MouseLeftButtonUp += (_, _) => { start = null; header.ReleaseMouseCapture(); };
        header.MouseMove += (_, e) =>
        {
            if (start is not { } origin || e.LeftButton != MouseButtonState.Pressed) return;
            Vector offset = e.GetPosition(header) - origin;
            if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            start = null;
            header.ReleaseMouseCapture();
            draggingWidget = widget;
            widgetDragSource = widgets;
            try { DragDrop.DoDragDrop(header, new DataObject("Orbit.Widget", widget.Id.ToString("N")), DragDropEffects.Move); }
            finally { draggingWidget = null; widgetDragSource = null; }
        };
    }

    void EnableWidgetDrop(FrameworkElement target, Action<MenuWidget> move)
    {
        target.AllowDrop = true;
        var feedback = DropFeedback.Track(target);
        target.DragOver += (_, e) =>
        {
            if (draggingWidget is null) return;
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
            feedback(true);
        };
        target.DragLeave += (_, _) => feedback(false);
        target.Drop += (_, e) =>
        {
            feedback(false);
            if (draggingWidget is not { } widget) return;
            e.Handled = true;
            e.Effects = DragDropEffects.Move;
            move(widget);
        };
    }

    void PinDesktopWidget(MenuWidget widget)
    {
        var work = SystemParameters.WorkArea;
        int offset = settings.DesktopMenuWidgets.Count % 7 * 22;
        settings.DesktopMenuWidgets.Add(new DesktopMenuWidget
        {
            Widget = widget.Copy(), X = work.Left + 32 + offset, Y = work.Top + 85 + offset,
            Width = Math.Min(440, 235 + (widget.Columns - 1) * 90),
            Height = Math.Min(450, 180 + (widget.Rows - 1) * 100)
        });
        Save();
        if (!preview) desktop.Refresh();
        SampleWidgets();
        Report("Виджет добавлен на рабочий стол. Размер меняется за нижний правый угол.");
    }
}
