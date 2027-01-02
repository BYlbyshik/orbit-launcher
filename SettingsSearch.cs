using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    sealed record SettingResult(SettingsGroup Group, string Title, string Keywords = "",
        AppearancePage Appearance = AppearancePage.Theme, PhonePage Phone = PhonePage.Connection);

    // Keep this index independent of the controls. Opening every settings page to collect
    // labels would also create monitors, replace the active updater and enumerate adapters.
    IEnumerable<SettingResult> SettingsIndex()
    {
        yield return new(SettingsGroup.Window, "Ширина окна", "размер масштаб");
        yield return new(SettingsGroup.Window, "Высота окна", "размер масштаб");
        yield return new(SettingsGroup.Window, "Размер окна автоматически", "сбросить");
        if (!desktopPreview) yield return new(SettingsGroup.Window, WinOnlyTitle, "пуск клавиша windows вин тест эксперимент док мышь");
        if (!desktopPreview && !WinOnlyActive) yield return new(SettingsGroup.Window, "Открывать по Win", "пуск клавиша windows");
        if (ShowLauncherShortcut)
            yield return new(SettingsGroup.Window, "Горячая клавиша", "бинд сочетание вызов hotkey");
        if (desktopPreview) yield return new(SettingsGroup.Window, "Начинать с игр", "запуск");
        if (!desktopPreview) yield return new(SettingsGroup.Dock, "Компактная панель Windows", "режим трей задач");
        yield return new(SettingsGroup.Dock, "Размер дока", "масштаб значки");
        yield return new(SettingsGroup.Dock, "Запущенные приложения", "окна");
        yield return new(SettingsGroup.Dock, "Миниатюры окон", "превью");
        yield return new(SettingsGroup.Dock, "Эффекты дока", "анимация иконки");
        yield return new(SettingsGroup.Dock, "Сворачивание в док", "анимация");
        yield return new(SettingsGroup.Dock, "Скрывать док", "автоскрытие");
        yield return new(SettingsGroup.Dock, "Скрывать системный трей", "автоскрытие");
        yield return new(SettingsGroup.Dock, "Док поверх окон", "полноэкранный");
        yield return new(SettingsGroup.Island, IslandName, "остров включить таймер заметки");
        yield return new(SettingsGroup.Island, "Поведение", "остров плеер музыка размер источник виджеты");
        yield return new(SettingsGroup.Appearance, "Общая тема", "цвета палитра windows тёмная светлая стекло " +
            string.Join(" ", desktopPalettes.Select(p => p.Name)));
        yield return new(SettingsGroup.Appearance, "Где использовать тему", "телефон игры игровой режим синхронизация");
        yield return new(SettingsGroup.Appearance, "Анимации", "эффекты движение переходы");
        foreach (var name in new[] { "Цвет фона", "Цвет кнопок", "Свой цвет акцента", "Прозрачность кнопок",
                     "Прозрачность дока", "Прозрачность окна", "Фон меню" })
            yield return new(SettingsGroup.Appearance, name, name == "Фон меню" ? "обои фото стекло атлас" : "", AppearancePage.Colors);
        yield return new(SettingsGroup.Appearance, "Карточки игр", "обложка значок steam", AppearancePage.Tiles);
        yield return new(SettingsGroup.Appearance, "Форма карточек игр", "квадратные широкие steam", AppearancePage.Tiles);
        yield return new(SettingsGroup.Appearance, "Форма карточек приложений", "квадратные широкие", AppearancePage.Tiles);
        yield return new(SettingsGroup.Apps, "Библиотека Steam", "стим игры");
        yield return new(SettingsGroup.Apps, "Приложения и игры", "пересканировать обновить каталог");
        yield return new(SettingsGroup.Apps, "ImLauncher", "майнкрафт minecraft сборки серверы");
        yield return new(SettingsGroup.Apps, "Скрытые приложения", "вернуть игры");
        yield return new(SettingsGroup.Desktop, "Часы на рабочем столе", "включить");
        yield return new(SettingsGroup.Desktop, "Настольные часы", "дата расположение размер");
        yield return new(SettingsGroup.Desktop, "Библиотека виджетов", "добавить плеер музыка фото html");
        yield return new(SettingsGroup.Desktop, "Обои Windows", "фон");
        yield return new(SettingsGroup.Desktop, "Закрепить на рабочем столе", "ссылка папка файл");
        yield return new(SettingsGroup.Mobile, "Подключение в LAN или VPN", "привязать qr код сканировать android mobile");
        yield return new(SettingsGroup.Mobile, "Привязанные устройства", "разрешения доступ права отвязать");
        yield return new(SettingsGroup.Mobile, "Панель запуска", "раскладка плитки виджеты предпросмотр", Phone: PhonePage.Panel);
        yield return new(SettingsGroup.Mobile, "Оформление телефона", "обои цвет тема прозрачность размер масштаб", Phone: PhonePage.Style);
        yield return new(SettingsGroup.Updates, "Версия Orbit", "github релизы проверить автообновления установка");
        if (!desktopPreview) yield return new(SettingsGroup.System, "Диагностика", "собрать логи журнал событий zip log logs подключение ошибки связь");
        if (!desktopPreview) yield return new(SettingsGroup.System, "Запуск вместе с Windows", "автозапуск вход");
        if (OrbitComponents.Desktop) yield return new(SettingsGroup.System, "Постоянный мониторинг", "нагрузка история графики показатели");
        if (OrbitComponents.Transport)
        {
            yield return new(SettingsGroup.System, "Горячая клавиша чатов", "бинд сочетание hotkey");
            yield return new(SettingsGroup.System, "Входящие звонки", "уведомления чат");
            yield return new(SettingsGroup.System, "Звонки поверх полноэкранных окон", "уведомления чат игры");
        }
        if (!desktopPreview) yield return new(SettingsGroup.System, "Удалить Orbit", "деинсталлятор удалить удаление");
    }

    static void RevealSetting(FrameworkElement page, string title)
    {
        if (!page.IsVisible) return;
        static TextBlock? Heading(DependencyObject node, string title)
        {
            if (node is TextBlock block && block.Text == title) return block;
            foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
                if (Heading(child, title) is { } match) return match;
            return null;
        }
        var target = Heading(page, title);
        if (target is null) return;
        // Focus the label, never a destructive button or a hotkey recorder.
        var original = target.Foreground;
        target.Focusable = true;
        target.Foreground = OrbitPalette.Accent;
        target.LostKeyboardFocus += (_, _) =>
        {
            target.Focusable = false;
            target.Foreground = original;
        };
        target.Focus();
        var card = target.Parent as FrameworkElement;
        while (card is not null && card is not Border) card = card.Parent as FrameworkElement;
        (card ?? target).BringIntoView();
    }

    FrameworkElement SettingsSearch(FrameworkElement layout, Grid stage, ScrollViewer pageScroll,
        (SettingsGroup Group, string Title, string Icon, string Detail)[] sections,
        Action<SettingResult> navigate, out Action clearFilter)
    {
        var mark = Glyph("\uE721", 15, Accent);
        mark.Margin = new Thickness(0, 0, 8, 0);
        var clear = Button(Glyph("\uE711", 11, Muted), null, padding: new Thickness(6));
        clear.Visibility = Visibility.Collapsed;
        Describe(clear, "Очистить поиск");
        var field = Input(out var box, "Найти настройку", Accent, "", mark, clear);
        field.Height = 40;
        field.ToolTip = "Поиск по настройкам · Ctrl+F";
        box.MaxLength = 100;
        clearFilter = box.Clear;
        clear.Click += (_, _) => { box.Clear(); box.Focus(); };
        var rows = new StackPanel();
        var results = new ScrollViewer { Content = rows, Visibility = Visibility.Collapsed,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        results.Resources[typeof(ScrollBar)] = ScrollbarStyle;
        stage.Children.Add(results);
        static string Fold(string value) => value.ToLowerInvariant().Replace('ё', 'е');
        var names = sections.ToDictionary(section => section.Group);
        var index = SettingsIndex().Where(item => names.ContainsKey(item.Group) &&
            (!OrbitComponents.TransportOnly || item.Group != SettingsGroup.Appearance || item.Appearance == AppearancePage.Theme))
            .Select(item => (Item: item, Name: Fold(item.Title),
            Words: Fold(item.Title + " " + names[item.Group].Title + " " + item.Keywords))).ToArray();
        void OpenResult(SettingResult target)
        {
            box.Clear();
            navigate(target);
        }
        box.TextChanged += (_, _) =>
        {
            string query = Fold(box.Text.Trim());
            clear.Visibility = box.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            pageScroll.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            results.Visibility = query.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            rows.Children.Clear();
            if (query.Length == 0) return;
            string[] words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var hit in index.Where(hit => words.All(word => hit.Words.Contains(word)))
                         .OrderByDescending(hit => hit.Name.StartsWith(query, StringComparison.Ordinal))
                         .ThenByDescending(hit => hit.Name.Contains(query)))
            {
                var target = hit.Item;
                var section = names[target.Group];
                var line = new DockPanel();
                var icon = Glyph(section.Icon, 17, Accent);
                icon.Margin = new Thickness(1, 0, 13, 0);
                line.Children.Add(icon);
                var arrow = Glyph("\uE76C", 12, Muted);
                DockPanel.SetDock(arrow, Dock.Right);
                line.Children.Add(arrow);
                var labels = new StackPanel();
                var label = Label(target.Title, 13, Text, true);
                label.TextWrapping = TextWrapping.Wrap;
                labels.Children.Add(label);
                labels.Children.Add(Label(section.Title, 11.5, Muted));
                line.Children.Add(labels);
                var button = Button(line, () => OpenResult(target), Chrome(ThemeTone.Surface, "#A72C3B55"), new Thickness(13, 9, 13, 9));
                button.Tag = target;
                button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                button.Margin = new Thickness(0, 0, 5, 5);
                button.GotKeyboardFocus += (_, _) => button.BorderBrush = Accent;
                button.LostKeyboardFocus += (_, _) => button.BorderBrush = Brushes.Transparent;
                AutomationProperties.SetName(button, section.Title + " · " + target.Title);
                rows.Children.Add(button);
            }
            results.ScrollToTop();
            if (rows.Children.Count == 0)
                rows.Children.Add(Label("Ничего не найдено. Попробуйте другое слово.", 13, Muted));
        };
        layout.KeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                box.Focus();
                box.SelectAll();
                e.Handled = true;
            }
        };
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Down) || rows.Children.Count == 0 ||
                rows.Children[0] is not Button { Tag: SettingResult first } button) return;
            if (e.Key == Key.Enter) OpenResult(first);
            else button.Focus();
            e.Handled = true;
        };
        results.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Up or Key.Down) || e.OriginalSource is not Button button) return;
            int position = rows.Children.IndexOf(button) + (e.Key == Key.Up ? -1 : 1);
            if (position < 0) box.Focus();
            else if (position < rows.Children.Count) rows.Children[position].Focus();
            e.Handled = true;
        };
        return field;
    }
}
