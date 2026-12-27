using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    static readonly (MenuWidgetKind Kind, string Description)[] WidgetCatalog =
    {
        (MenuWidgetKind.Music, "Плеер, обложка, управление и визуализация Aura"),
        (MenuWidgetKind.YandexMusic, "Обложка, управление и история Яндекс Музыки"),
        (MenuWidgetKind.AuraMusic, "Обложка, очередь, любимые треки и эффекты Aura"),
        (MenuWidgetKind.LocalChat, "Статус контакта, быстрый чат или звонок группе"),
        (MenuWidgetKind.LocalCall, "Ответ, микрофон и завершение текущего звонка"),
        (MenuWidgetKind.ImLauncher, "Сборки Minecraft, вход на сервер и запуск своего сервера"),
        (MenuWidgetKind.GitHub, "Профили, репозитории, релизы, задачи и Actions"),
        (MenuWidgetKind.Html, "Локальная HTML-карточка с CSS и JavaScript"),
        (MenuWidgetKind.Clock, "Местное время и дата"),
        (MenuWidgetKind.Note, "Текст, который всегда под рукой"),
        (MenuWidgetKind.Picture, "Своя фотография с кадрированием"),
        (MenuWidgetKind.System, "Загрузка CPU, GPU и оперативной памяти"),
        (MenuWidgetKind.Storage, "Свободное место, чтение и запись"),
        (MenuWidgetKind.Network, "Скорость скачивания и отправки"),
        (MenuWidgetKind.Steam, "Быстрый запуск недавних игр")
    };

    Panel WidgetLibraryBody(Action<MenuWidgetKind> add, Action close, Action<CustomWidgetDefinition>? addCustom = null)
    {
        var root = new DockPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var dismiss = Button(Glyph("\uE711", 13, Muted), close, Chrome(ThemeTone.Control, "#303D5B"), new Thickness(10, 7, 10, 7));
        dismiss.IsCancel = true;
        System.Windows.Automation.AutomationProperties.SetName(dismiss, "Закрыть библиотеку виджетов");
        DockPanel.SetDock(dismiss, Dock.Right);
        header.Children.Add(dismiss);
        header.Children.Add(Label("Библиотека виджетов", 24, bold: true));

        var input = Input(out var search, "Найти виджет", Accent, "", Glyph("\uE721", 15, Accent));
        input.Height = 45;
        input.Margin = new Thickness(0, 0, 0, 14);
        DockPanel.SetDock(input, Dock.Top);
        root.Children.Add(input);

        var footer = new WrapPanel { Margin = new Thickness(0, 9, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var folder = Button(Label("Папка виджетов", 12, Text), ShowCustomWidgetFolder, Chrome(ThemeTone.Control, "#453D5370"));
        footer.Children.Add(folder);
        var reload = Button(Label("Обновить", 12, Muted), null);
        footer.Children.Add(reload);
        CustomWidgetDefinition[] custom = Array.Empty<CustomWidgetDefinition>();
        var rows = new UniformGrid { Columns = 2 };
        var empty = Label("Таких виджетов нет", 14, Muted);
        empty.Margin = new Thickness(4, 9, 0, 8);
        var contents = new StackPanel();
        contents.Children.Add(rows);
        contents.Children.Add(empty);
        var scroll = new ScrollViewer
        {
            Content = contents, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        scroll.Resources[typeof(ScrollBar)] = ScrollbarStyle;
        root.Children.Add(scroll);

        Button CreateCard(MenuWidgetKind kind, string name, string note, Action onClick)
        {
            var content = new DockPanel();
            var addGlyph = Glyph("\uE710", 13, Muted);
            addGlyph.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(addGlyph, Dock.Right);
            content.Children.Add(addGlyph);
            var icon = Panel(Chrome(ThemeTone.Inset, "#365F7E9F"), 11, new Thickness(9, 8, 9, 8));
            icon.Child = Glyph(WidgetGlyph(kind), 19, Accent);
            icon.VerticalAlignment = VerticalAlignment.Top;
            icon.Margin = new Thickness(0, 1, 10, 0);
            content.Children.Add(icon);
            var labels = new StackPanel();
            var title = Label(name, 15, Text, true);
            title.TextWrapping = TextWrapping.Wrap;
            labels.Children.Add(title);
            var details = Label(note, 12, Muted);
            details.Margin = new Thickness(0, 4, 0, 0);
            details.TextWrapping = TextWrapping.Wrap;
            labels.Children.Add(details);
            content.Children.Add(labels);
            var button = Button(content, onClick, Chrome(ThemeTone.Surface, "#662D3C58"), new Thickness(11));
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.VerticalContentAlignment = VerticalAlignment.Top;
            button.MinHeight = 75;
            button.Margin = new Thickness(0, 0, 7, 7);
            System.Windows.Automation.AutomationProperties.SetName(button, "Добавить " + name);
            return button;
        }

        void Refresh()
        {
            string query = search.Text.Trim();
            rows.Children.Clear();
            foreach (var (kind, description) in WidgetCatalog)
                if (OrbitComponents.Includes(kind) && (WidgetTitle(kind).Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    description.Contains(query, StringComparison.CurrentCultureIgnoreCase)))
                    rows.Children.Add(CreateCard(kind, WidgetTitle(kind), description, () => add(kind)));
            if (addCustom is not null)
                foreach (var item in custom)
                    if (item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                        item.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                        rows.Children.Add(CreateCard(MenuWidgetKind.Custom, item.Title, item.Description, () => addCustom(item)));
            empty.Visibility = rows.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        root.SizeChanged += (_, e) => rows.Columns = e.NewSize.Width < 440 ? 1 : 2;
        search.TextChanged += (_, _) => Refresh();
        search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter || rows.Children.Count != 1) return;
            e.Handled = true;
            ((Button)rows.Children[0]).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        };
        async Task ReadCustom()
        {
            if (addCustom is null || preview) return;
            reload.IsEnabled = false;
            custom = await Task.Run(CustomWidgets.List);
            reload.IsEnabled = true;
            Refresh();
        }
        reload.Click += async (_, _) => await ReadCustom();
        root.Loaded += async (_, _) => { search.Focus(); await ReadCustom(); };
        Refresh();
        return root;
    }

    void OpenWidgetLibrary(List<MenuWidget>? widgets, Action<MenuWidget>? place = null, Window? ownerWindow = null)
    {
        var owner = ownerWindow ?? (launcher.IsVisible ? launcher : dock);
        var width = Math.Clamp(owner.ActualWidth - 30, 360, 670);
        var dialog = new Window
        {
            Title = "Библиотека виджетов", Owner = owner, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Width = width, Height = Math.Min(505, Math.Max(270, SystemParameters.WorkArea.Height - 55)),
            Background = Chrome(ThemeTone.Window, "#172137"), Foreground = Text, FontFamily = launcher.FontFamily
        };
        MenuWidgetKind? selected = null;
        CustomWidgetDefinition? custom = null;
        var library = WidgetLibraryBody(kind => { selected = kind; dialog.DialogResult = true; },
            () => dialog.DialogResult = false, entry => { custom = entry; dialog.DialogResult = true; });
        var frame = Panel(Chrome(ThemeTone.Window, "#172137"), 0, new Thickness(18), Chrome(ThemeTone.Edge, "#617391BC"));
        frame.Child = library;
        dialog.Content = frame;
        if (!ShowEditor(dialog, library)) return;
        MenuWidget? widget = selected is { } choice ? CreateWidget(choice) : custom is not null
            ? new MenuWidget { Kind = MenuWidgetKind.Custom, Source = custom.Id, Title = custom.Title,
                Columns = custom.Columns, Rows = custom.Rows }
            : null;
        if (widget is null) return;
        if (place is not null) place(widget);
        else if (widgets is null) PinDesktopWidget(widget);
        else
        {
            AppendWorkspaceWidget(widgets, widget);
            Save();
            RenderResults();
        }
    }
}
