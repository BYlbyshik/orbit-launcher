using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    MobileShortcut? ShortcutFor(Item item) => settings.MobileShortcuts.FirstOrDefault(tile =>
        string.Equals(tile.App.Target, item.Target, StringComparison.OrdinalIgnoreCase));

    bool PinToPhone(Item item)
    {
        if (Hidden(item) || string.IsNullOrWhiteSpace(item.Target)) return false;
        var tile = ShortcutFor(item);
        bool rebind = tile is not null && item.ImLauncherPackId.HasValue && tile.App.ImLauncherPackId != item.ImLauncherPackId;
        if (tile is null)
        {
            if (settings.MobileShortcuts.Count >= MobileHost.ShortcutLimit) return false;
            tile = new MobileShortcut(Guid.NewGuid(), item);
            settings.MobileShortcuts.Add(tile);
        }
        else if (rebind)
        {
            int index = settings.MobileShortcuts.IndexOf(tile);
            settings.MobileShortcuts[index] = tile with { App = item };
        }

        // Null uses the default layout. A custom board can intentionally omit older shortcuts.
        // Add only this tile and preserve existing spans, positions, and widget identities.
        List<MobilePanelCell>? Pin(List<MobilePanelCell>? layout)
        {
            if (layout is null || layout.Any(cell => cell.Id == tile.Id)) return layout;
            return MobilePanelCell.Normalize(layout.Append(new MobilePanelCell(tile.Id)),
                settings.MobileShortcuts.Select(row => row.Id)).ToList();
        }
        if (!rebind)
        {
            settings.MobilePortrait = Pin(settings.MobilePortrait);
            settings.MobileLandscape = Pin(settings.MobileLandscape);
        }
        Save();
        if (mobileHost is { } host) PublishMobileShortcuts(host);
        return true;
    }

    Border PhonePick(GameConsoleWindow console, Item item, Action render, out Action refresh)
    {
        var card = Panel(Brush("#FF1F2B40"), 17);
        card.Margin = new Thickness(0, 7, 4, 7);
        var layer = new Grid();
        card.Child = layer;
        var art = new Border { CornerRadius = new CornerRadius(17) };
        art.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(Border.Background))
            { Source = console.HeroArtwork, Mode = System.Windows.Data.BindingMode.OneWay });
        layer.Children.Add(art);
        var shade = new LinearGradientBrush(Color.FromArgb(21, 8, 15, 24), Color.FromArgb(248, 8, 15, 24), 90);
        shade.GradientStops.Add(new GradientStop(Color.FromArgb(167, 8, 15, 24), .43));
        layer.Children.Add(new Border { Background = shade, CornerRadius = new CornerRadius(17) });

        var body = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(19, 28, 19, 18) };
        layer.Children.Add(body);
        string? imAction = MobileImLauncher.ActionOf(item);
        var badge = Label(imAction == null ? "ИЗ БИБЛИОТЕКИ" : "IMLAUNCHER", 11.5, Brush("#FFDDE8FF"), true);
        body.Children.Add(badge);
        if (imAction != null)
        {
            body.Children.Add(new Image { Width = 42, Height = 42, Margin = new Thickness(0,10,0,3),
                HorizontalAlignment = HorizontalAlignment.Left, Source = MobileImLauncher.Icon(item) });
            badge.Text = imAction switch
            {
                "join" => "IMLAUNCHER   /   ВХОД НА СЕРВЕР", "host" => "IMLAUNCHER   /   ЗАПУСК СЕРВЕРА",
                _ => "IMLAUNCHER   /   СБОРКА"
            };
        }
        var title = Label(MobileImLauncher.Title(item), 26, Brushes.White, true);
        title.Margin = new Thickness(0, 4, 0, 5);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.ToolTip = item.Name;
        body.Children.Add(title);
        var detail = Label("", 12, Brush("#FFDFE5F0"));
        detail.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(detail);
        var caption = Label("", 14, bold: true);
        caption.SetResourceReference(TextBlock.ForegroundProperty, "ConsoleInk");
        var add = new Button
        {
            Name = "PinSelectedToPhone", Content = caption, HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(17, 8, 17, 8), Margin = new Thickness(0, 14, 0, 0)
        };
        add.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleButton");
        add.SetResourceReference(Control.BackgroundProperty, "ConsoleAccent");
        body.Children.Add(add);

        void Refresh()
        {
            var tile = ShortcutFor(item);
            bool full = tile is null && settings.MobileShortcuts.Count >= MobileHost.ShortcutLimit;
            bool rebind = tile is not null && item.ImLauncherPackId.HasValue && tile.App.ImLauncherPackId != item.ImLauncherPackId;
            bool pinned = tile is not null &&
                settings.MobilePortrait?.All(cell => cell.Id != tile.Id) != true &&
                settings.MobileLandscape?.All(cell => cell.Id != tile.Id) != true;
            add.IsEnabled = !full && (!pinned || rebind) && !Hidden(item);
            caption.Text = rebind ? "Обновить привязку" : pinned ? "На пульте  ✓" : "Добавить на пульт";
            detail.Text = rebind ? "Сборка изменилась. " + (console.Library.SelectedItem as GameConsoleEntry)?.Detail :
                full ? "Пульт заполнен. Уберите одну из плиток." : pinned
                ? "Есть в обеих раскладках телефона." : imAction switch
                {
                    "join" => "Запустит привязанную сборку и подключится к серверу.",
                    "host" => "Запустит локальный сервер на этом ПК.",
                    "launch" => "Запустит выбранную сборку через ImLauncher.",
                    _ => "В обе раскладки для телефонов с правом запуска."
                };
        }
        add.Click += (_, _) =>
        {
            if (add.IsEnabled && PinToPhone(item)) render();
            Refresh();
        };
        refresh = Refresh;
        Refresh();
        return card;
    }
}
