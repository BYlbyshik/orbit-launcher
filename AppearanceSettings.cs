using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    enum SettingsGroup { Window, Dock, Island, Appearance, Apps, Desktop, Updates, System }
    SettingsGroup settingsGroup;

    FrameworkElement SettingsPage()
    {
        var sections = new (SettingsGroup Group, string Title, string Icon, string Detail)[]
        {
            (SettingsGroup.Window, "Меню", "\uE737", "Размер окна и клавиши запуска"),
            (SettingsGroup.Dock, "Док", "\uE73F", "Панель приложений, трей и эффекты"),
            (SettingsGroup.Island, "Облачко", "\uE8B1", "Вкладки, виджеты и поведение острова"),
            (SettingsGroup.Appearance, "Оформление", "\uE771", "Тема Windows, палитра и фон"),
            (SettingsGroup.Apps, "Приложения", "\uE71D", "Каталог приложений и игровые библиотеки"),
            (SettingsGroup.Desktop, "Рабочий стол", "\uE7F4", "Часы, обои и закреплённые виджеты"),
            (SettingsGroup.Updates, "Обновления", "\uE895", "Версия Orbit и проверка релизов"),
            (SettingsGroup.System, "Система", "\uE713", "Автозапуск и удаление Orbit")
        };
        var layout = new DockPanel();
        var navigation = Panel(Chrome(ThemeTone.Inset, "#7D1B2740"), 16,
            new Thickness(7), Chrome(ThemeTone.Edge, "#334F6483"));
        navigation.Width = 155;
        navigation.Margin = new Thickness(0, 0, 15, 0);
        DockPanel.SetDock(navigation, Dock.Left);
        layout.Children.Add(navigation);
        var tabs = new StackPanel();
        var navigationScroll = new ScrollViewer
        {
            Content = tabs, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        navigationScroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        navigation.Child = navigationScroll;

        var scrolledBody = new StackPanel();
        var title = Label("", 24, Text, true);
        var detail = Label("", 12, Muted);
        detail.TextWrapping = TextWrapping.Wrap;
        var heading = new StackPanel { Margin = new Thickness(3, 1, 6, 14) };
        heading.Children.Add(title);
        detail.Margin = new Thickness(0, 4, 0, 0);
        heading.Children.Add(detail);
        scrolledBody.Children.Add(heading);
        var content = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        scrolledBody.Children.Add(content);
        var scroll = new ScrollViewer
        {
            Content = scrolledBody, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        layout.Children.Add(scroll);
        var items = new System.Collections.Generic.Dictionary<SettingsGroup, (Button Button, TextBlock Title, TextBlock Icon)>();

        void Select(SettingsGroup group)
        {
            settingsGroup = group;
            foreach (var section in sections)
            {
                bool active = section.Group == group;
                var tab = items[section.Group];
                tab.Button.Background = active ? Chrome(ThemeTone.Selected, "#A756678C") : Brushes.Transparent;
                tab.Button.BorderBrush = active ? Chrome(ThemeTone.Edge, "#526D86A5") : Brushes.Transparent;
                tab.Title.Foreground = active ? Text : Muted;
                tab.Icon.Foreground = active ? Accent : Muted;
                if (active)
                {
                    title.Text = section.Title;
                    detail.Text = section.Detail;
                }
            }
            content.Content = SettingsGroupPage();
            scroll.ScrollToTop();
        }

        foreach (var section in sections)
        {
            var row = new DockPanel();
            var icon = Glyph(section.Icon, 14, Muted);
            icon.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(icon);
            var caption = Label(section.Title, 12, Muted, true);
            caption.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Children.Add(caption);
            var tab = Button(row, () => { if (section.Group != settingsGroup) Select(section.Group); },
                padding: new Thickness(9, 8, 9, 8));
            tab.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            tab.ToolTip = section.Title;
            System.Windows.Automation.AutomationProperties.SetName(tab, section.Title);
            tab.Margin = new Thickness(0, 0, 0, 2);
            tabs.Children.Add(tab);
            items.Add(section.Group, (tab, caption, icon));
        }
        layout.SizeChanged += (_, e) =>
        {
            double width = e.NewSize.Width < 680 ? 119 : 155;
            if (navigation.Width != width) navigation.Width = width;
        };
        Select(settingsGroup);
        return layout;
    }

    FrameworkElement CardShapeChoices(CardShape selected, Action<CardShape> choose)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (value, title) in new[]
        {
            (CardShape.Regular, "Обычные"), (CardShape.Square, "Квадратные"), (CardShape.Wide, "Широкие")
        })
        {
            var button = Button(Label(title, 12, value == selected ? Dark : Text, true), () =>
            {
                choose(value);
                Save();
                BuildLauncher();
            }, value == selected ? Accent : Chrome(ThemeTone.Control, "#394B70"), new Thickness(7, 5, 7, 5));
            button.Margin = new Thickness(3, 0, 0, 0);
            row.Children.Add(button);
        }
        return row;
    }

    void AddThemeSettings(Action<string, string, FrameworkElement> add)
    {
        void ApplyTheme()
        {
            ApplyAccent();
            Save();
            BuildDock();
            BuildLauncher();
        }

        var source = new MonitorPicker<bool>(new[] { (true, "Тема Windows"), (false, "Своя тема") }, settings.UseWindowsAccent);
        source.Changed += () =>
        {
            settings.UseWindowsAccent = source.Value;
            ApplyTheme();
        };
        add("Источник оформления", "Тема Windows задаёт светлый или тёмный режим, фон, карточки и акцент.", source.Control);

        var presets = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (title, background, buttons, accent) in new[]
        {
            ("Стандарт", "", "", "#B8F4D6"),
            ("Графит", "#262936", "#39445C", "#ADD5FF"),
            ("Сирень", "#382955", "#514071", "#E0C1FF"),
            ("Мята", "#1C3B3B", "#28585B", "#BAF4D3")
        })
        {
            var choice = Button(Label(title, 12, Text, true), () =>
            {
                settings.ThemeBackground = background;
                settings.ThemeButtons = buttons;
                settings.Accent = accent;
                settings.UseWindowsAccent = false;
                ApplyTheme();
            }, Chrome(ThemeTone.Control, "#4C43577C"), new Thickness(7, 5, 7, 5));
            choice.Margin = new Thickness(3, 0, 0, 0);
            presets.Children.Add(choice);
        }
        add("Готовые темы", "Применяют цвета фона, кнопок и акцента.", presets);

        Button ColorChoice(string title, string existing, string fallback, Action<string> change)
        {
            string initial = ReadThemeColor(existing) is not null ? existing : fallback;
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            var swatch = Panel(Brush(initial), 5, stroke: Chrome(ThemeTone.Edge, "#8296B5"));
            swatch.Width = swatch.Height = 17;
            swatch.Margin = new Thickness(0, 0, 7, 0);
            content.Children.Add(swatch);
            content.Children.Add(Label(initial, 12, Text, true));
            var button = Button(content, () =>
            {
                if (PickThemeColor(title, initial) is not { } value) return;
                change(value);
                ApplyTheme();
            }, Chrome(ThemeTone.Control, "#53536A91"));
            System.Windows.Automation.AutomationProperties.SetName(button, title);
            button.ToolTip = "Открыть палитру";
            return button;
        }

        add("Цвет фона", "Оттенок меню и дока.",
            ColorChoice("Цвет фона", settings.ThemeBackground, "#20263F", value =>
            {
                settings.ThemeBackground = value;
                settings.UseWindowsAccent = false;
            }));
        add("Цвет кнопок", "Оттенок обычных кнопок, карточек и плашек.",
            ColorChoice("Цвет кнопок", settings.ThemeButtons, "#384866", value =>
            {
                settings.ThemeButtons = value;
                settings.UseWindowsAccent = false;
            }));
        add("Свой цвет акцента", "Выбор в палитре переключает Orbit на свою тему.",
            ColorChoice("Свой цвет акцента", settings.Accent, Preferences.DefaultAccent, value =>
            {
                settings.Accent = value;
                settings.UseWindowsAccent = false;
            }));
        add("Прозрачность кнопок", "Регулировка заливки кнопок и карточек.",
            ThemeOpacity(settings.ButtonOpacity, value => settings.ButtonOpacity = value, ApplyTheme));
        add("Прозрачность дока", "Регулировка фона дока.",
            ThemeOpacity(settings.DockOpacity, value => settings.DockOpacity = value, ApplyTheme));
    }

    FrameworkElement ThemeOpacity(double existing, Action<double> set, Action apply)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var slider = new Slider { Minimum = .35, Maximum = 1, TickFrequency = .01, IsSnapToTickEnabled = true,
            IsMoveToPointEnabled = true, SmallChange = .01, LargeChange = .1, Value = existing, Width = 116 };
        var value = Label($"{slider.Value:P0}", 12, Accent, true);
        value.Width = 47;
        value.TextAlignment = TextAlignment.Right;
        bool dirty = false;
        void Finish()
        {
            if (!dirty) return;
            dirty = false;
            apply();
        }
        slider.ValueChanged += (_, e) =>
        {
            dirty = true;
            set(e.NewValue);
            value.Text = $"{e.NewValue:P0}";
            if (Mouse.LeftButton != MouseButtonState.Pressed) Finish();
        };
        slider.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) =>
            slider.Dispatcher.BeginInvoke(Finish, DispatcherPriority.Background)), true);
        slider.LostMouseCapture += (_, _) => { if (Mouse.LeftButton != MouseButtonState.Pressed) Finish(); };
        row.Children.Add(slider);
        row.Children.Add(value);
        return row;
    }
}
