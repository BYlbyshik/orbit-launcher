using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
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
        string FieldHint() => "Вставьте имя или ссылку с github.com";
        var view = new MonitorPicker<GitHubView>(GitHubViews, widget.GitHubView);
        var access = new MonitorPicker<bool>(new[] { (false, "Публичные данные"), (true, "Мой аккаунт · GitHub CLI") }, widget.GitHubSignedIn);
        body.Children.Add(view.Control);
        access.Control.Margin = new Thickness(0, 8, 0, 8);
        body.Children.Add(access.Control);
        body.Children.Add(Input(out var target, FieldHint(), Accent, widget.Content));
        target.MaxLength = 180;
        var hint = Label("", 12, Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(hint);
        var signIn = Button(Label("Войти в GitHub", 13, Text, true), () =>
        {
            if (GitHubWidgetData.FindCli() is not { } cli)
            {
                try { using var browser = Process.Start(new ProcessStartInfo("https://cli.github.com/") { UseShellExecute = true }); }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { hint.Text = "Откройте cli.github.com для установки."; }
                return;
            }
            try
            {
                var start = new ProcessStartInfo(cli) { UseShellExecute = true };
                foreach (string argument in new[] { "auth", "login", "--hostname", "github.com", "--web", "--skip-ssh-key" })
                    start.ArgumentList.Add(argument);
                using var process = Process.Start(start);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            { hint.Text = "Не удалось открыть вход GitHub CLI."; }
        }, Chrome(ThemeTone.Control, "#4D3D5378"));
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
            signIn.Visibility = access.Value ? Visibility.Visible : Visibility.Collapsed;
            save.IsEnabled = GitHubWidgetData.Target(view.Value, target.Text, access.Value) is not null;
        }
        view.Changed += Refresh;
        access.Changed += Refresh;
        target.TextChanged += (_, _) => Refresh();
        Refresh();
        if (!ShowEditor(dialog, target) || GitHubWidgetData.Target(view.Value, target.Text, access.Value) is not { } value) return false;
        widget.Content = value;
        widget.GitHubView = view.Value;
        widget.GitHubSignedIn = access.Value;
        widget.Title = "GitHub · " + GitHubViews.First(entry => entry.Item1 == view.Value).Item2;
        return true;
    }

    FrameworkElement GitHubWidgetBody(MenuWidget widget)
    {
        var body = new StackPanel();
        var title = Label(widget.Content, 14, Text, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        string url = "";
        var link = Button(title, () => { if (url.Length > 0) Launch(new Item("GitHub", url)); }, padding: new Thickness(0));
        link.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        link.HorizontalAlignment = HorizontalAlignment.Stretch;
        link.ToolTip = "Открыть на GitHub";
        body.Children.Add(link);
        var detail = Label("Загружаем GitHub…", 11, Muted);
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        detail.Margin = new Thickness(0, 4, 0, 4);
        body.Children.Add(detail);
        var rows = new StackPanel();
        body.Children.Add(rows);

        GitHubCardData? shown = null;
        RefreshVisible(body, TimeSpan.FromSeconds(30), async () =>
        {
            var data = await GitHubWidgetData.Read(widget.GitHubView, widget.Content, widget.GitHubSignedIn);
            if (exiting || ReferenceEquals(data, shown)) return;
            shown = data;
            url = data.Url;
            title.Text = data.Heading.Length > 0 ? data.Heading : "GitHub";
            detail.Text = data.Detail;
            detail.ToolTip = data.Detail;
            rows.Children.Clear();

            foreach (var row in data.Rows.Where(row => !string.IsNullOrWhiteSpace(row.Title)))
            {
                var label = Label(row.Title, 12, row.Url is null ? Text : Accent);
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.ToolTip = row.Title;
                label.Margin = new Thickness(0, 2, 0, 0);
                if (row.Url is not { } linkUrl) rows.Children.Add(label);
                else
                {
                    var open = Button(label, () => Launch(new Item(row.Title, linkUrl)), padding: new Thickness(0));
                    open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    System.Windows.Automation.AutomationProperties.SetName(open, "Открыть " + row.Title);
                    rows.Children.Add(open);
                }
            }
        });
        return body;
    }
}
