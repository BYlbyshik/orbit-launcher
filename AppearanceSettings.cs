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

    FrameworkElement SettingsLayout(Panel pagePanel)
    {
        var layout = new DockPanel();
        var navigation = new StackPanel { Width = 134, Margin = new Thickness(0, 0, 13, 0) };
        DockPanel.SetDock(navigation, Dock.Left);
        layout.Children.Add(navigation);
        foreach (var (group, title) in new[]
        {
            (SettingsGroup.Window, "Меню"), (SettingsGroup.Dock, "Док"), (SettingsGroup.Island, "Остров"),
            (SettingsGroup.Appearance, "Оформление"), (SettingsGroup.Apps, "Приложения"),
            (SettingsGroup.Desktop, "Рабочий стол"), (SettingsGroup.Updates, "Обновления"),
            (SettingsGroup.System, "Система")
        })
        {
            var active = group == settingsGroup;
            var tab = Button(Label(title, 13, active ? Accent : Muted, true), () =>
            {
                settingsGroup = group;
                BuildLauncher();
            }, active ? Chrome(ThemeTone.Selected, "#B744567E") : Brushes.Transparent, new Thickness(10, 7, 10, 7));
            tab.HorizontalContentAlignment = HorizontalAlignment.Left;
            tab.Margin = new Thickness(0, 0, 0, 4);
            navigation.Children.Add(tab);
        }
        var scroll = new ScrollViewer { Content = pagePanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        layout.Children.Add(scroll);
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
