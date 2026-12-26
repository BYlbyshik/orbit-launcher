using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    Window? nearbyWindow;

    void OpenNearby(LocalMessenger service, Window parent)
    {
        if (exiting || preview) return;
        if (nearbyWindow is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new Window
        {
            Owner = parent, Title = "Контакты рядом · Orbit", Width = 505, Height = 470, MinWidth = 390, MinHeight = 345,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Chrome(ThemeTone.Window, "#182137"),
            Foreground = Text, FontFamily = parent.FontFamily
        };
        nearbyWindow = window;
        window.SourceInitialized += (_, _) => Native.SetDarkTitle(window, !OrbitPalette.IsLight);
        var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        var root = new DockPanel { Margin = new Thickness(14) };
        window.Content = root;
        var heading = new StackPanel();
        DockPanel.SetDock(heading, Dock.Top);
        root.Children.Add(heading);
        heading.Children.Add(Label("Контакты рядом", 23, Text, true));
        var mode = Label("", 12, Muted);
        mode.TextWrapping = TextWrapping.Wrap;
        mode.Margin = new Thickness(0, 5, 0, 10);
        heading.Children.Add(mode);
        var toggle = Button(null, null, Chrome(ThemeTone.Control, "#50476285"));
        toggle.HorizontalAlignment = HorizontalAlignment.Left;
        heading.Children.Add(toggle);
        var notice = Label("", 12, Muted);
        notice.TextWrapping = TextWrapping.Wrap;
        notice.Margin = new Thickness(2, 8, 2, 0);
        DockPanel.SetDock(notice, Dock.Bottom);
        root.Children.Add(notice);
        var sections = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        root.Children.Add(ChatScroll(sections));
        var requests = new StackPanel();
        var contacts = new StackPanel();
        sections.Children.Add(requests);
        sections.Children.Add(contacts);

        var active = new HashSet<NearbyApproval>();
        var timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
        { Interval = TimeSpan.FromSeconds(1) };
        var snapshot = Array.Empty<NearbyContact>();
        var state = (Searching: false, Pending: false);
        bool changing = false, pairing = false, closed = false, initialized = false;

        void Render()
        {
            if (closed) return;
            bool requested = service.DiscoveryRequested;
            string? code = service.NearbyCode;
            bool searching = code is not null;
            string label = requested ? "Выключить поиск" : "Включить поиск";
            if (toggle.Content is not TextBlock current || current.Text != label)
                toggle.Content = Label(label, 12, Accent, true);
            toggle.IsEnabled = (requested || service.Listening) && !changing;
            mode.Text = searching
                ? $"{service.Profile.Name} · код рядом {code}\nВаше имя и временный код видны пользователям Orbit в локальной сети."
                : requested ? "Поиск возобновится, когда локальная сеть станет доступна."
                : "Включите поиск, чтобы увидеть пользователей Orbit в локальной сети и показать им своё имя и временный код.";
            var available = searching ? service.NearbyContacts() : Array.Empty<NearbyContact>();
            if (initialized && state == (searching, pairing) && snapshot.SequenceEqual(available)) return;
            initialized = true;
            state = (searching, pairing);
            snapshot = available;
            contacts.Children.Clear();
            if (available.Length == 0)
            {
                if (searching)
                {
                    var empty = Label("Пока никого рядом. Поиск должен быть включён на обоих ПК.", 12, Muted);
                    empty.TextWrapping = TextWrapping.Wrap;
                    contacts.Children.Add(empty);
                }
                return;
            }
            foreach (var contact in available)
            {
                var card = Panel(Chrome(ThemeTone.Inset, "#7D1B2740"), 12,
                    new Thickness(10, 7, 8, 7), Chrome(ThemeTone.Edge, "#334F6483"));
                card.Margin = new Thickness(0, 0, 0, 6);
                var line = new DockPanel();
                var add = Button(Label(contact.ExistingContactId is null ? "Добавить" : "Написать", 12, Accent, true),
                    async () =>
                    {
                        if (contact.ExistingContactId is { } existingContact)
                        {
                            notice.Text = "Проверяем адрес контакта…";
                            bool reached = await service.Ping(existingContact, token);
                            if (closed) return;
                            if (!reached)
                            {
                                notice.Text = "Нет подтверждённого маршрута к контакту.";
                                return;
                            }
                            window.Close();
                            OpenLocalChat(existingContact);
                        }
                        else await Pair(contact);
                    }, Chrome(ThemeTone.Control, "#50476285"));
                add.IsEnabled = !pairing || contact.ExistingContactId is not null;
                DockPanel.SetDock(add, Dock.Right);
                line.Children.Add(add);
                var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var saved = service.Profile.Contacts.FirstOrDefault(item => item.Id == contact.ExistingContactId);
                var name = Label(saved?.DisplayName ?? contact.Name, 13, Text, true);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                who.Children.Add(name);
                who.Children.Add(Label(contact.Code, 11, Muted));
                line.Children.Add(who);
                card.Child = line;
                contacts.Children.Add(card);
            }
        }

        async Task Pair(NearbyContact contact)
        {
            if (pairing || !service.Discovering || closed) return;
            pairing = true;
            notice.Text = "Отправляем запрос…";
            Render();
            try
            {
                var added = await service.PairNearby(contact.Id, token);
                if (closed || !service.Discovering) return;
                if (added is not null) notice.Text = added.DisplayName + " добавлен в контакты.";
                else if (active.All(approval => !approval.Incoming))
                    notice.Text = "Исходящий запрос завершён. Если контакт не появился, попробуйте ещё раз.";
            }
            finally { pairing = false; Render(); }
        }

        void Added(ChatContact contact)
        {
            if (window.Dispatcher.HasShutdownStarted) return;
            _ = window.Dispatcher.InvokeAsync(() =>
            {
                if (!closed) notice.Text = contact.DisplayName + " добавлен в контакты.";
            }, DispatcherPriority.Background);
        }

        void Request(NearbyApproval approval)
        {
            if (window.Dispatcher.HasShutdownStarted) { approval.Decide(false); return; }
            _ = window.Dispatcher.InvokeAsync(() => ShowApproval(approval), DispatcherPriority.Background);
        }

        async void ShowApproval(NearbyApproval approval)
        {
            if (closed || approval.Token.IsCancellationRequested || !service.Discovering || service.IsBlocked(approval.Peer))
            {
                approval.Decide(false);
                return;
            }
            active.Add(approval);
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            var card = Panel(Chrome(ThemeTone.Surface, "#A72C3B55"), 13,
                new Thickness(12), Chrome(ThemeTone.Edge, "#334F6483"));
            card.Margin = new Thickness(0, 0, 0, 8);
            var prompt = new StackPanel();
            card.Child = prompt;
            prompt.Children.Add(Label(approval.Name, 15, Text, true));
            var explanation = Label(approval.Incoming ? "Хочет добавить вас в контакты." : "Подтвердите добавление контакта.",
                12, Muted);
            explanation.TextWrapping = TextWrapping.Wrap;
            prompt.Children.Add(explanation);
            string check = approval.Comparison[..4] + " " + approval.Comparison[4..8] + " " + approval.Comparison[8..];
            var comparison = Label(check, 17, Accent, true);
            comparison.Margin = new Thickness(0, 7, 0, 2);
            prompt.Children.Add(comparison);
            var help = Label("Сверьте этот код с собеседником лично или по телефону.", 11, Muted);
            help.TextWrapping = TextWrapping.Wrap;
            prompt.Children.Add(help);
            var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            var accept = Button(Label("Код совпадает", 12, Dark, true), () => approval.Decide(true), Accent);
            var decline = Button(Label("Отклонить", 12, Text), () => approval.Decide(false),
                Chrome(ThemeTone.Control, "#50476285"));
            accept.Margin = decline.Margin = new Thickness(0, 0, 6, 4);
            actions.Children.Add(accept);
            actions.Children.Add(decline);
            if (approval.Incoming)
            {
                var block = Button(Label("Заблокировать", 12, Text), null, Chrome(ThemeTone.Control, "#50476285"));
                block.Margin = new Thickness(0, 0, 0, 4);
                block.Click += async (_, _) =>
                {
                    if (approval.Result.IsCompleted || approval.Token.IsCancellationRequested) return;
                    actions.IsEnabled = false;
                    try
                    {
                        await Task.Run(() => service.BlockNearby(approval), token);
                        if (!closed) notice.Text = approval.Name + " заблокирован.";
                    }
                    catch (Exception ex) when (ChatError(ex))
                    {
                        if (!closed) notice.Text = ex.Message;
                        actions.IsEnabled = true;
                    }
                };
                actions.Children.Add(block);
            }
            prompt.Children.Add(actions);
            requests.Children.Add(card);
            try
            {
                bool accepted = await approval.Result.WaitAsync(approval.Token);
                if (!closed) notice.Text = accepted ? "Подтверждено. Ждём обмена карточками…" : "Запрос отклонён.";
            }
            catch (OperationCanceledException) { }
            finally
            {
                active.Remove(approval);
                requests.Children.Remove(card);
            }
        }

        toggle.Click += async (_, _) =>
        {
            if (changing) return;
            changing = true;
            bool enable = !service.DiscoveryRequested;
            Render();
            try
            {
                await Task.Run(() => service.EnableDiscovery(enable, token), token);
                if (!closed) notice.Text = "";
            }
            catch (Exception ex) when (ChatError(ex) || ex is System.Net.NetworkInformation.NetworkInformationException)
            { if (!closed) notice.Text = ex.Message; }
            finally { changing = false; Render(); }
        };
        window.Closed += (_, _) =>
        {
            closed = true;
            nearbyWindow = null;
            timer.Stop();
            service.NearbyApprovalRequested -= Request;
            service.NearbyContactAdded -= Added;
            lifetime.Cancel();
            foreach (var approval in active.ToArray()) approval.Decide(false);
            if (!exiting) service.EnableDiscovery(false);
            lifetime.Dispose();
        };
        service.NearbyApprovalRequested += Request;
        service.NearbyContactAdded += Added;
        timer.Tick += (_, _) => Render();
        Render();
        window.Show();
        timer.Start();
    }
}
