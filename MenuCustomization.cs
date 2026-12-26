using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    readonly DispatcherTimer widgetTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    MenuSection? ActiveSection => settings.Sections.FirstOrDefault(section => SectionPage(section) == page);
    static string SectionPage(MenuSection section) => "section:" + section.Id.ToString("N");

    IEnumerable<(string Id, string Title, MenuSection? Section)> MenuTabs()
    {
        yield return (FavoritesPage, Ui(FavoritesPage, "Favorites"), null);
        foreach (var section in settings.Sections) yield return (SectionPage(section), section.Title, section);
        yield return ("Steam", Ui("Steam", "Game Library"), null);
        yield return (LocalChatPage, TransportWindow.Available ? Ui("Прямая связь", "Direct link") : Ui("Чаты", "Chats"), null);
        if (TransportWindow.Available) yield return (GroupNetworkPage, Ui("Сеть Orbit", "Orbit Network"), null);
    }

    (Window Dialog, StackPanel Body) CreateEditor(string title, double width = 490)
    {
        var shown = app.Windows.OfType<Window>().Where(window => window.IsVisible).ToArray();
        var owner = shown.FirstOrDefault(window => window.IsActive) ??
            (launcher.IsVisible ? launcher : dock.IsVisible ? dock : shown.FirstOrDefault());
        var dialog = new Window
        {
            Owner = owner,
            Title = title, Width = width, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, Background = Chrome(ThemeTone.Window, "#161C30"), Foreground = Text, FontFamily = launcher.FontFamily
        };
        var body = new StackPanel { Margin = new Thickness(22, 18, 22, 20) };
        var heading = Label(title, 23, bold: true);
        heading.Margin = new Thickness(0, 0, 0, 16);
        body.Children.Add(heading);
        dialog.Content = body;
        if (settings.UseWindowsAccent) dialog.SourceInitialized += (_, _) => Native.SetDarkTitle(dialog, !OrbitPalette.IsLight);
        return (dialog, body);
    }

    bool ShowEditor(Window dialog, FrameworkElement field)
    {
        bool wasModal = modal;
        modal = true;
        dialog.Loaded += (_, _) =>
        {
            field.Focus();
            if (field is TextBox text) text.SelectAll();
        };
        try { return dialog.ShowDialog() == true; }
        finally
        {
            modal = wasModal;
            if (dialog.Owner is { IsVisible: true } owner && owner != dock) owner.Activate();
            else if (launcher.IsVisible) launcher.Activate();
        }
    }

    string? EditText(string title, string hint, string initial, int maxLength, bool multiline = false)
    {
        var (dialog, body) = CreateEditor(title);
        var fieldSurface = Input(out var field, hint, Accent, initial, multiline: multiline);
        field.MaxLength = maxLength;
        body.Children.Add(fieldSurface);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 13, 0, 0) };
        var cancel = Button(Label("Отмена", 13, Muted), () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        var accept = Button(Label("Сохранить", 13, Dark, true), () => dialog.DialogResult = true, Accent);
        accept.IsDefault = !multiline;
        accept.IsEnabled = !string.IsNullOrWhiteSpace(initial);
        field.TextChanged += (_, _) => accept.IsEnabled = !string.IsNullOrWhiteSpace(field.Text);
        actions.Children.Add(cancel);
        actions.Children.Add(accept);
        body.Children.Add(actions);
        return ShowEditor(dialog, field) ? field.Text.Trim() : null;
    }

    void NewSection()
    {
        string? title = EditText("Новый раздел", "Название раздела", "", 36);
        if (title is null || !SectionTitleAvailable(title)) return;
        var section = new MenuSection { Title = title };
        settings.Sections.Add(section);
        Save();
        Open(SectionPage(section));
    }

    bool SectionTitleAvailable(string title, MenuSection? current = null)
    {
        if (MenuTabs().Any(tab => (current is null || tab.Section != current) &&
            string.Equals(tab.Title, title, StringComparison.CurrentCultureIgnoreCase)))
        {
            Report("Раздел с таким названием уже есть.");
            return false;
        }
        return true;
    }

    ContextMenu SectionMenu(MenuSection section)
    {
        var menu = new ContextMenu();
        AddMenu(menu, "Переименовать", () =>
        {
            string? title = EditText("Переименовать раздел", "Название раздела", section.Title, 36);
            if (title is null || !SectionTitleAvailable(title, section)) return;
            section.Title = title;
            Save();
            BuildLauncher();
        });

        void Move(int offset)
        {
            int index = settings.Sections.IndexOf(section);
            int next = index + offset;
            if (index < 0 || next < 0 || next >= settings.Sections.Count) return;
            settings.Sections.RemoveAt(index);
            settings.Sections.Insert(next, section);
            Save();
            BuildLauncher();
        }

        int position = settings.Sections.IndexOf(section);
        if (position > 0) AddMenu(menu, "Переместить влево", () => Move(-1));
        if (position + 1 < settings.Sections.Count) AddMenu(menu, "Переместить вправо", () => Move(1));
        AddMenu(menu, "Удалить раздел…", () =>
        {
            modal = true;
            try
            {
                if (MessageBox.Show(launcher, $"Удалить раздел «{section.Title}» и его виджеты?",
                    "Удаление раздела", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
                settings.Sections.Remove(section);
                Save();
                if (page == SectionPage(section)) Open(); else BuildLauncher();
            }
            finally { modal = false; }
        });
        return menu;
    }

    void AddToSection(MenuSection section, Item item, Item? before = null)
    {
        if (Hidden(item) || before is not null && SameTarget(item, before)) return;
        int previous = section.Items.FindIndex(existing => SameTarget(existing, item));
        int destination = before is null ? -1 : section.Items.FindIndex(existing => SameTarget(existing, before));
        if (previous >= 0)
        {
            if (destination < 0) return;
            (section.Items[previous], section.Items[destination]) = (section.Items[destination], section.Items[previous]);
        }
        else section.Items.Add(item);
        Save();
        RenderResults();
        if (previous < 0) Report($"Добавлено в «{section.Title}».");
    }

    Button SectionActions(MenuSection? section)
    {
        Button? button = null;
        button = Button(Label(Ui("＋ Добавить", "＋ Add"), 13, Accent, true), () =>
        {
            var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
            AddMenu(menu, "Файл, папку или ссылку…", () => PickTarget(item =>
            {
                if (section is null) PlaceFavorite(item);
                else AddToSection(section, item);
            }));
            AddMenu(menu, "Библиотека виджетов…", () => OpenWidgetLibrary(section?.Widgets ?? settings.FavoriteWidgets));
            AddMenu(menu, "Новый раздел…", NewSection);
            menu.IsOpen = true;
        }, Chrome(ThemeTone.Control, "#39495880"));
        System.Windows.Automation.AutomationProperties.SetName(button, "Добавить в меню");
        return button;
    }

    static string WidgetTitle(MenuWidgetKind kind) => kind switch
    {
        MenuWidgetKind.Clock => "Часы и дата",
        MenuWidgetKind.Note => "Заметка",
        MenuWidgetKind.System => "Система",
        MenuWidgetKind.Storage => "Место на диске",
        MenuWidgetKind.Network => "Сеть",
        MenuWidgetKind.Steam => "Steam",
        MenuWidgetKind.Picture => "Картинка",
        MenuWidgetKind.Music => "Музыка",
        MenuWidgetKind.YandexMusic => "Яндекс Музыка",
        MenuWidgetKind.AuraMusic => "Aura · Музыка",
        MenuWidgetKind.LocalChat => "Локальные чаты",
        MenuWidgetKind.LocalCall => "Текущий звонок",
        MenuWidgetKind.Custom => "Пользовательский виджет",
        MenuWidgetKind.ImLauncher => "ImLauncher",
        MenuWidgetKind.GitHub => "GitHub",
        MenuWidgetKind.Html => "HTML-виджет",
        _ => "Виджет"
    };

    static string WidgetGlyph(MenuWidgetKind kind) => kind switch
    {
        MenuWidgetKind.Clock => "\uE823",
        MenuWidgetKind.Note => "\uE70B",
        MenuWidgetKind.System => "\uE7F4",
        MenuWidgetKind.Storage => "\uEDA2",
        MenuWidgetKind.Network => "\uE774",
        MenuWidgetKind.Picture => "\uEB9F",
        MenuWidgetKind.Music or MenuWidgetKind.YandexMusic or MenuWidgetKind.AuraMusic => "\uE8D6",
        MenuWidgetKind.Custom => "\uE943",
        MenuWidgetKind.ImLauncher => "\uE7FC",
        MenuWidgetKind.LocalChat => "\uE8BD",
        MenuWidgetKind.LocalCall => "\uE717",
        MenuWidgetKind.GitHub => "\uE943",
        MenuWidgetKind.Html => "\uE943",
        _ => "\uE7FC"
    };

    MenuWidget? CreateWidget(MenuWidgetKind kind)
    {
        var widget = new MenuWidget { Kind = kind };
        if (IsMusicWidget(kind) || kind == MenuWidgetKind.ImLauncher) widget.Columns = 2;
        if (kind is MenuWidgetKind.YandexMusic or MenuWidgetKind.AuraMusic)
        {
            widget.Rows = 2;
            widget.MusicLayout = MusicLayout.Queue;
        }
        if (WidgetMetrics.IsMonitor(widget))
        {
            widget.View = VisibleMonitorView(WidgetView.Chart);
            if (EditMonitor(widget) is not { } configured) return null;
            widget = configured;
        }
        else if (kind == MenuWidgetKind.GitHub)
        {
            widget.Columns = 2;
            if (!EditGitHubWidget(widget)) return null;
        }
        else if (kind == MenuWidgetKind.Html)
        {
            if (ImportHtmlWidget() is not { } id) return null;
            widget.Content = id;
            widget.Columns = widget.Rows = 2;
        }
        else if (kind == MenuWidgetKind.Picture)
        {
            if (PickWidgetImage() is not { } path) return null;
            widget.Content = path;
            widget.Columns = 2;
        }
        else if (kind == MenuWidgetKind.Note)
        {
            string? text = EditText("Новая заметка", "Текст заметки", "", 3000, multiline: true);
            if (text is null) return null;
            widget.Content = text;
        }
        return widget;
    }

    void AddWidgets(StackPanel target, List<MenuWidget> widgets)
    {
        if (widgets.Count == 0) return;
        var grid = new UniformGrid { Columns = Math.Clamp((int)((launcher.Width - 48) / 235), 1, 6),
            Margin = new Thickness(0, 0, 1, 16) };
        foreach (var widget in widgets) grid.Children.Add(BuildWidget(widgets, widget));
        target.Children.Add(grid);
    }

    Border BuildWidget(List<MenuWidget> widgets, MenuWidget widget, DesktopMenuWidget? desktopEntry = null)
    {
        var card = Panel(Chrome(ThemeTone.Surface, "#D626304D"), 17, new Thickness(14), Chrome(ThemeTone.Edge, "#5A8396BC"));
        card.Margin = new Thickness(0, 0, 8, 8);
        card.MinHeight = 105;
        var body = new DockPanel();
        card.Child = body;
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);
        bool inIsland = ReferenceEquals(widgets, settings.IslandWidgets);
        var menu = new ContextMenu();
        void EditNote()
        {
            string? updated = EditText("Изменить заметку", "Текст заметки", widget.Content, 3000, multiline: true);
            if (updated is null) return;
            widget.Content = updated;
            RefreshWidget();
        }
        if (widget.Kind == MenuWidgetKind.Note) AddMenu(menu, "Изменить заметку…", EditNote);
        if (WidgetMetrics.IsMonitor(widget))
            AddMenu(menu, "Настроить виджет…", () =>
            {
                if (EditMonitor(widget) is not { } configured) return;
                if (desktopEntry is not null) desktopEntry.Widget = configured;
                else
                {
                    int index = widgets.IndexOf(widget);
                    if (index < 0) return;
                    widgets[index] = configured;
                }
                SampleWidgets();
                RefreshWidget();
            });
        void RefreshWidget()
        {
            Save();
            if (inIsland) island?.RebuildTabs();
            else if (desktopEntry is null) RenderResults();
            else desktop.Refresh();
        }
        if (widget.Kind == MenuWidgetKind.ImLauncher)
            AddMenu(menu, "Выбрать сборку или сервер…", () => { if (EditImLauncherWidget(widget)) RefreshWidget(); });
        if (widget.Kind == MenuWidgetKind.LocalChat)
        {
            AddChatWidgetActions(menu, widget);
            AddMenu(menu, "Настроить чат…", () => ChooseChatContact(widget, RefreshWidget));
        }
        if (widget.Kind == MenuWidgetKind.GitHub)
            AddMenu(menu, "Настроить GitHub…", () => { if (EditGitHubWidget(widget)) RefreshWidget(); });
        if (widget.Kind == MenuWidgetKind.Html)
        {
            AddMenu(menu, "Название…", () =>
            {
                if (EditText("Название HTML-виджета", "Название", DisplayWidgetTitle(widget), 60) is not { } title)
                    return;
                widget.Title = title;
                RefreshWidget();
            });
            AddMenu(menu, "Заменить HTML…", () =>
            {
                if (ImportHtmlWidget() is not { } id) return;
                widget.Content = id;
                RefreshWidget();
            });
        }
        if (widget.Kind == MenuWidgetKind.Steam)
        {
            AddMenu(menu, "Библиотека Steam в Orbit", () => Open("Steam"));
            AddMenu(menu, "Обновить список игр", async () => await LoadSteam());
        }
        if (IsMusicWidget(widget.Kind) || widget.Kind == MenuWidgetKind.Steam)
            AddMenu(menu, "Настроить виджет…", () =>
            {
                if (EditConnectedWidget(widget)) RefreshWidget();
            });
        if (widget.Kind == MenuWidgetKind.Picture)
        {
            AddMenu(menu, "Открыть изображение", () => OpenWidgetPicture(widget));
            AddMenu(menu, "Выбрать картинку…", () =>
            {
                if (PickWidgetImage() is not { } path) return;
                widget.Content = path;
                widget.PictureX = widget.PictureY = .5;
                widget.PictureZoom = 1;
                RefreshWidget();
            });
            AddMenu(menu, "Кадрировать…", () =>
            {
                if (EditPictureFrame(widget, card.ActualWidth, card.ActualHeight)) RefreshWidget();
            });
            AddMenu(menu, PictureCaptionVisible(widget) ? "Скрыть подпись" : "Показать подпись", () =>
            {
                widget.PictureCaption = !PictureCaptionVisible(widget);
                RefreshWidget();
            });
        }
        if (inIsland) AddMenu(menu, "Копировать на рабочий стол", () => PinDesktopWidget(widget));
        else if (desktopEntry is null)
        {
            var sizes = new MenuItem { Header = "Размер в ячейках" };
            foreach (var (columns, rows) in new[] { (1, 1), (2, 1), (1, 2), (2, 2), (3, 2), (3, 3) })
            {
                var size = new MenuItem { Header = $"{columns} × {rows}", IsCheckable = true,
                    IsChecked = widget.Columns == columns && widget.Rows == rows };
                size.Click += (_, _) =>
                {
                    widget.Columns = columns;
                    widget.Rows = rows;
                    RefreshWidget();
                };
                sizes.Items.Add(size);
            }
            menu.Items.Add(sizes);
            AddMenu(menu, widget.InAppGrid ? "Вернуть на полку" : "Переместить к приложениям", () =>
            {
                widget.InAppGrid = !widget.InAppGrid;
                RefreshWidget();
            });
            AddMenu(menu, "Копировать на рабочий стол", () => PinDesktopWidget(widget));
            AddMenu(menu, "Копировать в облачко", () => AddIslandWidget(widget.Copy()));
        }
        AddMenu(menu, "Убрать виджет", () =>
        {
            if (inIsland) RemoveIslandWidget(widget);
            else if (desktopEntry is null)
            {
                widgets.Remove(widget);
                var section = settings.Sections.FirstOrDefault(entry => ReferenceEquals(entry.Widgets, widgets));
                TilePositions(section).Remove(WidgetTile(widget));
            }
            else settings.DesktopMenuWidgets.Remove(desktopEntry);
            SampleWidgets();
            RefreshWidget();
        });
        var options = Button(Glyph("\uE712", 13, Muted), () => { menu.IsOpen = true; }, padding: new Thickness(6, 3, 6, 3));
        menu.PlacementTarget = options;
        menu.Placement = PlacementMode.Bottom;
        card.ContextMenu = menu;
        options.ToolTip = "Действия с виджетом";
        System.Windows.Automation.AutomationProperties.SetName(options, "Действия: " + WidgetTitle(widget.Kind));
        if (widget.Kind == MenuWidgetKind.Picture)
            return BuildPictureCard(card, widget, options, widgets, desktopEntry is not null || inIsland);
        DockPanel.SetDock(options, Dock.Right);
        header.Children.Add(options);
        var icon = Glyph(WidgetGlyph(widget.Kind), 14, Accent);
        icon.Margin = new Thickness(0, 0, 8, 0);
        header.Children.Add(icon);
        var title = Label(DisplayWidgetTitle(widget), 13, Text, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        header.Children.Add(title);
        if (desktopEntry is null && !inIsland)
        {
            header.Background = Brushes.Transparent;
            header.Cursor = System.Windows.Input.Cursors.SizeAll;
            header.ToolTip = "Перетащите заголовок на нужное место";
            EnableWidgetDrag(header, options, widgets, widget);
        }



        if (widget.Kind == MenuWidgetKind.LocalChat)
        {
            body.Children.Add(ChatWidget(widget, RefreshWidget));
            return card;
        }
        if (widget.Kind == MenuWidgetKind.LocalCall)
        {
            body.Children.Add(CallControls());
            return card;
        }
        if (widget.Kind == MenuWidgetKind.ImLauncher)
        {
            body.Children.Add(ImLauncherBody(widget, RefreshWidget));
            return card;
        }
        if (IsMusicWidget(widget.Kind) || widget.Kind is MenuWidgetKind.Custom or MenuWidgetKind.GitHub or MenuWidgetKind.Html)
        {
            body.Children.Add(widget.Kind switch
            {
                MenuWidgetKind.Music or MenuWidgetKind.YandexMusic or MenuWidgetKind.AuraMusic => MusicBody(widget),
                MenuWidgetKind.Custom => CustomWidgetBody(widget),
                MenuWidgetKind.Html => new HtmlWidgetView(widget.Content),
                _ => GitHubWidgetBody(widget)
            });
            return card;
        }
        if (widget.Kind == MenuWidgetKind.Steam)
        {
            body.Children.Add(SteamWidgetBody(widget));
            return card;
        }

        if (widget.Kind == MenuWidgetKind.Note)
        {
            var note = Label(widget.Content, 14);
            note.TextWrapping = TextWrapping.Wrap;
            note.TextTrimming = TextTrimming.CharacterEllipsis;
            note.MaxHeight = 102;
            note.VerticalAlignment = VerticalAlignment.Top;
            var edit = Button(note, EditNote, padding: new Thickness(0));
            edit.ToolTip = "Нажмите, чтобы изменить заметку";
            edit.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            edit.VerticalContentAlignment = VerticalAlignment.Top;
            body.Children.Add(edit);
            return card;
        }

        if (WidgetMetrics.IsMonitor(widget))
        {
            var state = MonitorFor(widget);
            card.Loaded += (_, _) => monitorViews[card] = widget;
            card.Unloaded += (_, _) => monitorViews.Remove(card);
            double plotHeight = desktopEntry is null ? 50 + (Math.Clamp(widget.Rows, 1, 3) - 1) * 145
                : Math.Clamp(desktopEntry.Height - 138, 35, 645);
            body.Children.Add(MonitoringBody(widget, state, out var refresh, plotHeight));
            refresh();
            WatchWidgetActivity(card, refresh);
            return card;
        }

        var values = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        body.Children.Add(WidgetCalendar.Attach(values, Accent));
        var primary = Label("", widget.Kind == MenuWidgetKind.Clock ? 31 : 21, bold: true);
        primary.TextTrimming = TextTrimming.CharacterEllipsis;
        var secondary = Label("", 12, Muted);
        secondary.TextWrapping = TextWrapping.Wrap;
        values.Children.Add(primary);
        values.Children.Add(secondary);
        Action update = () =>
        {
            var now = DateTime.Now;
            primary.Text = now.ToString("HH:mm");
            secondary.Text = now.ToString("dddd, d MMMM", CultureInfo.GetCultureInfo("ru-RU"));
        };
        update();
        WatchWidgetActivity(card, update);
        return card;
    }



    FrameworkElement MenuSizeSlider(bool horizontal)
    {
        var area = SystemParameters.WorkArea;
        double availableHeight = dock.Top > area.Top ? dock.Top - area.Top : area.Height - 90;
        double areaSize = horizontal ? area.Width : Math.Max(1, availableHeight);
        int? chosen = horizontal ? settings.MenuWidthPercent : settings.MenuHeightPercent;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var slider = new Slider
        {
            Width = 139, Minimum = 30, Maximum = 99, TickFrequency = 1, SmallChange = 1, LargeChange = 10,
            IsSnapToTickEnabled = true, IsMoveToPointEnabled = true, VerticalAlignment = VerticalAlignment.Center,
            Value = Math.Clamp(chosen ?? (int)Math.Round(100 * (horizontal ? launcher.Width : launcher.Height) / areaSize), 30, 99)
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, horizontal ? "Ширина окна" : "Высота окна");
        var value = Label(chosen is null ? "Авто" : $"{chosen}%", 12, Accent, true);
        value.Width = 46;
        value.TextAlignment = TextAlignment.Right;
        bool dirty = false;
        void Apply()
        {
            if (!dirty) return;
            dirty = false;
            if (horizontal) settings.MenuWidthPercent = (int)slider.Value;
            else settings.MenuHeightPercent = (int)slider.Value;
            Save();
            if (preview) UpdateMenuSize(area, availableHeight);
            else LayoutWindows();
        }
        slider.ValueChanged += (_, _) =>
        {
            dirty = true;
            value.Text = $"{slider.Value:0}%";
            if (Mouse.LeftButton != MouseButtonState.Pressed) Apply();
        };
        slider.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) =>
            slider.Dispatcher.BeginInvoke(Apply, DispatcherPriority.Background)), true);
        slider.LostMouseCapture += (_, _) =>
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed) Apply();
        };
        row.Children.Add(slider);
        row.Children.Add(value);
        return row;
    }
}
