using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    readonly HashSet<Action> steamWidgetUpdates = new();

    void RefreshSteamWidgets()
    {
        if (exiting) return;
        foreach (var update in steamWidgetUpdates.ToArray()) update();
    }

    FrameworkElement SteamWidgetBody(MenuWidget widget)
    {
        var list = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
        };
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        void Render()
        {
            list.Children.Clear();
            if (!settings.Steam)
            {
                list.Children.Add(Button(Label("Подключить Steam", 12, Dark, true), async () =>
                {
                    settings.Steam = true;
                    Save();
                    await LoadSteam();
                }, Accent));
                return;
            }

            var entries = games.Where(item => (!widget.SteamRecentOnly || item.LastPlayed > 0) && !Hidden(item))
                .Take(Math.Clamp(widget.SteamWidgetLimit, 3, 10));
            foreach (var item in entries)
            {
                var row = new DockPanel();
                var icon = AppIcon(item, 20, square: true);
                icon.Margin = new Thickness(0, 0, 7, 0);
                row.Children.Add(icon);
                var name = Label(item.Name, 12);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                row.Children.Add(name);
                var launch = Button(row, () => Launch(item), Chrome(ThemeTone.Control, "#35576E9C"), new Thickness(7, 4, 7, 4));
                launch.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                launch.Margin = new Thickness(0, 0, 0, 3);
                launch.ToolTip = item.Name;
                System.Windows.Automation.AutomationProperties.SetName(launch, "Запустить " + item.Name);
                list.Children.Add(launch);
            }
            if (list.Children.Count == 0)
            {
                var text = Label(steamLoading ? "Сканируем библиотеки Steam…" : widget.SteamRecentOnly
                    ? "Последних запусков пока нет." : "Steam-игры не найдены.", 12, Muted);
                text.TextWrapping = TextWrapping.Wrap;
                list.Children.Add(text);
            }
        }

        scroll.Loaded += (_, _) => { steamWidgetUpdates.Add(Render); Render(); };
        scroll.Unloaded += (_, _) => steamWidgetUpdates.Remove(Render);
        Render();
        return scroll;
    }
}
