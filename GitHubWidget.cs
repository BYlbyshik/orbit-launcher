using System;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    static readonly (GitHubView, string)[] GitHubViews =
    {
        (GitHubView.Profile, "Профиль"), (GitHubView.Repository, "Репозиторий"), (GitHubView.Releases, "Релизы"),
        (GitHubView.Issues, "Задачи"), (GitHubView.PullRequests, "Pull requests"), (GitHubView.Actions, "GitHub Actions")
    };

    bool EditGitHubWidget(MenuWidget widget)
    {
        var (dialog, body) = CreateEditor("Виджет GitHub");
        var count = new MonitorPicker<int>(new[] { (3, "До 3 записей"), (5, "До 5 записей"), (8, "До 8 записей") },
            Math.Clamp(widget.GitHubRowLimit, 3, 8));
        var view = new MonitorPicker<GitHubView>(GitHubViews, widget.GitHubView);
        var access = new MonitorPicker<bool>(new[] { (false, "Публичные данные"), (true, "Мой аккаунт GitHub") }, widget.GitHubSignedIn);
        body.Children.Add(view.Control);
        access.Control.Margin = new Thickness(0, 8, 0, 8);
        body.Children.Add(access.Control);
        body.Children.Add(Input(out var target, "Имя или ссылка с github.com", Accent, widget.Content));
        count.Control.Margin = new Thickness(0, 8, 0, 0);
        body.Children.Add(count.Control);
        target.MaxLength = 180;
        var hint = Label("", 12, Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(hint);
        var loginState = Label("", 12, Muted);
        loginState.TextWrapping = TextWrapping.Wrap;
        loginState.Margin = new Thickness(0, 7, 0, 0);
        body.Children.Add(loginState);
        var signIn = Button(Label("Подключить GitHub", 13, Text, true), null, Chrome(ThemeTone.Control, "#4D3D5378"));
        bool connecting = false;
        async Task CheckAccount()
        {
            if (!access.Value || connecting) return;
            var login = await GitHubWidgetData.SignedInUser();
            if (dialog.IsLoaded && !connecting)
                loginState.Text = login is null ? "Подключите аккаунт одним нажатием." : $"Подключён @{login}";
        }
        signIn.Click += async (_, _) =>
        {
            connecting = true;
            signIn.IsEnabled = false;
            loginState.Text = "Проверяем вход…";
            try
            {
                var login = await GitHubWidgetData.SignedInUser();
                if (login is null)
                {
                    if (GitHubWidgetData.FindCli() is null) loginState.Text = "Готовим подключение GitHub…";
                    string cli = await GitHubWidgetAuth.EnsureCli();
                    loginState.Text = "Подтвердите вход в браузере. Если GitHub просит код устройства, вставьте его из буфера.";
                    await GitHubWidgetAuth.SignIn(cli);
                    login = await GitHubWidgetData.SignedInUser();
                }
                GitHubWidgetData.ClearSignedInCache();
                loginState.Text = login is null ? "GitHub ещё не вернул данные аккаунта." : $"Подключён @{login}";
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidDataException or InvalidOperationException or
                UnauthorizedAccessException or HttpRequestException or OperationCanceledException)
            {
                loginState.Text = "Не удалось подключиться. Попробуйте ещё раз.";
            }
            finally
            {
                connecting = false;
                signIn.IsEnabled = true;
            }
        };
        signIn.Margin = new Thickness(0, 8, 0, 0);
        signIn.HorizontalAlignment = HorizontalAlignment.Left;
        body.Children.Add(signIn);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 13, 0, 0) };
        var cancel = Button(Label("Отмена", 13, Muted), () => dialog.DialogResult = false);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        var save = Button(Label("Сохранить", 13, Dark, true), () => dialog.DialogResult = true, Accent);
        save.IsDefault = true;
        actions.Children.Add(save);
        body.Children.Add(actions);
        void Refresh()
        {
            hint.Text = view.Value == GitHubView.Profile
                ? (access.Value ? "Имя пользователя или пустое поле для своего профиля." : "Имя пользователя, например octocat.")
                : "Владелец и репозиторий, например octocat/hello-world.";
            signIn.Visibility = loginState.Visibility = access.Value ? Visibility.Visible : Visibility.Collapsed;
            count.Control.Visibility = view.Value == GitHubView.Profile ? Visibility.Collapsed : Visibility.Visible;
            save.IsEnabled = GitHubWidgetData.Target(view.Value, target.Text, access.Value) is not null;
        }
        view.Changed += Refresh;
        access.Changed += async () => { Refresh(); await CheckAccount(); };
        dialog.Loaded += async (_, _) => await CheckAccount();
        target.TextChanged += (_, _) => Refresh();
        Refresh();
        if (!ShowEditor(dialog, target) || GitHubWidgetData.Target(view.Value, target.Text, access.Value) is not { } value) return false;
        widget.Content = value;
        widget.GitHubView = view.Value;
        widget.GitHubSignedIn = access.Value;
        widget.GitHubRowLimit = count.Value;
        if (widget.Title.StartsWith("GitHub · ", StringComparison.Ordinal)) widget.Title = "";
        return true;
    }

    FrameworkElement GitHubWidgetBody(MenuWidget widget)
    {
        bool profile = widget.GitHubView == GitHubView.Profile;
        var views = GitHubViews.Skip(1).Select(entry =>
            (entry.Item1, entry.Item1 == GitHubView.Repository ? "Обзор" :
                entry.Item1 == GitHubView.PullRequests ? "PR" :
                entry.Item1 == GitHubView.Actions ? "Actions" : entry.Item2)).ToArray();
        var active = profile ? GitHubView.Profile : views.Any(entry => entry.Item1 == widget.GitHubView)
            ? widget.GitHubView : GitHubView.Repository;
        var body = new DockPanel { ClipToBounds = true };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);

        GitHubCardData? shown = null;
        long requestId = 0;
        var refresh = Button(Glyph("\uE72C", 13, Muted), null, padding: new Thickness(6, 3, 6, 3));
        refresh.Width = 26;
        refresh.ToolTip = "Обновить данные GitHub";
        System.Windows.Automation.AutomationProperties.SetName(refresh, "Обновить данные GitHub");
        DockPanel.SetDock(refresh, Dock.Right);
        header.Children.Add(refresh);

        MonitorPicker<GitHubView>? compact = null;
        if (!profile)
        {
            compact = new MonitorPicker<GitHubView>(views, active);
            compact.Control.Height = 25;
            compact.Control.Margin = new Thickness(4, 0, 2, 0);
            DockPanel.SetDock(compact.Control, Dock.Right);
            header.Children.Add(compact.Control);
        }

        var title = Label(widget.Content.Length > 0 ? widget.Content : "GitHub", 14, Text, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var link = Button(title, () =>
        {
            if (shown?.Url is { Length: > 0 } address) Launch(new Item("GitHub", address));
        }, padding: new Thickness(0));
        link.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        link.ToolTip = "Открыть на GitHub";
        link.IsEnabled = false;
        header.Children.Add(link);

        var tabs = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(0, 1, 0, 4) };
        DockPanel.SetDock(tabs, Dock.Top);
        if (!profile) body.Children.Add(tabs);
        var detail = Label("Загружаем GitHub…", 11, Muted);
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        detail.Margin = new Thickness(0, 1, 0, 4);
        DockPanel.SetDock(detail, Dock.Top);
        body.Children.Add(detail);
        var rows = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
        };
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        body.Children.Add(scroll);

        void RefreshTabs()
        {
            tabs.Children.Clear();
            foreach (var (value, caption) in views)
            {
                bool selected = value == active;
                var tab = Button(Label(caption, 11, selected ? Dark : Text, true), () => SelectView(value),
                    selected ? Accent : Chrome(ThemeTone.Control, "#4D3D5378"), new Thickness(3, 3, 3, 3));
                tab.Margin = new Thickness(0, 0, 3, 0);
                tab.ToolTip = GitHubViews.First(entry => entry.Item1 == value).Item2;
                tabs.Children.Add(tab);
            }
        }

        void SetLayout(Size size)
        {
            if (compact is not null)
            {
                bool wide = size.Width >= 345 && size.Height >= 110;
                tabs.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
                compact.Control.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
            }
            string heading = shown is { Heading.Length: > 0 } data ? data.Heading : widget.Content;
            if (heading.Length == 0) heading = "GitHub";
            title.ToolTip = heading;
            int separator = heading.LastIndexOf('/');
            title.Text = !profile && size.Width < 280 && separator >= 0 ? heading[(separator + 1)..] : heading;
            detail.Visibility = size.Height >= 75 || shown?.Url.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void Render(GitHubCardData data)
        {
            shown = data;
            link.IsEnabled = data.Url.Length > 0;
            detail.Text = data.Detail;
            detail.ToolTip = data.Detail;
            rows.Children.Clear();
            foreach (var row in data.Rows.Where(row => !string.IsNullOrWhiteSpace(row.Title))
                .Take(Math.Clamp(widget.GitHubRowLimit, 3, 8)))
            {
                var label = Label(row.Title, 12, row.Url is null ? Text : Accent);
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.ToolTip = row.Title;
                label.Margin = new Thickness(0, 2, 0, 2);
                if (row.Url is not { } address)
                {
                    rows.Children.Add(label);
                    continue;
                }

                var open = Button(label, () => Launch(new Item(row.Title, address)), padding: new Thickness(3, 1, 3, 1));
                open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                open.MinHeight = 22;
                System.Windows.Automation.AutomationProperties.SetName(open, "Открыть " + row.Title);
                rows.Children.Add(open);
            }
            SetLayout(body.RenderSize);
        }

        async Task Load(bool manual = false)
        {
            if (preview || exiting) return;
            long request = ++requestId;
            if (manual) refresh.IsEnabled = false;
            var data = await GitHubWidgetData.Read(active, widget.Content, widget.GitHubSignedIn, manual);
            if (exiting || request != requestId) return;
            refresh.IsEnabled = true;
            if (!ReferenceEquals(data, shown)) Render(data);
        }

        async void SelectView(GitHubView view)
        {
            if (view == active) return;
            active = widget.GitHubView = view;
            Save();
            compact?.Replace(views, active);
            RefreshTabs();
            shown = null;
            link.IsEnabled = false;
            detail.Text = "Загружаем GitHub…";
            rows.Children.Clear();
            scroll.ScrollToTop();
            await Load();
        }

        if (compact is not null) compact.Changed += () => SelectView(compact.Value);
        refresh.Click += async (_, _) => await Load(manual: true);
        body.SizeChanged += (_, e) => SetLayout(e.NewSize);
        if (!profile) RefreshTabs();
        if (documentationPreview)
        {
            Render(new GitHubCardData("waypoint/studio", "Open issues", new[]
            {
                new GitHubRow("#32  Remember the selected workspace"),
                new GitHubRow("#25  Add an export shortcut"),
                new GitHubRow("#18  Improve the empty library"),
                new GitHubRow("#12  Rework the import status")
            }, ""));
        }
        else RefreshVisible(body, TimeSpan.FromSeconds(30), () => Load());
        return body;
    }
}
