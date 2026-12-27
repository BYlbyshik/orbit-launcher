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
            Owner = parent, Title = "Контакты рядом · Orbit", Width = 525, Height = 505, MinWidth = 390, MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Chrome(ThemeTone.Window, "#182137"),
            Foreground = Text, FontFamily = parent.FontFamily
        };
        nearbyWindow = window;
        window.SourceInitialized += (_, _) => Native.SetDarkTitle(window, !OrbitPalette.IsLight);
        var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        var root = new DockPanel { Margin = new Thickness(14), UseLayoutRounding = true };
        window.Content = root;
        var heading = Panel(OrbitGlass.Surface(),21,new Thickness(16),OrbitGlass.Rim());
        var headerContent = new StackPanel();
        heading.Child=headerContent;
        DockPanel.SetDock(heading, Dock.Top);
        root.Children.Add(heading);
        var headingRow = new DockPanel();
        headerContent.Children.Add(headingRow);
        var toggle = Button(null, null, Chrome(ThemeTone.Selected, "#A645597D"), new Thickness(11, 8, 11, 8));
        DockPanel.SetDock(toggle, Dock.Right);
        headingRow.Children.Add(toggle);
        headingRow.Children.Add(Label("Контакты рядом", 18, Text, true));
        var nearbyPlate=Panel(Chrome(ThemeTone.Inset,"#B11B2740"),14,new Thickness(13,9,13,9),OrbitGlass.Rim());
        nearbyPlate.Margin=new Thickness(0,12,0,2);
        var localCode=Label("",18,Accent,true);
        localCode.FontFamily=new System.Windows.Media.FontFamily("Cascadia Mono, Consolas");
        DockPanel.SetDock(localCode,Dock.Right);
        nearbyPlate.Child=new DockPanel { Children={ localCode,Label("Ваш временный код",13,Text,true) } };
        headerContent.Children.Add(nearbyPlate);
        var mode = Label("", 12.5, Muted);
        mode.TextWrapping = TextWrapping.Wrap;
        mode.LineHeight = 18;
        mode.Margin = new Thickness(0, 8, 0, 3);
        headerContent.Children.Add(mode);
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
        var state = (Requested:false, Searching: false, Pending: false);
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
            nearbyPlate.Visibility=searching ? Visibility.Visible : Visibility.Collapsed;
            localCode.Text=code??"";
            mode.Text = searching
                ? $"Люди в этой сети видят ваше имя «{service.Profile.Name}» и временный код. Для добавления нужно согласие обоих."
                : requested ? "Поиск возобновится, когда локальная сеть станет доступна."
                : "Включите поиск, чтобы видеть людей в локальной сети и показывать им своё имя и временный код.";
            var available = searching ? service.NearbyContacts() : Array.Empty<NearbyContact>();
            if (initialized && state == (requested, searching, pairing) && snapshot.SequenceEqual(available)) return;
            initialized = true;
            state = (requested, searching, pairing);
            snapshot = available;
            contacts.Children.Clear();
            if (available.Length == 0)
            {
                if (searching)
                {
                    contacts.Children.Add(LocalChatAppearance.Empty("\uE721", "Пока никого рядом",
                        "Включите поиск на обоих ПК и убедитесь, что они в одной локальной сети."));
                }
                else if (!requested)
                    contacts.Children.Add(LocalChatAppearance.Empty("\uE72E","Поиск выключен",
                        "Чтобы добавить друга без поиска, выберите «+» в чатах и обменяйтесь кодами контактов."));
                return;
            }
            foreach (var contact in available)
            {
                var card = Panel(OrbitGlass.Surface(), 17, new Thickness(12,10,10,10), OrbitGlass.Rim());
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
                add.VerticalAlignment = VerticalAlignment.Center;
                add.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(add, Dock.Right);
                line.Children.Add(add);
                var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var saved = service.Profile.Contacts.FirstOrDefault(item => item.Id == contact.ExistingContactId);
                var name = Label(saved?.DisplayName ?? contact.Name, 14, Text, true);
                line.Children.Add(LocalChatAppearance.Avatar(name.Text, group: false, online: true));
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                who.Children.Add(name);
                who.Children.Add(Label(contact.Code, 12, Muted));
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
            var card = Panel(OrbitGlass.Surface(true), 18,new Thickness(14), OrbitGlass.Rim());
            card.Margin = new Thickness(0, 0, 0, 8);
            var prompt = new StackPanel();
            card.Child = prompt;
            var identity = new DockPanel();
            identity.Children.Add(LocalChatAppearance.Avatar(approval.Name, group: false, online: true, size: 40));
            var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var requester = Label(approval.Name, 15, Text, true);
            requester.TextWrapping = TextWrapping.Wrap;
            details.Children.Add(requester);
            identity.Children.Add(details);
            prompt.Children.Add(identity);
            var explanation = Label(approval.Incoming ? "Хочет добавить вас в контакты." : "Подтвердите добавление контакта.",
                12, Muted);
            explanation.TextWrapping = TextWrapping.Wrap;
            details.Children.Add(explanation);
            string check = approval.Comparison[..4] + " " + approval.Comparison[4..8] + " " + approval.Comparison[8..];
            var codePlate = Panel(Chrome(ThemeTone.Inset, "#B11B2740"), 14, new Thickness(10, 8, 10, 8));
            codePlate.Margin = new Thickness(0, 12, 0, 6);
            var comparison = Label(check, 21, Text, true);
            comparison.FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas");
            comparison.TextAlignment = TextAlignment.Center;
            codePlate.Child = comparison;
            prompt.Children.Add(codePlate);
            var help = Label("Сверьте этот код с собеседником лично или по телефону.", 12, Muted);
            help.TextWrapping = TextWrapping.Wrap;
            prompt.Children.Add(help);
            var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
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
