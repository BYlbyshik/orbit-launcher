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
    enum SettingsGroup { Window, Dock, Appearance, Apps, Desktop, System }
    SettingsGroup settingsGroup;

    FrameworkElement SettingsLayout(Panel pagePanel)
    {
        var layout = new DockPanel();
        var navigation = new StackPanel { Width = 134, Margin = new Thickness(0, 0, 13, 0) };
        DockPanel.SetDock(navigation, Dock.Left);
        layout.Children.Add(navigation);
        foreach (var (group, title) in new[]
        {
            (SettingsGroup.Window, "Меню"), (SettingsGroup.Dock, "Док"),
            (SettingsGroup.Appearance, "Оформление"), (SettingsGroup.Apps, "Приложения"),
            (SettingsGroup.Desktop, "Рабочий стол"), (SettingsGroup.System, "Система")
        })
        {
            var active = group == settingsGroup;
            var tab = Button(Label(title, 13, active ? Accent : Muted, true), () =>
            {
                settingsGroup = group;
                BuildLauncher();
            }, active ? Brush("#B744567E") : Brushes.Transparent, new Thickness(10, 7, 10, 7));
            tab.HorizontalContentAlignment = HorizontalAlignment.Left;
            tab.Margin = new Thickness(0, 0, 0, 4);
            navigation.Children.Add(tab);
        }
        var scroll = new ScrollViewer { Content = pagePanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        layout.Children.Add(scroll);
        return layout;
    }

    void AddThemeSettings(Action<string, string, FrameworkElement> add)
    {
        void ApplyTheme()
        {
            Save();
            BuildDock();
            BuildLauncher();
        }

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
                ApplyTheme();
            }, Brush("#4C43577C"), new Thickness(7, 5, 7, 5));
            choice.Margin = new Thickness(3, 0, 0, 0);
            presets.Children.Add(choice);
        }
        add("Тема", "Применяет цвета фона, кнопок и акцента.", presets);

        Button ColorChoice(string title, string existing, string fallback, Action<string> change) =>
            Button(Label(existing.Length > 0 ? existing : "Выбрать цвет", 12, Accent, true), () =>
            {
                string? value = EditText(title, "Цвет в формате #RRGGBB", existing.Length > 0 ? existing : fallback, 7);
                if (value is null) return;
                if (ReadThemeColor(value) is null)
                {
                    Report("Укажите цвет вида #3A4B70.");
                    return;
                }
                change(value.ToUpperInvariant());
                ApplyTheme();
            }, Brush("#53536A91"));

        add("Цвет фона", "Оттенок меню и дока.",
            ColorChoice("Цвет фона", settings.ThemeBackground, "#20263F", value => settings.ThemeBackground = value));
        add("Цвет кнопок", "Оттенок обычных кнопок, карточек и плашек.",
            ColorChoice("Цвет кнопок", settings.ThemeButtons, "#384866", value => settings.ThemeButtons = value));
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
