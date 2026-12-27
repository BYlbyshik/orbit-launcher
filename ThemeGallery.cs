using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    enum AppearancePage { Theme, Colors, Tiles }
    AppearancePage appearancePage;

    FrameworkElement AppearanceNavigation() => SettingsTabs(new[] {
        (AppearancePage.Theme, "Общая тема"), (AppearancePage.Colors, "Цвета и фон"), (AppearancePage.Tiles, "Карточки")
    }, appearancePage, page =>
    {
        if (appearancePage == page) return;
        appearancePage = page;
        BuildLauncher();
    }, out _);

    FrameworkElement SettingsTabs<T>((T Page, string Caption)[] choices, T selected, Action<T> select, out Action<T> paint)
        where T : struct, Enum
    {
        var row = new UniformGrid { Rows = 1 };
        var tabs = Panel(Chrome(ThemeTone.Inset, "#A91A2338"), 15, new Thickness(4), Chrome(ThemeTone.Edge, "#334F6483"));
        tabs.Child = row;
        tabs.Margin = new Thickness(0, 0, 5, 12);
        foreach (var (page, caption) in choices)
        {
            var name = Label(caption, 12.5, Text, true);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            var tab = Button(name, () => select(page), Brushes.Transparent, new Thickness(3, 8, 3, 8));
            tab.ToolTip = caption;
            AutomationProperties.SetName(tab, caption);
            row.Children.Add(tab);
        }
        paint = page =>
        {
            for (int i = 0; i < choices.Length; i++)
            {
                var button = (Button)row.Children[i];
                bool active = choices[i].Page.Equals(page);
                button.Background = active ? Chrome(ThemeTone.Selected, "#A2476385") : Brushes.Transparent;
                button.BorderBrush = active ? Chrome(ThemeTone.Edge, "#55647C9C") : Brushes.Transparent;
                ((TextBlock)button.Content).Foreground = active ? Text : Muted;
                AutomationProperties.SetItemStatus(button, active ? "Выбрано" : "");
            }
        };
        paint(selected);
        return tabs;
    }

    void ChangeTheme()
    {
        ApplyAccent();
        Save();
        BuildDock();
        BuildLauncher();
    }

    sealed record SavedPalette(bool System, bool Liquid, string Background, string Buttons, string Accent);
    SavedPalette? previousPalette;
    SavedPalette CurrentPalette() => new(settings.UseWindowsAccent, settings.DesktopLiquid,
        settings.ThemeBackground, settings.ThemeButtons, settings.Accent);

    void ChoosePalette(DesktopPalette? palette)
    {
        var previous = CurrentPalette();
        settings.UseWindowsAccent = palette == null;
        if (palette != null)
        {
            settings.DesktopLiquid = palette.Liquid;
            settings.ThemeBackground = palette.Background;
            settings.ThemeButtons = palette.Buttons;
            settings.Accent = palette.Accent;
        }
        if (previous == CurrentPalette()) return;
        previousPalette = previous;
        ChangeTheme();
    }

    void RestorePalette()
    {
        if (previousPalette is not { } previous) return;
        previousPalette = null;
        settings.UseWindowsAccent = previous.System;
        settings.DesktopLiquid = previous.Liquid;
        settings.ThemeBackground = previous.Background;
        settings.ThemeButtons = previous.Buttons;
        settings.Accent = previous.Accent;
        ChangeTheme();
    }

    // Render the same miniature composition in each candidate's own colours. A normal
    // themed button background would recolour all samples when the current theme changes.
    Button ThemeSample(DesktopPalette? palette, bool active)
    {
        string name = palette?.Name ?? "Windows";
        var ground = Brush(palette == null ? "#14345F" : palette.Background.Length == 0 ? "#20263F" : palette.Background);
        var tile = Brush(palette == null ? "#285789" : palette.Buttons.Length == 0 ? "#384866" : palette.Buttons);
        var tint = Brush(palette?.Accent ?? "#B8EEFF");
        bool light = OrbitPalette.Luminance(ground.Color) > .3;
        var paper = light ? Brush("#172439") : Brushes.White;
        var content = new Grid { Height = 68 };
        var sample = new Grid { Margin = new Thickness(10, 9, 10, 29) };
        sample.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        sample.ColumnDefinitions.Add(new ColumnDefinition());
        var tileFace = Panel(tile, 8);
        if (palette is null)
        {
            // The Windows glyph isn't present in every Segoe icon font.
            var panes = new UniformGrid { Columns = 2, Rows = 2, Width = 16, Height = 16 };
            for (int i = 0; i < 4; i++)
                panes.Children.Add(new Border { Background = tint, Margin = new Thickness(.7) });
            tileFace.Child = panes;
        }
        else tileFace.Child = Glyph("\uE790", 15, tint);
        sample.Children.Add(tileFace);
        var shapes = new StackPanel { Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        foreach (var (size, width, brush) in new[] { (5, 32, tint), (4, 50, tile) })
        {
            var line = Panel(brush, 3);
            line.Height = size;
            line.MaxWidth = width;
            line.Margin = new Thickness(0, 2, 0, 2);
            shapes.Children.Add(line);
        }
        shapes.HorizontalAlignment = HorizontalAlignment.Left;
        shapes.Width = 50;
        Grid.SetColumn(shapes, 1);
        sample.Children.Add(shapes);
        content.Children.Add(sample);
        if (active)
        {
            var tick = Panel(tint, 10);
            tick.Width = tick.Height = 18;
            tick.VerticalAlignment = VerticalAlignment.Top;
            tick.HorizontalAlignment = HorizontalAlignment.Right;
            tick.Margin = new Thickness(0, 7, 7, 0);
            tick.Child = Glyph("\uE73E", 10, OrbitPalette.Luminance(tint.Color) > .18 ? Brushes.Black : Brushes.White);
            content.Children.Add(tick);
        }
        var label = Label(name, 12, paper, true);
        label.VerticalAlignment = VerticalAlignment.Bottom;
        label.Margin = new Thickness(10, 0, 6, 8);
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        content.Children.Add(label);
        var button = Button(content, () => ChoosePalette(palette), padding: new Thickness(0));
        button.Background = new LinearGradientBrush(tile.Color, ground.Color, 50);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.BorderBrush = active ? Accent : Chrome(ThemeTone.Edge, "#454F6483");
        button.BorderThickness = new Thickness(active ? 2 : 1);
        button.Margin = new Thickness(3);
        button.ToolTip = palette is null ? "Следовать цвету и светлому или тёмному режиму Windows" :
            palette.Liquid ? "Красное стекло и подсветка дока. Для переливов выбери фон «Атлас»." : name;
        AutomationProperties.SetName(button, name);
        AutomationProperties.SetItemStatus(button, active ? "Выбрано" : "");
        return button;
    }

    FrameworkElement ThemeGallery(DesktopPalette? selected)
    {
        var surface = new StackPanel();
        var bar = new DockPanel { Margin = new Thickness(0, 0, 5, 9) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(actions, Dock.Right);
        bar.Children.Add(actions);
        var undo = Button(Glyph("\uE7A7", 15), RestorePalette, padding: new Thickness(10, 7, 10, 7));
        undo.IsEnabled = previousPalette is not null;
        undo.Opacity = undo.IsEnabled ? 1 : .45;
        Describe(undo, "Отменить последнее изменение палитры");
        var reset = Button(Label("Сбросить", 12, Text, true), () => ChoosePalette(desktopPalettes[0]));
        Describe(reset, "Вернуть стандартные цвета Orbit. Обои, размеры и раскладка сохранятся.");
        foreach (var button in new[] { undo, reset })
        {
            button.Margin = new Thickness(6, 0, 0, 0);
            actions.Children.Add(button);
        }
        var preview = Panel(Chrome(ThemeTone.Window, "#20263F"), 11, new Thickness(11, 6, 11, 6), Line);
        var strip = new DockPanel();
        var dock = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(dock, Dock.Right);
        strip.Children.Add(dock);
        foreach (var glyph in new[] { "\uE8BD", "\uE7FC", "\uE8EA" })
        {
            var icon = Panel(Brushes.Transparent, 6, new Thickness(6, 4, 6, 4));
            icon.Child = Glyph(glyph, 13);
            icon.Margin = new Thickness(4, 0, 0, 0);
            dock.Children.Add(icon);
        }
        var title = Label("", 12, Text, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        strip.Children.Add(title);
        preview.Child = strip;
        preview.ToolTip = "Наведите на тему для примера. Нажмите, чтобы применить.";
        preview.SizeChanged += (_, e) => dock.Visibility = e.NewSize.Width >= 218 ? Visibility.Visible : Visibility.Collapsed;
        bar.Children.Add(preview);
        surface.Children.Add(bar);

        void Sample(string name, Brush back, Brush tile, Brush accent)
        {
            preview.Background = back;
            title.Text = name;
            title.Foreground = accent;
            foreach (Border plate in dock.Children)
            {
                plate.Background = tile;
                ((TextBlock)plate.Child).Foreground = accent;
            }
        }
        void Current() => Sample(settings.UseWindowsAccent ? "Windows" : selected?.Name ?? "Своя палитра",
            Chrome(ThemeTone.Window, "#20263F"), Chrome(ThemeTone.Control, "#384866"), Accent);
        Current();
        var grid = new UniformGrid { Columns = 3, Margin = new Thickness(-3, -3, 2, 10) };
        void Swatch(DesktopPalette? palette, bool active)
        {
            var chip = ThemeSample(palette, active);
            grid.Children.Add(chip);
            if (active) return;
            void Show() => Sample(palette?.Name ?? "Windows",
                Brush(palette is null ? "#14345F" : palette.Background.Length == 0 ? "#20263F" : palette.Background),
                Brush(palette is null ? "#285789" : palette.Buttons.Length == 0 ? "#384866" : palette.Buttons),
                Brush(palette?.Accent ?? "#B8EEFF"));
            chip.MouseEnter += (_, _) => Show();
            chip.MouseLeave += (_, _) => Current();
            chip.GotKeyboardFocus += (_, _) => Show();
            chip.LostKeyboardFocus += (_, _) => Current();
        }
        Swatch(null, settings.UseWindowsAccent);
        foreach (var palette in desktopPalettes) Swatch(palette, palette == selected);
        grid.SizeChanged += (_, e) =>
        {
            int columns = e.NewSize.Width >= 565 ? 4 : e.NewSize.Width >= 398 ? 3 : 2;
            if (columns != grid.Columns) grid.Columns = columns;
        };
        surface.Children.Add(grid);
        return surface;
    }

    void LinkGameColors()
    {
        if (gameConsole is { EditingAppearance: true })
        {
            Report("Сначала сохрани или отмени изменения игровой темы.");
            return;
        }
        settings.GameFollowTheme = !settings.GameFollowTheme;
        Save();
        gameConsole?.ReloadSavedAppearance();
        BuildLauncher();
    }

    void TogglePhoneColors()
    {
        settings.MobileFollowTheme = !PhoneFollowsTheme;
        Save();
        var look = PhoneLook();
        mobileHost?.UpdateAppearance(look, MobileWallpaperFor(look), settings.MobileUiScale);
    }

    FrameworkElement ThemeLinks()
    {
        var content = new StackPanel();
        var title = Label("Где использовать тему", 14, Text, true);
        content.Children.Add(title);
        var hint = Label(OrbitComponents.TransportOnly ? "Чаты, звонки и сети используют общую палитру." :
            OrbitComponents.Transport ? "Меню, док, облачко, чаты и звонки используют цвета Orbit." :
            "Меню, док и облачко используют цвета Orbit.", 12, Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.Margin = new Thickness(0, 4, 0, 9);
        content.Children.Add(hint);
        var links = new UniformGrid { Columns = 2, Margin = new Thickness(-3, 0, -3, 0) };
        links.SizeChanged += (_, e) => links.Columns = e.NewSize.Width < 360 || links.Children.Count < 2 ? 1 : 2;
        void Link(string icon, string label, bool linked, string tooltip, Action action)
        {
            var row = new DockPanel();
            var state = Glyph(linked ? "\uE73E" : "\uE790", 13, linked ? Accent : Muted);
            DockPanel.SetDock(state, Dock.Right);
            row.Children.Add(state);
            var mark = Glyph(icon, 17, linked ? Accent : Muted);
            mark.Margin = new Thickness(0, 0, 9, 0);
            row.Children.Add(mark);
            var info = new StackPanel();
            info.Children.Add(Label(label, 12.5, Text, true));
            info.Children.Add(Label(linked ? "Цвета Orbit" : "Свои цвета", 11.5, Muted));
            row.Children.Add(info);
            var button = Button(row, action, Chrome(linked ? ThemeTone.Selected : ThemeTone.Control, "#B3415275"), new Thickness(10, 8, 10, 8));
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Margin = new Thickness(3);
            button.BorderBrush = linked ? Chrome(ThemeTone.Edge, "#6E93AFCC") : Brushes.Transparent;
            button.ToolTip = tooltip;
            AutomationProperties.SetName(button, label + (linked ? " · Цвета Orbit" : " · Свои цвета"));
            links.Children.Add(button);
        }
        if (OrbitComponents.Desktop) Link("\uE7FC", "Игровой режим", settings.GameFollowTheme,
            "Переключить между общей темой и сохранённой палитрой игр. Раскладка и виджеты сохранятся.", LinkGameColors);
        if (OrbitComponents.Transport) Link("\uE8EA", "Телефон", PhoneFollowsTheme,
            "На телефоне выбери «С компьютера». Свою палитру и обои можно настроить в разделе «Телефон».",
            () => { TogglePhoneColors(); BuildLauncher(); });
        content.Children.Add(links);
        var frame = Panel(Chrome(ThemeTone.Surface, "#A72C3B55"), 16, new Thickness(15, 13, 15, 11),
            Chrome(ThemeTone.Edge, "#334F6483"));
        frame.Child = content;
        frame.Margin = new Thickness(0, 0, 5, 7);
        return frame;
    }
}
