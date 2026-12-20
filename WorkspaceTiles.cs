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
    readonly List<Action> desktopWidgetUpdates = new();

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
        if (widgets.Count > 0)
        {
            var shelfTitle = Visuals.Label(Ui("Полка виджетов", "Widget shelf"), 15, bold: true);
            var shelf = Visuals.Panel(Visuals.Chrome(ThemeTone.Inset, "#21304366"), 14, new Thickness(12, 8, 12, 3));
            shelf.Margin = new Thickness(0, 0, 2, 12);
            var rows = new StackPanel();
            shelf.Child = rows;
            shelfTitle.Margin = new Thickness(0, 0, 0, 7);
            rows.Children.Add(shelfTitle);
            if (widgets.Any(widget => !widget.InAppGrid))
                AddWorkspaceGrid(rows, section, items, widgets, stored, shelf: true);
            else
                rows.Children.Add(Visuals.Label(Ui("Перетащите виджет сюда, чтобы вернуть его на полку.", "Drop a widget here to return it to the shelf."), 12, Visuals.Muted));
            EnableWidgetDrop(shelf, widget => MoveWorkspaceWidget(widgets, stored, items, widget, toApps: false));
            content.Children.Add(shelf);
        }
        AddWorkspaceGrid(content, section, items, widgets, stored, shelf: false);
    }

    CardShape ShapeFor(Item item) => IsGame(item) ? settings.GameCardShape : settings.AppCardShape;

    void MoveWorkspaceWidget(List<MenuWidget> widgets, List<string> stored, List<Item> items,
        MenuWidget widget, bool toApps, string? targetKey = null)
    {
        bool moved = widget.InAppGrid != toApps;
        widget.InAppGrid = toApps;
        if (!widgets.Contains(widget))
        {
            TransferWidget(widgets, widget);
            return;
        }

        if (targetKey is not null && SwapWorkspaceTiles(stored, items, widgets, WidgetTile(widget), targetKey)) return;
        if (moved) { Save(); RenderResults(); }
    }

    void AddWorkspaceGrid(StackPanel content, MenuSection? section, List<Item> items,
        List<MenuWidget> widgets, List<string> stored, bool shelf)
    {
        var apps = items.Where(item => !shelf && !Hidden(item)).GroupBy(AppTile, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var widgetsById = widgets.Where(widget => widget.InAppGrid != shelf).GroupBy(WidgetTile)
            .ToDictionary(group => group.Key, group => group.First());
        var grid = new Grid { Margin = new Thickness(0, 0, 3, 10), Background = Brushes.Transparent };
        int columns = Math.Clamp((int)((launcher.Width - 48) / 176), 1, 10);
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        var occupied = new HashSet<(int Row, int Column)>();
        int next = 0;
        var order = OrderedTiles(stored, items, widgets);

        foreach (string key in order)
        {
            FrameworkElement tile;
            int width = 1, height = 1;
            if (widgetsById.TryGetValue(key, out var widget))
            {
                width = Math.Clamp(widget.Columns, 1, Math.Min(columns, 3));
                height = Math.Clamp(widget.Rows, 1, 3);
                tile = BuildWidget(widgets, widget);
            }
            else if (apps.TryGetValue(key, out var item))
            {
                firstResult ??= item;
                var button = CreateCard(item, featured: true, game: false);
                var shape = ShapeFor(item);
                if (shape == CardShape.Wide) width = Math.Min(2, columns);
                if (shape != CardShape.Square) button.Height = double.NaN;
                tile = button;
            }
            else continue;

            int row, column;
            while (true)
            {
                row = next / columns;
                column = next++ % columns;
                if (column + width > columns) continue;
                bool free = true;
                for (int y = row; y < row + height; y++)
                    for (int x = column; x < column + width; x++)
                        free &= !occupied.Contains((y, x));
                if (free) break;
            }
            for (int y = row; y < row + height; y++)
                for (int x = column; x < column + width; x++)
                    occupied.Add((y, x));
            while (grid.RowDefinitions.Count < row + height)
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(widgetsById.Count > 0 ? 170 : 110) });

            var clipped = new Border { Child = tile, Margin = new Thickness(0, 0, 7, 7), Background = Brushes.Transparent, ClipToBounds = true };
            tile.Margin = default;
            Grid.SetRow(clipped, row);
            Grid.SetColumn(clipped, column);
            Grid.SetColumnSpan(clipped, width);
            Grid.SetRowSpan(clipped, height);
            if (!shelf) EnableDrop(clipped, move =>
            {
                string incoming = AppTile(move);
                if (items.Any(app => SameTarget(app, move))) SwapWorkspaceTiles(stored, items, widgets, incoming, key);
                else if (section is null) PlaceFavorite(move);
                else AddToSection(section, move);
            });
            EnableWidgetDrop(clipped, move => MoveWorkspaceWidget(widgets, stored, items, move, !shelf, key));
            grid.Children.Add(clipped);
        }
        if (grid.Children.Count > 0)
        {
            EnableWidgetDrop(grid, move => MoveWorkspaceWidget(widgets, stored, items, move, !shelf));
            content.Children.Add(grid);
        }
        else if (!shelf && widgets.Count > 0)
        {
            var drop = Visuals.Panel(Visuals.Chrome(ThemeTone.Inset, "#21304366"), 12, new Thickness(12, 8, 12, 8));
            drop.Child = Visuals.Label(Ui("Перетащите виджет сюда, чтобы разместить его среди приложений.", "Drop a widget here to place it among the apps."), 12, Visuals.Muted);
            EnableWidgetDrop(drop, move => MoveWorkspaceWidget(widgets, stored, items, move, toApps: true));
            content.Children.Add(drop);
        }
    }

    bool SwapWorkspaceTiles(List<string> stored, List<Item> items, List<MenuWidget> widgets, string from, string to)
    {
        var order = OrderedTiles(stored, items, widgets);
        int start = order.FindIndex(value => string.Equals(value, from, StringComparison.OrdinalIgnoreCase));
        int end = order.FindIndex(value => string.Equals(value, to, StringComparison.OrdinalIgnoreCase));
        if (start < 0 || end < 0 || start == end) return false;
        (order[start], order[end]) = (order[end], order[start]);
        stored.Clear();
        stored.AddRange(order);
        Save();
        RenderResults();
        return true;
    }

    void TransferWidget(List<MenuWidget> destination, MenuWidget widget)
    {
        if (destination.Contains(widget) || widgetDragSource is not { } source || !source.Remove(widget)) return;
        AppendWorkspaceWidget(destination, widget);
        Save();
        RenderResults();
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
