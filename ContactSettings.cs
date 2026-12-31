using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

internal static class ContactSettings
{
    static TextBlock Note(string content, bool heading = false)
    {
        var label = Label(content, heading ? 15 : 13, heading ? Text : Muted, heading);
        label.TextWrapping = TextWrapping.Wrap;
        label.Margin = new Thickness(0, 0, 0, 10);
        return label;
    }

    static Window Dialog(Window owner, string title, string lead, out StackPanel body)
    {
        body = new StackPanel { Margin = new Thickness(24,22,24,20) };
        var dialog = new Window
        {
            Owner = owner, Title = title + " · Orbit", WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(486, SystemParameters.WorkArea.Width), SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height * .92, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
            Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            Background = Chrome(ThemeTone.Window, "#121522"), Foreground = Text, FontFamily = new FontFamily("Segoe UI")
        };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,0,0,12) };
        var icon = Panel(Chrome(ThemeTone.Selected,"#28334B"), 13, new Thickness(10));
        icon.Child = Glyph("\uE774", 19, OrbitPalette.Accent);
        icon.Margin = new Thickness(0,0,12,0);
        header.Children.Add(icon);
        header.Children.Add(Label(title, 21, Text, true));
        body.Children.Add(header);
        body.Children.Add(Note(lead));
        return dialog;
    }

    static Button Action(string title, bool primary = false)
    {
        var button = Button(title, null, primary ? OrbitPalette.Accent : null, new Thickness(14,10,14,10));
        if (primary) button.Foreground = Dark;
        button.Margin = new Thickness(0,8,7,0);
        button.FontWeight = FontWeights.SemiBold;
        return button;
    }

    static string Short(string value) => string.Join(" ", Enumerable.Range(0,4).Select(n => value.Substring(n*4,4)));

    internal static bool Configure(TransportWindow owner, LocalMessenger service, string? proposal = null)
    {
        var current = service.ActiveCoordinator;
        var dialog = Dialog(owner,"Координатор чатов",
            "Помогает найти друга через интернет. Для локальной сети и уже подключённых сетей Orbit он не требуется.", out var body);
        body.Children.Add(Note("IP или домен сервера · HTTPS", true));
        var entry = Input(out var url, "https://meet.example.org", OrbitPalette.Accent, proposal ?? current?.Server ?? service.SetupCoordinator ?? "");
        url.MaxLength = 300;
        entry.Margin = new Thickness(0,0,0,12);
        body.Children.Add(entry);
        body.Children.Add(Note(proposal == null
            ? "Укажите тот же адрес, что и у друга. Скопируйте «Мой код» в меню + и обменяйтесь кодами. Оба откройте беседу."
            : "Адрес предложен другом. Сохраняйте его только после проверки. Новый адрес заменит текущий для ваших прямых контактов.", proposal != null));
        body.Children.Add(Note("Сервер видит IP и время подключения. Для поиска внешнего адреса используется STUN Google. Переписка и звонки идут напрямую. VPN отдельно не включается."));
        if (current != null)
        {
            var card = Panel(Chrome(ThemeTone.Inset,"#101424"), 14, new Thickness(14,13,14,3), Line);
            var fingerprint = new ContactCard(service.Id, "", current.Key, current.Server).Fingerprint;
            card.Child = new StackPanel { Children = { Note("Ваши данные для сверки", true),
                Note("ID     " + Short(service.Id) + "\nКлюч     " + Short(fingerprint)) } };
            body.Children.Add(card);
        }
        var state = Note(current != null ? "Включён · " + current.Server : service.SetupCoordinator != null ? "Адрес из установщика · ожидает проверки" : "Выключен");
        state.Margin = new Thickness(0,12,0,0);
        body.Children.Add(state);
        var ok = Action("Проверить и сохранить", true);
        var off = Action("Отключить");
        var cancel = Action("Отмена");
        off.Visibility = current == null && service.SetupCoordinator == null ? Visibility.Collapsed : Visibility.Visible;
        cancel.IsCancel = true;
        body.Children.Add(new WrapPanel { Children = { ok,off,cancel } });
        using var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        dialog.Closed += (_,_) => lifetime.Cancel();
        async Task Apply(bool enable)
        {
            try
            {
                ok.IsEnabled = off.IsEnabled = url.IsEnabled = false;
                state.Text = enable ? "Проверяем адрес и версию координатора…" : "Отключаем…";
                var setting = enable ? await owner.CheckContactServer(service,url.Text,token) : null;
                if (token.IsCancellationRequested) return;
                if (setting != current) owner.CloseContact();
                service.SaveCoordinator(setting);
                dialog.DialogResult = enable;
            }
            catch (Exception ex) when (OrbitSession.ChatError(ex))
            {
                state.Text = ex.Message;
                ok.IsEnabled = off.IsEnabled = url.IsEnabled = true;
            }
        }
        ok.Click += async (_,_) => await Apply(true);
        off.Click += async (_,_) => await Apply(false);
        return dialog.ShowDialog() == true;
    }

    internal static ChatContact? Confirm(TransportWindow owner, LocalMessenger service, ContactCard card)
    {
        if (card.Id == service.Id) throw new FormatException("Это ваш собственный код.");
        if (service.IsBlocked(card.Id)) throw new InvalidOperationException("Сначала разблокируйте контакт.");
        if (service.Profile.DirectPins.Any(old => old.Id == card.Id && old.Key != card.Key))
            throw new InvalidOperationException("Ключ изменился. Сверьте его с другом и удалите прежнюю привязку в меню контакта.");
        var dialog = Dialog(owner,"Добавить друга", "Сверьте ID и ключ с другом по знакомому каналу. Каждый должен подтвердить код второго устройства.", out var body);
        var panel = Panel(Chrome(ThemeTone.Inset,"#101424"), 16, new Thickness(16,16,16,5), Line);
        panel.Child = new StackPanel { Children = { Note(card.Name,true), Note("ID     " + Short(card.Id) +
            "\nКлюч     " + Short(card.Fingerprint)), Note("Координатор",true), Note(card.Server) } };
        panel.Margin = new Thickness(0,5,0,14);
        body.Children.Add(panel);
        bool change = service.ActiveCoordinator?.Server != card.Server;
        body.Children.Add(Note(change ? "Для интернета потребуется отдельно проверить предложенный адрес." :
            "Orbit проверит доступные маршруты. При необходимости оба откройте беседу для прямого подключения."));
        var approve = Action(change ? "Проверить сервер…" : "Подтвердить",true);
        var lan = Action("Только LAN");
        var cancel = Action("Отмена");
        cancel.IsCancel = true;
        lan.Visibility = string.IsNullOrEmpty(card.Lan) ? Visibility.Collapsed : Visibility.Visible;
        body.Children.Add(new WrapPanel { Children = { approve,lan,cancel } });
        bool local = false;
        lan.Click += (_,_) => { local = true; dialog.DialogResult = true; };
        approve.Click += (_,_) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true) return null;
        if (local) return service.AddContact(card.Lan!);
        if (change && !Configure(owner,service,card.Server)) return null;
        return service.SaveContact(card.Contact,new(card.Id,card.Key,card.Server),service.ActiveCoordinator);
    }
}
