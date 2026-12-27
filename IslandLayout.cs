using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    const string IslandDragFormat = "Orbit.Island.Tab";
    sealed record IslandTab(string Key, string Caption, string Symbol, MenuWidget? Widget = null);
    static readonly IslandTab[] DefaultIslandTabs =
    {
        new("music", "Музыка", "\uE8D6"), new("timer", "Таймер", "\uE916"),
        new("launch", "Запуск", "\uE7FC"), new("note", "Заметка", "\uE70B"),
        new("chats", "Чаты", "\uE8BD")
    };

    List<IslandTab> IslandTabs()
    {
        var all = DefaultIslandTabs.Where(tab => tab.Key != "chats" || OrbitComponents.Transport)
            .Concat(settings.IslandWidgets.Where(OrbitComponents.Includes).Select(widget =>
            new IslandTab(WidgetTile(widget), DisplayWidgetTitle(widget), WidgetGlyph(widget.Kind), widget)))
            .DistinctBy(tab => tab.Key).ToDictionary(tab => tab.Key);
        return settings.IslandOrder.Concat(all.Keys).Distinct().Where(all.ContainsKey).Select(key => all[key]).ToList();
    }

    bool MoveIslandTab(string source, string destination, bool after)
    {
        if (source == destination) return false;
        var order = IslandTabs().Select(tab => tab.Key).ToList();
        if (!order.Contains(destination) || !order.Remove(source)) return false;
        order.Insert(order.IndexOf(destination) + (after ? 1 : 0), source);
        settings.IslandOrder = order;
        Save();
        return true;
    }

    void AddIslandWidget(MenuWidget widget)
    {
        settings.IslandWidgets.Add(widget);
        Save();
        island?.RebuildTabs(WidgetTile(widget));
    }

    void RemoveIslandWidget(MenuWidget widget)
    {
        settings.IslandWidgets.Remove(widget);
        settings.IslandOrder.Remove(WidgetTile(widget));
        settings.HiddenIslandTabs.Remove(WidgetTile(widget));
        if (settings.IslandHomeTab == WidgetTile(widget)) settings.IslandHomeTab = "";
    }

    static void EnableIslandTabDrag(FrameworkElement handle, string key)
    {
        Point? start = null;
        handle.PreviewMouseLeftButtonDown += (_, e) => start = e.GetPosition(handle);
        handle.PreviewMouseLeftButtonUp += (_, _) => start = null;
        handle.LostMouseCapture += (_, _) => start = null;
        handle.PreviewMouseMove += (_, e) =>
        {
            if (start is not { } origin || e.LeftButton != MouseButtonState.Pressed) return;
            Vector offset = e.GetPosition(handle) - origin;
            if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            start = null;
            e.Handled = true;
            handle.ReleaseMouseCapture();
            DragDrop.DoDragDrop(handle, new DataObject(IslandDragFormat, key), DragDropEffects.Move);
        };
    }

    void EnableIslandTabDrop(FrameworkElement row, string key, Action changed)
    {
        row.AllowDrop = true;
        var feedback = DropFeedback.Track(row);
        row.DragOver += (_, e) =>
        {
            if (!e.Data.GetDataPresent(IslandDragFormat)) return;
            bool valid = e.Data.GetData(IslandDragFormat) is string source && source != key;
            e.Effects = valid ? DragDropEffects.Move : DragDropEffects.None;
            feedback(valid);
            e.Handled = true;
        };
        row.DragLeave += (_, _) => feedback(false);
        row.Drop += (_, e) =>
        {
            if (e.Data.GetData(IslandDragFormat) is not string source) return;
            e.Handled = true;
            feedback(false);
            if (MoveIslandTab(source, key, e.GetPosition(row).Y > row.ActualHeight / 2)) changed();
        };
    }

    void EditIslandLayout()
    {
        var (dialog, body) = CreateEditor("Собрать облачко", 510);
        var actions = new DockPanel { Margin = new Thickness(0, 0, 0, 9) };
        var done = Button(Label("Готово", 12, Dark, true), () => dialog.DialogResult = true, Accent);
        done.IsDefault = true;
        DockPanel.SetDock(done, Dock.Right);
        actions.Children.Add(done);
        var add = Button(Label("＋ Виджет", 12, Accent, true), null, Chrome(ThemeTone.Control, "#39495880"));
        add.HorizontalAlignment = HorizontalAlignment.Left;
        actions.Children.Add(add);
        body.Children.Add(actions);
        var rows = new StackPanel();
        var scroll = new ScrollViewer { Content = rows, MaxHeight = Math.Min(460, SystemParameters.WorkArea.Height * .55),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.Resources[typeof(ScrollBar)] = ScrollbarStyle;
        body.Children.Add(scroll);

        void Refresh()
        {
            double offset = scroll.VerticalOffset;
            rows.Children.Clear();
            var ordered = IslandTabs();
            foreach (var tab in ordered)
            {
                var layout = new DockPanel();
                var row = Panel(Chrome(ThemeTone.Inset, "#473E5272"), 9, new Thickness(5), Chrome(ThemeTone.Edge, "#426984AA"));
                row.Child = layout;
                row.Margin = new Thickness(0, 0, 4, 4);
                var grip = Button(Glyph("\uE76F", 13, Muted), null, padding: new Thickness(5));
                grip.Cursor = Cursors.SizeAll;
                grip.ToolTip = "Перетащите для изменения порядка";
                DockPanel.SetDock(grip, Dock.Left);
                layout.Children.Add(grip);
                EnableIslandTabDrag(grip, tab.Key);
                EnableIslandTabDrop(row, tab.Key, Refresh);

                var commands = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(commands, Dock.Right);
                layout.Children.Add(commands);
                void AddButton(string symbol, string tooltip, Action action)
                {
                    var button = Button(Glyph(symbol, 12, Accent), action, padding: new Thickness(6, 4, 6, 4));
                    button.ToolTip = tooltip;
                    System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
                    commands.Children.Add(button);
                }
                int index = rows.Children.Count;
                if (index > 0) AddButton("\uE70E", "Выше", () => { if (MoveIslandTab(tab.Key, ordered[index - 1].Key, false)) Refresh(); });
                if (index < ordered.Count - 1) AddButton("\uE70D", "Ниже", () => { if (MoveIslandTab(tab.Key, ordered[index + 1].Key, true)) Refresh(); });
                if (tab.Widget is { } widget) AddButton("\uE74D", "Убрать виджет с острова", () => { RemoveIslandWidget(widget); Save(); Refresh(); });
                var caption = Label(tab.Caption, 12, Text, true);
                caption.TextTrimming = TextTrimming.CharacterEllipsis;
                var visible = new CheckBox { Content = caption, IsChecked = !settings.HiddenIslandTabs.Contains(tab.Key),
                    Foreground = Text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
                System.Windows.Automation.AutomationProperties.SetName(visible, "Показывать на острове: " + tab.Caption);
                visible.Checked += (_, _) => { settings.HiddenIslandTabs.Remove(tab.Key); Save(); };
                visible.Unchecked += (_, _) => { if (!settings.HiddenIslandTabs.Contains(tab.Key)) settings.HiddenIslandTabs.Add(tab.Key); Save(); };
                layout.Children.Add(visible);
                rows.Children.Add(row);
            }
            scroll.ScrollToVerticalOffset(offset);
        }

        add.Click += (_, _) => OpenWidgetLibrary(null, widget => { settings.IslandWidgets.Add(widget); Save(); Refresh(); }, dialog);
        Refresh();
        ShowEditor(dialog, add);
        island?.RebuildTabs();
    }
}
